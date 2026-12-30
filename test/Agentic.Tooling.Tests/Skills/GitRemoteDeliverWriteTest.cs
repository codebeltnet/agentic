using System.Text.Json.Nodes;
using Codebelt.Extensions.Xunit;
using Xunit;
using static Agentic.Tooling.Tests.Skills.GitRemoteDeliverFixture;

namespace Agentic.Tooling.Tests.Skills;

/// <summary><c>git-remote-deliver</c> writes: each one reaches only the target that was assessed, and at most once.</summary>
[Trait("Category", "Integration")]
public sealed class GitRemoteDeliverWriteTest(ITestOutputHelper output) : Test(output)
{
    [Fact]
    public async Task Retry_ShouldRerunTheFailedJobOnceAndThenReportTheActiveRun()
    {
        using var f = new GitRemoteDeliverFixture();
        f.AddRun(50, attempt: 1);
        f.AddJob(51, 50, 1, "Linux Debug", "cancelled", "2026-01-01T10:00:00Z");
        f.AddJob(52, 50, 1, "gate", "failure", "2026-01-01T10:16:00Z");

        var first = await f.RetryAsync("--job", "51");
        var second = await f.RetryAsync("--job", "51");

        Assert.True(first.Code == 0, first.Stdout);
        Assert.Equal(("retried", 2), (first.Json.Text("result"), (int)first.Json["attempt"]!));
        Assert.Equal((0, "run-active"), (second.Code, second.Json.Text("result")));
        Assert.Equal(["rerun job 51"], f.Writes);
    }

    [Fact]
    public async Task Retry_ShouldKeepTheAllowanceAcrossAttemptsAndRunsOfTheCommit()
    {
        using var f = new GitRemoteDeliverFixture();
        f.AddRun(40, attempt: 1);
        f.AddJob(41, 40, 1, "Linux Debug", "failure", "2026-01-01T08:00:00Z");
        f.AddRun(50, attempt: 2);
        f.AddJob(51, 50, 1, "Linux Debug", "timed_out", "2026-01-01T10:00:00Z");
        f.AddJob(53, 50, 1, "Windows", "failure", "2026-01-01T10:00:00Z");
        f.AddJob(61, 50, 2, "Linux Debug", "cancelled", "2026-01-01T11:00:00Z");
        // Listed again, not run again: this is still the first failure of the job.
        f.AddJob(63, 50, 2, "Windows", "failure", "2026-01-01T10:00:00Z");
        // Another commit has an allowance of its own.
        f.AddRun(30, attempt: 1, sha: new string('e', 40));
        f.AddJob(31, 30, 1, "Windows", "failure", "2025-12-31T08:00:00Z");

        f.AssertRefused(await f.RetryAsync("--job", "61"), "'Linux Debug' already failed 3 times");
        f.AssertRefused(await f.RetryAsync("--run", "50"), "'Linux Debug' already failed 3 times");
        var other = await f.RetryAsync("--job", "53");

        Assert.True(other.Code == 0, other.Stdout);
        Assert.Equal(1, (int)other.Json["jobs"]![0]!["failed_executions"]!);
        Assert.Equal(["rerun job 63"], f.Writes);
    }

    /// <summary>The limit is per job and commit. Telling causes apart stays with the caller, who gets the evidence and can raise it.</summary>
    [Fact]
    public async Task Retry_ShouldLimitTheJobWhateverTheCauseAndShowWhereEachExecutionEnded()
    {
        using var f = new GitRemoteDeliverFixture();
        f.AddRun(50, attempt: 3);
        f.AddJob(51, 50, 1, "Linux Debug", "cancelled", "2026-01-01T10:00:00Z", "Checkout");
        f.AddJob(61, 50, 2, "Linux Debug", "failure", "2026-01-01T11:00:00Z", "Checkout");
        f.AddJob(71, 50, 3, "Linux Debug", "failure", "2026-01-01T12:00:00Z", "Install .NET SDK");

        var refused = await f.RetryAsync("--job", "71");

        f.AssertRefused(refused, "'Linux Debug' already failed 3 times");
        Assert.Contains("job 61, attempt 2, failure in step 'Checkout'", refused.Stdout, StringComparison.Ordinal);
        Assert.Contains("job 71, attempt 3, failure in step 'Install .NET SDK'", refused.Stdout, StringComparison.Ordinal);
        Assert.Equal("retried", (await f.RetryAsync("--job", "71", "--max-retries", "3")).Json.Text("result"));
    }

