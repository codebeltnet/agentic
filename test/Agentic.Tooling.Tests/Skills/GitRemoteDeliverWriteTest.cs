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
        f.GitHub["bot_answers"] = Comment(9500, "greptile-apps", "Bot", "A subclass can still pass null.");

        var replied = await f.ReplyAsync("T1", 1);
        var resolved = await f.ResolveAsync("T1", (long)replied.Json["last_comment"]!);

        Assert.Equal((long)replied.Json["reply"]!, (long)replied.Json["last_comment"]!);
        Assert.Equal(1, resolved.Code);
        Assert.Contains("ends with comment 9500", resolved.Stdout, StringComparison.Ordinal);
        Assert.Equal(["reply 1"], f.Writes);
    }

    [Fact]
    public async Task ReplyAndResolve_ShouldLeaveThreadsWithAPersonAlone()
    {
        using var f = new GitRemoteDeliverFixture();
        f.AddThread("person", Comment(1, "colleague", "User"));
        f.AddThread("joined", Comment(2, "greptile-apps", "Bot"), Comment(3, "maintainer", "User", "Keep this open."));
        f.AddThread("long", Comment(4, "greptile-apps", "Bot"));
        f.GitHub["threads"]![2]!["comments"]!["totalCount"] = 51;

        f.AssertRefused(await f.ReplyAsync("person", 1), "A person took part");
        f.AssertRefused(await f.ReplyAsync("joined", 3), "A person took part");
        f.AssertRefused(await f.ResolveAsync("joined", 3), "A person took part");
        f.AssertRefused(await f.ResolveAsync("long", 4), "A person took part");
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

    [Theory]
    [InlineData("retry --pull-request 7 --expected-head abc123 --job 1", "full commit SHA")]
    [InlineData("retry --pull-request 7 --job 1", "expectedhead")]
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
