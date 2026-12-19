using Codebelt.Extensions.Xunit;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Xunit;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxConsumerApiDiscovery;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxConsumerApiInvocationAnalyzer;

namespace Agentic.Tooling.Docfx.Tests;

/// <summary>
/// Multi-project repository with MVC/DI, factories, overloads and extensions for invocation analysis tests.
/// </summary>
public sealed class ConsumerApiInvocationRepository : IDisposable
{
    private readonly TempDirectory _temp = new();

    public ConsumerApiInvocationRepository()
    {
        Repo = _temp.Combine("repo");
        var coreCsproj = _temp.Write("repo/src/Demo.Inv/Demo.Inv.csproj", ConsumerApiRepositories.Sdk);
        _temp.Write("repo/src/Demo.Inv/FilterAndWidget.cs", """
                using System;
                using System.Threading.Tasks;
                using Microsoft.AspNetCore.Mvc.Filters;
                using Microsoft.Extensions.DependencyInjection;

                namespace Demo.Inv;

                public interface IBackingService { }
                public sealed class BackingOptions { }

                public sealed class TimingFilter : IFilterMetadata
                {
                    public TimingFilter(IBackingService svc) { }
                }

                public sealed class Gadget
                {
                    public Gadget(string name) => Name = name;
                    public string Name { get; }
                }

                public static class GadgetFactory
                {
                    public static Gadget Create(string name) => new Gadget(name);
                    public static Gadget Create<T>() => new Gadget(typeof(T).Name);
                    public static Gadget CreateOverload(int x) => new Gadget(x.ToString());
                    public static Gadget CreateOverload(string s) => new Gadget(s);
                    public static Task<Gadget> CreateAsync(string name) => Task.FromResult(new Gadget(name));
                    public static Gadget CreateFromExt(this UnknownReceiver r, int count = 1) => new Gadget(count.ToString());
                    public static Gadget CreateFromString(this string receiver, int count) => new Gadget($"{receiver}:{count}");
                }

                public sealed class GadgetBuilder
                {
                    public static Gadget Build(string name) => new Gadget(name);
                }

                public static class CompetingNonCandidate
                {
                    public static string CreateFromString(this string receiver, double value) => receiver;
                }

                public static class AmbiguousFactoryA
                {
                    public static Gadget MakeAmbiguous(this UnknownReceiver r) => new Gadget("a");
                }

                public static class AmbiguousFactoryB
                {
                    public static Gadget MakeAmbiguous(this UnknownReceiver r) => new Gadget("b");
                }
                """);

        _temp.Write("repo/src/Demo.Inv.Ext/Demo.Inv.Ext.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                  <ItemGroup><ProjectReference Include="..\Demo.Inv\Demo.Inv.csproj" /></ItemGroup>
                </Project>
                """);
        _temp.Write("repo/src/Demo.Inv.Ext/Extensions.cs", """
                using Demo.Inv;
                using Microsoft.AspNetCore.Mvc.Filters;
                using Microsoft.Extensions.DependencyInjection;

                namespace Demo.Inv.Ext;

                public static class FilterExt
                {
                    public static IFilterMetadata AddTiming(this FilterCollection filters) => filters.Add<TimingFilter>();
                    public static void AddTimingUnresolved(this UnknownExtReceiver r) { var _ = typeof(TimingFilter); Add<TimingFilter>(); }
                    private static void Add<T>() { }
                }

                public static class ServiceExt
                {
                    public static IServiceCollection AddTiming(this IServiceCollection services)
                    {
                        services.AddSingleton<IBackingService>();
                        return services;
                    }
                }
                """);

        var core = ConsumerApiRepositories.Project(coreCsproj, "Demo.Inv", "Demo.Inv");
        Session = new ConsumerApiDiscoverySession(Repo, [core], ConsumerApiRepositories.Namespaces(core), "net10.0");
        TimingTarget = ConsumerApiRepositories.Type("Demo.Inv.TimingFilter", "Demo.Inv", "TimingFilter");
        GadgetTarget = ConsumerApiRepositories.Type("Demo.Inv.Gadget", "Demo.Inv", "Gadget");
        UnrelatedTarget = ConsumerApiRepositories.Type("Demo.Inv.BackingOptions", "Demo.Inv", "BackingOptions");
        TimingDiscovery = Session.DiscoverForTarget(TimingTarget);
        GadgetDiscovery = Session.DiscoverForTarget(GadgetTarget);
    }

    public string Repo { get; }
    internal ConsumerApiDiscoverySession Session { get; }
    internal ApiTargetInfo TimingTarget { get; }
    internal ApiTargetInfo GadgetTarget { get; }
    internal ApiTargetInfo UnrelatedTarget { get; }
    internal TargetConsumerApiDiscovery TimingDiscovery { get; }
    internal TargetConsumerApiDiscovery GadgetDiscovery { get; }

    public void Dispose() => _temp.Dispose();
}

public class ConsumerApiInvocationAnalysisTest(ConsumerApiInvocationRepository fixture, ITestOutputHelper output)
    : Test(output), IClassFixture<ConsumerApiInvocationRepository>
{
    [Fact]
    public void CreateIndirectConsumerApiMatcher_ShouldReturnNullForNullSession()
    {
        Assert.Null(CreateIndirectConsumerApiMatcher(null));
    }

    [Fact]
    public void CreateIndirectConsumerApiMatcher_ShouldEvaluateDirectEligibility()
    {
        var matcher = CreateIndirectConsumerApiMatcher(fixture.Session);
        Assert.NotNull(matcher);

        var validTimingCode = """
            using Demo.Inv.Ext;
            using Microsoft.AspNetCore.Mvc;
            var opts = new MvcOptions();
            opts.Filters.AddTiming();
            """;
        Assert.True(matcher!(fixture.TimingTarget, [validTimingCode]));
        Assert.False(matcher(fixture.TimingTarget, ["System.Console.WriteLine(1);"]));
        Assert.False(matcher(fixture.UnrelatedTarget, ["System.Console.WriteLine(1);"]));
    }

    [Fact]
    public void MatchInvokedConsumerApiCandidates_ShouldShortCircuitEmptyInputs()
    {
        var emptyDiscovery = new TargetConsumerApiDiscovery("Demo.Inv.Gadget", "Gadget", "Demo.Inv", [], null);

        Assert.Empty(MatchInvokedConsumerApiCandidates(emptyDiscovery, ["var x = 1;"], directEligibleOnly: true));
        Assert.Empty(MatchInvokedConsumerApiCandidates(fixture.GadgetDiscovery, [], directEligibleOnly: true));
        Assert.Empty(MatchInvokedConsumerApiCandidates(fixture.GadgetDiscovery, ["   ", "int x = 1;"], directEligibleOnly: true));
    }

    public static TheoryData<string, string, bool, int, string> InvocationCases => new()
    {
        {
            "MVC AddControllers lambda callback executes AddTiming",
            "timing",
            true,
            1,
            """
            using Demo.Inv.Ext;
            using Microsoft.AspNetCore.Mvc;
            using Microsoft.Extensions.DependencyInjection;
            var services = new ServiceCollection();
            services.AddControllers(options => { options.Filters.AddTiming(); });
            """
        },
        {
            "MVC AddControllers with local cast/parenthesized delegate executes AddTiming",
            "timing",
            true,
            1,
            """
            using System;
            using Demo.Inv.Ext;
            using Microsoft.AspNetCore.Mvc;
            using Microsoft.Extensions.DependencyInjection;
            var services = new ServiceCollection();
            Action<MvcOptions> cfg = (Action<MvcOptions>)((options => { options.Filters.AddTiming(); }));
            services.AddControllers(configure: cfg);
            """
        },
        {
            "reassigned local delegate is not trusted",
            "timing",
            true,
            0,
            """
            using System;
            using Demo.Inv.Ext;
            using Microsoft.AspNetCore.Mvc;
            using Microsoft.Extensions.DependencyInjection;
            var services = new ServiceCollection();
            Action<MvcOptions> cfg = options => { options.Filters.AddTiming(); };
            cfg = _ => { };
            services.AddControllers(cfg);
            """
        },
        {
            "ref-passed local delegate is not trusted",
            "timing",
            true,
            0,
            """
            using System;
            using Demo.Inv.Ext;
            using Microsoft.AspNetCore.Mvc;
            using Microsoft.Extensions.DependencyInjection;
            var services = new ServiceCollection();
            Action<MvcOptions> cfg = options => { options.Filters.AddTiming(); };
            Mutate(ref cfg);
            services.AddControllers(cfg);
            static void Mutate(ref Action<MvcOptions> a) { a = _ => { }; }
            """
        },
        {
            "ref-aliased local delegate is not trusted",
            "timing",
            true,
            0,
            """
            using System;
            using Demo.Inv.Ext;
            using Microsoft.AspNetCore.Mvc;
            using Microsoft.Extensions.DependencyInjection;
            var services = new ServiceCollection();
            Action<MvcOptions> cfg = options => { options.Filters.AddTiming(); };
            ref var alias = ref cfg;
            services.AddControllers(cfg);
            """
        },
        {
            "field delegate is not resolved as local body",
            "timing",
            true,
            0,
            """
            using System;
            using Demo.Inv.Ext;
            using Microsoft.AspNetCore.Mvc;
            using Microsoft.Extensions.DependencyInjection;
            public static class Runner
            {
                private static Action<MvcOptions> _cfg = options => { options.Filters.AddTiming(); };
                public static void Main()
                {
                    var services = new ServiceCollection();
                    services.AddControllers(_cfg);
                }
            }
            """
        },
        {
            "Select().ToArray() executes selector callback",
            "gadget",
            true,
            1,
            """
            using System;
            using System.Linq;
            using Demo.Inv;
            var names = new[] { "a" };
            var list = names.Select(n => GadgetFactory.Create(n).Name).ToArray();
            Console.WriteLine(list.Length);
            """
        },
        {
            "Enumerable.ToArray(source: Select(...)) executes selector",
            "gadget",
            true,
            1,
            """
            using System;
            using System.Linq;
            using Demo.Inv;
            var names = new[] { "a" };
            var list = Enumerable.ToArray(source: names.Select(n => GadgetFactory.Create(n).Name));
            Console.WriteLine(list.Length);
            """
        },
        {
            "unenumerated Select does not count",
            "gadget",
            true,
            0,
            """
            using System;
            using System.Linq;
            using Demo.Inv;
            var names = new[] { "a" };
            var pending = names.Select(n => GadgetFactory.Create(n).Name);
            Console.WriteLine("ready");
            """
        },
        {
            "Select().Count() is not recognized as materializing selector",
            "gadget",
            true,
            0,
            """
            using System;
            using System.Linq;
            using Demo.Inv;
            var names = new[] { "a" };
            Console.WriteLine(names.Select(n => GadgetFactory.Create(n).Name).Count());
            """
        },
        {
            "direct delegate invoke f() repeated hits delegateBodies cache",
            "gadget",
            true,
            1,
            """
            using System;
            using Demo.Inv;
            Func<string> f = () => GadgetFactory.Create("x").Name;
            Console.WriteLine(f());
            Console.WriteLine(f());
            """
        },
        {
            "by-value passed local delegate still trusted when invoked",
            "gadget",
            true,
            1,
            """
            using System;
            using Demo.Inv;
            Func<string> f = () => GadgetFactory.Create("x").Name;
            PassByValue(f);
            Console.WriteLine(f());
            static void PassByValue(Func<string> fn) { _ = fn; }
            """
        },
        {
            "delegate .Invoke()",
            "gadget",
            true,
            1,
            """
            using System;
            using Demo.Inv;
            Func<string> f = () => GadgetFactory.Create("x").Name;
            Console.WriteLine(f.Invoke());
            """
        },
        {
            "uncalled delegate not counted",
            "gadget",
            true,
            0,
            """
            using System;
            using Demo.Inv;
            Func<string> f = () => GadgetFactory.Create("x").Name;
            Console.WriteLine("not called");
            """
        },
        {
            "reachable else branch and if(true) walked",
            "gadget",
            true,
            1,
            """
            using System;
            using Demo.Inv;
            if (true) { RunLocal(); }
            if (false) { DeadLocal(); } else { Console.WriteLine(GadgetFactory.Create("else").Name); }
            while (false) { DeadLocal(); }
            void RunLocal() { }
            void DeadLocal() { Console.WriteLine(GadgetFactory.Create("dead").Name); }
            """
        },
        {
            "dead branches and post-return excluded",
            "gadget",
            true,
            0,
            """
            using System;
            using Demo.Inv;
            while (false) { Console.WriteLine(GadgetFactory.Create("dead").Name); }
            if (false) { Console.WriteLine(GadgetFactory.Create("dead2").Name); }
            return;
            Console.WriteLine(GadgetFactory.Create("after-return").Name);
            """
        },
        {
            "while(true) body walked",
            "gadget",
            true,
            1,
            """
            using System;
            using Demo.Inv;
            while (true)
            {
                Console.WriteLine(GadgetFactory.Create("loop").Name);
                break;
            }
            """
        },
        {
            "non-constant if/while and element-access calls handled",
            "gadget",
            true,
            1,
            """
            using System;
            using Demo.Inv;
            Func<int>[] funcs = [() => 1];
            funcs[0]();
            ExternalUnknown[] unknowns = default!;
            unknowns[0]();
            if (DateTime.Now.Ticks > 0)
            {
                Console.WriteLine(GadgetFactory.Create("dyn").Name);
            }
            while (DateTime.Now.Ticks < 0)
            {
                Console.WriteLine("never");
            }
            """
        },
        {
            "embedded-statement declaration is analyzed and its later reference counts as use",
            "gadget",
            true,
            1,
            """
            using System;
            using Demo.Inv;
            if (DateTime.Now.Ticks > 0)
                var w = GadgetFactory.Create("broken");
            Console.WriteLine(w);
            """
        },
        {
            "unresolved local method call falls back by name",
            "gadget",
            true,
            1,
            """
            using System;
            using Demo.Inv;
            MissingType x = default!;
            HelperByName(x);
            static void HelperByName(int n) { Console.WriteLine(GadgetFactory.Create("by-name").Name); }
            """
        },
        {
            "library snippet walks public property",
            "gadget",
            true,
            1,
            """
            using System;
            using Demo.Inv;
            namespace Demo.Samples.Inner
            {
                public class SampleHost
                {
                    public string VisibleProp => GadgetFactory.Create("prop").Name;
                    private string PrivateProp => GadgetFactory.Create("hidden").Name;
                    public void PublicEntry() { }
                    private void PrivateHelper() { Console.WriteLine(GadgetFactory.Create("priv").Name); }
                }
            }
            """
        },
        {
            "library snippet skips private members",
            "gadget",
            true,
            0,
            """
            using System;
            using Demo.Inv;
            namespace Demo.Samples.Inner
            {
                public class SampleHost
                {
                    private string PrivateProp => GadgetFactory.Create("hidden").Name;
                    private void PrivateHelper() { Console.WriteLine(GadgetFactory.Create("priv").Name); }
                    public void PublicEntry() => Console.WriteLine("none");
                }
            }
            """
        },
        {
            "framework entry method walked alongside Main",
            "gadget",
            true,
            1,
            """
            using System;
            using Demo.Inv;
            public class Tests
            {
                public static void Main() { }
                [HttpGet]
                public void Endpoint() => Console.WriteLine(GadgetFactory.Create("ep").Name);
            }
            """
        },
        {
            "related-only call excluded when directEligibleOnly=true",
            "timing",
            true,
            0,
            """
            using Demo.Inv.Ext;
            using Microsoft.Extensions.DependencyInjection;
            var services = new ServiceCollection();
            services.AddTiming();
            """
        },
        {
            "related-only call matched when directEligibleOnly=false",
            "timing",
            false,
            1,
            """
            using Demo.Inv.Ext;
            using Microsoft.Extensions.DependencyInjection;
            var services = new ServiceCollection();
            services.AddTiming();
            """
        },
        {
            "ambiguous 2-overload CandidateSymbols rejected",
            "gadget",
            true,
            0,
            """
            using System;
            using Demo.Inv;
            object badArg = 1;
            var g = GadgetFactory.CreateOverload(badArg);
            Console.WriteLine(g);
            """
        },
        {
            "single matching CandidateSymbol with compatible arity matched",
            "gadget",
            true,
            1,
            """
            using System;
            using Demo.Inv;
            object badArg = 1;
            var g = GadgetFactory.Create(badArg);
            Console.WriteLine(g);
            """
        },
        {
            "CandidateSymbols rejects when competing non-candidate overload exists",
            "gadget",
            true,
            0,
            """
            using System;
            using Demo.Inv;
            object badArg = new object();
            var g = "hi".CreateFromString(badArg);
            Console.WriteLine(g);
            """
        },
        {
            "CandidateSymbols rejects incompatible receiver-style arg count",
            "gadget",
            true,
            0,
            """
            using System;
            using Demo.Inv;
            var g = "hi".CreateFromString(1, 2, 3);
            Console.WriteLine(g);
            """
        },
        {
            "assignment to non-discard variable is used",
            "gadget",
            true,
            1,
            """
            using System;
            using Demo.Inv;
            Gadget? existing = null;
            existing = GadgetFactory.Create("assigned");
            Console.WriteLine(existing.Name);
            """
        },
        {
            "framework entry method InvokeAsync walked alongside Main",
            "gadget",
            true,
            1,
            """
            using System;
            using Demo.Inv;
            public class MiddlewareSample
            {
                public static void Main() { }
                public void InvokeAsync() => Console.WriteLine(GadgetFactory.Create("mw").Name);
            }
            """
        },
        {
            "fully qualified factory call with unknown arg",
            "gadget",
            true,
            1,
            """
            using System;
            using Alias = Demo.Inv;
            ExternalUnknown u = default!;
            var g = Demo.Inv.GadgetFactory.Create(u.MissingProp);
            Console.WriteLine(g);
            """
        },
        {
            "strict unresolved fallback matches unambiguous extension in imported namespace",
            "gadget",
            true,
            1,
            """
            using System;
            using Demo.Inv;
            ExternalUnknown r = default!;
            var g = r.CreateFromExt();
            Console.WriteLine(g);
            """
        },
        {
            "strict unresolved fallback matches extension via using static",
            "gadget",
            true,
            1,
            """
            using System;
            using static Demo.Inv.GadgetFactory;
            ExternalUnknown r = default!;
            var g = r.CreateFromExt(2);
            Console.WriteLine(g);
            """
        },
        {
            "strict unresolved fallback rejects wrong arity",
            "gadget",
            true,
            0,
            """
            using System;
            using Demo.Inv;
            ExternalUnknown r = default!;
            var g = r.CreateFromExt(1, 2, 3);
            Console.WriteLine(g);
            """
        },
        {
            "strict unresolved fallback rejects type-arg count mismatch",
            "gadget",
            true,
            0,
            """
            using System;
            using Demo.Inv;
            ExternalUnknown r = default!;
            var g = r.CreateFromExt<int>();
            Console.WriteLine(g);
            """
        },
        {
            "strict unresolved fallback rejects contradicting non-error receiver",
            "gadget",
            true,
            0,
            """
            using System;
            using Demo.Inv;
            int r = 5;
            var g = r.CreateFromExt();
            Console.WriteLine(g);
            """
        },
        {
            "strict unresolved fallback rejects multiple ambiguous matches",
            "gadget",
            true,
            0,
            """
            using System;
            using Demo.Inv;
            ExternalUnknown r = default!;
            var g = r.MakeAmbiguous();
            Console.WriteLine(g);
            """
        },
        {
            "strict unresolved fallback rejects when competing non-eligible extension is in scope",
            "timing",
            true,
            0,
            """
            using Demo.Inv.Ext;
            ExternalUnknown r = default!;
            r.AddTiming();
            """
        },
        {
            "using static bare invocation matches",
            "gadget",
            true,
            1,
            """
            using System;
            using static Demo.Inv.GadgetFactory;
            ExternalUnknown u = default!;
            var g = CreateFromExt(u);
            Console.WriteLine(g);
            """
        },
        {
            "local method shadowing rejects bare invocation",
            "gadget",
            true,
            0,
            """
            using System;
            using static Demo.Inv.GadgetFactory;
            ExternalUnknown u = default!;
            var g = CreateFromExt(u);
            Console.WriteLine(g);
            static string CreateFromExt(int x) => x.ToString();
            """
        },
        {
            "bare factory statement is unused",
            "gadget",
            true,
            0,
            "using Demo.Inv;\nGadgetFactory.Create(\"a\");"
        },
        {
            "parenthesized awaited discard is unused",
            "gadget",
            true,
            0,
            "using Demo.Inv;\n_ = (await GadgetFactory.CreateAsync(\"a\"));"
        },
        {
            "expression-bodied void lambda discarding factory result is unused",
            "gadget",
            true,
            0,
            """
            using Demo.Inv;
            using Microsoft.Extensions.DependencyInjection;
            var services = new ServiceCollection();
            services.AddControllers(_ => GadgetFactory.Create("a"));
            """
        },
        {
            "unreferenced local from factory is unused",
            "gadget",
            true,
            0,
            """
            using System;
            using Demo.Inv;
            var w = GadgetFactory.Create("a");
            Console.WriteLine("other");
            """
        },
        {
            "shadowed inner variable does not count as using outer factory local",
            "gadget",
            true,
            0,
            """
            using System;
            using Demo.Inv;
            var w = GadgetFactory.Create("a");
            {
                var inner = new Action(() => { int w = 1; Console.WriteLine(w); });
                inner();
            }
            """
        },
        {
            "referenced local from factory is used",
            "gadget",
            true,
            1,
            """
            using System;
            using Demo.Inv;
            var w = (GadgetFactory.Create("a"));
            Console.WriteLine(w.Name);
            """
        },
        {
            "incomplete using directive is ignored",
            "gadget",
            true,
            1,
            """
            using ;
            using System;
            using Demo.Inv;
            var g = GadgetFactory.Create("x");
            Console.WriteLine(g.Name);
            """
        },
        {
            "bare using-static call resolves its single compatible CandidateSymbol",
            "gadget",
            true,
            1,
            """
            using System;
            using static Demo.Inv.GadgetFactory;
            object badArg = 1;
            var g = Create(badArg);
            Console.WriteLine(g);
            """
        },
        {
            "instance-receiver call to static candidate uses total-arg bounds and rejects too few args",
            "gadget",
            false,
            0,
            """
            using System;
            using Demo.Inv;
            var builder = new GadgetBuilder();
            var g = builder.Build();
            Console.WriteLine(g);
            """
        },
        {
            "CandidateSymbols rejects receiver-style call below minimum arity",
            "gadget",
            true,
            0,
            """
            using System;
            using Demo.Inv;
            var g = "hi".CreateFromString();
            Console.WriteLine(g);
            """
        },
        {
            "delegate local without initializer is not resolved",
            "gadget",
            true,
            0,
            """
            using System;
            using Demo.Inv;
            Func<string> f;
            f = () => GadgetFactory.Create("x").Name;
            Console.WriteLine(f());
            """
        },
        {
            "pattern-declared delegate local is not resolved",
            "gadget",
            true,
            0,
            """
            using System;
            using Demo.Inv;
            object boxed = (Func<string>)(() => GadgetFactory.Create("x").Name);
            if (boxed is Func<string> f) { Console.WriteLine(f()); }
            """
        },
        {
            "method-group delegate initializer is not followed",
            "gadget",
            true,
            0,
            """
            using System;
            using Demo.Inv;
            Func<string> f = MakeName;
            Console.WriteLine(f());
            static string MakeName() => GadgetFactory.Create("x").Name;
            """
        },
        {
            "reading a delegate on the right of an assignment keeps it trusted",
            "gadget",
            true,
            1,
            """
            using System;
            using Demo.Inv;
            Func<string> f = () => GadgetFactory.Create("x").Name;
            Func<string> alias;
            alias = f;
            Console.WriteLine(f());
            """
        },
        {
            "unresolved overloaded helper walks every same-name overload",
            "gadget",
            true,
            1,
            """
            using System;
            using Demo.Inv;
            public static class Program
            {
                public static void Main() { MissingType x = default!; Helper(x); }
                static void Helper(int n) { }
                static void Helper(string s) { Console.WriteLine(GadgetFactory.Create(s).Name); }
            }
            """
        },
        {
            "non-framework attribute does not make a method an entry point",
            "gadget",
            true,
            0,
            """
            using System;
            using Demo.Inv;
            public class Sample
            {
                public static void Main() { }
                [Obsolete]
                public void Entry() => Console.WriteLine(GadgetFactory.Create("e").Name);
            }
            """
        },
        {
            "uncalled local function inside a method body is skipped",
            "gadget",
            true,
            0,
            """
            using System;
            using Demo.Inv;
            public static class Program
            {
                public static void Main()
                {
                    void Unused() => Console.WriteLine(GadgetFactory.Create("u").Name);
                    Console.WriteLine("main");
                }
            }
            """
        },
        {
            "called local function inside a method body is walked",
            "gadget",
            true,
            1,
            """
            using System;
            using Demo.Inv;
            public static class Program
            {
                public static void Main()
                {
                    void Used() => Console.WriteLine(GadgetFactory.Create("u").Name);
                    Used();
                }
            }
            """
        },
        {
            "non-boolean constant if condition is walked conservatively",
            "gadget",
            true,
            1,
            """
            using System;
            using Demo.Inv;
            if (1) { Console.WriteLine(GadgetFactory.Create("c").Name); }
            """
        },
        {
            "assignment into a member counts as use",
            "gadget",
            true,
            1,
            """
            using System;
            using Demo.Inv;
            var holder = new Holder();
            holder.Value = GadgetFactory.Create("m");
            Console.WriteLine("assigned");
            public sealed class Holder { public Gadget? Value { get; set; } }
            """
        },
        {
            "competitor outside imported namespaces and static imports does not block match",
            "timing",
            true,
            1,
            """
            using static Demo.Inv.Ext.FilterExt;
            ExternalUnknown r = default!;
            r.AddTiming();
            """
        },
        {
            "competitor in scope through using static blocks match",
            "timing",
            true,
            0,
            """
            using static Demo.Inv.Ext.FilterExt;
            using static Demo.Inv.Ext.ServiceExt;
            ExternalUnknown r = default!;
            r.AddTiming();
            """
        },
        {
            "static extension invocation through its declaring type is matched",
            "gadget",
            true,
            1,
            """
            using System;
            using Demo.Inv;
            ExternalUnknown r = default!;
            var g = Demo.Inv.GadgetFactory.CreateFromExt(r);
            Console.WriteLine(g);
            """
        },
        {
            "instance extension invocation on an unresolved receiver is matched",
            "gadget",
            true,
            1,
            """
            using System;
            using Demo.Inv;
            ExternalUnknown r = default!;
            var g = r.CreateFromExt();
            Console.WriteLine(g);
            """
        }
    };

    [Theory]
    [MemberData(nameof(InvocationCases))]
    public void MatchInvokedConsumerApiCandidates_ShouldMatchExpectedCount(
        string description,
        string target,
        bool directOnly,
        int expectedCount,
        string code)
    {
        var discovery = target == "timing" ? fixture.TimingDiscovery : fixture.GadgetDiscovery;
        var matched = MatchInvokedConsumerApiCandidates(discovery, [code], directOnly);
        Assert.True(matched.Count == expectedCount, $"{description}: expected {expectedCount}, got {matched.Count}");
    }

    [Theory]
    [InlineData("Xunit.Fact")]
    [InlineData("Theory")]
    [InlineData("FactAttribute")]
    [InlineData("TheoryAttribute")]
    [InlineData("HttpPost")]
    [InlineData("HttpPut")]
    [InlineData("HttpDelete")]
    [InlineData("HttpPatch")]
    [InlineData("Route(\"x\")")]
    public void MatchInvokedConsumerApiCandidates_ShouldWalkFrameworkEntryPointAttribute(string attribute)
    {
        var attributed = $$"""
            using System;
            using Demo.Inv;
            public class Sample
            {
                public static void Main() { }
                [{{attribute}}]
                public void Entry() => Console.WriteLine(GadgetFactory.Create("e").Name);
            }
            """;

        Assert.Single(MatchInvokedConsumerApiCandidates(fixture.GadgetDiscovery, [attributed], directEligibleOnly: true));
    }

    [Theory]
    [InlineData("Demo.Inv")]
    [InlineData("global::Demo.Inv")]
    [InlineData("Demo")]
    public void MatchInvokedConsumerApiCandidates_ShouldRejectNamespaceQualifiedExtensionCall(string qualifier)
    {
        var namespaceQualified = $$"""
            using System;
            using Demo.Inv;
            var g = {{qualifier}}.CreateFromExt();
            Console.WriteLine(g);
            """;

        Assert.Empty(MatchInvokedConsumerApiCandidates(fixture.GadgetDiscovery, [namespaceQualified], directEligibleOnly: true));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("Helper")]
    [InlineData("(null, 1)")]
    public void MatchInvokedConsumerApiCandidates_ShouldRejectTypelessQualifiedExtensionCall(string qualifier)
    {
        var typelessQualified = $$"""
            using System;
            using Demo.Inv;
            var g = {{qualifier}}.CreateFromExt();
            Console.WriteLine(g);
            static void Helper() { }
            """;

        Assert.Empty(MatchInvokedConsumerApiCandidates(fixture.GadgetDiscovery, [typelessQualified], directEligibleOnly: true));
    }

    public static TheoryData<string, string, bool, string, string[], string[], string[], string[], bool> FallbackCases => new()
    {
        { "static simple qualifier matches", "Create", false, "var x = GadgetFactory.Create(\"a\");", ["Demo.Inv"], [], [], [], true },
        { "static qualifier rejects wrong arg count", "Create", false, "var x = GadgetFactory.Create(\"a\", \"b\", \"c\");", ["Demo.Inv"], [], [], [], false },
        { "static full qualifier matches", "Create", false, "var x = Demo.Inv.GadgetFactory.Create(\"a\");", [], [], [], [], true },
        { "local type shadows simple static qualifier", "Create", false, "var x = GadgetFactory.Create(\"a\");", ["Demo.Inv"], [], [], ["GadgetFactory"], false },
        { "generic 0-arg without type args rejected", "Create", false, "var x = Create();", [], ["Demo.Inv.GadgetFactory"], [], [], false },
        { "generic 0-arg with explicit type arg matches", "Create", false, "var x = Create<int>();", [], ["Demo.Inv.GadgetFactory"], [], [], true },
        { "local method name blocks bare fallback", "Create", false, "var x = Create(\"a\");", [], ["Demo.Inv.GadgetFactory"], ["Create"], [], false },
        { "namespace qualifier is not a static type qualifier", "Create", true, "var x = Demo.Inv.Create(\"a\");\nnamespace Demo.Inv { public static class Marker { } }", ["Demo.Inv"], [], [], [], false },
        { "static qualifier rejects too few args", "Create", true, "var x = GadgetFactory.Create();", ["Demo.Inv"], [], [], [], false },
        { "extension outside imported scope rejected", "CreateFromExt", true, "ExternalUnknown r = default!; var x = r.CreateFromExt();", [], [], [], [], false },
        { "extension in imported scope matched", "CreateFromExt", true, "ExternalUnknown r = default!; var x = r.CreateFromExt();", ["Demo.Inv"], [], [], [], true },
        { "extension below minimum receiver-call arity rejected", "CreateFromString", true, "ExternalUnknown r = default!; var x = r.CreateFromString();", ["Demo.Inv"], [], [], [], false },
        { "namespace-qualified call is not a receiver-style extension call", "CreateFromExt", true, "var x = Demo.Inv.CreateFromExt();\nnamespace Demo.Inv { public static class Marker { } }", ["Demo.Inv"], [], [], [], false },
        { "namespace-qualified call is rejected when extension is in scope through using static", "CreateFromExt", true, "var x = Demo.Inv.CreateFromExt();\nnamespace Demo.Inv { public static class Marker { } }", [], ["Demo.Inv.GadgetFactory"], [], [], false }
    };

    [Theory]
    [MemberData(nameof(FallbackCases))]
    public void TryStrictUnresolvedInvocationFallback_ShouldMatchExpectedOutcome(
        string description,
        string methodName,
        bool isConsole,
        string code,
        string[] importedNamespaces,
        string[] staticImportedTypes,
        string[] localMethods,
        string[] localTypes,
        bool expectMatch)
    {
        var tree = TestCompilation.Parse(code, "fb.cs");
        var root = tree.GetCompilationUnitRoot(TestContext.Current.CancellationToken);
        var compilation = TestCompilation.Create("fb", [tree], isConsole: isConsole);
        var model = compilation.GetSemanticModel(tree);
        var invocation = root.DescendantNodes().OfType<InvocationExpressionSyntax>().First();
        var nameCandidates = fixture.GadgetDiscovery.Candidates.Where(c => c.MethodName == methodName).ToList();

        var result = TryStrictUnresolvedInvocationFallback(
            invocation,
            model,
            nameCandidates,
            new HashSet<string>(importedNamespaces, StringComparer.Ordinal),
            new HashSet<string>(staticImportedTypes, StringComparer.Ordinal),
            new HashSet<string>(localMethods, StringComparer.Ordinal),
            new HashSet<string>(localTypes, StringComparer.Ordinal),
            fixture.GadgetDiscovery.Candidates);

        Assert.True((result is not null) == expectMatch, $"{description}: expected match={expectMatch}");
    }
}
