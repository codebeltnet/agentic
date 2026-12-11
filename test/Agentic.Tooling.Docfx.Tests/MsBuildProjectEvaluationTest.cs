using System.Text.Json;
using static Agentic.Tooling.Docfx.Tests.RunActionDescriptions;
using Xunit;
using Codebelt.Extensions.Xunit;

namespace Agentic.Tooling.Docfx.Tests;

/// <summary>Project metadata evaluated by real MSBuild, including the per-project retry when a batch fails.</summary>
[Collection(MsBuildRepositoryCollection.Name)]
public sealed class MsBuildProjectEvaluationTest(MsBuildRepositoryFixture repository, ITestOutputHelper output) : Test(output)
{
    private static string Lib(string id, bool packable = true, string? version = null, string output = "Library", string sdk = "Microsoft.NET.Sdk",
        string tfms = """["net8.0"]""", string projectRefs = "[]", string packageRefs = "[]", string frameworkRefs = "[]",
        bool test = false, string? assembly = null) =>
        $$"""{"IsPackable":{{(packable ? "true" : "false")}},"IsTestProject":{{(test ? "true" : "false")}},"PackageId":"{{id}}","AssemblyName":"{{assembly ?? id}}","Version":{{(version is null ? "null" : $"\"{version}\"")}},"OutputType":"{{output}}","Sdk":"{{sdk}}","TargetFrameworks":{{tfms}},"ProjectReferences":{{projectRefs}},"PackageReferences":{{packageRefs}},"FrameworkReferences":{{frameworkRefs}},"CentralPackageVersions":["Demo.External.Client","MinVer","Newtonsoft.Json"]}""";

    private static readonly Dictionary<string, string> Expected = new(StringComparer.Ordinal)
    {
        ["Demo.Aspire.csproj"] = Lib("Demo.Aspire.Package", assembly: "Demo.Aspire.Runtime", sdk: "Microsoft.NET.Sdk.Web",
            packageRefs: """["(Demo.External.Client, 2.5.0)","(Newtonsoft.Json, 12.0.1)","(System.CommandLine, 2.0.0)","(xunit.v3.assert, 4.0.3)","(Demo.Core, 3.0.0)"]""",
            frameworkRefs: """["Microsoft.AspNetCore.App"]"""),
        ["Demo.Cli.csproj"] = Lib("Demo.Cli", output: "WinExe"),
        ["Demo.Core.csproj"] = Lib("Demo.Core", version: "3.1.0", tfms: """["netstandard2.0","net8.0"]""",
            packageRefs: """["(Newtonsoft.Json, 13.0.3)","(Unpinned.Package, )","(Net8.Only, )"]"""),
        ["Demo.Default.csproj"] = Lib("Demo.Default", version: "1.0.0"),
        ["Demo.Dynamic.csproj"] = Lib("Demo.Dynamic", packageRefs: """["(Nerdbank.GitVersioning, )"]"""),
        ["Demo.Packed.csproj"] = Lib("Demo.Packed", output: "Exe"),
        ["Demo.Suffixed.csproj"] = Lib("Demo.Suffixed", version: "1.0.0"),
        ["Demo.Tool.csproj"] = Lib("Demo.Tool", packable: false, output: "Exe"),
        ["Demo.Versioned.csproj"] = Lib("Demo.Versioned", version: "1.0.0", packageRefs: """["(MinVer, 6.0.0)"]"""),
        ["Demo.Web.csproj"] = Lib("Demo.Web", packable: false, sdk: "Microsoft.NET.Sdk.Web", projectRefs: """["Demo.Core.csproj"]"""),
        ["Hidden.Lib.csproj"] = Lib("Hidden.Lib", packable: false),
        ["Demo.Core.Tests.csproj"] = Lib("Demo.Core.Tests", packable: false, test: true),
        ["Demo.Spec.csproj"] = Lib("Demo.Spec", packable: false, test: true),
        ["Demo.Helpers.csproj"] = Lib("Demo.Helpers"),
        ["Demo.Element.csproj"] = Lib("Demo.Element"),
    };

    public static TheoryData<string> EvaluatedProjects => new(Expected.Keys);