    [Fact]
    public async Task Retry_ShouldCountJobsOfOneNameOncePerAttempt()
    {
        using var f = new GitRemoteDeliverFixture();
        f.AddRun(50, attempt: 2);
        f.AddJob(51, 50, 1, "build", "failure", "2026-01-01T10:00:00Z");
        f.AddJob(52, 50, 1, "build", "failure", "2026-01-01T10:00:05Z");
        f.AddJob(61, 50, 2, "build", "failure", "2026-01-01T11:00:00Z");
        f.AddJob(62, 50, 2, "build", "failure", "2026-01-01T11:00:05Z");

        var result = await f.RetryAsync("--run", "50");

        Assert.True(result.Code == 0, result.Stdout);
        Assert.Equal(2, (int)result.Json["jobs"]![0]!["failed_executions"]!);
    }

    [Fact]
    public async Task Retry_ShouldWaitForAnotherActiveRunOfTheWorkflow()
    {
        using var f = new GitRemoteDeliverFixture();
        f.AddRun(50, attempt: 1);
        f.AddJob(51, 50, 1, "build", "failure", "2026-01-01T10:00:00Z");
        f.AddRun(60, attempt: 1, status: "in_progress");

        var result = await f.RetryAsync("--job", "51");

        Assert.Equal(("run-active", 60), (result.Json.Text("result"), (int)result.Json["run_id"]!));
        Assert.Empty(f.Writes);
    }

    [Fact]
    public async Task Retry_ShouldNotTouchAnotherRevisionAnUnfinishedListingOrARecoveredJob()
    {
        using var f = new GitRemoteDeliverFixture();
        f.AddRun(30, attempt: 1, sha: new string('e', 40));
        f.AddJob(31, 30, 1, "build", "failure", "2026-01-01T08:00:00Z");
        f.AssertRefused(await f.RetryAsync("--job", "31"), "not the head");

        f.AddRun(50, attempt: 2);
        f.AddJob(51, 50, 1, "build", "failure", "2026-01-01T10:00:00Z");
        f.AddJob(61, 50, 2, "build", "success", "2026-01-01T11:00:00Z");
        Assert.Equal("not-failed", (await f.RetryAsync("--job", "51")).Json.Text("result"));

        f.GitHub["withheld"] = new JsonObject { ["jobs"] = 1 };
        f.AssertRefused(await f.RetryAsync("--job", "51"), "evidence is incomplete");
    }

    [Fact]
    public async Task Retry_ShouldAcceptThatAnotherAgentWasFasterButReportMissingPermission()
    {
        using var f = new GitRemoteDeliverFixture();
        f.AddRun(50, attempt: 1);
        f.AddJob(51, 50, 1, "build", "failure", "2026-01-01T10:00:00Z");
        f.GitHub["errors"]!["repos/acme/widget/actions/jobs/51/rerun"] = "gh: Must have admin rights to Repository. (HTTP 403)";
        f.AssertRefused(await f.RetryAsync("--job", "51"), "HTTP 403");

        f.GitHub["errors"] = new JsonObject();
        f.GitHub["rerun_race"] = true;
        var raced = await f.RetryAsync("--job", "51");

        Assert.Equal((0, "run-active"), (raced.Code, raced.Json.Text("result")));
    }

