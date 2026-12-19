using Codebelt.Extensions.Xunit;
using Xunit;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxConsumerApiDiscovery;

namespace Agentic.Tooling.Docfx.Tests;

internal static class ConsumerApiRepositories
{
    public const string Sdk = "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>";

    public static ProjectInfo Project(string path, string assemblyName, string? packageId = null) => new(path, assemblyName, ["net10.0"], false, packageId);

    public static ApiTargetInfo Type(string uid, string ns, string name) => new(uid, ns, ApiTargetKind.Type, name);

    public static Dictionary<string, List<ProjectInfo>> Namespaces(params ProjectInfo[] projects) =>
        projects.ToDictionary(p => p.AssemblyName, p => new List<ProjectInfo> { p }, StringComparer.Ordinal);

    public static List<string> CandidateNames(this ConsumerApiDiscoverySession session, string uid, string ns, string name) =>
        [.. session.DiscoverForTarget(Type(uid, ns, name)).Candidates.Select(c => c.MethodName)];

    /// <summary>
    /// Edge-case declarations: a file-local target, __arglist constructors, a generic type-parameter base argument, an array
    /// service-resolution argument and a malformed base list.
    /// </summary>
    public static ProjectInfo WriteEdgeRepository(TempDirectory temp, string root)
    {
        var project = temp.Write(root + "/src/Demo.Edge/Demo.Edge.csproj", Sdk);
        temp.Write(root + "/src/Demo.Edge/Widgets.cs", """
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
        temp.Write(root + "/src/Demo.Edge/Broken.cs", "namespace Demo.Edge;\npublic class BrokenBaseWidget : { }\n");
        temp.Write(root + "/src/Demo.Edge/FileLocal.cs", """
                namespace Demo.Edge;
                file sealed class HiddenWidget
                {
                    public HiddenWidget(IEdgeDep dep) { }
                    public static HiddenWidget Make(IEdgeDep dep) => new HiddenWidget(dep);
                }

                """);
        return Project(project, "Demo.Edge", "Demo.Edge");
    }
}

/// <summary>
/// A repository whose Demo.Feature target is reached directly and through related types by a companion project outside the
/// documented projects, while a non-packable dependent, a test project and an unrelated project must never contribute.
/// </summary>
public sealed class ConsumerApiRepository : IDisposable
{
    private readonly TempDirectory _temp = new();

    public ConsumerApiRepository()
    {
        Repo = _temp.Combine("repo");
        _temp.Write("repo/ext/Demo.ExternalDep/Demo.ExternalDep.csproj", ConsumerApiRepositories.Sdk); // reached transitively from outside src/
        _temp.Write("repo/ext/Demo.ExternalDep/ExternalOption.cs", """
                namespace Demo.ExternalDep;
                public sealed class ExternalOptions { public bool Enabled { get; set; } }

                """);
        var core = _temp.Write("repo/src/Demo.Core/Demo.Core.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                  <ItemGroup>
                    <ProjectReference Include="..\..\ext\Demo.ExternalDep\Demo.ExternalDep.csproj" />
                    <ProjectReference Include="..\Missing\Missing.csproj" />
                  </ItemGroup>
                </Project>

                """);
        _temp.Write("repo/src/Demo.Core/CoreTypes.cs", """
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
        _temp.Write("repo/src/Demo.Core/UnrelatedCoreFile.cs", "namespace Demo.Core; public sealed class NothingRelevant { public int X => 1; }");
        var feature = _temp.Write("repo/src/Demo.Feature/Demo.Feature.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                  <ItemGroup>
                    <ProjectReference Include="..\Demo.Core\Demo.Core.csproj" />
                  </ItemGroup>
                </Project>

                """);
        _temp.Write("repo/src/Demo.Feature/FeatureService.Part1.cs", """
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
        _temp.Write("repo/src/Demo.Feature/FeatureService.Part2.cs", """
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
        Companion = _temp.Write("repo/src/Demo.Companion/Demo.Companion.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                  <ItemGroup>
                    <ProjectReference Include="..\Demo.Feature\Demo.Feature.csproj" />
                    <ProjectReference Include="..\Demo.Core\Demo.Core.csproj" />
                  </ItemGroup>
                </Project>

                """);
        _temp.Write("repo/src/Demo.Companion/CompanionExtensions.cs", """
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
        _temp.Write("repo/src/Demo.Companion/CompanionExtensions.Dup.cs", """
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

                """); // a duplicate related declaration
        _temp.Write("repo/src/Demo.NonPackable/Demo.NonPackable.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework><IsPackable>false</IsPackable></PropertyGroup>
                  <ItemGroup><ProjectReference Include="..\Demo.Feature\Demo.Feature.csproj" /></ItemGroup>
                </Project>

                """);
        _temp.Write("repo/src/Demo.NonPackable/InternalFeatureExt.cs", """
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
        _temp.Write("repo/src/Demo.TestProj/Demo.TestProj.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework><IsTestProject>true</IsTestProject></PropertyGroup>
                  <ItemGroup><ProjectReference Include="..\Demo.Feature\Demo.Feature.csproj" /></ItemGroup>
                </Project>

                """);
        Unrelated = _temp.Write("repo/src/Demo.Unrelated/Demo.Unrelated.csproj", ConsumerApiRepositories.Sdk);
        _temp.Write("repo/src/Demo.Unrelated/Unrelated.cs", "namespace Demo.Unrelated; public class FeatureService { }");

        Core = ConsumerApiRepositories.Project(core, "Demo.Core"); // a missing package id falls back to the assembly name
        Feature = ConsumerApiRepositories.Project(feature, "Demo.Feature", "Demo.Feature");
        UnrelatedProject = ConsumerApiRepositories.Project(Unrelated, "Demo.Unrelated", "Demo.Unrelated");
        Session = new ConsumerApiDiscoverySession(Repo, [Core, Feature, UnrelatedProject], ConsumerApiRepositories.Namespaces(Core, Feature, UnrelatedProject), "net10.0");
    }

    public string Repo { get; }

    public string Companion { get; }

    public string Unrelated { get; }

    internal ProjectInfo Core { get; }

    internal ProjectInfo Feature { get; }

    internal ProjectInfo UnrelatedProject { get; }

    /// <summary>Shared by the tests of one class, which xUnit runs one at a time.</summary>
    internal ConsumerApiDiscoverySession Session { get; }

    public void Dispose() => _temp.Dispose();
}

/// <summary>Consumer API discovery: companion projects, direct and related candidates, and the session's caches and bounds.</summary>
public sealed class ConsumerApiDiscoveryTest(ConsumerApiRepository repository, ITestOutputHelper output) : Test(output), IClassFixture<ConsumerApiRepository>
{
    private ConsumerApiDiscoverySession Session => repository.Session;

    [Fact]
    public void FindCompanionProjects_ShouldFindAProjectOutsideTheDocumentedProjects()
    {
        Assert.Equal(["Demo.Companion"], Session.FindCompanionProjects("Demo.Companion.Sub").Select(p => p.AssemblyName));
        Assert.Single(Session.FindCompanionProjects("Demo.Companion.Sub")); // cached
        Assert.Empty(Session.FindCompanionProjects("Demo.NoSuchNs"));
    }

    [Fact]
    public void ResolveSampleReferenceSet_ShouldReferenceAnImportedCompanion()
    {
        var workspace = DocfxModels.Workspace(repository.Repo, [repository.Core, repository.Feature, repository.UnrelatedProject], [],
            new Dictionary<string, ProjectInfo[]> { ["Demo.Core"] = [repository.Core] });
        var sample = new SampleFence(Path.Combine(repository.Repo, "Demo.Core.md"), 1, 1, "using Demo.Companion.Sub;\npublic class Example {}");

        var plan = DocfxSampleValidation.ResolveSampleReferenceSet(sample, workspace, "lib", false, Session);

        Assert.Equal(new[] { repository.Core.Path, repository.Companion }.Order(StringComparer.OrdinalIgnoreCase), plan.Items);
    }

    [Fact]
    public void DiscoverForTarget_ShouldCacheByUidAndSkipExtensionTargets()
    {
        var extension = new ApiTargetInfo("Demo.Feature.FeatureLocalExtensions.CreateLocal()", "Demo.Feature", ApiTargetKind.ExtensionMethod, "CreateLocal", "Demo.Feature.FeatureLocalExtensions");

        var discovery = Session.DiscoverForTarget(extension);

        Assert.Empty(discovery.Candidates);
        Assert.Same(discovery, Session.DiscoverForTarget(extension));
    }

    [Theory]
    [InlineData("   ", "Demo.Feature", "")] // an empty simple name
    [InlineData("Demo.Core.StaticUtility", "Demo.Core", "StaticUtility")] // a static class
    [InlineData("Demo.Core.SampleEnum", "Demo.Core", "SampleEnum")] // an enum
    [InlineData("Unknown.Ns.Missing", "Unknown.Ns", "Missing")] // a namespace no project declares
    public void DiscoverForTarget_ShouldFindNoCandidatesForTypesWithoutConsumers(string uid, string ns, string name)
    {
        Assert.Empty(Session.DiscoverForTarget(ConsumerApiRepositories.Type(uid, ns, name)).Candidates);
    }

    [Fact]
    public void DiscoverForTarget_ShouldKeepTheOwningPackageWithoutSource()
    {
        var discovery = Session.DiscoverForTarget(ConsumerApiRepositories.Type("Demo.Feature.GhostType", "Demo.Feature", "GhostType"));

        Assert.Equal("Demo.Feature", discovery.OwningPackage);
        Assert.Empty(discovery.Candidates);
    }

    [Fact]
    public void DiscoverForTarget_ShouldNotMatchANestedDeclarationByItsSimpleName()
    {
        // A class written inside a method body is not a local type: the parser closes the method and nests the class in
        // BrokenGhostHost, so no declaration matches Demo.Feature.SyntaxOnlyGhost and the no-source path is taken.
        var discovery = Session.DiscoverForTarget(ConsumerApiRepositories.Type("Demo.Feature.SyntaxOnlyGhost", "Demo.Feature", "SyntaxOnlyGhost"));

        Assert.Empty(discovery.Candidates);
        Assert.Null(discovery.Compilation);
    }

    [Fact]
    public void DiscoverForTarget_ShouldFindDirectAndRelatedCandidatesInPackableProjectsOnly()
    {
        var candidates = Session.DiscoverForTarget(ConsumerApiRepositories.Type("Demo.Feature.FeatureService", "Demo.Feature", "FeatureService")).Candidates;

        var names = candidates.Select(c => c.MethodName).ToList();
        Assert.Contains("AddFeature", names); // a direct companion extension
        Assert.Contains("CreateLocal", names); // a direct local factory
        Assert.Contains("AddMetricStack", names); // related through several symbols
        Assert.Contains("ConfigureDeep", names); // related through generic base options
        Assert.DoesNotContain("AddInternalFeature", names); // a non-packable dependent, direct
        Assert.DoesNotContain("AddInternalMetric", names); // a non-packable dependent, related
        Assert.DoesNotContain("HiddenCreate", names); // private
        Assert.DoesNotContain("AbstractCreate", names); // bodyless
        Assert.DoesNotContain("SelfMethod", names); // declared on the target itself
        var metricStack = candidates.Single(c => c.MethodName == "AddMetricStack");
        Assert.Equal("related", metricStack.RelationshipScope);
        Assert.False(metricStack.IndirectUsageEligible);
        Assert.Contains(";", metricStack.Evidence, StringComparison.Ordinal); // evidence combined from several related symbols
        Assert.DoesNotContain(Path.GetFullPath(repository.Unrelated), Session.ProjectsInspected);
        Assert.True(Session.TargetsAnalyzed >= 1);
        Assert.NotEmpty(Session.FilesRead);
        Assert.NotEmpty(Session.FilesParsed);
    }
}

/// <summary>Project enumeration, packability and project references, which decide which projects discovery may read.</summary>
public sealed class ConsumerApiProjectGraphTest(ITestOutputHelper output) : Test(output)
{
    private readonly TempDirectory _temp = new();

    protected override void OnDisposeManagedResources() => _temp.Dispose();

    [Fact]
    public void EnumerateLibraryProjectFiles_ShouldSkipBuildOutputAndTestDirectories()
    {
        _temp.Write("scan/LibA/LibA.csproj", "<Project />");
        _temp.Write("scan/bin/Ignored.csproj", "<Project />");
        _temp.Write("scan/tests/IgnoredTest.csproj", "<Project />");

        Assert.Empty(EnumerateLibraryProjectFiles(_temp.Combine("does-not-exist")));
        Assert.Equal(["LibA.csproj"], EnumerateLibraryProjectFiles(_temp.Combine("scan")).Select(Path.GetFileName));
    }

    [Fact]
    public void EnumerateLibraryProjectFiles_ShouldSkipAQueuedDirectoryRemovedDuringTheScan()
    {
        _temp.Write("race/A/A.csproj", "<Project />");
        _temp.Write("race/B/B.csproj", "<Project />");
        var seen = new List<string>();

        foreach (var project in EnumerateLibraryProjectFiles(_temp.Combine("race")))
        {
            seen.Add(project);
            if (seen.Count == 1)
            {
                Directory.Delete(_temp.Combine("race", Path.GetFileName(Path.GetDirectoryName(project)) == "A" ? "B" : "A"), recursive: true);
            }
        }

        Assert.Single(seen);
    }

    [Fact]
    public void EnumerateLibraryProjectFiles_ShouldKeepFilesYieldedBeforeTheirDirectoryWasRemoved()
    {
        _temp.Write("race/C/C.csproj", "<Project />");
        _temp.Write("race/C/Nested/Nested.csproj", "<Project />");
        var seen = new List<string>();

        foreach (var project in EnumerateLibraryProjectFiles(_temp.Combine("race")))
        {
            seen.Add(project);
            if (seen.Count == 1)
            {
                Directory.Delete(_temp.Combine("race", "C"), recursive: true); // before its subdirectories are listed
            }
        }

        Assert.Equal(["C.csproj"], seen.Select(Path.GetFileName));
    }

    [Theory]
    [InlineData("<Project><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>", true, false)] // a test project
    [InlineData("<Project><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>", false, false)] // inherits false
    [InlineData("""<Project><PropertyGroup Condition="'$(Cfg)' == 'X'"><IsPackable>false</IsPackable></PropertyGroup><PropertyGroup><IsPackable>true</IsPackable></PropertyGroup></Project>""", false, true)]
    [InlineData("<Project><PropertyGroup><OutputType>Exe</OutputType></PropertyGroup></Project>", false, false)]
    [InlineData("<Project><PropertyGroup><OutputType>WinExe</OutputType></PropertyGroup></Project>", false, false)]
    [InlineData("<Project><PropertyGroup><OutputType>Exe</OutputType><PackAsTool>true</PackAsTool></PropertyGroup></Project>", false, false)] // falls through to the inherited value
    [InlineData("<Project><Broken", false, false)] // a malformed project falls back to the inherited value
    public void ReadUnconditionalProjectPackability_ShouldHonourOnlyUnconditionalValues(string project, bool isTest, bool expected)
    {
        _temp.Write("pack/Directory.Build.props", """
            <Project>
              <PropertyGroup><IsPackable>false</IsPackable></PropertyGroup>
              <PropertyGroup Condition="'$(A)' == '1'"><IsPackable>true</IsPackable></PropertyGroup>
            </Project>
            """);
        _temp.Write("pack/src/Directory.Build.props", "<Project><Broken");

        Assert.Equal(expected, ReadUnconditionalProjectPackability(_temp.Write("pack/src/Proj/Project.csproj", project), _temp.Combine("pack"), isTest));
    }

    [Fact]
    public void ReadUnconditionalProjectPackability_ShouldDefaultToPackable()
    {
        Assert.True(ReadUnconditionalProjectPackability(_temp.Write("clean/Clean.csproj", "<Project />"), _temp.Combine("clean"), false));
    }

    [Fact]
    public void ReadUnconditionalProjectPackability_ShouldWalkToAFilesystemRoot()
    {
        var project = _temp.Write("rooted/Rooted.csproj", "<Project><PropertyGroup><IsPackable>false</IsPackable></PropertyGroup></Project>");

        Assert.False(ReadUnconditionalProjectPackability(project, Path.GetPathRoot(project)!, false));
    }

    [Fact]
    public void ReadProjectReferencePaths_ShouldDeduplicateAndSkipBlankReferences()
    {
        var project = _temp.Write("refs/Ref.csproj", """
            <Project>
              <ItemGroup>
                <ProjectReference Include="Clean.csproj" />
                <ProjectReference Include="Clean.csproj" />
                <ProjectReference Include="   " />
                <ProjectReference />
              </ItemGroup>
            </Project>
            """);

        Assert.Single(ReadProjectReferencePaths(project));
        Assert.Empty(ReadProjectReferencePaths("bare.csproj"));
        Assert.Empty(ReadProjectReferencePaths(_temp.Write("refs/Bad.csproj", "<Project><Broken")));
    }

    [Theory]
    [InlineData("sub/a.cs", true)]
    [InlineData("", false)] // the directory itself
    [InlineData("..", false)] // its parent
    public void IsPathUnderDirectory_ShouldRequireAStrictChild(string relative, bool expected)
    {
        var directory = _temp.Combine("dir");

        Assert.Equal(expected, IsPathUnderDirectory(Path.GetFullPath(Path.Combine(directory, relative)), directory));
        Assert.False(IsPathUnderDirectory(string.Empty, directory)); // an invalid path
    }

    [Fact]
    public void DiscoverForTarget_ShouldDegradeOnAnUnreadableSourceOrReference()
    {
        var flat = _temp.Write("flat/Flat.csproj", ConsumerApiRepositories.Sdk); // no src/ directory: the repository root is scanned
        var locked = _temp.Write("flat/Locked.cs", "namespace Flat; public class Thing {}");
        var badReference = _temp.Write("bad-dll/Microsoft.Extensions.LockedProbe.dll", "not-a-valid-pe");
        var project = ConsumerApiRepositories.Project(flat, "Flat", "Flat");
        var target = ConsumerApiRepositories.Type("Flat.Thing", "Flat", "Thing");
        var repo = _temp.Combine("flat");

        using (new FileStream(locked, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Empty(new ConsumerApiDiscoverySession(repo, [project], ConsumerApiRepositories.Namespaces(project), null).DiscoverForTarget(target).Candidates);
        }

        using (new FileStream(badReference, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var session = new ConsumerApiDiscoverySession(repo, [project], ConsumerApiRepositories.Namespaces(project), "net10.0", (_, _, paths) => paths.Add(badReference));
            Assert.Equal("Flat.Thing", session.DiscoverForTarget(target).Uid);
        }
    }

    [Fact]
    public void DiscoverForTarget_ShouldToleratePeculiarDeclarations()
    {
        var edge = ConsumerApiRepositories.WriteEdgeRepository(_temp, "edge");
        var session = new ConsumerApiDiscoverySession(_temp.Combine("edge"), [edge], ConsumerApiRepositories.Namespaces(edge), "net10.0");

        var hidden = session.DiscoverForTarget(ConsumerApiRepositories.Type("Demo.Edge.HiddenWidget", "Demo.Edge", "HiddenWidget"));
        Assert.Empty(hidden.Candidates); // file-local: the syntactic UID matches but the metadata name is file-mangled
        Assert.NotNull(hidden.Compilation); // unresolved after compilation, not missing source
        Assert.Equal("Demo.Edge", hidden.OwningPackage);

        var varArg = session.CandidateNames("Demo.Edge.VarArgWidget", "Demo.Edge", "VarArgWidget");
        Assert.Contains("MakeVarArg", varArg);
        Assert.Contains("AddEdgeDep", varArg); // a typed parameter beside __arglist still registers its dependency

        var generic = session.CandidateNames("Demo.Edge.GenericWidget`1", "Demo.Edge", "GenericWidget");
        Assert.Contains("MakeGeneric", generic);
        Assert.DoesNotContain("AddEdgeDep", generic); // an array service-resolution argument is not a related dependency

        Assert.Contains("MakeBroken", session.CandidateNames("Demo.Edge.BrokenBaseWidget", "Demo.Edge", "BrokenBaseWidget")); // a malformed base list is ignored
    }
}

/// <summary>A host without TRUSTED_PLATFORM_ASSEMBLIES degrades to source plus SDK-pack references.</summary>
[Collection(ConsoleCollection.Name)] // changes process-wide AppContext data
public sealed class ConsumerApiTrustedPlatformTest(ITestOutputHelper output) : Test(output)
{
    private const string Key = "TRUSTED_PLATFORM_ASSEMBLIES";

    [Fact]
    public void DiscoverForTarget_ShouldCompleteWithoutTrustedPlatformAssemblies()
    {
        using var temp = new TempDirectory();
        var edge = ConsumerApiRepositories.WriteEdgeRepository(temp, "edge");
        var target = ConsumerApiRepositories.Type("Demo.Edge.VarArgWidget", "Demo.Edge", "VarArgWidget");
        ConsumerApiDiscoverySession Session() => new(temp.Combine("edge"), [edge], ConsumerApiRepositories.Namespaces(edge), "net10.0");
        // Core platform assemblies only ever come from TPA (SDK packs are filtered to ASP.NET Core and Microsoft.Extensions).
        static HashSet<string> References(TargetConsumerApiDiscovery discovery) =>
            discovery.Compilation!.References.Select(r => Path.GetFileName(r.Display ?? string.Empty)).ToHashSet(StringComparer.OrdinalIgnoreCase);

        Assert.Contains("System.Private.CoreLib.dll", References(Session().DiscoverForTarget(target)));

        var saved = AppContext.GetData(Key);
        try
        {
            AppContext.SetData(Key, null);
            var discovery = Session().DiscoverForTarget(target);

            var references = References(discovery);
            Assert.DoesNotContain("System.Private.CoreLib.dll", references);
            Assert.DoesNotContain("System.Runtime.dll", references);
            Assert.Equal("Demo.Edge.VarArgWidget", discovery.Uid);
        }
        finally
        {
            AppContext.SetData(Key, saved);
        }
    }
}
