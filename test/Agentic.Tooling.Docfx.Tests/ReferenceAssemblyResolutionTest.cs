using System.Text.Json;
using Codebelt.Extensions.Xunit;
using Xunit;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxReferenceAssemblyResolver;

namespace Agentic.Tooling.Docfx.Tests;

/// <summary>Reference assembly resolution: pack versions, target frameworks, shared frameworks and packs, and project output, assets and deps.json.</summary>
public sealed class ReferenceAssemblyResolutionTest(ITestOutputHelper output) : Test(output)
{
    private readonly TempDirectory _temp = new();

    protected override void OnDisposeManagedResources() => _temp.Dispose();

    private static ProjectInfo Project(string path, string assemblyName, params string[] frameworks) => new(path, assemblyName, [.. frameworks], false, null);

    [Theory]
    [InlineData("10.0.5", 10, 0, 5, 1, "")]
    [InlineData("11.0.0-preview.2", 11, 0, 0, 0, "preview.2")]
    [InlineData("9", 9, 0, 0, 1, "")]
    [InlineData("x.y.z", 0, 0, 0, 1, "")]
    public void ParsePackVersionKey_ShouldOrderStableAbovePrerelease(string version, int major, int minor, int patch, int stable, string prerelease)
    {
        Assert.Equal((major, minor, patch, stable, prerelease), ParsePackVersionKey(version));
    }

    [Theory]
    [InlineData(null, false, 0, 0)]
    [InlineData("   ", false, 0, 0)]
    [InlineData("netstandard2.0", false, 0, 0)]
    [InlineData("net48", false, 0, 0)]
    [InlineData("net999999999999999.0", false, 0, 0)]
    [InlineData("net10.999999999999999", false, 0, 0)]
    [InlineData("net10.0", true, 10, 0)]
    [InlineData("net11.0-windows", true, 11, 0)]
    [InlineData("netcoreapp3.1", true, 3, 1)]
    public void TryParseDotNetMajorMinor_ShouldParseOnlyModernDotNetFrameworks(string? framework, bool expected, int major, int minor)
    {
        Assert.Equal(expected, TryParseDotNetMajorMinor(framework, out var actualMajor, out var actualMinor));
        if (expected)
        {
            Assert.Equal((major, minor), (actualMajor, actualMinor));
        }
    }

    [Fact]
    public void DistinctResolverPaths_ShouldKeepTheFirstPathOfAnAssemblyIdentity()
    {
        var first = TestCompilation.EmitLibrary(_temp.Combine("a", "Dup.dll"), "Dup", "namespace D; public class C {}");
        var second = TestCompilation.EmitLibrary(_temp.Combine("b", "Dup.dll"), "Dup", "namespace D; public class C {}");
        var corrupt = _temp.Write("corrupt.dll", "not a pe image");

        Assert.Equal([first, corrupt], DistinctResolverPaths([first, second, corrupt])); // a file without an identity is kept as is
    }

    private sealed record FakeDotnet(string Root, string HostRuntime, string NewerRuntime, string AspNet, string CoreRef, string CustomPack);