    [Fact]
    public void Evaluate_ShouldOmitUnloadableAndMissingProjects()
    {
        var expected = Expected.Keys.Order(StringComparer.Ordinal);

        Assert.Equal(expected, repository.Evaluated.Keys.Select(k => Path.GetFileName(k)!).Order(StringComparer.Ordinal));
    }

    [Theory]
    [MemberData(nameof(EvaluatedProjects))]
    public void Evaluate_ShouldReadEvaluatedMetadataKeyedByFullPath(string fileName)
    {
        var (path, evaluated) = repository.Evaluated.Single(e => Path.GetFileName(e.Key) == fileName);

        Assert.Equal(Path.GetFullPath(path), path);
        Assert.Equal(path, evaluated.FullPath);
        Assert.Equal(Expected[fileName], Describe(evaluated));
    }

    [Fact]
    public void Evaluate_ShouldUseThePreferredFrameworkForConditionalItems()
    {
        var core = repository.Project("Demo.Core.csproj");
        var preferred = DocfxMsBuildProjectEvaluator.EvaluateProjectsWithMsBuild(repository.Repo, [core], "netstandard2.0", RealMsBuild.Run);

        // A netstandard2.0 inner build omits the net8.0-only reference and adds the implicit NETStandard.Library.
        Assert.Contains("""
            "PackageReferences":["(Newtonsoft.Json, 13.0.3)","(Unpinned.Package, )","(NETStandard.Library, 2.0.3)"]
            """, Describe(preferred[core]));
    }

    [Fact]
    public void Evaluate_ShouldYieldNothingWithoutAnExistingProjectOrWhenTheProcessIsRefused()
    {
        var core = repository.Project("Demo.Core.csproj");

        Assert.Empty(DocfxMsBuildProjectEvaluator.EvaluateProjectsWithMsBuild(repository.Repo, [Path.Combine(repository.Repo, "none.csproj")], null, RealMsBuild.Run));
        Assert.Empty(DocfxMsBuildProjectEvaluator.EvaluateProjectsWithMsBuild(repository.Repo, [core], null, (_, _) => throw new InvalidOperationException("refused")));
    }
}

/// <summary>Process output real MSBuild does not produce, the static fallback, and explicit version and packability declarations.</summary>
public sealed class MsBuildProjectMetadataTest(ITestOutputHelper output) : Test(output)
{
    private readonly TempDirectory _root = new();

    protected override void OnDisposeManagedResources() => _root.Dispose();

    private string Write(string relativePath, string content) => _root.Write(relativePath, content);

    [Fact]
    public void InjectedRunner_ShouldRetryAFailedBatchPerProjectAndIgnoreUnusableOutput()
    {
        var repo = _root.Combine("runner");
        var a = Write("runner/A/A.csproj", "<Project Sdk=\"Microsoft.NET.Sdk.Web\" />");
        var b = Write("runner/B/B.csproj", "<Project />");
        var calls = new List<string>();
        Dictionary<string, EvaluatedProjectMetadata> Evaluate(IReadOnlyList<string> paths, params (int ExitCode, string StdOut)[] responses)
        {
            calls.Clear();
            return DocfxMsBuildProjectEvaluator.EvaluateProjectsWithMsBuild(repo, paths, null, (arguments, workingDirectory) =>
            {
                Assert.Equal(repo, workingDirectory);
                calls.Add(arguments);
                var (exitCode, stdout) = responses[Math.Min(calls.Count - 1, responses.Length - 1)];
                return new MsBuildProcessResult(exitCode, stdout);
            });
        }

        Assert.Empty(Evaluate([a, b], (1, ""), (1, "")));
        Assert.Equal(2, calls.Count);
        Assert.Contains("-t:CollectAll", calls[0]);
        Assert.Contains("-t:CollectPerProject", calls[1]);
        Assert.Empty(Evaluate([a], (1, "")));
        Assert.Single(calls);
        Assert.Empty(Evaluate([a, b], (0, "   "), (0, "warnings only")));
        Assert.Empty(Evaluate([a], (0, "{}")));
        Assert.Empty(Evaluate([a], (0, """{ "Items": {} }""")));
        Assert.Empty(Evaluate([a], (0, """{ "Items": { "CollectedMeta": {} } }""")));
        Assert.Empty(Evaluate([a], (0, "{ not json")));
    }

