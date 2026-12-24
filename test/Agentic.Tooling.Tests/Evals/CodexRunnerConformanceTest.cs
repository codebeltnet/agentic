using System.Text;
using System.Text.Json.Nodes;
using Agentic.Evals;
using Agentic.Tooling.Execution;
using Agentic.Tooling.Tests.Skills;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests.Evals;

/// <summary>
/// Conformance of the native OpenAI Codex Eval Runner. The shipped <c>eval-runner.dll</c> runs as a package starts it, with
/// a fake <c>codex</c> first on PATH. It covers both transports: <c>codex exec</c> when a provider API key is exported, and
/// the stdio app-server when only a subscription <c>auth.json</c> exists. Every scenario is a marker file in the arm's
/// home that selects one recorded harness behavior. No test starts the real Codex CLI, authenticates or reaches a model:
/// passing proves protocol conformance only.
/// </summary>
[Trait("Category", "Integration")]
public sealed class CodexRunnerConformanceTest(RunnerToolsFixture tools, ITestOutputHelper output) : Test(output), IClassFixture<RunnerToolsFixture>
{
    private const string Model = "gpt-6-luna";
    private const string Version = "recorded-codex 9.1";
    private const string UnicodeCanary = "I’m testing Microsoft’s guidance. ÆØÅ";
    private static readonly UTF8Encoding Utf8 = new(false);

    private static string FakeCodex => FakeHarness.Assembly("Agentic.Tooling.FakeCodex", "codex");

    private static string AmbientSkill(string name) => Path.Combine(Path.GetDirectoryName(FakeCodex)!, ".fake-user", ".agents", "skills", name, "SKILL.md");

    private static string Text(JsonNode? node) => PackageIntegrity.JsonText(node);

    private static IEnumerable<JsonNode?> Items(JsonNode? node) => node as JsonArray ?? [];

    [Fact]
    public async Task Describe_ShouldResolveTheFakeTransportAndDeclareARunnerOwnedDescriptor()
    {
        using var scope = new Scope(tools, Auth.ApiKey);
        var describe = await scope.RunAsync("describe");

        RunnerContracts.AssertRunnerDescriptor(describe);
        Assert.Equal("codex", Text(describe["name"]));
        Assert.Equal(Version, Text(describe["harness"]!["version"]));
        Assert.Equal("runner", Text(describe["delegation"]!["dispatch_owner"]));
        Assert.False(describe["delegation"]!["nested_model_execution"]!.GetValue<bool>());
        Assert.False(string.IsNullOrWhiteSpace(Text(describe["delegation"]!["mechanism"])));
        Assert.Equal("conditional", Text(describe["capabilities"]!["native_worker_delegation"]));
        Assert.Equal("conditional", Text(describe["delegation"]!["model_lock"]));
    }

    [Fact]
    public async Task Preflight_ShouldProveTheInstalledSchemaAndNativeSkillControlsModelFree()
    {
        using var scope = new Scope(tools, Auth.ApiKey);
        var with = scope.CreateRun("paired", "with_skill");
        var without = scope.CreateRun("paired", "without_skill");

        var results = await Task.WhenAll(scope.RunAsync("preflight", with), scope.RunAsync("preflight", without));
        var preflight = results[0];
        Assert.True(Text(preflight["status"]) == "compatible", $"with_skill preflight: {preflight["reasons"]?.ToJsonString()}");
        Assert.Equal("compatible", Text(results[1]["status"]));
        Assert.Equal(Version, Text(preflight["harness"]!["version"]));
        Assert.Equal("pragmatic", Text(preflight["isolation"]!["level"]));
        Assert.Equal("conditional", Text(preflight["delegation"]!["status"]));
        Assert.Equal("runner", Text(preflight["delegation"]!["dispatch_owner"]));
        Assert.True(preflight["delegation"]!["terminal_evidence_required"]!.GetValue<bool>());

        var observations = preflight["protocol_observations"]!;
        Assert.False(observations["allow_provider_model_fallback"]!.GetValue<bool>(), "the installed schema offers no provider fallback control");
        Assert.Contains(Checks(preflight), c => Text(c["name"]) == "native_worker_delegation" && Text(c["detail"]).Contains("structurally proves", StringComparison.Ordinal));
        Assert.Equal("aggregate_v2_bundle", Text(observations["schema_source_kind"]));
        Assert.EndsWith("codex_app_server_protocol.v2.schemas.json", Text(observations["schema_source"]), StringComparison.Ordinal);
        Assert.Equal("read-only,workspace-write,danger-full-access", string.Join(",", Items(observations["sandbox_modes"]).Select(Text)));

        Assert.Contains(Checks(preflight), c => Text(c["name"]) == "native_skill_isolation_controls" && Text(c["status"]) == "passed");
        var isolation = preflight["native_skill_isolation"]!;
        Assert.Equal("candidate", Text(isolation["candidate_skill_name"]));
        Assert.False(isolation["include_instructions_requested"]!.GetValue<bool>());
        Assert.Equal("defense_in_depth_session_config", Text(isolation["include_instructions_verification_method"]));
        Assert.Equal(3, EvalPaths.ReadInt(isolation["discovered_ambient_skill_count"]));
        Assert.Equal(3, EvalPaths.ReadInt(isolation["suppression_selector_count"]));
        Assert.Equal("disabled", Text(isolation["candidate_state"]));
    }

    [Theory]
    [InlineData("codex-schema-individual-v2", "compatible", "")]
    [InlineData("codex-schema-without-thread-read", "compatible", "")]
    [InlineData("codex-schema-missing-ThreadStartParams", "incompatible", @"Installed Codex app-server schema is missing required v2 schema: ThreadStartParams\.")]
    [InlineData("codex-schema-missing-required", "incompatible", @"Installed Codex app-server schemas are missing required v2 schemas: ThreadStartParams, TurnStartResponse\.")]
    public async Task Preflight_ShouldValidateTheGeneratedSchemaStructurally(string marker, string status, string reason)
    {
        using var scope = new Scope(tools, Auth.ApiKey);
        var run = scope.CreateRun(marker, "with_skill", marker);

        var preflight = await scope.RunAsync("preflight", run);

        Assert.True(Text(preflight["status"]) == status, $"{marker}: {preflight["reasons"]?.ToJsonString()}");
        var observations = preflight["protocol_observations"]!;
        switch (marker)
        {
            case "codex-schema-individual-v2":
                Assert.Equal("recursive_individual_files", Text(observations["schema_source_kind"]));
                break;
            case "codex-schema-without-thread-read":
                Assert.False(observations["thread_read_schema_available"]!.GetValue<bool>());
                Assert.Contains(Checks(preflight), c => Text(c["name"]) == "native_worker_delegation" && Text(c["detail"]).Contains("thread/read is supplemental and not advertised", StringComparison.Ordinal));
                break;
            default:
                var reasons = preflight["reasons"]!.ToJsonString();
                Assert.Matches(reason, string.Join(" ", Items(preflight["reasons"]).Select(Text)));
                Assert.DoesNotContain("Cannot bind argument", reasons, StringComparison.Ordinal);
                break;
        }
    }

