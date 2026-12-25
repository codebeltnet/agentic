using Agentic.Tooling.Tests.Skills;
using Agentic.Tooling.Validation;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests;

/// <summary>A report that people pass on must be complete on its own. The check covers that, and never how the text is written.</summary>
public sealed class MarkdownReportCheckTest(ITestOutputHelper output) : Test(output)
{
    [Theory]
    [InlineData("# A\n[to a](#a)")]
    [InlineData("## 🐛 What went wrong?\n[there](#-what-went-wrong)")]
    [InlineData("## Same\n## Same\n[second](#same-1)")]
    [InlineData("<a id=\"case-1\"></a>\n\n## Anything\n[case](#case-1)")]
    [InlineData("[source](https://example.org/a/b.cs#L1-L2) and [`x[0]`](https://example.org/x)")]
    [InlineData("```markdown\n[example](cases/01.md)\n```")]
    [InlineData("Write `[text](file.md)` for a link.")]
    [InlineData("````markdown\n```csharp\n```\n````")]
    [InlineData("```powershell\nJoin-Path ([IO.Path]::GetTempPath()) 'x'\n```")]
    [InlineData("See https://example.org/home/user and src/tmp/file.")]
    public void Inspect_ShouldAcceptSelfContainedDocument(string markdown)
    {
        Assert.Empty(MarkdownReportCheck.Inspect(markdown));
    }

    [Theory]
    [InlineData("# A\n[to b](#b)", 2, "#b")]
    [InlineData("```text\n# A\n```\n[to a](#a)", 4, "#a")]
    [InlineData("[case](cases/01.md)", 1, "cases/01.md")]
    [InlineData("![diagram](./diagram.png)", 1, "./diagram.png")]
    [InlineData("text\n```csharp\nvar a = 1;", 2, "never closed")]
    [InlineData("```csharp\nvar a = 1;\n```csharp", 1, "never closed")]
    [InlineData("`C:\\Users\\someone\\AppData\\Local\\Temp\\o`", 1, "C:\\Users\\someone")]
    [InlineData("```shell\ndotnet run --project /tmp/retro/o\n```", 2, "/tmp/retro")]
    public void Inspect_ShouldReportWhatBreaksWhenDocumentIsCopied(string markdown, int line, string evidence)
    {
        var finding = Assert.Single(MarkdownReportCheck.Inspect(markdown));

        Assert.StartsWith($"line {line}:", finding, StringComparison.Ordinal);
        Assert.Contains(evidence, finding, StringComparison.Ordinal);
    }

    [Fact]
    public void Inspect_ShouldAcceptExampleThatShipsWithTheSkill_AndRejectTheDependentFixture()
    {
        var skill = Path.Combine(SkillScript.RepositoryRoot, "skills", "dotnet-test-retrospective");

        Assert.Empty(MarkdownReportCheck.Inspect(File.ReadAllText(Path.Combine(skill, "assets", "example-report.md"))));
        Assert.Equal(2, MarkdownReportCheck.Inspect(File.ReadAllText(Path.Combine(skill, "evals", "files", "batcher-retrospective.md"))).Count);
    }

    [Fact]
    public async Task RunAsync_ShouldReportMissingFileAsFailure()
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();

        var exitCode = await MarkdownReportCheck.RunAsync(Path.Combine(AppContext.BaseDirectory, "missing-report.md"), stdout, stderr, TestContext.Current.CancellationToken);

        Assert.Equal(1, exitCode);
        Assert.Empty(stdout.ToString());
        Assert.StartsWith("[FAILED] check-report", stderr.ToString(), StringComparison.Ordinal);
    }
}
