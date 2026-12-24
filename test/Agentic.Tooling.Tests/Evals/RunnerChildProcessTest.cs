using System.Text.Json.Nodes;
using Agentic.Evals;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests.Evals;

[Trait("Category", "Integration")]
public sealed class RunnerChildProcessTest(ITestOutputHelper output) : Test(output)
{
    [Fact]
    public void HeartbeatTick_ShouldCoalesceOnlyTheConsoleWhileRelayIsRecent()
    {
        using var scratch = new TempDirectory();
        using var console = new StringWriter();
        using var child = StartChild(scratch, console, "Start-Sleep -Seconds 30");
        Assert.Contains("process launched", console.ToString(), StringComparison.Ordinal);
        console.GetStringBuilder().Clear();

        child.LastHeartbeatUtc = DateTime.UtcNow.AddSeconds(-10);
        child.LastRelayActivityUtc = DateTime.UtcNow;
        child.HeartbeatTick();
        Assert.Equal(string.Empty, console.ToString());
        Assert.Equal(2, ReadEvents(scratch).Length);

        child.LastHeartbeatUtc = DateTime.UtcNow.AddSeconds(-10);
        child.LastRelayActivityUtc = DateTime.UtcNow.AddSeconds(-10);
        child.HeartbeatTick();

        Assert.Contains("running", console.ToString(), StringComparison.Ordinal);
        var events = ReadEvents(scratch);
        Assert.Equal(3, events.Length);
        Assert.All(events, entry =>
        {
            Assert.Equal("arm-1-with_skill", entry["worker"]!.GetValue<string>());
            Assert.NotNull(entry["ts"]);
        });
    }

    [Fact]
    public async Task Complete_ShouldKeepRawStreamsAndReportTheExitAfterRelay()
    {
        const string script = """
            [Console]::Error.WriteLine('@@AGENTIC-PROGRESS@@ {"state":"running","phase":"fixture"}')
            [Console]::Error.WriteLine('raw child diagnostic')
            [Console]::Out.Write('{"status":"failed"}')
            exit 7
            """;
        using var scratch = new TempDirectory();
        using var console = new StringWriter();
        using var child = StartChild(scratch, console, script);

        Assert.Equal(0, await RunnerChildProcess.WaitAnyAsync([child], TestContext.Current.CancellationToken));
        Assert.Equal(7, child.Complete());

        Assert.Equal("""{"status":"failed"}""", File.ReadAllText(child.StdoutPath));
        Assert.Contains("raw child diagnostic", File.ReadAllText(child.StderrPath), StringComparison.Ordinal);
        Assert.Contains("(relay)", console.ToString(), StringComparison.Ordinal);
        Assert.Contains("exitCode=7", console.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("raw child diagnostic", console.ToString(), StringComparison.Ordinal);
        Assert.Contains(ReadEvents(scratch), entry => entry["origin"]!.GetValue<string>() == "relay");
        Assert.True(child.TerminationObserved);
        Assert.True(child.OutputDrainCompleted);
    }

    [Theory]
    [InlineData(true, "cancelled")]
    [InlineData(false, "timed-out")]
    public async Task WaitAnyAsync_ShouldStopOwnedChildWhenCancelledOrPastItsDeadline(bool cancel, string expectedState)
    {
        using var scratch = new TempDirectory();
        using var console = new StringWriter();
        using var child = StartChild(scratch, console, "Start-Sleep -Seconds 30", timeoutSeconds: cancel ? 30 : 1);
        if (cancel)
        {
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            cancellation.CancelAfter(TimeSpan.FromMilliseconds(100));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => RunnerChildProcess.WaitAnyAsync([child], cancellation.Token));
        }
        else
        {
            Assert.Equal(0, await RunnerChildProcess.WaitAnyAsync([child], TestContext.Current.CancellationToken));
        }

        Assert.Null(child.Complete(cancel ? "test cancellation" : string.Empty));
        Assert.True(child.TerminationObserved);
        Assert.True(child.OutputDrainCompleted);
        Assert.Empty(child.CleanupFailures);
        Assert.Contains(expectedState, console.ToString(), StringComparison.Ordinal);
        Assert.Equal(expectedState, ReadEvents(scratch)[^1]["state"]!.GetValue<string>());
    }

    [Fact]
    public async Task WaitAnyAsync_ShouldReturnWhicheverChildExitsFirstSoAFreedSlotIsRefilled()
    {
        using var slowScratch = new TempDirectory();
        using var fastScratch = new TempDirectory();
        using var console = new StringWriter();
        using var slow = StartChild(slowScratch, console, "Start-Sleep -Seconds 30");
        using var fast = StartChild(fastScratch, console, "'{}'");

        Assert.Equal(1, await RunnerChildProcess.WaitAnyAsync([slow, fast], TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task WaitAnyAsync_ShouldReturnAtOnceWithoutChildren() =>
        Assert.Equal(-1, await RunnerChildProcess.WaitAnyAsync([], TestContext.Current.CancellationToken));

    [Fact]
    public void CreateStartInfo_ShouldStartAHeadlessChildWithCapturedStreamsAndAnExactArgumentVector()
    {
        var info = RunnerChildProcess.CreateStartInfo("dotnet", ["cli/eval-runner.dll", "runner", "fixture", "execute", "--run", "a b/run.json"], Path.GetTempPath());

        Assert.False(info.UseShellExecute);
        Assert.True(info.CreateNoWindow);
        Assert.True(info.RedirectStandardOutput);
        Assert.True(info.RedirectStandardError);
        Assert.Equal(["cli/eval-runner.dll", "runner", "fixture", "execute", "--run", "a b/run.json"], info.ArgumentList);
    }

    private static RunnerChildProcess StartChild(TempDirectory scratch, StringWriter console, string script, int timeoutSeconds = 30) =>
        RunnerChildProcess.Start(RunnerEnvironment.ResolvePowerShellPath(), ["-NoProfile", "-NonInteractive", "-Command", script],
            scratch.Path, scratch.File("result.json"), scratch.File("child.stderr"), timeoutSeconds,
            runner: "fixture", workerId: "arm-1-with_skill", progressLogPath: scratch.File("progress.jsonl"),
            heartbeatSeconds: 5, stderrWriter: console);

    private static JsonObject[] ReadEvents(TempDirectory scratch) =>
        File.ReadLines(scratch.File("progress.jsonl")).Select(line => JsonNode.Parse(line)!.AsObject()).ToArray();
}