    [Fact]
    public async Task Preflight_ShouldEmitOnePathSelectorPerDuplicateNamedAmbientSkill()
    {
        using var scope = new Scope(tools, Auth.ApiKey);
        var run = scope.CreateRun("duplicate", "with_skill", "codex-duplicate-ambient");

        var isolation = (await scope.RunAsync("preflight", run))["native_skill_isolation"]!;

        Assert.Equal(4, EvalPaths.ReadInt(isolation["discovered_ambient_skill_count"]));
        Assert.Equal(4, EvalPaths.ReadInt(isolation["suppression_selector_count"]));
        Assert.True(isolation["duplicate_names_present"]!.GetValue<bool>());
        Assert.True(isolation["duplicate_names_multiple_roots_present"]!.GetValue<bool>());
        Assert.Equal(4, Items(isolation["suppression_selectors"]).Count(s => Text(s!["selector_kind"]) == "path"));
    }

    [Fact]
    public async Task Execute_ShouldRunPairedArmsThroughCodexExecWithoutLeakingCredentials()
    {
        using var scope = new Scope(tools, Auth.ApiKey);
        var with = scope.CreateRun("exec", "with_skill");
        var without = scope.CreateRun("exec", "without_skill");

        var results = await Task.WhenAll(scope.RunAsync("execute", with), scope.RunAsync("execute", without));
        foreach (var (run, result) in new[] { (with, results[0]), (without, results[1]) })
        {
            RunnerContracts.AssertExecutionResult(result);
            Assert.True(Text(result["status"]) == "completed", $"{run.Root}: {result["exit"]?["failure"]?.ToJsonString()}");
            Assert.Equal(Version, Text(result["harness"]!["version"]));
            Assert.Equal("accepted_request", Text(result["resolved"]!["status"]));
            Assert.Null(result["resolved"]!["model"]);
            Assert.Equal("pragmatic", Text(result["isolation"]!["level"]));
            Assert.False(result["isolation"]!["hard_filesystem_confinement"]!.GetValue<bool>());
            Assert.Equal(1, EvalPaths.ReadInt(result["attempt_count"]));
            Assert.Equal("available", Text(result["final_response"]!["status"]));
            Assert.All(Items(result["artifacts"]), artifact =>
            {
                Assert.DoesNotMatch(@"(^|/|\\)\.\.(/|\\|$)", Text(artifact!["path"]));
                Assert.True(File.Exists(Path.Combine(run.Root, Text(artifact["path"]))), $"artifact {Text(artifact["path"])} exists inside its run");
            });

            var execution = Assert.Single(ReadLog(run), r => r["stdin_received"]?.GetValue<bool>() == true);
            Assert.Equal(1, EvalPaths.ReadInt(execution["stdin_delivery_count"]));
            Assert.True(execution["stdin_exact"]!.GetValue<bool>(), $"exact prompt bytes: {execution.ToJsonString()}");
            Assert.False(execution["unrelated_present"]!.GetValue<bool>());
            Assert.False(execution["disable_project_config_present"]!.GetValue<bool>());
            Assert.False(execution["worker_auth_file_visible"]!.GetValue<bool>());
            Assert.False(execution["worker_provider_visible"]!.GetValue<bool>());
            Assert.DoesNotMatch("recorded-canary|recorded-unrelated-canary", File.ReadAllText(LogPath(run)));
            Assert.DoesNotMatch("recorded-canary|recorded-unrelated-canary", result.ToJsonString());

            var arguments = Items(execution["args"]).Select(Text).ToList();
            foreach (var forbidden in new[] { "--continue", "--session", "--resume", "--approve-for-me" }) Assert.DoesNotContain(forbidden, arguments);
            Assert.Equal("never", arguments[arguments.IndexOf("--ask-for-approval") + 1]);
            Assert.Contains("--strict-config", arguments);
            Assert.Equal("danger-full-access", arguments[arguments.IndexOf("--sandbox") + 1]);
            Assert.Single(arguments, a => a == "skills.include_instructions=false");
            Assert.Single(arguments, a => a == "skills.bundled.enabled=false");
            var selectors = Assert.Single(arguments, a => a.StartsWith("skills.config=", StringComparison.Ordinal));
            Assert.Contains("path=", selectors, StringComparison.Ordinal);
            Assert.Contains(AmbientSkill("a").Replace("\\", "\\\\", StringComparison.Ordinal), selectors, StringComparison.Ordinal);
            Assert.Contains(AmbientSkill("b").Replace("\\", "\\\\", StringComparison.Ordinal), selectors, StringComparison.Ordinal);
            Assert.Equal(Model, arguments[arguments.IndexOf("--model") + 1]);
            Assert.Equal(Path.Combine(Text(result["evidence"]!["execution_paths"]!["physical_run_root"]), "evidence", "codex-final.txt"), arguments[arguments.IndexOf("--output-last-message") + 1]);
        }

        var isolation = results[0]["evidence"]!["native_skill_isolation"]!;
        Assert.Equal("candidate", Text(isolation["candidate_skill_name"]));
        Assert.False(isolation["include_instructions_requested"]!.GetValue<bool>());
        Assert.Equal(3, EvalPaths.ReadInt(isolation["suppression_selector_count"]));
        Assert.Equal("disabled", Text(isolation["candidate_state"]));
        Assert.Equal("debug prompt-input", Text(isolation["prompt_input_verification_method"]));
        Assert.True(isolation["prompt_input_catalog_suppressed"]!.GetValue<bool>());
        Assert.Equal("supported", Text(isolation["runtime_access_observation"]));
    }

