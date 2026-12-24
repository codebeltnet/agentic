using System.Diagnostics;
using System.Globalization;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests;

[Trait("Category", "Integration")]
public class GitProcessTest : Test
{
    public GitProcessTest(ITestOutputHelper output) : base(output)
    {
    }

    [Fact]
    public async Task RunProcessAsync_ShouldTerminateSurvivingDescendantHoldingOutputPipeAfterRootExits()
    {
        using var workspace = new TempDirectory();
        var pidFile = workspace.File("descendant.pid");
        var startInfo = Git.CreateStartInfo(
            FakeProcess.Executable,
            workspace.Path,
            ["--spawn-sleeper-pid", pidFile, "30000", "--stdout", "root-done", "--exit", "0"]);

        var stopwatch = Stopwatch.StartNew();
        await Assert.ThrowsAsync<TimeoutException>(() =>
            Git.RunProcessAsync(startInfo, TestContext.Current.CancellationToken, drainTimeout: TimeSpan.FromMilliseconds(500)));
        stopwatch.Stop();

        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(10), $"Expected prompt drain timeout, took {stopwatch.Elapsed.TotalSeconds:0.0}s.");
        Assert.True(File.Exists(pidFile), "Descendant should have recorded its PID before the root exited.");
        var childPid = int.Parse(File.ReadAllText(pidFile).Trim(), CultureInfo.InvariantCulture);

        var dead = await WaitForProcessExitAsync(childPid, TimeSpan.FromSeconds(3));
        if (!dead)
        {
            TryKill(childPid);
        }

        Assert.True(dead, $"Descendant process {childPid} survived after root exited while retaining stdout/stderr pipes.");
    }

    [Fact]
    public async Task RunProcessAsync_ShouldTerminateWholeTreeOnCancellation()
    {
        using var workspace = new TempDirectory();
        var pidFile = workspace.File("cancelled-descendant.pid");
        var startInfo = Git.CreateStartInfo(
            FakeProcess.Executable,
            workspace.Path,
            ["--spawn-sleeper-pid", pidFile, "30000", "--sleep", "30000"]);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var runTask = Git.RunProcessAsync(startInfo, cts.Token, drainTimeout: TimeSpan.FromMilliseconds(500));

        var deadline = Stopwatch.StartNew();
        while (!File.Exists(pidFile) && deadline.Elapsed < TimeSpan.FromSeconds(5))
        {
            await Task.Delay(25, TestContext.Current.CancellationToken);
        }

        Assert.True(File.Exists(pidFile), "Descendant should have started before cancellation.");
        var childPid = int.Parse(File.ReadAllText(pidFile).Trim(), CultureInfo.InvariantCulture);

        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runTask);

        var dead = await WaitForProcessExitAsync(childPid, TimeSpan.FromSeconds(3));
        if (!dead)
        {
            TryKill(childPid);
        }

        Assert.True(dead, $"Descendant process {childPid} survived after cancellation.");
    }

    private static async Task<bool> WaitForProcessExitAsync(int pid, TimeSpan timeout)
    {
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < timeout)
        {
            if (!IsProcessAlive(pid))
            {
                return true;
            }
            await Task.Delay(25);
        }
        return !IsProcessAlive(pid);
    }

    private static bool IsProcessAlive(int pid)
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
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private static void TryKill(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            process.Kill(entireProcessTree: true);
        }
        catch
        {
        }
    }
}
