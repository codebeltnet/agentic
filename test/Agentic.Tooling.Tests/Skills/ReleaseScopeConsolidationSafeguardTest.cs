using Codebelt.Extensions.Xunit;
using Xunit;
using static Agentic.Tooling.Tests.Skills.ReleaseScopeConsolidationTest;

namespace Agentic.Tooling.Tests.Skills;

/// <summary>Where consolidation ends: isolation, publication evidence, explicit constraints and incomplete history.</summary>
[Trait("Category", "Integration")]
public class ReleaseScopeConsolidationSafeguardTest : Test
{
    public ReleaseScopeConsolidationSafeguardTest(ITestOutputHelper output) : base(output)
    {
    }

    [Theory]
    [InlineData("published", 0)]
    [InlineData("unpublished", 0)]
    [InlineData(null, 2)]
    public async Task IntermediateTag_ShouldBeABoundaryOnlyWhenItWasPublished(string? status, int exitCode)
    {
        using var fixture = new ReleaseScopeFixture();
        var release = Release(fixture, "0.18.0");
        var patch = fixture.Commit("main", "a.txt", "a", from: release, subject: "V0.18.1/fix (#1)");
        fixture.Ref("refs/tags/v0.18.1", patch);
        var minor = fixture.Commit("main", "b.txt", "b", from: patch, subject: "V0.19.0/new (#2)");
        fixture.Ref("refs/remotes/origin/main", minor);
        fixture.Ref("refs/heads/v0.19.0/release", minor);
        await fixture.ImportAsync("v0.19.0/release");
        List<(string, string, string, string)> evidence = [("0.18.0", "nuget:demo", "published", "observed")];
        if (status is not null) evidence.Add(("0.18.1", "nuget:demo", status, "observed"));

        var scope = await fixture.ResolveAsync(fixture.Evidence(Package, [.. evidence]));

        if (exitCode == 2)
        {
            ReleaseScopeContinuationTest.AssertBlocked(scope);
            Assert.Contains("0.18.1", scope.Text("required_input"), StringComparison.Ordinal);
            return;
        }

        var published = status == "published";
        AssertConsolidated(fixture, scope, "0.19.0", published ? patch : release, published ? [minor] : [patch, minor]);
        Assert.Equal(published ? ["0.19.0"] : ["0.18.1", "0.19.0"], Intents(scope));
        Assert.Equal(published ? [] : ["v0.18.1"], scope.SupersededTags);
    }

    [Fact]
    public async Task TagAlone_ShouldAskForEvidenceAndAcceptTheReleaseListing()
    {
        using var fixture = new ReleaseScopeFixture();
        var (release, merged) = await ImportAsync(fixture, "0.18.0", Preparation, Reproduction);
        await fixture.GitAsync("remote", "add", "origin", "https://github.com/example/demo.git");
        fixture.GitHub(releases: [("v0.18.0", false)]);

        var unproven = await fixture.ResolveAsync();
        var listed = await fixture.ResolveAsync("--check-publication");

        ReleaseScopeContinuationTest.AssertBlocked(unproven);
        Assert.Contains("Provide publication evidence for 0.18.0", unproven.Text("required_input"), StringComparison.Ordinal);
        AssertConsolidated(fixture, listed, "0.19.0", release, merged);
    }

    [Theory]
    [InlineData("0.18.1", "published", "published")]
    [InlineData("0.19.0", "published", "published")]
    [InlineData("0.18.1", "unknown", "unknown")]
    public async Task EvidenceAgainstAnUntaggedIntent_ShouldBlock(string version, string status, string state)
    {
        using var fixture = new ReleaseScopeFixture();
        await ImportAsync(fixture, "0.18.0", Preparation, Reproduction);

        var scope = await fixture.ResolveAsync(fixture.Evidence(Package, ("0.18.0", "nuget:demo", "published", "observed"), (version, "nuget:demo", status, "observed")));

        ReleaseScopeContinuationTest.AssertBlocked(scope);
        Assert.Equal(state, scope.Text("release_state"));
        Assert.Contains(version, scope.Text("required_input"), StringComparison.Ordinal);
    }