    [Fact]
    public async Task Execute_ShouldRunASubscriptionArmThroughTheAppServerWithAnAuthOnlyHome()
    {
        using var scope = new Scope(tools, Auth.Subscription);
        var with = scope.CreateRun("subscription", "with_skill");

        var preflight = await scope.RunAsync("preflight", with);
        Assert.True(Text(preflight["status"]) == "compatible", $"subscription preflight: {preflight["reasons"]?.ToJsonString()}");
        Assert.Contains(Checks(preflight), c => Text(c["name"]) == "authentication" && Text(c["status"]) == "passed");
        Assert.Contains(Checks(preflight), c => Text(c["name"]) == "native_skill_isolation_controls" && Text(c["status"]) == "passed");
        var preflightIsolation = preflight["native_skill_isolation"]!;
        Assert.Equal("candidate", Text(preflightIsolation["candidate_skill_name"]));
        Assert.Equal(3, EvalPaths.ReadInt(preflightIsolation["discovered_ambient_skill_count"]));
        Assert.Equal(3, EvalPaths.ReadInt(preflightIsolation["suppression_selector_count"]));
        Assert.Equal(UnicodeCanary, Text(preflightIsolation["discovery_skills_list_response"]!["result"]!["data"]![0]!["skills"]![0]!["description"]));
        Assert.Equal(UnicodeCanary, Text(preflightIsolation["skills_list_response"]!["result"]!["data"]![0]!["skills"]![0]!["description"]));

        var result = await scope.RunAsync("execute", with);
        Assert.True(Text(result["status"]) == "completed", $"subscription execute: {result["evidence"]?["native_worker_evidence_failures"]?.ToJsonString()} {result["exit"]?["failure"]?.ToJsonString()}");
        Assert.Equal(UnicodeCanary, Text(result["final_response"]!["text"]));
        var evidence = result["evidence"]!;
        var isolation = evidence["native_skill_isolation"]!;
        Assert.Equal("candidate", Text(isolation["candidate_skill_name"]));
        Assert.False(isolation["include_instructions_requested"]!.GetValue<bool>());
        Assert.Equal("defense_in_depth_session_config", Text(isolation["include_instructions_verification_method"]));
        Assert.Equal(3, EvalPaths.ReadInt(isolation["discovered_ambient_skill_count"]));
        Assert.Equal(3, EvalPaths.ReadInt(isolation["suppression_selector_count"]));
        Assert.Equal("disabled", Text(isolation["candidate_state"]));
        Assert.Equal(1, EvalPaths.ReadInt(isolation["candidate_matches_count"]));
        Assert.DoesNotContain(Items(isolation["ambient_skill_effective_state"]), s => Text(s!["verification_state"]) == "enabled");
        Assert.Empty(Items(isolation["newly_enabled_ambient_skills"]));
        var discovery = isolation["discovery_context"]!;
        var behavior = isolation["behavioral_context"]!;
        foreach (var name in new[] { "codex_executable", "physical_working_directory", "home", "userprofile", "codex_home" })
        {
            Assert.Equal(Text(discovery[name]), Text(behavior[name]));
        }

        Assert.Equal(0, EvalPaths.ReadInt(discovery["per_skill_suppression_selector_count"]));
        Assert.Equal(3, EvalPaths.ReadInt(behavior["per_skill_suppression_selector_count"]));
        Assert.False(discovery["native_skill_suppression_enabled"]!.GetValue<bool>());
        Assert.True(behavior["native_skill_suppression_enabled"]!.GetValue<bool>());
        Assert.Equal("supported", Text(isolation["runtime_access_observation"]));
        Assert.Empty(Items(isolation["ambient_skill_accesses_detected"]));

        Assert.Equal("recorded-subscription-thread", Text(result["session"]!["id"]));
        Assert.Equal("recorded-subscription-turn", Text(evidence["turn_id"]));
        var telemetry = result["telemetry"]!;
        Assert.Equal("available", Text(telemetry["tokens"]!["status"]));
        Assert.Equal(2, EvalPaths.ReadInt(telemetry["tokens"]!["value"]!["input_tokens"]));
        Assert.Equal(3, EvalPaths.ReadInt(telemetry["tokens"]!["value"]!["output_tokens"]));
        Assert.Equal(2, EvalPaths.ReadInt(telemetry["tool_calls"]!["value"]));
        Assert.Single(Items(evidence["commands"]));
        Assert.Single(Items(evidence["files"]));

        var delegation = evidence["delegation"]!;
        Assert.Equal("runner", Text(delegation["dispatch_owner"]));
        Assert.Equal(Model, Text(delegation["observed_model"]));
        Assert.True(RunnerContracts.IsExactObservedPath(Text(evidence["execution_paths"]!["physical_working_directory"]), Text(delegation["observed_working_directory"])));
        Assert.Equal(with.Repo, Text(evidence["execution_paths"]!["logical_working_directory"]));
        foreach (var proof in new[] { "fresh_worker", "home_config_isolated", "prompt_fidelity", "terminal_result_capture", "thread_read_observed" })
        {
            Assert.True(delegation[proof]!.GetValue<bool>(), proof);
        }

        Assert.Equal("physical_projection_boundary", Text(delegation["instruction_source_proof"]));
        Assert.Equal("harness_native_transport", Text(evidence["capture"]!["source"]));
        Assert.True(evidence["capture"]!["terminal"]!.GetValue<bool>());
        Assert.False(evidence["capture"]!["worker_authored"]!.GetValue<bool>());

        var appServer = evidence["app_server"]!;
        Assert.Equal("thread/start", Text(appServer["thread_start_request"]!["method"]));
        Assert.Equal("turn/start", Text(appServer["turn_start_request"]!["method"]));
        Assert.Equal(Model, Text(appServer["thread_start_request"]!["params"]!["model"]));
        Assert.False((appServer["thread_start_request"]!["params"] as JsonObject)!.ContainsKey("allowProviderModelFallback"), "no invented provider fallback control");
        Assert.Equal(Text(evidence["execution_paths"]!["physical_working_directory"]), Text(appServer["turn_start_request"]!["params"]!["cwd"]));
        Assert.Equal(Model, Text(appServer["thread_start_response"]!["result"]!["model"]));
        Assert.Equal("recorded-subscription-thread", Text(appServer["thread_start_response"]!["result"]!["thread"]!["id"]));
        Assert.Equal("recorded-subscription-turn", Text(appServer["turn_start_response"]!["result"]!["turn"]!["id"]));
        Assert.Equal("completed", Text(appServer["terminal_turn"]!["status"]));
        Assert.Equal("recorded-subscription-thread", Text(appServer["thread_read"]!["request"]!["threadId"]));
        Assert.Equal("recorded-subscription-thread", Text(appServer["thread_read"]!["response"]!["id"]));
        Assert.Null(appServer["config_read_request"]);
        Assert.Null(appServer["config_read_response"]);
        Assert.Equal("skills/list", Text(appServer["skills_list_request"]!["method"]));
        Assert.True(appServer["skills_list_request"]!["params"]!["forceReload"]!.GetValue<bool>());
        var physicalRoot = Text(evidence["execution_paths"]!["physical_run_root"]);
        Assert.Single(Items(appServer["thread_start"]!["instruction_sources"]), s => EvalPaths.IsPathInside(physicalRoot, Text(s)));
        Assert.False(Directory.Exists(physicalRoot), "the physical projection is removed after capture");
        Assert.DoesNotMatch("recorded-canary|not-logged", result.ToJsonString());
        Assert.DoesNotContain(scope.SubscriptionHome, result.ToJsonString(), StringComparison.OrdinalIgnoreCase);

        foreach (var name in new[] { "codex-app-server-events.jsonl", "codex-events.jsonl", "codex-stderr.txt" })
        {
            var artifact = Assert.Single(Items(result["artifacts"]), a => Path.GetFileName(Text(a!["path"])) == name);
            var text = File.ReadAllText(Path.Combine(with.Root, Text(artifact!["path"])), new UTF8Encoding(false, true));
            Assert.Contains(UnicodeCanary, text, StringComparison.Ordinal);
            Assert.DoesNotContain('�', text);
        }

        var validation = RunnerContracts.ValidateNativeWorkerTerminalEvidence(result, RunnerContracts.ResolveRunContract(with.Path), Model, expectedRunner: "codex", expectedMechanism: Text(delegation["mechanism"]));
        Assert.True(validation.Valid, string.Join(", ", validation.Failures));
        RunnerContracts.AssertNativeTerminalCaptureArtifact(result);

        var record = ReadLog(with).Last(r => r.ContainsKey("rpc_methods") && r.ContainsKey("turn_params"));
        Assert.True(record["stdin_exact"]!.GetValue<bool>() && record["stdin_utf8_round_trip"]!.GetValue<bool>(), "the app-server receives the exact UTF-8 prompt");
        Assert.Equal("initialize,initialized,skills/list,thread/start,turn/start,thread/read", string.Join(",", Items(record["rpc_methods"]).Select(Text)));
        var nativeArgs = Items(record["native_skill_config_args"]).Select(Text).ToList();
        Assert.Single(nativeArgs, a => a == "skills.include_instructions=false");
        Assert.Single(nativeArgs, a => a == "skills.bundled.enabled=false");
        Assert.Contains("path=", Assert.Single(nativeArgs, a => a.StartsWith("skills.config=", StringComparison.Ordinal)), StringComparison.Ordinal);
        Assert.Contains("shell_environment_policy.inherit=none", Items(record["args"]).Select(Text));
        var thread = record["thread_params"]!;
        Assert.Equal(Model, Text(thread["model"]));
        Assert.True(thread["ephemeral"]!.GetValue<bool>());
        Assert.Equal("read-only", Text(thread["sandbox"]));
        var turn = record["turn_params"]!;
        Assert.Equal(Model, Text(turn["model"]));
        Assert.Equal("medium", Text(turn["effort"]));
        Assert.Equal(Text(evidence["execution_paths"]!["physical_working_directory"]), Text(turn["cwd"]));
        Assert.Equal("never", Text(turn["approvalPolicy"]));
        Assert.Equal("dangerFullAccess", Text(turn["sandboxPolicy"]!["type"]));

        var authHome = Text(record["parent_codex_home"]);
        Assert.NotEqual(scope.SubscriptionHome, authHome);
        Assert.True(record["parent_auth_file_visible"]!.GetValue<bool>());
        Assert.True(record["auth_only_home"]!.GetValue<bool>(), "the temporary CODEX_HOME holds auth.json only");
        foreach (var excluded in new[] { "config_file", "skills_directory", "agents_directory", "sessions_directory", "memories_directory", "plugins_directory", "mcp_configuration", "agents_file" })
        {
            Assert.False(record[$"parent_{excluded}_visible"]!.GetValue<bool>(), excluded);
        }

        Assert.False(record["unrelated_present"]!.GetValue<bool>());
        Assert.False(record["worker_auth_file_visible"]!.GetValue<bool>());
        Assert.False(Directory.Exists(authHome), "the temporary auth-only home is removed after the arm");
    }