    private FakeDotnet CreateDotnet()
    {
        var root = _temp.Combine("dotnet-fake");
        string Dir(params string[] parts)
        {
            var path = Path.Combine([root, .. parts]);
            Directory.CreateDirectory(path);
            return path;
        }

        var dotnet = new FakeDotnet(root,
            Dir("shared", "Microsoft.NETCore.App", "10.0.1"),
            Dir("shared", "Microsoft.NETCore.App", "11.0.2"),
            Dir("shared", "Microsoft.AspNetCore.App", "10.0.1"),
            Dir("packs", "Microsoft.NETCore.App.Ref", "10.0.1", "ref", "net10.0"),
            Dir("packs", "Custom.Ref", "2.0.0", "ref", "net10.0"));
        Dir("shared", "Microsoft.NETCore.App", "10.0.0-preview.1");
        Dir("packs", "Microsoft.NETCore.App.Ref", "10.0.0-rc.1", "ref", "net10.0");
        Dir("packs", "Other.Ref", "1.0.0", "ref", "net8.0");
        File.WriteAllText(Path.Combine(dotnet.HostRuntime, "System.Private.CoreLib.dll"), "core10");
        File.WriteAllText(Path.Combine(dotnet.NewerRuntime, "System.Private.CoreLib.dll"), "core11");
        File.WriteAllText(Path.Combine(dotnet.AspNet, "Microsoft.AspNetCore.Http.dll"), "aspnet");
        File.WriteAllText(Path.Combine(dotnet.CoreRef, "System.Private.CoreLib.dll"), "ref-corelib-ignored");
        File.WriteAllText(Path.Combine(dotnet.CoreRef, "System.Runtime.dll"), "ref-runtime");
        File.WriteAllText(Path.Combine(dotnet.CustomPack, "Custom.dll"), "custom");
        return dotnet;
    }

    [Fact]
    public void FindBestSharedFrameworkDir_ShouldPreferTheStableRuntimeOfTheRequestedVersion()
    {
        var dotnet = CreateDotnet();

        Assert.Null(FindBestSharedFrameworkDir(dotnet.Root, "Missing.App", 10, 0));
        Assert.Equal(dotnet.HostRuntime, FindBestSharedFrameworkDir(dotnet.Root, "Microsoft.NETCore.App", 10, 0)); // 10.0.1 beats 10.0.0-preview.1
        Assert.Null(FindBestSharedFrameworkDir(dotnet.Root, "Microsoft.NETCore.App", 9, 0));
    }

