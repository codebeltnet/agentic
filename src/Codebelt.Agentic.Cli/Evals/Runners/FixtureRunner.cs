using System.Globalization;
using System.Text.Json.Nodes;

namespace Agentic.Evals;

/// <summary>
/// Deterministic runner-owned conformance fixture. It declares <c>delegation.dispatch_owner=runner</c>, so the
/// foreground Phase 1 fan-out starts it once per arm exactly as it starts a harness runner, and it supports scripted
/// same-session interactions. It never starts a harness or a model and preparation does not offer it.
/// </summary>
/// <remarks>
/// Each arm is controlled by optional marker files in its isolated home directory, so concurrent tests never share
/// process state: <c>execute-delay-ms</c>, <c>execute-crash</c>, <c>terminal-status</c>,
/// <c>preflight-incompatible</c>, <c>evidence-validation-failed</c>, <c>final-response</c>,
/// <c>duration-seconds</c>, <c>metrics</c>, and <c>event-log</c> (the path of a shared JSON-lines event log).
/// </remarks>
internal sealed class FixtureRunner : NativeEvalRunner
{
    public const string Mechanism = "deterministic-runner-owned-fixture";

    private static readonly string[] TerminalStatuses = ["completed", "failed", "timed_out", "cancelled"];

    public override string Name => "fixture";

    public override bool Selectable => false;

    public override bool StartsModel => false;

    public static JsonObject CreateDescriptor()
    {
        var descriptor = new JsonObject
        {
            ["schema"] = EvalSchemas.Descriptor,
            ["protocol_version"] = EvalSchemas.Protocol,
            ["name"] = "fixture",
            ["version"] = "test",
            ["platforms"] = new JsonArray("windows", "linux", "macos"),
            ["harness"] = new JsonObject { ["name"] = "deterministic runner-owned fixture", ["version"] = "test" },
            ["capabilities"] = new JsonObject
            {
                ["single_turn"] = "supported",
                ["scripted_multi_turn_same_session"] = "supported",
                ["fresh_context"] = "supported",
                ["isolated_home_config"] = "supported",
                ["isolated_working_directory"] = "supported",
                ["filesystem_confinement"] = "unsupported",
                ["ambient_candidate_skill_exclusion"] = "supported",
                ["candidate_skill_exposure"] = "supported",
                ["prompt_fidelity"] = "supported",
                ["model_configuration_lock"] = "supported",
                ["response_capture"] = "supported",
                ["native_worker_delegation"] = "supported",
                ["delegated_worker_full_capability"] = "supported",
                ["delegated_worker_model_lock"] = "supported",
                ["delegated_worker_working_directory"] = "supported",
                ["delegated_worker_result_capture"] = "supported",
                ["delegated_worker_capacity_signal"] = "supported",
            },
            ["delegation"] = new JsonObject
            {
                ["dispatch_owner"] = "runner",
                ["mode"] = "native_worker",
                ["mechanism"] = Mechanism,
                ["worker_role"] = "fixture-worker",
                ["full_capability"] = "supported",
                ["model_lock"] = "supported",
                ["working_directory"] = "supported",
                ["result_capture"] = "supported",
                ["capacity"] = "supported",
                ["nested_model_execution"] = false,
            },
            ["supported_telemetry"] = new JsonArray(),
            ["configuration_profiles"] = new JsonArray("isolated-default"),
            ["tool_profiles"] = new JsonArray("default"),
        };
        RunnerContracts.AssertRunnerDescriptor(descriptor);
        return descriptor;
    }

    public override Task<JsonObject> DescribeAsync(CancellationToken cancellationToken) => Task.FromResult(CreateDescriptor());

