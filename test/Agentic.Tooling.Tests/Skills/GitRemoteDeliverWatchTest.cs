using System.Diagnostics;
using System.Text.Json.Nodes;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests.Skills;

/// <summary><c>git-remote-deliver watch</c> as a process, against the fake GitHub. <see cref="DeliverWatchTest"/> covers what takes time.</summary>
[Trait("Category", "Integration")]
public sealed class GitRemoteDeliverWatchTest(ITestOutputHelper output) : Test(output)
{
    [Fact]
    public async Task Watch_ShouldReportAFailureAndShowThatItObserved()
    {
        using var f = new GitRemoteDeliverFixture();
        f.Report(GitRemoteDeliverFixture.Head, GitRemoteDeliverFixture.Check("build", "failure"), GitRemoteDeliverFixture.Check("lint", null));
        var progress = f.PathOf("progress.json");

        var result = await f.RunAsync(["watch", .. Target, "--progress-file", progress]);

        Assert.True(result.Code == 0, result.Stdout);
        Assert.Equal("check_failed", (string)result.Json["outcome"]!);
        Assert.Equal("failure", (string)result.Json["last_observation"]!["checks"]!["not_passed"]![0]!["conclusion"]!);
        Assert.Contains("| observation 1 at ", result.Stderr, StringComparison.Ordinal);
        Assert.Contains("check_failed", File.ReadAllText(progress), StringComparison.Ordinal);
        Assert.Empty(f.Writes);
    }

    [Fact]
    public async Task Watch_ShouldFindWhatHappenedAfterTheInspection()
    {
        using var f = new GitRemoteDeliverFixture();
        f.Report(GitRemoteDeliverFixture.Head, GitRemoteDeliverFixture.Check("build", null));
        f.AddThread("T1", GitRemoteDeliverFixture.Comment(1, "greptile-apps", "Bot"));
        var state = (string)(await f.InspectAsync())["watch_state"]!;
        f.GitHub["threads"]![0]!["comments"]!["nodes"]![0]!["body"] = "Finding, edited";

        var result = await f.RunAsync(["watch", .. Target, "--since", state]);

        Assert.Equal((0, "review_changed"), (result.Code, (string)result.Json["outcome"]!));
        Assert.NotEqual(state, (string)result.Json["watch_state"]!);
    }

    [Fact]
    public async Task FailedStart_ShouldOnlyBeReplacedByALaterRunOfTheSameWorkflow()
    {
        using var f = new GitRemoteDeliverFixture();
        f.Report(GitRemoteDeliverFixture.Head, GitRemoteDeliverFixture.Check("build", null));
        f.AddRun(50, attempt: 1);
        f.AddRun(60, attempt: 1);
        (f.GitHub["runs"]![0]!["conclusion"], f.GitHub["runs"]![1]!["conclusion"]) = ("startup_failure", "success");
        async Task<bool> IsSupersededAsync() => (bool)(await f.InspectAsync())["workflow_runs"]!["not_succeeded"]!.AsArray().Single(run => (long)run!["id"]! == 50)!["superseded"]!;

        Assert.True(await IsSupersededAsync());
        f.GitHub["runs"]![1]!["workflow_id"] = 2;
        Assert.False(await IsSupersededAsync());
        (f.GitHub["runs"]![0]!["workflow_id"], f.GitHub["runs"]![1]!["workflow_id"]) = (null, null);
        Assert.False(await IsSupersededAsync());
        Assert.Equal("check_failed", (string)(await f.RunAsync(["watch", .. Target])).Json["outcome"]!);
    }

    [Fact]
    public async Task UnreadableEvidence_ShouldFailTheWatchAndLeaveNoStateToContinueFrom()
    {
        using var f = new GitRemoteDeliverFixture();
        f.GitHub["errors"]!["graphql"] = "gh: Bad credentials (HTTP 401)";

        Assert.Null((await f.InspectAsync())["watch_state"]);
        var result = await f.RunAsync(["watch", .. Target]);

        Assert.Equal((1, "observation_failed"), (result.Code, (string)result.Json["outcome"]!));
        Assert.Null(result.Json["watch_state"]);
        Assert.DoesNotContain("observation 1 at", result.Stderr, StringComparison.Ordinal);
        Assert.StartsWith("[FAILED]", result.Stderr.TrimEnd().Split('\n')[^1], StringComparison.Ordinal);
    }

    [Fact]
    public async Task KilledWatch_ShouldLeaveNothingThatLooksLikeAResult()
    {
        using var f = new GitRemoteDeliverFixture();
        f.GitHub["hangs"] = true;
        var progress = f.PathOf("progress.json");
        var startInfo = f.CreateStartInfo(["watch", .. Target, "--progress-file", progress]);
        startInfo.RedirectStandardOutput = startInfo.RedirectStandardError = true;
        using var process = Process.Start(startInfo)!;
        var stdout = process.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
        var stderr = process.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
        for (var attempt = 0; attempt < 400 && !File.Exists(f.PathOf("hanging-pid")); attempt++) await Task.Delay(50, TestContext.Current.CancellationToken);

        process.Kill(entireProcessTree: true);
        await process.WaitForExitAsync(TestContext.Current.CancellationToken);

        Assert.NotEqual(0, process.ExitCode);
        Assert.Empty(await stdout);
        Assert.DoesNotContain("observation 1 at", await stderr, StringComparison.Ordinal);
        var snapshot = JsonNode.Parse(File.ReadAllText(progress))!;
        Assert.Equal("running", (string)snapshot["state"]!);
    }

    [Theory]
    [InlineData("--since seen", "--since must be the watch_state")]
    [InlineData("--interval-seconds 1", "interval")]
    [InlineData("--timeout-seconds 5", "timeout")]
    public async Task UsageErrors_ShouldBeRejectedBeforeAnyWork(string options, string reason)
    {
        using var f = new GitRemoteDeliverFixture();

        var result = await f.RunAsync(["watch", .. Target, .. options.Split(' ')]);

        f.AssertRefused(result, reason);
    }

    private static string[] Target => ["--repository", "acme/widget", "--pull-request", "7", "--expected-head", GitRemoteDeliverFixture.Head];
}
