using System.Collections;
using System.Reflection;

internal static class ConsumerApiInvocationAnalysisTests
{
    public static void Run(DocfxTestHost h)
    {
        var r = new RoslynTestHelper(h.Assembly);
        var invType = ConsumerApiTestTarget.InvocationAnalyzerType(h);
        var symType = ConsumerApiTestTarget.SymbolsType(h);
        var candType = ConsumerApiTestTarget.CandidateType(h);
        var discType = ConsumerApiTestTarget.DiscoveryResultType(h);
        var projInfoType = ConsumerApiTestTarget.ProjectInfoType(h);
        var apiTargetType = h.Type("ApiTargetInfo");
        var apiTargetKindType = h.Type("ApiTargetKind");
        var typeKind = Enum.Parse(apiTargetKindType, "Type");

        // 1. CreateIndirectConsumerApiMatcher(null) returns null
        var nullMatcher = h.InvokeStatic(invType, "CreateIndirectConsumerApiMatcher", [null]);
        h.True(nullMatcher is null, "null session yields null indirect matcher");

        // 2. Build a real multi-project fixture with ASP.NET Core / MVC + LINQ + factories + extensions
        var tempRoot = Path.Combine(Path.GetTempPath(), "docfx-consumer-inv-unit-" + Guid.NewGuid().ToString("N"));
        var coreDir = Path.Combine(tempRoot, "src", "Demo.Inv");
        var compDir = Path.Combine(tempRoot, "src", "Demo.Inv.Ext");
        Directory.CreateDirectory(coreDir);
        Directory.CreateDirectory(compDir);
        try
        {
            var coreCsproj = Path.Combine(coreDir, "Demo.Inv.csproj");
            File.WriteAllText(coreCsproj, "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>");
            File.WriteAllText(Path.Combine(coreDir, "FilterAndWidget.cs"), """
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

            var compCsproj = Path.Combine(compDir, "Demo.Inv.Ext.csproj");
            File.WriteAllText(compCsproj, """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                  <ItemGroup><ProjectReference Include="..\Demo.Inv\Demo.Inv.csproj" /></ItemGroup>
                </Project>
                """);
            File.WriteAllText(Path.Combine(compDir, "Extensions.cs"), """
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

            var pCore = h.New(projInfoType, coreCsproj, "Demo.Inv", new List<string> { "net10.0" }, false, "Demo.Inv");
            var libList = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(projInfoType))!;
            libList.Add(pCore);
            var nsMap = (IDictionary)Activator.CreateInstance(
                typeof(Dictionary<,>).MakeGenericType(typeof(string), typeof(List<>).MakeGenericType(projInfoType)),
                StringComparer.Ordinal)!;
            var coreList = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(projInfoType))!;
            coreList.Add(pCore);
            nsMap["Demo.Inv"] = coreList;

            var session = ConsumerApiTestTarget.CreateSession(h, tempRoot, libList, nsMap, "net10.0");
            var timingTarget = h.New(apiTargetType, "Demo.Inv.TimingFilter", "Demo.Inv", typeKind, "TimingFilter", null);
            var gadgetTarget = h.New(apiTargetType, "Demo.Inv.Gadget", "Demo.Inv", typeKind, "Gadget", null);

            var timingDisc = h.InvokeInstance(session, "DiscoverForTarget", timingTarget)!;
            var gadgetDisc = h.InvokeInstance(session, "DiscoverForTarget", gadgetTarget)!;

            // CreateIndirectConsumerApiMatcher(session) positive & negative
            var matcher = (Delegate)h.InvokeStatic(invType, "CreateIndirectConsumerApiMatcher", session)!;
            var validTimingCode = """
                using Demo.Inv.Ext;
                using Microsoft.AspNetCore.Mvc;
                var opts = new MvcOptions();
                opts.Filters.AddTiming();
                """;
            h.True((bool)matcher.DynamicInvoke(timingTarget, new List<string> { validTimingCode })!, "indirect matcher accepts valid direct call");
            h.False((bool)matcher.DynamicInvoke(timingTarget, new List<string> { "System.Console.WriteLine(1);" })!, "indirect matcher rejects unrelated code");

            // Empty / whitespace / null compilation short-circuits
            HashSet<string> Match(object disc, IReadOnlyList<string> blocks, bool directOnly) =>
                (HashSet<string>)h.InvokeStatic(invType, "MatchInvokedConsumerApiCandidates", disc, blocks, directOnly)!;

            var emptyCands = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(candType))!;
            var emptyDisc = h.New(discType, "Demo.Inv.Gadget", "Gadget", "Demo.Inv", emptyCands, null);
            h.Equal(0, Match(emptyDisc, ["var x = 1;"], true).Count, "empty candidate pool returns empty");
            h.Equal(0, Match(gadgetDisc, [], true).Count, "empty codeBlocks returns empty");
            h.Equal(0, Match(gadgetDisc, ["   ", "int x = 1;"], true).Count, "whitespace and no-invocation code returns empty");

