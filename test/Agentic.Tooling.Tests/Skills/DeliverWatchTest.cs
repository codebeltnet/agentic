using System.Globalization;
using System.Text.Json.Nodes;
using Codebelt.Agentic.Cli.GitRemoteDeliver;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests.Skills;

/// <summary>How <c>git-remote-deliver watch</c> turns a sequence of observations into one outcome, on a clock that never really waits.</summary>
public sealed class DeliverWatchTest(ITestOutputHelper output) : Test(output)
{
    private static readonly string Head = new('a', 40);

    [Fact]
    public async Task FirstObservation_ShouldHappenAtOnceAndProveThatTheWatchWorks()
    {
        var timeline = new Timeline(new Hosted { Pending = ["build"] }, new Hosted { Failed = ["build"] });

        var result = await timeline.WatchAsync();

        Assert.All(["observation 1 at 2026-01-01T00:00:00Z", "#7", Head[..7], "1 passed", "0 failed", "1 pending"], fact => Assert.Contains(fact, timeline.Reports[0], StringComparison.Ordinal));
        Assert.Equal((WatchOutcome.CheckFailed, 0), (Outcome(result), result.ExitCode));
        Assert.Contains("build", Json(result)["reasons"]!.ToJsonString(), StringComparison.Ordinal);
        Assert.Equal(TimeSpan.FromSeconds(60), timeline.Elapsed);
    }

    [Fact]
    public async Task OutstandingWork_ShouldEndAWatchThatKnowsNothingAtTheFirstLook()
    {
        foreach (var (hosted, outcome) in new[]
        {
            (new Hosted { Failed = ["build"], Pending = ["lint"] }, WatchOutcome.CheckFailed),
            (new Hosted { Pending = ["build"], Threads = [("T1", "Finding")] }, WatchOutcome.ReviewChanged),
            (new Hosted { Pending = ["build"], Mergeable = false }, WatchOutcome.MergeConflict),
            (new Hosted { Pending = ["build"], State = "closed" }, WatchOutcome.Closed),
            (new Hosted { Pending = ["build"], Head = new('b', 40) }, WatchOutcome.HeadChanged),
            (new Hosted { StartupFailure = true }, WatchOutcome.CheckFailed),
        })
        {
            var timeline = new Timeline(hosted);
            Assert.Equal(outcome, Outcome(await timeline.WatchAsync()));
            Assert.Equal(TimeSpan.Zero, timeline.Elapsed);
        }
    }

    [Fact]
    public async Task Since_ShouldReportOnlyWhatTheCallerHasNotSeen()
    {
        var assessed = new Hosted { Failed = ["build"], Pending = ["lint"], Threads = [("T1", "Finding")] };
        var quiet = new Timeline(assessed);
        Assert.Equal(WatchOutcome.DeadlineReached, Outcome(await quiet.WatchAsync(since: assessed)));

        // What happened between the inspection and the start of the watch is still news.
        foreach (var (changed, outcome) in new[]
        {
            (assessed with { Failed = ["build", "lint"], Pending = ["docs"] }, WatchOutcome.CheckFailed),
            (assessed with { Threads = [("T1", "Finding, now worse")] }, WatchOutcome.ReviewChanged),
            (assessed with { Threads = [("T1", "Finding"), ("T2", "Another")] }, WatchOutcome.ReviewChanged),
            (assessed with { PersonComment = "Please wait." }, WatchOutcome.ReviewChanged),
            (assessed with { PersonComment = "Please wait.", PersonLogin = "maintainer" }, WatchOutcome.ReviewChanged),
            (assessed with { UnreadComments = 101 }, WatchOutcome.ReviewChanged),
            (assessed with { CancelledRun = 8 }, WatchOutcome.CheckFailed),
            (assessed with { Mergeable = false }, WatchOutcome.MergeConflict),
        })
        {
            var timeline = new Timeline(changed);
            Assert.Equal(outcome, Outcome(await timeline.WatchAsync(since: assessed)));
            Assert.Equal(TimeSpan.Zero, timeline.Elapsed);
        }
    }

