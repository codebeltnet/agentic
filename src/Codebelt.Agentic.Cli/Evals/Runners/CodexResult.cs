using System.Text.Json.Nodes;

namespace Agentic.Evals;

/// <summary>Executes one Codex eval arm and turns the transport observations into the terminal execution result.</summary>
internal sealed partial class CodexEvalRunner
{
    private static async Task<JsonObject> ExecuteAsync(Inputs inputs, CancellationToken cancellationToken)
    {
        var preflight = (await GetPreflightAsync(inputs, execution: true, cancellationToken).ConfigureAwait(false)).Document;
        var started = DateTime.UtcNow;
        var sessionId = Guid.NewGuid().ToString("D");
        var descriptor = CreateDescriptor();
        descriptor["harness"] = preflight["harness"]?.DeepClone();
        var run = inputs.Run;
        var profile = inputs.Profile;
        if (J.Str(preflight["status"]) != "compatible")
        {
            var finishedIncompatible = DateTime.UtcNow;
            return RunnerContracts.CreateExecutionResult(descriptor, profile, run, "incompatible", finalResponseReason: "preflight_incompatible", startedUtc: started,
                finishedUtc: finishedIncompatible, durationSeconds: (finishedIncompatible - started).TotalSeconds,
                failure: RunnerContracts.CreateExecutionFailure("incompatible", string.Join("; ", J.Items(preflight["reasons"]).Select(J.Str))),
                sessionId: sessionId, isolationCapabilities: new JsonObject(), isolationMechanisms: ["preflight-only"],
                evidence: new JsonObject { ["preflight"] = preflight.DeepClone(), ["resume"] = false }, attemptCount: 1);
        }

        var command = RunnerEnvironment.ResolveExternalCommand("codex")!;
        var auth = GetAuthSource();
        var subscription = auth.Kind == "subscription_file";
        Directory.CreateDirectory(System.IO.Path.Combine(run.RunRoot, "evidence"));
        var platform = RunnerEnvironment.GetPlatformName();
        var sandboxName = GetSandboxName(platform);
        var sandbox = sandboxName is null ? null : RunnerEnvironment.ResolveExternalCommand(sandboxName);
        var hardFilesystem = auth.Kind == "environment" && sandbox is not null && platform is "linux" or "macos";
        string visiblePlatform;
        if (hardFilesystem)
        {
            visiblePlatform = platform;
        }
        else
        {
            visiblePlatform = platform == "linux" ? "unknown" : platform;
        }
        var supportsProviderModelFallback = J.Bool(preflight["protocol_observations"]?["allow_provider_model_fallback"], false);
        var transport = await InvokeProjectedTransportAsync(command, inputs, auth, platform, sandbox, hardFilesystem, visiblePlatform, supportsProviderModelFallback, cancellationToken).ConfigureAwait(false);
        var runtimeReadiness = transport.Readiness ?? [];
        if (AnyNotReady(runtimeReadiness))
        {
            return RunnerEnvironment.CreateReadinessFailureResult(descriptor, run, profile, runtimeReadiness, sessionId, started);
        }

        var process = transport.Process!;
        var artifacts = new List<JsonObject>(transport.CaptureArtifacts);
        var transcriptArtifactPath = subscription ? "evidence/codex-app-server-events.jsonl" : "evidence/codex-events.jsonl";
        var parsed = RunnerContracts.ParseJsonLines(process.Stdout);
        var warnings = new List<string>();
        if (J.Str(transport.ProjectionCleanup["diagnostic"]) is { Length: > 0 } cleanupDiagnostic) warnings.Add(cleanupDiagnostic);
        warnings.AddRange(parsed.Errors.Select(error => $"Codex event parse error: {error}"));
        var finalText = subscription ? process.FinalText : transport.ProjectedFinalResponse;
        if (string.IsNullOrWhiteSpace(finalText) && transport.ProjectedFinalResponse is not null) finalText = transport.ProjectedFinalResponse;
        var threadId = subscription ? process.ThreadId : null;
        var turnId = subscription ? process.TurnId : null;
        string? turnFailure = null;
        JsonNode? usage = null;
        var toolCalls = 0;
        var commands = new List<JsonObject>();
        var files = new List<JsonObject>();
        var behavioralFailures = new List<JsonObject>();
        var eventCounts = new JsonObject();
        foreach (var ev in parsed.Events)
        {
            var eventType = J.Str(ev["type"]);
            if (string.IsNullOrWhiteSpace(eventType))
            {
                warnings.Add("Codex emitted an event without a type; it was ignored.");
                continue;
            }

            eventCounts[eventType] = (J.Long(eventCounts[eventType]) ?? 0) + 1;
            switch (eventType)
            {
                case "thread.started":
                    threadId = J.Str(ev["thread_id"]);
                    break;
                case "item.completed":
                {
                    var item = ev["item"];
                    var itemType = J.Str(item?["type"]);
                    if (itemType == "agent_message")
                    {
                        var candidate = J.Str(item?["text"]);
                        if (!string.IsNullOrWhiteSpace(candidate)) finalText = candidate;
                    }
                    else if (item is not null && itemType is "command_execution" or "mcp_tool_call" or "file_change")
                    {
                        toolCalls++;
                        if (itemType == "command_execution")
                        {
                            commands.Add(new JsonObject
                            {
                                ["type"] = itemType,
                                ["command"] = item["command"]?.DeepClone(),
                                ["status"] = item["status"]?.DeepClone(),
                                ["exit_code"] = item["exit_code"]?.DeepClone(),
                                ["output_bytes"] = Utf8NoBom.GetByteCount(J.Str(item["aggregated_output"])),
                            });
                        }
                        else
                        {
                            files.Add(new JsonObject { ["type"] = itemType, ["status"] = item["status"]?.DeepClone(), ["item"] = item.DeepClone() });
                        }

                        if (GetBehavioralCapabilityFailure(item) is { } behavioralFailure) behavioralFailures.Add(behavioralFailure);
                    }

                    break;
                }

                case "turn.completed":
                    usage = ev["usage"];
                    break;
                case "turn.failed":
                    turnFailure = ev["error"] is { } error ? J.Str(error) : "Codex turn failed.";
                    break;
                case "error":
                    turnFailure = ev["message"] is { } message ? J.Str(message) : "Codex emitted an error.";
                    break;
                case "turn.started" or "item.started" or "item.updated":
                    break;
                default:
                    warnings.Add($"Unknown Codex event '{eventType}' was preserved as a warning.");
                    break;
            }
        }

        var logicalLastResponse = System.IO.Path.Combine(run.RunRoot, LastResponsePath.Replace('/', System.IO.Path.DirectorySeparatorChar));
        if (File.Exists(logicalLastResponse))
        {
            artifacts.Add(RunnerContracts.CreateArtifactReference(run, LastResponsePath, "run", "text/plain; charset=utf-8"));
            if (string.IsNullOrWhiteSpace(finalText)) finalText = await File.ReadAllTextAsync(logicalLastResponse, Utf8NoBom, cancellationToken).ConfigureAwait(false);
        }

        var terminalCaptureComplete = subscription ? process.TurnCompleted : parsed.Events.Any(e => J.Str(e["type"]) == "turn.completed");
        var nativeSkillIsolation = transport.NativeSkillIsolation;
        if (nativeSkillIsolation is not null)
        {
            nativeSkillIsolation = UpdateNativeSkillRuntimeAccessEvidence(nativeSkillIsolation, commands, files, J.Str(transport.ExecutionPaths["physical_skill_directory"])).Evidence;
        }

        var nativeEvidenceFailures = new List<string>();
        var observedModel = subscription ? process.ObservedModel : string.Empty;
        var observedWorkingDirectory = subscription ? process.ObservedWorkingDirectory : string.Empty;
        var promptFidelity = subscription && process.PromptInputSha256 == run.PromptHash;
        var unexpectedInstructionSources = new List<string>();
        var invalidInstructionSources = new List<string>();
        var threadReadObservation = "not_applicable";
        var instructionSourceProof = subscription ? "physical_projection_boundary" : "compatibility_transport";
        var instructionSourcesUnobserved = false;
        var authHomeProven = true;
        var terminalTurnProven = true;
        var modelRerouteObserved = false;
        var threadReadMetadataFailure = false;
        var ambientCandidateSkillExclusionUnverified = false;
        var physicalRunRoot = J.Str(transport.ExecutionPaths["physical_run_root"]);
        var physicalWorkingDirectory = J.Str(transport.ExecutionPaths["physical_working_directory"]);
        if (subscription)
        {
            // instructionSources is an optional response observation. A missing array is acceptable because the physical
            // projection is outside the source-repository ancestor chain and is the independent proof of the ambient
            // instruction boundary. Without that proof, absence stays fail-closed.
            instructionSourcesUnobserved = !process.InstructionSourcesObserved && !transport.PhysicalProjectionProven;
            foreach (var source in process.InstructionSources.Select(J.Str))
            {
                if (string.IsNullOrWhiteSpace(source)) invalidInstructionSources.Add(source);
                else if (!EvalPaths.IsPathInside(physicalRunRoot, source)) unexpectedInstructionSources.Add(source);
            }

            authHomeProven = process.AuthOnlyHome && process.AuthOnlyHomeRemoved;
            terminalTurnProven = J.Str(process.TerminalTurn?["status"]) == "completed";
            modelRerouteObserved = process.ModelReroutes.Count > 0;
            var threadReadThread = process.ThreadReadResponse?["result"]?["thread"];
            if (threadReadThread is not null)
            {
                threadReadObservation = "observed";
                if (J.Str(threadReadThread["id"]) != process.ThreadId || !J.Bool(threadReadThread["ephemeral"], false)
                    || !RunnerContracts.IsExactObservedPath(physicalWorkingDirectory, J.Str(threadReadThread["cwd"])))
                {
                    threadReadMetadataFailure = true;
                }
            }
            else if (process.ThreadReadFailure is not null || process.ThreadReadResponse is null)
            {
                threadReadObservation = "unavailable_optional";
                warnings.Add("Codex thread/read is supplemental and was unavailable; thread/start and turn/completed remain the mandatory terminal proof.");
            }
            else
            {
                // A response that does not satisfy the installed ThreadReadResponse shape is a protocol violation rather
                // than an optional absence.
                threadReadObservation = "malformed";
                threadReadMetadataFailure = true;
            }
        }

        var status = "completed";
        string? reason = null;
        JsonObject? failure = null;
        var exitStatus = process.TimedOut ? null : process.ExitCode;
        if (process.TimedOut)
        {
            status = "timed_out";
            reason = "codex_timeout";
            failure = RunnerContracts.CreateExecutionFailure("timed_out", process.TransportFailure ?? "Codex CLI model watchdog deadline reached.");
        }
        else if (process.ExitCode != 0 || turnFailure is not null)
        {
            status = "failed";
            reason = "codex_failure";
            string failureMessage;
            if (turnFailure is not null)
            {
                failureMessage = turnFailure;
            }
            else if (!string.IsNullOrEmpty(process.TransportFailure))
            {
                failureMessage = process.TransportFailure;
            }
            else if (!string.IsNullOrWhiteSpace(process.Stderr))
            {
                failureMessage = process.Stderr.Trim();
            }
            else
            {
                failureMessage = $"Codex exited with status {process.ExitCode}.";
            }
            failure = RunnerContracts.CreateExecutionFailure("codex_failure", failureMessage);
        }
        else if (string.IsNullOrWhiteSpace(finalText))
        {
            warnings.Add("Codex exited successfully without a final agent message.");
            reason = "codex_did_not_return_final_response";
        }

        // Positive evidence that the execution substrate is usable. A stderr policy rejection counts as an
        // operational-permission incompatibility only when no successful workspace operation was observed, so an
        // outside-workspace isolation denial in an otherwise working environment is not misclassified.
        var successfulWorkspaceOps = commands.Count(c => J.Str(c["status"]) == "completed") + files.Count(f => J.Str(f["status"]) == "completed");
        var stderrPolicyRejections = GetStderrPolicyRejections(process.Stderr);
        var stderrIndicatesPermissionFailure = stderrPolicyRejections.Count > 0 && successfulWorkspaceOps == 0;
        var behavioralFailureNames = new List<string>();
        if ((behavioralFailures.Count > 0 || stderrIndicatesPermissionFailure) && !process.TimedOut)
        {
            status = "incompatible";
            reason = "codex_operational_permission_incompatible";
            failure = behavioralFailures.Count > 0
                ? RunnerContracts.CreateExecutionFailure("harness_operational_permission_incompatible",
                    $"Codex structured tool results show ordinary engineering operations were rejected even though unrestricted operational permission was requested: {string.Join(", ", behavioralFailures.Select(f => J.Str(f["code"])).Distinct(StringComparer.Ordinal))}.")
                : RunnerContracts.CreateExecutionFailure("harness_operational_permission_incompatible",
                    $"Codex runtime indicates ordinary engineering operations were rejected even though unrestricted operational permission was requested: {stderrPolicyRejections.Count} rejection(s) observed.");
            exitStatus = null;
            behavioralFailureNames.Add("workspace_operation_blocked_by_policy");
        }

        JsonObject tokenMetric;
        if (usage is null)
        {
            tokenMetric = RunnerContracts.CreateUnavailableMetric("codex_did_not_expose_turn_usage");
        }
        else
        {
            var usageValue = new JsonObject();
            foreach (var name in new[] { "input_tokens", "cached_input_tokens", "output_tokens", "reasoning_output_tokens" })
            {
                if (usage[name] is { } value) usageValue[name] = value.DeepClone();
            }

            tokenMetric = usageValue.Count == 0 ? RunnerContracts.CreateUnavailableMetric("codex_usage_event_had_no_supported_buckets") : RunnerContracts.CreateAvailableMetric(usageValue);
        }

        var telemetry = new JsonObject
        {
            ["transcript"] = RunnerContracts.CreateAvailableMetric(new JsonObject { ["artifact"] = transcriptArtifactPath, ["complete"] = terminalCaptureComplete }),
            ["tokens"] = tokenMetric,
            ["tool_calls"] = RunnerContracts.CreateAvailableMetric(toolCalls),
            ["cost"] = RunnerContracts.CreateUnavailableMetric("codex_runner_does_not_estimate_cost"),
        };
        var finished = DateTime.UtcNow;
        var sessionResultId = string.IsNullOrWhiteSpace(threadId) ? sessionId : threadId;
        var capabilities = GetCapabilityMap(inputs, hardFilesystem, nativeWorkerAvailable: subscription, auth.Kind);
        if (behavioralFailureNames.Count > 0) capabilities["delegated_worker_full_capability"] = "unsupported";
        var mechanisms = new List<string>();
        if (subscription)
        {
            mechanisms.AddRange(SubscriptionExecutionMechanisms);
            mechanisms.Add(run.Interaction is not null ? "same-thread repeated turn/start for scripted interaction" : "no session continuation");
        }
        else
        {
            mechanisms.AddRange(CliExecutionMechanisms);
        }

        mechanisms.Add(hardFilesystem ? $"external {sandbox!.Source} filesystem sandbox" : "pragmatic process/environment isolation without hard filesystem confinement");
        if (!hardFilesystem) warnings.Add("Hard filesystem confinement was unavailable; the completed arm is reported as pragmatic isolation.");
        string sandboxEvidence;
        if (!hardFilesystem)
        {
            sandboxEvidence = "unavailable";
        }
        else
        {
            sandboxEvidence = platform == "linux" ? "bwrap" : "sandbox-exec";
        }
        var evidence = new JsonObject
        {
            ["thread_id"] = threadId,
            ["thread_session_id"] = subscription ? process.ThreadSessionId : null,
            ["turn_id"] = turnId,
            ["execution_paths"] = transport.ExecutionPaths.DeepClone(),
            ["projection_cleanup"] = transport.ProjectionCleanup.DeepClone(),
            ["event_counts"] = eventCounts,
            ["commands"] = RunnerContracts.ToNodeArray(commands),
            [AgenticCliEvidence.Key] = AgenticCliEvidence.WithInvocations(transport.AgenticCli, commands.Count(command => AgenticCliEvidence.IsInvocation(command["command"]?.ToString()))),
            ["readiness"] = RunnerContracts.ToNodeArray(runtimeReadiness),
            ["skill_exposure"] = run.Contract["skillExposure"] is { } exposure ? J.Str(exposure) : "legacy",
            ["observed_shell_reference_reads"] = RunnerContracts.ToStringArray(RunnerEnvironment.GetObservedSkillReferenceReads(commands, run.SkillDirectoryPath)),
            ["files"] = RunnerContracts.ToNodeArray(files),
            ["prompt_first_input"] = !subscription || promptFidelity,
            ["resume"] = false,
            ["stdout_exit_code"] = process.ExitCode,
            ["sandbox"] = sandboxEvidence,
            ["output_last_message_argument"] = subscription ? null : RunnerEnvironment.GetSandboxVisiblePath(logicalLastResponse, run.RunRoot, visiblePlatform == "linux"),
            ["credential"] = new JsonObject
            {
                ["source"] = auth.Kind,
                ["provider_environment_variable"] = auth.Name,
                ["unrelated_environment_excluded"] = true,
                ["child_tool_visibility"] = "codex_shell_environment_policy_inherit_none_explicit_allowlist",
                ["value_observed"] = false,
                ["auth_only_home"] = subscription && process.AuthOnlyHome,
                ["auth_only_home_removed"] = !subscription || process.AuthOnlyHomeRemoved,
                ["ambient_codex_configuration_copied"] = false,
            },
        };
        if (nativeSkillIsolation is not null) evidence["native_skill_isolation"] = nativeSkillIsolation.DeepClone();
        var behavioralFailureEvidence = RunnerContracts.ToNodeArray(behavioralFailures);
        if (stderrIndicatesPermissionFailure)
        {
            foreach (var rejection in stderrPolicyRejections) behavioralFailureEvidence.Add(rejection.DeepClone());
        }

        evidence["behavioral_capability"] = new JsonObject
        {
            ["requested_operational_permission"] = "full",
            ["requested_codex_sandbox"] = subscription ? "dangerFullAccess" : "danger-full-access",
            ["requested_policy_source"] = subscription ? "turn/start.sandboxPolicy" : "codex exec --sandbox danger-full-access",
            ["status"] = behavioralFailures.Count > 0 || stderrIndicatesPermissionFailure ? "rejected_by_effective_runtime_policy" : "no_structured_policy_rejection_observed",
            ["authoritative_signal"] = behavioralFailures.Count == 0 && stderrIndicatesPermissionFailure ? "codex_runtime_stderr" : "structured item.completed tool result",
            ["failures"] = behavioralFailureEvidence,
        };
        if (behavioralFailureNames.Count > 0) evidence["native_worker_evidence_failures"] = RunnerContracts.ToStringArray(behavioralFailureNames);
        if (run.Interaction is not null) evidence["turns"] = RunnerContracts.ToNodeArray(process.TurnRecords);
        if (subscription) AddAppServerEvidence(evidence, inputs, process, transport, artifacts, transcriptArtifactPath, sessionResultId, observedModel, observedWorkingDirectory,
            promptFidelity, threadId, turnId, instructionSourceProof, invalidInstructionSources, unexpectedInstructionSources, threadReadObservation, supportsProviderModelFallback);

        var nativeSkillIsolationFailures = nativeSkillIsolation is null ? ["native_skill_isolation_unverified"] : J.Items(nativeSkillIsolation["failures"]).Select(J.Str).ToList();
        if (nativeSkillIsolationFailures.Count > 0)
        {
            ambientCandidateSkillExclusionUnverified = true;
            foreach (var name in nativeSkillIsolationFailures.Where(name => !nativeEvidenceFailures.Contains(name))) nativeEvidenceFailures.Add(name);
        }

        if (subscription)
        {
            // Run the common portable validator over the same evidence object the Codex-specific checks use. This is
            // the single terminal decision: additional Codex failures are merged with, never hidden from, the portable
            // result and orchestration state.
            var commonPreview = new JsonObject
            {
                ["status"] = status,
                ["session"] = new JsonObject { ["id"] = sessionResultId, ["fresh"] = process.ObservedEphemeral && !string.IsNullOrWhiteSpace(process.ThreadId), ["resumed"] = false },
                ["run"] = new JsonObject { ["eval_id"] = run.EvalId, ["eval_name"] = run.EvalName, ["configuration"] = run.Mode },
                ["requested"] = new JsonObject { ["model"] = profile.Model },
                ["runner"] = new JsonObject { ["name"] = "codex" },
                ["evidence"] = evidence.DeepClone(),
            };
            var common = RunnerContracts.ValidateNativeWorkerTerminalEvidence(commonPreview, run, profile.Model, sessionResultId, "codex", Mechanism);
            foreach (var name in common.Failures.Where(name => !nativeEvidenceFailures.Contains(name))) nativeEvidenceFailures.Add(name);

            // These checks are genuinely Codex-specific: the portable validator owns model, cwd, home, freshness,
            // prompt and terminal acceptance; this layer contributes only app-server protocol and transport invariants.
            if (instructionSourcesUnobserved) { nativeEvidenceFailures.Add("instruction_sources_unobserved"); ambientCandidateSkillExclusionUnverified = true; }
            if (invalidInstructionSources.Count > 0) { nativeEvidenceFailures.Add("invalid_instruction_sources"); ambientCandidateSkillExclusionUnverified = true; }
            if (unexpectedInstructionSources.Count > 0) { nativeEvidenceFailures.Add("unexpected_instruction_sources"); ambientCandidateSkillExclusionUnverified = true; }
            if (!authHomeProven) { nativeEvidenceFailures.Add("isolated_auth_home"); ambientCandidateSkillExclusionUnverified = true; }
            if (!terminalTurnProven) nativeEvidenceFailures.Add("terminal_turn_status");
            if (modelRerouteObserved) nativeEvidenceFailures.Add("model_rerouted");
            if (threadReadMetadataFailure) nativeEvidenceFailures.Add("thread_read_metadata");
            if (ambientCandidateSkillExclusionUnverified) nativeEvidenceFailures.Add("ambient_candidate_skill_exclusion_unverified");
            nativeEvidenceFailures = nativeEvidenceFailures.Distinct(StringComparer.Ordinal).ToList();
            if (nativeEvidenceFailures.Count > 0)
            {
                status = "incompatible";
                var isBehavioral = behavioralFailureNames.Count > 0;
                reason = isBehavioral ? "codex_operational_permission_incompatible" : "codex_native_evidence_incompatible";
                string baseFailureMessage;
                if (failure is not null)
                {
                    baseFailureMessage = J.Str(failure["message"]);
                }
                else if (!string.IsNullOrWhiteSpace(process.TransportFailure))
                {
                    baseFailureMessage = process.TransportFailure;
                }
                else
                {
                    baseFailureMessage = "Codex app-server terminal evidence was not accepted.";
                }
                var nativeSkillFailureCode = nativeSkillIsolationFailures.FirstOrDefault(name => name != "ambient_candidate_skill_exclusion_unverified");
                var failureCode = isBehavioral ? "harness_operational_permission_incompatible" : nativeSkillFailureCode ?? "native_evidence_incompatible";
                failure = RunnerContracts.CreateExecutionFailure(failureCode, $"Codex app-server evidence failed closed: {string.Join(", ", nativeEvidenceFailures)}. Transport detail: {baseFailureMessage}");
                exitStatus = null;
            }

            evidence["native_worker_evidence_failures"] = RunnerContracts.ToStringArray(nativeEvidenceFailures);
        }

        if (!subscription && nativeEvidenceFailures.Count > 0)
        {
            var unique = nativeEvidenceFailures.Distinct(StringComparer.Ordinal).ToList();
            status = "incompatible";
            reason = "codex_native_skill_isolation_incompatible";
            var failureCode = string.IsNullOrWhiteSpace(unique[0]) ? "ambient_candidate_skill_exclusion_unverified" : unique[0];
            failure = RunnerContracts.CreateExecutionFailure(failureCode, $"Codex CLI native skill isolation failed closed: {string.Join(", ", unique)}.");
            exitStatus = null;
            evidence["native_worker_evidence_failures"] = RunnerContracts.ToStringArray(unique);
        }

        if (ambientCandidateSkillExclusionUnverified) capabilities["ambient_candidate_skill_exclusion"] = "unsupported";
        return RunnerContracts.CreateExecutionResult(descriptor, profile, run, status, finalText, reason, process.StartedUtc, finished, process.DurationSeconds, exitStatus, failure, sessionResultId,
            capabilities, mechanisms,
            new JsonObject
            {
                ["status"] = "accepted_request",
                ["reason"] = "Codex accepted the requested model and configuration but did not expose concrete backend resolution.",
                ["observations"] = new JsonObject { ["model"] = profile.Model, ["reasoning_effort"] = profile.ReasoningEffort },
            },
            telemetry, artifacts, warnings, evidence: evidence, attemptCount: 1);
    }