    [Fact]
    public void AddDotNetRuntimeAndPackResolverPaths_ShouldAddTheTargetRuntimeAndAlwaysTheHostRuntime()
    {
        var dotnet = CreateDotnet();
        var paths = new List<string>();

        AddDotNetRuntimeAndPackResolverPaths(dotnet.HostRuntime, "net11.0", paths.Add);

        Assert.Contains(paths, p => p.StartsWith(dotnet.NewerRuntime, StringComparison.OrdinalIgnoreCase));
        Assert.Contains(paths, p => p.StartsWith(dotnet.HostRuntime, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void AddDotNetPackResolverPaths_ShouldResolveTheBaseFrameworkOfAnOsQualifiedTarget()
    {
        var dotnet = CreateDotnet();
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        AddDotNetPackResolverPaths(dotnet.HostRuntime, "net10.0-windows", paths);

        Assert.Contains(Path.Combine(dotnet.CoreRef, "System.Runtime.dll"), paths);
        Assert.DoesNotContain(Path.Combine(dotnet.CoreRef, "System.Private.CoreLib.dll"), paths); // reference packs never supply CoreLib
        Assert.Contains(Path.Combine(dotnet.CustomPack, "Custom.dll"), paths);
        Assert.Contains(Path.Combine(dotnet.AspNet, "Microsoft.AspNetCore.Http.dll"), paths);
    }

    [Fact]
    public void AddDotNetPackResolverPaths_ShouldAddNothingWithoutAFrameworkOrAnSdkRoot()
    {
        var dotnet = CreateDotnet();
        var root = Path.GetPathRoot(_temp.Path)!;
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        AddDotNetPackResolverPaths(dotnet.HostRuntime, " ", paths);
        AddDotNetPackResolverPaths(Path.Combine(root, "a"), "net10.0", paths);
        AddDotNetPackResolverPaths(Path.Combine(root, "a", "b"), "net10.0", paths);
        AddDotNetPackResolverPaths(dotnet.HostRuntime, " -windows", paths); // a blank base framework before the dash

        Assert.Empty(paths);
    }

    [Fact]
    public void AddDotNetRuntimeAndPackResolverPaths_ShouldUseOnlyAShallowRuntimeDirectoryItself()
    {
        // A depth-one directory exercises the fallback without assuming the user's home has a parent below the root.
        var shallow = new DirectoryInfo(_temp.Path);
        var twoLevelsDeep = shallow;
        while (shallow.Parent?.Parent is not null)
        {
            twoLevelsDeep = shallow;
            shallow = shallow.Parent;
        }

        foreach (var runtime in new[] { shallow, twoLevelsDeep }.DistinctBy(directory => directory.FullName))
        {
            var paths = new List<string>();
            AddDotNetRuntimeAndPackResolverPaths(runtime.FullName, "net10.0", paths.Add);

            Assert.Equal(Directory.GetFiles(runtime.FullName, "*.dll").Order(StringComparer.Ordinal), paths.Order(StringComparer.Ordinal));
        }
    }

    [Fact]
    public void Resolvers_ShouldFallBackToTheHostRuntimeWithoutPacksOrATargetRuntime()
    {
        var runtime = _temp.Combine("dotnet-bare", "shared", "Microsoft.NETCore.App", "10.0.0");
        _temp.Write("dotnet-bare/shared/Microsoft.NETCore.App/10.0.0/System.Private.CoreLib.dll", "bare");
        var noTarget = new List<string>();
        var noFramework = new List<string>();
        var packs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        AddDotNetRuntimeAndPackResolverPaths(runtime, "net9.0", noTarget.Add);
        AddDotNetRuntimeAndPackResolverPaths(runtime, null, noFramework.Add);
        AddDotNetPackResolverPaths(runtime, "netstandard2.0", packs);

        Assert.Single(noTarget);
        Assert.Single(noFramework);
        Assert.Empty(packs);
    }

    [Theory]
    [InlineData(true, "P1/bin/Release/netstandard2.0/P1.dll", "netstandard2.0")] // a declared framework
    [InlineData(true, "P1/bin/Release/net9.0/P1.dll", "net9.0")] // a segment that looks like a framework
    [InlineData(false, "P2/bin/Release/net8.0/P2.dll", "net8.0")] // an inherited framework
    [InlineData(false, "P2/out/P2.dll", null)]
    public void DetectFrameworkFromAssemblyPath_ShouldReadTheFrameworkFromTheOutputPath(bool declared, string assembly, string? expected)
    {
        var project = declared ? Project(_temp.Combine("P1", "P1.csproj"), "P1", "net10.0", "netstandard2.0") : Project(_temp.Combine("P2", "P2.csproj"), "P2");

        Assert.Equal(expected, DetectFrameworkFromAssemblyPath(project, _temp.Path, _temp.Combine(assembly.Split('/'))));
    }

    [Fact]
    public void AddProjectOutputResolverPaths_ShouldAddTheOutputOfTheFrameworkOrConfiguration()
    {
        var project = Project(_temp.Write("Lib/Lib.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />"), "Lib", "net10.0");
        var empty = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        AddProjectOutputResolverPaths(project, "Release", "net10.0", empty);
        var helper = _temp.Write("Lib/bin/Release/net10.0/Helper.dll", "dll");
        var rootHelper = _temp.Write("Lib/bin/Release/RootHelper.dll", "dll");
        var framework = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var noFramework = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        AddProjectOutputResolverPaths(project, "Release", "net10.0", framework);
        AddProjectOutputResolverPaths(project, "Release", null, noFramework);

        Assert.Empty(empty);
        Assert.Contains(helper, framework);
        Assert.Contains(rootHelper, noFramework);
    }

    [Theory]
    [InlineData("net10.0", null, true)]
    [InlineData("net10.0/win-x64", "net10.0", true)]
    [InlineData(".NETCoreApp,Version=v10.0", "net10.0", true)]
    [InlineData(".NETCoreApp,Version=v8.0", "net10.0", false)]
    [InlineData("WeirdTarget", "net10.0", false)]
    public void IsMatchingAssetsTarget_ShouldNormalizeRuntimeAndNuGetFrameworkNames(string target, string? framework, bool expected)
    {
        Assert.Equal(expected, IsMatchingAssetsTarget(target, framework));
    }

    [Theory]
    [InlineData("{}", 0)]
    [InlineData("""{"packageFolders": []}""", 0)]
    [InlineData("""{"packageFolders": {" ": {}, "C:/pkgs": {}}}""", 1)]
    public void ReadPackageFolders_ShouldReadNamedFolders(string json, int expected)
    {
        using var document = JsonDocument.Parse(json);

        Assert.Equal(expected, ReadPackageFolders(document.RootElement).Count);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("{ invalid")]
    [InlineData("""{"targets": []}""")]
    [InlineData("{}")]
    public void AddProjectAssetsResolverPaths_ShouldIgnoreAMissingOrUnusableAssetsFile(string? assets)
    {
        var project = Project(_temp.Write("Lib/Lib.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />"), "Lib", "net10.0");
        if (assets is not null)
        {
            _temp.Write("Lib/obj/project.assets.json", assets);
        }
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        AddProjectAssetsResolverPaths(project, "net10.0", paths);

        Assert.Empty(paths);
    }

    [Fact]
    public void AddProjectAssetsResolverPaths_ShouldResolvePackageCompileAndRuntimeAssemblies()
    {
        var project = Project(_temp.Write("Lib/Lib.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />"), "Lib", "net10.0");
        var packages = _temp.Combine("pkgs");
        var lower = _temp.Write("pkgs/acme.lower/1.0.0/lib/net10.0/Acme.Lower.dll", "dll");
        var empty = _temp.Combine("pkgs-empty");
        Directory.CreateDirectory(empty);
        var originalCase = _temp.Write("pkgs/Acme.Mixed/2.0.0/lib/net10.0/Mixed.dll", "dll");
        var lowercaseProbe = Path.Combine(packages, "acme.mixed", "2.0.0", "lib", "net10.0", "Mixed.dll");
        _temp.Write("Lib/obj/project.assets.json", JsonSerializer.Serialize(new
        {
            packageFolders = new Dictionary<string, object> { [empty] = new { }, [packages] = new { } },
            targets = new Dictionary<string, object>
            {
                ["net8.0"] = new Dictionary<string, object>(),
                ["net10.0"] = new Dictionary<string, object>
                {
                    ["BadNonObject/1.0.0"] = "not-an-object",
                    ["NoType/1.0.0"] = new { },
                    ["NonStringType/1.0.0"] = new { type = 42 },
                    ["ProjRef/1.0.0"] = new { type = "project", compile = new Dictionary<string, object>() },
                    ["BadGroup/1.0.0"] = new { type = "package", compile = "not-an-object" },
                    ["NoSlash"] = new { type = "package", compile = new Dictionary<string, object>() },
                    ["/1.0.0"] = new { type = "package", compile = new Dictionary<string, object>() },
                    ["Trailing/"] = new { type = "package", compile = new Dictionary<string, object>() },
                    ["Acme.Mixed/2.0.0"] = new { type = "package", compile = new Dictionary<string, object> { ["lib/net10.0/Mixed.dll"] = new { } } },
                    ["Acme.Lower/1.0.0"] = new
                    {
                        type = "package",
                        compile = new Dictionary<string, object>
                        {
                            ["lib/net10.0/readme.txt"] = new { },
                            ["lib/net10.0/_._"] = new { },
                            ["lib/net10.0/Missing.dll"] = new { },
                            ["lib/net10.0/Acme.Lower.dll"] = new { },
                        },
                        runtime = new Dictionary<string, object> { ["lib/net10.0/Acme.Lower.dll"] = new { } },
                    },
                },
            },
        }));
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        AddProjectAssetsResolverPaths(project, "net10.0", paths);

        Assert.Contains(lower, paths);
        Assert.Equal(File.Exists(lowercaseProbe) ? lowercaseProbe : originalCase, Assert.Single(paths, p => Path.GetFileName(p) == "Mixed.dll")); // the original-case directory when no lowercase one exists
        Assert.Equal(2, paths.Count); // no text files, placeholders, missing files or non-package entries
    }
}

/// <summary>deps.json and NuGet folder resolution, which read the process-wide NUGET_PACKAGES variable.</summary>
[Collection(ConsoleCollection.Name)]
public sealed class DepsJsonResolutionTest(ITestOutputHelper output) : Test(output)
{
    private readonly TempDirectory _temp = new();
    private readonly string? _nugetPackages = Environment.GetEnvironmentVariable("NUGET_PACKAGES");

    protected override void OnDisposeManagedResources()
    {
        Environment.SetEnvironmentVariable("NUGET_PACKAGES", _nugetPackages);
        _temp.Dispose();
    }

    private (ProjectInfo Project, string Assembly, string Dependency) Arrange()
    {
        var project = new ProjectInfo(_temp.Write("DepsProj/DepsProj.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />"), "DepsProj", ["net10.0"], false, null);
        var assembly = _temp.Write("DepsProj/bin/Release/net10.0/ref/DepsProj.dll", "asm");
        var dependency = _temp.Write("nuget-cache/demo.dep/2.1.0/lib/net10.0/Demo.Dep.dll", "dep");
        Environment.SetEnvironmentVariable("NUGET_PACKAGES", _temp.Combine("nuget-cache"));
        return (project, assembly, dependency);
    }

    [Fact]
    public void ResolveNuGetPackageFolders_ShouldPutNuGetPackagesFirst()
    {
        Environment.SetEnvironmentVariable("NUGET_PACKAGES", null);
        Assert.NotNull(ResolveNuGetPackageFolders());

        Arrange();

        Assert.Equal(_temp.Combine("nuget-cache"), ResolveNuGetPackageFolders()[0]);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("{ broken", "net10.0")]
    [InlineData("{}", "net10.0")]
    [InlineData("""{"targets": 123}""", "net10.0")]
    public void AddDepsJsonResolverPaths_ShouldIgnoreAMissingOrUnusableDepsFile(string? deps, string? framework)
    {
        var (project, assembly, _) = Arrange();
        if (deps is not null)
        {
            _temp.Write("DepsProj/bin/Release/net10.0/DepsProj.deps.json", deps);
        }
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        AddDepsJsonResolverPaths(project, assembly, "Release", framework, paths);

        Assert.Empty(paths);
    }

    [Theory]
    [InlineData(null)] // detected from the assembly path
    [InlineData("net10.0")]
    public void AddProjectDependencyResolverPaths_ShouldResolveDepsJsonRuntimeAssemblies(string? framework)
    {
        var (project, assembly, dependency) = Arrange();
        _temp.Write("DepsProj/bin/Release/net10.0/DepsProj.deps.json", JsonSerializer.Serialize(new
        {
            targets = new Dictionary<string, object>
            {
                [".NETCoreApp,Version=v10.0"] = new Dictionary<string, object>
                {
                    ["NonObj/1.0.0"] = "bad",
                    ["NoRuntime/1.0.0"] = new { },
                    ["BadRuntime/1.0.0"] = new { runtime = 7 },
                    ["NoSlash"] = new { runtime = new Dictionary<string, object>() },
                    ["/1.0.0"] = new { runtime = new Dictionary<string, object>() },
                    ["Trail/"] = new { runtime = new Dictionary<string, object>() },
                    ["Demo.Dep/2.1.0"] = new
                    {
                        runtime = new Dictionary<string, object>
                        {
                            ["lib/net10.0/notes.xml"] = new { },
                            ["lib/net10.0/Missing.dll"] = new { },
                            ["lib/net10.0/Demo.Dep.dll"] = new { },
                        },
                    },
                },
            },
        }));
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        AddProjectDependencyResolverPaths(project, assembly, "Release", framework, paths);

        Assert.Contains(dependency, paths);
    }
}