    private sealed record Scenario(string Name, string Configuration, string Marker);

    [Fact]
    public async Task Execute_ShouldClassifyEveryRecordedAppServerBehavior()
    {
        Scenario[] scenarios =
        [
            new("candidateAbsent", "without_skill", "codex-native-skill-candidate-absent"),
            new("candidateEnabled", "without_skill", "codex-native-skill-candidate-enabled-execute-only"),
            new("newAmbient", "without_skill", "codex-new-ambient-enabled"),
            new("ambientAccess", "without_skill", "codex-ambient-skill-access"),
            new("runtimeUnavailable", "with_skill", "codex-runtime-evidence-unavailable"),
            new("stagedAccess", "with_skill", "codex-staged-skill-access"),
            new("ambientProse", "with_skill", "codex-ambient-skill-prose"),
            new("prosePolicy", "with_skill", "codex-prose-blocked-by-policy"),
            new("policyBlocked", "with_skill", "codex-policy-blocked"),
            new("baselinePolicyBlocked", "without_skill", "codex-policy-blocked"),
            new("stderrPolicyRejected", "with_skill", "codex-stderr-runtime-policy-rejected"),
            new("stderrPolicyRejectedBaseline", "without_skill", "codex-stderr-runtime-policy-rejected"),
            new("stderrIsolationDenial", "with_skill", "codex-stderr-isolation-denial"),
            new("stderrBarePolicy", "with_skill", "codex-stderr-bare-blocked-by-policy"),
            new("threadReadUnavailable", "with_skill", "codex-thread-read-unavailable"),
            new("reroute", "with_skill", "codex-reroute"),
            new("ambientInstruction", "with_skill", "codex-ambient-instruction"),
            new("normal", "with_skill", "codex-no-scenario"),
        ];

        using var scope = new Scope(tools, Auth.Subscription);
        // The scenarios share no mutable state, so they run concurrently, bounded by the shared worker budget.
        using var gate = new SemaphoreSlim(ResourceBudget.HostWorkers);
        var runs = scenarios.ToDictionary(s => s.Name, s => scope.CreateRun(s.Name, s.Configuration, s.Marker));
        var executed = await Task.WhenAll(scenarios.Select(async s =>
        {
            await gate.WaitAsync(TestContext.Current.CancellationToken);
            try
            {
                return (s.Name, Result: await scope.RunAsync("execute", runs[s.Name]));
            }
            finally
            {
                gate.Release();
            }
        }));
        var r = executed.ToDictionary(e => e.Name, e => e.Result);
        static JsonNode Failure(JsonObject result) => result["exit"]!["failure"]!;
        static List<string> NativeFailures(JsonObject result) => Items(result["evidence"]!["native_worker_evidence_failures"]).Select(Text).ToList();
        static string Exclusion(JsonObject result) => Text(result["isolation"]!["capabilities"]!["ambient_candidate_skill_exclusion"]);
        static string Behavior(JsonObject result) => Text(result["evidence"]!["behavioral_capability"]!["status"]);

        Assert.Equal("completed", Text(r["candidateAbsent"]["status"]));
        Assert.Equal("absent", Text(r["candidateAbsent"]["evidence"]!["native_skill_isolation"]!["candidate_state"]));
        Assert.Equal(0, EvalPaths.ReadInt(r["candidateAbsent"]["evidence"]!["native_skill_isolation"]!["candidate_matches_count"]));
        Assert.Equal("supported", Exclusion(r["candidateAbsent"]));

        Assert.Equal("incompatible", Text(r["candidateEnabled"]["status"]));
        Assert.Equal("native_candidate_skill_still_enabled", Text(Failure(r["candidateEnabled"])["code"]));
        Assert.Equal("unsupported", Exclusion(r["candidateEnabled"]));
        Assert.Equal("enabled", Text(r["candidateEnabled"]["evidence"]!["native_skill_isolation"]!["candidate_state"]));
        Assert.Empty(Items(r["candidateEnabled"]["evidence"]!["app_server"]!["turn_starts"]));
        var closed = ReadLog(runs["candidateEnabled"]).Last(l => l.ContainsKey("rpc_methods"));
        Assert.Equal("initialize,initialized,skills/list", string.Join(",", Items(closed["rpc_methods"]).Select(Text)));

        Assert.Equal("incompatible", Text(r["newAmbient"]["status"]));
        Assert.Equal("new_enabled_ambient_native_skill", Text(Failure(r["newAmbient"])["code"]));
        Assert.Single(Items(r["newAmbient"]["evidence"]!["native_skill_isolation"]!["newly_enabled_ambient_skills"]), s => Text(s!["name"]) == "c");
        Assert.Empty(Items(r["newAmbient"]["evidence"]!["app_server"]!["turn_starts"]));

        var ambientAccess = r["ambientAccess"];
        Assert.Equal("incompatible", Text(ambientAccess["status"]));
        Assert.Equal("ambient_skill_access_detected", Text(Failure(ambientAccess)["code"]));
        Assert.Equal("unsupported", Exclusion(ambientAccess));
        var ambientIsolation = ambientAccess["evidence"]!["native_skill_isolation"]!;
        Assert.Contains(AmbientSkill("candidate"), Items(ambientIsolation["ambient_skill_paths_observed"]).Select(Text));
        Assert.Contains(Items(ambientIsolation["ambient_skill_accesses_detected"]), a => Text(a!["command"]).Contains(AmbientSkill("candidate"), StringComparison.Ordinal));

        // The strong-name override eval names one relative destination; independently allocated projections keep it arm-local.
        var evals = EvalPaths.ReadJsonNode(Skills.SkillScript.Path("skills/dotnet-strong-name-signing/evals/evals.json"));
        var request = Text(Items(evals["evals"]).Single(e => EvalPaths.ReadInt(e!["id"]) == 2)!["prompt"]);
        var directory = System.Text.RegularExpressions.Regex.Match(request, @"in the relative directory (?<directory>[^ ]+) under this repository\.$", System.Text.RegularExpressions.RegexOptions.None, TimeSpan.FromSeconds(2));
        Assert.True(directory.Success, "the strong-name eval keeps an explicit relative directory override");
        var overridePath = Path.Combine(directory.Groups["directory"].Value, "signing-key.snk");
        Assert.False(Path.IsPathRooted(overridePath));
        var destinations = new[] { r["normal"], ambientAccess }.Select(result =>
        {
            var cwd = Text(result["evidence"]!["execution_paths"]!["physical_working_directory"]);
            var destination = Path.GetFullPath(Path.Combine(cwd, overridePath));
            Assert.True(EvalPaths.IsPathInside(cwd, destination));
            return destination;
        }).ToList();
        Assert.NotEqual(destinations[0], destinations[1]);

        Assert.Equal("incompatible", Text(r["runtimeUnavailable"]["status"]));
        Assert.Equal("runtime_ambient_skill_access_observation_unavailable", Text(Failure(r["runtimeUnavailable"])["code"]));
        Assert.Equal("unavailable", Text(r["runtimeUnavailable"]["evidence"]!["native_skill_isolation"]!["runtime_access_observation"]));
        Assert.Equal("unsupported", Exclusion(r["runtimeUnavailable"]));

        Assert.Equal("completed", Text(r["stagedAccess"]["status"]));
        Assert.Empty(Items(r["stagedAccess"]["evidence"]!["native_skill_isolation"]!["ambient_skill_accesses_detected"]));
        Assert.Equal("completed", Text(r["ambientProse"]["status"]));
        Assert.Empty(Items(r["ambientProse"]["evidence"]!["native_skill_isolation"]!["ambient_skill_accesses_detected"]));

        Assert.Equal("completed", Text(r["prosePolicy"]["status"]));
        Assert.Contains("blocked by policy", Text(r["prosePolicy"]["final_response"]!["text"]), StringComparison.Ordinal);
        Assert.Equal("no_structured_policy_rejection_observed", Behavior(r["prosePolicy"]));
        Assert.Empty(Items(r["prosePolicy"]["evidence"]!["behavioral_capability"]!["failures"]));

        var blocked = r["policyBlocked"];
        Assert.Equal("incompatible", Text(blocked["status"]));
        Assert.Equal("harness_operational_permission_incompatible", Text(Failure(blocked)["code"]));
        Assert.Equal("rejected_by_effective_runtime_policy", Behavior(blocked));
        Assert.Equal("structured item.completed tool result", Text(blocked["evidence"]!["behavioral_capability"]!["authoritative_signal"]));
        Assert.Equal("readOnly", Text(blocked["evidence"]!["app_server"]!["thread_start"]!["observed_sandbox"]!["type"]));
        Assert.Equal("dangerFullAccess", Text(blocked["evidence"]!["app_server"]!["turn_start"]!["requested_sandbox_policy"]!["type"]));
        Assert.Equal("full", Text(blocked["evidence"]!["behavioral_capability"]!["requested_operational_permission"]));
        Assert.Contains(Items(blocked["evidence"]!["behavioral_capability"]!["failures"]), f => Text(f!["code"]) == "workspace_operation_blocked_by_policy");
        Assert.Single(NativeFailures(blocked), f => f == "workspace_operation_blocked_by_policy");
        Assert.DoesNotContain("ambient_candidate_skill_exclusion_unverified", NativeFailures(blocked));
        Assert.Equal("unsupported", Text(blocked["isolation"]!["level"]));
        Assert.Equal("unsupported", Text(blocked["isolation"]!["capabilities"]!["delegated_worker_full_capability"]));

        foreach (var baseline in new[] { r["baselinePolicyBlocked"], r["stderrPolicyRejectedBaseline"] })
        {
            Assert.Equal("incompatible", Text(baseline["status"]));
            Assert.DoesNotContain("ambient_candidate_skill_exclusion_unverified", NativeFailures(baseline));
            Assert.Equal("supported", Exclusion(baseline));
            Assert.Equal("rejected_by_effective_runtime_policy", Behavior(baseline));
        }

        var stderrRejected = r["stderrPolicyRejected"];
        Assert.Equal("incompatible", Text(stderrRejected["status"]));
        Assert.Equal("harness_operational_permission_incompatible", Text(Failure(stderrRejected)["code"]));
        Assert.Equal("rejected_by_effective_runtime_policy", Behavior(stderrRejected));
        Assert.Equal("codex_runtime_stderr", Text(stderrRejected["evidence"]!["behavioral_capability"]!["authoritative_signal"]));
        var stderrFailures = Items(stderrRejected["evidence"]!["behavioral_capability"]!["failures"]).ToList();
        Assert.Contains(stderrFailures, f => Text(f!["signal"]) == "runtime_stderr");
        Assert.DoesNotContain(stderrFailures, f => Text(f!["signal"]) == "structured_tool_result");
        Assert.Single(NativeFailures(stderrRejected), f => f == "workspace_operation_blocked_by_policy");
        Assert.DoesNotMatch("Get-Location|Get-ChildItem|git rev-parse", Text(Failure(stderrRejected)["message"]));

        Assert.Equal("completed", Text(r["stderrIsolationDenial"]["status"]));
        Assert.Equal("no_structured_policy_rejection_observed", Behavior(r["stderrIsolationDenial"]));
        Assert.Contains(Items(r["stderrIsolationDenial"]["evidence"]!["commands"]), c => Text(c!["status"]) == "completed");
        Assert.Equal("completed", Text(r["stderrBarePolicy"]["status"]));
        Assert.Equal("no_structured_policy_rejection_observed", Behavior(r["stderrBarePolicy"]));

        Assert.Equal("completed", Text(r["threadReadUnavailable"]["status"]));
        Assert.Equal("unavailable_optional", Text(r["threadReadUnavailable"]["evidence"]!["app_server"]!["thread_read"]!["observation"]));
        Assert.DoesNotContain("thread_read_metadata", NativeFailures(r["threadReadUnavailable"]));

        Assert.Equal("incompatible", Text(r["reroute"]["status"]));
        Assert.Single(NativeFailures(r["reroute"]), f => f == "model_rerouted");
        Assert.Contains("model_rerouted", Text(Failure(r["reroute"])["message"]), StringComparison.Ordinal);

        var instruction = r["ambientInstruction"];
        Assert.Equal("incompatible", Text(instruction["status"]));
        Assert.Single(NativeFailures(instruction), f => f == "unexpected_instruction_sources");
        Assert.Single(NativeFailures(instruction), f => f == "ambient_candidate_skill_exclusion_unverified");
        Assert.Equal("unsupported", Exclusion(instruction));
        Assert.Contains("unexpected_instruction_sources", Text(Failure(instruction)["message"]), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(Auth.ApiKey, "runner-process")]
    [InlineData(Auth.Subscription, "codex-command-exec")]
    public async Task Preflight_ShouldVerifyDeclaredReadinessWithoutStartingATurn(Auth auth, string transport)
    {
        // The declared dotnet prerequisite is a fixture, and the runner points DOTNET_ROOT at it; only a launcher that names
        // the real host, as the npm layout does, starts the .NET fake. A real codex binary is not a .NET apphost.
        using var scope = new Scope(tools, auth, npmLauncher: true);
        ReadinessFixtures.AddExecutables(scope.Bin);
        var arms = new[] { "with_skill", "without_skill" }.Select(mode =>
        {
            var run = scope.CreateRun("readiness", mode, "readiness-fixture");
            return ReadinessFixtures.Create(run, 139);
        }).ToList();

        await ReadinessFixtures.AssertPreflightsAsync(arms, path => scope.RunAsync("preflight", path), transport);
        Assert.All(arms, arm => Assert.DoesNotContain(ReadHomeLog(arm.Run), l => l.ContainsKey("turn_params") || l["stdin_received"]?.GetValue<bool>() == true));
    }

    [Fact]
    public async Task Preflight_ShouldRunAnNpmLauncherThroughItsPowerShellSibling()
    {
        // npm installs codex, codex.cmd and codex.ps1 side by side. The quoted skills.config selectors cannot pass through
        // cmd.exe, so the runner must choose codex.ps1 as PowerShell's command precedence does; this codex.cmd refuses.
        using var scope = new Scope(tools, Auth.ApiKey, npmLauncher: true);
        var run = scope.CreateRun("npm-launcher", "with_skill");

        var preflight = await scope.RunAsync("preflight", run);

        Assert.True(Text(preflight["status"]) == "compatible", $"npm launcher preflight: {preflight["reasons"]?.ToJsonString()}");
        Assert.Equal(Version, Text(preflight["harness"]!["version"]));
        var expected = OperatingSystem.IsWindows() ? Path.Combine(scope.Bin, "codex.ps1") : Path.Combine(scope.Bin, "codex");
        Assert.Contains(Checks(preflight), c => Text(c["name"]) == "harness_executable" && Text(c["detail"]) == expected);
    }

    [Fact]
    public async Task Execute_ShouldReportAppServerLivenessWithoutEchoingProtocolContent()
    {
        using var scope = new Scope(tools, Auth.Subscription);
        var run = scope.CreateRun("observability", "without_skill", "codex-observability");

        var outcome = await scope.RunWithProgressAsync("execute", run, scope.Profile, heartbeatSeconds: 0.15);

        Assert.Equal(0, outcome.ExitCode);
        var stdout = outcome.Stdout.Trim();
        Assert.True(stdout.StartsWith('{') && stdout.EndsWith('}'), "stdout stays one terminal JSON object");
        Assert.DoesNotContain(RunnerProgress.Sentinel, stdout, StringComparison.Ordinal);
        Assert.DoesNotMatch("(?m)^\\[codex\\]", stdout);
        var result = JsonNode.Parse(stdout)!.AsObject();
        Assert.Equal("completed", Text(result["status"]));
        Assert.Equal("OBSERVABILITY_MODEL_CONTENT_CANARY", Text(result["final_response"]!["text"]));
        var raw = File.ReadAllText(Path.Combine(run.Root, "evidence", "codex-app-server-events.jsonl"));
        Assert.Contains("OBSERVABILITY_MODEL_CONTENT_CANARY", raw, StringComparison.Ordinal);
        Assert.Contains("OBSERVABILITY_PROTOCOL_OUTPUT_CANARY", raw, StringComparison.Ordinal);
        Assert.DoesNotContain("OBSERVABILITY_MODEL_CONTENT_CANARY", outcome.Stderr, StringComparison.Ordinal);
        Assert.DoesNotContain("OBSERVABILITY_PROTOCOL_OUTPUT_CANARY", outcome.Stderr, StringComparison.Ordinal);

        var events = AppServerProgress(outcome.Stderr);
        Assert.True(events.Count >= 6, $"the transport reports its progress ({events.Count} events)");
        var first = events.FindIndex(e => Long(e, "stdoutEvents") > 0);
        Assert.True(first > 0, "a heartbeat precedes the first protocol message");
        Assert.Contains(events.Take(first), e => Text(e["state"]) == "running" && Long(e, "stdoutEvents") == 0 && Long(e, "stdoutBytes") == 0
            && e["lastActivitySeconds"] is null && string.IsNullOrWhiteSpace(Text(e["detail"])));
        Assert.True(Long(events[first], "stdoutBytes") > 0 && events[first]["lastActivitySeconds"] is not null, "the first protocol heartbeat carries counters and activity age");

        // Any quiet stretch after the first protocol message qualifies: timer ticks slip under load, so the heartbeat that
        // first observes traffic may land between two back-to-back responses.
        var quiet = events.Skip(first).Where(e => Long(e, "stdoutEvents") > 0 && e["lastActivitySeconds"] is not null)
            .GroupBy(e => (Long(e, "stdoutEvents"), Long(e, "stdoutBytes"))).FirstOrDefault(g => g.Count() >= 2);
        Assert.NotNull(quiet);
        var ages = quiet.Select(e => e["lastActivitySeconds"]!.GetValue<double>()).ToList();
        Assert.True(ages.Max() > ages.Min(), "lastActivitySeconds ages while the transport is quiet");
        var next = events.FirstOrDefault(e => Long(e, "stdoutEvents") > quiet.Key.Item1 && Long(e, "stdoutBytes") > quiet.Key.Item2 && e["lastActivitySeconds"] is not null);
        Assert.NotNull(next);
        Assert.True(next["lastActivitySeconds"]!.GetValue<double>() < ages.Max(), "fresh protocol traffic resets the activity age");
    }

    [Fact]
    public async Task Execute_ShouldEndAQuietModelTurnAtItsDeadline()
    {
        using var scope = new Scope(tools, Auth.Subscription);
        var run = scope.CreateRun("observability-timeout", "without_skill", "codex-observability");
        File.WriteAllText(Path.Combine(run.Root, "home", "codex-observability-timeout"), "fixture", Utf8);

        var outcome = await scope.RunWithProgressAsync("execute", run, scope.WriteProfile("timeout-profile.json", timeoutSeconds: 2), heartbeatSeconds: 0.15);

        Assert.Equal(0, outcome.ExitCode);
        var result = JsonNode.Parse(outcome.Stdout)!.AsObject();
        Assert.Equal("incompatible", Text(result["status"]));
        Assert.Equal("native_evidence_incompatible", Text(result["exit"]!["failure"]!["code"]));
        Assert.Matches("model turn deadline expired at", Text(result["exit"]!["failure"]!["message"]));
        var events = AppServerProgress(outcome.Stderr);
        Assert.True(events.Count(e => Long(e, "stdoutEvents") == 3 && e["timeoutRemainingSeconds"]!.GetValue<double>() <= 2) >= 2,
            "the quiet model turn stays observable after startup without inventing activity");
    }

    private static long Long(JsonObject node, string name) => node[name] is JsonValue value ? value.GetValue<long>() : 0;

    private static List<JsonObject> AppServerProgress(string stderr) => stderr.Split('\n')
        .Select(line => line.Trim())
        .Where(line => line.StartsWith(RunnerProgress.Sentinel, StringComparison.Ordinal))
        .Select(line => JsonNode.Parse(line[RunnerProgress.Sentinel.Length..].Trim()) as JsonObject)
        .Where(e => e is not null && Text(e["phase"]) == "codex-app-server")
        .ToList()!;

    /// <summary>The launcher layout npm writes. Only the PowerShell sibling starts the fake; the batch file refuses.</summary>
    private static void WriteNpmLauncher(string bin)
    {
        FakeHarness.WriteShim(bin, "codex", FakeCodex);
        if (!OperatingSystem.IsWindows()) return;
        File.WriteAllText(Path.Combine(bin, "codex.cmd"), "@echo cmd.exe cannot carry quoted arguments safely 1>&2\r\n@exit /b 86\r\n", Encoding.ASCII);
        File.WriteAllText(Path.Combine(bin, "codex.ps1"), $"""
            [Console]::InputEncoding = [Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
            & '{DotnetHost.Resolve()}' '{FakeCodex}' @args
            exit $LASTEXITCODE

            """, Utf8);
    }

    private static IEnumerable<JsonNode> Checks(JsonObject preflight) => Items(preflight["checks"]).OfType<JsonNode>();

    private static string LogPath(TestRun run) => Path.Combine(run.Repo, "codex-fake-cli-log.jsonl");

    private static List<JsonObject> ReadLog(TestRun run) =>
        File.ReadAllLines(LogPath(run)).Where(l => l.Length > 0).Select(l => JsonNode.Parse(l)!.AsObject()).ToList();

    private static List<JsonObject> ReadHomeLog(TestRun run)
    {
        var path = Path.Combine(run.Root, "home", "codex-fake-cli-log.jsonl");
        return File.Exists(path) ? File.ReadAllLines(path).Where(l => l.Length > 0).Select(l => JsonNode.Parse(l)!.AsObject()).ToList() : [];
    }

    public enum Auth
    {
        /// <summary>A provider API key is exported: the runner uses <c>codex exec</c>.</summary>
        ApiKey,

        /// <summary>Only a subscription <c>auth.json</c> exists: the runner uses the stdio app-server.</summary>
        Subscription,
    }

    /// <summary>
    /// One isolated harness: a fake <c>codex</c> first on PATH, credential and unrelated canaries in the parent environment,
    /// and for subscription auth a host <c>CODEX_HOME</c> whose ambient content the runner must never copy.
    /// </summary>
    private sealed class Scope : IDisposable
    {
        private readonly TempDirectory _root = new();
        private readonly RunnerToolsFixture _tools;
        private readonly Dictionary<string, string> _environment;

        public Scope(RunnerToolsFixture tools, Auth auth, bool npmLauncher = false)
        {
            _tools = tools;
            Bin = Path.Combine(_root.Path, "bin");
            Iteration = Directory.CreateDirectory(Path.Combine(_root.Path, "iteration-1")).FullName;
            SubscriptionHome = Directory.CreateDirectory(Path.Combine(_root.Path, "codex-file-auth")).FullName;
            // A cmd.exe shim cannot carry the quoted -c selectors, so Windows starts the fake through its apphost as a
            // standalone install does; the npm launcher layout (codex.cmd beside codex.ps1) is the opt-in alternative.
            var launcher = Bin;
            if (npmLauncher) WriteNpmLauncher(Bin);
            else if (OperatingSystem.IsWindows()) launcher = Path.GetDirectoryName(FakeCodex)!;
            else FakeHarness.WriteShim(Bin, "codex", FakeCodex);
            Profile = Path.Combine(Iteration, "execution-profile.json");
            EvalPaths.WriteJsonFile(Profile, new JsonObject
            {
                ["schema"] = EvalSchemas.ExecutionProfile,
                ["runner"] = "codex",
                ["model"] = Model,
                ["reasoning_effort"] = "medium",
                ["configuration_profile"] = "isolated-default",
                ["tool_profile"] = "default",
                ["timeout_seconds"] = 30,
                ["concurrency"] = 1,
            });
            TestRun.AuthorizeProfile(Profile);
            if (auth == Auth.Subscription)
            {
                File.WriteAllText(Path.Combine(SubscriptionHome, "auth.json"), """{"canary":"not-logged"}""", Utf8);
                File.WriteAllText(Path.Combine(SubscriptionHome, "config.toml"), "model = \"ambient-not-used\"", Utf8);
                foreach (var name in new[] { "skills", "agents", "sessions", "memories", "plugins", "mcp" }) Directory.CreateDirectory(Path.Combine(SubscriptionHome, name));
                File.WriteAllText(Path.Combine(SubscriptionHome, "skills", "ambient.md"), "ambient skill must not be copied", Utf8);
                File.WriteAllText(Path.Combine(SubscriptionHome, "agents", "ambient.md"), "ambient agent must not be copied", Utf8);
                File.WriteAllText(Path.Combine(SubscriptionHome, "mcp.json"), """{"ambient":true}""", Utf8);
                File.WriteAllText(Path.Combine(SubscriptionHome, "AGENTS.md"), "ambient instructions must not be copied", Utf8);
            }

            _environment = new Dictionary<string, string>
            {
                ["PATH"] = launcher + Path.PathSeparator + Bin + Path.PathSeparator + FakeHarness.HostPathWithoutSandbox(),
                ["OPENAI_API_KEY"] = auth == Auth.ApiKey ? "recorded-canary-not-logged" : string.Empty,
                ["CODEX_HOME"] = SubscriptionHome,
                ["AGENTIC_GLOBAL_SECRET"] = "recorded-unrelated-canary-not-logged",
                ["OPENCODE_DISABLE_PROJECT_CONFIG"] = "1",
            };
        }

        public string Bin { get; }

        public string Iteration { get; }

        public string SubscriptionHome { get; }

        public string Profile { get; }

        /// <summary>A prepared arm whose home holds <paramref name="marker"/> and the exact prompt hash the fake must receive.</summary>
        public TestRun CreateRun(string evalName, string configuration, string? marker = null)
        {
            var run = TestRun.Create(Iteration, evalName, configuration);
            var home = Path.Combine(run.Root, "home");
            File.WriteAllText(Path.Combine(home, "expected-prompt-sha256.txt"), EvalPaths.FileSha256Hex(Path.Combine(run.Root, "prompt.md")), Utf8);
            if (marker is not null) File.WriteAllText(Path.Combine(home, marker), "fixture", Utf8);
            return run;
        }

        public Task<JsonObject> RunAsync(string command, TestRun? run = null) =>
            _tools.RunAsync("codex", command, run?.Path, run is null ? null : Profile, _environment, _root.Path);

        public Task<JsonObject> RunAsync(string command, string runPath) =>
            _tools.RunAsync("codex", command, runPath, Profile, _environment, _root.Path);

        /// <summary>Runs with operator progress relayed at <paramref name="heartbeatSeconds"/>, keeping stdout and stderr as written.</summary>
        public Task<SkillScriptResult> RunWithProgressAsync(string command, TestRun run, string profile, double heartbeatSeconds)
        {
            var environment = new Dictionary<string, string>(_environment)
            {
                ["AGENTIC_RUNNER_PROGRESS"] = "1",
                ["AGENTIC_RUNNER_HEARTBEAT_SECONDS"] = heartbeatSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture),
            };
            return _tools.RunProcessAsync("codex", command, run.Path, profile, environment, _root.Path);
        }

        public string WriteProfile(string name, int timeoutSeconds)
        {
            var path = Path.Combine(Iteration, name);
            var profile = EvalPaths.ReadJsonNode(Profile).AsObject();
            profile["timeout_seconds"] = timeoutSeconds;
            EvalPaths.WriteJsonFile(path, profile);
            return path;
        }

        public void Dispose() => _root.Dispose();
    }
}
