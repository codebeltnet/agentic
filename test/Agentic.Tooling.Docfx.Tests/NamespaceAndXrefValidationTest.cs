using System.Text;
using Codebelt.Extensions.Xunit;
using Xunit;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxNamespaceAndXrefValidator;

namespace Agentic.Tooling.Docfx.Tests;

/// <summary>Namespace pages (front matter, concept-led prose, availability, ownership, extension tables), prose repetition, include placement and member xrefs.</summary>
public sealed class NamespaceAndXrefValidationTest(ITestOutputHelper output) : Test(output)
{
    private readonly TempDirectory _temp = new();

    protected override void OnDisposeManagedResources() => _temp.Dispose();

    private string PagePath => _temp.Combine(".docfx", "api", "namespaces", "Demo.Core.md");

    private static NamespaceInfo Namespace(string name, bool twoTargets = false, params (string Method, string Display, string Receiver)[] extensions)
    {
        var ns = new NamespaceInfo(name);
        if (twoTargets)
        {
            ns.RequiredExampleTargets.Add(new ApiTargetInfo(name + ".Alpha", name, ApiTargetKind.Type, "Alpha"));
            ns.RequiredExampleTargets.Add(new ApiTargetInfo(name + ".Beta", name, ApiTargetKind.Type, "Beta"));
        }
        foreach (var (method, display, receiver) in extensions)
        {
            ns.ExtensionMethods.Add(new ExtensionMethodInfo(method, display, receiver, "DemoExtensions"));
        }
        return ns;
    }

    private Report Validate(string text, NamespaceInfo ns, List<(string Namespace, string Path, string Fingerprint)>? fingerprints = null, HashSet<string>? globalExtensionNames = null)
    {
        var report = new Report();
        ValidateNamespacePage(_temp.Path, PagePath, text, ns, report, fingerprints, globalExtensionNames);
        return report;
    }

    private static List<string> Codes(Report report) => report.Errors.Select(d => d.Code).ToList();

    private static List<string> Messages(Report report) => report.Errors.Select(d => d.Message).ToList();

    private const string ExtensionLead = "---\nuid: Demo.Ext\nsummary: *content\n---\nUse `ToUpper` when normalizing input across pipelines. Start with `ToUpper`.\n\nAvailability: Demo.Ext\n\n";

    private const string TableHeader = "### Extension Members\n\n|Type|Ext|Methods|\n|---|---|---|\n";

    [Fact]
    public void ValidateNamespacePage_ShouldReportAMissingPage()
    {
        Assert.Equal("NAMESPACE_PAGE_MISSING", Assert.Single(Codes(Validate("", Namespace("Demo.Core")))));
    }

    [Fact]
    public void ValidateNamespacePage_ShouldReportMissingUidSummaryFlyInAndAvailability()
    {
        var codes = Codes(Validate("---\nfoo: bar\n---\nShort\n\nStill TODO here with enough length.\n\nEllipsis... enough length here.\n\nDemo.Core contains types that\n", Namespace("Demo.Core")));

        Assert.Contains("NAMESPACE_UID_MISSING", codes);
        Assert.Contains("NAMESPACE_SUMMARY_MISSING", codes);
        Assert.Contains("NAMESPACE_FLYIN_MISSING", codes);
        Assert.Contains("AVAILABILITY_MISSING", codes);
    }

    [Fact]
    public void ValidateNamespacePage_ShouldRejectAMismatchedUidAndAnInventoryOnlyOpening()
    {
        var codes = Codes(Validate("---\nuid: Demo.Other\nsummary: *content\n---\nThe Demo.Core namespace contains types and abstractions for serialization models.\n\nAvailability: Demo.Core NuGet package.\n",
            Namespace("Demo.Core", twoTargets: true)));

        Assert.Contains("NAMESPACE_UID_MISMATCH", codes);
        Assert.Contains("NAMESPACE_PROSE_INVENTORY_ONLY", codes);
        Assert.Contains("NAMESPACE_USAGE_GUIDANCE_MISSING", codes);
        Assert.Contains("NAMESPACE_START_HERE_MISSING", codes); // several surfaces need a starting point
        Assert.DoesNotContain("AVAILABILITY_MISSING", codes);
    }