    [Fact]
    public async Task ReplyAndResolve_ShouldEachWriteOnce()
    {
        using var f = new GitRemoteDeliverFixture();
        f.AddThread("T1", Comment(1, "greptile-apps", "Bot"));

        var replied = await f.ReplyAsync("T1", 1);
        Assert.True(replied.Code == 0, replied.Stdout);
        // A session that lost its place repeats the call with the comment it last read, perhaps in other words.
        var repeated = await f.ReplyAsync("T1", 1, "The contract returns null, so this is intended.");
        Assert.Equal((0, "already-replied"), (repeated.Code, repeated.Json.Text("result")));

        var last = (long)replied.Json["last_comment"]!;
        Assert.Equal("resolved", (await f.ResolveAsync("T1", last)).Json.Text("result"));
        Assert.Equal("already-resolved", (await f.ResolveAsync("T1", last)).Json.Text("result"));
        Assert.Equal(["reply 1", "resolve T1"], f.Writes);
    }

    [Fact]
    public async Task Resolve_ShouldNotHideACommentThatArrivedRightAfterTheReply()
    {
        using var f = new GitRemoteDeliverFixture();
        f.AddThread("T1", Comment(1, "greptile-apps", "Bot"));
        f.GitHub["bot_answers"] = Comment(9_500_000_000, "greptile-apps", "Bot", "A subclass can still pass null.");

        var replied = await f.ReplyAsync("T1", 1);
        var resolved = await f.ResolveAsync("T1", (long)replied.Json["last_comment"]!);

        Assert.Equal((long)replied.Json["reply"]!, (long)replied.Json["last_comment"]!);
        Assert.Equal(1, resolved.Code);
        Assert.Contains("ends with comment 9500000000", resolved.Stdout, StringComparison.Ordinal);
        Assert.Equal(["reply 1"], f.Writes);
    }

    [Fact]
    public async Task ReplyAndResolve_ShouldLeaveThreadsWithAPersonAlone()
    {
        using var f = new GitRemoteDeliverFixture();
        f.AddThread("person", Comment(1, "colleague", "User"));
        f.AddThread("joined", Comment(2, "greptile-apps", "Bot"), Comment(3, "maintainer", "User", "Keep this open."));
        f.AddThread("long", Comment(4, "greptile-apps", "Bot"));
        f.GitHub["threads"]![2]!["comments"]!["totalCount"] = 101;

        f.AssertRefused(await f.ReplyAsync("person", 1), "A person took part");
        f.AssertRefused(await f.ReplyAsync("joined", 3), "A person took part");
        f.AssertRefused(await f.ResolveAsync("joined", 3), "A person took part");
        f.AssertRefused(await f.ResolveAsync("long", 4), "A person took part");
    }

    [Fact]
    public async Task Reply_ShouldWriteNothingWithoutTextPermissionOrAnOpenThread()
    {
        using var f = new GitRemoteDeliverFixture();
        f.AddThread("T1", Comment(1, "greptile-apps", "Bot"));
        f.AssertRefused(await f.ReplyAsync("T1", 1, " \n"), "The reply is empty");

        f.GitHub["threads"]![0]!["viewerCanReply"] = false;
        f.AssertRefused(await f.ReplyAsync("T1", 1), "may not reply");

        f.GitHub["threads"]![0]!["isResolved"] = true;
        Assert.Equal("already-resolved", (await f.ReplyAsync("T1", 1)).Json.Text("result"));
        Assert.Empty(f.Writes);
    }

    [Fact]
    public async Task Writes_ShouldStopWhenTheAssessedStateChanged()
    {
        using var f = new GitRemoteDeliverFixture();
        f.AddThread("T1", Comment(1, "greptile-apps", "Bot"), Comment(2, "greptile-apps", "Bot", "New information"));
        f.AssertRefused(await f.ReplyAsync("T1", 1), "ends with comment 2");
        f.AssertRefused(await f.ResolveAsync("T1", 1), "ends with comment 2");
        f.AssertRefused(await f.ResolveAsync("T9", 1), "no review thread T9");

        f.GitHub["threads"]![0]!["viewerCanResolve"] = false;
        f.AssertRefused(await f.ResolveAsync("T1", 2), "may not resolve");

        f.GitHub["pull_request"]!["head"]!["sha"] = new string('f', 40);
        f.AssertRefused(await f.ResolveAsync("T1", 2), "moved from");
        f.AssertRefused(await f.RetryAsync("--run", "50"), "moved from");

        f.GitHub["pull_request"]!["state"] = "closed";
        f.AssertRefused(await f.ReplyAsync("T1", 2), "not open");
    }

