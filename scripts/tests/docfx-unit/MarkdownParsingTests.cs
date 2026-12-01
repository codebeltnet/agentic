using System.Collections;
using System.Reflection;

internal static class MarkdownParsingTests
{
    public static void Run(DocfxTestHost h)
    {
        var t = h.Type("DocfxMarkdownParser");

        // 1. ExtractFences (file & text)
        var tempDir = Path.Combine(Path.GetTempPath(), "docfx-unit-md-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var mdPath = Path.Combine(tempDir, "sample.md");
            var mdContent = "Intro\r\n```bash\necho hi\n```\r```csharp\nConsole.WriteLine(1);\n```\n```cs\nvar x = 2;\n";
            File.WriteAllText(mdPath, mdContent);
            var fencesFromFile = (IList)h.InvokeStatic(t, "ExtractFences", [typeof(string)], [mdPath])!;
            h.Equal(2, fencesFromFile.Count, "fences from file");
            h.Equal(1, h.Get<int>(fencesFromFile[0]!, "FenceIndex"), "fence 1 index");
            h.Equal(5, h.Get<int>(fencesFromFile[0]!, "StartLine"), "fence 1 start line");
            h.Contains("Console.WriteLine(1);", h.Get<string>(fencesFromFile[0]!, "Code"), "fence 1 code");
            h.Equal(2, h.Get<int>(fencesFromFile[1]!, "FenceIndex"), "unclosed cs fence extracted");

            var missingFences = (IList)h.InvokeStatic(t, "ExtractFences", [typeof(string)], [Path.Combine(tempDir, "missing.md")])!;
            h.Equal(0, missingFences.Count, "missing file returns empty fences");

            var fencesFromText = (IList)h.InvokeStatic(t, "ExtractFences", [typeof(string), typeof(string)], ["mem.md", mdContent])!;
            h.Equal(2, fencesFromText.Count, "fences from text");

            // 2. ExtractOverwriteSections (file & text) + IsMappedToExample + GetLineNumberForIndex
            var owContent = "---\nuid: \n---\nIgnored\n---\nuid: Demo.A\nexample: *content\n---\nBody A\n---\nuid: Demo.B\nexample: [*content]\n---\nBody B\n---\nuid: Demo.C\nexample:\n  - *content\n---\nBody C\n---\nuid: Demo.D\nexample:\n  - other\nsummary: *content\n---";
            var owPath = Path.Combine(tempDir, "ow.md");
            File.WriteAllText(owPath, owContent);
            var owFromFile = (IList)h.InvokeStatic(t, "ExtractOverwriteSections", [typeof(string)], [owPath])!;
            h.Equal(4, owFromFile.Count, "4 valid overwrite sections");
            h.Equal(owPath, h.Get<string>(owFromFile[0]!, "File"), "OverwriteSection.File");
            h.Equal("Demo.A", h.Get<string>(owFromFile[0]!, "Uid"), "OverwriteSection.Uid");
            h.True(h.Get<int>(owFromFile[0]!, "BodyStartLine") > 0, "OverwriteSection.BodyStartLine");
            h.True(h.Get<bool>(owFromFile[0]!, "MappedToExample"), "Form A inline");
            h.True(h.Get<bool>(owFromFile[1]!, "MappedToExample"), "Form A flow sequence");
            h.True(h.Get<bool>(owFromFile[2]!, "MappedToExample"), "Form B block sequence");
            h.False(h.Get<bool>(owFromFile[3]!, "MappedToExample"), "summary-only not mapped to example");
            h.Equal(string.Empty, h.Get<string>(owFromFile[3]!, "Body"), "trailing empty body");

            var missingOw = (IList)h.InvokeStatic(t, "ExtractOverwriteSections", [typeof(string)], [Path.Combine(tempDir, "missing.md")])!;
            h.Equal(0, missingOw.Count, "missing file returns empty overwrite sections");

            var emptyOw = (IList)h.InvokeStatic(t, "ExtractOverwriteSections", [typeof(string), typeof(string)], ["empty.md", ""])!;
            h.Equal(0, emptyOw.Count, "empty text returns empty overwrite sections");

            // Trailing section with trailing newline only (bodyStart == bodyEnd)
            var trailingNlOw = (IList)h.InvokeStatic(t, "ExtractOverwriteSections", [typeof(string), typeof(string)], ["nl.md", "---\nuid: Demo.E\n---\n"])!;
            h.Equal(1, trailingNlOw.Count, "trailing newline overwrite section");
            h.Equal(string.Empty, h.Get<string>(trailingNlOw[0]!, "Body"), "trailing newline empty body");

            // GetLineNumberForIndex edge cases
            h.Equal(1, (int)h.InvokeStatic(t, "GetLineNumberForIndex", "a\nb", 0)!, "index 0 -> line 1");
            h.Equal(1, (int)h.InvokeStatic(t, "GetLineNumberForIndex", "a\nb", -5)!, "negative index -> line 1");
            h.Equal(2, (int)h.InvokeStatic(t, "GetLineNumberForIndex", "a\nb", 2)!, "after newline -> line 2");
            h.Equal(2, (int)h.InvokeStatic(t, "GetLineNumberForIndex", "a\nb", 100)!, "index past length -> clamped");

            // 3. TryFindRedundantExampleHeading + IsExampleHeading + ScanMarkdownLines
            var tryFindHeading = t.GetMethod("TryFindRedundantExampleHeading", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)!;
            (bool Found, int Offset, string Heading) FindHeading(string body)
            {
                var a = new object?[] { body, 0, string.Empty };
                var ok = (bool)tryFindHeading.Invoke(null, a)!;
                return (ok, (int)a[1]!, (string)a[2]!);
            }

            h.False(FindHeading("   ").Found, "whitespace body has no heading");
            var complexNoHeading = string.Join('\n',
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
            h.False(FindHeading(complexNoHeading).Found, "ignored headings inside code/comments/lists");

            // Also cover tab-indented nested list and fence closing by shorter marker (not closing) then closing
            var complexWithHeading = "  - item\n\t- nested\n\n    ````\n    ```\n    ````\n## Examples: ##\n";
            var foundHeading = FindHeading(complexWithHeading);
            h.True(foundHeading.Found, "real heading detected");
            h.Equal("## Examples: ##", foundHeading.Heading, "heading text");
            h.Equal(6, foundHeading.Offset, "heading line offset");

            // 4. SplitFrontMatter + ReadYamlScalar
            var splitNoFm = ((string FrontMatter, string Body))h.InvokeStatic(t, "SplitFrontMatter", "plain text")!;
            h.Equal(string.Empty, splitNoFm.FrontMatter, "no front matter");
            h.Equal("plain text", splitNoFm.Body, "plain body");

            var splitUnclosed = ((string FrontMatter, string Body))h.InvokeStatic(t, "SplitFrontMatter", "---\nuid: Demo.A\nbody")!;
            h.Equal(string.Empty, splitUnclosed.FrontMatter, "unclosed front matter");

            var splitClosed = ((string FrontMatter, string Body))h.InvokeStatic(t, "SplitFrontMatter", "---\r\nuid: Demo.A\r\n---\r\nHello")!;
            h.Equal("uid: Demo.A", splitClosed.FrontMatter, "closed front matter");
            h.Equal("Hello", splitClosed.Body, "closed body");

            var splitAtEof = ((string FrontMatter, string Body))h.InvokeStatic(t, "SplitFrontMatter", "---\nuid: Demo.A\n---")!;
            h.Equal("uid: Demo.A", splitAtEof.FrontMatter, "eof front matter");
            h.Equal(string.Empty, splitAtEof.Body, "eof empty body");

            h.Equal("Demo.A", (string?)h.InvokeStatic(t, "ReadYamlScalar", "uid: Demo.A\nempty:", "uid"), "ReadYamlScalar present");
            h.Equal((string?)null, (string?)h.InvokeStatic(t, "ReadYamlScalar", "uid: Demo.A\nempty:", "empty"), "ReadYamlScalar empty");
            h.Equal((string?)null, (string?)h.InvokeStatic(t, "ReadYamlScalar", "uid: Demo.A", "missing"), "ReadYamlScalar missing");

            // 5. ExtractCSharpCodeBlocks + ExtractExampleSection + StripCSharpFences
            h.Equal(0, ((IList)h.InvokeStatic(t, "ExtractCSharpCodeBlocks", "")!).Count, "empty code blocks");
            var blocks = (List<string>)h.InvokeStatic(t, "ExtractCSharpCodeBlocks", "```csharp\nvar a = 1;\n```\r\n```cs\nvar b = 2;\n```")!;
            h.Equal(2, blocks.Count, "2 C# blocks");

            h.Equal(string.Empty, (string)h.InvokeStatic(t, "ExtractExampleSection", "## Remarks\nNone")!, "no example section");
            h.Contains("var a = 1;", (string)h.InvokeStatic(t, "ExtractExampleSection", "## Example\nvar a = 1;")!, "example to EOF");
            var bounded = (string)h.InvokeStatic(t, "ExtractExampleSection", "### Examples\nbody\n## See Also\nother")!;
            h.Contains("body", bounded, "bounded example body");
            h.False(bounded.Contains("See Also"), "bounded stops at next heading");

            var stripped = (string)h.InvokeStatic(t, "StripCSharpFences",
                "Keep prose\n```csharp\nvar x = 1;\n```\n```\nkeep plain\n```\n~~~cs\nx\nvar y = 2;\nnotclose\n~~~\n```bash\necho 1\n```")!;
            h.Contains("Keep prose", stripped, "keeps prose");
            h.Contains("keep plain", stripped, "keeps bare fence");
            h.Contains("echo 1", stripped, "keeps bash fence");
            h.False(stripped.Contains("var x = 1;"), "strips csharp fence");
            h.False(stripped.Contains("var y = 2;"), "strips tilde cs fence");

            // 6. ValidateSampleStructure + IsProgramCsExample
            h.Equal((string?)null, (string?)h.InvokeStatic(t, "ValidateSampleStructure", "\n// intro\n#pragma warning disable\n// Program.cs\nConsole.WriteLine(1);"), "Program.cs valid");
            h.Equal((string?)null, (string?)h.InvokeStatic(t, "ValidateSampleStructure", "namespace Demo;\npublic class Sample { }"), "namespace + class valid");
            h.Contains("top-level statements", (string)h.InvokeStatic(t, "ValidateSampleStructure", "Console.WriteLine(1);")!, "missing both");
            h.Contains("missing a namespace", (string)h.InvokeStatic(t, "ValidateSampleStructure", "public class Sample { }")!, "missing namespace");
            h.Contains("no class, struct, or record", (string)h.InvokeStatic(t, "ValidateSampleStructure", "namespace Demo;")!, "missing type");

            // 7. FindSkip + IsInsufficientSkipReason + NormalizeSkipReason
            var noSkip = h.InvokeStatic(t, "FindSkip", "var x = 1;")!;
            h.False(h.Get<bool>(noSkip, "Found"), "no skip marker");

            var skipDash = h.InvokeStatic(t, "FindSkip", "// dotnet-docfx-digest:skip-compile - requires external GPU")!;
            h.True(h.Get<bool>(skipDash, "Found"), "skip marker found");
            h.Equal("requires external GPU", h.Get<string>(skipDash, "Reason"), "skip dash stripped");
            h.Equal(1, h.Get<int>(skipDash, "LineOffset"), "skip line offset");

            var skipNoDash = h.InvokeStatic(t, "FindSkip", "\n// dotnet-docfx-digest:skip-compile requires kernel driver")!;
            h.Equal("requires kernel driver", h.Get<string>(skipNoDash, "Reason"), "skip without dash");
            h.Equal(2, h.Get<int>(skipNoDash, "LineOffset"), "skip line offset 2");

            string[] insufficientReasons =
            [
                "Full example demonstrates middleware",
                "Requires external NuGet package",
                "Package dependency needed",
                "Needs transitive assembly",
                "Sample worker does not include this",
                "Missing assembly reference",
                "Needs referenced assembly",
                "Worker does not include that assembly",
                "Public signature includes third-party type",
                "Uses base class from a transitive assembly"
            ];
            foreach (var reason in insufficientReasons)
            {
                h.True((bool)h.InvokeStatic(t, "IsInsufficientSkipReason", reason)!, "insufficient: " + reason);
            }
            h.False((bool)h.InvokeStatic(t, "IsInsufficientSkipReason", "Requires live hardware HSM device")!, "legitimate skip reason");
            h.Equal("a b c", (string)h.InvokeStatic(t, "NormalizeSkipReason", "  a\t\n  b   c ")!, "NormalizeSkipReason");
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }
}
