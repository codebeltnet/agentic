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
#:include CommitRules.cs

using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Agentic.Tooling.Diagnostics;

const string usage = """
    validate-commit subject  --subject <subject> [--prefix-mode Forbidden|Required]
    validate-commit trailers --message <message> [--allow-verified-co-authors]
    validate-commit trailers --commit <ref> [--repository-path <path>] [--allow-verified-co-authors]
    Common: [--timeout-seconds <n>] (default 120) [--progress-file <path>] [--heartbeat-seconds <n>] (default 10) [--quiet] [--no-heartbeat]
    PowerShell-style names such as -Subject are accepted too.
    stdout carries the JSON result. Progress and errors go to stderr, with exit code 1 on failure.
    """;

Console.OutputEncoding = new UTF8Encoding(false);
var command = args.Length == 0 ? "help" : args[0];
if (command is "help" or "--help" or "-h")
{
    Console.Error.WriteLine(usage);
    return 0;
}

ValidationProgress? progress = null;
CancellationTokenSource? stop = null;
ConsoleCancelEventHandler? cancel = null;
var interrupted = false;
var seconds = 120;
try
{
    var (values, switches) = Parse(command, args[1..]);
    seconds = Number(values, "timeoutseconds", 120, 1, 3600);
    var heartbeatSeconds = Number(values, "heartbeatseconds", 10, 1, 3600);
    if (command == "trailers")
    {
        if (values.ContainsKey("message") == values.ContainsKey("commit")) throw new ArgumentException("trailers needs exactly one of --message or --commit.");
        if (values.ContainsKey("repositorypath") && !values.ContainsKey("commit")) throw new ArgumentException("--repository-path works only with --commit.");
    }

    var requestedProgress = values.GetValueOrDefault("progressfile");
    if (requestedProgress is not null) ValidateProgressPath(requestedProgress, values.GetValueOrDefault("repositorypath"));

    stop = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
    cancel = (_, eventArgs) =>
    {
        eventArgs.Cancel = true;
        Volatile.Write(ref interrupted, true);
        stop.Cancel();
    };
    Console.CancelKeyPress += cancel;

    if (command == "trailers" || requestedProgress is not null)
    {
        var scope = command == "trailers"
            ? values.TryGetValue("commit", out var commitRef) ? $"commit {commitRef}" : "message"
            : "subject";
        progress = new ValidationProgress(command, scope, requestedProgress, TimeSpan.FromSeconds(heartbeatSeconds), switches.Contains("quiet"), switches.Contains("noheartbeat"));
    }

    var (errors, result) = command == "subject"
        ? Subject(values, switches)
        : await TrailersAsync(values, switches, progress, stop.Token);
    if (errors.Count > 0)
    {
        foreach (var error in errors) Console.Error.WriteLine(error);
        progress?.Finish("failed", 1, $"{errors.Count} validation error(s)");
        return 1;
    }

    Console.Out.WriteLine(result.ToJsonString(CommitRules.Json));
    var summary = command == "trailers" ? $"{result["TrailerCount"]} trailer(s) checked" : "subject valid";
    progress?.Finish("succeeded", 0, summary);
    return 0;
}
catch (OperationCanceledException)
{
    var cancelled = Volatile.Read(ref interrupted);
    var message = cancelled ? "The check was cancelled before it finished." : $"The check timed out after {seconds} seconds.";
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

static (List<string>, JsonObject) Subject(Dictionary<string, string> values, HashSet<string> switches)
{
    var mode = values.GetValueOrDefault("prefixmode", "Forbidden");
    if (mode is not ("Forbidden" or "Required")) throw new ArgumentException("--prefix-mode must be Forbidden or Required.");
    var ranges = CommitRules.ReadEmojiRanges(Path.Combine(SkillRoot(), "references", "unicode-emoji-ranges.json"));
    return CommitRules.CheckSubject(Require(values, "subject"), mode == "Required", ranges);
}

static async Task<(List<string>, JsonObject)> TrailersAsync(Dictionary<string, string> values, HashSet<string> switches, ValidationProgress? progress, CancellationToken token)
{
    var message = values.GetValueOrDefault("message");
    if (values.TryGetValue("commit", out var commit))
    {
        progress?.Step($"reading commit message for {commit}");
        var directory = values.GetValueOrDefault("repositorypath", Directory.GetCurrentDirectory());
        var read = await Git.RunAsync(directory, token, ["log", "-1", "--format=%B", commit], probe: true);
        if (read.Code != 0) throw new InvalidOperationException($"Failed to read commit message for '{commit}': {(read.Output + read.Error).Trim()}");
        message = read.Output.TrimEnd('\n', '\r');
    }

    var lines = CommitRules.GetTrailerLines(message!);
    if (lines.Count == 0) return ([], Trailers(0, []));
    if (!switches.Contains("allowverifiedcoauthors"))
    {
        var details = string.Join(Environment.NewLine, lines.Select(line => $"- {line}"));
        return ([$"Co-authored-by trailers are forbidden by default. Remove every Co-authored-by trailer before committing (or amend the commit to strip it), unless the user explicitly requested a verified GitHub User co-author:{Environment.NewLine}{details}"], Trailers(0, []));
    }

    var (errors, verified) = await CommitRules.VerifyTrailersAsync(
        lines,
        endpoint => LookupAsync(endpoint, token),
        (total, completed, failed, active, step) => progress?.Update(total, completed, failed, active, step));
    return (errors, Trailers(lines.Count, verified));

    static JsonObject Trailers(int count, JsonArray verified) => new() { ["Valid"] = true, ["TrailerCount"] = count, ["VerifiedCoAuthors"] = verified };
}

static async Task<JsonNode?> LookupAsync(string endpoint, CancellationToken token)
{
    System.Diagnostics.ProcessStartInfo startInfo;
    try
    {
        startInfo = Git.CreateStartInfo(OperatingSystem.IsWindows() ? "gh.exe" : "gh", Directory.GetCurrentDirectory(), ["api", "--method", "GET", endpoint]);
    }
    catch (FileNotFoundException)
    {
        throw new InvalidOperationException("GitHub CLI (gh) is unavailable; cannot verify Co-authored-by identity.");
    }

    var result = await Git.RunProcessAsync(startInfo, token);
    if (result.Code != 0) throw new InvalidOperationException($"GitHub API lookup failed for '{endpoint}': {(result.Output + result.Error).Trim()}");
    return JsonNode.Parse(result.Output);
}

static string Require(Dictionary<string, string> values, string name) =>
    values.TryGetValue(name, out var value) ? value : throw new ArgumentException($"Missing --{name}.\n{usage}");

static int Number(Dictionary<string, string> values, string name, int fallback, int minimum, int maximum)
{
    if (!values.TryGetValue(name, out var text)) return fallback;
    return int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number >= minimum && number <= maximum
        ? number
        : throw new ArgumentException($"--{name} must be between {minimum} and {maximum}.");
}

static void ValidateProgressPath(string requested, string? repositoryPath)
{
    if (string.IsNullOrWhiteSpace(requested)) throw new ArgumentException("--progress-file cannot be empty.");
    var comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    var full = NormalizePath(requested);
    if (Directory.Exists(full))
    {
        throw new ArgumentException($"--progress-file '{full}' points to a directory. Choose a separate --progress-file path; nothing was written.");
    }

    if (!string.IsNullOrWhiteSpace(repositoryPath) && string.Equals(full, NormalizePath(repositoryPath), comparison))
    {
        throw new ArgumentException($"--progress-file '{full}' overlaps --repository-path '{NormalizePath(repositoryPath)}'. Choose a separate --progress-file path; nothing was written.");
    }

    if (!ValidationProgress.IsReplaceable(full))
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

static string SkillRoot()
{
    // A built copy runs from its output folder, so look for the skill's references beside the source first.
    foreach (var start in new[] { AppContext.GetData("EntryPointFileDirectoryPath") as string, AppContext.BaseDirectory })
    {
        if (start is null) continue;
        for (var directory = new DirectoryInfo(start); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "references", "unicode-emoji-ranges.json"))) return directory.FullName;
        }
    }

    throw new IOException("references/unicode-emoji-ranges.json was not found next to this tool.");
}

