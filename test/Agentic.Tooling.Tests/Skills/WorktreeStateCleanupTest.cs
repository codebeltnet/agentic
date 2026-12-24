using System.Text.Json;
using Codebelt.Extensions.Xunit;
using Xunit;
using static Agentic.Tooling.Tests.Skills.WorktreeStateFixture;

namespace Agentic.Tooling.Tests.Skills;

/// <summary>
/// The cleanup policy: an integrated source is removed with its branch whatever ignored files it holds, and anything Git would lose is retained.
/// </summary>
[Trait("Category", "Integration")]
public class WorktreeStateCleanupTest : Test
{
    public WorktreeStateCleanupTest(ITestOutputHelper output) : base(output)
    {
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MergedSource_ShouldBeRemovedWithItsBranch(bool withIgnoredFiles)
    {
        using var f = await CreateAsync();
        var source = await f.Add("agent/done", "done");
        await f.Change(source, "done.txt", "done");
        await f.Merge("agent/done", "--no-ff");
        var tip = await f.Ref("agent/done");
        if (withIgnoredFiles)
        {
            Directory.CreateDirectory(Path.Combine(source, "cache.local"));
            File.WriteAllText(Path.Combine(source, "cache.local", "unknown.bin"), "anything");
            File.WriteAllText(Path.Combine(source, "settings.local"), "machine settings");
        }

        await f.Gate("agent/done", source, tip);
        await f.Git(f.Target, "worktree", "remove", "--", source);
        await f.Gate("agent/done", "-", tip);
        await f.Git(f.Target, "branch", "-d", "--", "agent/done");

        Assert.False(Directory.Exists(source));
        Assert.Equal("unresolved", Source(await f.Inspect("agent/done")).GetProperty("resolution").GetString());
    }

    [Theory]
    [InlineData("amend")]
    [InlineData("rebase")]
    [InlineData("conflicted-rebase")]
    public async Task MergedSourceWithRewrittenHistory_ShouldBeRemovedWithItsBranch(string rewrite)
    {
        using var f = await CreateAsync();
        var source = await f.Add("agent/rewritten", "rewritten");
        await f.Change(source, "feature.txt", "first attempt");
        var superseded = await f.Ref("agent/rewritten");
        await f.Change(f.Target, rewrite == "conflicted-rebase" ? "feature.txt" : "other.txt", "target moved on");
        switch (rewrite)
        {
            case "amend":
                await f.Git(source, "commit", "--amend", "-m", "final wording");
                break;
            case "rebase":
                await f.Git(source, "rebase", "delivery");
                break;
            default:
                Assert.NotEqual(0, (await f.TryGit(source, "rebase", "delivery")).Code);
                await f.Gate("agent/rewritten", source, superseded, "source-worktree-missing-or-mismatched");
                File.WriteAllText(Path.Combine(source, "feature.txt"), "resolved");
                await f.Git(source, "add", "--", "feature.txt");
                await f.Git(source, "-c", "core.editor=true", "rebase", "--continue");
                break;
        }

        await f.Merge("agent/rewritten", "--no-ff");
        var tip = await f.Ref("agent/rewritten");
        Assert.NotEqual(0, (await f.TryGit(f.Target, "merge-base", "--is-ancestor", superseded, "delivery")).Code);

        await f.Gate("agent/rewritten", source, tip);
        await f.Git(f.Target, "worktree", "remove", "--", source);
        await f.Gate("agent/rewritten", "-", tip);
        await f.Git(f.Target, "branch", "-d", "--", "agent/rewritten");

        Assert.False(Directory.Exists(source));
        Assert.Equal("unresolved", Source(await f.Inspect("agent/rewritten")).GetProperty("resolution").GetString());
    }

    [Fact]
    public async Task SourceAmendedAfterIntegration_ShouldBeRetained()
    {
        using var f = await CreateAsync();
        var source = await f.Add("agent/amended", "amended");
        await f.Change(source, "feature.txt", "integrated");
        await f.Merge("agent/amended", "--no-ff");
        var integrated = await f.Ref("agent/amended");
        File.WriteAllText(Path.Combine(source, "feature.txt"), "newer work");
        await f.Git(source, "commit", "--all", "--amend", "--no-edit");

        await f.Gate("agent/amended", source, integrated, "integrated-source-changed-or-missing");
        await f.Gate("agent/amended", source, await f.Ref("agent/amended"), "source-ancestry-unproven");
    }

    [Theory]
    [InlineData("staged")]
    [InlineData("unstaged")]
    [InlineData("untracked")]
    public async Task MergedSourceWithUncommittedChanges_ShouldBeRetained(string change)
    {
        using var f = await CreateAsync();
        var source = await f.Add("agent/busy", "busy");
        await f.Change(source, "done.txt", "done");
        await f.Merge("agent/busy", "--ff-only");
        var changed = Path.Combine(source, change == "untracked" ? "draft.txt" : "done.txt");
        File.WriteAllText(changed, "more work");
        if (change == "staged") await f.Git(source, "add", "--", "done.txt");

        await f.Gate("agent/busy", source, await f.Ref("agent/busy"), "source-state-unverified-or-dirty");

        Assert.NotEqual(0, (await f.TryGit(f.Target, "worktree", "remove", "--", source)).Code);
        Assert.Equal("more work", File.ReadAllText(changed));
    }

    [Fact]
    public async Task UnmergedSource_ShouldBeRetained()
    {
        using var f = await CreateAsync();
        var source = await f.Add("agent/unmerged", "unmerged");
        await f.Change(source, "pending.txt", "pending");

        await f.Gate("agent/unmerged", source, await f.Ref("agent/unmerged"), "source-ancestry-unproven");
    }

    [Fact]
    public async Task PrimaryWorktree_ShouldBeRetainedWhenTheTargetIsALinkedWorktree()
    {
        using var f = await CreateAsync();
        var target = await f.Add("integration", "integration");
        var tip = await f.Ref("delivery");

        var result = await f.Tool("cleanup-check", target, "refs/heads/integration", tip, "refs/heads/delivery", tip, f.Target, "refs/heads/trunk", "--quiet");

        Assert.Equal(1, result.Code);
        using var document = JsonDocument.Parse(result.Output);
        Assert.True(Has(document.RootElement.GetProperty("blockers"), "protected-worktree"), result.Output);
    }
}
