#!/usr/bin/env dotnet
#:property TargetFramework=net10.0
#:property RollForward=Major
#:property Nullable=enable
#:property LangVersion=latest
#:property PublishAot=false
#:include windows-owned-process.cs
#:include ExecutableResolver.cs
#:include GitProcess.cs
#:include ProgressFile.cs

using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Agentic.Tooling.Diagnostics;

// Classifies release entities (files or folders) as Added, Removed, Changed or Unchanged between the resolved
// release base and the final state, and checks proposed changelog sections against those classifications.
// Every run costs the same handful of Git processes, whether it checks one entity or thousands.
const string usage = """
    resolve-release-entity --base-commit <commit> (--entity-path <path> [--section <section>] | --entities-file <path>)
                           [--repository <path>] [--head-commit <ref>] [--include-worktree]
                           [--timeout-seconds <n>] [--progress-file <path>] [--heartbeat-seconds <n>] [--quiet] [--no-heartbeat]
    <section> is Added, Changed, Deprecated, Removed, Fixed or Security.
    --entities-file checks many entities in one run: one repository-relative path per line, optionally followed by a tab
    and a proposed section. Its JSON lists every entity in input order; exit code 2 means that the result is complete
    and at least one proposed section was rejected (see section_valid).
    PowerShell-style names such as -BaseCommit are accepted too. stdout carries the JSON result; progress and errors go to stderr with exit code 1 on failure.
    """;
string[] classifications = ["Added", "Changed", "Removed", "Unchanged"];
// A first release without an excluded commit uses the empty tree as its base (see resolve-release-scope.cs).
string[] emptyTrees = ["4b825dc642cb6eb9a060e54bf8d69288fbee4904", "6ef19b41225c5369f1c104d45d8d85efa9b057b53b14b4b9b939dd74decc5321"];

Console.OutputEncoding = new UTF8Encoding(false);
if (args is [] or ["help" or "--help" or "-h"])
{
    Console.Error.WriteLine(usage);
    return args.Length == 0 ? 1 : 0;
}

