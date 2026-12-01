using System.Collections;

internal static class ProjectInputsTests
{
    public static void Run(DocfxTestHost h)
    {
        var root = RunActionTarget.NewTempRoot("docfx-unit-project-inputs");
        try
        {
            ReadProject(h, root);
            EnumerateProjectSourceFiles(h, root);
            RunActionProjectInputs(h, root);
            FrameworkMonikers(h);
            ResolveProjectTargetFrameworks(h, root);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static object Read(DocfxTestHost h, string path) => RunActionTarget.Call(h, "ReadProject", path)!;

    private static void ReadProject(DocfxTestHost h, string root)
    {
        var lib = RunActionTarget.Write(root, "read/Lib/Lib.csproj", """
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
        var info = Read(h, lib);
        h.Equal(lib, h.Get<string>(info, "Path"), "ReadProject keeps the given path");
        h.Equal("Custom.Lib", h.Get<string>(info, "AssemblyName"), "AssemblyName is trimmed");
        h.Equal("Custom.Package", h.GetObj(info, "PackageId") as string, "whitespace PackageId is ignored, later value is trimmed");
        h.Equal("net8.0|net9.0|net10.0", string.Join("|", h.Get<List<string>>(info, "TargetFrameworks")), "TargetFramework and split TargetFrameworks");
        h.False(h.Get<bool>(info, "IsTest"), "conditional, non-boolean and false IsTestProject do not mark a test");

        var explicitTest = RunActionTarget.Write(root, "read/Explicit/Explicit.csproj",
            "<Project><PropertyGroup><IsTestProject> True </IsTestProject></PropertyGroup></Project>");
        var explicitInfo = Read(h, explicitTest);
        h.True(h.Get<bool>(explicitInfo, "IsTest"), "unconditional IsTestProject true marks a test");
        h.Equal("Explicit", h.Get<string>(explicitInfo, "AssemblyName"), "AssemblyName defaults to the file name");
        h.True(h.GetObj(explicitInfo, "PackageId") is null, "PackageId defaults to null");

        foreach (var package in new[] { "Microsoft.NET.Test.Sdk", "xunit", "xunit.v3", "xunit.runner.visualstudio", "xunit.v3.runner.inproc", "NUnit3TestAdapter", "MSTest.TestFramework" })
        {
            var path = RunActionTarget.Write(root, $"read/Pkg{package.GetHashCode():X}/P.csproj",
                $"<Project><ItemGroup><PackageReference Include=\"{package}\" /></ItemGroup></Project>");
            h.True(h.Get<bool>(Read(h, path), "IsTest"), $"test framework reference '{package}' marks a test");
        }

        var malformed = RunActionTarget.Write(root, "read/Broken/Broken.csproj", "<Project><PropertyGroup>");
        var malformedInfo = Read(h, malformed);
        h.Equal("Broken", h.Get<string>(malformedInfo, "AssemblyName"), "malformed project falls back to the file name");
        h.Equal(0, h.Get<List<string>>(malformedInfo, "TargetFrameworks").Count, "malformed project contributes no frameworks");

        foreach (var (rel, label) in new[] { ("read/test/A/A.csproj", "test folder"), ("read/tests/B/B.csproj", "tests folder"), ("read/C/C.UnitTest.csproj", "*Test name"), ("read/D/D.Tests.csproj", "*Tests name") })
        {
            var path = RunActionTarget.Write(root, rel, "<Project />");
            h.True(h.Get<bool>(Read(h, path), "IsTest"), $"path heuristic: {label}");
        }
    }

    private static void EnumerateProjectSourceFiles(DocfxTestHost h, string root)
    {
        IEnumerable<string> Enumerate(object project) =>
            ((IEnumerable)RunActionTarget.Call(h, "EnumerateProjectSourceFiles", project)!).Cast<string>();

        h.Equal(0, Enumerate(RunActionTarget.ProjectInfo(h, "bare.csproj", "Bare", [], false)).Count(), "project without a directory has no sources");
        h.Equal(0, Enumerate(RunActionTarget.ProjectInfo(h, Path.Combine(root, "missing", "M.csproj"), "M", [], false)).Count(), "missing directory has no sources");

        var dir = Path.Combine(root, "sources");
        foreach (var name in new[] { "Keep.cs", "Gen.g.cs", "Form.Designer.cs", "AssemblyInfo.cs", "GlobalUsings.cs", "Nested/Also.cs" })
        {
            RunActionTarget.Write(dir, name, "// source");
        }
        var csproj = RunActionTarget.Write(dir, "S.csproj", "<Project />");
        var files = Enumerate(RunActionTarget.ProjectInfo(h, csproj, "S", [], false)).Select(Path.GetFileName).OrderBy(x => x, StringComparer.Ordinal).ToList();
        h.Equal("Also.cs|Keep.cs", string.Join("|", files), "generated, designer, AssemblyInfo and GlobalUsings files are skipped");
    }

    private static void RunActionProjectInputs(DocfxTestHost h, string root)
    {
        var repo = Path.Combine(root, "inputs");
        RunActionTarget.Write(repo, "Directory.Packages.props", "<Project />");
        RunActionTarget.Write(repo, "Directory.Build.props", "<Project />");
        RunActionTarget.Write(repo, "src/Directory.Build.targets", "<Project />");
        RunActionTarget.Write(root, "Directory.Build.props", "<Project />");
        var project = RunActionTarget.Write(repo, "src/App/App.csproj", "<Project />");

        var inputs = ((IEnumerable)RunActionTarget.Call(h, "RunActionProjectInputs", repo, project)!).Cast<string>().ToList();
        h.Equal("src/Directory.Build.targets|Directory.Packages.props|Directory.Build.props", string.Join("|", inputs),
            "build inputs are listed from the project directory up to, but not beyond, the repository root");

        var outside = RunActionTarget.Write(root, "elsewhere/E.csproj", "<Project />");
        h.Equal(0, ((IEnumerable)RunActionTarget.Call(h, "RunActionProjectInputs", repo, outside)!).Cast<string>().Count(), "a project outside the repository has no build inputs");

        // A repository at the filesystem root walks until the directory chain ends.
        var driveRoot = Path.GetPathRoot(project)!;
        var rootInputs = ((IEnumerable)RunActionTarget.Call(h, "RunActionProjectInputs", driveRoot, project)!).Cast<string>().ToList();
        h.True(rootInputs.Count >= 3, "a filesystem-root repository still lists the project's build inputs");
    }

    private static void FrameworkMonikers(DocfxTestHost h)
    {
        bool Looks(string? s) => (bool)RunActionTarget.Call(h, "LooksLikeTargetFrameworkMoniker", s)!;
        foreach (var tfm in new[] { "net8.0", "net10.0-windows", "net9.0-android35.0", "net5", "netstandard2.0", "netcoreapp3.1", "net48", "net472", "net4", "NET8.0" })
        {
            h.True(Looks(tfm), $"'{tfm}' looks like a TFM");
        }
        foreach (var other in new[] { null, "", "  ", "Debug", "net", "netstandard2", "ref" })
        {
            h.False(Looks(other), $"'{other}' does not look like a TFM");
        }

        string? Normalize(string s) => (string?)RunActionTarget.Call(h, "NormalizeNuGetFrameworkNameToTfm", s);
        h.Equal(null, Normalize(" "), "blank NuGet framework name");
        h.Equal("net8.0", Normalize("net8.0"), "short TFM is kept");
        h.Equal("netstandard2.1", Normalize(".NETStandard,Version=v2.1"), ".NETStandard long name");
        h.Equal("net8.0", Normalize(".NETCoreApp,Version=v8.0"), ".NETCoreApp 5+ long name");
        h.Equal("netcoreapp3.1", Normalize(".NETCoreApp,Version=v3.1"), ".NETCoreApp below 5 long name");
        h.Equal("net472", Normalize(".NETFramework,Version=v4.7.2"), ".NETFramework long name with build");
        h.Equal("netcoreapp99999999999.0", Normalize(".NETCoreApp,Version=v99999999999.0"), "an unparsable .NETCoreApp version keeps the netcoreapp prefix");
        h.Equal("net48", Normalize(".NETFramework,Version=v4.8"), ".NETFramework long name without build");
        h.Equal(null, Normalize("Xamarin.iOS,Version=v1.0"), "unknown NuGet framework name");
    }

    private static void ResolveProjectTargetFrameworks(DocfxTestHost h, string root)
    {
        var repo = Path.Combine(root, "tfm");
        List<string> Resolve(object project, string configuration = "Release") =>
            (List<string>)RunActionTarget.Call(h, "ResolveProjectTargetFrameworks", project, repo, configuration)!;
        object Project(string name, IEnumerable<string> declared, bool isTest = false, string? assemblyName = null)
        {
            var path = RunActionTarget.Write(repo, $"{name}/{name}.csproj", "<Project />");
            return RunActionTarget.ProjectInfo(h, path, assemblyName ?? name, declared, isTest);
        }

        // 1. project.assets.json frameworks are authoritative; stale bin folders and declared values are ignored.
        var assets = Project("Assets", ["net6.0"]);
        RunActionTarget.Write(repo, "Assets/obj/project.assets.json", """{ "project": { "frameworks": { "net8.0": {}, "net10.0": {}, "$(Tfm)": {}, "net8.0 ": {} } } }""");
        RunActionTarget.Write(repo, "Assets/bin/Release/net7.0/Assets.dll", "");
        h.Equal("net8.0|net10.0", string.Join("|", Resolve(assets)), "assets frameworks are authoritative and de-duplicated");

        // 2. Without project.frameworks, the targets section is normalized.
        var targets = Project("Targets", []);
        RunActionTarget.Write(repo, "Targets/obj/project.assets.json", """{ "project": { "frameworks": "none" }, "targets": { ".NETCoreApp,Version=v8.0": {}, ".NETStandard,Version=v2.0/win-x64": {}, "Unknown,Version=v1": {} } }""");
        h.Equal("net8.0|netstandard2.0", string.Join("|", Resolve(targets)), "assets targets are normalized to TFMs");

        var noProject = Project("NoProject", ["net9.0"]);
        RunActionTarget.Write(repo, "NoProject/obj/project.assets.json", """{ "targets": "none" }""");
        h.Equal("net9.0", string.Join("|", Resolve(noProject)), "assets without usable sections fall back to declared frameworks");

        var scalarProject = Project("ScalarProject", ["net9.0"]);
        RunActionTarget.Write(repo, "ScalarProject/obj/project.assets.json", """{ "project": 1, "targets": {} }""");
        h.Equal("net9.0", string.Join("|", Resolve(scalarProject)), "non-object assets project and empty targets fall back to declared frameworks");

        var noFrameworks = Project("NoFrameworks", ["net9.0"]);
        RunActionTarget.Write(repo, "NoFrameworks/obj/project.assets.json", """{ "project": { "version": "1.0.0" } }""");
        h.Equal("net9.0", string.Join("|", Resolve(noFrameworks)), "assets project without frameworks falls back to declared frameworks");

        var brokenAssets = Project("BrokenAssets", ["net9.0", "$(Other)", " ", "net9.0"]);
        RunActionTarget.Write(repo, "BrokenAssets/obj/project.assets.json", "{ not json");
        h.Equal("net9.0", string.Join("|", Resolve(brokenAssets)), "malformed assets fall back to declared frameworks, skipping properties, blanks and duplicates");

        // 3. Directory.Build.props inheritance, nearest file first, ignoring test/benchmark/tooling conditions for libraries.
        RunActionTarget.Write(repo, "inherit/Directory.Build.props", """
            <Project>
              <PropertyGroup Condition="'$(IsTestProject)' == 'true'"><TargetFramework>net6.0</TargetFramework></PropertyGroup>
              <PropertyGroup Condition="'$(IsBenchmarkProject)' == 'true'"><TargetFramework>net6.0</TargetFramework></PropertyGroup>
              <PropertyGroup Condition="'$(IsToolingProject)' == 'true'"><TargetFramework>net6.0</TargetFramework></PropertyGroup>
              <PropertyGroup Condition="'$(Configuration)' == 'Release'"><TargetFrameworks>net8.0;net9.0</TargetFrameworks></PropertyGroup>
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
            </Project>
            """);
        RunActionTarget.Write(repo, "Directory.Build.props", "<Project><PropertyGroup><TargetFramework>net5.0</TargetFramework></PropertyGroup></Project>");
        var library = Project("inherit/Lib", []);
        h.Equal("net8.0|net9.0|net10.0", string.Join("|", Resolve(library)), "library inherits non-test frameworks from the nearest Directory.Build.props");
        var testProject = Project("inherit/LibTests", [], isTest: true);
        h.Equal("net6.0|net8.0|net9.0|net10.0", string.Join("|", Resolve(testProject)), "test project also inherits test-conditioned frameworks");

        RunActionTarget.Write(repo, "skip/Directory.Build.props", "<Project><PropertyGroup><Nothing /></PropertyGroup></Project>");
        var skipped = Project("skip/Inner", []);
        h.Equal("net5.0", string.Join("|", Resolve(skipped)), "a props file without frameworks continues to the parent directory");

        RunActionTarget.Write(repo, "badprops/Directory.Build.props", "<Project>");
        var badProps = Project("badprops/Inner", []);
        h.Equal("net5.0", string.Join("|", Resolve(badProps)), "an unreadable props file is skipped");

        // 4. Built output folders only when nothing else is known.
        var outsideRepo = Path.Combine(root, "outside-tfm");
        var builtPath = RunActionTarget.Write(outsideRepo, "Built/Built.csproj", "<Project />");
        RunActionTarget.Write(outsideRepo, "Built/bin/Debug/net8.0/Built.dll", "");
        RunActionTarget.Write(outsideRepo, "Built/obj/Debug/netstandard2.0/ref/Built.dll", "");
        RunActionTarget.Write(outsideRepo, "Built/bin/Debug/net9.0/Other.dll", "");
        RunActionTarget.Write(outsideRepo, "Built/bin/Debug/publish/Built.dll", "");
        var built = RunActionTarget.ProjectInfo(h, builtPath, "Built", [], false);
        h.Equal("net8.0|netstandard2.0", string.Join("|", Resolve(built, "Debug")), "bin and obj ref outputs are detected by TFM folder");
        h.Equal(0, Resolve(built, "Release").Count, "no output folders for the configuration yields no frameworks");

        var driveRootProject = RunActionTarget.ProjectInfo(h, builtPath, "Built", [], false);
        h.True(RunActionTarget.Call(h, "ResolveProjectTargetFrameworks", driveRootProject, Path.GetPathRoot(builtPath)!, "Debug") is List<string>,
            "a filesystem-root repository walks Directory.Build.props until the directory chain ends");

        // CollectEvaluatedFrameworks unions and sorts across projects.
        var collected = (List<string>)RunActionTarget.Call(h, "CollectEvaluatedFrameworks",
            RunActionTarget.ProjectInfoList(h, assets, targets, brokenAssets), repo, "Release")!;
        h.Equal("net10.0|net8.0|net9.0|netstandard2.0", string.Join("|", collected), "evaluated frameworks are unioned and sorted");
    }
}
