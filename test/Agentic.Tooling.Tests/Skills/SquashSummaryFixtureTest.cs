using System.Text.RegularExpressions;
using Agentic.Evals;
using Codebelt.Agentic.Cli.BranchInspection;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests.Skills;

/// <summary>
/// The Git history eval fixtures of <c>git-visual-squash-summary</c>. The eval specifications grade against progress records
/// that name their commits, so a regenerated history must not leave those records behind.
/// </summary>
[Trait("Category", "Integration")]
public partial class SquashSummaryFixtureTest : Test
{
    private const string Fixtures = "skills/git-visual-squash-summary/evals/files/";

    public SquashSummaryFixtureTest(ITestOutputHelper output) : base(output)
    {
    }

    [Fact]
    public async Task LargeRepositoryFixture_ShouldMatchItsScaleAndProgressRecords()
    {
        using var fixture = new ReleaseScopeFixture();
        await fixture.ImportAsync("v1.1.0/connectors", await ReadAsync("large-repository/history.fi"));
        var main = (await fixture.GitAsync("rev-parse", "main")).Trim();
        var head = (await fixture.GitAsync("rev-parse", "HEAD")).Trim();
        var current = await ReadRecordAsync("large-repository/progress.md");
        var earlier = await ReadRecordAsync("large-repository/progress-earlier.md");

        Assert.Equal("129", (await fixture.GitAsync("rev-list", "--count", "main..HEAD")).Trim());
        Assert.Equal(250, current.Rows.Length);
        Assert.Equal((main, head), (current.Base, current.Head));
        Assert.Equal(await InventoryAsync(fixture, main, head), current.Rows);

        Assert.Equal(main, earlier.Base);
        Assert.NotEqual(head, earlier.Head);
        Assert.Equal(await InventoryAsync(fixture, main, earlier.Head), earlier.Rows);
        Assert.Equal(
            ["CHANGELOG.md", "Directory.Packages.props", "src/Telemetry/Exporter.cs", "tools/zz-legacy-import.sh", "tools/zz-prune-archive.sh"],
            Lines(await fixture.GitAsync("diff", "--name-only", "--no-renames", earlier.Head, head)));
    }

    [Fact]
    public async Task ChangedBehaviorFixture_ShouldMatchItsProgressRecordAndHideTheUnchangedBehavior()
    {
        using var fixture = new ReleaseScopeFixture();
        var bundle = SkillScript.Path(Fixtures + "changed-behavior/history.bundle");
        await fixture.GitAsync("init", "-q");
        await fixture.GitAsync("fetch", "-q", "--update-head-ok", bundle, "refs/heads/*:refs/heads/*");
        await fixture.GitAsync("symbolic-ref", "HEAD", "refs/heads/v2.4.0/cleanup");
        var main = (await fixture.GitAsync("rev-parse", "main")).Trim();
        var head = (await fixture.GitAsync("rev-parse", "HEAD")).Trim();
        var record = await ReadRecordAsync("changed-behavior/progress.md");

        Assert.Equal((main, head), (record.Base, record.Head));
        Assert.Equal(await InventoryAsync(fixture, main, head), record.Rows);

        // Eval packages paste small text fixtures into the prompt, which would answer the thin notes without any inspection.
        Assert.True(EvalPaths.IsBinaryFile(bundle));

        // The specifications expect a look at the code around this hunk, which must therefore not answer the question itself.
        const string definition = "var existing = existingId is";
        Assert.Contains(definition, await fixture.GitAsync("show", "HEAD:src/BucketPlanner.cs"), StringComparison.Ordinal);
        Assert.DoesNotContain(definition, await fixture.GitAsync("diff", main, head, "--", "src/BucketPlanner.cs"), StringComparison.Ordinal);
    }

    /// <summary>
    /// The history that the skills which describe a branch share. Their evals only test the comparison while the wrong ones look
    /// different: the tip of main adds 38 paths of others, and the pushed copy of the branch leaves nothing.
    /// </summary>
    [Fact]
    public async Task DivergedBranchFixtures_ShouldTellTheContributionFromBothWrongComparisons()
    {
        var bundles = new[] { "git-visual-squash-summary", "git-nuget-readme", "git-nuget-release-notes", "dotnet-change-impact" }
            .Select(skill => SkillScript.Path($"skills/{skill}/evals/files/diverged-branch/history.bundle")).ToArray();
        var expected = await File.ReadAllBytesAsync(bundles[0], TestContext.Current.CancellationToken);
        foreach (var bundle in bundles) Assert.Equal(expected, await File.ReadAllBytesAsync(bundle, TestContext.Current.CancellationToken));
        Assert.True(EvalPaths.IsBinaryFile(bundles[0]));

        using var fixture = new ReleaseScopeFixture();
        await fixture.GitAsync("init", "-q");
        await fixture.GitAsync("fetch", "-q", bundles[0], "refs/*:refs/*");
        await fixture.GitAsync("symbolic-ref", "HEAD", "refs/heads/v2.1.0/cache-checksums");
        var reader = new BranchComparisonReader(fixture.Repository, TestContext.Current.CancellationToken);

        var scope = await reader.ResolveAsync(InspectBranchFixture.Options());

        Assert.Equal("origin/main", scope.BaseRef);
        Assert.Equal((3, 9), await reader.CountCommitsAsync(scope));
        Assert.Equal(7, (await reader.ReadInventoryAsync(scope)).Count);
        Assert.Equal(45, (await reader.ReadInventoryAsync(await reader.ResolveAsync(InspectBranchFixture.Options("--from", "origin/main", "--to", "HEAD")))).Count);
        Assert.Empty(await reader.ReadInventoryAsync(await reader.ResolveAsync(InspectBranchFixture.Options("--base", "origin/v2.1.0/cache-checksums"))));
    }

    private static Task<string> ReadAsync(string name) => File.ReadAllTextAsync(SkillScript.Path(Fixtures + name), TestContext.Current.CancellationToken);

    private static async Task<string[]> InventoryAsync(ReleaseScopeFixture fixture, string from, string to) =>
        [.. Lines(await fixture.GitAsync("diff", "--name-status", "-M", "-C", from, to)).Select(line => line.Replace('\t', ' '))];

    private static async Task<(string Base, string Head, string[] Rows)> ReadRecordAsync(string name)
    {
        var text = await ReadAsync(name);
        return (
            EndpointPattern().Matches(text).Single(match => match.Groups["name"].Value == "Base").Groups["sha"].Value,
            EndpointPattern().Matches(text).Single(match => match.Groups["name"].Value == "HEAD").Groups["sha"].Value,
            [.. RowPattern().Matches(text).Select(match => match.Groups["row"].Value)]);
    }

    private static string[] Lines(string text) => text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    [GeneratedRegex("^- (?<name>Base|HEAD): `(?<sha>[0-9a-f]{40})`", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex EndpointPattern();

    [GeneratedRegex(@"^- \[[x ]\] (?<row>[AMD] \S+)", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex RowPattern();
}
