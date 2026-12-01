using System.Diagnostics;
using System.Reflection;

// Wave 7C real-process integration tests: environment forwarding, stdout/stderr pumping, progress reporting
// (pending/working heartbeat/completed/failed), timeouts, external cancellation, process-tree termination,
// and RunMsBuild invocation against real child processes.
internal static class ProcessIntegrationTests
{
    public static int RunChildMode(string[] childArgs)
    {
        switch (childArgs[0])
        {
            case "echo-env":
            {
                var name = childArgs[1];
                var exitCode = int.Parse(childArgs[2]);
                Console.WriteLine($"ENV={Environment.GetEnvironmentVariable(name)}");
                Console.WriteLine("   ");
                Console.Error.WriteLine($"ERR={name}");
                return exitCode;
            }
            case "sleep":
            {
                var ms = int.Parse(childArgs[1]);
                Console.WriteLine("child-started");
                Console.Out.Flush();
                Thread.Sleep(ms);
                Console.WriteLine("child-finished");
                return 0;
            }
            case "silent-sleep":
            {
                var ms = int.Parse(childArgs[1]);
                Thread.Sleep(ms);
                return 0;
            }
            case "spawn-stream-holder":
            {
                var (exe, prefix) = SelfHostCommand();
                using var descendant = Process.Start(new ProcessStartInfo(exe, $"{prefix}--child hold-streams \"{childArgs[1]}\"")
                {
                    UseShellExecute = false
                });
                return descendant is null ? 98 : 0;
            }
            case "hold-streams":
            {
                Console.WriteLine("descendant-stdout");
                Console.Error.WriteLine("descendant-stderr");
                var deadline = Stopwatch.StartNew();
                while (deadline.Elapsed < TimeSpan.FromSeconds(15) && Directory.Exists(childArgs[1]))
                {
                    Thread.Sleep(50);
                }

                return 0;
            }
            default:
                Console.Error.WriteLine($"Unknown child mode: {childArgs[0]}");
                return 99;
        }
    }

