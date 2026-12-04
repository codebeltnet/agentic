#!/usr/bin/env dotnet
#:property TargetFramework=net10.0
#:property RollForward=Major
#:property Nullable=enable
#:property LangVersion=latest
#:property PublishAot=false
#:include NuGetCore.cs
#:include NuGetCommands.cs
#:include ProgressFile.cs

using System.Diagnostics;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml;
using Agentic.Tooling.Diagnostics;

// Audits and updates the NuGet package versions a .NET repository declares. stdout carries only the JSON result;
// progress, heartbeats and errors go to stderr.
const string usage = """
    nuget-update audit <repo-root> [--package <id>] [--include-prerelease] [--outdated-only] [feed options]
    nuget-update update <repo-root> (--yolo | --apply-auto) [--dry-run] [--include-prerelease] [feed options]
    nuget-update apply <repo-root> (--updates <json> | --updates-file <path>) [--dry-run]
    nuget-update graph <repo-root> [--package <id>]
    nuget-update target-frameworks <repo-root>
    nuget-update resolve <package-id> [--include-prerelease] [feed options]
    nuget-update compare <version-a> <version-b>
    nuget-update sources [<repo-root>]

    feed options:   --source <feed> (repeatable; flat container, service index or local folder; default nuget.org)
                    --max-parallel <1-32> (feed reads at once, default 8)  --timeout-seconds <1-300> (per read, default 15)
    output options: --quiet  --no-heartbeat  --heartbeat-seconds <n>  --progress-file <path>
    PowerShell-style names such as -RepoRoot, -MaxConcurrency and -TimeoutSec are accepted too.
    Exit codes: 0 done, 1 failed, 2 usage error.
    """;

string[] valueOptions = ["reporoot", "package", "source", "maxparallel", "timeoutseconds", "updates", "updatesfile", "id", "a", "b", "heartbeatseconds", "progressfile"];
string[] switchOptions = ["includeprerelease", "outdatedonly", "yolo", "applyauto", "dryrun", "quiet", "noheartbeat", "asjson"];
var aliases = new Dictionary<string, string> { ["maxconcurrency"] = "maxparallel", ["timeoutsec"] = "timeoutseconds" };
string[] commands = ["audit", "update", "apply", "graph", "target-frameworks", "resolve", "compare", "sources"];
string[] networkCommands = ["audit", "update", "resolve"];

Console.OutputEncoding = new UTF8Encoding(false);
if (args is [] or ["help" or "--help" or "-h"])
{
    Console.Error.WriteLine(usage);
    return args.Length == 0 ? 2 : 0;
}

string command;
Dictionary<string, List<string>> values;
HashSet<string> switches;
List<string> positional;
try
{
    command = args[0].ToLowerInvariant();
    if (!commands.Contains(command)) throw new ArgumentException($"Unknown command '{args[0]}'.");
    (values, switches, positional) = Parse(args[1..]);
}
catch (ArgumentException exception)
{
    Console.Error.WriteLine($"{exception.Message}\n{usage}");
    return 2;
}

var quiet = switches.Contains("quiet");
using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, eventArgs) =>
{
    eventArgs.Cancel = true;
    stop.Cancel();
};

