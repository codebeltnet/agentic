using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Agentic.Tooling.Validation;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests;

/// <summary>
/// The local full-validation scheduler: coverage accounting, failure propagation, silent-skip detection, timeouts that kill
/// whole process trees, deadline cancellation, bounded concurrency, stream separation, heartbeats, the progress file and
/// output-root safety. Suites run through a fixture launcher that stands in for <c>agentic-tooling validate-repository</c>
/// and answers with the same stdout and terminal-line contract, so every child is a real process the scheduler owns.
/// </summary>
[Trait("Category", "Integration")]
public class ValidateLocalCommandTest : Test
{
    private const string FixtureValidator = """
        $suite = $args[[array]::IndexOf($args, '--suite') + 1]
        $root = $args[[array]::IndexOf($args, '--repository-root') + 1]
        function Complete([int]$count) {
            [Console]::Out.WriteLine('[{"Name":"fixture","Status":"PASS","Details":""}]')
            [Console]::Error.WriteLine("[COMPLETE] validate-repository | $count checks passed | elapsed: 0.1 s")
            exit 0
        }
        switch ($suite) {
            'Good' { Complete 2 }
            'Quiet' { Start-Sleep -Milliseconds 2600; Complete 1 }
            'Hang' { Start-Sleep -Seconds 120; exit 0 }
            'Broken' {
                [Console]::Out.WriteLine('[{"Name":"fixture","Status":"FAIL","Details":"boom"}]')
                [Console]::Error.WriteLine('[FAILED] validate-repository | 1 of 1 checks failed | elapsed: 0.1 s')
                exit 1
            }
            'Silent' { exit 0 }
            'TestThreads' {
                [IO.File]::WriteAllText((Join-Path $root ('threads-' + $PID)), [string]$env:AGENTIC_MAX_TEST_THREADS)
                [IO.File]::WriteAllText((Join-Path $root ('dotnet-procs-' + $PID)), [string]$env:DOTNET_PROCESSOR_COUNT)
                Complete 1
            }
            'Arguments' { [IO.File]::WriteAllText((Join-Path $root ('arguments-' + $PID)), ($args -join ' ')); Complete 1 }
            'InnerTimeout' {
                [Console]::Out.WriteLine('[{"Name":"fixture","Status":"TIMEOUT","Details":"inner check timed out after 12m 00s"}]')
                [Console]::Error.WriteLine('[FAILED] validate-repository | 1 of 1 checks failed (1 inner check timed out) | elapsed: 0.1 s')
                exit 1
            }
            'Noisy' { [Console]::Error.WriteLine('[FAILED] eval-runner fanout | preflight_incompatible (exit 2) | elapsed: 0.1s'); Complete 1 }
            'PreparedEnv' { [IO.File]::WriteAllText((Join-Path $root ('prepared-' + $PID)), [string]$env:AGENTIC_PREPARED_ARTIFACTS); Complete 1 }
            'Empty' { [Console]::Out.WriteLine('[]'); [Console]::Error.WriteLine('[COMPLETE] validate-repository | 0 checks passed | elapsed: 0.1 s'); exit 0 }
            'Timed' {
                $marker = Join-Path $root ('interval-' + $PID)
                [IO.File]::WriteAllText("$marker.start", [DateTime]::UtcNow.Ticks.ToString())
                # Two suites the scheduler runs together overlap however far apart their processes start; a serial scheduler waits out the bound and fails.
                $deadline = [DateTime]::UtcNow.AddSeconds(30)
                while (@(Get-ChildItem -LiteralPath $root -Filter 'interval-*.start').Count -lt 2 -and [DateTime]::UtcNow -lt $deadline) { Start-Sleep -Milliseconds 20 }
                Start-Sleep -Milliseconds 700
                [IO.File]::WriteAllText("$marker.end", [DateTime]::UtcNow.Ticks.ToString())
                Complete 1
            }
            { $_ -in @('Tooling', 'Docfx', 'Templates') } {
                $marker = Join-Path $root ('suite-' + $suite + '-' + $PID)
                [IO.File]::WriteAllText("$marker.start", [DateTime]::UtcNow.Ticks.ToString())
                Start-Sleep -Milliseconds $(if ($suite -in @('Tooling', 'Docfx')) { 600 } else { 250 })
                [IO.File]::WriteAllText("$marker.end", [DateTime]::UtcNow.Ticks.ToString())
                Complete 1
            }
            'HangTree' {
                $start = [System.Diagnostics.ProcessStartInfo]::new((Join-Path $PSHOME 'pwsh'))
                foreach ($argument in @('-NoProfile', '-NonInteractive', '-Command', 'Start-Sleep -Seconds 60')) { $start.ArgumentList.Add($argument) }
                $start.UseShellExecute = $false
                $grandchild = [System.Diagnostics.Process]::Start($start)
                [IO.File]::WriteAllText((Join-Path $root 'grandchild.pid'), [string]$grandchild.Id)
                Start-Sleep -Seconds 120
            }
            'Leaky' {
                $start = [System.Diagnostics.ProcessStartInfo]::new((Join-Path $PSHOME 'pwsh'))
                foreach ($argument in @('-NoProfile', '-NonInteractive', '-Command', 'Start-Sleep -Seconds 15')) { $start.ArgumentList.Add($argument) }
                $start.UseShellExecute = $false
                [void][System.Diagnostics.Process]::Start($start)
                Complete 1
            }
        }
        """;

