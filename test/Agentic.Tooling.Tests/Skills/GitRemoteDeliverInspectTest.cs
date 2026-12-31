using System.Text.Json.Nodes;
using Codebelt.Extensions.Xunit;
using Xunit;
using static Agentic.Tooling.Tests.Skills.GitRemoteDeliverFixture;

namespace Agentic.Tooling.Tests.Skills;

/// <summary><c>git-remote-deliver inspect</c>: complete hosted evidence, and a gap wherever it is not complete.</summary>
[Trait("Category", "Integration")]
public sealed class GitRemoteDeliverInspectTest(ITestOutputHelper output) : Test(output)
{
    [Fact]
    public async Task Checks_ShouldBeReadFromEveryPageAndListOnlyWhatDidNotPass()
    {
        using var f = new GitRemoteDeliverFixture();
        f.Require("PR quality gate", "Never reported");
        f.Report(Head, [.. Enumerable.Range(1, 298).Select(index => Check($"test {index}", "success")), Check("build", null), Check("PR quality gate", "failure")]);

        var json = await f.InspectAsync();

        var checks = json["checks"]!.AsObject();
        Assert.Equal((300, 298, 1, 1), ((int)checks["total"]!, (int)checks["passed"]!, (int)checks["failed"]!, (int)checks["pending"]!));
        Assert.Equal(["PR quality gate", "build"], checks["not_passed"]!.AsArray().Select(check => (string)check!["name"]!).Order(StringComparer.Ordinal));
        Assert.All(checks["not_passed"]!.AsArray(), check => Assert.Equal((50, 51), ((long)check!["run_id"]!, (long)check["job_id"]!)));
        Assert.Equal(["Never reported=missing", "PR quality gate=failed"], Requirements(json));
        Assert.Empty(json["evidence_gaps"]!.AsArray());
    }

    [Fact]
    public async Task RequiredCheck_ShouldFollowTheTestMergeCommitWhereItWasReportedThere()
    {
        using var f = new GitRemoteDeliverFixture();
        f.Require("gate", "head only");
        f.Report(Head, Check("gate", "success"), Check("head only", "success"));
        f.Report(TestMerge, Check("gate", "failure"));

        var json = await f.InspectAsync();

        Assert.Equal(["gate=failed", "head only=passed"], Requirements(json));
        Assert.Equal(TestMerge, (string)json["pull_request"]!["test_merge_sha"]!);
        Assert.NotEqual((string)json["pull_request"]!["base_sha"]!, (string)json["pull_request"]!["base_tip_sha"]!);
    }

    [Fact]
    public async Task RequiredCheckOfAnApp_ShouldNotTrustOrHideACommitStatus()
    {
        using var f = new GitRemoteDeliverFixture();
        f.Require("both", "status only", "waiting");
        f.Report(Head, Check("both", "success"));
        f.GitHub["statuses"]![Head] = new JsonArray(
            new JsonObject { ["context"] = "both", ["state"] = "failure" },
            new JsonObject { ["context"] = "status only", ["state"] = "success" },
            new JsonObject { ["context"] = "waiting", ["state"] = "pending" });

        Assert.Equal(["both=failed", "status only=unverified", "waiting=pending"], Requirements(await f.InspectAsync()));

        f.GitHub["statuses"] = new JsonObject { [TestMerge] = new JsonArray(new JsonObject { ["context"] = "both", ["state"] = "failure" }) };
        Assert.Equal("test_merge", (string)(await f.InspectAsync())["required_checks"]![0]!["revision"]!);
    }

    [Fact]
    public async Task RequiredCheckOfOlderBranchProtection_ShouldCountLikeOneOfARuleset()
    {
        using var f = new GitRemoteDeliverFixture();
        f.Require("ruleset");
        f.GitHub["branch"]!["protection"] = new JsonObject
        {
            ["enabled"] = true,
            ["required_status_checks"] = new JsonObject
            {
                // GitHub lists every check in both properties, and only the newer one names the app.
                ["contexts"] = new JsonArray("bound", "other app", "legacy"),
                ["checks"] = new JsonArray(new JsonObject { ["context"] = "bound", ["app_id"] = 15368 }, new JsonObject { ["context"] = "other app", ["app_id"] = 99 }),
            },
        };
        f.Report(Head, Check("ruleset", "success"), Check("bound", "failure"), Check("other app", "success"), Check("legacy", "success"));

        Assert.Equal(["bound=failed", "legacy=passed", "other app=missing", "ruleset=passed"], Requirements(await f.InspectAsync()));
    }

