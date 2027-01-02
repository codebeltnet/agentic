using System.Globalization;
using System.Text.Json.Nodes;

namespace Agentic.Evals;

/// <summary>
/// OpenCode behavioral execution: one fresh <c>opencode run --format json</c> process per arm, or for a scripted
/// interaction one process per turn continued only through the exact turn-1 session id.
/// </summary>
internal sealed partial class OpenCodeEvalRunner
{
    private const string TranscriptArtifact = "evidence/opencode-events.jsonl";
    private const string ChildToolVisibility = "provider_credential_may_be_visible_to_native_child_tools; no supported child filter is exposed";

    internal sealed record TurnEvents(
        string? FinalText,
        IReadOnlyList<string> SessionIds,
        List<string> ObservedModels,
        IReadOnlyList<string> Timestamps,
        JsonObject? EventTiming,
        JsonObject EventCounts,
        JsonObject Usage,
        int ToolCalls,
        IReadOnlyList<string> Tools,
        string? FailureMessage,
        bool TerminalEventObserved,
        int StructuredEventCount,
        int ParseErrorCount);

    internal static List<string> GetEventSessionIds(JsonNode? evt)
    {
        var values = new List<string>();
        foreach (var source in new[] { evt, evt?["part"] })
        {
            foreach (var name in new[] { "sessionID", "sessionId", "session_id" })
            {
                var value = J.Str(source?[name]);
                if (!string.IsNullOrWhiteSpace(value) && !values.Contains(value)) values.Add(value);
            }
        }

        return values;
    }

    internal static List<string> GetEventModels(JsonNode? evt)
    {
        var part = evt?["part"];
        var values = new List<string>();
        static string First(JsonNode? source, params string[] names) => names.Select(name => J.Str(source?[name])).FirstOrDefault(v => v.Length > 0) ?? string.Empty;
        foreach (var source in new[] { evt, part })
        {
            var provider = First(source, "providerID", "providerId", "provider_id");
            var model = First(source, "modelID", "modelId", "model_id");
            if (!string.IsNullOrWhiteSpace(provider) && !string.IsNullOrWhiteSpace(model) && !values.Contains($"{provider}/{model}")) values.Add($"{provider}/{model}");
        }

        foreach (var source in new[] { evt, part })
        {
            foreach (var name in new[] { "model", "modelID", "modelId", "model_id" })
            {
                var value = source?[name] is JsonValue ? J.Str(source[name]) : string.Empty;
                if (!string.IsNullOrWhiteSpace(value) && !values.Contains(value) && !values.Any(v => v.EndsWith("/" + value, StringComparison.Ordinal))) values.Add(value);
            }
        }

        return values;
    }

    internal static JsonObject? GetEventTiming(IEnumerable<string> timestamps)
    {
        var parsed = new List<DateTimeOffset>();
        foreach (var timestamp in timestamps)
        {
            if (long.TryParse(timestamp, NumberStyles.Integer, CultureInfo.InvariantCulture, out var ms) && ms is >= 0 and <= 253402300799999) parsed.Add(DateTimeOffset.FromUnixTimeMilliseconds(ms));
            else if (DateTimeOffset.TryParse(timestamp, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var value)) parsed.Add(value);
        }

        if (parsed.Count == 0) return null;
        var first = parsed.Min().UtcDateTime;
        var last = parsed.Max().UtcDateTime;
        return new JsonObject
        {
            ["first_event_utc"] = first.ToString("o", CultureInfo.InvariantCulture),
            ["last_event_utc"] = last.ToString("o", CultureInfo.InvariantCulture),
            ["structured_event_span_seconds"] = Math.Max(0, Math.Round((last - first).TotalSeconds, 3)),
        };
    }

    private static JsonNode? TokenCounter(JsonNode? tokens, string name) =>
        tokens?[name] ?? (name.StartsWith("cache_", StringComparison.Ordinal) ? tokens?["cache"]?[name["cache_".Length..]] : null);

    /// <summary>Adds two JSON numbers, keeping integers integral and fractional costs exact enough for telemetry.</summary>
    internal static JsonNode Add(JsonNode? current, JsonNode value)
    {
        if (current is null) return value.DeepClone();
        var left = current.ToJsonString();
        var right = value.ToJsonString();
        if (long.TryParse(left, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var a) && long.TryParse(right, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var b))
        {
            return JsonValue.Create(a + b);
        }

        return JsonValue.Create(double.Parse(left, CultureInfo.InvariantCulture) + double.Parse(right, CultureInfo.InvariantCulture));
    }

    /// <summary>
    /// Reads one process's structured events. A scripted turn sums its step usage; a single-turn arm keeps the last
    /// reported value, as OpenCode reports cumulative usage there.
    /// </summary>
    internal static TurnEvents ReadEvents(JsonLinesParseResult parsed, List<string> warnings, bool accumulateUsage)
    {
        var text = new List<string>();
        var sessions = new List<string>();
        var models = new List<string>();
        var timestamps = new List<string>();
        var counts = new JsonObject();
        var usage = new JsonObject();
        var tools = new List<string>();
        var toolCalls = 0;
        string? failure = null;
        var terminal = false;
        void Record(string name, JsonNode? value)
        {
            if (value is null || value.GetValueKind() is not (System.Text.Json.JsonValueKind.Number)) return;
            usage[name] = accumulateUsage ? Add(usage[name], value) : value.DeepClone();
        }

        foreach (var evt in parsed.Events)
        {
            var type = J.Str(evt["type"]);
            if (string.IsNullOrWhiteSpace(type))
            {
                warnings.Add("OpenCode emitted an event without a type; it was ignored.");
                continue;
            }

            counts[type] = (J.Long(counts[type]) ?? 0) + 1;
            foreach (var id in GetEventSessionIds(evt).Where(id => !sessions.Contains(id))) sessions.Add(id);
            foreach (var model in GetEventModels(evt).Where(m => !models.Contains(m))) models.Add(model);
            foreach (var name in new[] { "timestamp", "timestamp_utc" })
            {
                var value = J.Str(evt[name]);
                if (!string.IsNullOrWhiteSpace(value) && !timestamps.Contains(value)) timestamps.Add(value);
            }

            var part = evt["part"];
            switch (type)
            {
                case "text":
                    var content = evt["text"] is not null ? J.Str(evt["text"]) : J.Str(part?["text"]);
                    if (!string.IsNullOrWhiteSpace(content)) text.Add(content);
                    break;
                case "step_finish":
                    terminal = true;
                    var tokens = part?["tokens"] ?? evt["tokens"];
                    if (tokens is not null)
                    {
                        foreach (var name in new[] { "input", "output", "reasoning", "cache_read", "cache_write" }) Record(name, TokenCounter(tokens, name));
                    }

                    Record("cost", part?["cost"] ?? evt["cost"]);
                    break;
                case "tool_use":
                    toolCalls++;
                    tools.Add(part?["tool"] is not null ? J.Str(part["tool"]) : J.Str(evt["tool"]));
                    break;
                case "error":
                    if (evt["message"] is not null)
                    {
                        failure = J.Str(evt["message"]);
                    }
                    else if (part?["message"] is not null)
                    {
                        failure = J.Str(part["message"]);
                    }
                    else
                    {
                        failure = "OpenCode emitted an error.";
                    }
                    break;
                case "session.completed" or "run.completed" or "done":
                    terminal = true;
                    break;
                case "step_start" or "reasoning":
                    break;
                default:
                    warnings.Add($"Unknown OpenCode event '{type}' was preserved as a warning.");
                    break;
            }
        }

        return new TurnEvents(text.Count > 0 ? string.Concat(text) : null, sessions, models, timestamps, GetEventTiming(timestamps), counts, usage, toolCalls, tools,
            failure, terminal, parsed.Events.Count, parsed.Errors.Count);
    }

