using System.Text.Json.Nodes;
using Agentic.Evals;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests.Evals;

/// <summary>
/// Runner-owned Phase 1 over the native fixture runner: every preflight before any execute, one execution per arm, the
/// freeze only after every arm is terminal, and fail-closed refusals that start no execution.
/// </summary>
[Trait("Category", "Integration")]
public sealed class RunnerOwnedPhaseOneTest(ITestOutputHelper output) : Test(output)
{
    [Fact]
    public async Task RunOrderedAsync_ShouldBoundIndependentCallsAndReturnEachResultInManifestOrder()
    {
        var target = Math.Min(2, Environment.ProcessorCount);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var active = 0;
        var calls = new int[6];
        var results = await RunnerOwnedFanout.RunOrderedAsync(calls.Length, 2, async (index, token) =>
        {
            Interlocked.Increment(ref calls[index]);
            var concurrent = Interlocked.Increment(ref active);
            Assert.InRange(concurrent, 1, target);
            if (concurrent == target) ready.TrySetResult();
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(30), token);
            Interlocked.Decrement(ref active);
            return index;
        }, TestContext.Current.CancellationToken);

        Assert.Equal(Enumerable.Range(0, calls.Length), results);
        Assert.All(calls, count => Assert.Equal(1, count));
        Assert.Equal(0, active);
    }

    [Fact]
    public async Task RunAsync_ShouldPreflightEveryArmBeforeExecutingAndFreezeOnce()
    {
        var ct = TestContext.Current.CancellationToken;
        using var log = new TempDirectory();
        var events = log.File("events.jsonl");
        using var package = await RunnerOwnedPackage.CreateAsync(ct, new RunnerOwnedPackageOptions(Concurrency: 16, WithConfirmationEval: false, ConfigureHome: EventLog(events)));

        var (summary, exitCode) = await RunnerOwnedFanout.RunAsync(package.Iteration, ct);

        Assert.True(exitCode == 0, summary.ToJsonString());
        Assert.Equal("phase1", Text(summary["phase"]));
        Assert.Equal("completed", Text(summary["status"]));
        Assert.Equal(RunnerOwnedPackage.Runner, Text(summary["runner"]));
        foreach (var (name, expected) in new[] { ("expected_count", 6), ("terminal_count", 6), ("preflight_count", 6), ("execution_count", 6), ("completed_count", 6), ("failed_count", 0), ("timed_out_count", 0), ("cancelled_count", 0), ("incompatible_count", 0), ("evidence_validation_failed_count", 0) })
        {
            Assert.True(expected == EvalPaths.ReadInt(summary[name], -1), $"{name}: {summary.ToJsonString()}");
        }

        Assert.True(summary["execution_started"]!.GetValue<bool>());
        Assert.True(EvalPaths.ReadInt(summary["max_observed_active"]) > 1);
        Assert.Equal("verified", Text(summary["concurrency"]!["status"]));
        Assert.Equal(16, EvalPaths.ReadInt(summary["concurrency"]!["requested_concurrency"]));
        var arms = summary["arms"]!.AsArray().Select(a => a!.AsObject()).ToList();
        Assert.Equal(["arm-1-with_skill", "arm-1-without_skill", "arm-2-with_skill", "arm-2-without_skill", "arm-3-with_skill", "arm-3-without_skill"], arms.Select(a => Text(a["worker_id"])));
        Assert.All(arms, a => Assert.Equal("passed", Text(a["evidence_validation"]!["status"])));
        var state = EvalPaths.ReadJsonNode(Path.Combine(package.Iteration, "orchestration-state.json")).AsObject();
        Assert.Equal("passed", Text(state["preflight"]!["status"]));
        Assert.Equal(6, EvalPaths.ReadInt(state["preflight"]!["count"]));
        foreach (var record in package.Records)
        {
            var raw = EvalPaths.ReadJsonNode(record.ExecutionResultPath);
            Assert.Equal(Text(raw["session"]!["id"]), Text(state["completed"]![EvalOrchestration.WorkerId(record)]!["worker_session_id"]));
        }

        var kinds = ReadEvents(events);
        Assert.Equal(6, kinds.Count(k => k == "preflight"));
        var terminals = File.ReadLines(Path.Combine(package.Iteration, "progress", "phase1-progress.jsonl"))
            .Select(line => JsonNode.Parse(line)!)
            .Where(item => Text(item["phase"]) == "preflight" && Text(item["state"]) == "completed")
            .Select(item => Text(item["worker"])).ToArray();
        Assert.Equal(6, terminals.Length);
        Assert.Equal(6, terminals.Distinct().Count());
        Assert.Equal(6, kinds.Count(k => k == "execute"));
        Assert.True(kinds.LastIndexOf("preflight") < kinds.IndexOf("execute"), string.Join(",", kinds));
        Assert.True(ExecutionFreeze.Verify(package.Iteration, requireOrchestrationState: true).PhaseOneSuccess);
        var snapshot = EvalPaths.ReadJsonNode(Text(summary["progress_snapshot"]));
        Assert.Equal("succeeded", Text(snapshot["state"]));

        var (second, secondExit) = await RunnerOwnedFanout.RunAsync(package.Iteration, ct);

        Assert.Equal(2, secondExit);
        Assert.Contains("already frozen", Text(second["error"]), StringComparison.Ordinal);
        Assert.Equal(6, ReadEvents(events).Count(k => k == "execute"));
        Assert.Equal("failed", Text(EvalPaths.ReadJsonNode(Text(second["progress_snapshot"]))["state"]));
        Assert.NotEqual(Text(snapshot["operationId"]), Text(EvalPaths.ReadJsonNode(Text(second["progress_snapshot"]))["operationId"]));
        Assert.Equal("succeeded", Text(EvalPaths.ReadJsonNode(Text(summary["progress_snapshot"]))["state"]));
    }

    [Fact]
    public async Task RunAsync_ShouldRefuseAnExistingOrchestrationStateWithoutAFreeze()
    {
        var ct = TestContext.Current.CancellationToken;
        using var log = new TempDirectory();
        var events = log.File("events.jsonl");
        using var package = await RunnerOwnedPackage.CreateAsync(ct, new RunnerOwnedPackageOptions(EvalCount: 2, WithConfirmationEval: false, ConfigureHome: EventLog(events)));
        File.WriteAllText(Path.Combine(package.Iteration, "orchestration-state.json"), """{"max_observed_active":6,"capacity_limit_reported":false}""");

        var (summary, exitCode) = await RunnerOwnedFanout.RunAsync(package.Iteration, ct);

        Assert.Equal(2, exitCode);
        Assert.Equal("failed", Text(summary["status"]));
        Assert.Contains("refuses to replace an existing orchestration state", Text(summary["error"]), StringComparison.Ordinal);
        Assert.False(File.Exists(events));
        Assert.All(package.Records, r => Assert.False(File.Exists(r.ExecutionResultPath)));
    }

    [Fact]
    public async Task RunAsync_ShouldStartNoExecutionWhenAnyPreflightIsIncompatible()
    {
        var ct = TestContext.Current.CancellationToken;
        using var log = new TempDirectory();
        var events = log.File("events.jsonl");
        var logEvents = EventLog(events);
        using var package = await RunnerOwnedPackage.CreateAsync(ct, new RunnerOwnedPackageOptions(ConfigureHome: (evalId, configuration, home) =>
        {
            logEvents(evalId, configuration, home);
            if (evalId == 2 && configuration == "with_skill") File.WriteAllText(Path.Combine(home, "preflight-incompatible"), string.Empty);
        }));

        var (summary, exitCode) = await RunnerOwnedFanout.RunAsync(package.Iteration, ct);

        Assert.Equal(2, exitCode);
        Assert.Equal("preflight", Text(summary["phase"]));
        Assert.Equal("preflight_incompatible", Text(summary["status"]));
        Assert.Equal(6, EvalPaths.ReadInt(summary["preflight_count"]));
        Assert.Equal(1, EvalPaths.ReadInt(summary["incompatible_count"]));
        Assert.False(summary["execution_started"]!.GetValue<bool>());
        var rejected = summary["preflights"]!.AsArray().Select(p => p!.AsObject()).Where(p => Text(p["worker_id"]) == "arm-2-with_skill").ToList();
        Assert.Single(rejected);
        var reasons = rejected[0]["reasons"]!.ToJsonString();
        Assert.Contains($"fixture preflight rejected {RunnerOwnedPackage.ConfirmationEval}/with_skill", reasons, StringComparison.Ordinal);
        Assert.Contains("scripted interaction capability unsupported", reasons, StringComparison.Ordinal);
        Assert.Equal(6, ReadEvents(events).Count(k => k == "preflight"));
        Assert.DoesNotContain("execute", ReadEvents(events));
        Assert.False(File.Exists(Path.Combine(package.Iteration, ExecutionFreeze.DefaultRelativePath)));
        Assert.Equal("failed", Text(EvalPaths.ReadJsonNode(Text(summary["progress_snapshot"]))["state"]));
    }

    [Fact]
    public async Task RunAsync_ShouldBlockOnAMissingPrerequisiteAndNameTheEval()
    {
        var ct = TestContext.Current.CancellationToken;
        using var package = await RunnerOwnedPackage.CreateAsync(ct, new RunnerOwnedPackageOptions(EvalCount: 2, WithConfirmationEval: false, ConfigureRun: (evalId, _, run) =>
        {
            if (evalId == 2) run["prerequisites"] = new JsonObject { ["executables"] = new JsonArray("agentic-nonexistent-prerequisite") };
        }));

        var (summary, exitCode) = await RunnerOwnedFanout.RunAsync(package.Iteration, ct);

        Assert.Equal(2, exitCode);
        Assert.Equal("preflight_incompatible", Text(summary["status"]));
        Assert.Equal(2, EvalPaths.ReadInt(summary["infrastructure_blocked_eval_ids"]![0]));
        Assert.Equal(4, EvalPaths.ReadInt(summary["preflight_count"]));
        Assert.False(summary["execution_started"]!.GetValue<bool>());
    }

    [Fact]
    public async Task RunAsync_ShouldReportAPrimaryExecutionFailureAndCancelTheRest()
    {
        var ct = TestContext.Current.CancellationToken;
        using var package = await RunnerOwnedPackage.CreateAsync(ct, new RunnerOwnedPackageOptions(EvalCount: 2, Concurrency: 4, WithConfirmationEval: false, ConfigureHome: (evalId, configuration, home) =>
        {
            if (evalId == 1 && configuration == "with_skill") File.WriteAllText(Path.Combine(home, "execute-crash"), string.Empty);
            else File.WriteAllText(Path.Combine(home, "execute-delay-ms"), "5000");
        }));

        var (summary, exitCode) = await RunnerOwnedFanout.RunAsync(package.Iteration, ct);

        Assert.Equal(2, exitCode);
        Assert.Equal(RunnerOwnedPackage.Runner, Text(summary["runner"]));
        Assert.Equal("fixture-model", Text(summary["model"]));
        Assert.Equal(4, EvalPaths.ReadInt(summary["requested_concurrency"]));
        Assert.Equal(4, EvalPaths.ReadInt(summary["expected_count"]));
        Assert.Contains("fixture primary execution failure", Text(summary["error"]), StringComparison.Ordinal);
        Assert.Contains(summary["interrupted_arms"]!.AsArray(), a => Text(a!["status"]) == "cancelled");
        Assert.Equal(0, EvalPaths.ReadInt(summary["timed_out_count"]));
        Assert.False(File.Exists(Path.Combine(package.Iteration, ExecutionFreeze.DefaultRelativePath)));
    }

    public static TheoryData<string, string[], int[], int[]> NonSuccessScenarios => new()
    {
        // name, terminal status per eval, evals whose evidence fails validation, expected counts:
        // completed, failed, timed_out, evidence_validation_failed
        { "mixed-terminal", ["completed", "timed_out", "failed", "completed"], [], [2, 1, 1, 0] },
        { "completed-with-evidence-failure", ["completed", "completed", "completed", "completed"], [3], [4, 0, 0, 1] },
    };

    [Theory]
    [MemberData(nameof(NonSuccessScenarios))]
    public async Task RunAsync_ShouldFreezeANonSuccessAggregateThatBlocksEveryLaterPhase(string scenario, string[] statuses, int[] evidenceFailures, int[] counts)
    {
        var ct = TestContext.Current.CancellationToken;
        using var log = new TempDirectory();
        var events = log.File("events.jsonl");
        var logEvents = EventLog(events);
        using var package = await RunnerOwnedPackage.CreateAsync(ct, new RunnerOwnedPackageOptions(
            EvalCount: 4, Configurations: ["with_skill"], Concurrency: 4, WithConfirmationEval: false,
            ConfigureHome: (evalId, configuration, home) =>
            {
                logEvents(evalId, configuration, home);
                File.WriteAllText(Path.Combine(home, "terminal-status"), statuses[evalId - 1]);
                if (evidenceFailures.Contains(evalId)) File.WriteAllText(Path.Combine(home, "evidence-validation-failed"), string.Empty);
            }));

        var (summary, exitCode) = await RunnerOwnedFanout.RunAsync(package.Iteration, ct);

        Assert.True(exitCode == 2, scenario);
        Assert.Equal("phase1", Text(summary["phase"]));
        Assert.Equal("failed", Text(summary["status"]));
        var freeze = ExecutionFreeze.Verify(package.Iteration, requireOrchestrationState: true);
        Assert.False(freeze.PhaseOneSuccess);
        foreach (var aggregate in new[] { summary, freeze.Aggregate! })
        {
            Assert.Equal(4, EvalPaths.ReadInt(aggregate["terminal_count"]));
            Assert.Equal(counts[0], EvalPaths.ReadInt(aggregate["completed_count"]));
            Assert.Equal(counts[1], EvalPaths.ReadInt(aggregate["failed_count"]));
            Assert.Equal(counts[2], EvalPaths.ReadInt(aggregate["timed_out_count"]));
            Assert.Equal(counts[3], EvalPaths.ReadInt(aggregate["evidence_validation_failed_count"]));
        }

        Assert.Equal(statuses, freeze.Freeze["executions"]!.AsArray().Select(e => Text(e!["terminal_status"])));
        var state = EvalPaths.ReadJsonNode(Path.Combine(package.Iteration, "orchestration-state.json"))["completed"]!.AsObject();
        for (var evalId = 1; evalId <= 4; evalId++)
        {
            var terminal = state[$"arm-{evalId}-with_skill"]!;
            Assert.Equal(statuses[evalId - 1], Text(terminal["status"]));
            Assert.Equal(evidenceFailures.Contains(evalId) ? "failed" : "passed", Text(terminal["evidence_validation"]!["status"]));
            if (evidenceFailures.Contains(evalId)) Assert.Contains("prompt_fidelity", terminal["evidence_validation"]!["reasons"]!.ToJsonString(), StringComparison.Ordinal);
        }

        var kinds = ReadEvents(events);
        Assert.Equal(4, kinds.Count(k => k == "preflight"));
        Assert.Equal(4, kinds.Count(k => k == "execute"));

        var bridge = await Assert.ThrowsAsync<InvalidOperationException>(() => EvalResultBridge.BridgeManifestAsync(package.Iteration, new ManifestBridgeOptions(RequireComplete: true), ct));
        Assert.Contains("completion gate failed", bridge.Message, StringComparison.Ordinal);
        var finalize = await Assert.ThrowsAsync<InvalidOperationException>(() => EvalFinalizer.FinalizeAsync(package.Iteration, reportGenerator: (_, _, _) => Task.CompletedTask, cancellationToken: ct));
        Assert.Contains("Manifest bridge failed", finalize.Message, StringComparison.Ordinal);
        Assert.All(package.Records, r => Assert.Equal("unrun", Text(EvalPaths.ReadJsonNode(r.ResultPath)["execution_status"])));
        Assert.False(File.Exists(Path.Combine(package.Iteration, "report.html")));
    }

    private static Action<int, string, string> EventLog(string path) =>
        (_, _, home) => File.WriteAllText(Path.Combine(home, "event-log"), path);

    private static List<string> ReadEvents(string path) =>
        File.Exists(path) ? File.ReadAllLines(path).Where(l => l.Length > 0).Select(l => Text(JsonNode.Parse(l)!["kind"])).ToList() : [];

    private static string Text(JsonNode? node) => PackageIntegrity.JsonText(node);
}
