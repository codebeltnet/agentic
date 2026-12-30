using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests.Skills;

/// <summary>The installed hook provisions new worktrees on its own, preserves what exists and never fails a checkout.</summary>
[Trait("Category", "Integration")]
public class WorktreeHardlinkProvisioningTest : Test
{
    public WorktreeHardlinkProvisioningTest(ITestOutputHelper output) : base(output)
    {
    }

    [Fact]
    public async Task Hook_ShouldProvisionNewWorktreesWithoutTheSkillAndLeaveSwitchesAndRemovalSafe()
    {
        using var f = await WorktreeHardlinkFixture.CreateAsync();
        await f.ToolAsync(0, "add", "--file=a.snk", "--file=.local/settings.json");
        File.Delete(f.Script);

        var (worktree, _) = await f.AddWorktreeAsync("new");
        Assert.True(f.Shares(worktree, "a.snk") && f.Shares(worktree, ".local/settings.json"), "native worktree creation provisions both files");

        var quiet = await f.GitAsync(worktree, "switch", "-c", "other");
        Assert.DoesNotContain("a.snk", quiet, StringComparison.Ordinal);
        await f.GitAsync(f.Primary, "switch", "-c", "primary-branch");
        Assert.True(f.Shares(worktree, "a.snk"), "switching branches keeps the link");
        Assert.Equal(["a.snk", ".local/settings.json"], await f.ConfiguredAsync());

        await f.GitAsync(f.Primary, "worktree", "remove", worktree);
        Assert.False(Directory.Exists(worktree));
        Assert.Equal("dummy a", await File.ReadAllTextAsync(f.InPrimary("a.snk"), TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("sha1")]
    [InlineData("sha256")]
    public async Task Hook_ShouldStartTheScriptOnlyForAnInitialCheckout(string objectFormat)
    {
        using var f = await WorktreeHardlinkFixture.CreateAsync(objectFormat);
        await f.ToolAsync(0, "add", "--file=a.snk");
        await File.AppendAllTextAsync(f.InPrimary(".gitignore"), "# second\n", TestContext.Current.CancellationToken);
        await f.GitAsync(f.Primary, "commit", "--all", "-m", "second");
        await File.WriteAllTextAsync(f.InPrimary(".git/git-worktree-hardlink.sh"), "echo provisioning-started\n", TestContext.Current.CancellationToken);

        var (worktree, output) = await f.AddWorktreeAsync("new");
        Assert.Contains("provisioning-started", output, StringComparison.Ordinal);
        Assert.Contains("provisioning-started", await f.GitAsync(f.Primary, "worktree", "add", "--detach", Path.Combine(f.Root, "detached")), StringComparison.Ordinal);

        string[][] ordinary = [["switch", "-c", "other"], ["switch", "--detach", "HEAD~1"], ["switch", "new"], ["checkout", "--", ".gitignore"]];
        foreach (var arguments in ordinary)
        {
            Assert.DoesNotContain("provisioning-started", await f.GitAsync(worktree, arguments), StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("outside")]
    [InlineData("primary/other")]
    public async Task VolumePathJunction_ShouldBeRefusedAsSourceAndDestination(string relativeTarget)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Junctions exist only on Windows.");
        using var f = await WorktreeHardlinkFixture.CreateAsync();
        var (worktree, _) = await f.AddWorktreeAsync("first");
        var target = Directory.CreateDirectory(Path.Combine(f.Root, relativeTarget)).FullName;
        await File.WriteAllTextAsync(Path.Combine(target, "d.snk"), "elsewhere", TestContext.Current.CancellationToken);
        await CreateVolumeJunctionAsync(f.InPrimary("joined"), target);
        await CreateVolumeJunctionAsync(Path.Combine(worktree, ".local"), target);

        await f.ToolAsync(1, "add", "--file=joined/d.snk");
        await f.ToolAsync(1, "add", "--match=joined/**");
        Assert.Empty(await f.ConfiguredAsync());

        Assert.Matches(@"conflict\s+\.local/settings\.json", await f.ToolAsync(1, "add", "--file=.local/settings.json"));
        Assert.Equal(["d.snk"], Directory.EnumerateFileSystemEntries(target).Select(Path.GetFileName));
    }

    [Fact]
    public async Task Add_ShouldKeepConflictingDestinationsAndSkipBranchesThatTrackTheFile()
    {
        using var f = await WorktreeHardlinkFixture.CreateAsync();
        var (worktree, _) = await f.AddWorktreeAsync("conflict");
        var (tracking, _) = await f.AddWorktreeAsync("tracking");
        var (redirected, _) = await f.AddWorktreeAsync("redirected");
        // Same content on purpose: only file identity proves a link.
        await File.WriteAllTextAsync(Path.Combine(worktree, "a.snk"), "dummy a", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(tracking, "a.snk"), "tracked here", TestContext.Current.CancellationToken);
        await f.GitAsync(tracking, "add", "--force", "a.snk");
        File.Delete(Path.Combine(tracking, "a.snk"));
        var outside = Directory.CreateDirectory(Path.Combine(f.Root, "outside")).FullName;
        await DirectoryLink.CreateAsync(Path.Combine(redirected, ".local"), outside);

        var output = await f.ToolAsync(1, "add", "--file=a.snk", "--file=.local/settings.json");

        Assert.Matches(@"conflict\s+a\.snk", output);
        Assert.Matches(@"skipped\s+a\.snk", output);
        Assert.Matches(@"conflict\s+\.local/settings\.json", output);
        Assert.False(f.Shares(worktree, "a.snk"), "an equal copy is not a link and stays");
        Assert.Equal("dummy a", await File.ReadAllTextAsync(Path.Combine(worktree, "a.snk"), TestContext.Current.CancellationToken));
        Assert.False(File.Exists(Path.Combine(tracking, "a.snk")), "a tracked path is not provisioned");
        Assert.Empty(Directory.EnumerateFileSystemEntries(outside));
        Assert.True(f.Shares(redirected, "a.snk"), "other files are still provisioned");
    }

    [Fact]
    public async Task Add_ShouldReportADirectoryThatBlocksAFileEvenWhenItTracksFiles()
    {
        using var f = await WorktreeHardlinkFixture.CreateAsync();
        await File.AppendAllTextAsync(f.InPrimary(".gitignore"), "settings\n", TestContext.Current.CancellationToken);
        await f.GitAsync(f.Primary, "commit", "--all", "-m", "ignore settings");
        f.Write("settings", "dummy settings");
        var (worktree, _) = await f.AddWorktreeAsync("blocked");
        Directory.CreateDirectory(Path.Combine(worktree, "settings"));
        await File.WriteAllTextAsync(Path.Combine(worktree, "settings", "default.json"), "tracked", TestContext.Current.CancellationToken);
        await f.GitAsync(worktree, "add", "--force", "settings/default.json");

        Assert.Matches(@"conflict\s+settings", await f.ToolAsync(1, "add", "--file=settings"));
        Assert.True(Directory.Exists(Path.Combine(worktree, "settings")), "the directory stays");
    }

    [Theory]
    [InlineData("echo 'Operation not supported' >&2; exit 1", "Operation not supported")]
    [InlineData("cp \"$1\" \"$2\"", "did not create a hard link")]
    public async Task Add_ShouldReportAFilesystemWithoutHardLinksAndLeaveNoSubstitute(string ln, string expected)
    {
        using var f = await WorktreeHardlinkFixture.CreateAsync();
        var (worktree, _) = await f.AddWorktreeAsync("first");

        var output = await f.ToolWithLnAsync(ln, 1, "add", "--file=a.snk");

        Assert.Contains(expected, output, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(worktree, "a.snk")), "no copy replaces the link");
        Assert.Equal("dummy a", await File.ReadAllTextAsync(f.InPrimary("a.snk"), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Add_ShouldSkipAPresentFileThatTheWorktreeTracks()
    {
        using var f = await WorktreeHardlinkFixture.CreateAsync();
        var (tracking, _) = await f.AddWorktreeAsync("tracking");
        await File.WriteAllTextAsync(Path.Combine(tracking, "a.snk"), "tracked here", TestContext.Current.CancellationToken);
        await f.GitAsync(tracking, "add", "--force", "a.snk");

        var output = await f.ToolAsync(0, "add", "--file=a.snk");

        Assert.Matches(@"skipped\s+a\.snk", output);
        Assert.DoesNotMatch(@"conflict\s", output);
        Assert.False(f.Shares(tracking, "a.snk"), "a tracked file is not provisioned");
        Assert.Equal("tracked here", await File.ReadAllTextAsync(Path.Combine(tracking, "a.snk"), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Status_ShouldReportALinkedFileThatACommitCouldInclude()
    {
        using var f = await WorktreeHardlinkFixture.CreateAsync();
        var (worktree, _) = await f.AddWorktreeAsync("first");
        await f.ToolAsync(0, "add", "--file=a.snk", "--file=b.snk");
        await f.ToolAsync(0, "status");
        await File.WriteAllTextAsync(Path.Combine(worktree, ".gitignore"), "b.snk\n", TestContext.Current.CancellationToken);

        var output = await f.ToolAsync(1, "status");

        Assert.Matches(@"exposed\s+a\.snk in .*first", output);
        Assert.DoesNotMatch(@"exposed\s+b\.snk", output);
        Assert.True(f.Shares(worktree, "a.snk"), "status changes nothing");
    }

    [Fact]
    public async Task UnavailableWorktree_ShouldMakeAddAndStatusIncomplete()
    {
        using var f = await WorktreeHardlinkFixture.CreateAsync();
        var (away, _) = await f.AddWorktreeAsync("away");
        var (worktree, _) = await f.AddWorktreeAsync("first");
        await f.GitAsync(f.Primary, "worktree", "lock", away);
        Directory.Move(away, away + "-moved");
        await f.ToolAsync(0, "status");

        await f.ToolAsync(1, "add", "--file=a.snk");

        Assert.True(f.Shares(worktree, "a.snk"), "other worktrees are still provisioned");
        await f.ToolAsync(1, "status");
        Directory.Move(away + "-moved", away);
        await f.ToolAsync(0, "add", "--file=a.snk");
        Assert.True(f.Shares(away, "a.snk"));
    }

    [Fact]
    public async Task Add_ShouldProvisionOtherFilesWhenOnePathLiesInAnUninitializedSubmodule()
    {
        using var f = await WorktreeHardlinkFixture.CreateAsync();
        var (worktree, _) = await f.AddWorktreeAsync("first");
        await f.GitAsync(worktree, "rm", "--quiet", "--cached", "public.snk");
        await f.GitAsync(worktree, "update-index", "--add", "--cacheinfo", $"160000,{(await f.GitAsync(worktree, "rev-parse", "HEAD")).Trim()},nested");
        await File.WriteAllTextAsync(Path.Combine(worktree, ".gitmodules"), "[submodule \"nested\"]\n\tpath = nested\n\turl = ../nested\n", TestContext.Current.CancellationToken);
        Directory.CreateDirectory(Path.Combine(worktree, "nested"));

        var output = await f.ToolAsync(1, "add", "--file=a.snk", "--file=nested/c.snk");

        Assert.Matches(@"conflict\s+nested/c\.snk", output);
        Assert.True(f.Shares(worktree, "a.snk"));
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(worktree, "nested")));
    }

    /// <summary>Creates a junction to a volume GUID path, which a POSIX shell on Windows does not recognize as a link.</summary>
    private static async Task CreateVolumeJunctionAsync(string path, string target)
    {
        var root = Path.GetPathRoot(target)!;
        var volume = await SkillScript.RunAsync("mountvol", [root, "/L"], root, new Dictionary<string, string>(), TestContext.Current.CancellationToken);
        Assert.True(volume.ExitCode == 0, volume.Stdout + volume.Stderr);
        await DirectoryLink.CreateAsync(path, volume.Stdout.Trim() + target[root.Length..]);
    }

    [Fact]
    public async Task Hook_ShouldReportAMissingSourceWithoutFailingWorktreeCreation()
    {
        using var f = await WorktreeHardlinkFixture.CreateAsync();
        await f.ToolAsync(0, "add", "--file=a.snk");
        File.Delete(f.InPrimary("a.snk"));
        await f.GitAsync(f.Primary, "config", "--local", "--add", "localworktree.linkFile", "../outside.snk");

        var (worktree, output) = await f.AddWorktreeAsync("new");

        Assert.Matches(@"unavailable\s+a\.snk", output);
        Assert.Matches(@"invalid\s+\.\./outside\.snk", output);
        Assert.False(File.Exists(Path.Combine(worktree, "a.snk")));
    }
}
