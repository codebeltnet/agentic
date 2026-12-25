using System.IO.Enumeration;
using System.Text.Json.Nodes;

namespace Agentic.Evals;

/// <summary>The verified freeze of a package, with the Phase 1 aggregate when an orchestration state exists.</summary>
internal sealed record ExecutionFreezeVerification(string Path, JsonObject Freeze, JsonObject? Aggregate)
{
    public bool? PhaseOneSuccess => Aggregate is null ? null : ExecutionFreeze.IsPhaseOneSuccess(Aggregate);
}

/// <summary>
/// The immutable raw-evidence freeze (ports <c>tooling/eval-runners/execution-freeze.ps1</c>). It is created only after
/// every Phase 1 arm has a terminal, runner-produced result and records the exact manifest destinations and hashes of
/// those results and of every raw artifact they reference. Later bridge, grading and reporting steps verify it; none
/// of them can replace it when a file changes. Creation and verification both live here, because the
/// <c>orchestration_state_sha256</c> fingerprint must be computed the same way on both sides.
/// </summary>
internal static class ExecutionFreeze
{
    public const string DefaultRelativePath = "execution-freeze.json";
    public const string OrchestrationStateFileName = "orchestration-state.json";

    private static readonly string[] RequiredEntryFields =
        ["worker_id", "eval_id", "eval_name", "configuration", "run_manifest", "execution_result", "execution_result_sha256", "runner", "harness", "requested_model", "session_id", "terminal_status", "finished_utc"];

    private static readonly HashSet<string> ExcludedWorkspaceSegments = new(StringComparer.OrdinalIgnoreCase)
        { ".git", "bin", "obj", ".vs", ".bot", "__pycache__", "BenchmarkDotNet.Artifacts", "TestResults", "node_modules" };

    public static string GetPath(string iterationDirectory, string relativePath = DefaultRelativePath)
    {
        EvalPaths.AssertSafeRelativePath(relativePath, "execution freeze path");
        return Path.GetFullPath(Path.Combine(EvalPaths.ResolveRealPath(iterationDirectory), relativePath.Replace('/', Path.DirectorySeparatorChar)));
    }

    /// <summary>The fingerprint of an orchestration state without its freeze reference, which is added after the freeze.</summary>
    public static string StateFingerprint(JsonObject state) => EvalPaths.JsonFingerprint(EvalPaths.WithoutProperty(state, "execution_freeze"));

