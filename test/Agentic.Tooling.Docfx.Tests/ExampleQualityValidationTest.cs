using Codebelt.Extensions.Xunit;
using Xunit;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxExampleQualityValidator;

namespace Agentic.Tooling.Docfx.Tests;

/// <summary>Example quality rules: which section documents a target, and why an example is missing, scaffolded, unused, collapsed or unled.</summary>
public sealed class ExampleQualityValidationTest(ITestOutputHelper output) : Test(output)
{
    private const string GoodLead = "Configure a widget instance for a realistic worker request and print the formatted response to the console.";

    private static readonly ApiTargetInfo TypeTarget = new("Demo.Widget", "Demo", ApiTargetKind.Type, "Widget");
    private static readonly ApiTargetInfo ExtensionTarget = new("Demo.WidgetExtensions.ToText(Demo.Widget)", "Demo", ApiTargetKind.ExtensionMethod, "ToText", "Demo.WidgetExtensions");

    private static OverwriteSection Section(string uid, string body, bool mapped = true, string file = "C:\\repo\\.docfx\\api\\types\\Demo.md") =>
        new(file, uid, body, mapped, 1, 1);

    private static ApiTargetInfo Type(string uid, string displayName) => new(uid, uid[..uid.LastIndexOf('.')], ApiTargetKind.Type, displayName);

    private static ExampleQualityResult Quality(OverwriteSection section, ApiTargetInfo target, IReadOnlyList<string>? related = null,
        Func<ApiTargetInfo, List<string>, bool>? indirect = null) => ValidateExampleQuality(section, target, related ?? [], indirect);

    private static string Fenced(string code, string lead = GoodLead) => $"{lead}\n\n```csharp\n{code}\n```";

    [Fact]
    public void Success_ShouldBeValidWithTheLowestPriorityAndNoDiagnostic()
    {
        Assert.Equal(new ExampleQualityResult(true, null, null, int.MaxValue), ExampleQualityResult.Success);
    }

    [Fact]
    public void DescribeExtensionCandidates_ShouldExplainEachCandidateStage()
    {
        string?[] codes = ["EXAMPLE_MISSING", "EXTENSION_EXAMPLE_NOT_INVOKED", "EXAMPLE_REFLECTION_ONLY", null, "EXAMPLE_PLACEHOLDER"];
        var sections = codes.Select((_, i) => Section($"Demo.S{i}", "body", true, $"C:\\repo\\f{i}.md")).ToList();
        var results = codes.Select(code => new ExampleQualityResult(code is null, code, "msg", 10)).ToList();

        var description = DescribeExtensionCandidates(sections, results, "C:\\repo");

        Assert.Contains("none found", DescribeExtensionCandidates([], [], "C:\\repo"));
        Assert.Contains("no C# fence", description);
        Assert.Contains("fence present but method never invoked", description);
        Assert.Contains("reflection/metadata lookup instead of a call", description);
        Assert.Contains("(valid)", description);
        Assert.Contains("(EXAMPLE_PLACEHOLDER)", description); // any other code is shown as is
    }

    [Theory]
    [InlineData("Console.WriteLine($\"{Limit.Between(1, 2, 3)}\");")]
    [InlineData("Console.WriteLine($\"{Limit.Between(1, 2, 3),10:N2} pages\");")]
    [InlineData("Console.WriteLine($\"{{literal}} {Limit.Between(1, 2, 3)}\");")]
    [InlineData("Console.WriteLine($@\"C:\\{Limit.Between(1, 2, 3)}\");")]
    [InlineData("Console.WriteLine($\"{$\"{Limit.Between(1, 2, 3)}\"}\");")]
    [InlineData("Console.WriteLine($\"{(true ? Limit.Between(1, 2, 3) : 0)}\");")]
    [InlineData("Console.WriteLine($\"\"\"{Limit.Between(1, 2, 3)}\"\"\");")]
    [InlineData("Console.WriteLine($$\"\"\"\n    {{Limit.Between(1, 2, 3)}}\n    \"\"\");")]
    public void InterpolationHoles_ShouldCountAsUse(string code)
    {
        Assert.Null(LimitQuality(code));
        Assert.True(HasMethodInvocation(KeepExecutableCode(code), "Between"));
    }