    public ValidateLocalCommandTest(ITestOutputHelper output) : base(output)
    {
    }

    [Fact]
    public async Task RunAsync_ShouldKeepStdoutForTheSummaryPathAndReportProgressOnStderr()
    {
        using var fixture = new Fixture(("alpha", "Good"), ("beta", "Good"), ("gamma", "Good"));
        var (exitCode, stdout, stderr) = await fixture.RunAsync();

        TestOutput.WriteLine(stderr);
        Assert.Equal(0, exitCode);
        var summaryPath = Assert.Single(stdout.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries));
        Assert.True(File.Exists(summaryPath), "stdout names the written summary");
        Assert.StartsWith("[START] validate-local | 3 CI-matrix suites", stderr, StringComparison.Ordinal);
        Assert.Contains("[COMPLETE] validate-local | Passed: 3  Failed: 0", stderr, StringComparison.Ordinal);

        using var summary = JsonDocument.Parse(await File.ReadAllTextAsync(summaryPath, TestContext.Current.CancellationToken));
        Assert.Equal(ValidateLocalCommand.SummarySchema, summary.RootElement.GetProperty("Schema").GetString());
        var coverage = summary.RootElement.GetProperty("Coverage");
        Assert.Equal(3, coverage.GetProperty("Expected").GetInt32());
        Assert.Equal(3, coverage.GetProperty("Executed").GetInt32());
        Assert.Equal(3, coverage.GetProperty("Passed").GetInt32());
        Assert.True(coverage.GetProperty("Verified").GetBoolean());
        Assert.All(summary.RootElement.GetProperty("Results").EnumerateArray(), result =>
        {
            Assert.Equal("PASS", result.GetProperty("Status").GetString());
            Assert.Equal("validate-repository --suite Good", result.GetProperty("Command").GetString());
            Assert.True(File.Exists(result.GetProperty("Log").GetString()), "every suite keeps its own log");
        });
        var started = summary.RootElement.GetProperty("StartedUtc").GetDateTime();
        var elapsed = summary.RootElement.GetProperty("ElapsedSeconds").GetDouble();
        Assert.True(started <= DateTime.UtcNow.AddSeconds(-elapsed + 1), "StartedUtc records the start of the run, not the time the summary was written");
    }

    [Fact]
    public async Task RunAsync_ShouldFailTheRunButFinishIndependentSuitesWhenOneFails()
    {
        using var fixture = new Fixture(("alpha", "Good"), ("beta", "Broken"), ("gamma", "Good"));
        var (exitCode, stdout, _) = await fixture.RunAsync();

        Assert.Equal(1, exitCode);
        var (statuses, coverage) = await ReadSummaryAsync(stdout);
        Assert.Equal("FAIL", statuses["beta"]);
        Assert.Equal("PASS", statuses["alpha"]);
        Assert.Equal("PASS", statuses["gamma"]);
        Assert.False(coverage.GetProperty("Verified").GetBoolean());
    }

    [Fact]
    public async Task RunAsync_ShouldPassASuiteWhoseOwnTerminalLineSucceedsWhenAToolItTestsReportsAFailure()
    {
        using var fixture = new Fixture(("noisy", "Noisy"));
        var (exitCode, stdout, _) = await fixture.RunAsync();

        Assert.Equal(0, exitCode);
        var (statuses, _) = await ReadSummaryAsync(stdout);
        Assert.Equal("PASS", statuses["noisy"]);
    }

    [Theory]
    [InlineData("Silent")]
    [InlineData("Empty")]
    public async Task RunAsync_ShouldNeverPassASuiteThatExitsZeroWithoutRunningChecks(string suite)
    {
        using var fixture = new Fixture(("skipped", suite));
        var (exitCode, stdout, _) = await fixture.RunAsync();

        Assert.Equal(1, exitCode);
        using var summary = JsonDocument.Parse(await File.ReadAllTextAsync(stdout.Trim(), TestContext.Current.CancellationToken));
        var result = Assert.Single(summary.RootElement.GetProperty("Results").EnumerateArray());
        Assert.Equal("FAIL", result.GetProperty("Status").GetString());
        Assert.False(result.GetProperty("Verified").GetBoolean());
        Assert.Contains(result.GetProperty("Details").EnumerateArray(), detail => detail.GetString()!.StartsWith("missing terminal marker", StringComparison.Ordinal));
    }

    /// <summary>The per-suite timeout starts with each suite's process, so it covers starting the fixture suites.</summary>
    [Collection(ProcessTimingCollection.Name)]
    [Trait("Category", "Integration")]
    public sealed class SuiteTimeout(ITestOutputHelper output) : Test(output)
    {
        [Fact]
        public async Task RunAsync_ShouldTimeOutASuiteAndKillItsWholeProcessTree()
        {
            using var fixture = new Fixture(("hang", "HangTree"), ("alpha", "Good"));
            var clock = Stopwatch.StartNew();

            var (exitCode, stdout, _) = await fixture.RunAsync(timeoutSeconds: 3);

            Assert.Equal(1, exitCode);
            Assert.True(clock.Elapsed.TotalSeconds < 30, $"the timeout was enforced promptly ({clock.Elapsed.TotalSeconds:N1} s)");
            var (statuses, coverage) = await ReadSummaryAsync(stdout);
            Assert.Equal("TIMEOUT", statuses["hang"]);
            Assert.Equal("PASS", statuses["alpha"]);
            Assert.Equal(1, coverage.GetProperty("TimedOut").GetInt32());
            Assert.Equal(0, coverage.GetProperty("InnerCheckTimedOut").GetInt32());
            using var summary = JsonDocument.Parse(await File.ReadAllTextAsync(stdout.Trim(), TestContext.Current.CancellationToken));
            var hangResult = Assert.Single(summary.RootElement.GetProperty("Results").EnumerateArray(), r => r.GetProperty("Name").GetString() == "hang");
            Assert.Equal("outer-suite", hangResult.GetProperty("TimeoutScope").GetString());
            Assert.Contains(hangResult.GetProperty("Details").EnumerateArray(), d => d.GetString()!.Contains("outer suite timeout reached", StringComparison.Ordinal));
            var pid = int.Parse(await File.ReadAllTextAsync(fixture.Workspace.File(Path.Combine("repo", "grandchild.pid")), TestContext.Current.CancellationToken), CultureInfo.InvariantCulture);
            Assert.False(IsRunning(pid), $"grandchild process {pid} survived the timeout");
        }
    }

    [Fact]
    public async Task RunAsync_ShouldAccountForEverySuiteWhenTheDeadlineStopsTheRun()
    {
        using var fixture = new Fixture(("hang-1", "Hang"), ("hang-2", "Hang"), ("hang-3", "Hang"));

        var (exitCode, stdout, stderr) = await fixture.RunAsync(maxConcurrency: 2, deadlineSeconds: 2);

        Assert.Equal(1, exitCode);
        Assert.Contains("run deadline of 2s reached", stderr, StringComparison.Ordinal);
        using var summary = JsonDocument.Parse(await File.ReadAllTextAsync(stdout.Trim(), TestContext.Current.CancellationToken));
        Assert.True(summary.RootElement.GetProperty("Interrupted").GetBoolean());
        var coverage = summary.RootElement.GetProperty("Coverage");
        Assert.Equal(3, coverage.GetProperty("Expected").GetInt32());
        Assert.Equal(0, coverage.GetProperty("Passed").GetInt32());
        Assert.False(coverage.GetProperty("Verified").GetBoolean());
        var results = summary.RootElement.GetProperty("Results").EnumerateArray().ToArray();
        Assert.Equal(3, results.Length);
        Assert.Contains(results, result => result.GetProperty("Status").GetString() == "NOT RUN");
    }

    [Fact]
    public async Task RunAsync_ShouldOverlapIndependentSuitesWithinTheConcurrencyBound()
    {
        using var fixture = new Fixture(("t1", "Timed"), ("t2", "Timed"), ("t3", "Timed"), ("t4", "Timed"));

        var (exitCode, stdout, _) = await fixture.RunAsync(maxConcurrency: 2);

        Assert.Equal(0, exitCode);
        var intervals = Directory.GetFiles(fixture.Workspace.File("repo"), "interval-*.start")
            .Select(start => (Start: ReadTicks(start), End: ReadTicks(Path.ChangeExtension(start, ".end"))))
            .ToArray();
        Assert.Equal(4, intervals.Length);
        var overlap = intervals.Max(a => intervals.Count(b => b.Start <= a.Start && a.Start < b.End));
        Assert.True(overlap <= 2, $"the concurrency bound was exceeded (observed {overlap})");
        Assert.True(overlap >= 2, $"independent suites never overlapped (observed {overlap})");
        using var summary = JsonDocument.Parse(await File.ReadAllTextAsync(stdout.Trim(), TestContext.Current.CancellationToken));
        Assert.All(summary.RootElement.GetProperty("Results").EnumerateArray(), result => Assert.True(result.GetProperty("Seconds").GetDouble() >= 0));
    }

    [Fact]
    public async Task RunAsync_ShouldDistinguishInnerCheckTimeoutsFromOuterSuiteTimeouts()
    {
        using var fixture = new Fixture(("inner", "InnerTimeout"), ("alpha", "Good"));
        var (exitCode, stdout, stderr) = await fixture.RunAsync();

        TestOutput.WriteLine(stderr);
        Assert.Equal(1, exitCode);
        Assert.Contains("inner check timed out: 1", stderr, StringComparison.Ordinal);
        using var summary = JsonDocument.Parse(await File.ReadAllTextAsync(stdout.Trim(), TestContext.Current.CancellationToken));
        var coverage = summary.RootElement.GetProperty("Coverage");
        Assert.Equal(0, coverage.GetProperty("TimedOut").GetInt32());
        Assert.Equal(1, coverage.GetProperty("InnerCheckTimedOut").GetInt32());
        var inner = Assert.Single(summary.RootElement.GetProperty("Results").EnumerateArray(), r => r.GetProperty("Name").GetString() == "inner");
        Assert.Equal("FAIL", inner.GetProperty("Status").GetString());
        Assert.Equal("inner-check", inner.GetProperty("TimeoutScope").GetString());
        Assert.Contains(inner.GetProperty("Details").EnumerateArray(), d => d.GetString()!.Contains("inner check timed out", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RunAsync_ShouldNeverOverlapHeavyweightSuitesWhileAllowingLightweightOverlap()
    {
        using var fixture = new Fixture(("tooling", "Tooling"), ("docfx", "Docfx"), ("templates", "Templates"));

        var (exitCode, _, _) = await fixture.RunAsync(maxConcurrency: 4, processors: 24);

        Assert.Equal(0, exitCode);
        var intervals = Directory.GetFiles(fixture.Workspace.File("repo"), "suite-*.start")
            .Select(start =>
            {
                var name = Path.GetFileNameWithoutExtension(start).Split('-')[1];
                return (Suite: name, Start: ReadTicks(start), End: ReadTicks(Path.ChangeExtension(start, ".end")));
            })
            .ToArray();
        Assert.Equal(3, intervals.Length);

        var heavy = intervals.Where(item => SuiteMatrix.IsHeavyweightSuite(item.Suite)).ToArray();
        Assert.Equal(2, heavy.Length);
        var heavyOverlap = heavy.Max(a => heavy.Count(b => b.Start <= a.Start && a.Start < b.End));
        Assert.Equal(1, heavyOverlap);
    }

    [Fact]
    public async Task RunAsync_ShouldPreserveNativeProcessorVisibilityAndPassTestThreadBudget()
    {
        using var fixture = new Fixture(("p1", "TestThreads"), ("p2", "TestThreads"), ("p3", "TestThreads"));
        var expectedDotnetProcs = Environment.GetEnvironmentVariable("DOTNET_PROCESSOR_COUNT") ?? string.Empty;

        var (exitCode, _, stderr) = await fixture.RunAsync(maxConcurrency: 8, processors: 8);

        Assert.Equal(0, exitCode);
        Assert.Contains("concurrency: 2 | test threads per suite: 3", stderr, StringComparison.Ordinal);
        var threadBudgets = Directory.GetFiles(fixture.Workspace.File("repo"), "threads-*").Select(File.ReadAllText).ToArray();
        Assert.Equal(["3", "3", "3"], threadBudgets);
        var observedDotnetProcs = Directory.GetFiles(fixture.Workspace.File("repo"), "dotnet-procs-*").Select(File.ReadAllText).ToArray();
        Assert.Equal([expectedDotnetProcs, expectedDotnetProcs, expectedDotnetProcs], observedDotnetProcs);
    }

    [Fact]
    public async Task RunAsync_ShouldPassTheCallersTestThreadsToEverySuiteInsteadOfTheHostBudget()
    {
        using var fixture = new Fixture(("p1", "TestThreads"), ("p2", "TestThreads"));

        var (exitCode, _, stderr) = await fixture.RunAsync(processors: 8, testThreads: 5);

        Assert.Equal(0, exitCode);
        Assert.Contains("test threads per suite: 5", stderr, StringComparison.Ordinal);
        Assert.Equal(["5", "5"], Directory.GetFiles(fixture.Workspace.File("repo"), "threads-*").Select(File.ReadAllText));
    }

    [Theory]
    [InlineData("9.8.7", " --version 9.8.7")]
    [InlineData(null, "")]
    public async Task RunAsync_ShouldPassAnExplicitVersionToEverySuite(string? version, string expected)
    {
        using var fixture = new Fixture(("a1", "Arguments"), ("a2", "Arguments"));

        var (exitCode, _, _) = await fixture.RunAsync(version: version);

        Assert.Equal(0, exitCode);
        var suite = $"validate-repository --repository-root {fixture.Workspace.File("repo")} --suite Arguments{expected}";
        Assert.Equal([suite, suite], Directory.GetFiles(fixture.Workspace.File("repo"), "arguments-*").Select(File.ReadAllText));
    }

    [Fact]
    public async Task RunAsync_ShouldPrepareTheExplicitVersionWhereTheRepositoryNamesNone()
    {
        // The fixture is no Git repository and has no solution: preparation gets past the version and stops at the build.
        using var fixture = new Fixture(("tooling", "Tooling"));

        var (exitCode, _, stderr) = await fixture.RunAsync(defaultLauncher: true, version: "9.8.7");

        TestOutput.WriteLine(stderr);
        Assert.Equal(1, exitCode);
        Assert.Contains("Agentic.slnx", stderr, StringComparison.Ordinal);
    }

    [Fact]
    public void ParseValidateLocal_ShouldAcceptAnExplicitVersion()
    {
        Assert.Equal("9.8.7", Program.ParseValidateLocal(["--version", "9.8.7"]).Version);
        Assert.Null(Program.ParseValidateLocal([]).Version);
        Assert.Throws<ArgumentException>(() => Program.ParseValidateLocal(["--version", "next"]));
    }

    [Fact]
    public void ParseValidateLocal_ShouldAcceptTheDocumentedThreadOverride()
    {
        Assert.Equal(6, Program.ParseValidateLocal(["--max-threads", "6"]).TestThreads);
        Assert.Throws<ArgumentException>(() => Program.ParseValidateLocal(["--max-threads", "0"]));
    }

    [Fact]
    public void RepositoryValidation_TestPlatformArguments_ShouldCombineCoverletAndMaxThreadsBehindOneSeparator()
    {
        Assert.Empty(RepositoryValidation.TestPlatformArguments(null, null));
        Assert.Equal(["--", "--max-threads", "6"], RepositoryValidation.TestPlatformArguments(null, 6));
        Assert.Equal(["--results-directory", "out", "--", "--coverlet", "--coverlet-output-format", "opencover", "--report-xunit-trx", "--report-xunit-junit"],
            RepositoryValidation.TestPlatformArguments("out", null));
        Assert.Equal(["--results-directory", "out", "--", "--coverlet", "--coverlet-output-format", "opencover", "--report-xunit-trx", "--report-xunit-junit", "--max-threads", "6"],
            RepositoryValidation.TestPlatformArguments("out", 6));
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
    public async Task RunAsync_ShouldRejectDuplicateNamesAndUnknownSuitesBeforeRunningAnything()
    {
        using var duplicate = new Fixture(("alpha", "Good"), ("alpha", "Good"));
        var (duplicateExit, duplicateStdout, duplicateStderr) = await duplicate.RunAsync();
        Assert.Equal(1, duplicateExit);
        Assert.Equal(string.Empty, duplicateStdout);
        Assert.Contains("Validation suite names must be unique.", duplicateStderr, StringComparison.Ordinal);

        using var unknown = new Fixture(("alpha", "Runners"));
        var (unknownExit, unknownStdout, unknownStderr) = await unknown.RunAsync(defaultLauncher: true);
        Assert.Equal(1, unknownExit);
        Assert.Equal(string.Empty, unknownStdout);
        Assert.Contains("references unknown suite(s): Runners", unknownStderr, StringComparison.Ordinal);
        Assert.False(Directory.Exists(unknown.Workspace.File("out")), "nothing is written for a rejected matrix");
    }

    [Fact]
    public async Task RunAsync_ShouldRefuseAnOutputRootInsideTheRepositoryOutsideBot()
    {
        using var fixture = new Fixture(("alpha", "Good"));

        var (exitCode, stdout, stderr) = await fixture.RunAsync(outputRoot: fixture.Workspace.File(Path.Combine("repo", "validation-output")));

        Assert.Equal(1, exitCode);
        Assert.Equal(string.Empty, stdout);
        Assert.Contains("must stay under", stderr, StringComparison.Ordinal);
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
            launcher: ["nonexistent-launcher-binary-for-test"]);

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

    [Fact]
    public async Task ValidateLocal_ShouldListTheRepositoryMatrixAsDotNetSuitesFromTheCommandLine()
    {
        var scheduler = typeof(ValidateLocalCommand).Assembly.Location;

        var result = await Skills.SkillScript.RunAsync("dotnet", [scheduler, "validate-local", "--list-suites"], Skills.SkillScript.RepositoryRoot, null,
            TestContext.Current.CancellationToken);

        Assert.Equal(0, result.ExitCode);
        var lines = result.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Assert.Contains("templates -> validate-repository --suite Templates", lines);
        Assert.Contains("tooling -> validate-repository --suite Tooling", lines);
        Assert.Contains("docfx -> validate-repository --suite Docfx", lines);
        Assert.Equal(SuiteMatrix.RepositorySuites.Order(StringComparer.Ordinal), lines.Select(line => line[(line.LastIndexOf(' ') + 1)..]).Order(StringComparer.Ordinal));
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
                "--output-root", fixture.Workspace.File("out"), "--max-concurrency", "4", "--heartbeat-seconds", "1",
                .. fixture.Launcher.SelectMany(token => new[] { "--suite-launcher", token })],
            fixture.Workspace.Path,
            new Dictionary<string, string> { ["DOTNET_ThreadPool_ForceMinWorkerThreads"] = "2", ["DOTNET_ThreadPool_ForceMaxWorkerThreads"] = "4" },
            TestContext.Current.CancellationToken);

        TestOutput.WriteLine(result.Stderr);
        Assert.Equal(0, result.ExitCode);
        var whileSilent = result.Stderr.Split('\n').Count(line => line.Contains("[HEARTBEAT] validate-local | 0/4 completed", StringComparison.Ordinal));
        Assert.True(whileSilent >= 2, $"expected heartbeats while all four suites were silent, saw {whileSilent}");
    }

    [Fact]
    public async Task RunAsync_ShouldFailImmediatelyWithoutDispatchingSuitesWhenPreparationFails()
    {
        using var fixture = new Fixture(("alpha", "Good"), ("beta", "Good"));
        var progressPath = fixture.Workspace.File("progress.json");

        var (exitCode, stdout, stderr) = await fixture.RunAsync(
            progressFile: progressPath,
            prepareAsync: (_, _, logRoot, _, _, _) => Task.FromResult<PreparationResult?>(
                new PreparationResult("FAIL", 1.2, Path.Combine(logRoot, "prepare.log"), "0.17.2", [@"test\Agentic_Tooling_Tests"], null, "simulated compiler error")));

        TestOutput.WriteLine(stderr);
        Assert.Equal(1, exitCode);
        Assert.Contains("mandatory preparation failed", stderr, StringComparison.Ordinal);
        using var summary = JsonDocument.Parse(await File.ReadAllTextAsync(stdout.Trim(), TestContext.Current.CancellationToken));
        Assert.Equal("FAIL", summary.RootElement.GetProperty("Preparation").GetProperty("Status").GetString());
        var coverage = summary.RootElement.GetProperty("Coverage");
        Assert.Equal(2, coverage.GetProperty("Expected").GetInt32());
        Assert.Equal(0, coverage.GetProperty("Executed").GetInt32());
        Assert.Equal(2, coverage.GetProperty("NotRun").GetInt32());
        Assert.False(coverage.GetProperty("Verified").GetBoolean());
        Assert.All(summary.RootElement.GetProperty("Results").EnumerateArray(), result =>
        {
            Assert.Equal("NOT RUN", result.GetProperty("Status").GetString());
            Assert.Null(result.GetProperty("Log").GetString());
            Assert.Contains(result.GetProperty("Details").EnumerateArray(), detail => detail.GetString()!.Contains("simulated compiler error", StringComparison.Ordinal));
        });
        using var progress = JsonDocument.Parse(await File.ReadAllTextAsync(progressPath, TestContext.Current.CancellationToken));
        Assert.Equal("failed", progress.RootElement.GetProperty("state").GetString());
    }

    [Fact]
    public async Task RunAsync_ShouldPassPreparedManifestPathToDispatchedSuites()
    {
        using var fixture = new Fixture(("alpha", "PreparedEnv"), ("beta", "PreparedEnv"));
        string? expectedManifest = null;

        var (exitCode, _, _) = await fixture.RunAsync(
            prepareAsync: (_, _, logRoot, _, _, _) =>
            {
                expectedManifest = Path.Combine(logRoot, "prepared-artifacts.json");
                File.WriteAllText(expectedManifest, "{}");
                return Task.FromResult<PreparationResult?>(new PreparationResult("PASS", 0.5, Path.Combine(logRoot, "prepare.log"), "0.17.2", [@"src\Codebelt_Agentic_Cli"], expectedManifest, null));
            });

        Assert.Equal(0, exitCode);
        var observed = Directory.GetFiles(fixture.Workspace.File("repo"), "prepared-*").Select(File.ReadAllText).ToArray();
        Assert.Equal(2, observed.Length);
        Assert.All(observed, value => Assert.Equal(expectedManifest, value));
    }

    [Fact]
    public void ValidationPreparation_ShouldSelectMinimalSolutionTargetsForMatrix()
    {
        Assert.Empty(ValidationPreparation.RequiredSolutionTargets([new SuiteEntry("templates", "Templates")]));
        Assert.Equal([@"test\Agentic_Tooling_Docfx_Tests"], ValidationPreparation.RequiredSolutionTargets([new SuiteEntry("docfx", "Docfx")]));
        Assert.Equal([@"test\Agentic_Tooling_Tests", @"test\Agentic_Tooling_Docfx_Tests"],
            ValidationPreparation.RequiredSolutionTargets([new SuiteEntry("templates", "Templates"), new SuiteEntry("docfx", "Docfx"), new SuiteEntry("tooling", "Tooling")]));
    }

    [Fact]
    public void ValidationPreparation_ShouldDetectReleaseToolingHostOnlyForMatchingRepositoryOutput()
    {
        using var temp = new TempDirectory();
        var releaseHost = Path.Combine(temp.Path, "tooling", "Agentic.Tooling", "bin", "Release", "net10.0", "agentic-tooling.dll");
        var debugHost = Path.Combine(temp.Path, "tooling", "Agentic.Tooling", "bin", "Debug", "net10.0", "agentic-tooling.dll");
        Directory.CreateDirectory(Path.GetDirectoryName(releaseHost)!);
        Directory.CreateDirectory(Path.GetDirectoryName(debugHost)!);
        File.WriteAllText(releaseHost, string.Empty);
        File.WriteAllText(debugHost, string.Empty);

        Assert.True(ValidationPreparation.IsRunningFromReleaseToolingHost(temp.Path, releaseHost));
        Assert.False(ValidationPreparation.IsRunningFromReleaseToolingHost(temp.Path, debugHost));
        Assert.False(ValidationPreparation.IsRunningFromReleaseToolingHost(temp.File("other-repo"), releaseHost));
    }

    [Fact]
    public void ValidationPreparation_ShouldDetectStaleToolingHostByInputContentHashNotTimestampsAlone()
    {
        using var temp = new TempDirectory();
        var sourceFile = temp.File(Path.Combine("tooling", "Agentic.Tooling", "Program.cs"));
        var releaseHost = temp.File(Path.Combine("tooling", "Agentic.Tooling", "bin", "Release", "net10.0", "agentic-tooling.dll"));
        var manifestPath = Path.Combine(Path.GetDirectoryName(releaseHost)!, ValidationPreparation.ToolingInputsManifestFileName);
        Directory.CreateDirectory(Path.GetDirectoryName(sourceFile)!);
        Directory.CreateDirectory(Path.GetDirectoryName(releaseHost)!);
        File.WriteAllText(sourceFile, "class Program { }");
        File.WriteAllText(releaseHost, string.Empty);

        // Missing manifest is treated as stale.
        Assert.False(ValidationPreparation.VerifyToolingHostFreshness(temp.Path, releaseHost).IsFresh);

        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(sourceFile)));
        File.WriteAllText(manifestPath, $"# configuration=Release\n# target-framework=net10.0\ntooling/Agentic.Tooling/Program.cs={hash}\n");
        Assert.True(ValidationPreparation.VerifyToolingHostFreshness(temp.Path, releaseHost).IsFresh);

        // Wrong configuration in the manifest invalidates freshness.
        File.WriteAllText(manifestPath, $"# configuration=Debug\n# target-framework=net10.0\ntooling/Agentic.Tooling/Program.cs={hash}\n");
        Assert.False(ValidationPreparation.VerifyToolingHostFreshness(temp.Path, releaseHost).IsFresh);
        File.WriteAllText(manifestPath, $"# configuration=Release\n# target-framework=net10.0\ntooling/Agentic.Tooling/Program.cs={hash}\n");

        // Content edit with a backdated timestamp still invalidates freshness.
        var earlier = DateTime.UtcNow.AddDays(-2);
        File.WriteAllText(sourceFile, "class Program { static void Main() { } }");
        File.SetLastWriteTimeUtc(sourceFile, earlier);
        var mutated = ValidationPreparation.VerifyToolingHostFreshness(temp.Path, releaseHost);
        Assert.False(mutated.IsFresh);
        Assert.Contains("changed", mutated.StaleReason, StringComparison.Ordinal);

        // Restoring original content restores freshness; adding a new .cs file invalidates it.
        File.WriteAllText(sourceFile, "class Program { }");
        Assert.True(ValidationPreparation.VerifyToolingHostFreshness(temp.Path, releaseHost).IsFresh);

        var added = temp.File(Path.Combine("tooling", "Agentic.Tooling", "NewHelper.cs"));
        File.WriteAllText(added, "class NewHelper { }");
        var withAdded = ValidationPreparation.VerifyToolingHostFreshness(temp.Path, releaseHost);
        Assert.False(withAdded.IsFresh);
        Assert.Contains("NewHelper.cs", withAdded.StaleReason, StringComparison.Ordinal);
    }

    /// <summary>A suite started on its own builds its tests while the tooling host that started it runs.</summary>
    [Fact]
    [Trait("Category", "Integration")]
    public async Task StandaloneSuite_ShouldBuildItsTestsWithoutRebuildingTheRunningToolingHost()
    {
        using var temp = new TempDirectory();
        var source = temp.File(Path.Combine("tooling", "Agentic.Tooling", "Program.cs"));
        var host = temp.File(Path.Combine("tooling", "Agentic.Tooling", "bin", "Release", "net10.0", "agentic-tooling.dll"));
        Directory.CreateDirectory(Path.GetDirectoryName(host)!);
        File.WriteAllText(source, "class Program { }");
        File.WriteAllText(host, string.Empty);
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(source)));
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(host)!, ValidationPreparation.ToolingInputsManifestFileName),
            $"# configuration=Release\n# target-framework=net10.0\ntooling/Agentic.Tooling/Program.cs={hash}\n");

        var current = RepositoryValidation.TestBuildArguments(temp.Path, "1.2.3", host);
        var elsewhere = RepositoryValidation.TestBuildArguments(temp.Path, "1.2.3", temp.File("agentic-tooling.dll"));
        File.WriteAllText(source, "class Program { static void Main() { } }");
        var stale = RepositoryValidation.TestBuildArguments(temp.Path, "1.2.3", host);

        // What MSBuild makes of those options in the real test project: a target that builds nothing, or the default build.
        var targets = await Task.WhenAll(ToolingHostTargetsAsync(current), ToolingHostTargetsAsync(elsewhere));
        Assert.Equal("GetTargetPath", targets[0]);
        Assert.Equal(string.Empty, targets[1]);
        Assert.Equal(elsewhere, stale);
    }

    /// <summary>The MSBuild targets the Tooling test project requests from the tooling project it references.</summary>
    private static async Task<string> ToolingHostTargetsAsync(IReadOnlyList<string> buildArguments)
    {
        var project = Path.Combine(Skills.SkillScript.RepositoryRoot, "test", "Agentic.Tooling.Tests", "Agentic.Tooling.Tests.csproj");
        var result = await Skills.SkillScript.RunAsync("dotnet", ["msbuild", project, "-nologo", "-nodeReuse:false", "-getItem:ProjectReference", .. buildArguments],
            Skills.SkillScript.RepositoryRoot, null, TestContext.Current.CancellationToken);
        Assert.True(result.ExitCode == 0, result.Stdout + result.Stderr);
        using var items = JsonDocument.Parse(result.Stdout);
        var reference = Assert.Single(items.RootElement.GetProperty("Items").GetProperty("ProjectReference").EnumerateArray(),
            item => item.GetProperty("Filename").GetString() == "Agentic.Tooling");
        return reference.TryGetProperty("Targets", out var value) ? value.GetString()! : string.Empty;
    }

    [Fact]
    public void PreparedValidationArtifacts_ShouldVerifyRepositoryVersionAndOutputsBeforeEnablingReuse()
    {
        using var temp = new TempDirectory();
        var root = Skills.SkillScript.RepositoryRoot;
        var version = FileVersionInfo.GetVersionInfo(AgenticCli.BuildOutput).ProductVersion!;
        var testDll = typeof(ValidateLocalCommandTest).Assembly.Location;
        var manifestPath = temp.File("prepared-artifacts.json");
        var manifest = new PreparedValidationArtifacts(
            PreparedValidationArtifacts.ManifestSchema,
            PreparedValidationArtifacts.NormalizePath(root),
            "Release",
            "net10.0",
            version,
            AgenticCli.BuildOutput,
            ["Agentic.Tooling.Tests"],
            new Dictionary<string, string[]>(StringComparer.Ordinal)
            {
                ["Agentic.Tooling.Tests"] = [testDll, FakeProcess.Executable],
            });
        manifest.WriteTo(manifestPath);

        Assert.Null(PreparedValidationArtifacts.TryLoadForCurrentRun(root, version, manifestPathOverride: ""));
        Assert.Null(PreparedValidationArtifacts.TryLoadForCurrentRun(temp.Path, version, manifestPathOverride: manifestPath));

        var loaded = PreparedValidationArtifacts.TryLoadForCurrentRun(root, version, manifestPathOverride: manifestPath);
        Assert.NotNull(loaded);
        Assert.True(loaded.CanReuseTestProject("Agentic.Tooling.Tests"));
        Assert.False(loaded.CanReuseTestProject("Agentic.Tooling.Docfx.Tests"));

        Assert.Throws<InvalidDataException>(() => PreparedValidationArtifacts.TryLoadForCurrentRun(root, "99.99.99", manifestPathOverride: manifestPath));
        Assert.Throws<InvalidDataException>(() => PreparedValidationArtifacts.TryLoadForCurrentRun(root, version, manifestPathOverride: temp.File("missing.json")));

        var missingOutputManifest = manifest with
        {
            RequiredProjectFiles = new Dictionary<string, string[]>(StringComparer.Ordinal)
            {
                ["Agentic.Tooling.Tests"] = [temp.File("missing-output.dll")],
            },
        };
        missingOutputManifest.WriteTo(manifestPath);
        var loadedMissing = PreparedValidationArtifacts.TryLoadForCurrentRun(root, version, manifestPathOverride: manifestPath)!;
        Assert.Throws<InvalidDataException>(() => loadedMissing.CanReuseTestProject("Agentic.Tooling.Tests"));
    }

    private static async Task<(Dictionary<string, string?> Statuses, JsonElement Coverage)> ReadSummaryAsync(string stdout)
    {
        using var summary = JsonDocument.Parse(await File.ReadAllTextAsync(stdout.Trim(), TestContext.Current.CancellationToken));
        var statuses = summary.RootElement.GetProperty("Results").EnumerateArray()
            .ToDictionary(result => result.GetProperty("Name").GetString()!, result => result.GetProperty("Status").GetString());
        return (statuses, summary.RootElement.GetProperty("Coverage").Clone());
    }

    private static long ReadTicks(string path) => long.Parse(File.ReadAllText(path), CultureInfo.InvariantCulture);

    private static bool IsRunning(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private sealed class Fixture : IDisposable
    {
        public Fixture(params (string Name, string Suite)[] suites)
        {
            Directory.CreateDirectory(Workspace.File("repo"));
            var validator = Workspace.File("fixture-validator.ps1");
            File.WriteAllText(validator, FixtureValidator);
            Launcher = ["pwsh", "-NoProfile", "-NonInteractive", "-File", validator];
            var lines = new List<string> { "matrix:", suites.Length == 0 ? "  include: []" : "  include:" };
            lines.AddRange(suites.Select(suite => $"    - {{ name: {suite.Name}, suite: {suite.Suite} }}"));
            File.WriteAllLines(Workspace.File("workflow.yml"), lines);
        }

        public TempDirectory Workspace { get; } = new();

        public string[] Launcher { get; }

        public async Task<(int ExitCode, string Stdout, string Stderr)> RunAsync(
            int maxConcurrency = 4, int timeoutSeconds = 60, int deadlineSeconds = 0, int heartbeatSeconds = 10, string? progressFile = null,
            CancellationTokenSource? cancellation = null, IReadOnlyList<string>? launcher = null, string? outputRoot = null, bool defaultLauncher = false, int processors = 64, int? testThreads = null, string? version = null,
            Func<string, IReadOnlyList<SuiteEntry>, string, int, Diagnostics.ProgressWriter, CancellationToken, Task<PreparationResult?>>? prepareAsync = null)
        {
            var stdout = new StringWriter();
            var stderr = new StringWriter();
            var options = new ValidateLocalOptions
            {
                RepositoryRoot = Workspace.File("repo"),
                WorkflowPath = Workspace.File("workflow.yml"),
                OutputRoot = outputRoot ?? Workspace.File("out"),
                ProgressFile = progressFile,
                MaxConcurrency = maxConcurrency,
                Processors = processors,
                TestThreads = testThreads,
                Version = version,
                AvailableMemoryBytes = 64L << 30,
                TimeoutSeconds = timeoutSeconds,
                DeadlineSeconds = deadlineSeconds,
                HeartbeatSeconds = heartbeatSeconds,
                SuiteLauncher = defaultLauncher ? null : launcher ?? Launcher,
                PrepareAsync = prepareAsync,
            };
            var token = cancellation?.Token ?? TestContext.Current.CancellationToken;
            var exitCode = await ValidateLocalCommand.RunAsync(options, stdout, stderr, token);
            return (exitCode, stdout.ToString(), stderr.ToString());
        }

        public void Dispose() => Workspace.Dispose();
    }
}