    private static void AddAppServerEvidence(JsonObject evidence, Inputs inputs, AppServerResult process, ProjectedTransport transport, List<JsonObject> artifacts, string transcriptArtifactPath,
        string sessionResultId, string observedModel, string observedWorkingDirectory, bool promptFidelity, string? threadId, string? turnId, string instructionSourceProof,
        List<string> invalidInstructionSources, List<string> unexpectedInstructionSources, string threadReadObservation, bool supportsProviderModelFallback)
    {
        var run = inputs.Run;
        var physicalWorkingDirectory = J.Str(transport.ExecutionPaths["physical_working_directory"]);
        var rawArtifact = artifacts.FirstOrDefault(a => J.Str(a["path"]) == transcriptArtifactPath);
        evidence["capture"] = new JsonObject
        {
            ["source"] = "harness_native_transport",
            ["terminal"] = process.TurnCompleted,
            ["worker_authored"] = false,
            ["artifact"] = transcriptArtifactPath,
            ["sha256"] = rawArtifact is null ? null : J.Str(rawArtifact["sha256"]),
        };
        evidence["delegation"] = new JsonObject
        {
            ["dispatch_owner"] = "runner",
            ["mechanism"] = Mechanism,
            ["worker_session_id"] = sessionResultId,
            ["observed_model"] = observedModel,
            ["observed_working_directory"] = observedWorkingDirectory,
            ["observed_home"] = process.WorkerHome,
            ["fresh_worker"] = process.ObservedEphemeral && !string.IsNullOrWhiteSpace(process.ThreadId),
            ["home_config_isolated"] = process.AuthOnlyHome && process.AuthOnlyHomeRemoved,
            ["prompt_fidelity"] = promptFidelity,
            ["prompt_sha256"] = run.PromptHash,
            ["terminal_result_capture"] = process.TurnCompleted && !string.IsNullOrWhiteSpace(process.RawStdout),
            ["paired_arm_visible"] = false,
            ["grading_material_visible"] = false,
            ["nested_model_execution"] = false,
            ["model_execution_count"] = 1,
            ["thread_id"] = threadId,
            ["thread_session_id"] = process.ThreadSessionId,
            ["turn_id"] = turnId,
            ["instruction_sources_observed"] = process.InstructionSourcesObserved,
            ["instruction_source_proof"] = instructionSourceProof,
            ["instruction_sources"] = process.InstructionSources.DeepClone(),
            ["invalid_instruction_sources"] = RunnerContracts.ToStringArray(invalidInstructionSources),
            ["unexpected_instruction_sources"] = RunnerContracts.ToStringArray(unexpectedInstructionSources),
            ["requested_runtime_workspace_roots"] = new JsonArray(physicalWorkingDirectory),
            ["logical_runtime_workspace_roots"] = new JsonArray(run.WorkingDirectoryPath),
            ["thread_read_observed"] = process.ThreadReadResponse is not null,
            ["thread_read_observation"] = threadReadObservation,
            ["model_reroutes"] = J.Array(process.ModelReroutes),
            ["same_session_continuation"] = run.Interaction is not null ? process.AllTurnsCompleted : null,
        };
        if (run.Interaction is not null)
        {
            evidence["interaction"] = new JsonObject
            {
                ["schema"] = EvalSchemas.Interaction,
                ["mode"] = "scripted",
                ["same_session"] = process.AllTurnsCompleted,
                ["session_id"] = sessionResultId,
                ["turns"] = RunnerContracts.ToNodeArray(process.TurnRecords),
                ["final_response_sequence"] = process.TurnRecords.Count,
                ["turn_start_requests"] = RunnerContracts.ToNodeArray(process.TurnStartRequests),
                ["turn_start_responses"] = J.Array(process.TurnStartResponses),
            };
        }

        var startResult = process.ThreadStartResponse?["result"];
        var threadRead = process.ThreadReadResponse?["result"]?["thread"];
        evidence["app_server"] = new JsonObject
        {
            ["config_read_request"] = null,
            ["config_read_response"] = null,
            ["skills_list_request"] = process.SkillsListRequest?.DeepClone(),
            ["skills_list_response"] = process.SkillsListResponse?.DeepClone(),
            ["thread_start_request"] = process.ThreadStartRequest?.DeepClone(),
            ["thread_start_response"] = process.ThreadStartResponse?.DeepClone(),
            ["turn_start_request"] = process.TurnStartRequest?.DeepClone(),
            ["turn_start_response"] = process.TurnStartResponse?.DeepClone(),
            ["thread_start"] = new JsonObject
            {
                ["requested_model"] = inputs.Profile.Model,
                ["requested_cwd"] = physicalWorkingDirectory,
                ["requested_ephemeral"] = true,
                ["requested_sandbox"] = "read-only",
                ["requested_allow_provider_model_fallback"] = supportsProviderModelFallback ? false : null,
                ["observed_model"] = startResult?["model"]?.DeepClone(),
                ["observed_cwd"] = startResult?["cwd"]?.DeepClone(),
                ["observed_ephemeral"] = startResult?["thread"]?["ephemeral"]?.DeepClone(),
                ["observed_sandbox"] = startResult?["sandbox"]?.DeepClone(),
                ["instruction_sources"] = process.InstructionSources.DeepClone(),
            },
            ["turn_start"] = new JsonObject
            {
                ["thread_id"] = process.ThreadId,
                ["requested_model"] = inputs.Profile.Model,
                ["requested_cwd"] = physicalWorkingDirectory,
                ["requested_effort"] = inputs.Profile.ReasoningEffort,
                ["requested_sandbox_policy"] = process.TurnStartRequest?["params"]?["sandboxPolicy"]?.DeepClone(),
                ["prompt_sha256"] = process.PromptInputSha256,
            },
            ["turn_starts"] = new JsonArray(process.TurnStartRequests.Select(request => (JsonNode)new JsonObject
            {
                ["thread_id"] = request["params"]?["threadId"]?.DeepClone(),
                ["requested_model"] = request["params"]?["model"]?.DeepClone(),
                ["requested_cwd"] = request["params"]?["cwd"]?.DeepClone(),
                ["prompt_sha256"] = EvalPaths.Sha256Hex(Utf8NoBom.GetBytes(J.Str(request["params"]?["input"]?[0]?["text"]))),
            }).ToArray()),
            ["terminal_turn"] = process.TerminalTurn is null ? null : new JsonObject { ["thread_id"] = process.ThreadId, ["turn_id"] = process.TurnId, ["status"] = process.TerminalTurn["status"]?.DeepClone() },
            ["thread_read"] = new JsonObject
            {
                ["request"] = new JsonObject { ["threadId"] = process.ThreadId, ["includeTurns"] = true },
                ["response"] = threadRead is null ? null : new JsonObject
                {
                    ["id"] = threadRead["id"]?.DeepClone(),
                    ["session_id"] = threadRead["sessionId"]?.DeepClone(),
                    ["cwd"] = threadRead["cwd"]?.DeepClone(),
                    ["ephemeral"] = threadRead["ephemeral"]?.DeepClone(),
                },
                ["failure"] = process.ThreadReadFailure,
                ["observation"] = threadReadObservation,
            },
            ["model_rerouted"] = J.Array(process.ModelReroutes),
        };
    }
}
