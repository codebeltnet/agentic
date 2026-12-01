using System.Collections;
using System.Reflection;

internal static class ConsumerApiDiscoveryTests
{
    public static void Run(DocfxTestHost h)
    {
        var discHelpers = ConsumerApiTestTarget.DiscoveryHelpersType(h);
        var projInfoType = ConsumerApiTestTarget.ProjectInfoType(h);
        var apiTargetType = h.Type("ApiTargetInfo");
        var apiTargetKindType = h.Type("ApiTargetKind");
        var typeKind = Enum.Parse(apiTargetKindType, "Type");
        var extKind = Enum.Parse(apiTargetKindType, "ExtensionMethod");

        var tempRoot = Path.Combine(Path.GetTempPath(), "docfx-consumer-disc-unit-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            // 1. EnumerateLibraryProjectFiles: non-existent dir, skipped segments, normal csproj
            var missingRoot = Path.Combine(tempRoot, "does-not-exist");
            var missingProjs = ((IEnumerable<string>)h.InvokeStatic(discHelpers, "EnumerateLibraryProjectFiles", missingRoot)!).ToList();
            h.Equal(0, missingProjs.Count, "non-existent root yields no projects");

            var scanDir = Path.Combine(tempRoot, "scan");
            Directory.CreateDirectory(Path.Combine(scanDir, "LibA"));
            Directory.CreateDirectory(Path.Combine(scanDir, "bin"));
            Directory.CreateDirectory(Path.Combine(scanDir, "tests"));
            File.WriteAllText(Path.Combine(scanDir, "LibA", "LibA.csproj"), "<Project />");
            File.WriteAllText(Path.Combine(scanDir, "bin", "Ignored.csproj"), "<Project />");
            File.WriteAllText(Path.Combine(scanDir, "tests", "IgnoredTest.csproj"), "<Project />");
            var foundProjs = ((IEnumerable<string>)h.InvokeStatic(discHelpers, "EnumerateLibraryProjectFiles", scanDir)!).ToList();
            h.Equal(1, foundProjs.Count, "enumerates only non-skipped library csproj");

            // 2. ReadUnconditionalProjectPackability
            var packRoot = Path.Combine(tempRoot, "pack");
            var subPack = Path.Combine(packRoot, "src", "Proj");
            Directory.CreateDirectory(subPack);
            File.WriteAllText(Path.Combine(packRoot, "Directory.Build.props"), """
                <Project>
                  <PropertyGroup><IsPackable>false</IsPackable></PropertyGroup>
                  <PropertyGroup Condition="'$(A)' == '1'"><IsPackable>true</IsPackable></PropertyGroup>
                </Project>
                """);
            File.WriteAllText(Path.Combine(packRoot, "src", "Directory.Build.props"), "<Project><Broken");

            var projDefault = Path.Combine(subPack, "Default.csproj");
            File.WriteAllText(projDefault, "<Project><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>");
            h.False((bool)h.InvokeStatic(discHelpers, "ReadUnconditionalProjectPackability", projDefault, packRoot, true)!, "test project is never packable");
            h.False((bool)h.InvokeStatic(discHelpers, "ReadUnconditionalProjectPackability", projDefault, packRoot, false)!, "inherits Directory.Build.props IsPackable=false");

            var projExplicit = Path.Combine(subPack, "Explicit.csproj");
            File.WriteAllText(projExplicit, """
                <Project>
                  <PropertyGroup Condition="'$(Cfg)' == 'X'"><IsPackable>false</IsPackable></PropertyGroup>
                  <PropertyGroup><IsPackable>true</IsPackable></PropertyGroup>
                </Project>
                """);
            h.True((bool)h.InvokeStatic(discHelpers, "ReadUnconditionalProjectPackability", projExplicit, packRoot, false)!, "explicit unconditional IsPackable=true overrides inherited false");

            var projExe = Path.Combine(subPack, "Exe.csproj");
            File.WriteAllText(projExe, "<Project><PropertyGroup><OutputType>Exe</OutputType></PropertyGroup></Project>");
            h.False((bool)h.InvokeStatic(discHelpers, "ReadUnconditionalProjectPackability", projExe, packRoot, false)!, "Exe without PackAsTool is not packable");

            var projWinExe = Path.Combine(subPack, "WinExe.csproj");
            File.WriteAllText(projWinExe, "<Project><PropertyGroup><OutputType>WinExe</OutputType></PropertyGroup></Project>");
            h.False((bool)h.InvokeStatic(discHelpers, "ReadUnconditionalProjectPackability", projWinExe, packRoot, false)!, "WinExe without PackAsTool is not packable");

            var projTool = Path.Combine(subPack, "Tool.csproj");
            File.WriteAllText(projTool, "<Project><PropertyGroup><OutputType>Exe</OutputType><PackAsTool>true</PackAsTool></PropertyGroup></Project>");
            h.False((bool)h.InvokeStatic(discHelpers, "ReadUnconditionalProjectPackability", projTool, packRoot, false)!, "PackAsTool falls through to inherited false");

            var projBadXml = Path.Combine(subPack, "Bad.csproj");
            File.WriteAllText(projBadXml, "<Project><Broken");
            h.False((bool)h.InvokeStatic(discHelpers, "ReadUnconditionalProjectPackability", projBadXml, packRoot, false)!, "malformed csproj falls back to inherited");

            var cleanRoot = Path.Combine(tempRoot, "cleanpack");
            Directory.CreateDirectory(cleanRoot);
            var cleanProj = Path.Combine(cleanRoot, "Clean.csproj");
            File.WriteAllText(cleanProj, "<Project />");
            h.True((bool)h.InvokeStatic(discHelpers, "ReadUnconditionalProjectPackability", cleanProj, cleanRoot, false)!, "default packability is true");

            // 3. ReadProjectReferencePaths
            h.Equal(0, ((List<string>)h.InvokeStatic(discHelpers, "ReadProjectReferencePaths", "bare.csproj")!).Count, "no directory returns empty refs");
            var refProj = Path.Combine(cleanRoot, "Ref.csproj");
            File.WriteAllText(refProj, """
                <Project>
                  <ItemGroup>
                    <ProjectReference Include="Clean.csproj" />
                    <ProjectReference Include="Clean.csproj" />
                    <ProjectReference Include="   " />
                    <ProjectReference />
                  </ItemGroup>
                </Project>
                """);
            var parsedRefs = (List<string>)h.InvokeStatic(discHelpers, "ReadProjectReferencePaths", refProj)!;
            h.Equal(1, parsedRefs.Count, "deduplicates and skips blank ProjectReference");
            h.Equal(0, ((List<string>)h.InvokeStatic(discHelpers, "ReadProjectReferencePaths", projBadXml)!).Count, "malformed XML returns empty refs");

            // 3b. IsPathUnderDirectory edge cases (including invalid empty path catching ArgumentException)
            h.True((bool)h.InvokeStatic(discHelpers, "IsPathUnderDirectory", Path.Combine(cleanRoot, "sub", "a.cs"), cleanRoot)!, "child path is under directory");
            h.False((bool)h.InvokeStatic(discHelpers, "IsPathUnderDirectory", cleanRoot, cleanRoot)!, "same path is not strictly under directory");
            h.False((bool)h.InvokeStatic(discHelpers, "IsPathUnderDirectory", tempRoot, cleanRoot)!, "parent path is not under child directory");
            h.False((bool)h.InvokeStatic(discHelpers, "IsPathUnderDirectory", string.Empty, cleanRoot)!, "empty path returns false cleanly");

            // 4. Full ConsumerApiDiscoverySession multi-project repo:
            //    - Demo.Core (defines IMetric, MetricOptions, HelperDep, SecondaryConfig, InternalDep, CoreWidget, StaticHelper, ColorEnum)
            //    - Demo.Feature (references Demo.Core; defines FeatureService with partial declarations, base interface, generic base class,
            //      primary ctor, public ctor, private ctor, GetRequiredService/GetService with wrappers/arrays/nullables/qualified/alias-qualified/ILogger)
            //    - Demo.Companion (outside LibraryProjects; references Demo.Feature + Demo.Core; defines direct + related extension methods)
            //    - Demo.NonPackable (IsPackable=false; references Demo.Feature; must be excluded from reverse-dep candidate discovery)
            //    - Demo.TestProj (IsTestProject=true; skipped from graph)
            //    - Demo.Unrelated (no references; must never be scanned)
            //    - ext/Demo.ExternalDep (outside src/, reached via transitive ProjectReference!)
            var repo = Path.Combine(tempRoot, "repo");
            var coreDir = Path.Combine(repo, "src", "Demo.Core");
            var featDir = Path.Combine(repo, "src", "Demo.Feature");
            var compDir = Path.Combine(repo, "src", "Demo.Companion");
            var nonPackDir = Path.Combine(repo, "src", "Demo.NonPackable");
            var testProjDir = Path.Combine(repo, "src", "Demo.TestProj");
            var unrelatedDir = Path.Combine(repo, "src", "Demo.Unrelated");
            var extDepDir = Path.Combine(repo, "ext", "Demo.ExternalDep");
            foreach (var d in new[] { coreDir, featDir, compDir, nonPackDir, testProjDir, unrelatedDir, extDepDir })
            {
                Directory.CreateDirectory(d);
            }

            var extDepCsproj = Path.Combine(extDepDir, "Demo.ExternalDep.csproj");
            File.WriteAllText(extDepCsproj, "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>");
            File.WriteAllText(Path.Combine(extDepDir, "ExternalOption.cs"), """
                namespace Demo.ExternalDep;
                public sealed class ExternalOptions { public bool Enabled { get; set; } }
                """);

            var coreCsproj = Path.Combine(coreDir, "Demo.Core.csproj");
            File.WriteAllText(coreCsproj, """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                  <ItemGroup>
                    <ProjectReference Include="..\..\ext\Demo.ExternalDep\Demo.ExternalDep.csproj" />
                    <ProjectReference Include="..\Missing\Missing.csproj" />
                  </ItemGroup>
                </Project>
                """);
            File.WriteAllText(Path.Combine(coreDir, "CoreTypes.cs"), """
                using System;
                using Microsoft.Extensions.DependencyInjection;

                public sealed class GlobalOptions { public bool Flag { get; set; } }

                namespace Demo.Core
                {
                    public interface IMetric { void Record(); }
                    public sealed class MetricOptions
                    {
                        public bool Verbose { get; set; }
                        public static MetricOptions CreateDefault() => new MetricOptions();
                    }
                    public sealed class AuditSettings { public int Level { get; set; } }
                    public sealed class PolicyConfiguration { }
                    public sealed class GateConfig { }
                    public sealed class PlainService { }
                    internal sealed class InternalOnlyDep { }
                    public interface IServiceDep { }
                    public sealed class DeepOptions { }
                    public sealed class CustomGenericDep<T> { }

                    public abstract class ConfigurableBase<TOptions> where TOptions : class { }

                    public static class StaticUtility { public static int One() => 1; }
                    public enum SampleEnum { A, B }

                    public static class CoreMetricExtensions
                    {
                        public static IServiceCollection AddCoreMetric(this IServiceCollection s, Action<MetricOptions> cfg) => s;
                    }
                }
                """);
            File.WriteAllText(Path.Combine(coreDir, "UnrelatedCoreFile.cs"), "namespace Demo.Core; public sealed class NothingRelevant { public int X => 1; }");

            var featCsproj = Path.Combine(featDir, "Demo.Feature.csproj");
            File.WriteAllText(featCsproj, """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                  <ItemGroup>
                    <ProjectReference Include="..\Demo.Core\Demo.Core.csproj" />
                  </ItemGroup>
                </Project>
                """);
            File.WriteAllText(Path.Combine(featDir, "FeatureService.Part1.cs"), """
                using System;
                using System.Collections.Generic;
                using Demo.Core;
                using Demo.ExternalDep;
                using Microsoft.Extensions.DependencyInjection;
                using Microsoft.Extensions.Logging;
                using Microsoft.Extensions.Options;

                namespace Demo.Feature;

                public sealed class FeatureLocalOptions { public string Tag { get; set; } = string.Empty; }

                public partial class FeatureService(
                    IOptions<MetricOptions>? opt,
                    AuditSettings[] settings,
                    global::GlobalOptions globalOpt,
                    global::Demo.Core.PolicyConfiguration policy,
                    Demo.Core.GateConfig gate,
                    FeatureLocalOptions localOpt,
                    CustomGenericDep<int> customGen,
                    PlainService plain,
                    InternalOnlyDep hidden,
                    ILogger<FeatureService> logger,
                    ILoggerFactory loggerFactory,
                    IEnumerable<IServiceDep> deps,
                    Action<ExternalOptions> extAction,
                    string ignoredPrimitive,
                    FeatureService? selfRef)
                    : ConfigurableBase<DeepOptions>, IMetric
                {
                    public FeatureService(IOptions<MetricOptions> opt, IMetric? metric, UnknownMissingType missing)
                        : this(opt, [], new(), new(), new(), new(), new(), new(), new(), null!, null!, [], _ => { }, "", null) { }
                    private FeatureService(PlainService onlyPrivate)
                        : this(null, [], new(), new(), new(), new(), new(), onlyPrivate, new(), null!, null!, [], _ => { }, "", null) { }

                    public void Record() { }
                    public void Run(IServiceProvider sp)
                    {
                        var _a = sp.GetRequiredService<IServiceDep>();
                        var _b = sp.GetService<IOptions<MetricOptions>>();
                        var _c = sp.GetService<IEnumerable<IServiceDep>>();
                        var _d = sp.GetService<ILogger<FeatureService>>();
                        var _e = GetRequiredService<AuditSettings>();
                        var _f = sp.GetService<int, string>();
                        sp.ToString();
                    }
                    private static T GetRequiredService<T>() => default!;
                }

                public sealed class FeatureHolder
                {
                    public void NoBodyTest() { }
                }

                public interface IFeatureContract
                {
                    FeatureService AbstractCreate();
                }

                public static class FeatureLocalExtensions
                {
                    public static FeatureService CreateLocal(Action<MetricOptions> cfg) => new FeatureService(null!, null, default!);
                    private static FeatureService HiddenCreate() => new FeatureService(null!, null, default!);
                }
                """);
            File.WriteAllText(Path.Combine(featDir, "FeatureService.Part2.cs"), """
                namespace Demo.Feature;
                public partial class FeatureService
                {
                    public FeatureService SelfMethod() => this;
                }
                public class BrokenGhostHost
                {
                    public void M() { class SyntaxOnlyGhost : Demo.Core.MetricOptions { } }
                }
                """);

            var compCsproj = Path.Combine(compDir, "Demo.Companion.csproj");
            File.WriteAllText(compCsproj, """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                  <ItemGroup>
                    <ProjectReference Include="..\Demo.Feature\Demo.Feature.csproj" />
                    <ProjectReference Include="..\Demo.Core\Demo.Core.csproj" />
                  </ItemGroup>
                </Project>
                """);
            File.WriteAllText(Path.Combine(compDir, "CompanionExtensions.cs"), """
                using System;
                using Demo.Core;
                using Demo.Feature;
                using Demo.ExternalDep;
                using Microsoft.Extensions.DependencyInjection;

                namespace Demo.Companion
                {
                    namespace Sub
                    {
                        public static class FeatureBuilderExtensions
                        {
                            public static IServiceCollection AddFeature(this IServiceCollection services)
                            {
                                services.AddSingleton<FeatureService>();
                                return services;
                            }

                            // Hits MULTIPLE related symbols (IMetric + MetricOptions + ExternalOptions) with different priorities!
                            public static IServiceCollection AddMetricStack(
                                this IServiceCollection services,
                                Action<MetricOptions> setup,
                                Action<ExternalOptions>? ext = null)
                            {
                                services.AddSingleton<IMetric>();
                                return services;
                            }

                            public static IServiceCollection ConfigureDeep(this IServiceCollection services, Action<DeepOptions> cfg)
                            {
                                return services;
                            }
                        }
                    }
                }
                """);
            // Duplicate declaration in second file to cover candidatesByIdentity.ContainsKey(methodIdentity) skip for related candidates
            File.WriteAllText(Path.Combine(compDir, "CompanionExtensions.Dup.cs"), """
                using System;
                using Demo.Core;
                using Microsoft.Extensions.DependencyInjection;

                namespace Demo.Companion.Sub
                {
                    public static partial class DuplicateRelatedExtensions
                    {
                        public static IServiceCollection DupRelated(this IServiceCollection s, Action<DeepOptions> cfg) => s;
                        public static IServiceCollection DupRelated(this IServiceCollection s, Action<DeepOptions> cfg) => s;
                    }
                }
                """);

            // Non-packable reverse dependent
            var nonPackCsproj = Path.Combine(nonPackDir, "Demo.NonPackable.csproj");
            File.WriteAllText(nonPackCsproj, """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework><IsPackable>false</IsPackable></PropertyGroup>
                  <ItemGroup><ProjectReference Include="..\Demo.Feature\Demo.Feature.csproj" /></ItemGroup>
                </Project>
                """);
            File.WriteAllText(Path.Combine(nonPackDir, "InternalFeatureExt.cs"), """
                using Demo.Feature;
                using Demo.Core;
                using Microsoft.Extensions.DependencyInjection;
                namespace Demo.NonPackable;
                public static class InternalFeatureExt
                {
                    public static IServiceCollection AddInternalFeature(this IServiceCollection s) { s.AddSingleton<FeatureService>(); return s; }
                    public static IServiceCollection AddInternalMetric(this IServiceCollection s) { s.AddSingleton<IMetric>(); return s; }
                }
                """);

            // Test project inside src/ (must be skipped by graph)
            var testCsproj = Path.Combine(testProjDir, "Demo.TestProj.csproj");
            File.WriteAllText(testCsproj, """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework><IsTestProject>true</IsTestProject></PropertyGroup>
                  <ItemGroup><ProjectReference Include="..\Demo.Feature\Demo.Feature.csproj" /></ItemGroup>
                </Project>
                """);

            // Unrelated project (no references)
            var unrelatedCsproj = Path.Combine(unrelatedDir, "Demo.Unrelated.csproj");
            File.WriteAllText(unrelatedCsproj, "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>");
            File.WriteAllText(Path.Combine(unrelatedDir, "Unrelated.cs"), "namespace Demo.Unrelated; public class FeatureService { }");

            object MakeProj(string path, string asm, string? pkg = null) =>
                h.New(projInfoType, path, asm, new List<string> { "net10.0" }, false, pkg);

            var pCore = MakeProj(coreCsproj, "Demo.Core", null); // null PackageId falls back to AssemblyName
            var pFeat = MakeProj(featCsproj, "Demo.Feature", "Demo.Feature");
            var pUnrelated = MakeProj(unrelatedCsproj, "Demo.Unrelated", "Demo.Unrelated");

            var libList = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(projInfoType))!;
            libList.Add(pCore);
            libList.Add(pFeat);
            libList.Add(pUnrelated);

            var nsMap = (IDictionary)Activator.CreateInstance(
                typeof(Dictionary<,>).MakeGenericType(typeof(string), typeof(List<>).MakeGenericType(projInfoType)),
                StringComparer.Ordinal)!;
            void AddNs(string ns, params object[] projs)
            {
                var l = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(projInfoType))!;
                foreach (var p in projs) l.Add(p);
                nsMap[ns] = l;
            }
            AddNs("Demo.Core", pCore);
            AddNs("Demo.Feature", pFeat);
            AddNs("Demo.Unrelated", pUnrelated);