    private static (string FileName, string ArgPrefix) SelfHostCommand()
    {
        var procPath = Environment.ProcessPath ?? "dotnet";
        var entryDll = Assembly.GetEntryAssembly()?.Location;
        var procName = Path.GetFileNameWithoutExtension(procPath);
        if (procName.Equals("dotnet", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(entryDll))
        {
            return (procPath, $"\"{entryDll}\" ");
        }

        return (procPath, string.Empty);
    }

    public static void Run(DocfxTestHost h)
    {
        EnvironmentAndExitCodes(h);
        TimeoutAndCancellation(h);
        InheritedStreamsRespectDeadline(h);
        HeartbeatProgress(h);
        MsBuildInvocation(h);
    }

    private static void InheritedStreamsRespectDeadline(DocfxTestHost h)
    {
        var (exe, prefix) = SelfHostCommand();
        var root = RunActionTarget.NewTempRoot("docfx-stream-drain");
        try
        {
            foreach (var cancel in new[] { false, true })
            {
                using var cancellation = new CancellationTokenSource();
                var deadline = TimeSpan.FromSeconds(3);
                var runner = ProcessUnderTest.Create(h, ["Git"], cancel ? TimeSpan.FromSeconds(30) : deadline, quiet: true);
                if (cancel)
                {
                    cancellation.CancelAfter(deadline);
                }

                var elapsed = Stopwatch.StartNew();
                var result = runner.Run(exe, $"{prefix}--child spawn-stream-holder \"{root}\"", Path.GetTempPath(),
                    permission: "Git", cancellationToken: cancellation.Token);
                h.True(elapsed.Elapsed < TimeSpan.FromSeconds(9), $"inherited stream drain exceeded its deadline ({elapsed.Elapsed})");
                h.Equal(cancel ? -2 : -1, result.ExitCode, "drain interruption preserves the cancellation or timeout exit code");
                h.Contains(cancel ? "was cancelled" : "timed out after", result.StdErr, "drain interruption reports its cause");
                h.Contains("descendant-stdout", result.StdOut, "stdout received before drain interruption is preserved");
                h.Contains("descendant-stderr", result.StdErr, "stderr received before drain interruption is preserved");
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static void EnvironmentAndExitCodes(DocfxTestHost h)
    {
        var (exe, prefix) = SelfHostCommand();
        var wd = Path.GetTempPath();
        var runner = ProcessUnderTest.Create(h, ["Git", "NoBuild"], TimeSpan.FromSeconds(30), quiet: false);
        var progress = runner.Progress("Integration", "echo-env");

        var env = new Dictionary<string, string> { ["DOCFX_TEST_PROBE"] = "wave7-value" };
        var ok = (ExitCode: 0, StdOut: string.Empty, StdErr: string.Empty);
        var okStderr = ProcessUnderTest.CaptureConsoleError(() =>
        {
            ok = runner.Run(exe, $"{prefix}--child echo-env DOCFX_TEST_PROBE 0", wd,
                environment: env, permission: "Git", progress: progress);
        });
        h.Equal(0, ok.ExitCode, "child exit code 0 is preserved");
        h.Contains("ENV=wave7-value", ok.StdOut, "environment variables are passed to the child process");
        h.Contains("ERR=DOCFX_TEST_PROBE", ok.StdErr, "child standard error is captured");
        h.Contains("Integration | echo-env | pid ", okStderr, "progress lines include phase, detail, and pid");
        h.Contains("[✓]", okStderr, "zero exit emits completed progress line");

        var fail = (ExitCode: 0, StdOut: string.Empty, StdErr: string.Empty);
        var failStderr = ProcessUnderTest.CaptureConsoleError(() =>
        {
            fail = runner.Run(exe, $"{prefix}--child echo-env DOCFX_TEST_PROBE 7", wd,
                environment: null, permission: "NoBuild", progress: progress);
        });
        h.Equal(7, fail.ExitCode, "non-zero exit code is preserved");
        h.Contains("ENV=", fail.StdOut, "stdout is captured even on non-zero exit");
        h.Contains("current: exit 7", failStderr, "non-zero exit emits failed progress line with exit code");

        var noProgress = runner.Run(exe, $"{prefix}--child echo-env DOCFX_TEST_PROBE 0", wd,
            environment: null, permission: "Git", progress: null);
        h.Equal(0, noProgress.ExitCode, "running without progress succeeds");

        var counts = runner.Counts();
        var key = Path.GetFileNameWithoutExtension(exe).ToLowerInvariant();
        h.Equal(3, counts[key], "every real process launch is tallied");
    }

    private static void TimeoutAndCancellation(DocfxTestHost h)
    {
        var (exe, prefix) = SelfHostCommand();
        var wd = Path.GetTempPath();

        // Timeout with progress reporting.
        var shortTimeoutRunner = ProcessUnderTest.Create(h, ["Git"], TimeSpan.FromSeconds(1), quiet: false);
        var progress = shortTimeoutRunner.Progress("TimeoutTest", "sleep");
        var timedOut = (ExitCode: 0, StdOut: string.Empty, StdErr: string.Empty);
        var timeoutStderr = ProcessUnderTest.CaptureConsoleError(() =>
        {
            timedOut = shortTimeoutRunner.Run(exe, $"{prefix}--child sleep 30000", wd,
                permission: "Git", progress: progress);
        });
        h.Equal(-1, timedOut.ExitCode, "a timed-out process returns exit code -1");
        h.Contains("timed out after", timedOut.StdErr, "timeout error message names the timeout");
        h.Contains("timed out after", timeoutStderr, "timeout emits a failed progress line with the timeout reason");

        // Timeout without progress reporting.
        var timedOutQuiet = shortTimeoutRunner.Run(exe, $"{prefix}--child silent-sleep 30000", wd,
            permission: "Git", progress: null);
        h.Equal(-1, timedOutQuiet.ExitCode, "timeout without progress still returns exit code -1");
        h.Contains("timed out after", timedOutQuiet.StdErr, "timeout without progress still reports timeout in stderr");

        // External cancellation.
        var cancelRunner = ProcessUnderTest.Create(h, ["Git"], TimeSpan.FromSeconds(30), quiet: false);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(400));
        var cancelled = (ExitCode: 0, StdOut: string.Empty, StdErr: string.Empty);
        var cancelStderr = ProcessUnderTest.CaptureConsoleError(() =>
        {
            cancelled = cancelRunner.Run(exe, $"{prefix}--child sleep 30000", wd,
                permission: "Git", cancellationToken: cts.Token, progress: cancelRunner.Progress("CancelTest", "sleep"));
        });
        h.Equal(-2, cancelled.ExitCode, "an externally cancelled process returns exit code -2");
        h.Contains("was cancelled", cancelled.StdErr, "cancellation message states the process was cancelled");
        h.Contains("was cancelled", cancelStderr, "cancellation emits a failed progress line");
    }

    private static void HeartbeatProgress(DocfxTestHost h)
    {
        var (exe, prefix) = SelfHostCommand();
        var wd = Path.GetTempPath();
        var runner = ProcessUnderTest.Create(h, ["Git"], TimeSpan.FromSeconds(30), quiet: false);
        var progress = runner.Progress("HeartbeatTest", "11s sleep");

        // The heartbeat interval is 10 s; sleeping 11.2 s guarantees one 'working' heartbeat before exit.
        var result = (ExitCode: 0, StdOut: string.Empty, StdErr: string.Empty);
        var stderr = ProcessUnderTest.CaptureConsoleError(() =>
        {
            result = runner.Run(exe, $"{prefix}--child sleep 11200", wd,
                permission: "Git", progress: progress);
        });
        h.Equal(0, result.ExitCode, "heartbeat child exits cleanly");
        h.Contains("child-finished", result.StdOut, "heartbeat child completes its sleep");
        h.Contains("current: child-started", stderr, "heartbeat line includes the last recorded non-blank output");
        h.Contains("[✓]", stderr, "heartbeat child emits completed line on exit");
    }

    private static void MsBuildInvocation(DocfxTestHost h)
    {
        var runner = ProcessUnderTest.Create(h, ["MsBuildEval"], TimeSpan.FromSeconds(30), quiet: true);
        var result = runner.RunMsBuild("--version", Path.GetTempPath());
        h.Equal(0, result.ExitCode, "RunMsBuild invokes dotnet successfully when MsBuildEval is permitted");
        h.True(!string.IsNullOrWhiteSpace(result.StdOut), "RunMsBuild returns standard output from dotnet");
        h.Equal(1, runner.Counts()["dotnet"], "RunMsBuild counts against dotnet");
    }
}
