using System.Text;
using System.Text.Json;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests.Skills;

/// <summary>
/// Black-box tests of the distributed <c>skills/dotnet-csrun/scripts/sample-tools.cs</c> and <c>validate.cs</c> command lines:
/// argument handling, exit codes, the stdout/stderr split and the progress file. Each app is built once per test run and
/// started from its built assembly. The permutations of the underlying logic are covered in-process by
/// <see cref="CsrunSampleArtifactsTest"/> and <see cref="CsrunEngineCacheTest"/>.
/// </summary>
public class CsrunCommandLineTest : Test
{
    private const string SampleTools = "skills/dotnet-csrun/scripts/sample-tools.cs";
    private const string Validate = "skills/dotnet-csrun/scripts/validate.cs";

    public CsrunCommandLineTest(ITestOutputHelper output) : base(output)
    {
    }

    [Fact]
    public async Task Help_ShouldPrintUsageOnStderrAndExitZero_AndNoArgumentsShouldExitTwo()
    {
        using var temp = new TempDirectory();

        var help = await RunAsync(SampleTools, temp.Path, "--help");
        var none = await RunAsync(SampleTools, temp.Path);

        Assert.Equal((0, string.Empty), (help.ExitCode, help.Stdout));
        Assert.Contains("sample-tools pair", help.Stderr, StringComparison.Ordinal);
        Assert.Equal(2, none.ExitCode);
    }

