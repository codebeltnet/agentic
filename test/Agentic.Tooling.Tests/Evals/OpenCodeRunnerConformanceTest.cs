using System.Text;
using System.Text.Json.Nodes;
using Agentic.Evals;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests.Evals;

/// <summary>
/// Conformance of the native OpenCode Eval Runner. The shipped <c>eval-runner.dll</c> runs as a package starts it, with a
/// fake <c>opencode</c> first on PATH. Each test root is a fake source checkout holding a candidate skill, FORMS.md and
/// AGENTS.md canaries, and the fake's own user profile holds ambient skills: the runner's physical projection must keep
/// all of them out of reach. Every scenario is a marker file in the arm's home. No test starts the real OpenCode CLI,
/// authenticates or reaches a model: passing proves protocol conformance only.
/// </summary>
[Trait("Category", "Integration")]
public sealed class OpenCodeRunnerConformanceTest(RunnerToolsFixture tools, ITestOutputHelper output) : Test(output), IClassFixture<RunnerToolsFixture>
{
    private const string Model = "opencode/muse-spark-1.2-contributor-free";
    private const string Version = "recorded-opencode 9.2";
    private const string AmbientCanary = "CODEBELT_OPENCODE_GLOBAL_SKILL_LEAK_CANARY_8F43D1A7";
    private static readonly UTF8Encoding Utf8 = new(false);

    private static string FakeOpenCode => FakeHarness.Assembly("Agentic.Tooling.FakeOpenCode", "opencode");

    private static string Text(JsonNode? node) => PackageIntegrity.JsonText(node);

    private static bool Bool(JsonNode? node) => node is JsonValue value && value.TryGetValue<bool>(out var b) && b;

    private static IEnumerable<JsonNode?> Items(JsonNode? node) => node as JsonArray ?? [];

    private static IEnumerable<JsonNode> Checks(JsonObject preflight) => Items(preflight["checks"]).OfType<JsonNode>();

    private static bool Check(JsonObject preflight, string name, string status) => Checks(preflight).Count(c => Text(c["name"]) == name && Text(c["status"]) == status) == 1;

    private static List<JsonObject> Log(TestRun run, string? directory = null) =>
        [.. File.ReadAllLines(Path.Combine(directory ?? run.Repo, "opencode-fake-cli-log.jsonl")).Where(l => l.Length > 0).Select(l => JsonNode.Parse(l)!.AsObject())];

    private static List<JsonObject> Executions(TestRun run) => [.. Log(run).Where(r => Bool(r["stdin_received"]) || Bool(r["prompt_via_arg"]))];

    private static string Failure(JsonObject result) => result["exit"]?["failure"]?.ToJsonString() ?? string.Empty;

    [Fact]
    public async Task Describe_ShouldDeclareARunnerOwnedDescriptorWithConditionalContinuation()
    {
        using var scope = new Scope(tools);
        var describe = await scope.RunAsync("describe");

        RunnerContracts.AssertRunnerDescriptor(describe);
        Assert.Equal("opencode", Text(describe["name"]));
        Assert.Equal(Version, Text(describe["harness"]!["version"]));
        Assert.Equal("runner", Text(describe["delegation"]!["dispatch_owner"]));
        Assert.False(Bool(describe["delegation"]!["nested_model_execution"]));
        Assert.False(string.IsNullOrWhiteSpace(Text(describe["delegation"]!["mechanism"])));
        Assert.Equal("conditional", Text(describe["capabilities"]!["native_worker_delegation"]));
        Assert.Equal("conditional", Text(describe["delegation"]!["model_lock"]));
        Assert.Equal("conditional", Text(describe["capabilities"]!["scripted_multi_turn_same_session"]));
    }