    [Fact]
    public async Task Writes_ShouldStopWhenTheHeadMovesWhileTheEvidenceIsRead()
    {
        using var f = new GitRemoteDeliverFixture();
        f.AddThread("T1", Comment(1, "greptile-apps", "Bot"));
        f.AddRun(50, attempt: 1);
        f.AddJob(51, 50, 1, "build", "failure", "2026-01-01T10:00:00Z");
        var original = f.GitHub["pull_request"]!.DeepClone();
        var moved = original.DeepClone().AsObject();
        moved["head"]!["sha"] = new string('f', 40);

        foreach (var write in new Func<Task<PrToolResult>>[] { () => f.RetryAsync("--job", "51"), () => f.ReplyAsync("T1", 1), () => f.ResolveAsync("T1", 1) })
        {
            f.GitHub["pull_request"] = original.DeepClone();
            f.Race("repos/acme/widget/pulls/7", 1, new JsonObject { ["pull_request"] = moved.DeepClone() });
            f.AssertRefused(await write(), "moved from");
        }
    }

    [Fact]
    public async Task Retry_ShouldNotRepeatARerunThatAlreadyEndedWhileTheEvidenceWasRead()
    {
        using var f = new GitRemoteDeliverFixture();
        f.AddRun(50, attempt: 1);
        f.AddJob(51, 50, 1, "build", "failure", "2026-01-01T10:00:00Z");
        var runs = f.GitHub["runs"]!.DeepClone().AsArray();
        runs[0]!["run_attempt"] = 2;
        f.Race("repos/acme/widget/actions/runs/50", 1, new JsonObject { ["runs"] = runs });

        var result = await f.RetryAsync("--run", "50");

        Assert.Equal((0, "run-active", 2), (result.Code, result.Json.Text("result"), (int)result.Json["attempt"]!));
        Assert.Empty(f.Writes);
    }

    [Fact]
    public async Task Retry_ShouldRefuseARunThatDoesNotProvablyValidateThePullRequest()
    {
        using var f = new GitRemoteDeliverFixture();
        f.AddRun(50, attempt: 1);
        f.AddJob(51, 50, 1, "publish", "failure", "2026-01-01T10:00:00Z");
        var run = f.GitHub["runs"]![0]!.AsObject();

        // A second pull request with the same head commit, and the release of a tag on it.
        run["pull_requests"] = PullRequests(8);
        f.AssertRefused(await f.RetryAsync("--run", "50"), "belongs to pull request #8");
        run = f.GitHub["runs"]![0]!.AsObject();
        run["event"] = "push";
        run["head_branch"] = "v1.0.0";
        f.AssertRefused(await f.RetryAsync("--job", "51"), "push to 'v1.0.0'");

        // GitHub reports a tag by its name only, like a branch.
        run = f.GitHub["runs"]![0]!.AsObject();
        run["head_branch"] = "feature";
        f.GitHub["tags"] = new JsonObject { ["feature"] = new JsonObject() };
        f.AssertRefused(await f.RetryAsync("--job", "51"), "also a tag");

        // An outage is not proof that there is no such tag.
        f.GitHub["errors"]!["repos/acme/widget/git/ref/tags/feature"] = "gh: Bad Gateway (HTTP 502)";
        f.AssertRefused(await f.RetryAsync("--job", "51"), "did not say whether 'feature' is also a tag");

        // GitHub names no pull request for a fork, so a sibling with the same head leaves it open.
        run = f.GitHub["runs"]![0]!.AsObject();
        run["event"] = "pull_request";
        run["pull_requests"] = new JsonArray();
        f.GitHub["errors"] = new JsonObject { ["repos/acme/widget/pulls"] = "gh: Bad Gateway (HTTP 502)" };
        f.AssertRefused(await f.RetryAsync("--job", "51"), "did not say whether another pull request has the same head branch");
        f.GitHub["errors"] = new JsonObject();
        f.GitHub["open_pull_requests"] = GitRemoteDeliverFixture.CreatePullRequests((7, "acme/widget"), (9, "acme/widget"));
        f.AssertRefused(await f.RetryAsync("--job", "51"), "may belong to #9");

        f.GitHub["open_pull_requests"] = GitRemoteDeliverFixture.CreatePullRequests((7, "acme/widget"), (8, "acme/widget-fork"));
        Assert.Equal("retried", (await f.RetryAsync("--job", "51")).Json.Text("result"));
    }

