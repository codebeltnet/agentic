using System.Text.Json.Nodes;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests.Skills;

/// <summary>git-remote-pr reports what GitHub holds after a write, whatever the plan, the local comparison or other people did meanwhile.</summary>
[Trait("Category", "Integration")]
public class GitRemotePrPublishedStateTest : Test
{
    public GitRemotePrPublishedStateTest(ITestOutputHelper output) : base(output)
    {
    }

    [Fact]
    public async Task TitleEdit_ShouldReportTheAssigneesAndTotalsOfThePublishedPullRequest()
    {
        using var f = await GitRemotePrFixture.CreateOpenAsync();
        await f.AddGuideAsync();
        var prepared = await f.PrepareAsync("title");
        Assert.Equal((2, 2, 1, 1), (Count(prepared.Json, "commit_count"), Count(prepared.Json, "changed_file_count"), Count(prepared.Json, "published_commit_count"), Count(prepared.Json, "published_changed_file_count")));
        var plan = (await f.PlanAsync(prepared, edit: "title", title: "Retitled on request")).Json;
        Assert.Equal((1, 1), Totals(plan));
        var preview = File.ReadAllLines(prepared.File("preview.md"));
        Assert.Contains(preview, line => line.Contains("Published now") && line.Contains("commits: 1; changed files: 1"));
        Assert.Contains(preview, line => line.Contains("not part of this plan") && line.Contains("commits: 2; changed files: 2"));

        // Between the approval and the write, colleagues change what this plan does not touch.
        var pr = f.PullRequest;
        pr["body"] = "A colleague's newer description";
        pr["assignees"] = new JsonArray(new JsonObject { ["login"] = "maintainer" }, new JsonObject { ["login"] = "colleague" });
        f.PullRequest = pr;
        var result = (await f.ExecuteAsync(prepared, prepared.ApprovalId)).Json;

        Assert.Equal(("updated", "Retitled on request"), (result.Text("result"), result.Text("title")));
        Assert.Equal(["maintainer", "colleague"], Assignees(result));
        Assert.Equal("maintainer", result.Text("assignee"));
        Assert.Equal((1, 1), Totals(result));
        Assert.Equal(["edit-title"], f.Writes);
    }

    [Fact]
    public async Task Push_ShouldReportThePublishedTotalsAndKeepEveryAssignment()
    {
        using var f = await GitRemotePrFixture.CreateOpenAsync();
        await f.AddGuideAsync();
        var prepared = await f.PrepareAsync("push");
        var plan = (await f.PlanAsync(prepared, push: true)).Json;
        Assert.Equal((2, 2), Totals(plan));
        var preview = File.ReadAllLines(prepared.File("preview.md"));
        Assert.Contains(preview, line => line.Contains("Published now") && line.Contains("commits: 1; changed files: 1"));
        Assert.Contains(preview, line => line.Contains("After the push") && line.Contains("commits: 2; changed files: 2"));
        Assert.Contains(preview, line => line.Contains("Assignees") && line.Contains("maintainer (unchanged)"));
        // The title is no part of this plan, so the newer one is what the result has to name.
        var pr = f.PullRequest;
        pr["title"] = "Reworded after the approval";
        f.PullRequest = pr;

        var result = (await f.ExecuteAsync(prepared, prepared.ApprovalId)).Json;

        Assert.Equal((2, 2), Totals(result));
        Assert.Equal(["maintainer"], Assignees(result));
        Assert.Equal("Reworded after the approval", result.Text("title"));
        Assert.Empty(f.Writes);
    }

    [Fact]
    public async Task Assignment_ShouldBeReportedAsItIsAndAddedOnlyOnRequest()
    {
        using var f = await GitRemotePrFixture.CreateOpenAsync();
        var pr = f.PullRequest;
        pr["assignees"] = new JsonArray();
        f.PullRequest = pr;
        var untouched = (await f.PlanAndExecuteAsync(await f.PrepareAsync("unassigned"))).Json;
        Assert.Empty(Assignees(untouched));
        Assert.Null(untouched["assignee"]);
        Assert.Empty(f.Writes);

        pr["assignees"] = new JsonArray(new JsonObject { ["login"] = "maintainer" }, new JsonObject { ["login"] = "colleague" });
        f.PullRequest = pr;
        var prepared = await f.PrepareAsync("assign");
        var added = (await f.PlanAndExecuteAsync(prepared, edit: "assignee")).Json;
        Assert.Equal(["maintainer", "colleague", "reviewer"], Assignees(added));
        Assert.Contains("maintainer, colleague, reviewer (adds reviewer)", File.ReadAllText(prepared.File("preview.md")));
        Assert.Equal(["assign"], f.Writes);
    }