EntityProgress? progress = null;
CancellationTokenSource? stop = null;
ConsoleCancelEventHandler? cancel = null;
var interrupted = false;
var seconds = 120;
try
{
    var (values, switches) = Parse(args);
    seconds = Number(values, "timeoutseconds", 120, 1, 3600);
    var heartbeatSeconds = Number(values, "heartbeatseconds", 10, 1, 3600);
    var repository = values.GetValueOrDefault("repository", ".");
    var entitiesFile = values.GetValueOrDefault("entitiesfile");
    var batch = entitiesFile is not null;
    List<Entry> entries;
    if (batch)
    {
        if (values.ContainsKey("entitypath") || values.ContainsKey("section")) throw new ArgumentException("--entities-file cannot be combined with --entity-path or --section.");
        entries = ReadEntries(entitiesFile!);
    }
    else
    {
        var entityPath = Require(values, "entitypath");
        entries = [new Entry(NormalizeEntity(entityPath, string.Empty), SectionName(values.GetValueOrDefault("section"), string.Empty))];
    }

    var baseCommit = Require(values, "basecommit");
    var includeWorktree = switches.Contains("includeworktree");

    var requestedProgress = values.GetValueOrDefault("progressfile");
    if (requestedProgress is not null) ValidateProgressPath(requestedProgress, repository, entries.Select(entry => entry.Path), entitiesFile);

    stop = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
    cancel = (_, eventArgs) =>
    {
        eventArgs.Cancel = true;
        Volatile.Write(ref interrupted, true);
        stop.Cancel();
    };
    Console.CancelKeyPress += cancel;
    var token = stop.Token;

    var label = batch ? $"{entries.Count} entities from {Path.GetFullPath(entitiesFile!)}" : entries[0].Path;
    progress = new EntityProgress(label, entries.Count, repository, requestedProgress, TimeSpan.FromSeconds(heartbeatSeconds), switches.Contains("quiet"), switches.Contains("noheartbeat"));

    progress.Step("resolving repository root");
    var root = (await Git.RunAsync(repository, token, ["rev-parse", "--show-toplevel"])).Line;

    progress.Step("resolving base and head commits");
    var resolvedBase = emptyTrees.Contains(baseCommit) ? baseCommit : await ResolveCommitAsync(baseCommit);
    var resolvedHead = await ResolveCommitAsync(values.GetValueOrDefault("headcommit", "HEAD"));

    progress.Step($"checking existence of {entries.Count} {(entries.Count == 1 ? "entity" : "entities")}");
    var paths = entries.Select(entry => entry.Path).Distinct(StringComparer.Ordinal).ToArray();
    var atBase = await ExistingAsync(resolvedBase, paths);
    var atHead = await ExistingAsync(resolvedHead, paths);
    var final = includeWorktree
        ? paths.Where(path => Path.Exists(Path.Combine(root, path.Replace('/', Path.DirectorySeparatorChar)))).ToHashSet(StringComparer.Ordinal)
        : atHead;

    // A path in both states changed when any file at or below it differs. Each diff covers every entity at once;
    // a single entity limits it to a literal pathspec, so Git compares only that entity.
    var surviving = paths.Where(path => atBase.Contains(path) && final.Contains(path)).ToArray();
    var changed = new HashSet<string>(StringComparer.Ordinal);
    if (surviving.Length > 0)
    {
        string[] scope = batch ? [] : ["--", $":(top,literal){paths[0]}"];
        progress.Step("comparing base and head");
        AddChangedPaths(changed, await GitAsync(["diff", "--name-only", "-z", "--no-renames", resolvedBase, resolvedHead, .. scope]));
        if (includeWorktree && surviving.Any(path => !changed.Contains(path)))
        {
            progress.Step("comparing pending changes");
            AddChangedPaths(changed, await GitAsync(["diff", "--name-only", "-z", "--no-renames", resolvedHead, .. scope]));
            AddChangedPaths(changed, await GitAsync(["ls-files", "--others", "--exclude-standard", "-z", .. scope]));
        }
    }

    var results = entries.Select(entry =>
    {
        var baseExists = atBase.Contains(entry.Path);
        var finalExists = final.Contains(entry.Path);
        var classification = (baseExists, finalExists) switch
        {
            (false, true) => "Added",
            (true, false) => "Removed",
            (true, true) when changed.Contains(entry.Path) => "Changed",
            _ => "Unchanged",
        };
        string[] allowed = classification switch
        {
            "Added" => ["Added"],
            "Removed" => ["Removed"],
            "Changed" => ["Changed", "Deprecated", "Fixed", "Security"],
            _ => [],
        };
        return new Outcome(entry, baseExists, finalExists, classification, allowed);
    }).ToArray();

    if (!batch)
    {
        var outcome = results[0];
        if (outcome.Rejected)
        {
            throw new ArgumentException($"Entity '{outcome.Entry.Path}' is {outcome.Classification} from the resolved base to the final state; section '{outcome.Entry.Section}' is invalid. Allowed sections: {string.Join(", ", outcome.Allowed)}. Regenerate the outcome from the full release scope.");
        }

        var single = new JsonObject
        {
            ["entity_path"] = outcome.Entry.Path,
            ["base_commit"] = resolvedBase,
            ["head_commit"] = resolvedHead,
            ["include_worktree"] = includeWorktree,
            ["base_exists"] = outcome.BaseExists,
            ["final_exists"] = outcome.FinalExists,
            ["classification"] = outcome.Classification,
            ["allowed_sections"] = Names(outcome.Allowed),
        };
        Console.Out.WriteLine(single.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        progress.Finish("succeeded", 0, $"{outcome.Classification} ({outcome.Entry.Path})", 0);
        return 0;
    }

    var rejected = results.Where(outcome => outcome.Rejected).ToArray();
    var checks = results.Count(outcome => outcome.Entry.Section is not null);
    var counts = new JsonObject();
    foreach (var name in classifications) counts[name] = results.Count(outcome => outcome.Classification == name);
    var result = new JsonObject
    {
        ["base_commit"] = resolvedBase,
        ["head_commit"] = resolvedHead,
        ["include_worktree"] = includeWorktree,
        ["entity_count"] = results.Length,
        ["classification_counts"] = counts,
        ["section_checks"] = checks,
        ["section_failures"] = rejected.Length,
        ["entities"] = new JsonArray([.. results.Select(outcome =>
        {
            var item = new JsonObject
            {
                ["entity_path"] = outcome.Entry.Path,
                ["base_exists"] = outcome.BaseExists,
                ["final_exists"] = outcome.FinalExists,
                ["classification"] = outcome.Classification,
                ["allowed_sections"] = Names(outcome.Allowed),
            };
            if (outcome.Entry.Section is not null)
            {
                item["section"] = outcome.Entry.Section;
                item["section_valid"] = !outcome.Rejected;
            }

            return (JsonNode)item;
        })]),
    };
    Console.Out.WriteLine(result.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    var tally = string.Join(", ", classifications.Select(name => $"{counts[name]} {name}"));
    if (rejected.Length == 0)
    {
        progress.Finish("succeeded", 0, $"{results.Length} entities: {tally}; {checks} of {checks} sections valid", 0);
        return 0;
    }

    var listed = string.Join("; ", rejected.Take(10).Select(outcome => $"{outcome.Entry.Path} is {outcome.Classification}, not {outcome.Entry.Section} (allowed: {(outcome.Allowed.Length == 0 ? "none" : string.Join(", ", outcome.Allowed))})"));
    var more = rejected.Length > 10 ? $"; and {rejected.Length - 10} more" : string.Empty;
    progress.Finish("failed", 2, $"{rejected.Length} of {checks} proposed sections rejected: {listed}{more}. Regenerate those outcomes from the full release scope.", rejected.Length);
    return 2;

    Task<Git.Result> GitAsync(string[] arguments) => Git.RunAsync(root, token, arguments);

    async Task<string> ResolveCommitAsync(string reference)
    {
        var result = await Git.RunAsync(root, token, ["rev-parse", "--verify", "--quiet", reference + "^{commit}"], probe: true);
        return result.Code == 0 && result.Line.Length > 0 ? result.Line : throw new ArgumentException($"Git ref does not resolve to a commit: {reference}");
    }

    // One cat-file process answers every existence question for a commit; "<name> missing" marks an absent path.
    async Task<HashSet<string>> ExistingAsync(string commit, string[] candidates)
    {
        var names = candidates.Select(path => $"{commit}:{path}").ToArray();
        var answer = await Git.RunAsync(root, token, ["cat-file", "--batch-check=%(objecttype)"], input: string.Concat(names.Select(name => name + "\n")));
        var lines = answer.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length != names.Length) throw new InvalidOperationException($"git cat-file answered {lines.Length} of {names.Length} existence checks.");
        return candidates.Where((_, index) => lines[index] != $"{names[index]} missing").ToHashSet(StringComparer.Ordinal);
    }
}
catch (OperationCanceledException)
{
    var cancelled = Volatile.Read(ref interrupted);
    var message = cancelled ? "The entity check was cancelled before it finished." : $"The entity check timed out after {seconds} seconds.";
    if (progress is not null) progress.Finish(cancelled ? "cancelled" : "failed", 1, message, null);
    else Console.Error.WriteLine(message);
    return 1;
}
catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or FormatException or IOException)
{
    if (progress is not null) progress.Finish("failed", 1, exception.Message, null);
    else Console.Error.WriteLine(exception.Message);
    return 1;
}
finally
{
    if (cancel is not null) Console.CancelKeyPress -= cancel;
    progress?.Dispose();
    stop?.Dispose();
}

