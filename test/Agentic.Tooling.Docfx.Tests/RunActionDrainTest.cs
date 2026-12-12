using System.Diagnostics;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Docfx.Tests;

/// <summary>
/// The bounded pipe drain of run-action child processes. It runs in the serial console collection because it starves the
/// thread pool on purpose: a loaded host is exactly where a pool-dependent drain reported closed pipes as left open.
/// </summary>
[Collection(ConsoleCollection.Name)]
public sealed class RunActionDrainTest(ITestOutputHelper output) : Test(output)
{
    [Fact]
    public void DrainPumps_ShouldSeeFinishedPumpsWhileTheThreadPoolIsStarved()
    {
        ThreadPool.GetMinThreads(out var workers, out _);
        // Not disposed: blockers still queued when the test ends wait on it after release.
        var release = new ManualResetEventSlim();
        try
        {
            for (var i = 0; i < workers * 4; i++)
            {
                ThreadPool.QueueUserWorkItem(_ => release.Wait());
            }

            var stdout = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var stderr = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var waiter = Thread.CurrentThread;
            var finisher = new Thread(() =>
            {
                // The pumps finish only once the drain is waiting, as they do when a child exits during the drain.
                while ((waiter.ThreadState & System.Threading.ThreadState.WaitSleepJoin) == 0)
                {
                    Thread.Yield();
                }

                stdout.TrySetResult("out");
                stderr.TrySetResult("err");
            }) { IsBackground = true };
            finisher.Start();

            var clock = Stopwatch.StartNew();
            var drained = RunActionProcesses.DrainPumps(stdout.Task, stderr.Task, TimeSpan.FromSeconds(10));

            Assert.True(drained, "finished pumps are a completed drain");
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5), $"the drain ended with the pumps, not at its deadline ({clock.Elapsed})");
        }
        finally
        {
            release.Set();
        }
    }
}