            var session = ConsumerApiTestTarget.CreateSession(h, repo, libList, nsMap, "net10.0");

            // 4a. FindCompanionProjects (populated once, cached on second call, unknown returns empty)
            var companions = ((IEnumerable)h.InvokeInstance(session, "FindCompanionProjects", "Demo.Companion.Sub")!).Cast<object>().ToList();
            h.Equal(1, companions.Count, "finds companion project outside LibraryProjects");
            h.Equal("Demo.Companion", h.Get<string>(companions[0], "AssemblyName"), "companion assembly name");
            var companionsCached = ((IEnumerable)h.InvokeInstance(session, "FindCompanionProjects", "Demo.Companion.Sub")!).Cast<object>().ToList();
            h.Equal(1, companionsCached.Count, "cached companion lookup");
            var noCompanions = ((IEnumerable)h.InvokeInstance(session, "FindCompanionProjects", "Demo.NoSuchNs")!).Cast<object>().ToList();
            h.Equal(0, noCompanions.Count, "unknown companion namespace returns empty");

            var samplePage = Path.Combine(repo, "Demo.Core.md");
            var sampleWorkspace = ScopeTarget.Workspace(h, repo, [pCore, pFeat, pUnrelated], [],
                new Dictionary<string, object[]> { ["Demo.Core"] = [pCore] });
            var sample = h.New("SampleFence", samplePage, 1, 1, "using Demo.Companion.Sub;\npublic class Example {}");
            var samplePlan = h.InvokeStatic(SampleValidationTests.Target(h), "ResolveSampleReferenceSet",
                sample, sampleWorkspace, "lib", false, session)!;
            h.Equal(string.Join("|", new[] { h.Get<string>(pCore, "Path"), compCsproj }.Order(StringComparer.OrdinalIgnoreCase)),
                string.Join("|", h.Get<List<string>>(samplePlan, "Items")),
                "sample references include an imported companion outside the documented namespace map");