            // 3. Legitimately executed MVC AddControllers callback (lambda, local delegate, named arg, parenthesized/cast)
            var mvcLambda = """
                using Demo.Inv.Ext;
                using Microsoft.AspNetCore.Mvc;
                using Microsoft.Extensions.DependencyInjection;
                var services = new ServiceCollection();
                services.AddControllers(options => { options.Filters.AddTiming(); });
                """;
            h.Equal(1, Match(timingDisc, [mvcLambda], true).Count, "MVC AddControllers lambda callback executes AddTiming");

            var mvcNamedLocal = """
                using System;
                using Demo.Inv.Ext;
                using Microsoft.AspNetCore.Mvc;
                using Microsoft.Extensions.DependencyInjection;
                var services = new ServiceCollection();
                Action<MvcOptions> cfg = (Action<MvcOptions>)((options => { options.Filters.AddTiming(); }));
                services.AddControllers(configure: cfg);
                """;
            h.Equal(1, Match(timingDisc, [mvcNamedLocal], true).Count, "MVC AddControllers with local cast/parenthesized delegate executes AddTiming");

            // Mutated local delegate (assignment, ref/out, ref expression) must NOT be trusted
            var mutatedLocal = """
                using System;
                using Demo.Inv.Ext;
                using Microsoft.AspNetCore.Mvc;
                using Microsoft.Extensions.DependencyInjection;
                var services = new ServiceCollection();
                Action<MvcOptions> cfg = options => { options.Filters.AddTiming(); };
                cfg = _ => { };
                services.AddControllers(cfg);
                """;
            h.Equal(0, Match(timingDisc, [mutatedLocal], true).Count, "reassigned local delegate is not trusted");

            var refArgLocal = """
                using System;
                using Demo.Inv.Ext;
                using Microsoft.AspNetCore.Mvc;
                using Microsoft.Extensions.DependencyInjection;
                var services = new ServiceCollection();
                Action<MvcOptions> cfg = options => { options.Filters.AddTiming(); };
                Mutate(ref cfg);
                services.AddControllers(cfg);
                static void Mutate(ref Action<MvcOptions> a) { a = _ => { }; }
                """;
            h.Equal(0, Match(timingDisc, [refArgLocal], true).Count, "ref-passed local delegate is not trusted");

            var refExprLocal = """
                using System;
                using Demo.Inv.Ext;
                using Microsoft.AspNetCore.Mvc;
                using Microsoft.Extensions.DependencyInjection;
                var services = new ServiceCollection();
                Action<MvcOptions> cfg = options => { options.Filters.AddTiming(); };
                ref var alias = ref cfg;
                services.AddControllers(cfg);
                """;
            h.Equal(0, Match(timingDisc, [refExprLocal], true).Count, "ref-aliased local delegate is not trusted");

            // Non-local delegate (field/parameter) cannot be resolved to body
            var fieldDelegate = """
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
                """;
            h.Equal(0, Match(timingDisc, [fieldDelegate], true).Count, "field delegate is not resolved as local body");

            // 4. Materialized vs unenumerated LINQ callbacks
            var linqToArray = """
                using System;
                using System.Linq;
                using Demo.Inv;
                var names = new[] { "a" };
                var list = names.Select(n => GadgetFactory.Create(n).Name).ToArray();
                Console.WriteLine(list.Length);
                """;
            h.Equal(1, Match(gadgetDisc, [linqToArray], true).Count, "Select().ToArray() executes selector callback");

            var linqNamedToArray = """
                using System;
                using System.Linq;
                using Demo.Inv;
                var names = new[] { "a" };
                var list = Enumerable.ToArray(source: names.Select(n => GadgetFactory.Create(n).Name));
                Console.WriteLine(list.Length);
                """;
            h.Equal(1, Match(gadgetDisc, [linqNamedToArray], true).Count, "Enumerable.ToArray(source: Select(...)) executes selector");

            var linqUnenumerated = """
                using System;
                using System.Linq;
                using Demo.Inv;
                var names = new[] { "a" };
                var pending = names.Select(n => GadgetFactory.Create(n).Name);
                Console.WriteLine("ready");
                """;
            h.Equal(0, Match(gadgetDisc, [linqUnenumerated], true).Count, "unenumerated Select does not count");

            var linqCount = """
                using System;
                using System.Linq;
                using Demo.Inv;
                var names = new[] { "a" };
                Console.WriteLine(names.Select(n => GadgetFactory.Create(n).Name).Count());
                """;
            h.Equal(0, Match(gadgetDisc, [linqCount], true).Count, "Select().Count() is not recognized as materializing selector");

