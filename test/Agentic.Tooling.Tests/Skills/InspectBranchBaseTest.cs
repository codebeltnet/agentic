using Agentic.Tooling.CommandLine;
using Codebelt.Extensions.Xunit;
using Xunit;
using static Agentic.Tooling.Tests.Skills.InspectBranchFixture;

namespace Agentic.Tooling.Tests.Skills;

/// <summary>
/// Which base a comparison uses, which explicit comparisons keep their meaning, and when no comparison exists. An empty comparison is
/// an answer, so it must never look like a missing base.
/// </summary>
[Trait("Category", "Integration")]
public sealed class InspectBranchBaseTest(ITestOutputHelper output) : Test(output)
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PushedBranch_ShouldNotBeComparedWithItsOwnTrackingBranch(bool isCompletelyPushed)
    {
        using var git = new InspectBranchFixture();
        var root = git.Commit("refs/remotes/origin/trunk", null, [new("a.txt", "one\n")]);
        var pushed = git.Commit(Feature, root, [new("b.txt", "two\n")]);
        var head = git.Commit(Feature, pushed, [new("c.txt", "three\n")]);
        git.Ref("refs/remotes/origin/v1.1.0/feature", isCompletelyPushed ? head : pushed);
        // Present, but not the default branch of the remote.
        git.Ref(OriginMain, head);
        await git.ImportAsync();
        await git.GitAsync("symbolic-ref", "refs/remotes/origin/HEAD", "refs/remotes/origin/trunk");
        await git.TrackAsync("v1.1.0/feature");

        var (scope, rows) = await git.InspectAsync();

        Assert.Equal(("origin/trunk", git.Sha(root), (string?)null), (scope.BaseRef, scope.From, scope.Warning));
        Assert.Equal(["A | b.txt", "A | c.txt"], rows);
    }

    [Fact]
    public async Task EmptyComparison_ShouldBeAnAnswerInsteadOfAnotherBase()
    {
        using var git = new InspectBranchFixture();
        var old = git.Commit("refs/heads/master", null, [new("a.txt", "one\n")]);
        var root = git.Commit(OriginMain, old, [new("a.txt", "two\n")]);
        var tried = git.Commit(Feature, root, [new("a.txt", "three\n")]);
        git.Commit(Feature, tried, [new("a.txt", "two\n")]);
        await git.ImportAsync();

        var json = await git.RunJsonAsync(git.Directory, 0, "scope");

        Assert.Equal("origin/main", json.GetProperty("base").GetProperty("ref").GetString());
        Assert.Equal(0, json.GetProperty("files").GetArrayLength());
        Assert.Equal((0, 2), (json.GetProperty("statistics").GetProperty("files").GetInt32(), json.GetProperty("ahead").GetInt32()));
        var diff = await git.RunAsync(git.Directory, ["diff", .. json.GetProperty("diffArguments").GetString()!.Split(' ')]);
        Assert.Equal((0, string.Empty), (diff.ExitCode, diff.Stdout));
    }

    [Fact]
    public async Task ExplicitComparisons_ShouldKeepTheRequestedMeaning()
    {
        using var git = new InspectBranchFixture();
        var root = git.Commit(OriginMain, null, [new("a.txt", "one\n")]);
        var main = git.Commit(OriginMain, root, [new("main.txt", "main\n")]);
        var first = git.Commit(Feature, root, [new("b.txt", "two\n")]);
        var head = git.Commit(Feature, first, [new("c.txt", "three\n")]);
        await git.ImportAsync();

        var (narrow, narrowRows) = await git.InspectAsync("--range", "HEAD~1..HEAD");
        Assert.Equal(("range", git.Sha(first), git.Sha(head)), (narrow.Mode, narrow.From, narrow.To));
        Assert.Equal(["A | c.txt"], narrowRows);

        var (literal, literalRows) = await git.InspectAsync("--from", "origin/main", "--to", "HEAD");
        Assert.Equal(("endpoints", git.Sha(main), git.Sha(root)), (literal.Mode, literal.From, literal.MergeBase));
        Assert.Equal(["A | b.txt", "A | c.txt", "D | main.txt"], literalRows);

        var (named, namedRows) = await git.InspectAsync("--base", "origin/main", "--head", git.Sha(first));
        Assert.Equal(("branch", git.Sha(root), git.Sha(first)), (named.Mode, named.From, named.To));
        Assert.Equal(["A | b.txt"], namedRows);

        // Git defines three dots as the comparison with the merge base.
        Assert.Equal(("branch", git.Sha(root)), ((await git.ResolveAsync("--range", "origin/main...HEAD")).Mode, (await git.ResolveAsync("--range", "origin/main...")).From));
        Assert.Equal("diverged-range", await git.RefusalAsync("--range", "origin/main..HEAD"));
    }

    [Fact]
    public async Task MissingBase_ShouldBeReportedApartFromAnEmptyComparison()
    {
        using var git = new InspectBranchFixture();
        var root = git.Commit(Feature, null, [new("a.txt", "one\n")]);
        git.Commit("refs/heads/unrelated", null, [new("z.txt", "other\n")]);
        git.Ref("refs/heads/twice", root);
        git.Ref("refs/tags/twice", root);
        await git.ImportAsync();

        Assert.Equal("base-unavailable", (await git.RunJsonAsync(git.Directory, 1, "scope")).GetProperty("error").GetString());
        Assert.Equal("base-unavailable", await git.RefusalAsync("--base", "origin/main"));
        Assert.Equal("revision-unavailable", await git.RefusalAsync("--base", "unrelated", "--head", "gone"));
        Assert.Equal("no-merge-base", await git.RefusalAsync("--base", "unrelated"));
        Assert.Equal("ambiguous-revision", await git.RefusalAsync("--base", "twice"));
        Assert.Equal(git.Sha(root), (await git.ResolveAsync("--base", "refs/heads/twice")).From);
    }

    [Fact]
    public async Task UnresolvableRemoteDefault_ShouldFallBackToABranchThatExists()
    {
        using var git = new InspectBranchFixture();
        var root = git.Commit("refs/heads/main", null, [new("a.txt", "one\n")]);
        git.Commit(Feature, root, [new("b.txt", "two\n")]);
        await git.ImportAsync();
        await git.GitAsync("symbolic-ref", "refs/remotes/origin/HEAD", "refs/remotes/origin/deleted");

        var (scope, rows) = await git.InspectAsync();

        Assert.Equal("main", scope.BaseRef);
        Assert.Equal(["A | b.txt"], rows);
    }

    [Fact]
    public async Task SeveralMergeBases_ShouldBeRefusedWithTheCandidates()
    {
        using var git = new InspectBranchFixture();
        var root = git.Commit(OriginMain, null, [new("a.txt", "one\n")]);
        var main = git.Commit(OriginMain, root, [new("main.txt", "main\n")]);
        var feature = git.Commit(Feature, root, [new("b.txt", "two\n")]);
        git.Commit(OriginMain, main, [new("b.txt", "two\n")], merge: feature);
        git.Commit(Feature, feature, [new("main.txt", "main\n")], merge: main);
        await git.ImportAsync();

        var json = await git.RunJsonAsync(git.Directory, 1, "scope");

        Assert.Equal("ambiguous-merge-base", json.GetProperty("error").GetString());
        Assert.All([main, feature], commit => Assert.Contains(git.Sha(commit), json.GetProperty("message").GetString(), StringComparison.Ordinal));
        Assert.Equal(["A | main.txt"], (await git.InspectAsync("--range", $"{git.Sha(feature)}..HEAD")).Rows);
    }

    [Fact]
    public async Task OutdatedLocalBase_ShouldWarnThatItsUpstreamHasTheSameCommits()
    {
        using var git = new InspectBranchFixture();
        var root = git.Commit("refs/heads/main", null, [new("a.txt", "one\n")]);
        var published = git.Commit(OriginMain, root, [new("main.txt", "main\n")]);
        git.Commit(Feature, published, [new("b.txt", "two\n")]);
        await git.ImportAsync();
        await git.TrackAsync("main");

        var (local, rows) = await git.InspectAsync("--base", "main");

        Assert.Equal(["A | b.txt", "A | main.txt"], rows);
        Assert.Contains("--base origin/main", local.Warning, StringComparison.Ordinal);
        var (current, currentRows) = await git.InspectAsync();
        Assert.Null(current.Warning);
        Assert.Equal(["A | b.txt"], currentRows);
    }

    [Theory]
    [InlineData("--base", "main", "--range", "a..b")]
    [InlineData("--from", "main")]
    [InlineData("--range", "main")]
    [InlineData("--head=--output=x")]
    public async Task AmbiguousRequest_ShouldBeAUsageError(params string[] arguments)
    {
        using var temp = new TempDirectory();
        await Assert.ThrowsAsync<UsageException>(() => new Codebelt.Agentic.Cli.BranchInspection.BranchComparisonReader(temp.Path, TestContext.Current.CancellationToken).ResolveAsync(Options(arguments)));
    }

    /// <summary>In a fork, origin is the contributor's copy of main, which nobody updated since the branch started from upstream.</summary>
    [Fact]
    public async Task ForkWithAnOutdatedOrigin_ShouldCompareWithUpstream()
    {
        using var git = new InspectBranchFixture();
        var root = git.Commit(OriginMain, null, [new("a.txt", "one\n")]);
        var upstream = git.Commit("refs/remotes/upstream/main", root, [new("main.txt", "merged by others\n")]);
        git.Commit(Feature, upstream, [new("b.txt", "two\n")]);
        await git.ImportAsync();

        var (scope, rows) = await git.InspectAsync();

        Assert.Equal(("upstream/main", git.Sha(upstream)), (scope.BaseRef, scope.From));
        Assert.Equal(["A | b.txt"], rows);
    }

    /// <summary>The same refs belong to a contribution that the fork merged early, and to a fork that lives on with a main of its own.</summary>
    [Fact]
    public async Task ForkWithWorkOfItsOwn_ShouldNotGuessWhereTheBranchGoes()
    {
        using var git = new InspectBranchFixture();
        var root = git.Commit("refs/remotes/upstream/main", null, [new("a.txt", "one\n")]);
        var origin = git.Commit(OriginMain, root, [new("fork.txt", "fork\n")]);
        git.Commit(Feature, origin, [new("b.txt", "two\n")]);
        git.Ref("refs/heads/main", origin);
        await git.ImportAsync();

        Assert.Equal("ambiguous-base", await git.RefusalAsync());
        Assert.Equal(["A | b.txt", "A | fork.txt"], (await git.InspectAsync("--base", "upstream/main")).Rows);
        Assert.Equal(["A | b.txt"], (await git.InspectAsync("--base", "origin/main")).Rows);

        await git.GitAsync("symbolic-ref", "HEAD", "refs/heads/main");
        var (main, rows) = await git.InspectAsync();
        Assert.Equal(("upstream/main", true), (main.BaseRef, main.OnBaseBranch));
        Assert.Equal(["A | fork.txt"], rows);

        await git.GitAsync("symbolic-ref", "HEAD", Feature);
        await git.GitAsync("config", "remote.origin.gh-resolved", "base");
        Assert.Equal("origin/main", (await git.ResolveAsync()).BaseRef);
    }

    /// <summary>A fork with a main of its own synchronizes upstream in a branch: upstream would claim the whole fork, and origin all that upstream merged.</summary>
    [Fact]
    public async Task ForkThatSynchronizesUpstream_ShouldNotGuessWhereTheBranchGoes()
    {
        using var git = new InspectBranchFixture();
        var root = git.Commit("refs/remotes/upstream/main", null, [new("a.txt", "one\n")]);
        var upstream = git.Commit("refs/remotes/upstream/main", root, [new("main.txt", "merged by others\n")]);
        var origin = git.Commit(OriginMain, root, [new("fork.txt", "fork\n")]);
        git.Commit(Feature, origin, [new("main.txt", "merged by others\n")], merge: upstream);
        await git.ImportAsync();

        Assert.Equal("ambiguous-base", await git.RefusalAsync());
    }

    [Fact]
    public async Task DivergedReleaseTags_ShouldBeComparedLiterallyOnlyOnRequest()
    {
        using var git = new InspectBranchFixture();
        var root = git.Commit(OriginMain, null, [new("a.txt", "one\n")]);
        var servicing = git.Commit("refs/heads/release/1.0", root, [new("hotfix.txt", "fix\n")]);
        var next = git.Commit(OriginMain, root, [new("feature.txt", "feature\n")]);
        git.Commit(Feature, next, [new("b.txt", "two\n")]);
        git.Ref("refs/tags/v1.0.1", servicing);
        git.Ref("refs/tags/v1.1.0", next);
        await git.ImportAsync();

        var (release, rows) = await git.InspectAsync("--from", "v1.0.1", "--to", "v1.1.0");

        Assert.Equal(("endpoints", git.Sha(servicing), git.Sha(next), git.Sha(root)), (release.Mode, release.From, release.To, release.MergeBase));
        Assert.Equal(["A | feature.txt", "D | hotfix.txt"], rows);
        Assert.Equal((1, 1), await git.Reader().CountCommitsAsync(release));
        Assert.Equal("diverged-range", await git.RefusalAsync("--range", "v1.0.1..v1.1.0"));
        Assert.Equal(["A | feature.txt"], (await git.InspectAsync("--range", "v1.0.1...v1.1.0")).Rows);
    }

    [Fact]
    public async Task IntegrationBranchAndDetachedHead_ShouldSayWhatTheyCompare()
    {
        using var git = new InspectBranchFixture();
        var root = git.Commit(OriginMain, null, [new("a.txt", "one\n")]);
        var local = git.Commit("refs/heads/main", root, [new("b.txt", "two\n")]);
        await git.ImportAsync("refs/heads/main");
        await git.TrackAsync("main");

        var (ahead, rows) = await git.InspectAsync();
        Assert.Equal(("origin/main", "main", true), (ahead.BaseRef, ahead.HeadRef, ahead.OnBaseBranch));
        Assert.Equal(["A | b.txt"], rows);

        await git.GitAsync("update-ref", OriginMain, git.Sha(local));
        Assert.Empty((await git.InspectAsync()).Rows);

        await git.GitAsync("update-ref", "--no-deref", OriginMain, git.Sha(root));
        await git.GitAsync("update-ref", "--no-deref", "HEAD", git.Sha(local));
        await File.WriteAllTextAsync(Path.Combine(git.Directory, ".git", "HEAD"), git.Sha(local) + "\n", TestContext.Current.CancellationToken);
        var (detached, detachedRows) = await git.InspectAsync();
        Assert.Equal(("HEAD", git.Sha(local), false), (detached.HeadRef, detached.To, detached.OnBaseBranch));
        Assert.Equal(["A | b.txt"], detachedRows);
    }

    /// <summary>A clone can name its only remote differently.</summary>
    [Fact]
    public async Task OnlyRemote_ShouldBeUsedWhateverItsName()
    {
        using var git = new InspectBranchFixture();
        var root = git.Commit("refs/remotes/company/main", null, [new("a.txt", "one\n")]);
        git.Commit(Feature, root, [new("b.txt", "two\n")]);
        git.Ref("refs/remotes/company/v1.1.0/feature", root);
        await git.ImportAsync();

        Assert.Equal("company/main", (await git.ResolveAsync()).BaseRef);
    }
}
