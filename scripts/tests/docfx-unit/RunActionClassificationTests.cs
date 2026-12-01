using System.Collections;

internal static class RunActionClassificationTests
{
    public static void Run(DocfxTestHost h)
    {
        var r = new RoslynTestHelper(h.Assembly);
        Helpers(h, r);
        Classification(h, r);
        Conversion(h, r);
    }

    private sealed record Result(
        string Category, string ReasonCode, bool Convertible, string SuggestedMode, object? EntryPoint,
        string? BlockingConstruct, int? BlockingLine, string? ManualHarness, string? CandidateSource);

    private static object NewIndex(DocfxTestHost h, params string[] repoNamespaces)
    {
        var index = h.New(RunActionTarget.Model(h, "RunActionDependencyIndex"));
        var map = (IDictionary)h.GetObj(index, "RepoNamespaces")!;
        var metaListType = typeof(List<>).MakeGenericType(RunActionTarget.Model(h, "RunActionProjectMeta"));
        foreach (var ns in repoNamespaces)
        {
            map[ns] = Activator.CreateInstance(metaListType);
        }
        return index;
    }

    private static Result Classify(DocfxTestHost h, RoslynTestHelper r, string code, bool isTest = false, bool eligible = false, object? index = null)
    {
        var normalized = code.Replace("\r\n", "\n").TrimEnd('\r', '\n');
        var tree = r.ParseTree(normalized);
        var root = r.GetCompilationUnitRoot(tree);
        var c = RunActionTarget.Call(h, "ClassifyRunActionExample", root, tree, normalized, isTest, eligible, index ?? NewIndex(h))!;
        return new Result(
            h.Get<string>(c, "Category"), h.Get<string>(c, "ReasonCode"), h.Get<bool>(c, "Convertible"), h.Get<string>(c, "SuggestedMode"),
            h.GetObj(c, "EntryPoint"), h.GetObj(c, "BlockingConstruct") as string, h.GetObj(c, "BlockingLine") as int?,
            h.GetObj(c, "ManualHarness") as string, h.GetObj(c, "CandidateSource") as string);
    }

    private static string Entry(DocfxTestHost h, object? entry) =>
        entry is null ? "<none>" :
        $"{h.Get<string>(entry, "Type")}.{h.Get<string>(entry, "Method")} static={h.Get<bool>(entry, "IsStatic")} async={h.Get<bool>(entry, "IsAsync")} ret={h.Get<string>(entry, "ReturnType")} value={h.Get<bool>(entry, "HasReturnValue")}";

    private static void Helpers(DocfxTestHost h, RoslynTestHelper r)
    {
        h.Equal("a\n\tb\nc", (string)RunActionTarget.Call(h, "CanonicalizeWhitespaceForDiff", "a  \r\n\tb\t\rc \n\n")!, "trailing whitespace and line endings are canonicalized");

        foreach (var type in new[] { "Task", "ValueTask", "Task<int>", "ValueTask<int>", "System.Threading.Tasks.Task", "System.Threading.Tasks.Task<int>", "System.Threading.Tasks.ValueTask", "System.Threading.Tasks.ValueTask<int>" })
        {
            h.True((bool)RunActionTarget.Call(h, "IsAsyncReturnType", type)!, $"'{type}' is an async return type");
        }
        h.False((bool)RunActionTarget.Call(h, "IsAsyncReturnType", "int")!, "int is not an async return type");

        foreach (var type in new[] { "void", "Task", "ValueTask", "System.Threading.Tasks.Task", "System.Threading.Tasks.ValueTask" })
        {
            h.False((bool)RunActionTarget.Call(h, "MethodReturnsValue", type)!, $"'{type}' returns no value");
        }
        h.True((bool)RunActionTarget.Call(h, "MethodReturnsValue", "Task<int>")!, "Task<int> returns a value");

        bool Blocking(string code)
        {
            var root = r.GetCompilationUnitRoot(r.ParseTree(code));
            var args = new object?[] { root, null };
            var result = (bool)RunActionTarget.Method(h, "HasBlockingHostRun", 2).Invoke(null, args)!;
            h.Equal(result, args[1] is not null, $"run node is reported only for a blocking run: {code}");
            return result;
        }
        foreach (var builder in new[] { "WebApplication.CreateBuilder", "WebApplication.CreateSlimBuilder", "Host.CreateDefaultBuilder", "Host.CreateApplicationBuilder", "WebHost.CreateDefaultBuilder" })
        {
            h.True(Blocking($"var app = {builder}(args).Build();\napp.Run();"), $"{builder} followed by Run() blocks");
        }
        h.True(Blocking("IWebHostBuilder b = null!;\nb.Build().RunAsync();"), "IWebHostBuilder mention with RunAsync() blocks");
        h.True(Blocking("IHostBuilder b = null!;\nb.Build().Run();"), "IHostBuilder mention with Run() blocks");
        h.False(Blocking("var app = WebApplication.CreateBuilder(args).Build();\napp.Run(\"http://localhost\");"), "Run with arguments does not block");
        h.False(Blocking("var app = WebApplication.CreateBuilder(args).Build();\nRun();\napp.Start();"), "unqualified Run() does not block");
        h.False(Blocking("var task = new Task(() => { });\ntask.Run();"), "Run() without a host builder does not block");
    }