            // 5. Direct delegate invoke: d(), d.Invoke(), inline cast lambda, uncalled delegate
            var directInvoke = """
                using System;
                using Demo.Inv;
                Func<string> f = () => GadgetFactory.Create("x").Name;
                Console.WriteLine(f());
                Console.WriteLine(f());
                """;
            h.Equal(1, Match(gadgetDisc, [directInvoke], true).Count, "direct delegate invoke f() repeated hits delegateBodies cache");

            var normalArgDelegate = """
                using System;
                using Demo.Inv;
                Func<string> f = () => GadgetFactory.Create("x").Name;
                PassByValue(f);
                Console.WriteLine(f());
                static void PassByValue(Func<string> fn) { _ = fn; }
                """;
            h.Equal(1, Match(gadgetDisc, [normalArgDelegate], true).Count, "by-value passed local delegate still trusted when invoked");

            var dotInvoke = """
                using System;
                using Demo.Inv;
                Func<string> f = () => GadgetFactory.Create("x").Name;
                Console.WriteLine(f.Invoke());
                """;
            h.Equal(1, Match(gadgetDisc, [dotInvoke], true).Count, "delegate .Invoke()");

            var uncalledDel = """
                using System;
                using Demo.Inv;
                Func<string> f = () => GadgetFactory.Create("x").Name;
                Console.WriteLine("not called");
                """;
            h.Equal(0, Match(gadgetDisc, [uncalledDel], true).Count, "uncalled delegate not counted");

            // 6. Control flow & reachability: if(true), if(false), if(false) else, while(false), while(true),
            //    unreachable after return, local functions, unresolved local fallback, framework entry methods, library snippets
            var controlFlowGood = """
                using System;
                using Demo.Inv;
                if (true) { RunLocal(); }
                if (false) { DeadLocal(); } else { Console.WriteLine(GadgetFactory.Create("else").Name); }
                while (false) { DeadLocal(); }
                void RunLocal() { }
                void DeadLocal() { Console.WriteLine(GadgetFactory.Create("dead").Name); }
                """;
            h.Equal(1, Match(gadgetDisc, [controlFlowGood], true).Count, "reachable else branch and if(true) walked");

            var controlFlowDead = """
                using System;
                using Demo.Inv;
                while (false) { Console.WriteLine(GadgetFactory.Create("dead").Name); }
                if (false) { Console.WriteLine(GadgetFactory.Create("dead2").Name); }
                return;
                Console.WriteLine(GadgetFactory.Create("after-return").Name);
                """;
            h.Equal(0, Match(gadgetDisc, [controlFlowDead], true).Count, "dead branches and post-return excluded");

            var whileTrueReachable = """
                using System;
                using Demo.Inv;
                while (true)
                {
                    Console.WriteLine(GadgetFactory.Create("loop").Name);
                    break;
                }
                """;
            h.Equal(1, Match(gadgetDisc, [whileTrueReachable], true).Count, "while(true) body walked");

            // Non-constant if/while + element-access invocations (both resolved & unresolved)
            var dynamicFlowAndComplexInvoke = """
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
                """;
            h.Equal(1, Match(gadgetDisc, [dynamicFlowAndComplexInvoke], true).Count, "non-constant if/while and element-access calls handled");

            // CreateIndirectConsumerApiMatcher when target has no direct-eligible candidates (only related or empty)
            var noDirectTarget = h.New(apiTargetType, "Demo.Inv.IBackingService", "Demo.Inv", typeKind, "IBackingService", null);
            var unrelatedTarget = h.New(apiTargetType, "Demo.Inv.BackingOptions", "Demo.Inv", typeKind, "BackingOptions", null);
            h.False((bool)matcher.DynamicInvoke(unrelatedTarget, new List<string> { "System.Console.WriteLine(1);" })!, "matcher false when target has no direct eligible candidates");

            // Declaration as an embedded statement (CS1023). Roslyn still binds the declarator to a local symbol
            // (evidence: GetDeclaredSymbol(VariableDeclaratorSyntax) was non-null for every declarator probed,
            // including broken code), so the out-of-scope later reference resolves to no symbol and counts as a use.
            var brokenLocalDecl = """
                using System;
                using Demo.Inv;
                if (DateTime.Now.Ticks > 0)
                    var w = GadgetFactory.Create("broken");
                Console.WriteLine(w);
                """;
            h.Equal(1, Match(gadgetDisc, [brokenLocalDecl], true).Count, "embedded-statement declaration is analyzed and its later reference counts as use");

            // Unresolved local call by name fallback in CollectReachableInvocations
            var unresolvedLocalCall = """
                using System;
                using Demo.Inv;
                MissingType x = default!;
                HelperByName(x);
                static void HelperByName(int n) { Console.WriteLine(GadgetFactory.Create("by-name").Name); }
                """;
            h.Equal(1, Match(gadgetDisc, [unresolvedLocalCall], true).Count, "unresolved local method call falls back by name");

            // Library snippet (hasTopLevelOrMain == false): public method & property walked, private method & property skipped
            var librarySnippet = """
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
                """;
            h.Equal(1, Match(gadgetDisc, [librarySnippet], true).Count, "library snippet walks public property");

