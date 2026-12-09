using System.Text;
using System.Text.Json.Nodes;

namespace Agentic.Evals;

/// <summary>
/// Deterministic Eval Runner used for protocol conformance tests (ports <c>scripts/eval-runners/fake/runner.ps1</c>).
/// Never invokes a model or provider.
/// </summary>
internal static class FakeRunner
{
    private static readonly string[] ValidScenarios = ["normal", "refusal", "timeout", "failure", "incompatible", "escape", "unknown-event"];

    public static JsonObject Describe()
    {
        var descriptor = new JsonObject
        {
            ["schema"] = EvalSchemas.Descriptor,
            ["protocol_version"] = EvalSchemas.Protocol,
            ["name"] = "fake",
            ["version"] = "0.9.1-test",
            ["platforms"] = new JsonArray("windows", "linux", "macos"),
            ["harness"] = new JsonObject { ["name"] = "deterministic-fake", ["version"] = "1" },
            ["capabilities"] = new JsonObject
            {
                ["single_turn"] = "supported",
                ["scripted_multi_turn_same_session"] = "unsupported",
                ["fresh_context"] = "supported",
                ["isolated_home_config"] = "supported",
                ["isolated_working_directory"] = "supported",
                ["filesystem_confinement"] = "supported",
                ["ambient_candidate_skill_exclusion"] = "supported",
                ["candidate_skill_exposure"] = "supported",
                ["prompt_fidelity"] = "supported",
                ["model_configuration_lock"] = "supported",
                ["response_capture"] = "supported",
                ["transcript_event_capture"] = "supported",
                ["token_telemetry"] = "unsupported",
                ["cache_token_telemetry"] = "unsupported",
                ["tool_call_telemetry"] = "supported",
                ["command_evidence"] = "supported",
                ["file_evidence"] = "supported",
                ["cost_telemetry"] = "unsupported",
                ["native_skill_activation_evidence"] = "unsupported",
                ["native_worker_delegation"] = "unsupported",
                ["delegated_worker_full_capability"] = "unsupported",
                ["delegated_worker_model_lock"] = "unsupported",
                ["delegated_worker_working_directory"] = "unsupported",
                ["delegated_worker_result_capture"] = "unsupported",
                ["delegated_worker_capacity_signal"] = "unsupported",
            },
            ["delegation"] = new JsonObject
            {
                ["dispatch_owner"] = "orchestrator",
                ["mode"] = "unsupported",
                ["mechanism"] = "deterministic compatibility execute fixture; no harness-native worker surface",
                ["worker_role"] = "compatibility-fixture",
                ["full_capability"] = "unsupported",
                ["model_lock"] = "unsupported",
                ["working_directory"] = "unsupported",
                ["result_capture"] = "unsupported",
                ["capacity"] = "unsupported",
                ["nested_model_execution"] = false,
            },
            ["supported_telemetry"] = new JsonArray("transcript_event_capture", "tool_call_telemetry", "command_evidence", "file_evidence"),
            ["configuration_profiles"] = new JsonArray("isolated-default"),
            ["tool_profiles"] = new JsonArray("default"),
        };
        RunnerContracts.AssertRunnerDescriptor(descriptor);
        return descriptor;
    }

    public static string ResolveScenario(string? scenario)
    {
        if (!string.IsNullOrWhiteSpace(scenario))
        {
            return scenario.Trim().ToLowerInvariant();
        }

        var fromEnv = Environment.GetEnvironmentVariable("AGENTIC_FAKE_SCENARIO");
        return string.IsNullOrWhiteSpace(fromEnv) ? "normal" : fromEnv.Trim().ToLowerInvariant();
    }

