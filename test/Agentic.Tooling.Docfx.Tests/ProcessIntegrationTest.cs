using System.Diagnostics;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Docfx.Tests;

/// <summary>Keep process deadlines independent of concurrent compiler, browser and SDK launches.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ProcessTimingCollection
{
    public const string Name = "Process timing";
}

/// <summary>
/// Real child-process lifecycle integration tests that do not capture <see cref="Console.Error"/>:
/// inherited stream drain deadlines, quiet timeouts, and <see cref="DocfxProcessRunner.RunMsBuild"/>.
/// </summary>
[Collection(ProcessTimingCollection.Name)]
public sealed class ProcessExecutionIntegrationTest(ITestOutputHelper output) : Test(output)
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Run_ShouldRespectDeadlineWhenDescendantHoldsInheritedStreams(bool cancel)
    {
        using var temp = new TempDirectory();
        using var cancellation = new CancellationTokenSource();
        var deadline = TimeSpan.FromSeconds(4);
        var runner = new DocfxProcessRunner([ProcessPermission.Git], cancel ? TimeSpan.FromSeconds(30) : deadline, quietProgress: true);
        Task? cancelTrigger = null;
        if (cancel)
        {
            var readyFile = temp.Combine("holder-ready.pid");
            cancellation.CancelAfter(TimeSpan.FromSeconds(8));
            cancelTrigger = Task.Run(async () =>
            {
                var watch = Stopwatch.StartNew();
                while (!File.Exists(readyFile) && watch.Elapsed < TimeSpan.FromSeconds(7) && !cancellation.IsCancellationRequested)
                {
                    await Task.Delay(20).ConfigureAwait(false);
                }

                // Give the root process a brief moment to exit so cancellation interrupts the inherited-stream drain.
                await Task.Delay(250).ConfigureAwait(false);
                await cancellation.CancelAsync().ConfigureAwait(false);
            }, TestContext.Current.CancellationToken);
        }

        var elapsed = Stopwatch.StartNew();
        var result = runner.Run(
            FakeProcess.Executable,
            $"--spawn-stream-holder \"{temp.Path}\"",
            Path.GetTempPath(),
            permission: ProcessPermission.Git,
            cancellationToken: cancellation.Token);
        if (cancelTrigger is not null)
        {
            await cancelTrigger;
        }

        Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds(9), $"inherited stream drain exceeded its deadline ({elapsed.Elapsed})");
        Assert.Equal(cancel ? -2 : -1, result.ExitCode);
        Assert.Contains(cancel ? "was cancelled" : "timed out after", result.StdErr, StringComparison.Ordinal);
        Assert.Contains("descendant-stdout", result.StdOut, StringComparison.Ordinal);
        Assert.Contains("descendant-stderr", result.StdErr, StringComparison.Ordinal);
    }

    [Fact]
    public void Run_ShouldReturnTimeoutWithoutProgressReporting()
    {
        var runner = new DocfxProcessRunner([ProcessPermission.Git], TimeSpan.FromSeconds(1), quietProgress: false);
        var result = runner.Run(
            FakeProcess.Executable,
            "--sleep 30000",
            Path.GetTempPath(),
            permission: ProcessPermission.Git,
            cancellationToken: TestContext.Current.CancellationToken,
            progress: null);

        Assert.Equal(-1, result.ExitCode);
        Assert.Contains("timed out after", result.StdErr, StringComparison.Ordinal);
    }

    [Fact]
    public void Run_ShouldWaitForARunningHeartbeatBeforeItReturns()
    {
        using var stderr = new SlowHeartbeatWriter();
        var runner = new DocfxProcessRunner([ProcessPermission.Git], TimeSpan.FromSeconds(30), quietProgress: false) { HeartbeatInterval = TimeSpan.FromMilliseconds(100) };
        ProcessResult result;
        using (DocfxOutput.Capture(null, stderr))
        {
            // The first heartbeat is still writing when the process exits.
            result = runner.Run(FakeProcess.Executable, $"--wait-file \"{stderr.StartedFile}\"", Path.GetTempPath(),
                permission: ProcessPermission.Git, cancellationToken: TestContext.Current.CancellationToken,
                progress: new ProcessProgress("Integration", "heartbeat"));
        }

        Assert.Equal(0, result.ExitCode);
        Assert.True(stderr.Started > 0, "no heartbeat ran");
        Assert.Equal(stderr.Started, stderr.Finished);
    }

    private sealed class SlowHeartbeatWriter : StringWriter
    {
        private readonly TempDirectory temp = new();
        private int started;
        private int finished;

        public string StartedFile => temp.Combine("heartbeat-started");

        public int Started => Volatile.Read(ref started);

        public int Finished => Volatile.Read(ref finished);

        public override void WriteLine(string? value)
        {
            if (value?.Contains("last output", StringComparison.Ordinal) != true || value.Contains('\u2713'))
            {
                return;
            }

            Interlocked.Increment(ref started);
            File.WriteAllText(StartedFile, string.Empty);
            Thread.Sleep(TimeSpan.FromSeconds(1));
            Interlocked.Increment(ref finished);
        }

        protected override void Dispose(bool disposing)
        {
            temp.Dispose();
            base.Dispose(disposing);
        }
    }

    [Fact]
    public void RunMsBuild_ShouldInvokeDotnetAndCountLaunch()
    {
        var runner = new DocfxProcessRunner([ProcessPermission.MsBuildEval], TimeSpan.FromSeconds(30), quietProgress: true);
        var result = runner.RunMsBuild("--version", Path.GetTempPath());

        Assert.Equal(0, result.ExitCode);
        Assert.False(string.IsNullOrWhiteSpace(result.StdOut));
        Assert.Equal(1, runner.SnapshotCounts()["dotnet"]);
    }
}

