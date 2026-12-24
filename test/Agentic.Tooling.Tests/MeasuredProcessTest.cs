using Agentic.Tooling.Execution;
using Agentic.Tooling.Measurement;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests;

[Trait("Category", "Integration")]
public class MeasuredProcessTest : Test
{
    public MeasuredProcessTest(ITestOutputHelper output) : base(output)
    {
    }

    [Fact]
    public async Task RunAsync_ShouldRecordExitCodeStreamsAndSilence()
    {
        using var workspace = new TempDirectory();
        var workload = FakeProcess.Workload("timing", "--stdout", "first", "--sleep", "1500", "--stderr", "progress", "--exit", "3");

        var run = await MeasuredProcess.RunAsync(workload, 1, workspace.Path, new Dictionary<string, string>(), workspace.File("timing.log"), null, TestContext.Current.CancellationToken);

        TestOutput.WriteLine(System.Text.Json.JsonSerializer.Serialize(run));
        Assert.Equal(3, run.ExitCode);
        Assert.False(run.TimedOut);
        Assert.Equal(1, run.StdoutLines);
        Assert.Equal(1, run.StderrLines);
        Assert.NotNull(run.FirstStderrSeconds);
        Assert.True(run.FirstStderrSeconds >= 1.4, "stderr arrives after the scripted sleep");
        Assert.True(run.MaxSilenceSeconds >= 1.4, "the scripted silence is measured");
        Assert.True(run.MaxStderrSilenceSeconds >= run.FirstStderrSeconds, "stderr silence counts from launch");
        Assert.Contains(" E progress", await File.ReadAllTextAsync(workspace.File("timing.log"), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task RunAsync_ShouldKillWholeTreeOnTimeout()
    {
        using var workspace = new TempDirectory();
        var workload = FakeProcess.Workload("hang", "--spawn-sleeper", "60000", "--sleep", "60000") with { TimeoutSeconds = 2 };

        var run = await MeasuredProcess.RunAsync(workload, 1, workspace.Path, new Dictionary<string, string>(), workspace.File("hang.log"), null, TestContext.Current.CancellationToken);

        Assert.True(run.TimedOut);
        Assert.Null(run.ExitCode);
        Assert.True(run.WallSeconds < 15, $"timeout enforced promptly, took {run.WallSeconds}s");
        if (OperatingSystem.IsWindows())
        {
            Assert.Equal("suspended-start-job", run.Ownership);
            Assert.True(run.ProcessesCreated >= 2, "the grandchild was created inside the job");
            Assert.False(run.LingeringProcesses, "job termination left no live process");
        }
    }

    [Fact]
    public async Task RunAsync_ShouldReportLivenessWhileChildIsSilent()
    {
        using var workspace = new TempDirectory();
        var workload = FakeProcess.Workload("silent", "--sleep", "1200", "--stdout", "done");
        var observations = new List<RunLiveness>();

        await MeasuredProcess.RunAsync(workload, 1, workspace.Path, new Dictionary<string, string>(), workspace.File("silent.log"),
            async (liveness, token) =>
            {
                try
                {
                    while (true)
                    {
                        await Task.Delay(300, token);
                        lock (observations)
                        {
                            observations.Add(liveness());
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                }
            },
            TestContext.Current.CancellationToken);

        // The child prints after 1.2 seconds. On a busy machine a later observation can see that line before the child exits.
        var whileSilent = observations.Where(o => o.ElapsedSeconds < 1.2).ToList();
        Assert.NotEmpty(whileSilent);
        Assert.All(whileSilent, o => Assert.Equal(0, o.OutputLines));
    }

    [Fact]
    public async Task ChildProcess_ShouldPropagateOutputReaderFailures()
    {
        using var workspace = new TempDirectory();
        var request = new ChildProcessRequest(FakeProcess.Executable, ["--stdout", "line-one", "--stdout", "line-two"], workspace.Path, Timeout: TimeSpan.FromSeconds(30));

        var error = await Assert.ThrowsAsync<IOException>(() =>
            ChildProcess.RunAsync(request, (_, _) => throw new IOException("simulated log write failure"), null, TestContext.Current.CancellationToken));

        Assert.Equal("simulated log write failure", error.Message);
    }

    [Fact]
    public async Task EnvironmentSnapshot_ShouldTerminateTreeOnTimeoutAndCancellation()
    {
        using var workspace = new TempDirectory();
        await Assert.ThrowsAsync<TimeoutException>(() =>
            EnvironmentSnapshot.RunCommandAsync(FakeProcess.Executable, ["--spawn-sleeper", "60000", "--sleep", "60000"], workspace.Path, TestContext.Current.CancellationToken, TimeSpan.FromSeconds(1)));

        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cancellation.CancelAfter(TimeSpan.FromMilliseconds(300));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            EnvironmentSnapshot.RunCommandAsync(FakeProcess.Executable, ["--spawn-sleeper", "60000", "--sleep", "60000"], workspace.Path, cancellation.Token, TimeSpan.FromSeconds(30)));
    }
}