            var libraryPrivateOnly = """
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
                """;
            h.Equal(0, Match(gadgetDisc, [libraryPrivateOnly], true).Count, "library snippet skips private members");

            // Framework entry point inside Main-having compilation (e.g., [Fact] or InvokeAsync)
            var frameworkEntry = """
                using System;
                using Demo.Inv;
                public class Tests
                {
                    public static void Main() { }
                    [HttpGet]
                    public void Endpoint() => Console.WriteLine(GadgetFactory.Create("ep").Name);
                }
                """;
            h.Equal(1, Match(gadgetDisc, [frameworkEntry], true).Count, "framework entry method walked alongside Main");

            // 7. Related-only vs direct-only + different concrete symbol rejection
            var relatedCall = """
                using Demo.Inv.Ext;
                using Microsoft.Extensions.DependencyInjection;
                var services = new ServiceCollection();
                services.AddTiming();
                """;
            h.Equal(0, Match(timingDisc, [relatedCall], directOnly: true).Count, "related-only call excluded when directEligibleOnly=true");
            h.Equal(1, Match(timingDisc, [relatedCall], directOnly: false).Count, "related-only call matched when directEligibleOnly=false");

            // 8. CandidateSymbols branch (unambiguous overload vs competing non-candidate)
            var candidateOverloadCode = """
                using System;
                using Demo.Inv;
                object badArg = 1;
                var g = GadgetFactory.CreateOverload(badArg);
                Console.WriteLine(g);
                """;
            // Two candidate overloads in GadgetFactory -> matchingSymbols.Count == 2 -> rejected as ambiguous
            h.Equal(0, Match(gadgetDisc, [candidateOverloadCode], true).Count, "ambiguous 2-overload CandidateSymbols rejected");

            var singleCandidateCode = """
                using System;
                using Demo.Inv;
                object badArg = 1;
                var g = GadgetFactory.Create(badArg);
                Console.WriteLine(g);
                """;
            // Create(string) matches 1 arg, Create<T>() takes 0 args -> matchingSymbols has 1 candidate and no non-candidate -> matched!
            h.Equal(1, Match(gadgetDisc, [singleCandidateCode], true).Count, "single matching CandidateSymbol with compatible arity matched");

            // CandidateSymbols with receiver-style extension + competing non-candidate + wrong arg count
            var competingCandidateExt = """
                using System;
                using Demo.Inv;
                object badArg = new object();
                var g = "hi".CreateFromString(badArg);
                Console.WriteLine(g);
                """;
            h.Equal(0, Match(gadgetDisc, [competingCandidateExt], true).Count, "CandidateSymbols rejects when competing non-candidate overload exists");

            var wrongArityCandidateExt = """
                using System;
                using Demo.Inv;
                var g = "hi".CreateFromString(1, 2, 3);
                Console.WriteLine(g);
                """;
            h.Equal(0, Match(gadgetDisc, [wrongArityCandidateExt], true).Count, "CandidateSymbols rejects incompatible receiver-style arg count");

            // Assignment to existing variable (non-discard) counts as used
            var assignToVar = """
                using System;
                using Demo.Inv;
                Gadget? existing = null;
                existing = GadgetFactory.Create("assigned");
                Console.WriteLine(existing.Name);
                """;
            h.Equal(1, Match(gadgetDisc, [assignToVar], true).Count, "assignment to non-discard variable is used");

            // Framework entry point inside Main-having compilation by name (InvokeAsync)
            var frameworkByName = """
                using System;
                using Demo.Inv;
                public class MiddlewareSample
                {
                    public static void Main() { }
                    public void InvokeAsync() => Console.WriteLine(GadgetFactory.Create("mw").Name);
                }
                """;
            h.Equal(1, Match(gadgetDisc, [frameworkByName], true).Count, "framework entry method InvokeAsync walked alongside Main");
            // 9a. Static type qualifier (full & simple with namespace import, and shadowed by local type)
            var unresolvedStaticFull = """
                using System;
                using Alias = Demo.Inv;
                ExternalUnknown u = default!;
                var g = Demo.Inv.GadgetFactory.Create(u.MissingProp);
                Console.WriteLine(g);
                """;
            // Note: Demo.Inv.GadgetFactory.Create(u.MissingProp) resolves via CandidateSymbols or strict fallback; force unresolved with unknown qualifier expression
            h.Equal(1, Match(gadgetDisc, [unresolvedStaticFull], true).Count, "fully qualified factory call with unknown arg");

            // Force strict fallback (symInfo.Symbol == null && CandidateSymbols.Length == 0):
            // Calling extension on unresolved receiver type!
            var unresolvedExtOk = """
                using System;
                using Demo.Inv;
                ExternalUnknown r = default!;
                var g = r.CreateFromExt();
                Console.WriteLine(g);
                """;
            h.Equal(1, Match(gadgetDisc, [unresolvedExtOk], true).Count, "strict unresolved fallback matches unambiguous extension in imported namespace");