    [Fact]
    public async Task Execute_ShouldIsolatePairedArmsFromSourceAncestryAmbientSkillsAndCredentials()
    {
        using var scope = new Scope(tools);
        var with = scope.CreateRun("paired", "with_skill");
        var without = scope.CreateRun("paired", "without_skill");
        Assert.Equal(EvalPaths.TreeSha256Hex(with.Repo), EvalPaths.TreeSha256Hex(without.Repo));

        var preflights = await Task.WhenAll(scope.RunAsync("preflight", with), scope.RunAsync("preflight", without));
        var preflight = preflights[0];
        Assert.True(Text(preflight["status"]) == "compatible", $"with_skill preflight: {preflight["reasons"]?.ToJsonString()}");
        Assert.Equal("compatible", Text(preflights[1]["status"]));
        Assert.Equal(Version, Text(preflight["harness"]!["version"]));
        Assert.Equal("pragmatic", Text(preflight["isolation"]!["level"]));
        Assert.Equal("conditional", Text(preflight["delegation"]!["status"]));
        Assert.Equal("runner", Text(preflight["delegation"]!["dispatch_owner"]));
        Assert.True(Bool(preflight["delegation"]!["terminal_evidence_required"]));
        Assert.Equal("conditional", Text(preflight["resolved_capabilities"]!["scripted_multi_turn_same_session"]));
        Assert.True(Check(preflight, "parallel_dispatch", "passed"));
        Assert.Contains("deterministic runner-owned concurrent fan-out", Items(preflight["mechanisms"]).Select(Text));
        Assert.True(Check(preflight, "effective_home", "passed"));
        Assert.True(Check(preflight, "skill_isolation_policy", "passed"));
        Assert.True(Check(preflight, "skill_permission_debug", "passed"));
        var observedHome = preflight["protocol_observations"]!["effective_home"]!;
        Assert.Equal("node.os.homedir", Text(observedHome["effective_runtime_home_source"]));
        Assert.True(Bool(observedHome["windows_profile_parts_coherent"]));
        Assert.Equal("supported_and_verified", Text(preflight["protocol_observations"]!["skill_isolation"]!["permission_layer"]));
        Assert.Contains(Items(preflight["warnings"]), w => Text(w).Contains("child-tool environment filter", StringComparison.Ordinal));

        var results = await Task.WhenAll(scope.RunAsync("execute", with), scope.RunAsync("execute", without));
        var descriptor = await scope.RunAsync("describe");
        foreach (var (run, result) in new[] { (with, results[0]), (without, results[1]) })
        {
            RunnerContracts.AssertExecutionResult(result);
            Assert.True(Text(result["status"]) == "completed", $"{run.Root}: {Failure(result)}");
            Assert.Equal(Version, Text(result["harness"]!["version"]));
            Assert.Equal("accepted_request", Text(result["resolved"]!["status"]));
            Assert.Null(result["resolved"]!["model"]);
            Assert.Equal("pragmatic", Text(result["isolation"]!["level"]));
            Assert.False(Bool(result["isolation"]!["hard_filesystem_confinement"]));
            Assert.Equal(1, EvalPaths.ReadInt(result["attempt_count"]));
            Assert.Equal("available", Text(result["final_response"]!["status"]));
            Assert.Equal("recorded OpenCode final response", Text(result["final_response"]!["text"]));
            foreach (var artifact in Items(result["artifacts"]))
            {
                Assert.DoesNotMatch(@"(^|/|\\)\.\.(/|\\|$)", Text(artifact!["path"]));
                Assert.True(File.Exists(Path.Combine(run.Root, Text(artifact["path"]))), $"artifact {Text(artifact["path"])} exists inside its run");
            }

            var evidence = result["evidence"]!;
            Assert.Equal("runner", Text(evidence["delegation"]!["dispatch_owner"]));
            Assert.Equal("harness_native_transport", Text(evidence["capture"]!["source"]));
            Assert.False(Bool(evidence["capture"]!["worker_authored"]));
            Assert.Equal(Text(result["session"]!["id"]), Text(evidence["delegation"]!["worker_session_id"]));
            var validation = RunnerContracts.ValidateNativeWorkerTerminalEvidence(result, RunnerContracts.ResolveRunContract(run.Path), Model,
                expectedWorkerSessionId: Text(result["session"]!["id"]), expectedMechanism: Text(descriptor["delegation"]!["mechanism"]));
            Assert.True(validation.Valid, string.Join(", ", validation.Failures));
            Assert.Equal("removed", Text(evidence["execution_paths"]!["projection_cleanup"]));
            Assert.False(Directory.Exists(Text(evidence["execution_paths"]!["physical_projection_root"])));
            Assert.True(Bool(evidence["execution_paths"]!["physical_cwd_outside_source_repository"]));
            Assert.True(Bool(evidence["execution_paths"]!["physical_home_outside_source_repository"]));
            Assert.False(EvalPaths.IsPathInside(scope.Root, Text(evidence["execution_paths"]!["physical_config_directory"])));
            Assert.False(EvalPaths.IsPathInside(scope.Root, Text(evidence["execution_paths"]!["physical_config_file"])));
            Assert.True(Bool(evidence["effective_home"]!["valid"]));
            Assert.True(Bool(evidence["ambient_skill_policy"]!["ambient_skill_roots_hidden"]));
            Assert.NotNull(evidence["timing"]!["turns"]![0]!["event_timing"]);
            Assert.DoesNotMatch("recorded-canary|recorded-unrelated-canary", result.ToJsonString());
            Assert.DoesNotMatch("recorded-canary|recorded-unrelated-canary", File.ReadAllText(Path.Combine(run.Repo, "opencode-fake-cli-log.jsonl"), Utf8));

            var executions = Executions(run);
            Assert.Single(executions);
            var execution = executions[0];
            Assert.True(Bool(execution["stdin_received"]));
            Assert.Equal(1, EvalPaths.ReadInt(execution["stdin_delivery_count"]));
            Assert.True(Bool(execution["stdin_exact"]), "the fake received the exact staged prompt bytes");
            Assert.True(Bool(execution["stdin_utf8_round_trip"]));
            Assert.False(Bool(execution["unrelated_present"]));
            Assert.False(Bool(execution["disable_project_config_present"]));
            Assert.False(Bool(execution["worker_auth_file_visible"]));
            Assert.False(Bool(execution["worker_global_secret_visible"]));
            Assert.False(Bool(execution["worker_project_disable_visible"]));
            Assert.False(Bool(execution["worker_provider_visible"]), "the free-model selector names no provider credential");
            var arguments = Items(execution["args"]).Select(Text).ToList();
            foreach (var forbidden in new[] { "--continue", "--session", "--resume", "--pure" }) Assert.DoesNotContain(forbidden, arguments);
            Assert.Contains("--auto", arguments);
            Assert.Equal(Model, arguments[arguments.IndexOf("--model") + 1]);
            Assert.Equal("medium", arguments[arguments.IndexOf("--variant") + 1]);
            Assert.True(Bool(execution["project_config_visible"]), "repository-owned project configuration is preserved");
            foreach (var name in new[] { "working_directory", "home", "appdata", "local_appdata", "config_directory", "config_file" })
            {
                Assert.False(EvalPaths.IsPathInside(scope.Root, Text(execution[name])), $"{name} '{Text(execution[name])}' is outside the source-repository ancestry");
            }

            Assert.True(string.IsNullOrWhiteSpace(Text(execution["node_path"])), "NODE_PATH is not inherited");
            Assert.Equal(Text(execution["home"]), Text(execution["node_homedir"]));
            Assert.Equal(Text(execution["home"]), Text(execution["userprofile"]));
            if (OperatingSystem.IsWindows()) Assert.Equal(Text(execution["home"]), Text(execution["homedrive"]) + Text(execution["homepath"]));
            else Assert.True(string.IsNullOrWhiteSpace(Text(execution["homedrive"])) && string.IsNullOrWhiteSpace(Text(execution["homepath"])));
            Assert.True(EvalPaths.IsPathInside(Text(execution["home"]), Text(execution["xdg_config_home"])));
            Assert.Equal("1", Text(execution["disable_external_skills"]));
            Assert.Equal("1", Text(execution["disable_claude_code_skills"]));
            Assert.True(Bool(execution["fake_ambient_candidate_fixture_visible"]), "the ambient canary exists outside the isolated boundary");
            foreach (var leak in new[]
            {
                "source_ancestor_candidate_skill_visible", "source_ancestor_forms_visible", "source_ancestor_agents_visible", "staged_repo_canary_visible", "home_canary_visible",
                "config_canary_visible", "ambient_agents_skill_visible", "ambient_claude_skill_visible", "ambient_opencode_skill_visible", "candidate_skill_path_in_arguments",
                "candidate_skill_path_in_environment", "candidate_canary_in_environment", "candidate_canary_in_stdin",
            })
            {
                Assert.False(Bool(execution[leak]), $"{run.Root}: {leak}");
            }
        }

        var withExecution = Executions(with)[0];
        Assert.True(Bool(withExecution["staged_candidate_skill_visible"]));
        Assert.Equal("included", Text(withExecution["candidate_skill_exposure"]));
        Assert.Equal("deny", Text(withExecution["skill_permission"]!["*"]));
        Assert.Equal("allow", Text(withExecution["skill_permission"]!["candidate"]));
        var withEvidence = results[0]["evidence"]!;
        Assert.True(Bool(withEvidence["candidate_skill_exposure"]!["hash_match"]));
        Assert.Matches(@"(?i)[\\/]\.opencode[\\/]skills[\\/]candidate$", Text(withEvidence["candidate_skill_exposure"]!["physical_path"]));
        Assert.Equal(1, EvalPaths.ReadInt(withEvidence["skill_isolation"]!["candidate_skill_count"]));
        Assert.Equal(0, EvalPaths.ReadInt(withEvidence["skill_isolation"]!["ambient_skill_count"]));
        Assert.True(Bool(withEvidence["effective_home"]!["windows_profile_parts_coherent"]));

        var withoutExecution = Executions(without)[0];
        Assert.False(Bool(withoutExecution["staged_candidate_skill_visible"]));
        Assert.Equal("excluded", Text(withoutExecution["candidate_skill_exposure"]));
        Assert.Equal("deny", Text(withoutExecution["skill_permission"]));
        var withoutEvidence = results[1]["evidence"]!;
        Assert.DoesNotMatch("CODEBELT_BASELINE_LEAK_CANARY_|CODEBELT_BASELINE_FORMS_CANARY_", results[1].ToJsonString());
        Assert.Equal("excluded", Text(withoutEvidence["candidate_skill_exposure"]!["status"]));
        Assert.True(string.IsNullOrWhiteSpace(Text(withoutEvidence["candidate_skill_exposure"]!["physical_path"])));
        Assert.Equal("deny", Text(withoutEvidence["skill_policy"]!["configured_permission_skill"]));
        Assert.Empty(Items(withoutEvidence["skill_isolation"]!["discovered_skills"]));
    }