    [Fact]
    public void InjectedRunner_ShouldDefaultMissingValuesAndDropMalformedEntries()
    {
        var repo = _root.Combine("runner");
        var a = Write("runner/A/A.csproj", "<Project Sdk=\"Microsoft.NET.Sdk.Web\" />");
        var b = Write("runner/B/B.csproj", "<Project />");
        var missing = Path.Combine(repo, "Gone", "Gone.csproj");
        static string Json(string value) => JsonSerializer.Serialize(value);
        var items = "MSBuild noise\n{ \"Items\": { \"CollectedMeta\": [" + string.Join(",",
            "{}",
            """{ "Identity": " " }""",
            $$"""{ "Identity": {{Json(a)}} }""",
            $$"""
            {
              "Identity": {{Json(b)}},
              "IsPackable": "true", "IsTestProject": "true", "OutputType": " Exe ", "PackAsTool": "true",
              "CentralVersions": "=1.0; NoEquals ;A=;B=2.0",
              "PackageRefs": "Plain;=1.0;B;C=3.0;C=4.0",
              "ProjectRefs": "bad\u0000path;{{Json(a)[1..^1]}};{{Json(a)[1..^1]}}",
              "FrameworkRefs": "NoPipe;|true;Implicit|true;Microsoft.NETCore.App|false;Explicit|false;Explicit|false",
              "TargetFramework": "$(Tfm)", "TargetFrameworks": "net8.0;net8.0;net9.0",
              "PackageVersion": "", "Version": "$(Computed)", "VersionSuffix": "",
              "UsingMicrosoftNETSdkWeb": "", "AssemblyName": " ", "PackageId": ""
            }
            """,
            $$"""{ "Identity": {{Json(missing)}}, "IsPackable": "no", "OutputType": "WinExe", "Version": "1.0.0", "VersionSuffix": " " }""") + "] } }";
        var responses = new[] { new MsBuildProcessResult(1, "batch failed"), new MsBuildProcessResult(0, items) };
        var call = 0;

        var evaluated = DocfxMsBuildProjectEvaluator.EvaluateProjectsWithMsBuild(repo, [a, b], null, (_, _) => responses[Math.Min(call++, 1)]);

        Assert.Equal(3, evaluated.Count);
        // An item with only an identity defaults every value; the SDK comes from the project file.
        Assert.Equal("""{"IsPackable":true,"IsTestProject":false,"PackageId":null,"AssemblyName":null,"Version":null,"OutputType":null,"Sdk":"Microsoft.NET.Sdk.Web","TargetFrameworks":[],"ProjectReferences":[],"PackageReferences":[],"FrameworkReferences":[],"CentralPackageVersions":[]}""",
            Describe(evaluated[a]));
        // Malformed entries, implicit frameworks, computed values and duplicates are dropped; no Sdk attribute keeps the default SDK.
        Assert.Equal("""{"IsPackable":false,"IsTestProject":true,"PackageId":null,"AssemblyName":null,"Version":null,"OutputType":"Exe","Sdk":"Microsoft.NET.Sdk","TargetFrameworks":["net8.0","net9.0"],"ProjectReferences":["A.csproj"],"PackageReferences":["(Plain, )","(B, 2.0)","(C, 3.0)"],"FrameworkReferences":["NoPipe","Explicit"],"CentralPackageVersions":["B"]}""",
            Describe(evaluated[b]));
        // An unreadable project file keeps the default SDK; an unparsable IsPackable on an executable is not packable.
        Assert.Equal("""{"IsPackable":false,"IsTestProject":false,"PackageId":null,"AssemblyName":null,"Version":null,"OutputType":"WinExe","Sdk":"Microsoft.NET.Sdk","TargetFrameworks":[],"ProjectReferences":[],"PackageReferences":[],"FrameworkReferences":[],"CentralPackageVersions":[]}""",
            Describe(evaluated[missing]));
    }