    [Fact]
    public async Task PublishedEvidence_ShouldDescribeWhatGitHubHasWithoutPushing()
    {
        using var f = await GitRemotePrFixture.CreateOpenAsync();
        var published = await f.RemoteShaAsync();
        await f.AddGuideAsync();
        var directory = Path.Combine(f.Root, "published");
        var prepare = await f.RunAsync("prepare", "--operation", "update", "--published", "--output-directory", directory);
        Assert.True(prepare.Code == 0, prepare.Stdout);
        var prepared = new PreparedPr(directory, prepare.Json);
        Assert.Equal(["a.txt"], PullRequestRules.Files(prepared.Evidence).Select(file => file.Text("path")));
        Assert.DoesNotContain("guide.md", File.ReadAllText(prepared.File("final.patch")));
        prepared.SetThemes(_ => "Behavior");
        File.WriteAllText(prepared.File("body.md"), GitRemotePrFixture.Body);
        var push = await f.PlanAsync(prepared, allowFailure: true, edit: "full-description", push: true);
        Assert.True(push.Code == 1 && push.Stdout.Contains("without --published"), push.Stdout);

        await f.PlanAsync(prepared, edit: "full-description");
        Assert.Contains("local commits stay unpushed", File.ReadAllText(prepared.File("preview.md")));
        // More local work does not change what this plan describes.
        f.Write("later.txt", "later");
        await f.CommitAsync("Later work");
        var result = await f.ExecuteAsync(prepared, prepared.ApprovalId);

        Assert.True(result.Code == 0, result.Stdout);
        Assert.Equal((1, 1), Totals(result.Json));
        Assert.Equal(GitRemotePrFixture.Body, f.PullRequest.Text("body"));
        Assert.Equal(published, await f.RemoteShaAsync());
        Assert.Equal(["edit-body"], f.Writes);
    }

    [Theory]
    [InlineData("behind", 0)]
    [InlineData("diverged", 1)]
    [InlineData("rebased", 1)]
    [InlineData("reset", 0)]
    public async Task PublishedEvidence_ShouldNotDependOnTheLocalBranch(string local, int unpushed)
    {
        using var f = await GitRemotePrFixture.CreateOpenAsync();
        var published = local is "rebased" or "reset" ? await f.RemoteShaAsync() : await f.PushFromAnotherCloneAsync("colleague.txt");
        if (local is "behind" or "diverged") Assert.NotEqual(0, (await f.TryGitAsync("cat-file", "-e", published)).Code);
        if (local == "diverged") await f.AddGuideAsync();
        if (local == "rebased") await f.GitAsync("commit", "-q", "--amend", "-m", "Improve feature, reworded");
        if (local == "reset") await f.GitAsync("reset", "-q", "--hard", "main");

        var prepared = await f.PrepareAsync("published", published: true);
        Assert.Equal((published, unpushed), (prepared.Evidence.Text("head_sha"), Count(prepared.Json, "unpushed_commit_count")));
        Assert.False(prepared.Evidence.Flag("push_required"));
        var push = await f.PlanAsync(prepared, allowFailure: true, push: true);
        Assert.True(push.Code == 1 && push.Stdout.Contains("without --published"), push.Stdout);
        var result = (await f.PlanAndExecuteAsync(prepared, edit: "title", title: "Retitled on request")).Json;

        Assert.Equal("updated", result.Text("result"));
        Assert.Equal(["edit-title"], f.Writes);
        Assert.Equal(published, await f.RemoteShaAsync());
        Assert.Equal(unpushed > 0, File.ReadAllText(prepared.File("preview.md")).Contains("local commits stay unpushed"));
        // Evidence that could lead to a push still needs the published commits underneath local HEAD.
        await f.RejectPrepareAsync("ordinary", "never force pushes", "--published");
    }

    [Fact]
    public async Task PublishedEvidence_ShouldEndItsApprovalWhenThePublishedBranchMoves()
    {
        using var f = await GitRemotePrFixture.CreateOpenAsync();
        var prepared = await f.PrepareAsync("moved", published: true);
        await f.PlanAsync(prepared, edit: "title", title: "Retitled on request");
        await f.PushFromAnotherCloneAsync("colleague.txt");

        var result = await f.ExecuteAsync(prepared, prepared.ApprovalId);

        Assert.True(result.Code == 1 && result.Stdout.Contains("- remote_sha:") && result.Stdout.Contains("No remote writes were performed."), result.Stdout);
        Assert.Empty(f.Writes);
    }

    [Fact]
    public async Task PublishedEvidence_ShouldNeedAnOpenPullRequest()
    {
        using var f = await GitRemotePrFixture.CreateAsync();
        var unpublished = await f.RunAsync("prepare", "--operation", "update", "--published");
        Assert.True(unpublished.Code == 1 && unpublished.Stdout.Contains("needs a branch on GitHub"), unpublished.Stdout);
        await f.GitAsync("push", "-q", "-u", "origin", "HEAD");
        var closed = await f.RunAsync("prepare", "--operation", "update", "--published");
        Assert.True(closed.Code == 1 && closed.Stdout.Contains("no open pull request to change"), closed.Stdout);
    }

    private static int Count(JsonObject value, string name) => value[name]!.GetValue<int>();

    private static (int Commits, int Files) Totals(JsonObject value) => (Count(value, "commit_count"), Count(value, "changed_file_count"));

    private static string[] Assignees(JsonObject result) => [.. PullRequestRules.Names(result["assignees"])];
}