    [Theory]
    [InlineData("frobnicate")]
    [InlineData("identity", "--unknown", "x")]
    [InlineData("pair", "--manifest-json", "{\"source\":\"x\"}")]
    public async Task UsageErrors_ShouldExitTwoWithUsageOnStderrAndNothingOnStdout(params string[] arguments)
    {
        using var temp = new TempDirectory();

        var result = await RunAsync(SampleTools, temp.Path, arguments);

        Assert.Equal(2, result.ExitCode);
        Assert.Equal(string.Empty, result.Stdout);
        Assert.Contains("Exit codes: 0 done, 1 failed, 2 usage error.", result.Stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Pair_ShouldWriteOnlyTheJsonPairOnStdoutAndLifecycleLinesOnStderr()
    {
        using var temp = new TempDirectory();
        var manifest = temp.File("manifest.json");
        File.WriteAllText(manifest, Csrun.Fixture("console.json"), new UTF8Encoding(false));
        var expected = SampleArtifacts.BuildExecutionPair(Csrun.Fixture("console.json"), Csrun.Image, enginePath: null);

        var result = await RunAsync(SampleTools, temp.Path, "pair", "--manifest-file", manifest, "--image", Csrun.Image);

        Assert.Equal(0, result.ExitCode);
        using var pair = JsonDocument.Parse(result.Stdout);
        Assert.Equal(expected.ManifestSha256, pair.RootElement.GetProperty("ManifestSha256").GetString());
        Assert.Equal(expected.Native, pair.RootElement.GetProperty("Native").GetString());
        Assert.Contains("[START]", result.Stderr, StringComparison.Ordinal);
        Assert.Contains("[COMPLETE]", result.Stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PowerShellStyleOptionNames_ShouldBeAccepted_AndExtractionShouldRoundTripTheIdentity()
    {
        using var temp = new TempDirectory();
        var console = Csrun.Fixture("console.json");
        var block = temp.File("block.ps1");
        File.WriteAllText(block, SampleArtifacts.BuildExecutionPair(console, Csrun.Image, enginePath: null).Docker, new UTF8Encoding(false));

        var extracted = await RunAsync(SampleTools, temp.Path, "extract-manifest", "-BlockFile", block, "--quiet");
        var identity = await RunAsync(SampleTools, temp.Path, "identity", "-ManifestJson", extracted.Stdout, "--quiet");

        Assert.Equal((0, 0), (extracted.ExitCode, identity.ExitCode));
        using var document = JsonDocument.Parse(identity.Stdout);
        Assert.Equal(SampleArtifacts.ComputeIdentity(console).ManifestSha256, document.RootElement.GetProperty("ManifestSha256").GetString());
    }

    [Fact]
    public async Task RejectedInput_ShouldExitOneWithoutStdoutOrChangingTheDocument()
    {
        using var temp = new TempDirectory();
        var document = temp.File("sample.md");
        File.WriteAllText(document, Csrun.Fixture("repair.md"), new UTF8Encoding(false));
        var before = File.ReadAllBytes(document);

        var nonLiteral = await RunAsync(SampleTools, temp.Path, "extract-manifest", "--block", "$manifest = $(throw \"must never execute\")");
        var stale = await RunAsync(SampleTools, temp.Path, "replace-region", "--path", document, "--start", "0", "--expected-source", "stale source", "--replacement-source", "x");

        Assert.Equal((1, string.Empty), (nonLiteral.ExitCode, nonLiteral.Stdout));
        Assert.Equal((1, string.Empty), (stale.ExitCode, stale.Stdout));
        Assert.Contains("[FAILED]", stale.Stderr, StringComparison.Ordinal);
        Assert.Equal(before, File.ReadAllBytes(document));
    }

    [Fact]
    public async Task ResolveEngine_ShouldReportProgressAndWarningsOnStderrAndWriteATerminalProgressFile()
    {
        using var temp = new TempDirectory();
        await using var server = MockReleaseServer.ForEngine();
        var cache = temp.File("cache");
        var progress = temp.File("resolve-progress.json");

        var first = await RunAsync(SampleTools, temp.Path, "resolve-engine", "--cache-directory", cache, "--release-api-url", server.ReleaseUrl, "--progress-file", progress);
        server.Mode = "429";
        var fallback = await RunAsync(SampleTools, temp.Path, "resolve-engine", "--cache-directory", cache, "--release-api-url", server.ReleaseUrl, "--force-refresh", "--quiet", "--no-heartbeat");

        Assert.Equal(0, first.ExitCode);
        using (var resolved = JsonDocument.Parse(first.Stdout))
        {
            Assert.Equal("GitHub", resolved.RootElement.GetProperty("Source").GetString());
        }

        Assert.Contains("[START]", first.Stderr, StringComparison.Ordinal);
        Assert.Contains("[PROGRESS]", first.Stderr, StringComparison.Ordinal);
        Assert.Contains("[COMPLETE]", first.Stderr, StringComparison.Ordinal);
        using (var snapshot = JsonDocument.Parse(File.ReadAllText(progress)))
        {
            Assert.Equal("succeeded", snapshot.RootElement.GetProperty("state").GetString());
        }

        Assert.Equal(0, fallback.ExitCode);
        using (var stale = JsonDocument.Parse(fallback.Stdout))
        {
            Assert.Equal("StaleCacheFallback", stale.RootElement.GetProperty("Source").GetString());
        }

        Assert.Contains("[WARNING]", fallback.Stderr, StringComparison.Ordinal);
        Assert.DoesNotContain("[START]", fallback.Stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ProgressFileOverlappingTheCacheDirectory_ShouldExitTwoBeforeWritingAnything()
    {
        using var temp = new TempDirectory();
        var cache = temp.File("cache");

        var result = await RunAsync(SampleTools, temp.Path, "resolve-engine", "--cache-directory", cache, "--progress-file", Path.Combine(cache, "engine.json"));

        Assert.Equal(2, result.ExitCode);
        Assert.False(Directory.Exists(cache));
    }

    [Fact]
    public async Task Validate_ShouldPrintHelpAndPassTheSkillTreeWithLifecycleLines()
    {
        using var temp = new TempDirectory();

        var help = await RunAsync(Validate, temp.Path, "--help");
        var run = await RunAsync(Validate, temp.Path, Csrun.Root);

        Assert.Equal(0, help.ExitCode);
        Assert.Contains("validate <skills/dotnet-csrun directory>", help.Stderr, StringComparison.Ordinal);
        Assert.Equal(0, run.ExitCode);
        Assert.Contains("dotnet-csrun artifacts passed:", run.Stdout, StringComparison.Ordinal);
        Assert.Contains("[START]", run.Stderr, StringComparison.Ordinal);
        Assert.Contains("[COMPLETE]", run.Stderr, StringComparison.Ordinal);
    }

    private static async Task<SkillScriptResult> RunAsync(string app, string workingDirectory, params string[] arguments)
    {
        var assembly = await BuiltSkillApp.GetAsync(app);
        return await SkillScript.RunAsync("dotnet", [assembly, .. arguments], workingDirectory, null, TestContext.Current.CancellationToken);
    }
}