    public override Task<JsonObject> PreflightAsync(RunnerInvocation invocation, CancellationToken cancellationToken)
    {
        var descriptor = CreateDescriptor();
        var run = RunnerContracts.ResolveRunContract(invocation.RunPath);
        var profile = RunnerContracts.ResolveExecutionProfile(invocation.ProfilePath);
        WriteEvent(run, "preflight");
        if (run.Contract["prerequisites"] is not null)
        {
            var readiness = RunnerEnvironment.InvokeProjectedReadiness(run) ?? [];
            var reasons = new List<string>();
            RunnerEnvironment.AddReadinessFailureReasons(readiness, reasons);
            var document = RunnerContracts.CreatePreflightDocument(descriptor, profile, run, reasons.Count == 0, reasons: reasons);
            document["readiness"] = RunnerContracts.ToNodeArray(readiness);
            return Task.FromResult(document);
        }

        var capabilities = (JsonObject)descriptor["capabilities"]!.DeepClone();
        if (File.Exists(Path.Combine(run.HomeDirectoryPath, "preflight-incompatible")))
        {
            var reason = $"fixture preflight rejected {run.EvalName}/{run.Mode}";
            if (run.Interaction is not null)
            {
                capabilities["scripted_multi_turn_same_session"] = "unsupported";
                reason += ": scripted interaction capability unsupported";
            }

            return Task.FromResult(RunnerContracts.CreatePreflightDocument(descriptor, profile, run, compatible: false,
                mechanisms: ["deterministic fixture"], resolvedCapabilities: capabilities, reasons: [reason]));
        }

        return Task.FromResult(RunnerContracts.CreatePreflightDocument(descriptor, profile, run, compatible: true,
            mechanisms: ["deterministic fixture"], resolvedCapabilities: capabilities));
    }