    [Fact]
    public async Task Retry_ShouldKeepJobsOfOneNameApart()
    {
        using var f = new GitRemoteDeliverFixture();
        f.AddRun(50, attempt: 2);
        f.AddJob(41, 50, 1, "build", "failure", "2026-01-01T09:00:00Z");
        f.AddJob(51, 50, 2, "build", "success", "2026-01-01T10:00:00Z");
        f.AddJob(52, 50, 2, "build", "failure", "2026-01-01T10:00:00Z");
        f.AddJob(53, 50, 2, "build", "failure", "2026-01-01T10:00:00Z");

        Assert.Equal("not-failed", (await f.RetryAsync("--job", "51")).Json.Text("result"));
        f.AssertRefused(await f.RetryAsync("--job", "41"), "52, 53");
        await f.RetryAsync("--job", "53");

        Assert.Equal(["rerun job 53"], f.Writes);
    }

    [Fact]
    public async Task Retry_ShouldCountTheLimitOfJobsThatGitHubWouldRerunToo()
    {
        using var f = new GitRemoteDeliverFixture();
        f.AddRun(50, attempt: 3);
        foreach (var attempt in new[] { 1, 2, 3 })
        {
            f.AddJob(attempt * 10, 50, attempt, "build", attempt == 3 ? "cancelled" : "success", $"2026-01-01T1{attempt}:00:00Z");
            f.AddJob((attempt * 10) + 1, 50, attempt, "gate", "failure", $"2026-01-01T1{attempt}:05:00Z");
        }

        var refused = await f.RetryAsync("--job", "30");

        f.AssertRefused(refused, "'gate' already failed 3 times");
        Assert.Contains("may depend on 'build'", refused.Stdout, StringComparison.Ordinal);
        f.AssertRefused(await f.RetryAsync("--run", "50"), "'gate' already failed 3 times");
    }

    [Theory]
    [InlineData("--job", "41")]
    [InlineData("--run", "50")]
    public async Task Retry_ShouldCountTheLimitOfADependentThatPassedLast(string option, string id)
    {
        using var f = new GitRemoteDeliverFixture();
        f.AddRun(50, attempt: 4);
        foreach (var attempt in new[] { 1, 2, 3, 4 })
        {
            f.AddJob((attempt * 10) + 1, 50, attempt, "build", attempt == 4 ? "failure" : "success", $"2026-01-01T1{attempt}:00:00Z");
            f.AddJob((attempt * 10) + 2, 50, attempt, "gate", attempt == 4 ? "success" : "failure", $"2026-01-01T1{attempt}:05:00Z");
        }

        f.AssertRefused(await f.RetryAsync(option, id), "'gate' already failed 3 times");
    }

