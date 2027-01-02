using System.Text.Json.Nodes;

namespace Agentic.Evals;

/// <summary>
/// Which <c>Codebelt.Agentic.Cli</c> a package is about, and which one its workers really resolved. The preparation records
/// the intended package under <see cref="Key"/> in <c>manifest.json</c>; a runner records what it found in the isolated
/// home under the same key in the evidence of <c>execution-result.json</c>, which the freeze then protects.
/// </summary>
internal static class AgenticCliEvidence
{
    public const string PackageId = "Codebelt.Agentic.Cli";
    public const string Key = "agentic_cli";

    /// <summary>The package source of a candidate home, and its directory there.</summary>
    public const string StagedDirectory = "agentic-cli";

    public const string Development = "development";

    /// <summary>
    /// Lists the packages that commands in <paramref name="homeDirectory"/> acquired, by content. An acquired package proves
    /// that the worker ran <c>dnx</c> for it; a staged one only that it could have. <paramref name="invocations"/> counts the
    /// shell commands that name the tool, or is <see langword="null"/> when the harness does not expose commands.
    /// </summary>
    public static JsonObject Observe(string homeDirectory, int? invocations)
    {
        JsonArray? packages = [];
        var cache = Path.Combine(homeDirectory, ".nuget", "packages", PackageId.ToLowerInvariant());
        try
        {
            if (Directory.Exists(cache))
            {
                foreach (var version in Directory.EnumerateDirectories(cache).Select(path => Path.GetFileName(path)).Order(StringComparer.Ordinal))
                {
                    var package = Path.Combine(cache, version, $"{PackageId.ToLowerInvariant()}.{version}.nupkg");
                    packages.Add(new JsonObject { ["version"] = version, ["sha256"] = File.Exists(package) ? EvalPaths.FileSha256Hex(package) : null });
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            packages = null;
        }

        return new JsonObject { ["packages"] = packages, ["invocations"] = invocations };
    }

    /// <summary>Adds the number of invocations, once the harness events are read, to what <see cref="Observe"/> found.</summary>
    public static JsonObject? WithInvocations(JsonObject? observed, int invocations)
    {
        if (observed is null) return null;
        var result = observed.DeepClone().AsObject();
        result["invocations"] = invocations;
        return result;
    }

    /// <summary>Whether a shell command names the tool.</summary>
    public static bool IsInvocation(string? command) => command?.Contains(PackageId, StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>
    /// Requires every candidate home to offer exactly the recorded package and every baseline home to offer none. Call it
    /// before the first session: afterwards a worker may have changed its disposable home.
    /// </summary>
    public static void AssertStaged(string iteration, JsonObject manifest)
    {
        var intended = Intended(manifest);
        foreach (var record in EvalManifestPaths.GetRunRecords(iteration, manifest))
        {
            var home = Path.Combine(Path.GetDirectoryName(record.RunManifestPath)!, "home");
            var staged = Path.Combine(home, StagedDirectory);
            if (record.Configuration != "with_skill" || intended is null)
            {
                if (Path.Exists(staged))
                    throw new InvalidOperationException($"CLI provenance failure: {Arm(record)} must not receive {PackageId}. No session was started.");
                continue;
            }

            var packages = Directory.Exists(staged) ? Directory.GetFiles(staged, "*.nupkg") : [];
            if (packages.Length != 1 || EvalPaths.FileSha256Hex(packages[0]) != Text(intended["sha256"]))
                throw new InvalidOperationException($"CLI provenance failure: {Arm(record)} does not hold the recorded {Describe(intended)}. No session was started. Prepare the evaluation again.");
        }
    }

    /// <summary>
    /// Compares what the workers resolved with the recorded intention. The summary's <c>status</c> is <c>resolved</c> only when
    /// at least one candidate acquired the intended package and no candidate is unknown. Everything else is stated as what it
    /// is and is no evidence about that build: <c>available</c> (offered, never run), <c>unobserved</c> (the runner cannot
    /// tell), <c>unrecorded</c> (a package prepared without provenance) and <c>not_required</c>.
    /// </summary>
    /// <exception cref="InvalidOperationException">A candidate ran another build, or a baseline ran the development build.</exception>
    public static JsonObject Assess(string iteration, JsonObject manifest)
    {
        if (manifest[Key] is not JsonObject record) return new JsonObject { ["status"] = "unrecorded" };
        if (Intended(manifest) is not { } intended) return new JsonObject { ["status"] = "not_required" };

        var arms = new JsonArray();
        var candidates = new List<string>();
        foreach (var run in EvalManifestPaths.GetRunRecords(iteration, manifest))
        {
            var observed = EvalPaths.ReadJsonNode(run.ExecutionResultPath)["evidence"]?[Key] as JsonObject;
            var isCandidate = run.Configuration == "with_skill";
            var status = Classify(run, intended, observed, isCandidate);
            if (isCandidate) candidates.Add(status);
            arms.Add(new JsonObject
            {
                ["eval_id"] = run.EvalId, ["configuration"] = run.Configuration, ["status"] = status,
                ["packages"] = observed?["packages"]?.DeepClone(), ["invocations"] = observed?["invocations"]?.DeepClone(),
            });
        }

        var overall = candidates.Contains("resolved") ? "resolved" : "available";
        if (candidates.Contains("unobserved")) overall = "unobserved";
        return new JsonObject { ["status"] = overall, ["intended"] = record.DeepClone(), ["arms"] = arms };
    }

    /// <summary>The recorded identity in one line, for messages and progress.</summary>
    public static string Describe(JsonObject intended) =>
        $"{PackageId} {Text(intended["build"])} ({Text(intended["kind"])}, {Text(intended["source"])}, sha256 {Text(intended["sha256"])[..12]})";

    private static JsonObject? Intended(JsonObject manifest) =>
        manifest[Key] is JsonObject record && record["required"]?.GetValue<bool>() == true ? record : null;

    private static string Classify(ManifestRunRecord run, JsonObject intended, JsonObject? observed, bool isCandidate)
    {
        if (observed?["packages"] is not JsonArray packages) return "unobserved";
        if (packages.Count == 0) return "available";
        bool IsIntended(JsonNode? package) => Text(package?["sha256"]) == Text(intended["sha256"]);
        if (!isCandidate)
        {
            // A baseline may find a published tool by itself. It can never find a development build, which no feed has.
            return Text(intended["kind"]) == Development && packages.Any(IsIntended)
                ? throw new InvalidOperationException($"CLI provenance failure: {Arm(run)} ran the development build that only the candidate may receive. The comparison is not valid.")
                : "own_choice";
        }

        if (packages.All(IsIntended)) return "resolved";
        // A fixture that ships its own tool manifest or NuGet configuration chooses the tool on purpose.
        if (EvalPaths.ReadJsonNode(run.RunManifestPath)["inputFiles"] is JsonArray files
            && files.Any(file => Path.GetFileName(Text(file)).ToLowerInvariant() is "dotnet-tools.json" or "nuget.config")) return "pinned_by_fixture";
        throw new InvalidOperationException(
            $"CLI provenance failure: {Arm(run)} ran {string.Join(", ", packages.Select(package => $"{PackageId} {Text(package?["version"])} (sha256 {Text(package?["sha256"]).PadRight(12)[..12].Trim()})"))} instead of {Describe(intended)}. The result is no evidence about that build and is not graded.");
    }

    private static string Arm(ManifestRunRecord record) => $"{record.EvalName}/{record.Configuration}";

    private static string Text(JsonNode? node) => PackageIntegrity.JsonText(node);
}
