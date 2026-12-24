using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using Codebelt.Extensions.Xunit;
using Xunit;
using static Agentic.Tooling.Tests.Skills.NuGetUpdateFixture;

namespace Agentic.Tooling.Tests.Skills;

/// <summary>The dotnet-nuget-update tool's command line: feed sources without secrets, progress on stderr and in a file, overlap refusal and exit codes.</summary>
[Trait("Category", "Integration")]
public class NuGetUpdateCommandLineTest : Test
{
    public NuGetUpdateCommandLineTest(ITestOutputHelper output) : base(output)
    {
    }

    [Fact]
    public async Task Sources_ShouldListFeedsAndNeverPrintSecrets()
    {
        using var f = await NuGetUpdateFixture.CreateAsync();
        var token = TestContext.Current.CancellationToken;
        var repo = f.Repo(new()
        {
            ["NuGet.Config"] = """
                <?xml version="1.0" encoding="utf-8"?>
                <configuration>
                  <packageSources>
                    <clear />
                    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" protocolVersion="3" />
                    <add key="Private" value="https://example.invalid/v3/index.json" />
                  </packageSources>
                  <packageSourceCredentials>
                    <Private>
                      <add key="Username" value="builder" />
                      <add key="ClearTextPassword" value="TopSecretValue" />
                    </Private>
                  </packageSourceCredentials>
                </configuration>
                """,
        });
        var run = await f.ToolAsync(["sources", repo], token);
        var result = Ok(run);
        Assert.True(!run.Output.Contains("TopSecretValue") && !run.Error.Contains("TopSecretValue"), "the password stays out of the output");
        var sources = result["sources"]!.AsArray();
        Assert.True(sources.Count == 2 && (string?)sources[0]!["protocolVersion"] == "3" && sources[0]!["hasCredentials"]!.GetValue<bool>() == false, $"sources: {sources}");
        Assert.True((string?)sources[1]!["username"] == "builder" && sources[1]!["hasCredentials"]!.GetValue<bool>(), $"credentials: {sources[1]}");

        var home = f.Repo(new() { ["placeholder.txt"] = "" });
        var fallback = Ok(await f.ToolAsync(["sources"], token, new() { ["HOME"] = home, ["USERPROFILE"] = home, ["APPDATA"] = home }));
        Assert.True(fallback["configPath"] is null && (string?)fallback["sources"]![0]!["value"] == "https://api.nuget.org/v3/index.json", $"default: {fallback}");
    }

    [Fact]
    public async Task Progress_ShouldGoToStderrWhileStdoutStaysPureJson()
    {
        using var f = await NuGetUpdateFixture.CreateAsync();
        var token = TestContext.Current.CancellationToken;
        // The feed holds every answer until the tool itself records a heartbeat a full interval after its last line, so
        // each run below has a genuine silent stretch: a heartbeat line is then required, or required to be absent.
        await using var server = new FeedServer(gated: true);
        server.Package("slow.one", "1.0.0", "1.0.1");
        server.Package("slow.two", "1.0.0", "1.0.1");
        var repo = f.Repo(new() { ["Directory.Packages.props"] = Central("""<PackageVersion Include="Slow.One" Version="1.0.0" /><PackageVersion Include="Slow.Two" Version="1.0.0" />""") });
        var progressFile = Path.Combine(repo, "..", Path.GetFileName(repo) + "-progress.json");
        var run = await f.HeldUntilSilentAsync(server, progressFile, ["audit", repo, "--source", server.Url + "/flat", "--max-parallel", "1", "--heartbeat-seconds", "1", "--progress-file", progressFile], token);
        _ = Ok(run);
        foreach (var marker in new[] { "[START]", "[PROGRESS]", "[HEARTBEAT]", "[COMPLETE]", "feed reads: 2/2 done, 0 failed", "progressFile=" })
        {
            Assert.True(run.Error.Contains(marker), $"stderr lacks {marker}: {run.Error}");
        }
        Assert.True(!run.Error.Contains('\u001b'), "no terminal escape sequences");
        var progress = JsonNode.Parse(File.ReadAllText(progressFile))!;
        Assert.True((string?)progress["state"] == "succeeded" && (string?)progress["schema"] == "codebeltnet/agentic/progress/1" && (int)progress["counts"]!["completed"]! == 2, $"progress file: {progress}");

        var quietProgress = Path.Combine(repo, "..", Path.GetFileName(repo) + "-quiet-progress.json");
        var quiet = await f.HeldUntilSilentAsync(server, quietProgress, ["audit", repo, "--source", server.Url + "/flat", "--heartbeat-seconds", "1", "--quiet", "--progress-file", quietProgress], token);
        Assert.True(quiet.Code == 0 && !quiet.Error.Contains("[START]") && !quiet.Error.Contains("[PROGRESS]") && !quiet.Error.Contains("[HEARTBEAT]") && quiet.Error.Contains("[COMPLETE]"), $"quiet: {quiet.Error}");
        var silentProgress = Path.Combine(repo, "..", Path.GetFileName(repo) + "-silent-progress.json");
        var silent = await f.HeldUntilSilentAsync(server, silentProgress, ["audit", repo, "--source", server.Url + "/flat", "--max-parallel", "1", "--heartbeat-seconds", "1", "--no-heartbeat", "--progress-file", silentProgress], token);
        Assert.True(silent.Code == 0 && !silent.Error.Contains("[HEARTBEAT]") && silent.Output == quiet.Output, $"no heartbeat: {silent.Error}");
    }