            // 4b. DiscoverForTarget edge cases: ExtensionMethod, empty simple name, no source, static class, enum
            var extTarget = h.New(apiTargetType, "Demo.Feature.FeatureLocalExtensions.CreateLocal()", "Demo.Feature", extKind, "CreateLocal", "Demo.Feature.FeatureLocalExtensions");
            var extDisc = h.InvokeInstance(session, "DiscoverForTarget", extTarget)!;
            h.Equal(0, ((IList)h.GetObj(extDisc, "Candidates")!).Count, "non-Type target yields empty discovery");
            // Cached hit
            var extDisc2 = h.InvokeInstance(session, "DiscoverForTarget", extTarget)!;
            h.True(ReferenceEquals(extDisc, extDisc2), "DiscoverForTarget caches results by UID");

            var emptySimpleTarget = h.New(apiTargetType, "   ", "Demo.Feature", typeKind, "", null);
            h.Equal(0, ((IList)h.GetObj(h.InvokeInstance(session, "DiscoverForTarget", emptySimpleTarget)!, "Candidates")!).Count, "empty simple name yields empty");

            var missingSrcTarget = h.New(apiTargetType, "Demo.Feature.GhostType", "Demo.Feature", typeKind, "GhostType", null);
            var missingSrcDisc = h.InvokeInstance(session, "DiscoverForTarget", missingSrcTarget)!;
            h.Equal("Demo.Feature", h.Get<string>(missingSrcDisc, "OwningPackage"), "missing source preserves fallback owning package");
            h.Equal(0, ((IList)h.GetObj(missingSrcDisc, "Candidates")!).Count, "missing source yields empty candidates");

