using System.Globalization;
using Agentic.Tooling.CommandLine;
using Agentic.Tooling.Diagnostics;
using Codebelt.Agentic.Cli.GitRemotePr;
using Codebelt.Agentic.Cli.GitRemoteProtect;

namespace Codebelt.Agentic.Cli.GitRemoteDeliver;

/// <summary>
/// CLI entry point for <c>git-remote-deliver</c>. <c>inspect</c> reads the hosted state of a delivery and <c>watch</c> observes it; the other commands each
/// perform one mutation that the caller decided on, after checking that its target is still what the caller assessed.
/// </summary>
internal static class DeliverApp
{
    private const string Usage = """
        git-remote-deliver inspect [--pull-request <number>] [--repository <owner/repo>] [--base <branch>] [--reviews]
        git-remote-deliver watch   --repository <owner/repo> --pull-request <number> --expected-head <sha> [--since <watch_state>] [--timeout-seconds <n>] [--interval-seconds <n>] [--await-review]
        git-remote-deliver retry   --repository <owner/repo> --pull-request <number> --expected-head <sha> (--job <id> | --run <id>) [--max-retries <n>]
        git-remote-deliver reply   --repository <owner/repo> --pull-request <number> --expected-head <sha> --thread <id> --last-comment <id> --thread-version <version> --body-file <path>
        git-remote-deliver resolve --repository <owner/repo> --pull-request <number> --expected-head <sha> --thread <id> --last-comment <id> --thread-version <version>
        Common: [--timeout-seconds <n>] [--progress-file <path>] [--heartbeat-seconds <n>] [--quiet] [--no-heartbeat]
        inspect only reads and fetches nothing. Without --pull-request it starts from the current branch and finds its open pull request,
        if any. "workspace" is the current checkout; is_pull_request_head tells whether it belongs to the inspected pull request, or is null when that is unknown.
        --reviews adds the text of reviews, comments and review threads. evidence_gaps lists what could not be read.
        watch only reads too. It observes at once, then every --interval-seconds (60 by default), until something needs you or the time is up,
        and prints one JSON object with the "outcome": check_failed, merge_conflict, review_changed, head_changed, closed, completed
        (every check ended, none failed), deadline_reached, observation_failed or cancelled. --since is the watch_state of the inspection
        that you acted on, or of the previous watch: whatever is new since then ends the watch, also when it happened before the start.
        Without it every open failure and thread does. --timeout-seconds is how long it observes, 540 by default, which fits hosts that stop
        a command after ten minutes; continue with the returned watch_state. --await-review goes on after the checks ended until a
        review or comment changes. stderr and --progress-file show "observation 1 at ..." once the first observation succeeded; without that
        line nothing is being watched. A failed observation is retried and never counts as unchanged. No JSON means that the watch died.
        retry reruns one failed GitHub Actions job and its dependents, or with --run every failed job of that run. It refuses a run that
        does not provably validate the pull request, such as one of a tag or another pull request. It also refuses when a job
        failed more than --max-retries times (2 by default) for this commit, in any attempt or run of the workflow, whatever the cause
        and whoever reran it. It cannot tell whether two failures share a cause.
        reply and resolve refuse a thread in which a person took part, and one that changed since it was assessed: --last-comment and
        --thread-version are the last_comment and version that inspect --reviews or the previous reply returned.
        --repository and --expected-head are the repository and head_sha that inspect returned. --expected-head is the full head commit that you assessed. The three writing commands stop when the pull request has moved on.
        A target that needs nothing more is reported in "result" without a write, so repeating a command is safe.
        Exit codes: 0 finished, for watch with something to act on; 1 failed, refused, cancelled or usage error; 2 the watch reached its deadline with nothing new.
        """;

    private static readonly string[] Target = ["pullrequest", "repository", "expectedhead"];

    private static readonly Dictionary<string, string[]> Known = new(StringComparer.Ordinal)
    {
        ["inspect"] = ["pullrequest", "repository", "base"],
        ["watch"] = [.. Target, "since", "intervalseconds"],
        ["retry"] = [.. Target, "job", "run", "maxretries"],
        ["reply"] = [.. Target, "thread", "lastcomment", "threadversion", "bodyfile"],
        ["resolve"] = [.. Target, "thread", "lastcomment", "threadversion"],
    };