Reporter? reporter = null;
try
{
    var scope = command is "resolve" or "compare" ? string.Join(' ', positional.Concat(values.GetValueOrDefault("id") ?? []).Concat(values.GetValueOrDefault("a") ?? []).Concat(values.GetValueOrDefault("b") ?? []))
        : Single("reporoot") ?? positional.FirstOrDefault() ?? ".";
    var requestedProgressPath = Single("progressfile");
    if (requestedProgressPath is not null) ValidateProgressPath(requestedProgressPath);
    var progressPath = requestedProgressPath ?? (networkCommands.Contains(command)
        ? Path.Combine(Path.GetTempPath(), "dotnet-nuget-update", "progress", $"{command}-{Guid.NewGuid():N}.json") : null);
    var heartbeat = TimeSpan.FromSeconds(Number("heartbeatseconds", 10, 1, 3600));
    reporter = new Reporter(command, scope, progressPath, heartbeat, quiet, switches.Contains("noheartbeat"));

    var result = await RunAsync(reporter, stop.Token);
    Console.Out.WriteLine(result.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
    reporter.Finish(true, Summary(result));
    return 0;
}
catch (ArgumentException exception) when (reporter is null || exception is UsageException)
{
    reporter?.Finish(false, exception.Message);
    Console.Error.WriteLine($"{exception.Message}\n{usage}");
    return 2;
}
catch (OperationCanceledException) when (stop.IsCancellationRequested)
{
    reporter?.Finish(false, "cancelled before it finished");
    return 1;
}
catch (Exception exception) when (exception is ArgumentException or FormatException or IOException or XmlException or JsonException or UnauthorizedAccessException or InvalidOperationException)
{
    reporter?.Finish(false, exception.Message);
    return 1;
}
finally
{
    reporter?.Dispose();
}

async Task<JsonObject> RunAsync(Reporter progress, CancellationToken token)
{
    switch (command)
    {
        case "audit":
        {
            var audit = await AuditAsync(progress, token);
            progress.Phase($"classified {audit.Rows.Count} declarations");
            return audit.ToJson();
        }
        case "update":
        {
            var yolo = switches.Contains("yolo");
            if (!yolo && !switches.Contains("applyauto")) throw new UsageException("Specify --yolo for a silent safe-update pass or --apply-auto for an attended safe-update pass.");
            var audit = await AuditAsync(progress, token);
            progress.Phase($"classified {audit.Rows.Count} declarations; applying safe updates{(switches.Contains("dryrun") ? " (dry run)" : string.Empty)}");
            return Commands.Update(audit, yolo, switches.Contains("dryrun"));
        }
        case "apply":
        {
            var inline = Single("updates");
            var file = Single("updatesfile");
            if (inline is not null && file is not null) throw new UsageException("Specify either --updates or --updates-file, not both.");
            var json = file is not null ? await File.ReadAllTextAsync(file, token) : inline;
            if (string.IsNullOrWhiteSpace(json)) throw new UsageException("One of --updates or --updates-file is required.");
            var updates = Commands.ParseUpdates(json);
            progress.Phase($"applying {updates.Count} update(s){(switches.Contains("dryrun") ? " (dry run)" : string.Empty)}");
            return Commands.Apply(Root(), updates, switches.Contains("dryrun"));
        }
        case "graph":
            return Commands.Graph(Root(), Single("package"));
        case "target-frameworks":
            return Commands.TargetFrameworks(Root());
        case "resolve":
        {
            var id = Single("id") ?? (positional.Count == 1 ? positional[0] : throw new UsageException("resolve needs one package id."));
            return await Commands.ResolveAsync(id, switches.Contains("includeprerelease"), Feeds(progress), Sources(), token);
        }
        case "compare":
        {
            var a = Single("a") ?? (positional.Count > 0 ? positional[0] : null);
            var b = Single("b") ?? (positional.Count > 1 ? positional[1] : positional.Count == 1 && Single("a") is not null ? positional[0] : null);
            if (a is null || b is null) throw new UsageException("compare needs two versions.");
            return Commands.Compare(a, b);
        }
        default:
        {
            var root = Single("reporoot") ?? positional.FirstOrDefault();
            return Commands.Sources(root is null ? null : Repository.ResolveRoot(root));
        }
    }
}

async Task<Audit> AuditAsync(Reporter progress, CancellationToken token) =>
    await Commands.AuditAsync(Root(), Single("package"), switches.Contains("includeprerelease"), switches.Contains("outdatedonly"), Feeds(progress), Sources(), token);

PackageFeeds Feeds(Reporter progress) =>
    new(Number("maxparallel", 8, 1, 32), TimeSpan.FromSeconds(Number("timeoutseconds", 15, 1, 300)), progress.Reads);

List<string> Sources() => values.GetValueOrDefault("source") ?? [PackageFeeds.DefaultSource];

string Root()
{
    var root = Single("reporoot") ?? (positional.Count == 1 ? positional[0] : throw new UsageException($"{command} needs one repository root."));
    return Repository.ResolveRoot(root);
}

string? Single(string name) => values.TryGetValue(name, out var list) ? list.Count == 1 || name == "source" ? list[^1] : throw new UsageException($"--{name} was given more than once.") : null;

int Number(string name, int fallback, int minimum, int maximum)
{
    var text = Single(name);
    if (text is null) return fallback;
    return int.TryParse(text, out var number) && number >= minimum && number <= maximum ? number : throw new UsageException($"--{name} must be a whole number from {minimum} to {maximum}.");
}

void ValidateProgressPath(string requested)
{
    if (string.IsNullOrWhiteSpace(requested)) throw new UsageException("--progress-file cannot be empty.");
    var comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    var full = NormalizePath(requested);
    if (Directory.Exists(full))
    {
        throw new UsageException($"--progress-file '{full}' points to a directory. Choose a separate --progress-file path; nothing was written.");
    }

    if (Single("updatesfile") is { } updatesFile && !string.IsNullOrWhiteSpace(updatesFile) && SamePath(full, updatesFile))
    {
        throw new UsageException($"--progress-file '{full}' overlaps --updates-file '{NormalizePath(updatesFile)}'. Choose a separate --progress-file path; nothing was written.");
    }

    foreach (var source in values.GetValueOrDefault("source") ?? [])
    {
        foreach (var part in source.Split(';').Select(item => item.Trim()).Where(item => item.Length > 0))
        {
            if (part.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || part.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) continue;
            if (SameOrUnder(full, part))
            {
                throw new UsageException($"--progress-file '{full}' overlaps local --source '{NormalizePath(part)}'. Choose a separate --progress-file path; nothing was written.");
            }
        }
    }

    var rawRoot = command is "resolve" or "compare" ? null : Single("reporoot") ?? positional.FirstOrDefault();
    if (!string.IsNullOrWhiteSpace(rawRoot))
    {
        var repoFull = NormalizePath(rawRoot);
        if (SamePath(full, repoFull))
        {
            throw new UsageException($"--progress-file '{full}' overlaps the repository root '{repoFull}'. Choose a separate --progress-file path; nothing was written.");
        }

        if (SameOrUnder(full, repoFull))
        {
            var name = Path.GetFileName(full);
            var extension = Path.GetExtension(full);
            if (name.Equals("Directory.Packages.props", StringComparison.OrdinalIgnoreCase)
                || name.Equals("NuGet.Config", StringComparison.OrdinalIgnoreCase)
                || extension.ToLowerInvariant() is ".props" or ".targets" or ".csproj" or ".fsproj" or ".vbproj" or ".sln" or ".slnx" or ".config" or ".cs" or ".fs" or ".vb")
            {
                throw new UsageException($"--progress-file '{full}' overlaps a repository source file under '{repoFull}'. Choose a separate --progress-file path; nothing was written.");
            }

            if (File.Exists(full) && !IsReplaceableProgressFile(full, allowEmpty: false))
            {
                throw new UsageException($"--progress-file '{full}' overlaps an existing repository file that is not a progress snapshot. Choose a separate --progress-file path; nothing was written.");
            }
        }
    }

    if (command == "sources")
    {
        var userConfig = OperatingSystem.IsWindows()
            ? Path.Combine(Environment.GetEnvironmentVariable("APPDATA") ?? Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "NuGet", "NuGet.Config")
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "NuGet", "NuGet.Config");
        if (SamePath(full, userConfig))
        {
            throw new UsageException($"--progress-file '{full}' overlaps user NuGet.Config '{NormalizePath(userConfig)}'. Choose a separate --progress-file path; nothing was written.");
        }
    }

    if (!IsReplaceableProgressFile(full, allowEmpty: true))
    {
        throw new UsageException($"--progress-file '{full}' exists and is not a progress snapshot. Choose a separate --progress-file path; nothing was written.");
    }

    string NormalizePath(string path)
    {
        var expanded = Path.GetFullPath(path);
        var trimmed = expanded.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return trimmed.Length == 0 || trimmed.EndsWith(':') ? expanded : trimmed;
    }

    bool SamePath(string left, string right) => string.Equals(NormalizePath(left), NormalizePath(right), comparison);

    bool SameOrUnder(string candidate, string directory)
    {
        var fullCandidate = NormalizePath(candidate);
        var fullDirectory = NormalizePath(directory);
        var prefix = fullDirectory.EndsWith(Path.DirectorySeparatorChar) ? fullDirectory : fullDirectory + Path.DirectorySeparatorChar;
        return fullCandidate.Equals(fullDirectory, comparison)
            || fullCandidate.StartsWith(prefix, comparison);
    }

    static bool IsReplaceableProgressFile(string path, bool allowEmpty)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length == 0) return allowEmpty;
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
}

