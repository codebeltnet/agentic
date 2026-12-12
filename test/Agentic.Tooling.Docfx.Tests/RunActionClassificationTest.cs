using Microsoft.CodeAnalysis.CSharp;
using Xunit;
using Codebelt.Extensions.Xunit;

namespace Agentic.Tooling.Docfx.Tests;

/// <summary>Run-action example classification: blocking hosts, entry points, wrapper blockers, host signatures, and conversion to a runnable candidate.</summary>
public sealed class RunActionClassificationTest(ITestOutputHelper output) : Test(output)
{
    private static RunActionDependencyIndex NewIndex(params string[] repoNamespaces)
    {
        var index = new RunActionDependencyIndex();
        foreach (var ns in repoNamespaces)
        {
            index.RepoNamespaces[ns] = [];
        }
        return index;
    }

    private static RunActionClassification Classify(string code, bool isTest = false, bool eligible = false, RunActionDependencyIndex? index = null)
    {
        var normalized = code.Replace("\r\n", "\n").TrimEnd('\r', '\n');
        var tree = CSharpSyntaxTree.ParseText(normalized, path: "Test.cs");
        return DocfxRunActionClassifier.ClassifyRunActionExample(tree.GetCompilationUnitRoot(), tree, normalized, isTest, eligible, index ?? NewIndex());
    }

    private static string Entry(RunActionEntryPoint? entry) =>
        entry is null ? "<none>" : $"{entry.Type}.{entry.Method} static={entry.IsStatic} async={entry.IsAsync} ret={entry.ReturnType} value={entry.HasReturnValue}";

    private static string Candidate(string code, params string[] repoNamespaces) => Classify(code, index: NewIndex(repoNamespaces)).CandidateSource!;

    [Fact]
    public void CanonicalizeWhitespaceForDiff_ShouldTrimTrailingWhitespaceAndNormalizeLineEndings()
    {
        Assert.Equal("a\n\tb\nc", DocfxRunActionInventory.CanonicalizeWhitespaceForDiff("a  \r\n\tb\t\rc \n\n"));
    }

    [Theory]
    [InlineData("Task", true, false)]
    [InlineData("ValueTask", true, false)]
    [InlineData("Task<int>", true, true)]
    [InlineData("ValueTask<int>", true, true)]
    [InlineData("System.Threading.Tasks.Task", true, false)]
    [InlineData("System.Threading.Tasks.Task<int>", true, true)]
    [InlineData("System.Threading.Tasks.ValueTask", true, false)]
    [InlineData("System.Threading.Tasks.ValueTask<int>", true, true)]
    [InlineData("int", false, true)]
    [InlineData("void", false, false)]
    public void ReturnTypeHelpers_ShouldRecognizeAsyncAndValueReturns(string returnType, bool isAsync, bool returnsValue)
    {
        Assert.Equal(isAsync, DocfxRunActionClassifier.IsAsyncReturnType(returnType));
        Assert.Equal(returnsValue, DocfxRunActionClassifier.MethodReturnsValue(returnType));
    }

    [Theory]
    [InlineData("var app = WebApplication.CreateBuilder(args).Build();\napp.Run();", true)]
    [InlineData("var app = WebApplication.CreateSlimBuilder(args).Build();\napp.Run();", true)]
    [InlineData("var app = Host.CreateDefaultBuilder(args).Build();\napp.Run();", true)]
    [InlineData("var app = Host.CreateApplicationBuilder(args).Build();\napp.Run();", true)]
    [InlineData("var app = WebHost.CreateDefaultBuilder(args).Build();\napp.Run();", true)]
    [InlineData("IWebHostBuilder b = null!;\nb.Build().RunAsync();", true)]
    [InlineData("IHostBuilder b = null!;\nb.Build().Run();", true)]
    [InlineData("var app = WebApplication.CreateBuilder(args).Build();\napp.Run(\"http://localhost\");", false)]
    [InlineData("var app = WebApplication.CreateBuilder(args).Build();\nRun();\napp.Start();", false)]
    [InlineData("var task = new Task(() => { });\ntask.Run();", false)]
    public void HasBlockingHostRun_ShouldReportTheRunNodeOnlyForABlockingRun(string code, bool blocking)
    {
        var root = CSharpSyntaxTree.ParseText(code, cancellationToken: TestContext.Current.CancellationToken).GetCompilationUnitRoot(TestContext.Current.CancellationToken);

        Assert.Equal(blocking, DocfxRunActionClassifier.HasBlockingHostRun(root, out var runNode));
        Assert.Equal(blocking, runNode is not null);
    }

