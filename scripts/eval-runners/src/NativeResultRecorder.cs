using System.Globalization;
using System.Text.Json.Nodes;
using static Agentic.Evals.PackageIntegrity;

namespace Agentic.Evals;

/// <summary>Records a terminal transport envelope using the package runner's execution-result contract.</summary>
internal static class NativeResultRecorder
{
    private static readonly string[] RequiredFields =
    [
        "run_id", "session", "status", "run", "final_response", "timing", "exit", "isolation", "telemetry",
        "evidence", "capture", "artifacts", "warnings", "compatibility_deviations", "attempt_count",
    ];

    public static async Task<JsonObject> RecordAsync(
        string runner, string runPath, string profilePath, string nativePath, string outputPath, string toolsRoot)
    {
        var run = RunnerContracts.ResolveRunContract(runPath);
        RunnerContracts.AssertPhaseOneEvidenceWritable(run);
        var profile = RunnerContracts.ResolveExecutionProfile(profilePath);
        if (!string.Equals(profile.Runner, runner, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"Selected runner '{runner}' does not match execution-profile.json runner '{profile.Runner}'.");
        }

        var iteration = Path.GetFullPath(Path.Combine(run.RunRoot, "..", ".."));
        nativePath = Path.GetFullPath(nativePath);
        outputPath = Path.GetFullPath(outputPath);
        if (!EvalPaths.IsPathInside(iteration, nativePath))
        {
            throw new InvalidOperationException("Native worker result input must remain inside the prepared iteration package.");
        }

        if (!EvalPaths.IsPathInside(iteration, outputPath))
        {
            throw new InvalidOperationException("Recorded execution result output must remain inside the prepared iteration package.");
        }

        var outputDirectory = Path.GetDirectoryName(outputPath)!;
        if (!Directory.Exists(outputDirectory))
        {
            throw new InvalidOperationException($"Recorded execution result directory '{outputDirectory}' does not exist.");
        }

        var relativeOutput = Path.GetRelativePath(iteration, outputPath).Replace('\\', '/');
        var native = EvalPaths.ReadJsonNode(EvalPaths.ResolveContainedPath(
            iteration, Path.GetRelativePath(iteration, nativePath).Replace('\\', '/'), "Native worker result input", "File")).AsObject();
        var (started, finished, duration) = ValidateEnvelope(native, run);
        var resolution = RunnerResolver.Resolve(profile.Runner, toolsRoot);
        var runnerPath = EvalPaths.ResolveContainedPath(toolsRoot, JsonText(resolution["path"]), "resolved runner path", "File");
        var descriptor = await DescribeAsync(profile.Runner, runnerPath, toolsRoot).ConfigureAwait(false);
        var result = BuildResult(native, descriptor, profile, run, started, finished, duration);

        RunnerContracts.AssertPhaseOneEvidenceWritable(run);
        var target = EvalPaths.ResolveContainedPath(iteration, relativeOutput, "Recorded execution result output", "File", requireExists: false);
        EvalPaths.WriteJsonFile(target, result);
        return new JsonObject
        {
            ["schema"] = EvalSchemas.NativeWorkerRecord,
            ["runner"] = runner,
            ["execution_result"] = relativeOutput,
            ["execution_status"] = result["status"]?.DeepClone(),
        };
    }

    private static JsonObject BuildResult(
        JsonObject native, JsonObject descriptor, ResolvedExecutionProfile profile, ResolvedRunContract run,
        DateTime started, DateTime finished, double duration)
    {
        var response = native["final_response"]!.AsObject();
        var responseStatus = JsonText(response["status"]);
        var exit = native["exit"]!.AsObject();
        var isolation = native["isolation"]!.AsObject();
        var sessionId = JsonText(native["session"]!["id"]);
        var evidence = native["evidence"]!.DeepClone().AsObject();
        evidence["capture"] = native["capture"]!.DeepClone();
        var capabilities = new JsonObject();
        foreach (var (name, value) in isolation["capabilities"]!.AsObject())
        {
            capabilities[name] = JsonText(value);
        }

        var result = RunnerContracts.CreateExecutionResult(
            descriptor, profile, run, JsonText(native["status"]),
            finalResponse: responseStatus == "available" ? JsonText(response["text"]) : null,
            finalResponseReason: responseStatus == "unavailable" ? JsonText(response["reason"]) : null,
            startedUtc: started,
            finishedUtc: finished,
            durationSeconds: duration,
            exitStatus: exit["status"]?.GetValue<int>(),
            failure: exit["failure"],
            sessionId: sessionId,
            isolationCapabilities: capabilities,
            isolationMechanisms: ReadStrings(isolation["mechanisms"]),
            resolvedConfiguration: native["resolved"]?.AsObject(),
            telemetry: native["telemetry"]?.AsObject(),
            artifacts: native["artifacts"]!.AsArray().Select(artifact => artifact!.AsObject()).ToArray(),
            warnings: ReadStrings(native["warnings"]),
            compatibilityDeviations: ReadStrings(native["compatibility_deviations"]),
            evidence: evidence);
        result["run_id"] = JsonText(native["run_id"]);

        RunnerContracts.AssertExecutionResult(result);
        if (JsonText(result["status"]) != "incompatible")
        {
            RunnerContracts.AssertNativeWorkerTerminalEvidence(
                result, run, profile.Model, sessionId, profile.Runner, JsonText(descriptor["delegation"]?["mechanism"]));
            RunnerContracts.AssertNativeTerminalCaptureArtifact(result);
        }

        return result;
    }