static string Require(Dictionary<string, string> values, string name) =>
    values.TryGetValue(name, out var value) && value.Length > 0 ? value : throw new ArgumentException($"Missing --{name}.\n{usage}");

static string NormalizeEntity(string entityPath, string location)
{
    var normalized = entityPath.Replace('\\', '/').Trim('/');
    var segments = normalized.Split('/');
    if (normalized.Length == 0 || Path.IsPathRooted(entityPath) || segments.Any(segment => segment is "" or "." or ".."))
    {
        throw new ArgumentException($"{location}EntityPath must be a non-empty repository-relative path without parent traversal: {entityPath}");
    }

    return normalized;
}

static string? SectionName(string? section, string location)
{
    if (section is null) return null;
    string[] names = ["Added", "Changed", "Deprecated", "Removed", "Fixed", "Security"];
    return names.FirstOrDefault(name => name.Equals(section.Trim(), StringComparison.OrdinalIgnoreCase))
        ?? throw new ArgumentException($"{location}--section must be one of {string.Join(", ", names)}.");
}

static List<Entry> ReadEntries(string file)
{
    var entries = new List<Entry>();
    var number = 0;
    foreach (var line in File.ReadLines(file))
    {
        number++;
        if (string.IsNullOrWhiteSpace(line)) continue;
        var fields = line.Split('\t');
        var location = $"--entities-file line {number}: ";
        if (fields.Length > 2) throw new ArgumentException($"{location}expected a path, optionally followed by one tab and a section.");
        entries.Add(new Entry(NormalizeEntity(fields[0], location), fields.Length == 2 ? SectionName(fields[1], location) : null));
    }

    return entries.Count > 0 ? entries : throw new ArgumentException($"--entities-file '{file}' lists no entities.");
}

