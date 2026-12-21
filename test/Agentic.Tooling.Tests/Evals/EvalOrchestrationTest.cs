using System.Text.Json.Nodes;
using Agentic.Evals;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests.Evals;

/// <summary>
/// The parent-side orchestration contracts: independent one-arm workers, concurrency evidence, the native delegation
/// gate and exactly-once ledger registration that keeps the raw status authoritative.
/// </summary>
[Trait("Category", "Integration")]
public sealed class EvalOrchestrationTest(ITestOutputHelper output) : Test(output)
{
    [Fact]
    public async Task CreatePlan_ShouldFanEveryArmOutToAnIndependentOneArmWorker()
    {
        var ct = TestContext.Current.CancellationToken;
        using var package = await RunnerOwnedPackage.CreateAsync(ct, new RunnerOwnedPackageOptions(EvalCount: 8, Concurrency: 16, WithConfirmationEval: false));
        var profile = EvalPaths.ReadJsonNode(Path.Combine(package.Iteration, "execution-profile.json")).AsObject();
        var descriptor = await NativeEvalRunners.Find(RunnerOwnedPackage.Runner)!.DescribeAsync(ct);

        var plan = EvalOrchestration.CreatePlan(package.Iteration, package.Manifest, profile, descriptor);

        EvalOrchestration.AssertPlanContract(plan);
        EvalOrchestration.AssertPlanContract(JsonNode.Parse(plan.ToJsonString())!.AsObject());
        var arms = plan["arms"]!.AsArray().Select(a => a!.AsObject()).ToList();
        Assert.Equal(16, arms.Count);
        Assert.Equal(16, EvalPaths.ReadInt(plan["requested_concurrency"]));
        Assert.True(plan["parallel_dispatch_required"]!.GetValue<bool>());
        Assert.Equal(2, EvalPaths.ReadInt(plan["minimum_parallel_workers"]));
        Assert.True(plan["native_worker_required"]!.GetValue<bool>());
        Assert.False(plan["parent_executes_arms"]!.GetValue<bool>());
        Assert.False(plan["nested_model_execution"]!.GetValue<bool>());
        Assert.Equal("runner", Text(plan["dispatch_owner"]));
        Assert.Equal(16, arms.Select(a => Text(a["worker_id"])).Distinct(StringComparer.Ordinal).Count());
        Assert.All(arms, arm =>
        {
            Assert.Empty(arm["depends_on"]!.AsArray());
            var worker = arm["worker"]!.AsObject();
            Assert.True(worker["one_arm_only"]!.GetValue<bool>());
            Assert.False(worker["paired_arm_visible"]!.GetValue<bool>());
            Assert.False(worker["grading_material_visible"]!.GetValue<bool>());
            Assert.False(worker["parent_executes_arm"]!.GetValue<bool>());
            Assert.False(worker["nested_model_execution"]!.GetValue<bool>());
            Assert.Equal(1, EvalPaths.ReadInt(worker["model_execution_count"]));
            Assert.Equal("required", Text(worker["runner_execute_invocation"]));
            Assert.False(worker.ContainsKey("expected_output") || worker.ContainsKey("grading") || worker.ContainsKey("paired_arm"));
        });
    }

    [Fact]
    public void AssertConcurrency_ShouldRejectSerialDispatchUnlessTheHarnessReportedCapacity()
    {
        var plan = new JsonObject { ["requested_concurrency"] = 16, ["minimum_parallel_workers"] = 2, ["arms"] = new JsonArray(new JsonObject(), new JsonObject()) };

        var serial = Assert.Throws<InvalidOperationException>(() => EvalOrchestration.AssertConcurrency(plan, new JsonObject { ["max_observed_active"] = 1, ["capacity_limit_reported"] = false }));
        var limited = EvalOrchestration.AssertConcurrency(plan, new JsonObject { ["max_observed_active"] = 1, ["capacity_limit_reported"] = true });
        var verified = EvalOrchestration.AssertConcurrency(plan, new JsonObject { ["max_observed_active"] = 4, ["capacity_limit_reported"] = false });

        Assert.Contains("serial", serial.Message, StringComparison.Ordinal);
        Assert.Equal("capacity_limited", Text(limited["status"]));
        Assert.Equal("verified", Text(verified["status"]));
        Assert.Equal(16, EvalPaths.ReadInt(verified["requested_concurrency"]));
    }

