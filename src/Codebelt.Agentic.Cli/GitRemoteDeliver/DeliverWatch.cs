using System.Globalization;
using System.Text.Json.Nodes;
using static Codebelt.Agentic.Cli.GitRemoteProtect.ProtectRules;

namespace Codebelt.Agentic.Cli.GitRemoteDeliver;

/// <param name="ExpectedHead">The head commit that the caller assessed.</param>
/// <param name="Since">What the caller has seen, or <see langword="null"/> to report everything that is outstanding.</param>
/// <param name="Limit">How long to observe before the caller gets its turn back.</param>
/// <param name="AwaitsReview">Keeps observing after the checks ended until a review or comment changes.</param>
internal sealed record WatchRequest(string ExpectedHead, WatchState? Since, TimeSpan Interval, TimeSpan Limit, bool AwaitsReview);

/// <summary>
/// Observes one pull request until something needs the caller, the validation is complete or the time is up. An observation counts
/// only when all of its evidence was read, so a failed one is retried and finally reported, and never taken for an unchanged state.
/// </summary>
/// <param name="observe">Reads the hosted state once, and throws when any of it is missing.</param>
/// <param name="report">Takes one line for each observation, which is how a caller verifies that the watch works.</param>
internal sealed class DeliverWatch(Func<CancellationToken, Task<JsonObject>> observe, Action<string> report, Func<DateTimeOffset> now, Func<TimeSpan, CancellationToken, Task> wait)
{
    public const int DeadlineExitCode = 2;

    /// <summary>How many observations may fail in a row. With <see cref="GetRetryDelay"/> that bridges an outage of about two minutes.</summary>
    public const int FailureLimit = 6;

    /// <summary>A hanging request must not silence the watch.</summary>
    private static readonly TimeSpan ObservationLimit = TimeSpan.FromMinutes(2);

    /// <summary>The last observation starts this long before the deadline, so a state is never older than it has to be.</summary>
    private static readonly TimeSpan Reserve = TimeSpan.FromSeconds(20);

    private static readonly string[] Reported = ["repository", "observed_at", "pull_request", "checks", "required_checks", "workflow_runs", "review_threads", "review_version", "evidence_gaps"];

    private readonly List<string> reasons = [];
    private JsonObject? last;
    private WatchState? seen;
    private string? lastError;
    private int observations;
    private int failures;

    public async Task<DeliverResult> RunAsync(WatchRequest request, CancellationToken token)
    {
        var started = now();
        var deadline = started + request.Limit;
        seen = request.Since;
        try
        {
            var failedInARow = 0;
            var wasSettled = false;
            while (true)
            {
                TimeSpan delay;
                if (await TryObserveAsync(request, deadline, token) is { } observation)
                {
                    failedInARow = 0;
                    if (Judge(request, observation, wasSettled) is { } outcome) return Finish(outcome, started);
                    wasSettled = WatchState.GetPending(observation).Length == 0;
                    // A second look tells complete validation from workflows that have not started yet.
                    delay = wasSettled && !request.AwaitsReview ? TimeSpan.FromSeconds(Math.Min(30, request.Interval.TotalSeconds)) : request.Interval;
                }
                else
                {
                    failures++;
                    failedInARow++;
                    delay = GetRetryDelay(failedInARow, request.Interval);
                    var isFinal = failedInARow == FailureLimit || DeliverRules.IsPermanentFailure(lastError!);
                    report($"observation FAILED ({failedInARow} in a row): {lastError!.Split('\n')[0]} {(isFinal ? "Giving up." : $"Next attempt in {delay.TotalSeconds:0} s.")}");
                    if (isFinal) return Finish(WatchOutcome.ObservationFailed, started);
                }

                var remaining = deadline - Reserve - now();
                if (remaining <= TimeSpan.Zero) return Finish(failedInARow > 0 ? WatchOutcome.ObservationFailed : WatchOutcome.DeadlineReached, started);
                await wait(delay < remaining ? delay : remaining, token);
            }
        }
        // A child that was stopped can fail in its own way first.
        catch (Exception) when (token.IsCancellationRequested)
        {
            return Finish(WatchOutcome.Cancelled, started);
        }
    }

    private static TimeSpan GetRetryDelay(int failed, TimeSpan interval) => TimeSpan.FromSeconds(Math.Min(interval.TotalSeconds, 5 * Math.Pow(2, failed - 1)));

    /// <summary>Whether the pull request left the state that the caller assessed. That ends a watch, whatever else could be read.</summary>
    public static bool HasEnded(JsonObject observation, string expectedHead) =>
        Text(observation["pull_request"]?["state"]) != "open" || Text(observation["pull_request"]?["head_sha"]) != expectedHead;