    /// <summary>Without local tags nothing asks for the listing before the lineage check, which must still know it.</summary>
    [Fact]
    public async Task PublishedReleaseWithoutAnyLocalTag_ShouldBlockTheFirstRelease()
    {
        using var fixture = new ReleaseScopeFixture();
        var seed = fixture.EmptyRoot("main");
        var merged = Merge(fixture, seed, ["Initial work", "V0.2.0/b (#2)"]);
        fixture.Ref("refs/heads/v0.2.0/release", merged[^1]);
        await fixture.ImportAsync("v0.2.0/release");
        await fixture.GitAsync("remote", "add", "origin", "https://github.com/example/demo.git");
        fixture.GitHub(releases: [("v0.1.0", false)]);

        var scope = await fixture.ResolveAsync("--check-publication");

        ReleaseScopeContinuationTest.AssertBlocked(scope);
        Assert.Contains("published releases have no local tag: 0.1.0", scope.Text("decision_reason"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task DraftReleaseOfTheTarget_ShouldBePrepared()
    {
        using var fixture = new ReleaseScopeFixture();
        var (release, merged) = await ImportAsync(fixture, "0.18.0", Preparation, Reproduction);
        await fixture.GitAsync("remote", "add", "origin", "https://github.com/example/demo.git");
        fixture.GitHub(releases: [("v0.18.0", false), ("v0.19.0", true)]);

        var scope = await fixture.ResolveAsync(["--check-publication", .. fixture.Evidence(["github-release"])]);

        AssertConsolidated(fixture, scope, "0.19.0", release, merged);
        Assert.Equal("prepared", scope.Text("release_state"));
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    public async Task BlankExplicitVersion_ShouldFailInsteadOfFallingBackToTheBranch(string version)
    {
        using var fixture = new ReleaseScopeFixture();
        await ImportAsync(fixture, "0.18.0", Preparation, Reproduction);

        var scope = await fixture.ResolveAsync(["--target-version", version, .. Published(fixture, "0.18.0")]);

        Assert.Equal(1, scope.ExitCode);
        Assert.Contains("TargetVersion is not a semantic version", scope.Stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task IntentTaggedOnAnotherReleaseLine_ShouldBlock()
    {
        using var fixture = new ReleaseScopeFixture();
        var release = Release(fixture, "0.18.0");
        fixture.Ref("refs/tags/v0.18.1", fixture.Commit("release/0.18", "a.txt", "a", from: release));
        var tip = fixture.Commit("main", "a.txt", "a", from: release, subject: "V0.18.1/fix (#1)");
        tip = fixture.Commit("main", "b.txt", "b", from: tip, subject: "V0.19.0/new (#2)");
        fixture.Ref("refs/remotes/origin/main", tip);
        fixture.Ref("refs/heads/v0.19.0/release", tip);
        await fixture.ImportAsync("v0.19.0/release");

        var scope = await fixture.ResolveAsync(Published(fixture, "0.18.0"));

        ReleaseScopeContinuationTest.AssertBlocked(scope);
        Assert.Contains("another release line", scope.Text("decision_reason"), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("v0.18.0", 6)]
    [InlineData("origin/main", 1)]
    public async Task ExplicitBase_ShouldKeepItsRangeWithoutEvidence(string baseRef, int count)
    {
        using var fixture = new ReleaseScopeFixture();
        var (_, merged) = await ImportAsync(fixture, "0.18.0", Preparation, Reproduction, corrections: 1);

        var scope = await fixture.ResolveAsync("--base-ref", baseRef);

        Assert.Equal(0, scope.ExitCode);
        Assert.Equal("explicit-base", scope.Text("base_source"));
        Assert.Equal("ordinary", scope.Text("scope_mode"));
        Assert.Equal(fixture.Shas(merged[^count..]), scope.Commits);
        Assert.Equal(count == 1, scope.Text("decision_reason")!.Contains("which the explicit base leaves out", StringComparison.Ordinal));
    }

    /// <summary>An explicit base needs no evidence, but what is supplied is never ignored.</summary>
    [Theory]
    [InlineData("0.19.0", "published", "published")] // the target itself, without a tag
    [InlineData("0.18.1", "published", "published")] // an intent inside the range, without a tag
    [InlineData("0.18.1", "unknown", "unknown")]
    [InlineData("0.18.0", "published", "planned")] // the base, which is outside of the range
    [InlineData("0.19.0", "prepared", "prepared")]
    public async Task ExplicitBaseWithEvidence_ShouldBlockWhenItsRangeWasPublished(string version, string status, string state)
    {
        using var fixture = new ReleaseScopeFixture();
        var (_, merged) = await ImportAsync(fixture, "0.18.0", Preparation, Reproduction);

        var scope = await fixture.ResolveAsync(["--base-ref", "v0.18.0", .. fixture.Evidence(Package, (version, "nuget:demo", status, "observed"))]);

        Assert.Equal(state, scope.Text("release_state"));
        if (state is "planned" or "prepared")
        {
            Assert.Equal(0, scope.ExitCode);
            Assert.Equal(fixture.Shas(merged), scope.Commits);
            return;
        }

        ReleaseScopeContinuationTest.AssertBlocked(scope);
        Assert.Contains(version, scope.Text("required_input"), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("published", 2)]
    [InlineData("unpublished", 0)]
    [InlineData(null, 0)]
    public async Task ExplicitBaseBeforeAnotherTag_ShouldBlockOnlyWhenThatTagWasPublished(string? status, int exitCode)
    {
        using var fixture = new ReleaseScopeFixture();
        var (release, _, tip) = await ImportTaggedAsync(fixture, "V1.1.0/new (#1)");
        List<(string, string, string, string)> evidence = [("1.0.0", "nuget:demo", "published", "observed")];
        if (status is not null) evidence.Add(("1.1.0", "nuget:demo", status, "observed"));

        var scope = await fixture.ResolveAsync(["--base-ref", "v1.0.0", .. fixture.Evidence(Package, [.. evidence])]);

        Assert.Equal(exitCode, scope.ExitCode);
        if (exitCode == 2)
        {
            Assert.Equal("published", scope.Text("release_state"));
            Assert.Contains("v1.1.0", scope.Text("required_input"), StringComparison.Ordinal);
            return;
        }

        Assert.Equal(fixture.Sha(release), scope.Text("comparison_commit"));
        Assert.Contains(fixture.Sha(tip), scope.Commits);
    }

    /// <summary>A tag at the tip of the merged work hides that work only as long as nobody knows that it was never published.</summary>
    [Theory]
    [InlineData("V1.1.0/new (#1)", "unpublished", true)]
    [InlineData("Tidy the build", "unpublished", true)]
    [InlineData("V1.1.0/new (#1)", "published", false)]
    [InlineData("V1.1.0/new (#1)", "unknown", false)]
    [InlineData("V1.1.0/new (#1)", null, false)]
    public async Task TagKnownToBeUnpublished_ShouldNotEndTheSearchForUnreleasedWork(string subject, string? status, bool consolidates)
    {
        using var fixture = new ReleaseScopeFixture();
        var (release, merged, tip) = await ImportTaggedAsync(fixture, subject);
        List<(string, string, string, string)> evidence = [("1.0.0", "nuget:demo", "published", "observed")];
        if (status is not null) evidence.Add(("1.1.0", "nuget:demo", status, "observed"));

        var scope = await fixture.ResolveAsync(fixture.Evidence(Package, [.. evidence]));

        if (consolidates)
        {
            AssertConsolidated(fixture, scope, "1.2.0", release, [merged, tip]);
            Assert.Equal(["v1.1.0"], scope.SupersededTags);
            return;
        }

        Assert.Equal(0, scope.ExitCode);
        Assert.Equal("ordinary", scope.Text("scope_mode"));
        Assert.Equal(fixture.Shas(tip), scope.Commits);
    }

    /// <summary>The release listing decides like supplied evidence, once the evidence file names the channels.</summary>
    [Fact]
    public async Task TagWithoutARelease_ShouldNotEndTheSearchForUnreleasedWork()
    {
        using var fixture = new ReleaseScopeFixture();
        var (release, merged, tip) = await ImportTaggedAsync(fixture, "V1.1.0/new (#1)");
        await fixture.GitAsync("remote", "add", "origin", "https://github.com/example/demo.git");
        fixture.GitHub(releases: [("v1.0.0", false)]);

        var scope = await fixture.ResolveAsync(["--check-publication", .. fixture.Evidence(["github-release"])]);

        AssertConsolidated(fixture, scope, "1.2.0", release, [merged, tip]);
    }

    /// <summary>What was supplied still counts when the listing cannot be read. The tag must not become the boundary again.</summary>
    [Fact]
    public async Task UnreadableListing_ShouldNotTurnAnUnpublishedTagIntoTheBoundary()
    {
        using var fixture = new ReleaseScopeFixture();
        await ImportTaggedAsync(fixture, "V1.1.0/new (#1)");
        await fixture.GitAsync("remote", "add", "origin", "https://github.com/example/demo.git");
        fixture.GitHub(exitCode: 1, stderr: "HTTP 502");

        var scope = await fixture.ResolveAsync(["--check-publication", .. fixture.Evidence(["github-release"],
            ("1.1.0", "github-release", "unpublished", "observed"), ("1.0.0", "github-release", "published", "observed"))]);

        TestOutput.WriteLine(scope.Stdout + scope.Stderr);
        Assert.NotEqual("v1.1.0", scope.Text("comparison_ref"));
        Assert.NotEqual("resolved", scope.Text("scope_status"));
    }

    /// <summary>The published 1.0.0, one merged commit that is tagged v1.1.0, and one commit on the branch of 1.2.0.</summary>
    private static async Task<(int Release, int Merged, int Tip)> ImportTaggedAsync(ReleaseScopeFixture fixture, string subject)
    {
        var release = Release(fixture, "1.0.0");
        var merged = fixture.Commit("main", "a.txt", "a", from: release, subject: subject);
        fixture.Ref("refs/tags/v1.1.0", merged);
        fixture.Ref("refs/remotes/origin/main", merged);
        var tip = fixture.Commit("v1.2.0/release", "b.txt", "b", from: merged);
        await fixture.ImportAsync("v1.2.0/release");
        return (release, merged, tip);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExplicitVersionBelowAnIntent_ShouldBeAConflict(bool explicitBase)
    {
        using var fixture = new ReleaseScopeFixture();
        var (_, merged) = await ImportAsync(fixture, "0.18.0", Preparation, Reproduction);
        string[] range = explicitBase ? ["--base-ref", "v0.18.0"] : Published(fixture, "0.18.0");

        var scope = await fixture.ResolveAsync(["--target-version", "0.18.1", .. range]);

        Assert.Equal(2, scope.ExitCode);
        Assert.Equal("conflict", scope.Text("scope_status"));
        Assert.Equal("0.18.1", scope.Text("target_version"));
        Assert.Equal("explicit", scope.Text("version_source"));
        Assert.Equal(fixture.Shas(merged), scope.Commits);
        Assert.Contains("Choose 0.19.0", scope.Text("required_input"), StringComparison.Ordinal);
        Assert.Contains("needs no other run", scope.Text("required_input"), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("feature/widget", "V0.19.0/other (#1)")] // no release is targeted
    [InlineData("v0.19.0/widget", "Tidy the build")] // nothing on the comparison branch names a release
    [InlineData("v0.19.0/widget", "V0.18.0/late (#1)")] // the only intent is settled by the released version
    [InlineData("v0.19.0-rc.1/widget", "V0.19.0/other (#1)")] // prerelease rules are unchanged
    public async Task BranchWithoutConsolidationContext_ShouldKeepItsIsolation(string branch, string subject)
    {
        using var fixture = new ReleaseScopeFixture();
        var (_, merged) = await ImportAsync(fixture, "0.18.0", branch, [subject], corrections: 2);

        var scope = await fixture.ResolveAsync("--check-publication");

        Assert.Equal(0, scope.ExitCode);
        Assert.Equal("ordinary", scope.Text("scope_mode"));
        Assert.Equal("origin/main", scope.Text("comparison_ref"));
        Assert.Equal(fixture.Shas(merged[1..]), scope.Commits);
        Assert.Equal(branch == "v0.19.0/widget", scope.Text("decision_reason")!.Contains("1 commit(s) that origin/main gained", StringComparison.Ordinal));
        Assert.False(fixture.ProviderWasCalled);
    }

    /// <summary>A maintenance branch never sees the intents that the default branch gained after the lines parted.</summary>
    [Fact]
    public async Task IndependentReleaseLine_ShouldKeepItsIsolation()
    {
        using var fixture = new ReleaseScopeFixture();
        var release = Release(fixture, "1.0.0");
        fixture.Ref("refs/remotes/origin/main", fixture.Commit("main", "a.txt", "a", from: release, subject: "V2.0.0/rewrite (#1)"));
        var fix = fixture.Commit("v1.0.1/fix", "b.txt", "b", from: release);
        await fixture.ImportAsync("v1.0.1/fix");

        var scope = await fixture.ResolveAsync();

        Assert.Equal(0, scope.ExitCode);
        Assert.Equal("1.0.1", scope.Text("target_version"));
        Assert.Equal("ordinary", scope.Text("scope_mode"));
        Assert.Equal(fixture.Shas(fix), scope.Commits);
    }

    [Fact]
    public async Task NothingSinceThePublishedRelease_ShouldSelectNothing()
    {
        using var fixture = new ReleaseScopeFixture();
        await ImportAsync(fixture, "0.18.0", "v0.19.0/release", []);

        var scope = await fixture.ResolveAsync();

        Assert.Equal(0, scope.ExitCode);
        Assert.Equal("ordinary", scope.Text("scope_mode"));
        Assert.Empty(scope.Commits);
        Assert.Empty(Intents(scope));
    }

    /// <summary>A cut inside the release hides work. A cut behind the published boundary does not.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ShallowClone_ShouldBlockOnlyWhenReleaseHistoryIsMissing(bool insideRelease)
    {
        using var fixture = new ReleaseScopeFixture();
        var (release, merged) = await ImportAsync(fixture, "0.18.0", Preparation, Reproduction);
        await File.WriteAllTextAsync(Path.Combine(fixture.Repository, ".git", "shallow"), fixture.Sha(insideRelease ? merged[1] : release) + "\n", TestContext.Current.CancellationToken);

        var scope = await fixture.ResolveAsync(Published(fixture, "0.18.0"));

        if (!insideRelease)
        {
            AssertConsolidated(fixture, scope, "0.19.0", release, merged);
            return;
        }

        ReleaseScopeContinuationTest.AssertBlocked(scope);
        Assert.Contains("shallow", scope.Text("decision_reason"), StringComparison.Ordinal);
    }

    /// <summary>Work that another entry documents is never absorbed; that entry needs a decision first.</summary>
    [Fact]
    public async Task DocumentedLowerRelease_ShouldNotBeAbsorbed()
    {
        using var fixture = new ReleaseScopeFixture();
        var release = Release(fixture, "0.18.0");
        var documented = fixture.Commit("main", "CHANGELOG.md", ReleaseScopeFixture.Changelog("0.18.1", "0.18.0"), from: release, subject: "V0.18.1/fix (#1)");
        var tip = fixture.Commit("main", "b.txt", "b", from: documented, subject: "V0.19.0/new (#2)");
        fixture.Ref("refs/remotes/origin/main", tip);
        fixture.Ref("refs/heads/v0.19.0/release", tip);
        await fixture.ImportAsync("v0.19.0/release");

        var scope = await fixture.ResolveAsync(Published(fixture, "0.18.0"));

        ReleaseScopeContinuationTest.AssertBlocked(scope);
        Assert.Contains("documents another release inside the scope: 0.18.1", scope.Text("decision_reason"), StringComparison.Ordinal);
    }
}
