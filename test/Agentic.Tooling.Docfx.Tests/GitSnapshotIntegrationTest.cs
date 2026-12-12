using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Docfx.Tests;

public sealed class GitSnapshotIntegrationTest(ITestOutputHelper output) : Test(output)
{
    [Fact]
    public async Task ChangedPaths_ShouldMatchIndependentHeadDiffAndUntrackedListingAsync()
    {
        using var temp = new TempDirectory();
        temp.Write(".gitignore", "ignored.md\n");
        temp.Write("renamed-from.md", "rename me\n");
        temp.Write("restored.md", "original\n");
        temp.Write("removed.md", "remove me\n");
        var ct = TestContext.Current.CancellationToken;
        await DocfxEnvironment.InitGitRepoAsync(temp.Path, ct);

        await GitAsync(temp, "mv", "renamed-from.md", "renamed-to.md");
        temp.Write("restored.md", "changed\n");
        await GitAsync(temp, "add", "restored.md");
        temp.Write("restored.md", "original\n");
        File.Delete(temp.Combine("removed.md"));
        temp.Write("untracked.md", "new\n");
        temp.Write("intent-to-add.md", "new\n");
        await GitAsync(temp, "add", "-N", "intent-to-add.md");
        temp.Write("ignored.md", "ignored\n");

        var diff = await GitAsync(temp, "diff", "--name-only", "--no-renames", "--diff-filter=ACDMRTUXB", "HEAD");
        var untracked = await GitAsync(temp, "ls-files", "--others", "--exclude-standard");
        var expected = (diff + untracked).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(name => temp.Combine(name)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var runner = CreateRunner();
        var snapshot = DocfxValidator.GetGitState(temp.Path, runner, includeChangedFiles: true);

        Assert.True(snapshot.RepositoryFound);
        Assert.True(snapshot.Available);
        Assert.NotNull(snapshot.ChangedFiles);
        Assert.True(expected.SetEquals(snapshot.ChangedFiles));
        Assert.Contains(temp.Combine("renamed-from.md"), snapshot.ChangedFiles);
        Assert.Contains(temp.Combine("renamed-to.md"), snapshot.ChangedFiles);
        Assert.Contains(temp.Combine("untracked.md"), snapshot.ChangedFiles);
        Assert.Contains(temp.Combine("restored.md"), snapshot.Staged);
        Assert.DoesNotContain(temp.Combine("restored.md"), snapshot.ChangedFiles);
        Assert.DoesNotContain(temp.Combine("ignored.md"), snapshot.ChangedFiles);
        Assert.Equal(6, runner.SnapshotCounts()["git"]);
    }

    [Fact]
    public async Task GitDiscovery_ShouldDistinguishANonRepositoryFromAnUnbornBranchAsync()
    {
        using var temp = new TempDirectory();
        temp.Write("untracked.md", "new\n");
        var outsideRunner = CreateRunner();
        var outside = DocfxValidator.GetGitState(temp.Path, outsideRunner, includeChangedFiles: true);
        Assert.False(outside.RepositoryFound);
        Assert.Empty(outside.Untracked);
        Assert.Null(outside.ChangedFiles);
        Assert.Equal(1, outsideRunner.SnapshotCounts()["git"]);

        await GitAsync(temp, "init", "-q");
        var unbornRunner = CreateRunner();
        var unborn = DocfxValidator.GetGitState(temp.Path, unbornRunner, includeChangedFiles: true);
        Assert.True(unborn.RepositoryFound);
        Assert.False(unborn.Available);
        Assert.Equal(temp.Combine("untracked.md"), Assert.Single(unborn.Untracked));
        Assert.Null(unborn.ChangedFiles);
        Assert.Equal(2, unbornRunner.SnapshotCounts()["git"]);
    }

    private static DocfxProcessRunner CreateRunner() => new([ProcessPermission.Git], TimeSpan.FromSeconds(30), quietProgress: true);

    private static async Task<string> GitAsync(TempDirectory directory, params string[] arguments)
    {
        var result = await DocfxEnvironment.RunGitAsync(directory.Path, arguments, TestContext.Current.CancellationToken);
        Assert.True(result.ExitCode == 0, result.StdErr);
        return result.StdOut;
    }
}
