using System.Text;
using System.Text.RegularExpressions;
using Agentic.Evals;
using Agentic.Tooling.Execution;
using Agentic.Tooling.Tests.Skills;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests.Evals;

/// <summary>
/// Black-box test of the package's <c>eval-runner finalize</c> and <c>report</c> commands: each reports a start, timed
/// heartbeats and exactly one terminal line on stderr, mirrors them into a progress snapshot, and keeps stdout for the
/// JSON result alone.
/// </summary>
[Trait("Category", "Integration")]
public sealed partial class EvalFinalizationCliTest(ITestOutputHelper output) : Test(output)
{
    [Fact]
    public async Task Report_ShouldReportItsStartAndFailureAndKeepStdoutEmptyWhenTheIterationIsNotAPackage()
    {
        var ct = TestContext.Current.CancellationToken;
        using var package = await RunnerOwnedPackage.CreateAsync(ct, new RunnerOwnedPackageOptions(EvalCount: 1, WithConfirmationEval: false));
        using var notAPackage = new TempDirectory();

        var run = await SkillScript.RunAsync(
            DotnetHost.Resolve(),
            [Path.Combine(package.Tools, NativeEvalRunners.CliRelativePath), "report", "--iteration", notAPackage.Path],
            package.Iteration,
            new Dictionary<string, string> { ["AGENTIC_RUNNER_HEARTBEAT_SECONDS"] = "0.05" },
            ct);

        Assert.Equal(2, run.ExitCode);
        Assert.Equal(string.Empty, run.Stdout.Trim());
        Assert.Matches(@"(?m)^\[START\] eval-runner report \|", run.Stderr);
        Assert.Single(Regex.Matches(run.Stderr, @"(?m)^\[(COMPLETE|FAILED|CANCELLED)\] eval-runner report "));
        Assert.Matches(@"(?m)^\[FAILED\] eval-runner report \|", run.Stderr);
        // Outside a package there is no progress directory, so stderr is the only channel and nothing is left behind.
        Assert.Matches(@"(?m)^\[START\] eval-runner report \| iteration .* \| snapshot none \|", run.Stderr);
    }

    [Fact]
    public async Task Finalize_ShouldHeartbeatWhileReportGenerationIsHeldAndEndWithOneTerminalLine()
    {
        var ct = TestContext.Current.CancellationToken;
        using var package = await RunnerOwnedPackage.CreateFrozenAsync(ct);
        package.WriteGrading(package.ValidGrading());
        File.Copy(SkillScript.Path("src/Codebelt.Agentic.Cli/Evals/Resources/eval-report-template.html"), Path.Combine(package.Iteration, "eval-report-template.html"));

        // Report generation is held open by a stand-in Python that waits until the test has seen a heartbeat, then
        // exits non-zero: the heartbeat is observed, not raced, and the outcome is the same on every host.
        using var fakes = new TempDirectory();
        var release = Path.Combine(fakes.Path, "release");
        var skillCreator = Path.Combine(fakes.Path, "skill-creator");
        foreach (var file in new[] { "scripts/aggregate_benchmark.py", "eval-viewer/generate_review.py", "eval-viewer/viewer.html" })
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(skillCreator, file))!);
            File.WriteAllText(Path.Combine(skillCreator, file), string.Empty);
        }

        var bin = Directory.CreateDirectory(Path.Combine(fakes.Path, "bin")).FullName;
        WriteHeldPython(bin, release);

        // The repository's owned child process: suspended start and a Job Object on Windows, tree kill elsewhere, and a
        // bounded timeout; its line callback releases the stand-in once a heartbeat has been read.
        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        var outcome = await ChildProcess.RunAsync(
            new ChildProcessRequest(
                DotnetHost.Resolve(),
                [Path.Combine(package.Tools, NativeEvalRunners.CliRelativePath), "finalize", "--iteration", package.Iteration],
                package.Iteration,
                new Dictionary<string, string>
                {
                    ["PATH"] = bin + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH"),
                    ["AGENTIC_RUNNER_HEARTBEAT_SECONDS"] = "0.05",
                    ["SKILL_CREATOR_PATH"] = skillCreator,
                },
                Timeout: TimeSpan.FromMinutes(2)),
            (line, isStderr) =>
            {
                var target = isStderr ? stderr : stdout;
                lock (target) target.AppendLine(line);
                if (isStderr && line.StartsWith("[HEARTBEAT] eval-runner finalize | finalizing the package", StringComparison.Ordinal) && !File.Exists(release))
                {
                    File.WriteAllText(release, string.Empty);
                }
            },
            onStarted: null,
            ct);
        string log;
        lock (stderr) log = stderr.ToString();

        Assert.False(outcome.TimedOut, log);
        Assert.True(File.Exists(release), "Finalization ended before report generation produced a heartbeat:\n" + log);
        Assert.Equal(2, outcome.ExitCode);
        Assert.Equal(string.Empty, stdout.ToString().Trim());
        Assert.Matches(@"(?m)^\[START\] eval-runner finalize \|", log);
        Assert.Contains("[COMPLETE] Grading application", log, StringComparison.Ordinal);
        Assert.Single(Regex.Matches(log, @"(?m)^\[(COMPLETE|FAILED|CANCELLED)\] eval-runner finalize ", RegexOptions.None, TimeSpan.FromSeconds(2)));
        Assert.Matches(@"(?m)^\[FAILED\] eval-runner finalize \|", log);
        Assert.StartsWith(Path.Combine(package.Iteration, "progress"), SnapshotPath(log), StringComparison.Ordinal);
        Assert.Equal("failed", PackageIntegrity.JsonText(EvalPaths.ReadJsonNode(SnapshotPath(log))["state"]));
    }

    private static void WriteHeldPython(string bin, string release)
    {
        if (OperatingSystem.IsWindows())
        {
            File.WriteAllText(Path.Combine(bin, "python.cmd"), $"@\"{FakeProcess.Executable}\" --wait-file \"{release}\" --exit 3\r\n");
            return;
        }

        var path = Path.Combine(bin, "python");
        File.WriteAllText(path, $"#!/bin/sh\nexec \"{FakeProcess.Executable}\" --wait-file \"{release}\" --exit 3\n");
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    private static string SnapshotPath(string stderr) => SnapshotPattern().Match(stderr) is { Success: true } match
        ? match.Groups[1].Value
        : throw new Xunit.Sdk.XunitException($"No snapshot path in: {stderr}");

    [GeneratedRegex(@"(?m)^\[START\] eval-runner \w+ \| iteration .+? \| snapshot (.+?) \| elapsed")]
    private static partial Regex SnapshotPattern();
}