static (Dictionary<string, string>, HashSet<string>) Parse(string command, string[] arguments)
{
    string[] known = command switch
    {
        "subject" => ["subject", "prefixmode"],
        "trailers" => ["message", "commit", "repositorypath"],
        _ => throw new ArgumentException($"Unknown command '{command}'.\n{usage}"),
    };
    string[] commonValues = ["timeoutseconds", "progressfile", "heartbeatseconds"];
    string[] flags = command == "trailers" ? ["allowverifiedcoauthors", "quiet", "noheartbeat"] : ["quiet", "noheartbeat"];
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
        else if (known.Contains(name) || commonValues.Contains(name))
        {
            if (index + 1 >= arguments.Length) throw new ArgumentException($"{arguments[index]} needs a value.");
            if (!values.TryAdd(name, arguments[++index])) throw new ArgumentException($"{arguments[index - 1]} was given more than once.");
        }
        else
        {
            throw new ArgumentException($"Unknown option '{arguments[index]}' for {command}.\n{usage}");
        }
    }

    return (values, switches);
}

/// <summary>Reports validation progress, timed heartbeats and terminal state on stderr and in an atomic JSON progress file.</summary>
internal sealed class ValidationProgress : IDisposable
{
    private readonly string command;
    private readonly bool quiet;
    private readonly bool noHeartbeat;
    private readonly Stopwatch watch = Stopwatch.StartNew();
    private readonly Lock gate = new();
    private readonly ProgressFile file;
    private readonly Timer timer;
    private string current = "starting";
    private int total, completed, failed, active = 1;
    private double stepStarted;
    private double lastLine;
    private bool finished;