    private sealed record Execution(Inputs Logical, Projection Projection, ResolvedExternalCommand Command, ResolvedExternalCommand? Sandbox, Dictionary<string, string> Environment, bool V2)
    {
        public Inputs Physical => Projection.Inputs;

        public bool HardFilesystem => Sandbox is not null;
    }

    private static async Task<RunnerProcessResult> InvokeTurnAsync(Execution execution, IReadOnlyList<string> arguments, byte[] input, int timeoutSeconds, CancellationToken cancellationToken)
    {
        var run = execution.Physical.Run;
        var command = execution.Command;
        var progress = RunnerProgress.GetModelProgressContext("opencode", ProgressPhase);
        if (execution.Sandbox is { } sandbox && OperatingSystem.IsLinux())
        {
            var inside = RunnerEnvironment.ConvertToLinuxSandboxEnvironment(execution.Environment, run.RunRoot);
            var prefix = RunnerEnvironment.GetLinuxSandboxArguments(run, command, inside);
            return await RunnerEnvironment.InvokeProcessAsync(sandbox.FileName, [.. prefix, .. arguments], run.WorkingDirectoryPath, execution.Environment, input, timeoutSeconds,
                progressContext: progress, utf8Output: true, cancellationToken: cancellationToken).ConfigureAwait(false);
        }

        if (execution.Sandbox is { } macSandbox && OperatingSystem.IsMacOS())
        {
            var profile = RunnerEnvironment.WriteMacosSandboxProfile(run, command);
            return await RunnerEnvironment.InvokeProcessAsync(macSandbox.FileName, ["-f", profile, "--", command.FileName, .. command.Prefix, .. arguments], run.WorkingDirectoryPath,
                execution.Environment, input, timeoutSeconds, progressContext: progress, utf8Output: true, cancellationToken: cancellationToken).ConfigureAwait(false);
        }

        return await InvokeCliAsync(command, arguments, run, execution.Environment, input, timeoutSeconds, cancellationToken).ConfigureAwait(false);
    }

    internal sealed record SessionExport(string Json, string Model, string Variant);

    /// <summary>
    /// OpenCode v2 proves each turn from its native session export: the exact successful session in the projected
    /// working directory, one more user prompt carrying exactly this turn's text, and the selected model and variant.
    /// </summary>
    private static async Task<SessionExport> ReadV2SessionEvidenceAsync(Execution execution, string sessionId, string prompt, int turn, CancellationToken cancellationToken)
    {
        var export = await InvokeTurnAsync(execution, ["--standalone", "session", "export", sessionId], [], 30, cancellationToken).ConfigureAwait(false);
        if (export.TimedOut || export.ExitCode != 0)
        {
            throw new InvalidOperationException($"OpenCode v2 session export did not succeed for turn {turn} (exit={export.ExitCode}, timed_out={(export.TimedOut ? "True" : "False")}).");
        }

        return VerifyV2SessionExport(export.Stdout, execution.Physical, OperatingSystem.IsLinux() && execution.HardFilesystem, sessionId, prompt, turn);
    }

    internal static SessionExport VerifyV2SessionExport(string json, Inputs physical, bool linuxVisible, string sessionId, string prompt, int turn)
    {
        JsonNode? session;
        try
        {
            session = JsonNode.Parse(json);
        }
        catch (System.Text.Json.JsonException ex)
        {
            throw new InvalidOperationException($"OpenCode v2 session export for turn {turn} was not JSON: {ex.Message}");
        }

        var info = session?["info"];
        var directory = RunnerEnvironment.GetSandboxVisiblePath(physical.Run.WorkingDirectoryPath, physical.Run.RunRoot, linuxVisible);
        if (J.Str(info?["id"]) != sessionId || J.Str(info?["outcome"]) != "succeeded" || !IsEmpty(info?["parentID"]) || !IsEmpty(info?["fork"])
            || !PathEqual(directory, J.Str(info?["location"]?["directory"])))
        {
            throw new InvalidOperationException($"OpenCode v2 export did not prove the expected successful session and working directory for turn {turn}.");
        }

        var messages = J.Items(session?["messages"]);
        var users = messages.Where(m => J.Str(m?["type"]) == "user").ToList();
        var assistant = messages.LastOrDefault(m => J.Str(m?["type"]) == "assistant");
        if (users.Count != turn || assistant is null)
        {
            throw new InvalidOperationException($"OpenCode v2 export recorded {users.Count} user prompts instead of {turn} or omitted the assistant turn.");
        }

        var observedPrompt = J.Str(users[^1]?["text"]);
        if (observedPrompt != prompt)
        {
            throw new InvalidOperationException($"OpenCode v2 export changed the prompt for turn {turn} (expected {prompt.Length} characters, observed {observedPrompt.Length}).");
        }

        var selection = GetV2ModelSelection(physical.Profile);
        foreach (var observed in new[] { info?["model"], assistant["model"] })
        {
            if (J.Str(observed?["providerID"]) != selection.Provider || J.Str(observed?["id"]) != selection.Id
                || (selection.Variant.Length > 0 && J.Str(observed?["variant"]) != selection.Variant))
            {
                throw new InvalidOperationException($"OpenCode v2 export did not prove the selected model '{selection.Selector}' for turn {turn}.");
            }
        }

        return new SessionExport(json, physical.Profile.Model, J.Str(info?["model"]?["variant"]));
    }

    private static bool IsEmpty(JsonNode? node) => node is null || (node is JsonValue value && value.TryGetValue<bool>(out var b) ? !b : J.Str(node).Length == 0);

    private static JsonObject WriteCapture(ResolvedRunContract logical, string relativePath, string text)
    {
        var path = Path.Combine(logical.RunRoot, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text, EvalPaths.Utf8NoBom);
        return RunnerContracts.CreateArtifactReference(logical, relativePath, "run", RunnerContracts.GetMediaType(relativePath));
    }

    private static JsonObject Credential(Inputs inputs)
    {
        var provider = GetModelProvider(inputs.Profile.Model);
        return new JsonObject
        {
            ["model_provider"] = provider,
            ["provider_environment_variables"] = RunnerContracts.ToStringArray(GetAuthenticationVariables(inputs.Profile.Model)),
            ["unrelated_environment_excluded"] = true,
            ["child_tool_visibility"] = ChildToolVisibility,
            ["value_observed"] = false,
        };
    }

