using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Agentic.Evals;

/// <summary>Options for <see cref="EvalResultBridge.BridgeManifestAsync"/>.</summary>
internal sealed record ManifestBridgeOptions(
    bool RequireComplete = false,
    bool RequireNativeDelegation = false,
    bool RequireParallelDispatch = false,
    string OrchestrationStatePath = "orchestration-state.json");

/// <summary>
/// Bridges frozen, runner-produced <c>execution-result.json</c> files into the canonical <c>eval-result/2</c> results
/// that grading and reporting read. The bridge reads no expected output or assertions, preserves an existing grading
/// array, revalidates raw artifact provenance and leaves unavailable telemetry null. It is a validator of frozen
/// evidence, never an authority that can bless a new raw hash.
/// </summary>
internal static partial class EvalResultBridge
{
    /// <summary>
    /// Bridges every manifest arm after verifying runner tools, runner identity and the complete execution freeze, then
    /// validates the manifest result set. Returns the <c>eval-manifest-bridge/1</c> summary.
    /// </summary>
    public static async Task<JsonObject> BridgeManifestAsync(string iterationDirectory, ManifestBridgeOptions options, CancellationToken cancellationToken = default)
    {
        var iteration = RequireIteration(iterationDirectory);
        var manifest = ReadManifest(iteration);
        PackageIntegrity.AssertRunnerToolsIntegrity(iteration, manifest);
        var identity = await PackageIntegrity.AssertRunnerIdentityAsync(iteration, manifest, readsEvidence: true, cancellationToken: cancellationToken).ConfigureAwait(false);
        var records = EvalManifestPaths.GetRunRecords(iteration, manifest);

        // Validate the complete immutable Phase 1 ledger before any one-arm bridge can write a canonical result. This is
        // read-only: a changed raw result or artifact is a failed evaluation, never a new blessing.
        var freeze = ExecutionFreeze.Verify(iteration, requireOrchestrationState: true);
        if (options.RequireComplete)
        {
            AssertPhaseOneSuccess(freeze.Aggregate, "Manifest bridge Phase 1");
        }

        var requireNativeDelegation = options.RequireNativeDelegation
            || string.Equals(Text((identity.Descriptor["delegation"] as JsonObject)?["dispatch_owner"]), "runner", StringComparison.Ordinal);
        JsonNode? parallelDispatch = null;
        if (options.RequireParallelDispatch)
        {
            EvalPaths.AssertSafeRelativePath(options.OrchestrationStatePath, "orchestration state path");
            var statePath = Path.Combine(iteration, options.OrchestrationStatePath.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(statePath))
            {
                throw new InvalidOperationException($"Parallel native-worker orchestration requires '{options.OrchestrationStatePath}' at the iteration root.");
            }

            var plan = EvalOrchestration.CreatePlan(iteration, manifest, identity.Profile.Profile, identity.Descriptor);
            parallelDispatch = EvalOrchestration.AssertConcurrency(plan, EvalPaths.ReadJsonNode(statePath).AsObject());
        }

        var shadows = EvalManifestPaths.GetShadowResultFiles(records);
        if (shadows.Count > 0)
        {
            throw new InvalidOperationException(string.Join(Environment.NewLine, shadows.Select(s =>
                $"{s.EvalName}/{s.Configuration} has unreferenced result-like sibling '{s.Path}'; use the exact manifest result '{s.CanonicalPath}'.")));
        }

        var missing = new JsonArray();
        foreach (var record in records)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!File.Exists(record.ExecutionResultPath))
            {
                missing.Add($"{record.EvalName}/{record.Configuration}");
                continue;
            }

