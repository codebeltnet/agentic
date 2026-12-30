using System.Text.Json;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests.Skills;

/// <summary>Initial release consolidation: merged pull requests with different version prefixes form one unpublished release.</summary>
[Trait("Category", "Integration")]
public class ReleaseScopeConsolidationTest : Test
{
    internal const string Preparation = "v0.19.0/hardlink-deliver-authority-and-smith";
    internal static readonly string[] Package = ["nuget:demo"];

    internal static readonly string[] Reproduction =
    [
        "V0.18.1/fix retrospective (#63)",
        "V0.19.0/development version authority (#67)",
        "V0.19.0/expression-smith (#68)",
        "V0.19.0/hardlink (#64)",
        "V0.19.0/deliver (#66)",
    ];

    public ReleaseScopeConsolidationTest(ITestOutputHelper output) : base(output)
    {
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(3)]
    public async Task FivePullRequests_ShouldFormOneReleaseWithAndWithoutBranchCommits(int corrections)
    {
        using var fixture = new ReleaseScopeFixture();
        var (release, merged) = await ImportAsync(fixture, "0.18.0", Preparation, Reproduction, corrections);
        var refs = await fixture.GitAsync("for-each-ref");
        var evidence = Published(fixture, "0.18.0");

        var first = await fixture.ResolveAsync(evidence);
        var second = await fixture.ResolveAsync(evidence);

        TestOutput.WriteLine(first.Stdout);
        AssertConsolidated(fixture, first, "0.19.0", release, merged);
        Assert.Equal(5 + corrections, first.Commits.Length);
        Assert.Equal("v0.18.0", first.Text("comparison_ref"));
        Assert.Equal("published-tag", first.Text("base_source"));
        Assert.Equal("planned", first.Text("release_state"));
        Assert.Equal("branch", first.Text("version_source"));
        Assert.Equal(["0.18.1", "0.19.0", "0.19.0", "0.19.0", "0.19.0"], Intents(first));
        Assert.Contains("the earlier intent 0.18.1 is included in it", first.Text("decision_reason"), StringComparison.Ordinal);
        Assert.Equal("minor", first.Json.GetProperty("version_transition").GetProperty("class").GetString());
        Assert.Equal(first.Stdout, second.Stdout);
        Assert.Equal(refs, await fixture.GitAsync("for-each-ref"));
        Assert.False(fixture.ProviderWasCalled);
    }

    [Fact]
    public async Task PendingChanges_ShouldOverlayTheCompleteScope()
    {
        using var fixture = new ReleaseScopeFixture();
        var (release, merged) = await ImportAsync(fixture, "0.18.0", Preparation, Reproduction);
        await fixture.GitAsync("reset", "-q", "--hard");
        await File.WriteAllTextAsync(Path.Combine(fixture.Repository, "pending.txt"), "pending", TestContext.Current.CancellationToken);

        var scope = await fixture.ResolveAsync(Published(fixture, "0.18.0"));
        var entity = await SkillScript.RunAsync(
            "dotnet",
            [.. AgenticCli.Command("resolve-release-entity"), "--repository", fixture.Repository, "--base-commit", scope.Text("merge_base")!,
                "--head-commit", scope.Text("head_commit")!, "--include-worktree", "--entity-path", "pending.txt", "--section", "Added"],
            fixture.Repository,
            null,
            TestContext.Current.CancellationToken);

        AssertConsolidated(fixture, scope, "0.19.0", release, merged);
        Assert.True(entity.ExitCode == 0, entity.Stderr);
        Assert.Equal("?? pending.txt", (await fixture.GitAsync("status", "--porcelain")).Trim());
    }

    [Theory]
    [InlineData("0.18.0", "v0.19.0/release", "0.19.0", "V0.18.1/a (#1)", "V0.19.0/b (#2)")] // patch into minor
    [InlineData("0.18.0", "v1.0.0/release", "1.0.0", "V0.19.0/a (#1)", "V1.0.0/b (#2)")] // minor into major
    [InlineData("0.18.1", "v0.18.5/release", "0.18.5", "V0.18.2/a (#1)", "V0.18.5/b (#2)")] // patch into patch
    [InlineData("0.18.0", "v0.19.0/release", "0.19.0", "V0.19.0/a (#1)", "V0.18.1/b (#2)")] // lower intent merged last
    [InlineData("1.9.8", "v1.9.9/release", "1.10.0", "V1.9.9/a (#1)", "V1.10.0/b (#2)")] // numeric order
    [InlineData("1.1.0", "v1.3.0/release", "1.3.0", "V1.2.0/a (#1)", "V1.2.1/b (#2)", "V1.3.0/c (#3)")]
    [InlineData("0.18.0", "v0.19.0/release", "0.19.0", "Tidy the build", "V0.18.1/a (#1)", "Bump Demo to v9.0.0 (#2)")] // unversioned work
    [InlineData("0.18.0", "v1.0.0/release", "1.0.0", "V0.18.1/a (#1)", "V0.19.0/b (#2)")] // branch above every intent
    [InlineData("0.18.0", "v0.18.1/release", "0.19.0", "V0.18.1/a (#1)", "V0.19.0/b (#2)")] // branch below an intent
    [InlineData("0.18.0", "v0.19.0/release", "0.19.0", "V0.18.0/late (#1)", "V0.19.0/b (#2)")] // intent of the released version
    public async Task HighestIntent_ShouldWinWhateverTheMergeOrder(string published, string branch, string expected, params string[] subjects)
    {
        using var fixture = new ReleaseScopeFixture();
        var (release, merged) = await ImportAsync(fixture, published, branch, subjects, corrections: 1);

        var scope = await fixture.ResolveAsync(Published(fixture, published));

        AssertConsolidated(fixture, scope, expected, release, merged);
        var raised = !branch.StartsWith($"v{expected}/", StringComparison.Ordinal);
        Assert.Equal(raised ? "release-intent" : "branch", scope.Text("version_source"));
        var named = branch[1..branch.IndexOf('/', StringComparison.Ordinal)];
        Assert.Equal(raised, scope.Text("decision_reason")!.Contains($"the branch names {named}, but merged work was intended for {expected}", StringComparison.Ordinal));
    }