    private static void Classification(DocfxTestHost h, RoslynTestHelper r)
    {
        // Syntax errors.
        var syntax = Classify(h, r, "using System;\nvar x = ;");
        h.Equal("syntax-error|syntax-error|False|console|2", $"{syntax.Category}|{syntax.ReasonCode}|{syntax.Convertible}|{syntax.SuggestedMode}|{syntax.BlockingLine}", "syntax error classification");
        h.True(syntax.CandidateSource is null && syntax.BlockingConstruct is { Length: > 0 }, "syntax error reports the message and no candidate");

        // Blocking host run.
        var host = Classify(h, r, "var builder = WebApplication.CreateBuilder(args);\nvar app = builder.Build();\napp.Run();");
        h.Equal("host-blocking|blocking-host-run|True|host|3|app.Run()", $"{host.Category}|{host.ReasonCode}|{host.Convertible}|{host.SuggestedMode}|{host.BlockingLine}|{host.BlockingConstruct}", "blocking host run classification");
        h.Contains("app.Run();", host.CandidateSource!, "blocking host keeps its source as the candidate");

        // xUnit test.
        var test = Classify(h, r, "public class T { [Fact] public void A() { } }", isTest: true);
        h.Equal("already-standalone|xunit-test|test", $"{test.Category}|{test.ReasonCode}|{test.SuggestedMode}", "xunit test classification");

        // Main entry points.
        var main = Classify(h, r, "class Program { static async Task Main() { } }");
        h.Equal("already-standalone|has-main", $"{main.Category}|{main.ReasonCode}", "Main classification");
        h.Equal("Program.Main static=True async=True ret=Task value=False", Entry(h, main.EntryPoint), "async Main entry point");
        var nsMain = Classify(h, r, "namespace N { static int Main() => 0; }");
        h.Equal("Program.Main static=True async=False ret=int value=False", Entry(h, nsMain.EntryPoint), "namespace-level Main falls back to Program");
        var instanceMain = Classify(h, r, "class P { void Main() { } }");
        h.Equal("wrapper-clean", instanceMain.Category, "non-static Main is an ordinary entry candidate");

        // Top-level programs.
        var topEligible = Classify(h, r, "System.Console.WriteLine(1);", eligible: true);
        h.Equal("already-standalone|top-level-program", $"{topEligible.Category}|{topEligible.ReasonCode}", "eligible top-level program");
        var topIneligible = Classify(h, r, "Unknown.Call();");
        h.Equal("top-level|top-level-statements", $"{topIneligible.Category}|{topIneligible.ReasonCode}", "ineligible top-level statements");

        // Clean wrapper and preferred entry names.
        var clean = Classify(h, r, "public class Demo\n{\n    public void Helper() { }\n    public static void Run() { }\n}");
        h.Equal("wrapper-members|Demo.Run static=True async=False ret=void value=False", $"{clean.Category}|{Entry(h, clean.EntryPoint)}", "preferred entry name wins over declaration order");
        h.Equal("public void Helper()|3", $"{clean.BlockingConstruct}|{clean.BlockingLine}", "other member blocks a clean wrapper");

        var onlyEntry = Classify(h, r, "public class Demo { public string Show() => \"x\"; }");
        h.Equal("wrapper-clean|clean-wrapper-entry-method|public class Demo|1", $"{onlyEntry.Category}|{onlyEntry.ReasonCode}|{onlyEntry.BlockingConstruct}|{onlyEntry.BlockingLine}", "single-method wrapper is clean");

        var nonPreferred = Classify(h, r, "public class Demo { public void Alpha() { } public void Beta() { } }");
        h.Equal("Demo.Alpha", Entry(h, nonPreferred.EntryPoint).Split(' ')[0], "non-preferred names fall back to declaration order");

        // Entry candidate filtering.
        var filtered = Classify(h, r, """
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
        h.Equal("Abstract.Execute static=True async=False ret=void value=False", Entry(h, filtered.EntryPoint), "static method on abstract type is the only higher-priority candidate");
        h.Equal("wrapper-members", filtered.Category, "multiple types are not a clean wrapper");

        var optional = Classify(h, r, """
            public class WithStaticCtor { static WithStaticCtor() { } public WithStaticCtor(int a = 1) { } public void Example() { } }
            """);
        h.Equal("WithStaticCtor.Example static=False", string.Join(' ', Entry(h, optional.EntryPoint).Split(' ').Take(2)), "static constructors are ignored and optional-parameter constructors qualify");

        var optionalPrimary = Classify(h, r, "public class OptionalPrimary(int value = 1) { public void Example(int count = 2) { } }");
        h.Equal("OptionalPrimary.Example", Entry(h, optionalPrimary.EntryPoint).Split(' ')[0], "optional primary constructor parameters qualify");

        var staticType = Classify(h, r, "public static class Tool { public static async Task<int> RunAsync() => 1; }");
        h.Equal("Tool.RunAsync static=True async=True ret=Task<int> value=True", Entry(h, staticType.EntryPoint), "async static entry with value");

        var asyncModifier = Classify(h, r, "public class Demo { public async void Run() { } }");
        h.Equal("Demo.Run static=False async=True ret=void value=False", Entry(h, asyncModifier.EntryPoint), "async modifier marks the entry async");

        // Blockers on otherwise clean wrappers.
        var withBase = Classify(h, r, "public class Demo : Base { public void Run() { } }");
        h.Equal("wrapper-members|public class Demo : Base|1", $"{withBase.Category}|{withBase.BlockingConstruct}|{withBase.BlockingLine}", "base list blocks a clean wrapper");
        var withThis = Classify(h, r, "public class Demo { public void Run() { this.ToString(); } }");
        h.Equal("wrapper-members|public class Demo", $"{withThis.Category}|{withThis.BlockingConstruct}", "this reference blocks a clean wrapper");
        var otherType = Classify(h, r, "public class Demo { public void Run() { } }\ninternal enum Mode { A }");
        h.Equal("internal enum Mode|2", $"{otherType.BlockingConstruct}|{otherType.BlockingLine}", "another type blocks a clean wrapper");

        // Member headers.
        string Blocker(string member) =>
            Classify(h, r, $"public class Demo {{ {member} public void Run() {{ }} }}").BlockingConstruct!;
        h.Equal("private int _count = 1;", Blocker("private int _count = 1;"), "field header");
        h.Equal("public int Count", Blocker("public int Count { get; set; }"), "property header");
        h.Equal("public Demo()", Blocker("public Demo() { }"), "constructor header");
        h.Equal("int Helper(string s)", Blocker("int Helper(string s) => 1;"), "method without modifiers header");
        h.Equal("struct Inner<T>", Blocker("struct Inner<T> { }"), "nested struct header");
        h.Equal("public interface IInner", Blocker("public interface IInner { }"), "nested interface header");
        h.Equal("record Item", Blocker("record Item(int X);"), "nested record header");
        h.Equal("record struct Point", Blocker("record struct Point(int X);"), "nested record struct header");
        h.Equal("public event System.Action Changed;", Blocker("public event System.Action Changed;"), "event header uses the declaration text");
        h.Equal("public T Convert<T>(object value)", Blocker("public T Convert<T>(object value) => default!;"), "generic method header");
        var extensionBlocker = Classify(h, r, "public static class Demo { extension(string s) { public int Size => s.Length; } public static void Run() { } }");
        h.Equal("type ", extensionBlocker.BlockingConstruct, "extension block header falls back to 'type' with its empty identifier");

        // Parameterized host methods.
        foreach (var parameter in new[] { "IServiceCollection services", "Microsoft.AspNetCore.Builder.IApplicationBuilder app", "IConfiguration? configuration", "IHttpClientBuilder builder" })
        {
            var hosted = Classify(h, r, $"public class Startup {{ public void Configure({parameter}) {{ }} }}");
            h.Equal("host-parameterized|parameterized-host-method|False|host", $"{hosted.Category}|{hosted.ReasonCode}|{hosted.Convertible}|{hosted.SuggestedMode}", $"host parameter '{parameter}'");
            h.Equal($"public void Configure({parameter})", hosted.BlockingConstruct, $"host signature for '{parameter}'");
            h.Contains(hosted.BlockingConstruct!, hosted.ManualHarness!, "host harness names the signature");
        }
        var genericHost = Classify(h, r, "public class Startup { public void Use(IOptions<MvcOptions> options, IEndpointRouteBuilder endpoints) { } }");
        h.Equal("host-parameterized", genericHost.Category, "second host parameter is detected");

        // No entry point.
        string NoEntry(string code) { var c = Classify(h, r, code); return $"{c.Category}|{c.ReasonCode}|{c.BlockingConstruct}|{c.BlockingLine}"; }
        h.Equal("no-entry|abstract-or-interface-only|public interface IA|1", NoEntry("public interface IA { void Run(); }\npublic enum E { A }\npublic abstract class B { public abstract void Run(); }"), "interfaces, enums and abstract types only");
        h.Equal("no-entry|generic-type-only|public class G<T>|1", NoEntry("public class G<T> { public void Run() { } }\npublic struct S<T> { }"), "generic types only");
        h.Equal("no-entry|parameterized-methods-only|public void Run(int x)|1", NoEntry("public class C { public void Run(int x) { } }"), "parameterized methods only");
        h.Equal("no-entry|parameterized-methods-only|public void Run(__arglist)|1", NoEntry("public class C { public void Run(__arglist) { } }"), "__arglist parameter has no type");
        h.Equal("no-entry|no-entry-point|public class C|1", NoEntry("public class C { public int Value; }"), "type without methods");
        h.Equal("no-entry|no-entry-point|public class C|1", NoEntry("public class C { public C(int x) { } }"), "type with only a required constructor");
        h.Equal("no-entry|no-entry-point|public static abstract class S|1", NoEntry("public static abstract class S { }\npublic interface I { }"), "static abstract type counts as non-abstract");
        var empty = Classify(h, r, "using System;\nnamespace Demo;");
        h.Equal("no-entry|no-entry-point|using System;|1", $"{empty.Category}|{empty.ReasonCode}|{empty.BlockingConstruct}|{empty.BlockingLine}", "no types and no statements");
        h.Contains("standalone program", empty.ManualHarness!, "no types harness guidance");
    }

    private static void Conversion(DocfxTestHost h, RoslynTestHelper r)
    {
        string Candidate(string code, params string[] repoNamespaces) => Classify(h, r, code, index: NewIndex(h, repoNamespaces)).CandidateSource!;

        h.Equal("using System;\nusing Demo;\n\nConsole.WriteLine(1);\n\nvar x = 2;", Candidate("""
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
            """, "Demo"), "clean block body is unwrapped with the repository namespace imported");

        h.Equal("using System;\n\nConsole.WriteLine(1);", Candidate("""
            using System;
            namespace Demo;
            public class Sample
            {
                public void Run()
                {
                    Console.WriteLine(1);
                }
            }
            """), "namespace outside the repository is not imported");

        h.Equal("using Demo;\n\nfoo();\n  bar();", Candidate("namespace Demo { public class Sample { public void Run() {\n    foo();\n      bar();\n } } }", "Demo"),
            "block-scoped namespace is imported and the body is dedented by its minimum indent");
        h.Equal("foo();\n\tbar();", Candidate("public class Sample { public void Run() {\n\tfoo();\n\t\tbar();\n} }"), "tab indentation is dedented");
        h.Equal("Work();", Candidate("public class Sample { public void Run() { Work(); } }", "Demo"), "global-namespace body has no usings");
        h.Equal(string.Empty, Candidate("public class Sample { public void Run() { } }"), "empty body converts to nothing");
        h.Equal("using Demo;\n\nfoo();\n\nbar();", Candidate("using Demo;\nnamespace Demo;\npublic class Sample { public void Run() {\n    foo();\n \n    bar();\n} }", "Demo"),
            "existing using is not duplicated and short blank lines are trimmed");

        // Expression-bodied clean wrappers.
        h.Equal("using System;\n\nConsole.WriteLine(Compute());", Candidate("public class Sample { public int Run() => Compute(); }"), "value expression is printed");
        h.Equal("Work();", Candidate("public class Sample { public void Run() => Work(); }"), "void expression is a statement");
        h.Equal("using Demo;\nusing System;\n\nConsole.WriteLine(await Task.FromResult(1));", Candidate("namespace Demo;\npublic class Sample { public Task<int> Run() => Task.FromResult(1); }", "Demo"),
            "non-async task invocation is awaited");
        h.Equal("using System;\n\nConsole.WriteLine(await (flag ? a : b));", Candidate("public class Sample { public Task<int> Run() => flag ? a : b; }"),
            "complex task expression is parenthesized before awaiting");
        h.Equal("using System;\n\nConsole.WriteLine(await Pending);", Candidate("public class Sample { public Task<int> Run() => Pending; }"), "task identifier is awaited");
        h.Equal("await Holder.Pending;", Candidate("public class Sample { public Task Run() => Holder.Pending; }"), "task member access is awaited");
        h.Equal("await (Pending);", Candidate("public class Sample { public Task Run() => (Pending); }"), "parenthesized task is awaited");
        h.Equal("await new Task(() => { });", Candidate("public class Sample { public Task Run() => new Task(() => { }); }"), "task creation is awaited");
        h.Equal("using System;\n\nConsole.WriteLine(Compute());", Candidate("public class Sample { public async Task<int> Run() => Compute(); }"),
            "async expression body is not awaited again");
        h.Equal("Work();", Candidate("namespace Outside;\npublic class Sample { public void Run() => Work(); }"), "expression body namespace outside the repository is not imported");

        // Hoisted drivers for non-clean wrappers and returns.
        h.Equal("using Demo;\n\nnew Sample().Run();\n\nnamespace Demo\n{\n    public class Sample\n    {\n        public void Run() { if (true) { return; } }\n\n    }\n}", Candidate(
            "namespace Demo;\npublic class Sample\n{\n    public void Run() { if (true) { return; } }\n\n}"),
            "a clean wrapper with return statements is hoisted and file-scoped namespaces become blocks");
        h.Equal("using System;\nusing Demo;\n\nConsole.WriteLine(await Sample.RunAsync());\n\nnamespace Demo { public static class Sample { public static Task<int> RunAsync() => Task.FromResult(1); static int x; } }", Candidate(
            "namespace Demo { public static class Sample { public static Task<int> RunAsync() => Task.FromResult(1); static int x; } }"),
            "a non-clean static async value entry is hoisted with block namespaces preserved");
        h.Equal("new Sample().Run();\n\npublic class Sample : Base { public void Run() => Work(); }", Candidate("public class Sample : Base { public void Run() => Work(); }"),
            "a non-clean global expression body is hoisted without usings");
    }
}