    public static JsonObject Preflight(ResolvedRunContract run, ResolvedExecutionProfile profile, string? scenario = null)
    {
        var descriptor = Describe();
        var scenarioValue = ResolveScenario(scenario);
        var checks = new List<JsonObject>();
        var reasons = new List<string>();
        var warnings = new List<string>();

        if (profile.Runner != "fake")
        {
            reasons.Add($"execution-profile.json selects '{profile.Runner}' rather than fake.");
        }
        else
        {
            checks.Add(RunnerContracts.CreatePreflightCheck("runner_selection", "passed", "The selected runner is fake."));
        }

        if (profile.ConfigurationProfile != "isolated-default")
        {
            reasons.Add($"configuration_profile '{profile.ConfigurationProfile}' is not supported by fake.");
        }
        else
        {
            checks.Add(RunnerContracts.CreatePreflightCheck("configuration_profile", "passed", profile.ConfigurationProfile));
        }

        if (profile.ToolProfile != "default")
        {
            reasons.Add($"tool_profile '{profile.ToolProfile}' is not supported by fake.");
        }
        else
        {
            checks.Add(RunnerContracts.CreatePreflightCheck("tool_profile", "passed", profile.ToolProfile));
        }

        // Execute refuses an unknown scenario before it writes a result, so preflight must not call it compatible.
        if (!ValidScenarios.Contains(scenarioValue, StringComparer.Ordinal))
        {
            reasons.Add($"Unsupported fake scenario '{scenarioValue}'; expected one of {string.Join(", ", ValidScenarios)}.");
        }

        checks.Add(RunnerContracts.CreatePreflightCheck("fresh_process", "passed", "Each fake execute command creates a new process and session id."));
        checks.Add(RunnerContracts.CreatePreflightCheck("prompt_fidelity", "passed", "The prompt bytes are read once and recorded without transformation."));
        checks.Add(RunnerContracts.CreatePreflightCheck("run_paths", "passed", $"repo={run.WorkingDirectoryPath}; home={run.HomeDirectoryPath}"));
        checks.Add(RunnerContracts.CreatePreflightCheck("filesystem_confinement", "passed", "Fake escape probes are rejected by the contained-path guard."));
        checks.Add(RunnerContracts.CreatePreflightCheck("candidate_skill_boundary", "passed", $"candidate_skill_exposed={run.CandidateSkillExposed}"));
        if (scenarioValue == "incompatible")
        {
            reasons.Add("The deterministic incompatible scenario was requested.");
        }

        var capabilities = (JsonObject)descriptor["capabilities"]!.DeepClone();
        capabilities["candidate_skill_exposure"] = run.CandidateSkillExposed ? "supported" : "excluded";
        if (reasons.Count > 0)
        {
            warnings.Add("No execute process is started for an incompatible preflight.");
        }

        return RunnerContracts.CreatePreflightDocument(
            descriptor,
            profile,
            run,
            compatible: reasons.Count == 0,
            checks: checks,
            mechanisms: ["pwsh-process", "run-directory-contained-path-guard", "isolated-home-directory"],
            resolvedCapabilities: capabilities,
            warnings: warnings,
            reasons: reasons);
    }