    [Theory]
    [InlineData("unsupported", "supported", true, "cannot satisfy the mandatory native Eval Worker contract")]
    [InlineData("native_worker", "unsupported", true, "native worker delegation is unavailable during preflight")]
    [InlineData("conditional", "conditional", false, "without requiring terminal evidence")]
    [InlineData("conditional", "conditional", true, null)]
    public void AssertNativeWorkerDelegation_ShouldAdmitOnlyAProvenNativeWorker(string mode, string preflightStatus, bool terminalEvidenceRequired, string? expected)
    {
        var descriptor = new JsonObject
        {
            ["name"] = "delegation-fixture",
            ["delegation"] = new JsonObject { ["dispatch_owner"] = "runner", ["mode"] = mode, ["nested_model_execution"] = false },
        };
        var capabilities = new JsonObject();
        foreach (var name in RunnerContracts.RequiredDelegationCapabilities) capabilities[name] = "conditional";
        var preflight = new JsonObject
        {
            ["status"] = "compatible",
            ["delegation"] = new JsonObject { ["status"] = preflightStatus, ["terminal_evidence_required"] = terminalEvidenceRequired, ["unproven_controls"] = new JsonArray("fresh_context") },
            ["resolved_capabilities"] = capabilities,
        };

        var failure = Record.Exception(() => RunnerContracts.AssertNativeWorkerDelegation(descriptor, preflight));

        if (expected is null)
        {
            Assert.Null(failure);
        }
        else
        {
            Assert.Contains(expected, Assert.IsType<InvalidOperationException>(failure).Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task RegisterRunner_ShouldBeExactlyOnceAndRecordReusedSessionsWithoutChangingTheRawStatus()
    {
        var ct = TestContext.Current.CancellationToken;
        using var package = await RunnerOwnedPackage.CreateFrozenAsync(ct, new RunnerOwnedPackageOptions(EvalCount: 1));
        var descriptor = await NativeEvalRunners.Find(RunnerOwnedPackage.Runner)!.DescribeAsync(ct);
        var mechanism = Text(descriptor["delegation"]!["mechanism"]);
        var profile = EvalPaths.ReadJsonNode(Path.Combine(package.Iteration, "execution-profile.json")).AsObject();
        var plan = EvalOrchestration.CreatePlan(package.Iteration, package.Manifest, profile, descriptor);
        var record = package.Records[0];
        var raw = EvalPaths.ReadJsonNode(record.ExecutionResultPath).AsObject();

        var state = EvalOrchestration.CreateRunnerState(plan, []);
        Assert.Throws<InvalidOperationException>(() => EvalOrchestration.RegisterRunnerAccepted(state, "arm-1-without_skill"));
        EvalOrchestration.RegisterRunnerAccepted(state, "arm-1-with_skill");
        var duplicateAcceptance = Assert.Throws<InvalidOperationException>(() => EvalOrchestration.RegisterRunnerAccepted(state, "arm-1-with_skill"));
        Assert.Contains("exactly-once", duplicateAcceptance.Message, StringComparison.Ordinal);
        Assert.Equal(1, EvalPaths.ReadInt(state["active"]!["arm-1-with_skill"]!["attempt_count"]));
        EvalOrchestration.RegisterRunnerTerminal(state, record, raw, "fixture-model", mechanism, RunnerOwnedPackage.Runner);
        Assert.Equal("passed", Text(state["completed"]!["arm-1-with_skill"]!["evidence_validation"]!["status"]));
        var duplicateTerminal = Assert.Throws<InvalidOperationException>(() => EvalOrchestration.RegisterRunnerTerminal(state, record, raw, "fixture-model", mechanism, RunnerOwnedPackage.Runner));
        Assert.Contains("exactly-once", duplicateTerminal.Message, StringComparison.Ordinal);
        Assert.Single(state["completed"]!.AsObject());

        // A second arm whose terminal evidence names a session that already completed is not a fresh worker.
        var reused = EvalOrchestration.CreateRunnerState(plan, []);
        reused["completed"]!["earlier-worker"] = new JsonObject { ["worker_session_id"] = Text(raw["session"]!["id"]) };
        EvalOrchestration.RegisterRunnerAccepted(reused, "arm-1-with_skill");
        EvalOrchestration.RegisterRunnerTerminal(reused, record, raw, "fixture-model", mechanism, RunnerOwnedPackage.Runner);
        var terminal = reused["completed"]!["arm-1-with_skill"]!;
        Assert.Equal(Text(raw["status"]), Text(terminal["status"]));
        Assert.Equal("failed", Text(terminal["evidence_validation"]!["status"]));
        Assert.Contains("fresh_worker", terminal["native_worker_evidence_failures"]!.ToJsonString(), StringComparison.Ordinal);

        // Evidence that names another runner than the one selected is not evidence of this run.
        var otherRunner = EvalOrchestration.CreateRunnerState(plan, []);
        EvalOrchestration.RegisterRunnerAccepted(otherRunner, "arm-1-with_skill");
        EvalOrchestration.RegisterRunnerTerminal(otherRunner, record, raw, "fixture-model", mechanism, "another-runner");
        var foreign = otherRunner["completed"]!["arm-1-with_skill"]!;
        Assert.Equal("failed", Text(foreign["evidence_validation"]!["status"]));
        Assert.Contains("runner_identity", foreign["native_worker_evidence_failures"]!.ToJsonString(), StringComparison.Ordinal);
    }

    /// <summary>
    /// Terminal evidence fails closed, each way with its own code: another arm's identity, no delegation evidence at all,
    /// another delegation mechanism than the runner's, an incompatible status the runner did not explain, the exact codes a
    /// runner reported for an incompatible result, and reported failures under a status that claims success.
    /// </summary>
    [Theory]
    [InlineData("arm_identity")]
    [InlineData("delegation_terminal_evidence")]
    [InlineData("native_mechanism")]
    [InlineData("runner_reported_incompatible")]
    [InlineData("runner_evidence_status_mismatch")]
    [InlineData("instruction_sources_unobserved")]
    public async Task ValidateNativeWorkerTerminalEvidence_ShouldFailClosedWithTheMatchingCode(string expected)
    {
        var ct = TestContext.Current.CancellationToken;
        using var package = await RunnerOwnedPackage.CreateFrozenAsync(ct, new RunnerOwnedPackageOptions(EvalCount: 1, WithConfirmationEval: false));
        var descriptor = await NativeEvalRunners.Find(RunnerOwnedPackage.Runner)!.DescribeAsync(ct);
        var mechanism = Text(descriptor["delegation"]!["mechanism"]);
        var record = package.Records[0];
        var run = RunnerContracts.ResolveRunContract(record.RunManifestPath);
        var raw = EvalPaths.ReadJsonNode(record.ExecutionResultPath).AsObject();
        var sessionId = Text(raw["session"]!["id"]);
        Assert.Empty(RunnerContracts.ValidateNativeWorkerTerminalEvidence(raw, run, "fixture-model", sessionId, RunnerOwnedPackage.Runner, mechanism).Failures);

        switch (expected)
        {
            case "arm_identity":
                raw["run"]!["configuration"] = run.Mode == "with_skill" ? "without_skill" : "with_skill";
                break;
            case "delegation_terminal_evidence":
                raw["evidence"]!.AsObject().Remove("delegation");
                break;
            case "native_mechanism":
                mechanism = "another-mechanism";
                break;
            case "runner_reported_incompatible":
                raw["status"] = "incompatible";
                break;
            case "instruction_sources_unobserved":
                // An incompatible result keeps the exact codes its runner reported.
                raw["status"] = "incompatible";
                raw["evidence"]!["native_worker_evidence_failures"] = new JsonArray("instruction_sources_unobserved", "terminal_turn_status");
                break;
            default:
                raw["evidence"]!["native_worker_evidence_failures"] = new JsonArray("observed_model");
                break;
        }

        var validation = RunnerContracts.ValidateNativeWorkerTerminalEvidence(raw, run, "fixture-model", sessionId, RunnerOwnedPackage.Runner, mechanism);

        Assert.False(validation.Valid);
        Assert.Contains(expected, validation.Failures);
    }

    /// <summary>
    /// A timed-out worker that never answered owes no terminal capture, so honest evidence passes; evidence that
    /// breaks an integrity guarantee fails. Either way the ledger keeps the raw status.
    /// </summary>
    [Theory]
    [InlineData(false, "passed")]
    [InlineData(true, "failed")]
    public async Task RegisterRunnerTerminal_ShouldKeepARawTimeoutAndJudgeOnlyItsEvidence(bool pairedArmVisible, string expected)
    {
        var ct = TestContext.Current.CancellationToken;
        using var package = await RunnerOwnedPackage.CreateFrozenAsync(ct, new RunnerOwnedPackageOptions(EvalCount: 1, WithConfirmationEval: false));
        var descriptor = await NativeEvalRunners.Find(RunnerOwnedPackage.Runner)!.DescribeAsync(ct);
        var profile = EvalPaths.ReadJsonNode(Path.Combine(package.Iteration, "execution-profile.json")).AsObject();
        var state = EvalOrchestration.CreateRunnerState(EvalOrchestration.CreatePlan(package.Iteration, package.Manifest, profile, descriptor), []);
        var record = package.Records[0];
        var raw = EvalPaths.ReadJsonNode(record.ExecutionResultPath).AsObject();
        raw["status"] = "timed_out";
        raw["evidence"]!["delegation"]!["terminal_result_capture"] = false;
        raw["evidence"]!["delegation"]!["paired_arm_visible"] = pairedArmVisible;

        EvalOrchestration.RegisterRunnerAccepted(state, "arm-1-with_skill");
        EvalOrchestration.RegisterRunnerTerminal(state, record, raw, "fixture-model", Text(descriptor["delegation"]!["mechanism"]), RunnerOwnedPackage.Runner);

        var terminal = state["completed"]!["arm-1-with_skill"]!;
        Assert.Equal("timed_out", Text(terminal["status"]));
        Assert.Equal(expected, Text(terminal["evidence_validation"]!["status"]));
        if (pairedArmVisible) Assert.Contains("paired_arm_and_grading_exclusion", terminal["native_worker_evidence_failures"]!.ToJsonString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AssertExecutionResult_ShouldRejectAnOrchestratorAuthoredSyntheticResult()
    {
        var ct = TestContext.Current.CancellationToken;
        using var package = await RunnerOwnedPackage.CreateFrozenAsync(ct, new RunnerOwnedPackageOptions(EvalCount: 1, WithConfirmationEval: false));
        var synthetic = EvalPaths.ReadJsonNode(package.Records[0].ExecutionResultPath).AsObject();
        synthetic["session"]!["resumed"] = true;
        synthetic["exit"]!["status"] = "completed";
        synthetic["evidence"]!["capture"] = new JsonObject { ["source"] = "agent_output" };

        var rejected = Assert.Throws<InvalidOperationException>(() => RunnerContracts.AssertExecutionResult(synthetic));

        Assert.Matches("fresh, non-resumed session|exit.status must be a JSON number", rejected.Message);
    }

    private static string Text(JsonNode? node) => PackageIntegrity.JsonText(node);
}
