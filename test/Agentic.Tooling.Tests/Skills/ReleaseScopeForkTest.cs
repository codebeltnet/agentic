using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests.Skills;

/// <summary>
/// In a fork, the branch tracks the contributor's copy of the repository. When nobody updated the main of that copy, comparing with it
/// puts into the release what others merged upstream.
/// </summary>
[Trait("Category", "Integration")]
public class ReleaseScopeForkTest(ITestOutputHelper output) : Test(output)
{
    private const string OriginMain = "refs/remotes/origin/main";
    private const string UpstreamMain = "refs/remotes/upstream/main";
    private const string Branch = "v1.1.0/widget";

    [Theory]
    [InlineData("origin", "upstream")]
    [InlineData("contributor", "origin")]
    public async Task OutdatedFork_ShouldNotReleaseWhatOthersMerged(string fork, string canonical)
    {
        using var fixture = new ReleaseScopeFixture();
        var release = Release(fixture);
        var others = fixture.Commit("main", "others.txt", "others", from: release, subject: "add telemetry (#41)");
        var mine = fixture.Commit(Branch, "mine.txt", "mine", from: others);
        fixture.Ref($"refs/remotes/{fork}/main", release);
        fixture.Ref($"refs/remotes/{canonical}/main", others);
        await ImportAsync(fixture, fork);

        var scope = await fixture.ResolveAsync();
        var outdated = await fixture.ResolveAsync("--base-ref", $"{fork}/main");

        Assert.Equal(($"{canonical}/main", "ordinary", "resolved"), (scope.Text("comparison_ref"), scope.Text("scope_mode"), scope.Text("scope_status")));
        Assert.Equal(fixture.Shas(mine), scope.Commits);
        Assert.Equal($"{fixture.Sha(others)}..{fixture.Sha(mine)}", scope.Text("diff_range"));
        Assert.Contains($"1 commit(s) that {canonical}/main gained", scope.Text("decision_reason"), StringComparison.Ordinal);
        // An explicit base stays what the user said, and shows what the outdated copy claims.
        Assert.Equal(fixture.Shas(others, mine), outdated.Commits);
    }

    /// <summary>Merged work that names an open release belongs to it on purpose. The outdated copy hid that this is a consolidation.</summary>
    [Fact]
    public async Task OutdatedFork_ShouldStillConsolidateAnOpenRelease()
    {
        using var fixture = new ReleaseScopeFixture();
        var release = Release(fixture);
        var intended = fixture.Commit("main", "others.txt", "others", from: release, subject: "V1.1.0/telemetry (#41)");
        var mine = fixture.Commit(Branch, "mine.txt", "mine", from: intended);
        fixture.Ref(OriginMain, release);
        fixture.Ref(UpstreamMain, intended);
        await ImportAsync(fixture);

        var scope = await fixture.ResolveAsync(fixture.Evidence([], ("1.0.0", "*", "published", "operator")));

        Assert.Equal(("release-consolidation", "resolved", "v1.0.0"), (scope.Text("scope_mode"), scope.Text("scope_status"), scope.Text("comparison_ref")));
        Assert.Equal(fixture.Shas(intended, mine), scope.Commits);
    }

    /// <summary>The releases are those of the canonical repository, also when the copy is up to date. The fork has none.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PublicationCheck_ShouldAskTheCanonicalRepository(bool isOutdated)
    {
        using var fixture = new ReleaseScopeFixture();
        var release = Release(fixture);
        var published = fixture.Commit("main", "CHANGELOG.md", ReleaseScopeFixture.Changelog("1.1.0", "1.0.0"), from: release);
        fixture.Commit(Branch, "mine.txt", "mine", from: published);
        fixture.Ref("refs/tags/v1.1.0", published);
        fixture.Ref(OriginMain, isOutdated ? release : published);
        fixture.Ref(UpstreamMain, published);
        fixture.GitHub(releases: [("v1.1.0", false), ("v1.0.0", false)]);
        await ImportAsync(fixture);
        await fixture.GitAsync("config", "remote.upstream.url", "https://github.com/canonical/widget.git");

        var scope = await fixture.ResolveAsync("--check-publication");

        Assert.Equal((2, "blocked", "published"), (scope.ExitCode, scope.Text("scope_status"), scope.Text("release_state")));
        Assert.Contains("non-draft GitHub Release", scope.Stdout, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ForkWithReleasesOfItsOwn_ShouldKeepItsReleaseLine()
    {
        using var fixture = new ReleaseScopeFixture();
        var release = Release(fixture);
        var fork = fixture.Commit("main", "fork.txt", "fork", from: release);
        var mine = fixture.Commit(Branch, "mine.txt", "mine", from: fork);
        fixture.Ref(OriginMain, fork);
        fixture.Ref(UpstreamMain, release);
        await ImportAsync(fixture);

        var scope = await fixture.ResolveAsync();

        Assert.Equal("origin/main", scope.Text("comparison_ref"));
        Assert.Equal(fixture.Shas(mine), scope.Commits);
    }

    [Fact]
    public async Task ForkThatSynchronizesUpstream_ShouldAskForTheBase()
    {
        using var fixture = new ReleaseScopeFixture();
        var release = Release(fixture);
        var fork = fixture.Commit("main", "fork.txt", "fork", from: release);
        var upstream = fixture.Commit("canonical", "others.txt", "others", from: release);
        var merge = fixture.Commit(Branch, "others.txt", "others", from: fork, merge: upstream);
        fixture.Ref(OriginMain, fork);
        fixture.Ref(UpstreamMain, upstream);
        await ImportAsync(fixture);

        var refused = await fixture.ResolveAsync();
        var explicitBase = await fixture.ResolveAsync("--base-ref", "origin/main");

        Assert.Equal(1, refused.ExitCode);
        Assert.Contains("-BaseRef origin/main when this fork has releases of its own", refused.Stderr, StringComparison.Ordinal);
        Assert.Equal(fixture.Shas(upstream, merge), explicitBase.Commits);
    }

    private static int Release(ReleaseScopeFixture fixture)
    {
        var release = fixture.Commit("main", "CHANGELOG.md", ReleaseScopeFixture.Changelog("1.0.0"));
        fixture.Ref("refs/tags/v1.0.0", release);
        return release;
    }

    /// <summary>The branch was pushed to the fork and tracks it there. Asked for its releases, this fork has no answer.</summary>
    private static async Task ImportAsync(ReleaseScopeFixture fixture, string fork = "origin")
    {
        await fixture.ImportAsync(Branch);
        await fixture.GitAsync("config", $"remote.{fork}.url", "https://example.invalid/fork.git");
        await fixture.GitAsync("config", $"remote.{fork}.fetch", $"+refs/heads/*:refs/remotes/{fork}/*");
        await fixture.GitAsync("config", $"branch.{Branch}.remote", fork);
        await fixture.GitAsync("config", $"branch.{Branch}.merge", "refs/heads/" + Branch);
        await fixture.GitAsync("update-ref", $"refs/remotes/{fork}/{Branch}", "HEAD");
    }
}