    [Theory]
    [InlineData("The Demo.Core namespace provides helpers that enable formatting pipelines.\n\nUse this surface when your service needs consistent formatting across workers.\n\n[!INCLUDE [availability](../../includes/availability.md)]\n", false)]
    [InlineData("The Demo.Core namespace contains types and classes for wire encoding.\n\nStart with `WireEncoder` before exploring the lower-level stream adapters.\n\nAvailability: Demo.Core\n", true)]
    public void ValidateNamespacePage_ShouldRejectGuidanceAppendedAfterAnInventoryOpening(string body, bool twoTargets)
    {
        var codes = Codes(Validate("---\nuid: Demo.Core\nsummary: *content\n---\n" + body, Namespace("Demo.Core", twoTargets)));

        Assert.Contains("NAMESPACE_APPEND_ONLY_REPAIR", codes);
        Assert.DoesNotContain("AVAILABILITY_MISSING", codes); // both an include and an Availability line count
    }

    [Fact]
    public void ValidateNamespacePage_ShouldAcceptAConceptLedPageAndFingerprintItsProse()
    {
        const string page = """
            ---
            uid: Demo.Core
            summary: *content
            ---
            # Heading ignored
            | Table | Row |
            <!-- comment -->
            ---
            ```csharp
            var ignored = "code inside fence";
            ```
            Complements: Demo.Other
            Related: Demo.More

            Use `Alpha` when your application needs deterministic retry policies across background workers without boilerplate. Start with `Alpha` then move to `Beta` for advanced backoff tuning.

            [!INCLUDE [availability](../../includes/availability.md)]
            """;
        var fingerprints = new List<(string Namespace, string Path, string Fingerprint)>();

        Assert.Empty(Codes(Validate(page, Namespace("Demo.Core", twoTargets: true), fingerprints)));
        Assert.Contains(fingerprints, f => f.Fingerprint.StartsWith("lexical:", StringComparison.Ordinal));
        Assert.Contains(fingerprints, f => f.Fingerprint == "rhetorical:start-code-then-navigation");
    }

    [Theory]
    [InlineData("Demo.Short", "Use `Alpha` when `Beta` fails.", 0)] // a skeleton under 40 characters is not fingerprinted
    [InlineData("Demo.Lex", "When scheduling work across isolated queues, reach for `Alpha` to control concurrency bounds and keep downstream workers responsive under load.", 1)] // lexical only
    public void ValidateNamespacePage_ShouldFingerprintOnlySubstantialProse(string name, string prose, int expected)
    {
        var fingerprints = new List<(string Namespace, string Path, string Fingerprint)>();

        Validate($"---\nuid: {name}\nsummary: *content\n---\n{prose}\n\nAvailability: {name}\n", Namespace(name), fingerprints);

        Assert.Equal(expected, fingerprints.Count);
    }

    [Theory]
    [InlineData(2, null)]
    [InlineData(8, "and 2 more")] // at most six UIDs are listed
    public void ValidateNamespacePage_ShouldRejectEmbeddedOverwriteSections(int sections, string? truncation)
    {
        var page = new StringBuilder("---\nuid: Demo.Core\nsummary: *content\n---\nUse `Alpha` when coordinating retries across services.\n\nAvailability: Demo.Core\n");
        for (var i = 1; i <= sections; i++)
        {
            page.Append($"---\nuid: Demo.Core.T{i}\nexample: *content\n---\nBody {i}\n");
        }

        var report = Validate(page.ToString(), Namespace("Demo.Core"));

        Assert.Contains("NAMESPACE_EMBEDDED_OVERWRITE_SECTION", Codes(report));
        if (truncation is null)
        {
            Assert.DoesNotContain(Messages(report), m => m.Contains(" more)"));
        }
        else
        {
            Assert.Contains(Messages(report), m => m.Contains(truncation));
        }
    }

    [Theory]
    [InlineData("", false, "EXTENSION_SECTION_MISSING")]
    [InlineData("## Extension Members\n\nNo table here.\n\n## Next Heading\n\nOther text.\n", true, "EXTENSION_TABLE_MISSING")]
    [InlineData(TableHeader, true, "EXTENSION_TABLE_MISSING")] // a header without rows
    [InlineData(TableHeader + "|string|->|`ToUpper`, `Convert<T>`|\n", true, "EXTENSION_TABLE_ENCODING")] // the arrow is not U+2B07
    public void ValidateNamespacePage_ShouldRequireAnExtensionMembersTable(string section, bool withGlobalNames, string code)
    {
        var ns = Namespace("Demo.Ext", false, ("ToUpper", "ToUpper", "string"), ("Convert", "Convert<T>", "string"));

        Assert.Contains(code, Codes(Validate(ExtensionLead + section, ns, null, withGlobalNames ? [] : null)));
    }