    [Theory]
    [InlineData("Console.WriteLine(\"{Limit.Between(1, 2, 3)}\");")]
    [InlineData("Console.WriteLine(@\"{Limit.Between(1, 2, 3)}\");")]
    [InlineData("Console.WriteLine(\"\"\"{Limit.Between(1, 2, 3)}\"\"\");")]
    [InlineData("Console.WriteLine($\"Limit.Between(1, 2, 3)\");")]
    [InlineData("Console.WriteLine($\"{{Limit.Between(1, 2, 3)}}\");")]
    [InlineData("Console.WriteLine($$\"\"\"{Limit.Between(1, 2, 3)}\"\"\");")]
    [InlineData("Console.WriteLine($\"{\"Limit.Between(1, 2, 3)\"}\");")]
    [InlineData("Console.WriteLine($\"{1 /* Limit.Between(1, 2, 3) */}\");")]
    [InlineData("Console.WriteLine(1); // $\"{Limit.Between(1, 2, 3)}\"")]
    [InlineData("/* $\"{Limit.Between(1, 2, 3)}\" */ Console.WriteLine(1);")]
    [InlineData("/// <summary>Limit.Between(1, 2, 3)</summary>\nvoid Run() { Console.WriteLine(1); }")]
    [InlineData("Console.WriteLine($\"{DateTime.Now:'Limit.Between('}\");")]
    public void LiteralTextCommentsAndFormatSpecifiers_ShouldNotCountAsUse(string code)
    {
        Assert.Equal("EXAMPLE_TARGET_NOT_USED", LimitQuality(code));
        Assert.False(HasMethodInvocation(KeepExecutableCode(code), "Between"));
    }

    [Theory]
    [InlineData("Console.WriteLine($\"{nameof(Limit)}\");", "EXAMPLE_TARGET_NOT_USED")] // nameof only names the type
    [InlineData("Console.WriteLine($\"{typeof(Limit)}\");", "EXAMPLE_TARGET_NOT_USED")]
    [InlineData("#if NET10_0_OR_GREATER\nConsole.WriteLine(Limit.Between(1, 2, 3));\n#endif", null)] // conditional code still counts
    public void InterpolationHoles_ShouldStillRequireARealUse(string code, string? expected)
    {
        Assert.Equal(expected, LimitQuality(code));
    }

    private static string? LimitQuality(string code) =>
        Quality(Section("Demo.Limit", Fenced(code, "The following program keeps a requested page size between one and one hundred.")), Type("Demo.Limit", "Limit")).Code;

    [Fact]
    public void NormalizeExampleStructure_ShouldIgnoreNamesLiteralsAndComments()
    {
        Assert.Equal(string.Empty, NormalizeExampleStructure("Plain text without code"));
        Assert.Equal(
            NormalizeExampleStructure("```csharp\n// comment\nvar alpha = new Widget(42, 3.14, \"hello\");\nreturn alpha.Run();\n```"),
            NormalizeExampleStructure("```csharp\nvar beta = new Gadget(99, 1.5, \"world\");\nreturn beta.Execute();\n```"));
    }

    [Theory]
    [InlineData("Demo.Widget", false, true)]
    [InlineData("Demo.Other", false, false)]
    [InlineData("Demo.WidgetExtensions.ToText(Demo.Widget)", true, true)]
    [InlineData("Demo.WidgetExtensions", true, true)] // the declaring type
    [InlineData("Demo", true, true)] // the namespace page of an extension method
    [InlineData("Other.Ns", true, false)]
    public void IsExampleCandidate_ShouldMatchTheUidDeclaringTypeOrNamespace(string sectionUid, bool extension, bool expected)
    {
        Assert.Equal(expected, IsExampleCandidate(Section(sectionUid, ""), extension ? ExtensionTarget : TypeTarget));
    }

