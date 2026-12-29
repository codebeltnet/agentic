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
        var gaps = json["evidence_gaps"]!.AsArray().Select(gap => (string)gap!).ToArray();
        Assert.Contains(gaps, gap => gap.Contains("1 of 41", StringComparison.Ordinal));
        Assert.Contains(gaps, gap => gap.StartsWith("mergeability", StringComparison.Ordinal));
        Assert.Equal(3, gaps.Count(gap => gap.Contains("HTTP 403", StringComparison.Ordinal)));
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
        var diverged = (await f.InspectAsync()).Json["workspace"]!;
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
    }

    private static IEnumerable<string> Requirements(JsonObject json) => json["required_checks"]!.AsArray().Select(check => $"{check!["context"]}={check["state"]}");
}