    [Theory]
    [InlineData("gh: Not Found (HTTP 404)", "shows no pull request acme/widget#7 to this account")]
    [InlineData("gh: Bad Gateway (HTTP 502)", "acme/widget#7 could not be read")]
    public async Task UnreadablePullRequest_ShouldFailAndTellAbsenceFromAnOutage(string error, string reason)
    {
        using var f = new GitRemoteDeliverFixture();
        f.GitHub["errors"]!["repos/acme/widget/pulls/7"] = error;

        f.AssertRefused(await f.RunAsync("inspect", "--pull-request", "7"), reason);
    }

    [Fact]
    public async Task DeletedFork_ShouldLeavePushAccessUnknown()
    {
        using var f = new GitRemoteDeliverFixture();
        f.GitHub["pull_request"]!["head"]!["repo"] = null;

        var json = await f.InspectAsync();

        Assert.True((bool)json["pull_request"]!["is_fork"]!);
        Assert.Null(json["pull_request"]!["head_repository"]);
        Assert.Null(json["viewer"]!["can_push_head"]);
    }

    [Fact]
    public async Task MissingValidation_ShouldBeAGapUntilSomethingStarted()
    {
        using var f = new GitRemoteDeliverFixture();
        Assert.Contains(Gaps(await f.InspectAsync()), gap => gap.StartsWith("validation", StringComparison.Ordinal));

        f.AddRun(50, attempt: 1, status: "queued");
        f.AddRun(60, attempt: 1);
        var release = f.GitHub["runs"]![1]!;
        release["name"] = "Release";
        release["event"] = "push";
        release["head_branch"] = "v1.0.0";
        var json = await f.InspectAsync();

        Assert.Empty(Gaps(json));
        Assert.Equal(["CI pull_request"], json["workflow_runs"]!["started"]!.AsArray().Select(run => $"{run!["name"]} {run["event"]}"));
        Assert.Equal([null, "It was started by a push to 'v1.0.0'."], json["workflow_runs"]!["not_succeeded"]!.AsArray().Select(run => (string?)run!["not_this_pull_request"]));

        // GitHub names no pull request for a run of a fork, so with a sibling nothing shows that this one was validated.
        f.GitHub["runs"]![0]!["pull_requests"] = new JsonArray();
        // GitHub filters by owner and branch, so a repository of the same owner can appear with the same branch name.
        f.GitHub["open_pull_requests"] = GitRemoteDeliverFixture.CreatePullRequests((7, "acme/widget"), (8, "acme/widget-fork"), (9, "acme/widget"));
        var shared = await f.InspectAsync();
        Assert.Empty(shared["workflow_runs"]!["started"]!.AsArray());
        Assert.Equal([9], shared["pull_request"]!["same_head_pull_requests"]!.AsArray().Select(number => (int)number!));
    }

    [Fact]
    public async Task ReviewVersion_ShouldChangeWhenARemarkIsEditedAndNothingElse()
    {
        using var f = new GitRemoteDeliverFixture();
        f.GitHub["comments"] = new JsonArray(new JsonObject { ["id"] = 1, ["body"] = "Confidence Score: 4/5", ["updated_at"] = "2026-01-01T10:00:00Z" });
        var first = (string)(await f.InspectAsync())["review_version"]!;
        var same = (string)(await f.InspectAsync("--reviews"))["review_version"]!;
        // The same score again, for a newer commit.
        f.GitHub["comments"]![0]!["updated_at"] = "2026-01-01T11:00:00Z";
        var refreshed = (string)(await f.InspectAsync())["review_version"]!;
        f.GitHub["comments"]![0]!["body"] = "Confidence Score: 5/5";
        var edited = await f.InspectAsync();

        Assert.Equal(first, same);
        Assert.NotEqual(first, refreshed);
        Assert.NotEqual(refreshed, (string)edited["review_version"]!);
        Assert.Null(edited["comments"]);
    }

