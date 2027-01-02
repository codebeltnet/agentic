using Codebelt.Extensions.Xunit;
using Xunit;
using static Agentic.Tooling.Tests.Skills.InspectBranchFixture;

namespace Agentic.Tooling.Tests.Skills;

/// <summary>
/// The scope of an ordinary branch, against real Git histories. A summary once described the inverse of nine pull requests, because
/// the moving tip of the base branch replaced the merge base, so these cases assert the paths, statuses, endpoints and counts.
/// </summary>
[Trait("Category", "Integration")]
public sealed class InspectBranchScopeTest(ITestOutputHelper output) : Test(output)
{
    private static readonly string[] FeaturePaths = [.. Enumerable.Range(1, 7).Select(index => $"src/Integrity/Validator{index}.cs")];
    private static readonly string[] BasePaths = [.. Enumerable.Range(1, 38).Select(index => $"src/Other/Area{index:00}.cs")];

    [Fact]
    public async Task BranchAheadOfMain_ShouldCompareWithTheRemoteDefaultBranch()
    {
        using var git = new InspectBranchFixture();
        var root = git.Commit(OriginMain, null, [new("a.txt", "one\n")]);
        var first = git.Commit(Feature, root, [new("b.txt", "two\n")]);
        var head = git.Commit(Feature, first, [new("a.txt", "one\nmore\n")]);
        await git.ImportAsync();

        var (scope, rows) = await git.InspectAsync();

        Assert.Equal(("branch", "origin/main", "v1.1.0/feature"), (scope.Mode, scope.BaseRef, scope.HeadRef));
        Assert.Equal((git.Sha(root), git.Sha(root), git.Sha(head)), (scope.BaseTip, scope.From, scope.To));
        Assert.Equal((2, 0), await git.Reader().CountCommitsAsync(scope));
        Assert.Equal(["M | a.txt", "A | b.txt"], rows);
    }

    /// <summary>The shape of Cuemon pull request 232: seven feature paths, and 38 paths of nine pull requests that main merged meanwhile.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DivergedBranch_ShouldNeverContainWhatOnlyMainChanged(bool linkedWorktree)
    {
        using var git = new InspectBranchFixture();
        var root = git.Commit(OriginMain, null, [.. FeaturePaths[..4].Concat(BasePaths[..20]).Select(path => new Change(path, Lines(path, 30)))]);
        var main = root;
        foreach (var batch in BasePaths.Chunk(5).Append([BasePaths[0]]))
        {
            main = git.Commit(OriginMain, main, [.. batch.Select(path => new Change(path, Lines(path, 30) + Lines($"main {path} {main}", 70)))]);
        }

        var head = git.Commit(Feature, root, [.. FeaturePaths.Select(path => new Change(path, Lines(path, 30) + Lines($"feature {path}", 10)))]);
        git.Ref("refs/remotes/origin/v1.1.0/feature", head);
        await git.ImportAsync(linkedWorktree ? "refs/heads/elsewhere" : Feature);
        await git.TrackAsync("v1.1.0/feature");
        var directory = git.Directory;
        if (linkedWorktree)
        {
            directory = Path.GetFullPath(Path.Combine(git.Directory, "..", "linked worktree"));
            await git.GitAsync("worktree", "add", "-q", directory, Feature["refs/heads/".Length..]);
        }

        var before = await git.GitAsync("for-each-ref");

        // Both ways to get it wrong: the tip of main reports 45 paths and its work as deletions, and the pushed copy of the branch reports none.
        Assert.Equal(45, await CountAsync(OriginMain));
        Assert.Equal(0, await CountAsync((await git.GitAsync("merge-base", Feature, "v1.1.0/feature@{upstream}")).Trim()));

        var json = await git.RunJsonAsync(directory, 0, "scope");
        var files = json.GetProperty("files").EnumerateArray().ToArray();
        Assert.Equal(FeaturePaths, files.Select(file => file.GetProperty("path").GetString()));
        Assert.Equal(["M", "M", "M", "M", "A", "A", "A"], files.Select(file => file.GetProperty("status").GetString()));
        Assert.Equal(git.Sha(root), json.GetProperty("mergeBaseSha").GetString());
        Assert.Equal((git.Sha(root), git.Sha(head)), (json.GetProperty("from").GetString(), json.GetProperty("to").GetString()));
        Assert.Equal(("origin/main", git.Sha(main)), (json.GetProperty("base").GetProperty("ref").GetString(), json.GetProperty("base").GetProperty("tipSha").GetString()));
        Assert.Equal(("v1.1.0/feature", git.Sha(head)), (json.GetProperty("head").GetProperty("ref").GetString(), json.GetProperty("head").GetProperty("sha").GetString()));
        Assert.Equal((1, 9), (json.GetProperty("ahead").GetInt32(), json.GetProperty("behind").GetInt32()));
        var statistics = json.GetProperty("statistics");
        Assert.Equal((7, 160, 0), (statistics.GetProperty("files").GetInt32(), statistics.GetProperty("additions").GetInt32(), statistics.GetProperty("deletions").GetInt32()));

        var diff = await git.RunAsync(directory, ["diff", .. json.GetProperty("diffArguments").GetString()!.Split(' ')]);
        Assert.Equal(0, diff.ExitCode);
        Assert.Equal(FeaturePaths.Length, diff.Stdout.Split("diff --git ").Length - 1);
        Assert.DoesNotContain("src/Other/", diff.Stdout, StringComparison.Ordinal);
        Assert.Contains("7 of 7 changed file(s)", diff.Stderr, StringComparison.Ordinal);

        // Rebuilding the comparison from the tip of main is refused instead of answered.
        var rebuilt = await git.RunAsync(directory, "diff", "--range", $"{git.Sha(main)}..{git.Sha(head)}");
        Assert.Equal((1, string.Empty), (rebuilt.ExitCode, rebuilt.Stdout));
        Assert.Equal("diverged-range", (await git.RunJsonAsync(directory, 1, "scope", "--range", "origin/main..HEAD")).GetProperty("error").GetString());

        Assert.Equal(before, await git.GitAsync("for-each-ref"));
        if (linkedWorktree) Assert.Equal(string.Empty, await git.GitAsync("-C", directory, "status", "--porcelain"));

        async Task<int> CountAsync(string from) => (await git.GitAsync("diff", "--name-only", from, Feature)).Split('\n', StringSplitOptions.RemoveEmptyEntries).Length;
    }

