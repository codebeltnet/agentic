using System.Text.Json.Nodes;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests.Skills;

/// <summary>git-remote-pr editorial authority: an open pull request keeps every field that the plan was not told to edit.</summary>
[Trait("Category", "Integration")]
public class GitRemotePrEditorialTest : Test
{
    public GitRemotePrEditorialTest(ITestOutputHelper output) : base(output)
    {
    }

    [Fact]
    public async Task TitleEdit_ShouldPreserveTheDescription()
    {
        using var f = await GitRemotePrFixture.CreateOpenAsync();
        var expected = f.PullRequest;
        expected["title"] = "Retitled on request";
        var prepared = await f.PrepareAsync("title");
        var rejected = await f.RunAsync("plan", "--evidence-file", prepared.File("evidence.json"), "--title", "Generated", "--body-file", prepared.File("body.md"));
        Assert.True(rejected.Code == 1 && rejected.Stdout.Contains("already open and keeps its title") && !File.Exists(prepared.File("plan.json")), rejected.Stdout);
        await f.PlanAndExecuteAsync(prepared, edit: "title", title: "Retitled on request");
        Assert.Equal(GitRemotePrFixture.Editorial(expected), GitRemotePrFixture.Editorial(f));
        Assert.Equal(["edit-title"], f.Writes);
    }

    [Fact]
    public async Task DescriptionEdit_ShouldPreserveTheTitleAndUnrelatedText()
    {
        using var f = await GitRemotePrFixture.CreateOpenAsync();
        var prepared = await f.PrepareAsync("description");
        var current = File.ReadAllText(prepared.File("current-description.md"));
        Assert.Equal(GitRemotePrFixture.HumanBody, current);
        var expected = f.PullRequest;
        expected["body"] = GitRemotePrFixture.HumanBody.Replace("teh", "the");
        prepared.Quote(("teh", "the"));
        await f.PlanAndExecuteAsync(prepared, edit: "description");

        Assert.Equal(GitRemotePrFixture.Editorial(expected), GitRemotePrFixture.Editorial(f));
        Assert.Equal(["edit-body"], f.Writes);
        var preview = File.ReadAllText(prepared.File("preview.md"));
        Assert.Contains("    - Known issue: teh cache is cold.\n    + Known issue: the cache is cold.\n", preview);
        Assert.DoesNotContain("    - Deploy on Tuesday.", preview);
        Assert.Contains("- Replace body: No, a targeted change", preview);
    }

    [Fact]
    public async Task DescriptionEdit_ShouldRemoveTheOnlyParagraphOnRequest()
    {
        using var f = await GitRemotePrFixture.CreateOpenAsync();
        var pr = f.PullRequest;
        pr["body"] = "Known issue: teh cache is cold.";
        f.PullRequest = pr;
        var prepared = await f.PrepareAsync("remove");
        prepared.Quote(("Known issue: teh cache is cold.", string.Empty));
        await f.PlanAndExecuteAsync(prepared, edit: "description");

        Assert.Null(f.PullRequest["body"]);
        Assert.Contains("- Replace body: Yes, the entire current body", File.ReadAllText(prepared.File("preview.md")));
    }

    [Fact]
    public async Task DescriptionEdit_ShouldNeverBecomeACompleteReplacement()
    {
        using var f = await GitRemotePrFixture.CreateOpenAsync();
        var before = GitRemotePrFixture.Editorial(f);
        var prepared = await f.PrepareAsync("replacement");
        prepared.Quote((GitRemotePrFixture.HumanBody, "An entirely different text."));
        var quoted = await f.PlanAsync(prepared, allowFailure: true, edit: "description");
        Assert.True(quoted.Code == 1 && quoted.Stdout.Contains("--edit full-description") && !File.Exists(prepared.File("plan.json")), quoted.Stdout);
        var body = await f.RunAsync("plan", "--evidence-file", prepared.File("evidence.json"), "--edit", "description", "--body-file", prepared.File("body.md"));
        Assert.True(body.Code == 1 && body.Stdout.Contains("needs --changes-file") && !File.Exists(prepared.File("plan.json")), body.Stdout);
        Assert.Equal(before, GitRemotePrFixture.Editorial(f));
        Assert.Empty(f.Writes);
    }

    [Fact]
    public async Task FullRegeneration_ShouldReplaceTitleAndDescriptionAndShowWhatIsLost()
    {
        using var f = await GitRemotePrFixture.CreateOpenAsync();
        var expected = f.PullRequest;
        expected["title"] = GitRemotePrFixture.Title;
        expected["body"] = GitRemotePrFixture.Body;
        var prepared = await f.PrepareAsync("both");
        await f.PlanAndExecuteAsync(prepared, edit: "title,full-description");
        Assert.Equal(GitRemotePrFixture.Editorial(expected), GitRemotePrFixture.Editorial(f));
        var preview = File.ReadAllText(prepared.File("preview.md"));
        Assert.Contains("- Replace body: Yes, the entire current body", preview);
        Assert.Contains($"- Current title: {GitRemotePrFixture.HumanTitle}", preview);
        Assert.Contains("    - Deploy on Tuesday.", preview);
        Assert.Contains("- Preserved: assignees, labels, milestone, reviewers and comments", preview);
    }

    [Fact]
    public async Task Creation_ShouldKeepItsConventionsAndRejectAnEditScope()
    {
        using var f = await GitRemotePrFixture.CreateAsync();
        var prepared = await f.PrepareAsync("create");
        var scoped = await f.PlanAsync(prepared, allowFailure: true, edit: "title");
        Assert.DoesNotContain("Create one", scoped.Stdout);
        Assert.True(scoped.Code == 1 && scoped.Stdout.Contains("this branch has none"), scoped.Stdout);
        await f.PlanAndExecuteAsync(prepared);
        Assert.Equal(["create", "assign"], f.Writes);
        Assert.Equal(GitRemotePrFixture.Title, f.PullRequest.Text("title"));
        Assert.Equal(GitRemotePrFixture.Body, f.PullRequest.Text("body"));
        Assert.Equal("reviewer", f.PullRequest["assignees"]![0]!["login"]!.GetValue<string>());
    }
}