    [Fact]
    public void CreateProjectMeta_ShouldFallBackToDeclaredNamesAndFrameworks()
    {
        var repo = _root.Combine("metadata");
        var project = Write("metadata/src/P/P.csproj", "<Project />");
        var props = new StaticProjectPropsReader(repo);
        EvaluatedProjectMetadata Evaluated(string? packageId, string? assemblyName, List<string> tfms) =>
            new(project, true, false, packageId, assemblyName, "1.2.3", "Library", "Microsoft.NET.Sdk", tfms, [], [], [], []);
        string Meta(ProjectInfo info, EvaluatedProjectMetadata evaluated) => Describe(DocfxMsBuildProjectEvaluator.CreateProjectMeta(repo, project, info, evaluated, props));

        var withPackage = new ProjectInfo(project, "Info.Assembly", ["net6.0"], false, "Info.Package");
        var withoutPackage = new ProjectInfo(project, "Info.Assembly", [], false, " ");

        Assert.Contains("\"AssemblyName\":\"Info.Assembly\",\"PackageId\":\"Info.Package\"", Meta(withPackage, Evaluated(null, null, [])));
        Assert.Contains("\"TargetFrameworks\":[\"net6.0\"]", Meta(withPackage, Evaluated(null, null, [])));
        Assert.Contains("\"AssemblyName\":\"Eval.Assembly\",\"PackageId\":\"Eval.Assembly\"", Meta(withoutPackage, Evaluated(null, "Eval.Assembly", ["net8.0"])));
    }

    [Fact]
    public void GetAncestorChain_ShouldStopAtTheRepositoryRoot()
    {
        var repo = _root.Combine("metadata");
        var project = Write("metadata/src/P/P.csproj", "<Project />");
        var driveChain = new StaticProjectPropsReader(Path.GetPathRoot(project)!).GetAncestorChain(Path.GetDirectoryName(project)!);

        Assert.Equal(3, new StaticProjectPropsReader(repo).GetAncestorChain(Path.GetDirectoryName(project)!).Count);
        Assert.Empty(new StaticProjectPropsReader(repo).GetAncestorChain(_root.Path));
        Assert.Equal(Path.GetPathRoot(project), driveChain[0]);
    }

    [Fact]
    public void StaticFallback_ShouldKeepAPackageReferenceVersionChildAsItemMetadata()
    {
        var repo = _root.Combine("item-metadata");
        var props = new StaticProjectPropsReader(repo);
        string Meta(string projectXml)
        {
            var project = Write("item-metadata/src/P/P.csproj", projectXml);
            return Describe(DocfxMsBuildProjectEvaluator.CreateProjectMeta(repo, project, new ProjectInfo(project, "P", ["net8.0"], false, null), null, props));
        }

        var declared = Meta("""
            <Project Sdk="Does.Not.Exist.Sdk">
              <PropertyGroup><Version>2.0.0</Version></PropertyGroup>
              <ItemGroup><PackageReference Include="Pkg.Element"><Version>4.5.6</Version></PackageReference></ItemGroup>
            </Project>
            """);
        Assert.Contains("\"Version\":\"2.0.0\"", declared);
        Assert.Contains("(Pkg.Element, 4.5.6)", declared);

        var undeclared = Meta("""
            <Project Sdk="Does.Not.Exist.Sdk">
              <ItemGroup><PackageReference Include="Pkg.Element"><Version>4.5.6</Version></PackageReference></ItemGroup>
            </Project>
            """);
        Assert.Contains("\"Version\":null", undeclared);
        Assert.Contains("(Pkg.Element, 4.5.6)", undeclared);
    }

    [Fact]
    public void FileDeclaresExplicitVersion_ShouldAcceptOnlyAnExplicitOnePointZero()
    {
        Assert.False(DocfxMsBuildProjectEvaluator.FileDeclaresExplicitVersion(_root.Combine("declarations", "missing.props")));
        Assert.False(DocfxMsBuildProjectEvaluator.FileDeclaresExplicitVersion(Write("declarations/broken.props", "<Project>")));
        Assert.False(DocfxMsBuildProjectEvaluator.FileDeclaresExplicitVersion(Write("declarations/blank.props", "<Project><PropertyGroup><Version> </Version><Version>2.0.0</Version></PropertyGroup></Project>")));
        Assert.True(DocfxMsBuildProjectEvaluator.FileDeclaresExplicitVersion(Write("declarations/one.props", "<Project><PropertyGroup><PackageVersion> 1.0.0 </PackageVersion></PropertyGroup></Project>")));
        Assert.True(DocfxMsBuildProjectEvaluator.FileDeclaresExplicitVersion(Write("declarations/prefix.props", "<Project><PropertyGroup><VersionPrefix>$(Base)</VersionPrefix></PropertyGroup></Project>")), "a computed VersionPrefix is explicit");
    }