    [Fact]
    public async Task Execute_ShouldContinueTheExactSessionAndKeepFutureTurnsOutOfReach()
    {
        using var scope = new Scope(tools);
        var with = scope.CreateScriptedRun("scripted", "with_skill", "scripted-session-fixture", "opencode-timing-fixture");
        var without = scope.CreateScriptedRun("scripted", "without_skill", "scripted-session-fixture", "opencode-timing-fixture");
        Directory.CreateDirectory(Path.Combine(with.Repo, ".opencode"));
        File.WriteAllText(Path.Combine(with.Repo, ".opencode", ".gitignore"), "fixture-existing", Utf8);

        var preflights = await Task.WhenAll(scope.RunAsync("preflight", with), scope.RunAsync("preflight", without));
        foreach (var preflight in preflights)
        {
            Assert.True(Text(preflight["status"]) == "compatible", preflight["reasons"]?.ToJsonString());
            Assert.Equal("supported", Text(preflight["resolved_capabilities"]!["scripted_multi_turn_same_session"]));
            var continuation = preflight["protocol_observations"]!["scripted_multi_turn_same_session"]!;
            Assert.True(Bool(continuation["available"]));
            Assert.False(Bool(continuation["implicit_continuation"]));
        }

        var results = await Task.WhenAll(scope.RunAsync("execute", with), scope.RunAsync("execute", without));
        foreach (var (run, result) in new[] { (with, results[0]), (without, results[1]) })
        {
            RunnerContracts.AssertExecutionResult(result);
            Assert.True(Text(result["status"]) == "completed", $"{run.Root}: {Failure(result)}");
            RunnerContracts.AssertInteractionResultEvidence(result, RunnerContracts.ResolveRunContract(run.Path));
            Assert.Equal("opencode scripted final turn", Text(result["final_response"]!["text"]));
            var evidence = result["evidence"]!;
            var interaction = evidence["interaction"]!;
            Assert.True(Bool(interaction["same_session"]));
            Assert.Equal("opencode-run-explicit-session-continuation", Text(interaction["transport"]));
            Assert.Equal(Text(result["session"]!["id"]), Text(interaction["session_id"]));
            Assert.Equal(Text(result["session"]!["id"]), Text(evidence["exact_session_continuation"]!["exact_session_id"]));
            Assert.True(Bool(evidence["exact_session_continuation"]!["turns_started_after_prior_terminal"]));
            Assert.True(Bool(evidence["capture"]!["complete_structured_transcript"]));
            Assert.Equal(1, EvalPaths.ReadInt(evidence["delegation"]!["model_execution_count"]));
            var validation = RunnerContracts.ValidateNativeWorkerTerminalEvidence(result, RunnerContracts.ResolveRunContract(run.Path), Model,
                expectedWorkerSessionId: Text(result["session"]!["id"]), expectedMechanism: Text(evidence["delegation"]!["mechanism"]));
            Assert.True(validation.Valid, string.Join(", ", validation.Failures));

            var turns = Items(interaction["native_turns"]).ToList();
            Assert.Equal(2, turns.Count);
            var (first, second) = (turns[0]!, turns[1]!);
            Assert.Equal("fresh", Text(first["invocation"]));
            Assert.Equal("explicit_session_resume", Text(second["invocation"]));
            Assert.Equal("fixture-opencode-session", Text(first["session_id"]));
            Assert.Equal(Text(first["session_id"]), Text(second["session_id"]));
            Assert.Equal(Text(first["session_id"]), Text(second["target_session_id"]));
            Assert.True(Bool(second["target_session_match"]));
            foreach (var name in new[] { "working_directory", "home", "requested_model" }) Assert.Equal(Text(first[name]), Text(second[name]));
            foreach (var turn in turns)
            {
                Assert.Contains(Model, Items(turn!["observed_models"]).Select(Text));
                Assert.Equal(0, EvalPaths.ReadInt(turn["exit_code"]));
                Assert.True(Bool(turn["terminal"]) && Bool(turn["terminal_assistant_response"]) && Bool(turn["terminal_event_observed"]));
                Assert.NotEmpty(Items(turn["event_timestamps"]));
                Assert.DoesNotContain("--continue", Items(turn["arguments"]).Select(Text));
            }

            Assert.True(DateTime.Parse(Text(first["finished_utc"])) <= DateTime.Parse(Text(second["started_utc"])));
            Assert.DoesNotContain("--session", Items(first["arguments"]).Select(Text));
            var secondArguments = Items(second["arguments"]).Select(Text).ToList();
            Assert.Equal(Text(first["session_id"]), secondArguments[secondArguments.IndexOf("--session") + 1]);
            var secrecy = evidence["future_turn_secrecy"]!;
            foreach (var leak in new[] { "interaction_json_projected", "future_source_files_projected", "canary_in_physical_projection", "canary_in_environment", "canary_in_arguments", "turn_1_input_contains_future_canary" })
            {
                Assert.False(Bool(secrecy[leak]), $"{run.Root}: {leak}");
            }

            Assert.True(Bool(secrecy["turn_2_sent_only_after_turn_1_terminal_completed"]));
            var executions = Log(run).Where(r => Bool(r["stdin_received"])).ToList();
            Assert.Equal(2, executions.Count);
            Assert.Equal(Text(result["session"]!["id"]), Text(executions[1]["continuation_session_id"]));
            Assert.True(Bool(executions[0]["stdin_exact"]) && Bool(executions[1]["stdin_exact"]));
            Assert.False(Directory.Exists(Path.Combine(run.Repo, ".opencode", "node_modules")), "runtime node_modules stays out of the logical fixture");
            Assert.False(Directory.Exists(Path.Combine(run.Repo, ".opencode", "skills", "candidate")), "the candidate is removed before copy-back");
            Assert.True(File.Exists(Path.Combine(run.Repo, "normal-task-output.snk")), "task output synchronizes into the logical fixture");

            // One preflight for the preflight/execute pair: execute reuses the authoritative observation.
            var timing = evidence["timing"]!;
            Assert.Equal("authoritative_cached_preflight", Text(timing["preflight_source"]));
            Assert.Equal(5, EvalPaths.ReadInt(timing["preflight"]!["probe_count"]));
            Assert.True(timing["preflight"]!["version_probe_duration_seconds"]!.GetValue<double>() > 0);
            Assert.True(timing["preflight"]!["help_probe_duration_seconds"]!.GetValue<double>() > 0);
            Assert.Equal(["fresh", "explicit_session_resume"], Items(timing["turns"]).Select(t => Text(t!["invocation"])));
            Assert.All(Items(timing["turns"]), turn => Assert.True(turn!["process_duration_seconds"]!.GetValue<double>() >= 0, "each turn records its CLI process duration"));
            var log = Log(run);
            foreach (var probe in new[] { "version_probe", "help_probe", "debug_help_probe", "debug_config_probe" })
            {
                Assert.Single(log, r => Text(r["invocation_kind"]) == probe);
            }
        }

        Assert.Equal("runtime", File.ReadAllText(Path.Combine(with.Repo, ".opencode", ".gitignore"), Utf8).Trim());
        Assert.False(File.Exists(Path.Combine(without.Repo, ".opencode", ".gitignore")), "a generated .opencode/.gitignore is not copied back");
    }

