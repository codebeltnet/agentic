using System.Diagnostics;
using System.Globalization;
using Agentic.Tooling.Execution;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests;

/// <summary>
/// What <see cref="ChildProcess"/> owns, on the platform it runs on: a Windows job kills every descendant, while the
/// portable path kills the descendants the root still parents and can only report one that outlives the root.
/// </summary>
[Trait("Category", "Integration")]
public sealed class ChildProcessTest(ITestOutputHelper output) : Test(output)
{
    private static readonly string ExpectedOwnership = OperatingSystem.IsWindows() ? ChildProcess.WindowsOwnership : ChildProcess.PortableOwnership;

    /// <summary>The 2-second timeout covers starting the fake process and its sleeper grandchild, so it runs alone.</summary>
    [Trait("Category", "Integration")]
    [Collection(ProcessTimingCollection.Name)]
    public sealed class Timeout(ITestOutputHelper output) : Test(output)
    {
        [Fact]
        public async Task RunAsync_ShouldKillTheRootAndItsDescendantOnTimeout()
        {
            using var temp = new TempDirectory();
            var pidFile = temp.File("sleeper.pid");

            var outcome = await ChildProcess.RunAsync(
                new ChildProcessRequest(FakeProcess.Executable, ["--spawn-sleeper-pid", pidFile, "30000", "--sleep", "30000"], temp.Path, Timeout: TimeSpan.FromSeconds(2)),
                (_, _) => { }, null, TestContext.Current.CancellationToken);

            Assert.True(outcome.TimedOut);
            Assert.False(outcome.Cancelled);
            Assert.Null(outcome.ExitCode);
            Assert.Equal(ExpectedOwnership, outcome.Ownership);
            Assert.True(await ExitsAsync(ReadPid(pidFile)), "the descendant was killed with the root");
        }
    }

    /// <summary>The console host of a finished root ends within milliseconds on an idle machine, so it runs alone.</summary>
    [Trait("Category", "Integration")]
    [Collection(ProcessTimingCollection.Name)]
    public sealed class ConsoleHost(ITestOutputHelper output) : Test(output)
    {
        [Fact]
        public async Task RunAsync_ShouldNotReportTheConsoleHostOfAFinishedRootAsADescendant()
        {
            using var temp = new TempDirectory();

            // Whether the console host is still there when the root has exited varies per run, so one run proves nothing.
            var lingering = 0;
            for (var run = 0; run < 10; run++)
            {
                var outcome = await ChildProcess.RunAsync(
                    new ChildProcessRequest(FakeProcess.Executable, ["--exit", "0"], temp.Path, Timeout: TimeSpan.FromSeconds(60)),
                    (_, _) => { }, null, TestContext.Current.CancellationToken);
                Assert.Equal(0, outcome.ExitCode);
                if (outcome.LingeringProcesses) lingering++;
            }

            Assert.Equal(0, lingering);
        }
    }

    [Fact]
    public async Task RunAsync_ShouldKillTheRootAndItsDescendantOnCancellation()
    {
        using var temp = new TempDirectory();
        var pidFile = temp.File("sleeper.pid");
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

        var run = ChildProcess.RunAsync(
            new ChildProcessRequest(FakeProcess.Executable, ["--spawn-sleeper-pid", pidFile, "30000", "--sleep", "30000"], temp.Path, Timeout: TimeSpan.FromSeconds(60)),
            (_, _) => { }, null, cancel.Token);
        await WaitForAsync(() => File.Exists(pidFile) && new FileInfo(pidFile).Length > 0);
        await cancel.CancelAsync();
        var outcome = await run;

        Assert.True(outcome.Cancelled);
        Assert.False(outcome.TimedOut);
        Assert.Null(outcome.ExitCode);
        Assert.True(await ExitsAsync(ReadPid(pidFile)), "the descendant was killed with the root");
    }

    [Fact]
    public async Task RunAsync_ShouldReportADescendantThatOutlivesTheRootAndKillItOnlyWhereAJobOwnsIt()
    {
        using var temp = new TempDirectory();
        var hold = Directory.CreateDirectory(temp.File("hold")).FullName;
        var lines = new List<string>();

        // The root exits 0 while a descendant it started keeps the output pipes open until 'hold' is gone.
        var outcome = await ChildProcess.RunAsync(
            new ChildProcessRequest(FakeProcess.Executable, ["--spawn-stream-holder", hold, "--exit", "0"], temp.Path, Timeout: TimeSpan.FromSeconds(60)),
            (line, _) => { lock (lines) lines.Add(line); }, null, TestContext.Current.CancellationToken);
        var holder = ReadPid(Path.Combine(hold, "holder-ready.pid"));
        try
        {
            Assert.Equal(0, outcome.ExitCode);
            Assert.True(outcome.LingeringProcesses, "the surviving descendant is reported");
            Assert.Equal(ExpectedOwnership, outcome.Ownership);
            lock (lines) Assert.Contains("descendant-stdout", lines);
            if (OperatingSystem.IsWindows())
            {
                Assert.True(await ExitsAsync(holder), "the job terminated the surviving descendant");
            }
            else
            {
                // Without a process group the portable path cannot reach it; the report is the whole guarantee.
                Assert.False(HasExited(holder), "the portable path reports the descendant but cannot kill it");
            }
        }
        finally
        {
            Directory.Delete(hold, recursive: true);
            await ExitsAsync(holder);
        }
    }

    private static int ReadPid(string path) => int.Parse(File.ReadAllText(path).Trim(), CultureInfo.InvariantCulture);

    private static bool HasExited(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return process.HasExited;
        }
        catch (ArgumentException)
        {
            return true;
        }
    }

    private static async Task<bool> ExitsAsync(int pid)
    {
        var clock = Stopwatch.StartNew();
        while (!HasExited(pid))
        {
            if (clock.Elapsed > TimeSpan.FromSeconds(10)) return false;
            await Task.Delay(25, TestContext.Current.CancellationToken);
        }

        return true;
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(15), "the child did not become ready");
            await Task.Delay(25, TestContext.Current.CancellationToken);
        }
    }
}
