using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests.Skills;

/// <summary>Installation and removal respect the effective hooks directory and every hook that belongs to someone else.</summary>
[Trait("Category", "Integration")]
public class WorktreeHardlinkHookTest : Test
{
    public WorktreeHardlinkHookTest(ITestOutputHelper output) : base(output)
    {
    }

    [Fact]
    public async Task Uninstall_ShouldProceedWhenOnlyTheOwnedHookIsActiveAndKeepLinks()
    {
        using var f = await WorktreeHardlinkFixture.CreateAsync();
        var (worktree, _) = await f.AddWorktreeAsync("first");
        var sample = f.WriteHook(f.HookPath.Replace("post-checkout", "pre-commit.sample", StringComparison.Ordinal), "#!/bin/sh\n");
        await f.GitAsync(f.Primary, "config", "--local", "localworktree.other", "kept");
        await f.ToolAsync(0, "add", "--file=a.snk");

        await f.ToolAsync(0, "uninstall");

        Assert.False(File.Exists(f.HookPath));
        Assert.True(File.Exists(sample));
        Assert.False(File.Exists(f.InPrimary(".git/git-worktree-hardlink.sh")));
        Assert.Empty(await f.ConfiguredAsync());
        Assert.Contains("kept", await f.GitAsync(f.Primary, "config", "--local", "localworktree.other"), StringComparison.Ordinal);
        Assert.True(f.Shares(worktree, "a.snk"), "existing links stay");
        Assert.False(File.Exists(Path.Combine((await f.AddWorktreeAsync("later")).Path, "a.snk")));
        await f.ToolAsync(0, "uninstall");
    }

    [Theory]
    [InlineData("#!/bin/sh\necho foreign-ran\nexit 0\n")]
    [InlineData("#!/usr/bin/env bash\necho foreign-ran")]
    [InlineData("#!/bin/sh\n# CRLF\r\necho foreign-ran #\r\n")]
    public async Task SharedPostCheckoutHook_ShouldNeedConfirmationAndSurviveByteForByte(string foreign)
    {
        using var f = await WorktreeHardlinkFixture.CreateAsync();
        f.WriteHook(f.HookPath, foreign);

        await f.ToolAsync(3, "add", "--file=a.snk");
        Assert.Equal(foreign, await ReadAsync(f.HookPath));
        Assert.Empty(await f.ConfiguredAsync());

        await f.ToolAsync(0, "add", "--confirm", "--file=a.snk");
        await f.ToolAsync(0, "add", "--file=a.snk");
        var (worktree, output) = await f.AddWorktreeAsync("new");
        Assert.True(f.Shares(worktree, "a.snk"));
        Assert.Contains("foreign-ran", output, StringComparison.Ordinal);

        await f.ToolAsync(3, "uninstall");
        Assert.Equal(["a.snk"], await f.ConfiguredAsync());
        await f.ToolAsync(0, "uninstall", "--confirm");
        Assert.Equal(foreign, await ReadAsync(f.HookPath));
        Assert.Empty(await f.ConfiguredAsync());
    }

    [Fact]
    public async Task Uninstall_ShouldAskWhenAnotherHookIsActiveAndRefuseAChangedBlock()
    {
        using var f = await WorktreeHardlinkFixture.CreateAsync();
        await f.ToolAsync(0, "add", "--file=a.snk");
        var other = f.WriteHook(f.HookPath.Replace("post-checkout", "pre-commit", StringComparison.Ordinal), "#!/bin/sh\nexit 0\n");
        var installed = await ReadAsync(f.HookPath);

        Assert.Contains("pre-commit", await f.ToolAsync(3, "uninstall"), StringComparison.Ordinal);
        f.WriteHook(f.HookPath, installed.Replace(") || :", ") || exit 1", StringComparison.Ordinal));
        await f.ToolAsync(1, "uninstall", "--confirm");
        Assert.Equal(["a.snk"], await f.ConfiguredAsync());

        f.WriteHook(f.HookPath, installed);
        await f.ToolAsync(0, "uninstall", "--confirm");
        Assert.False(File.Exists(f.HookPath));
        Assert.Equal("#!/bin/sh\nexit 0\n", await ReadAsync(other));
    }