    [Fact]
    public async Task ProgressFile_ShouldRejectOverlapsWithInputsAndRepositorySourceFiles()
    {
        using var f = await NuGetUpdateFixture.CreateAsync();
        var token = TestContext.Current.CancellationToken;
        var originalCentral = Central("""<PackageVersion Include="Example.Pkg" Version="1.0.0" />""");
        var originalProject = """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup><ItemGroup><PackageReference Include="Example.Pkg" /></ItemGroup></Project>""";
        var repo = f.Repo(new()
        {
            ["Directory.Packages.props"] = originalCentral,
            ["src/App/App.csproj"] = originalProject,
        });
        var updatesPath = Path.Combine(repo, "..", Path.GetFileName(repo) + "-updates.json");
        var originalUpdates = """[{"id":"Example.Pkg","from":"1.0.0","to":"1.1.0"}]""";
        File.WriteAllText(updatesPath, originalUpdates);
        var localFeed = Path.Combine(repo, "..", Path.GetFileName(repo) + "-feed");
        Directory.CreateDirectory(Path.Combine(localFeed, "example.pkg"));
        var feedIndex = Path.Combine(localFeed, "example.pkg", "index.json");
        var originalFeed = """{"versions":["1.0.0","1.1.0"]}""";
        File.WriteAllText(feedIndex, originalFeed);
        var foreignFile = Path.Combine(repo, "..", Path.GetFileName(repo) + "-foreign.json");
        File.WriteAllText(foreignFile, """{"mine":true}""");

        var applyOverlap = await f.ToolAsync(["apply", repo, "--updates-file", updatesPath, "--progress-file", updatesPath], token);
        Assert.True(applyOverlap.Code == 2 && applyOverlap.Output.Length == 0 && applyOverlap.Error.Contains("overlaps"), $"apply overlap: {applyOverlap.Code} {applyOverlap.Error}");
        Assert.True(File.ReadAllText(updatesPath) == originalUpdates, "updates file was overwritten");

        var propsPath = Path.Combine(repo, "Directory.Packages.props");
        var propsOverlap = await f.ToolAsync(["audit", repo, "--source", localFeed, "--progress-file", propsPath], token);
        Assert.True(propsOverlap.Code == 2 && propsOverlap.Output.Length == 0 && propsOverlap.Error.Contains("overlaps"), $"props overlap: {propsOverlap.Code} {propsOverlap.Error}");
        Assert.True(File.ReadAllText(propsPath) == originalCentral, "Directory.Packages.props was overwritten");

        var csprojPath = Path.Combine(repo, "src", "App", "App.csproj");
        var csprojOverlap = await f.ToolAsync(["audit", repo, "--source", localFeed, "--progress-file", csprojPath], token);
        Assert.True(csprojOverlap.Code == 2 && csprojOverlap.Output.Length == 0 && csprojOverlap.Error.Contains("overlaps"), $"csproj overlap: {csprojOverlap.Code} {csprojOverlap.Error}");
        Assert.True(File.ReadAllText(csprojPath) == originalProject, "App.csproj was overwritten");

        var feedOverlap = await f.ToolAsync(["audit", repo, "--source", localFeed, "--progress-file", feedIndex], token);
        Assert.True(feedOverlap.Code == 2 && feedOverlap.Output.Length == 0 && feedOverlap.Error.Contains("overlaps"), $"feed overlap: {feedOverlap.Code} {feedOverlap.Error}");
        Assert.True(File.ReadAllText(feedIndex) == originalFeed, "local feed file was overwritten");

        var foreignOverlap = await f.ToolAsync(["audit", repo, "--source", localFeed, "--progress-file", foreignFile], token);
        Assert.True(foreignOverlap.Code == 2 && foreignOverlap.Output.Length == 0 && foreignOverlap.Error.Contains("not a progress snapshot"), $"foreign overlap: {foreignOverlap.Code} {foreignOverlap.Error}");
        Assert.True(File.ReadAllText(foreignFile) == """{"mine":true}""", "foreign file was overwritten");
    }

    [Fact]
    public async Task Failures_ShouldHaveClearExitCodesAndUsage()
    {
        using var f = await NuGetUpdateFixture.CreateAsync();
        var token = TestContext.Current.CancellationToken;
        var missing = await f.ToolAsync(["graph", Path.Combine(f.Root, "no-such-folder")], token);
        Assert.True(missing.Code == 1 && missing.Output.Length == 0 && missing.Error.Contains("[FAILED]") && missing.Error.Contains("does not exist"), $"missing root: {missing.Code} {missing.Error}");
        foreach (var arguments in new[] { new[] { "nonsense" }, ["graph", ".", "--bogus"], ["audit", ".", "--max-parallel", "0"], ["audit", ".", "--timeout-seconds", "301"],
            ["compare", "1.0.0"], ["graph", "--package"], ["graph", ".", "--package", "a", "--package", "b"] })
        {
            var run = await f.ToolAsync(arguments, token);
            Assert.True(run.Code == 2 && run.Output.Length == 0 && run.Error.Contains("nuget-update audit <repo-root>"), $"{string.Join(' ', arguments)}: exit {run.Code} {run.Error}");
        }
        var help = await f.ToolAsync(["--help"], token);
        Assert.True(help.Code == 0 && help.Error.Contains("nuget-update update <repo-root>"), $"help: {help.Code}");
    }
}