string Summary(JsonObject result) => command switch
{
    "audit" => $"{result["summary"]!["declared"]} declared: {result["summary"]!["current"]} current, {result["summary"]!["auto"]} auto, {result["summary"]!["approval"]} approval, {result["summary"]!["unresolved"]} unresolved",
    "update" => $"{result["appliedCount"]} of {result["updates"]!.AsArray().Count} safe update(s) applied{(switches.Contains("dryrun") ? " (dry run)" : string.Empty)}; complete={result["applyComplete"]!.ToJsonString()}",
    "apply" => string.Join(", ", result["results"]!.AsArray().GroupBy(item => (string?)item!["outcome"]).Select(group => $"{group.Count()} {group.Key}")) is { Length: > 0 } outcomes ? outcomes : "nothing to apply",
    "graph" => result["found"]!.GetValue<bool>() ? $"{result["packageCount"]} package declaration(s) in {result["groupCount"]} group(s)" : "no Directory.Packages.props",
    "target-frameworks" => $"{result["targetFrameworks"]!.AsArray().Count} framework(s) across {result["projects"]!.AsArray().Count} project(s)",
    "resolve" => result["found"]!.GetValue<bool>() ? $"{result["count"]} version(s); latest {result["latest"]}" : $"not found: {result["error"]}",
    "compare" => $"{result["a"]} {result["relation"]} {result["b"]}",
    _ => $"{result["sources"]!.AsArray().Count} source(s)",
};