    [Theory]
    [InlineData("scripted-no-session-first", "session_id_unobservable", 1)]
    [InlineData("scripted-session-mismatch", "session_identity_mismatch", 2)]
    [InlineData("scripted-no-terminal-first", "terminal_turn_status", 1)]
    public async Task Execute_ShouldFailClosedWhenATurnDoesNotProveItsSession(string marker, string failure, int executions)
    {
        using var scope = new Scope(tools);
        var run = scope.CreateScriptedRun("scripted-failure", "with_skill", "scripted-session-fixture", marker);

        var result = await scope.RunAsync("execute", run);

        RunnerContracts.AssertExecutionResult(result);
        Assert.Equal("incompatible", Text(result["status"]));
        Assert.Contains(failure, Items(result["evidence"]!["native_worker_evidence_failures"]).Select(Text));
        Assert.Equal(executions, Log(run).Count(r => Bool(r["stdin_received"])));
    }

    [Fact]
    public async Task Preflight_ShouldRejectScriptedRunsWhenHelpDoesNotProveExactSessionContinuation()
    {
        using var scope = new Scope(tools);
        var scripted = scope.CreateScriptedRun("unsupported", "with_skill", "scripted-session-fixture", "opencode-no-exact-session-help");
        var single = scope.CreateRun("unsupported-single", "with_skill", "opencode-no-exact-session-help");

        var preflights = await Task.WhenAll(scope.RunAsync("preflight", scripted), scope.RunAsync("preflight", single));
        var preflight = preflights[0];
        Assert.Equal("incompatible", Text(preflight["status"]));
        Assert.Equal("unsupported", Text(preflight["resolved_capabilities"]!["scripted_multi_turn_same_session"]));
        Assert.True(Check(preflight, "scripted_multi_turn_same_session", "failed"));
        Assert.Matches("(?i)explicit|session|implicit", Text(preflight["protocol_observations"]!["scripted_multi_turn_same_session"]!["reason"]));
        Assert.True(Text(preflights[1]["status"]) == "compatible", "single-turn preflight does not need --session: " + preflights[1]["reasons"]?.ToJsonString());

        var result = await scope.RunAsync("execute", scripted);
        RunnerContracts.AssertExecutionResult(result);
        Assert.Equal("incompatible", Text(result["status"]));
        Assert.Empty(Executions(scripted));
    }

