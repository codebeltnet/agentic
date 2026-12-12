using Xunit;
using Codebelt.Extensions.Xunit;
namespace Agentic.Tooling.Docfx.Tests;

/// <summary>Project file reading, source enumeration, build inputs, framework monikers and target framework resolution.</summary>
public sealed class ProjectInputsTest(ITestOutputHelper output) : Test(output)
{
    private readonly TempDirectory _temp = new();

    protected override void OnDisposeManagedResources() => _temp.Dispose();

    [Fact]
    public void ReadProject_ShouldTrimValuesSplitFrameworksAndIgnoreConditionalTestMarkers()
    {
        var lib = _temp.Write("read/Lib/Lib.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <AssemblyName> Custom.Lib </AssemblyName>
                <PackageId>   </PackageId>
                <PackageId> Custom.Package </PackageId>
                <TargetFramework>  </TargetFramework>
                <TargetFramework> net8.0 </TargetFramework>
                <TargetFrameworks>net9.0; ;net10.0</TargetFrameworks>
                <IsTestProject Condition="'$(X)' == 'true'">true</IsTestProject>
                <IsTestProject>maybe</IsTestProject>
                <IsTestProject>false</IsTestProject>
              </PropertyGroup>
              <ItemGroup>
                <PackageReference Version="1.0.0" />
                <PackageReference Include="Newtonsoft.Json" />
              </ItemGroup>
            </Project>
            """);

        var info = DocfxProjectInputs.ReadProject(lib);

        Assert.Equal(lib, info.Path);
        Assert.Equal("Custom.Lib", info.AssemblyName);
        Assert.Equal("Custom.Package", info.PackageId);
        Assert.Equal(["net8.0", "net9.0", "net10.0"], info.TargetFrameworks);
        Assert.False(info.IsTest);
    }

    [Fact]
    public void ReadProject_ShouldDefaultTheAssemblyNameAndReadAnUnconditionalTestMarker()
    {
        var info = DocfxProjectInputs.ReadProject(_temp.Write("read/Explicit/Explicit.csproj",
            "<Project><PropertyGroup><IsTestProject> True </IsTestProject></PropertyGroup></Project>"));

        Assert.True(info.IsTest);
        Assert.Equal("Explicit", info.AssemblyName);
        Assert.Null(info.PackageId);
    }

    [Theory]
    [InlineData("Microsoft.NET.Test.Sdk")]
    [InlineData("xunit")]
    [InlineData("xunit.v3")]
    [InlineData("xunit.runner.visualstudio")]
    [InlineData("xunit.v3.runner.inproc")]
    [InlineData("NUnit3TestAdapter")]
    [InlineData("MSTest.TestFramework")]
    public void ReadProject_ShouldMarkATestFrameworkReferenceAsATest(string package)
    {
        var path = _temp.Write("read/P/P.csproj", $"<Project><ItemGroup><PackageReference Include=\"{package}\" /></ItemGroup></Project>");

        Assert.True(DocfxProjectInputs.ReadProject(path).IsTest);
    }

    [Theory]
    [InlineData("read/test/A/A.csproj")]
    [InlineData("read/tests/B/B.csproj")]
    [InlineData("read/C/C.UnitTest.csproj")]
    [InlineData("read/D/D.Tests.csproj")]
    public void ReadProject_ShouldMarkTestFoldersAndNamesAsTests(string relative)
    {
        Assert.True(DocfxProjectInputs.ReadProject(_temp.Write(relative, "<Project />")).IsTest);
    }

    [Fact]
    public void ReadProject_ShouldFallBackToTheFileNameForAMalformedProject()
    {
        var info = DocfxProjectInputs.ReadProject(_temp.Write("read/Broken/Broken.csproj", "<Project><PropertyGroup>"));

        Assert.Equal("Broken", info.AssemblyName);
        Assert.Empty(info.TargetFrameworks);
    }

    [Fact]
    public void EnumerateProjectSourceFiles_ShouldSkipGeneratedDesignerAndAssemblyFiles()
    {
        foreach (var name in new[] { "Keep.cs", "Gen.g.cs", "Form.Designer.cs", "AssemblyInfo.cs", "GlobalUsings.cs", "Nested/Also.cs" })
        {
            _temp.Write("sources/" + name, "// source");
        }

        var csproj = _temp.Write("sources/S.csproj", "<Project />");

        Assert.Empty(DocfxProjectInputs.EnumerateProjectSourceFiles(Project("bare.csproj", "Bare")));
        Assert.Empty(DocfxProjectInputs.EnumerateProjectSourceFiles(Project(_temp.Combine("missing", "M.csproj"), "M")));
        Assert.Equal(["Also.cs", "Keep.cs"], DocfxProjectInputs.EnumerateProjectSourceFiles(Project(csproj, "S")).Select(Path.GetFileName).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void RunActionProjectInputs_ShouldListBuildInputsUpToTheRepositoryRoot()
    {
        _temp.Write("inputs/Directory.Packages.props", "<Project />");
        _temp.Write("inputs/Directory.Build.props", "<Project />");
        _temp.Write("inputs/src/Directory.Build.targets", "<Project />");
        _temp.Write("Directory.Build.props", "<Project />");
        var repo = _temp.Combine("inputs");
        var project = _temp.Write("inputs/src/App/App.csproj", "<Project />");
        var outside = _temp.Write("elsewhere/E.csproj", "<Project />");

        Assert.Equal(["src/Directory.Build.targets", "Directory.Packages.props", "Directory.Build.props"], DocfxProjectInputs.RunActionProjectInputs(repo, project));
        Assert.Empty(DocfxProjectInputs.RunActionProjectInputs(repo, outside));
        Assert.True(DocfxProjectInputs.RunActionProjectInputs(Path.GetPathRoot(project)!, project).Count() >= 3, "a filesystem-root repository still lists the project's build inputs");
    }

    [Theory]
    [InlineData("net8.0")]
    [InlineData("net10.0-windows")]
    [InlineData("net9.0-android35.0")]
    [InlineData("net5")]
    [InlineData("netstandard2.0")]
    [InlineData("netcoreapp3.1")]
    [InlineData("net48")]
    [InlineData("net472")]
    [InlineData("net4")]
    [InlineData("NET8.0")]
    public void LooksLikeTargetFrameworkMoniker_ShouldAcceptAFrameworkMoniker(string moniker)
    {
        Assert.True(DocfxProjectInputs.LooksLikeTargetFrameworkMoniker(moniker));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("Debug")]
    [InlineData("net")]
    [InlineData("netstandard2")]
    [InlineData("ref")]
    public void LooksLikeTargetFrameworkMoniker_ShouldRejectOtherFolderNames(string? segment)
    {
        Assert.False(DocfxProjectInputs.LooksLikeTargetFrameworkMoniker(segment));
    }

    [Theory]
    [InlineData(" ", null)]
    [InlineData("net8.0", "net8.0")]
    [InlineData(".NETStandard,Version=v2.1", "netstandard2.1")]
    [InlineData(".NETCoreApp,Version=v8.0", "net8.0")]
    [InlineData(".NETCoreApp,Version=v3.1", "netcoreapp3.1")]
    [InlineData(".NETFramework,Version=v4.7.2", "net472")]
    [InlineData(".NETCoreApp,Version=v99999999999.0", "netcoreapp99999999999.0")]
    [InlineData(".NETFramework,Version=v4.8", "net48")]
    [InlineData("Xamarin.iOS,Version=v1.0", null)]
    public void NormalizeNuGetFrameworkNameToTfm_ShouldMapLongFrameworkNames(string name, string? moniker)
    {
        Assert.Equal(moniker, DocfxProjectInputs.NormalizeNuGetFrameworkNameToTfm(name));
    }

    [Theory]
    [InlineData("Assets", new[] { "net6.0" }, """{ "project": { "frameworks": { "net8.0": {}, "net10.0": {}, "$(Tfm)": {}, "net8.0 ": {} } } }""", "net8.0|net10.0")]
    [InlineData("Targets", new string[0], """{ "project": { "frameworks": "none" }, "targets": { ".NETCoreApp,Version=v8.0": {}, ".NETStandard,Version=v2.0/win-x64": {}, "Unknown,Version=v1": {} } }""", "net8.0|netstandard2.0")]
    [InlineData("NoProject", new[] { "net9.0" }, """{ "targets": "none" }""", "net9.0")]
    [InlineData("ScalarProject", new[] { "net9.0" }, """{ "project": 1, "targets": {} }""", "net9.0")]
    [InlineData("NoFrameworks", new[] { "net9.0" }, """{ "project": { "version": "1.0.0" } }""", "net9.0")]
    [InlineData("BrokenAssets", new[] { "net9.0", "$(Other)", " ", "net9.0" }, "{ not json", "net9.0")]
    public void ResolveProjectTargetFrameworks_ShouldPreferAssetsAndFallBackToDeclaredFrameworks(string name, string[] declared, string assets, string expected)
    {
        var project = TfmProject(name, declared);
        _temp.Write($"tfm/{name}/obj/project.assets.json", assets);
        _temp.Write($"tfm/{name}/bin/Release/net7.0/{name}.dll", "");

        Assert.Equal(expected, string.Join("|", DocfxProjectInputs.ResolveProjectTargetFrameworks(project, _temp.Combine("tfm"), "Release")));
    }

    [Fact]
    public void ResolveProjectTargetFrameworks_ShouldInheritFromTheNearestDirectoryBuildProps()
    {
        _temp.Write("tfm/inherit/Directory.Build.props", """
            <Project>
              <PropertyGroup Condition="'$(IsTestProject)' == 'true'"><TargetFramework>net6.0</TargetFramework></PropertyGroup>
              <PropertyGroup Condition="'$(IsBenchmarkProject)' == 'true'"><TargetFramework>net6.0</TargetFramework></PropertyGroup>
              <PropertyGroup Condition="'$(IsToolingProject)' == 'true'"><TargetFramework>net6.0</TargetFramework></PropertyGroup>
              <PropertyGroup Condition="'$(Configuration)' == 'Release'"><TargetFrameworks>net8.0;net9.0</TargetFrameworks></PropertyGroup>
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
            </Project>
            """);
        _temp.Write("tfm/Directory.Build.props", "<Project><PropertyGroup><TargetFramework>net5.0</TargetFramework></PropertyGroup></Project>");
        _temp.Write("tfm/skip/Directory.Build.props", "<Project><PropertyGroup><Nothing /></PropertyGroup></Project>");
        _temp.Write("tfm/badprops/Directory.Build.props", "<Project>");
        var repo = _temp.Combine("tfm");

        Assert.Equal("net8.0|net9.0|net10.0", string.Join("|", DocfxProjectInputs.ResolveProjectTargetFrameworks(TfmProject("inherit/Lib", []), repo, "Release")));
        Assert.Equal("net6.0|net8.0|net9.0|net10.0", string.Join("|", DocfxProjectInputs.ResolveProjectTargetFrameworks(TfmProject("inherit/LibTests", [], isTest: true), repo, "Release")));
        Assert.Equal("net5.0", string.Join("|", DocfxProjectInputs.ResolveProjectTargetFrameworks(TfmProject("skip/Inner", []), repo, "Release")));
        Assert.Equal("net5.0", string.Join("|", DocfxProjectInputs.ResolveProjectTargetFrameworks(TfmProject("badprops/Inner", []), repo, "Release")));
    }

    [Fact]
    public void ResolveProjectTargetFrameworks_ShouldUseBuiltOutputFoldersOnlyWhenNothingElseIsKnown()
    {
        var builtPath = _temp.Write("outside-tfm/Built/Built.csproj", "<Project />");
        _temp.Write("outside-tfm/Built/bin/Debug/net8.0/Built.dll", "");
        _temp.Write("outside-tfm/Built/obj/Debug/netstandard2.0/ref/Built.dll", "");
        _temp.Write("outside-tfm/Built/bin/Debug/net9.0/Other.dll", "");
        _temp.Write("outside-tfm/Built/bin/Debug/publish/Built.dll", "");
        var built = Project(builtPath, "Built");
        var repo = _temp.Combine("tfm");
        Directory.CreateDirectory(repo);

        Assert.Equal("net8.0|netstandard2.0", string.Join("|", DocfxProjectInputs.ResolveProjectTargetFrameworks(built, repo, "Debug")));
        Assert.Empty(DocfxProjectInputs.ResolveProjectTargetFrameworks(built, repo, "Release"));
        Assert.NotNull(DocfxProjectInputs.ResolveProjectTargetFrameworks(built, Path.GetPathRoot(builtPath)!, "Debug"));
    }

    [Fact]
    public void CollectEvaluatedFrameworks_ShouldUnionAndSortAcrossProjects()
    {
        var projects = new List<ProjectInfo>
        {
            TfmProject("Assets", ["net6.0"]),
            TfmProject("Targets", []),
            TfmProject("BrokenAssets", ["net9.0", "$(Other)", " ", "net9.0"]),
        };
        _temp.Write("tfm/Assets/obj/project.assets.json", """{ "project": { "frameworks": { "net8.0": {}, "net10.0": {} } } }""");
        _temp.Write("tfm/Targets/obj/project.assets.json", """{ "targets": { ".NETStandard,Version=v2.0": {} } }""");
        _temp.Write("tfm/BrokenAssets/obj/project.assets.json", "{ not json");

        Assert.Equal(["net10.0", "net8.0", "net9.0", "netstandard2.0"], DocfxProjectInputs.CollectEvaluatedFrameworks(projects, _temp.Combine("tfm"), "Release"));
    }

    private static ProjectInfo Project(string path, string assemblyName, IEnumerable<string>? frameworks = null, bool isTest = false) =>
        new(path, assemblyName, (frameworks ?? []).ToList(), isTest);

    private ProjectInfo TfmProject(string name, IEnumerable<string> declared, bool isTest = false) =>
        Project(_temp.Write($"tfm/{name}/{name.Split('/')[^1]}.csproj", "<Project />"), name.Split('/')[^1], declared, isTest);
}
