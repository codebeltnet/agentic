using System.Text.Json;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests.Skills;

/// <summary>Ordinary changelog scopes keep their ranges and stay offline.</summary>
public class ReleaseScopeOrdinaryTest : Test
{
    public ReleaseScopeOrdinaryTest(ITestOutputHelper output) : base(output)
    {
    }

    [Theory]
    [InlineData("feature/widget", null, null)]
    [InlineData("v1.1.0/widget", "1.1.0", "planned")]
    public async Task BranchOfASubsequentRelease_ShouldKeepTheBranchUniqueRangeWithoutCallingAProvider(string branch, string? version, string? state)
    {
        using var fixture = new ReleaseScopeFixture();
        var release = fixture.Commit("main", "CHANGELOG.md", ReleaseScopeFixture.Changelog("1.0.0"));
        fixture.Ref("refs/tags/v1.0.0", release);
        fixture.Ref("refs/remotes/origin/main", release);
        var first = fixture.Commit(branch, "a.txt", "a", from: release);
        var second = fixture.Commit(branch, "b.txt", "b", from: first);
        await fixture.ImportAsync(branch);

        var scope = await fixture.ResolveAsync("--check-publication", "--progress-file", fixture.ProgressFile);

        Assert.Equal(0, scope.ExitCode);
        Assert.Equal("origin/main", scope.Text("comparison_ref"));
        Assert.Equal($"{fixture.Sha(release)}..{fixture.Sha(second)}", scope.Text("history_range"));
        Assert.Equal(scope.Text("history_range"), scope.Text("diff_range"));
        Assert.Equal(fixture.Sha(release), scope.Text("excluded_boundary_commit"));
        Assert.Equal(fixture.Shas(first, second), scope.Commits);
        Assert.False(scope.Json.GetProperty("base_history_bleed").GetBoolean());
        Assert.Equal("ordinary", scope.Text("scope_mode"));
        Assert.Equal("resolved", scope.Text("scope_status"));
        Assert.Equal("default-branch", scope.Text("base_source"));
        Assert.Equal(version, scope.Text("target_version"));
        Assert.Equal(state, scope.Text("release_state"));
        var transition = scope.Json.GetProperty("version_transition");
        if (version is null)
        {
            Assert.Equal(JsonValueKind.Null, transition.ValueKind);
        }
        else
        {
            // The class comes from the version step after the tagged 1.0.0, not from what the branch changed.
            Assert.Equal("1.0.0", transition.GetProperty("previous_version").GetString());
            Assert.Equal("release-tag", transition.GetProperty("previous_source").GetString());
            Assert.Equal("minor", transition.GetProperty("class").GetString());
            Assert.False(transition.GetProperty("initial_development").GetBoolean());
            Assert.Equal(["additions", "fixes"], transition.GetProperty("allowed_changes").EnumerateArray().Select(kind => kind.GetString()));
            Assert.Equal(JsonValueKind.Null, transition.GetProperty("problem").ValueKind);
        }

        Assert.Empty(scope.SupersededTags);
        Assert.False(fixture.ProviderWasCalled);
        Assert.StartsWith("[START]", scope.Stderr, StringComparison.Ordinal);
        Assert.Contains("[COMPLETE]", scope.Stderr, StringComparison.Ordinal);
        ReleaseScopePublicationTest.AssertProgress(fixture, "succeeded", 0);
    }

    [Fact]
    public async Task FirstReleaseWithoutTags_ShouldUseTheSeededDefaultBranchAsBaseline()
    {
        using var fixture = new ReleaseScopeFixture();
        var seed = fixture.EmptyRoot("main");
        fixture.Ref("refs/remotes/origin/main", seed);
        var first = fixture.Commit("v0.1.0/init", "a.txt", "a", from: seed);
        await fixture.ImportAsync("v0.1.0/init");

        var scope = await fixture.ResolveAsync();

        Assert.Equal(0, scope.ExitCode);
        Assert.Equal("ordinary", scope.Text("scope_mode"));
        Assert.Equal("planned", scope.Text("release_state"));
        Assert.Equal(fixture.Shas(first), scope.Commits);
        var transition = scope.Json.GetProperty("version_transition");
        Assert.Equal("initial", transition.GetProperty("class").GetString());
        Assert.True(transition.GetProperty("initial_development").GetBoolean());
        Assert.Equal(JsonValueKind.Null, transition.GetProperty("previous_version").ValueKind);
    }