/// <summary>
/// Real child-process progress integration tests that capture <see cref="Console.Error"/>:
/// environment forwarding, exit codes, timeout/cancellation progress lines, and heartbeat emission.
/// </summary>
public sealed class ProcessProgressIntegrationTest(ITestOutputHelper output) : Test(output)
{
    [Fact]
    public void Run_ShouldForwardEnvironmentPreserveExitCodesAndEmitProgress()
    {
        var wd = Path.GetTempPath();
        var runner = new DocfxProcessRunner([ProcessPermission.Git, ProcessPermission.NoBuild], TimeSpan.FromSeconds(30), quietProgress: false);
        var progress = new ProcessProgress("Integration", "echo-env");

        var env = new Dictionary<string, string> { ["DOCFX_TEST_PROBE"] = "wave7-value" };
        ProcessResult ok = default!;
        var okStderr = ConsoleCapture.RunError(() =>
        {
            ok = runner.Run(
                FakeProcess.Executable,
                "--echo-env DOCFX_TEST_PROBE --stdout \"   \" --stderr ERR=DOCFX_TEST_PROBE --exit 0",
                wd,
                environment: env,
                permission: ProcessPermission.Git,
                progress: progress);
        });
        Assert.Equal(0, ok.ExitCode);
        Assert.Contains("ENV=wave7-value", ok.StdOut, StringComparison.Ordinal);
        Assert.Contains("ERR=DOCFX_TEST_PROBE", ok.StdErr, StringComparison.Ordinal);
        Assert.Contains("Integration | echo-env | pid ", okStderr, StringComparison.Ordinal);
        Assert.Contains("[✓]", okStderr, StringComparison.Ordinal);

        ProcessResult fail = default!;
        var failStderr = ConsoleCapture.RunError(() =>
        {
            fail = runner.Run(
                FakeProcess.Executable,
                "--echo-env DOCFX_TEST_PROBE --stderr ERR=DOCFX_TEST_PROBE --exit 7",
                wd,
                environment: null,
                permission: ProcessPermission.NoBuild,
                progress: progress);
        });
        Assert.Equal(7, fail.ExitCode);
        Assert.Contains("ENV=", fail.StdOut, StringComparison.Ordinal);
        Assert.Contains("current: exit 7", failStderr, StringComparison.Ordinal);

        var noProgress = runner.Run(
            FakeProcess.Executable,
            "--echo-env DOCFX_TEST_PROBE --exit 0",
            wd,
            environment: null,
            permission: ProcessPermission.Git,
            cancellationToken: TestContext.Current.CancellationToken,
            progress: null);
        Assert.Equal(0, noProgress.ExitCode);

        var key = Path.GetFileNameWithoutExtension(FakeProcess.Executable).ToLowerInvariant();
        Assert.Equal(3, runner.SnapshotCounts()[key]);
    }

    [Fact]
    public void Run_ShouldReportTimeoutAndExternalCancellationOnProgressStream()
    {
        var wd = Path.GetTempPath();

        var shortTimeoutRunner = new DocfxProcessRunner([ProcessPermission.Git], TimeSpan.FromSeconds(1), quietProgress: false);
        ProcessResult timedOut = default!;
        var timeoutStderr = ConsoleCapture.RunError(() =>
        {
            timedOut = shortTimeoutRunner.Run(
                FakeProcess.Executable,
                "--stdout child-started --sleep 30000",
                wd,
                permission: ProcessPermission.Git,
                progress: new ProcessProgress("TimeoutTest", "sleep"));
        });
        Assert.Equal(-1, timedOut.ExitCode);
        Assert.Contains("timed out after", timedOut.StdErr, StringComparison.Ordinal);
        Assert.Contains("timed out after", timeoutStderr, StringComparison.Ordinal);

        var cancelRunner = new DocfxProcessRunner([ProcessPermission.Git], TimeSpan.FromSeconds(30), quietProgress: false);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(400));
        ProcessResult cancelled = default!;
        var cancelStderr = ConsoleCapture.RunError(() =>
        {
            cancelled = cancelRunner.Run(
                FakeProcess.Executable,
                "--stdout child-started --sleep 30000",
                wd,
                permission: ProcessPermission.Git,
                cancellationToken: cts.Token,
                progress: new ProcessProgress("CancelTest", "sleep"));
        });
        Assert.Equal(-2, cancelled.ExitCode);
        Assert.Contains("was cancelled", cancelled.StdErr, StringComparison.Ordinal);
        Assert.Contains("was cancelled", cancelStderr, StringComparison.Ordinal);
    }

    [Fact]
    public void Run_ShouldEmitWorkingHeartbeatAfterTenSeconds()
    {
        var runner = new DocfxProcessRunner([ProcessPermission.Git], TimeSpan.FromSeconds(30), quietProgress: false);
        var progress = new ProcessProgress("HeartbeatTest", "11s sleep");

        // The production heartbeat interval is 10 s; sleeping 11.2 s guarantees one working heartbeat before exit.
        ProcessResult result = default!;
        var stderr = ConsoleCapture.RunError(() =>
        {
            result = runner.Run(
                FakeProcess.Executable,
                "--stdout child-started --sleep 11200 --stdout child-finished",
                Path.GetTempPath(),
                permission: ProcessPermission.Git,
                progress: progress);
        });

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("child-finished", result.StdOut, StringComparison.Ordinal);
        Assert.Contains("current: child-started", stderr, StringComparison.Ordinal);
        Assert.Contains("[✓]", stderr, StringComparison.Ordinal);
    }
}