    [Fact]
    public void ValidateNamespacePage_ShouldFlagUnknownMethodsAndMissingGenericSignatures()
    {
        var ns = Namespace("Demo.Ext", false, ("ToUpper", "ToUpper", "string"), ("Convert", "Convert<T>", "string"), ("SumAll", "SumAll", "int[]"));
        var table = TableHeader + "|UnrelatedType|⬇️|`Whatever`|\n|string|⬇️|`GlobalHelper`, `InventedMethod`|\n|string|⬇️|`ToUpper`, `Convert`, `SumAll`|\n|int[]|⬇️|`SumAll`|\n";

        var codes = Codes(Validate(ExtensionLead + table, ns, null, ["GlobalHelper"]));

        Assert.Contains("EXTENSION_METHOD_UNKNOWN", codes); // InventedMethod; GlobalHelper is allowed globally
        Assert.Contains("EXTENSION_METHOD_SIGNATURE_MISSING", codes); // a bare Convert
        Assert.DoesNotContain("EXTENSION_METHOD_MISSING", codes);
    }

    [Fact]
    public void ValidateNamespacePage_ShouldAcceptAMethodListedUnderAnotherRow()
    {
        var ns = Namespace("Demo.Ext", false, ("ToUpper", "ToUpper", "string"), ("MissingOne", "MissingOne", "string"), ("ListedElsewhere", "ListedElsewhere", "string"));

        var messages = Messages(Validate(ExtensionLead + TableHeader + "|string|⬇️|`ToUpper`|\n|Other|⬇️|`ListedElsewhere`|\n", ns, null, []));

        Assert.Contains(messages, m => m.Contains("MissingOne"));
        Assert.DoesNotContain(messages, m => m.Contains("ListedElsewhere"));
    }

    [Fact]
    public void ValidateNamespacePage_ShouldRejectADecoratorReceiverCollapsedToItsWrappedType()
    {
        var ns = Namespace("Demo.Dec", false, ("Wrap", "Wrap<T>", "IDecorator<string>"), ("FullGen", "FullGen<T>", "IDecorator<string>"), ("Unlisted", "Unlisted", "IDecorator<string>"),
            ("NoWrapMatch", "NoWrapMatch", "IDecorator<int>"), ("NonDecMiss", "NonDecMiss", "Guid"));
        const string page = "---\nuid: Demo.Dec\nsummary: *content\n---\nUse `Wrap` when decorating values across pipelines. Start with `Wrap`.\n\nAvailability: Demo.Dec\n\n"
            + TableHeader + "|string|⬇️|`OtherStringOp`|\n|string|⬇️|`Wrap`, `FullGen`, `FullGen<T>`|\n|int|⬇️|`UnrelatedIntMethod`|\n";

        var report = Validate(page, ns, null, []);
        var codes = Codes(report);

        Assert.Contains("EXTENSION_RECEIVER_MISMATCH", codes);
        Assert.Contains("EXTENSION_METHOD_SIGNATURE_MISSING", codes);
        Assert.Contains("EXTENSION_METHOD_MISSING", codes);
        Assert.DoesNotContain(Messages(report), m => m.Contains("FullGen<T>") && m.Contains("not listed"));
        Assert.DoesNotContain(Messages(report), m => m.Contains("IDecorator<int>") && m.Contains("collapsed")); // no overlapping methods
    }

    [Fact]
    public void ValidateNamespacePage_ShouldListAtMostSixMethodsOfACollapsedReceiver()
    {
        var ns = Namespace("Demo.DecLarge", false, [.. Enumerable.Range(1, 7).Select(i => ($"Op{i}", $"Op{i}", "IDecorator<Stream>"))]);
        const string page = "---\nuid: Demo.DecLarge\nsummary: *content\n---\nUse `Op1` when decorating streams across pipelines. Start with `Op1`.\n\nAvailability: Demo.DecLarge\n\n"
            + TableHeader + "|Stream|⬇️|`Op1`, `Op2`, `Op3`, `Op4`, `Op5`, `Op6`, `Op7`|\n";

        Assert.Contains(Messages(Validate(page, ns, null, [])), m => m.Contains("and 1 more"));
    }

