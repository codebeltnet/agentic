using System.Globalization;
using System.Text;
using System.Text.Json;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests.Skills;

/// <summary>
/// Black-box tests of the distributed <c>remote-test</c> capability, offline:
/// release metadata and the multi-SDK runner tags come from fixture files, so environment derivation, selection,
/// compatibility and the plan's Docker arguments are deterministic. Nothing here pulls an image or starts a container;
/// a full <c>run</c> finds a stand-in <c>docker</c> on its <c>PATH</c>.
/// </summary>
[Trait("Category", "Integration")]
public sealed class RemoteTestingCommandLineTest(ITestOutputHelper output) : Test(output)
{
    private const string Tool = "remote-test";
    private static readonly UTF8Encoding Utf8 = new(false);

    private const string ReleasesIndex = """
        {
          "releases-index": [
            { "channel-version": "11.0", "latest-sdk": "11.0.100-preview.6.26359.118", "support-phase": "preview", "release-type": "sts" },
            { "channel-version": "10.0", "latest-sdk": "10.0.302", "support-phase": "active", "release-type": "lts", "eol-date": "2028-11-14" },
            { "channel-version": "9.0", "latest-sdk": "9.0.316", "support-phase": "maintenance", "release-type": "sts", "eol-date": "2026-11-10" },
            { "channel-version": "7.0", "latest-sdk": "7.0.410", "support-phase": "eol", "release-type": "sts" }
          ]
        }
        """;

    [Fact]
    public async Task SelfTest_ShouldPassEveryInternalCheck()
    {
        var result = await RunAsync("--self-test");

        Assert.Equal(0, result.ExitCode);
        Assert.Matches(@"Self-test: \d+ passed, 0 failed", result.Stdout);
    }

    [Fact]
    public async Task List_ShouldDeriveSupportedChannelsFromReleaseMetadataWhenNothingIsConfigured()
    {
        using var workspace = new TempDirectory();
        var index = Write(workspace, "releases-index.json", ReleasesIndex);

        var list = await RunAsync("list", "--repo-root", workspace.Path, "--offline", "--releases-index-file", index, "--json");

        Assert.Equal(0, list.ExitCode);
        Assert.Contains("[START]", list.Stderr, StringComparison.Ordinal);
        Assert.Contains("[COMPLETE]", list.Stderr, StringComparison.Ordinal);
        var images = Json(list).GetProperty("environments").EnumerateArray().ToDictionary(e => e.GetProperty("name").GetString()!, e => e.GetProperty("image").GetString());
        Assert.Equal(["dotnet-10-lts", "dotnet-11-preview", "dotnet-9-sts"], images.Keys.Order(StringComparer.Ordinal));
        Assert.Equal("mcr.microsoft.com/dotnet/sdk:11.0.100-preview.6", images["dotnet-11-preview"]);
        Assert.Equal("mcr.microsoft.com/dotnet/sdk:10.0.302", images["dotnet-10-lts"]);
    }

    [Fact]
    public async Task List_ShouldTreatTestEnvironmentsJsonAsAuthoritativeAndReportWhatItCannotRun()
    {
        using var workspace = new TempDirectory();
        Write(workspace, "testenvironments.json", """
            {
              "version": "1",
              "environments": [
                { "name": "ci-docker", "type": "docker", "dockerImage": "mcr.microsoft.com/dotnet/sdk:10.0" },
                { "name": "wsl-env", "type": "wsl", "wslDistribution": "Ubuntu" }
              ]
            }
            """);

        var list = await RunAsync("list", "--repo-root", workspace.Path, "--json");
        var named = await RunAsync("plan", "--repo-root", workspace.Path, "-e", "wsl-env", "--offline", "--json");

        var document = Json(list);
        Assert.Equal(["ci-docker"], document.GetProperty("environments").EnumerateArray().Select(e => e.GetProperty("name").GetString()));
        Assert.Contains("wsl-env", document.GetProperty("unsupported").EnumerateArray().Select(e => e.GetProperty("name").GetString()));
        Assert.Equal(4, named.ExitCode);
        Assert.Equal("UnsupportedEnvironment", Json(named).GetProperty("failureKind").GetString());
    }

    [Fact]
    public async Task List_ShouldReportAnEnvironmentWithBothAnImageAndADockerfile()
    {
        using var workspace = new TempDirectory();
        Write(workspace, "testenvironments.json", """{ "version": "1", "environments": [ { "name": "x", "type": "docker", "dockerImage": "a", "dockerFile": "b" } ] }""");

        var list = await RunAsync("list", "--repo-root", workspace.Path, "--json");

        Assert.Contains("CONFLICTING_DOCKER_SOURCE", Json(list).GetProperty("configDiagnostics").EnumerateArray().Select(d => d.GetProperty("code").GetString()));
    }

