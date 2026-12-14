using System.Text.Json;
using System.Text.Json.Nodes;

namespace Agentic.Evals;

/// <summary>The validated grading of a package, keyed by <c>eval_id|configuration|assertion_index</c>.</summary>
internal sealed record EvalGradingValidation(
    string IterationDirectory,
    string GradingPath,
    string GradingFullPath,
    ExecutionFreezeVerification Freeze,
    JsonObject Manifest,
    IReadOnlyList<ManifestRunRecord> Records,
    IReadOnlyDictionary<string, JsonObject> Validated,
    IReadOnlyDictionary<string, JsonObject> CanonicalByArm,
    IReadOnlyDictionary<string, IReadOnlyList<string>> AssertionsByArm,
    int GradedAssertions);

/// <summary>
/// The grading-only contract between the Grader and the package. The Grader authors <c>grading.json</c>, which may
/// contain only grading entries for completed arms; nothing else in a canonical result can be changed through it.
/// </summary>
internal static class EvalGrading
{
    private static readonly string[] EntryFields = ["eval_id", "eval_name", "configuration", "assertion_index", "assertion", "passed", "evidence"];

    public static JsonObject Skeleton() => new()
    {
        ["schema"] = EvalSchemas.Grading,
        ["grading"] = new JsonArray(),
    };

    /// <summary>Validates <c>grading.json</c> against the frozen package without writing anything.</summary>
    public static EvalGradingValidation Validate(string iterationDirectory, string gradingPath = "grading.json")
    {
        var iteration = EvalResultBridge.RequireIteration(iterationDirectory);
        EvalPaths.AssertSafeRelativePath(gradingPath, "grading path");
        var gradingFullPath = EvalPaths.ResolveContainedPath(iteration, gradingPath, "grading path", "File", requireExists: false);
        if (!File.Exists(gradingFullPath))
        {
            throw new InvalidOperationException($"Grading is incomplete: grading-only artifact '{gradingPath}' is missing.");
        }

        var document = EvalPaths.ReadJsonNode(gradingFullPath) as JsonObject
            ?? throw new InvalidOperationException("grading.json must be a JSON object.");
        if (!string.Equals(Text(document["schema"]), EvalSchemas.Grading, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"grading.json must declare '{EvalSchemas.Grading}'.");
        }

        foreach (var (name, _) in document)
        {
            if (name is not ("schema" or "grading"))
            {
                throw new InvalidOperationException($"grading.json contains unsupported field '{name}'; the Grader may author only grading entries.");
            }
        }

        if (!document.ContainsKey("grading"))
        {
            throw new InvalidOperationException("grading.json is missing 'grading'.");
        }

        if (document["grading"] is not JsonArray submitted)
        {
            throw new InvalidOperationException("grading.json grading must be an array.");
        }

        var entries = new List<JsonObject>();
        foreach (var node in submitted)
        {
            var entry = node as JsonObject ?? throw new InvalidOperationException("grading.json entry must be an object.");
            AssertEntryShape(entry);
            entries.Add(entry);
        }

        var freeze = ExecutionFreeze.Verify(iteration, requireOrchestrationState: true);
        var manifest = EvalResultBridge.ReadManifest(iteration);
        var declared = Text(manifest["grading"]);
        if (string.IsNullOrWhiteSpace(declared) || !string.Equals(declared, gradingPath, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"grading path '{gradingPath}' does not match manifest.grading '{declared}'.");
        }

        var records = EvalManifestPaths.GetRunRecords(iteration, manifest)
            .OrderBy(r => r.EvalId).ThenBy(r => r.Configuration, StringComparer.Ordinal).ToList();
        var expected = new Dictionary<string, (string EvalName, string Assertion)>(StringComparer.Ordinal);
        var canonicalByArm = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        var assertionsByArm = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        foreach (var record in records)
        {
            var assertions = ReadAssertions(record);
            var canonical = EvalPaths.ReadJsonNode(record.ResultPath).AsObject();
            if (EvalPaths.ReadInt(canonical["eval_id"]) != record.EvalId
                || !string.Equals(Text(canonical["eval_name"]), record.EvalName, StringComparison.Ordinal)
                || !string.Equals(Text(canonical["configuration"]), record.Configuration, StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"Canonical result '{record.ResultRelative}' does not match its exact manifest identity.");
            }

            if (!string.Equals(Text(canonical["execution_status"]), "completed", StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"Grading is incomplete: '{record.EvalName}/{record.Configuration}' is not a completed execution.");
            }

            var arm = ArmKey(record);
            canonicalByArm[arm] = canonical;
            assertionsByArm[arm] = assertions;
            for (var index = 0; index < assertions.Count; index++)
            {
                expected[$"{arm}|{index}"] = (record.EvalName, assertions[index]);
            }
        }

        if (entries.Count != expected.Count)
        {
            throw new InvalidOperationException($"grading.json assertion cardinality {entries.Count} does not match the required {expected.Count}.");
        }

        var validated = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            var key = $"{EvalPaths.ReadInt(entry["eval_id"])}|{Text(entry["configuration"])}|{EvalPaths.ReadInt(entry["assertion_index"])}";
            if (!expected.TryGetValue(key, out var target))
            {
                throw new InvalidOperationException($"grading.json identifies an unknown eval/configuration/assertion '{key}'.");
            }

            if (validated.ContainsKey(key))
            {
                throw new InvalidOperationException($"grading.json contains duplicate grading entry '{key}'.");
            }

            if (!string.Equals(Text(entry["eval_name"]), target.EvalName, StringComparison.Ordinal)
                || !string.Equals(Text(entry["assertion"]), target.Assertion, StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"grading.json assertion identity '{key}' does not match eval-metadata.json exactly.");
            }

            validated[key] = entry;
        }