    [Fact]
    public async Task ReopenedThread_ShouldBeReportedAndAResolvedOneNot()
    {
        var open = new Hosted { Pending = ["build"], Threads = [("T1", "Finding")] };
        var resolved = open with { IsResolved = true };

        Assert.Equal(WatchOutcome.DeadlineReached, Outcome(await new Timeline(resolved).WatchAsync(since: open)));
        Assert.Equal(WatchOutcome.ReviewChanged, Outcome(await new Timeline(open).WatchAsync(since: resolved)));
    }

    [Fact]
    public async Task CancelledRun_ShouldCountOnlyWhenNothingElseShowsOrReplacesIt()
    {
        Assert.Equal(WatchOutcome.CheckFailed, Outcome(await new Timeline(new Hosted { CancelledRun = 8 }).WatchAsync()));
        Assert.Equal(WatchOutcome.Completed, Outcome(await new Timeline(new Hosted { CancelledRun = 8, IsSuperseded = true }).WatchAsync()));

        // The failed check of the run was seen already, so the end of its run is no second failure.
        var seen = new Hosted { Failed = ["build"], Pending = ["lint"], FailedRun = 8 };
        Assert.Equal(WatchOutcome.DeadlineReached, Outcome(await new Timeline(seen with { CancelledRun = 8 }).WatchAsync(since: seen)));
    }

    [Fact]
    public async Task IncompleteEvidence_ShouldNotHideThatThePullRequestMovedOn()
    {
        JsonObject Unreadable(Hosted hosted)
        {
            var observation = hosted.Observe();
            (observation["watch_state"], observation["review_threads"], observation["workflow_runs"]) = (null, null, null);
            return observation;
        }

        Assert.Equal(WatchOutcome.Closed, Outcome(await new Timeline(() => Unreadable(new Hosted { State = "closed" })).WatchAsync()));
        Assert.Equal(WatchOutcome.HeadChanged, Outcome(await new Timeline(() => Unreadable(new Hosted { Head = new('b', 40) })).WatchAsync()));
        Assert.Equal(WatchOutcome.ObservationFailed, Outcome(await new Timeline(() => Unreadable(new Hosted())).WatchAsync()));
    }