(Dictionary<string, List<string>>, HashSet<string>, List<string>) Parse(string[] arguments)
{
    var found = new Dictionary<string, List<string>>(StringComparer.Ordinal);
    var flags = new HashSet<string>(StringComparer.Ordinal);
    var loose = new List<string>();
    for (var index = 0; index < arguments.Length; index++)
    {
        var argument = arguments[index];
        // A version or path may start with a digit or a dot, never with a dash, so a dash always starts an option.
        if (!argument.StartsWith('-') || argument.Length == 1)
        {
            loose.Add(argument);
            continue;
        }
        var name = argument.TrimStart('-').Replace("-", string.Empty).ToLowerInvariant();
        name = aliases.GetValueOrDefault(name, name);
        if (switchOptions.Contains(name))
        {
            flags.Add(name);
        }
        else if (valueOptions.Contains(name))
        {
            if (index + 1 >= arguments.Length) throw new ArgumentException($"{argument} needs a value.");
            if (!found.TryGetValue(name, out var list)) found[name] = list = [];
            list.Add(arguments[++index]);
        }
        else
        {
            throw new ArgumentException($"Unknown option '{argument}'.");
        }
    }
    return (found, flags, loose);
}

/// <summary>A mistake in how the command was called, found after parsing.</summary>
internal sealed class UsageException(string message) : ArgumentException(message);

/// <summary>Progress, heartbeats and the terminal line on stderr, plus an optional JSON progress file.</summary>
internal sealed class Reporter : IDisposable
{
    private readonly string command;
    private readonly bool quiet;
    private readonly bool noHeartbeat;
    private readonly Stopwatch watch = Stopwatch.StartNew();
    private readonly Lock gate = new();
    private readonly ProgressFile? file;
    private readonly Timer timer;
    private string current = "starting";
    private int total, completed, failed, active;
    private double lastLine, lastReadLine = double.MinValue;
    private bool finished;

    public Reporter(string command, string scope, string? progressPath, TimeSpan heartbeat, bool quiet, bool noHeartbeat)
    {
        this.command = command;
        this.quiet = quiet;
        this.noHeartbeat = noHeartbeat;
        if (progressPath is not null) file = new ProgressFile(progressPath, $"dotnet-nuget-update:{command}", heartbeat, warning => Write("WARNING", warning));
        if (!quiet) Write("START", $"{command} {scope}{(file is null ? string.Empty : $" | progressFile={file.Path}")}");
        Publish("started");
        timer = new Timer(_ => Beat(heartbeat), null, heartbeat, heartbeat);
    }

    public void Phase(string name)
    {
        lock (gate)
        {
            current = name;
            Publish(name);
            if (!quiet) Write("PROGRESS", name);
        }
    }

    /// <summary>Feed-read counts. A line is printed at most about once a second, and always for the last read.</summary>
    public void Reads(int total, int completed, int failed, int active)
    {
        lock (gate)
        {
            var changed = completed != this.completed || total != this.total;
            (this.total, this.completed, this.failed, this.active) = (total, completed, failed, active);
            current = "reading package feeds";
            if (!changed) return;
            Publish($"read {completed} of {total}");
            var now = watch.Elapsed.TotalSeconds;
            if (!quiet && (completed == total || now - lastReadLine >= 1))
            {
                lastReadLine = now;
                Write("PROGRESS", $"feed reads: {completed}/{total} done, {failed} failed, {active} active");
            }
        }
    }

    public void Finish(bool succeeded, string summary)
    {
        lock (gate)
        {
            if (finished) return;
            finished = true;
            file?.Terminal(succeeded ? "succeeded" : "failed", Counts(), summary, new { succeeded, summary });
            Write(succeeded ? "COMPLETE" : "FAILED", summary);
        }
    }

    public void Dispose() => timer.Dispose();

    private void Beat(TimeSpan interval)
    {
        lock (gate)
        {
            if (finished) return;
            Publish("heartbeat");
            if (!quiet && !noHeartbeat && watch.Elapsed.TotalSeconds - lastLine >= interval.TotalSeconds * 0.9)
            {
                var reads = total > 0 ? $" ({completed}/{total} feed reads done, {active} active)" : string.Empty;
                Write("HEARTBEAT", $"still {current}{reads}");
            }
        }
    }

    private ProgressCounts Counts() => new(total, completed, failed, active, Math.Max(total - completed - active, 0));

    private void Publish(string lastEvent) =>
        file?.Running(Counts(), active > 0 || total == 0 ? [new ActiveWork(current, Math.Round(watch.Elapsed.TotalSeconds, 1), null)] : [], lastEvent);

    private void Write(string kind, string message)
    {
        lastLine = watch.Elapsed.TotalSeconds;
        Console.Error.WriteLine(FormattableString.Invariant($"[{kind}] {watch.Elapsed.TotalSeconds:0.0}s nuget-update {command} | {message}"));
    }
}