    [Fact]
    public async Task Plan_ShouldSelectTheChannelFromTheTargetFrameworkAndRunItUnprivilegedWithoutTheDockerSocket()
    {
        using var workspace = new TempDirectory();
        var index = Write(workspace, "releases-index.json", ReleasesIndex);
        Write(workspace, "test/Foo/Foo.csproj", "<Project><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>");

        var named = await RunAsync("plan", "--repo-root", workspace.Path, "-e", "dotnet-10-lts", "--offline", "--releases-index-file", index, "--json");
        var automatic = await RunAsync("plan", "--repo-root", workspace.Path, "--offline", "--releases-index-file", index, "--json");

        var plan = Json(named);
        var arguments = plan.GetProperty("dockerRunArgs").EnumerateArray().Select(a => a.GetString()).ToList();
        Assert.Equal("mcr.microsoft.com/dotnet/sdk:10.0.302", plan.GetProperty("image").GetProperty("reference").GetString());
        Assert.Contains("--rm", arguments);
        Assert.DoesNotContain("--privileged", arguments);
        Assert.DoesNotContain("docker.sock", named.Stdout, StringComparison.OrdinalIgnoreCase);

        Assert.Equal(0, automatic.ExitCode);
        var environment = Json(automatic).GetProperty("environment");
        Assert.Equal("dotnet-10-lts", environment.GetProperty("name").GetString());
        Assert.Contains("net10.0", environment.GetProperty("selectionReason").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Plan_ShouldAskInsteadOfGuessingWhenTheRepositoryCannotChooseAnEnvironment()
    {
        using var workspace = new TempDirectory();
        var index = Write(workspace, "releases-index.json", ReleasesIndex);
        Write(workspace, "two/testenvironments.json", """
            {
              "version": "1",
              "environments": [
                { "name": "noble", "type": "docker", "dockerImage": "mcr.microsoft.com/dotnet/sdk:10.0-noble" },
                { "name": "alpine", "type": "docker", "dockerImage": "mcr.microsoft.com/dotnet/sdk:10.0-alpine" }
              ]
            }
            """);
        Write(workspace, "netstandard/src/Lib/Lib.csproj", "<Project><PropertyGroup><TargetFramework>netstandard2.0</TargetFramework></PropertyGroup></Project>");

        var two = await RunAsync("plan", "--repo-root", workspace.File("two"), "--offline", "--json");
        var netstandard = await RunAsync("plan", "--repo-root", workspace.File("netstandard"), "--offline", "--releases-index-file", index, "--json");

        Assert.Equal(16, two.ExitCode);
        Assert.Equal("SelectionRequired", Json(two).GetProperty("failureKind").GetString());
        Assert.Equal(["alpine", "noble"], Json(two).GetProperty("candidates").EnumerateArray().Select(c => c.GetString()).Order(StringComparer.Ordinal));
        Assert.Equal(16, netstandard.ExitCode);
        Assert.Equal("SelectionRequired", Json(netstandard).GetProperty("failureKind").GetString());
    }

    [Fact]
    public async Task Plan_ShouldCoverAMultiTargetedRepositoryWithTheTightestMultiSdkRunner()
    {
        using var workspace = new TempDirectory();
        var index = Write(workspace, "releases-index.json", ReleasesIndex);
        var tags = Write(workspace, "multi-sdk-tags.json", """{ "count": 4, "results": [ { "name": "10" }, { "name": "9-10" }, { "name": "8-9-10-11" }, { "name": "8.0-9.0-10.0-11.0" } ] }""");
        Write(workspace, "repo/test/Multi/Multi.csproj", "<Project><PropertyGroup><TargetFrameworks>net9.0;net10.0</TargetFrameworks></PropertyGroup></Project>");
        string[] offline = ["--offline", "--releases-index-file", index, "--multi-sdk-tags-file", tags, "--json"];

        var multi = await RunAsync(["plan", "--repo-root", workspace.File("repo"), .. offline]);
        var narrowed = await RunAsync(["plan", "--repo-root", workspace.File("repo"), "-f", "net10.0", .. offline]);
        var forced = await RunAsync("plan", "--repo-root", workspace.File("repo"), "-e", "dotnet-10-lts", "--offline", "--releases-index-file", index, "--json");

        Assert.Equal(0, multi.ExitCode);
        Assert.Equal("ubuntu-testrunner-9-10", Json(multi).GetProperty("environment").GetProperty("name").GetString());
        Assert.Equal("codebeltnet/ubuntu-testrunner:9-10", Json(multi).GetProperty("image").GetProperty("reference").GetString());
        Assert.True(Json(multi).GetProperty("compatibility").GetProperty("compatible").GetBoolean());
        Assert.Equal(0, narrowed.ExitCode);
        Assert.Equal("dotnet-10-lts", Json(narrowed).GetProperty("environment").GetProperty("name").GetString());
        Assert.Equal(7, forced.ExitCode);
        Assert.False(Json(forced).GetProperty("compatibility").GetProperty("compatible").GetBoolean());
        Assert.Contains("ubuntu-testrunner", Json(forced).GetProperty("compatibility").GetProperty("reason").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ProgressFile_ShouldRecordTheOutcomeQuietlyAndRefuseInputsForeignFilesAndTheCache()
    {
        using var workspace = new TempDirectory();
        var index = Write(workspace, "releases-index.json", ReleasesIndex);
        var foreign = Write(workspace, "foreign.json", """{"hello":"world"}""");
        Write(workspace, "test/Foo/Foo.csproj", "<Project><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>");
        var progress = workspace.File("remote-test-progress.json");
        string[] list = ["list", "--repo-root", workspace.Path, "--offline", "--releases-index-file", index];

        var quiet = await RunAsync("plan", "--repo-root", workspace.Path, "--offline", "--releases-index-file", index, "--json", "--quiet", "--no-heartbeat", "--progress-file", progress);
        var overInput = await RunAsync([.. list, "--progress-file", index]);
        var overForeign = await RunAsync([.. list, "--progress-file", foreign]);
        var inCache = await RunAsync([.. list, "--cache-root", workspace.File("cache"), "--progress-file", workspace.File("cache/p.json")]);

        Assert.Equal(0, quiet.ExitCode);
        Assert.DoesNotContain("[START]", quiet.Stderr, StringComparison.Ordinal);
        Assert.Contains("[COMPLETE]", quiet.Stderr, StringComparison.Ordinal);
        using (var snapshot = JsonDocument.Parse(File.ReadAllText(progress)))
        {
            Assert.Equal("codebeltnet/agentic/progress/1", snapshot.RootElement.GetProperty("schema").GetString());
            Assert.Equal("succeeded", snapshot.RootElement.GetProperty("state").GetString());
        }

        Assert.Equal(2, overInput.ExitCode);
        Assert.Equal(ReleasesIndex, File.ReadAllText(index));
        Assert.Equal(2, overForeign.ExitCode);
        Assert.Equal("""{"hello":"world"}""", File.ReadAllText(foreign));
        Assert.Equal(2, inCache.ExitCode);
    }

    [Theory]
    [InlineData("", 0, 0, false)]
    [InlineData("Error: No such container", 0, 0, false)]
    [InlineData("Error: cannot remove container: device or resource busy", 0, 13, true)]
    [InlineData("Error: cannot remove container: device or resource busy", 1, 1, true)]
    public async Task Run_ShouldReportAContainerItCouldNotRemoveWithoutHidingFailedTests(string removalError, int failedTests, int expected, bool leftover)
    {
        using var workspace = new TempDirectory();
        Write(workspace, "repo/testenvironments.json", """{ "version": "1", "environments": [ { "name": "ci", "type": "docker", "dockerImage": "example/sdk:10.0" } ] }""");
        Write(workspace, "repo/test/Foo/Foo.csproj", "<Project><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>");
        var environment = new Dictionary<string, string>
        {
            ["PATH"] = InstallFakeDocker(workspace) + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH"),
            ["FAKE_DOCKER_RM_ERROR"] = removalError,
            ["FAKE_DOCKER_FAILED_TESTS"] = failedTests.ToString(CultureInfo.InvariantCulture),
        };

        var run = await RunAsync(environment, "run", "--repo-root", workspace.File("repo"), "--cache-root", workspace.File("cache"), "--offline", "--json");

        Assert.True(expected == run.ExitCode, $"exit {run.ExitCode}: {run.Stdout} {run.Stderr}");
        var cleanup = Json(run).GetProperty("cleanup");
        Assert.Equal(!leftover, cleanup.GetProperty("containerRemoved").GetBoolean());
        Assert.True(cleanup.GetProperty("workspaceRemoved").GetBoolean());
        var leftovers = cleanup.GetProperty("leftovers").EnumerateArray().Select(e => e.GetString()!).ToList();
        if (leftover)
        {
            Assert.StartsWith("container:dotnet-remote-testing-", Assert.Single(leftovers), StringComparison.Ordinal);
        }
        else
        {
            Assert.Empty(leftovers);
        }
    }

    // The fake process acts as Docker under that name. It is copied, not wrapped in a script, because a Windows batch
    // file cannot carry the multi-line container command.
    private static string InstallFakeDocker(TempDirectory workspace)
    {
        var bin = Directory.CreateDirectory(workspace.File("bin")).FullName;
        foreach (var file in Directory.EnumerateFiles(Path.GetDirectoryName(FakeProcess.Executable)!))
        {
            File.Copy(file, Path.Combine(bin, file == FakeProcess.Executable ? "docker" + Path.GetExtension(file) : Path.GetFileName(file)));
        }

        return bin;
    }

    private static string Write(TempDirectory workspace, string relative, string text)
    {
        var path = workspace.File(relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text, Utf8);
        return path;
    }

    // stdout carries one JSON document, possibly after a line of text.
    private static JsonElement Json(SkillScriptResult result) => JsonDocument.Parse(result.Stdout[result.Stdout.IndexOf('{')..]).RootElement;

    private static Task<SkillScriptResult> RunAsync(params string[] arguments) => RunAsync(null, arguments);

    private static async Task<SkillScriptResult> RunAsync(Dictionary<string, string>? environment, params string[] arguments)
    {
        var assembly = AgenticCli.Command(Tool);
        return await SkillScript.RunAsync("dotnet", [.. assembly, .. arguments], SkillScript.Path("skills/dotnet-remote-testing"), environment, TestContext.Current.CancellationToken);
    }
}