    [Fact]
    public void Classify_ShouldReportSyntaxErrorsAndBlockingHosts()
    {
        var syntax = Classify("using System;\nvar x = ;");
        var host = Classify("var builder = WebApplication.CreateBuilder(args);\nvar app = builder.Build();\napp.Run();");

        Assert.Equal(("syntax-error", "syntax-error", false, "console", (int?)2), (syntax.Category, syntax.ReasonCode, syntax.Convertible, syntax.SuggestedMode, syntax.BlockingLine));
        Assert.Null(syntax.CandidateSource);
        Assert.False(string.IsNullOrEmpty(syntax.BlockingConstruct));
        Assert.Equal(("host-blocking", "blocking-host-run", true, "host", (int?)3, "app.Run()"), (host.Category, host.ReasonCode, host.Convertible, host.SuggestedMode, host.BlockingLine, host.BlockingConstruct));
        Assert.Contains("app.Run();", host.CandidateSource);
    }

    [Fact]
    public void Classify_ShouldRecognizeStandaloneTestsMainsAndTopLevelPrograms()
    {
        var test = Classify("public class T { [Fact] public void A() { } }", isTest: true);
        var main = Classify("class Program { static async Task Main() { } }");

        Assert.Equal(("already-standalone", "xunit-test", "test"), (test.Category, test.ReasonCode, test.SuggestedMode));
        Assert.Equal(("already-standalone", "has-main"), (main.Category, main.ReasonCode));
        Assert.Equal("Program.Main static=True async=True ret=Task value=False", Entry(main.EntryPoint));
        Assert.Equal("Program.Main static=True async=False ret=int value=False", Entry(Classify("namespace N { static int Main() => 0; }").EntryPoint));
        Assert.Equal("wrapper-clean", Classify("class P { void Main() { } }").Category);

        var eligible = Classify("System.Console.WriteLine(1);", eligible: true);
        var ineligible = Classify("Unknown.Call();");
        Assert.Equal(("already-standalone", "top-level-program"), (eligible.Category, eligible.ReasonCode));
        Assert.Equal(("top-level", "top-level-statements"), (ineligible.Category, ineligible.ReasonCode));
    }

    [Fact]
    public void Classify_ShouldPickEntryPointsByPreferredNameThenDeclarationOrder()
    {
        var clean = Classify("public class Demo\n{\n    public void Helper() { }\n    public static void Run() { }\n}");
        var onlyEntry = Classify("public class Demo { public string Show() => \"x\"; }");

        Assert.Equal("wrapper-members|Demo.Run static=True async=False ret=void value=False", $"{clean.Category}|{Entry(clean.EntryPoint)}");
        Assert.Equal(("public void Helper()", (int?)3), (clean.BlockingConstruct, clean.BlockingLine));
        Assert.Equal(("wrapper-clean", "clean-wrapper-entry-method", "public class Demo", (int?)1), (onlyEntry.Category, onlyEntry.ReasonCode, onlyEntry.BlockingConstruct, onlyEntry.BlockingLine));
        Assert.StartsWith("Demo.Alpha ", Entry(Classify("public class Demo { public void Alpha() { } public void Beta() { } }").EntryPoint));
    }

    [Fact]
    public void Classify_ShouldFilterEntryCandidatesThatCannotBeInvokedWithoutArguments()
    {
        var filtered = Classify("""
            public interface IRunner { void Run(); }
            public class Generic<T> { public void Run() { } }
            public abstract class Abstract { public abstract void Run(); public static void Execute() { } }
            public class Hidden { private void Run() { } protected void Execute() { } public void Show<T>() { } public void Invoke(int required) { } }
            public class NeedsArgs { public NeedsArgs(int x) { } public void Run() { } }
            public class PrivateCtor { private PrivateCtor() { } public void Run() { } }
            public class ProtectedCtor { protected ProtectedCtor() { } public void Run() { } }
            public class Primary(int value) { public void Run() { } }
            public class OptionalPrimary(int value = 1) { public void Example(int count = 2) { } }
            """);

        Assert.Equal("Abstract.Execute static=True async=False ret=void value=False", Entry(filtered.EntryPoint));
        Assert.Equal("wrapper-members", filtered.Category);
        Assert.StartsWith("WithStaticCtor.Example static=False ", Entry(Classify("public class WithStaticCtor { static WithStaticCtor() { } public WithStaticCtor(int a = 1) { } public void Example() { } }").EntryPoint));
        Assert.StartsWith("OptionalPrimary.Example ", Entry(Classify("public class OptionalPrimary(int value = 1) { public void Example(int count = 2) { } }").EntryPoint));
        Assert.Equal("Tool.RunAsync static=True async=True ret=Task<int> value=True", Entry(Classify("public static class Tool { public static async Task<int> RunAsync() => 1; }").EntryPoint));
        Assert.Equal("Demo.Run static=False async=True ret=void value=False", Entry(Classify("public class Demo { public async void Run() { } }").EntryPoint));
    }

