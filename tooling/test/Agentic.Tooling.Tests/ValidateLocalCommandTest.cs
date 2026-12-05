using System.Text.Json;
using Agentic.Tooling.Validation;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests;

/// <summary>
/// Behavior the .NET scheduler adds on top of the black-box contract in <c>scripts/tests/test-validate-local.ps1</c>:
/// stream separation, heartbeats during silent suites, the progress file, truthful cancellation and lingering-process
/// detection. Suites are real <c>pwsh</c> processes, because the scheduler runs the CI matrix scripts with pwsh.
/// </summary>
public class ValidateLocalCommandTest : Test
{
    private const string FixtureValidator = """
        param([string]$Suite = 'All')
        switch ($Suite) {
            'Good' { Write-Host 'Passed: 2'; Write-Host 'Failed: 0'; exit 0 }
            'Quiet' { Start-Sleep -Milliseconds 2600; Write-Host 'Passed: 1'; Write-Host 'Failed: 0'; exit 0 }
            'Hang' { Start-Sleep -Seconds 120; exit 0 }
            'Leaky' {
                $start = [System.Diagnostics.ProcessStartInfo]::new((Join-Path $PSHOME 'pwsh'))
                foreach ($argument in @('-NoProfile', '-NonInteractive', '-Command', 'Start-Sleep -Seconds 15')) { $start.ArgumentList.Add($argument) }
                $start.UseShellExecute = $false
                [void][System.Diagnostics.Process]::Start($start)
                Write-Host 'Passed: 1'; Write-Host 'Failed: 0'; exit 0
            }
        }
        """;

    public ValidateLocalCommandTest(ITestOutputHelper output) : base(output)
    {
    }

    [Fact]
    public async Task RunAsync_ShouldKeepStdoutForTheSummaryPathAndReportProgressOnStderr()
    {
        using var fixture = new Fixture(("alpha", "Good"), ("beta", "Good"));
        var (exitCode, stdout, stderr) = await fixture.RunAsync();

        TestOutput.WriteLine(stderr);
        Assert.Equal(0, exitCode);
        var summaryPath = Assert.Single(stdout.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries));
        Assert.True(File.Exists(summaryPath), "stdout names the written summary");
        Assert.StartsWith("[START] validate-local | 2 CI-matrix suites", stderr, StringComparison.Ordinal);
        Assert.Contains("[COMPLETE] validate-local | Passed: 2  Failed: 0", stderr, StringComparison.Ordinal);

