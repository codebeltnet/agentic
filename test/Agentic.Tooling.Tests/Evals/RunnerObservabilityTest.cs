using System.Text.Json.Nodes;
using Agentic.Evals;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests.Evals;

/// <summary>
/// Live observability of runner child processes and of the model processes a runner starts: a quiet process stays
/// visibly alive, real activity is counted without corrupting the captured result, a hang ends in one timed-out
/// diagnostic, failures name their last known state without echoing raw output, and nested relay coalesces only the
/// console. Ported from <c>test-runner-observability.ps1</c> and <c>test-progress-coalescing.ps1</c>.
/// </summary>
[Trait("Category", "Integration")]
public sealed class RunnerObservabilityTest(ITestOutputHelper output) : Test(output)
{
    private const string Worker = "arm-1-with_skill";

    private static string Text(JsonNode? node) => PackageIntegrity.JsonText(node);

    private static long Long(JsonNode? node) => node is JsonValue value && value.TryGetValue<long>(out var n) ? n : 0;

    private static JsonObject[] Events(string log) =>
        File.Exists(log) ? [.. File.ReadLines(log).Where(l => l.Length > 0).Select(l => JsonNode.Parse(l)!.AsObject())] : [];

    private static JsonObject[] Heartbeats(IEnumerable<JsonObject> events) =>
        [.. events.Where(e => Text(e["state"]) == "running" && Text(e["origin"]) == "parent" && e["detail"] is null)];

    private sealed record Observed(int? ExitCode, JsonObject[] Events, string Console, string Log);

    /// <summary>Creates <paramref name="signalPath"/> once two heartbeats have reached the console.</summary>
    private sealed class HeartbeatSignal(string signalPath) : StringWriter
    {
        private int heartbeats;

        public override void WriteLine(string? value)
        {
            base.WriteLine(value);
            if (IsHeartbeat(value ?? string.Empty) && ++heartbeats == 2) File.WriteAllText(signalPath, string.Empty);
        }
    }

    private static bool IsHeartbeat(string line) =>
        line.Contains(" running ", StringComparison.Ordinal) && !line.Contains("process launched", StringComparison.Ordinal);

    private static async Task<Observed> RunAsync(TempDirectory scratch, string script, bool synchronous = false, StringWriter? observer = null)
    {
        using var console = observer ?? new StringWriter();
        var log = scratch.File("progress.jsonl");
        var child = RunnerChildProcess.Start(RunnerEnvironment.ResolvePowerShellPath(), ["-NoProfile", "-NonInteractive", "-Command", script],
            scratch.Path, scratch.File("result.json"), scratch.File("child.stderr"), timeoutSeconds: 30,
            runner: "fixture", workerId: Worker, evalId: 1, configuration: "with_skill", phase: "model-cli", progressLogPath: log,
            heartbeatSeconds: 0.25, stderrWriter: console);
        if (!synchronous) await RunnerChildProcess.WaitAnyAsync([child], TestContext.Current.CancellationToken);
        var exit = child.Complete();
        child.Dispose();
        return new Observed(exit, Events(log), console.ToString(), File.ReadAllText(log));
    }

    [Fact]
    public async Task Complete_ShouldKeepAQuietProcessVisiblyAlive()
    {
        using var scratch = new TempDirectory();

        // The process stays quiet until two heartbeats were reported, so a busy runner only delays the test. Without them it
        // runs into its deadline and fails.
        var quiet = await RunAsync(scratch, "while (-not (Test-Path heard)) { Start-Sleep -Milliseconds 50 }", observer: new HeartbeatSignal(scratch.File("heard")));

        Assert.Equal(0, quiet.ExitCode);
        var heartbeats = Heartbeats(quiet.Events);
        Assert.True(heartbeats.Length >= 2, $"a quiet process still emits heartbeats (got {heartbeats.Length})");
        Assert.True(heartbeats[^1]["elapsedSeconds"]!.GetValue<double>() - heartbeats[0]["elapsedSeconds"]!.GetValue<double>() >= 0.2, "elapsed runtime advances");
        Assert.All(quiet.Events, e => Assert.Equal(0, Long(e["stderrEvents"])));
        Assert.Single(quiet.Events, e => Text(e["state"]) == "completed");
        Assert.All(quiet.Events, e => Assert.True(Text(e["worker"]) == Worker && e["ts"] is not null, "every event carries its worker and a timestamp"));
        Assert.Contains("process launched", quiet.Console, StringComparison.Ordinal);
        Assert.Contains("process exited", quiet.Console, StringComparison.Ordinal);
        Assert.DoesNotContain("(relay)", quiet.Console, StringComparison.Ordinal);
        Assert.True(quiet.Console.Split('\n').Count(IsHeartbeat) >= 2,
            "a quiet worker's heartbeats reach the console");
    }