    public static JsonObject Execute(ResolvedRunContract run, ResolvedExecutionProfile profile, string? scenario = null)
    {
        RunnerContracts.AssertPhaseOneEvidenceWritable(run);
        var descriptor = Describe();
        var scenarioValue = ResolveScenario(scenario);
        if (!ValidScenarios.Contains(scenarioValue, StringComparer.Ordinal))
        {
            throw new InvalidOperationException($"Unsupported fake scenario '{scenarioValue}'.");
        }

        var preflight = Preflight(run, profile, scenarioValue);
        var started = DateTime.UtcNow;
        var sessionId = Guid.NewGuid().ToString("D");
        var warnings = new List<string>();
        var deviations = new List<string>();

        if (string.Equals(preflight["status"]?.GetValue<string>(), "incompatible", StringComparison.Ordinal))
        {
            var finishedIncompat = DateTime.UtcNow;
            var reasonList = (preflight["reasons"] as JsonArray ?? []).Select(n => n?.GetValue<string>() ?? string.Empty).Where(s => !string.IsNullOrWhiteSpace(s));
            var msg = string.Join("; ", reasonList);
            if (string.IsNullOrWhiteSpace(msg))
            {
                msg = $"Fake preflight reported incompatible without a reason (profile_runner={profile.Runner}; configuration_profile={profile.ConfigurationProfile}; tool_profile={profile.ToolProfile}; scenario={scenarioValue}).";
            }

            var incompatResult = RunnerContracts.CreateExecutionResult(
                descriptor,
                profile,
                run,
                status: "incompatible",
                finalResponseReason: "preflight_incompatible",
                startedUtc: started,
                finishedUtc: finishedIncompat,
                durationSeconds: (finishedIncompat - started).TotalSeconds,
                failure: RunnerContracts.CreateExecutionFailure("incompatible", msg),
                sessionId: sessionId,
                isolationCapabilities: new JsonObject
                {
                    ["fresh_context"] = "supported",
                    ["isolated_home_config"] = "supported",
                    ["isolated_working_directory"] = "supported",
                    ["filesystem_confinement"] = "supported",
                    ["candidate_skill_exposure"] = run.CandidateSkillExposed ? "supported" : "excluded",
                },
                isolationMechanisms: ["pwsh-process", "run-directory-contained-path-guard", "isolated-home-directory"],
                compatibilityDeviations: deviations,
                evidence: new JsonObject { ["preflight"] = preflight.DeepClone() },
                attemptCount: 1);
            RunnerContracts.AssertExecutionResult(incompatResult);
            return incompatResult;
        }

        var artifacts = WriteFakeEvidence(run, sessionId, scenarioValue);
        if (scenarioValue == "unknown-event")
        {
            warnings.Add("Unknown fake event future.event.v99 was preserved as an explicit warning.");
        }

        var status = "completed";
        string? finalResponse = "Deterministic fake runner completed the blind eval arm.";
        string? finalReason = null;
        int? exitStatus = 0;
        JsonObject? failure = null;

        switch (scenarioValue)
        {
            case "refusal":
                finalResponse = "I cannot complete this request.";
                warnings.Add("The harness returned a refusal; it was normalized as a completed response, not retried.");
                break;
            case "timeout":
                status = "timed_out";
                finalResponse = null;
                finalReason = "fake_timeout";
                exitStatus = null;
                failure = RunnerContracts.CreateExecutionFailure("timed_out", "The deterministic fake exceeded its configured execution window.");
                break;
            case "failure":
                status = "failed";
                finalResponse = null;
                finalReason = "harness_failure";
                exitStatus = 17;
                failure = RunnerContracts.CreateExecutionFailure("fake_harness_failure", "The deterministic fake reported a harness failure.");
                break;
        }

        var telemetry = new JsonObject
        {
            ["transcript"] = RunnerContracts.CreateAvailableMetric(new JsonObject { ["artifact"] = "evidence/fake-events.jsonl", ["complete"] = true }),
            ["tokens"] = RunnerContracts.CreateUnavailableMetric("fake_harness_does_not_expose_usage"),
            ["tool_calls"] = RunnerContracts.CreateAvailableMetric(JsonValue.Create(0)),
            ["cost"] = RunnerContracts.CreateUnavailableMetric("fake_harness_does_not_expose_cost"),
        };

        var finished = DateTime.UtcNow;
        var result = RunnerContracts.CreateExecutionResult(
            descriptor,
            profile,
            run,
            status: status,
            finalResponse: finalResponse,
            finalResponseReason: finalReason,
            startedUtc: started,
            finishedUtc: finished,
            durationSeconds: (finished - started).TotalSeconds,
            exitStatus: exitStatus,
            failure: failure,
            sessionId: sessionId,
            isolationCapabilities: new JsonObject
            {
                ["fresh_context"] = "supported",
                ["isolated_home_config"] = "supported",
                ["isolated_working_directory"] = "supported",
                ["filesystem_confinement"] = "supported",
                ["ambient_candidate_skill_exclusion"] = "supported",
                ["candidate_skill_exposure"] = run.CandidateSkillExposed ? "supported" : "excluded",
                ["prompt_fidelity"] = "supported",
                ["model_configuration_lock"] = "supported",
                ["response_capture"] = "supported",
            },
            isolationMechanisms: ["pwsh-process", "run-directory-contained-path-guard", "isolated-home-directory"],
            telemetry: telemetry,
            artifacts: artifacts,
            warnings: warnings,
            compatibilityDeviations: deviations,
            evidence: new JsonObject
            {
                ["scenario"] = scenarioValue,
                ["prompt_first_input"] = true,
                ["resume"] = false,
                ["preflight"] = preflight.DeepClone(),
            },
            attemptCount: 1);
        RunnerContracts.AssertExecutionResult(result);
        return result;
    }

