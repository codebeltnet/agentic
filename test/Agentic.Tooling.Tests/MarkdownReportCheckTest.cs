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
    [InlineData("[full][Repo], [repo][] and [repo]\n\n[repo]: https://example.org/a \"title\"")]
    [InlineData("# A\n[to a][a]\n\n[a]: #a")]
    [InlineData("A claim.[^1]\n\n[^1]: Measured with `x[0](y)`.")]
    [InlineData("Setext heading\n===\n[up](#setext-heading)")]
    [InlineData("## The `Read` *method*, [explained](https://example.org)\n[there](#the-read-method-explained)")]
    [InlineData("<a class=\"anchor\" id='case-1'></a>\n\n[case](#case-1) <a href=#case-1>again</a>")]
    [InlineData("<div id=case-2>\n\n[case](#case-2)\n\n</div>")]
    [InlineData("<a name=\"r&amp;d\"></a>[case](#r%26d)")]
    [InlineData("<img alt=\"a > b\" src=\"https://example.org/a.png\" srcset=\"https://example.org/a.png 1x, https://example.org/b.png 2x\">")]
    [InlineData("<img src=\"data:image/png;base64,iVBORw0KGgo=\">")]
    [InlineData("<!-- <img src=\"diagram.png\"> [x](cases/01.md) -->")]
    [InlineData("Write `<img src=\"diagram.png\">` or ``[a][b] ` <a href=\"x.md\">``.")]
    [InlineData("Indented:\n\n    [example](cases/01.md)\n    <img src=\"diagram.png\">\n    [label]: cases/01.md")]
    [InlineData("```html\n<img src=\"diagram.png\">\n```")]
    [InlineData("- item\n\n  ```csharp\n  var a = b[0](c);\n  ```")]
    [InlineData("```shell\nwork=$(mktemp -d /tmp/retro.XXXXXX)\ngit clone \"$repository\" \"$work/tmp/o\" ${HOME}/tmp/o ~/tmp/o\n```")]
    [InlineData("```powershell\n$work = \"$env:TEMP\\retro\"; $other = \"/tmp/$name\", 'C:\\Users\\<name>\\x', '/home/{user}/x'\n```")]
    [InlineData("Snapshots go below /tmp/ or /var/folders/.../T/, and `**/tmp/**` is ignored.")]
    [InlineData("`git clone git@example.org:/home/git/acme.git`")]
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
    [InlineData("```shell\ncd /var/folders/zz/zyx/T/retro\n```", 2, "/var/folders/zz")]
    [InlineData("```shell\ncd /private/var/folders/zz/zyx/T/retro\n```", 2, "/private/var/folders/zz")]
    [InlineData("```shell\ncd /private/tmp/retro\n```", 2, "/private/tmp/retro")]
    [InlineData("```shell\ngit clone file:///home/someone/acme\n```", 2, "/home/someone")]
    [InlineData("```shell\ncd /c/Users/someone/acme\n```", 2, "/c/Users/someone")]
    [InlineData("```powershell\nSet-Location c:\\temp\\retro\n```", 2, "c:\\temp\\retro")]
    [InlineData("```json\n{ \"path\": \"C:\\\\Users\\\\someone\" }\n```", 2, "C:\\\\Users\\\\someone")]
    [InlineData("[Reproduce][repro]\n\n[repro]: cases/01.md", 3, "cases/01.md")]
    [InlineData("[repro][]\n\n[repro]: #gone", 3, "#gone")]
    [InlineData("[repro]\n\n[repro]: <cases/first case.md> 'title'", 3, "cases/first case.md")]
    [InlineData("![diagram][d]\n\n[d]: diagram.png", 3, "diagram.png")]
    [InlineData("[broken\nover lines](cases/01.md)", 1, "cases/01.md")]
    [InlineData("| a | b |\n| --- | --- |\n| 1 | [c](cases/01.md) |", 3, "cases/01.md")]
    [InlineData("- item\n  - [case](cases/01.md)", 2, "cases/01.md")]
    [InlineData("A claim.[^1]\n\n[^1]: See [case](cases/01.md).", 3, "cases/01.md")]
    [InlineData("text <img src=\"diagram.png\"> text", 1, "diagram.png")]
    [InlineData("<p align=\"center\">\n  <img\n    src='diagram.png'>\n</p>", 2, "diagram.png")]
    [InlineData("<IMG SRC=diagram.png>", 1, "diagram.png")]
    [InlineData("<picture>\n<source srcset=\"https://example.org/a.png 1x, dark.png 2x\">\n</picture>", 2, "dark.png")]
    [InlineData("<a href=\"cases/01.md\">case</a>", 1, "cases/01.md")]
    [InlineData("<a href=\"#gone\">case</a>", 1, "#gone")]
    [InlineData("[Case 1](#case-1) and `<a id=\"case-1\"></a>`", 1, "#case-1")]
    [InlineData("[Case 1](#case-1)\n\n    <a id=\"case-1\"></a>", 1, "#case-1")]
    [InlineData("[Case 1](#case-1)\n\n<!-- <a id=\"case-1\"></a> -->", 1, "#case-1")]
    [InlineData("[Case 1](#case-1)\n\n<a data-id=\"case-1\"></a>", 1, "#case-1")]
    [InlineData("[Case 1](#case-1)\n\n    # Case 1", 1, "#case-1")]
    [InlineData("- item\n\n  ```csharp\n  var a = 1;", 3, "never closed")]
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
    public async Task RunAsync_ShouldLeaveCancellationToTheEntryPoint()
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => MarkdownReportCheck.RunAsync(typeof(MarkdownReportCheck).Assembly.Location, stdout, stderr, cancellation.Token));

        Assert.DoesNotContain("[FAILED]", stderr.ToString(), StringComparison.Ordinal);
    }

    private sealed class FullDiskWriter : StringWriter
    {
        public override Task WriteLineAsync(string? value) => throw new IOException("no space left");
    }

    [Fact]
    public async Task RunAsync_ShouldReportFindingsThatCannotBeWrittenAsFailure()
    {
        using var temp = new TempDirectory();
        var report = Path.Combine(temp.Path, "report.md");
        await File.WriteAllTextAsync(report, "[missing](missing.md)", TestContext.Current.CancellationToken);
        using var stdout = new FullDiskWriter();
        using var stderr = new StringWriter();

        Assert.Equal(1, await MarkdownReportCheck.RunAsync(report, stdout, stderr, TestContext.Current.CancellationToken));

        Assert.Contains("[FAILED] check-report | no space left", stderr.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_ShouldReportMissingFileAsFailure()
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();

        var exitCode = await MarkdownReportCheck.RunAsync(Path.Combine(AppContext.BaseDirectory, "missing-report.md"), stdout, stderr, TestContext.Current.CancellationToken);

        Assert.Equal(1, exitCode);
        Assert.Empty(stdout.ToString());
        Assert.Matches(@"^\[START\] check-report \| .*missing-report\.md \| elapsed: [^\n]+\n\[FAILED\] check-report \| [^\n]+ \| elapsed: ", stderr.ToString().ReplaceLineEndings("\n"));
    }
}
