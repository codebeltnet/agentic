using System.Text;
using System.Text.Json.Nodes;
using Agentic.Tooling.CommandLine;
using Agentic.Tooling.Diagnostics;

namespace Codebelt.Agentic.Cli.GitVisualCommits;

/// <summary>The <c>validate-commit</c> capability: commit subject and Co-authored-by trailer checks for git-visual-commits, and squash-summary line checks for git-visual-squash-summary.</summary>
internal static class ValidateCommitCommand
{
    private const string Usage = """
        validate-commit subject  --subject <subject> [--prefix-mode Forbidden|Required]
        validate-commit summary  --line <line> [--line <line>]... [--prefix-mode Forbidden|Required]
        validate-commit trailers --message <message> [--allow-verified-co-authors]
        validate-commit trailers --commit <ref> [--repository-path <path>] [--allow-verified-co-authors]
        Common: [--timeout-seconds <n>] (default 120) [--progress-file <path>] [--heartbeat-seconds <n>] (default 10) [--quiet] [--no-heartbeat]
        PowerShell-style names such as -Subject are accepted too.
        stdout carries the JSON result. Progress and errors go to stderr, with exit code 1 on failure.
        """;

    public static async Task<int> RunAsync(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        var command = args.Length == 0 ? "help" : args[0];
        if (command is "help" or "--help" or "-h")
        {
            await Console.Error.WriteLineAsync(Usage);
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
                "summary" => CommandArguments.Parse(args[1..], ["line", "prefixmode", "timeoutseconds", .. CommandArguments.ObservabilityValues], CommandArguments.ObservabilitySwitches, repeatable: ["line"]),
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

            // Subject and summary checks are instantaneous: they report progress only when a progress file asks for it.
            if (command == "trailers" || progressPath is not null)
            {
                string scope;
                if (command == "trailers")
                {
                    scope = options.Single("commit") is { } commitRef ? $"commit {commitRef}" : "message";
                }
                else
                {
                    scope = command;
                }
                progress = ProgressWriter.Begin($"validate-commit {command}", scope, progressPath, $"validate-commit:{command}", options.HeartbeatInterval, options.Quiet, options.NoHeartbeat);
            }

            var (errors, result) = command switch
            {
                "subject" => Subject(options),
                "summary" => Summary(options),
                _ => await TrailersAsync(options, progress, stop.Token),
            };
            if (errors.Count > 0)
            {
                foreach (var error in errors) await Console.Error.WriteLineAsync(error);
                progress?.Failed($"{errors.Count} validation error(s)", new { exitCode = 1, summary = $"{errors.Count} validation error(s)" });
                return 1;
            }

            await Console.Out.WriteLineAsync(result.ToJsonString(CommitRules.Json));
            var summary = command switch
            {
                "trailers" => $"{result["TrailerCount"]} trailer(s) checked",
                "summary" => $"{result["LineCount"]} summary line(s) valid",
                _ => "subject valid",
            };
            progress?.Complete(summary, new { exitCode = 0, summary });
            return 0;
        }
        catch (OperationCanceledException)
        {
            var cancelled = Volatile.Read(ref interrupted);
            var message = cancelled ? "The check was cancelled before it finished." : $"The check timed out after {seconds} seconds.";
            if (progress is null) await Console.Error.WriteLineAsync(message);
            else if (cancelled) progress.Cancelled(message, new { exitCode = 1, summary = message });
            else progress.Failed(message, new { exitCode = 1, summary = message });
            return 1;
        }
        catch (UsageException exception)
        {
            progress?.Failed(exception.Message, new { exitCode = 1, summary = exception.Message });
            await Console.Error.WriteLineAsync($"{exception.Message}\n{Usage}");
            return 1;
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or FormatException or IOException)
        {
            if (progress is not null) progress.Failed(exception.Message, new { exitCode = 1, summary = exception.Message });
            else await Console.Error.WriteLineAsync(exception.Message);
            return 1;
        }
        finally
        {
            if (cancel is not null) Console.CancelKeyPress -= cancel;
            progress?.Dispose();
            stop?.Dispose();
        }
    }

    private static (List<string>, JsonObject) Subject(CommandArguments options)
    {
        var prefixRequired = PrefixRequired(options);
        return CommitRules.CheckSubject(options.Single("subject") ?? throw new UsageException("Missing --subject."), prefixRequired, CommitRules.ReadEmojiRanges());
    }

    private static (List<string>, JsonObject) Summary(CommandArguments options)
    {
        var prefixRequired = PrefixRequired(options);
        // One --line per summary line: a Windows .cmd launcher cuts an argument at its first newline.
        var lines = options.All("line");
        if (lines.Count == 0) throw new UsageException("Missing --line.");
        return CommitRules.CheckSummary(lines, prefixRequired, CommitRules.ReadEmojiRanges());
    }

    private static bool PrefixRequired(CommandArguments options)
    {
        var mode = options.Single("prefixmode") ?? "Forbidden";
        if (mode is not ("Forbidden" or "Required")) throw new ArgumentException("--prefix-mode must be Forbidden or Required.");
        return mode == "Required";
    }

    private static async Task<(List<string>, JsonObject)> TrailersAsync(CommandArguments options, ProgressWriter? progress, CancellationToken token)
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

    private static async Task<JsonNode?> LookupAsync(string endpoint, CancellationToken token)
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
}