            var staticTarget = h.New(apiTargetType, "Demo.Core.StaticUtility", "Demo.Core", typeKind, "StaticUtility", null);
            h.Equal(0, ((IList)h.GetObj(h.InvokeInstance(session, "DiscoverForTarget", staticTarget)!, "Candidates")!).Count, "static class skipped");

            var enumTarget = h.New(apiTargetType, "Demo.Core.SampleEnum", "Demo.Core", typeKind, "SampleEnum", null);
            h.Equal(0, ((IList)h.GetObj(h.InvokeInstance(session, "DiscoverForTarget", enumTarget)!, "Candidates")!).Count, "enum skipped");

            // Unknown namespace (not in NamespaceProjects)
            var unknownNsTarget = h.New(apiTargetType, "Unknown.Ns.Missing", "Unknown.Ns", typeKind, "Missing", null);
            h.Equal(0, ((IList)h.GetObj(h.InvokeInstance(session, "DiscoverForTarget", unknownNsTarget)!, "Candidates")!).Count, "unknown namespace yields empty");

            // A class written inside a method body is not a local type: the parser closes the method and nests the class in
            // BrokenGhostHost, so its UID is Demo.Feature.BrokenGhostHost.SyntaxOnlyGhost. FindMatchingTypeDeclarations
            // therefore finds no declaration for Demo.Feature.SyntaxOnlyGhost and the no-source path returns no compilation.
            var ghostTarget = h.New(apiTargetType, "Demo.Feature.SyntaxOnlyGhost", "Demo.Feature", typeKind, "SyntaxOnlyGhost", null);
            var ghostDisc = h.InvokeInstance(session, "DiscoverForTarget", ghostTarget)!;
            h.Equal(0, ((IList)h.GetObj(ghostDisc, "Candidates")!).Count, "type name matching only a nested declaration yields empty");
            h.True(h.GetObj(ghostDisc, "Compilation") is null, "type name matching only a nested declaration takes the no-source path");