    [Fact]
    public async Task CustomHooksDirectoryOutsideTheRepository_ShouldBeTreatedAsShared()
    {
        using var f = await WorktreeHardlinkFixture.CreateAsync();
        var hooks = Directory.CreateDirectory(Path.Combine(f.Root, "shared hooks")).FullName;
        await f.GitAsync(f.Primary, "config", "--global", "core.hooksPath", hooks.Replace('\\', '/'));

        await f.ToolAsync(3, "add", "--file=a.snk");
        Assert.Empty(Directory.EnumerateFileSystemEntries(hooks));
        await f.ToolAsync(0, "add", "--confirm", "--file=a.snk");
        Assert.True(f.Shares((await f.AddWorktreeAsync("new")).Path, "a.snk"), "the effective hooks directory is used");
        Assert.False(File.Exists(f.HookPath));

        await f.ToolAsync(3, "uninstall");
        await f.ToolAsync(0, "uninstall", "--confirm");
        Assert.Empty(Directory.EnumerateFileSystemEntries(hooks));
    }

    [Fact]
    public async Task DefaultHooksDirectoryThatLinksElsewhere_ShouldBeTreatedAsShared()
    {
        using var f = await WorktreeHardlinkFixture.CreateAsync();
        var hooks = Directory.CreateDirectory(Path.Combine(f.Root, "shared")).FullName;
        await DirectoryLink.CreateAsync(Path.GetDirectoryName(f.HookPath)!, hooks);

        await f.ToolAsync(3, "add", "--file=a.snk");
        Assert.Empty(Directory.EnumerateFileSystemEntries(hooks));
        await f.ToolAsync(0, "add", "--confirm", "--file=a.snk");

        await f.ToolAsync(3, "uninstall");
        Assert.Single(Directory.EnumerateFileSystemEntries(hooks));
        await f.ToolAsync(0, "uninstall", "--confirm");
        Assert.Empty(Directory.EnumerateFileSystemEntries(hooks));
    }

    [Fact]
    public async Task Uninstall_ShouldKeepASharedHookThatOnlyAnotherRepositoryInstalled()
    {
        using var f = await WorktreeHardlinkFixture.CreateAsync();
        var hooks = Directory.CreateDirectory(Path.Combine(f.Root, "shared")).FullName;
        var other = Directory.CreateDirectory(Path.Combine(f.Root, "other")).FullName;
        await f.GitAsync(other, "init", "--template=");
        await f.GitAsync(f.Primary, "config", "--global", "core.hooksPath", hooks.Replace('\\', '/'));
        await f.ToolAsync(0, "add", "--confirm", "--file=a.snk");

        await f.ToolInAsync(other, 0, "uninstall", "--confirm");

        Assert.True(f.Shares((await f.AddWorktreeAsync("new")).Path, "a.snk"), "the installing repository keeps its hook");
    }