    private static JsonObject AmbientSkillPolicy(Execution execution, JsonObject policy, SkillRoots skills) => new()
    {
        ["mechanism"] = J.Str(policy["mechanism"]),
        ["permission_skill"] = policy["configured_permission_skill"]?.DeepClone(),
        ["external_skill_scans_disabled"] = J.Bool(policy["external_skill_scans_disabled"], false),
        ["claude_code_skill_scans_disabled"] = J.Bool(policy["claude_code_skill_scans_disabled"], false),
        ["ambient_skill_roots_hidden"] = skills.AmbientSkills.Count == 0,
        ["candidate_skill_exposed"] = execution.Physical.Run.CandidateSkillExposed,
        ["candidate_skill_physical_path"] = execution.Physical.Run.CandidateSkillExposed ? execution.Projection.PhysicalSkillDirectory ?? string.Empty : null,
    };

    private static JsonObject? FindArtifact(IEnumerable<JsonObject> artifacts, string path) => artifacts.FirstOrDefault(a => J.Str(a["path"]) == path);

    private static async Task<JsonObject> ExecuteAsync(Inputs inputs, CancellationToken cancellationToken)
    {
        string? cachePath = null;
        try
        {
            var cached = FindCachedPreflight(inputs, out cachePath);
            var preflightSource = cached?.Source ?? "fresh_preflight";
            var preflight = cached?.Document ?? await GetPreflightAsync(inputs, cancellationToken).ConfigureAwait(false);
            var started = DateTime.UtcNow;
            var sessionId = Guid.NewGuid().ToString("D");
            var descriptor = CreateDescriptor();
            descriptor["harness"] = preflight["harness"]?.DeepClone();
            var v2 = RunnerEnvironment.IsOpenCodeV2Version(J.Str(preflight["harness"]?["version"]));
            if (J.Str(preflight["status"]) != "compatible")
            {
                var finished = DateTime.UtcNow;
                return RunnerContracts.CreateExecutionResult(descriptor, inputs.Profile, inputs.Run, "incompatible", finalResponseReason: "preflight_incompatible", startedUtc: started,
                    finishedUtc: finished, durationSeconds: (finished - started).TotalSeconds,
                    failure: RunnerContracts.CreateExecutionFailure("incompatible", string.Join("; ", J.Items(preflight["reasons"]).Select(J.Str))), sessionId: sessionId,
                    isolationCapabilities: new JsonObject(), isolationMechanisms: ["preflight-only"],
                    evidence: new JsonObject { ["preflight"] = preflight.DeepClone(), ["preflight_source"] = preflightSource, ["resume"] = false });
            }

            if (RunnerEnvironment.FindStagedReadinessFailure(inputs.Run, verifyFixture: true) is { } staged)
            {
                return RunnerEnvironment.CreateReadinessFailureResult(descriptor, inputs.Run, inputs.Profile, [staged], sessionId, started);
            }

            if (inputs.Run.Interaction is not null)
            {
                var continuation = Continuation.FromPreflight(preflight["protocol_observations"]?["scripted_multi_turn_same_session"]);
                if (ResolveCommand() is null || !continuation.Available)
                {
                    var finished = DateTime.UtcNow;
                    return RunnerContracts.CreateExecutionResult(descriptor, inputs.Profile, inputs.Run, "incompatible", finalResponseReason: "preflight_incompatible", startedUtc: started,
                        finishedUtc: finished, durationSeconds: (finished - started).TotalSeconds,
                        failure: RunnerContracts.CreateExecutionFailure("incompatible", continuation.Reason ?? "OpenCode exact-session continuation was not proven by installed help."),
                        sessionId: Guid.NewGuid().ToString("D"), isolationCapabilities: new JsonObject(), isolationMechanisms: ["preflight-only"],
                        evidence: new JsonObject { ["preflight"] = preflight.DeepClone(), ["resume"] = false });
                }

                return await RunProjectedAsync(inputs, descriptor, preflight, preflightSource, v2, sessionId, started,
                    (execution, home, policy, skills) => ExecuteScriptedAsync(execution, descriptor, preflight, preflightSource, continuation, home, policy, skills, started, cancellationToken),
                    cancellationToken).ConfigureAwait(false);
            }

            return await RunProjectedAsync(inputs, descriptor, preflight, preflightSource, v2, sessionId, started,
                (execution, home, policy, skills) => ExecuteSingleAsync(execution, descriptor, preflight, preflightSource, home, policy, skills, sessionId, cancellationToken),
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            try
            {
                if (cachePath is not null && File.Exists(cachePath)) File.Delete(cachePath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Best-effort cleanup of the temporary OpenCode preflight cache file.
            }
        }
    }

    private delegate Task<(JsonObject Result, DateTime Finished)> ProjectedBody(Execution execution, HomeIsolation home, JsonObject policy, SkillRoots skills);

    /// <summary>
    /// Projects the arm, proves readiness and the physical home/config/skill isolation, runs the body, then always removes
    /// the candidate, syncs task output back, removes the projection and records the cleanup in the result.
    /// </summary>
    private static async Task<JsonObject> RunProjectedAsync(Inputs inputs, JsonObject descriptor, JsonObject preflight, string preflightSource, bool v2, string sessionId,
        DateTime started, ProjectedBody body, CancellationToken cancellationToken)
    {
        var command = ResolveCommand() ?? throw new InvalidOperationException("The OpenCode CLI executable is not available on PATH.");
        Projection? projection = null;
        Dictionary<string, string>? environment = null;
        JsonObject? result = null;
        DateTime? finished = null;
        try
        {
            projection = CreateProjection(inputs);
            var readiness = InvokeReadiness(projection.Inputs, command) ?? [];
            if (readiness.Any(r => J.Str(r["status"]) != "ready"))
            {
                return RunnerEnvironment.CreateReadinessFailureResult(descriptor, inputs.Run, inputs.Profile, readiness, inputs.Run.Interaction is null ? sessionId : Guid.NewGuid().ToString("D"), started);
            }

            environment = CreateEnvironment(projection.Inputs, v2: v2);
            var runtimeHome = await GetRuntimeHomeAsync(command, projection.Inputs.Run, environment, v2, cancellationToken).ConfigureAwait(false);
            var home = ObserveHomeIsolation(projection.Inputs.Run, environment, runtimeHome);
            var policy = ObserveSkillPolicy(projection.Inputs.Run, environment);
            var skills = ObserveSkillRoots(projection.Inputs.Run);
            var reasons = new List<string>();
            if (!home.Valid) reasons.Add(home.Reason);
            if (!PolicyProven(policy)) reasons.Add(J.Str(policy["reason"]));
            if (!skills.Valid) reasons.Add(skills.Reason ?? string.Empty);
            if (reasons.Count > 0)
            {
                result = CreateIsolationFailure(inputs, descriptor, preflight, projection, environment, home, policy, skills, preflightSource, reasons,
                    inputs.Run.Interaction is null ? sessionId : Guid.NewGuid().ToString("D"), started);
                return result;
            }

            var sandbox = ResolveSandbox();
            (result, var bodyFinished) = await body(new Execution(inputs, projection, command, sandbox, environment, v2), home, policy, skills).ConfigureAwait(false);
            finished = bodyFinished;
            if (readiness.Count > 0 && result["evidence"] is JsonObject evidence) evidence["readiness"] = J.Array(readiness);
            return result;
        }
        finally
        {
            if (projection is not null)
            {
                try
                {
                    RemoveProjectedCandidateSkill(projection);
                    if (environment is not null && !RunnerContracts.IsGraderRun(inputs.Run)) SyncProjectedRepository(projection);
                }
                finally
                {
                    RemoveProjection(projection);
                    if (result?["evidence"] is JsonObject evidence)
                    {
                        if (evidence["execution_paths"] is JsonObject paths) paths["projection_cleanup"] = "removed";
                        if (evidence["timing"] is JsonObject timing && finished is { } end)
                        {
                            var cleanupFinished = DateTime.UtcNow;
                            timing["projection_cleanup_duration_seconds"] = Math.Round((cleanupFinished - end).TotalSeconds, 3);
                            timing["total_runner_execution_seconds"] = Math.Round((cleanupFinished - started).TotalSeconds, 3);
                        }
                    }
                }
            }
        }
    }

    private static JsonObject CreateIsolationFailure(Inputs logical, JsonObject descriptor, JsonObject preflight, Projection projection, Dictionary<string, string> environment,
        HomeIsolation home, JsonObject policy, SkillRoots skills, string preflightSource, IReadOnlyList<string> reasons, string sessionId, DateTime started)
    {
        var finished = DateTime.UtcNow;
        var message = reasons.Count > 0 ? string.Join("; ", reasons) : "OpenCode isolation could not be proven before model execution.";
        var evidence = new JsonObject
        {
            ["preflight"] = preflight.DeepClone(),
            ["preflight_source"] = preflightSource,
            ["execution_paths"] = CreateExecutionPaths(logical, projection, environment, home),
            ["effective_home"] = home.ToEvidence(),
            ["skill_policy"] = policy.DeepClone(),
            ["skill_isolation"] = skills.ToEvidence(),
            ["candidate_skill_exposure"] = CreateCandidateSkillExposure(logical, projection, skills),
            ["resume"] = false,
            ["native_execution_started"] = false,
            ["delegation"] = new JsonObject
            {
                ["dispatch_owner"] = "runner", ["worker_session_id"] = sessionId, ["fresh_worker"] = true, ["home_config_isolated"] = false, ["prompt_fidelity"] = false,
                ["paired_arm_visible"] = false, ["grading_material_visible"] = false, ["nested_model_execution"] = false, ["model_execution_count"] = 0,
            },
        };
        return RunnerContracts.CreateExecutionResult(descriptor, logical.Profile, logical.Run, "incompatible", finalResponseReason: "isolation_incompatible", startedUtc: started,
            finishedUtc: finished, durationSeconds: (finished - started).TotalSeconds, failure: RunnerContracts.CreateExecutionFailure("opencode_isolation_incompatible", message),
            sessionId: sessionId, isolationCapabilities: new JsonObject(), isolationMechanisms: ["physical home/config/skill isolation was not proven; model execution was not started"],
            warnings: ["OpenCode model execution was not started because the physical home/config/skill isolation contract failed closed."], evidence: evidence);
    }

    private static JsonObject Delegation(Execution execution, HomeIsolation home, string sessionId, string observedModel, bool terminalCapture) => new()
    {
        ["dispatch_owner"] = "runner",
        ["mechanism"] = Mechanism,
        ["worker_session_id"] = sessionId,
        ["observed_model"] = observedModel,
        ["observed_working_directory"] = execution.Projection.PhysicalWorkingDirectory,
        ["observed_home"] = execution.Projection.PhysicalHomeDirectory,
        ["effective_runtime_home"] = home.Runtime.Home ?? string.Empty,
        ["effective_opencode_config_root"] = execution.Environment.GetValueOrDefault("OPENCODE_CONFIG_DIR", string.Empty),
        ["fresh_worker"] = true,
        ["home_config_isolated"] = true,
        ["prompt_fidelity"] = true,
        ["prompt_sha256"] = execution.Logical.Run.PromptHash,
        ["terminal_result_capture"] = terminalCapture,
        ["paired_arm_visible"] = false,
        ["grading_material_visible"] = false,
        ["nested_model_execution"] = false,
        ["model_execution_count"] = 1,
    };

    private static JsonObject Telemetry(JsonObject usage, int toolCalls, bool complete) => new()
    {
        ["transcript"] = RunnerContracts.CreateAvailableMetric(new JsonObject { ["artifact"] = TranscriptArtifact, ["complete"] = complete }),
        ["tokens"] = usage.Count == 0 ? RunnerContracts.CreateUnavailableMetric("opencode_did_not_expose_usage") : RunnerContracts.CreateAvailableMetric(usage),
        ["tool_calls"] = RunnerContracts.CreateAvailableMetric(toolCalls),
        ["cost"] = usage["cost"] is { } cost ? RunnerContracts.CreateAvailableMetric(cost) : RunnerContracts.CreateUnavailableMetric("opencode_did_not_expose_cost"),
    };

    private static string SandboxEvidence(Execution execution)
    {
        if (!execution.HardFilesystem) return "unavailable";
        return OperatingSystem.IsLinux() ? "bwrap" : "sandbox-exec";
    }

    private static async Task<(JsonObject Result, DateTime Finished)> ExecuteSingleAsync(Execution execution, JsonObject descriptor, JsonObject preflight, string preflightSource,
        HomeIsolation home, JsonObject policy, SkillRoots skills, string sessionId, CancellationToken cancellationToken)
    {
        var logical = execution.Logical;
        var model = logical.Profile.Model;
        var arguments = CreateCliArguments(execution.Physical, OperatingSystem.IsLinux() && execution.HardFilesystem, execution.V2);
        var process = await InvokeTurnAsync(execution, arguments, execution.Physical.Run.PromptBytes, logical.Profile.TimeoutSeconds, cancellationToken).ConfigureAwait(false);
        var artifacts = new List<JsonObject>
        {
            WriteCapture(logical.Run, TranscriptArtifact, process.Stdout),
            WriteCapture(logical.Run, "evidence/opencode-stderr.txt", process.Stderr),
        };
        var parsed = RunnerContracts.ParseJsonLines(process.Stdout);
        var warnings = parsed.Errors.Select(error => $"OpenCode event parse error: {error}").ToList();
        var events = ReadEvents(parsed, warnings, accumulateUsage: false);
        var exactSession = events.SessionIds.Count == 1 ? events.SessionIds[0] : null;
        if (!string.IsNullOrWhiteSpace(exactSession)) sessionId = exactSession;
        SessionExport? export = null;
        JsonObject? exportArtifact = null;
        string? exportFailure = null;
        if (execution.V2 && !process.TimedOut && process.ExitCode == 0 && events.FailureMessage is null && parsed.Errors.Count == 0 && events.TerminalEventObserved && exactSession is not null)
        {
            try
            {
                export = await ReadV2SessionEvidenceAsync(execution, exactSession, EvalPaths.Utf8NoBom.GetString(execution.Physical.Run.PromptBytes), 1, cancellationToken).ConfigureAwait(false);
                exportArtifact = WriteCapture(logical.Run, "evidence/opencode-session.json", export.Json);
                artifacts.Add(exportArtifact);
                if (!events.ObservedModels.Contains(export.Model)) events.ObservedModels.Add(export.Model);
            }
            catch (InvalidOperationException ex)
            {
                exportFailure = ex.Message;
            }
        }

        var status = "completed";
        string? reason = null;
        JsonObject? failure = null;
        void Incompatible(string message)
        {
            status = "incompatible";
            reason = "native_interaction_incompatible";
            failure = RunnerContracts.CreateExecutionFailure("native_interaction_incompatible", message);
        }

        if (process.TimedOut)
        {
            status = "timed_out";
            reason = "opencode_timeout";
            failure = RunnerContracts.CreateExecutionFailure("timed_out", "OpenCode did not finish before timeout_seconds.");
        }
        else if (process.ExitCode != 0 || events.FailureMessage is not null)
        {
            status = "failed";
            reason = "opencode_failure";
            failure = RunnerContracts.CreateExecutionFailure("opencode_failure", events.FailureMessage ?? string.Empty);
        }
        else if (parsed.Errors.Count > 0) Incompatible("OpenCode single-turn execution did not produce a complete structured JSON event stream.");
        else if (events.SessionIds.Count != 1) Incompatible("OpenCode single-turn execution did not expose exactly one non-empty session id in structured events.");
        else if (events.ObservedModels.Any(m => m != model)) Incompatible($"OpenCode single-turn execution reported a model different from the requested model '{model}'.");
        else if (!events.TerminalEventObserved) Incompatible("OpenCode single-turn execution did not emit a terminal structured event.");
        else if (execution.V2 && exportArtifact is null) Incompatible(exportFailure ?? string.Empty);
        else if (string.IsNullOrWhiteSpace(events.FinalText))
        {
            reason = "opencode_did_not_return_final_response";
            warnings.Add("OpenCode exited successfully without a text response.");
        }

        List<string> mechanisms = ["opencode run --format json", "--auto", "isolated OPENCODE_CONFIG_DIR", "isolated OPENCODE_CONFIG", "isolated HOME/XDG roots",
            "repository-owned project configuration preserved", "prompt on stdin", "no session continuation"];
        if (execution.V2) mechanisms.Add("private standalone server and native session export");
        if (execution.HardFilesystem)
        {
            mechanisms.Add($"external {execution.Sandbox!.Source} filesystem sandbox");
        }
        else
        {
            mechanisms.Add("pragmatic process/environment isolation without hard filesystem confinement");
            warnings.Add("Hard filesystem confinement was unavailable; the completed arm is reported as pragmatic isolation.");
        }

        var observedModel = events.ObservedModels.Count == 0 ? model : events.ObservedModels[^1];
        var terminalCapture = status == "completed" && events.SessionIds.Count == 1 && !process.TimedOut && !string.IsNullOrWhiteSpace(process.Stdout) && events.TerminalEventObserved;
        var turnTiming = new JsonObject
        {
            ["turn"] = 1, ["invocation"] = "fresh", ["process_duration_seconds"] = process.DurationSeconds, ["cli_startup_and_execution_duration_seconds"] = process.DurationSeconds,
        };
        if (events.EventTiming is not null) turnTiming["event_timing"] = events.EventTiming;
        var evidence = new JsonObject
        {
            ["execution_paths"] = CreateExecutionPaths(logical, execution.Projection, execution.Environment, home),
            [AgenticCliEvidence.Key] = AgenticCliEvidence.Observe(execution.Projection.PhysicalHomeDirectory, null),
            ["event_counts"] = events.EventCounts,
            ["commands"] = new JsonArray([.. events.Tools.Select(tool => (JsonNode)new JsonObject { ["tool"] = tool })]),
            ["observed_session_ids"] = RunnerContracts.ToStringArray(events.SessionIds),
            ["prompt_first_input"] = true,
            ["resume"] = false,
            ["model_argument"] = model,
            ["observed_model"] = observedModel,
            ["observed_models"] = RunnerContracts.ToStringArray(events.ObservedModels),
            ["sandbox"] = SandboxEvidence(execution),
            ["project_configuration"] = "repository_owned_project_config_preserved",
            ["disable_project_config_environment"] = false,
            ["credential"] = Credential(logical),
            ["candidate_skill_exposure"] = CreateCandidateSkillExposure(logical, execution.Projection, skills),
            ["effective_home"] = home.ToEvidence(),
            ["skill_policy"] = policy.DeepClone(),
            ["skill_isolation"] = skills.ToEvidence(),
            ["ambient_skill_policy"] = AmbientSkillPolicy(execution, policy, skills),
            ["timing"] = new JsonObject
            {
                ["preflight"] = preflight["timing"]?.DeepClone(),
                ["preflight_source"] = preflightSource,
                ["projection_setup_duration_seconds"] = execution.Projection.SetupDurationSeconds,
                ["native_cli_process_total_seconds"] = process.DurationSeconds,
                ["turns"] = new JsonArray(turnTiming),
                ["total_runner_execution_seconds"] = process.DurationSeconds,
            },
            ["capture"] = new JsonObject
            {
                ["source"] = "harness_native_transport",
                ["terminal"] = terminalCapture,
                ["worker_authored"] = false,
                ["artifact"] = TranscriptArtifact,
                ["sha256"] = FindArtifact(artifacts, TranscriptArtifact)?["sha256"]?.DeepClone(),
            },
            ["delegation"] = Delegation(execution, home, sessionId, observedModel, terminalCapture),
        };
        if (exportArtifact is not null)
        {
            evidence["session_export"] = J.Str(exportArtifact["path"]);
            evidence["observed_variant"] = export!.Variant;
        }

        var result = RunnerContracts.CreateExecutionResult(descriptor, logical.Profile, logical.Run, status, events.FinalText, reason, process.StartedUtc, process.FinishedUtc,
            process.DurationSeconds, process.TimedOut ? null : process.ExitCode, failure, sessionId, GetCapabilityMap(logical.Run, execution.HardFilesystem), mechanisms,
            new JsonObject
            {
                ["status"] = "accepted_request",
                ["reason"] = "OpenCode accepted the requested runner-native model selector and configuration but did not expose concrete backend resolution.",
                ["observations"] = new JsonObject { ["model"] = model, ["reasoning_effort"] = logical.Profile.ReasoningEffort },
            },
            Telemetry(events.Usage, events.ToolCalls, complete: true), artifacts, warnings, evidence: evidence);
        return (result, process.FinishedUtc);
    }

    internal static string GetFutureTurnCanary(ResolvedRunContract run)
    {
        var seed = string.IsNullOrWhiteSpace(run.InteractionHash) ? EvalPaths.FileSha256Hex(run.InteractionPath!) : run.InteractionHash;
        return "CODEBELT_FUTURE_TURN_CANARY_" + seed[..Math.Min(16, seed.Length)].ToUpperInvariant();
    }

    internal static bool CanaryInTree(string root, string canary)
    {
        if (string.IsNullOrWhiteSpace(canary) || !Directory.Exists(root)) return false;
        foreach (var file in Directory.EnumerateFiles(root, "*", AllEntries))
        {
            if (Path.GetFileName(file).Contains(canary, StringComparison.OrdinalIgnoreCase)) return true;
            try
            {
                if (File.ReadAllText(file, EvalPaths.Utf8NoBom).Contains(canary, StringComparison.Ordinal)) return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Best-effort canary scan skips locked or unreadable files in the workspace tree.
            }
        }

        return false;
    }

    private static async Task<(JsonObject Result, DateTime Finished)> ExecuteScriptedAsync(Execution execution, JsonObject descriptor, JsonObject preflight, string preflightSource,
        Continuation continuation, HomeIsolation home, JsonObject policy, SkillRoots skills, DateTime started, CancellationToken cancellationToken)
    {
        var logical = execution.Logical;
        var model = logical.Profile.Model;
        var turns = J.Items(logical.Run.Interaction!["turns"]).OfType<JsonObject>().ToList();
        var baseArguments = CreateCliArguments(execution.Physical, OperatingSystem.IsLinux() && execution.HardFilesystem, execution.V2);
        var turnRecords = new JsonArray();
        var nativeTurns = new List<JsonObject>();
        var rawStdout = new List<string>();
        var rawStderr = new List<string>();
        var artifacts = new List<JsonObject>();
        var warnings = new List<string>();
        var failures = new List<string>();
        var eventCounts = new JsonObject();
        var observedModels = new List<string>();
        var usage = new JsonObject();
        var toolCalls = 0;
        string? capturedSessionId = null;
        string? finalText = null;
        RunnerProcessResult? firstProcess = null;
        RunnerProcessResult? lastProcess = null;
        var status = "completed";
        string? failureCode = null;
        string? failureMessage = null;
        var turnTimings = new List<JsonObject>();
        var canary = GetFutureTurnCanary(logical.Run);
        var interactionSources = turns.Select(t => J.Str(t["source"])).Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => MapToPhysical(logical.Run, execution.Projection, EvalPaths.ResolveContainedPath(logical.Run.RunRoot, s, "interaction turn source", "File")))
            .OfType<string>().Distinct().ToList();
        var interactionJson = logical.Run.InteractionPath is null ? null : MapToPhysical(logical.Run, execution.Projection, logical.Run.InteractionPath);
        var interactionProjected = interactionJson is not null && File.Exists(interactionJson);
        var sourcesProjected = interactionSources.Any(p => File.Exists(p) || Directory.Exists(p));
        var canaryInProjection = CanaryInTree(execution.Projection.Root, canary);
        var canaryInEnvironment = execution.Environment.Values.Any(v => v.Contains(canary, StringComparison.OrdinalIgnoreCase));
        var turnOneInputHasCanary = false;
        var turnOneArgumentsHaveCanary = false;
        var turnTwoAfterTurnOne = false;

        for (var index = 0; index < turns.Count; index++)
        {
            var turnText = RunnerContracts.GetInteractionTurnText(turns[index], logical.Run);
            List<string> arguments = [.. baseArguments];
            string? targetSessionId = null;
            if (index > 0)
            {
                targetSessionId = capturedSessionId;
                if (string.IsNullOrWhiteSpace(targetSessionId))
                {
                    failures.Add("session_id_unobservable");
                    status = "incompatible";
                    failureCode = "native_interaction_incompatible";
                    failureMessage = "OpenCode turn 1 did not expose an exact session id, so no continuation invocation was started.";
                    break;
                }

                arguments.AddRange(continuation.Arguments(targetSessionId));
            }
            else
            {
                turnOneInputHasCanary = turnText.Contains(canary, StringComparison.OrdinalIgnoreCase);
                turnOneArgumentsHaveCanary = arguments.Any(a => a.Contains(canary, StringComparison.OrdinalIgnoreCase));
            }

            RunnerProcessResult process;
            try
            {
                process = await InvokeTurnAsync(execution, arguments, EvalPaths.Utf8NoBom.GetBytes(turnText), logical.Profile.TimeoutSeconds, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is InvalidOperationException or IOException or System.ComponentModel.Win32Exception)
            {
                failures.Add("transport_failure");
                status = "failed";
                failureCode = "opencode_failure";
                failureMessage = ex.Message;
                break;
            }

            firstProcess ??= process;
            lastProcess = process;
            rawStdout.Add(process.Stdout);
            rawStderr.Add(process.Stderr);
            var turnNumber = index + 1;
            artifacts.Add(WriteCapture(logical.Run, $"evidence/opencode-turn-{turnNumber}-events.jsonl", process.Stdout));
            artifacts.Add(WriteCapture(logical.Run, $"evidence/opencode-turn-{turnNumber}-stderr.txt", process.Stderr));
            var parsed = RunnerContracts.ParseJsonLines(process.Stdout);
            warnings.AddRange(parsed.Errors.Select(error => $"OpenCode turn {turnNumber} event parse error: {error}"));
            var events = ReadEvents(parsed, warnings, accumulateUsage: true);
            var observedSession = events.SessionIds.Count == 1 ? events.SessionIds[0] : null;
            SessionExport? export = null;
            JsonObject? exportArtifact = null;
            string? exportFailure = null;
            if (execution.V2 && !process.TimedOut && process.ExitCode == 0 && events.TerminalEventObserved && observedSession is not null && (index == 0 || observedSession == targetSessionId))
            {
                try
                {
                    export = await ReadV2SessionEvidenceAsync(execution, observedSession, turnText, turnNumber, cancellationToken).ConfigureAwait(false);
                    exportArtifact = WriteCapture(logical.Run, $"evidence/opencode-turn-{turnNumber}-session.json", export.Json);
                    artifacts.Add(exportArtifact);
                    if (!events.ObservedModels.Contains(export.Model)) events.ObservedModels.Add(export.Model);
                }
                catch (InvalidOperationException ex)
                {
                    exportFailure = ex.Message;
                }
            }

            var invocation = index == 0 ? "fresh" : "explicit_session_resume";
            var timing = new JsonObject
            {
                ["turn"] = turnNumber, ["invocation"] = invocation, ["process_duration_seconds"] = process.DurationSeconds,
                ["cli_startup_and_execution_duration_seconds"] = process.DurationSeconds,
            };
            if (events.EventTiming is not null) timing["event_timing"] = events.EventTiming.DeepClone();
            turnTimings.Add(timing);
            foreach (var (name, count) in events.EventCounts) eventCounts[name] = (J.Long(eventCounts[name]) ?? 0) + (J.Long(count) ?? 0);
            toolCalls += events.ToolCalls;
            foreach (var observed in events.ObservedModels.Where(m => !observedModels.Contains(m))) observedModels.Add(observed);
            foreach (var (name, value) in events.Usage) usage[name] = Add(usage[name], value!);

            string modelSource;
            if (exportArtifact is not null)
            {
                modelSource = "session_export";
            }
            else if (events.ObservedModels.Count > 0)
            {
                modelSource = "structured_event";
            }
            else
            {
                modelSource = "cli_argument";
            }

            var nativeTurn = new JsonObject
            {
                ["turn"] = turnNumber,
                ["invocation"] = invocation,
                ["arguments"] = RunnerContracts.ToStringArray(arguments),
                ["requested_model"] = model,
                ["observed_models"] = RunnerContracts.ToStringArray(events.ObservedModels),
                ["model_source"] = modelSource,
                ["session_ids_observed"] = RunnerContracts.ToStringArray(events.SessionIds),
                ["session_id"] = observedSession,
                ["target_session_id"] = targetSessionId,
                ["target_session_match"] = index == 0 ? null : observedSession == targetSessionId,
                ["terminal_assistant_response"] = !string.IsNullOrWhiteSpace(events.FinalText),
                ["terminal_event_observed"] = events.TerminalEventObserved,
                ["structured_event_count"] = events.StructuredEventCount,
                ["structured_parse_errors"] = events.ParseErrorCount,
                ["structured_output"] = "json",
                ["working_directory"] = execution.Physical.Run.WorkingDirectoryPath,
                ["home"] = execution.Physical.Run.HomeDirectoryPath,
                ["effective_runtime_home"] = home.Runtime.Home ?? string.Empty,
                ["effective_runtime_home_source"] = home.Runtime.Source,
                ["config_directory"] = execution.Environment.GetValueOrDefault("OPENCODE_CONFIG_DIR", string.Empty),
                ["config_file"] = execution.Environment.GetValueOrDefault("OPENCODE_CONFIG", string.Empty),
                ["skill_policy"] = policy["configured_permission_skill"]?.DeepClone(),
                ["candidate_skill_exposed"] = execution.Physical.Run.CandidateSkillExposed,
                ["process_duration_seconds"] = process.DurationSeconds,
                ["cli_startup_and_execution_duration_seconds"] = process.DurationSeconds,
                ["started_utc"] = RunnerContracts.FormatUtcTimestamp(process.StartedUtc),
                ["finished_utc"] = RunnerContracts.FormatUtcTimestamp(process.FinishedUtc),
                ["event_timestamps"] = RunnerContracts.ToStringArray(events.Timestamps),
                ["exit_code"] = process.ExitCode,
                ["terminal"] = !process.TimedOut && process.ExitCode == 0,
            };
            if (events.EventTiming is not null) nativeTurn["event_timing"] = events.EventTiming.DeepClone();
            if (exportArtifact is not null)
            {
                nativeTurn["session_export"] = J.Str(exportArtifact["path"]);
                nativeTurn["observed_variant"] = export!.Variant;
            }

            nativeTurns.Add(nativeTurn);
            if (index == 1) turnTwoAfterTurnOne = firstProcess.FinishedUtc <= process.StartedUtc;

            string? problem = null;
            void Fail(string turnProblem, string turnStatus, string code, string message)
            {
                problem = turnProblem;
                status = turnStatus;
                failureCode = code;
                failureMessage = message;
            }

            const string incompatible = "native_interaction_incompatible";
            if (process.TimedOut) Fail("turn_timeout", "timed_out", "timed_out", "OpenCode did not finish before timeout_seconds.");
            else if (process.ExitCode != 0 || events.FailureMessage is not null) Fail("turn_failed", "failed", "opencode_failure", events.FailureMessage ?? $"OpenCode exited with status {process.ExitCode}.");
            else if (events.ParseErrorCount > 0) Fail("structured_event_parse", "incompatible", incompatible, $"OpenCode turn {turnNumber} did not produce a complete structured event stream.");
            else if (events.SessionIds.Count != 1) Fail("session_id_unobservable", "incompatible", incompatible, $"OpenCode turn {turnNumber} did not expose exactly one session id in structured events.");
            else if (index > 0 && observedSession != targetSessionId) Fail("session_identity_mismatch", "incompatible", incompatible, $"OpenCode turn {turnNumber} returned session '{observedSession}' instead of the exact resumed session '{targetSessionId}'.");
            else if (string.IsNullOrWhiteSpace(events.FinalText) || !events.TerminalEventObserved) Fail("terminal_turn_status", "incompatible", incompatible, $"OpenCode turn {turnNumber} did not provide a terminal structured assistant response before continuation.");
            else if (execution.V2 && exportArtifact is null) Fail("session_export", "incompatible", incompatible, exportFailure ?? string.Empty);
            else if (events.ObservedModels.Any(m => m != model)) Fail("requested_model", "incompatible", incompatible, $"OpenCode turn {turnNumber} reported a model different from the requested model '{model}'.");
            if (problem is not null)
            {
                failures.Add(problem);
                break;
            }

            if (index == 0) capturedSessionId = observedSession;
            finalText = events.FinalText;
            turnRecords.Add(new JsonObject
            {
                ["sequence"] = index * 2 + 1, ["role"] = "user", ["content_sha256"] = EvalPaths.Sha256Hex(EvalPaths.Utf8NoBom.GetBytes(turnText)),
                ["session_id"] = capturedSessionId, ["timestamp_utc"] = RunnerContracts.FormatUtcTimestamp(process.StartedUtc),
            });
            turnRecords.Add(new JsonObject
            {
                ["sequence"] = index * 2 + 2, ["role"] = "assistant", ["text"] = finalText, ["session_id"] = capturedSessionId,
                ["timestamp_utc"] = RunnerContracts.FormatUtcTimestamp(process.FinishedUtc),
            });
        }

        var firstStarted = firstProcess?.StartedUtc ?? started;
        var finished = lastProcess?.FinishedUtc ?? DateTime.UtcNow;
        static string Combined(List<string> parts)
        {
            var text = string.Concat(parts);
            return text.Length > 0 && !text.EndsWith('\n') ? text + Environment.NewLine : text;
        }

        artifacts.Add(WriteCapture(logical.Run, TranscriptArtifact, Combined(rawStdout)));
        artifacts.Add(WriteCapture(logical.Run, "evidence/opencode-stderr.txt", Combined(rawStderr)));
        if (failures.Count == 0 && turnRecords.Count != turns.Count * 2)
        {
            failures.Add("turn_order");
            status = "incompatible";
            failureCode = "native_interaction_incompatible";
            failureMessage = "OpenCode scripted interaction did not complete every ordered user/assistant turn.";
        }

        if (status == "completed" && failures.Count > 0) status = "incompatible";
        if (string.IsNullOrWhiteSpace(capturedSessionId)) capturedSessionId = Guid.NewGuid().ToString("D");
        var duration = Math.Round((finished - firstStarted).TotalSeconds, 3);
        var processTotal = Math.Round(turnTimings.Sum(t => t["process_duration_seconds"]!.GetValue<double>()), 3);
        var observedModel = observedModels.Count == 0 ? model : observedModels[^1];
        var terminalCapture = failures.Count == 0 && turnRecords.Count == turns.Count * 2 && rawStdout.Count == turns.Count;
        var flag = continuation.Flag ?? string.Empty;
        var delegation = Delegation(execution, home, capturedSessionId, observedModel, terminalCapture);
        delegation["same_session_continuation"] = terminalCapture;
        delegation["continuation_flag"] = flag;
        delegation["continuation_session_id"] = capturedSessionId;
        var evidence = new JsonObject
        {
            ["execution_paths"] = CreateExecutionPaths(logical, execution.Projection, execution.Environment, home),
            [AgenticCliEvidence.Key] = AgenticCliEvidence.Observe(execution.Projection.PhysicalHomeDirectory, null),
            ["event_counts"] = eventCounts,
            ["observed_model"] = observedModel,
            ["observed_models"] = RunnerContracts.ToStringArray(observedModels),
            ["prompt_delivery"] = "stdin",
            ["prompt_first_input"] = true,
            ["resume"] = true,
            ["exact_session_continuation"] = new JsonObject
            {
                ["flag"] = flag, ["argument_style"] = continuation.ArgumentStyle ?? string.Empty, ["exact_session_id"] = capturedSessionId, ["implicit_last_session"] = false,
                ["turns_started_after_prior_terminal"] = turnTwoAfterTurnOne,
            },
            ["stdout_exit_codes"] = new JsonArray([.. nativeTurns.Select(t => t["exit_code"]?.DeepClone())]),
            ["model_argument"] = model,
            ["sandbox"] = SandboxEvidence(execution),
            ["project_configuration"] = "repository_owned_project_config_preserved",
            ["disable_project_config_environment"] = false,
            ["credential"] = Credential(logical),
            ["interaction"] = new JsonObject
            {
                ["schema"] = EvalSchemas.Interaction,
                ["mode"] = "scripted",
                ["same_session"] = terminalCapture,
                ["session_id"] = capturedSessionId,
                ["turns"] = turnRecords,
                ["final_response_sequence"] = turnRecords.Count,
                ["transport"] = "opencode-run-explicit-session-continuation",
                ["exact_session_flag"] = flag,
                ["implicit_continuation"] = false,
                ["native_turns"] = J.Array(nativeTurns),
                ["structured_transcript_complete"] = terminalCapture,
                ["working_directory"] = execution.Projection.PhysicalWorkingDirectory,
                ["isolated_home"] = execution.Projection.PhysicalHomeDirectory,
                ["logical_working_directory"] = logical.Run.WorkingDirectoryPath,
                ["logical_isolated_home"] = logical.Run.HomeDirectoryPath,
                ["config_directory"] = execution.Environment.GetValueOrDefault("OPENCODE_CONFIG_DIR", string.Empty),
                ["config_file"] = execution.Environment.GetValueOrDefault("OPENCODE_CONFIG", string.Empty),
                ["model"] = model,
            },
            ["future_turn_secrecy"] = new JsonObject
            {
                ["stable_canary"] = canary,
                ["interaction_json_projected"] = interactionProjected,
                ["future_source_files_projected"] = sourcesProjected,
                ["canary_in_physical_projection"] = canaryInProjection,
                ["canary_in_environment"] = canaryInEnvironment,
                ["canary_in_arguments"] = turnOneArgumentsHaveCanary,
                ["turn_1_input_contains_future_canary"] = turnOneInputHasCanary,
                ["turn_2_sent_only_after_turn_1_terminal_completed"] = turnTwoAfterTurnOne,
            },
            ["candidate_skill_exposure"] = CreateCandidateSkillExposure(logical, execution.Projection, skills),
            ["effective_home"] = home.ToEvidence(),
            ["skill_policy"] = policy.DeepClone(),
            ["skill_isolation"] = skills.ToEvidence(),
            ["ambient_skill_policy"] = AmbientSkillPolicy(execution, policy, skills),
            ["timing"] = new JsonObject
            {
                ["preflight"] = preflight["timing"]?.DeepClone(),
                ["preflight_source"] = preflightSource,
                ["projection_setup_duration_seconds"] = execution.Projection.SetupDurationSeconds,
                ["native_cli_process_total_seconds"] = processTotal,
                ["turns"] = J.Array(turnTimings),
                ["total_runner_execution_seconds"] = duration,
            },
            ["capture"] = new JsonObject
            {
                ["source"] = "harness_native_transport",
                ["terminal"] = terminalCapture,
                ["worker_authored"] = false,
                ["artifact"] = TranscriptArtifact,
                ["sha256"] = FindArtifact(artifacts, TranscriptArtifact)?["sha256"]?.DeepClone(),
                ["complete_structured_transcript"] = terminalCapture,
                ["turn_artifacts"] = RunnerContracts.ToStringArray(nativeTurns.Select(t => $"evidence/opencode-turn-{J.Long(t["turn"])}-events.jsonl")),
            },
            ["delegation"] = delegation,
            ["native_worker_evidence_failures"] = RunnerContracts.ToStringArray(failures.Distinct()),
        };
        List<string> mechanisms =
        [
            "runner-owned fresh OpenCode process for turn 1", "opencode run --format json structured event capture", "prompt on stdin", "--model on every turn",
            "projected working directory on every turn", "isolated OPENCODE_CONFIG_DIR and OPENCODE_CONFIG", "isolated HOME/XDG roots",
            "coherent Windows HOME/USERPROFILE/HOMEDRIVE/HOMEPATH", "OPENCODE_DISABLE_EXTERNAL_SKILLS=1", "OPENCODE_DISABLE_CLAUDE_CODE_SKILLS=1",
            "arm-specific skill permissions", "same isolated environment on every turn", "repository-owned project configuration preserved", "no implicit last-session continuation",
        ];
        if (execution.V2) mechanisms.Add("private standalone server and native session export");
        mechanisms.Add($"explicit OpenCode {flag} <session-id> continuation selected from installed help");
        if (execution.HardFilesystem)
        {
            mechanisms.Add($"external {execution.Sandbox!.Source} filesystem sandbox");
        }
        else
        {
            mechanisms.Add("pragmatic process/environment isolation without hard filesystem confinement");
            warnings.Add("Hard filesystem confinement was unavailable; the completed arm is reported as pragmatic isolation.");
        }

        JsonObject? failure = null;
        if (failures.Count > 0)
        {
            var resolvedFailureCode = string.IsNullOrWhiteSpace(failureCode) ? "native_interaction_incompatible" : failureCode;
            var resolvedFailureMessage = string.IsNullOrWhiteSpace(failureMessage) ? "OpenCode scripted interaction failed closed." : failureMessage;
            failure = RunnerContracts.CreateExecutionFailure(resolvedFailureCode, resolvedFailureMessage);
        }
        var completed = status == "completed";
        var result = RunnerContracts.CreateExecutionResult(descriptor, logical.Profile, logical.Run, status, completed ? finalText : null, completed ? null : "native_interaction_incompatible",
            firstStarted, finished, duration, completed ? 0 : null, failure, capturedSessionId, GetCapabilityMap(logical.Run, execution.HardFilesystem, continuation), mechanisms,
            new JsonObject
            {
                ["status"] = "accepted_request",
                ["reason"] = "OpenCode accepted the requested model selector and configuration; scripted turns retained the exact requested model on every invocation.",
                ["observations"] = new JsonObject { ["model"] = model, ["observed_models"] = RunnerContracts.ToStringArray(observedModels), ["continuation_flag"] = continuation.Flag },
            },
            Telemetry(usage, toolCalls, failures.Count == 0), artifacts, warnings, evidence: evidence);
        if (completed) RunnerContracts.AssertInteractionResultEvidence(result, logical.Run);
        return (result, finished);
    }
}