            // 4c. DiscoverForTarget on FeatureService (rich direct + related + companion + non-packable exclusion + unrelated isolation)
            var featTarget = h.New(apiTargetType, "Demo.Feature.FeatureService", "Demo.Feature", typeKind, "FeatureService", null);
            var featDisc = h.InvokeInstance(session, "DiscoverForTarget", featTarget)!;
            var featCands = ((IList)h.GetObj(featDisc, "Candidates")!).Cast<object>().ToList();
            var candNames = featCands.Select(c => h.Get<string>(c, "MethodName")).ToList();

            h.True(candNames.Contains("AddFeature"), "direct companion extension AddFeature discovered");
            h.True(candNames.Contains("CreateLocal"), "direct local candidate CreateLocal discovered");
            h.True(candNames.Contains("AddMetricStack"), "related multi-symbol candidate AddMetricStack discovered");
            h.True(candNames.Contains("ConfigureDeep"), "related generic-base options candidate ConfigureDeep discovered");
            h.False(candNames.Contains("AddInternalFeature"), "non-packable reverse dependent excluded for direct");
            h.False(candNames.Contains("AddInternalMetric"), "non-packable reverse dependent excluded for related");
            h.False(candNames.Contains("HiddenCreate"), "private method excluded");
            h.False(candNames.Contains("AbstractCreate"), "bodyless interface method excluded");
            h.False(candNames.Contains("SelfMethod"), "method declared on target itself excluded");