// Records every changed path together with each folder that contains it, so a folder entity matches any change below it.
static void AddChangedPaths(HashSet<string> changed, Git.Result diff)
{
    foreach (var path in diff.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries))
    {
        for (var current = path.TrimEnd('/'); current.Length > 0 && changed.Add(current);)
        {
            var slash = current.LastIndexOf('/');
            if (slash < 0) break;
            current = current[..slash];
        }
    }
}

static JsonArray Names(string[] names) => new([.. names.Select(name => JsonValue.Create(name))]);

static int Number(Dictionary<string, string> values, string name, int fallback, int minimum, int maximum)
{
    if (!values.TryGetValue(name, out var text)) return fallback;
    return int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number >= minimum && number <= maximum
        ? number
        : throw new ArgumentException($"--{name} must be between {minimum} and {maximum}.");
}

static void ValidateProgressPath(string requested, string repository, IEnumerable<string> normalizedEntities, string? entitiesFile)
{
    if (string.IsNullOrWhiteSpace(requested)) throw new ArgumentException("--progress-file cannot be empty.");
    var comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    var full = NormalizePath(requested);
    if (Directory.Exists(full))
    {
        throw new ArgumentException($"--progress-file '{full}' points to a directory. Choose a separate --progress-file path; nothing was written.");
    }

    var repoFull = NormalizePath(repository);
    if (string.Equals(full, repoFull, comparison))
    {
        throw new ArgumentException($"--progress-file '{full}' overlaps --repository '{repoFull}'. Choose a separate --progress-file path; nothing was written.");
    }

    if (entitiesFile is not null && string.Equals(full, NormalizePath(entitiesFile), comparison))
    {
        throw new ArgumentException($"--progress-file '{full}' overlaps --entities-file. Choose a separate --progress-file path; nothing was written.");
    }

    foreach (var normalizedEntity in normalizedEntities)
    {
        var entityFull = NormalizePath(Path.Combine(repoFull, normalizedEntity.Replace('/', Path.DirectorySeparatorChar)));
        var entityPrefix = entityFull.EndsWith(Path.DirectorySeparatorChar) ? entityFull : entityFull + Path.DirectorySeparatorChar;
        if (string.Equals(full, entityFull, comparison) || full.StartsWith(entityPrefix, comparison))
        {
            throw new ArgumentException($"--progress-file '{full}' overlaps --entity-path '{entityFull}'. Choose a separate --progress-file path; nothing was written.");
        }
    }

    if (!EntityProgress.IsReplaceable(full))
    {
        throw new ArgumentException($"--progress-file '{full}' exists and is not a progress snapshot. Choose a separate --progress-file path; nothing was written.");
    }

    static string NormalizePath(string path)
    {
        var expanded = Path.GetFullPath(path);
        var trimmed = expanded.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return trimmed.Length == 0 || trimmed.EndsWith(':') ? expanded : trimmed;
    }
}

static (Dictionary<string, string>, HashSet<string>) Parse(string[] arguments)
{
    string[] known = ["repository", "basecommit", "headcommit", "entitypath", "entitiesfile", "section", "timeoutseconds", "progressfile", "heartbeatseconds"];
    string[] flags = ["includeworktree", "quiet", "noheartbeat"];
    var values = new Dictionary<string, string>(StringComparer.Ordinal);
    var switches = new HashSet<string>(StringComparer.Ordinal);
    for (var index = 0; index < arguments.Length; index++)
    {
        var name = arguments[index].TrimStart('-').Replace("-", string.Empty).ToLowerInvariant();
        if (!arguments[index].StartsWith('-') || name.Length == 0) throw new ArgumentException($"Unexpected argument '{arguments[index]}'.\n{usage}");
        if (flags.Contains(name))
        {
            switches.Add(name);
        }
        else if (known.Contains(name))
        {
            if (index + 1 >= arguments.Length) throw new ArgumentException($"{arguments[index]} needs a value.");
            if (!values.TryAdd(name, arguments[++index])) throw new ArgumentException($"{arguments[index - 1]} was given more than once.");
        }
        else
        {
            throw new ArgumentException($"Unknown option '{arguments[index]}'.\n{usage}");
        }
    }

    return (values, switches);
}

