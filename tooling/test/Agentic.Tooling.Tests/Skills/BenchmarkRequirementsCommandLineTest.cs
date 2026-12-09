using System.Text.Json;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests.Skills;

/// <summary>
/// Black-box tests of the distributed, read-only <c>skills/dotnet-benchmark/scripts/check-benchmark-requirements.cs</c>
/// harness detector against a fixture repository with a centrally configured benchmark runner and an existing report.
/// </summary>
public sealed class BenchmarkRequirementsCommandLineTest(ITestOutputHelper output) : Test(output)
{
    private const string Tool = "skills/dotnet-benchmark/scripts/check-benchmark-requirements.cs";

    [Fact]
    public async Task Detector_ShouldRecognizeTheHarnessAndTheReportThatWouldSkipTheRequestedBenchmark()
    {
        using var repository = Fixture();
        var progress = repository.File("progress.json");

        var run = await RunAsync(repository.Path, "--repo-root", repository.Path, "--benchmark-type", "Acme.Core.WidgetBenchmark", "--skip-sdk-check", "--progress-file", progress);

        Assert.Equal(0, run.ExitCode);
        var detected = JsonDocument.Parse(run.Stdout).RootElement;
        Assert.Equal("sln", detected.GetProperty("solutionFormat").GetString());
        Assert.True(detected.GetProperty("centralPackageManagement").GetBoolean());
        Assert.True(detected.GetProperty("centralizesBenchmarkConventions").GetBoolean());
        Assert.Equal("skipped", detected.GetProperty("sdk").GetProperty("status").GetString());
        Assert.Equal(1, detected.GetProperty("benchmarkProjects").GetArrayLength());
        Assert.True(detected.GetProperty("harnessReady").GetBoolean());
        var runner = detected.GetProperty("runner");
        Assert.Equal("bdn-runner", runner.GetProperty("name").GetString());
        Assert.True(runner.GetProperty("skipBenchmarksWithReports").GetBoolean());
        Assert.True(runner.GetProperty("usesSlimJob").GetBoolean());
        Assert.Contains("CoreRuntime.Core90", runner.GetProperty("configuredRuntimes").EnumerateArray().Select(e => e.GetString()));
        Assert.True(detected.GetProperty("reports").GetProperty("wouldSkipRequestedBenchmark").GetBoolean());
        Assert.Equal(1, detected.GetProperty("reports").GetProperty("matchingReportFiles").GetArrayLength());
        Assert.Contains("[START]", run.Stderr, StringComparison.Ordinal);
        Assert.Contains("[COMPLETE]", run.Stderr, StringComparison.Ordinal);
        using var snapshot = JsonDocument.Parse(File.ReadAllText(progress));
        Assert.Equal("succeeded", snapshot.RootElement.GetProperty("state").GetString());
    }

    [Fact]
    public async Task Detector_ShouldProbeTheInstalledSdkQuietlyWithPowerShellStyleOptions()
    {
        using var repository = Fixture();

        var run = await RunAsync(repository.Path, "-RepoRoot", repository.Path, "--quiet", "--no-heartbeat");

        Assert.Equal(0, run.ExitCode);
        var sdk = JsonDocument.Parse(run.Stdout).RootElement.GetProperty("sdk");
        Assert.True(sdk.GetProperty("available").GetBoolean());
        Assert.Equal("available", sdk.GetProperty("status").GetString());
        Assert.DoesNotContain("[START]", run.Stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ProgressFile_ShouldRefuseToOverwriteARepositoryFile()
    {
        using var repository = Fixture();
        var packages = repository.File("Directory.Packages.props");
        var before = File.ReadAllText(packages);

        var run = await RunAsync(repository.Path, "--repo-root", repository.Path, "--skip-sdk-check", "--progress-file", packages);

        Assert.Equal(2, run.ExitCode);
        Assert.Equal(before, File.ReadAllText(packages));
    }

    private static TempDirectory Fixture()
    {
        var repository = new TempDirectory();
        void Write(string relative, string text)
        {
            var path = repository.File(relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, text);
        }

        Write("Acme.sln", string.Empty);
        Write("Directory.Packages.props", """<Project><ItemGroup><PackageVersion Include="BenchmarkDotNet" Version="1.0.0" /></ItemGroup></Project>""");
        Write("Directory.Build.props", """<Project><PropertyGroup><IsBenchmarkProject>false</IsBenchmarkProject><IsToolingProject>false</IsToolingProject></PropertyGroup></Project>""");
        Write("tuning/Acme.Core.Benchmarks/Acme.Core.Benchmarks.csproj", """<Project Sdk="Microsoft.NET.Sdk" />""");
        Write("tooling/bdn-runner/bdn-runner.csproj", """<Project Sdk="Microsoft.NET.Sdk"><ItemGroup><PackageReference Include="Codebelt.Extensions.BenchmarkDotNet.Console" /></ItemGroup></Project>""");
        Write("tooling/bdn-runner/Program.cs", "using Codebelt.Extensions.BenchmarkDotNet; using Codebelt.Extensions.BenchmarkDotNet.Console; using BenchmarkDotNet.Environments; public class Program { public static void Main(string[] args) { BenchmarkProgram.Run(args, o => { o.SkipBenchmarksWithReports = true; o.ConfigureBenchmarkDotNet(c => { var slimJob = BenchmarkWorkspaceOptions.Slim; return c.AddJob(slimJob.WithRuntime(CoreRuntime.Core90)); }); }); } }");
        Write("reports/tuning/Acme.Core.WidgetBenchmark-report-github.md", "# existing report");
        return repository;
    }

    private static async Task<SkillScriptResult> RunAsync(string workingDirectory, params string[] arguments)
    {
        var assembly = await BuiltSkillApp.GetAsync(Tool);
        return await SkillScript.RunAsync("dotnet", [assembly, .. arguments], workingDirectory, null, TestContext.Current.CancellationToken);
    }
}