            var metricStackCand = featCands.Single(c => h.Get<string>(c, "MethodName") == "AddMetricStack");
            h.Equal("related", h.Get<string>(metricStackCand, "RelationshipScope"), "AddMetricStack is related scope");
            h.False(h.Get<bool>(metricStackCand, "IndirectUsageEligible"), "related candidate is not indirect-usage eligible");
            h.Contains(";", h.Get<string>(metricStackCand, "Evidence"), "combined evidence from multiple related symbols");

            // Repeated discovery returns identical cached object and stats stay bounded (Unrelated never inspected)
            var inspected = h.Get<HashSet<string>>(session, "ProjectsInspected");
            h.False(inspected.Contains(Path.GetFullPath(unrelatedCsproj)), "unrelated project never inspected");
            h.True(h.Get<int>(session, "TargetsAnalyzed") >= 5, "TargetsAnalyzed tracked");
            h.True(h.Get<HashSet<string>>(session, "FilesRead").Count > 0, "FilesRead tracked");
            h.True(h.Get<HashSet<string>>(session, "FilesParsed").Count > 0, "FilesParsed tracked");

            // 4d. Session without src/ directory (falls back to repoRoot) + locked unreadable file in ReadSourceCached
            var flatRepo = Path.Combine(tempRoot, "flat-repo");
            Directory.CreateDirectory(flatRepo);
            var flatCsproj = Path.Combine(flatRepo, "Flat.csproj");
            File.WriteAllText(flatCsproj, "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>");
            var lockedFile = Path.Combine(flatRepo, "Locked.cs");
            File.WriteAllText(lockedFile, "namespace Flat; public class Thing {}");
            var pFlat = MakeProj(flatCsproj, "Flat", "Flat");
            var flatLibs = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(projInfoType))!;
            flatLibs.Add(pFlat);
            var flatNs = (IDictionary)Activator.CreateInstance(
                typeof(Dictionary<,>).MakeGenericType(typeof(string), typeof(List<>).MakeGenericType(projInfoType)),
                StringComparer.Ordinal)!;
            var flatNsList = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(projInfoType))!;
            flatNsList.Add(pFlat);
            flatNs["Flat"] = flatNsList;

            var flatSession = ConsumerApiTestTarget.CreateSession(h, flatRepo, flatLibs, flatNs, null);
            var flatTarget = h.New(apiTargetType, "Flat.Thing", "Flat", typeKind, "Thing", null);
            using (var _ = new FileStream(lockedFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                var lockedDisc = h.InvokeInstance(flatSession, "DiscoverForTarget", flatTarget)!;
                h.Equal(0, ((IList)h.GetObj(lockedDisc, "Candidates")!).Count, "locked unreadable source file degrades gracefully");
            }

            // 4e. Corrupt/unreadable metadata assembly path injected via pack resolver callback is skipped cleanly
            {
                var badDllDir = Path.Combine(tempRoot, "bad-dll");
                Directory.CreateDirectory(badDllDir);
                var lockedDll = Path.Combine(badDllDir, "Microsoft.Extensions.LockedProbe.dll");
                File.WriteAllText(lockedDll, "not-a-valid-pe");
                Action<string, string?, HashSet<string>> packCallback = (_, _, paths) => paths.Add(lockedDll);

                var badDllSession = ConsumerApiTestTarget.CreateSession(h, flatRepo, flatLibs, flatNs, "net10.0", packCallback);
                using var lockDllStream = new FileStream(lockedDll, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                var res = h.InvokeInstance(badDllSession, "DiscoverForTarget", flatTarget)!;
                h.Equal("Flat.Thing", h.Get<string>(res, "Uid"), "unreadable metadata reference skipped without throwing");
            }

            // 5. EnumerateLibraryProjectFiles tolerates directories removed while the lazy scan is in progress
            //    (e.g. a concurrent clean or checkout). The iterator is driven step by step so the removal lands
            //    deterministically between the scan's filesystem calls.
            //    5a. A queued sibling directory disappears before its files are enumerated.
            var siblingRaceRoot = Path.Combine(tempRoot, "race-sibling");
            foreach (var name in new[] { "A", "B" })
            {
                Directory.CreateDirectory(Path.Combine(siblingRaceRoot, name));
                File.WriteAllText(Path.Combine(siblingRaceRoot, name, name + ".csproj"), "<Project />");
            }
            var siblingSeen = new List<string>();
            foreach (var p in (IEnumerable<string>)h.InvokeStatic(discHelpers, "EnumerateLibraryProjectFiles", siblingRaceRoot)!)
            {
                siblingSeen.Add(p);
                if (siblingSeen.Count == 1)
                {
                    var other = Path.GetFileName(Path.GetDirectoryName(p)) == "A" ? "B" : "A";
                    Directory.Delete(Path.Combine(siblingRaceRoot, other), recursive: true);
                }
            }
            h.Equal(1, siblingSeen.Count, "queued directory removed before enumeration is skipped");

            //    5b. The current directory disappears after its project files were yielded but before its
            //        subdirectories are enumerated.
            var selfRaceRoot = Path.Combine(tempRoot, "race-self");
            var vanishing = Path.Combine(selfRaceRoot, "C");
            Directory.CreateDirectory(Path.Combine(vanishing, "Nested"));
            File.WriteAllText(Path.Combine(vanishing, "C.csproj"), "<Project />");
            File.WriteAllText(Path.Combine(vanishing, "Nested", "Nested.csproj"), "<Project />");
            var selfSeen = new List<string>();
            foreach (var p in (IEnumerable<string>)h.InvokeStatic(discHelpers, "EnumerateLibraryProjectFiles", selfRaceRoot)!)
            {
                selfSeen.Add(p);
                if (selfSeen.Count == 1)
                {
                    Directory.Delete(vanishing, recursive: true);
                }
            }
            h.Equal(1, selfSeen.Count, "directory removed before its subdirectories are listed is skipped");
            h.Equal("C.csproj", Path.GetFileName(selfSeen[0]), "files yielded before removal are kept");

            // 6. A repository rooted at a filesystem root walks the Directory.Build.props chain up to and including
            //    the root (where Path.GetDirectoryName returns null) and still honours an explicit project value.
            var rootedProjDir = Path.Combine(tempRoot, "rooted");
            Directory.CreateDirectory(rootedProjDir);
            var rootedProj = Path.Combine(rootedProjDir, "Rooted.csproj");
            File.WriteAllText(rootedProj, "<Project><PropertyGroup><IsPackable>false</IsPackable></PropertyGroup></Project>");
            h.False((bool)h.InvokeStatic(discHelpers, "ReadUnconditionalProjectPackability", rootedProj, Path.GetPathRoot(rootedProj)!, false)!,
                "explicit IsPackable honoured when repository root is a filesystem root");

            // 7. Edge-case declarations in an isolated repository:
            //    - file-local target: syntactic UID matches but the symbol's metadata name is file-mangled,
            //      so semantic resolution fails in both the related-type resolver and the candidate compilation
            //    - __arglist constructor parameters have no type syntax
            //    - generic type-parameter arguments and array service-resolution arguments are not named types
            //    - a malformed base list yields a missing (empty) identifier
            var edgeRepo = Path.Combine(tempRoot, "edge-repo");
            var edgeDir = Path.Combine(edgeRepo, "src", "Demo.Edge");
            Directory.CreateDirectory(edgeDir);
            var edgeCsproj = Path.Combine(edgeDir, "Demo.Edge.csproj");
            File.WriteAllText(edgeCsproj, "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>");
            File.WriteAllText(Path.Combine(edgeDir, "Widgets.cs"), """
                using System;
                using Microsoft.Extensions.DependencyInjection;

                namespace Demo.Edge;

                public interface IHandler<T> { }
                public interface IEdgeDep { }

                public class VarArgWidget
                {
                    public VarArgWidget(__arglist) { }
                    public VarArgWidget(IEdgeDep dep, __arglist) { }
                }

                public class GenericWidget<T> : IHandler<T>
                {
                    public void Resolve(IServiceProvider sp) { var all = sp.GetRequiredService<IEdgeDep[]>(); }
                }

                public static class EdgeFactory
                {
                    public static VarArgWidget MakeVarArg(IEdgeDep dep) => new VarArgWidget(dep, __arglist());
                    public static GenericWidget<int> MakeGeneric() => new GenericWidget<int>();
                    public static BrokenBaseWidget MakeBroken() => new BrokenBaseWidget();
                }

                public static class EdgeExtensions
                {
                    public static IServiceCollection AddEdgeDep(this IServiceCollection services)
                    {
                        services.AddSingleton<IEdgeDep>();
                        return services;
                    }
                }
                """);
            File.WriteAllText(Path.Combine(edgeDir, "Broken.cs"), "namespace Demo.Edge;\npublic class BrokenBaseWidget : { }\n");
            File.WriteAllText(Path.Combine(edgeDir, "FileLocal.cs"), """
                namespace Demo.Edge;
                file sealed class HiddenWidget
                {
                    public HiddenWidget(IEdgeDep dep) { }
                    public static HiddenWidget Make(IEdgeDep dep) => new HiddenWidget(dep);
                }
                """);

            var pEdge = MakeProj(edgeCsproj, "Demo.Edge", "Demo.Edge");
            var edgeLibs = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(projInfoType))!;
            edgeLibs.Add(pEdge);
            var edgeNs = (IDictionary)Activator.CreateInstance(
                typeof(Dictionary<,>).MakeGenericType(typeof(string), typeof(List<>).MakeGenericType(projInfoType)),
                StringComparer.Ordinal)!;
            var edgeNsList = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(projInfoType))!;
            edgeNsList.Add(pEdge);
            edgeNs["Demo.Edge"] = edgeNsList;
            var edgeSession = ConsumerApiTestTarget.CreateSession(h, edgeRepo, edgeLibs, edgeNs, "net10.0");

            List<string> EdgeCandidateNames(string uid, string simpleName)
            {
                var disc = h.InvokeInstance(edgeSession, "DiscoverForTarget", h.New(apiTargetType, uid, "Demo.Edge", typeKind, simpleName, null))!;
                return ((IList)h.GetObj(disc, "Candidates")!).Cast<object>().Select(c => h.Get<string>(c, "MethodName")).ToList();
            }

            var hiddenDisc = h.InvokeInstance(edgeSession, "DiscoverForTarget", h.New(apiTargetType, "Demo.Edge.HiddenWidget", "Demo.Edge", typeKind, "HiddenWidget", null))!;
            h.Equal(0, ((IList)h.GetObj(hiddenDisc, "Candidates")!).Count, "file-local target yields no candidates");
            h.True(h.GetObj(hiddenDisc, "Compilation") is not null, "file-local target is reported as unresolved after compilation, not as missing source");
            h.Equal("Demo.Edge", h.Get<string>(hiddenDisc, "OwningPackage"), "file-local target keeps its owning package");

            var varArgCands = EdgeCandidateNames("Demo.Edge.VarArgWidget", "VarArgWidget");
            h.True(varArgCands.Contains("MakeVarArg"), "__arglist constructor target still discovers its direct factory");
            h.True(varArgCands.Contains("AddEdgeDep"), "typed parameter next to __arglist still registers its related dependency");

            var genericCands = EdgeCandidateNames("Demo.Edge.GenericWidget`1", "GenericWidget");
            h.True(genericCands.Contains("MakeGeneric"), "generic target with type-parameter base argument discovers its direct factory");
            h.False(genericCands.Contains("AddEdgeDep"), "array service-resolution argument is not registered as a related dependency");

            var brokenCands = EdgeCandidateNames("Demo.Edge.BrokenBaseWidget", "BrokenBaseWidget");
            h.True(brokenCands.Contains("MakeBroken"), "malformed base list is ignored and discovery continues");

            // 8. A host that does not publish TRUSTED_PLATFORM_ASSEMBLIES degrades to source plus SDK-pack references.
            //    The core platform assemblies are only ever supplied through TPA (SDK packs are filtered to
            //    ASP.NET Core / Microsoft.Extensions), so their presence distinguishes the two hosts.
            const string tpaKey = "TRUSTED_PLATFORM_ASSEMBLIES";
            HashSet<string> ReferenceFileNames(object discovery) =>
                ((IEnumerable)h.GetObj(h.GetObj(discovery, "Compilation")!, "References")!).Cast<object>()
                    .Select(rf => Path.GetFileName((string?)rf.GetType().GetProperty("Display")!.GetValue(rf) ?? string.Empty))
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var withTpaRefs = ReferenceFileNames(h.InvokeInstance(edgeSession, "DiscoverForTarget", h.New(apiTargetType, "Demo.Edge.VarArgWidget", "Demo.Edge", typeKind, "VarArgWidget", null))!);
            h.True(withTpaRefs.Contains("System.Private.CoreLib.dll"), "control: default host references the core library through TPA");

            var savedTpa = AppContext.GetData(tpaKey);
            try
            {
                AppContext.SetData(tpaKey, null);
                var noTpaSession = ConsumerApiTestTarget.CreateSession(h, edgeRepo, edgeLibs, edgeNs, "net10.0");
                var noTpaDisc = h.InvokeInstance(noTpaSession, "DiscoverForTarget", h.New(apiTargetType, "Demo.Edge.VarArgWidget", "Demo.Edge", typeKind, "VarArgWidget", null))!;
                var noTpaRefs = ReferenceFileNames(noTpaDisc);
                h.False(noTpaRefs.Contains("System.Private.CoreLib.dll") || noTpaRefs.Contains("System.Runtime.dll"), "no core platform assemblies are referenced without TPA");
                h.Equal("Demo.Edge.VarArgWidget", h.Get<string>(noTpaDisc, "Uid"), "discovery completes without TPA");
            }
            finally
            {
                AppContext.SetData(tpaKey, savedTpa);
            }
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }
}