    [Fact]
    public void ValidateExampleQuality_ShouldRequireAFenceAndReadTheExamplesSectionOfAnUnmappedSummary()
    {
        Assert.Equal("EXAMPLE_MISSING", Quality(Section("Demo.Widget", GoodLead), TypeTarget).Code);
        Assert.True(Quality(Section("Demo.Widget", $"Intro text.\n\n## Examples\n\n{Fenced("var w = new Widget();\nConsole.WriteLine(w.Format());")}", mapped: false), TypeTarget).Valid);
    }

    private const string CollapsedCode = """
        using Codebelt.Extensions.Xunit.Hosting;
        public class Program { }
        public class MyTest : ApplicationTest<Program, ManagedApplicationFixture<Program>>
        {
            public void Run() => Console.WriteLine(typeof(ManagedApplicationFixture<Program>));
        }
        """;

    [Theory]
    [InlineData("Codebelt.Extensions.Xunit.Hosting.ManagedApplicationFixture`1", "ManagedApplicationFixture")]
    [InlineData("Codebelt.Extensions.Xunit.Hosting.ApplicationTest`2", "ApplicationTest")]
    public void ValidateExampleQuality_ShouldRejectAnApplicationAssemblyCollapsedIntoTheTest(string uid, string displayName)
    {
        Assert.Equal("EXAMPLE_APPLICATION_ASSEMBLY_COLLAPSED", Quality(Section(uid, Fenced(CollapsedCode)), Type(uid, displayName)).Code);
    }

    [Fact]
    public void ValidateExampleQuality_ShouldAcceptAnExternalApplicationEntryPoint()
    {
        const string code = """
            using Codebelt.Extensions.Xunit.Hosting;
            public class MyTest : ApplicationTest<ExternalApp, ManagedApplicationFixture<ExternalApp>>
            {
                public void Run() => Console.WriteLine(new ManagedApplicationFixture<ExternalApp>().ToString());
            }
            """;
        const string uid = "Codebelt.Extensions.Xunit.Hosting.ManagedApplicationFixture`1";

        Assert.True(Quality(Section(uid, Fenced(code)), Type(uid, "ManagedApplicationFixture")).Valid);
    }

    [Theory]
    [InlineData("using OtherAlias = System.String;\nusing Codebelt.Extensions.Xunit.Hosting;\nclass AppEntry {}\nclass T : ApplicationTest<AppEntry, ManagedApplicationFixture<AppEntry>> {}", "AppEntry")]
    [InlineData("using static int[];\nusing (int, int);", null)] // non-name using directives are handled safely
    [InlineData("class AppEntry {}\nclass T : ApplicationTest<AppEntry, global::Codebelt.Extensions.Xunit.Hosting.ManagedApplicationFixture<AppEntry>> {}", "AppEntry")]
    [InlineData("class AppEntry {}\nclass T : ApplicationTest<AppEntry, ManagedApplicationFixture<AppEntry>> {}", null)] // the fixture is not imported
    [InlineData("class AppEntry {}\nclass T : ApplicationTest<AppEntry, Other.Ns.ManagedApplicationFixture<AppEntry>> {}", null)]
    [InlineData("using Codebelt.Extensions.Xunit.Hosting;\nclass AppEntry {}\nclass T { ManagedApplicationFixture<AppEntry> F; }", null)] // not a base type
    [InlineData("using Codebelt.Extensions.Xunit.Hosting;\nclass AppEntry {}\nclass T : OtherBase<AppEntry, ManagedApplicationFixture<AppEntry>> {}", null)]
    [InlineData("using Codebelt.Extensions.Xunit.Hosting;\nclass AppEntry {}\nclass T : ApplicationTest<ManagedApplicationFixture<AppEntry>, AppEntry> {}", null)] // wrong position
    [InlineData("using Codebelt.Extensions.Xunit.Hosting;\nclass T : ApplicationTest<Ns.AppEntry, ManagedApplicationFixture<Ns.AppEntry>> {}", null)]
    [InlineData("using Codebelt.Extensions.Xunit.Hosting;\nclass T : ApplicationTest<ExternalApp, ManagedApplicationFixture<ExternalApp>> {}", null)]
    [InlineData("using Codebelt.Extensions.Xunit.Hosting;\nusing AppEntry = System.String;\nclass AppEntry {}\nclass T : ApplicationTest<AppEntry, ManagedApplicationFixture<AppEntry>> {}", null)]
    [InlineData("using Codebelt.Extensions.Xunit.Hosting;\nclass ManagedApplicationFixture<T> {}\nclass AppEntry {}\nclass T : ApplicationTest<AppEntry, ManagedApplicationFixture<AppEntry>> {}", null)]
    public void FindLocalApplicationEntryPoint_ShouldFindOnlyALocalEntryPointOfTheRealFixture(string code, string? expected)
    {
        Assert.Equal(expected, FindLocalApplicationEntryPoint(code));
    }