            // Always bridge: the raw result is the authoritative terminal evidence, and a status or path match alone
            // cannot prove that the canonical result reflects the current raw file. The freeze was verified above and
            // the one-arm bridge only writes canonical results, which the freeze does not cover.
            try
            {
                BridgeArm(iteration, record.RunManifestPath, record.ExecutionResultPath, record.ResultPath, requireNativeDelegation, identity.Descriptor, identity.Profile);
            }
            catch (InvalidOperationException ex)
            {
                throw new InvalidOperationException(
                    $"{record.EvalName}/{record.Configuration} bridge failed for manifest paths run='{record.RunManifestRelative}', execution='{record.ExecutionResultRelative}', result='{record.ResultRelative}': {ex.Message}", ex);
            }
        }

        var validation = EvalManifestPaths.ValidateManifestResults(iteration, manifest, records, options.RequireComplete);
        if (!validation.Success)
        {
            throw new InvalidOperationException(string.Join(Environment.NewLine, validation.Errors));
        }

        return new JsonObject
        {
            ["schema"] = EvalSchemas.ManifestBridge,
            ["iteration"] = iteration,
            ["expected_arms"] = validation.ExpectedArmCount,
            ["bridged_arms"] = validation.BridgedResults,
            ["terminal_execution_results"] = validation.TerminalExecutionResults,
            ["missing_execution_results"] = missing,
            ["complete"] = validation.Complete,
            ["parallel_dispatch"] = parallelDispatch?.DeepClone(),
            ["warnings"] = RunnerContracts.ToStringArray(validation.Warnings),
        };
    }

    /// <summary>
    /// Bridges one arm on its own. The complete execution freeze of the arm's iteration is verified first, so a
    /// standalone call cannot write a canonical result for evidence the freeze does not cover.
    /// </summary>
    public static async Task<JsonObject> BridgeArmAsync(
        string runPath, string executionResultPath, string resultPath, bool requireNativeDelegation, CancellationToken cancellationToken = default)
    {
        var run = RunnerContracts.ResolveRunContract(runPath);
        var iteration = Path.GetDirectoryName(Path.GetDirectoryName(run.RunRoot)!)!;
        ExecutionFreeze.Verify(iteration, requireOrchestrationState: true);
        JsonObject? descriptor = null;
        ResolvedExecutionProfile? profile = null;
        if (requireNativeDelegation)
        {
            var identity = await PackageIntegrity.AssertRunnerIdentityAsync(iteration, ReadManifest(iteration), readsEvidence: true, cancellationToken: cancellationToken).ConfigureAwait(false);
            descriptor = identity.Descriptor;
            profile = identity.Profile;
        }

        return BridgeArm(iteration, runPath, executionResultPath, resultPath, requireNativeDelegation, descriptor, profile);
    }

    internal static JsonObject BridgeArm(
        string iteration, string runPath, string executionResultPath, string resultPath,
        bool requireNativeDelegation, JsonObject? descriptor, ResolvedExecutionProfile? verifiedProfile)
    {
        var run = RunnerContracts.ResolveRunContract(runPath);
        var evalDirectory = Path.GetDirectoryName(run.RunRoot)!;
        if (!string.Equals(Path.GetFullPath(Path.GetDirectoryName(evalDirectory)!), Path.GetFullPath(iteration), StringComparison.OrdinalIgnoreCase)
            && !string.Equals(EvalPaths.ResolveRealPath(Path.GetDirectoryName(evalDirectory)!), EvalPaths.ResolveRealPath(iteration), StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Verified execution freeze does not belong to this iteration; refusing to reuse it.");
        }

        if (!File.Exists(executionResultPath))
        {
            throw new InvalidOperationException($"execution-result.json '{executionResultPath}' does not exist.");
        }

        // Real paths, not lexical ones: a linked directory inside the package must not lead a read or the canonical write outside it.
        var executionPath = EvalPaths.RequireInside(iteration, executionResultPath, "execution-result.json must remain inside the prepared iteration package.");
        var canonicalPath = EvalPaths.RequireInside(iteration, resultPath, "eval-result output must remain inside the prepared iteration package.");
        var executionHash = EvalPaths.FileSha256Hex(executionPath);

        var raw = EvalPaths.ReadJsonNode(executionPath).AsObject();
        RunnerContracts.AssertExecutionResult(raw);
        var input = raw["input"] as JsonObject;
        if (!string.Equals(Text(input?["prompt_sha256"]), run.PromptHash, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("execution-result input.prompt_sha256 does not match prompt.md.");
        }

        if (!string.Equals(Text(input?["run_json_sha256"]), EvalPaths.FileSha256Hex(run.RunPath), StringComparison.Ordinal))
        {
            throw new InvalidOperationException("execution-result input.run_json_sha256 does not match run.json.");
        }

        var profilePath = Path.Combine(iteration, "execution-profile.json");
        if (!File.Exists(profilePath))
        {
            throw new InvalidOperationException("Runner-aware package is missing execution-profile.json.");
        }

        var profile = verifiedProfile ?? RunnerContracts.ResolveExecutionProfile(profilePath);
        if (!string.Equals(Text(input?["profile_sha256"]), profile.Hash, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("execution-result input.profile_sha256 does not match execution-profile.json.");
        }

        var rawRunner = Text((raw["runner"] as JsonObject)?["name"]);
        if (!string.Equals(rawRunner, profile.Runner, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"execution-result runner '{rawRunner}' does not match selected runner '{profile.Runner}'.");
        }

        var rawRun = raw["run"] as JsonObject;
        if (EvalPaths.ReadInt(rawRun?["eval_id"]) != run.EvalId || !string.Equals(Text(rawRun?["configuration"]), run.Mode, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("execution-result run identity does not match run.json.");
        }

        var artifactPaths = new List<string>();
        foreach (var artifact in (raw["artifacts"] as JsonArray ?? []).OfType<JsonObject>())
        {
            var full = ResolveArtifactPath(run, iteration, artifact);
            if (!string.Equals(EvalPaths.FileSha256Hex(full), Text(artifact["sha256"]), StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"Artifact '{Text(artifact["path"])}' has a hash that does not match the recorded execution evidence.");
            }

            var expectedSize = artifact["size"] is JsonValue sizeValue && sizeValue.TryGetValue<long>(out var size) ? size : -1;
            if (new FileInfo(full).Length != expectedSize)
            {
                throw new InvalidOperationException($"Artifact '{Text(artifact["path"])}' has a size that does not match the recorded execution evidence.");
            }

            var relative = Path.GetRelativePath(evalDirectory, full).Replace('\\', '/');
            EvalPaths.AssertSafeRelativePath(relative, "result.output_files");
            artifactPaths.Add(relative);
        }

        if (requireNativeDelegation)
        {
            if (string.Equals(Text(raw["status"]), "incompatible", StringComparison.Ordinal))
            {
                throw new InvalidOperationException("An incompatible native-worker arm is diagnostic only and cannot be bridged into a gradeable canonical result.");
            }

            if (descriptor is null)
            {
                throw new InvalidOperationException("Native delegation bridging requires the verified package runner descriptor.");
            }

            RunnerContracts.AssertNativeWorkerTerminalEvidence(
                raw, run, profile.Model,
                expectedRunner: profile.Runner,
                expectedMechanism: Text((descriptor["delegation"] as JsonObject)?["mechanism"]));
            RunnerContracts.AssertNativeTerminalCaptureArtifact(raw);
        }

        if (!File.Exists(canonicalPath))
        {
            throw new InvalidOperationException($"Manifest-declared result stub '{canonicalPath}' does not exist; the bridge will not create a new grading-less result file.");
        }

        var existing = EvalPaths.ReadJsonNode(canonicalPath).AsObject();
        if (!existing.ContainsKey("grading"))
        {
            throw new InvalidOperationException($"Manifest-declared result stub '{canonicalPath}' is missing its grading array.");
        }

        var portable = CreatePortableResult(raw, run, evalDirectory, executionPath, executionHash, artifactPaths, existing["grading"]);

        // Re-bridging is idempotent only for the exact frozen raw result. Existing grading is preserved, but canonical
        // non-grading fields are never repaired or accepted from an external writer.
        var existingRawHash = Text(existing["execution_result_sha256"]);
        if (!string.IsNullOrWhiteSpace(existingRawHash))
        {
            if (!string.Equals(existingRawHash, executionHash, StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"Execution integrity failure: canonical result '{resultPath}' refers to a different raw execution hash; refusing repair.");
            }

            if (!string.Equals(
                EvalPaths.JsonFingerprint(EvalPaths.WithoutProperty(portable, "grading")),
                EvalPaths.JsonFingerprint(EvalPaths.WithoutProperty(existing, "grading")),
                StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"Execution integrity failure: canonical non-grading fields changed for '{resultPath}'; refusing repair.");
            }
        }
        else if (!string.Equals(Text(existing["execution_status"]), "unrun", StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"Execution integrity failure: canonical result '{resultPath}' is neither a prepared stub nor the frozen bridged result; refusing repair.");
        }

        EvalPaths.WriteJsonFile(canonicalPath, portable);
        return new JsonObject
        {
            ["schema"] = EvalSchemas.ResultBridge,
            ["result"] = Path.GetRelativePath(iteration, canonicalPath).Replace('\\', '/'),
            ["execution_status"] = raw["status"]?.DeepClone(),
        };
    }

    internal static JsonObject CreatePortableResult(
        JsonObject raw, ResolvedRunContract run, string evalDirectory, string executionPath, string executionHash,
        IReadOnlyList<string> artifactPaths, JsonNode? existingGrading)
    {
        var finalResponse = raw["final_response"] as JsonObject;
        var finalStatus = Text(finalResponse?["status"]);
        var tokens = MetricValue(raw, "tokens") as JsonObject;
        var evidence = raw["evidence"] as JsonObject ?? [];
        var requested = raw["requested"] as JsonObject;
        var resolved = raw["resolved"] as JsonObject;
        var isolation = raw["isolation"] as JsonObject;
        var capabilities = isolation?["capabilities"] as JsonObject;
        var transcriptMetric = (raw["telemetry"] as JsonObject)?["transcript"] as JsonObject;
        var harness = raw["harness"] as JsonObject;

        var notes = new List<string> { $"execution_status={Text(raw["status"])}" };
        if (finalStatus == "unavailable")
        {
            notes.Add($"final_response_unavailable={Text(finalResponse?["reason"])}");
        }

        foreach (var warning in Enumerate(raw["warnings"]).Concat(Enumerate(raw["compatibility_deviations"])))
        {
            var text = warning is JsonValue ? warning.ToString() : warning?.ToJsonString();
            if (!string.IsNullOrWhiteSpace(text)) notes.Add(text);
        }

        var requestedModel = Text(requested?["model"]);
        var resolvedModel = Text(resolved?["model"]);
        var resolutionStatus = resolved?["status"] is null ? "unavailable" : Text(resolved["status"]);
        notes.Add($"configuration_resolution={resolutionStatus}");
        var sortedArtifacts = artifactPaths
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return new JsonObject
        {
            ["schema"] = EvalSchemas.PortableResult,
            ["skill_name"] = run.Mode == "with_skill" ? Text(run.Contract["skillName"]) : string.Empty,
            ["iteration"] = EvalPaths.ReadInt(run.Contract["iteration"]),
            ["eval_id"] = run.EvalId,
            ["eval_name"] = run.EvalName,
            ["configuration"] = run.Mode,
            ["model"] = string.IsNullOrWhiteSpace(resolvedModel) ? requestedModel : resolvedModel,
            ["requested_model"] = requestedModel,
            ["resolved_model"] = resolvedModel,
            ["configuration_resolution_status"] = resolutionStatus,
            ["configuration_resolution_reason"] = Text(resolved?["reason"]),
            ["harness"] = $"{(harness?["name"] is null ? "unknown" : Text(harness["name"]))} {Text(harness?["version"])}".Trim(),
            ["executed_utc"] = Text(raw["finished_utc"]),
            ["output"] = finalStatus == "available" ? Text(finalResponse?["text"]) : string.Empty,
            ["output_files"] = RunnerContracts.ToStringArray(sortedArtifacts),
            ["transcript"] = PortableTranscript(raw),
            ["shell_commands"] = CloneArray(evidence["commands"]),
            ["files_read"] = CloneArray(evidence["files_read"]),
            ["files_written"] = CloneArray(evidence["files_written"]),
            ["stdout"] = sortedArtifacts.Any(p => EventsPattern().IsMatch(p)) ? "artifact: events.jsonl" : string.Empty,
            ["stderr"] = sortedArtifacts.Any(p => StderrPattern().IsMatch(p)) ? "artifact: stderr.txt" : string.Empty,
            ["exit_status"] = (raw["exit"] as JsonObject)?["status"]?.DeepClone(),
            ["duration_seconds"] = raw["duration_seconds"]!.GetValue<double>(),
            ["total_tokens"] = NormalizedTotalTokens(tokens),
            ["tool_calls"] = MetricValue(raw, "tool_calls")?.DeepClone(),
            ["turns"] = evidence["turns"]?.DeepClone(),
            ["base_input_tokens"] = FirstPresent(tokens, "input_tokens", "input"),
            ["output_tokens"] = FirstPresent(tokens, "output_tokens", "output"),
            ["cache_read_tokens"] = FirstPresent(tokens, "cached_input_tokens", "cache_read"),
            ["cache_write_tokens"] = FirstPresent(tokens, "cache_write_tokens", "cache_write"),
            ["cache_write_1h_tokens"] = null,
            ["estimated_cost_usd"] = MetricValue(raw, "cost")?.DeepClone(),
            ["model_effort"] = Text(resolved?["reasoning_effort"]),
            ["isolation"] = new JsonObject
            {
                ["level"] = isolation?["level"]?.DeepClone() ?? "unsupported",
                ["status"] = isolation?["status"]?.DeepClone() ?? "unverified",
                ["hard_filesystem_confinement"] = isolation?["hard_filesystem_confinement"]?.DeepClone() ?? false,
                ["mechanisms"] = CloneArray(isolation?["mechanisms"]),
                ["fresh_context"] = CapabilityBoolean(capabilities?["fresh_context"]),
                ["isolated_home"] = CapabilityBoolean(capabilities?["isolated_home_config"]),
                ["isolated_cwd"] = CapabilityBoolean(capabilities?["isolated_working_directory"]),
                ["filesystem_sandbox"] = CapabilityBoolean(capabilities?["filesystem_confinement"]),
                ["candidate_skill_exposed"] = CapabilityBoolean(capabilities?["candidate_skill_exposure"]),
                ["transcript_captured"] = transcriptMetric is null ? null : JsonValue.Create(Text(transcriptMetric["status"]) == "available"),
            },
            ["execution_status"] = Text(raw["status"]),
            ["execution_run_id"] = Text(raw["run_id"]),
            ["execution_result_file"] = Path.GetRelativePath(evalDirectory, executionPath).Replace('\\', '/'),
            ["execution_result_sha256"] = executionHash,
            ["grading"] = existingGrading is JsonArray grading ? grading.DeepClone() : new JsonArray(),
            ["notes"] = string.Join("\n", notes),
        };
    }

    internal static void AssertPhaseOneSuccess(JsonObject? aggregate, string messagePrefix)
    {
        if (aggregate is null || !ExecutionFreeze.IsPhaseOneSuccess(aggregate))
        {
            string[] fields = ["expected_count", "terminal_count", "completed_count", "failed_count", "timed_out_count", "cancelled_count", "incompatible_count", "evidence_validation_failed_count"];
            var detail = string.Join(", ", fields.Select(f => $"{f}={EvalPaths.ReadInt(aggregate?[f])}"));
            throw new InvalidOperationException($"{messagePrefix} completion gate failed: {detail}.");
        }
    }

    internal static string RequireIteration(string iterationDirectory)
    {
        if (!Directory.Exists(iterationDirectory))
        {
            throw new InvalidOperationException($"Prepared iteration '{iterationDirectory}' does not exist.");
        }

        return EvalPaths.ResolveRealPath(Path.GetFullPath(iterationDirectory));
    }

    internal static JsonObject ReadManifest(string iteration)
    {
        var manifestPath = Path.Combine(iteration, "manifest.json");
        if (!File.Exists(manifestPath))
        {
            throw new InvalidOperationException($"Prepared iteration is missing manifest.json at '{iteration}'.");
        }

        return EvalPaths.ReadJsonNode(manifestPath).AsObject();
    }

    internal static string Text(JsonNode? node) => PackageIntegrity.JsonText(node);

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

    private static JsonNode? MetricValue(JsonObject raw, string name) =>
        (raw["telemetry"] as JsonObject)?[name] is JsonObject metric && Text(metric["status"]) == "available" ? metric["value"] : null;

    private static string PortableTranscript(JsonObject raw)
    {
        var artifact = (MetricValue(raw, "transcript") as JsonObject)?["artifact"];
        var text = Text(artifact);
        return string.IsNullOrWhiteSpace(text) ? string.Empty : $"artifact: {text}";
    }

    internal static JsonNode? NormalizedTotalTokens(JsonObject? tokens)
    {
        if (tokens is null) return null;
        if (IsTokenCount(tokens["total_tokens"])) return tokens["total_tokens"]!.DeepClone();
        var input = tokens["input_tokens"];
        var output = tokens["output_tokens"];
        if (!IsTokenCount(input) || !IsTokenCount(output)) return null;

        // Cache reads and reasoning are subsets of these buckets, not additional tokens.
        var inputText = input!.ToJsonString();
        var outputText = output!.ToJsonString();
        if (long.TryParse(inputText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var inputCount)
            && long.TryParse(outputText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var outputCount))
        {
            return JsonValue.Create(inputCount + outputCount);
        }

        var total = double.Parse(inputText, NumberStyles.Float, CultureInfo.InvariantCulture) + double.Parse(outputText, NumberStyles.Float, CultureInfo.InvariantCulture);
        return double.IsFinite(total) ? JsonValue.Create(total) : null;
    }

    // The value is read from its JSON text, so a parsed document and a constructed node are judged alike.
    private static bool IsTokenCount(JsonNode? node) =>
        node is JsonValue value && value.GetValueKind() == JsonValueKind.Number
        && double.TryParse(value.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
        && double.IsFinite(number) && number >= 0;

    private static JsonNode? FirstPresent(JsonObject? tokens, string primary, string fallback)
    {
        if (tokens is null) return null;
        return tokens.ContainsKey(primary) && tokens[primary] is not null ? tokens[primary]!.DeepClone() : tokens[fallback]?.DeepClone();
    }

    private static JsonNode? CapabilityBoolean(JsonNode? node)
    {
        string text;
        if (node is JsonValue value && value.GetValueKind() is JsonValueKind.True or JsonValueKind.False)
        {
            text = value.GetValue<bool>() ? "true" : "false";
        }
        else
        {
            text = Text(node);
        }
        return text switch
        {
            "supported" or "verified" or "true" => JsonValue.Create(true),
            "unsupported" or "excluded" or "false" => JsonValue.Create(false),
            _ => null,
        };
    }

    private static IEnumerable<JsonNode?> Enumerate(JsonNode? node) => node is JsonArray array ? array : [];

    private static JsonArray CloneArray(JsonNode? node) => node is JsonArray array ? (JsonArray)array.DeepClone() : [];

    [GeneratedRegex(@"events\.jsonl$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex EventsPattern();

    [GeneratedRegex(@"stderr\.txt$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex StderrPattern();
}