    [Fact]
    public void Classify_ShouldReportWhatBlocksAnOtherwiseCleanWrapper()
    {
        var withBase = Classify("public class Demo : Base { public void Run() { } }");
        var withThis = Classify("public class Demo { public void Run() { this.ToString(); } }");
        var otherType = Classify("public class Demo { public void Run() { } }\ninternal enum Mode { A }");

        Assert.Equal(("wrapper-members", "public class Demo : Base", (int?)1), (withBase.Category, withBase.BlockingConstruct, withBase.BlockingLine));
        Assert.Equal(("wrapper-members", "public class Demo"), (withThis.Category, withThis.BlockingConstruct));
        Assert.Equal(("internal enum Mode", (int?)2), (otherType.BlockingConstruct, otherType.BlockingLine));
    }

    [Theory]
    [InlineData("private int _count = 1;", "private int _count = 1;")]
    [InlineData("public int Count { get; set; }", "public int Count")]
    [InlineData("public Demo() { }", "public Demo()")]
    [InlineData("int Helper(string s) => 1;", "int Helper(string s)")]
    [InlineData("struct Inner<T> { }", "struct Inner<T>")]
    [InlineData("public interface IInner { }", "public interface IInner")]
    [InlineData("record Item(int X);", "record Item")]
    [InlineData("record struct Point(int X);", "record struct Point")]
    [InlineData("public event System.Action Changed;", "public event System.Action Changed;")]
    [InlineData("public T Convert<T>(object value) => default!;", "public T Convert<T>(object value)")]
    public void Classify_ShouldNameTheBlockingMemberByItsHeader(string member, string header)
    {
        Assert.Equal(header, Classify($"public class Demo {{ {member} public void Run() {{ }} }}").BlockingConstruct);
    }

    [Fact]
    public void Classify_ShouldNameAnExtensionBlockByItsEmptyTypeIdentifier()
    {
        Assert.Equal("type ", Classify("public static class Demo { extension(string s) { public int Size => s.Length; } public static void Run() { } }").BlockingConstruct);
    }

    [Theory]
    [InlineData("IServiceCollection services")]
    [InlineData("Microsoft.AspNetCore.Builder.IApplicationBuilder app")]
    [InlineData("IConfiguration? configuration")]
    [InlineData("IHttpClientBuilder builder")]
    public void Classify_ShouldReportParameterizedHostMethods(string parameter)
    {
        var hosted = Classify($"public class Startup {{ public void Configure({parameter}) {{ }} }}");

        Assert.Equal(("host-parameterized", "parameterized-host-method", false, "host"), (hosted.Category, hosted.ReasonCode, hosted.Convertible, hosted.SuggestedMode));
        Assert.Equal($"public void Configure({parameter})", hosted.BlockingConstruct);
        Assert.Contains(hosted.BlockingConstruct!, hosted.ManualHarness);
        Assert.Equal("host-parameterized", Classify("public class Startup { public void Use(IOptions<MvcOptions> options, IEndpointRouteBuilder endpoints) { } }").Category);
    }

    [Theory]
    [InlineData("public interface IA { void Run(); }\npublic enum E { A }\npublic abstract class B { public abstract void Run(); }", "abstract-or-interface-only|public interface IA|1")]
    [InlineData("public class G<T> { public void Run() { } }\npublic struct S<T> { }", "generic-type-only|public class G<T>|1")]
    [InlineData("public class C { public void Run(int x) { } }", "parameterized-methods-only|public void Run(int x)|1")]
    [InlineData("public class C { public void Run(__arglist) { } }", "parameterized-methods-only|public void Run(__arglist)|1")]
    [InlineData("public class C { public int Value; }", "no-entry-point|public class C|1")]
    [InlineData("public class C { public C(int x) { } }", "no-entry-point|public class C|1")]
    [InlineData("public static abstract class S { }\npublic interface I { }", "no-entry-point|public static abstract class S|1")]
    [InlineData("using System;\nnamespace Demo;", "no-entry-point|using System;|1")]
    public void Classify_ShouldExplainWhyThereIsNoEntryPoint(string code, string expected)
    {
        var c = Classify(code);

        Assert.Equal("no-entry|" + expected, $"{c.Category}|{c.ReasonCode}|{c.BlockingConstruct}|{c.BlockingLine}");
    }