    [Fact]
    public async Task Uninstall_ShouldChangeNothingWhileTheConfigurationIsLocked()
    {
        using var f = await WorktreeHardlinkFixture.CreateAsync();
        await f.ToolAsync(0, "add", "--file=a.snk");
        var held = f.Write(".git/config.lock", string.Empty);

        await f.ToolAsync(1, "uninstall");

        Assert.True(File.Exists(held), "a lock of another process stays");
        Assert.True(f.Shares((await f.AddWorktreeAsync("new")).Path, "a.snk"), "provisioning still works");
        File.Delete(held);
        await f.ToolAsync(0, "uninstall");
        Assert.False(File.Exists(f.HookPath));
        Assert.False(File.Exists(held));
        Assert.Empty(await f.ConfiguredAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HooksDirectoryInsideAWorkingTree_ShouldStayUntouchedWhileExistingWorktreesAreProvisioned(bool absolute)
    {
        using var f = await WorktreeHardlinkFixture.CreateAsync();
        var (worktree, _) = await f.AddWorktreeAsync("first");
        var hooks = Directory.CreateDirectory(f.InPrimary(".githooks")).FullName;
        await f.GitAsync(f.Primary, "config", "core.hooksPath", absolute ? hooks.Replace('\\', '/') : ".githooks");

        await f.ToolAsync(1, "add", "--file=a.snk");

        Assert.Empty(Directory.EnumerateFileSystemEntries(hooks));
        Assert.False(File.Exists(f.HookPath), "a hook that Git ignores is not installed");
        Assert.True(f.Shares(worktree, "a.snk"));
        await f.ToolAsync(0, "uninstall");
    }

    [Fact]
    public async Task ExistingHookInAnotherLanguage_ShouldBeLeftAlone()
    {
        using var f = await WorktreeHardlinkFixture.CreateAsync();
        f.WriteHook(f.HookPath, "#!/usr/bin/env python3\nprint('foreign')\n");

        await f.ToolAsync(1, "add", "--confirm", "--file=a.snk");

        Assert.Equal("#!/usr/bin/env python3\nprint('foreign')\n", await ReadAsync(f.HookPath));
    }

    [Fact]
    public async Task ExistingShebangWithoutLineBreak_ShouldStayRunnableAndUninstallCleanly()
    {
        using var f = await WorktreeHardlinkFixture.CreateAsync();
        f.WriteHook(f.HookPath, "#!/bin/sh");

        await f.ToolAsync(0, "add", "--confirm", "--file=a.snk");

        Assert.StartsWith("#!/bin/sh\n# >>> git-worktree-hardlink >>>", await ReadAsync(f.HookPath), StringComparison.Ordinal);
        var (worktree, _) = await f.AddWorktreeAsync("new");
        Assert.True(f.Shares(worktree, "a.snk"), "the hook still runs after its shebang");

        await f.ToolAsync(3, "uninstall");
        await f.ToolAsync(0, "uninstall", "--confirm");
        Assert.Equal("#!/bin/sh", (await ReadAsync(f.HookPath)).TrimEnd());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BlockInAHookThatTheUserMaintains_ShouldCountAsActiveAndSurviveUninstall(bool absolute)
    {
        using var f = await WorktreeHardlinkFixture.CreateAsync();
        await f.ToolAsync(0, "add", "--file=a.snk");
        var block = await ReadAsync(f.HookPath);
        await f.ToolAsync(0, "uninstall");
        var hook = f.WriteHook(f.InPrimary(".githooks/post-checkout"), block);
        await f.GitAsync(f.Primary, "config", "core.hooksPath", absolute ? f.InPrimary(".githooks").Replace('\\', '/') : ".githooks");
        // Git runs the hook of the checkout in which the command is started, so the hook works before it is committed.
        await f.ToolAsync(0, "add", "--file=a.snk");
        Assert.True(f.Shares((await f.AddWorktreeAsync("uncommitted")).Path, "a.snk"));
        await f.GitAsync(f.Primary, "add", "--all");
        await f.GitAsync(f.Primary, "update-index", "--chmod=+x", ".githooks/post-checkout");
        await f.GitAsync(f.Primary, "commit", "-m", "hook");

        await f.ToolAsync(0, "add", "--file=a.snk");

        await f.ToolAsync(0, "status");
        Assert.True(f.Shares((await f.AddWorktreeAsync("new")).Path, "a.snk"));
        await f.ToolAsync(0, "uninstall", "--confirm");
        Assert.Equal(block, await ReadAsync(hook));
        Assert.False(File.Exists(Path.Combine((await f.AddWorktreeAsync("later")).Path, "a.snk")));
    }

    [Fact]
    public async Task WorktreeWithItsOwnHooksDirectory_ShouldBeNamedBecauseItsNewWorktreesMissTheHook()
    {
        using var f = await WorktreeHardlinkFixture.CreateAsync();
        var (worktree, _) = await f.AddWorktreeAsync("own-hooks");
        await f.AddWorktreeAsync("ordinary");
        await f.GitAsync(f.Primary, "config", "extensions.worktreeConfig", "true");
        await f.GitAsync(worktree, "config", "--worktree", "core.hooksPath", Directory.CreateDirectory(Path.Combine(f.Root, "own")).FullName.Replace('\\', '/'));

        var output = await f.ToolAsync(0, "add", "--file=a.snk");

        // The report treats both worktrees alike, apart from the one extra line that names the checkout with its own hooks.
        Assert.Equal(LinesNaming("/ordinary") + 1, LinesNaming("/own-hooks"));
        await f.GitAsync(worktree, "worktree", "add", "--detach", Path.Combine(f.Root, "missed"));
        Assert.False(File.Exists(Path.Combine(f.Root, "missed", "a.snk")), "the note is true");

        // Only the directory name, because Git reports the resolved path and the temporary directory may be a link.
        int LinesNaming(string directory) => output.Split('\n').Count(line => line.Contains(directory, StringComparison.Ordinal));
    }

    [Fact]
    public async Task WorktreeThatNamesTheSameHooksDirectory_ShouldNotBeReportedAsMissingTheHook()
    {
        using var f = await WorktreeHardlinkFixture.CreateAsync();
        var (worktree, _) = await f.AddWorktreeAsync("same-hooks");
        await f.GitAsync(f.Primary, "config", "extensions.worktreeConfig", "true");
        await f.ToolAsync(0, "add", "--file=a.snk");
        var before = await f.ToolAsync(0, "status");

        await f.GitAsync(worktree, "config", "--worktree", "core.hooksPath", Path.GetDirectoryName(f.HookPath)!.Replace('\\', '/'));

        Assert.Equal(before, await f.ToolAsync(0, "status"));
        await f.GitAsync(worktree, "worktree", "add", "--detach", Path.Combine(f.Root, "new"));
        Assert.True(f.Shares(Path.Combine(f.Root, "new"), "a.snk"), "the hook runs from that worktree");
    }

    [Fact]
    public async Task Uninstall_ShouldNotClaimToKeepABlockThatItRemovesFromTheOwnHooksDirectory()
    {
        using var f = await WorktreeHardlinkFixture.CreateAsync();
        await f.ToolAsync(0, "add", "--file=a.snk");
        await f.GitAsync(f.Primary, "config", "core.hooksPath", ".git/hooks");
        await f.ToolAsync(0, "status");

        var output = await f.ToolAsync(0, "uninstall");

        Assert.False(File.Exists(f.HookPath));
        Assert.DoesNotContain(output.Split('\n'), line => line.StartsWith("kept ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Uninstall_ShouldAskAboutHooksInARelativeDirectoryFromEveryLocation()
    {
        using var f = await WorktreeHardlinkFixture.CreateAsync();
        var (worktree, _) = await f.AddWorktreeAsync("first");
        await f.ToolAsync(0, "add", "--file=a.snk");
        f.WriteHook(f.InPrimary(".githooks/pre-commit"), "#!/bin/sh\nexit 0\n");
        await f.GitAsync(f.Primary, "config", "core.hooksPath", ".githooks");
        var below = Directory.CreateDirectory(f.InPrimary("below")).FullName;

        foreach (var location in new[] { f.Primary, below, worktree })
        {
            Assert.Contains("pre-commit", await f.ToolInAsync(location, 3, "uninstall"), StringComparison.Ordinal);
        }

        Assert.Equal(["a.snk"], await f.ConfiguredAsync());
    }

    [Fact]
    public async Task Add_ShouldChangeNothingWhileAnotherRunHoldsTheLockAndReleaseItsOwn()
    {
        using var f = await WorktreeHardlinkFixture.CreateAsync();
        var held = f.Write(".git/config.lock", string.Empty);

        await f.ToolAsync(1, "add", "--file=a.snk");
        Assert.False(File.Exists(f.HookPath));
        Assert.True(File.Exists(held), "a lock of another process stays");

        File.Delete(held);
        f.WriteHook(f.HookPath, "#!/bin/sh\necho foreign\n");
        await f.ToolAsync(3, "add", "--file=a.snk");
        Assert.False(File.Exists(held));
        await f.ToolInterruptedAsync("add", "--confirm", "--file=a.snk");
        Assert.False(File.Exists(held), "an interrupted run releases its lock");
        await f.ToolAsync(0, "add", "--confirm", "--file=a.snk");
    }

    private static Task<string> ReadAsync(string path) => File.ReadAllTextAsync(path, TestContext.Current.CancellationToken);
}
