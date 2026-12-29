using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests.Skills;

/// <summary>Selections resolve to explicit, ignored, regular files in the primary checkout, or nothing changes.</summary>
[Trait("Category", "Integration")]
public class WorktreeHardlinkSelectionTest : Test
{
    public WorktreeHardlinkSelectionTest(ITestOutputHelper output) : base(output)
    {
    }

    [Fact]
    public async Task Add_ShouldPersistResolvedPathsOnceAndProvisionExistingWorktrees()
    {
        using var f = await WorktreeHardlinkFixture.CreateAsync();
        var (first, _) = await f.AddWorktreeAsync("first");
        var (second, _) = await f.AddWorktreeAsync("second");

        await f.ToolInAsync(first, 0, "add", "--match=*.snk", "--file=.local/settings.json");

        Assert.Equal(["a.snk", "b.snk", ".local/settings.json"], await f.ConfiguredAsync());
        foreach (var worktree in new[] { first, second })
        {
            Assert.All(["a.snk", "b.snk", ".local/settings.json"], file => Assert.True(f.Shares(worktree, file), $"{file} in {worktree}"));
            Assert.False(File.Exists(Path.Combine(worktree, "nested", "c.snk")), "a root pattern does not reach other directories");
        }

        File.Delete(Path.Combine(second, "a.snk"));
        await f.ToolAsync(0, "add", "--file=a.snk", "--match=./*.snk");
        Assert.Equal(["a.snk", "b.snk", ".local/settings.json"], await f.ConfiguredAsync());
        Assert.True(f.Shares(second, "a.snk"), "a repeated selection restores the missing link");
    }

    [Fact]
    public async Task All_ShouldProvisionEveryIgnoredFileRecursivelyWithoutConfirmation()
    {
        using var f = await WorktreeHardlinkFixture.CreateAsync();
        await File.AppendAllTextAsync(f.InPrimary(".gitignore"), "bin/\n/worktrees/\n", TestContext.Current.CancellationToken);
        await f.GitAsync(f.Primary, "commit", "--all", "-m", "ignore output");
        f.Write("src/app/bin/one.dll", "output");
        f.Write("src/app/bin/two æ.dll", "output");
        f.Write("src/app/bin/deep/three.dll", "output");
        // A worktree below an ignored directory of the primary checkout holds files of its own, which are never sources.
        var (inner, _) = await f.AddWorktreeAsync("primary/worktrees/inner");
        await File.WriteAllTextAsync(Path.Combine(inner, "own.snk"), "own", TestContext.Current.CancellationToken);

        await f.ToolAsync(0, "add", "--match=**");

        string[] expected = ["a.snk", "b.snk", ".local/settings.json", "nested/c.snk", "src/app/bin/one.dll", "src/app/bin/two æ.dll", "src/app/bin/deep/three.dll"];
        Assert.Equal(expected.Order(StringComparer.Ordinal), (await f.ConfiguredAsync()).Order(StringComparer.Ordinal));
        var (later, _) = await f.AddWorktreeAsync("later");
        Assert.All(expected, file => Assert.True(f.Shares(inner, file) && f.Shares(later, file), file));
    }

    [Fact]
    public async Task Filters_ShouldConstrainARecursiveSelection()
    {
        using var f = await WorktreeHardlinkFixture.CreateAsync();
        f.Write("nested/deep/d.snk", "dummy d");
        f.Write("nested/deep/A.snk", "dummy a");

        Assert.Equal([".local/settings.json", "a.snk", "b.snk"], Eligible(await f.ToolAsync(0, "preview", "--match=**", "--exclude=Nested/")).Order(StringComparer.Ordinal));
        Assert.Equal([".local/settings.json", "b.snk", "nested/c.snk", "nested/deep/d.snk"],
            Eligible(await f.ToolAsync(0, "preview", "--exclude=a.snk", "--match=**")).Order(StringComparer.Ordinal));
        Assert.Equal(["nested/c.snk"], Eligible(await f.ToolAsync(0, "preview", "--match=nested/**", "--exclude=nested/deep")));
    }

