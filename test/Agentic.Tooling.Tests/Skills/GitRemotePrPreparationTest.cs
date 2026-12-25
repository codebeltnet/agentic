using System.Diagnostics;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests.Skills;

/// <summary>git-remote-pr preparation against a real repository, bare remote and fake GitHub CLI: publication and tracking, tracking problems, resolution and preconditions.</summary>
[Trait("Category", "Integration")]
public class GitRemotePrPreparationTest : Test
{
    public GitRemotePrPreparationTest(ITestOutputHelper output) : base(output)
    {
    }

    [Fact]
    public async Task Publication_ShouldPlanPushAndTrackingAndWriteOnlyOnExecution()
    {
        using var f = await GitRemotePrFixture.CreateAsync();
        var prepared = await f.PrepareAsync("first");
        Assert.True(prepared.Evidence.Flag("set_upstream_required") && prepared.Evidence.Flag("push_required"), "first publication plans a push and tracking");
        Assert.True(prepared.Evidence.Text("head_remote") == "origin" && prepared.Evidence.Text("remote_branch") == GitRemotePrFixture.Branch, "first publication uses origin and the same name");
        Assert.True(await f.RemoteShaAsync() == "", "preparation does not push");
        Assert.True((await f.TryGitAsync("config", "--get", $"branch.{GitRemotePrFixture.Branch}.remote")).Code != 0, "preparation does not change tracking");
        Assert.True(f.Writes.Length == 0, "preparation writes nothing to GitHub");
        await f.GitAsync("remote", "rename", "origin", "publish");
        Assert.True((await f.PrepareAsync("single")).Evidence.Text("head_remote") == "publish", "a sole GitHub remote is used");
        await f.GitAsync("remote", "add", "second", GitRemotePrFixture.Url);
        await f.RejectPrepareAsync("ambiguous", "unambiguous GitHub publication remote");
        await f.GitAsync("remote", "remove", "second");
        await f.GitAsync("remote", "rename", "publish", "origin");

        prepared = await f.PrepareAsync("publish");
        var created = await f.PlanAndExecuteAsync(prepared);
        Assert.True(created.Json.Text("result") == "created", "first publication creates the pull request");
        Assert.True(File.ReadAllText(prepared.File("preview.md")).Contains("set upstream tracking to the same branch"), "preview shows the tracking write");
        Assert.True(await f.GitAsync("rev-parse", "--abbrev-ref", "@{u}") == $"origin/{GitRemotePrFixture.Branch}", "execution sets tracking");
        Assert.True(await f.RemoteShaAsync() == prepared.Evidence.Text("head_sha"), "the approved HEAD is on the remote");

        await f.GitAsync("branch", "--unset-upstream");
        var again = await f.PrepareAsync("untracked-published");
        Assert.True(again.Evidence.Flag("set_upstream_required") && again.Evidence.Flag("push_required") && again.Evidence.Text("action") == "UPDATE", "an untracked published branch plans tracking and reuses the pull request");
        await f.PlanAndExecuteAsync(again, push: true);
        Assert.True(await f.GitAsync("rev-parse", "--abbrev-ref", "@{u}") == $"origin/{GitRemotePrFixture.Branch}", "tracking of an existing branch is set");
        Assert.True(f.Writes.Length == 2, "tracking alone does not rewrite the pull request");
    }