/// <summary>One entity to classify and, when <see cref="Section"/> is set, the changelog section proposed for it.</summary>
internal sealed record Entry(string Path, string? Section);

internal sealed record Outcome(Entry Entry, bool BaseExists, bool FinalExists, string Classification, string[] Allowed)
{
    public bool Rejected => Entry.Section is not null && !Allowed.Contains(Entry.Section);
}

/// <summary>Reports entity classification progress, timed heartbeats and terminal state on stderr and in an atomic JSON progress file.</summary>
internal sealed class EntityProgress : IDisposable
{
    private readonly bool quiet;
    private readonly bool noHeartbeat;
    private readonly int total;
    private readonly Stopwatch watch = Stopwatch.StartNew();
    private readonly Lock gate = new();
    private readonly ProgressFile file;
    private readonly Timer timer;
    private string current = "starting";
    private double stepStarted;
    private double lastLine;
    private bool finished;

    public EntityProgress(string label, int total, string repository, string? path, TimeSpan heartbeat, bool quiet, bool noHeartbeat)
    {
        this.quiet = quiet;
        this.noHeartbeat = noHeartbeat || quiet;
        this.total = total;
        var resolvedPath = string.IsNullOrWhiteSpace(path)
            ? Path.Combine(Path.GetTempPath(), "git-keep-a-changelog", "progress", $"resolve-release-entity-{Guid.NewGuid():N}.json")
            : path;
        file = new ProgressFile(resolvedPath, "resolve-release-entity", heartbeat, warning => Write("WARNING", warning));
        if (!quiet) Write("START", $"{label} in {Path.GetFullPath(repository)} | progressFile={file.Path}");
        Publish("started");
        timer = new Timer(_ => Beat(heartbeat), null, heartbeat, heartbeat);
    }

    public void Step(string name)
    {
        lock (gate)
        {
            if (finished) return;
            current = name;
            stepStarted = watch.Elapsed.TotalSeconds;
            Publish(name);
            if (!quiet) Write("PROGRESS", name);
        }
    }

    /// <param name="rejected">Entities whose proposed section was rejected; <see langword="null"/> when the run itself failed.</param>
    public void Finish(string state, int exitCode, string summary, int? rejected)
    {
        lock (gate)
        {
            if (finished) return;
            finished = true;
            var counts = rejected is { } count
                ? new ProgressCounts(total, total - count, count, 0, 0)
                : new ProgressCounts(total, 0, total, 0, total);
            file.Terminal(state, counts, summary, new { exitCode, summary });
            Write(state == "succeeded" ? "COMPLETE" : "FAILED", summary);
        }
    }

    public void Dispose() => timer.Dispose();

    public static bool IsReplaceable(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length == 0) return true;
            using var document = JsonDocument.Parse(stream);
            return document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("schema", out var schema)
                && schema.ValueKind == JsonValueKind.String
                && schema.GetString() == ProgressFile.Schema;
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return false;
        }
    }

    private void Beat(TimeSpan interval)
    {
        lock (gate)
        {
            if (finished) return;
            Publish("heartbeat");
            if (!noHeartbeat && watch.Elapsed.TotalSeconds - lastLine >= interval.TotalSeconds * 0.9)
            {
                Write("HEARTBEAT", FormattableString.Invariant($"{current} ({watch.Elapsed.TotalSeconds - stepStarted:0.0}s)"));
            }
        }
    }

    private void Publish(string lastEvent) => file.Running(
        new ProgressCounts(total, 0, 0, total, 0),
        [new ActiveWork(current, Math.Round(watch.Elapsed.TotalSeconds - stepStarted, 1), null)],
        lastEvent);

    private void Write(string kind, string message)
    {
        lastLine = watch.Elapsed.TotalSeconds;
        Console.Error.WriteLine(FormattableString.Invariant($"[{kind}] {watch.Elapsed.TotalSeconds:0.0}s release entity | {message}"));
    }
}
