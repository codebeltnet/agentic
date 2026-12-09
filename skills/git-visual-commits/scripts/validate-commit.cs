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
#:include ProgressWriter.cs
#:include CommandArguments.cs
#:include CommitRules.cs

using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Agentic.Tooling.CommandLine;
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

ProgressWriter? progress = null;
CancellationTokenSource? stop = null;
ConsoleCancelEventHandler? cancel = null;
var interrupted = false;
var seconds = 120;
try
{
    var options = command switch
    {
        "subject" => CommandArguments.Parse(args[1..], ["subject", "prefixmode", "timeoutseconds", .. CommandArguments.ObservabilityValues], CommandArguments.ObservabilitySwitches),
        "trailers" => CommandArguments.Parse(args[1..], ["message", "commit", "repositorypath", "timeoutseconds", .. CommandArguments.ObservabilityValues],
            ["allowverifiedcoauthors", .. CommandArguments.ObservabilitySwitches]),
        _ => throw new UsageException($"Unknown command '{command}'."),
    };
    seconds = options.Number("timeoutseconds", 120, 1, 3600);
    if (command == "trailers")
    {
        if ((options.Single("message") is null) == (options.Single("commit") is null)) throw new ArgumentException("trailers needs exactly one of --message or --commit.");
        if (options.Single("repositorypath") is not null && options.Single("commit") is null) throw new ArgumentException("--repository-path works only with --commit.");
    }

    var progressPath = options.ProgressTarget(new ProgressGuardPath("--repository-path", options.Single("repositorypath")));

    stop = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
    cancel = (_, eventArgs) =>
    {
        eventArgs.Cancel = true;
        Volatile.Write(ref interrupted, true);
        stop.Cancel();
    };
    Console.CancelKeyPress += cancel;

    // A subject check is instantaneous: it reports progress only when a progress file asks for it.
    if (command == "trailers" || progressPath is not null)
    {
        var scope = command == "trailers"
            ? options.Single("commit") is { } commitRef ? $"commit {commitRef}" : "message"
            : "subject";
        progress = ProgressWriter.Begin($"validate-commit {command}", scope, progressPath, $"validate-commit:{command}", options.HeartbeatInterval, options.Quiet, options.NoHeartbeat);
    }

    var (errors, result) = command == "subject"
        ? Subject(options)
        : await TrailersAsync(options, progress, stop.Token);
    if (errors.Count > 0)
    {
        foreach (var error in errors) Console.Error.WriteLine(error);
        progress?.Failed($"{errors.Count} validation error(s)", new { exitCode = 1, summary = $"{errors.Count} validation error(s)" });
        return 1;
    }

    Console.Out.WriteLine(result.ToJsonString(CommitRules.Json));
    var summary = command == "trailers" ? $"{result["TrailerCount"]} trailer(s) checked" : "subject valid";
    progress?.Complete(summary, new { exitCode = 0, summary });
    return 0;
}
catch (OperationCanceledException)
{
    var cancelled = Volatile.Read(ref interrupted);
    var message = cancelled ? "The check was cancelled before it finished." : $"The check timed out after {seconds} seconds.";
    if (progress is null) Console.Error.WriteLine(message);
    else if (cancelled) progress.Cancelled(message, new { exitCode = 1, summary = message });
    else progress.Failed(message, new { exitCode = 1, summary = message });
    return 1;
}
catch (UsageException exception)
{
    progress?.Failed(exception.Message, new { exitCode = 1, summary = exception.Message });
    Console.Error.WriteLine($"{exception.Message}\n{usage}");
    return 1;
}
catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or FormatException or IOException)
{
    if (progress is not null) progress.Failed(exception.Message, new { exitCode = 1, summary = exception.Message });
    else Console.Error.WriteLine(exception.Message);
    return 1;
}
finally
{
    if (cancel is not null) Console.CancelKeyPress -= cancel;
    progress?.Dispose();
    stop?.Dispose();
}

static (List<string>, JsonObject) Subject(CommandArguments options)
{
    var mode = options.Single("prefixmode") ?? "Forbidden";
    if (mode is not ("Forbidden" or "Required")) throw new ArgumentException("--prefix-mode must be Forbidden or Required.");
    var ranges = CommitRules.ReadEmojiRanges(Path.Combine(SkillRoot(), "references", "unicode-emoji-ranges.json"));
    return CommitRules.CheckSubject(options.Single("subject") ?? throw new UsageException("Missing --subject."), mode == "Required", ranges);
}

static async Task<(List<string>, JsonObject)> TrailersAsync(CommandArguments options, ProgressWriter? progress, CancellationToken token)
{
    var message = options.Single("message");
    if (options.Single("commit") is { } commit)
    {
        progress?.Progress($"reading commit message for {commit}");
        var directory = options.Single("repositorypath") ?? Directory.GetCurrentDirectory();
        var read = await Git.RunAsync(directory, token, ["log", "-1", "--format=%B", commit], probe: true);
        if (read.Code != 0) throw new InvalidOperationException($"Failed to read commit message for '{commit}': {(read.Output + read.Error).Trim()}");
        message = read.Output.TrimEnd('\n', '\r');
    }

    var lines = CommitRules.GetTrailerLines(message!);
    if (lines.Count == 0) return ([], Trailers(0, []));
    if (!options.Has("allowverifiedcoauthors"))
    {
        var details = string.Join(Environment.NewLine, lines.Select(line => $"- {line}"));
        return ([$"Co-authored-by trailers are forbidden by default. Remove every Co-authored-by trailer before committing (or amend the commit to strip it), unless the user explicitly requested a verified GitHub User co-author:{Environment.NewLine}{details}"], Trailers(0, []));
    }

    var (errors, verified) = await CommitRules.VerifyTrailersAsync(
        lines,
        endpoint => LookupAsync(endpoint, token),
        (total, completed, failed, active, step) => progress?.Count(step, new ProgressCounts(total, completed, failed, active, Math.Max(total - completed - active, 0)),
            $"{step} | {completed}/{total} done, {failed} failed, {active} active"));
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