    public static JsonObject Create(string iterationDirectory, JsonObject manifest, ResolvedExecutionProfile profile)
    {
        var iteration = EvalPaths.ResolveRealPath(iterationDirectory);
        var statePath = Path.Combine(iteration, OrchestrationStateFileName);
        var state = File.Exists(statePath) ? EvalPaths.ReadJsonNode(statePath).AsObject() : null;

        // The state receives the freeze reference only after this document is written. Hash every other state field
        // now so the terminal ledger and concurrency evidence cannot be hand-edited after Phase 1.
        var stateFingerprint = state is null ? null : StateFingerprint(state);
        var entries = new JsonArray();
        foreach (var record in OrderedRecords(iteration, manifest))
        {
            if (!File.Exists(record.ExecutionResultPath))
            {
                throw new InvalidOperationException($"Execution freeze cannot be created because '{record.ExecutionResultRelative}' is missing.");
            }

            var run = RunnerContracts.ResolveRunContract(record.RunManifestPath);
            var raw = EvalPaths.ReadJsonNode(record.ExecutionResultPath).AsObject();
            RunnerContracts.AssertExecutionResult(raw);
            var runIdentity = raw["run"] as JsonObject;
            if (EvalPaths.ReadInt(runIdentity?["eval_id"]) != record.EvalId
                || !string.Equals(Text(runIdentity?["eval_name"]), record.EvalName, StringComparison.Ordinal)
                || !string.Equals(Text(runIdentity?["configuration"]), record.Configuration, StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"Execution integrity failure: '{record.ExecutionResultRelative}' does not identify its exact manifest arm.");
            }

            var input = raw["input"] as JsonObject;
            if (!string.Equals(Text(input?["prompt_sha256"]), run.PromptHash, StringComparison.Ordinal)
                || !string.Equals(Text(input?["run_json_sha256"]), EvalPaths.FileSha256Hex(run.RunPath), StringComparison.Ordinal)
                || !string.Equals(Text(input?["profile_sha256"]), profile.Hash, StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"Execution integrity failure: '{record.ExecutionResultRelative}' has an input hash that does not match its prepared run or profile.");
            }

            RunnerContracts.AssertInteractionResultEvidence(raw, run);
            AssertTerminalLedgerEntry(record, raw, state);

            var artifacts = new JsonArray();
            foreach (var artifact in ArtifactsOf(raw).OrderBy(a => Text(a["scope"]), StringComparer.Ordinal).ThenBy(a => Text(a["path"]), StringComparer.Ordinal))
            {
                artifacts.Add(CreateArtifactEntry(artifact, run, iteration));
            }

            var runner = raw["runner"] as JsonObject;
            var harness = raw["harness"] as JsonObject;
            var deliverables = ReadDeliverables(EvalPaths.ReadJsonNode(record.MetadataPath).AsObject());
            var workspaceFiles = CollectWorkspaceFiles(run, deliverables);
            var entry = new JsonObject
            {
                ["worker_id"] = EvalOrchestration.WorkerId(record),
                ["eval_id"] = record.EvalId,
                ["eval_name"] = record.EvalName,
                ["configuration"] = record.Configuration,
                ["run_id"] = Text(raw["run_id"]),
                ["run_manifest"] = record.RunManifestRelative,
                ["execution_result"] = record.ExecutionResultRelative,
                ["execution_result_sha256"] = EvalPaths.FileSha256Hex(record.ExecutionResultPath),
                ["raw_artifacts"] = artifacts,
                ["workspace_files"] = workspaceFiles,
                ["runner"] = new JsonObject { ["name"] = Text(runner?["name"]), ["version"] = Text(runner?["version"]) },
                ["harness"] = new JsonObject { ["name"] = Text(harness?["name"]), ["version"] = Text(harness?["version"]) },
                ["requested_model"] = Text((raw["requested"] as JsonObject)?["model"]),
                ["observed_model"] = ObservedModel(raw),
                ["resolved_model"] = (raw["resolved"] as JsonObject)?["model"]?.DeepClone(),
                ["session_id"] = Text((raw["session"] as JsonObject)?["id"]),
                ["thread_id"] = ThreadId(raw),
                ["terminal_status"] = Text(raw["status"]),
                ["finished_utc"] = Text(raw["finished_utc"]),
            };
            if (deliverables.Count > 0)
            {
                // A declared path without files stays in the evidence, so that an arm that left nothing there is not mistaken for one whose files were not collected.
                entry["deliverables"] = new JsonArray(deliverables.Select(pattern => (JsonNode?)new JsonObject
                {
                    ["path"] = pattern,
                    ["files"] = new JsonArray(workspaceFiles.Select(file => Text(file!["path"])).Where(path => MatchesDeliverable(pattern, path)).Select(path => (JsonNode?)path).ToArray()),
                }).ToArray());
            }

            entries.Add(entry);
        }

        return new JsonObject
        {
            ["schema"] = EvalSchemas.ExecutionFreeze,
            ["version"] = 1,
            ["generated_utc"] = EvalPaths.FormatUtcTimestamp(DateTime.UtcNow),
            ["manifest_schema"] = Text(manifest["schema"]),
            ["profile_sha256"] = profile.Hash,
            ["runner"] = profile.Runner,
            ["model"] = profile.Model,
            ["orchestration_state_sha256"] = stateFingerprint,
            ["executions"] = entries,
        };
    }

    /// <summary>
    /// Reads the optional <c>deliverables</c> of an eval definition or its metadata: workspace paths of the files that the task is
    /// expected to produce, for results in directories that the freeze otherwise leaves out, such as <c>.bot</c>. A <c>*</c> stands for
    /// any characters within one segment and never for an excluded directory, which the declaration has to name.
    /// </summary>
    internal static IReadOnlyList<string> ReadDeliverables(JsonObject definition)
    {
        if (definition["deliverables"] is not { } declared) return [];
        if (declared is not JsonArray { Count: > 0 } items) throw new InvalidOperationException("deliverables must be a nonempty array of workspace paths.");
        var deliverables = new List<string>();
        foreach (var item in items)
        {
            var path = item is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
            EvalPaths.AssertSafeRelativePath(path, "deliverables");
            if (path!.Contains('\\') || path.Split('/').Any(segment => segment is "" or "." or "**" || segment.Equals(".git", StringComparison.OrdinalIgnoreCase)))
            {
                throw new InvalidOperationException($"deliverables path '{path}' must name each directory with '/', without '**' or '.git'.");
            }

            deliverables.Add(path);
        }

        return deliverables;
    }