    [Fact]
    public void ExtensionTableHelpers_ShouldParseRowsAndNormalizeMethodNames()
    {
        var row = Assert.Single(ParseExtensionTableRows("|---|---|\n|Type|Ext|Methods|\n|---|---|---|\n|---|:---:|---|\n|string|⬇️|Alpha, , Beta|\n"));

        Assert.Equal(2, row.Methods.Count); // empty parts are dropped
        Assert.True(HasGenericMethodSignature("Foo<T>"));
        Assert.False(HasGenericMethodSignature("Foo"));
        Assert.Equal("Foo", NormalizeMethodDisplay(" Foo "));
        Assert.Equal("Foo<T, U>", NormalizeMethodDisplay("Foo<T,U>"));
        Assert.Equal("Foo", MethodBaseName("Foo<T>"));
        Assert.Equal("Foo", MethodBaseName(" Foo "));
    }

    [Theory]
    [InlineData("IDecorator<string>", true, "string")]
    [InlineData("IDecorator<>", false, "")]
    [InlineData("IDecorator<string", false, "")]
    [InlineData("string", false, "")]
    public void TryUnwrapDecoratorDisplay_ShouldUnwrapOnlyAClosedDecorator(string display, bool expected, string wrapped)
    {
        Assert.Equal(expected, TryUnwrapDecoratorDisplay(display, out var actual));
        Assert.Equal(wrapped, actual);
    }

    [Theory]
    [InlineData("The Demo namespace contains helpers without punctuation", true)]
    [InlineData("This area exposes a set of helpers for tasks.", true)]
    [InlineData("Use Demo when formatting dates.", false)]
    public void IsInventoryLedOpening_ShouldRecognizeInventoryOpenings(string paragraph, bool expected)
    {
        Assert.Equal(expected, IsInventoryLedOpening(paragraph));
    }

    [Theory]
    [InlineData("Use Demo when formatting dates without punctuation", true)]
    [InlineData("Use Demo when formatting dates.", true)]
    [InlineData("The Demo namespace provides types.", false)]
    [InlineData("Formatting dates in memory.", false)]
    public void HasNamespaceProblemFraming_ShouldRecognizeProblemFraming(string paragraph, bool expected)
    {
        Assert.Equal(expected, HasNamespaceProblemFraming(paragraph));
    }

    [Theory]
    [InlineData("Start with `Alpha` and then explore `Beta`.", "start-code-then-navigation")]
    [InlineData("The `Demo` namespace helps you manage streams. Use it when buffering matters. If you handle HTTP bodies, start with `Reader`.", "namespace-helps-you|use-it-when|conditional-start-code")]
    [InlineData("Use the `Demo` namespace when parsing. The namespace helps keep pipelines clean. Choose this namespace when throughput matters.", null)]
    [InlineData("Ordinary unique prose explaining a specific domain problem.", null)]
    public void NormalizeNamespaceRhetoricalSkeleton_ShouldReduceProseToItsFrames(string prose, string? expected)
    {
        Assert.Equal(expected, NormalizeNamespaceRhetoricalSkeleton(prose));
    }

    [Fact]
    public void ValidateNamespaceProseRepetition_ShouldFlagFramesAndSkeletonsSharedByEnoughNamespaces()
    {
        var report = new Report();

        ValidateNamespaceProseRepetition(
        [
            ("Demo.A", "a.md", "rhetorical:start-code-then-navigation"),
            ("Demo.A", "a.md", "rhetorical:start-code-then-navigation"),
            ("Demo.B", "b.md", "rhetorical:start-code-then-navigation"),
            ("Demo.C", "c.md", "lexical:shared skeleton repeated across three namespaces here"),
            ("Demo.D", "d.md", "lexical:shared skeleton repeated across three namespaces here"),
            ("Demo.E", "e.md", "lexical:shared skeleton repeated across three namespaces here"),
            ("Demo.F", "f.md", "lexical:only two namespaces should not trigger repetition"),
            ("Demo.G", "g.md", "lexical:only two namespaces should not trigger repetition"),
        ], report);

        Assert.Equal(5, report.Errors.Count); // two rhetorical, three lexical
        Assert.Contains(Messages(report), m => m.Contains("rhetorical frame"));
        Assert.Contains(Messages(report), m => m.Contains("prose skeleton"));
    }

