using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Agentic.Evals;

internal sealed record ResolvedRunContract(
    string RunPath,
    string RunRoot,
    JsonObject Contract,
    int EvalId,
    string EvalName,
    string Mode,
    string PromptPath,
    byte[] PromptBytes,
    string PromptHash,
    string WorkingDirectoryPath,
    string HomeDirectoryPath,
    string? SkillDirectoryPath,
    bool CandidateSkillExposed,
    string CandidateSkillName,
    string FixtureHash,
    string? SkillHash,
    string? InteractionPath,
    string? InteractionHash,
    JsonObject? Interaction);

internal sealed record ResolvedExecutionProfile(
    string Path,
    JsonObject Profile,
    string Hash,
    string Runner,
    string Model,
    string? ReasoningEffort,
    string ConfigurationProfile,
    string ToolProfile,
    int TimeoutSeconds,
    int Concurrency);

internal sealed record IsolationCapabilityAssessment(
    bool MandatoryProven,
    bool HardFilesystemConfinement,
    string Level,
    IReadOnlyList<string> Unproven,
    IReadOnlyList<string> Required);

internal sealed record DelegationCapabilityAssessment(
    bool MandatoryProven,
    string Status,
    string DispatchOwner,
    string Mode,
    string Mechanism,
    string WorkerRole,
    bool NestedModelExecution,
    IReadOnlyList<string> Unproven,
    IReadOnlyList<string> Conditional,
    IReadOnlyList<string> Unsupported,
    IReadOnlyList<string> Required);

internal sealed record NativeWorkerTerminalValidation(
    bool Valid,
    IReadOnlyList<string> Failures,
    JsonObject? Delegation);

internal sealed record JsonLinesParseResult(
    IReadOnlyList<JsonNode> Events,
    IReadOnlyList<string> Errors);

/// <summary>
/// Shared Eval Runner protocol validators, builders, and contract resolvers
/// (ports contract helpers from <c>tooling/eval-runners/runner-common.ps1</c>).
/// </summary>
internal static partial class RunnerContracts
{
    public static readonly string[] RequiredIsolationControls =
    [
        "fresh_context",
        "isolated_home_config",
        "isolated_working_directory",
        "ambient_candidate_skill_exclusion",
        "candidate_skill_exposure",
        "prompt_fidelity",
        "model_configuration_lock",
        "response_capture",
    ];

    public static readonly string[] RequiredDelegationCapabilities =
    [
        "native_worker_delegation",
        "delegated_worker_full_capability",
        "delegated_worker_model_lock",
        "delegated_worker_working_directory",
        "delegated_worker_result_capture",
        "delegated_worker_capacity_signal",
    ];

    public static readonly string[] NativeWorkerTerminalEvidenceRequirements =
    [
        "mechanism",
        "worker_session_id",
        "observed_model",
        "observed_working_directory",
        "observed_home",
        "fresh_worker",
        "home_config_isolated",
        "prompt_fidelity",
        "prompt_sha256",
        "terminal_result_capture",
        "paired_arm_visible",
        "grading_material_visible",
        "nested_model_execution",
        "model_execution_count",
    ];

    private static readonly string[] ValidTerminalStatuses = ["completed", "failed", "timed_out", "cancelled", "incompatible"];
    private static readonly string[] AllowedProfileProperties = ["schema", "runner", "model", "reasoning_effort", "configuration_profile", "tool_profile", "timeout_seconds", "concurrency"];