            var unresolvedExtStaticImport = """
                using System;
                using static Demo.Inv.GadgetFactory;
                ExternalUnknown r = default!;
                var g = r.CreateFromExt(2);
                Console.WriteLine(g);
                """;
            h.Equal(1, Match(gadgetDisc, [unresolvedExtStaticImport], true).Count, "strict unresolved fallback matches extension via using static");

            var unresolvedExtWrongArity = """
                using System;
                using Demo.Inv;
                ExternalUnknown r = default!;
                var g = r.CreateFromExt(1, 2, 3);
                Console.WriteLine(g);
                """;
            h.Equal(0, Match(gadgetDisc, [unresolvedExtWrongArity], true).Count, "strict unresolved fallback rejects wrong arity");

            var unresolvedExtTypeArgMismatch = """
                using System;
                using Demo.Inv;
                ExternalUnknown r = default!;
                var g = r.CreateFromExt<int>();
                Console.WriteLine(g);
                """;
            h.Equal(0, Match(gadgetDisc, [unresolvedExtTypeArgMismatch], true).Count, "strict unresolved fallback rejects type-arg count mismatch");

            var unresolvedExtRealReceiver = """
                using System;
                using Demo.Inv;
                int r = 5;
                var g = r.CreateFromExt();
                Console.WriteLine(g);
                """;
            h.Equal(0, Match(gadgetDisc, [unresolvedExtRealReceiver], true).Count, "strict unresolved fallback rejects contradicting non-error receiver");

            var unresolvedExtAmbiguous = """
                using System;
                using Demo.Inv;
                ExternalUnknown r = default!;
                var g = r.MakeAmbiguous();
                Console.WriteLine(g);
                """;
            h.Equal(0, Match(gadgetDisc, [unresolvedExtAmbiguous], true).Count, "strict unresolved fallback rejects multiple ambiguous matches");

            // Competing non-eligible extension with same name in scope -> rejected
            var unresolvedCompeting = """
                using Demo.Inv.Ext;
                ExternalUnknown r = default!;
                r.AddTiming();
                """;
            h.Equal(0, Match(timingDisc, [unresolvedCompeting], true).Count, "strict unresolved fallback rejects when competing non-eligible extension is in scope");

            // SimpleNameSyntax with using static (valid vs shadowed by local method) vs generic 0-arg without type args
            var simpleStaticUnresolved = """
                using System;
                using static Demo.Inv.GadgetFactory;
                ExternalUnknown u = default!;
                var g = CreateFromExt(u);
                Console.WriteLine(g);
                """;
            h.Equal(1, Match(gadgetDisc, [simpleStaticUnresolved], true).Count, "using static bare invocation matches");

            var simpleStaticShadowed = """
                using System;
                using static Demo.Inv.GadgetFactory;
                ExternalUnknown u = default!;
                var g = CreateFromExt(u);
                Console.WriteLine(g);
                static string CreateFromExt(int x) => x.ToString();
                """;
            h.Equal(0, Match(gadgetDisc, [simpleStaticShadowed], true).Count, "local method shadowing rejects bare invocation");

