using System.Text.Json.Nodes;

namespace Agentic.Evals;

internal sealed record ManifestRunRecord(
    int EvalId,
    string EvalName,
    string Configuration,
    string EvalDirectory,
    string MetadataPath,
    JsonObject RunEntry,
    string RunManifestRelative,
    string ExecutionResultRelative,
    string ResultRelative,
    string RunManifestPath,
    string ExecutionResultPath,
    string ResultPath);

internal sealed record ManifestShadowFile(string Path, string CanonicalPath, string EvalName, string Configuration);

internal sealed record ManifestResultsValidation(
    IReadOnlyList<ManifestRunRecord> Records,
    IReadOnlyList<string> Errors,
    IReadOnlyList<string> Warnings,
    int ExpectedArmCount,
    int TerminalExecutionResults,
    int BridgedResults,
    bool Complete,
    bool Success);

/// <summary>
/// Manifest path resolution, arm inventory, shadow-file detection, and completion-gate validation
/// (ported from <c>scripts/eval-runners/manifest-paths.ps1</c>).
/// </summary>
internal static class EvalManifestPaths
{
    private static readonly HashSet<string> TerminalStatuses = new(StringComparer.Ordinal)
        { "completed", "failed", "timed_out", "cancelled", "incompatible" };

    public static string ResolveDeclaredPath(
        string iterationDirectory,
        string relativePath,
        string fieldName,
        string kind = "Any",
        bool requireExists = false)
    {
        EvalPaths.AssertSafeRelativePath(relativePath, fieldName);
        var resolvedIteration = EvalPaths.ResolveRealPath(iterationDirectory);
        var candidate = Path.GetFullPath(Path.Combine(resolvedIteration, relativePath.Replace('/', Path.DirectorySeparatorChar)));
        if (!EvalPaths.IsPathInside(resolvedIteration, candidate))
        {
            throw new InvalidOperationException($"{fieldName} resolves outside the prepared iteration package.");
        }

        var exists = kind switch
        {
            "File" => File.Exists(candidate),
            "Directory" => Directory.Exists(candidate),
            _ => Path.Exists(candidate),
        };
        if (requireExists && !exists)
        {
            throw new InvalidOperationException($"{fieldName} '{relativePath}' does not exist in the prepared iteration package.");
        }

        if (exists)
        {
            var resolvedCandidate = EvalPaths.ResolveRealPath(candidate);
            if (!EvalPaths.IsPathInside(resolvedIteration, resolvedCandidate))
            {
                throw new InvalidOperationException($"{fieldName} resolves through a link outside the prepared iteration package.");
            }

            return resolvedCandidate;
        }

        return candidate;
    }

    public static IReadOnlyList<string> GetConfigurations(JsonObject manifest)
    {
        var array = manifest["configurations"] as JsonArray;
        if (array is null || array.Count == 0)
        {
            throw new InvalidOperationException("manifest.json must declare at least one configuration arm.");
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<string>(array.Count);
        foreach (var node in array)
        {
            var value = node?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(value))
            {
                throw new InvalidOperationException("manifest.json contains an empty configuration arm.");
            }

            if (!seen.Add(value))
            {
                throw new InvalidOperationException($"manifest.json declares configuration arm '{value}' more than once.");
            }

            result.Add(value);
        }

        return result;
    }

