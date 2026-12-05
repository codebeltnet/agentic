using System.Collections;
using System.Reflection;

internal static class ExampleQualityValidationTests
{
    // A call inside an interpolation hole runs; the same text anywhere else does not.
    private static void InterpolatedStringUsage(DocfxTestHost h, Type v, Func<string, string?> codeOf)
    {
        foreach (var code in new[]
                 {
                     "Console.WriteLine($\"{Limit.Between(1, 2, 3)}\");",
                     "Console.WriteLine($\"{Limit.Between(1, 2, 3),10:N2} pages\");",
                     "Console.WriteLine($\"{{literal}} {Limit.Between(1, 2, 3)}\");",
                     "Console.WriteLine($@\"C:\\{Limit.Between(1, 2, 3)}\");",
                     "Console.WriteLine($\"{$\"{Limit.Between(1, 2, 3)}\"}\");",
                     "Console.WriteLine($\"{(true ? Limit.Between(1, 2, 3) : 0)}\");",
                     "Console.WriteLine($\"\"\"{Limit.Between(1, 2, 3)}\"\"\");",
                     "Console.WriteLine($$\"\"\"\n    {{Limit.Between(1, 2, 3)}}\n    \"\"\");"
                 })
        {
            h.Equal<string?>(null, codeOf(code), "counts as use: " + code);
            h.True((bool)h.InvokeStatic(v, "HasMethodInvocation", (string)h.InvokeStatic(v, "KeepExecutableCode", code)!, "Between")!, "counts as a call: " + code);
        }

        foreach (var code in new[]
                 {
                     "Console.WriteLine(\"{Limit.Between(1, 2, 3)}\");",
                     "Console.WriteLine(@\"{Limit.Between(1, 2, 3)}\");",
                     "Console.WriteLine(\"\"\"{Limit.Between(1, 2, 3)}\"\"\");",
                     "Console.WriteLine($\"Limit.Between(1, 2, 3)\");",
                     "Console.WriteLine($\"{{Limit.Between(1, 2, 3)}}\");",
                     "Console.WriteLine($$\"\"\"{Limit.Between(1, 2, 3)}\"\"\");",
                     "Console.WriteLine($\"{\"Limit.Between(1, 2, 3)\"}\");",
                     "Console.WriteLine($\"{1 /* Limit.Between(1, 2, 3) */}\");",
                     "Console.WriteLine(1); // $\"{Limit.Between(1, 2, 3)}\"",
                     "/* $\"{Limit.Between(1, 2, 3)}\" */ Console.WriteLine(1);",
                     "/// <summary>Limit.Between(1, 2, 3)</summary>\nvoid Run() { Console.WriteLine(1); }",
                     "Console.WriteLine($\"{DateTime.Now:'Limit.Between('}\");"
                 })
        {
            h.Equal("EXAMPLE_TARGET_NOT_USED", codeOf(code), "does not count as use: " + code);
            h.False((bool)h.InvokeStatic(v, "HasMethodInvocation", (string)h.InvokeStatic(v, "KeepExecutableCode", code)!, "Between")!, "does not count as a call: " + code);
        }

        h.Equal("EXAMPLE_TARGET_NOT_USED", codeOf("Console.WriteLine($\"{nameof(Limit)}\");"), "nameof inside a hole only names the type");
        h.Equal("EXAMPLE_TARGET_NOT_USED", codeOf("Console.WriteLine($\"{typeof(Limit)}\");"), "typeof inside a hole only names the type");
        h.Equal<string?>(null, codeOf("#if NET10_0_OR_GREATER\nConsole.WriteLine(Limit.Between(1, 2, 3));\n#endif"), "conditional code still counts");
    }

