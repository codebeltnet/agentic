using System.Text.Json.Nodes;
using Codebelt.Agentic.Cli.GitRemoteDeliver;
using Codebelt.Agentic.Cli.GitRemotePr;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests.Skills;

/// <summary>What <c>git-remote-deliver</c> concludes from GitHub's answers, tested without a process.</summary>
public sealed class GitRemoteDeliverRulesTest : Test
{
    private const string Head = "4f1c2a9be07d35c68a1f0e4d7b92c3a5f6e81d04";

    public GitRemoteDeliverRulesTest(ITestOutputHelper output) : base(output)
    {
    }

    [Theory]
    [InlineData("", null, "missing", null)]
    [InlineData("run:1:passed:head", 1L, "passed", "head")]
    [InlineData("run:2:passed:head", 1L, "missing", null)]
    [InlineData("status:0:passed:head", 1L, "unverified", "head")]
    [InlineData("status:0:passed:head", null, "passed", "head")]
    [InlineData("status:0:passed:head", -1L, "passed", "head")]
    [InlineData("run:1:passed:head status:0:failed:head", 1L, "failed", "head")]
    [InlineData("run:1:passed:head status:0:failed:test_merge", 1L, "failed", "test_merge")]
    [InlineData("run:1:failed:head run:1:passed:test_merge", 1L, "passed", "test_merge")]
    [InlineData("run:1:passed:head run:1:pending:head", 1L, "pending", "head")]
    public void ToRequirement_ShouldLetTheLeastFavorableRelevantCheckDecide(string checks, long? app, string state, string? revision)
    {
        var requirement = DeliverRules.ToRequirement("gate", app, checks.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(check => check.Split(':')).Select(parts => new JsonObject
        {
            ["name"] = "gate",
            ["kind"] = parts[0] == "status" ? "status" : "check_run",
            ["app_id"] = parts[0] == "status" ? null : long.Parse(parts[1], System.Globalization.CultureInfo.InvariantCulture),
            ["state"] = parts[2],
            ["revision"] = parts[3],
        }));

        Assert.Equal((state, revision), ((string?)requirement["state"], (string?)requirement["revision"]));
    }

    [Theory]
    [InlineData("pull_request", "feature", "acme/widget", 7, true)]
    [InlineData("pull_request", "feature", "acme/widget", 8, false)]
    [InlineData("pull_request", "feature", "acme/widget", null, true)]
    [InlineData("pull_request", "other", "acme/widget", null, false)]
    [InlineData("pull_request", "refs/pull/7/merge", "acme/widget", null, true)]
    [InlineData("pull_request", "refs/pull/8/merge", "acme/widget", null, false)]
    [InlineData("push", "feature", "acme/widget", null, true)]
    [InlineData("push", "feature", "fork/widget", null, false)]
    [InlineData("push", "v1.0.0", "acme/widget", null, false)]
    [InlineData("release", "feature", "acme/widget", null, false)]
    [InlineData("workflow_dispatch", "feature", "acme/widget", null, false)]
    public void GetForeignOrigin_ShouldAcceptOnlyRunsOfThePullRequest(string trigger, string branch, string repository, int? pullRequest, bool isOwn)
    {
        var run = Run(trigger, branch, pullRequest);
        run["head_repository"] = new JsonObject { ["full_name"] = repository };

        Assert.Equal(isOwn, DeliverRules.GetForeignOrigin(run, "acme/widget", 7, "feature", "acme/widget") is null);
    }

    [Fact]
    public void GetSharedOrigin_ShouldOnlyDoubtARunThatNamesNoPullRequest()
    {
        var unnamed = Run("pull_request", "feature", null);

        Assert.Null(DeliverRules.GetSharedOrigin(unnamed, []));
        Assert.Contains("#9", DeliverRules.GetSharedOrigin(unnamed, [9]), StringComparison.Ordinal);
        Assert.NotNull(DeliverRules.GetSharedOrigin(unnamed, null));
        Assert.Null(DeliverRules.GetSharedOrigin(Run("pull_request", "feature", 7), [9]));
        Assert.Null(DeliverRules.GetSharedOrigin(Run("push", "feature", null), [9]));
    }

    [Fact]
    public void FailedExecutions_ShouldCountEachExecutionOnce()
    {
        JsonObject[] history =
        [
            Job(1, "build", "failure", "10:00", "10:01"),
            Job(2, "build", "failure", "10:00", "10:01"), // Listed again in an attempt that did not rerun it.
            Job(3, "build", "cancelled", "12:00", "12:01"),
            Job(3, "build", "timed_out", "12:02", "12:03"), // A second job of that name in the same attempt.
            Job(4, "build", "success", "13:00", "13:01"),
            Job(4, "test", "failure", "13:00", "13:01"),
        ];

        Assert.Equal(["10:00", "12:00"], DeliverRules.FailedExecutions(history, "build").Select(job => (string?)job["started_at"]));
    }

