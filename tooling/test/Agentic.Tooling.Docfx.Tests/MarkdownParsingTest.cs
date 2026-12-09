using Xunit;
using Codebelt.Extensions.Xunit;
namespace Agentic.Tooling.Docfx.Tests;

/// <summary>Markdown fences, overwrite sections, front matter, example headings, sample structure and skip markers.</summary>
public sealed class MarkdownParsingTest(ITestOutputHelper output) : Test(output)
{
    private const string FenceMarkdown = "Intro\r\n```bash\necho hi\n```\r```csharp\nConsole.WriteLine(1);\n```\n```cs\nvar x = 2;\n";

    private readonly TempDirectory _temp = new();

    protected override void OnDisposeManagedResources() => _temp.Dispose();

    [Fact]
    public void ExtractFences_ShouldReturnCSharpFencesIncludingAnUnclosedOne()
    {
        var path = _temp.Combine("sample.md");
        File.WriteAllText(path, FenceMarkdown);

        var fences = DocfxMarkdownParser.ExtractFences(path);

        Assert.Equal(2, fences.Count);
        Assert.Equal(1, fences[0].FenceIndex);
        Assert.Equal(5, fences[0].StartLine);
        Assert.Contains("Console.WriteLine(1);", fences[0].Code, StringComparison.Ordinal);
        Assert.Equal(2, fences[1].FenceIndex);
        Assert.Equal(2, DocfxMarkdownParser.ExtractFences("mem.md", FenceMarkdown).Count);
        Assert.Empty(DocfxMarkdownParser.ExtractFences(_temp.Combine("missing.md")));
    }

    [Fact]
    public void ExtractOverwriteSections_ShouldRecognizeEveryExampleMappingForm()
    {
        const string content = "---\nuid: \n---\nIgnored\n---\nuid: Demo.A\nexample: *content\n---\nBody A\n---\nuid: Demo.B\nexample: [*content]\n---\nBody B\n---\nuid: Demo.C\nexample:\n  - *content\n---\nBody C\n---\nuid: Demo.D\nexample:\n  - other\nsummary: *content\n---";
        var path = _temp.Combine("ow.md");
        File.WriteAllText(path, content);

        var sections = DocfxMarkdownParser.ExtractOverwriteSections(path);

        Assert.Equal(4, sections.Count);
        Assert.Equal(path, sections[0].File);
        Assert.Equal("Demo.A", sections[0].Uid);
        Assert.True(sections[0].BodyStartLine > 0);
        Assert.True(sections[0].MappedToExample, "Form A inline");
        Assert.True(sections[1].MappedToExample, "Form A flow sequence");
        Assert.True(sections[2].MappedToExample, "Form B block sequence");
        Assert.False(sections[3].MappedToExample, "summary-only is not mapped to the example");
        Assert.Equal(string.Empty, sections[3].Body);
    }

    [Fact]
    public void ExtractOverwriteSections_ShouldReturnNothingForMissingOrEmptyInput()
    {
        Assert.Empty(DocfxMarkdownParser.ExtractOverwriteSections(_temp.Combine("missing.md")));
        Assert.Empty(DocfxMarkdownParser.ExtractOverwriteSections("empty.md", ""));

        var trailing = DocfxMarkdownParser.ExtractOverwriteSections("nl.md", "---\nuid: Demo.E\n---\n");
        Assert.Equal(string.Empty, Assert.Single(trailing).Body);
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(-5, 1)]
    [InlineData(2, 2)]
    [InlineData(100, 2)]
    public void GetLineNumberForIndex_ShouldClampToTheText(int index, int line)
    {
        Assert.Equal(line, DocfxMarkdownParser.GetLineNumberForIndex("a\nb", index));
    }

    [Fact]
    public void TryFindRedundantExampleHeading_ShouldIgnoreHeadingsInCodeCommentsAndLists()
    {
        var body = string.Join('\n',
            "Lead text with `## Example` inline code and <!-- ## Example --> comment.",
            "<!-- multi-line",
            "## Example",
            "end --> after comment",
            "\t## Example",
            "    ## Examples",
            "```csharp",
            "```not-closing",
            "~~~",
            "## Example",
            "```",
            "- list item",
            "  ~~~",
            "  ## Example",
            "dedent closes list fence",
            "Normal line");

        Assert.False(DocfxMarkdownParser.TryFindRedundantExampleHeading("   ", out _, out _));
        Assert.False(DocfxMarkdownParser.TryFindRedundantExampleHeading(body, out _, out _));
    }

    [Fact]
    public void TryFindRedundantExampleHeading_ShouldFindARealHeadingAfterNestedListFences()
    {
        var found = DocfxMarkdownParser.TryFindRedundantExampleHeading("  - item\n\t- nested\n\n    ````\n    ```\n    ````\n## Examples: ##\n", out var offset, out var heading);

        Assert.True(found);
        Assert.Equal("## Examples: ##", heading);
        Assert.Equal(6, offset);
    }

