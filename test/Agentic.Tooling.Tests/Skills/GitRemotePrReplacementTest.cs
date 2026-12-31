using System.Text.Json.Nodes;
using Codebelt.Agentic.Cli.GitRemotePr;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests.Skills;

/// <summary>What a new plan may take over from one whose execution failed, and what it may not.</summary>
public sealed class GitRemotePrReplacementTest(ITestOutputHelper output) : Test(output)
{
    [Theory]
    [InlineData("evidence", "base_sha", "moved")]
    [InlineData("evidence", "merge_base", "moved")]
    [InlineData("plan", "commit_count", "6")]
    [InlineData("plan", "title", "Edited by a person")]
    public void Apply_ShouldAcceptTheSamePublicationFromFreshEvidence(string document, string name, string value)
    {
        var (failed, failedEvidence, plan, evidence) = CreatePair();
        (document == "plan" ? plan : evidence)[name] = value;

        PlanReplacement.Apply(plan, evidence, failed, failedEvidence, hasFailed: true);

        Assert.Equal(((string)failed["approval_id"]!, 2), ((string)plan["replaces"]!, (int)plan["attempt"]!));
    }

    [Theory]
    [InlineData("plan", "repository", "acme/other")]
    [InlineData("plan", "base", "release")]
    [InlineData("plan", "head", "other")]
    [InlineData("plan", "head_repository", "someone/widget")]
    [InlineData("plan", "existing_pr_number", "8")]
    [InlineData("plan", "assignee", "somebody")]
    [InlineData("plan", "body_hash", "other")]
    [InlineData("evidence", "head_sha", "another-commit")]
    [InlineData("evidence", "remote_sha", "commit-of-a-colleague")]
    public void Apply_ShouldRefuseAnotherPublication(string document, string name, string value)
    {
        var (failed, failedEvidence, plan, evidence) = CreatePair();
        (document == "plan" ? plan : evidence)[name] = value;

        var exception = Assert.Throws<InvalidOperationException>(() => PlanReplacement.Apply(plan, evidence, failed, failedEvidence, hasFailed: true));

        Assert.Contains($"- {name}:", exception.Message, StringComparison.Ordinal);
        Assert.Null(plan["replaces"]);
    }