    public static void Run(DocfxTestHost h)
    {
        var v = h.Type("DocfxExampleQualityValidator");
        var sectionType = h.Type("OverwriteSection");
        var apiTargetType = h.Type("ApiTargetInfo");
        var apiTargetKindType = h.Type("ApiTargetKind");
        var qualityResultType = h.Type("ExampleQualityResult");

        var typeKind = Enum.Parse(apiTargetKindType, "Type");
        var extKind = Enum.Parse(apiTargetKindType, "ExtensionMethod");

        object MakeSection(string uid, string body, bool mapped = true, string file = "C:\\repo\\.docfx\\api\\types\\Demo.md") =>
            h.New(sectionType, file, uid, body, mapped, 1, 1);

        object MakeTarget(string uid, string ns, object kind, string displayName, string? declaringTypeUid = null) =>
            h.New(apiTargetType, uid, ns, kind, displayName, declaringTypeUid);

        object EvalQuality(object section, object target, IReadOnlyList<string>? related = null, Delegate? indirectMatcher = null) =>
            h.InvokeStatic(v, "ValidateExampleQuality", section, target, related ?? Array.Empty<string>(), indirectMatcher)!;

        // 1. ExampleQualityResult.Success + properties + DescribeExtensionCandidates
        var successObj = qualityResultType.GetProperty("Success", BindingFlags.Public | BindingFlags.Static)!.GetValue(null)!;
        h.True(h.Get<bool>(successObj, "Valid"), "ExampleQualityResult.Success.Valid");
        h.Equal(int.MaxValue, h.Get<int>(successObj, "Priority"), "ExampleQualityResult.Success.Priority");
        h.Equal<string?>(null, h.GetObj(successObj, "Code") as string, "ExampleQualityResult.Success.Code");
        h.Equal<string?>(null, h.GetObj(successObj, "Message") as string, "ExampleQualityResult.Success.Message");

        var emptySections = Activator.CreateInstance(typeof(List<>).MakeGenericType(sectionType))!;
        var emptyResults = Activator.CreateInstance(typeof(List<>).MakeGenericType(qualityResultType))!;
        var noneDesc = (string)h.InvokeStatic(v, "DescribeExtensionCandidates", emptySections, emptyResults, "C:\\repo")!;
        h.Contains("none found", noneDesc, "DescribeExtensionCandidates empty");

        var candSections = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(sectionType))!;
        var candResults = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(qualityResultType))!;
        string?[] stageCodes = ["EXAMPLE_MISSING", "EXTENSION_EXAMPLE_NOT_INVOKED", "EXAMPLE_REFLECTION_ONLY", null, "EXAMPLE_PLACEHOLDER"];
        for (var i = 0; i < stageCodes.Length; i++)
        {
            candSections.Add(MakeSection($"Demo.S{i}", "body", true, $"C:\\repo\\f{i}.md"));
            candResults.Add(h.New(qualityResultType, stageCodes[i] is null, stageCodes[i], "msg", 10));
        }
        var stagesDesc = (string)h.InvokeStatic(v, "DescribeExtensionCandidates", candSections, candResults, "C:\\repo")!;
        h.Contains("no C# fence", stagesDesc, "DescribeExtensionCandidates EXAMPLE_MISSING");
        h.Contains("fence present but method never invoked", stagesDesc, "DescribeExtensionCandidates EXTENSION_EXAMPLE_NOT_INVOKED");
        h.Contains("reflection/metadata lookup instead of a call", stagesDesc, "DescribeExtensionCandidates EXAMPLE_REFLECTION_ONLY");
        h.Contains("(valid)", stagesDesc, "DescribeExtensionCandidates valid");
        h.Contains("(EXAMPLE_PLACEHOLDER)", stagesDesc, "DescribeExtensionCandidates fallback code");

        InterpolatedStringUsage(h, v, code => (string?)h.GetObj(
            EvalQuality(
                MakeSection("Demo.Limit", "The following program keeps a requested page size between one and one hundred.\n\n```csharp\n" + code + "\n```"),
                MakeTarget("Demo.Limit", "Demo", typeKind, "Limit")), "Code"));

        // 2. NormalizeExampleStructure
        h.Equal(string.Empty, (string)h.InvokeStatic(v, "NormalizeExampleStructure", "Plain text without code")!, "empty code structure");
        var skelA = (string)h.InvokeStatic(v, "NormalizeExampleStructure", "```csharp\n// comment\nvar alpha = new Widget(42, 3.14, \"hello\");\nreturn alpha.Run();\n```")!;
        var skelB = (string)h.InvokeStatic(v, "NormalizeExampleStructure", "```csharp\nvar beta = new Gadget(99, 1.5, \"world\");\nreturn beta.Execute();\n```")!;
        h.Equal(skelA, skelB, "structurally identical examples normalize identically");

        // 3. IsExampleCandidate
        var typeTarget = MakeTarget("Demo.Widget", "Demo", typeKind, "Widget");
        var extTarget = MakeTarget("Demo.WidgetExtensions.ToText(Demo.Widget)", "Demo", extKind, "ToText", "Demo.WidgetExtensions");
        h.True((bool)h.InvokeStatic(v, "IsExampleCandidate", MakeSection("Demo.Widget", ""), typeTarget)!, "exact type UID match");
        h.False((bool)h.InvokeStatic(v, "IsExampleCandidate", MakeSection("Demo.Other", ""), typeTarget)!, "non-matching type UID");
        h.True((bool)h.InvokeStatic(v, "IsExampleCandidate", MakeSection("Demo.WidgetExtensions.ToText(Demo.Widget)", ""), extTarget)!, "exact ext UID match");
        h.True((bool)h.InvokeStatic(v, "IsExampleCandidate", MakeSection("Demo.WidgetExtensions", ""), extTarget)!, "declaring type match");
        h.True((bool)h.InvokeStatic(v, "IsExampleCandidate", MakeSection("Demo", ""), extTarget)!, "namespace match for extension");
        h.False((bool)h.InvokeStatic(v, "IsExampleCandidate", MakeSection("Other.Ns", ""), extTarget)!, "non-matching extension");

        // 4. ValidateExampleQuality: missing fence, mapped vs summary-embedded
        var goodLead = "Configure a widget instance for a realistic worker request and print the formatted response to the console.";
        var rNoFence = EvalQuality(MakeSection("Demo.Widget", goodLead, mapped: true), typeTarget);
        h.Equal("EXAMPLE_MISSING", h.Get<string>(rNoFence, "Code"), "missing C# fence");

        var rSummaryMapped = EvalQuality(MakeSection("Demo.Widget", $"Intro text.\n\n## Examples\n\n{goodLead}\n\n```csharp\nvar w = new Widget();\nConsole.WriteLine(w.Format());\n```", mapped: false), typeTarget);
        h.True(h.Get<bool>(rSummaryMapped, "Valid"), "summary-mapped section extracts Examples section");

        // 5. Application assembly collapse (ManagedApplicationFixture`1 and ApplicationTest`2)
        var managedFixtureTarget = MakeTarget("Codebelt.Extensions.Xunit.Hosting.ManagedApplicationFixture`1", "Codebelt.Extensions.Xunit.Hosting", typeKind, "ManagedApplicationFixture");
        var appTestTarget = MakeTarget("Codebelt.Extensions.Xunit.Hosting.ApplicationTest`2", "Codebelt.Extensions.Xunit.Hosting", typeKind, "ApplicationTest");
        var collapsedCode = """
            using Codebelt.Extensions.Xunit.Hosting;
            public class Program { }
            public class MyTest : ApplicationTest<Program, ManagedApplicationFixture<Program>>
            {
                public void Run() => Console.WriteLine(typeof(ManagedApplicationFixture<Program>));
            }
            """;
        var rCollapsed1 = EvalQuality(MakeSection("Codebelt.Extensions.Xunit.Hosting.ManagedApplicationFixture`1", $"{goodLead}\n\n```csharp\n{collapsedCode}\n```"), managedFixtureTarget);
        h.Equal("EXAMPLE_APPLICATION_ASSEMBLY_COLLAPSED", h.Get<string>(rCollapsed1, "Code"), "collapsed ManagedApplicationFixture");
        var rCollapsed2 = EvalQuality(MakeSection("Codebelt.Extensions.Xunit.Hosting.ApplicationTest`2", $"{goodLead}\n\n```csharp\n{collapsedCode}\n```"), appTestTarget);
        h.Equal("EXAMPLE_APPLICATION_ASSEMBLY_COLLAPSED", h.Get<string>(rCollapsed2, "Code"), "collapsed ApplicationTest");

        var nonCollapsedCode = """
            using Codebelt.Extensions.Xunit.Hosting;
            public class MyTest : ApplicationTest<ExternalApp, ManagedApplicationFixture<ExternalApp>>
            {
                public void Run() => Console.WriteLine(new ManagedApplicationFixture<ExternalApp>().ToString());
            }
            """;
        var rNonCollapsed = EvalQuality(MakeSection("Codebelt.Extensions.Xunit.Hosting.ManagedApplicationFixture`1", $"{goodLead}\n\n```csharp\n{nonCollapsedCode}\n```"), managedFixtureTarget);
        h.True(h.Get<bool>(rNonCollapsed, "Valid"), "non-collapsed ManagedApplicationFixture passes");

        // FindLocalApplicationEntryPoint: all syntax branches
        h.Equal("AppEntry", (string?)h.InvokeStatic(v, "FindLocalApplicationEntryPoint", "using OtherAlias = System.String;\nusing Codebelt.Extensions.Xunit.Hosting;\nclass AppEntry {}\nclass T : ApplicationTest<AppEntry, ManagedApplicationFixture<AppEntry>> {}"), "unqualified imported fixture with prior alias");
        h.Equal<string?>(null, (string?)h.InvokeStatic(v, "FindLocalApplicationEntryPoint", "using static int[];\nusing (int, int);"), "non-name using directive handled safely");
        h.Equal("AppEntry", (string?)h.InvokeStatic(v, "FindLocalApplicationEntryPoint", "class AppEntry {}\nclass T : ApplicationTest<AppEntry, global::Codebelt.Extensions.Xunit.Hosting.ManagedApplicationFixture<AppEntry>> {}"), "global-qualified fixture");
        h.Equal<string?>(null, (string?)h.InvokeStatic(v, "FindLocalApplicationEntryPoint", "class AppEntry {}\nclass T : ApplicationTest<AppEntry, ManagedApplicationFixture<AppEntry>> {}"), "unimported fixture ignored");
        h.Equal<string?>(null, (string?)h.InvokeStatic(v, "FindLocalApplicationEntryPoint", "class AppEntry {}\nclass T : ApplicationTest<AppEntry, Other.Ns.ManagedApplicationFixture<AppEntry>> {}"), "wrong namespace qualifier ignored");
        h.Equal<string?>(null, (string?)h.InvokeStatic(v, "FindLocalApplicationEntryPoint", "using Codebelt.Extensions.Xunit.Hosting;\nclass AppEntry {}\nclass T { ManagedApplicationFixture<AppEntry> F; }"), "fixture outside base type ignored");
        h.Equal<string?>(null, (string?)h.InvokeStatic(v, "FindLocalApplicationEntryPoint", "using Codebelt.Extensions.Xunit.Hosting;\nclass AppEntry {}\nclass T : OtherBase<AppEntry, ManagedApplicationFixture<AppEntry>> {}"), "fixture under non-ApplicationTest base ignored");
        h.Equal<string?>(null, (string?)h.InvokeStatic(v, "FindLocalApplicationEntryPoint", "using Codebelt.Extensions.Xunit.Hosting;\nclass AppEntry {}\nclass T : ApplicationTest<ManagedApplicationFixture<AppEntry>, AppEntry> {}"), "fixture in wrong type arg position ignored");
        h.Equal<string?>(null, (string?)h.InvokeStatic(v, "FindLocalApplicationEntryPoint", "using Codebelt.Extensions.Xunit.Hosting;\nclass T : ApplicationTest<Ns.AppEntry, ManagedApplicationFixture<Ns.AppEntry>> {}"), "non-identifier entry point ignored");
        h.Equal<string?>(null, (string?)h.InvokeStatic(v, "FindLocalApplicationEntryPoint", "using Codebelt.Extensions.Xunit.Hosting;\nclass T : ApplicationTest<ExternalApp, ManagedApplicationFixture<ExternalApp>> {}"), "external unresolved entry point ignored");
        h.Equal<string?>(null, (string?)h.InvokeStatic(v, "FindLocalApplicationEntryPoint", "using Codebelt.Extensions.Xunit.Hosting;\nusing AppEntry = System.String;\nclass AppEntry {}\nclass T : ApplicationTest<AppEntry, ManagedApplicationFixture<AppEntry>> {}"), "aliased entry point ignored");
        h.Equal<string?>(null, (string?)h.InvokeStatic(v, "FindLocalApplicationEntryPoint", "using Codebelt.Extensions.Xunit.Hosting;\nclass ManagedApplicationFixture<T> {}\nclass AppEntry {}\nclass T : ApplicationTest<AppEntry, ManagedApplicationFixture<AppEntry>> {}"), "local ManagedApplicationFixture type ignored");

        // 6. Runtime type name outcome & placeholder checks
        var rRuntimeName = EvalQuality(MakeSection("Demo.Widget", $"{goodLead}\n\n```csharp\nvar w = new Widget();\nConsole.WriteLine(w.GetType().Name);\n```"), typeTarget);
        h.Equal("EXAMPLE_RUNTIME_TYPE_NAME_OUTCOME", h.Get<string>(rRuntimeName, "Code"), "GetType().Name rejected");

        var rPlaceholder1 = EvalQuality(MakeSection("Demo.Widget", "Demonstrates the documented type in a snippet.\n\n```csharp\nvar w = new Widget();\nConsole.WriteLine(w.Format());\n```"), typeTarget);
        h.Equal("EXAMPLE_PLACEHOLDER", h.Get<string>(rPlaceholder1, "Code"), "placeholder prose rejected");

        var rPlaceholder2 = EvalQuality(MakeSection("Demo.Widget", $"{goodLead}\n\n```csharp\nclass DocumentedTypeExample {{ void Run() {{ var w = new Widget(); Console.WriteLine(w.Format()); }} }}\n```"), typeTarget);
        h.Equal("EXAMPLE_PLACEHOLDER", h.Get<string>(rPlaceholder2, "Code"), "placeholder class name rejected");

        var rPlaceholder3 = EvalQuality(MakeSection("Demo.Widget", $"{goodLead}\n\n```csharp\nclass WidgetExampleHelper {{ public string Describe() => new Widget().Format(); }}\n```"), typeTarget);
        h.Equal("EXAMPLE_PLACEHOLDER", h.Get<string>(rPlaceholder3, "Code"), "Example Describe() scaffold rejected");

        // 7. Empty Program stub for application entry point targets
        var webFactoryTarget = MakeTarget("Demo.WebApplicationFactory", "Demo", typeKind, "WebApplicationFactory");
        var rEmptyStub = EvalQuality(MakeSection("Demo.WebApplicationFactory", $"{goodLead}\n\n```csharp\nvar f = new WebApplicationFactory<Program>();\nConsole.WriteLine(f.CreateClient());\npublic partial class Program {{ }}\n```"), webFactoryTarget);
        h.Equal("EXAMPLE_EMPTY_ENTRY_POINT_STUB", h.Get<string>(rEmptyStub, "Code"), "empty Program stub rejected");
        h.True((bool)h.InvokeStatic(v, "HasEmptyProgramStub", "class T : App<Program, int> {} record Program;")!, "HasEmptyProgramStub <Program, ...>");
        h.True((bool)h.InvokeStatic(v, "HasEmptyProgramStub", "class T : App<int, Program> {} struct Program {}")!, "HasEmptyProgramStub <..., Program>");
        h.False((bool)h.InvokeStatic(v, "HasEmptyProgramStub", "var x = new WebApplicationFactory<Startup>(); class Program {}")!, "HasEmptyProgramStub without <Program> arg");
        h.False((bool)h.InvokeStatic(v, "HasEmptyProgramStub", "var x = new WebApplicationFactory<Program>(); class Program { static void Main() {} }")!, "non-empty Program allowed");

        // 8. ExtensionMethod target paths
        var rExtRefl = EvalQuality(MakeSection("Demo.WidgetExtensions", $"{goodLead}\n\n```csharp\nvar t = Type.GetType(\"Demo.WidgetExtensions\");\nConsole.WriteLine(t);\n```"), extTarget);
        h.Equal("EXAMPLE_REFLECTION_ONLY", h.Get<string>(rExtRefl, "Code"), "extension reflection-only");

        var rExtRefl2 = EvalQuality(MakeSection("Demo.WidgetExtensions", $"{goodLead}\n\n```csharp\nvar t = typeof(string).Assembly.GetType(\"Demo.WidgetExtensions\");\nConsole.WriteLine(t);\n```"), extTarget);
        h.Equal("EXAMPLE_REFLECTION_ONLY", h.Get<string>(rExtRefl2, "Code"), "extension Assembly.GetType reflection-only");

        var rExtNotInvoked = EvalQuality(MakeSection("Demo.WidgetExtensions", $"{goodLead}\n\n```csharp\nvar w = new Widget();\nConsole.WriteLine(w.Format());\n```"), extTarget);
        h.Equal("EXTENSION_EXAMPLE_NOT_INVOKED", h.Get<string>(rExtNotInvoked, "Code"), "extension not invoked");

        var rExtQualified = EvalQuality(MakeSection("Demo.WidgetExtensions", $"{goodLead}\n\n```csharp\nvar w = new Widget();\nvar s = System.Text.Json.JsonSerializer.Serialize(w.ToText());\nConsole.WriteLine(s);\n```"), extTarget);
        h.Equal("EXAMPLE_FULLY_QUALIFIED_FRAMEWORK_TYPE", h.Get<string>(rExtQualified, "Code"), "extension fully qualified framework type");

        var rExtBadLead = EvalQuality(MakeSection("Demo.WidgetExtensions", "Short.\n\n```csharp\nvar w = new Widget();\nConsole.WriteLine(w.ToText());\n```"), extTarget);
        h.Equal("EXAMPLE_LEAD_MISSING", h.Get<string>(rExtBadLead, "Code"), "extension missing lead");

        var rExtGood = EvalQuality(MakeSection("Demo.WidgetExtensions", $"{goodLead}\n\n```csharp\nvar w = new Widget();\nConsole.WriteLine(w.ToText());\n```"), extTarget);
        h.True(h.Get<bool>(rExtGood, "Valid"), "valid extension example");

        // 9. Type target paths: reflection-only, not-used, metadata-only, default-placeholder, forwarding-scaffold, no-observable-outcome, extension-block lead, framework-qualified, narrative, valid
        var rTypeRefl = EvalQuality(MakeSection("Demo.Widget", $"{goodLead}\n\n```csharp\nvar t = Assembly.GetType(\"Demo.Other\");\nConsole.WriteLine(t);\n```"), typeTarget);
        h.Equal("EXAMPLE_REFLECTION_ONLY", h.Get<string>(rTypeRefl, "Code"), "type reflection-only");

        var rTypeNotUsed = EvalQuality(MakeSection("Demo.Widget", $"{goodLead}\n\n```csharp\nConsole.WriteLine(\"hello\");\n```"), typeTarget);
        h.Equal("EXAMPLE_TARGET_NOT_USED", h.Get<string>(rTypeNotUsed, "Code"), "type not used");

        var rTypeMetaOnly = EvalQuality(MakeSection("Demo.Widget", $"{goodLead}\n\n```csharp\nConsole.WriteLine(typeof(Widget));\nConsole.WriteLine(nameof(Widget));\n```"), typeTarget);
        h.Equal("EXAMPLE_TARGET_NOT_USED", h.Get<string>(rTypeMetaOnly, "Code"), "type metadata-only");

        var rDefaultHolder = EvalQuality(MakeSection("Demo.Widget", $"{goodLead}\n\n```csharp\nclass Holder {{ public Widget Item {{ get; set; }} = default!; void Show() => Console.WriteLine(Item); }}\n```"), typeTarget);
        h.Equal("EXAMPLE_DEFAULT_PLACEHOLDER", h.Get<string>(rDefaultHolder, "Code"), "default! holder rejected");
        h.False((bool)h.InvokeStatic(v, "IsDefaultTargetHolder", "class Holder { public Widget Item { get; set; } = default!; Widget Build() => new Widget(); }", "Widget")!, "constructed target not default placeholder");
        h.False((bool)h.InvokeStatic(v, "IsDefaultTargetHolder", "class Holder { public Widget Item = default!; Widget Build() => new();", "Widget")!, "target-typed new() not default placeholder");

        var rForwarding2 = EvalQuality(MakeSection("Demo.Widget", $"{goodLead}\n\n```csharp\nclass Wrapper {{ Widget A(Widget w) => w.One(); Widget B(Widget w) => w.Two(); }}\n```"), typeTarget);
        h.Equal("EXAMPLE_FORWARDING_SCAFFOLD", h.Get<string>(rForwarding2, "Code"), "2-forwarder scaffold rejected");
        h.False((bool)h.InvokeStatic(v, "IsForwardingScaffold", "class W { int A(int x) => x.ToString(); }")!, "1 forwarder allowed");
        h.False((bool)h.InvokeStatic(v, "IsForwardingScaffold", "class W { void A() { var x = 1; } int B(int x) => x.Foo(); int C(int x) => x.Bar(); }")!, "statement body prevents forwarding scaffold");
        h.False((bool)h.InvokeStatic(v, "IsForwardingScaffold", "class W { int A(int x) => x.Foo(); int B(int x) => x.Bar(); var y = 1; }")!, "2 forwarders with local allowed");
        h.True((bool)h.InvokeStatic(v, "IsForwardingScaffold", "class W { int A(int x) => x.Foo(); int B(int x) => x.Bar(); int C(int x) => x.Baz(); var y = 1; }")!, "3 forwarders without stmt/init/output rejected");
        h.False((bool)h.InvokeStatic(v, "IsForwardingScaffold", "class W { int A(int x) => x.Foo(); int B(int x) => x.Bar(); int C(int x) => x.Baz(); Widget D() => new Widget { Name = \"x\" }; }")!, "3 forwarders with initializer allowed");
        h.False((bool)h.InvokeStatic(v, "IsForwardingScaffold", "class W { int A(int x) => x.Foo(); int B(int x) => x.Bar(); int C(int x) => x.Baz(); void D() => Console.WriteLine(1); }")!, "3 forwarders with Console output allowed");

        var rNoOutcome = EvalQuality(MakeSection("Demo.Widget", $"{goodLead}\n\n```csharp\nWidget Create() => new Widget();\n```"), typeTarget);
        h.Equal("EXAMPLE_NO_OBSERVABLE_OUTCOME", h.Get<string>(rNoOutcome, "Code"), "no observable outcome rejected");
        h.True((bool)h.InvokeStatic(v, "HasObservableOutcome", "var w = new Widget { Name = \"demo\" };")!, "initializer is observable outcome");
        h.True((bool)h.InvokeStatic(v, "HasObservableOutcome", "await RunAsync();")!, "await is observable outcome");
        h.True((bool)h.InvokeStatic(v, "HasObservableOutcome", "Debug.WriteLine(x);")!, "Debug output is observable outcome");

        // Extension-container language focus (with relatedExtensionMethods)
        var rExtLangFocus = EvalQuality(
            MakeSection("Demo.WidgetExtensions", $"These helpers are declared via C# 14 extension blocks for strings.\n\n```csharp\nvar s = \"hi\".ToText();\nConsole.WriteLine(s);\n```"),
            typeTarget,
            ["ToText"]);
        h.Equal("EXAMPLE_EXTENSION_CONTAINER_LANGUAGE_FOCUS", h.Get<string>(rExtLangFocus, "Code"), "extension-block language focus rejected");
        h.False((bool)h.InvokeStatic(v, "HasExtensionBlockSyntaxLedProse", (string?)null)!, "null prose not extension-block led");
        h.True((bool)h.InvokeStatic(v, "HasExtensionBlockSyntaxLedProse", "Provides C# 14 extension blocks for arrays.")!, "C# 14 extension block pattern");
        h.False((bool)h.InvokeStatic(v, "HasExtensionBlockSyntaxLedProse", "Formats incoming text payloads before persisting them to storage.")!, "task-led prose allowed");

        var rExtRelValid = EvalQuality(
            MakeSection("Demo.WidgetExtensions", $"{goodLead}\n\n```csharp\nvar s = \"hi\".ToText();\nConsole.WriteLine(s);\n```"),
            typeTarget,
            ["ToText"]);
        h.True(h.Get<bool>(rExtRelValid, "Valid"), "related extension invocation satisfies type target");

        var rTypeQualified = EvalQuality(
            MakeSection("Demo.Widget", $"{goodLead}\n\n```csharp\nusing System.Text;\nglobal using System.IO;\nnamespace Demo;\nvar w = new Widget();\nvar j = Microsoft.Extensions.Primitives.StringValues.Empty;\nConsole.WriteLine(w.Format());\n```"),
            typeTarget);
        h.Equal("EXAMPLE_FULLY_QUALIFIED_FRAMEWORK_TYPE", h.Get<string>(rTypeQualified, "Code"), "type example framework qualification rejected");

        var rTypeBadLead = EvalQuality(
            MakeSection("Demo.Widget", "Too brief.\n\n```csharp\nvar w = new Widget();\nConsole.WriteLine(w.Format());\n```"),
            typeTarget);
        h.Equal("EXAMPLE_LEAD_MISSING", h.Get<string>(rTypeBadLead, "Code"), "type example short lead rejected");

        var rTypeAdvBadLead = EvalQuality(
            MakeSection("Demo.Widget", "Shows how a widget formats an incoming payload.\n\n```csharp\nvar w = new Widget();\nConsole.WriteLine(w.Format());\n```\n\n```csharp\nvar w2 = new Widget();\nConsole.WriteLine(w2.Format());\n```"),
            typeTarget);
        h.Equal("EXAMPLE_ADVANCED_LEAD_MISSING", h.Get<string>(rTypeAdvBadLead, "Code"), "advanced multi-fence example without context lead rejected");

        var rTypeAdvGoodLead = EvalQuality(
            MakeSection("Demo.Widget", "First build the widget with its configuration options. Then format the payload and write the result.\n\n```csharp\nvar w = new Widget();\nConsole.WriteLine(w.Format());\n```\n\n```csharp\nvar w2 = new Widget();\nConsole.WriteLine(w2.Format());\n```"),
            typeTarget);
        h.True(h.Get<bool>(rTypeAdvGoodLead, "Valid"), "advanced multi-fence example with 2-sentence lead passes");

        // 10. Lead/narrative & advanced helper edge cases
        var skipIntroBody = "\n\n[!INCLUDE [a](a.md)]\n\n<!-- comment -->\n\n# Heading\n\n```csharp\ncode\n```\n\n|a|b|\n\nAvailability: Demo\n\nRelated: Other\n\nReal leading paragraph across\ntwo lines.";
        h.Equal("Real leading paragraph across two lines.", (string?)h.InvokeStatic(v, "ExtractLeadingNarrativeParagraph", skipIntroBody), "ExtractLeadingNarrativeParagraph skips directives and collapses whitespace");
        h.Equal<string?>(null, (string?)h.InvokeStatic(v, "ExtractLeadingNarrativeParagraph", "# Only heading\n\nAvailability: Demo"), "ExtractLeadingNarrativeParagraph null when none");
        h.Equal("Only prose without fence.", (string?)h.InvokeStatic(v, "ExtractExampleLeadParagraph", "Only prose without fence."), "ExtractExampleLeadParagraph without fence");

        h.False((bool)h.InvokeStatic(v, "IsMeaningfulExampleLead", (string?)null)!, "null lead");
        h.False((bool)h.InvokeStatic(v, "IsMeaningfulExampleLead", "This TODO example explains how the documented API runs.")!, "placeholder lead");
        h.False((bool)h.InvokeStatic(v, "IsMeaningfulExampleLead", "Too few words here.")!, "short lead");
        h.True((bool)h.InvokeStatic(v, "IsMeaningfulExampleLead", "Configure a worker pipeline and write the formatted message to standard output.")!, "meaningful lead");

        var thirtyFiveLines = string.Join("\n", Enumerable.Range(1, 35).Select(i => $"var v{i} = {i};"));
        h.True((bool)h.InvokeStatic(v, "IsAdvancedExample", new List<string> { thirtyFiveLines })!, ">=35 lines is advanced");
        h.True((bool)h.InvokeStatic(v, "IsAdvancedExample", new List<string> { "class A {}\nstruct B {}\nrecord C();" })!, ">=3 type decls is advanced");
        var twentyHostLines = "var s = new ServiceCollection();\n" + string.Join("\n", Enumerable.Range(1, 19).Select(i => $"var v{i} = {i};"));
        h.True((bool)h.InvokeStatic(v, "IsAdvancedExample", new List<string> { twentyHostLines })!, ">=20 lines with ServiceCollection is advanced");
        var twentyPlainLines = string.Join("\n", Enumerable.Range(1, 20).Select(i => $"var v{i} = {i};"));
        h.False((bool)h.InvokeStatic(v, "IsAdvancedExample", new List<string> { twentyPlainLines })!, "20 plain lines not advanced");

        h.False((bool)h.InvokeStatic(v, "HasAdvancedExampleContext", (string?)null)!, "null advanced context");
        h.True((bool)h.InvokeStatic(v, "HasAdvancedExampleContext", "Configure the host builder when registering background workers so that incoming orders flow through the full processing pipeline without dropping state")!, "16+ words with context keyword");
        h.False((bool)h.InvokeStatic(v, "HasAdvancedExampleContext", "One long single sentence with sixteen plain ordinary words that never mentions any concrete technical topic at all")!, "16+ words without context keyword");
        h.False((bool)h.InvokeStatic(v, "HasAdvancedExampleContext", "Configure the pipeline quickly")!, "<16 words single sentence");

        // 11. Indirect consumer API matcher callback (true and false outcomes)
        var matcherDelegateType = typeof(Func<,,>).MakeGenericType(apiTargetType, typeof(List<string>), typeof(bool));
        var alwaysTrueMethod = typeof(ExampleQualityValidationTests).GetMethod(nameof(MatchIndirectAlwaysTrue), BindingFlags.Static | BindingFlags.NonPublic)!
            .MakeGenericMethod(apiTargetType);
        var alwaysFalseMethod = typeof(ExampleQualityValidationTests).GetMethod(nameof(MatchIndirectAlwaysFalse), BindingFlags.Static | BindingFlags.NonPublic)!
            .MakeGenericMethod(apiTargetType);
        var alwaysTrue = Delegate.CreateDelegate(matcherDelegateType, alwaysTrueMethod);
        var alwaysFalse = Delegate.CreateDelegate(matcherDelegateType, alwaysFalseMethod);

        var indirectTarget = MakeTarget("Demo.IndirectWidget", "Demo", typeKind, "IndirectWidget");
        var rIndirectOk = EvalQuality(
            MakeSection("Demo.IndirectWidget", $"{goodLead}\n\n```csharp\nusing Demo;\nvar w = \"alpha\".CreateIndirectWidget();\nConsole.WriteLine(w.Label);\n```"),
            indirectTarget,
            null,
            alwaysTrue);
        h.True(h.Get<bool>(rIndirectOk, "Valid"), "indirect consumer API matcher true satisfies type target");

        var rIndirectMiss = EvalQuality(
            MakeSection("Demo.IndirectWidget", $"{goodLead}\n\n```csharp\nConsole.WriteLine(\"unrelated\");\n```"),
            indirectTarget,
            null,
            alwaysFalse);
        h.Equal("EXAMPLE_TARGET_NOT_USED", h.Get<string>(rIndirectMiss, "Code"), "indirect consumer API matcher false still fails");
    }

    private static bool MatchIndirectAlwaysTrue<TTarget>(TTarget target, List<string> codeBlocks) => true;

    private static bool MatchIndirectAlwaysFalse<TTarget>(TTarget target, List<string> codeBlocks) => false;
}