        foreach (var key in expected.Keys)
        {
            if (!validated.ContainsKey(key))
            {
                throw new InvalidOperationException($"grading.json is missing required grading entry '{key}'.");
            }
        }

        return new EvalGradingValidation(iteration, gradingPath, gradingFullPath, freeze, manifest, records, validated, canonicalByArm, assertionsByArm, expected.Count);
    }

    public static JsonObject DescribeValidation(EvalGradingValidation validation) => new()
    {
        ["schema"] = "codebeltnet/agentic/eval-grading-validation/1",
        ["status"] = "valid",
        ["iteration"] = validation.IterationDirectory,
        ["grading_file"] = validation.GradingFullPath,
        ["graded_assertions"] = validation.GradedAssertions,
        ["execution_freeze"] = validation.Freeze.Path,
    };

    /// <summary>
    /// Re-bridges the complete package, validates <c>grading.json</c> and writes only the grading arrays of the
    /// canonical results. Any change to a non-grading field fails the application.
    /// </summary>
    public static async Task<JsonObject> ApplyAsync(string iterationDirectory, string gradingPath = "grading.json", CancellationToken cancellationToken = default)
    {
        var iteration = EvalResultBridge.RequireIteration(iterationDirectory);
        ExecutionFreeze.Verify(iteration, requireOrchestrationState: true);
        var manifest = EvalResultBridge.ReadManifest(iteration);
        var declared = Text(manifest["grading"]);
        if (string.IsNullOrWhiteSpace(declared) || !string.Equals(declared, gradingPath, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"grading path '{gradingPath}' does not match manifest.grading '{declared}'.");
        }

        try
        {
            await EvalResultBridge.BridgeManifestAsync(iteration, new ManifestBridgeOptions(RequireComplete: true), cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidOperationException ex)
        {
            throw new InvalidOperationException($"Canonical result validation before grading application failed: {ex.Message}", ex);
        }

        return ApplyBridged(iteration, gradingPath);
    }

    // Finalization has already bridged every arm with the stricter dispatch checks.
    internal static JsonObject ApplyBridged(string iteration, string gradingPath)
    {
        var validation = Validate(iteration, gradingPath);
        var updates = new List<(ManifestRunRecord Record, JsonObject Before, JsonObject Candidate, bool Changed)>();
        foreach (var record in validation.Records)
        {
            var arm = ArmKey(record);
            var canonical = validation.CanonicalByArm[arm];
            if (!canonical.ContainsKey("grading"))
            {
                throw new InvalidOperationException($"Canonical result '{record.ResultRelative}' is missing its grading array.");
            }

            var grading = new JsonArray();
            var assertions = validation.AssertionsByArm[arm];
            for (var index = 0; index < assertions.Count; index++)
            {
                var entry = validation.Validated[$"{arm}|{index}"];
                grading.Add(new JsonObject
                {
                    ["text"] = Text(entry["assertion"]),
                    ["passed"] = entry["passed"]!.GetValue<bool>(),
                    ["evidence"] = Text(entry["evidence"]),
                });
            }

            var candidate = (JsonObject)canonical.DeepClone();
            candidate["grading"] = grading;
            if (!string.Equals(NonGradingFingerprint(canonical), NonGradingFingerprint(candidate), StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"Canonical non-grading field changed while applying '{record.ResultRelative}'.");
            }

            var changed = !string.Equals(EvalPaths.JsonFingerprint(canonical), EvalPaths.JsonFingerprint(candidate), StringComparison.Ordinal);
            updates.Add((record, canonical, candidate, changed));
        }

        foreach (var update in updates.Where(u => u.Changed))
        {
            EvalPaths.WriteJsonFile(update.Record.ResultPath, update.Candidate);
        }

        ExecutionFreeze.Verify(iteration, requireOrchestrationState: true);
        foreach (var update in updates)
        {
            var after = EvalPaths.ReadJsonNode(update.Record.ResultPath).AsObject();
            if (!string.Equals(NonGradingFingerprint(update.Before), NonGradingFingerprint(after), StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"Canonical non-grading field changed after applying '{update.Record.ResultPath}'.");
            }
        }

        return new JsonObject
        {
            ["schema"] = EvalSchemas.GradingApplication,
            ["status"] = "applied",
            ["grading_file"] = validation.GradingFullPath,
            ["canonical_results"] = updates.Count,
            ["graded_assertions"] = validation.GradedAssertions,
            ["changed_results"] = updates.Count(u => u.Changed),
            ["execution_freeze"] = validation.Freeze.Path,
        };
    }

    internal static IReadOnlyList<string> ReadAssertions(ManifestRunRecord record)
    {
        var metadata = EvalPaths.ReadJsonNode(record.MetadataPath).AsObject();
        var assertions = (metadata["assertions"] as JsonArray ?? []).Select(Text).ToList();
        if (assertions.Count == 0)
        {
            throw new InvalidOperationException($"Metadata for '{record.EvalName}' declares no assertions.");
        }

        return assertions;
    }

    private static void AssertEntryShape(JsonObject entry)
    {
        foreach (var (name, _) in entry)
        {
            if (!EntryFields.Contains(name, StringComparer.Ordinal))
            {
                throw new InvalidOperationException($"grading.json entry contains unsupported field '{name}'.");
            }
        }

        foreach (var name in EntryFields)
        {
            if (!entry.ContainsKey(name))
            {
                throw new InvalidOperationException($"grading.json entry is missing '{name}'.");
            }
        }

        if (!TryInteger(entry["eval_id"], out var evalId))
        {
            throw new InvalidOperationException("grading.json eval_id must be an integer.");
        }

        if (evalId < 1)
        {
            throw new InvalidOperationException("grading.json eval_id must be positive.");
        }

        if (!TryInteger(entry["assertion_index"], out var index) || index < 0)
        {
            throw new InvalidOperationException("grading.json assertion_index must be a non-negative integer.");
        }

        if (Text(entry["configuration"]) is not ("with_skill" or "without_skill"))
        {
            throw new InvalidOperationException($"grading.json configuration '{Text(entry["configuration"])}' is unsupported.");
        }

        if (string.IsNullOrWhiteSpace(Text(entry["eval_name"])) || string.IsNullOrWhiteSpace(Text(entry["assertion"])))
        {
            throw new InvalidOperationException("grading.json eval_name and assertion must be non-empty strings.");
        }

        if (entry["passed"] is not JsonValue passed || passed.GetValueKind() is not (JsonValueKind.True or JsonValueKind.False))
        {
            throw new InvalidOperationException("grading.json passed must be a boolean; incomplete grading is not finalizable.");
        }

        if (entry["evidence"] is not JsonValue evidence || evidence.GetValueKind() != JsonValueKind.String)
        {
            throw new InvalidOperationException("grading.json evidence must be a string.");
        }
    }

    private static bool TryInteger(JsonNode? node, out long value)
    {
        value = 0;
        if (node is not JsonValue json) return false;
        if (json.GetValueKind() == JsonValueKind.Number)
        {
            if (json.TryGetValue<long>(out value)) return true;
            if (json.TryGetValue<double>(out var number) && Math.Floor(number) == number && Math.Abs(number) < long.MaxValue)
            {
                value = (long)number;
                return true;
            }

            return false;
        }

        return json.GetValueKind() == JsonValueKind.String && long.TryParse(json.GetValue<string>(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out value);
    }

    private static string NonGradingFingerprint(JsonObject result) =>
        EvalPaths.JsonFingerprint(EvalPaths.WithoutProperty(result, "grading"));

    private static string ArmKey(ManifestRunRecord record) => $"{record.EvalId}|{record.Configuration}";

    private static string Text(JsonNode? node) => PackageIntegrity.JsonText(node);
}