    [Theory]
    [InlineData("title", "Edited by a person", false)]
    [InlineData("title", "Title", true)] // the failed plan wrote it
    [InlineData("body", "Edited by a person", false)]
    public void Apply_ShouldNotOverwriteWhatSomebodyElseEdited(string field, string value, bool isAccepted)
    {
        var (failed, failedEvidence, plan, evidence) = CreatePair("title", "full-description");
        evidence["existing_pr"]![field] = value;

        void Apply() => PlanReplacement.Apply(plan, evidence, failed, failedEvidence, hasFailed: true, changesBody: field == "body");

        if (isAccepted) Apply();
        else Assert.Contains($"- existing_pr.{field}:", Assert.Throws<InvalidOperationException>(Apply).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Apply_ShouldAcceptAPushThatHasArrived()
    {
        var (failed, failedEvidence, plan, evidence) = CreatePair();
        evidence["remote_sha"] = (string)evidence["head_sha"]!;
        plan["push_required"] = false;

        PlanReplacement.Apply(plan, evidence, failed, failedEvidence, hasFailed: true);

        Assert.Equal(2, (int)plan["attempt"]!);
    }

    [Fact]
    public void Apply_ShouldNotAddOrDropAPush()
    {
        var (failed, failedEvidence, plan, evidence) = CreatePair();
        plan["push_required"] = false;

        Assert.Throws<InvalidOperationException>(() => PlanReplacement.Apply(plan, evidence, failed, failedEvidence, hasFailed: true));
    }

    [Fact]
    public void Apply_ShouldStopAfterTheAttemptLimit()
    {
        var (failed, failedEvidence, plan, evidence) = CreatePair();
        failed["attempt"] = PlanReplacement.AttemptLimit;

        var exception = Assert.Throws<InvalidOperationException>(() => PlanReplacement.Apply(plan, evidence, failed, failedEvidence, hasFailed: true));

        Assert.Contains("already failed 3 times", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Apply_ShouldOnlyReplaceAnIntactPlanThatFailed()
    {
        var (failed, failedEvidence, plan, evidence) = CreatePair();
        Assert.Contains("has not failed", Assert.Throws<InvalidOperationException>(() => PlanReplacement.Apply(plan, evidence, failed, failedEvidence, hasFailed: false)).Message, StringComparison.Ordinal);

        (failed["repository"], plan["repository"]) = ("acme/other", "acme/other");
        Assert.Contains("was changed", Assert.Throws<InvalidOperationException>(() => PlanReplacement.Apply(plan, evidence, failed, failedEvidence, hasFailed: true)).Message, StringComparison.Ordinal);
    }

    private static (JsonObject Failed, JsonObject FailedEvidence, JsonObject Plan, JsonObject Evidence) CreatePair(params string[] edits)
    {
        var failed = new JsonObject
        {
            ["repository"] = "acme/widget", ["base"] = "main", ["head_repository"] = "acme/widget", ["head"] = "feature", ["edit"] = new JsonArray([.. edits.Select(field => (JsonNode)field)]), ["template"] = null, ["title"] = "Title",
            ["draft"] = false, ["assignee"] = "maintainer", ["existing_pr_number"] = 7, ["body_hash"] = null, ["push_required"] = true, ["commit_count"] = 5,
        };
        failed["approval_id"] = PullRequestRules.GetApprovalId(failed);
        var evidence = new JsonObject { ["head_sha"] = "own-commit", ["remote_sha"] = "published", ["base_sha"] = "base", ["merge_base"] = "base", ["existing_pr"] = new JsonObject { ["title"] = "Before", ["body"] = "Before" } };
        var plan = failed.DeepClone().AsObject();
        plan.Remove("approval_id");
        return (failed, evidence, plan, evidence.DeepClone().AsObject());
    }

    /// <summary>The same through the tool, with a real push.</summary>
    [Trait("Category", "Integration")]
    public sealed class Publication(ITestOutputHelper output) : Test(output)
    {
        [Fact]
        public async Task RejectedPush_ShouldBePublishedOnceByAReplacement()
        {
            using var f = await GitRemotePrFixture.CreateOpenAsync();
            var editorial = GitRemotePrFixture.Editorial(f);
            await f.AddGuideAsync();
            var hook = Path.Combine(f.Bare, "hooks", "pre-receive");
            File.WriteAllText(hook, "#!/bin/sh\nexit 1\n");
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(hook, (UnixFileMode)0b111_101_101);
            var first = await f.PrepareAsync("first");
            var failed = await f.PlanAndExecuteAsync(first, allowFailure: true, push: true);
            Assert.True(failed.Code != 0 && failed.Stdout.Contains("its execution failed") && !failed.Stdout.Contains("material state changed"), failed.Stdout);
            Assert.Equal(("error", "unknown"), Marker(first));

            File.Delete(hook);
            var second = await f.PrepareAsync("second");
            var planned = await ReplaceAsync(f, second, first, "--push");
            Assert.True(planned.Code == 0, planned.Stdout);
            Assert.Contains(first.ApprovalId, File.ReadAllText(second.File("preview.md")), StringComparison.Ordinal);
            Assert.Equal(2, (int)JsonNode.Parse(File.ReadAllText(second.File("plan.json")))![PlanReplacement.AttemptField]!);
            Assert.Contains("does not match", (await f.ExecuteAsync(second, first.ApprovalId)).Stdout, StringComparison.Ordinal);
            var executed = await f.ExecuteAsync(second, second.ApprovalId);
            Assert.True(executed.Code == 0, executed.Stdout);
            Assert.Equal(await f.GitAsync("rev-parse", "HEAD"), await f.RemoteShaAsync());
            Assert.Equal(editorial, GitRemotePrFixture.Editorial(f));
        }

        [Fact]
        public async Task AdvancedBase_ShouldEndThePlanAndAllowAReplacement()
        {
            using var f = await GitRemotePrFixture.CreateOpenAsync();
            var editorial = GitRemotePrFixture.Editorial(f);
            await f.AddGuideAsync();
            var first = await f.PrepareAsync("first");
            await f.PlanAsync(first, push: true);
            await f.GitAsync("push", "-q", "origin", $"{await f.GitAsync("commit-tree", "-p", "origin/main", "-m", "Advance the base", "origin/main^{tree}")}:refs/heads/main");
            var stale = await f.ExecuteAsync(first, first.ApprovalId);
            Assert.True(stale.Code != 0 && stale.Stdout.Contains("No remote writes were performed."), stale.Stdout);
            Assert.Equal(("drift", "none"), Marker(first));

            // A replacement that failed as well is the one to replace, so that the attempts add up.
            var second = await f.PrepareAsync("second");
            Assert.Equal(0, (await ReplaceAsync(f, second, first, "--push")).Code);
            File.WriteAllText(second.File("approval-invalidated.json"), "{}");
            var third = await f.PrepareAsync("third");
            // A plan for other work in that workspace is no replacement.
            var replacement = File.ReadAllText(second.File("plan.json"));
            var other = JsonNode.Parse(replacement)!.AsObject();
            other.Remove("replaces");
            File.WriteAllText(second.File("plan.json"), other.ToJsonString());
            Assert.Equal(0, (await ReplaceAsync(f, third, first, "--push")).Code);
            File.WriteAllText(second.File("plan.json"), replacement);
            File.WriteAllText(first.File("replacement.json"), new JsonObject { ["plan_file"] = second.File("plan.json") }.ToJsonString());
            var repeated = await ReplaceAsync(f, third, first, "--push");
            Assert.True(repeated.Code != 0 && repeated.Stdout.Contains("already replaced"), repeated.Stdout);
            File.Delete(second.File("approval-invalidated.json"));
            Assert.Equal(0, (await ReplaceAsync(f, second, first, "--push")).Code);
            var executed = await f.ExecuteAsync(second, second.ApprovalId);
            Assert.True(executed.Code == 0, executed.Stdout);
            Assert.Equal(await f.GitAsync("rev-parse", "HEAD"), await f.RemoteShaAsync());
            Assert.Equal(editorial, GitRemotePrFixture.Editorial(f));
        }

        [Fact]
        public async Task NewCommit_ShouldNotPassForTheSamePublication()
        {
            using var f = await GitRemotePrFixture.CreateOpenAsync();
            await f.AddGuideAsync();
            var first = await f.PrepareAsync("first");
            await f.PlanAsync(first, push: true);
            f.Write("later.md", "later");
            await f.CommitAsync("Add something else");
            Assert.NotEqual(0, (await f.ExecuteAsync(first, first.ApprovalId)).Code);

            var refused = await ReplaceAsync(f, await f.PrepareAsync("second"), first, "--push");

            Assert.True(refused.Code != 0 && refused.Stdout.Contains("- head_sha:"), refused.Stdout);
        }

        [Fact]
        public async Task PartialCreation_ShouldBeCompletedWithoutASecondPullRequest()
        {
            using var f = await GitRemotePrFixture.CreateAsync();
            f.Mark("reject-create");
            var first = await f.PrepareAsync("first");
            Assert.NotEqual(0, (await f.PlanAndExecuteAsync(first, allowFailure: true)).Code);
            Assert.Equal(("error", "partial"), Marker(first));
            Assert.Equal(await f.GitAsync("rev-parse", "HEAD"), await f.RemoteShaAsync());

            // The second attempt creates the pull request, but the answer gets lost.
            f.Unmark("reject-create");
            f.Mark("lose-create-answer");
            var second = await f.PrepareAsync("second");
            var planned = await ReplaceAsync(f, second, first, "-Title", GitRemotePrFixture.Title, "-BodyFile", second.File("body.md"));
            Assert.True(planned.Code == 0, planned.Stdout);
            Assert.NotEqual(0, (await f.ExecuteAsync(second, second.ApprovalId)).Code);
            Assert.Equal(("error", "unknown"), Marker(second));

            f.Unmark("lose-create-answer");
            var third = await f.RunAsync("prepare", "--operation", "create", "-OutputDirectory", Path.Combine(f.Root, "third"));
            Assert.NotEqual(0, third.Code);
            Assert.Equal(["create"], f.Writes);
        }

        private static Task<PrToolResult> ReplaceAsync(GitRemotePrFixture f, PreparedPr plan, PreparedPr failed, params string[] options) =>
            f.RunAsync(["plan", "--evidence-file", plan.File("evidence.json"), "--replaces", failed.File("plan.json"), .. options]);

        private static (string, string) Marker(PreparedPr failed)
        {
            var marker = JsonNode.Parse(File.ReadAllText(failed.File("approval-invalidated.json")))!;
            return ((string)marker["cause"]!, (string)marker["writes"]!);
        }
    }
}