    [Fact]
    public async Task Complete_ShouldCountRealActivityAndRelayWithoutCorruptingTheResult()
    {
        const string script = """
            for ($i = 0; $i -lt 6; $i++) {
                [Console]::Error.WriteLine("real activity $i")
                Start-Sleep -Milliseconds 100
            }
            [Console]::Error.WriteLine('@@AGENTIC-PROGRESS@@ {"state":"running","phase":"model-cli","detail":"turn-1"}')
            Start-Sleep -Milliseconds 400
            [Console]::Out.Write('{"status":"completed"}')
            """;
        using var scratch = new TempDirectory();

        var active = await RunAsync(scratch, script);

        Assert.Equal(0, active.ExitCode);
        Assert.Equal("""{"status":"completed"}""", File.ReadAllText(scratch.File("result.json")));
        Assert.Contains(active.Events, e => Long(e["stderrEvents"]) >= 1);
        Assert.Contains(active.Events, e => e["lastActivity"] is not null);
        var relayed = active.Events.Where(e => Text(e["origin"]) == "relay").ToArray();
        Assert.Single(relayed);
        Assert.Equal(Worker, Text(relayed[0]["worker"]));
        Assert.Equal("turn-1", Text(relayed[0]["detail"]));
        Assert.Contains("(relay)", active.Console, StringComparison.Ordinal);
        Assert.Contains("process exited", active.Console, StringComparison.Ordinal);
        Assert.DoesNotContain("real activity", active.Console, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Complete_ShouldEndAHangInOneTimedOutDiagnostic()
    {
        using var scratch = new TempDirectory();
        var clock = System.Diagnostics.Stopwatch.StartNew();

        using var console = new StringWriter();
        var log = scratch.File("progress.jsonl");
        using var child = RunnerChildProcess.Start(FakeProcess.Executable, ["--sleep", "60000"],
            scratch.Path, scratch.File("result.json"), scratch.File("child.stderr"), timeoutSeconds: 1,
            runner: "fixture", workerId: Worker, phase: "model-cli", progressLogPath: log,
            heartbeatSeconds: 0.25, stderrWriter: console);

        // Make one heartbeat due now and another on the first watchdog poll, even on a busy runner.
        child.LastHeartbeatUtc = DateTime.UtcNow.AddSeconds(-child.HeartbeatSeconds);
        child.HeartbeatTick();
        child.LastHeartbeatUtc = DateTime.UtcNow.AddSeconds(-child.HeartbeatSeconds);
        await RunnerChildProcess.WaitAnyAsync([child], TestContext.Current.CancellationToken);
        var exit = child.Complete();
        var events = Events(log);

        Assert.True(clock.Elapsed.TotalSeconds < 15, $"a hang reaches a terminal state promptly ({clock.Elapsed.TotalSeconds:N2} s)");
        Assert.Null(exit);
        Assert.True(child.TimedOut && child.TerminationObserved);
        Assert.True(Heartbeats(events).Length >= 2, "heartbeats continue while a process hangs");
        var timedOut = Assert.Single(events, e => Text(e["state"]) == "timed-out");
        Assert.True(timedOut["terminationObserved"]!.GetValue<bool>());
        Assert.True(timedOut["elapsedSeconds"]!.GetValue<double>() > 0);
        Assert.Contains(events, e => Text(e["state"]) == "terminating");
        Assert.Contains("timed-out", console.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Complete_ShouldLeaveAFastSuccessfulResultUndisturbed()
    {
        using var scratch = new TempDirectory();

        var fast = await RunAsync(scratch, """[Console]::Out.Write('{"status":"completed"}')""");

        Assert.Equal(0, fast.ExitCode);
        Assert.Equal("""{"status":"completed"}""", File.ReadAllText(scratch.File("result.json")));
        Assert.Contains(fast.Events, e => Text(e["state"]) == "running" && e["pid"] is not null);
        Assert.Single(fast.Events, e => Text(e["state"]) == "completed");
    }

    [Fact]
    public async Task Complete_ShouldDiagnoseAFailureWithoutEchoingRawStderrOrSecrets()
    {
        const string secret = "sk-CODEBELT-OBSERVABILITY-CANARY-0123456789";
        var script = $$"""
            [Console]::Error.WriteLine('harness aborted unexpectedly: {{secret}}')
            Start-Sleep -Milliseconds 300
            exit 17
            """;
        using var scratch = new TempDirectory();

        var fail = await RunAsync(scratch, script);

        Assert.Equal(17, fail.ExitCode);
        var failed = Assert.Single(fail.Events, e => Text(e["state"]) == "failed");
        Assert.Equal(17, Long(failed["exitCode"]));
        Assert.True(Long(failed["stderrEvents"]) >= 1);
        Assert.Equal("process exited with non-zero status", Text(failed["detail"]));
        Assert.True(failed["outputDrainCompleted"]!.GetValue<bool>());
        foreach (var surface in new[] { fail.Log, fail.Console })
        {
            Assert.DoesNotContain("harness aborted unexpectedly", surface, StringComparison.Ordinal);
            Assert.DoesNotContain(secret, surface, StringComparison.Ordinal);
        }

        Assert.Contains(secret, File.ReadAllText(scratch.File("child.stderr")), StringComparison.Ordinal);
        Assert.Contains("exitCode=17", fail.Console, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Complete_ShouldEmitHeartbeatsWhileWaitingSynchronously()
    {
        using var scratch = new TempDirectory();

        var preflight = await RunAsync(scratch, "Start-Sleep -Milliseconds 1200", synchronous: true);

        Assert.Equal(0, preflight.ExitCode);
        Assert.True(Heartbeats(preflight.Events).Length >= 2, "a synchronous wait still emits heartbeats");
        Assert.Single(preflight.Events, e => Text(e["state"]) == "completed");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InvokeProcessAsync_ShouldEmitNoHeartbeatWhenTheDeadlineComesBeforeTheInterval(bool enabled)
    {
        using var scratch = new TempDirectory();
        var log = scratch.File("model-progress.jsonl");
        var context = new RunnerModelProgressContext(Enabled: enabled, Runner: "opencode", Worker: Worker, LogPath: log, HeartbeatSeconds: 60);

        var result = await RunnerEnvironment.InvokeProcessAsync(RunnerEnvironment.ResolvePowerShellPath(), ["-NoProfile", "-NonInteractive", "-Command", "Start-Sleep -Seconds 30"],
            scratch.Path, timeoutMilliseconds: 500, progressContext: context, cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(result.TimedOut);
        if (enabled)
        {
            // Only the launch reports "running"; the deadline ends the wait before a heartbeat is due.
            Assert.Single(Events(log), e => Text(e["state"]) == "running");
            Assert.Contains(Events(log), e => Text(e["state"]) == "terminating");
        }
        else
        {
            Assert.False(File.Exists(log));
        }
    }

    [Fact]
    public async Task InvokeProcessAsync_ShouldAdvanceModelActivityCountersWithoutEchoingModelContent()
    {
        const string script = """
            for ($i = 0; $i -lt 8; $i++) {
                [Console]::Error.WriteLine('{"type":"assistant.delta","content":"I will analyze"}')
                Start-Sleep -Milliseconds 120
            }
            [Console]::Out.Write('{"status":"completed","session_id":"abc123"}')
            """;
        using var scratch = new TempDirectory();
        var log = scratch.File("model-progress.jsonl");
        var context = new RunnerModelProgressContext(Enabled: true, Runner: "opencode", Worker: Worker, LogPath: log, HeartbeatSeconds: 0.2);

        var result = await RunnerEnvironment.InvokeProcessAsync(RunnerEnvironment.ResolvePowerShellPath(), ["-NoProfile", "-NonInteractive", "-Command", script],
            scratch.Path, timeoutSeconds: 30, progressContext: context, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("""{"status":"completed","session_id":"abc123"}""", result.Stdout);
        Assert.DoesNotContain(RunnerProgress.Sentinel, result.Stdout, StringComparison.Ordinal);
        var running = Events(log).Where(e => Text(e["state"]) == "running").ToArray();
        Assert.True(running.Length >= 2, $"the model process reports liveness while it runs (got {running.Length})");
        Assert.True(Long(running[^1]["stderrEvents"]) > Long(running[0]["stderrEvents"]), "stderr events advance before the process completes");
        Assert.True(Long(running[^1]["stderrBytes"]) > Long(running[0]["stderrBytes"]), "stderr bytes advance before the process completes");
        Assert.Contains(running, e => e["lastActivity"] is not null);
        Assert.All(running, e => Assert.Equal(Worker, Text(e["worker"])));
        Assert.DoesNotContain("assistant.delta", File.ReadAllText(log), StringComparison.Ordinal);
        Assert.DoesNotContain("I will analyze", File.ReadAllText(log), StringComparison.Ordinal);
    }
}

/// <summary>The opt-in flag that a runner-owned fan-out sets for the model processes of its children.</summary>
[Collection(ProcessEnvironmentCollection.Name)]
[Trait("Category", "Integration")]
public sealed class RunnerModelProgressFlagTest(ITestOutputHelper output) : Test(output)
{
    [Fact]
    public void GetModelProgressContext_ShouldRelayOnlyWhenOrchestrationEnablesIt()
    {
        var previous = Environment.GetEnvironmentVariable("AGENTIC_RUNNER_PROGRESS");
        try
        {
            Environment.SetEnvironmentVariable("AGENTIC_RUNNER_PROGRESS", null);
            Assert.Null(RunnerProgress.GetModelProgressContext("opencode"));

            Environment.SetEnvironmentVariable("AGENTIC_RUNNER_PROGRESS", "1");
            var context = RunnerProgress.GetModelProgressContext("opencode");

            Assert.NotNull(context);
            Assert.Equal(RunnerProgressChannel.Relayable, context.Channel);
            Assert.Equal("opencode", context.Runner);
        }
        finally
        {
            Environment.SetEnvironmentVariable("AGENTIC_RUNNER_PROGRESS", previous);
        }
    }
}