    [Fact]
    public async Task AcceptedWrite_ShouldNotLookLikeAFailureWithoutEffect()
    {
        using var f = new GitRemoteDeliverFixture();
        f.AddThread("T1", Comment(1, "greptile-apps", "Bot"));
        f.AddThread("T2", Comment(2, "greptile-apps", "Bot"));
        f.AddRun(50, attempt: 1);
        f.AddJob(51, 50, 1, "build", "failure", "2026-01-01T10:00:00Z");
        const string outage = "gh: Bad Gateway (HTTP 502)";
        f.GitHub["after_write"] = new JsonObject { ["errors"] = new JsonObject { ["graphql"] = outage, ["repos/acme/widget/actions/runs/50"] = outage } };

        foreach (var write in new Func<Task<PrToolResult>>[] { () => f.ReplyAsync("T1", 1), () => f.ResolveAsync("T2", 2), () => f.RetryAsync("--job", "51") })
        {
            f.GitHub["errors"] = new JsonObject();
            var result = await write();
            Assert.Equal(1, result.Code);
            Assert.Contains("GitHub accepted", result.Stdout, StringComparison.Ordinal);
            Assert.Contains("HTTP 502", result.Stdout, StringComparison.Ordinal);
        }

        Assert.Equal(["reply 1", "resolve T2", "rerun job 51"], f.Writes);
        f.GitHub["errors"] = new JsonObject { ["repos/acme/widget/pulls/7/comments/2/replies"] = outage };
        f.GitHub["threads"]![1]!["isResolved"] = false;
        Assert.Contains("unknown whether GitHub applied", (await f.ReplyAsync("T2", 2)).Stdout, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Retry_ShouldSayWhenALostAnswerLeavesItsEffectOpen(bool isRunUnreadable)
    {
        using var f = new GitRemoteDeliverFixture();
        f.AddRun(50, attempt: 1);
        f.AddJob(51, 50, 1, "build", "failure", "2026-01-01T10:00:00Z");
        const string outage = "gh: Bad Gateway (HTTP 502)";
        var errors = new JsonObject { ["repos/acme/widget/actions/jobs/51/rerun"] = outage };
        f.GitHub["errors"] = errors;
        if (isRunUnreadable)
        {
            var later = errors.DeepClone();
            later["repos/acme/widget/actions/runs/50"] = outage;
            f.Race("repos/acme/widget/actions/runs/50", 2, new JsonObject { ["errors"] = later });
        }

        f.AssertRefused(await f.RetryAsync("--job", "51"), "unknown whether GitHub applied the retry");
    }

    [Fact]
    public async Task Retry_ShouldNotWaitForOrCountTheRunsOfAnotherPullRequest()
    {
        using var f = new GitRemoteDeliverFixture();
        f.AddRun(50, attempt: 1);
        f.AddJob(51, 50, 1, "build", "failure", "2026-01-01T10:00:00Z");
        f.AddRun(60, attempt: 1, status: "waiting");
        f.AddRun(70, attempt: 3);
        foreach (var attempt in new[] { 1, 2, 3 }) f.AddJob(70 + attempt, 70, attempt, "build", "failure", $"2026-01-01T0{attempt}:00:00Z");
        foreach (var index in new[] { 1, 2 }) f.GitHub["runs"]![index]!["pull_requests"] = PullRequests(8);

        var result = await f.RetryAsync("--job", "51");

        Assert.Equal("retried", result.Json.Text("result"));
        Assert.Equal(1, (int)result.Json["jobs"]![0]!["failed_executions"]!);
    }

    [Fact]
    public async Task ReplyAndResolve_ShouldRefuseAnEditedFinding()
    {
        using var f = new GitRemoteDeliverFixture();
        f.AddThread("T1", Comment(1, "greptile-apps", "Bot"));
        var assessed = f.Version("T1", 1);
        f.GitHub["threads"]![0]!["comments"]!["nodes"]![0]!["body"] = "Another finding";
        f.AssertRefused(await f.ReplyAsync("T1", 1, version: assessed), "edited");
        f.AssertRefused(await f.ResolveAsync("T1", 1, assessed), "edited");

        var replied = (await f.ReplyAsync("T1", 1)).Json;
        f.GitHub["threads"]![0]!["comments"]!["nodes"]![0]!["body"] = "Edited after the reply";
        var resolved = await f.ResolveAsync("T1", (long)replied["last_comment"]!, (string)replied["version"]!);

        Assert.Contains("edited", resolved.Stdout, StringComparison.Ordinal);
        Assert.Equal(["reply 1"], f.Writes);
    }

    [Fact]
    public async Task Reply_ShouldAnswerAgainAfterAnAnswerForAnEarlierCommit()
    {
        using var f = new GitRemoteDeliverFixture();
        var earlier = DeliverRules.CreateReplyMarker(new string('e', 40));
        f.AddThread("T1", Comment(1, "greptile-apps", "Bot"), Comment(2, "maintainer", "User", $"Intended.\n\n{earlier}"));

        // The caller that only knows the finding has not seen the earlier answer.
        f.AssertRefused(await f.ReplyAsync("T1", 1), "ends with comment 2");
        var replied = await f.ReplyAsync("T1", 2, "Fixed in this commit.");
        var repeated = await f.ReplyAsync("T1", (long)replied.Json["last_comment"]!, "Fixed in this commit.");

        Assert.Equal(("replied", "already-replied"), (replied.Json.Text("result"), repeated.Json.Text("result")));
        Assert.Equal(["reply 1"], f.Writes);
    }

    [Fact]
    public async Task Reply_ShouldNotPassOverAFindingThatSomebodyElseAnswered()
    {
        using var f = new GitRemoteDeliverFixture();
        f.AddThread("T1", Comment(1, "greptile-apps", "Bot"), Comment(2, "greptile-apps", "Bot", "Another case"), Comment(3, "maintainer", "User", $"Because.\n\n{DeliverRules.CreateReplyMarker(Head)}"));

        f.AssertRefused(await f.ReplyAsync("T1", 1), "ends with comment 3");
    }

    [Fact]
    public async Task Reply_ShouldRefuseAThreadThatIsTooLongToVerify()
    {
        using var f = new GitRemoteDeliverFixture();
        f.AddThread("full", [.. Enumerable.Range(1, 100).Select(id => Comment(id, "greptile-apps", "Bot"))]);
        f.AddThread("long", [.. Enumerable.Range(201, 99).Select(id => Comment(id, "greptile-apps", "Bot"))]);

        f.AssertRefused(await f.ReplyAsync("full", 100), "could not be verified");
        Assert.Equal("replied", (await f.ReplyAsync("long", 299)).Json.Text("result"));
    }

    [Theory]
    [InlineData("retry --repository acme/widget --pull-request 7 --expected-head abc123 --job 1", "full commit SHA")]
    [InlineData("retry --repository acme/widget --pull-request 7 --job 1", "expectedhead")]
    [InlineData("retry --pull-request 7 --expected-head abc123 --job 1", "repository")]
    [InlineData("retry --repository acme/widget --pull-request 7 --expected-head aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", "either --job or --run")]
    [InlineData("retry --repository acme/widget --pull-request 7 --expected-head aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa --job 1 --run 2", "either --job or --run")]
    [InlineData("retry --repository acme/widget --pull-request 7 --expected-head aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa --job 0", "--job must be the numeric GitHub id")]
    [InlineData("merge --repository acme/widget --pull-request 7", "Unknown command 'merge'")]
    [InlineData("inspect --repository ../secrets", "owner/repo")]
    [InlineData("inspect --pull-request 7 --base main", "--base")]
    public async Task UsageErrors_ShouldBeRejectedBeforeAnyWork(string line, string reason)
    {
        using var f = new GitRemoteDeliverFixture();
        var result = await f.RunAsync(line.Split(' '));

        f.AssertRefused(result, reason);
        Assert.DoesNotContain("[START]", result.Stderr, StringComparison.Ordinal);
    }
}
