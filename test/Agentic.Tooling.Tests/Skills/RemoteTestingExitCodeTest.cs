using System.Text;
using Codebelt.Agentic.Cli.DotnetRemoteTesting;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests.Skills;

/// <summary>
/// In-process tests of how <c>remote-test</c> selects its public exit code. The numbers are the contract callers branch on,
/// so they are written as literals. Codes that need the real command line are covered by <see cref="RemoteTestingCommandLineTest"/>.
/// </summary>
public sealed class RemoteTestingExitCodeTest(ITestOutputHelper output) : Test(output)
{
    [Theory]
    [InlineData(nameof(FailureKind.None), 0)]
    [InlineData(nameof(FailureKind.TestFailure), 1)]
    [InlineData(nameof(FailureKind.Configuration), 3)]
    [InlineData(nameof(FailureKind.UnsupportedEnvironment), 4)]
    [InlineData(nameof(FailureKind.DockerUnavailable), 5)]
    [InlineData(nameof(FailureKind.ImageResolution), 6)]
    [InlineData(nameof(FailureKind.SdkIncompatibility), 7)]
    [InlineData(nameof(FailureKind.SourceStaging), 8)]
    [InlineData(nameof(FailureKind.Restore), 9)]
    [InlineData(nameof(FailureKind.Compilation), 10)]
    [InlineData(nameof(FailureKind.TestHost), 11)]
    [InlineData(nameof(FailureKind.ResultProcessing), 12)]
    [InlineData(nameof(FailureKind.Cleanup), 13)]
    [InlineData(nameof(FailureKind.Cancelled), 14)]
    [InlineData(nameof(FailureKind.ReleaseMetadataUnavailable), 15)]
    public void ToExitCode_ShouldReturnThePublicNumberOfEachFailureKind(string kind, int expected)
    {
        Assert.Equal(expected, (int)FailureClassifier.ToExitCode(Enum.Parse<FailureKind>(kind)));
    }

    [Fact]
    public void ToExitCode_ShouldNotShareACodeBetweenFailureKinds()
    {
        // An unmapped kind falls back to the result-processing code and would collide with it.
        var codes = Enum.GetValues<FailureKind>().Select(FailureClassifier.ToExitCode).ToList();

        Assert.Equal(codes.Count, codes.Distinct().Count());
    }

    [Theory]
    [InlineData("staging:1", 1, false, 0, 0, 8)]
    [InlineData("restore:1", 1, false, 0, 0, 9)]
    [InlineData("restore:0 build:1", 1, false, 0, 0, 10)]
    [InlineData("restore:0 build:0 test:1", 1, false, 3, 1, 1)]
    [InlineData("restore:0 build:0 test:1", 1, false, 0, 0, 11)]
    [InlineData("restore:0 build:0", 137, false, 0, 0, 11)]
    [InlineData("restore:0 build:0 test:0", 0, false, 0, 0, 12)]
    [InlineData("restore:0 build:0 test:0", 0, false, 3, 0, 0)]
    [InlineData("restore:1", 1, true, 0, 0, 14)]
    public void ContainerOutcome_ShouldSelectTheExitCodeOfTheFirstFailedPhase(string phases, int containerExitCode, bool cancelled, int total, int failed, int expected)
    {
        var log = string.Concat(phases.Split(' ').Select(phase => $"##RT_PHASE_END:{phase}##\n"));
        var results = new TestRunResult { Total = total, Passed = total - failed, Failed = failed, TrxFilesParsed = total > 0 ? 1 : 0 };

        var outcome = FailureClassifier.Classify(FailureClassifier.ParsePhaseMarkers(log), containerExitCode, cancelled, results);

        Assert.Equal(expected, (int)FailureClassifier.ToExitCode(outcome.Kind));
    }

    [Theory]
    [InlineData("""{ "version": "1", "environments": [ { "name": "wsl-env", "type": "wsl", "wslDistribution": "Ubuntu" } ] }""", 3)]
    [InlineData(null, 15)]
    public async Task Plan_ShouldTellAnUnusableConfigurationFromUnavailableReleaseMetadata(string? configuration, int expected)
    {
        using var workspace = new TempDirectory();
        if (configuration is not null)
        {
            await File.WriteAllTextAsync(workspace.File("testenvironments.json"), configuration, new UTF8Encoding(false), TestContext.Current.CancellationToken);
        }

        // Offline with an empty cache, so neither case touches the network or Docker.
        var exitCode = await RemoteTestProgram.RunAsync(["plan", "--repo-root", workspace.Path, "--cache-root", workspace.File("cache"), "--offline", "--json", "--quiet", "--no-heartbeat"]);

        Assert.Equal(expected, exitCode);
    }
}