    [Fact]
    public async Task TrackingProblems_ShouldFailClosed()
    {
        using var f = await GitRemotePrFixture.CreateAsync();
        var key = $"branch.{GitRemotePrFixture.Branch}";
        await f.GitAsync("config", $"{key}.remote", "origin");
        await f.RejectPrepareAsync("partial", "incomplete upstream tracking");
        await f.GitAsync("config", $"{key}.merge", $"refs/heads/{GitRemotePrFixture.Branch}");
        Assert.True(!(await f.PrepareAsync("unpublished")).Evidence.Flag("set_upstream_required"), "tracking of an unpublished branch is accepted");
        await f.GitAsync("config", $"{key}.merge", "refs/tags/v1");
        await f.RejectPrepareAsync("merge-ref", "is not a GitHub branch under refs/heads/");
        await f.GitAsync("config", $"{key}.merge", $"refs/heads/{GitRemotePrFixture.Branch}");
        await f.GitAsync("config", $"{key}.remote", "elsewhere");
        await f.RejectPrepareAsync("remote", "is not a GitHub remote the skill can use", $"git branch --set-upstream-to=origin/{GitRemotePrFixture.Branch}");
        await f.GitAsync("switch", "-c", "v0.11.0/chore-and-git-remote-pr");
        await f.GitAsync("config", "branch.v0.11.0/chore-and-git-remote-pr.remote", "origin");
        await f.GitAsync("config", "branch.v0.11.0/chore-and-git-remote-pr.merge", "refs/heads/v0.11.0/chore_and_git_remote_pr");
        await f.RejectPrepareAsync("mismatch", "Local branch 'v0.11.0/chore-and-git-remote-pr'", "origin/v0.11.0/chore_and_git_remote_pr", "git branch --set-upstream-to=origin/v0.11.0/chore-and-git-remote-pr");
    }

    [Fact]
    public async Task Resolution_ShouldResolveBaseForkAndPermissions()
    {
        using var f = await GitRemotePrFixture.CreateAsync();
        await f.GitAsync("branch", "develop", "main");
        await f.GitAsync("push", "-q", "origin", "develop");
        f.Mark("default-develop");
        Assert.True((await f.PrepareAsync("develop")).Evidence.Text("base") == "develop", "the repository default branch is used");
        f.Unmark("default-develop");
        await f.GitAsync("config", "--add", $"url.{f.BareUrl}.insteadOf", GitRemotePrFixture.ForkUrl);
        await f.GitAsync("remote", "set-url", "origin", GitRemotePrFixture.ForkUrl);
        var fork = await f.PrepareAsync("fork");
        Assert.True(fork.Evidence.Text("repository") == "acme/widget" && fork.Evidence.Text("head_repository") == "acme/widget-fork", "fork base and head are resolved");
        f.Mark("no-parent");
        await f.RejectPrepareAsync("no-parent", "Fork parent");
        f.Unmark("no-parent");
        await f.GitAsync("remote", "set-url", "origin", GitRemotePrFixture.Url);
        foreach (var (marker, text) in new[] { ("no-auth", "auth"), ("no-assignee", "not assignable"), ("no-push", "cannot push") })
        {
            f.Mark(marker);
            await f.RejectPrepareAsync(marker, text);
            f.Unmark(marker);
        }
        Assert.True(f.Writes.Length == 0, "resolution writes nothing to GitHub");
    }

    [Fact]
    public async Task Preconditions_ShouldRefuseUnsafeWorkingTreeAndBranchStates()
    {
        using var f = await GitRemotePrFixture.CreateAsync();
        await f.GitAsync("checkout", "-q", "--detach", "HEAD");
        await f.RejectPrepareAsync("detached", "Detached HEAD");
        await f.GitAsync("switch", "-q", "main");
        await f.RejectPrepareAsync("default", "base branch");
        await f.GitAsync("switch", "-q", "-c", "empty");
        await f.GitAsync("push", "-q", "-u", "origin", "HEAD");
        await f.RejectPrepareAsync("empty", "no changed files");
        await f.GitAsync("switch", "-q", GitRemotePrFixture.Branch);
        f.Write("untracked.txt", "untracked");
        await f.RejectPrepareAsync("untracked", "untracked.txt");
        File.Delete(Path.Combine(f.Repository, "untracked.txt"));
        f.Write("a.txt", "uncommitted");
        await f.RejectPrepareAsync("tracked", "uncommitted or untracked");
        await f.GitAsync("restore", "a.txt");
        var inside = await f.RunAsync("prepare", "--operation", "create", "-OutputDirectory", Path.Combine(f.Repository, "scratch"));
        Assert.True(inside.Code != 0 && inside.Stdout.Contains("outside the repository") && !Directory.Exists(Path.Combine(f.Repository, "scratch")), "scratch output inside the repository is refused");
        var notIgnored = await f.RunAsync("prepare", "--operation", "create", "-OutputDirectory", Path.Combine(f.Repository, ".bot", "pr"));
        Assert.True(notIgnored.Code != 0 && notIgnored.Stdout.Contains(".bot/ is not ignored"), "an unignored .bot/ is refused");
    }
}