    [Theory]
    [InlineData("var w = new Widget();\nConsole.WriteLine(w.GetType().Name);", "EXAMPLE_RUNTIME_TYPE_NAME_OUTCOME")]
    [InlineData("class DocumentedTypeExample { void Run() { var w = new Widget(); Console.WriteLine(w.Format()); } }", "EXAMPLE_PLACEHOLDER")]
    [InlineData("class WidgetExampleHelper { public string Describe() => new Widget().Format(); }", "EXAMPLE_PLACEHOLDER")]
    [InlineData("var t = Assembly.GetType(\"Demo.Other\");\nConsole.WriteLine(t);", "EXAMPLE_REFLECTION_ONLY")]
    [InlineData("Console.WriteLine(\"hello\");", "EXAMPLE_TARGET_NOT_USED")]
    [InlineData("Console.WriteLine(typeof(Widget));\nConsole.WriteLine(nameof(Widget));", "EXAMPLE_TARGET_NOT_USED")] // metadata only
    [InlineData("class Holder { public Widget Item { get; set; } = default!; void Show() => Console.WriteLine(Item); }", "EXAMPLE_DEFAULT_PLACEHOLDER")]
    [InlineData("class Wrapper { Widget A(Widget w) => w.One(); Widget B(Widget w) => w.Two(); }", "EXAMPLE_FORWARDING_SCAFFOLD")]
    [InlineData("Widget Create() => new Widget();", "EXAMPLE_NO_OBSERVABLE_OUTCOME")]
    [InlineData("using System.Text;\nglobal using System.IO;\nnamespace Demo;\nvar w = new Widget();\nvar j = Microsoft.Extensions.Primitives.StringValues.Empty;\nConsole.WriteLine(w.Format());", "EXAMPLE_FULLY_QUALIFIED_FRAMEWORK_TYPE")]
    public void ValidateExampleQuality_ShouldRejectTypeExamplesThatDoNotDemonstrateTheType(string code, string expected)
    {
        Assert.Equal(expected, Quality(Section("Demo.Widget", Fenced(code)), TypeTarget).Code);
    }

    [Fact]
    public void ValidateExampleQuality_ShouldRejectPlaceholderProse()
    {
        Assert.Equal("EXAMPLE_PLACEHOLDER", Quality(Section("Demo.Widget", Fenced("var w = new Widget();\nConsole.WriteLine(w.Format());", "Demonstrates the documented type in a snippet.")), TypeTarget).Code);
    }

    [Fact]
    public void EmptyProgramStub_ShouldBeRejectedForApplicationEntryPointTargets()
    {
        var code = Fenced("var f = new WebApplicationFactory<Program>();\nConsole.WriteLine(f.CreateClient());\npublic partial class Program { }");

        Assert.Equal("EXAMPLE_EMPTY_ENTRY_POINT_STUB", Quality(Section("Demo.WebApplicationFactory", code), Type("Demo.WebApplicationFactory", "WebApplicationFactory")).Code);
        Assert.True(HasEmptyProgramStub("class T : App<Program, int> {} record Program;"));
        Assert.True(HasEmptyProgramStub("class T : App<int, Program> {} struct Program {}"));
        Assert.False(HasEmptyProgramStub("var x = new WebApplicationFactory<Startup>(); class Program {}"));
        Assert.False(HasEmptyProgramStub("var x = new WebApplicationFactory<Program>(); class Program { static void Main() {} }"));
    }