    public ValidationProgress(string command, string scope, string? path, TimeSpan heartbeat, bool quiet, bool noHeartbeat)
    {
        this.command = command;
        this.quiet = quiet;
        this.noHeartbeat = noHeartbeat || quiet;
        var resolvedPath = string.IsNullOrWhiteSpace(path)
            ? Path.Combine(Path.GetTempPath(), "git-visual-commits", "progress", $"validate-commit-{command}-{Guid.NewGuid():N}.json")
            : path;
        file = new ProgressFile(resolvedPath, $"validate-commit:{command}", heartbeat, warning => Write("WARNING", warning));
        if (!quiet) Write("START", $"{command} ({scope}) | progressFile={file.Path}");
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

    public void Update(int total, int completed, int failed, int active, string step)
    {
        lock (gate)
        {
            if (finished) return;
            var changed = step != current || completed != this.completed || failed != this.failed;
            if (step != current) stepStarted = watch.Elapsed.TotalSeconds;
            (this.total, this.completed, this.failed, this.active, current) = (total, completed, failed, active, step);
            Publish($"{step} ({completed}/{total} done, {failed} failed, {active} active)");
            if (!quiet && changed)
            {
                Write("PROGRESS", $"{step} | {completed}/{total} done, {failed} failed, {active} active");
            }
        }
    }

    public void Finish(string state, int exitCode, string summary)
    {
        lock (gate)
        {
            if (finished) return;
            finished = true;
            var finalTotal = total > 0 ? total : 1;
            var finalCompleted = total > 0 ? completed : state == "succeeded" ? 1 : 0;
            var finalFailed = total > 0 ? failed : state == "succeeded" ? 0 : 1;
            var finalPending = Math.Max(finalTotal - finalCompleted, 0);
            file.Terminal(state, new ProgressCounts(finalTotal, finalCompleted, finalFailed, 0, finalPending), summary, new { exitCode, summary });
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
                var counts = total > 0 ? $" ({completed}/{total} done, {active} active)" : string.Empty;
                Write("HEARTBEAT", FormattableString.Invariant($"{current}{counts} ({watch.Elapsed.TotalSeconds - stepStarted:0.0}s)"));
            }
        }
    }

    private void Publish(string lastEvent)
    {
        var currentTotal = total > 0 ? total : 1;
        var currentPending = Math.Max(currentTotal - completed - active, 0);
        file.Running(
            new ProgressCounts(currentTotal, completed, failed, active, currentPending),
            active > 0 ? [new ActiveWork(current, Math.Round(watch.Elapsed.TotalSeconds - stepStarted, 1), null)] : [],
            lastEvent);
    }

    private void Write(string kind, string message)
    {
        lastLine = watch.Elapsed.TotalSeconds;
        Console.Error.WriteLine(FormattableString.Invariant($"[{kind}] {watch.Elapsed.TotalSeconds:0.0}s validate-commit {command} | {message}"));
    }
}
