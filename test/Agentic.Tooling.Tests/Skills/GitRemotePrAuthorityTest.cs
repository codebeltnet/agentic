using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests.Skills;

/// <summary>git-remote-pr authority over an open pull request: pushing and editing are separate, and an approval ends when an edited field changed.</summary>
[Trait("Category", "Integration")]
public class GitRemotePrAuthorityTest : Test
{
    public GitRemotePrAuthorityTest(ITestOutputHelper output) : base(output)
    {
    }

    [Fact]
    public async Task GenericRequest_ShouldNeitherPushNorEditUntilPushIsAuthorized()
    {
        using var f = await GitRemotePrFixture.CreateOpenAsync();
        var before = GitRemotePrFixture.Editorial(f);
        var published = await f.RemoteShaAsync();

        // A committed CI repair followed by a generic "refresh the PR yolo" reaches the tool as a plan without options.
        f.Write("ci.yml", "repaired");
        await f.CommitAsync("Repair CI");
        var generic = await f.PrepareAsync("generic");
        var unchanged = await f.PlanAndExecuteAsync(generic);
        Assert.Equal("unchanged; local commits are not pushed", unchanged.Json.Text("result"));
        Assert.Contains("local commits stay unpushed", File.ReadAllText(generic.File("preview.md")));
        Assert.Equal(published, await f.RemoteShaAsync());
        Assert.Equal(before, GitRemotePrFixture.Editorial(f));

        var prepared = await f.PrepareAsync("push");
        Assert.Equal("https://github.com/acme/widget/pull/7", prepared.Json.Text("existing_pr_url"));
        var result = await f.PlanAndExecuteAsync(prepared, push: true);

        Assert.Equal("updated", result.Json.Text("result"));
        Assert.Equal(await f.GitAsync("rev-parse", "HEAD"), await f.RemoteShaAsync());
        Assert.Equal(before, GitRemotePrFixture.Editorial(f));
        Assert.Empty(f.Writes);
        var preview = File.ReadAllText(prepared.File("preview.md"));
        Assert.Contains("- Authorized edits: None", preview);
        Assert.Contains("- Preserved: title, description, assignees, labels, milestone, reviewers and comments", preview);
        Assert.Contains("## Current body (unchanged)", preview);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChangeRequest_ShouldStopWithoutAnOpenPullRequest(bool isPublished)
    {
        using var f = await GitRemotePrFixture.CreateAsync();
        if (isPublished) await f.GitAsync("push", "-q", "-u", "origin", "HEAD");
        var remote = await f.RemoteShaAsync();
        var directory = Path.Combine(f.Root, "edit");

        // "Change the PR title auto", "push this to the PR" and "assign me" all arrive here, whatever would follow in plan.
        var result = await f.RunAsync("prepare", "--operation", "update", "--output-directory", directory);

        Assert.True(result.Code == 1 && result.Stdout.Contains("no open pull request to change"), result.Stdout);
        Assert.False(File.Exists(Path.Combine(directory, "evidence.json")), "nothing is left to plan a creation from");
        Assert.Empty(f.Writes);
        Assert.Equal(remote, await f.RemoteShaAsync());
    }

    [Fact]
    public async Task CreateRequest_ShouldLeaveAnOpenPullRequestAlone()
    {
        using var f = await GitRemotePrFixture.CreateOpenAsync();
        await f.AddGuideAsync();
        var before = GitRemotePrFixture.Editorial(f);
        var remote = await f.RemoteShaAsync();
        var directory = Path.Combine(f.Root, "create");

        var result = await f.RunAsync("prepare", "--operation", "create", "--output-directory", directory);

        Assert.True(result.Code == 1 && result.Stdout.Contains("https://github.com/acme/widget/pull/7 is already open") && result.Stdout.Contains("1 local commits are not pushed"), result.Stdout);
        Assert.False(File.Exists(Path.Combine(directory, "evidence.json")));
        Assert.Equal(before, GitRemotePrFixture.Editorial(f));
        Assert.Empty(f.Writes);
        Assert.Equal(remote, await f.RemoteShaAsync());
    }

    [Fact]
    public async Task Edit_ShouldNotPublishLocalCommits()
    {
        using var f = await GitRemotePrFixture.CreateOpenAsync();
        var published = await f.RemoteShaAsync();
        f.Write("local.txt", "not ready");
        await f.CommitAsync("Work in progress");
        var prepared = await f.PrepareAsync("local");
        await f.PlanAndExecuteAsync(prepared, edit: "title", title: "Retitled on request");
        Assert.Equal("Retitled on request", f.PullRequest.Text("title"));
        Assert.Equal(published, await f.RemoteShaAsync());

        var full = await f.PlanAsync(await f.PrepareAsync("full"), allowFailure: true, edit: "full-description");
        Assert.True(full.Code == 1 && full.Stdout.Contains("not on GitHub yet"), full.Stdout);
    }

    [Theory]
    [InlineData("no-push", "cannot push")]
    [InlineData("no-assignee", "not assignable")]
    public async Task MissingAccess_ShouldBlockOnlyThePlansThatNeedIt(string marker, string error)
    {
        using var f = await GitRemotePrFixture.CreateOpenAsync();
        await f.AddGuideAsync();
        f.Mark(marker);
        var prepared = await f.PrepareAsync("access");
        var isPush = marker == "no-push";
        var denied = await f.PlanAsync(prepared, allowFailure: true, edit: isPush ? null : "assignee", push: isPush);
        Assert.True(denied.Code == 1 && denied.Stdout.Contains(error), denied.Stdout);

        await f.PlanAndExecuteAsync(prepared, edit: "title", title: "Retitled on request");
        Assert.Equal(["edit-title"], f.Writes);
    }

    [Theory]
    [InlineData("title", "title", "body")]
    [InlineData("description", "body", "title")]
    public async Task Approval_ShouldEndOnlyWhenAnEditedFieldChanged(string edit, string edited, string unrelated)
    {
        using var f = await GitRemotePrFixture.CreateOpenAsync();
        void ChangeByHand(string field)
        {
            var pr = f.PullRequest;
            pr[field] = $"A colleague's newer {field}";
            f.PullRequest = pr;
        }

        var stale = await f.PrepareAsync("stale");
        stale.Quote(("teh", "the"));
        await f.PlanAsync(stale, edit: edit);
        ChangeByHand(edited);
        var rejected = await f.ExecuteAsync(stale, stale.ApprovalId);
        Assert.True(rejected.Code == 1 && rejected.Stdout.Contains($"- PR {edited}:") && rejected.Stdout.Contains("No remote writes were performed."), rejected.Stdout);
        Assert.Equal($"A colleague's newer {edited}", f.PullRequest.Text(edited));
        Assert.Empty(f.Writes);

        var current = await f.PrepareAsync("current");
        current.Quote(("A colleague's newer body", "Agreed text"));
        await f.PlanAsync(current, edit: edit);
        ChangeByHand(unrelated);
        var executed = await f.ExecuteAsync(current, current.ApprovalId);
        Assert.True(executed.Code == 0, executed.Stdout);
        Assert.Equal(edited == "title" ? GitRemotePrFixture.Title : "Agreed text", f.PullRequest.Text(edited));
        Assert.Equal($"A colleague's newer {unrelated}", f.PullRequest.Text(unrelated));
    }
}