    public static async Task<int> RunAsync(string[] args)
    {
        Console.OutputEncoding = PullRequestRules.Utf8;
        var command = args.Length == 0 ? "help" : args[0];
        if (command is "help" or "--help" or "-h")
        {
            await Console.Error.WriteLineAsync(Usage);
            return 0;
        }

        CommandArguments options;
        TimeSpan timeout;
        string? progressPath;
        Func<DeliverCommands, Task<DeliverResult>> run;
        try
        {
            if (!Known.TryGetValue(command, out var known)) throw new UsageException($"Unknown command '{command}'.\n{Usage}");
            string[] switches = command switch { "inspect" => ["reviews"], "watch" => ["awaitreview"], _ => [] };
            options = CommandArguments.Parse(args[1..], [.. known, "timeoutseconds", .. CommandArguments.ObservabilityValues], [.. switches, .. CommandArguments.ObservabilitySwitches]);
            // The time limit of a watch is an outcome of its own, not a failure.
            timeout = command == "watch" ? Timeout.InfiniteTimeSpan : TimeSpan.FromSeconds(options.Number("timeoutseconds", 600, 1, 86400));
            run = Bind(command, options);
            progressPath = options.ProgressTarget(options.Single("bodyfile") is { Length: > 0 } body ? [new ProgressGuardPath("--body-file", body)] : []);
        }
        catch (ArgumentException exception)
        {
            WriteFailure(exception.Message);
            await Console.Error.WriteLineAsync("For the options, run: git-remote-deliver --help");
            return 1;
        }

        using var stop = new CancellationTokenSource(timeout);
        var interrupted = false;
        ConsoleCancelEventHandler cancel = (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            Volatile.Write(ref interrupted, true);
            stop.Cancel();
        };
        Console.CancelKeyPress += cancel;
        var directory = Directory.GetCurrentDirectory();
        using var progress = ProgressWriter.Begin("git-remote-deliver", $"{command} in {directory}", progressPath, $"git-remote-deliver:{command}",
            options.HeartbeatInterval, options.Quiet, options.NoHeartbeat);
        try
        {
            var result = await run(new DeliverCommands(directory, progress.Progress, stop.Token));
            await Console.Out.WriteLineAsync(result.Output);
            var outcome = new { exitCode = result.ExitCode, summary = $"{command} {result.Summary}" };
            if (result.IsCancelled) progress.Cancelled(outcome.summary, outcome);
            else progress.Finish(result.ExitCode != 1, outcome.summary, outcome);
            return result.ExitCode;
        }
        catch (Exception exception)
        {
            var isInterrupted = exception is OperationCanceledException && Volatile.Read(ref interrupted);
            var message = exception.Message;
            if (exception is OperationCanceledException)
            {
                message = (isInterrupted ? "The operation was cancelled." : string.Create(CultureInfo.InvariantCulture, $"The operation timed out after {timeout.TotalSeconds:0} seconds."))
                    + (command == "inspect" ? string.Empty : " A write may have reached GitHub; inspect again before you repeat it.");
            }

            WriteFailure(message);
            var summary = message.Split('\n')[0];
            if (isInterrupted) progress.Cancelled(summary, new { exitCode = 1, summary });
            else progress.Failed(summary, new { exitCode = 1, summary });
            return 1;
        }
        finally
        {
            Console.CancelKeyPress -= cancel;
        }
    }

    /// <summary>Reads every option before any work starts, so a mistake in the call is a usage error.</summary>
    private static Func<DeliverCommands, Task<DeliverResult>> Bind(string command, CommandArguments options)
    {
        var repository = options.Single("repository");
        if (repository is not null && !DeliverRules.IsRepository(repository)) throw new UsageException("--repository must be owner/repo.");
        if (command == "inspect")
        {
            var pullRequest = options.Single("pullrequest") is null ? (int?)null : options.Number("pullrequest", 0, 1, int.MaxValue);
            var baseName = options.Single("base");
            if (pullRequest is not null && baseName is not null) throw new UsageException("--base chooses the base of the current branch and does not apply to --pull-request.");
            return commands => FinishAsync(commands.InspectAsync(repository, pullRequest, baseName, options.Has("reviews")));
        }

        options.Required("pullrequest");
        // The default of gh can be another repository than the inspected one, such as a fork instead of its parent.
        options.Required("repository");
        var target = new DeliverTarget(repository!, options.Number("pullrequest", 0, 1, int.MaxValue), options.Required("expectedhead"));
        if (target.ExpectedHead.Length < 40 || !target.ExpectedHead.All(char.IsAsciiHexDigit)) throw new UsageException("--expected-head must be the full commit SHA.");
        if (command == "watch")
        {
            var request = new WatchRequest(target.ExpectedHead, ParseState(options.Single("since")), TimeSpan.FromSeconds(options.Number("intervalseconds", 60, 15, 900)),
                TimeSpan.FromSeconds(options.Number("timeoutseconds", 540, 30, 86400)), options.Has("awaitreview"));
            return commands => commands.WatchAsync(target.Repository, target.Number, request);
        }

        if (command == "retry")
        {
            var job = options.Single("job");
            var workflowRun = options.Single("run");
            if (job is null == workflowRun is null) throw new UsageException("retry needs either --job or --run.");
            var id = Id(job is null ? "run" : "job", job ?? workflowRun!);
            var maximum = options.Number("maxretries", 2, 1, 10);
            return commands => FinishAsync(commands.RetryAsync(target, job is null ? null : id, job is null ? id : null, maximum));
        }

        var thread = options.Required("thread");
        var lastComment = Id("last-comment", options.Required("lastcomment"));
        var version = options.Required("threadversion");
        if (command == "resolve") return commands => FinishAsync(commands.ResolveAsync(target, thread, lastComment, version));
        var bodyFile = options.Required("bodyfile");
        return commands => FinishAsync(commands.ReplyAsync(target, thread, lastComment, version, bodyFile));
    }

    private static async Task<DeliverResult> FinishAsync(Task<string> command) => new(await command, 0, "finished", IsCancelled: false);

    private static WatchState? ParseState(string? text)
    {
        try
        {
            return text is null ? null : WatchState.Parse(text);
        }
        catch (FormatException exception)
        {
            throw new UsageException(exception.Message);
        }
    }

    private static long Id(string name, string text) =>
        long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0 ? id : throw new UsageException($"--{name} must be the numeric GitHub id.");

    /// <summary>Some noninteractive hosts show stdout only, so a failure is visible on both streams.</summary>
    private static void WriteFailure(string message)
    {
        Console.Out.WriteLine($"ERROR: {message}");
        Console.Error.WriteLine(message);
    }
}

/// <param name="Output">The JSON for stdout.</param>
/// <param name="Summary">How the command ended, for the progress report.</param>
internal sealed record DeliverResult(string Output, int ExitCode, string Summary, bool IsCancelled);

/// <summary>The pull request that a write is for, and the head commit that the caller assessed.</summary>
internal sealed record DeliverTarget(string Repository, int Number, string ExpectedHead);
