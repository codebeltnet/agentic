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

// Classifies one release entity (a file or folder) as Added, Removed, Changed or Unchanged between the resolved
// release base and the final state, and checks a proposed changelog section against that classification.
const string usage = """
    resolve-release-entity --base-commit <commit> --entity-path <path> [--repository <path>] [--head-commit <ref>]
                           [--include-worktree] [--section Added|Changed|Deprecated|Removed|Fixed|Security]
                           [--timeout-seconds <n>] [--progress-file <path>] [--heartbeat-seconds <n>] [--quiet] [--no-heartbeat]
    PowerShell-style names such as -BaseCommit are accepted too. stdout carries the JSON result; progress and errors go to stderr with exit code 1 on failure.
    """;
string[] sections = ["Added", "Changed", "Deprecated", "Removed", "Fixed", "Security"];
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
    var entityPath = Require(values, "entitypath");
    var normalized = entityPath.Replace('\\', '/').Trim('/');
    if (normalized.Length == 0 || Path.IsPathRooted(entityPath) || normalized.Split('/').Contains(".."))
    {
        throw new ArgumentException($"EntityPath must be a non-empty repository-relative path without parent traversal: {entityPath}");
    }

    var baseCommit = Require(values, "basecommit");
    var section = values.GetValueOrDefault("section");
    if (section is not null && !sections.Contains(section, StringComparer.OrdinalIgnoreCase)) throw new ArgumentException($"--section must be one of {string.Join(", ", sections)}.");
    section = section is null ? null : sections.First(name => name.Equals(section, StringComparison.OrdinalIgnoreCase));
    var includeWorktree = switches.Contains("includeworktree");

    var requestedProgress = values.GetValueOrDefault("progressfile");
    if (requestedProgress is not null) ValidateProgressPath(requestedProgress, repository, normalized);

    stop = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
    cancel = (_, eventArgs) =>
    {
        eventArgs.Cancel = true;
        Volatile.Write(ref interrupted, true);
        stop.Cancel();
    };
    Console.CancelKeyPress += cancel;
    var token = stop.Token;

    progress = new EntityProgress(normalized, repository, requestedProgress, TimeSpan.FromSeconds(heartbeatSeconds), switches.Contains("quiet"), switches.Contains("noheartbeat"));

    progress.Step("resolving repository root");
    var root = (await GitAsync(["rev-parse", "--show-toplevel"])).Line;

    progress.Step("resolving base and head commits");
    var resolvedBase = emptyTrees.Contains(baseCommit) ? baseCommit : await ResolveCommitAsync(baseCommit);
    var resolvedHead = await ResolveCommitAsync(values.GetValueOrDefault("headcommit", "HEAD"));

    progress.Step("checking entity existence");
    var baseExists = await ExistsAsync(resolvedBase);
    var headExists = await ExistsAsync(resolvedHead);
    var finalExists = includeWorktree ? Path.Exists(Path.Combine(root, normalized.Replace('/', Path.DirectorySeparatorChar))) : headExists;

    var hasDelta = false;
    if (baseExists && finalExists)
    {
        progress.Step("comparing entity diff");
        var committed = await GitAsync(["diff", "--quiet", resolvedBase, resolvedHead, "--", normalized], probe: true);
        if (committed.Code is not (0 or 1)) throw new InvalidOperationException($"Unable to compare entity path between base and HEAD: {normalized}");
        hasDelta = committed.Code == 1;
        if (includeWorktree && !hasDelta)
        {
            var pending = await GitAsync(["diff", "--quiet", resolvedHead, "--", normalized], probe: true);
            if (pending.Code is not (0 or 1)) throw new InvalidOperationException($"Unable to compare pending entity path against HEAD: {normalized}");
            var untracked = await GitAsync(["ls-files", "--others", "--exclude-standard", "--", normalized]);
            hasDelta = pending.Code == 1 || untracked.Output.Length > 0;
        }
    }

    var classification = (baseExists, finalExists) switch
    {
        (false, true) => "Added",
        (true, false) => "Removed",
        (true, true) when hasDelta => "Changed",
        _ => "Unchanged",
    };
    string[] allowed = classification switch
    {
        "Added" => ["Added"],
        "Removed" => ["Removed"],
        "Changed" => ["Changed", "Deprecated", "Fixed", "Security"],
        _ => [],
    };
    if (section is not null && !allowed.Contains(section))
    {
        throw new ArgumentException($"Entity '{normalized}' is {classification} from the resolved base to the final state; section '{section}' is invalid. Allowed sections: {string.Join(", ", allowed)}. Regenerate the outcome from the full release scope.");
    }

    var result = new JsonObject
    {
        ["entity_path"] = normalized,
        ["base_commit"] = resolvedBase,
        ["head_commit"] = resolvedHead,
        ["include_worktree"] = includeWorktree,
        ["base_exists"] = baseExists,
        ["final_exists"] = finalExists,
        ["classification"] = classification,
        ["allowed_sections"] = new JsonArray([.. allowed.Select(name => JsonValue.Create(name))]),
    };
    Console.Out.WriteLine(result.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    progress.Finish("succeeded", 0, $"{classification} ({normalized})");
    return 0;

    Task<Git.Result> GitAsync(string[] arguments, bool probe = false) => Git.RunAsync(repository, token, arguments, probe: probe);

    async Task<string> ResolveCommitAsync(string reference)
    {
        var result = await GitAsync(["rev-parse", "--verify", "--quiet", reference + "^{commit}"], probe: true);
        return result.Code == 0 && result.Line.Length > 0 ? result.Line : throw new ArgumentException($"Git ref does not resolve to a commit: {reference}");
    }

    async Task<bool> ExistsAsync(string commit) => (await GitAsync(["cat-file", "-e", $"{commit}:{normalized}"], probe: true)).Code == 0;
}
catch (OperationCanceledException)
{
    var cancelled = Volatile.Read(ref interrupted);
    var message = cancelled ? "The entity check was cancelled before it finished." : $"The entity check timed out after {seconds} seconds.";
    if (progress is not null) progress.Finish(cancelled ? "cancelled" : "failed", 1, message);
    else Console.Error.WriteLine(message);
    return 1;
}
catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or FormatException or IOException)
{
    if (progress is not null) progress.Finish("failed", 1, exception.Message);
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

static int Number(Dictionary<string, string> values, string name, int fallback, int minimum, int maximum)
{
    if (!values.TryGetValue(name, out var text)) return fallback;
    return int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number >= minimum && number <= maximum
        ? number
        : throw new ArgumentException($"--{name} must be between {minimum} and {maximum}.");
}

static void ValidateProgressPath(string requested, string repository, string normalizedEntity)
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

    var entityFull = NormalizePath(Path.Combine(repoFull, normalizedEntity.Replace('/', Path.DirectorySeparatorChar)));
    var entityPrefix = entityFull.EndsWith(Path.DirectorySeparatorChar) ? entityFull : entityFull + Path.DirectorySeparatorChar;
    if (string.Equals(full, entityFull, comparison) || full.StartsWith(entityPrefix, comparison))
    {
        throw new ArgumentException($"--progress-file '{full}' overlaps --entity-path '{entityFull}'. Choose a separate --progress-file path; nothing was written.");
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
    string[] known = ["repository", "basecommit", "headcommit", "entitypath", "section", "timeoutseconds", "progressfile", "heartbeatseconds"];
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

/// <summary>Reports entity classification progress, timed heartbeats and terminal state on stderr and in an atomic JSON progress file.</summary>
internal sealed class EntityProgress : IDisposable
{
    private readonly bool quiet;
    private readonly bool noHeartbeat;
    private readonly Stopwatch watch = Stopwatch.StartNew();
    private readonly Lock gate = new();
    private readonly ProgressFile file;
    private readonly Timer timer;
    private string current = "starting";
    private double stepStarted;
    private double lastLine;
    private bool finished;

    public EntityProgress(string entityPath, string repository, string? path, TimeSpan heartbeat, bool quiet, bool noHeartbeat)
    {
        this.quiet = quiet;
        this.noHeartbeat = noHeartbeat || quiet;
        var resolvedPath = string.IsNullOrWhiteSpace(path)
            ? Path.Combine(Path.GetTempPath(), "git-keep-a-changelog", "progress", $"resolve-release-entity-{Guid.NewGuid():N}.json")
            : path;
        file = new ProgressFile(resolvedPath, "resolve-release-entity", heartbeat, warning => Write("WARNING", warning));
        if (!quiet) Write("START", $"{entityPath} in {Path.GetFullPath(repository)} | progressFile={file.Path}");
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

    public void Finish(string state, int exitCode, string summary)
    {
        lock (gate)
        {
            if (finished) return;
            finished = true;
            file.Terminal(state, new ProgressCounts(1, state == "succeeded" ? 1 : 0, state == "succeeded" ? 0 : 1, 0, state == "succeeded" ? 0 : 1), summary, new { exitCode, summary });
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
        new ProgressCounts(1, 0, 0, 1, 0),
        [new ActiveWork(current, Math.Round(watch.Elapsed.TotalSeconds - stepStarted, 1), null)],
        lastEvent);

    private void Write(string kind, string message)
    {
        lastLine = watch.Elapsed.TotalSeconds;
        Console.Error.WriteLine(FormattableString.Invariant($"[{kind}] {watch.Elapsed.TotalSeconds:0.0}s release entity | {message}"));
    }
}
