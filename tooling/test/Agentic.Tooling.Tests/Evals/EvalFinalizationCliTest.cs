using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Agentic.Evals;
using Agentic.Tooling.Tests.Skills;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests.Evals;

/// <summary>
/// Black-box test of the package's <c>eval-runner finalize</c> and <c>report</c> commands: each reports a start, timed
/// heartbeats and exactly one terminal line on stderr, mirrors them into a progress snapshot, and keeps stdout for the
/// JSON result alone, whether the step succeeds or fails.
/// </summary>
public sealed partial class EvalFinalizationCliTest(ITestOutputHelper output) : Test(output)
{
    [Fact]
    public async Task Report_ShouldReportItsStartAndFailureAndKeepStdoutEmptyWhenTheIterationIsNotAPackage()
    {
        var ct = TestContext.Current.CancellationToken;
        using var package = await RunnerOwnedPackage.CreateAsync(ct, new RunnerOwnedPackageOptions(EvalCount: 1, WithConfirmationEval: false));
        using var notAPackage = new TempDirectory();

        var run = await RunAsync(package, ["report", "--iteration", notAPackage.Path], ct);

        Assert.Equal(2, run.ExitCode);
        Assert.Equal(string.Empty, run.Stdout.Trim());
        Assert.Matches(@"(?m)^\[START\] eval-runner report \|", run.Stderr);
        Assert.Single(Regex.Matches(run.Stderr, @"(?m)^\[(COMPLETE|FAILED|CANCELLED)\] eval-runner report "));
        Assert.Matches(@"(?m)^\[FAILED\] eval-runner report \|", run.Stderr);
        Assert.Equal("failed", PackageIntegrity.JsonText(EvalPaths.ReadJsonNode(SnapshotPath(run.Stderr))["state"]));
    }

    [Fact]
    public async Task Finalize_ShouldHeartbeatAndEndWithOneTerminalLineThatMatchesItsResult()
    {
        var ct = TestContext.Current.CancellationToken;
        using var package = await RunnerOwnedPackage.CreateFrozenAsync(ct);
        package.WriteGrading(package.ValidGrading());

        // Report generation needs Python and skill-creator: where the host lacks them finalization fails, and either
        // outcome must still be reported exactly once and agree with the exit code, the snapshot and stdout.
        var run = await RunAsync(package, ["finalize", "--iteration", package.Iteration], ct);

        Assert.Matches(@"(?m)^\[START\] eval-runner finalize \|", run.Stderr);
        Assert.Matches(@"(?m)^\[HEARTBEAT\] eval-runner finalize \| finalizing the package", run.Stderr);
        Assert.Single(Regex.Matches(run.Stderr, @"(?m)^\[(COMPLETE|FAILED|CANCELLED)\] eval-runner finalize "));
        var state = PackageIntegrity.JsonText(EvalPaths.ReadJsonNode(SnapshotPath(run.Stderr))["state"]);
        Assert.StartsWith(Path.Combine(package.Iteration, "progress"), SnapshotPath(run.Stderr), StringComparison.Ordinal);
        if (run.ExitCode == 0)
        {
            Assert.Matches(@"(?m)^\[COMPLETE\] eval-runner finalize \|", run.Stderr);
            Assert.Equal("succeeded", state);
            Assert.Equal(EvalSchemas.Finalization, PackageIntegrity.JsonText(JsonNode.Parse(run.Stdout)!["schema"]));
        }
        else
        {
            Assert.Equal(2, run.ExitCode);
            Assert.Matches(@"(?m)^\[FAILED\] eval-runner finalize \|", run.Stderr);
            Assert.Equal("failed", state);
            Assert.Equal(string.Empty, run.Stdout.Trim());
        }
    }

    private static Task<SkillScriptResult> RunAsync(RunnerOwnedPackage package, string[] arguments, CancellationToken ct) => SkillScript.RunAsync(
        DotnetHost.Resolve(),
        [Path.Combine(package.Tools, NativeEvalRunners.CliRelativePath), .. arguments],
        package.Iteration,
        new Dictionary<string, string> { ["AGENTIC_RUNNER_HEARTBEAT_SECONDS"] = "0.05" },
        ct);

    private static string SnapshotPath(string stderr) => SnapshotPattern().Match(stderr) is { Success: true } match
        ? match.Groups[1].Value
        : throw new Xunit.Sdk.XunitException($"No snapshot path in: {stderr}");

    [GeneratedRegex(@"(?m)^\[START\] eval-runner \w+ \| iteration .+? \| snapshot (.+?) \| elapsed")]
    private static partial Regex SnapshotPattern();
}
