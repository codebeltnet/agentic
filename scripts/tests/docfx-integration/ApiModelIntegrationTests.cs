using System.Collections;

// Wave 7A real-SDK integration tests: BuildDocfxProjects (empty list, real multi-TFM build with and without
// strong-name signing flag, and real failing C# build) feeding directly into multi-TFM DiscoverApi.
internal static class ApiModelIntegrationTests
{
    public static void Run(DocfxTestHost h)
    {
        var root = RunActionTarget.NewTempRoot("docfx-apimodel-int");
        try
        {
            BuildAndDiscoverMultiTfm(h, root);
            BuildFailure(h, root);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static (bool Ok, string Output) CallBuild(DocfxTestHost h, IList projects, string repoRoot,
        string configuration, bool hasStrongNameKey, int parallelism, object processRunner)
    {
        var result = ApiDiscoveryTarget.Call(h, "BuildDocfxProjects",
            projects, repoRoot, configuration, hasStrongNameKey, parallelism, processRunner)!;
        var ok = (bool)result.GetType().GetField("Item1")!.GetValue(result)!;
        var output = (string)result.GetType().GetField("Item2")!.GetValue(result)!;
        return (ok, output);
    }

    private static void BuildAndDiscoverMultiTfm(DocfxTestHost h, string root)
    {
        var repo = Path.Combine(root, "multi");
        var projPath = RunActionTarget.Write(repo, "src/DemoLib/DemoLib.csproj", """
        <Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup>
            <TargetFrameworks>net10.0;netstandard2.0</TargetFrameworks>
            <LangVersion>latest</LangVersion>
            <ImplicitUsings>enable</ImplicitUsings>
            <Nullable>enable</Nullable>
          </PropertyGroup>
        </Project>
        """);
        RunActionTarget.Write(repo, "src/DemoLib/Greeter.cs", """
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

        var runner = h.InvokeStatic(h.Type("DocfxProcessRunner"), "ForOptions",
            ProcessUnderTest.ParseOptions(h, "--build-api-model", "--quiet"),
            TimeSpan.FromMinutes(5))!;

        // Empty project list returns success without launching dotnet.
        var empty = CallBuild(h, RunActionTarget.ProjectInfoList(h), repo, "Release", false, 1, runner);
        h.True(empty.Ok && empty.Output == string.Empty, "empty library list succeeds immediately");
        var countsAfterEmpty = (Dictionary<string, int>)h.InvokeInstance(runner, "SnapshotCounts")!;
        h.Equal(0, countsAfterEmpty["dotnet"], "empty build launches zero dotnet processes");

        var proj = RunActionTarget.ProjectInfo(h, projPath, "DemoLib", ["net10.0", "netstandard2.0"], false);
        var list = RunActionTarget.ProjectInfoList(h, proj);

        // Real multi-TFM build without root .snk (passes -p:SkipSignAssembly=true).
        var built = CallBuild(h, list, repo, "Release", false, 1, runner);
        h.True(built.Ok, $"multi-TFM build succeeded: {built.Output}");

        // Real build with hasStrongNameKey=true (omits -p:SkipSignAssembly=true).
        var builtSignedFlag = CallBuild(h, list, repo, "Release", true, 1, runner);
        h.True(builtSignedFlag.Ok, $"build with hasStrongNameKey=true succeeded: {builtSignedFlag.Output}");

        // DiscoverApi across all TFMs vs explicit net10.0.
        var reportAll = h.New("Report");
        var argsAll = new object?[] { list, repo, "Release", null, reportAll, null };
        var modelAll = ApiDiscoveryTarget.CallWithOut(h, "DiscoverApi", argsAll)!;
        var allTargets = ((IEnumerable)h.GetObj(modelAll, "RequiredExampleTargets")!).Cast<object>()
            .Select(t => h.Get<string>(t, "Uid")).ToList();
        h.Equal("net10.0,netstandard2.0", string.Join(",", (List<string>)argsAll[5]!), "discovers both built TFMs");
        h.True(allTargets.Contains("DemoLib.Greeter"), "discovers common Greeter type");
        h.True(allTargets.Contains("DemoLib.NetStandardOnlyHelper"), "discovers conditional netstandard2.0 type");

        var reportNet10 = h.New("Report");
        var argsNet10 = new object?[] { list, repo, "Release", "net10.0", reportNet10, null };
        var modelNet10 = ApiDiscoveryTarget.CallWithOut(h, "DiscoverApi", argsNet10)!;
        var net10Targets = ((IEnumerable)h.GetObj(modelNet10, "RequiredExampleTargets")!).Cast<object>()
            .Select(t => h.Get<string>(t, "Uid")).ToList();
        h.Equal("net10.0", string.Join(",", (List<string>)argsNet10[5]!), "explicit framework discovers only net10.0");
        h.True(net10Targets.Contains("DemoLib.Greeter"), "net10.0 discovers Greeter");
        h.False(net10Targets.Contains("DemoLib.NetStandardOnlyHelper"), "net10.0 omits netstandard2.0-only type");
    }

    private static void BuildFailure(DocfxTestHost h, string root)
    {
        var repo = Path.Combine(root, "broken");
        var projPath = RunActionTarget.Write(repo, "src/Broken/Broken.csproj", """
        <Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup>
            <TargetFramework>net10.0</TargetFramework>
          </PropertyGroup>
        </Project>
        """);
        RunActionTarget.Write(repo, "src/Broken/Bad.cs", "namespace Broken; public class Bad { public int X = \"not-an-int\"; }");

        var runner = h.InvokeStatic(h.Type("DocfxProcessRunner"), "ForOptions",
            ProcessUnderTest.ParseOptions(h, "--build-api-model", "--quiet"),
            TimeSpan.FromMinutes(5))!;
        var proj = RunActionTarget.ProjectInfo(h, projPath, "Broken", ["net10.0"], false);
        var failed = CallBuild(h, RunActionTarget.ProjectInfoList(h, proj), repo, "Release", false, 1, runner);
        h.False(failed.Ok, "broken C# project causes BuildDocfxProjects to return Ok=false");
        h.Contains("CS0029", failed.Output, "build failure output preserves compiler diagnostic");
    }
}