    [Fact]
    public async Task UnreadableRequirements_ShouldBeNamedWithTheCompletedChecks()
    {
        var result = Json(await new Timeline(new Hosted { Gap = $"rules {HostedState.BaseBranch}: Resource not accessible (HTTP 403)" }).WatchAsync());

        Assert.Equal(WatchOutcome.Completed, (string)result["outcome"]!);
        Assert.Contains($"rules {HostedState.BaseBranch}: Resource not accessible (HTTP 403)", result["reasons"]!.ToJsonString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task SeveralChangesAtOnce_ShouldAllBeNamed()
    {
        var timeline = new Timeline(new Hosted { Failed = ["build"], Pending = ["lint"], Threads = [("T1", "Finding")] });

        var result = Json(await timeline.WatchAsync(since: new Hosted { Pending = ["build", "lint"] }));

        Assert.Equal(2, result["reasons"]!.AsArray().Count);
    }

    [Fact]
    public async Task AnswersOfTheAgent_ShouldNotWakeIt()
    {
        var assessed = new Hosted { Pending = ["build"], Threads = [("T1", "Finding")] };
        var timeline = new Timeline(assessed with { AgentReply = true });

        Assert.Equal(WatchOutcome.DeadlineReached, Outcome(await timeline.WatchAsync(since: assessed)));
    }

    [Fact]
    public async Task BotSummary_ShouldWaitForTheChecksAndSurviveADeadline()
    {
        var assessed = new Hosted { Pending = ["build"], Summary = "Score 3/5" };
        var edited = assessed with { Summary = "Score 5/5" };

        var first = Json(await new Timeline(edited).WatchAsync(since: assessed));

        Assert.Equal(WatchOutcome.DeadlineReached, (string)first["outcome"]!);
        Assert.Equal(assessed.WatchState, (string)first["watch_state"]!);
        var second = Json(await new Timeline(edited with { Pending = [] }).WatchAsync((string)first["watch_state"]!));
        Assert.Equal(WatchOutcome.Completed, (string)second["outcome"]!);
        Assert.Contains("score", second["reasons"]!.ToJsonString(), StringComparison.Ordinal);
        Assert.Equal(edited.WatchState, (string)second["watch_state"]!);
    }

    [Fact]
    public async Task AwaitReview_ShouldGoOnAfterTheChecksEnded()
    {
        var done = new Hosted { Summary = "Score 3/5" };

        var timeline = new Timeline(done, done, done, done with { Summary = "Score 5/5" });
        Assert.Equal(WatchOutcome.ReviewChanged, Outcome(await timeline.WatchAsync(since: done, awaitsReview: true)));
        Assert.Equal(WatchOutcome.DeadlineReached, Outcome(await new Timeline(done).WatchAsync(since: done, awaitsReview: true)));

        // Without --since, the first look is what counts as seen.
        Assert.Equal(WatchOutcome.ReviewChanged, Outcome(await new Timeline(done, done, done with { Summary = "Score 5/5" }).WatchAsync(awaitsReview: true)));
        Assert.Equal(done.WatchState, (string)Json(await new Timeline(done).WatchAsync(awaitsReview: true))["watch_state"]!);
    }

    [Fact]
    public async Task RegressionOfACorrection_ShouldStartAnotherRoundOnItsOwnHead()
    {
        var second = new string('b', 40);
        var published = new Hosted { Pending = ["build"], AgentReply = true, Summary = "Score 3/5" };
        var passed = published with { Pending = [], Passed = 2 };
        var found = passed with { Threads = [("T1", "The last commit breaks a consumer.")], Summary = "Score 4/5" };

        // The first correction looks successful, and only the review that follows says otherwise.
        Assert.Equal(WatchOutcome.Completed, Outcome(await new Timeline(published, passed).WatchAsync(since: published)));
        Assert.Equal(WatchOutcome.ReviewChanged, Outcome(await new Timeline(passed, passed, found).WatchAsync(since: passed, awaitsReview: true)));

        // The next correction has a head of its own. A watch of the previous one ends, and leaves no state to go on from.
        var corrected = found with { Head = second, Threads = [], Pending = ["build"], Passed = 1 };
        var outdated = await new Timeline(corrected).WatchAsync(since: found);
        Assert.Equal(WatchOutcome.HeadChanged, Outcome(outdated));
        Assert.Null(Json(outdated)["watch_state"]);
        var ready = corrected with { Pending = [], Passed = 2 };
        Assert.Equal(WatchOutcome.Completed, Outcome(await new Timeline(corrected, ready) { ExpectedHead = second }.WatchAsync(since: corrected)));
        Assert.Equal(WatchOutcome.ReviewChanged, Outcome(await new Timeline(ready, ready with { Summary = "Score 5/5" }) { ExpectedHead = second }.WatchAsync(since: ready, awaitsReview: true)));
    }

    [Fact]
    public async Task DelayedStart_ShouldNotPassForCompleteValidation()
    {
        // Nothing yet, then one quick status, then the workflow that matters.
        var timeline = new Timeline(new Hosted { Passed = 0 }, new Hosted(), new Hosted { RunStatus = "queued" }, new Hosted { RunStatus = "in_progress", Pending = ["build"] }, new Hosted { Passed = 2 });
        var result = await timeline.WatchAsync();
        Assert.Equal((WatchOutcome.Completed, 0), (Outcome(result), result.ExitCode));
        Assert.Equal(6, (int)Json(result)["observations"]!);

        var missing = Json(await new Timeline(new Hosted { MissingRequirement = "gate" }).WatchAsync());
        Assert.Equal(WatchOutcome.DeadlineReached, (string)missing["outcome"]!);
        Assert.Contains("gate", missing["pending"]!.ToJsonString(), StringComparison.Ordinal);
        Assert.Equal(WatchOutcome.DeadlineReached, Outcome(await new Timeline(new Hosted { Passed = 0 }).WatchAsync()));
    }

    [Fact]
    public async Task KnownFailure_ShouldNeverEndAsCompleted()
    {
        var failed = new Hosted { Failed = ["build"] };

        var result = Json(await new Timeline(failed).WatchAsync(since: failed));

        Assert.Equal(WatchOutcome.CheckFailed, (string)result["outcome"]!);
        Assert.Contains("build", result["reasons"]!.ToJsonString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Rerun_ShouldBeFollowedToItsOwnResult()
    {
        var failed = new Hosted { Failed = ["build"] };
        var again = new Timeline(failed with { Failed = [], Pending = ["build"] }, failed with { Execution = 2 });
        Assert.Equal(WatchOutcome.CheckFailed, Outcome(await again.WatchAsync(since: failed)));

        var recovered = new Timeline(failed with { Failed = [], Pending = ["build"] }, new Hosted());
        Assert.Equal(WatchOutcome.Completed, Outcome(await recovered.WatchAsync(since: failed)));
    }

    [Fact]
    public async Task Deadline_ShouldReturnTheTurnWithoutLosingAnything()
    {
        var running = new Hosted { Pending = ["build"] };
        var timeline = new Timeline(running);

        var result = await timeline.WatchAsync();

        var json = Json(result);
        Assert.Equal((WatchOutcome.DeadlineReached, DeliverWatch.DeadlineExitCode), (Outcome(result), result.ExitCode));
        Assert.True(timeline.Elapsed < TimeSpan.FromSeconds(540), $"{timeline.Elapsed}");
        Assert.InRange((int)json["observations"]!, 9, 10);
        Assert.Contains("build", json["pending"]!.ToJsonString(), StringComparison.Ordinal);
        // The failure happens while nobody watches.
        var resumed = await new Timeline(new Hosted { Failed = ["build"] }).WatchAsync((string)json["watch_state"]!);
        Assert.Equal(WatchOutcome.CheckFailed, Outcome(resumed));
    }

    [Fact]
    public async Task TemporaryOutage_ShouldBeBridgedAndCounted()
    {
        var timeline = new Timeline(new Hosted { Pending = ["build"] }, Outage("HTTP 502"), Outage("API rate limit exceeded (HTTP 403)"), new Hosted { Failed = ["build"] });

        var result = Json(await timeline.WatchAsync());

        Assert.Equal((WatchOutcome.CheckFailed, 2), ((string)result["outcome"]!, (int)result["failed_observations"]!));
        Assert.Equal(TimeSpan.FromSeconds(60 + 5 + 10), timeline.Elapsed);
        Assert.Null(result["last_error"]);
        Assert.Equal(2, timeline.Reports.Count(line => line.StartsWith("observation FAILED", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task RepeatedFailures_ShouldEndTheWatchLoudlyAndNeverAsUnchanged()
    {
        // The incident of pull request 69: every reading arrived, and none could be evaluated.
        var unreadable = new Timeline(() => new JsonObject { ["pull_request"] = "?" });
        var evaluation = await unreadable.WatchAsync();
        Assert.Equal((WatchOutcome.ObservationFailed, 1), (Outcome(evaluation), evaluation.ExitCode));
        Assert.Equal((0, DeliverWatch.FailureLimit), ((int)Json(evaluation)["observations"]!, (int)Json(evaluation)["failed_observations"]!));
        Assert.Null(Json(evaluation)["last_observation"]);
        Assert.True(unreadable.Elapsed < TimeSpan.FromMinutes(3));
        Assert.DoesNotContain(unreadable.Reports, line => line.StartsWith("observation 1", StringComparison.Ordinal));

        var known = new Hosted { Pending = ["build"] };
        var interrupted = Json(await new Timeline(known, Outage("HTTP 503")).WatchAsync());
        Assert.Equal(WatchOutcome.ObservationFailed, (string)interrupted["outcome"]!);
        Assert.Contains("HTTP 503", (string)interrupted["last_error"]!, StringComparison.Ordinal);
        Assert.Equal(known.WatchState, (string)interrupted["watch_state"]!);
        Assert.Equal(Head, (string)interrupted["last_observation"]!["pull_request"]!["head_sha"]!);
    }

    [Theory]
    [InlineData("GitHub shows no pull request acme/widget#7 to this account.")]
    [InlineData("gh: Bad credentials (HTTP 401)")]
    [InlineData("Required command 'gh' is unavailable. Install it and retry.")]
    public async Task PermanentFailure_ShouldEndTheFirstObservation(string error)
    {
        var timeline = new Timeline(Outage(error));

        var result = await timeline.WatchAsync();

        Assert.Equal((WatchOutcome.ObservationFailed, 1), (Outcome(result), result.ExitCode));
        Assert.Equal(TimeSpan.Zero, timeline.Elapsed);
    }

    [Fact]
    public async Task HangingRequest_ShouldCountAsAFailedObservation()
    {
        var timeline = new Timeline(new Hosted { Pending = ["build"] }, new Func<JsonObject>(() => throw new OperationCanceledException()), new Hosted { Failed = ["build"] });

        var result = Json(await timeline.WatchAsync());

        Assert.Equal((WatchOutcome.CheckFailed, 1), ((string)result["outcome"]!, (int)result["failed_observations"]!));
    }

    [Fact]
    public async Task Cancellation_ShouldKeepTheLastVerifiedState()
    {
        using var stop = new CancellationTokenSource();
        var running = new Hosted { Pending = ["build"] };
        var timeline = new Timeline(running) { OnWait = stop.Cancel, Token = stop.Token };

        var result = await timeline.WatchAsync();

        Assert.Equal((WatchOutcome.Cancelled, 1, true), (Outcome(result), result.ExitCode, result.IsCancelled));
        Assert.Equal(running.WatchState, (string)Json(result)["watch_state"]!);
    }

    [Theory]
    [InlineData("")]
    [InlineData("seen")]
    [InlineData("0123456789abcdef.0123456789abcdef.zz")]
    public void Since_ShouldOnlyAcceptAWatchState(string text) => Assert.Throws<FormatException>(() => WatchState.Parse(text));

    private static Func<JsonObject> Outage(string error) => () => throw new InvalidOperationException(error);

    private static JsonObject Json(DeliverResult result) => JsonNode.Parse(result.Output)!.AsObject();

    private static string Outcome(DeliverResult result) => (string)Json(result)["outcome"]!;

    /// <summary>Plays one step for each observation and repeats the last one. Waiting only moves the clock.</summary>
    private sealed class Timeline(params Func<JsonObject>[] steps)
    {
        private static readonly DateTimeOffset Start = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        private DateTimeOffset now = Start;
        private int index;

        public List<string> Reports { get; } = [];

        public TimeSpan Elapsed => now - Start;

        public string ExpectedHead { get; init; } = Head;

        public Action? OnWait { get; init; }

        public CancellationToken Token { get; init; } = TestContext.Current.CancellationToken;

        public Task<DeliverResult> WatchAsync(Hosted? since = null, bool awaitsReview = false) => WatchAsync(since?.WatchState, awaitsReview);

        public Task<DeliverResult> WatchAsync(string? since, bool awaitsReview = false) =>
            new DeliverWatch(_ => Task.FromResult(Next()), Reports.Add, () => now, (delay, cancellation) =>
            {
                OnWait?.Invoke();
                cancellation.ThrowIfCancellationRequested();
                now += delay;
                return Task.CompletedTask;
            }).RunAsync(new(ExpectedHead, since is null ? null : WatchState.Parse(since), TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(540), awaitsReview), Token);

        private JsonObject Next()
        {
            var observation = steps[Math.Min(index++, steps.Length - 1)]();
            observation["observed_at"] = now.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
            return observation;
        }
    }

    /// <summary>The hosted state of a pull request, in the form in which <c>inspect</c> returns it.</summary>
    private sealed record Hosted
    {
        public string State { get; init; } = "open";

        public string Head { get; init; } = DeliverWatchTest.Head;

        public bool? Mergeable { get; init; } = true;

        public int Passed { get; init; } = 1;

        public string[] Pending { get; init; } = [];

        public string[] Failed { get; init; } = [];

        public int Execution { get; init; } = 1;

        public string? RunStatus { get; init; }

        public bool StartupFailure { get; init; }

        public string? MissingRequirement { get; init; }

        public (string Id, string Body)[] Threads { get; init; } = [];

        public bool AgentReply { get; init; }

        public string? Summary { get; init; }

        public string? PersonComment { get; init; }

        public string PersonLogin { get; init; } = "colleague";

        public int? UnreadComments { get; init; }

        public bool IsResolved { get; init; }

        public int? CancelledRun { get; init; }

        public bool IsSuperseded { get; init; }

        public int? FailedRun { get; init; }

        public string? Gap { get; init; }

        public string WatchState => (string)Observe()["watch_state"]!;

        public static implicit operator Func<JsonObject>(Hosted hosted) => hosted.Observe;

        public JsonObject Observe()
        {
            JsonObject[] threads = [.. Threads.Select((thread, index) => new JsonObject
            {
                ["id"] = thread.Id,
                ["isResolved"] = IsResolved,
                ["comments"] = new JsonObject
                {
                    ["totalCount"] = UnreadComments,
                    ["nodes"] = new JsonArray(
                    [
                        GitRemoteDeliverFixture.Comment(index + 1, "greptile-apps", "Bot", thread.Body),
                        .. AgentReply ? [GitRemoteDeliverFixture.Comment(index + 100, "maintainer", "User", $"Fixed.\n\n{DeliverRules.CreateReplyMarker(Head)}")] : Array.Empty<JsonNode>(),
                    ]),
                },
            })];
            // GitHub wraps a reply in an empty review of the same account.
            JsonObject[] reviews = AgentReply ? [new() { ["id"] = 900, ["state"] = "COMMENTED", ["body"] = "" }] : [];
            JsonObject[] comments =
            [
                .. Summary is null ? [] : new[] { new JsonObject { ["id"] = 500, ["body"] = Summary, ["user"] = new JsonObject { ["login"] = "greptile-apps[bot]", ["type"] = "Bot" } } },
                .. PersonComment is null ? [] : new[] { new JsonObject { ["id"] = 501, ["body"] = PersonComment, ["user"] = new JsonObject { ["login"] = PersonLogin, ["type"] = "User" } } },
            ];
            JsonObject[] runs =
            [
                .. RunStatus is null ? [] : new[] { Run(50, RunStatus, null) },
                .. StartupFailure ? new[] { Run(51, "completed", "startup_failure") } : [],
                .. CancelledRun is { } cancelled ? new[] { Run(cancelled, "completed", "cancelled") } : [],
            ];
            var observation = new JsonObject
            {
                ["pull_request"] = new JsonObject { ["number"] = 7, ["state"] = State, ["head_sha"] = Head, ["mergeable"] = Mergeable },
                ["checks"] = new JsonObject
                {
                    ["total"] = Passed + Pending.Length + Failed.Length,
                    ["passed"] = Passed,
                    ["failed"] = Failed.Length,
                    ["pending"] = Pending.Length,
                    ["not_passed"] = new JsonArray([.. Pending.Select(name => Check(name, "pending", null)), .. Failed.Select(name => Check(name, "failed", "failure"))]),
                },
                ["required_checks"] = MissingRequirement is null ? new JsonArray() : new JsonArray(new JsonObject { ["context"] = MissingRequirement, ["state"] = "missing" }),
                ["workflow_runs"] = new JsonObject { ["not_succeeded"] = new JsonArray([.. runs]) },
                ["review_threads"] = new JsonObject { ["unresolved_automated"] = IsResolved ? 0 : Threads.Length, ["unresolved_with_person"] = 0 },
                ["evidence_gaps"] = Gap is null ? new JsonArray() : new JsonArray(Gap),
            };
            observation["watch_state"] = Codebelt.Agentic.Cli.GitRemoteDeliver.WatchState.Create(observation, threads, reviews, comments, "maintainer").ToString();
            return observation;
        }

        private JsonNode Check(string name, string state, string? conclusion) => new JsonObject { ["name"] = name, ["state"] = state, ["conclusion"] = conclusion, ["revision"] = "head", ["job_id"] = Execution, ["run_id"] = FailedRun };

        private JsonObject Run(int id, string status, string? conclusion) => new() { ["superseded"] = IsSuperseded, ["id"] = id, ["name"] = "CI", ["status"] = status, ["conclusion"] = conclusion, ["attempt"] = 1, ["not_this_pull_request"] = null };
    }
}