    [Fact]
    public void Classify_ShouldGuideTowardAStandaloneProgramWhenThereAreNoTypes()
    {
        Assert.Contains("standalone program", Classify("using System;\nnamespace Demo;").ManualHarness);
    }

    [Fact]
    public void Conversion_ShouldUnwrapCleanBlockBodies()
    {
        Assert.Equal("using System;\nusing Demo;\n\nConsole.WriteLine(1);\n\nvar x = 2;", Candidate("""
            using System;
            namespace Demo;
            public class Sample
            {
                public void Run()
                {
                    Console.WriteLine(1);

                    var x = 2;
                }
            }
            """, "Demo"));
        Assert.Equal("using System;\n\nConsole.WriteLine(1);", Candidate("""
            using System;
            namespace Demo;
            public class Sample
            {
                public void Run()
                {
                    Console.WriteLine(1);
                }
            }
            """));
        Assert.Equal("using Demo;\n\nfoo();\n  bar();", Candidate("namespace Demo { public class Sample { public void Run() {\n    foo();\n      bar();\n } } }", "Demo"));
        Assert.Equal("foo();\n\tbar();", Candidate("public class Sample { public void Run() {\n\tfoo();\n\t\tbar();\n} }"));
        Assert.Equal("Work();", Candidate("public class Sample { public void Run() { Work(); } }", "Demo"));
        Assert.Equal(string.Empty, Candidate("public class Sample { public void Run() { } }"));
        Assert.Equal("using Demo;\n\nfoo();\n\nbar();", Candidate("using Demo;\nnamespace Demo;\npublic class Sample { public void Run() {\n    foo();\n \n    bar();\n} }", "Demo"));
    }

    [Theory]
    [InlineData("public class Sample { public int Run() => Compute(); }", "using System;\n\nConsole.WriteLine(Compute());")]
    [InlineData("public class Sample { public void Run() => Work(); }", "Work();")]
    [InlineData("namespace Demo;\npublic class Sample { public Task<int> Run() => Task.FromResult(1); }", "using Demo;\nusing System;\n\nConsole.WriteLine(await Task.FromResult(1));")]
    [InlineData("public class Sample { public Task<int> Run() => flag ? a : b; }", "using System;\n\nConsole.WriteLine(await (flag ? a : b));")]
    [InlineData("public class Sample { public Task<int> Run() => Pending; }", "using System;\n\nConsole.WriteLine(await Pending);")]
    [InlineData("public class Sample { public Task Run() => Holder.Pending; }", "await Holder.Pending;")]
    [InlineData("public class Sample { public Task Run() => (Pending); }", "await (Pending);")]
    [InlineData("public class Sample { public Task Run() => new Task(() => { }); }", "await new Task(() => { });")]
    [InlineData("public class Sample { public async Task<int> Run() => Compute(); }", "using System;\n\nConsole.WriteLine(Compute());")]
    [InlineData("namespace Outside;\npublic class Sample { public void Run() => Work(); }", "Work();")]
    public void Conversion_ShouldTurnExpressionBodiesIntoStatements(string code, string candidate)
    {
        Assert.Equal(candidate, Candidate(code, "Demo"));
    }

    [Fact]
    public void Conversion_ShouldHoistNonCleanWrappersBehindADriver()
    {
        Assert.Equal("using Demo;\n\nnew Sample().Run();\n\nnamespace Demo\n{\n    public class Sample\n    {\n        public void Run() { if (true) { return; } }\n\n    }\n}",
            Candidate("namespace Demo;\npublic class Sample\n{\n    public void Run() { if (true) { return; } }\n\n}"));
        Assert.Equal("using System;\nusing Demo;\n\nConsole.WriteLine(await Sample.RunAsync());\n\nnamespace Demo { public static class Sample { public static Task<int> RunAsync() => Task.FromResult(1); static int x; } }",
            Candidate("namespace Demo { public static class Sample { public static Task<int> RunAsync() => Task.FromResult(1); static int x; } }"));
        Assert.Equal("new Sample().Run();\n\npublic class Sample : Base { public void Run() => Work(); }", Candidate("public class Sample : Base { public void Run() => Work(); }"));
    }
}