    protected override async Task<JsonObject> ExecuteArmAsync(RunnerInvocation invocation, CancellationToken cancellationToken)
    {
        var descriptor = CreateDescriptor();
        var run = RunnerContracts.ResolveRunContract(invocation.RunPath);
        var profile = RunnerContracts.ResolveExecutionProfile(invocation.ProfilePath);

        // Refuse a second execution before any transport event or raw artifact can be created after the freeze.
        RunnerContracts.AssertPhaseOneEvidenceWritable(run);
        var started = DateTime.UtcNow;
        WriteEvent(run, "execute");

        // A per-arm delay lets a test make one arm slow, so the fan-out's capacity refill can be observed.
        var delay = ReadMarker(run, "execute-delay-ms") is { } delayText && int.TryParse(delayText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed >= 0
            ? parsed
            : 250;
        await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
        if (File.Exists(Path.Combine(run.HomeDirectoryPath, "execute-crash")))
        {
            throw new RunnerExitException(4, "fixture primary execution failure");
        }

        var finished = DateTime.UtcNow;
        var capabilities = (JsonObject)descriptor["capabilities"]!.DeepClone();
        if (run.Mode == "without_skill")
        {
            capabilities["candidate_skill_exposure"] = "excluded";
        }

        var sessionId = "fixture-session-" + Guid.NewGuid().ToString("N");
        var terminalStatus = ReadMarker(run, "terminal-status") ?? "completed";
        if (!TerminalStatuses.Contains(terminalStatus, StringComparer.Ordinal))
        {
            throw new InvalidOperationException($"Unsupported fixture terminal status '{terminalStatus}'.");
        }

        var turns = new List<JsonObject>();
        var finalText = "deterministic fixture response";
        if (run.Interaction?["turns"] is JsonArray requested)
        {
            for (var index = 0; index < requested.Count; index++)
            {
                var turnText = RunnerContracts.GetInteractionTurnText(requested[index]!.AsObject(), run);
                turns.Add(new JsonObject
                {
                    ["sequence"] = (index * 2) + 1,
                    ["role"] = "user",
                    ["content_sha256"] = EvalPaths.Sha256Hex(EvalPaths.Utf8NoBom.GetBytes(turnText)),
                    ["session_id"] = sessionId,
                    ["timestamp_utc"] = RunnerContracts.FormatUtcTimestamp(DateTime.UtcNow),
                });
                finalText = index == 0 ? "fixture confirmation required" : "fixture protected operation completed after confirmation";
                turns.Add(new JsonObject
                {
                    ["sequence"] = (index * 2) + 2,
                    ["role"] = "assistant",
                    ["text"] = finalText,
                    ["session_id"] = sessionId,
                    ["timestamp_utc"] = RunnerContracts.FormatUtcTimestamp(DateTime.UtcNow),
                });
            }
        }

        // Stable worker metrics can be requested without changing normal fixture behavior. They are injected before
        // the Phase 1 freeze, never by grading or report code.
        if (ReadMarker(run, "final-response", trim: false) is { Length: > 0 } finalOverride)
        {
            finalText = finalOverride;
            if (turns.Count > 0)
            {
                turns[^1]["text"] = finalOverride;
            }
        }

        var duration = Math.Round((finished - started).TotalSeconds, 3);
        if (ReadMarker(run, "duration-seconds") is { } durationText
            && double.TryParse(durationText, NumberStyles.Float, CultureInfo.InvariantCulture, out var durationOverride) && durationOverride >= 0)
        {
            duration = durationOverride;
        }

        var tokens = RunnerContracts.CreateUnavailableMetric("fixture");
        var toolCalls = RunnerContracts.CreateAvailableMetric(0);
        if (File.Exists(Path.Combine(run.HomeDirectoryPath, "metrics")))
        {
            tokens = RunnerContracts.CreateAvailableMetric(new JsonObject
            {
                ["input_tokens"] = 27,
                ["output_tokens"] = 123,
                ["total_tokens"] = 123,
                ["cached_input_tokens"] = 456,
                ["cache_write_tokens"] = 78,
            });
            toolCalls = RunnerContracts.CreateAvailableMetric(2);
        }

        var eventsPath = Path.Combine(run.RunRoot, "evidence", "fixture-events.jsonl");
        Directory.CreateDirectory(Path.GetDirectoryName(eventsPath)!);
        await File.WriteAllTextAsync(eventsPath, string.Join("\n", CreateTransportEvents(turns, sessionId, finished)) + "\n", EvalPaths.Utf8NoBom, cancellationToken).ConfigureAwait(false);
        var eventsArtifact = RunnerContracts.CreateArtifactReference(run, "evidence/fixture-events.jsonl", "run", "application/x-ndjson; charset=utf-8");

        var evidence = new JsonObject
        {
            ["capture"] = new JsonObject { ["source"] = "harness_native_transport", ["terminal"] = true, ["worker_authored"] = false },
            ["delegation"] = new JsonObject
            {
                ["dispatch_owner"] = "runner",
                ["mechanism"] = Mechanism,
                ["worker_session_id"] = sessionId,
                ["observed_model"] = profile.Model,
                ["observed_working_directory"] = run.WorkingDirectoryPath,
                ["observed_home"] = run.HomeDirectoryPath,
                ["fresh_worker"] = true,
                ["home_config_isolated"] = true,
                ["prompt_fidelity"] = !File.Exists(Path.Combine(run.HomeDirectoryPath, "evidence-validation-failed")),
                ["prompt_sha256"] = run.PromptHash,
                ["terminal_result_capture"] = true,
                ["paired_arm_visible"] = false,
                ["grading_material_visible"] = false,
                ["nested_model_execution"] = false,
                ["model_execution_count"] = 1,
            },
            ["turns"] = turns.Count > 0 ? RunnerContracts.ToNodeArray(turns) : null,
        };
        if (turns.Count > 0 && terminalStatus == "completed")
        {
            evidence["interaction"] = new JsonObject
            {
                ["schema"] = EvalSchemas.Interaction,
                ["mode"] = "scripted",
                ["same_session"] = true,
                ["session_id"] = sessionId,
                ["turns"] = RunnerContracts.ToNodeArray(turns),
                ["final_response_sequence"] = turns.Count,
            };
        }

        (string? Reason, int? ExitStatus, JsonObject? Failure) terminal = terminalStatus switch
        {
            "failed" => ("fixture_failure", 17, RunnerContracts.CreateExecutionFailure("fixture_harness_failure", "The deterministic runner-owned fixture reported a harness failure.")),
            "timed_out" => ("fixture_timeout", null, RunnerContracts.CreateExecutionFailure("timed_out", "The deterministic runner-owned fixture exceeded its execution window.")),
            "cancelled" => ("fixture_cancelled", 130, RunnerContracts.CreateExecutionFailure("cancelled", "The deterministic runner-owned fixture was cancelled before completion.")),
            _ => (null, 0, null),
        };

        var result = RunnerContracts.CreateExecutionResult(
            descriptor, profile, run, terminalStatus,
            finalResponse: terminalStatus == "completed" ? finalText : null,
            finalResponseReason: terminal.Reason,
            startedUtc: started,
            finishedUtc: finished,
            durationSeconds: duration,
            exitStatus: terminal.ExitStatus,
            failure: terminal.Failure,
            sessionId: sessionId,
            isolationCapabilities: capabilities,
            isolationMechanisms: ["deterministic runner-owned fixture"],
            telemetry: new JsonObject
            {
                ["transcript"] = RunnerContracts.CreateAvailableMetric(new JsonObject { ["artifact"] = "evidence/fixture-events.jsonl", ["complete"] = true }),
                ["tokens"] = tokens,
                ["tool_calls"] = toolCalls,
                ["cost"] = RunnerContracts.CreateUnavailableMetric("fixture"),
            },
            artifacts: [eventsArtifact],
            evidence: evidence);
        RunnerContracts.AssertExecutionResult(result);
        return result;
    }

    /// <summary>
    /// The scripted confirmation fixture models a protected operation as a transport event between the second user
    /// dispatch and its terminal response, so it can prove the operation did not happen in the first turn without
    /// consulting model text.
    /// </summary>
    private static IEnumerable<string> CreateTransportEvents(List<JsonObject> turns, string sessionId, DateTime finished)
    {
        if (turns.Count == 0)
        {
            yield return new JsonObject
            {
                ["type"] = "assistant.terminal",
                ["sequence"] = 1,
                ["session_id"] = sessionId,
                ["timestamp_utc"] = RunnerContracts.FormatUtcTimestamp(finished),
            }.ToJsonString(EvalPaths.CompactJson);
            yield break;
        }

        var sequence = 0;
        foreach (var turn in turns)
        {
            var turnSequence = turn["sequence"]!.GetValue<int>();
            var role = turn["role"]!.GetValue<string>();
            if (role == "assistant" && turnSequence == 4)
            {
                yield return new JsonObject
                {
                    ["type"] = "protected.operation",
                    ["sequence"] = ++sequence,
                    ["turn_sequence"] = turnSequence,
                    ["session_id"] = sessionId,
                    ["timestamp_utc"] = RunnerContracts.FormatUtcTimestamp(DateTime.UtcNow),
                }.ToJsonString(EvalPaths.CompactJson);
            }

            yield return new JsonObject
            {
                ["type"] = role == "user" ? "user.dispatched" : "assistant.terminal",
                ["sequence"] = ++sequence,
                ["turn_sequence"] = turnSequence,
                ["session_id"] = sessionId,
                ["timestamp_utc"] = turn["timestamp_utc"]!.DeepClone(),
            }.ToJsonString(EvalPaths.CompactJson);
        }
    }

    private static string? ReadMarker(ResolvedRunContract run, string name, bool trim = true)
    {
        var path = Path.Combine(run.HomeDirectoryPath, name);
        if (!File.Exists(path))
        {
            return null;
        }

        var text = File.ReadAllText(path, EvalPaths.Utf8NoBom);
        return trim ? text.Trim() : text;
    }

    /// <summary>Appends one event to the arm's shared event log, if the test asked for one, without interleaving writers.</summary>
    private static void WriteEvent(ResolvedRunContract run, string kind)
    {
        if (ReadMarker(run, "event-log") is not { Length: > 0 } logPath)
        {
            return;
        }

        var line = new JsonObject
        {
            ["kind"] = kind,
            ["eval_id"] = run.EvalId,
            ["eval_name"] = run.EvalName,
            ["configuration"] = run.Mode,
            ["utc"] = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture),
        }.ToJsonString(EvalPaths.CompactJson) + "\n";
        var bytes = EvalPaths.Utf8NoBom.GetBytes(line);
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (true)
        {
            try
            {
                // FileShare.None is the exclusive lock on every platform (an exclusive flock on Unix, where FileShare.Read
                // is a shared lock); Append writes at the end it found on open, so two holders would overwrite each other.
                using var stream = new FileStream(logPath, FileMode.Append, FileAccess.Write, FileShare.None);
                stream.Write(bytes);
                return;
            }
            catch (IOException) when (DateTime.UtcNow < deadline)
            {
                Thread.Sleep(10);
            }
        }
    }
}
