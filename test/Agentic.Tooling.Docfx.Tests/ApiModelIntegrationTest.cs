using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Docfx.Tests;

/// <summary>
/// Real-SDK integration tests: <see cref="DocfxApiModelDiscovery.BuildDocfxProjects"/> (empty list, multi-TFM build
/// with and without strong-name signing flag, and real compiler failure) feeding into <see cref="DocfxApiModelDiscovery.DiscoverApi"/>.
/// </summary>
public sealed class ApiModelIntegrationTest(ITestOutputHelper output) : Test(output)
{
    private readonly TempDirectory _temp = new();

    protected override void OnDisposeManagedResources()
    {
        _temp.Dispose();
        base.OnDisposeManagedResources();
    }

    private static DocfxProcessRunner BuildRunner()
    {
        Assert.True(DocfxCliOptions.TryParse(["--build-api-model", "--quiet"], out var options, out var error, out _), error);
        return DocfxProcessRunner.ForOptions(options, TimeSpan.FromMinutes(5));
    }

    [Fact]
    public void BuildAndDiscoverApi_ShouldCompileMultiTfmProjectAndRespectExplicitFramework()
    {
        var repo = _temp.Combine("multi");
        var projPath = _temp.Write("multi/src/DemoLib/DemoLib.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFrameworks>net10.0;netstandard2.0</TargetFrameworks>
                <LangVersion>latest</LangVersion>
                <ImplicitUsings>enable</ImplicitUsings>
                <Nullable>enable</Nullable>
              </PropertyGroup>
            </Project>
            """);
        _temp.Write("multi/src/DemoLib/Greeter.cs", """
            namespace DemoLib;

            public sealed class Greeter
            {
                public string Hello(string name) => "Hello, " + name;
            }

            #if NETSTANDARD2_0
            public sealed class NetStandardOnlyHelper
            {
                public int Value => 20;
            }
            #endif
            """);

        var runner = BuildRunner();

        var empty = DocfxApiModelDiscovery.BuildDocfxProjects([], repo, "Release", false, 1, runner);
        Assert.True(empty.Ok);
        Assert.Equal(string.Empty, empty.Output);
        Assert.Equal(0, runner.SnapshotCounts()["dotnet"]);

        var projects = new List<ProjectInfo> { new(projPath, "DemoLib", ["net10.0", "netstandard2.0"], false) };

        var built = DocfxApiModelDiscovery.BuildDocfxProjects(projects, repo, "Release", hasStrongNameKey: false, 1, runner);
        Assert.True(built.Ok, $"multi-TFM build succeeded: {built.Output}");

        var builtSignedFlag = DocfxApiModelDiscovery.BuildDocfxProjects(projects, repo, "Release", hasStrongNameKey: true, 1, runner);
        Assert.True(builtSignedFlag.Ok, $"build with hasStrongNameKey=true succeeded: {builtSignedFlag.Output}");

        var modelAll = DocfxApiModelDiscovery.DiscoverApi(projects, repo, "Release", framework: null, new Report(), out var discoveredAll);
        var allUids = modelAll.RequiredExampleTargets.Select(t => t.Uid).ToHashSet(StringComparer.Ordinal);
        Assert.Equal(["net10.0", "netstandard2.0"], discoveredAll);
        Assert.Contains("DemoLib.Greeter", allUids);
        Assert.Contains("DemoLib.NetStandardOnlyHelper", allUids);

        var modelNet10 = DocfxApiModelDiscovery.DiscoverApi(projects, repo, "Release", framework: "net10.0", new Report(), out var discoveredNet10);
        var net10Uids = modelNet10.RequiredExampleTargets.Select(t => t.Uid).ToHashSet(StringComparer.Ordinal);
        Assert.Equal(["net10.0"], discoveredNet10);
        Assert.Contains("DemoLib.Greeter", net10Uids);
        Assert.DoesNotContain("DemoLib.NetStandardOnlyHelper", net10Uids);
    }

    [Fact]
    public void BuildDocfxProjects_ShouldReturnCompilerDiagnosticWhenProjectFails()
    {
        var repo = _temp.Combine("broken");
        var projPath = _temp.Write("broken/src/Broken/Broken.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
              </PropertyGroup>
            </Project>
            """);
        _temp.Write("broken/src/Broken/Bad.cs", "namespace Broken; public class Bad { public int X = \"not-an-int\"; }");

        var runner = BuildRunner();
        var projects = new List<ProjectInfo> { new(projPath, "Broken", ["net10.0"], false) };

        var failed = DocfxApiModelDiscovery.BuildDocfxProjects(projects, repo, "Release", false, 1, runner);

        Assert.False(failed.Ok);
        Assert.Contains("CS0029", failed.Output, StringComparison.Ordinal);
    }
}