    /// <summary>Writes the freeze once. A second freeze would re-bless a new raw-evidence state.</summary>
    public static string Write(string iterationDirectory, JsonObject freeze, string relativePath = DefaultRelativePath)
    {
        var path = GetPath(iterationDirectory, relativePath);
        if (File.Exists(path))
        {
            throw new InvalidOperationException($"Execution freeze already exists at '{path}'; a second freeze would re-bless a new raw-evidence state.");
        }

        if (!string.Equals(Text(freeze["schema"]), EvalSchemas.ExecutionFreeze, StringComparison.Ordinal) || EvalPaths.ReadInt(freeze["version"]) != 1)
        {
            throw new InvalidOperationException("Execution freeze has an unsupported schema or version.");
        }

        EvalPaths.WriteJsonFile(path, freeze);
        return path;
    }

    public static ExecutionFreezeVerification Verify(string iterationDirectory, string relativePath = DefaultRelativePath, bool requireOrchestrationState = false)
    {
        var iteration = EvalPaths.ResolveRealPath(iterationDirectory);
        var manifestPath = Path.Combine(iteration, "manifest.json");
        var profilePath = Path.Combine(iteration, "execution-profile.json");
        if (!File.Exists(manifestPath)) throw new InvalidOperationException("Execution integrity failure: manifest.json is missing.");
        if (!File.Exists(profilePath)) throw new InvalidOperationException("Execution integrity failure: execution-profile.json is missing.");
        var manifest = EvalPaths.ReadJsonNode(manifestPath).AsObject();
        var declaredFreezePath = Text(manifest["execution_freeze"]);
        if (string.IsNullOrWhiteSpace(declaredFreezePath))
        {
            throw new InvalidOperationException("Execution integrity failure: manifest.json does not declare execution_freeze.");
        }

        if (!string.Equals(declaredFreezePath, relativePath, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"Execution integrity failure: requested freeze path '{relativePath}' does not match manifest.execution_freeze '{declaredFreezePath}'.");
        }

        var profile = RunnerContracts.ResolveExecutionProfile(profilePath);
        var freezePath = GetPath(iteration, relativePath);
        if (!File.Exists(freezePath))
        {
            throw new InvalidOperationException($"Execution integrity failure: frozen raw evidence is missing at '{relativePath}'; Phase 1 must be rerun.");
        }

        var freeze = EvalPaths.ReadJsonNode(freezePath).AsObject();
        if (!string.Equals(Text(freeze["schema"]), EvalSchemas.ExecutionFreeze, StringComparison.Ordinal) || EvalPaths.ReadInt(freeze["version"]) != 1)
        {
            throw new InvalidOperationException("Execution integrity failure: execution-freeze.json has an unsupported schema or version.");
        }

        if (!string.Equals(Text(freeze["manifest_schema"]), Text(manifest["schema"]), StringComparison.Ordinal)
            || !string.Equals(Text(freeze["profile_sha256"]), profile.Hash, StringComparison.Ordinal)
            || !string.Equals(Text(freeze["runner"]), profile.Runner, StringComparison.Ordinal)
            || !string.Equals(Text(freeze["model"]), profile.Model, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Execution integrity failure: execution-freeze.json does not match the selected execution profile.");
        }

        var statePath = Path.Combine(iteration, OrchestrationStateFileName);
        JsonObject? state = null;
        if (requireOrchestrationState && !File.Exists(statePath))
        {
            throw new InvalidOperationException("Execution integrity failure: orchestration-state.json is missing; the Phase 1 terminal ledger is incomplete.");
        }

        if (File.Exists(statePath))
        {
            state = EvalPaths.ReadJsonNode(statePath).AsObject();
            if (state["execution_freeze"] is not JsonObject freezeReference)
            {
                throw new InvalidOperationException("Execution integrity failure: orchestration-state.json does not reference execution-freeze.json.");
            }

            if (!string.Equals(Text(freezeReference["path"]), relativePath, StringComparison.Ordinal)
                || !string.Equals(Text(freezeReference["sha256"]), EvalPaths.FileSha256Hex(freezePath), StringComparison.Ordinal))
            {
                throw new InvalidOperationException("Execution integrity failure: execution-freeze.json does not match the immutable orchestration-state reference.");
            }

            var frozenStateHash = Text(freeze["orchestration_state_sha256"]);
            if (!EvalPaths.IsSha256Hex(frozenStateHash))
            {
                throw new InvalidOperationException("Execution integrity failure: execution-freeze.json is missing the orchestration-state integrity hash.");
            }

            if (!string.Equals(StateFingerprint(state), frozenStateHash, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("Execution integrity failure: orchestration-state.json changed after the Phase 1 freeze; requires fresh Phase 1 execution.");
            }
        }

        var records = OrderedRecords(iteration, manifest);
        var entryMap = EntryMap(freeze);
        if (entryMap.Count != records.Count)
        {
            throw new InvalidOperationException($"Execution integrity failure: frozen arm count {entryMap.Count} does not match manifest arm count {records.Count}.");
        }

        foreach (var record in records)
        {
            VerifyArm(iteration, record, entryMap, state);
        }

        var aggregate = state is null ? null : CreatePhaseOneAggregate(records.Count, state);
        return new ExecutionFreezeVerification(freezePath, freeze, aggregate);
    }

    public static void AssertTerminalLedgerEntry(ManifestRunRecord record, JsonObject raw, JsonObject? state)
    {
        if (state?["completed"] is not JsonObject completed)
        {
            return;
        }

        var workerId = EvalOrchestration.WorkerId(record);
        if (!completed.ContainsKey(workerId))
        {
            throw new InvalidOperationException($"Execution integrity failure: orchestration terminal ledger is missing '{workerId}'.");
        }

        var terminal = completed[workerId] as JsonObject;
        if (!string.Equals(Text(terminal?["worker_id"]), workerId, StringComparison.Ordinal)
            || EvalPaths.ReadInt(terminal?["eval_id"]) != record.EvalId
            || !string.Equals(Text(terminal?["configuration"]), record.Configuration, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"Execution integrity failure: orchestration terminal ledger identity for '{workerId}' does not match the manifest arm.");
        }

        if (!string.Equals(Text(terminal?["status"]), Text(raw["status"]), StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"Execution integrity failure: orchestration terminal ledger status for '{workerId}' does not match its frozen raw result.");
        }

        var ledgerSession = Text(terminal?["worker_session_id"]);
        if (!string.IsNullOrWhiteSpace(ledgerSession) && !string.Equals(ledgerSession, Text((raw["session"] as JsonObject)?["id"]), StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"Execution integrity failure: orchestration terminal ledger session for '{workerId}' does not match its frozen raw result.");
        }
    }

    public static JsonObject CreatePhaseOneAggregate(int expectedCount, JsonObject? state)
    {
        var entries = state?["completed"] is JsonObject completed
            ? completed.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => p.Value).OfType<JsonObject>().ToList()
            : [];
        int Count(string status) => entries.Count(e => string.Equals(Text(e["status"]), status, StringComparison.Ordinal));
        var aggregate = new JsonObject
        {
            ["expected_count"] = expectedCount,
            ["terminal_count"] = entries.Count,
            ["completed_count"] = Count("completed"),
            ["failed_count"] = Count("failed"),
            ["timed_out_count"] = Count("timed_out"),
            ["cancelled_count"] = Count("cancelled"),
            ["incompatible_count"] = Count("incompatible"),
            ["evidence_validation_failed_count"] = entries.Count(e => !string.Equals(Text((e["evidence_validation"] as JsonObject)?["status"]), "passed", StringComparison.Ordinal)),
        };
        aggregate["status"] = IsPhaseOneSuccess(aggregate) ? "completed" : "failed";
        return aggregate;
    }

    public static bool IsPhaseOneSuccess(JsonObject aggregate)
    {
        var expected = EvalPaths.ReadInt(aggregate["expected_count"]);
        return EvalPaths.ReadInt(aggregate["terminal_count"]) == expected
            && EvalPaths.ReadInt(aggregate["completed_count"]) == expected
            && EvalPaths.ReadInt(aggregate["failed_count"]) == 0
            && EvalPaths.ReadInt(aggregate["timed_out_count"]) == 0
            && EvalPaths.ReadInt(aggregate["cancelled_count"]) == 0
            && EvalPaths.ReadInt(aggregate["incompatible_count"]) == 0
            && EvalPaths.ReadInt(aggregate["evidence_validation_failed_count"]) == 0;
    }

    private static void VerifyArm(string iteration, ManifestRunRecord record, Dictionary<string, JsonObject> entryMap, JsonObject? state)
    {
        var key = $"{record.EvalId}|{record.Configuration}";
        if (!entryMap.TryGetValue(key, out var entry))
        {
            throw new InvalidOperationException($"Execution integrity failure: execution-freeze.json is missing manifest arm '{record.EvalName}/{record.Configuration}'.");
        }

        var workerId = EvalOrchestration.WorkerId(record);
        foreach (var field in RequiredEntryFields)
        {
            if (!entry.ContainsKey(field))
            {
                throw new InvalidOperationException($"Execution integrity failure: frozen arm '{workerId}' is missing '{field}'.");
            }
        }

        if (!string.Equals(Text(entry["worker_id"]), workerId, StringComparison.Ordinal)
            || EvalPaths.ReadInt(entry["eval_id"]) != record.EvalId
            || !string.Equals(Text(entry["eval_name"]), record.EvalName, StringComparison.Ordinal)
            || !string.Equals(Text(entry["configuration"]), record.Configuration, StringComparison.Ordinal)
            || !string.Equals(Text(entry["run_manifest"]), record.RunManifestRelative, StringComparison.Ordinal)
            || !string.Equals(Text(entry["execution_result"]), record.ExecutionResultRelative, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"Execution integrity failure: frozen worker identity for '{workerId}' does not match manifest-declared paths.");
        }

        var run = RunnerContracts.ResolveRunContract(record.RunManifestPath);
        var executionPath = EvalManifestPaths.ResolveDeclaredPath(iteration, record.ExecutionResultRelative, $"{workerId}.execution_result", "File", requireExists: true);
        var currentHash = EvalPaths.FileSha256Hex(executionPath);
        var frozenHash = Text(entry["execution_result_sha256"]);
        if (!string.Equals(currentHash, frozenHash, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Execution integrity failure: frozen raw execution result changed for {workerId} (expected {frozenHash}, found {currentHash}); requires fresh Phase 1 execution.");
        }

        var raw = EvalPaths.ReadJsonNode(executionPath).AsObject();
        RunnerContracts.AssertExecutionResult(raw);
        RunnerContracts.AssertInteractionResultEvidence(raw, run);
        AssertTerminalLedgerEntry(record, raw, state);

        var entryRunner = entry["runner"] as JsonObject;
        var entryHarness = entry["harness"] as JsonObject;
        var rawRunner = raw["runner"] as JsonObject;
        var rawHarness = raw["harness"] as JsonObject;
        if (!Same(entryRunner?["name"], rawRunner?["name"]) || !Same(entryRunner?["version"], rawRunner?["version"])
            || !Same(entryHarness?["name"], rawHarness?["name"]) || !Same(entryHarness?["version"], rawHarness?["version"])
            || !Same(entry["requested_model"], (raw["requested"] as JsonObject)?["model"])
            || !string.Equals(Text(entry["observed_model"]), ObservedModel(raw) ?? string.Empty, StringComparison.Ordinal)
            || !Same(entry["resolved_model"], (raw["resolved"] as JsonObject)?["model"])
            || !string.Equals(Text(entry["thread_id"]), ThreadId(raw) ?? string.Empty, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"Execution integrity failure: frozen transport identity changed for {workerId}; requires fresh Phase 1 execution.");
        }

        if (!Same(raw["run_id"], entry["run_id"]) || !Same((raw["session"] as JsonObject)?["id"], entry["session_id"])
            || !Same(raw["finished_utc"], entry["finished_utc"]) || !Same(raw["status"], entry["terminal_status"]))
        {
            throw new InvalidOperationException($"Execution integrity failure: frozen terminal identity changed for {workerId}; requires fresh Phase 1 execution.");
        }

        var frozenArtifacts = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        foreach (var artifact in (entry["raw_artifacts"] as JsonArray ?? []).OfType<JsonObject>())
        {
            var artifactKey = $"{Text(artifact["scope"])}|{Text(artifact["path"])}";
            if (!frozenArtifacts.TryAdd(artifactKey, artifact))
            {
                throw new InvalidOperationException($"Execution integrity failure: frozen arm '{workerId}' contains duplicate raw artifact '{artifactKey}'.");
            }
        }

        var currentArtifacts = ArtifactsOf(raw);
        if (frozenArtifacts.Count != currentArtifacts.Count)
        {
            throw new InvalidOperationException($"Execution integrity failure: raw artifact references changed for {workerId}; requires fresh Phase 1 execution.");
        }

        foreach (var artifact in currentArtifacts)
        {
            if (!frozenArtifacts.TryGetValue($"{Text(artifact["scope"])}|{Text(artifact["path"])}", out var frozenArtifact))
            {
                throw new InvalidOperationException($"Execution integrity failure: raw artifact references changed for {workerId}; requires fresh Phase 1 execution.");
            }

            var fullPath = ResolveArtifactPath(run, iteration, artifact);
            var currentArtifactHash = EvalPaths.FileSha256Hex(fullPath);
            var frozenArtifactHash = Text(frozenArtifact["sha256"]);
            if (!string.Equals(currentArtifactHash, frozenArtifactHash, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"Execution integrity failure: frozen raw artifact changed for {workerId} at '{Text(artifact["path"])}' (expected {frozenArtifactHash}, found {currentArtifactHash}); requires fresh Phase 1 execution.");
            }

            if (!string.Equals(currentArtifactHash, Text(artifact["sha256"]), StringComparison.Ordinal)
                || new FileInfo(fullPath).Length != ReadLong(frozenArtifact["size"]))
            {
                throw new InvalidOperationException($"Execution integrity failure: raw artifact record changed for {workerId} at '{Text(artifact["path"])}'; requires fresh Phase 1 execution.");
            }
        }

        if (entry["workspace_files"] is JsonArray frozenWorkspaceFiles)
        {
            foreach (var item in frozenWorkspaceFiles.OfType<JsonObject>())
            {
                var relative = Text(item["path"]);
                var fullPath = EvalPaths.ResolveContainedPath(run.WorkingDirectoryPath, relative, "workspace_files.path", "File");
                var actualHash = EvalPaths.FileSha256Hex(fullPath);
                var expectedHash = Text(item["sha256"]);
                if (!string.Equals(actualHash, expectedHash, StringComparison.Ordinal)
                    || new FileInfo(fullPath).Length != ReadLong(item["size"]))
                {
                    throw new InvalidOperationException(
                        $"Execution integrity failure: frozen workspace file changed for {workerId} at '{relative}'; requires fresh Phase 1 execution.");
                }
            }
        }
    }

    private static Dictionary<string, JsonObject> EntryMap(JsonObject freeze)
    {
        var map = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        var previousEvalId = -1;
        var previousConfiguration = string.Empty;
        foreach (var entry in (freeze["executions"] as JsonArray ?? []).OfType<JsonObject>())
        {
            var evalId = EvalPaths.ReadInt(entry["eval_id"]);
            var configuration = Text(entry["configuration"]);
            var key = $"{evalId}|{configuration}";
            if (map.ContainsKey(key))
            {
                throw new InvalidOperationException($"Execution freeze contains duplicate arm '{key}'.");
            }

            if (evalId < previousEvalId || (evalId == previousEvalId && string.CompareOrdinal(previousConfiguration, configuration) > 0))
            {
                throw new InvalidOperationException("Execution freeze executions must be in deterministic eval_id/configuration order.");
            }

            previousEvalId = evalId;
            previousConfiguration = configuration;
            map[key] = entry;
        }

        return map;
    }

    private static List<ManifestRunRecord> OrderedRecords(string iteration, JsonObject manifest) =>
        EvalManifestPaths.GetRunRecords(iteration, manifest)
            .OrderBy(r => r.EvalId)
            .ThenBy(r => r.Configuration, StringComparer.Ordinal)
            .ToList();

    private static List<JsonObject> ArtifactsOf(JsonObject raw) => (raw["artifacts"] as JsonArray ?? []).OfType<JsonObject>().ToList();

    private static bool MatchesDeliverable(string pattern, string relativePath)
    {
        var expected = pattern.Split('/');
        var actual = relativePath.Split('/');
        return expected.Length == actual.Length && expected.Zip(actual).All(pair => ExcludedWorkspaceSegments.Contains(pair.Second)
            ? string.Equals(pair.First, pair.Second, StringComparison.Ordinal)
            : FileSystemName.MatchesSimpleExpression(pair.First, pair.Second, ignoreCase: false));
    }

    private static JsonArray CollectWorkspaceFiles(ResolvedRunContract run, IReadOnlyList<string> deliverables)
    {
        var entries = new JsonArray();
        if (!Directory.Exists(run.WorkingDirectoryPath))
        {
            return entries;
        }

        var fullRoot = Path.GetFullPath(run.WorkingDirectoryPath);
        var files = new List<(string Relative, string Full)>();
        // A link can lead out of the workspace, so neither linked files nor linked directories are evidence of this arm.
        var withoutLinks = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false };
        foreach (var file in Directory.EnumerateFiles(fullRoot, "*", withoutLinks))
        {
            var relative = Path.GetRelativePath(fullRoot, file).Replace('\\', '/');
            if (relative.Split('/').Any(seg => ExcludedWorkspaceSegments.Contains(seg)) && !deliverables.Any(pattern => MatchesDeliverable(pattern, relative)))
            {
                continue;
            }

            files.Add((relative, file));
        }

        foreach (var (relative, full) in files.OrderBy(item => item.Relative, StringComparer.Ordinal))
        {
            entries.Add(new JsonObject
            {
                ["path"] = relative,
                ["sha256"] = EvalPaths.FileSha256Hex(full),
                ["size"] = new FileInfo(full).Length,
            });
        }

        return entries;
    }

    private static JsonObject CreateArtifactEntry(JsonObject artifact, ResolvedRunContract run, string iteration)
    {
        var path = Text(artifact["path"]);
        var scope = Text(artifact["scope"]);
        var fullPath = ResolveArtifactPath(run, iteration, artifact);
        var actualHash = EvalPaths.FileSha256Hex(fullPath);
        if (!string.Equals(actualHash, Text(artifact["sha256"]), StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"Execution integrity failure: raw artifact '{scope}:{path}' does not match the hash in execution-result.json.");
        }

        var actualSize = new FileInfo(fullPath).Length;
        if (actualSize != ReadLong(artifact["size"], -1))
        {
            throw new InvalidOperationException($"Execution integrity failure: raw artifact '{scope}:{path}' does not match the size in execution-result.json.");
        }

        return new JsonObject
        {
            ["scope"] = scope,
            ["path"] = path,
            ["sha256"] = actualHash,
            ["size"] = actualSize,
            ["media_type"] = Text(artifact["media_type"]),
        };
    }

    private static string ResolveArtifactPath(ResolvedRunContract run, string iteration, JsonObject artifact)
    {
        var path = Text(artifact["path"]);
        return Text(artifact["scope"]) switch
        {
            "run" => EvalPaths.ResolveContainedPath(run.RunRoot, path, "execution-result artifact.path", "File"),
            "package" => EvalPaths.ResolveContainedPath(iteration, path, "execution-result package artifact.path", "File"),
            var scope => throw new InvalidOperationException($"Unsupported execution-result artifact scope '{scope}'."),
        };
    }

    private static string? ObservedModel(JsonObject raw)
    {
        var observed = Text(((raw["evidence"] as JsonObject)?["delegation"] as JsonObject)?["observed_model"]);
        if (!string.IsNullOrWhiteSpace(observed)) return observed;
        var resolved = Text((raw["resolved"] as JsonObject)?["model"]);
        return string.IsNullOrWhiteSpace(resolved) ? null : resolved;
    }

    private static string? ThreadId(JsonObject raw)
    {
        var delegation = (raw["evidence"] as JsonObject)?["delegation"] as JsonObject;
        foreach (var name in new[] { "thread_id", "thread_session_id", "session_id" })
        {
            var value = Text(delegation?[name]);
            if (!string.IsNullOrWhiteSpace(value)) return value;
        }

        return null;
    }

    private static long ReadLong(JsonNode? node, long fallback = 0) =>
        node is JsonValue value && value.TryGetValue<long>(out var number) ? number : fallback;

    private static bool Same(JsonNode? left, JsonNode? right) => string.Equals(Text(left), Text(right), StringComparison.Ordinal);

    private static string Text(JsonNode? node) => PackageIntegrity.JsonText(node);
}