    [Fact]
    public void MayDependOn_ShouldOnlyRuleOutAJobThatStartedBeforeTheOtherEnded()
    {
        var build = Job(1, "build", "success", "10:00", "10:05");

        Assert.False(DeliverRules.MayDependOn([build, Job(1, "lint", "failure", "10:01", "10:02")], "lint", "build"));
        Assert.True(DeliverRules.MayDependOn([build, Job(1, "gate", "failure", "10:06", "10:07")], "gate", "build"));
        Assert.True(DeliverRules.MayDependOn([build, Job(1, "gate", "skipped", "10:01", "10:01")], "gate", "build"));
        Assert.True(DeliverRules.MayDependOn([build, Job(2, "gate", "failure", "10:01", "10:02")], "gate", "build"));
    }

    [Fact]
    public void IsAutomated_ShouldTreatEveryDoubtAsAPerson()
    {
        var finding = Comment(5_087_420_717, "greptile-apps", "Bot", "Finding");
        var reply = Comment(5_087_420_718, "maintainer", "User", $"Fixed.\n\n{DeliverRules.CreateReplyMarker(Head)}");

        Assert.True(DeliverRules.IsAutomated(Thread(2, finding, reply), "maintainer"));
        Assert.False(DeliverRules.IsAutomated(Thread(2, finding, reply), "somebody-else"));
        Assert.False(DeliverRules.IsAutomated(Thread(2, finding, Comment(3, "maintainer", "User", "I disagree.")), "maintainer"));
        Assert.False(DeliverRules.IsAutomated(Thread(3, finding, reply), "maintainer"));
        Assert.False(DeliverRules.IsAutomated(Thread(1, reply), "maintainer"));
        Assert.True(DeliverRules.IsReplyFor(reply, Head));
        Assert.False(DeliverRules.IsReplyFor(reply, new string('0', 40)));
    }

    [Fact]
    public void GetVersion_ShouldChangeWithEveryCommentAndEdit()
    {
        var first = Comment(5_087_420_717, "greptile-apps", "Bot", "Finding");
        string[] versions =
        [
            DeliverRules.GetVersion([first]),
            DeliverRules.GetVersion([Comment(5_087_420_717, "greptile-apps", "Bot", "Finding, edited")]),
            DeliverRules.GetVersion([first, Comment(5_087_420_718, "greptile-apps", "Bot", "More")]),
        ];

        Assert.Equal(3, versions.Distinct().Count());
        Assert.Equal(versions[0], DeliverRules.GetVersion([(JsonObject)first.DeepClone()]));
        Assert.Equal(5_087_420_717, DeliverRules.CommentId(first));
    }

    [Theory]
    [InlineData("https://github.com/acme/widget.git", true)]
    [InlineData("https://user:secret@github.com/acme/widget", true)]
    [InlineData("https://token@github.com:443/acme/widget.git", true)]
    [InlineData("git@github.com:acme/widget.git", true)]
    [InlineData("ssh://git@github.com:22/acme/widget.git", true)]
    [InlineData("ssh://git@ssh.github.com:443/acme/widget.git", true)]
    [InlineData("https://github.com/other/widget.git", false)]
    [InlineData("https://github.com@example.invalid/acme/widget.git", false)]
    [InlineData("https://github.com:secret@example.invalid/acme/widget.git", false)]
    [InlineData("https://example.invalid/github.com/acme/widget.git", false)]
    public void GetPushRepository_ShouldRecognizeTheSameRepositoryInEveryNotation(string url, bool isSame)
    {
        Assert.Equal(isSame, PullRequestRules.GetPushRepository(url) == "acme/widget");
    }

    private static JsonObject Run(string trigger, string branch, int? pullRequest) => new()
    {
        ["event"] = trigger,
        ["head_branch"] = branch,
        ["pull_requests"] = pullRequest is null ? [] : new JsonArray(new JsonObject { ["number"] = pullRequest, ["url"] = $"https://api.github.com/repos/acme/widget/pulls/{pullRequest}" }),
    };

    private static JsonObject Job(int attempt, string name, string conclusion, string started, string completed) => new()
    {
        ["run_id"] = 50,
        ["run_attempt"] = attempt,
        ["name"] = name,
        ["conclusion"] = conclusion,
        ["started_at"] = started,
        ["completed_at"] = completed,
    };

    private static JsonObject Comment(long id, string login, string type, string body) => new()
    {
        ["fullDatabaseId"] = id.ToString(System.Globalization.CultureInfo.InvariantCulture),
        ["author"] = new JsonObject { ["login"] = login, ["__typename"] = type },
        ["body"] = body,
    };

    private static JsonObject Thread(int total, params JsonObject[] comments) => new()
    {
        ["comments"] = new JsonObject { ["totalCount"] = total, ["nodes"] = new JsonArray([.. comments.Select(comment => comment.DeepClone())]) },
    };
}