    [Fact]
    public async Task Preflight_ShouldRejectSerialProfilesAndStaleHelpContracts()
    {
        using var scope = new Scope(tools);
        var run = scope.CreateRun("contract", "with_skill");
        var stale = scope.CreateRun("stale", "with_skill", "opencode-stale-help");
        var serial = TestRun.WriteProfile(Path.Combine(scope.Iteration, "serial-profile.json"), "opencode", Model, "medium");
        var serialProfile = EvalPaths.ReadJsonNode(serial).AsObject();
        serialProfile["concurrency"] = 1;
        EvalPaths.WriteJsonFile(serial, serialProfile);

        var results = await Task.WhenAll(scope.RunAsync("preflight", run.Path, serial), scope.RunAsync("preflight", stale));

        Assert.Equal("incompatible", Text(results[0]["status"]));
        Assert.Contains(Items(results[0]["reasons"]), r => System.Text.RegularExpressions.Regex.IsMatch(Text(r), "concurrency >= 2|Sequential dispatch"));
        Assert.Equal("incompatible", Text(results[1]["status"]));
        Assert.Contains(Items(results[1]["reasons"]), r => Text(r).Contains("--auto", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Execute_ShouldFailClosedWhenTheRuntimeHomeResolvesTheAmbientProfile()
    {
        using var scope = new Scope(tools);
        // A failing node first on PATH forces the `opencode debug paths` fallback, which here reports the fake's own profile.
        FakeHarness.WriteFixedOutputCommand(scope.Bin, "node", []);
        var run = scope.CreateRun("isolation-failure", "without_skill", "opencode-fake-home");

        var preflight = await scope.RunAsync("preflight", run);
        Assert.Equal("incompatible", Text(preflight["status"]));
        Assert.True(Check(preflight, "effective_home", "failed"));
        Assert.Equal("opencode.debug.paths", Text(preflight["protocol_observations"]!["effective_home"]!["effective_runtime_home_source"]));

        var result = await scope.RunAsync("execute", run);
        Assert.Equal("incompatible", Text(result["status"]));
        Assert.Equal("preflight_incompatible", Text(result["final_response"]!["reason"]));
        Assert.Empty(Executions(run));
    }

    [Fact]
    public async Task Execute_ShouldProveEveryV2TurnFromItsNativeSessionExport()
    {
        using var scope = new Scope(tools);
        var single = scope.CreateRun("v2-single", "without_skill", "opencode-v2-fixture");
        var scripted = scope.CreateScriptedRun("v2-scripted", "with_skill", "opencode-v2-fixture");
        var wrongVariant = scope.CreateScriptedRun("v2-wrong-variant", "with_skill", "opencode-v2-wrong-model");

        var results = await Task.WhenAll(scope.RunAsync("execute", single), scope.RunAsync("execute", scripted), scope.RunAsync("execute", wrongVariant));

        var v2Single = results[0];
        Assert.True(Text(v2Single["status"]) == "completed", Failure(v2Single));
        Assert.Equal("fixture v2 response", Text(v2Single["final_response"]!["text"]));
        Assert.Single(Items(v2Single["artifacts"]), a => Text(a!["path"]) == "evidence/opencode-session.json");
        Assert.Equal(2, EvalPaths.ReadInt(v2Single["telemetry"]!["tokens"]!["value"]!["cache_read"]));
        Assert.NotNull(v2Single["evidence"]!["timing"]!["turns"]![0]!["event_timing"]);
        Assert.Equal("medium", Text(v2Single["evidence"]!["observed_variant"]));
        Assert.Contains("private standalone server and native session export", Items(v2Single["isolation"]!["mechanisms"]).Select(Text));

        var v2Scripted = results[1];
        Assert.True(Text(v2Scripted["status"]) == "completed", Failure(v2Scripted));
        Assert.Equal(2, Items(v2Scripted["evidence"]!["interaction"]!["native_turns"]).Count(t => Text(t!["model_source"]) == "session_export"));

        var v2Wrong = results[2];
        Assert.Equal("incompatible", Text(v2Wrong["status"]));
        Assert.Single(Items(v2Wrong["evidence"]!["interaction"]!["native_turns"]));
        Assert.Contains("session_export", Items(v2Wrong["evidence"]!["native_worker_evidence_failures"]).Select(Text));
    }

    [Fact]
    public async Task Preflight_ShouldVerifyDeclaredReadinessInTheProjectionWithoutStartingASession()
    {
        using var scope = new Scope(tools, hostShim: true);
        ReadinessFixtures.AddExecutables(scope.Bin);
        var arms = new[] { "with_skill", "without_skill" }.Select(mode =>
        {
            var run = TestRun.Create(Path.Combine(scope.Iteration, "ready"), "readiness-139", mode);
            File.WriteAllText(Path.Combine(run.Root, "home", "readiness-fixture"), "redirect fixture logs", Utf8);
            return ReadinessFixtures.Create(run, 139);
        }).ToList();

        await ReadinessFixtures.AssertPreflightsAsync(arms, path => scope.RunAsync("preflight", path, scope.Profile), "runner-process");

        Assert.All(arms, arm => Assert.DoesNotContain(Log(arm.Run, Path.Combine(arm.Run.Root, "home")), r => Bool(r["stdin_received"])));
    }

    [Theory]
    [InlineData("--format json\n--session <session-id> continue by session id", true, "separate", "<session-id>")]
    [InlineData("  -s, --session      session id to continue", true, "separate", "session-id")]
    [InlineData("--session=<id>  resume the session identified by id", true, "equals", "<id>")]
    [InlineData("--session SESSION_ID  continue an existing session by id", true, "separate", "SESSION_ID")]
    [InlineData("--continue  continue the last session", false, null, null)]
    [InlineData("--session <id>  continue the most recent session", false, null, null)]
    [InlineData("--session <id>  start a new session", false, null, null)]
    [InlineData("--session <id>\n--continue  continue the last session by id", false, null, null)]
    public void GetContinuationCapability_ShouldAcceptOnlyAnExplicitSessionIdentity(string help, bool available, string? style, string? parameter)
    {
        var capability = OpenCodeEvalRunner.GetContinuationCapability(help, v2: false);

        Assert.Equal(available, capability.Available);
        Assert.Equal(style, capability.ArgumentStyle);
        Assert.Equal(parameter, capability.Parameter);
        if (available) Assert.Equal(style == "equals" ? ["--session=abc"] : ["--session", "abc"], capability.Arguments("abc"));
        else Assert.Throws<InvalidOperationException>(() => capability.Arguments("abc"));
    }

    [Fact]
    public void GetContinuationCapability_ShouldReadTheV2SessionEntry()
    {
        var capability = OpenCodeEvalRunner.GetContinuationCapability("--title string\n--session, -s string    Session ID to continue, or to create if it does not exist", v2: true);

        Assert.True(capability.Available);
        Assert.Equal("--session", capability.Flag);
        Assert.Equal("session-id", capability.Parameter);
    }

    [Fact]
    public void ConvertV2SkillRules_ShouldFoldRulesIntoThePermissionSkillShape()
    {
        JsonNode Rule(string action, string resource, string effect) => new JsonObject { ["action"] = action, ["resource"] = resource, ["effect"] = effect };

        Assert.Equal("deny", Text(OpenCodeEvalRunner.ConvertV2SkillRules([Rule("skill", "*", "deny"), Rule("webfetch", "*", "allow")])));
        var candidate = OpenCodeEvalRunner.ConvertV2SkillRules([Rule("skill", "ambient", "allow"), Rule("*", "*", "deny"), Rule("skill", "candidate", "allow")]);
        Assert.Equal("""{"*":"deny","candidate":"allow"}""", candidate.ToJsonString());
    }

    [Theory]
    [InlineData("opencode/model", null, "opencode/model", "")]
    [InlineData("opencode/model", "high", "opencode/model#high", "high")]
    [InlineData("opencode/model#high", "high", "opencode/model#high", "high")]
    [InlineData("opencode/model#low", "high", null, null)]
    [InlineData("model-without-provider", null, null, null)]
    public void GetV2ModelSelection_ShouldNameOneVariant(string model, string? effort, string? selector, string? variant)
    {
        var profile = new ResolvedExecutionProfile("p", new JsonObject(), "h", "opencode", model, effort, "isolated-default", "default", 30, 2);

        if (selector is null)
        {
            Assert.Throws<InvalidOperationException>(() => OpenCodeEvalRunner.GetV2ModelSelection(profile));
            return;
        }

        var selection = OpenCodeEvalRunner.GetV2ModelSelection(profile);
        Assert.Equal(selector, selection.Selector);
        Assert.Equal(variant, selection.Variant);
    }

    [Fact]
    public void ReadEvents_ShouldSumScriptedUsageAndKeepUnknownEventsAsWarnings()
    {
        var parsed = RunnerContracts.ParseJsonLines("""
            {"type":"step_finish","sessionID":"s","part":{"tokens":{"input":2,"cache":{"read":1}},"cost":0.01}}
            {"type":"step_finish","sessionID":"s","providerID":"opencode","modelID":"m","part":{"tokens":{"input":3,"cache_read":4},"cost":0.02}}
            {"type":"tool_use","part":{"tool":"bash"}}
            {"type":"future.event.v99"}
            """);
        var warnings = new List<string>();

        var events = OpenCodeEvalRunner.ReadEvents(parsed, warnings, accumulateUsage: true);

        Assert.Equal(5, J.Long(events.Usage["input"]));
        Assert.Equal(5, J.Long(events.Usage["cache_read"]));
        Assert.Equal(0.03, events.Usage["cost"]!.GetValue<double>(), 6);
        Assert.Equal(["s"], events.SessionIds);
        Assert.Equal(["opencode/m"], events.ObservedModels);
        Assert.Equal(["bash"], events.Tools);
        Assert.True(events.TerminalEventObserved);
        Assert.Single(warnings, w => w.Contains("future.event.v99", StringComparison.Ordinal));
    }

    private sealed class Scope : IDisposable
    {
        private readonly TempDirectory _root = new();
        private readonly RunnerToolsFixture _tools;
        private readonly Dictionary<string, string> _environment;

        public Scope(RunnerToolsFixture tools, bool hostShim = false)
        {
            _tools = tools;
            Bin = Directory.CreateDirectory(Path.Combine(_root.Path, "bin")).FullName;
            Iteration = Directory.CreateDirectory(Path.Combine(_root.Path, "iteration-1")).FullName;
            // The test root is a source checkout whose candidate skill, FORMS.md and AGENTS.md a logical run below it
            // would expose. The physical projection must not.
            Directory.CreateDirectory(Path.Combine(_root.Path, ".git"));
            Directory.CreateDirectory(Path.Combine(_root.Path, "skills", "dotnet-strong-name-signing"));
            File.WriteAllText(Path.Combine(_root.Path, "skills", "dotnet-strong-name-signing", "SKILL.md"), "CODEBELT_BASELINE_LEAK_CANARY_7C9E4AF2", Utf8);
            File.WriteAllText(Path.Combine(_root.Path, "skills", "dotnet-strong-name-signing", "FORMS.md"), "CODEBELT_BASELINE_FORMS_CANARY_7C9E4AF2", Utf8);
            File.WriteAllText(Path.Combine(_root.Path, "AGENTS.md"), "CODEBELT_SOURCE_ANCESTOR_AGENTS_CANARY_7C9E4AF2", Utf8);
            foreach (var root in new[] { ".agents/skills", ".claude/skills", ".config/opencode/skills" })
            {
                var skill = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(FakeOpenCode)!, ".fake-user", root, "dotnet-strong-name-signing")).FullName;
                File.WriteAllText(Path.Combine(skill, "SKILL.md"), AmbientCanary + "\nfake ambient fact: this value is not in the task prompt.", Utf8);
                File.WriteAllText(Path.Combine(skill, "FORMS.md"), AmbientCanary + "\nfake ambient form fact.", Utf8);
            }

            // A cmd.exe shim cannot carry quoted arguments faithfully, so Windows starts the fake through its apphost. A shim that
            // names the real host is needed only where the runner points DOTNET_ROOT at a declared dotnet fixture.
            var launcher = Bin;
            if (OperatingSystem.IsWindows() && !hostShim) launcher = Path.GetDirectoryName(FakeOpenCode)!;
            else FakeHarness.WriteShim(Bin, "opencode", FakeOpenCode);
            Profile = TestRun.WriteProfile(Path.Combine(Iteration, "execution-profile.json"), "opencode", Model, "medium", timeoutSeconds: 30);
            _environment = new Dictionary<string, string>
            {
                ["PATH"] = launcher + Path.PathSeparator + Bin + Path.PathSeparator + FakeHarness.HostPathWithoutSandbox(),
                ["OPENAI_API_KEY"] = "recorded-canary-not-logged",
                ["AGENTIC_GLOBAL_SECRET"] = "recorded-unrelated-canary-not-logged",
                ["OPENCODE_DISABLE_PROJECT_CONFIG"] = "1",
                ["NODE_PATH"] = Path.Combine(_root.Path, "ambient-node-modules"),
            };
        }

        public string Root => _root.Path;

        public string Bin { get; }

        public string Iteration { get; }

        public string Profile { get; }

        /// <summary>A prepared arm with repository-owned project configuration, the exact prompt hash and its markers in its home.</summary>
        public TestRun CreateRun(string evalName, string configuration, params string[] markers)
        {
            var run = TestRun.Create(Iteration, evalName, configuration);
            File.WriteAllText(Path.Combine(run.Repo, "opencode.json"), """{"fixture_project_config":true}""", Utf8);
            var contract = EvalPaths.ReadJsonNode(run.Path).AsObject();
            contract["fixtureHash"] = EvalPaths.TreeSha256Hex(run.Repo);
            EvalPaths.WriteJsonFile(run.Path, contract);
            var home = Path.Combine(run.Root, "home");
            File.WriteAllText(Path.Combine(home, "expected-prompt-sha256.txt"), EvalPaths.FileSha256Hex(Path.Combine(run.Root, "prompt.md")), Utf8);
            foreach (var marker in markers) File.WriteAllText(Path.Combine(home, marker), "fixture", Utf8);
            return run;
        }

        /// <summary>A two-turn scripted arm whose second turn lives in a source file holding the future-turn canary.</summary>
        public TestRun CreateScriptedRun(string evalName, string configuration, params string[] markers)
        {
            var interaction = new JsonObject
            {
                ["schema"] = EvalSchemas.Interaction,
                ["mode"] = "scripted",
                ["turns"] = new JsonArray(
                    new JsonObject { ["role"] = "user", ["content"] = "recorded scripted turn one" },
                    new JsonObject { ["role"] = "user", ["source"] = "future-turn/turn-2.txt" }),
            };
            var run = TestRun.Create(Iteration, evalName, configuration, interaction: interaction);
            var contract = EvalPaths.ReadJsonNode(run.Path).AsObject();
            var canary = "CODEBELT_FUTURE_TURN_CANARY_" + Text(contract["interactionHash"])[..16].ToUpperInvariant();
            Directory.CreateDirectory(Path.Combine(run.Root, "future-turn"));
            File.WriteAllText(Path.Combine(run.Root, "future-turn", "turn-2.txt"), "recorded scripted turn two " + canary, Utf8);
            var home = Path.Combine(run.Root, "home");
            foreach (var marker in markers) File.WriteAllText(Path.Combine(home, marker), "fixture", Utf8);
            return run;
        }

        public Task<JsonObject> RunAsync(string command, TestRun? run = null) =>
            _tools.RunAsync("opencode", command, run?.Path, run is null ? null : Profile, _environment, _root.Path);

        public Task<JsonObject> RunAsync(string command, string runPath, string profile) =>
            _tools.RunAsync("opencode", command, runPath, profile, _environment, _root.Path);

        public void Dispose() => _root.Dispose();
    }
}
