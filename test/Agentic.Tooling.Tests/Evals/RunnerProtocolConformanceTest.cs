using System.Text.Json.Nodes;
using Agentic.Evals;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests.Evals;

/// <summary>
/// The common Eval Runner protocol, exercised in process: the deterministic fake runner's descriptor, preflight and
/// normalized terminal scenarios, the isolation grading of every execution result, native terminal recording, and the
/// manifest validation that guards bridging. Ported from the Protocol suite of <c>test-runner-conformance.ps1</c>; no
/// case starts a harness or reaches a model.
/// </summary>
[Trait("Category", "Integration")]
public sealed class RunnerProtocolConformanceTest(ITestOutputHelper output) : Test(output)
{
    private static readonly ManifestBridgeOptions StrictBridge = new(RequireComplete: true, RequireParallelDispatch: true);

    private static readonly JsonObject MandatoryControls = new()
    {
        ["fresh_context"] = "supported",
        ["isolated_home_config"] = "supported",
        ["isolated_working_directory"] = "supported",
        ["ambient_candidate_skill_exclusion"] = "supported",
        ["candidate_skill_exposure"] = "supported",
        ["prompt_fidelity"] = "supported",
        ["model_configuration_lock"] = "supported",
        ["response_capture"] = "supported",
    };

    private static string Text(JsonNode? node) => PackageIntegrity.JsonText(node);

    private static bool Bool(JsonNode? node) => node is JsonValue value && value.TryGetValue<bool>(out var b) && b;

    private static JsonObject Controls(string? filesystemConfinement, string? without = null)
    {
        var controls = MandatoryControls.DeepClone().AsObject();
        if (filesystemConfinement is not null) controls["filesystem_confinement"] = filesystemConfinement;
        if (without is not null) controls.Remove(without);
        return controls;
    }

    [Fact]
    public void Describe_ShouldDeclareTheProtocolWithoutANativeDelegationSurface()
    {
        var descriptor = FakeRunner.Describe();

        RunnerContracts.AssertRunnerDescriptor(descriptor);
        Assert.Equal("fake", Text(descriptor["name"]));
        Assert.Equal(EvalSchemas.Protocol, Text(descriptor["protocol_version"]));
        Assert.Equal("unsupported", Text(descriptor["capabilities"]!["native_worker_delegation"]));
        var changed = descriptor.DeepClone().AsObject();
        changed["protocol_version"] = "changed";
        Assert.Throws<InvalidOperationException>(() => RunnerContracts.AssertRunnerDescriptor(changed));
        Assert.Equal(120, EvalSchemas.PreflightTimeoutSeconds);
    }