    private async Task<JsonObject?> TryObserveAsync(WatchRequest request, DateTimeOffset deadline, CancellationToken token)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        var remaining = deadline - now();
        limit.CancelAfter(remaining < ObservationLimit ? remaining : ObservationLimit);
        try
        {
            var observation = await observe(limit.Token);
            // Reading the evidence is part of the observation: what cannot be evaluated was not observed.
            var line = Describe(observation);
            if (!HasEnded(observation, request.ExpectedHead)) _ = WatchState.Parse(Text(observation["watch_state"]) ?? throw new InvalidOperationException("The observation holds no comparable state."));
            _ = (WatchState.GetProblems(observation), WatchState.GetPending(observation));
            observations++;
            last = observation;
            lastError = null;
            report($"observation {observations} at {Text(observation["observed_at"])}: {line}");
            return observation;
        }
        catch (Exception exception) when (!token.IsCancellationRequested)
        {
            lastError = exception is OperationCanceledException ? "GitHub did not answer in time." : exception.Message;
            return null;
        }
    }

    private static string Describe(JsonObject observation)
    {
        var (pullRequest, checks) = (observation["pull_request"]!, observation["checks"]!);
        return string.Create(CultureInfo.InvariantCulture, $"#{pullRequest["number"]!.GetValue<int>()} is {Text(pullRequest["state"])} at {Text(pullRequest["head_sha"])![..7]}, {checks[DeliverRules.Passed]!.GetValue<int>()} passed, {checks[DeliverRules.Failed]!.GetValue<int>()} failed, {checks[DeliverRules.Pending]!.GetValue<int>()} pending, {Int(observation["review_threads"]?["unresolved_automated"])?.ToString(CultureInfo.InvariantCulture) ?? "an unknown number of"} open automated threads");
    }

    /// <summary>The outcome that this observation ends the watch with, or <see langword="null"/> to go on.</summary>
    private string? Judge(WatchRequest request, JsonObject observation, bool wasSettled)
    {
        var pullRequest = observation["pull_request"]!;
        var head = Text(pullRequest["head_sha"]);
        if (Text(pullRequest["state"]) != "open") return End(WatchOutcome.Closed, Flag(pullRequest["merged"]) ? "The pull request was merged." : "The pull request was closed.");
        if (head != request.ExpectedHead) return End(WatchOutcome.HeadChanged, $"The head moved from {request.ExpectedHead} to {head}.");

        var current = WatchState.Parse(Text(observation["watch_state"])!);
        var problems = WatchState.GetProblems(observation);
        var isSettled = WatchState.GetPending(observation).Length == 0;
        var news = problems.Where(problem => seen?.Problems.Contains(problem.Id) != true).ToArray();
        reasons.AddRange(news.Select(problem => problem.Text));
        var outcome = news.FirstOrDefault()?.Outcome;

        if (seen is null ? HasOpenThreads(observation) : seen.Review != current.Review || current.Open.Except(seen.Open).Any())
        {
            reasons.Add(seen is null ? "Review threads are open." : "A review, a finding or a remark of a person is new, was edited or was reopened.");
            outcome ??= WatchOutcome.ReviewChanged;
        }

        // Bots edit their summaries all the time. While checks run, that alone is no reason to wake the caller, but it is not lost.
        var hasNewNotes = seen is not null && seen.Notes != current.Notes;
        if (outcome is null && isSettled && (wasSettled || request.AwaitsReview))
        {
            if (request.AwaitsReview) outcome = hasNewNotes ? WatchOutcome.ReviewChanged : null;
            else if (problems.Length == 0)
            {
                outcome = WatchOutcome.Completed;
                reasons.AddRange((observation["evidence_gaps"] as JsonArray ?? []).Select(Text).OfType<string>().Where(gap => gap.Contains(HostedState.BaseBranch, StringComparison.Ordinal))
                    .Select(gap => $"A required check that never started would not show, because GitHub does not let this account read the {gap}"));
            }
            else
            {
                outcome = problems[0].Outcome;
                reasons.AddRange(problems.Select(problem => $"{problem.Text} That was known, and nothing is running anymore."));
            }

            if (outcome is not null && hasNewNotes) reasons.Add("A comment of a bot is new or was edited, such as a summary with a score.");
            // The first look is what later ones are compared with, also when it ends nothing.
            if (outcome is not null || seen is null) seen = current;
            return outcome;
        }

        // Notes that were not reported stay unseen, also across a deadline.
        if (outcome is not null || seen is null) seen = current with { Notes = seen?.Notes ?? current.Notes };
        return outcome;

        string End(string result, string reason)
        {
            reasons.Add(reason);
            // What was seen of another state says nothing about this one, so the caller has to inspect.
            seen = null;
            return result;
        }
    }

    private static bool HasOpenThreads(JsonObject observation) => Int(observation["review_threads"]?["unresolved_automated"]) > 0 || Int(observation["review_threads"]?["unresolved_with_person"]) > 0;

    private DeliverResult Finish(string outcome, DateTimeOffset started)
    {
        var result = new JsonObject
        {
            ["schema"] = "codebeltnet/git-remote-deliver/watch/1",
            ["outcome"] = outcome,
            ["reasons"] = new JsonArray([.. reasons.Select(reason => (JsonNode)reason)]),
            ["watch_state"] = seen?.ToString(),
            ["pending"] = last is null ? null : new JsonArray([.. WatchState.GetPending(last).Select(item => (JsonNode)item)]),
            ["started_at"] = Format(started),
            ["ended_at"] = Format(now()),
            ["observations"] = observations,
            ["failed_observations"] = failures,
            ["last_error"] = lastError,
        };
        var state = new JsonObject();
        if (last is not null) foreach (var name in Reported) state[name] = last[name]?.DeepClone();
        result["last_observation"] = last is null ? null : state;
        var code = outcome switch
        {
            WatchOutcome.ObservationFailed or WatchOutcome.Cancelled => 1,
            WatchOutcome.DeadlineReached => DeadlineExitCode,
            _ => 0,
        };
        return new(result.ToJsonString(Compact), code, lastError is null ? outcome : $"{outcome}: {lastError.Split('\n')[0]}", outcome == WatchOutcome.Cancelled);
    }

    private static string Format(DateTimeOffset time) => time.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
}
