using System.Text.RegularExpressions;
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