    /// <summary>The boundary behind an unpublished tag uncovers a higher intent, so the target is raised twice.</summary>
    [Fact]
    public async Task TargetRaisedTwice_ShouldStillNameTheVersionOfTheBranch()
    {
        using var fixture = new ReleaseScopeFixture();
        var release = Release(fixture, "0.18.0");
        var high = fixture.Commit("main", "a.txt", "a", from: release, subject: "V0.20.0/a (#1)");
        var tagged = fixture.Commit("main", "b.txt", "b", from: high, subject: "V0.18.1/b (#2)");
        fixture.Ref("refs/tags/v0.18.1", tagged);
        var tip = fixture.Commit("main", "c.txt", "c", from: tagged, subject: "V0.19.0/c (#3)");
        fixture.Ref("refs/remotes/origin/main", tip);
        fixture.Ref("refs/heads/v0.18.2/release", tip);
        await fixture.ImportAsync("v0.18.2/release");

        var scope = await fixture.ResolveAsync(fixture.Evidence(Package, ("0.18.0", "nuget:demo", "published", "observed"), ("0.18.1", "nuget:demo", "unpublished", "observed")));

        AssertConsolidated(fixture, scope, "0.20.0", release, [high, tagged, tip]);
        Assert.Contains("the branch names 0.18.2, but merged work was intended for 0.20.0", scope.Text("decision_reason"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task MergeCommits_ShouldCarryTheIntentOfTheMergedBranch()
    {
        using var fixture = new ReleaseScopeFixture();
        var release = Release(fixture, "0.18.0");
        var patch = fixture.Commit("v0.18.1/fix", "a.txt", "a", from: release);
        var one = fixture.Commit("main", "a.txt", "a", from: release, merge: patch, subject: "Merge pull request #1 from owner/v0.18.1/fix");
        var minor = fixture.Commit("v0.19.0/new", "b.txt", "b", from: one);
        var two = fixture.Commit("main", "b.txt", "b", from: one, merge: minor, subject: "Merge branch 'v0.19.0/new'");
        fixture.Ref("refs/remotes/origin/main", two);
        fixture.Ref("refs/heads/v0.19.0/release", two);
        await fixture.ImportAsync("v0.19.0/release");

        var scope = await fixture.ResolveAsync(Published(fixture, "0.18.0"));

        AssertConsolidated(fixture, scope, "0.19.0", release, [patch, one, minor, two]);
        Assert.Equal(["0.18.1", "0.19.0"], Intents(scope));
    }

    /// <summary>The draft on the preparation branch and later corrections stay in the scope that produced the draft.</summary>
    [Fact]
    public async Task DraftOnTheBranch_ShouldKeepTheCompleteScope()
    {
        using var fixture = new ReleaseScopeFixture();
        var release = Release(fixture, "0.18.0");
        var merged = Merge(fixture, release, Reproduction);
        var draft = fixture.Commit(Preparation, "CHANGELOG.md", ReleaseScopeFixture.Changelog("0.19.0", "0.18.0"), from: merged[^1]);
        var fix = fixture.Commit(Preparation, "fix.txt", "fix", from: draft);
        await fixture.ImportAsync(Preparation);

        var scope = await fixture.ResolveAsync(Published(fixture, "0.18.0"));

        AssertConsolidated(fixture, scope, "0.19.0", release, [.. merged, draft, fix]);
    }

    /// <summary>A merged draft is the existing corrective continuation, also when the branch names a lower version.</summary>
    [Theory]
    [InlineData("v0.19.0/fix")]
    [InlineData("v0.18.1/fix")]
    public async Task DraftOnTheComparisonBranch_ShouldStayACorrectiveContinuation(string branch)
    {
        using var fixture = new ReleaseScopeFixture();
        var release = Release(fixture, "0.18.0");
        var merged = Merge(fixture, release, Reproduction);
        var draft = fixture.Commit("main", "CHANGELOG.md", ReleaseScopeFixture.Changelog("0.19.0", "0.18.0"), from: merged[^1]);
        fixture.Ref("refs/remotes/origin/main", draft);
        var fix = fixture.Commit(branch, "fix.txt", "fix", from: draft);
        await fixture.ImportAsync(branch);

        var scope = await fixture.ResolveAsync(fixture.Evidence(Package, ("0.19.0", "nuget:demo", "unpublished", "observed"), ("0.18.0", "nuget:demo", "published", "observed")));

        Assert.True(scope.ExitCode == 0, scope.Stdout + scope.Stderr);
        Assert.Equal("corrective-continuation", scope.Text("scope_mode"));
        Assert.Equal("0.19.0", scope.Text("target_version"));
        Assert.Equal(fixture.Shas([.. merged, draft, fix]), scope.Commits);
    }

    [Fact]
    public async Task ExplicitHigherVersion_ShouldConsolidateOnTheDefaultBranch()
    {
        using var fixture = new ReleaseScopeFixture();
        var (release, merged) = await ImportAsync(fixture, "0.18.0", "main", Reproduction);

        var scope = await fixture.ResolveAsync(["--target-version", "1.0.0", .. Published(fixture, "0.18.0")]);

        AssertConsolidated(fixture, scope, "1.0.0", release, merged);
        Assert.Equal("explicit", scope.Text("version_source"));
    }

    [Fact]
    public async Task FirstRelease_ShouldConsolidateFromTheSeed()
    {
        using var fixture = new ReleaseScopeFixture();
        var seed = fixture.EmptyRoot("main");
        var merged = Merge(fixture, seed, ["V0.1.0/a (#1)", "V0.2.0/b (#2)"]);
        fixture.Ref("refs/heads/v0.2.0/release", merged[^1]);
        await fixture.ImportAsync("v0.2.0/release");

        var scope = await fixture.ResolveAsync();

        AssertConsolidated(fixture, scope, "0.2.0", seed, merged);
        Assert.Equal("empty-root-commit", scope.Text("base_source"));
    }

    internal static void AssertConsolidated(ReleaseScopeFixture fixture, ReleaseScope scope, string version, int boundary, int[] commits)
    {
        Assert.True(scope.ExitCode == 0, scope.Stdout + scope.Stderr);
        Assert.Equal("release-consolidation", scope.Text("scope_mode"));
        Assert.Equal("resolved", scope.Text("scope_status"));
        Assert.Equal(version, scope.Text("target_version"));
        Assert.Equal(fixture.Shas(commits), scope.Commits);
        Assert.Equal($"{fixture.Sha(boundary)}..{fixture.Sha(commits[^1])}", scope.Text("history_range"));
        Assert.Equal(scope.Text("history_range"), scope.Text("diff_range"));
        Assert.Equal(scope.Text("history_range"), scope.Text("complete_history_range"));
        Assert.Equal(fixture.Sha(boundary), scope.Text("excluded_boundary_commit"));
        Assert.False(scope.Json.GetProperty("base_history_bleed").GetBoolean());
        Assert.Equal(JsonValueKind.Null, scope.Json.GetProperty("required_input").ValueKind);
    }

    internal static string[] Intents(ReleaseScope scope) =>
        [.. scope.Json.GetProperty("release_intents").EnumerateArray().Select(intent => intent.GetProperty("version").GetString()!)];

    internal static string[] Published(ReleaseScopeFixture fixture, string version) =>
        fixture.Evidence(Package, (version, "nuget:demo", "published", "observed"));

    internal static int Release(ReleaseScopeFixture fixture, string version)
    {
        var release = fixture.Commit("main", "CHANGELOG.md", ReleaseScopeFixture.Changelog(version), subject: $"V{version}/release (#0)");
        fixture.Ref($"refs/tags/v{version}", release);
        return release;
    }

    internal static int[] Merge(ReleaseScopeFixture fixture, int from, string[] subjects)
    {
        var merged = new List<int>();
        foreach (var subject in subjects)
        {
            from = fixture.Commit("main", $"merged-{merged.Count}.txt", subject, from: from, subject: subject);
            merged.Add(from);
        }

        fixture.Ref("refs/remotes/origin/main", from);
        return [.. merged];
    }

    /// <summary>A published release, squash merges on the default branch, and a branch from its tip with optional corrections.</summary>
    internal static async Task<(int Release, int[] Commits)> ImportAsync(ReleaseScopeFixture fixture, string published, string branch, string[] subjects, int corrections = 0)
    {
        var release = Release(fixture, published);
        var commits = Merge(fixture, release, subjects).ToList();
        var tip = commits.Count > 0 ? commits[^1] : release;
        if (branch != "main") fixture.Ref($"refs/heads/{branch}", tip);
        for (var index = 0; index < corrections; index++)
        {
            tip = fixture.Commit(branch, $"correction-{index}.txt", "correction", from: tip);
            commits.Add(tip);
        }

        await fixture.ImportAsync(branch);
        return (release, [.. commits]);
    }
}