        using var summary = JsonDocument.Parse(await File.ReadAllTextAsync(summaryPath, TestContext.Current.CancellationToken));
        Assert.Equal(ValidateLocalCommand.SummarySchema, summary.RootElement.GetProperty("Schema").GetString());
        Assert.True(summary.RootElement.GetProperty("Coverage").GetProperty("Verified").GetBoolean());
        var started = summary.RootElement.GetProperty("StartedUtc").GetDateTime();
        var elapsed = summary.RootElement.GetProperty("ElapsedSeconds").GetDouble();
        Assert.True(started <= DateTime.UtcNow.AddSeconds(-elapsed + 1), "StartedUtc records the start of the run, not the time the summary was written");
    }

    [Fact]
    public async Task RunAsync_ShouldEmitLivenessHeartbeatsWhileASuiteIsSilent()
    {
        using var fixture = new Fixture(("quiet", "Quiet"));
        var (exitCode, _, stderr) = await fixture.RunAsync(heartbeatSeconds: 1);

        TestOutput.WriteLine(stderr);
        Assert.Equal(0, exitCode);
        Assert.Contains("[HEARTBEAT] validate-local | 0/1 completed | 1 running: quiet", stderr, StringComparison.Ordinal);
        Assert.Contains("liveness only, not progress", stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_ShouldPublishARunningProgressFileAndThenATerminalOne()
    {
        using var fixture = new Fixture(("quiet", "Quiet"), ("alpha", "Good"));
        var progressPath = fixture.Workspace.File("progress.json");
        var observedRunning = new List<string>();
        using var watching = new CancellationTokenSource();
        var watcher = Task.Run(async () =>
        {
            while (!watching.IsCancellationRequested)
            {
                try
                {
                    var text = await File.ReadAllTextAsync(progressPath, CancellationToken.None);
                    if (text.Contains("\"state\": \"running\"", StringComparison.Ordinal) && text.Contains("\"quiet\"", StringComparison.Ordinal))
                    {
                        observedRunning.Add(text);
                    }
                }
                catch (IOException)
                {
                }

                await Task.Delay(100, CancellationToken.None);
            }
        }, CancellationToken.None);

        var (exitCode, _, _) = await fixture.RunAsync(heartbeatSeconds: 1, progressFile: progressPath);
        await watching.CancelAsync();
        await watcher;

        Assert.Equal(0, exitCode);
        Assert.NotEmpty(observedRunning);
        using var running = JsonDocument.Parse(observedRunning[0]);
        Assert.Equal("codebeltnet/agentic/progress/1", running.RootElement.GetProperty("schema").GetString());
        Assert.True(running.RootElement.TryGetProperty("staleAfterUtc", out _), "a running snapshot says when it becomes stale");

        using var terminal = JsonDocument.Parse(await File.ReadAllTextAsync(progressPath, TestContext.Current.CancellationToken));
        Assert.Equal("succeeded", terminal.RootElement.GetProperty("state").GetString());
        Assert.Equal(running.RootElement.GetProperty("operationId").GetString(), terminal.RootElement.GetProperty("operationId").GetString());
        Assert.False(terminal.RootElement.TryGetProperty("staleAfterUtc", out _), "a terminal snapshot never goes stale");
        Assert.Equal(0, terminal.RootElement.GetProperty("outcome").GetProperty("exitCode").GetInt32());
    }

    [Fact]
    public async Task RunAsync_ShouldKeepHeartbeatingWhenTheThreadPoolCannotGrow()
    {
        // The full Windows matrix went 100 s without a heartbeat: each child's pipes pinned two pool threads and the
        // CPU-saturated pool stopped adding threads. Capping the pool reproduces that deterministically.
        using var fixture = new Fixture(("q1", "Quiet"), ("q2", "Quiet"), ("q3", "Quiet"), ("q4", "Quiet"));
        var scheduler = typeof(ValidateLocalCommand).Assembly.Location;
        var result = await Skills.SkillScript.RunAsync(
            "dotnet",
            [scheduler, "validate-local", "--repository-root", fixture.Workspace.File("repo"), "--workflow-path", fixture.Workspace.File("workflow.yml"),
                "--output-root", fixture.Workspace.File("out"), "--max-concurrency", "4", "--heartbeat-seconds", "1"],
            fixture.Workspace.Path,
            new Dictionary<string, string> { ["DOTNET_ThreadPool_ForceMinWorkerThreads"] = "2", ["DOTNET_ThreadPool_ForceMaxWorkerThreads"] = "4" },
            TestContext.Current.CancellationToken);

        TestOutput.WriteLine(result.Stderr);
        Assert.Equal(0, result.ExitCode);
        var whileSilent = result.Stderr.Split('\n').Count(line => line.Contains("[HEARTBEAT] validate-local | 0/4 completed", StringComparison.Ordinal));
        Assert.True(whileSilent >= 2, $"expected heartbeats while all four suites were silent, saw {whileSilent}");
    }

    [Fact]
    public async Task RunAsync_ShouldFinishWhenAHostHoldsTheProgressFileOpen()
    {
        using var fixture = new Fixture(("quiet", "Quiet"), ("alpha", "Good"));
        var progressPath = fixture.Workspace.File("progress.json");

        // Hold the file the way a polling host does, without delete sharing, across several heartbeats and events.
        var holder = Task.Run(async () =>
        {
            while (!File.Exists(progressPath))
            {
                await Task.Delay(10, CancellationToken.None);
            }

            await using var reader = await OpenWhenReplacedAsync(progressPath);
            await Task.Delay(1500, CancellationToken.None);
        }, CancellationToken.None);

        var (exitCode, stdout, stderr) = await fixture.RunAsync(heartbeatSeconds: 1, progressFile: progressPath);
        await holder;

        TestOutput.WriteLine(stderr);
        Assert.Equal(0, exitCode);
        Assert.True(File.Exists(stdout.Trim()), "the run completes and writes its summary");
        if (OperatingSystem.IsWindows())
        {
            Assert.Contains("[WARN] validate-local | progress file", stderr, StringComparison.Ordinal);
        }

        using var terminal = JsonDocument.Parse(await File.ReadAllTextAsync(progressPath, TestContext.Current.CancellationToken));
        Assert.Equal("succeeded", terminal.RootElement.GetProperty("state").GetString());
    }

    /// <summary>On Windows an open that meets the atomic replace itself is refused for an instant, so a reader retries.</summary>
    private static async Task<FileStream> OpenWhenReplacedAsync(string path)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException && attempt < 200)
            {
                await Task.Delay(10, CancellationToken.None);
            }
        }
    }

    [Fact]
    public async Task RunAsync_ShouldRecordCancellationTruthfully()
    {
        using var fixture = new Fixture(("hang", "Hang"), ("later", "Good"));
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cancellation.CancelAfter(TimeSpan.FromSeconds(2));

        var (exitCode, stdout, stderr) = await fixture.RunAsync(maxConcurrency: 1, cancellation: cancellation);

        TestOutput.WriteLine(stderr);
        Assert.Equal(1, exitCode);
        Assert.Contains("[WARN] validate-local | cancelled", stderr, StringComparison.Ordinal);
        using var summary = JsonDocument.Parse(await File.ReadAllTextAsync(stdout.Trim(), TestContext.Current.CancellationToken));
        Assert.True(summary.RootElement.GetProperty("Interrupted").GetBoolean());
        var statuses = summary.RootElement.GetProperty("Results").EnumerateArray()
            .ToDictionary(result => result.GetProperty("Name").GetString()!, result => result.GetProperty("Status").GetString());
        Assert.Equal("ABORTED", statuses["hang"]);
        Assert.Equal("NOT RUN", statuses["later"]);
        using var progress = JsonDocument.Parse(await File.ReadAllTextAsync(fixture.Workspace.File(Path.Combine("out", "progress.json")), TestContext.Current.CancellationToken));
        Assert.Equal("cancelled", progress.RootElement.GetProperty("state").GetString());
    }

    [Fact]
    public async Task RunAsync_ShouldRejectAnInvalidMatrixOnStderrWithoutWritingASummary()
    {
        using var fixture = new Fixture();
        var (exitCode, stdout, stderr) = await fixture.RunAsync();

        Assert.Equal(1, exitCode);
        Assert.Equal(string.Empty, stdout);
        Assert.Contains("[FAILED] validate-local | The validation workflow defines no suite entries.", stderr, StringComparison.Ordinal);
        Assert.False(Directory.Exists(fixture.Workspace.File("out")), "nothing is written for a rejected matrix");
    }

    [Fact]
    public async Task RunAsync_ShouldReportDescendantsThatOutliveTheirSuite()
    {
        using var fixture = new Fixture(("leaky", "Leaky"));
        var (_, stdout, stderr) = await fixture.RunAsync(timeoutSeconds: 120);

        TestOutput.WriteLine(stderr);
        using var summary = JsonDocument.Parse(await File.ReadAllTextAsync(stdout.Trim(), TestContext.Current.CancellationToken));
        var result = Assert.Single(summary.RootElement.GetProperty("Results").EnumerateArray());
        Assert.Contains(result.GetProperty("Details").EnumerateArray(), detail => detail.GetString()!.StartsWith("descendant processes outlived the suite", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RunAsync_ShouldRecordPerSuiteErrorsAndStillFinishSummaryAndProgress()
    {
        using var fixture = new Fixture(("alpha", "Good"), ("beta", "Good"));
        var progressPath = fixture.Workspace.File("progress.json");

        var (exitCode, stdout, stderr) = await fixture.RunAsync(
            maxConcurrency: 2,
            progressFile: progressPath,
            pwshExecutable: "nonexistent-pwsh-binary-for-test");

        TestOutput.WriteLine(stderr);
        Assert.Equal(1, exitCode);
        var summaryPath = stdout.Trim();
        Assert.True(File.Exists(summaryPath), "summary.json is written even when a suite throws during launch or logging");
        using var summary = JsonDocument.Parse(await File.ReadAllTextAsync(summaryPath, TestContext.Current.CancellationToken));
        var results = summary.RootElement.GetProperty("Results").EnumerateArray()
            .ToDictionary(result => result.GetProperty("Name").GetString()!, result => result);
        Assert.Equal(2, results.Count);
        foreach (var name in new[] { "alpha", "beta" })
        {
            Assert.Equal("FAIL", results[name].GetProperty("Status").GetString());
            Assert.Contains(results[name].GetProperty("Details").EnumerateArray(), detail => detail.GetString()!.StartsWith("suite execution error:", StringComparison.Ordinal));
        }

        using var progress = JsonDocument.Parse(await File.ReadAllTextAsync(progressPath, TestContext.Current.CancellationToken));
        Assert.Equal("failed", progress.RootElement.GetProperty("state").GetString());
    }

    private sealed class Fixture : IDisposable
    {
        public Fixture(params (string Name, string Suite)[] suites)
        {
            var scripts = Directory.CreateDirectory(Workspace.File(Path.Combine("repo", "scripts"))).FullName;
            File.WriteAllText(Path.Combine(scripts, "validate-skill-templates.ps1"), FixtureValidator);
            var lines = new List<string> { "matrix:", suites.Length == 0 ? "  include: []" : "  include:" };
            lines.AddRange(suites.Select(suite => $"    - {{ name: {suite.Name}, script: scripts/validate-skill-templates.ps1, suite: {suite.Suite} }}"));
            File.WriteAllLines(Workspace.File("workflow.yml"), lines);
        }

        public TempDirectory Workspace { get; } = new();

        public async Task<(int ExitCode, string Stdout, string Stderr)> RunAsync(
            int maxConcurrency = 4, int timeoutSeconds = 60, int heartbeatSeconds = 10, string? progressFile = null, CancellationTokenSource? cancellation = null, string pwshExecutable = "pwsh")
        {
            var stdout = new StringWriter();
            var stderr = new StringWriter();
            var options = new ValidateLocalOptions
            {
                RepositoryRoot = Workspace.File("repo"),
                WorkflowPath = Workspace.File("workflow.yml"),
                OutputRoot = Workspace.File("out"),
                ProgressFile = progressFile,
                MaxConcurrency = maxConcurrency,
                TimeoutSeconds = timeoutSeconds,
                HeartbeatSeconds = heartbeatSeconds,
                PwshExecutable = pwshExecutable,
            };
            var token = cancellation?.Token ?? TestContext.Current.CancellationToken;
            var exitCode = await ValidateLocalCommand.RunAsync(options, stdout, stderr, token);
            return (exitCode, stdout.ToString(), stderr.ToString());
        }

        public void Dispose() => Workspace.Dispose();
    }
}