            // Direct unit test of TryStrictUnresolvedInvocationFallback for static qualifier, localType shadowing, generic 0-arg skip
            var fallbackComp = h.GetObj(gadgetDisc, "Compilation")!;
            var gadgetCands = ((IList)h.GetObj(gadgetDisc, "Candidates")!).Cast<object>().ToList();
            var createCands = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(candType))!;
            foreach (var c in gadgetCands.Where(x => h.Get<string>(x, "MethodName") == "Create")) createCands.Add(c);
            var allGadgetCands = (IList)h.GetObj(gadgetDisc, "Candidates")!;

            object? CallFallback(string code, HashSet<string> ns, HashSet<string> staticTypes, HashSet<string> localMethods, HashSet<string> localTypes)
            {
                var tree = r.ParseTree(code, "fb.cs");
                var root = r.GetCompilationUnitRoot(tree);
                var fbComp = r.CreateCompilation("fb", [tree]);
                var fbModel = r.GetSemanticModel(fbComp, tree);
                var inv = r.DescendantNodesOfType(root, r.InvocationExpressionSyntaxType)[0];
                return h.InvokeStatic(invType, "TryStrictUnresolvedInvocationFallback",
                    inv, fbModel, createCands, ns, staticTypes, localMethods, localTypes, allGadgetCands);
            }

            var nsSet = new HashSet<string>(StringComparer.Ordinal) { "Demo.Inv" };
            var staticSet = new HashSet<string>(StringComparer.Ordinal) { "Demo.Inv.GadgetFactory" };
            var emptySet = new HashSet<string>(StringComparer.Ordinal);

            h.True(CallFallback("var x = GadgetFactory.Create(\"a\");", nsSet, emptySet, emptySet, emptySet) is not null, "static simple qualifier matches");
            h.True(CallFallback("var x = GadgetFactory.Create(\"a\", \"b\", \"c\");", nsSet, emptySet, emptySet, emptySet) is null, "static qualifier rejects wrong arg count");
            h.True(CallFallback("var x = Demo.Inv.GadgetFactory.Create(\"a\");", emptySet, emptySet, emptySet, emptySet) is not null, "static full qualifier matches");
            h.True(CallFallback("var x = GadgetFactory.Create(\"a\");", nsSet, emptySet, emptySet, new HashSet<string>(StringComparer.Ordinal) { "GadgetFactory" }) is null, "local type shadows simple static qualifier");
            h.True(CallFallback("var x = Create();", emptySet, staticSet, emptySet, emptySet) is null, "generic 0-arg without type args rejected");
            h.True(CallFallback("var x = Create<int>();", emptySet, staticSet, emptySet, emptySet) is not null, "generic 0-arg with explicit type arg matches");
            h.True(CallFallback("var x = Create(\"a\");", emptySet, staticSet, new HashSet<string>(StringComparer.Ordinal) { "Create" }, emptySet) is null, "local method name blocks bare fallback");

            // 10. IsUnusedConsumerApiInvocation: bare statement, void lambda, _ = ..., (await ...), unused local, used local, shadowed local
            var unusedBare = "using Demo.Inv;\nGadgetFactory.Create(\"a\");";
            h.Equal(0, Match(gadgetDisc, [unusedBare], true).Count, "bare factory statement is unused");

            var unusedDiscard = "using Demo.Inv;\n_ = (await GadgetFactory.CreateAsync(\"a\"));";
            h.Equal(0, Match(gadgetDisc, [unusedDiscard], true).Count, "parenthesized awaited discard is unused");

            var unusedVoidLambda = """
                using Demo.Inv;
                using Microsoft.Extensions.DependencyInjection;
                var services = new ServiceCollection();
                services.AddControllers(_ => GadgetFactory.Create("a"));
                """;
            h.Equal(0, Match(gadgetDisc, [unusedVoidLambda], true).Count, "expression-bodied void lambda discarding factory result is unused");

            var unusedLocal = """
                using System;
                using Demo.Inv;
                var w = GadgetFactory.Create("a");
                Console.WriteLine("other");
                """;
            h.Equal(0, Match(gadgetDisc, [unusedLocal], true).Count, "unreferenced local from factory is unused");

            var shadowedUnusedLocal = """
                using System;
                using Demo.Inv;
                var w = GadgetFactory.Create("a");
                {
                    var inner = new Action(() => { int w = 1; Console.WriteLine(w); });
                    inner();
                }
                """;
            h.Equal(0, Match(gadgetDisc, [shadowedUnusedLocal], true).Count, "shadowed inner variable does not count as using outer factory local");

            var usedLocal = """
                using System;
                using Demo.Inv;
                var w = (GadgetFactory.Create("a"));
                Console.WriteLine(w.Name);
                """;
            h.Equal(1, Match(gadgetDisc, [usedLocal], true).Count, "referenced local from factory is used");

            // 11. Malformed using directives: `using ;` parses as an empty name (never a null Name for non-alias
            //     directives) and is skipped without hiding the well-formed imports that follow it.
            var incompleteUsing = """
                using ;
                using System;
                using Demo.Inv;
                var g = GadgetFactory.Create("x");
                Console.WriteLine(g.Name);
                """;
            h.Equal(1, Match(gadgetDisc, [incompleteUsing], true).Count, "incomplete using directive is ignored");

            // 12. CandidateSymbols path: bare `using static` invocation (no member-access receiver) and a
            //     receiver-style call to a static, non-extension candidate through an instance.
            var candidateBareStatic = """
                using System;
                using static Demo.Inv.GadgetFactory;
                object badArg = 1;
                var g = Create(badArg);
                Console.WriteLine(g);
                """;
            h.Equal(1, Match(gadgetDisc, [candidateBareStatic], true).Count, "bare using-static call resolves its single compatible CandidateSymbol");

            var instanceReceiverTooFewArgs = """
                using System;
                using Demo.Inv;
                var builder = new GadgetBuilder();
                var g = builder.Build();
                Console.WriteLine(g);
                """;
            h.Equal(0, Match(gadgetDisc, [instanceReceiverTooFewArgs], false).Count, "instance-receiver call to static candidate uses total-arg bounds and rejects too few args");

            var receiverExtTooFewArgs = """
                using System;
                using Demo.Inv;
                var g = "hi".CreateFromString();
                Console.WriteLine(g);
                """;
            h.Equal(0, Match(gadgetDisc, [receiverExtTooFewArgs], true).Count, "CandidateSymbols rejects receiver-style call below minimum arity");

            // 13. Delegate locals that cannot be resolved to a single trusted lambda body are not followed.
            var delegateAssignedLater = """
                using System;
                using Demo.Inv;
                Func<string> f;
                f = () => GadgetFactory.Create("x").Name;
                Console.WriteLine(f());
                """;
            h.Equal(0, Match(gadgetDisc, [delegateAssignedLater], true).Count, "delegate local without initializer is not resolved");

            var delegateFromPattern = """
                using System;
                using Demo.Inv;
                object boxed = (Func<string>)(() => GadgetFactory.Create("x").Name);
                if (boxed is Func<string> f) { Console.WriteLine(f()); }
                """;
            h.Equal(0, Match(gadgetDisc, [delegateFromPattern], true).Count, "pattern-declared delegate local is not resolved");

            var delegateFromMethodGroup = """
                using System;
                using Demo.Inv;
                Func<string> f = MakeName;
                Console.WriteLine(f());
                static string MakeName() => GadgetFactory.Create("x").Name;
                """;
            h.Equal(0, Match(gadgetDisc, [delegateFromMethodGroup], true).Count, "method-group delegate initializer is not followed");

            var delegateReadOnAssignmentRight = """
                using System;
                using Demo.Inv;
                Func<string> f = () => GadgetFactory.Create("x").Name;
                Func<string> alias;
                alias = f;
                Console.WriteLine(f());
                """;
            h.Equal(1, Match(gadgetDisc, [delegateReadOnAssignmentRight], true).Count, "reading a delegate on the right of an assignment keeps it trusted");

            // 14. Unresolved call to an overloaded helper enqueues every same-name overload.
            var unresolvedOverloadedHelper = """
                using System;
                using Demo.Inv;
                public static class Program
                {
                    public static void Main() { MissingType x = default!; Helper(x); }
                    static void Helper(int n) { }
                    static void Helper(string s) { Console.WriteLine(GadgetFactory.Create(s).Name); }
                }
                """;
            h.Equal(1, Match(gadgetDisc, [unresolvedOverloadedHelper], true).Count, "unresolved overloaded helper walks every same-name overload");

            // 15. Framework entry-point attributes alongside Main (simple, Attribute-suffixed and qualified names).
            foreach (var attribute in new[] { "Xunit.Fact", "Theory", "FactAttribute", "TheoryAttribute", "HttpPost", "HttpPut", "HttpDelete", "HttpPatch", "Route(\"x\")" })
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
                h.Equal(1, Match(gadgetDisc, [attributed], true).Count, $"[{attribute}] method is a framework entry point");
            }

            var nonEntryAttribute = """
                using System;
                using Demo.Inv;
                public class Sample
                {
                    public static void Main() { }
                    [Obsolete]
                    public void Entry() => Console.WriteLine(GadgetFactory.Create("e").Name);
                }
                """;
            h.Equal(0, Match(gadgetDisc, [nonEntryAttribute], true).Count, "non-framework attribute does not make a method an entry point");

            // 16. Local functions declared inside a method body are only walked when invoked.
            var uncalledNestedLocal = """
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
                """;
            h.Equal(0, Match(gadgetDisc, [uncalledNestedLocal], true).Count, "uncalled local function inside a method body is skipped");

            var calledNestedLocal = """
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
                """;
            h.Equal(1, Match(gadgetDisc, [calledNestedLocal], true).Count, "called local function inside a method body is walked");

            // 17. A constant but non-boolean `if` condition (invalid code) is not treated as a constant branch.
            var nonBooleanConstantIf = """
                using System;
                using Demo.Inv;
                if (1) { Console.WriteLine(GadgetFactory.Create("c").Name); }
                """;
            h.Equal(1, Match(gadgetDisc, [nonBooleanConstantIf], true).Count, "non-boolean constant if condition is walked conservatively");

            // 18. Member-access assignment target consumes the factory result.
            var memberAssignment = """
                using System;
                using Demo.Inv;
                var holder = new Holder();
                holder.Value = GadgetFactory.Create("m");
                Console.WriteLine("assigned");
                public sealed class Holder { public Gadget? Value { get; set; } }
                """;
            h.Equal(1, Match(gadgetDisc, [memberAssignment], true).Count, "assignment into a member counts as use");

            // 19. Strict unresolved fallback: competing non-eligible extension scoped only by `using static`.
            var staticScopedNoCompetitor = """
                using static Demo.Inv.Ext.FilterExt;
                ExternalUnknown r = default!;
                r.AddTiming();
                """;
            h.Equal(1, Match(timingDisc, [staticScopedNoCompetitor], true).Count, "competitor outside imported namespaces and static imports does not block match");

            var staticScopedCompetitor = """
                using static Demo.Inv.Ext.FilterExt;
                using static Demo.Inv.Ext.ServiceExt;
                ExternalUnknown r = default!;
                r.AddTiming();
                """;
            h.Equal(0, Match(timingDisc, [staticScopedCompetitor], true).Count, "competitor in scope through using static blocks match");

            // 20. Direct TryStrictUnresolvedInvocationFallback: namespace qualifier, too few args, extension scope/arity.
            IList CandidatesNamed(string methodName)
            {
                var list = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(candType))!;
                foreach (var c in gadgetCands.Where(x => h.Get<string>(x, "MethodName") == methodName)) list.Add(c);
                return list;
            }

            object? CallFallbackFor(string methodName, string code, HashSet<string> ns, HashSet<string> staticTypes)
            {
                var tree = r.ParseTree(code, "fb2.cs");
                var root = r.GetCompilationUnitRoot(tree);
                var fbComp = r.CreateCompilation("fb2", [tree], isConsole: true);
                var fbModel = r.GetSemanticModel(fbComp, tree);
                var inv = r.DescendantNodesOfType(root, r.InvocationExpressionSyntaxType)[0];
                return h.InvokeStatic(invType, "TryStrictUnresolvedInvocationFallback",
                    inv, fbModel, CandidatesNamed(methodName), ns, staticTypes, emptySet, emptySet, allGadgetCands);
            }

            // The namespace must exist in the compilation: then the qualifier binds to a namespace and has no type at all
            // (an undeclared qualifier would bind to an error type instead).
            h.True(CallFallbackFor("Create", "var x = Demo.Inv.Create(\"a\");\nnamespace Demo.Inv { public static class Marker { } }", nsSet, emptySet) is null,
                "namespace qualifier (no receiver type) is not a static type qualifier");
            h.True(CallFallbackFor("Create", "var x = GadgetFactory.Create();", nsSet, emptySet) is null, "static qualifier rejects too few args");
            h.True(CallFallbackFor("CreateFromExt", "ExternalUnknown r = default!; var x = r.CreateFromExt();", emptySet, emptySet) is null, "extension outside imported scope rejected");
            h.True(CallFallbackFor("CreateFromExt", "ExternalUnknown r = default!; var x = r.CreateFromExt();", nsSet, emptySet) is not null, "extension in imported scope matched");
            h.True(CallFallbackFor("CreateFromString", "ExternalUnknown r = default!; var x = r.CreateFromString();", nsSet, emptySet) is null, "extension below minimum receiver-call arity rejected");

            // 21. A namespace qualifier is not an extension receiver. Roslyn binds `Demo.Inv` to a namespace with no type
            // and no candidate symbols, so only the strict fallback sees the call; it must reject it.
            h.True(CallFallbackFor("CreateFromExt", "var x = Demo.Inv.CreateFromExt();\nnamespace Demo.Inv { public static class Marker { } }", nsSet, emptySet) is null,
                "namespace-qualified call is not a receiver-style extension call");
            h.True(CallFallbackFor("CreateFromExt", "var x = Demo.Inv.CreateFromExt();\nnamespace Demo.Inv { public static class Marker { } }", emptySet, new HashSet<string>(StringComparer.Ordinal) { "Demo.Inv.GadgetFactory" }) is null,
                "namespace-qualified call is rejected when the extension is in scope through using static");

            foreach (var (qualifier, label) in new[] { ("Demo.Inv", "declaring namespace"), ("global::Demo.Inv", "global-qualified namespace"), ("Demo", "parent namespace") })
            {
                var namespaceQualified = $$"""
                    using System;
                    using Demo.Inv;
                    var g = {{qualifier}}.CreateFromExt();
                    Console.WriteLine(g);
                    """;
                h.Equal(0, Match(gadgetDisc, [namespaceQualified], true).Count, $"namespace-qualified call through the {label} is not matched");
            }

            // Other typeless qualifiers share the cause: they bind to no type and are never receivers.
            foreach (var (qualifier, label) in new[] { ("null", "null literal"), ("Helper", "method group"), ("(null, 1)", "typeless tuple") })
            {
                var typelessQualified = $$"""
                    using System;
                    using Demo.Inv;
                    var g = {{qualifier}}.CreateFromExt();
                    Console.WriteLine(g);
                    static void Helper() { }
                    """;
                h.Equal(0, Match(gadgetDisc, [typelessQualified], true).Count, $"call qualified by a {label} is not matched");
            }

            // Valid static and instance invocations of the same extension remain matched.
            var staticExtensionCall = """
                using System;
                using Demo.Inv;
                ExternalUnknown r = default!;
                var g = Demo.Inv.GadgetFactory.CreateFromExt(r);
                Console.WriteLine(g);
                """;
            h.Equal(1, Match(gadgetDisc, [staticExtensionCall], true).Count, "static extension invocation through its declaring type is matched");
            var instanceExtensionCall = """
                using System;
                using Demo.Inv;
                ExternalUnknown r = default!;
                var g = r.CreateFromExt();
                Console.WriteLine(g);
                """;
            h.Equal(1, Match(gadgetDisc, [instanceExtensionCall], true).Count, "instance extension invocation on an unresolved receiver is matched");
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }
}