    public static string FormatUtcTimestamp(DateTime? value = null) =>
        (value ?? DateTime.UtcNow).ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);

    public static bool IsGraderRun(ResolvedRunContract run) =>
        string.Equals(run.EvalName, "grade", StringComparison.Ordinal)
        && string.Equals(run.CandidateSkillName, "grader", StringComparison.Ordinal);

    public static bool IsSha256(string? value) =>
        !string.IsNullOrEmpty(value) && Sha256Pattern().IsMatch(value);

    public static string? ToComparablePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        try
        {
            var full = Path.GetFullPath(path);
            full = ExpandWindowsShortPath(full);
            var root = Path.GetPathRoot(full);
            if (!string.IsNullOrWhiteSpace(root) && full.Length > root.Length)
            {
                full = full.TrimEnd('\\', '/');
            }

            return full;
        }
        catch
        {
            return null;
        }
    }

    public static bool IsExactObservedPath(string expected, string? observed)
    {
        var exp = ToComparablePath(expected);
        var obs = ToComparablePath(observed);
        if (exp is null || obs is null)
        {
            return false;
        }

        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return string.Equals(exp, obs, comparison);
    }

    public static IsolationCapabilityAssessment AssessIsolationCapabilities(JsonObject? capabilities)
    {
        var unproven = new List<string>();
        foreach (var name in RequiredIsolationControls)
        {
            var value = capabilities?[name]?.GetValue<string>() ?? "unavailable";
            var valid = name == "candidate_skill_exposure"
                ? value is "supported" or "excluded"
                : value == "supported";
            if (!valid)
            {
                unproven.Add(name);
            }
        }

        var fsValue = capabilities?["filesystem_confinement"]?.GetValue<string>() ?? "unavailable";
        var hardFs = fsValue == "supported";
        var mandatoryProven = unproven.Count == 0;
        string level;
        if (!mandatoryProven)
        {
            level = "unsupported";
        }
        else
        {
            level = hardFs ? "strict" : "pragmatic";
        }
        return new IsolationCapabilityAssessment(mandatoryProven, hardFs, level, unproven, RequiredIsolationControls);
    }

    public static DelegationCapabilityAssessment AssessDelegationCapabilities(JsonObject descriptor, JsonObject? capabilities)
    {
        var unproven = new List<string>();
        var conditional = new List<string>();
        var unsupported = new List<string>();

        foreach (var name in RequiredDelegationCapabilities)
        {
            var value = capabilities?[name]?.GetValue<string>() ?? "unavailable";
            if (value != "supported")
            {
                unproven.Add(name);
                if (value == "conditional") conditional.Add(name);
                else unsupported.Add(name);
            }
        }

        var delegation = descriptor["delegation"] as JsonObject;
        var dispatchOwner = delegation?["dispatch_owner"]?.GetValue<string>() ?? "unsupported";
        if (dispatchOwner is not ("orchestrator" or "runner"))
        {
            unproven.Add("delegation.dispatch_owner");
            unsupported.Add("delegation.dispatch_owner");
        }

        var mode = delegation?["mode"]?.GetValue<string>() ?? "unsupported";
        var nestedModelExecution = GetBool(delegation, "nested_model_execution", fallback: true);
        var mechanism = delegation?["mechanism"]?.GetValue<string>() ?? string.Empty;
        var workerRole = delegation?["worker_role"]?.GetValue<string>() ?? string.Empty;

        if (mode != "native_worker")
        {
            unproven.Add("delegation.mode");
            if (mode == "conditional") conditional.Add("delegation.mode");
            else unsupported.Add("delegation.mode");
        }

        if (nestedModelExecution)
        {
            unproven.Add("delegation.nested_model_execution");
            unsupported.Add("delegation.nested_model_execution");
        }

        foreach (var field in new[] { "full_capability", "model_lock", "working_directory", "result_capture", "capacity" })
        {
            var value = delegation?[field]?.GetValue<string>() ?? "unsupported";
            var valid = field == "capacity" ? value is "supported" or "harness_authoritative" : value == "supported";
            if (!valid)
            {
                unproven.Add($"delegation.{field}");
                if (value == "conditional") conditional.Add($"delegation.{field}");
                else unsupported.Add($"delegation.{field}");
            }
        }

        string status;
        if (unsupported.Count > 0)
        {
            status = "unsupported";
        }
        else if (conditional.Count > 0)
        {
            status = "conditional";
        }
        else
        {
            status = "supported";
        }
        return new DelegationCapabilityAssessment(
            status == "supported",
            status,
            dispatchOwner,
            mode,
            mechanism,
            workerRole,
            nestedModelExecution,
            unproven,
            conditional,
            unsupported,
            RequiredDelegationCapabilities);
    }

    public static List<string> GetNativeWorkerReportedFailures(JsonObject executionEvidence)
    {
        var evidence = executionEvidence["evidence"] as JsonObject;
        var arr = evidence?["native_worker_evidence_failures"] as JsonArray
            ?? executionEvidence["native_worker_evidence_failures"] as JsonArray;
        if (arr is null)
        {
            return [];
        }

        return arr
            .Select(n => n?.GetValue<string>())
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => s!)
            .Distinct(StringComparer.Ordinal)
            .ToList();
    }

    public static List<string> SetNativeWorkerReportedFailures(JsonObject executionEvidence, IEnumerable<string> failures)
    {
        var unique = failures.Where(s => !string.IsNullOrWhiteSpace(s)).Distinct(StringComparer.Ordinal).ToList();
        if (executionEvidence["evidence"] is JsonObject evidence)
        {
            var arr = new JsonArray();
            foreach (var f in unique)
            {
                arr.Add(f);
            }

            evidence["native_worker_evidence_failures"] = arr;
        }

        return unique;
    }

    public static NativeWorkerTerminalValidation ValidateNativeWorkerTerminalEvidence(
        JsonObject executionEvidence,
        ResolvedRunContract run,
        string requestedModel,
        string? expectedWorkerSessionId = null,
        string? expectedRunner = null,
        string? expectedMechanism = null)
    {
        var failures = new List<string>();
        var status = executionEvidence["status"]?.GetValue<string>() ?? string.Empty;
        if (!ValidTerminalStatuses.Contains(status, StringComparer.Ordinal))
        {
            failures.Add("terminal_result_capture");
        }

        var runEvidence = executionEvidence["run"] as JsonObject;
        if (runEvidence is null
            || EvalPaths.ReadInt(runEvidence["eval_id"]) != run.EvalId
            || !string.Equals(runEvidence["eval_name"]?.GetValue<string>(), run.EvalName, StringComparison.Ordinal)
            || !string.Equals(runEvidence["configuration"]?.GetValue<string>(), run.Mode, StringComparison.Ordinal))
        {
            failures.Add("arm_identity");
        }

        var requestedEvidence = executionEvidence["requested"] as JsonObject;
        if (requestedEvidence is null || !string.Equals(requestedEvidence["model"]?.GetValue<string>(), requestedModel, StringComparison.Ordinal))
        {
            failures.Add("requested_model");
        }

        if (!string.IsNullOrWhiteSpace(expectedRunner))
        {
            var runnerEvidence = executionEvidence["runner"] as JsonObject;
            if (runnerEvidence is null || !string.Equals(runnerEvidence["name"]?.GetValue<string>(), expectedRunner, StringComparison.Ordinal))
            {
                failures.Add("runner_identity");
            }
        }

        var reportedFailures = GetNativeWorkerReportedFailures(executionEvidence);
        if (status == "incompatible")
        {
            if (reportedFailures.Count == 0) failures.Add("runner_reported_incompatible");
            else failures.AddRange(reportedFailures);
        }
        else if (reportedFailures.Count > 0)
        {
            failures.Add("runner_evidence_status_mismatch");
            failures.AddRange(reportedFailures);
        }

        var evidenceObj = executionEvidence["evidence"] as JsonObject;
        var delegation = evidenceObj?["delegation"] as JsonObject;
        if (delegation is null)
        {
            failures.Add("delegation_terminal_evidence");
            return new NativeWorkerTerminalValidation(false, failures.Distinct(StringComparer.Ordinal).ToList(), null);
        }

        var isSuccessTerminal = status == "completed";
        var requiredKeys = isSuccessTerminal
            ? NativeWorkerTerminalEvidenceRequirements
            : ["mechanism", "worker_session_id", "observed_model", "observed_working_directory", "observed_home"];

        foreach (var key in requiredKeys)
        {
            if (!delegation.ContainsKey(key))
            {
                failures.Add(key);
            }
        }

        var mechanism = delegation["mechanism"]?.GetValue<string>() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(mechanism))
        {
            failures.Add("mechanism");
        }

        if (!string.IsNullOrWhiteSpace(expectedMechanism) && !string.Equals(mechanism, expectedMechanism, StringComparison.Ordinal))
        {
            failures.Add("native_mechanism");
        }

        var workerSessionId = delegation["worker_session_id"]?.GetValue<string>() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(workerSessionId)
            || (!string.IsNullOrWhiteSpace(expectedWorkerSessionId) && !string.Equals(workerSessionId, expectedWorkerSessionId, StringComparison.Ordinal)))
        {
            failures.Add("worker_session_id");
        }

        if (!string.Equals(delegation["observed_model"]?.GetValue<string>(), requestedModel, StringComparison.Ordinal))
        {
            failures.Add("requested_model");
        }

        if (isSuccessTerminal)
        {
            if (!GetBool(delegation, "fresh_worker", false)) failures.Add("fresh_worker");
            if (!GetBool(delegation, "home_config_isolated", false)) failures.Add("isolated_home_config");
            if (!GetBool(delegation, "prompt_fidelity", false)
                || !string.Equals(delegation["prompt_sha256"]?.GetValue<string>(), run.PromptHash, StringComparison.Ordinal))
            {
                failures.Add("prompt_fidelity");
            }

            if (!GetBool(delegation, "terminal_result_capture", false)) failures.Add("terminal_result_capture");
            if (GetBool(delegation, "paired_arm_visible", true) || GetBool(delegation, "grading_material_visible", true))
            {
                failures.Add("paired_arm_and_grading_exclusion");
            }

            if (GetBool(delegation, "nested_model_execution", true) || EvalPaths.ReadInt(delegation["model_execution_count"]) != 1)
            {
                failures.Add("nested_model_execution");
            }
        }
        else
        {
            if (GetBool(delegation, "paired_arm_visible", true) || GetBool(delegation, "grading_material_visible", true))
            {
                failures.Add("paired_arm_and_grading_exclusion");
            }
        }

        var expectedWorkingDirectory = run.WorkingDirectoryPath;
        var expectedHomeDirectory = run.HomeDirectoryPath;
        if (evidenceObj?["execution_paths"] is JsonObject executionPaths)
        {
            var logicalWorking = executionPaths["logical_working_directory"]?.GetValue<string>() ?? string.Empty;
            var logicalHome = executionPaths["logical_home_directory"]?.GetValue<string>() ?? string.Empty;
            if (!IsExactObservedPath(run.WorkingDirectoryPath, logicalWorking)) failures.Add("working_directory");
            if (!IsExactObservedPath(run.HomeDirectoryPath, logicalHome)) failures.Add("isolated_home_config");
            var physicalWorking = executionPaths["physical_working_directory"]?.GetValue<string>();
            var physicalHome = executionPaths["physical_home_directory"]?.GetValue<string>();
            if (!string.IsNullOrWhiteSpace(physicalWorking)) expectedWorkingDirectory = physicalWorking;
            if (!string.IsNullOrWhiteSpace(physicalHome)) expectedHomeDirectory = physicalHome;
        }

        if (!IsExactObservedPath(expectedWorkingDirectory, delegation["observed_working_directory"]?.GetValue<string>()))
        {
            failures.Add("working_directory");
        }

        if (!IsExactObservedPath(expectedHomeDirectory, delegation["observed_home"]?.GetValue<string>()))
        {
            failures.Add("isolated_home_config");
        }

        var session = executionEvidence["session"] as JsonObject;
        if (isSuccessTerminal)
        {
            if (session is null
                || !GetBool(session, "fresh", false)
                || GetBool(session, "resumed", true)
                || !string.Equals(session["id"]?.GetValue<string>(), workerSessionId, StringComparison.Ordinal))
            {
                failures.Add("fresh_worker");
            }
        }
        else if (session is not null)
        {
            var recordedId = session["id"]?.GetValue<string>();
            if (!string.IsNullOrWhiteSpace(recordedId) && !string.IsNullOrWhiteSpace(workerSessionId)
                && !string.Equals(recordedId, workerSessionId, StringComparison.Ordinal))
            {
                failures.Add("worker_session_id");
            }
        }

        var distinct = failures.Distinct(StringComparer.Ordinal).ToList();
        return new NativeWorkerTerminalValidation(distinct.Count == 0, distinct, delegation);
    }

    public static void AssertNativeWorkerTerminalEvidence(
        JsonObject executionEvidence,
        ResolvedRunContract run,
        string requestedModel,
        string? expectedWorkerSessionId = null,
        string? expectedRunner = null,
        string? expectedMechanism = null)
    {
        var validation = ValidateNativeWorkerTerminalEvidence(executionEvidence, run, requestedModel, expectedWorkerSessionId, expectedRunner, expectedMechanism);
        if (!validation.Valid)
        {
            throw new InvalidOperationException($"Native worker terminal evidence is incompatible: {string.Join(", ", validation.Failures)}.");
        }
    }

    public static void AssertNativeTerminalCaptureArtifact(JsonObject executionResult)
    {
        var capture = (executionResult["evidence"] as JsonObject)?["capture"] as JsonObject;
        if (!string.Equals(capture?["source"]?.GetValue<string>(), "harness_native_transport", StringComparison.Ordinal)
            || !GetBool(capture, "terminal", false)
            || GetBool(capture, "worker_authored", true))
        {
            throw new InvalidOperationException("Native worker execution must preserve harness-native terminal capture provenance.");
        }

        var transcriptMetric = (executionResult["telemetry"] as JsonObject)?["transcript"] as JsonObject;
        var transcriptStatus = transcriptMetric?["status"]?.GetValue<string>() ?? string.Empty;
        var transcriptArtifact = (transcriptMetric?["value"] as JsonObject)?["artifact"]?.GetValue<string>() ?? string.Empty;
        if (transcriptStatus != "available" || string.IsNullOrWhiteSpace(transcriptArtifact))
        {
            throw new InvalidOperationException("Native worker execution must provide an available terminal transcript artifact.");
        }

        var matching = (executionResult["artifacts"] as JsonArray ?? [])
            .OfType<JsonObject>()
            .Count(a => string.Equals(a["path"]?.GetValue<string>(), transcriptArtifact, StringComparison.Ordinal));
        if (matching != 1)
        {
            throw new InvalidOperationException($"Native worker transcript artifact '{transcriptArtifact}' is not recorded exactly once in execution-result.json.");
        }
    }

    public static ResolvedRunContract ResolveRunContract(string runPath, bool deferStagedDependencyValidation = false)
    {
        var resolvedRunPath = Path.GetFullPath(runPath);
        if (!File.Exists(resolvedRunPath))
        {
            throw new FileNotFoundException($"Missing run contract '{resolvedRunPath}'.", resolvedRunPath);
        }

        var runRoot = Path.GetDirectoryName(resolvedRunPath)!;
        var rawText = File.ReadAllText(resolvedRunPath, EvalPaths.Utf8NoBom);
        var run = JsonNode.Parse(rawText)?.AsObject()
            ?? throw new InvalidOperationException($"run.json at '{resolvedRunPath}' must be a JSON object.");

        if (!string.Equals(run["schema"]?.GetValue<string>(), EvalSchemas.Run, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"run.json must declare '{EvalSchemas.Run}'.");
        }

        if (!GetBool(run, "freshContextRequired", false)
            || !GetBool(run, "filesystemIsolationRequired", false)
            || !GetBool(run, "isolatedHomeRequired", false))
        {
            throw new InvalidOperationException("run.json must require a fresh context, a staged filesystem/workspace boundary, and an isolated home.");
        }

        var mode = run["mode"]?.GetValue<string>() ?? string.Empty;
        if (mode is not ("with_skill" or "without_skill"))
        {
            throw new InvalidOperationException($"run.json mode '{mode}' is not with_skill or without_skill.");
        }

        var candidateSkillName = run["candidateSkillName"]?.GetValue<string>() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(candidateSkillName))
        {
            throw new InvalidOperationException("run.json must declare candidateSkillName for both with_skill and without_skill arms.");
        }

        if (!CandidateSkillNamePattern().IsMatch(candidateSkillName))
        {
            throw new InvalidOperationException($"run.json candidateSkillName '{candidateSkillName}' is not a supported native skill selector.");
        }

        var promptPath = EvalPaths.ResolveContainedPath(runRoot, run["promptFile"]?.GetValue<string>() ?? string.Empty, "promptFile", "File");
        var workingPath = EvalPaths.ResolveContainedPath(runRoot, run["workingDirectory"]?.GetValue<string>() ?? string.Empty, "workingDirectory", "Directory");
        var homePath = EvalPaths.ResolveContainedPath(runRoot, run["homeDirectory"]?.GetValue<string>() ?? string.Empty, "homeDirectory", "Directory");

        string? interactionPath = null;
        JsonObject? interaction = null;
        string? interactionHash = null;
        var interactionFile = run["interactionFile"]?.GetValue<string>() ?? string.Empty;
        if (!string.IsNullOrWhiteSpace(interactionFile))
        {
            interactionPath = EvalPaths.ResolveContainedPath(runRoot, interactionFile, "interactionFile", "File");
            interaction = EvalPaths.ReadJsonNode(interactionPath).AsObject();
            if (!string.Equals(interaction["schema"]?.GetValue<string>(), EvalSchemas.Interaction, StringComparison.Ordinal)
                || !string.Equals(interaction["mode"]?.GetValue<string>(), "scripted", StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"interaction.json must declare '{EvalSchemas.Interaction}' and mode 'scripted'.");
            }

            var turns = (interaction["turns"] as JsonArray ?? []).OfType<JsonObject>().ToList();
            if (turns.Count < 2)
            {
                throw new InvalidOperationException("Scripted interaction must contain at least two user turns.");
            }

            foreach (var prop in interaction)
            {
                if (prop.Key is not ("schema" or "mode" or "turns"))
                {
                    throw new InvalidOperationException($"interaction.json contains unsupported field '{prop.Key}'.");
                }
            }

            for (var i = 0; i < turns.Count; i++)
            {
                var turn = turns[i];
                foreach (var prop in turn)
                {
                    if (prop.Key is not ("role" or "source" or "content"))
                    {
                        throw new InvalidOperationException($"interaction turn {i} contains unsupported field '{prop.Key}'.");
                    }
                }

                if (!string.Equals(turn["role"]?.GetValue<string>(), "user", StringComparison.Ordinal))
                {
                    throw new InvalidOperationException($"interaction turn {i} must have role 'user'.");
                }

                var source = turn["source"]?.GetValue<string>();
                var content = turn["content"]?.GetValue<string>();
                var hasSource = !string.IsNullOrWhiteSpace(source);
                var hasContent = !string.IsNullOrWhiteSpace(content);
                if (hasSource == hasContent)
                {
                    throw new InvalidOperationException($"interaction turn {i} must declare exactly one non-empty source or content.");
                }

                if (hasSource)
                {
                    _ = EvalPaths.ResolveContainedPath(runRoot, source!, $"interaction.turns[{i}].source", "File");
                }
            }

            interactionHash = run["interactionHash"]?.GetValue<string>();
            if (!IsSha256(interactionHash))
            {
                throw new InvalidOperationException("run.json with interactionFile must declare a valid interactionHash.");
            }

            if (!string.Equals(interactionHash, EvalPaths.FileSha256Hex(interactionPath), StringComparison.Ordinal))
            {
                throw new InvalidOperationException("run.json interactionHash does not match interaction.json.");
            }
        }

        string? skillPath = null;
        if (mode == "with_skill")
        {
            var skillDirRel = run["skillDirectory"]?.GetValue<string>() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(skillDirRel))
            {
                throw new InvalidOperationException("with_skill run.json must declare skillDirectory.");
            }

            skillPath = EvalPaths.ResolveContainedPath(runRoot, skillDirRel, "skillDirectory", "Directory");
            if (!File.Exists(Path.Combine(skillPath, "SKILL.md")))
            {
                throw new InvalidOperationException("with_skill skillDirectory must contain SKILL.md.");
            }

            var skillName = run["skillName"]?.GetValue<string>() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(skillName))
            {
                throw new InvalidOperationException("with_skill run.json must declare skillName.");
            }

            if (!string.Equals(skillName, candidateSkillName, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("with_skill run.json skillName must match candidateSkillName.");
            }
        }
        else
        {
            if (!string.IsNullOrWhiteSpace(run["skillDirectory"]?.GetValue<string>()))
            {
                throw new InvalidOperationException("without_skill run.json must not declare skillDirectory.");
            }

            if (!string.IsNullOrWhiteSpace(run["skillName"]?.GetValue<string>()))
            {
                throw new InvalidOperationException("without_skill run.json must not declare skillName.");
            }

            if (Directory.Exists(Path.Combine(runRoot, "skill")) || File.Exists(Path.Combine(runRoot, "skill")))
            {
                throw new InvalidOperationException("without_skill run must not contain a skill directory.");
            }
        }

        var promptBytes = File.ReadAllBytes(promptPath);
        if (!deferStagedDependencyValidation && run["prerequisites"] is not null)
        {
            EvalReadiness.AssertStagedDependencies(runRoot, rawText);
        }

        var fixtureHash = run["fixtureHash"]?.GetValue<string>() ?? string.Empty;
        if (!IsSha256(fixtureHash))
        {
            throw new InvalidOperationException("run.json fixtureHash must be a SHA-256 value.");
        }

        var skillHash = mode == "with_skill" ? run["skillHash"]?.GetValue<string>() : null;
        if (mode == "with_skill" && !IsSha256(skillHash))
        {
            throw new InvalidOperationException("with_skill run.json skillHash must be a SHA-256 value.");
        }

        return new ResolvedRunContract(
            resolvedRunPath,
            runRoot,
            run,
            EvalPaths.ReadInt(run["evalId"]),
            run["evalName"]?.GetValue<string>() ?? string.Empty,
            mode,
            promptPath,
            promptBytes,
            EvalPaths.Sha256Hex(promptBytes),
            workingPath,
            homePath,
            skillPath,
            mode == "with_skill",
            candidateSkillName,
            fixtureHash,
            skillHash,
            interactionPath,
            interactionHash,
            interaction);
    }

    public static string GetInteractionTurnText(JsonObject turn, ResolvedRunContract runData)
    {
        var content = turn["content"]?.GetValue<string>();
        if (content is not null)
        {
            return content;
        }

        var sourcePath = EvalPaths.ResolveContainedPath(runData.RunRoot, turn["source"]?.GetValue<string>() ?? string.Empty, "interaction turn source", "File");
        return File.ReadAllText(sourcePath, EvalPaths.Utf8NoBom);
    }

    public static void AssertInteractionResultEvidence(JsonObject executionResult, ResolvedRunContract runData)
    {
        if (runData.Interaction is null || !string.Equals(executionResult["status"]?.GetValue<string>(), "completed", StringComparison.Ordinal))
        {
            return;
        }

        var interaction = (executionResult["evidence"] as JsonObject)?["interaction"] as JsonObject
            ?? throw new InvalidOperationException("Scripted interaction execution must provide evidence.interaction.");

        if (!string.Equals(interaction["schema"]?.GetValue<string>(), EvalSchemas.Interaction, StringComparison.Ordinal)
            || !string.Equals(interaction["mode"]?.GetValue<string>(), "scripted", StringComparison.Ordinal)
            || !GetBool(interaction, "same_session", false))
        {
            throw new InvalidOperationException("Scripted interaction evidence must prove the eval stayed in one same-session scripted interaction.");
        }

        var sessionId = (executionResult["session"] as JsonObject)?["id"]?.GetValue<string>() ?? string.Empty;
        if (!string.Equals(interaction["session_id"]?.GetValue<string>(), sessionId, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Scripted interaction evidence session_id does not match execution-result session.id.");
        }

        var requestedTurns = (runData.Interaction["turns"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        var observedTurns = (interaction["turns"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        if (observedTurns.Count != requestedTurns.Count * 2)
        {
            throw new InvalidOperationException($"Scripted interaction evidence has {observedTurns.Count} turns; expected {requestedTurns.Count * 2} ordered user/assistant turns.");
        }

        for (var i = 0; i < observedTurns.Count; i++)
        {
            var observed = observedTurns[i];
            var expectedRole = i % 2 == 0 ? "user" : "assistant";
            if (EvalPaths.ReadInt(observed["sequence"], -1) != i + 1
                || !string.Equals(observed["role"]?.GetValue<string>(), expectedRole, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("Scripted interaction evidence does not preserve ordered user/assistant turns.");
            }

            var observedSession = observed["session_id"]?.GetValue<string>() ?? sessionId;
            if (!string.Equals(observedSession, sessionId, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("Scripted interaction evidence changed session identity between turns.");
            }

            if (expectedRole == "user")
            {
                var expectedText = GetInteractionTurnText(requestedTurns[i / 2], runData);
                var expectedHash = EvalPaths.Sha256Hex(EvalPaths.Utf8NoBom.GetBytes(expectedText));
                if (!string.Equals(observed["content_sha256"]?.GetValue<string>(), expectedHash, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException($"Scripted interaction user turn {i / 2} does not match its deterministic package input.");
                }
            }
            else if (!observed.ContainsKey("text"))
            {
                throw new InvalidOperationException($"Scripted interaction assistant turn {i / 2} is missing its terminal response text.");
            }
        }

        if (EvalPaths.ReadInt(interaction["final_response_sequence"]) != observedTurns.Count)
        {
            throw new InvalidOperationException("Scripted interaction evidence final response does not identify the last assistant turn.");
        }

        var finalResponse = executionResult["final_response"] as JsonObject;
        if (string.Equals(finalResponse?["status"]?.GetValue<string>(), "available", StringComparison.Ordinal)
            && !string.Equals(finalResponse?["text"]?.GetValue<string>(), observedTurns[^1]["text"]?.GetValue<string>(), StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Scripted interaction final_response does not match the last assistant turn.");
        }
    }

    public static void AssertProfileHasNoSecrets(JsonObject profile)
    {
        foreach (var prop in profile)
        {
            if (SecretFieldPattern().IsMatch(prop.Key))
            {
                throw new InvalidOperationException($"execution-profile.json must not contain secret-bearing field '{prop.Key}'.");
            }
        }
    }

    public static JsonObject BuildRunManifest(
        string skillName,
        string candidateSkillName,
        int iterationNumber,
        int evalId,
        string evalName,
        string configuration,
        List<string> repoFiles,
        string fixtureHash,
        string? skillHash,
        bool gitWorkspace,
        string skillExposure,
        string interactionFile,
        string interactionHash,
        string candidateRoot,
        JsonObject? prerequisites)
    {
        var isWithSkill = configuration == "with_skill";
        var effectiveCandidate = string.IsNullOrWhiteSpace(candidateSkillName) ? skillName : candidateSkillName;
        var manifest = new JsonObject
        {
            ["schema"] = EvalSchemas.Run,
            ["evalId"] = evalId,
            ["evalName"] = evalName,
            ["candidateSkillName"] = effectiveCandidate,
            ["skillName"] = isWithSkill ? effectiveCandidate : null,
            ["iteration"] = iterationNumber,
            ["mode"] = configuration,
            ["promptFile"] = "prompt.md",
            ["workingDirectory"] = "repo",
            ["homeDirectory"] = "home",
            ["skillDirectory"] = isWithSkill ? candidateRoot : null,
            ["freshContextRequired"] = true,
            ["filesystemIsolationRequired"] = true,
            ["isolatedHomeRequired"] = true,
            ["gitWorkspace"] = gitWorkspace,
            ["inputFiles"] = new JsonArray(repoFiles.Select(file => (JsonNode?)file).ToArray()),
            ["fixtureHash"] = fixtureHash,
            ["skillHash"] = isWithSkill ? skillHash : null,
            ["skillExposure"] = isWithSkill ? skillExposure : "none",
            ["contract"] = new JsonObject
            {
                ["sandboxRoot"] = ".",
                ["workingDirectory"] = "repo",
                ["homeDirectory"] = "home",
                ["mustNotReadOutsideSandbox"] = true,
                ["mustNotExposeGlobalSkillsOrConfig"] = true,
            },
        };
        if (prerequisites is not null) manifest["prerequisites"] = prerequisites.DeepClone();
        if (!string.IsNullOrWhiteSpace(interactionFile))
        {
            manifest["interactionFile"] = interactionFile;
            manifest["interactionHash"] = interactionHash;
        }

        return manifest;
    }

    public static ResolvedExecutionProfile ResolveExecutionProfile(string profilePath)
    {
        var resolvedPath = Path.GetFullPath(profilePath);
        if (!File.Exists(resolvedPath))
        {
            throw new FileNotFoundException($"Missing execution profile '{resolvedPath}'.", resolvedPath);
        }

        var profile = EvalPaths.ReadJsonNode(resolvedPath).AsObject();
        if (!string.Equals(profile["schema"]?.GetValue<string>(), EvalSchemas.ExecutionProfile, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"execution-profile.json must declare '{EvalSchemas.ExecutionProfile}'.");
        }

        AssertProfileHasNoSecrets(profile);
        foreach (var prop in profile)
        {
            if (!AllowedProfileProperties.Contains(prop.Key, StringComparer.Ordinal))
            {
                throw new InvalidOperationException($"execution-profile.json contains unsupported field '{prop.Key}'.");
            }
        }

        var timeout = EvalPaths.ReadInt(profile["timeout_seconds"]);
        var concurrency = EvalPaths.ReadInt(profile["concurrency"]);
        if (timeout < 1 || timeout > 86400)
        {
            throw new InvalidOperationException("execution-profile.json timeout_seconds must be between 1 and 86400.");
        }

        if (concurrency < 1)
        {
            throw new InvalidOperationException("execution-profile.json concurrency must be at least 1.");
        }

        var configProfile = profile["configuration_profile"]?.GetValue<string>() ?? string.Empty;
        var toolProfile = profile["tool_profile"]?.GetValue<string>() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(configProfile) || string.IsNullOrWhiteSpace(toolProfile))
        {
            throw new InvalidOperationException("execution-profile.json must declare configuration_profile and tool_profile.");
        }

        var runner = profile["runner"]?.GetValue<string>() ?? string.Empty;
        var model = profile["model"]?.GetValue<string>() ?? string.Empty;
        if (!string.IsNullOrWhiteSpace(runner) && !RunnerNamePattern().IsMatch(runner))
        {
            throw new InvalidOperationException("execution-profile.json runner must be a safe lowercase runner name.");
        }

        if (string.IsNullOrWhiteSpace(runner) || string.IsNullOrWhiteSpace(model))
        {
            throw new InvalidOperationException("execution-profile.json must declare non-empty runner and model before a runner can execute.");
        }

        var reasoning = profile["reasoning_effort"]?.GetValue<string>();
        return new ResolvedExecutionProfile(
            resolvedPath,
            profile,
            EvalPaths.FileSha256Hex(resolvedPath),
            runner,
            model,
            string.IsNullOrWhiteSpace(reasoning) ? null : reasoning,
            configProfile,
            toolProfile,
            timeout,
            concurrency);
    }

    public static void AssertRunnerDescriptor(JsonObject descriptor)
    {
        if (!string.Equals(descriptor["schema"]?.GetValue<string>(), EvalSchemas.Descriptor, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"Runner descriptor must declare '{EvalSchemas.Descriptor}'.");
        }

        if (!string.Equals(descriptor["protocol_version"]?.GetValue<string>(), EvalSchemas.Protocol, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"Runner descriptor protocol_version must be '{EvalSchemas.Protocol}'.");
        }

        foreach (var field in new[] { "name", "version", "platforms", "harness", "capabilities", "delegation", "configuration_profiles", "tool_profiles" })
        {
            if (!descriptor.ContainsKey(field))
            {
                throw new InvalidOperationException($"Runner descriptor is missing '{field}'.");
            }
        }

        if (string.IsNullOrWhiteSpace(descriptor["name"]?.GetValue<string>()) || string.IsNullOrWhiteSpace(descriptor["version"]?.GetValue<string>()))
        {
            throw new InvalidOperationException("Runner descriptor name and version must be non-empty.");
        }

        var harness = descriptor["harness"] as JsonObject;
        if (harness is null || !harness.ContainsKey("name") || !harness.ContainsKey("version"))
        {
            throw new InvalidOperationException("Runner descriptor harness must declare name and version.");
        }

        var capabilities = descriptor["capabilities"] as JsonObject
            ?? throw new InvalidOperationException("Runner descriptor capabilities must be a JSON object.");
        foreach (var prop in capabilities)
        {
            var val = prop.Value?.GetValue<string>() ?? string.Empty;
            if (val is not ("supported" or "conditional" or "unsupported"))
            {
                throw new InvalidOperationException($"Runner capability '{prop.Key}' must be supported, conditional, or unsupported.");
            }
        }

        string[] coreCapabilities = ["single_turn", "scripted_multi_turn_same_session"];
        foreach (var name in coreCapabilities.Concat(RequiredIsolationControls).Concat(["filesystem_confinement"]))
        {
            if (!capabilities.ContainsKey(name))
            {
                throw new InvalidOperationException($"Runner descriptor is missing required capability '{name}'.");
            }
        }

        foreach (var name in RequiredDelegationCapabilities)
        {
            if (!capabilities.ContainsKey(name))
            {
                throw new InvalidOperationException($"Runner descriptor is missing required delegation capability '{name}'.");
            }
        }

        var delegation = descriptor["delegation"] as JsonObject
            ?? throw new InvalidOperationException("Runner descriptor delegation must be a JSON object.");
        foreach (var field in new[] { "dispatch_owner", "mode", "mechanism", "worker_role", "full_capability", "model_lock", "working_directory", "result_capture", "capacity", "nested_model_execution" })
        {
            if (!delegation.ContainsKey(field))
            {
                throw new InvalidOperationException($"Runner descriptor delegation is missing '{field}'.");
            }
        }

        var dispatchOwner = delegation["dispatch_owner"]?.GetValue<string>() ?? string.Empty;
        if (dispatchOwner is not ("orchestrator" or "runner"))
        {
            throw new InvalidOperationException($"Runner delegation dispatch_owner '{dispatchOwner}' must be orchestrator or runner.");
        }

        var mode = delegation["mode"]?.GetValue<string>() ?? string.Empty;
        if (mode is not ("native_worker" or "conditional" or "unsupported"))
        {
            throw new InvalidOperationException($"Runner delegation mode '{mode}' is unsupported.");
        }

        foreach (var field in new[] { "full_capability", "model_lock", "working_directory", "result_capture", "capacity" })
        {
            var val = delegation[field]?.GetValue<string>() ?? string.Empty;
            if (val is not ("supported" or "conditional" or "unsupported" or "harness_authoritative"))
            {
                throw new InvalidOperationException($"Runner delegation '{field}' must be supported, conditional, unsupported, or harness_authoritative.");
            }
        }

        if (GetBool(delegation, "nested_model_execution", false))
        {
            throw new InvalidOperationException("Runner delegation must not describe nested model execution.");
        }
    }

    public static JsonObject CreatePreflightCheck(string name, string status, string detail) => new()
    {
        ["name"] = name,
        ["status"] = status,
        ["detail"] = detail,
    };

    public static JsonObject CreatePreflightDocument(
        JsonObject descriptor,
        ResolvedExecutionProfile profile,
        ResolvedRunContract run,
        bool compatible,
        IReadOnlyList<JsonObject>? checks = null,
        IReadOnlyList<string>? mechanisms = null,
        JsonObject? resolvedCapabilities = null,
        IReadOnlyList<string>? warnings = null,
        IReadOnlyList<string>? reasons = null)
    {
        var caps = resolvedCapabilities ?? new JsonObject();
        var assessment = AssessIsolationCapabilities(caps);
        var delegationAssessment = AssessDelegationCapabilities(descriptor, caps);
        var effectiveCompatible = compatible && assessment.MandatoryProven;
        var unproven = assessment.Unproven.ToList();
        if (!effectiveCompatible)
        {
            unproven.Add("preflight");
        }

        return new JsonObject
        {
            ["schema"] = EvalSchemas.Preflight,
            ["protocol_version"] = EvalSchemas.Protocol,
            ["status"] = effectiveCompatible ? "compatible" : "incompatible",
            ["runner"] = new JsonObject
            {
                ["name"] = descriptor["name"]?.GetValue<string>() ?? string.Empty,
                ["version"] = descriptor["version"]?.GetValue<string>() ?? string.Empty,
            },
            ["harness"] = descriptor["harness"]?.DeepClone(),
            ["run"] = new JsonObject
            {
                ["eval_id"] = run.EvalId,
                ["eval_name"] = run.EvalName,
                ["configuration"] = run.Mode,
            },
            ["requested"] = new JsonObject
            {
                ["model"] = profile.Model,
                ["reasoning_effort"] = profile.ReasoningEffort,
                ["configuration_profile"] = profile.ConfigurationProfile,
                ["tool_profile"] = profile.ToolProfile,
                ["timeout_seconds"] = profile.TimeoutSeconds,
            },
            ["checks"] = ToNodeArray(checks),
            ["resolved_capabilities"] = caps.DeepClone(),
            ["delegation"] = new JsonObject
            {
                ["dispatch_owner"] = delegationAssessment.DispatchOwner,
                ["status"] = delegationAssessment.Status,
                ["mode"] = delegationAssessment.Mode,
                ["mechanism"] = delegationAssessment.Mechanism,
                ["worker_role"] = delegationAssessment.WorkerRole,
                ["nested_model_execution"] = delegationAssessment.NestedModelExecution,
                ["required_controls"] = ToStringArray(delegationAssessment.Required),
                ["unproven_controls"] = ToStringArray(delegationAssessment.Unproven),
                ["terminal_evidence_required"] = delegationAssessment.Status == "conditional",
            },
            ["isolation"] = new JsonObject
            {
                ["level"] = effectiveCompatible ? assessment.Level : "unsupported",
                ["status"] = effectiveCompatible ? "verified" : "unverified",
                ["hard_filesystem_confinement"] = effectiveCompatible && assessment.HardFilesystemConfinement,
                ["unproven_controls"] = ToStringArray(unproven),
            },
            ["mechanisms"] = ToStringArray(mechanisms ?? []),
            ["warnings"] = ToStringArray(warnings ?? []),
            ["reasons"] = ToStringArray(reasons ?? []),
        };
    }

    public static void AssertNativeWorkerDelegation(JsonObject descriptor, JsonObject preflight)
    {
        var runnerName = descriptor["name"]?.GetValue<string>() ?? string.Empty;
        var delegation = descriptor["delegation"] as JsonObject;
        var dispatchOwner = delegation?["dispatch_owner"]?.GetValue<string>() ?? string.Empty;
        if (dispatchOwner is not ("orchestrator" or "runner"))
        {
            throw new InvalidOperationException($"Runner '{runnerName}' has no valid native dispatch owner.");
        }

        var mode = delegation?["mode"]?.GetValue<string>() ?? "unsupported";
        if (mode is not ("native_worker" or "conditional"))
        {
            throw new InvalidOperationException($"Runner '{runnerName}' cannot satisfy the mandatory native Eval Worker contract: delegation mode is '{mode}'.");
        }

        if (GetBool(delegation, "nested_model_execution", true))
        {
            throw new InvalidOperationException($"Runner '{runnerName}' describes nested model execution; one eval arm must have exactly one model-backed worker.");
        }

        if (!string.Equals(preflight["status"]?.GetValue<string>(), "compatible", StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"Runner '{runnerName}' preflight is incompatible; the orchestrator must not execute an arm in the parent context.");
        }

        var delegationPreflight = preflight["delegation"] as JsonObject;
        var delegationStatus = delegationPreflight?["status"]?.GetValue<string>() ?? "unsupported";
        if (delegationStatus is not ("supported" or "conditional"))
        {
            var unproven = (delegationPreflight?["unproven_controls"] as JsonArray ?? []).Select(n => n?.GetValue<string>() ?? string.Empty);
            throw new InvalidOperationException($"Runner '{runnerName}' native worker delegation is unavailable during preflight: {string.Join(", ", unproven)}. No parent or compatibility-execute fallback is permitted.");
        }

        if (delegationStatus == "conditional" && !GetBool(delegationPreflight, "terminal_evidence_required", false))
        {
            throw new InvalidOperationException($"Runner '{runnerName}' reports conditional native worker controls without requiring terminal evidence.");
        }

        var capabilities = preflight["resolved_capabilities"] as JsonObject;
        foreach (var name in RequiredDelegationCapabilities)
        {
            var val = capabilities?[name]?.GetValue<string>() ?? "unsupported";
            if (val is not ("supported" or "conditional"))
            {
                throw new InvalidOperationException($"Runner '{runnerName}' native worker capability '{name}' is unavailable; the orchestrator must not fall back to parent or compatibility execution.");
            }
        }
    }

    public static JsonObject CreateUnavailableMetric(string reason) => new()
    {
        ["status"] = "unavailable",
        ["reason"] = reason,
    };

    public static JsonObject CreateAvailableMetric(JsonNode? value) => new()
    {
        ["status"] = "available",
        ["value"] = value?.DeepClone(),
    };

    public static JsonObject CreateExecutionFailure(string code, string message) => new()
    {
        ["code"] = code,
        ["message"] = message,
    };

    public static void AssertPhaseOneEvidenceWritable(ResolvedRunContract run)
    {
        var runRoot = Path.GetFullPath(run.RunRoot);
        var evalDir = Path.GetDirectoryName(runRoot);
        var iterationDir = evalDir is not null ? Path.GetDirectoryName(evalDir) : null;
        if (string.IsNullOrWhiteSpace(iterationDir))
        {
            return;
        }

        var freezeRel = "execution-freeze.json";
        var manifestPath = Path.Combine(iterationDir, "manifest.json");
        if (File.Exists(manifestPath))
        {
            var manifest = EvalPaths.ReadJsonNode(manifestPath).AsObject();
            var declaredFreeze = manifest["execution_freeze"]?.GetValue<string>();
            if (!string.IsNullOrWhiteSpace(declaredFreeze))
            {
                freezeRel = declaredFreeze;
            }
        }

        EvalPaths.AssertSafeRelativePath(freezeRel, "execution freeze path");
        var freezePath = Path.Combine(iterationDir, freezeRel.Replace('/', Path.DirectorySeparatorChar));
        if (File.Exists(freezePath) || Directory.Exists(freezePath))
        {
            throw new InvalidOperationException($"Execution integrity failure: Phase 1 raw evidence is already frozen at '{freezePath}'; requires fresh Phase 1 execution.");
        }
    }

    public static JsonObject CreateExecutionResult(
        JsonObject descriptor,
        ResolvedExecutionProfile profile,
        ResolvedRunContract run,
        string status,
        string? finalResponse = null,
        string? finalResponseReason = null,
        DateTime? startedUtc = null,
        DateTime? finishedUtc = null,
        double durationSeconds = 0,
        int? exitStatus = null,
        JsonNode? failure = null,
        string? sessionId = null,
        JsonObject? isolationCapabilities = null,
        IReadOnlyList<string>? isolationMechanisms = null,
        JsonObject? resolvedConfiguration = null,
        JsonObject? telemetry = null,
        IReadOnlyList<JsonObject>? artifacts = null,
        IReadOnlyList<string>? warnings = null,
        IReadOnlyList<string>? compatibilityDeviations = null,
        JsonObject? evidence = null,
        int attemptCount = 1)
    {
        AssertPhaseOneEvidenceWritable(run);
        var assessment = AssessIsolationCapabilities(isolationCapabilities);
        var effectiveStatus = status;
        var effectiveFinalResponse = finalResponse;
        var effectiveFinalResponseReason = finalResponseReason;
        var effectiveExitStatus = exitStatus;
        var effectiveFailure = failure;
        var effectiveDeviations = (compatibilityDeviations ?? []).ToList();

        if (status != "incompatible" && !assessment.MandatoryProven)
        {
            effectiveStatus = "incompatible";
            effectiveFinalResponse = null;
            effectiveFinalResponseReason = "isolation_controls_unproven";
            effectiveExitStatus = null;
            effectiveFailure = CreateExecutionFailure("isolation_unproven", $"Mandatory isolation controls were not proven: {string.Join(", ", assessment.Unproven)}.");
            effectiveDeviations.Add("execution_rejected_because_mandatory_isolation_controls_were_unproven");
        }

        var hasResponse = !string.IsNullOrWhiteSpace(effectiveFinalResponse);
        var started = (startedUtc ?? DateTime.UtcNow).ToUniversalTime();
        var finished = (finishedUtc ?? DateTime.UtcNow).ToUniversalTime();

        var resolved = new JsonObject
        {
            ["model"] = null,
            ["reasoning_effort"] = null,
            ["configuration_profile"] = null,
            ["tool_profile"] = null,
            ["status"] = "unavailable",
            ["reason"] = "harness_only_confirmed_the_requested_configuration",
            ["accepted"] = new JsonObject
            {
                ["model"] = profile.Model,
                ["reasoning_effort"] = profile.ReasoningEffort,
                ["configuration_profile"] = profile.ConfigurationProfile,
                ["tool_profile"] = profile.ToolProfile,
            },
        };
        if (resolvedConfiguration is not null)
        {
            resolved["status"] = resolvedConfiguration["status"]?.GetValue<string>() ?? "resolved";
            resolved["reason"] = resolvedConfiguration["reason"]?.DeepClone();
            foreach (var name in new[] { "model", "reasoning_effort", "configuration_profile", "tool_profile" })
            {
                if (resolvedConfiguration[name] is { } val)
                {
                    resolved[name] = val.DeepClone();
                }
            }

            if (resolvedConfiguration["observations"] is { } obs)
            {
                resolved["observations"] = obs.DeepClone();
            }
        }

        var defaultTelemetry = new JsonObject
        {
            ["transcript"] = CreateUnavailableMetric("harness_did_not_expose_transcript"),
            ["tokens"] = CreateUnavailableMetric("harness_did_not_expose_usage"),
            ["tool_calls"] = CreateUnavailableMetric("harness_did_not_expose_tool_calls"),
            ["cost"] = CreateUnavailableMetric("harness_did_not_expose_cost"),
        };

        JsonObject finalResponseNode;
        if (hasResponse)
        {
            finalResponseNode = new JsonObject { ["status"] = "available", ["text"] = effectiveFinalResponse };
        }
        else
        {
            var unavailableReason = string.IsNullOrWhiteSpace(effectiveFinalResponseReason)
                ? "harness_did_not_return_a_final_response"
                : effectiveFinalResponseReason;
            finalResponseNode = new JsonObject
            {
                ["status"] = "unavailable",
                ["reason"] = unavailableReason,
            };
        }

        return new JsonObject
        {
            ["schema"] = EvalSchemas.ExecutionResult,
            ["protocol_version"] = EvalSchemas.Protocol,
            ["run_id"] = Guid.NewGuid().ToString("D"),
            ["session"] = new JsonObject
            {
                ["id"] = string.IsNullOrWhiteSpace(sessionId) ? Guid.NewGuid().ToString("D") : sessionId,
                ["fresh"] = true,
                ["resumed"] = false,
            },
            ["status"] = effectiveStatus,
            ["run"] = new JsonObject
            {
                ["eval_id"] = run.EvalId,
                ["eval_name"] = run.EvalName,
                ["configuration"] = run.Mode,
            },
            ["final_response"] = finalResponseNode,
            ["runner"] = new JsonObject
            {
                ["name"] = descriptor["name"]?.GetValue<string>() ?? string.Empty,
                ["version"] = descriptor["version"]?.GetValue<string>() ?? string.Empty,
            },
            ["harness"] = descriptor["harness"]?.DeepClone(),
            ["requested"] = new JsonObject
            {
                ["model"] = profile.Model,
                ["reasoning_effort"] = profile.ReasoningEffort,
                ["configuration_profile"] = profile.ConfigurationProfile,
                ["tool_profile"] = profile.ToolProfile,
                ["timeout_seconds"] = profile.TimeoutSeconds,
            },
            ["resolved"] = resolved,
            ["started_utc"] = FormatUtcTimestamp(started),
            ["finished_utc"] = FormatUtcTimestamp(finished),
            ["duration_seconds"] = Math.Max(0.0, Math.Round(durationSeconds, 3)),
            ["exit"] = new JsonObject
            {
                ["status"] = effectiveExitStatus is { } code ? JsonValue.Create(code) : null,
                ["failure"] = effectiveFailure?.DeepClone(),
            },
            ["input"] = new JsonObject
            {
                ["prompt_sha256"] = run.PromptHash,
                ["run_json_sha256"] = EvalPaths.FileSha256Hex(run.RunPath),
                ["profile_sha256"] = profile.Hash,
            },
            ["isolation"] = new JsonObject
            {
                ["status"] = effectiveStatus != "incompatible" && assessment.MandatoryProven ? "verified" : "unverified",
                ["level"] = effectiveStatus == "incompatible" ? "unsupported" : assessment.Level,
                ["hard_filesystem_confinement"] = effectiveStatus != "incompatible" && assessment.HardFilesystemConfinement,
                ["capabilities"] = (isolationCapabilities ?? new JsonObject()).DeepClone(),
                ["mechanisms"] = ToStringArray(isolationMechanisms ?? []),
                ["required_controls"] = ToStringArray(assessment.Required),
                ["unproven_controls"] = ToStringArray(assessment.Unproven),
            },
            ["telemetry"] = (telemetry ?? defaultTelemetry).DeepClone(),
            ["evidence"] = (evidence ?? new JsonObject()).DeepClone(),
            ["artifacts"] = ToNodeArray(artifacts),
            ["warnings"] = ToStringArray(warnings ?? []),
            ["compatibility_deviations"] = ToStringArray(effectiveDeviations),
            ["attempt_count"] = attemptCount,
        };
    }

    public static void AssertExecutionResult(JsonObject result)
    {
        if (!string.Equals(result["schema"]?.GetValue<string>(), EvalSchemas.ExecutionResult, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"execution-result.json must declare '{EvalSchemas.ExecutionResult}'.");
        }

        if (!string.Equals(result["protocol_version"]?.GetValue<string>(), EvalSchemas.Protocol, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"execution-result.json protocol_version must be '{EvalSchemas.Protocol}'.");
        }

        var status = result["status"]?.GetValue<string>() ?? string.Empty;
        if (!ValidTerminalStatuses.Contains(status, StringComparer.Ordinal))
        {
            throw new InvalidOperationException($"execution-result.json status '{status}' is unsupported.");
        }

        foreach (var field in new[] { "run_id", "runner", "harness", "requested", "resolved", "started_utc", "finished_utc", "duration_seconds", "exit", "final_response", "input", "isolation", "telemetry", "evidence", "artifacts", "warnings", "compatibility_deviations" })
        {
            if (!result.ContainsKey(field))
            {
                throw new InvalidOperationException($"execution-result.json is missing '{field}'.");
            }
        }

        var runIdentity = result["run"] as JsonObject;
        foreach (var field in new[] { "eval_id", "eval_name", "configuration" })
        {
            if (runIdentity is null || !runIdentity.ContainsKey(field))
            {
                throw new InvalidOperationException($"execution-result.json run.{field} must be present.");
            }
        }

        var requested = result["requested"] as JsonObject;
        if (requested is null || !requested.ContainsKey("timeout_seconds"))
        {
            throw new InvalidOperationException("execution-result.json requested.timeout_seconds must be present.");
        }

        foreach (var identityName in new[] { "runner", "harness" })
        {
            var identity = result[identityName] as JsonObject;
            foreach (var f in new[] { "name", "version" })
            {
                if (identity is null || string.IsNullOrWhiteSpace(identity[f]?.GetValue<string>()))
                {
                    throw new InvalidOperationException($"execution-result.json {identityName}.{f} must be non-empty.");
                }
            }
        }

        var exitObject = result["exit"] as JsonObject;
        if (exitObject is null || !exitObject.ContainsKey("status"))
        {
            throw new InvalidOperationException("execution-result.json exit.status must be present and numeric or null.");
        }

        if (string.IsNullOrWhiteSpace(result["run_id"]?.GetValue<string>()))
        {
            throw new InvalidOperationException("execution-result.json run_id must be non-empty.");
        }

        var session = result["session"] as JsonObject;
        if (session is null || !session.ContainsKey("id") || !GetBool(session, "fresh", false) || GetBool(session, "resumed", true))
        {
            throw new InvalidOperationException("execution-result.json must identify a fresh, non-resumed session.");
        }

        if (EvalPaths.ReadInt(result["attempt_count"]) != 1)
        {
            throw new InvalidOperationException("execution-result.json attempt_count must be exactly 1; quality retries are not allowed.");
        }

        var exitStatusNode = exitObject["status"];
        if (exitStatusNode is not null)
        {
            var isNumeric = exitStatusNode is JsonValue val
                && (val.TryGetValue<int>(out _) || val.TryGetValue<long>(out _) || val.TryGetValue<ulong>(out _));
            if (!isNumeric)
            {
                throw new InvalidOperationException("execution-result.json exit.status must be a JSON number or null; textual lifecycle labels are not valid exit codes.");
            }
        }

        var isolation = result["isolation"] as JsonObject ?? new JsonObject();
        var isolationStatus = isolation["status"]?.GetValue<string>() ?? string.Empty;
        var isolationLevel = isolation["level"]?.GetValue<string>() ?? string.Empty;
        var hardFs = GetBool(isolation, "hard_filesystem_confinement", false);
        if (isolationStatus is not ("verified" or "unverified"))
        {
            throw new InvalidOperationException($"execution-result.json isolation.status '{isolationStatus}' is unsupported.");
        }

        if (isolationLevel is not ("strict" or "pragmatic" or "unsupported"))
        {
            throw new InvalidOperationException($"execution-result.json isolation.level '{isolationLevel}' is unsupported.");
        }

        if (status == "incompatible")
        {
            if (isolationStatus != "unverified" || isolationLevel != "unsupported")
            {
                throw new InvalidOperationException("An incompatible execution must report unverified, unsupported isolation.");
            }
        }
        else
        {
            if (isolationStatus != "verified" || isolationLevel == "unsupported")
            {
                throw new InvalidOperationException("A non-incompatible execution must prove the mandatory experimental controls.");
            }

            if (isolationLevel == "strict" && !hardFs)
            {
                throw new InvalidOperationException("Strict isolation must report hard filesystem confinement.");
            }

            if (isolationLevel == "pragmatic" && hardFs)
            {
                throw new InvalidOperationException("Pragmatic isolation must not claim hard filesystem confinement.");
            }

            var caps = isolation["capabilities"] as JsonObject;
            foreach (var control in RequiredIsolationControls)
            {
                var val = caps?[control]?.GetValue<string>() ?? "unavailable";
                var ok = control == "candidate_skill_exposure" ? val is "supported" or "excluded" : val == "supported";
                if (!ok)
                {
                    throw new InvalidOperationException($"Mandatory isolation capability '{control}' is not proven.");
                }
            }
        }

        var resolved = result["resolved"] as JsonObject ?? new JsonObject();
        var resolvedStatus = resolved["status"]?.GetValue<string>() ?? string.Empty;
        if (resolvedStatus is not ("unavailable" or "accepted_request" or "resolved"))
        {
            throw new InvalidOperationException($"execution-result.json resolved.status '{resolvedStatus}' is unsupported.");
        }

        var accepted = resolved["accepted"] as JsonObject
            ?? throw new InvalidOperationException("execution-result.json resolved must preserve the requested configuration as accepted evidence.");

        if (requested.ContainsKey("provider") || resolved.ContainsKey("provider") || accepted.ContainsKey("provider"))
        {
            throw new InvalidOperationException("execution-result.json must not expose provider in portable requested/resolved configuration fields.");
        }

        var input = result["input"] as JsonObject ?? new JsonObject();
        foreach (var hashField in new[] { "prompt_sha256", "run_json_sha256", "profile_sha256" })
        {
            if (!IsSha256(input[hashField]?.GetValue<string>()))
            {
                throw new InvalidOperationException($"execution-result.json input.{hashField} must be a SHA-256 value.");
            }
        }

        if (result["duration_seconds"] is JsonValue durVal && durVal.TryGetValue<double>(out var dur) && dur < 0)
        {
            throw new InvalidOperationException("execution-result.json duration_seconds must not be negative.");
        }

        var finalResp = result["final_response"] as JsonObject ?? new JsonObject();
        var responseStatus = finalResp["status"]?.GetValue<string>() ?? string.Empty;
        if (responseStatus == "available")
        {
            if (!finalResp.ContainsKey("text"))
            {
                throw new InvalidOperationException("Available final_response must contain text.");
            }
        }
        else if (responseStatus == "unavailable")
        {
            if (string.IsNullOrWhiteSpace(finalResp["reason"]?.GetValue<string>()))
            {
                throw new InvalidOperationException("Unavailable final_response must contain a reason.");
            }
        }
        else
        {
            throw new InvalidOperationException($"final_response status '{responseStatus}' is unsupported.");
        }

        if (result["telemetry"] is JsonObject telemetryObj)
        {
            foreach (var kv in telemetryObj)
            {
                var metric = kv.Value as JsonObject;
                var metricStatus = metric?["status"]?.GetValue<string>() ?? string.Empty;
                if (metricStatus is not ("available" or "unavailable"))
                {
                    throw new InvalidOperationException($"Telemetry '{kv.Key}' must declare available or unavailable status.");
                }

                if (metricStatus == "unavailable" && string.IsNullOrWhiteSpace(metric?["reason"]?.GetValue<string>()))
                {
                    throw new InvalidOperationException($"Unavailable telemetry '{kv.Key}' must declare a reason.");
                }
            }
        }

        foreach (var artifact in (result["artifacts"] as JsonArray ?? []).OfType<JsonObject>())
        {
            var path = artifact["path"]?.GetValue<string>() ?? string.Empty;
            var scope = artifact["scope"]?.GetValue<string>() ?? string.Empty;
            EvalPaths.AssertSafeRelativePath(path, "artifact.path");
            if (scope is not ("run" or "package"))
            {
                throw new InvalidOperationException($"artifact.scope '{scope}' must be run or package.");
            }

            if (!IsSha256(artifact["sha256"]?.GetValue<string>()))
            {
                throw new InvalidOperationException("artifact.sha256 must be a SHA-256 value.");
            }

            var size = artifact["size"] is JsonValue sv && sv.TryGetValue<long>(out var l) ? l : -1;
            if (size < 0 || string.IsNullOrWhiteSpace(artifact["media_type"]?.GetValue<string>()))
            {
                throw new InvalidOperationException("artifact must declare non-negative size and media_type.");
            }
        }
    }

    public static JsonObject CreateArtifactReference(ResolvedRunContract run, string relativePath, string scope = "run", string mediaType = "application/octet-stream")
    {
        EvalPaths.AssertSafeRelativePath(relativePath, "artifact.path");
        var baseDir = scope == "run"
            ? run.RunRoot
            : Path.GetDirectoryName(Path.GetDirectoryName(run.RunRoot)!)!;
        var full = EvalPaths.ResolveContainedPath(baseDir, relativePath, "artifact.path", "File");
        return new JsonObject
        {
            ["path"] = relativePath.Replace('\\', '/'),
            ["scope"] = scope,
            ["sha256"] = EvalPaths.FileSha256Hex(full),
            ["size"] = new FileInfo(full).Length,
            ["media_type"] = mediaType,
        };
    }

    public static string GetMediaType(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".jsonl" => "application/x-ndjson",
        ".json" => "application/json",
        ".txt" => "text/plain; charset=utf-8",
        ".md" => "text/markdown; charset=utf-8",
        _ => "application/octet-stream",
    };

    public static JsonLinesParseResult ParseJsonLines(string? text)
    {
        var events = new List<JsonNode>();
        var errors = new List<string>();
        if (string.IsNullOrEmpty(text))
        {
            return new JsonLinesParseResult(events, errors);
        }

        var lineNumber = 0;
        using var reader = new StringReader(text);
        while (reader.ReadLine() is { } line)
        {
            lineNumber++;
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            try
            {
                var node = JsonNode.Parse(line);
                if (node is not null)
                {
                    events.Add(node);
                }
            }
            catch (Exception ex)
            {
                errors.Add($"line {lineNumber}: {ex.Message}");
            }
        }

        return new JsonLinesParseResult(events, errors);
    }

    public static string? GetOutputTextFromFinalResponse(JsonObject result)
    {
        var finalResp = result["final_response"] as JsonObject;
        return string.Equals(finalResp?["status"]?.GetValue<string>(), "available", StringComparison.Ordinal)
            ? finalResp?["text"]?.GetValue<string>()
            : null;
    }

    internal static bool GetBool(JsonObject? obj, string key, bool fallback)
    {
        if (obj is null || obj[key] is not JsonValue val)
        {
            return fallback;
        }

        return val.TryGetValue<bool>(out var b) ? b : fallback;
    }

    internal static JsonArray ToStringArray(IEnumerable<string> values)
    {
        var arr = new JsonArray();
        foreach (var v in values)
        {
            arr.Add(v);
        }

        return arr;
    }

    internal static JsonArray ToNodeArray(IEnumerable<JsonObject>? nodes)
    {
        var arr = new JsonArray();
        if (nodes is not null)
        {
            foreach (var n in nodes)
            {
                arr.Add(n.DeepClone());
            }
        }

        return arr;
    }

    private static string ExpandWindowsShortPath(string path)
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(path) || !path.Contains('~', StringComparison.Ordinal))
        {
            return path;
        }

        try
        {
            var required = GetLongPathNameW(path, null, 0);
            if (required == 0)
            {
                return path;
            }

            var buffer = new char[required];
            var written = GetLongPathNameW(path, buffer, required);
            if (written > 0 && written < required)
            {
                return new string(buffer, 0, (int)written);
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or System.Runtime.InteropServices.ExternalException)
        {
            // Best-effort Windows 8.3 short-path expansion; fall back to the original path if kernel32 lookup fails.
        }

        return path;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetLongPathNameW(string lpszShortPath, [Out] char[]? lpszLongPath, uint cchBuffer);

    [GeneratedRegex(@"^[0-9a-f]{64}$", RegexOptions.CultureInvariant)]
    private static partial Regex Sha256Pattern();

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._-]*$", RegexOptions.CultureInvariant)]
    private static partial Regex CandidateSkillNamePattern();

    [GeneratedRegex(@"^[a-z0-9][a-z0-9-]*$", RegexOptions.CultureInvariant)]
    private static partial Regex RunnerNamePattern();

    [GeneratedRegex(@"(?i)(secret|token|password|credential|api[_-]?key|private[_-]?key)", RegexOptions.CultureInvariant)]
    private static partial Regex SecretFieldPattern();
}