    [Theory]
    [InlineData("plain text", "", "plain text")]
    [InlineData("---\nuid: Demo.A\nbody", "", null)]
    [InlineData("---\r\nuid: Demo.A\r\n---\r\nHello", "uid: Demo.A", "Hello")]
    [InlineData("---\nuid: Demo.A\n---", "uid: Demo.A", "")]
    public void SplitFrontMatter_ShouldSeparateOnlyAClosedFrontMatterBlock(string text, string frontMatter, string? body)
    {
        var split = DocfxMarkdownParser.SplitFrontMatter(text);

        Assert.Equal(frontMatter, split.FrontMatter);
        if (body is not null)
        {
            Assert.Equal(body, split.Body);
        }
    }

    [Theory]
    [InlineData("uid", "Demo.A")]
    [InlineData("empty", null)]
    [InlineData("missing", null)]
    public void ReadYamlScalar_ShouldReturnOnlyANonEmptyValue(string key, string? value)
    {
        Assert.Equal(value, DocfxMarkdownParser.ReadYamlScalar("uid: Demo.A\nempty:", key));
    }

    [Fact]
    public void ExtractCSharpCodeBlocksAndExampleSection_ShouldFindCodeAndBoundTheSection()
    {
        Assert.Empty(DocfxMarkdownParser.ExtractCSharpCodeBlocks(""));
        Assert.Equal(2, DocfxMarkdownParser.ExtractCSharpCodeBlocks("```csharp\nvar a = 1;\n```\r\n```cs\nvar b = 2;\n```").Count);

        Assert.Equal(string.Empty, DocfxMarkdownParser.ExtractExampleSection("## Remarks\nNone"));
        Assert.Contains("var a = 1;", DocfxMarkdownParser.ExtractExampleSection("## Example\nvar a = 1;"), StringComparison.Ordinal);
        var bounded = DocfxMarkdownParser.ExtractExampleSection("### Examples\nbody\n## See Also\nother");
        Assert.Contains("body", bounded, StringComparison.Ordinal);
        Assert.DoesNotContain("See Also", bounded, StringComparison.Ordinal);
    }

    [Fact]
    public void StripCSharpFences_ShouldRemoveOnlyCSharpFences()
    {
        var stripped = DocfxMarkdownParser.StripCSharpFences(
            "Keep prose\n```csharp\nvar x = 1;\n```\n```\nkeep plain\n```\n~~~cs\nx\nvar y = 2;\nnotclose\n~~~\n```bash\necho 1\n```");

        Assert.Contains("Keep prose", stripped, StringComparison.Ordinal);
        Assert.Contains("keep plain", stripped, StringComparison.Ordinal);
        Assert.Contains("echo 1", stripped, StringComparison.Ordinal);
        Assert.DoesNotContain("var x = 1;", stripped, StringComparison.Ordinal);
        Assert.DoesNotContain("var y = 2;", stripped, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("\n// intro\n#pragma warning disable\n// Program.cs\nConsole.WriteLine(1);", null)]
    [InlineData("namespace Demo;\npublic class Sample { }", null)]
    [InlineData("Console.WriteLine(1);", "top-level statements")]
    [InlineData("public class Sample { }", "missing a namespace")]
    [InlineData("namespace Demo;", "no class, struct, or record")]
    public void ValidateSampleStructure_ShouldAcceptProgramCsOrANamespacedType(string code, string? problem)
    {
        var result = DocfxMarkdownParser.ValidateSampleStructure(code);

        if (problem is null)
        {
            Assert.Null(result);
        }
        else
        {
            Assert.Contains(problem, result, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void FindSkip_ShouldReadTheMarkerReasonAndLine()
    {
        Assert.False(DocfxMarkdownParser.FindSkip("var x = 1;").Found);

        var dash = DocfxMarkdownParser.FindSkip("// dotnet-docfx-digest:skip-compile - requires external GPU");
        Assert.True(dash.Found);
        Assert.Equal("requires external GPU", dash.Reason);
        Assert.Equal(1, dash.LineOffset);

        var plain = DocfxMarkdownParser.FindSkip("\n// dotnet-docfx-digest:skip-compile requires kernel driver");
        Assert.Equal("requires kernel driver", plain.Reason);
        Assert.Equal(2, plain.LineOffset);
    }

    [Theory]
    [InlineData("Full example demonstrates middleware")]
    [InlineData("Requires external NuGet package")]
    [InlineData("Package dependency needed")]
    [InlineData("Needs transitive assembly")]
    [InlineData("Sample worker does not include this")]
    [InlineData("Missing assembly reference")]
    [InlineData("Needs referenced assembly")]
    [InlineData("Worker does not include that assembly")]
    [InlineData("Public signature includes third-party type")]
    [InlineData("Uses base class from a transitive assembly")]
    public void IsInsufficientSkipReason_ShouldRejectDependencyExcuses(string reason)
    {
        Assert.True(DocfxMarkdownParser.IsInsufficientSkipReason(reason));
    }

    [Fact]
    public void SkipReasons_ShouldAcceptARealConstraintAndNormalizeWhitespace()
    {
        Assert.False(DocfxMarkdownParser.IsInsufficientSkipReason("Requires live hardware HSM device"));
        Assert.Equal("a b c", DocfxMarkdownParser.NormalizeSkipReason("  a\t\n  b   c "));
    }
}