    private static (DateTime Started, DateTime Finished, double Duration) ValidateEnvelope(JsonObject native, ResolvedRunContract run)
    {
        if (JsonText(native["schema"]) != EvalSchemas.NativeWorkerResult)
        {
            throw new InvalidOperationException($"Native worker result must declare '{EvalSchemas.NativeWorkerResult}'.");
        }

        foreach (var field in RequiredFields)
        {
            if (!native.ContainsKey(field))
            {
                throw new InvalidOperationException($"Native worker result is missing '{field}'.");
            }
        }

        if (string.IsNullOrWhiteSpace(JsonText(native["run_id"])))
        {
            throw new InvalidOperationException("Native worker result run_id must be non-empty.");
        }

        var status = JsonText(native["status"]);
        if (!EvalOrchestration.TerminalStatuses.Contains(status, StringComparer.Ordinal))
        {
            throw new InvalidOperationException($"Native worker result status '{status}' is unsupported.");
        }

        if (native["attempt_count"]?.GetValue<int>() != 1)
        {
            throw new InvalidOperationException("Native worker result attempt_count must be exactly 1.");
        }

        var identity = native["run"]!.AsObject();
        if (identity["eval_id"]?.GetValue<int>() != run.EvalId
            || !string.Equals(JsonText(identity["eval_name"]), run.EvalName, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(JsonText(identity["configuration"]), run.Mode, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Native worker result run identity does not match run.json.");
        }

        var session = native["session"]!.AsObject();
        if (string.IsNullOrWhiteSpace(JsonText(session["id"])) || session["fresh"]?.GetValue<bool>() != true || session["resumed"]?.GetValue<bool>() != false)
        {
            throw new InvalidOperationException("Native worker result must identify a fresh, non-resumed session.");
        }

        var response = native["final_response"]!.AsObject();
        switch (JsonText(response["status"]))
        {
            case "available" when response["text"] is JsonValue text && text.TryGetValue<string>(out _):
            case "unavailable" when !string.IsNullOrWhiteSpace(JsonText(response["reason"])):
                break;
            case "available":
                throw new InvalidOperationException("Available native worker responses must contain text.");
            case "unavailable":
                throw new InvalidOperationException("Unavailable native worker responses must contain a reason.");
            default:
                throw new InvalidOperationException($"Native worker final_response status '{JsonText(response["status"])}' is unsupported.");
        }

        var timing = native["timing"]!.AsObject();
        var started = ReadTimestamp(timing, "started_utc");
        var finished = ReadTimestamp(timing, "finished_utc");
        if (finished < started
            || timing["duration_seconds"] is not JsonValue duration
            || !duration.TryGetValue<double>(out var seconds) || !double.IsFinite(seconds) || seconds < 0)
        {
            throw new InvalidOperationException("Native worker result timing must be ordered and non-negative.");
        }

        var exit = native["exit"]!.AsObject();
        if (!exit.ContainsKey("status") || (exit["status"] is not null
            && (exit["status"] is not JsonValue exitStatus || !exitStatus.TryGetValue<int>(out _))))
        {
            throw new InvalidOperationException("Native worker result exit.status must be present and numeric or null.");
        }

        var isolation = native["isolation"]!.AsObject();
        if (isolation["capabilities"] is not JsonObject || isolation["mechanisms"] is not JsonArray { Count: > 0 })
        {
            throw new InvalidOperationException("Native worker result isolation must declare capabilities and non-empty mechanisms.");
        }

        if (native["evidence"]?["delegation"] is not JsonObject)
        {
            throw new InvalidOperationException("Native worker result evidence.delegation must be present.");
        }

        var capture = native["capture"]!.AsObject();
        if (JsonText(capture["source"]) != "harness_native_transport"
            || capture["terminal"]?.GetValue<bool>() != true || capture["worker_authored"]?.GetValue<bool>() != false)
        {
            throw new InvalidOperationException("Native worker result capture must come from the terminal harness-native transport; the worker may not author the envelope.");
        }

        if (native["artifacts"] is not JsonArray { Count: > 0 })
        {
            throw new InvalidOperationException("Native worker result must record at least one artifact, including terminal evidence.");
        }

        return (started, finished, seconds);
    }

    private static DateTime ReadTimestamp(JsonObject timing, string field) =>
        DateTimeOffset.TryParse(JsonText(timing[field]), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var timestamp)
            ? timestamp.UtcDateTime
            : throw new InvalidOperationException($"Native worker result timing.{field} is missing or invalid.");

    private static string[] ReadStrings(JsonNode? value) =>
        value?.AsArray().Select(item => item!.GetValue<string>()).ToArray() ?? [];
}