    [Fact]
    public async Task DraftEntryOnTheBranchAlone_ShouldStayOrdinary()
    {
        using var fixture = new ReleaseScopeFixture();
        var release = fixture.Commit("main", "CHANGELOG.md", ReleaseScopeFixture.Changelog("1.0.0"));
        fixture.Ref("refs/remotes/origin/main", release);
        var draft = fixture.Commit("v1.1.0/widget", "CHANGELOG.md", ReleaseScopeFixture.Changelog("1.1.0", "1.0.0"), from: release);
        await fixture.ImportAsync("v1.1.0/widget");

        var scope = await fixture.ResolveAsync();

        Assert.Equal("ordinary", scope.Text("scope_mode"));
        Assert.Equal(fixture.Shas(draft), scope.Commits);
    }

    [Fact]
    public async Task ExplicitBase_ShouldKeepItsRange()
    {
        using var fixture = new ReleaseScopeFixture();
        var root = fixture.Commit("main", "a.txt", "a");
        fixture.Ref("refs/remotes/origin/main", root);
        var maintenance = fixture.Commit("release/1.x", "b.txt", "b", from: root);
        var change = fixture.Commit("v1.0.1/fix", "c.txt", "c", from: maintenance);
        await fixture.ImportAsync("v1.0.1/fix");

        var scope = await fixture.ResolveAsync("--base-ref", "release/1.x");

        Assert.Equal(0, scope.ExitCode);
        Assert.Equal("explicit-base", scope.Text("base_source"));
        Assert.Equal(fixture.Shas(change), scope.Commits);
    }

    [Fact]
    public async Task ExplicitTargetVersion_ShouldOverrideTheBranchHint()
    {
        using var fixture = new ReleaseScopeFixture();
        var release = fixture.Commit("main", "CHANGELOG.md", ReleaseScopeFixture.Changelog("1.0.0"));
        fixture.Ref("refs/tags/v1.0.0", release);
        fixture.Ref("refs/remotes/origin/main", release);
        fixture.Commit("v1.0.0/post-release-fix", "a.txt", "a", from: release);
        await fixture.ImportAsync("v1.0.0/post-release-fix");

        var scope = await fixture.ResolveAsync("--target-version", "v1.0.1");

        Assert.Equal(0, scope.ExitCode);
        Assert.Equal("1.0.1", scope.Text("target_version"));
        Assert.Equal("ordinary", scope.Text("scope_mode"));
    }

    [Fact]
    public async Task EntityResolver_ShouldClassifyAgainstTheEmptyTreeOfAFirstRelease()
    {
        using var fixture = new ReleaseScopeFixture();
        fixture.Commit("main", "src/app.txt", "a");
        await fixture.ImportAsync("main");

        var result = await SkillScript.RunAsync(
            "dotnet",
            [await BuiltSkillApp.GetAsync("skills/git-keep-a-changelog/scripts/resolve-release-entity.cs"),
                "--repository", fixture.Repository, "--base-commit", "4b825dc642cb6eb9a060e54bf8d69288fbee4904", "--entity-path", "src/app.txt", "--section", "Added"],
            fixture.Repository,
            null,
            TestContext.Current.CancellationToken);

        Assert.True(result.ExitCode == 0, result.Stderr);
        Assert.Equal("Added", JsonDocument.Parse(result.Stdout).RootElement.GetProperty("classification").GetString());
    }
}