    [Fact]
    public async Task OverlappingPath_ShouldShowOnlyTheEditOfTheBranch()
    {
        using var git = new InspectBranchFixture();
        var shared = Lines("shared", 60);
        var root = git.Commit(OriginMain, null, [new("shared.txt", shared)]);
        git.Commit(OriginMain, root, [new("shared.txt", "from main\n" + shared)]);
        git.Commit(Feature, root, [new("shared.txt", shared + "from feature\n")]);
        await git.ImportAsync();

        var (scope, rows) = await git.InspectAsync();
        var patch = await git.PatchAsync(scope);

        Assert.Equal(["M | shared.txt"], rows);
        Assert.Contains("+from feature", patch, StringComparison.Ordinal);
        Assert.DoesNotContain("from main", patch, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AdvancingBase_ShouldChangeNeitherTheEvidenceNorTheMergeBase()
    {
        using var git = new InspectBranchFixture();
        var root = git.Commit(OriginMain, null, [new("a.txt", "one\n")]);
        var later = git.Commit("refs/heads/later", root, [new("main.txt", "merged meanwhile\n")]);
        git.Commit(Feature, root, [new("b.txt", "two\n")]);
        await git.ImportAsync();

        var scope = await git.ResolveAsync();
        var patch = await git.PatchAsync(scope);
        await git.GitAsync("update-ref", OriginMain, git.Sha(later));

        Assert.Equal(["A | b.txt"], Rows(await git.Reader().ReadInventoryAsync(scope)));
        Assert.Equal(patch, await git.PatchAsync(scope));
        var again = await git.ResolveAsync();
        Assert.Equal((scope.From, scope.To, git.Sha(later)), (again.From, again.To, again.BaseTip));
        Assert.Equal((1, 1), await git.Reader().CountCommitsAsync(again));
    }

    [Fact]
    public async Task ChangedHead_ShouldKeepTheRecordedEvidenceAndNameWhatMoved()
    {
        using var git = new InspectBranchFixture();
        var root = git.Commit(OriginMain, null, [new("a.txt", "one\n")]);
        git.Commit(Feature, root, [new("b.txt", "two\n")]);
        await git.ImportAsync();
        var recorded = await git.ResolveAsync();

        // The new commit also holds bytes that are not UTF-8.
        await File.WriteAllBytesAsync(Path.Combine(git.Directory, "latin1.txt"), [0x6B, 0xF8, 0x0A], TestContext.Current.CancellationToken);
        await git.GitAsync("read-tree", "HEAD");
        await git.GitAsync("add", "latin1.txt");
        await git.GitAsync("-c", "user.name=Bob", "-c", "user.email=bob@example.invalid", "-c", "commit.gpgsign=false", "commit", "-q", "--no-verify", "-m", "add latin1");

        Assert.Equal(["A | b.txt"], Rows(await git.Reader().ReadInventoryAsync(recorded)));
        var (current, rows) = await git.InspectAsync();
        Assert.Equal(recorded.From, current.From);
        Assert.NotEqual(recorded.To, current.To);
        Assert.Equal(["A | b.txt", "A | latin1.txt"], rows);
        Assert.Contains("+k", await git.PatchAsync(current, "latin1.txt"), StringComparison.Ordinal);
        Assert.Equal(["A | latin1.txt"], (await git.InspectAsync("--from", recorded.To, "--to", "HEAD")).Rows);
    }

    [Fact]
    public async Task MergedContributions_ShouldCountWhileMergedMainDoesNot()
    {
        using var git = new InspectBranchFixture();
        var root = git.Commit(OriginMain, null, [new("a.txt", "one\n")]);
        var main = git.Commit(OriginMain, root, [new("main.txt", "main\n")]);
        var alice = git.Commit(Feature, root, [new("alice.txt", "alice\n")]);
        var bob = git.Commit("refs/heads/bob", root, [new("bob.txt", "bob\n")], author: "Bob");
        var contribution = git.Commit(Feature, alice, [new("bob.txt", "bob\n")], merge: bob);
        var update = git.Commit(Feature, contribution, [new("main.txt", "main\n")], merge: main);
        git.Commit(Feature, update, [new("CHANGELOG.md", "1.1.0\n")], author: "Carol", subject: "finalize release");
        await git.ImportAsync();

        var (scope, rows) = await git.InspectAsync();

        Assert.Equal(git.Sha(main), scope.From);
        Assert.Equal(["A | CHANGELOG.md", "A | alice.txt", "A | bob.txt"], rows);
        Assert.Equal((5, 0), await git.Reader().CountCommitsAsync(scope));
    }
}