    [Fact]
    public async Task All_ShouldFollowEveryEffectiveIgnoreSourceWithoutBroadeningAPattern()
    {
        using var f = await WorktreeHardlinkFixture.CreateAsync();
        f.Write(".gitignore", "/anchored.txt\nsrc/*.key\nlogs/*\n!logs/keep.txt\n");
        f.Write("src/.gitignore", "/only.txt\n*.nest\n!keep.nest\n");
        f.Write(".git/info/exclude", "*.private\n");
        await File.WriteAllTextAsync(Path.Combine(f.Root, "global-ignore"), "*.global\n!c.private\n", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(f.Root, "command-ignore"), "*.command\n", TestContext.Current.CancellationToken);
        await f.GitAsync(f.Primary, "config", "--global", "core.excludesFile", Path.Combine(f.Root, "global-ignore").Replace('\\', '/'));
        string[] always = ["anchored.txt", "b.private", "c.private", "logs/drop.txt", "src/a.nest", "src/deep/b.nest", "src/one.key", "src/only.txt"];
        string[] never = ["src/anchored.txt", "root.key", "src/deep/two.key", "logs/keep.txt", "src/logs/x.txt", "src/deep/only.txt", "src/keep.nest", "root.nest", "plain.txt"];
        foreach (var file in (string[])[.. always, .. never, "src/a.global", "src/a.command"])
        {
            f.Write(file, "dummy");
        }

        Assert.Equal(new[] { "src/a.global" }.Concat(always).Order(StringComparer.Ordinal), Eligible(await f.ToolAsync(0, "preview", "--match=**")).Order(StringComparer.Ordinal));

        // Settings for a single command replace the global ones, as they do for Git itself.
        var single = await f.GitAsync(f.Primary, "-c", $"core.excludesFile={Path.Combine(f.Root, "command-ignore").Replace('\\', '/')}",
            "-c", "alias.hardlink=!sh ../worktree-hardlink.sh", "hardlink", "preview", "--match=**");
        Assert.Equal(new[] { "src/a.command" }.Concat(always).Order(StringComparer.Ordinal), Eligible(single).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Preview_ShouldListEligibleFilesOfOneDirectoryWithoutChanges()
    {
        using var f = await WorktreeHardlinkFixture.CreateAsync();
        var (worktree, _) = await f.AddWorktreeAsync("first");

        var rootPreview = await f.ToolAsync(0, "preview", "--match=*");
        var directoryPreview = await f.ToolAsync(0, "preview", "--match=nested/*");

        Assert.Equal(["a.snk", "b.snk"], Eligible(rootPreview));
        Assert.Equal(["nested/c.snk"], Eligible(directoryPreview));
        await f.ToolAsync(1, "preview", "--match=.local");
        Assert.Empty(await f.ConfiguredAsync());
        Assert.False(File.Exists(f.HookPath) || File.Exists(Path.Combine(worktree, "a.snk")), "a preview changes nothing");
    }

    [Fact]
    public async Task Add_ShouldRejectUnsafeOrIneligibleSelectionsBeforeAnyChange()
    {
        using var f = await WorktreeHardlinkFixture.CreateAsync();
        f.Write("untracked.txt", "not ignored");
        await File.WriteAllTextAsync(Path.Combine(f.Root, "outside.snk"), "outside", TestContext.Current.CancellationToken);
        var outside = Directory.CreateDirectory(Path.Combine(f.Root, "outside")).FullName;
        await File.WriteAllTextAsync(Path.Combine(outside, "d.snk"), "outside", TestContext.Current.CancellationToken);
        await DirectoryLink.CreateAsync(f.InPrimary("linked"), outside);
        string[] selections =
        [
            "--file=../outside.snk", $"--file={f.InPrimary("a.snk").Replace('\\', '/')}", "--file=nested/../a.snk", "--file=nested\\c.snk",
            "--file=.git/config", "--file=.local", "--file=public.snk", "--file=untracked.txt", "--file=missing.snk", "--file=linked/d.snk",
            "--match=**/c.snk", "--match=nested/**.snk", "--exclude=../x", "--match=linked/**", "--match=*/c.snk", "--match=../*.snk", "--match=linked/*", "--match=*.none", "--match=public.*",
        ];

        // Independent read-only refusals, bounded to keep process starts modest.
        await Parallel.ForEachAsync(selections, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = TestContext.Current.CancellationToken },
            async (selection, _) => await f.ToolAsync(1, "add", "--file=a.snk", selection));

        Assert.Empty(await f.ConfiguredAsync());
        Assert.False(File.Exists(f.HookPath), "no hook was installed");
        await f.ToolAsync(2, "add");
        await f.ToolAsync(2, "add", "--exclude=a.snk");
    }

    [Fact]
    public async Task Commands_ShouldRefuseARepositoryWithoutPrimaryCheckout()
    {
        using var f = await WorktreeHardlinkFixture.CreateAsync();
        var bare = Path.Combine(f.Root, "bare.git");
        await f.GitAsync(f.Root, "clone", "--quiet", "--bare", f.Primary, bare);

        Assert.Contains("primary checkout", await f.ToolInAsync(bare, 1, "add", "--file=a.snk"), StringComparison.Ordinal);
    }

    private static string[] Eligible(string output) => output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
        .Where(line => line.StartsWith("eligible ", StringComparison.Ordinal)).Select(line => line["eligible ".Length..].Trim()).ToArray();
}
