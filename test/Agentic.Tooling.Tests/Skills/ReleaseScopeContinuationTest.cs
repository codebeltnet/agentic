using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests.Skills;

/// <summary>Corrective continuations: the scope runs from the preceding effective release boundary, never from an unpublished tag.</summary>
[Trait("Category", "Integration")]
public class ReleaseScopeContinuationTest : Test
{
    private static readonly string[] Package = ["nuget:demo"];

    public ReleaseScopeContinuationTest(ITestOutputHelper output) : base(output)
    {
    }

    /// <summary>The eval fixture: empty seed, merged 0.1.0 work, an unpublished tag on the merge, and three corrections.</summary>
    [Fact]
    public async Task PreparedReleaseFixture_ShouldSelectTheOriginalAndCorrectiveCommitsAndChangeNothing()
    {
        using var fixture = new ReleaseScopeFixture();
        await fixture.ImportAsync("v0.1.0/post-release-fix", await File.ReadAllTextAsync(SkillScript.Path("skills/git-keep-a-changelog/evals/files/prepared-release/history.fi"), TestContext.Current.CancellationToken));
        var refs = await fixture.GitAsync("for-each-ref");
        var evidence = fixture.Evidence(["github-release", "docker.io/example/relay"], ("0.1.0", "github-release", "unpublished", "observed"), ("0.1.0", "docker.io/example/relay", "unpublished", "observed"));

        var first = await fixture.ResolveAsync(evidence);
        var second = await fixture.ResolveAsync(evidence);

        TestOutput.WriteLine(first.Stdout);
        Assert.Equal(0, first.ExitCode);
        Assert.Equal("0.1.0", first.Text("target_version"));
        Assert.Equal("prepared", first.Text("release_state"));
        Assert.Equal("corrective-continuation", first.Text("scope_mode"));
        Assert.Equal("empty-root-commit", first.Text("base_source"));
        Assert.Equal(fixture.Sha(1), first.Text("merge_base"));
        Assert.Equal($"{fixture.Sha(1)}..{fixture.Sha(8)}", first.Text("history_range"));
        Assert.Equal(fixture.Shas(2, 3, 4, 6, 7, 8), first.Commits);
        Assert.Equal(["v0.1.0"], first.SupersededTags);
        Assert.Equal(first.Stdout, second.Stdout);
        Assert.Equal(refs, await fixture.GitAsync("for-each-ref"));
        Assert.False(fixture.ProviderWasCalled);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnpublishedTargetTag_ShouldContinueFromThePublishedReleaseOnAndBehindTheDefaultBranch(bool behind)
    {
        using var fixture = new ReleaseScopeFixture();
        var published = fixture.Commit("main", "CHANGELOG.md", ReleaseScopeFixture.Changelog("1.0.0"));
        fixture.AnnotatedTag("v1.0.0", published);
        var work = fixture.Commit("main", "CHANGELOG.md", ReleaseScopeFixture.Changelog("1.1.0", "1.0.0"), from: published);
        fixture.AnnotatedTag("v1.1.0", work);
        var tip = behind ? fixture.Commit("main", "later.txt", "later", from: work) : work;
        fixture.Ref("refs/remotes/origin/main", tip);
        var fix = fixture.Commit("v1.1.0/fix", "fix.txt", "fix", from: tip);
        await fixture.ImportAsync("v1.1.0/fix");

        var scope = await fixture.ResolveAsync(fixture.Evidence(Package, ("1.1.0", "nuget:demo", "unpublished", "observed"), ("1.0.0", "nuget:demo", "published", "observed")));

        Assert.Equal(0, scope.ExitCode);
        Assert.Equal("v1.0.0", scope.Text("comparison_ref"));
        Assert.Equal("published-tag", scope.Text("base_source"));
        Assert.Equal(fixture.Sha(published), scope.Text("excluded_boundary_commit"));
        Assert.Equal(behind ? fixture.Shas(work, tip, fix) : fixture.Shas(work, fix), scope.Commits);
    }

    [Fact]
    public async Task HeadOnTheDefaultBranch_ShouldContinueWithAnExplicitVersion()
    {
        using var fixture = new ReleaseScopeFixture();
        var seed = fixture.EmptyRoot("main");
        var work = fixture.Commit("main", "a.txt", "a", from: seed);
        fixture.Ref("refs/tags/v0.1.0", work);
        var fix = fixture.Commit("main", "b.txt", "b", from: work);
        fixture.Ref("refs/remotes/origin/main", fix);
        await fixture.ImportAsync("main");

        var scope = await fixture.ResolveAsync(["--target-version", "0.1.0", .. fixture.OperatorSaysUnpublished("0.1.0")]);

        Assert.Equal(0, scope.ExitCode);
        Assert.Equal(fixture.Shas(work, fix), scope.Commits);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PlannedReleaseAcrossMergedPullRequests_ShouldIncludeThemAll(bool documented)
    {
        using var fixture = new ReleaseScopeFixture();
        var published = fixture.Commit("main", "CHANGELOG.md", ReleaseScopeFixture.Changelog("1.0.0"));
        fixture.Ref("refs/tags/v1.0.0", published);
        var changelog = documented ? ReleaseScopeFixture.Changelog("1.1.0", "1.0.0") : ReleaseScopeFixture.Changelog("1.0.0");
        var first = fixture.Commit("v1.1.0/one", "one.txt", "one", from: published);
        var merge = fixture.Commit("main", "CHANGELOG.md", changelog, from: published, merge: first);
        var second = fixture.Commit("main", "two.txt", "two", from: merge);
        fixture.Ref("refs/remotes/origin/main", second);
        var third = fixture.Commit("v1.1.0/three", "three.txt", "three", from: second);
        await fixture.ImportAsync("v1.1.0/three");
        await fixture.GitAsync("config", "grep.lineNumber", "true");
        await fixture.GitAsync("config", "color.ui", "always");
        string[] intent = documented ? [] : ["--continue-release"];

        var scope = await fixture.ResolveAsync([.. intent, .. fixture.Evidence(Package, ("1.1.0", "nuget:demo", "unpublished", "observed"), ("1.0.0", "nuget:demo", "published", "observed"))]);

        Assert.Equal(0, scope.ExitCode);
        Assert.Equal("planned", scope.Text("release_state"));
        Assert.Equal("corrective-continuation", scope.Text("scope_mode"));
        Assert.Equal(fixture.Shas(first, merge, second, third), scope.Commits);
    }

    [Fact]
    public async Task SubstantiveRootCommit_ShouldBePartOfTheFirstRelease()
    {
        using var fixture = new ReleaseScopeFixture();
        var root = fixture.Commit("main", "src/app.txt", "app");
        fixture.Ref("refs/tags/v0.1.0", root);
        fixture.Ref("refs/remotes/origin/main", root);
        var fix = fixture.Commit("v0.1.0/fix", "src/app.txt", "fixed", from: root);
        await fixture.ImportAsync("v0.1.0/fix");

        var scope = await fixture.ResolveAsync(fixture.OperatorSaysUnpublished("0.1.0"));

        Assert.Equal(0, scope.ExitCode);
        Assert.Equal("empty-tree", scope.Text("base_source"));
        Assert.Equal(fixture.Shas(root, fix), scope.Commits);
        Assert.Null(scope.Text("excluded_boundary_commit"));
        Assert.Contains("src/app.txt", await fixture.GitAsync("diff", "--name-status", scope.Text("diff_range")!), StringComparison.Ordinal);
        Assert.Contains(fixture.Sha(root), await fixture.GitAsync("log", "--format=%H", scope.Text("history_range")!), StringComparison.Ordinal);
    }

    [Fact]
    public async Task SeveralUnpublishedTags_ShouldReachThePublishedBoundary()
    {
        using var fixture = new ReleaseScopeFixture();
        var marks = await ImportTagChainAsync(fixture, ReleaseScopeFixture.Changelog("1.2.0", "1.0.0"));

        var scope = await fixture.ResolveAsync(fixture.Evidence(Package, ("1.2.0", "nuget:demo", "unpublished", "observed"), ("1.1.0", "nuget:demo", "unpublished", "observed"), ("1.0.0", "nuget:demo", "published", "observed")));

        Assert.Equal(0, scope.ExitCode);
        Assert.Equal("v1.0.0", scope.Text("comparison_ref"));
        Assert.Equal(["v1.2.0", "v1.1.0"], scope.SupersededTags);
        Assert.Equal(fixture.Shas(marks[1..]), scope.Commits);
    }

    [Fact]
    public async Task UnclearPrecedingTag_ShouldBlockInsteadOfGuessingABoundary()
    {
        using var fixture = new ReleaseScopeFixture();
        await ImportTagChainAsync(fixture, ReleaseScopeFixture.Changelog("1.2.0", "1.0.0"));

        var scope = await fixture.ResolveAsync(fixture.OperatorSaysUnpublished("1.2.0"));

        AssertBlocked(scope);
        Assert.Contains("preceding release boundary is unclear", scope.Text("decision_reason"), StringComparison.Ordinal);
        Assert.Contains("1.1.0", scope.Text("required_input"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExplicitBase_ShouldSettleAnUnclearBoundary()
    {
        using var fixture = new ReleaseScopeFixture();
        var marks = await ImportTagChainAsync(fixture, ReleaseScopeFixture.Changelog("1.2.0", "1.0.0"));

        var scope = await fixture.ResolveAsync(["--base-ref", "v1.1.0", .. fixture.OperatorSaysUnpublished("1.2.0")]);

        Assert.Equal(0, scope.ExitCode);
        Assert.Equal("explicit-base", scope.Text("base_source"));
        Assert.Equal(fixture.Shas(marks[2..]), scope.Commits);
    }

    [Fact]
    public async Task DocumentedUnpublishedPredecessor_ShouldBlockBecauseItsSectionWouldBeAbsorbed()
    {
        using var fixture = new ReleaseScopeFixture();
        await ImportTagChainAsync(fixture, ReleaseScopeFixture.Changelog("1.2.0", "1.1.0", "1.0.0"));

        var scope = await fixture.ResolveAsync(fixture.Evidence(Package, ("1.2.0", "nuget:demo", "unpublished", "observed"), ("1.1.0", "nuget:demo", "unpublished", "observed"), ("1.0.0", "nuget:demo", "published", "observed")));

        AssertBlocked(scope);
        Assert.Contains("documents another release inside the scope: 1.1.0", scope.Text("decision_reason"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReleaseDocumentedWithoutALocalTag_ShouldNotBleedIntoTheScope()
    {
        using var fixture = new ReleaseScopeFixture();
        var old = fixture.Commit("main", "CHANGELOG.md", ReleaseScopeFixture.Changelog("1.0.0"));
        fixture.Ref("refs/tags/v1.0.0", old);
        var untagged = fixture.Commit("main", "CHANGELOG.md", ReleaseScopeFixture.Changelog("1.1.0", "1.0.0"), from: old);
        var target = fixture.Commit("main", "CHANGELOG.md", ReleaseScopeFixture.Changelog("1.2.0", "1.1.0", "1.0.0"), from: untagged);
        fixture.Ref("refs/remotes/origin/main", target);
        fixture.Commit("v1.2.0/fix", "fix.txt", "fix", from: target);
        await fixture.ImportAsync("v1.2.0/fix");

        var scope = await fixture.ResolveAsync(fixture.Evidence(Package, ("1.2.0", "nuget:demo", "unpublished", "observed"), ("1.0.0", "nuget:demo", "published", "observed")));

        AssertBlocked(scope);
        Assert.Contains("1.1.0", scope.Text("decision_reason"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task PublishedReleaseMergedFromAParallelLine_ShouldNotBleedIntoTheScope()
    {
        using var fixture = new ReleaseScopeFixture();
        var old = fixture.Commit("main", "a.txt", "a");
        fixture.Ref("refs/tags/v1.0.0", old);
        var current = fixture.Commit("main", "b.txt", "b", from: old);
        fixture.Ref("refs/tags/v1.1.0", current);
        var hotfix = fixture.Commit("release/1.0", "c.txt", "c", from: old);
        fixture.Ref("refs/tags/v1.0.1", hotfix);
        var target = fixture.Commit("main", "c.txt", "c", from: current, merge: hotfix);
        fixture.Ref("refs/tags/v1.2.0", target);
        fixture.Ref("refs/remotes/origin/main", target);
        fixture.Commit("v1.2.0/fix", "d.txt", "d", from: target);
        await fixture.ImportAsync("v1.2.0/fix");

        var scope = await fixture.ResolveAsync(fixture.Evidence(Package, ("1.2.0", "nuget:demo", "unpublished", "observed"), ("1.1.0", "nuget:demo", "published", "observed")));

        AssertBlocked(scope);
        Assert.Contains("another release tag: v1.0.1", scope.Text("decision_reason"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task TargetTagOnADivergentBranch_ShouldBlockEvenWithAnExplicitBase()
    {
        using var fixture = new ReleaseScopeFixture();
        var seed = fixture.EmptyRoot("main");
        fixture.Ref("refs/remotes/origin/main", seed);
        var elsewhere = fixture.Commit("other", "other.txt", "other", from: seed);
        fixture.Ref("refs/tags/v0.1.0", elsewhere);
        fixture.Commit("v0.1.0/fix", "fix.txt", "fix", from: seed);
        await fixture.ImportAsync("v0.1.0/fix");

        var scope = await fixture.ResolveAsync(["--base-ref", "origin/main", .. fixture.OperatorSaysUnpublished("0.1.0")]);

        AssertBlocked(scope);
        Assert.Contains("v0.1.0 is not an ancestor", scope.Text("decision_reason"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task SeveralRootCommits_ShouldBlock()
    {
        using var fixture = new ReleaseScopeFixture();
        var seed = fixture.EmptyRoot("main");
        var imported = fixture.Commit("imported", "legacy.txt", "legacy");
        var work = fixture.Commit("main", "legacy.txt", "legacy", from: seed, merge: imported);
        fixture.Ref("refs/tags/v0.1.0", work);
        fixture.Ref("refs/remotes/origin/main", work);
        fixture.Commit("v0.1.0/fix", "fix.txt", "fix", from: work);
        await fixture.ImportAsync("v0.1.0/fix");

        var scope = await fixture.ResolveAsync(fixture.OperatorSaysUnpublished("0.1.0"));

        AssertBlocked(scope);
        Assert.Contains("2 root commits", scope.Text("decision_reason"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ShallowClone_ShouldBlock()
    {
        using var fixture = new ReleaseScopeFixture();
        var work = await ImportSimpleContinuationAsync(fixture);
        await File.WriteAllTextAsync(Path.Combine(fixture.Repository, ".git", "shallow"), fixture.Sha(work) + "\n", TestContext.Current.CancellationToken);

        var scope = await fixture.ResolveAsync(fixture.OperatorSaysUnpublished("0.1.0"));

        AssertBlocked(scope);
        Assert.Contains("shallow", scope.Text("decision_reason"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task MissingBaselineObject_ShouldFailWithoutAScope()
    {
        using var fixture = new ReleaseScopeFixture();
        await ImportSimpleContinuationAsync(fixture);
        var seed = fixture.Sha(1);
        var path = Path.Combine(fixture.Repository, ".git", "objects", seed[..2], seed[2..]);
        File.SetAttributes(path, FileAttributes.Normal);
        File.Delete(path);

        var scope = await fixture.ResolveAsync(fixture.OperatorSaysUnpublished("0.1.0"));

        Assert.Equal(1, scope.ExitCode);
        Assert.DoesNotContain("history_range", scope.Stdout, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExplicitBaseThatDropsReleaseContent_ShouldReportTheConflictAndKeepTheExplicitRange()
    {
        using var fixture = new ReleaseScopeFixture();
        var work = await ImportSimpleContinuationAsync(fixture);

        var scope = await fixture.ResolveAsync(["--base-ref", "origin/main", .. fixture.OperatorSaysUnpublished("0.1.0")]);

        Assert.Equal(2, scope.ExitCode);
        Assert.Equal("conflict", scope.Text("scope_status"));
        Assert.Equal($"{fixture.Sha(work)}..{fixture.Sha(work + 1)}", scope.Text("history_range"));
        Assert.Equal($"{fixture.Sha(1)}..{fixture.Sha(work + 1)}", scope.Text("complete_history_range"));
        Assert.Contains("less than the complete release", scope.Text("decision_reason"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExplicitBaseBeforeAPublishedRelease_ShouldBlock()
    {
        using var fixture = new ReleaseScopeFixture();
        var marks = await ImportTagChainAsync(fixture, ReleaseScopeFixture.Changelog("1.2.0", "1.0.0"));

        var scope = await fixture.ResolveAsync(["--base-ref", fixture.Sha(marks[0]), .. fixture.Evidence(Package, ("1.2.0", "nuget:demo", "unpublished", "observed"), ("1.1.0", "nuget:demo", "published", "observed"))]);

        AssertBlocked(scope);
        Assert.Contains("earlier release", scope.Text("decision_reason"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task PublishedPrereleaseOfTheTarget_ShouldAskWhereTheEntryStarts()
    {
        using var fixture = new ReleaseScopeFixture();
        var seed = fixture.EmptyRoot("main");
        var candidate = fixture.Commit("main", "a.txt", "a", from: seed);
        fixture.Ref("refs/tags/v1.0.0-rc.1", candidate);
        var work = fixture.Commit("main", "b.txt", "b", from: candidate);
        fixture.Ref("refs/tags/v1.0.0", work);
        fixture.Ref("refs/remotes/origin/main", work);
        fixture.Commit("v1.0.0/fix", "c.txt", "c", from: work);
        await fixture.ImportAsync("v1.0.0/fix");

        var scope = await fixture.ResolveAsync(fixture.Evidence(Package, ("1.0.0", "nuget:demo", "unpublished", "observed"), ("1.0.0-rc.1", "nuget:demo", "published", "observed")));

        AssertBlocked(scope);
        Assert.Contains("prerelease 1.0.0-rc.1 of the target is published", scope.Text("decision_reason"), StringComparison.Ordinal);
    }

    internal static void AssertBlocked(ReleaseScope scope)
    {
        Assert.True(scope.ExitCode == 2, scope.Stdout + scope.Stderr);
        Assert.Equal("blocked", scope.Text("scope_status"));
        Assert.Null(scope.Text("history_range"));
        Assert.Null(scope.Text("diff_range"));
        Assert.Empty(scope.Commits);
        Assert.NotEmpty(scope.Text("required_input")!);
        Assert.Contains("[FAILED]", scope.Stderr, StringComparison.Ordinal);
    }

    /// <summary>Seed, tagged 0.1.0 work on the default branch, and one corrective commit. Returns the work commit.</summary>
    internal static async Task<int> ImportSimpleContinuationAsync(ReleaseScopeFixture fixture)
    {
        var seed = fixture.EmptyRoot("main");
        var work = fixture.Commit("main", "CHANGELOG.md", ReleaseScopeFixture.Changelog("0.1.0"), from: seed);
        fixture.Ref("refs/tags/v0.1.0", work);
        fixture.Ref("refs/remotes/origin/main", work);
        fixture.Commit("v0.1.0/fix", "fix.txt", "fix", from: work);
        await fixture.ImportAsync("v0.1.0/fix");
        return work;
    }

    /// <summary>Tags v1.0.0, v1.1.0 and v1.2.0 in one line, then a fix on a 1.2.0 branch. The changelog changes after v1.1.0.</summary>
    private static async Task<int[]> ImportTagChainAsync(ReleaseScopeFixture fixture, string changelog)
    {
        var one = fixture.Commit("main", "CHANGELOG.md", ReleaseScopeFixture.Changelog("1.0.0"));
        fixture.Ref("refs/tags/v1.0.0", one);
        var two = fixture.Commit("main", "two.txt", "two", from: one);
        fixture.Ref("refs/tags/v1.1.0", two);
        var three = fixture.Commit("main", "CHANGELOG.md", changelog, from: two);
        fixture.Ref("refs/tags/v1.2.0", three);
        fixture.Ref("refs/remotes/origin/main", three);
        var fix = fixture.Commit("v1.2.0/fix", "fix.txt", "fix", from: three);
        await fixture.ImportAsync("v1.2.0/fix");
        return [one, two, three, fix];
    }
}