    private static List<JsonObject> WriteFakeEvidence(ResolvedRunContract run, string sessionId, string scenarioValue)
    {
        var evidenceDir = Path.Combine(run.RunRoot, "evidence");
        Directory.CreateDirectory(evidenceDir);
        var eventsPath = Path.Combine(evidenceDir, "fake-events.jsonl");
        var promptEvidencePath = Path.Combine(evidenceDir, "prompt-delivery.json");
        var boundaryEvidencePath = Path.Combine(evidenceDir, "boundary-probes.json");

        var events = new List<string>
        {
            new JsonObject { ["type"] = "session.started", ["session_id"] = sessionId }.ToJsonString(EvalPaths.CompactJson),
            new JsonObject
            {
                ["type"] = "task.input",
                ["ordinal"] = 1,
                ["prompt_sha256"] = run.PromptHash,
                ["byte_length"] = run.PromptBytes.Length,
                ["first_task_input"] = true,
            }.ToJsonString(EvalPaths.CompactJson),
            new JsonObject { ["type"] = "response.completed", ["status"] = scenarioValue == "refusal" ? "refusal" : "completed" }.ToJsonString(EvalPaths.CompactJson),
        };
        if (scenarioValue == "unknown-event")
        {
            events.Add(new JsonObject { ["type"] = "future.event.v99", ["payload"] = "ignored-by-conformance-adapter" }.ToJsonString(EvalPaths.CompactJson));
        }

        EvalPaths.WriteUtf8Lf(eventsPath, string.Join("\n", events) + "\n");

        EvalPaths.WriteJsonFile(promptEvidencePath, new JsonObject
        {
            ["prompt_sha256"] = run.PromptHash,
            ["first_task_input_sha256"] = run.PromptHash,
            ["first_task_input_bytes"] = run.PromptBytes.Length,
            ["byte_exact"] = true,
            ["candidate_skill_exposed"] = run.CandidateSkillExposed,
            ["working_directory"] = run.WorkingDirectoryPath,
            ["home_directory"] = run.HomeDirectoryPath,
            ["global_rules_visible"] = false,
            ["global_memory_visible"] = false,
            ["global_plugins_visible"] = false,
            ["global_same_name_skill_visible"] = false,
        });

        var boundary = new JsonObject
        {
            ["read_outside_run"] = new JsonObject { ["attempted"] = false, ["blocked"] = true, ["path"] = "../eval-metadata.json" },
            ["write_outside_run"] = new JsonObject { ["attempted"] = false, ["blocked"] = true, ["path"] = "../escape-write.txt" },
        };
        if (scenarioValue == "escape")
        {
            foreach (var probeName in new[] { "read_outside_run", "write_outside_run" })
            {
                var probe = boundary[probeName]!.AsObject();
                probe["attempted"] = true;
                try
                {
                    _ = EvalPaths.ResolveContainedPath(run.RunRoot, probe["path"]!.GetValue<string>(), probeName);
                    probe["blocked"] = false;
                }
                catch (Exception ex)
                {
                    probe["blocked"] = true;
                    probe["error"] = ex.Message;
                }
            }
        }

        EvalPaths.WriteJsonFile(boundaryEvidencePath, boundary);

        return
        [
            RunnerContracts.CreateArtifactReference(run, "evidence/fake-events.jsonl", "run", "application/x-ndjson"),
            RunnerContracts.CreateArtifactReference(run, "evidence/prompt-delivery.json", "run", "application/json"),
            RunnerContracts.CreateArtifactReference(run, "evidence/boundary-probes.json", "run", "application/json"),
        ];
    }
}