    [Fact]
    public void ResolveExecutionProfile_ShouldRejectTheRemovedProviderField()
    {
        using var scope = new Scope();
        var profile = EvalPaths.ReadJsonNode(scope.Profile).AsObject();
        profile["provider"] = "fixture-provider";
        EvalPaths.WriteJsonFile(scope.Profile, profile);

        var failure = Assert.Throws<InvalidOperationException>(() => RunnerContracts.ResolveExecutionProfile(scope.Profile));

        Assert.Contains("provider", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Preflight_ShouldExplainAnUnsupportedConfigurationProfile()
    {
        using var scope = new Scope();
        var run = scope.CreateRun("with_skill");
        var profile = EvalPaths.ReadJsonNode(scope.Profile).AsObject();
        profile["configuration_profile"] = "unsupported";
        EvalPaths.WriteJsonFile(scope.Profile, profile);

        var preflight = FakeRunner.Preflight(RunnerContracts.ResolveRunContract(run.Path), RunnerContracts.ResolveExecutionProfile(scope.Profile));

        Assert.Equal("incompatible", Text(preflight["status"]));
        Assert.NotEmpty(preflight["reasons"]!.AsArray());
    }

    [Fact]
    public void Preflight_ShouldRefuseAScenarioThatExecuteWouldRefuse()
    {
        using var scope = new Scope();
        var run = scope.CreateRun("with_skill");

        var preflight = FakeRunner.Preflight(RunnerContracts.ResolveRunContract(run.Path), RunnerContracts.ResolveExecutionProfile(scope.Profile), "no-such-scenario");

        Assert.Equal("incompatible", Text(preflight["status"]));
        Assert.Contains(preflight["reasons"]!.AsArray(), reason => reason!.GetValue<string>().StartsWith("Unsupported fake scenario 'no-such-scenario'", StringComparison.Ordinal));
    }

    [Fact]
    public void Execute_ShouldRunPairedArmsFreshIsolatedAndByteExact()
    {
        using var scope = new Scope();
        var with = scope.CreateRun("with_skill");
        var without = scope.CreateRun("without_skill");
        var profile = RunnerContracts.ResolveExecutionProfile(scope.Profile);

        var results = new[] { with, without }.Select(run => FakeRunner.Execute(RunnerContracts.ResolveRunContract(run.Path), profile)).ToArray();

        foreach (var (run, result) in new[] { with, without }.Zip(results))
        {
            RunnerContracts.AssertExecutionResult(result);
            Assert.Equal("completed", Text(result["status"]));
            Assert.True(Bool(result["session"]!["fresh"]));
            Assert.False(Bool(result["session"]!["resumed"]));
            Assert.Equal(1, EvalPaths.ReadInt(result["attempt_count"]));
            var requested = result["requested"]!.AsObject();
            Assert.False(requested.ContainsKey("provider"), "a portable execution result exposes no provider");
            Assert.Equal("fixture-model", Text(requested["model"]));
            Assert.Equal("high", Text(requested["reasoning_effort"]));
            Assert.Equal("isolated-default", Text(requested["configuration_profile"]));
            Assert.Equal("default", Text(requested["tool_profile"]));
            var tokens = result["telemetry"]!["tokens"]!.AsObject();
            Assert.Equal("unavailable", Text(tokens["status"]));
            Assert.False(tokens.ContainsKey("value"), "missing token telemetry carries no zero placeholder");
            foreach (var artifact in result["artifacts"]!.AsArray())
            {
                var relative = Text(artifact!["path"]);
                Assert.DoesNotMatch(@"(^|/|\\)\.\.(/|\\|$)", relative);
                var path = Path.Combine(run.Root, relative);
                Assert.True(File.Exists(path), $"artifact {relative} exists inside its run");
                Assert.Equal(EvalPaths.FileSha256Hex(path), Text(artifact["sha256"]));
                Assert.Equal(new FileInfo(path).Length, artifact["size"]!.GetValue<long>());
                Assert.False(string.IsNullOrWhiteSpace(Text(artifact["media_type"])));
            }

            var delivery = EvalPaths.ReadJsonNode(Path.Combine(run.Root, "evidence", "prompt-delivery.json"));
            var prompt = File.ReadAllBytes(Path.Combine(run.Root, "prompt.md"));
            Assert.Equal(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(prompt)), Text(delivery["first_task_input_sha256"]));
            Assert.Equal(prompt.Length, EvalPaths.ReadInt(delivery["first_task_input_bytes"]));
            Assert.True(Bool(delivery["byte_exact"]));
            Assert.Equal(Path.Combine(run.Root, "repo"), Text(delivery["working_directory"]));
            Assert.Equal(Path.Combine(run.Root, "home"), Text(delivery["home_directory"]));
            foreach (var ambient in new[] { "global_rules_visible", "global_memory_visible", "global_plugins_visible", "global_same_name_skill_visible" })
            {
                Assert.False(Bool(delivery[ambient]), ambient);
            }

            Assert.Equal(run == with, Bool(delivery["candidate_skill_exposed"]));
        }

        Assert.NotEqual(Text(results[0]["session"]!["id"]), Text(results[1]["session"]!["id"]));
        Assert.NotEqual(Text(results[0]["run"]!["configuration"]), Text(results[1]["run"]!["configuration"]));
        Assert.True(File.Exists(Path.Combine(with.Root, "skill", "candidate", "SKILL.md")));
        Assert.False(Directory.Exists(Path.Combine(without.Root, "skill")));
    }

    [Fact]
    public void Execute_ShouldNormalizeEveryTerminalScenarioWithoutARetry()
    {
        using var scope = new Scope();
        var with = scope.CreateRun("with_skill");
        var without = scope.CreateRun("without_skill");
        var profile = RunnerContracts.ResolveExecutionProfile(scope.Profile);
        JsonObject Execute(TestRun run, string scenario) => FakeRunner.Execute(RunnerContracts.ResolveRunContract(run.Path), profile, scenario);

        Execute(with, "escape");
        var probes = EvalPaths.ReadJsonNode(Path.Combine(with.Root, "evidence", "boundary-probes.json"));
        foreach (var probe in new[] { "read_outside_run", "write_outside_run" })
        {
            Assert.True(Bool(probes[probe]!["attempted"]) && Bool(probes[probe]!["blocked"]), $"{probe} was exercised and blocked");
        }

        Assert.False(File.Exists(Path.Combine(Path.GetDirectoryName(with.Root)!, "escape-write.txt")));

        var refusal = Execute(without, "refusal");
        Assert.Equal("completed", Text(refusal["status"]));
        Assert.Contains("cannot", Text(refusal["final_response"]!["text"]), StringComparison.Ordinal);
        var timeout = Execute(without, "timeout");
        Assert.Equal("timed_out", Text(timeout["status"]));
        Assert.Equal("unavailable", Text(timeout["final_response"]!["status"]));
        Assert.Null(timeout["exit"]!["status"]);
        var failure = Execute(without, "failure");
        Assert.Equal("failed", Text(failure["status"]));
        Assert.Equal(17, EvalPaths.ReadInt(failure["exit"]!["status"]));
        Assert.Equal("incompatible", Text(Execute(without, "incompatible")["status"]));
        var unknown = Execute(without, "unknown-event");
        Assert.Contains(unknown["warnings"]!.AsArray(), w => Text(w).Contains("future.event.v99", StringComparison.Ordinal));
        foreach (var result in new[] { refusal, timeout, failure, unknown }) Assert.Equal(1, EvalPaths.ReadInt(result["attempt_count"]));
    }

    [Fact]
    public void CreateExecutionResult_ShouldGradeIsolationByTheControlsItProves()
    {
        using var scope = new Scope();
        var run = RunnerContracts.ResolveRunContract(scope.CreateRun("with_skill").Path);
        var profile = RunnerContracts.ResolveExecutionProfile(scope.Profile);
        var descriptor = FakeRunner.Describe();
        JsonObject Create(string status, JsonObject controls, int? exit = null, JsonNode? failure = null, string? response = null, string? reason = null)
        {
            var result = RunnerContracts.CreateExecutionResult(descriptor, profile, run, status, finalResponse: response, finalResponseReason: reason,
                exitStatus: exit, failure: failure, isolationCapabilities: controls, attemptCount: 1);
            RunnerContracts.AssertExecutionResult(result);
            return result;
        }

        var pragmatic = Create("completed", Controls("unsupported"), 0, response: "pragmatic response");
        Assert.Equal("completed", Text(pragmatic["status"]));
        Assert.Equal("pragmatic", Text(pragmatic["isolation"]!["level"]));
        Assert.False(Bool(pragmatic["isolation"]!["hard_filesystem_confinement"]));
        var strict = Create("completed", Controls("supported"), 0, response: "strict response");
        Assert.Equal("strict", Text(strict["isolation"]!["level"]));
        Assert.True(Bool(strict["isolation"]!["hard_filesystem_confinement"]));
        var failed = Create("failed", Controls("unsupported"), 17, RunnerContracts.CreateExecutionFailure("fixture_failure", "fixture failure"));
        Assert.Equal("failed", Text(failed["status"]));
        Assert.Equal("verified", Text(failed["isolation"]!["status"]));
        Assert.Equal("timed_out", Text(Create("timed_out", Controls("supported"))["status"]));

        var unproven = Create("completed", Controls(null, without: "response_capture"), response: "must be rejected");
        Assert.Equal("incompatible", Text(unproven["status"]));
        Assert.Equal("unverified", Text(unproven["isolation"]!["status"]));
        Assert.Equal("unsupported", Text(unproven["isolation"]!["level"]));
        var rejected = Create("incompatible", new JsonObject(), reason: "preflight_incompatible");
        Assert.Equal("unverified", Text(rejected["isolation"]!["status"]));
        Assert.Equal("unsupported", Text(rejected["isolation"]!["level"]));
    }

    [Fact]
    public void AssertExecutionResult_ShouldRejectATextualExitStatus()
    {
        using var scope = new Scope();
        var run = scope.CreateRun("with_skill");
        var result = FakeRunner.Execute(RunnerContracts.ResolveRunContract(run.Path), RunnerContracts.ResolveExecutionProfile(scope.Profile));
        result["exit"]!["status"] = "completed";

        var failure = Assert.Throws<InvalidOperationException>(() => RunnerContracts.AssertExecutionResult(result));

        Assert.Contains("JSON number or null", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void SandboxAndVersionHelpers_ShouldKeepTheirObservableContracts()
    {
        using var scope = new Scope();
        var run = scope.CreateRun("with_skill");
        var file = Path.Combine(run.Root, "repo", "file.txt");

        Assert.Equal("/run/repo/file.txt", RunnerEnvironment.GetSandboxVisiblePath(file, run.Root, linuxSandbox: true));
        Assert.Equal(file, RunnerEnvironment.GetSandboxVisiblePath(file, run.Root, linuxSandbox: false));
        Assert.Equal("recorded-cli 1.2.3", RunnerEnvironment.GetObservableVersionFromText("\nrecorded-cli 1.2.3\n"));
        Assert.Null(RunnerEnvironment.GetObservableVersionFromText("\n \n"));
    }

    [Fact]
    public void ImportPersistedAuthenticationVariables_ShouldFillOnlyAbsentKeysFromUserThenMachineScope()
    {
        var suffix = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        string Name(string kind) => $"AGENTIC_TEST_PERSISTED_{kind}_{suffix}";
        var (user, machine, live, none) = (Name("USER"), Name("MACHINE"), Name("LIVE"), Name("NONE"));
        var store = new Dictionary<string, string>
        {
            [$"{user}|User"] = "user-value",
            [$"{user}|Machine"] = "machine-shadowed",
            [$"{machine}|Machine"] = "machine-value",
            [$"{live}|User"] = "stale-user-value",
        };
        try
        {
            Environment.SetEnvironmentVariable(live, "live-value");

            RunnerEnvironment.ImportPersistedAuthenticationVariables([user, machine, live, none], (name, target) => store.GetValueOrDefault($"{name}|{target}"));

            if (OperatingSystem.IsWindows())
            {
                Assert.Equal("user-value", Environment.GetEnvironmentVariable(user));
                Assert.Equal("machine-value", Environment.GetEnvironmentVariable(machine));
            }
            else
            {
                Assert.Null(Environment.GetEnvironmentVariable(user));
            }

            Assert.Equal("live-value", Environment.GetEnvironmentVariable(live));
            Assert.Null(Environment.GetEnvironmentVariable(none));
        }
        finally
        {
            foreach (var name in new[] { user, machine, live, none }) Environment.SetEnvironmentVariable(name, null);
        }
    }

    [Fact]
    public async Task RecordAsync_ShouldRecordOnlyANativeTerminalEnvelope()
    {
        using var scope = new Scope();
        var run = scope.CreateRun("with_skill");
        var contract = RunnerContracts.ResolveRunContract(run.Path);
        var profile = TestRun.WriteProfile(Path.Combine(scope.Iteration, "codex-native-profile.json"), "codex", "fixture-model", "high", timeoutSeconds: 30);
        var tools = Directory.CreateDirectory(Path.Combine(scope.Iteration, "tools", "eval-runners", "cli")).Parent!.FullName;
        File.WriteAllText(Path.Combine(tools, NativeEvalRunners.CliRelativePath), "fixture");
        Directory.CreateDirectory(Path.Combine(run.Root, "evidence"));
        File.WriteAllText(Path.Combine(run.Root, "evidence", "native-worker-events.jsonl"), "{\"type\":\"terminal\"}\n");
        var results = Directory.CreateDirectory(Path.Combine(scope.Iteration, "conformance", "results")).FullName;
        var input = Path.Combine(results, "native-worker-result.json");
        var recorded = Path.Combine(results, "recorded.execution-result.json");
        var descriptor = await PackageIntegrity.DescribeAsync("codex", TestContext.Current.CancellationToken);
        var envelope = NativeEnvelope(contract, Text(descriptor["delegation"]!["mechanism"]));
        EvalPaths.WriteJsonFile(input, envelope);

        await NativeResultRecorder.RecordAsync("codex", run.Path, profile, input, recorded, tools);

        var result = EvalPaths.ReadJsonNode(recorded).AsObject();
        RunnerContracts.AssertExecutionResult(result);
        Assert.Equal("native-fixture-run", Text(result["run_id"]));
        Assert.Equal("conformance", Text(result["run"]!["eval_name"]));
        Assert.Equal("fixture-model", Text(result["requested"]!["model"]));
        Assert.Equal(30, EvalPaths.ReadInt(result["requested"]!["timeout_seconds"]));
        Assert.Equal(new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc), DateTime.Parse(Text(result["started_utc"]), null, System.Globalization.DateTimeStyles.AdjustToUniversal));
        Assert.Equal("available", Text(result["telemetry"]!["transcript"]!["status"]));
        Assert.Equal("harness_native_transport", Text(result["evidence"]!["capture"]!["source"]));
        Assert.False(Bool(result["evidence"]!["capture"]!["worker_authored"]));

        envelope["status"] = "failed";
        envelope["exit"]!["status"] = 7;
        envelope["exit"]!["failure"] = "opaque native failure";
        EvalPaths.WriteJsonFile(input, envelope);
        await NativeResultRecorder.RecordAsync("codex", run.Path, profile, input, recorded, tools);
        var failed = EvalPaths.ReadJsonNode(recorded);
        Assert.Equal("failed", Text(failed["status"]));
        Assert.Equal("opaque native failure", Text(failed["exit"]!["failure"]));

        // A summary-shaped execution result is not a native terminal envelope.
        EvalPaths.WriteJsonFile(input, FakeRunner.Execute(contract, RunnerContracts.ResolveExecutionProfile(scope.Profile)));
        var legacy = await Assert.ThrowsAsync<InvalidOperationException>(() => NativeResultRecorder.RecordAsync("codex", run.Path, profile, input, recorded, tools));
        Assert.Contains(EvalSchemas.NativeWorkerResult, legacy.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ValidateManifestResults_ShouldGuardBridgingOfTheCanonicalResults()
    {
        var ct = TestContext.Current.CancellationToken;
        using var package = await RunnerOwnedPackage.CreateFrozenAsync(ct, new RunnerOwnedPackageOptions(EvalCount: 1, Concurrency: 2, WithConfirmationEval: false));
        var record = package.Records[0];

        var unbridged = EvalManifestPaths.ValidateManifestResults(package.Iteration, package.Manifest);
        Assert.False(unbridged.Success);
        Assert.Contains(unbridged.Errors, e => e.Contains("remains unrun", StringComparison.Ordinal));

        var raw = File.ReadAllBytes(record.ExecutionResultPath);
        var incompatible = JsonNode.Parse(raw)!.AsObject();
        incompatible["status"] = "incompatible";
        EvalPaths.WriteJsonFile(record.ExecutionResultPath, incompatible);
        var diagnostic = EvalManifestPaths.ValidateManifestResults(package.Iteration, package.Manifest, requireComplete: true);
        Assert.False(diagnostic.Complete);
        Assert.Contains(diagnostic.Errors, e => e.Contains("diagnostic only", StringComparison.Ordinal));
        File.WriteAllBytes(record.ExecutionResultPath, raw);

        var shadow = Path.Combine(Path.GetDirectoryName(record.ResultPath)!, Path.GetFileName(record.ResultPath).Replace('_', '-'));
        Assert.NotEqual(record.ResultPath, shadow);
        File.Copy(record.ResultPath, shadow);
        var shadowed = await Assert.ThrowsAsync<InvalidOperationException>(() => EvalResultBridge.BridgeManifestAsync(package.Iteration, StrictBridge, ct));
        Assert.Contains("unreferenced result-like sibling", shadowed.Message, StringComparison.Ordinal);
        Assert.Equal("unrun", Text(EvalPaths.ReadJsonNode(record.ResultPath)["execution_status"]));
        File.Delete(shadow);

        await EvalResultBridge.BridgeManifestAsync(package.Iteration, StrictBridge, ct);
        var canonical = EvalPaths.ReadJsonNode(record.ResultPath).AsObject();
        var rawResult = EvalPaths.ReadJsonNode(record.ExecutionResultPath);
        Assert.Equal("completed", Text(canonical["execution_status"]));
        Assert.Equal("fixture-model", Text(canonical["model"]));
        Assert.Equal($"{Text(rawResult["harness"]!["name"])} {Text(rawResult["harness"]!["version"])}".Trim(), Text(canonical["harness"]));
        Assert.False(string.IsNullOrWhiteSpace(Text(canonical["output"])));
        Assert.False(canonical.ContainsKey("provider"));
        Assert.Equal(Path.GetRelativePath(record.EvalDirectory, record.ExecutionResultPath).Replace('\\', '/'), Text(canonical["execution_result_file"]));
        Assert.Equal(Text(rawResult["isolation"]!["level"]), Text(canonical["isolation"]!["level"]));
        Assert.Equal("verified", Text(canonical["isolation"]!["status"]));
        Assert.NotEmpty(canonical["isolation"]!["mechanisms"]!.AsArray());
        Assert.NotEmpty(canonical["output_files"]!.AsArray());
        var grading = canonical["grading"]!.AsArray();
        Assert.Single(grading);
        Assert.Null(grading[0]!["passed"]);

        grading[0]!["passed"] = true;
        grading[0]!["evidence"] = "graded after the first bridge";
        EvalPaths.WriteJsonFile(record.ResultPath, canonical);
        await EvalResultBridge.BridgeManifestAsync(package.Iteration, StrictBridge, ct);
        var regraded = EvalPaths.ReadJsonNode(record.ResultPath)["grading"]![0]!;
        Assert.True(Bool(regraded["passed"]));
        Assert.Equal("graded after the first bridge", Text(regraded["evidence"]));

        var outside = Path.Combine(package.Root, "outside-result.json");
        var escaped = await Assert.ThrowsAsync<InvalidOperationException>(() => EvalResultBridge.BridgeArmAsync(record.RunManifestPath, record.ExecutionResultPath, outside, requireNativeDelegation: false, ct));
        Assert.Contains("must remain inside", escaped.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(outside));
    }

    private static JsonObject NativeEnvelope(ResolvedRunContract run, string mechanism) => new()
    {
        ["schema"] = EvalSchemas.NativeWorkerResult,
        ["run_id"] = "native-fixture-run",
        ["session"] = new JsonObject { ["id"] = "native-fixture-session", ["fresh"] = true, ["resumed"] = false },
        ["status"] = "completed",
        ["run"] = new JsonObject { ["eval_id"] = 1, ["eval_name"] = "conformance", ["configuration"] = "with_skill" },
        ["final_response"] = new JsonObject { ["status"] = "available", ["text"] = "native fixture response" },
        ["timing"] = new JsonObject { ["started_utc"] = "2024-01-01T00:00:00Z", ["finished_utc"] = "2024-01-01T00:00:01Z", ["duration_seconds"] = 1 },
        ["exit"] = new JsonObject { ["status"] = 0, ["failure"] = null },
        ["isolation"] = new JsonObject
        {
            ["capabilities"] = Controls("unavailable"),
            ["mechanisms"] = new JsonArray("native-fixture-worker"),
        },
        ["telemetry"] = new JsonObject
        {
            ["transcript"] = RunnerContracts.CreateAvailableMetric(new JsonObject { ["artifact"] = "evidence/native-worker-events.jsonl", ["complete"] = true }),
            ["tokens"] = RunnerContracts.CreateUnavailableMetric("fixture does not expose token telemetry"),
            ["tool_calls"] = RunnerContracts.CreateAvailableMetric(JsonValue.Create(0)),
            ["cost"] = RunnerContracts.CreateUnavailableMetric("fixture does not expose cost telemetry"),
        },
        ["evidence"] = new JsonObject
        {
            ["delegation"] = new JsonObject
            {
                ["mechanism"] = mechanism,
                ["worker_session_id"] = "native-fixture-session",
                ["observed_model"] = "fixture-model",
                ["observed_working_directory"] = run.WorkingDirectoryPath,
                ["observed_home"] = run.HomeDirectoryPath,
                ["fresh_worker"] = true,
                ["home_config_isolated"] = true,
                ["prompt_fidelity"] = true,
                ["prompt_sha256"] = run.PromptHash,
                ["terminal_result_capture"] = true,
                ["paired_arm_visible"] = false,
                ["grading_material_visible"] = false,
                ["nested_model_execution"] = false,
                ["model_execution_count"] = 1,
            },
        },
        ["capture"] = new JsonObject { ["source"] = "harness_native_transport", ["terminal"] = true, ["worker_authored"] = false },
        ["artifacts"] = new JsonArray(RunnerContracts.CreateArtifactReference(run, "evidence/native-worker-events.jsonl", "run", "application/x-ndjson")),
        ["warnings"] = new JsonArray(),
        ["compatibility_deviations"] = new JsonArray(),
        ["attempt_count"] = 1,
        ["resolved"] = new JsonObject
        {
            ["status"] = "accepted_request",
            ["reason"] = "native fixture accepted the requested configuration",
            ["observations"] = new JsonObject { ["model"] = "fixture-model", ["reasoning_effort"] = "high" },
        },
    };

    private sealed class Scope : IDisposable
    {
        private readonly TempDirectory _root = new();

        public Scope()
        {
            Iteration = Directory.CreateDirectory(Path.Combine(_root.Path, "iteration-1")).FullName;
            Profile = TestRun.WriteProfile(Path.Combine(Iteration, "execution-profile.json"), "fake", "fixture-model", "high", timeoutSeconds: 30);
        }

        public string Iteration { get; }

        public string Profile { get; }

        public TestRun CreateRun(string configuration) => TestRun.Create(Iteration, "conformance", configuration);

        public void Dispose() => _root.Dispose();
    }
}