    [Fact]
    public async Task UnavailableEvidence_ShouldBeAGapAndNotAnAbsence()
    {
        using var f = new GitRemoteDeliverFixture();
        var known = await f.InspectAsync();
        Assert.Empty(known["required_checks"]!.AsArray());

        f.Report(Head, Check("build", "success"));
        f.GitHub["withheld"] = new JsonObject { ["check_runs"] = 40 };
        foreach (var path in new[] { "repos/acme/widget/rules/branches/main", "repos/acme/widget/branches/main", "graphql" }) f.GitHub["errors"]![path] = "gh: Resource not accessible (HTTP 403)";
        f.GitHub["pull_request"]!["mergeable"] = null;
        var json = await f.InspectAsync();

        Assert.Null(json["required_checks"]);
        Assert.Null(json["branch_rules"]);
        Assert.Null(json["review_threads"]);
        var gaps = Gaps(json);
        Assert.Contains(gaps, gap => gap.Contains("1 of 41", StringComparison.Ordinal));
        Assert.Contains(gaps, gap => gap.StartsWith("mergeability", StringComparison.Ordinal));
        Assert.Equal(3, gaps.Count(gap => gap.Contains("HTTP 403", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task UnreadableReviews_ShouldBeAGapAndLeaveNoReviewVersion()
    {
        using var f = new GitRemoteDeliverFixture();
        f.GitHub["errors"]!["repos/acme/widget/issues/7/comments"] = "gh: Bad Gateway (HTTP 502)";
        var json = await f.InspectAsync("--reviews");
        Assert.Null(json["comments"]);
        Assert.Null(json["review_version"]);
        Assert.Contains(Gaps(json), gap => gap.StartsWith("comments", StringComparison.Ordinal));

        f.GitHub["errors"] = new JsonObject();
        f.GitHub["threads"] = null;
        json = await f.InspectAsync("--reviews");
        Assert.Null(json["review_threads"]);
        Assert.Null(json["review_version"]);
        Assert.Contains("review threads: GitHub returned no listing.", Gaps(json));
    }

    [Fact]
    public async Task Reviews_ShouldTellAutomationFromPeopleAndFromTheAgentItself()
    {
        using var f = new GitRemoteDeliverFixture();
        f.AddThread("bot", Comment(1, "greptile-apps", "Bot"));
        f.AddThread("answered", Comment(2, "greptile-apps", "Bot"), Comment(3, "maintainer", "User", $"Because.\n\n{DeliverRules.ReplyMarker}"));
        f.AddThread("joined", Comment(4, "greptile-apps", "Bot"), Comment(5, "maintainer", "User", "We decided this last year."));
        f.AddThread("impostor", Comment(6, "greptile-apps", "Bot"), Comment(7, "stranger", "User", $"Fine.\n\n{DeliverRules.ReplyMarker}"));
        f.GitHub["comments"] = new JsonArray(new JsonObject { ["user"] = new JsonObject { ["login"] = "greptile-apps[bot]", ["type"] = "Bot" }, ["body"] = "Confidence Score: 4/5" });

        var json = await f.InspectAsync("--reviews");

        var threads = json["review_threads"]!["threads"]!.AsArray().ToDictionary(thread => (string)thread!["id"]!, thread => (string)thread!["participation"]!);
        Assert.Equal(new Dictionary<string, string> { ["bot"] = "automated", ["answered"] = "automated", ["joined"] = "person", ["impostor"] = "person" }, threads);
        Assert.Equal("Confidence Score: 4/5", (string)json["comments"]![0]!["body"]!);
        Assert.Null((await f.InspectAsync())["review_threads"]!["threads"]);
    }

    [Fact]
    public async Task Workspace_ShouldFindTheStateOfTheBranchWithoutChangingIt()
    {
        using var f = await GitRemotePrFixture.CreateAsync();
        f.Write("pending.txt", "not committed");
        var unpublished = (await f.InspectAsync()).Json;
        Assert.Null(unpublished["pull_request"]);
        Assert.Null(unpublished["workspace"]!["published_sha"]);
        Assert.Equal(1, (int)unpublished["workspace"]!["uncommitted_paths"]!);

        await f.GitAsync("push", "-q", "-u", "origin", "HEAD");
        await f.CommitAsync("Add pending work");
        var published = (await f.InspectAsync()).Json;
        Assert.Null(published["pull_request"]);
        Assert.Equal((0, 1), ((int)published["workspace"]!["uncommitted_paths"]!, (int)published["workspace"]!["unpushed_commits"]!));
        Assert.Empty(f.Writes);

        await f.PushFromAnotherCloneAsync("colleague.txt");
        var before = await RefsAsync(f);
        var diverged = (await f.InspectAsync()).Json["workspace"]!;
        Assert.Equal(before, await RefsAsync(f));
        Assert.False(File.Exists(Path.Combine(f.Repository, await f.GitAsync("rev-parse", "--git-path", "FETCH_HEAD"))));
        Assert.Null(diverged["unpushed_commits"]);
        Assert.Contains("diverged", (string)diverged["publication_issue"]!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Workspace_ShouldFindTheOpenPullRequestAndKeepItsMetadata()
    {
        using var f = await GitRemotePrFixture.CreateOpenAsync();
        // A pull request to another base than the default one is still the pull request of this branch.
        var pullRequest = f.PullRequest;
        pullRequest["base"]!["ref"] = "develop";
        f.PullRequest = pullRequest;
        var before = GitRemotePrFixture.Editorial(f);

        var json = (await f.InspectAsync()).Json;

        Assert.Equal((7, 0), ((int)json["pull_request"]!["number"]!, (int)json["workspace"]!["unpushed_commits"]!));
        Assert.Equal(before, GitRemotePrFixture.Editorial(f));
        Assert.Empty(f.Writes);
        Assert.Equal(("develop", true, false), ((string)json["workspace"]!["base"]!, (bool)json["workspace"]!["is_pull_request_head"]!, (bool)json["workspace"]!["is_protected_branch"]!));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Workspace_ShouldNameTheClosedPullRequestsOfTheBranch(bool merged)
    {
        using var f = await GitRemotePrFixture.CreateOpenAsync();
        Assert.Null((await f.InspectAsync()).Json["closed_pull_requests"]);
        var pullRequest = f.PullRequest;
        pullRequest["state"] = "closed";
        pullRequest["merged_at"] = merged ? "2026-01-01T10:00:00Z" : null;
        f.PullRequest = pullRequest;

        var json = (await f.InspectAsync()).Json;

        Assert.Null(json["pull_request"]);
        var closed = Assert.Single(json["closed_pull_requests"]!.AsArray())!;
        Assert.Equal((7, merged), ((int)closed["number"]!, (bool)closed["merged"]!));
    }

    [Fact]
    public async Task Workspace_ShouldAskForAChoiceBetweenSeveralOpenPullRequests()
    {
        using var f = await GitRemotePrFixture.CreateOpenAsync();
        f.Mark("second-pr");

        var json = (await f.InspectAsync()).Json;

        Assert.Null(json["pull_request"]);
        Assert.Contains("#7 to main, #8 to release/1.0", (string)json["workspace"]!["publication_issue"]!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Workspace_ShouldRefuseToPublishWhereNobodyExpectsIt()
    {
        using var f = await GitRemotePrFixture.CreateOpenAsync();
        string[] numbered = ["--repository", "acme/widget", "--pull-request", "7"];

        f.Mark("restricted-creation");
        Assert.True((bool)(await f.InspectAsync(numbered)).Json["workspace"]!["is_protected_branch"]!);
        f.Unmark("restricted-creation");

        // Another push URL matters once there is something to push. The same repository in another notation is fine.
        await f.GitAsync("config", "remote.origin.pushurl", "https://user:secret@github.com/other/widget.git");
        Assert.Null((await f.InspectAsync(numbered)).Json["workspace"]!["publication_issue"]);
        await f.AddGuideAsync();
        var redirected = (await f.InspectAsync(numbered)).Json["workspace"]!;
        Assert.True((bool)redirected["is_pull_request_head"]!);
        Assert.Contains("pushes to another location", (string)redirected["publication_issue"]!, StringComparison.Ordinal);
        Assert.DoesNotContain("secret", (string)redirected["publication_issue"]!, StringComparison.Ordinal);
        await f.GitAsync("config", "remote.origin.pushurl", "https://user:secret@github.com:443/acme/widget.git");
        Assert.Null((await f.InspectAsync(numbered)).Json["workspace"]!["publication_issue"]);
    }

    [Fact]
    public async Task RedirectedPushUrl_ShouldStopEveryPushAndNothingElse()
    {
        using var f = await GitRemotePrFixture.CreateOpenAsync();
        const string elsewhere = "https://github.com/other/widget.git";
        // Without tracking, a published branch is still pushed to set its upstream.
        await f.GitAsync("branch", "--unset-upstream");
        var approved = await f.PrepareAsync("approved");
        var id = (await f.PlanAsync(approved, push: true)).Json.Text("approval_id")!;
        await f.GitAsync("config", "remote.origin.pushurl", elsewhere);

        var executed = await f.ExecuteAsync(approved, id);
        var planned = await f.PlanAsync(await f.PrepareAsync("redirected"), allowFailure: true, push: true);

        foreach (var refused in new[] { executed, planned })
        {
            Assert.Equal(1, refused.Code);
            Assert.Contains("pushes to another location", refused.Stdout, StringComparison.Ordinal);
        }

        Assert.Empty(f.Writes);
        var edited = await f.PlanAndExecuteAsync(await f.PrepareAsync("title"), edit: "title", title: "Another title");
        Assert.Equal(0, edited.Code);
    }

    [Theory]
    [InlineData("https://github.com/acme/widget.git", "https://github.com/other/widget.git")]
    [InlineData("https://github.com/other/widget.git", "https://github.com/acme/widget.git")]
    [InlineData("gh:other/widget.git", "https://github.com/acme/widget.git")]
    public async Task SecondRemoteUrl_ShouldStopThePush(string first, string second)
    {
        // Git reads from the first URL and pushes to all of them.
        using var f = await GitRemotePrFixture.CreateOpenAsync();
        await f.AddGuideAsync();
        await f.GitAsync("config", "url.https://github.com/.insteadOf", "gh:");
        await f.GitAsync("config", "--unset-all", "remote.origin.url");
        await f.GitAsync("config", "--add", "remote.origin.url", first);
        await f.GitAsync("config", "--add", "remote.origin.url", second);

        var workspace = (await f.InspectAsync("--repository", "acme/widget", "--pull-request", "7")).Json["workspace"]!;

        Assert.Equal(first.Contains("acme", StringComparison.Ordinal) ? "acme/widget" : "other/widget", (string)workspace["head_repository"]!);
        if (first.Contains("acme", StringComparison.Ordinal))
        {
            Assert.Contains("pushes to another location", (string)workspace["publication_issue"]!, StringComparison.Ordinal);
            var planned = await f.PlanAsync(await f.PrepareAsync("two-urls"), allowFailure: true, push: true);
            Assert.Equal(1, planned.Code);
            Assert.Contains("pushes to another location", planned.Stdout, StringComparison.Ordinal);
        }
        else
        {
            Assert.False((bool)workspace["is_pull_request_head"]!);
        }

        Assert.Empty(f.Writes);
    }

    [Theory]
    [InlineData("https://github.com/moved/widget.git")]
    [InlineData("https://user:secret@github.com/other/widget.git")]
    [InlineData("ssh://git@github.com:22/other/widget.git")]
    public async Task Workspace_ShouldNameTheRepositoryThatGitReallyUses(string url)
    {
        using var f = await GitRemotePrFixture.CreateOpenAsync();
        await f.GitAsync("config", "url.https://github.com/other/.insteadOf", "https://github.com/moved/");
        await f.GitAsync("config", "remote.origin.url", url);

        var result = await f.InspectAsync("--repository", "acme/widget", "--pull-request", "7");

        Assert.Equal("other/widget", (string)result.Json["workspace"]!["head_repository"]!);
        Assert.False((bool)result.Json["workspace"]!["is_pull_request_head"]!);
        Assert.DoesNotContain("secret", result.Stdout, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NumberedPullRequest_ShouldKeepLocalFactsWhenTheRemoteDoesNotAnswer()
    {
        using var f = await GitRemotePrFixture.CreateOpenAsync();
        string[] numbered = ["--repository", "acme/widget", "--pull-request", "7"];
        var trace = Path.Combine(f.Root, "trace.txt");
        f.Write("pending.txt", "not committed");
        var branch = await f.GitAsync("branch", "--show-current");

        // GitHub's pull request can lag behind a push that Git already shows.
        f.Mark("bad-sha");
        var lagging = (await f.InspectAsync(numbered)).Json;
        Assert.Contains(Gaps(lagging), gap => gap.StartsWith("pull request head", StringComparison.Ordinal));

        // The right checkout whose remote gives no answer may hold commits that nobody has seen.
        await f.GitAsync("config", "--rename-section", $"url.{f.BareUrl}", $"url.{f.BareUrl}-gone");
        var silent = (await f.InspectAsync(numbered)).Json;
        Assert.True((bool)silent["workspace"]!["is_pull_request_head"]!);
        Assert.Contains(Gaps(silent), gap => gap.StartsWith("unpushed commits", StringComparison.Ordinal));
        await f.GitAsync("config", "--rename-section", $"url.{f.BareUrl}-gone", $"url.{f.BareUrl}");

        // Tracking that points elsewhere leaves open which branch this is, but not what it holds.
        await f.GitAsync("config", $"branch.{branch}.merge", "refs/heads/renamed");
        var stale = (await f.InspectAsync(numbered)).Json["workspace"]!;
        Assert.Null(stale["is_pull_request_head"]);
        Assert.Equal(1, (int)stale["uncommitted_paths"]!);
        Assert.Contains("does not match upstream", (string)stale["publication_issue"]!, StringComparison.Ordinal);

        // A checkout of another branch is told apart without asking its remote.
        await f.GitAsync("switch", "-q", "-c", "something-else");
        var other = await f.InspectWithEnvironmentAsync(new Dictionary<string, string> { ["GIT_TRACE"] = trace }, numbered);
        Assert.False((bool)other.Json["workspace"]!["is_pull_request_head"]!);
        Assert.DoesNotContain("ls-remote --heads", File.ReadAllText(trace), StringComparison.Ordinal);
    }

    [Fact]
    public async Task NumberedPullRequest_ShouldShowWhatThisCheckoutHoldsForIt()
    {
        using var f = await GitRemotePrFixture.CreateOpenAsync();
        await f.AddGuideAsync();
        f.Write("pending.txt", "not committed");

        var own = (await f.InspectAsync("--repository", "acme/widget", "--pull-request", "7")).Json["workspace"]!;
        Assert.Equal((true, 1, 1), ((bool)own["is_pull_request_head"]!, (int)own["unpushed_commits"]!, (int)own["uncommitted_paths"]!));

        f.Mark("protected-head");
        Assert.True((bool)(await f.InspectAsync()).Json["workspace"]!["is_protected_branch"]!);

        await f.GitAsync("switch", "-q", "-c", "something-else");
        var other = (await f.InspectAsync("--repository", "acme/widget", "--pull-request", "7")).Json;
        Assert.Equal((7, false), ((int)other["pull_request"]!["number"]!, (bool)other["workspace"]!["is_pull_request_head"]!));
        Assert.Null(other["workspace"]!["is_protected_branch"]);

        await f.GitAsync("switch", "-q", "--detach");
        var detached = (await f.InspectAsync("--repository", "acme/widget", "--pull-request", "7")).Json["workspace"]!;
        Assert.Null(detached["is_pull_request_head"]);
        Assert.Contains("Detached HEAD", (string)detached["publication_issue"]!, StringComparison.Ordinal);
    }

    private static async Task<string> RefsAsync(GitRemotePrFixture f) => await f.GitAsync("for-each-ref") + await f.GitAsync("count-objects", "-v");

    private static string[] Gaps(JsonObject json) => [.. json["evidence_gaps"]!.AsArray().Select(gap => (string)gap!)];

    private static IEnumerable<string> Requirements(JsonObject json) => json["required_checks"]!.AsArray().Select(check => $"{check!["context"]}={check["state"]}");
}