    [Theory]
    [InlineData("var t = Type.GetType(\"Demo.WidgetExtensions\");\nConsole.WriteLine(t);", GoodLead, "EXAMPLE_REFLECTION_ONLY")]
    [InlineData("var t = typeof(string).Assembly.GetType(\"Demo.WidgetExtensions\");\nConsole.WriteLine(t);", GoodLead, "EXAMPLE_REFLECTION_ONLY")]
    [InlineData("var w = new Widget();\nConsole.WriteLine(w.Format());", GoodLead, "EXTENSION_EXAMPLE_NOT_INVOKED")]
    [InlineData("var w = new Widget();\nvar s = System.Text.Json.JsonSerializer.Serialize(w.ToText());\nConsole.WriteLine(s);", GoodLead, "EXAMPLE_FULLY_QUALIFIED_FRAMEWORK_TYPE")]
    [InlineData("var w = new Widget();\nConsole.WriteLine(w.ToText());", "Short.", "EXAMPLE_LEAD_MISSING")]
    [InlineData("var w = new Widget();\nConsole.WriteLine(w.ToText());", GoodLead, null)]
    public void ValidateExampleQuality_ShouldRequireAnExtensionExampleToInvokeTheMethod(string code, string lead, string? expected)
    {
        Assert.Equal(expected, Quality(Section("Demo.WidgetExtensions", Fenced(code, lead)), ExtensionTarget).Code);
    }

    [Fact]
    public void DefaultHoldersAndForwardingScaffolds_ShouldOnlyMatchRealScaffolds()
    {
        Assert.False(IsDefaultTargetHolder("class Holder { public Widget Item { get; set; } = default!; Widget Build() => new Widget(); }", "Widget"));
        Assert.False(IsDefaultTargetHolder("class Holder { public Widget Item = default!; Widget Build() => new();", "Widget"));
        Assert.False(IsForwardingScaffold("class W { int A(int x) => x.ToString(); }")); // one forwarder
        Assert.False(IsForwardingScaffold("class W { void A() { var x = 1; } int B(int x) => x.Foo(); int C(int x) => x.Bar(); }"));
        Assert.False(IsForwardingScaffold("class W { int A(int x) => x.Foo(); int B(int x) => x.Bar(); var y = 1; }"));
        Assert.True(IsForwardingScaffold("class W { int A(int x) => x.Foo(); int B(int x) => x.Bar(); int C(int x) => x.Baz(); var y = 1; }"));
        Assert.False(IsForwardingScaffold("class W { int A(int x) => x.Foo(); int B(int x) => x.Bar(); int C(int x) => x.Baz(); Widget D() => new Widget { Name = \"x\" }; }"));
        Assert.False(IsForwardingScaffold("class W { int A(int x) => x.Foo(); int B(int x) => x.Bar(); int C(int x) => x.Baz(); void D() => Console.WriteLine(1); }"));
        Assert.True(HasObservableOutcome("var w = new Widget { Name = \"demo\" };"));
        Assert.True(HasObservableOutcome("await RunAsync();"));
        Assert.True(HasObservableOutcome("Debug.WriteLine(x);"));
    }

    [Fact]
    public void RelatedExtensionMethods_ShouldSatisfyATypeTargetUnlessTheProseIsAboutTheLanguageFeature()
    {
        const string code = "var s = \"hi\".ToText();\nConsole.WriteLine(s);";

        Assert.Equal("EXAMPLE_EXTENSION_CONTAINER_LANGUAGE_FOCUS",
            Quality(Section("Demo.WidgetExtensions", Fenced(code, "These helpers are declared via C# 14 extension blocks for strings.")), TypeTarget, ["ToText"]).Code);
        Assert.True(Quality(Section("Demo.WidgetExtensions", Fenced(code)), TypeTarget, ["ToText"]).Valid);
        Assert.False(HasExtensionBlockSyntaxLedProse(null));
        Assert.True(HasExtensionBlockSyntaxLedProse("Provides C# 14 extension blocks for arrays."));
        Assert.False(HasExtensionBlockSyntaxLedProse("Formats incoming text payloads before persisting them to storage."));
    }