    public static IReadOnlyList<ManifestRunRecord> GetRunRecords(string iterationDirectory, JsonObject manifest)
    {
        var records = new List<ManifestRunRecord>();
        var seenPaths = new Dictionary<string, (string EvalName, string Configuration, string Field)>(
            OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var configurations = GetConfigurations(manifest);
        var evals = manifest["evals"] as JsonArray;
        if (evals is null || evals.Count == 0)
        {
            throw new InvalidOperationException("manifest.json must declare at least one eval case.");
        }

        foreach (var node in evals)
        {
            if (node is not JsonObject entry)
            {
                throw new InvalidOperationException("Each manifest eval entry must be a JSON object.");
            }

            var evalName = entry["eval_name"]?.GetValue<string>() ?? string.Empty;
            var evalId = EvalPaths.ReadInt(entry["eval_id"]);
            var directoryRelative = entry["directory"]?.GetValue<string>() ?? string.Empty;
            var metadataRelative = entry["metadata"]?.GetValue<string>() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(evalName) || evalId < 1)
            {
                throw new InvalidOperationException("Each manifest eval entry must declare a non-empty eval_name and positive eval_id.");
            }

            var evalDirectory = ResolveDeclaredPath(iterationDirectory, directoryRelative, $"{evalName}.directory", "Directory", requireExists: true);
            var metadataPath = ResolveDeclaredPath(iterationDirectory, metadataRelative, $"{evalName}.metadata", "File", requireExists: true);
            if (entry["runs"] is not JsonObject runContainer)
            {
                throw new InvalidOperationException($"{evalName} manifest entry must declare runs.");
            }

            string? prerequisiteFingerprint = null;
            foreach (var configuration in configurations)
            {
                if (runContainer[configuration] is not JsonObject runEntry)
                {
                    throw new InvalidOperationException($"{evalName} manifest entry is missing runs.{configuration}.");
                }

                string RequireDeclaredField(string field)
                {
                    if (!runEntry.ContainsKey(field))
                    {
                        throw new InvalidOperationException($"{evalName}/{configuration} manifest entry must declare '{field}'.");
                    }

                    var relative = runEntry[field]?.GetValue<string>() ?? string.Empty;
                    if (string.IsNullOrWhiteSpace(relative))
                    {
                        throw new InvalidOperationException($"{evalName}/{configuration} manifest field '{field}' must be non-empty.");
                    }

                    return relative;
                }

                var runManifestRel = RequireDeclaredField("run_manifest");
                var execResultRel = RequireDeclaredField("execution_result");
                var resultRel = RequireDeclaredField("result");

                var runManifestPath = ResolveDeclaredPath(iterationDirectory, runManifestRel, $"{evalName}/{configuration}.run_manifest", "File", requireExists: true);
                var runManifest = EvalPaths.ReadJsonNode(runManifestPath).AsObject();
                var armPrerequisites = EvalPaths.JsonFingerprint(new JsonObject { ["prerequisites"] = runManifest["prerequisites"]?.DeepClone() });
                if (prerequisiteFingerprint is not null && !string.Equals(armPrerequisites, prerequisiteFingerprint, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException($"{evalName} has different declared prerequisites between benchmark arms.");
                }

                prerequisiteFingerprint = armPrerequisites;
                var runEvalId = EvalPaths.ReadInt(runManifest["evalId"]);
                var runEvalName = runManifest["evalName"]?.GetValue<string>() ?? string.Empty;
                var runMode = runManifest["mode"]?.GetValue<string>() ?? string.Empty;
                if (runEvalId != evalId || !string.Equals(runEvalName, evalName, StringComparison.Ordinal) || !string.Equals(runMode, configuration, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException(
                        $"{evalName}/{configuration} run_manifest '{runManifestRel}' identifies evalId='{runEvalId}', evalName='{runEvalName}', mode='{runMode}'; it does not match the manifest arm.");
                }

                var executionResultPath = ResolveDeclaredPath(iterationDirectory, execResultRel, $"{evalName}/{configuration}.execution_result", "File", requireExists: false);
                var resultPath = ResolveDeclaredPath(iterationDirectory, resultRel, $"{evalName}/{configuration}.result", "File", requireExists: true);

                var mode = runEntry["mode"]?.GetValue<string>() ?? string.Empty;
                if (!string.IsNullOrWhiteSpace(mode) && !string.Equals(mode, configuration, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException($"{evalName}/{configuration} manifest mode '{mode}' does not match its arm key.");
                }

                foreach (var (field, fullPath) in new[] { ("run_manifest", runManifestPath), ("execution_result", executionResultPath), ("result", resultPath) })
                {
                    var key = Path.GetFullPath(fullPath);
                    if (seenPaths.TryGetValue(key, out var previous))
                    {
                        throw new InvalidOperationException(
                            $"{evalName}/{configuration}.{field} duplicates {previous.EvalName}/{previous.Configuration}.{previous.Field}.");
                    }

                    seenPaths[key] = (evalName, configuration, field);
                }

                records.Add(new ManifestRunRecord(
                    evalId, evalName, configuration, evalDirectory, metadataPath, runEntry,
                    runManifestRel, execResultRel, resultRel, runManifestPath, executionResultPath, resultPath));
            }
        }

        return records;
    }

    public static IReadOnlyList<ManifestShadowFile> GetShadowResultFiles(IReadOnlyList<ManifestRunRecord> records)
    {
        var shadows = new List<ManifestShadowFile>();
        var comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;

        foreach (var group in records.GroupBy(r => Path.GetDirectoryName(r.ResultPath)!, comparison))
        {
            var canonicalPaths = new HashSet<string>(comparison);
            var canonicalNames = new Dictionary<string, ManifestRunRecord>(StringComparer.OrdinalIgnoreCase);
            foreach (var record in group)
            {
                var full = Path.GetFullPath(record.ResultPath);
                canonicalPaths.Add(full);
                var normalized = NormalizeName(Path.GetFileName(full));
                canonicalNames[normalized] = record;
            }

            var resultDir = group.Key;
            if (!Directory.Exists(resultDir)) continue;
            foreach (var candidate in Directory.EnumerateFiles(resultDir, "*.result.json"))
            {
                var fullCandidate = Path.GetFullPath(candidate);
                if (canonicalPaths.Contains(fullCandidate)) continue;
                var normalized = NormalizeName(Path.GetFileName(fullCandidate));
                if (canonicalNames.TryGetValue(normalized, out var owner))
                {
                    shadows.Add(new ManifestShadowFile(fullCandidate, owner.ResultPath, owner.EvalName, owner.Configuration));
                }
            }
        }

        return shadows;

        static string NormalizeName(string fileName) =>
            fileName.ToLowerInvariant().Replace("-", string.Empty, StringComparison.Ordinal).Replace("_", string.Empty, StringComparison.Ordinal);
    }

    public static ManifestResultsValidation ValidateManifestResults(
        string iterationDirectory,
        JsonObject manifest,
        IReadOnlyList<ManifestRunRecord>? records = null,
        bool requireComplete = false)
    {
        var manifestRecords = records is { Count: > 0 } ? records : GetRunRecords(iterationDirectory, manifest);
        var errors = new List<string>();
        var warnings = new List<string>();
        var terminalExecutionResults = 0;
        var bridgedResults = 0;

        foreach (var shadow in GetShadowResultFiles(manifestRecords))
        {
            errors.Add($"{shadow.EvalName}/{shadow.Configuration} has an unreferenced result-like sibling '{shadow.Path}'; the manifest canonical result is '{shadow.CanonicalPath}'.");
        }

        foreach (var record in manifestRecords)
        {
            var rawExists = File.Exists(record.ExecutionResultPath);
            var canonicalExists = File.Exists(record.ResultPath);
            if (!canonicalExists)
            {
                errors.Add($"{record.EvalName}/{record.Configuration} is missing its manifest-declared result '{record.ResultRelative}'.");
                continue;
            }

            JsonObject? raw = null;
            var rawStatus = string.Empty;
            if (rawExists)
            {
                try
                {
                    raw = EvalPaths.ReadJsonNode(record.ExecutionResultPath).AsObject();
                    rawStatus = raw["status"]?.GetValue<string>() ?? string.Empty;
                }
                catch (Exception ex)
                {
                    errors.Add($"{record.EvalName}/{record.Configuration} manifest-declared execution result '{record.ExecutionResultRelative}' is invalid: {ex.Message}");
                    continue;
                }

                if (!TerminalStatuses.Contains(rawStatus))
                {
                    errors.Add($"{record.EvalName}/{record.Configuration} execution result has non-terminal status '{rawStatus}'.");
                }
                else
                {
                    terminalExecutionResults++;
                    if (requireComplete && !string.Equals(rawStatus, "completed", StringComparison.Ordinal))
                    {
                        if (string.Equals(rawStatus, "incompatible", StringComparison.Ordinal))
                        {
                            errors.Add($"{record.EvalName}/{record.Configuration} is incompatible; incompatible execution evidence is diagnostic only and cannot be graded or benchmarked.");
                        }
                        else
                        {
                            errors.Add($"{record.EvalName}/{record.Configuration} execution status '{rawStatus}' is terminal but incomplete; only completed execution evidence can be graded or benchmarked.");
                        }
                    }
                }
            }
            else if (requireComplete)
            {
                errors.Add($"{record.EvalName}/{record.Configuration} is missing its manifest-declared execution result '{record.ExecutionResultRelative}'.");
            }
            else
            {
                warnings.Add($"{record.EvalName}/{record.Configuration} has no execution result at the exact manifest path '{record.ExecutionResultRelative}'.");
            }

            JsonObject canonical;
            try
            {
                canonical = EvalPaths.ReadJsonNode(record.ResultPath).AsObject();
            }
            catch (Exception ex)
            {
                errors.Add($"{record.EvalName}/{record.Configuration} manifest-declared result '{record.ResultRelative}' is invalid: {ex.Message}");
                continue;
            }

            var canonicalConfig = canonical["configuration"]?.GetValue<string>() ?? string.Empty;
            if (!string.Equals(canonicalConfig, record.Configuration, StringComparison.Ordinal))
            {
                errors.Add($"{record.EvalName}/{record.Configuration} canonical result declares configuration '{canonicalConfig}'.");
            }

            var canonicalEvalId = EvalPaths.ReadInt(canonical["eval_id"]);
            if (canonicalEvalId != record.EvalId)
            {
                errors.Add($"{record.EvalName}/{record.Configuration} canonical result declares eval_id '{canonicalEvalId}'.");
            }

            var assertionCount = -1;
            try
            {
                var metadata = EvalPaths.ReadJsonNode(record.MetadataPath).AsObject();
                assertionCount = (metadata["assertions"] as JsonArray)?.Count ?? 0;
            }
            catch (Exception ex)
            {
                errors.Add($"{record.EvalName} manifest-declared metadata '{record.MetadataPath}' is invalid: {ex.Message}");
            }

            var grading = canonical["grading"] as JsonArray ?? [];
            if (assertionCount >= 0 && grading.Count != assertionCount)
            {
                errors.Add($"{record.EvalName}/{record.Configuration} canonical result grading count {grading.Count} does not match the {assertionCount} manifest assertions.");
            }

            var canonicalStatus = canonical["execution_status"]?.GetValue<string>() ?? string.Empty;
            if (rawExists && TerminalStatuses.Contains(rawStatus))
            {
                if (string.Equals(canonicalStatus, "unrun", StringComparison.Ordinal))
                {
                    errors.Add($"{record.EvalName}/{record.Configuration} has a terminal execution result but its canonical manifest result remains unrun.");
                }
                else if (!string.Equals(canonicalStatus, rawStatus, StringComparison.Ordinal))
                {
                    errors.Add($"{record.EvalName}/{record.Configuration} canonical execution_status '{canonicalStatus}' does not match raw status '{rawStatus}'.");
                }

                foreach (var field in new[] { "model", "harness", "execution_status", "execution_run_id", "execution_result_file", "execution_result_sha256" })
                {
                    if (!canonical.ContainsKey(field) || string.IsNullOrWhiteSpace(canonical[field]?.ToString()))
                    {
                        errors.Add($"{record.EvalName}/{record.Configuration} canonical result is missing populated '{field}'.");
                    }
                }

                var expectedExecutionFile = Path.GetRelativePath(record.EvalDirectory, record.ExecutionResultPath).Replace('\\', '/');
                var actualExecutionFile = canonical["execution_result_file"]?.GetValue<string>() ?? string.Empty;
                if (!string.Equals(actualExecutionFile, expectedExecutionFile, StringComparison.Ordinal))
                {
                    errors.Add($"{record.EvalName}/{record.Configuration} canonical execution_result_file '{actualExecutionFile}' does not match the manifest execution_result path '{record.ExecutionResultRelative}'.");
                }

                var expectedExecutionHash = EvalPaths.FileSha256Hex(record.ExecutionResultPath);
                var actualExecutionHash = canonical["execution_result_sha256"]?.GetValue<string>() ?? string.Empty;
                if (!string.Equals(actualExecutionHash, expectedExecutionHash, StringComparison.Ordinal))
                {
                    errors.Add($"{record.EvalName}/{record.Configuration} canonical execution_result_sha256 does not match the current manifest execution result.");
                }

                if (string.Equals(rawStatus, "incompatible", StringComparison.Ordinal) && requireComplete)
                {
                    if (grading.Any(g => g is JsonObject obj && obj["passed"] is not null))
                    {
                        errors.Add($"{record.EvalName}/{record.Configuration} has grading for an incompatible execution; diagnostic arms must not contribute grading evidence.");
                    }
                }

                if (string.Equals(canonicalStatus, rawStatus, StringComparison.Ordinal)
                    && grading.Count == assertionCount
                    && string.Equals(rawStatus, "completed", StringComparison.Ordinal))
                {
                    bridgedResults++;
                }
            }
            else if (!rawExists && requireComplete && !string.Equals(canonicalStatus, "unrun", StringComparison.Ordinal))
            {
                errors.Add($"{record.EvalName}/{record.Configuration} canonical result is populated without a manifest-declared execution result proving the bridge.");
            }
        }

        if (requireComplete && terminalExecutionResults != manifestRecords.Count)
        {
            errors.Add($"Completion gate expected {manifestRecords.Count} terminal execution results but found {terminalExecutionResults}.");
        }

        if (requireComplete && bridgedResults != manifestRecords.Count)
        {
            errors.Add($"Completion gate expected {manifestRecords.Count} bridged canonical results but found {bridgedResults}.");
        }

        var complete = errors.Count == 0 && terminalExecutionResults == manifestRecords.Count && bridgedResults == manifestRecords.Count;
        return new ManifestResultsValidation(manifestRecords, errors, warnings, manifestRecords.Count, terminalExecutionResults, bridgedResults, complete, errors.Count == 0);
    }
}