    [Fact]
    public void HasExplicitProjectVersionDeclaration_ShouldWalkAncestorsUnlessVersioningIsDynamic()
    {
        var repo = _root.Combine("declarations");
        var project = Write("declarations/a/b/P.csproj", "<Project />");
        bool Explicit(string path, bool dynamic) => DocfxMsBuildProjectEvaluator.HasExplicitProjectVersionDeclaration(path, repo, dynamic);

        Assert.False(Explicit(project, false));
        Write("declarations/a/Directory.Build.targets", "<Project><PropertyGroup><Version>1.0.0</Version></PropertyGroup></Project>");
        Assert.True(Explicit(project, false));
        Assert.False(Explicit(project, true), "dynamic versioning only accepts the project file itself");
        var declared = Write("declarations/c/Q.csproj", "<Project><PropertyGroup><Version>1.0.0</Version></PropertyGroup></Project>");
        Assert.True(Explicit(declared, true));
        Assert.True(Explicit(declared, false));
        Write("declarations/d/Directory.Build.props", "<Project><PropertyGroup><Version>1.0.0</Version></PropertyGroup></Project>");
        Assert.True(Explicit(Write("declarations/d/R.csproj", "<Project />"), false));
        Assert.False(Explicit(Write("outside/S.csproj", "<Project />"), false), "projects outside the repository have no ancestor declarations");
        var undeclared = Write("declarations/e/U.csproj", "<Project />");
        // A filesystem-root repository walks until the directory chain ends.
        _ = DocfxMsBuildProjectEvaluator.HasExplicitProjectVersionDeclaration(undeclared, Path.GetPathRoot(undeclared)!, false);
    }

    [Fact]
    public void HasExplicitPackableTrue_ShouldCountUnconditionalAncestorsAndAnyProjectFileDeclaration()
    {
        var repo = _root.Combine("declarations");
        bool Packable(string path) => DocfxMsBuildProjectEvaluator.HasExplicitPackableTrue(path, repo);
        const string conditional = "Condition=\"'$(X)' == 'y'\"";

        Assert.True(Packable(Write("declarations/p1/P.csproj", $"<Project><PropertyGroup {conditional}><IsPackable> TRUE </IsPackable></PropertyGroup></Project>")));
        Assert.False(Packable(Write("declarations/p2/P.csproj", "<Project><PropertyGroup><IsPackable>false</IsPackable></PropertyGroup></Project>")));
        Assert.False(Packable(Write("declarations/p3/P.csproj", "<Project>")));
        Write("declarations/p4/Directory.Build.props", $"<Project><PropertyGroup {conditional}><IsPackable>true</IsPackable></PropertyGroup></Project>");
        Assert.False(Packable(Write("declarations/p4/P.csproj", "<Project />")), "a conditional IsPackable in Directory.Build.props does not count");
        Write("declarations/p5/Directory.Build.targets", "<Project><PropertyGroup><IsPackable>true</IsPackable></PropertyGroup></Project>");
        Assert.True(Packable(Write("declarations/p5/P.csproj", "<Project />")));
        Write("declarations/p6/Directory.Build.props", "<Project><PropertyGroup><IsPackable>true</IsPackable></PropertyGroup></Project>");
        Assert.True(Packable(Write("declarations/p6/P.csproj", "<Project />")));
        Assert.False(Packable(Write("outside/T.csproj", "<Project />")));
        var unpackable = Write("declarations/p7/P.csproj", "<Project />");
        _ = DocfxMsBuildProjectEvaluator.HasExplicitPackableTrue(unpackable, Path.GetPathRoot(unpackable)!);
    }
}