    [Theory]
    [InlineData("Too brief.", "EXAMPLE_LEAD_MISSING", false)]
    [InlineData("Shows how a widget formats an incoming payload.", "EXAMPLE_ADVANCED_LEAD_MISSING", true)]
    [InlineData("First build the widget with its configuration options. Then format the payload and write the result.", null, true)]
    public void ValidateExampleQuality_ShouldRequireALeadAndMoreContextForAdvancedExamples(string lead, string? expected, bool twoFences)
    {
        var body = Fenced("var w = new Widget();\nConsole.WriteLine(w.Format());", lead) + (twoFences ? "\n\n```csharp\nvar w2 = new Widget();\nConsole.WriteLine(w2.Format());\n```" : "");

        Assert.Equal(expected, Quality(Section("Demo.Widget", body), TypeTarget).Code);
    }

    [Fact]
    public void LeadParagraphs_ShouldSkipDirectivesAndRejectPlaceholderOrShortLeads()
    {
        const string body = "\n\n[!INCLUDE [a](a.md)]\n\n<!-- comment -->\n\n# Heading\n\n```csharp\ncode\n```\n\n|a|b|\n\nAvailability: Demo\n\nRelated: Other\n\nReal leading paragraph across\ntwo lines.";

        Assert.Equal("Real leading paragraph across two lines.", ExtractLeadingNarrativeParagraph(body));
        Assert.Null(ExtractLeadingNarrativeParagraph("# Only heading\n\nAvailability: Demo"));
        Assert.Equal("Only prose without fence.", ExtractExampleLeadParagraph("Only prose without fence."));
        Assert.False(IsMeaningfulExampleLead(null));
        Assert.False(IsMeaningfulExampleLead("This TODO example explains how the documented API runs."));
        Assert.False(IsMeaningfulExampleLead("Too few words here."));
        Assert.True(IsMeaningfulExampleLead("Configure a worker pipeline and write the formatted message to standard output."));
    }

    [Fact]
    public void AdvancedExamples_ShouldBeRecognizedBySizeTypesOrHostingAndNeedContextualLeads()
    {
        static string Lines(int count, int start = 1) => string.Join("\n", Enumerable.Range(start, count).Select(i => $"var v{i} = {i};"));

        Assert.True(IsAdvancedExample([Lines(35)]));
        Assert.True(IsAdvancedExample(["class A {}\nstruct B {}\nrecord C();"]));
        Assert.True(IsAdvancedExample(["var s = new ServiceCollection();\n" + Lines(19)]));
        Assert.False(IsAdvancedExample([Lines(20)]));
        Assert.False(HasAdvancedExampleContext(null));
        Assert.True(HasAdvancedExampleContext("Configure the host builder when registering background workers so that incoming orders flow through the full processing pipeline without dropping state"));
        Assert.False(HasAdvancedExampleContext("One long single sentence with sixteen plain ordinary words that never mentions any concrete technical topic at all"));
        Assert.False(HasAdvancedExampleContext("Configure the pipeline quickly"));
    }

    [Fact]
    public void IndirectConsumerApiMatcher_ShouldDecideWhetherAnIndirectUseCounts()
    {
        var target = Type("Demo.IndirectWidget", "IndirectWidget");

        Assert.True(Quality(Section("Demo.IndirectWidget", Fenced("using Demo;\nvar w = \"alpha\".CreateIndirectWidget();\nConsole.WriteLine(w.Label);")), target, null, (_, _) => true).Valid);
        Assert.Equal("EXAMPLE_TARGET_NOT_USED", Quality(Section("Demo.IndirectWidget", Fenced("Console.WriteLine(\"unrelated\");")), target, null, (_, _) => false).Code);
    }
}