    [Fact]
    public void ValidateApiIncludePlacement_ShouldAllowIncludesOnlyOnNamespacePagesBeforeTheExamples()
    {
        var workspace = _temp.Combine(".docfx");
        string Types(string name) => Path.Combine(workspace, "api", "types", name + ".md");
        string Namespaces(string name) => Path.Combine(workspace, "api", "namespaces", name + ".md");
        var texts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [_temp.Combine("README.md")] = "[!INCLUDE [ok](inc.md)]",
            [Types("Demo.Clean")] = "---\nuid: Demo.Clean\n---\nNo include here.",
            [Types("Demo.Bad")] = "---\nuid: Demo.Bad\n---\n[!INCLUDE [bad](../../includes/availability.md)]",
            [Namespaces("Demo.Before")] = "---\nuid: Demo.Before\n---\n[!INCLUDE [ok](../../includes/availability.md)]\n## Examples\n```csharp\nvar x = 1;\n```",
            [Namespaces("Demo.AfterHeading")] = "---\nuid: Demo.AfterHeading\n---\n## Examples\n[!INCLUDE [bad](../../includes/availability.md)]",
            [Namespaces("Demo.AfterFence")] = "---\nuid: Demo.AfterFence\n---\n```cs\nvar x = 1;\n```\n[!INCLUDE [bad](../../includes/availability.md)]",
            [Namespaces("Demo.Escaped")] = "---\nuid: Demo.Escaped\n---\n## Examples\n\\[!INCLUDE [escaped](inc.md)]\n[!INCLUDE not-valid",
        };
        var report = new Report();

        ValidateApiIncludePlacement(_temp.Path, workspace, [.. texts.Keys], path => texts.TryGetValue(Path.GetFullPath(path), out var text) ? text : string.Empty, report);

        Assert.Equal(3, report.Errors.Count);
        Assert.Contains(Messages(report), m => m.Contains("outside `api/namespaces/`"));
        Assert.Contains(Messages(report), m => m.Contains("after the examples begin"));
    }

    [Theory]
    [InlineData(true, "https://docs.example.test", 5, "https://docs.example.test/xrefmap.yml")] // methods and properties, deduplicated
    [InlineData(false, null, 3, "Set `build.sitemap.baseUrl`")] // a source scan only knows methods are members
    public void ValidateXrefMemberLinks_ShouldRejectMemberXrefs(bool buildBacked, string? siteBaseUrl, int expected, string guidance)
    {
        var known = new NamespaceInfo("Demo.Known");
        known.TypeUids.Add("Demo.Known.Widget");
        var model = new ApiModel([known], []);
        var texts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [_temp.Combine("empty-xref.md")] = "",
            [_temp.Combine("xrefs.md")] = """
                Valid ns: [Demo.Known](xref:Demo.Known)
                Valid type: [Widget](xref:Demo.Known.Widget)
                Valid bare: <xref:SingleSegment>
                Method paren: [Call](xref:Demo.Known.Widget.Run(System.String))
                Method encoded: [Enc](xref:Demo.Known.Widget.Stop%28System.Int32%29)
                Method encoded dup: <xref:Demo.Known.Widget.Stop%28System.Int32%29>
                Inline method: <xref:Demo.Known.Widget.Go(System.Boolean)>
                Property member: [Prop](xref:Demo.Known.Widget.Count)
                Property duplicate: [Prop2](xref:Demo.Known.Widget.Count)
                Inline property: <xref:Demo.Known.Widget.Title>
                """,
        };
        var report = new Report();

        ValidateXrefMemberLinks(_temp.Path, [.. texts.Keys], path => texts.TryGetValue(Path.GetFullPath(path), out var text) ? text : string.Empty, siteBaseUrl, model, buildBacked ? ApiModelSource.BuildBacked : ApiModelSource.SourceScan, report);

        Assert.Equal(expected, report.Errors.Count);
        Assert.All(Messages(report), m => Assert.Contains(guidance, m));
    }

    [Fact]
    public void IsXrefMemberUid_ShouldRejectAnEmptyUid()
    {
        Assert.False(IsXrefMemberUid("", [], [], ApiModelSource.BuildBacked));
    }
}
