using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Agentic.Evals;

/// <summary>
/// The single, non-retryable finalization of a graded package: it revalidates runner tools, identity, the terminal
/// orchestration ledger and concurrency evidence, and the immutable freeze, then bridges, applies grading, generates the
/// reports and verifies every mandatory artifact. Steps report progress on <paramref name="log"/>; the returned
/// <c>eval-finalization/1</c> summary is the only result.
/// </summary>
internal static class EvalFinalizer
{
    private static readonly string[] MandatoryArtifacts = ["report.html", "skill-creator-report.html", "benchmark.json", "benchmark.md"];

    public delegate Task ReportGenerator(string iteration, TextWriter log, CancellationToken cancellationToken);

    public static async Task<JsonObject> FinalizeAsync(
        string iterationDirectory,
        string gradingPath = "grading.json",
        TextWriter? log = null,
        ReportGenerator? reportGenerator = null,
        CancellationToken cancellationToken = default)
    {
        log ??= TextWriter.Null;
        reportGenerator ??= async (iteration, writer, token) => await EvalReport.GenerateAsync(iteration, new EvalReportOptions(RequireComplete: true), writer, token).ConfigureAwait(false);
        var iteration = EvalResultBridge.RequireIteration(iterationDirectory);
        var manifestPath = Path.Combine(iteration, "manifest.json");
        if (!File.Exists(manifestPath)) throw new InvalidOperationException("Finalization failed: manifest.json is missing.");
        var manifest = EvalPaths.ReadJsonNode(manifestPath).AsObject();
        PackageIntegrity.AssertRunnerToolsIntegrity(iteration, manifest);
        var identity = await PackageIntegrity.AssertRunnerIdentityAsync(iteration, manifest, readsEvidence: true, cancellationToken: cancellationToken).ConfigureAwait(false);
        var declared = PackageIntegrity.JsonText(manifest["grading"]);
        if (string.IsNullOrWhiteSpace(declared) || !string.Equals(declared, gradingPath, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"Finalization failed: grading path '{gradingPath}' does not match manifest.grading '{declared}'.");
        }

        var (plan, concurrency) = AssertState(iteration, manifest, identity);
        var freeze = ExecutionFreeze.Verify(iteration, requireOrchestrationState: true);
        var records = EvalManifestPaths.GetRunRecords(iteration, manifest);
        var agenticCli = AgenticCliEvidence.Assess(iteration, manifest);

        var dispatchOwner = PackageIntegrity.JsonText(plan["dispatch_owner"]);
        await StepAsync("Manifest bridge", log, () => EvalResultBridge.BridgeManifestAsync(
            iteration,
            new ManifestBridgeOptions(RequireComplete: true, RequireNativeDelegation: dispatchOwner == "runner", RequireParallelDispatch: true),
            cancellationToken)).ConfigureAwait(false);
        ExecutionFreeze.Verify(iteration, requireOrchestrationState: true);
        cancellationToken.ThrowIfCancellationRequested();
        await StepAsync("Grading application", log, () => Task.FromResult(EvalGrading.ApplyBridged(iteration, gradingPath))).ConfigureAwait(false);
        var graded = AssertGrading(records);
        await StepAsync("Report generation", log, async () =>
        {
            await reportGenerator(iteration, log, cancellationToken).ConfigureAwait(false);
            return true;
        }).ConfigureAwait(false);

        var artifacts = new JsonArray();
        foreach (var relative in MandatoryArtifacts)
        {
            var path = EvalManifestPaths.ResolveDeclaredPath(iteration, relative, $"final artifact '{relative}'", "File", requireExists: true);
            var length = new FileInfo(path).Length;
            if (length <= 0) throw new InvalidOperationException($"Finalization failed: mandatory artifact '{relative}' is empty.");
            artifacts.Add(new JsonObject { ["path"] = path, ["bytes"] = length });
        }

        return new JsonObject
        {
            ["schema"] = EvalSchemas.Finalization,
            ["status"] = "completed",
            ["iteration"] = iteration,
            ["runner"] = identity.Profile.Runner,
            ["model"] = identity.Profile.Model,
            ["expected_arms"] = records.Count,
            ["completed_arms"] = records.Count,
            ["graded_assertions"] = graded,
            ["execution_freeze"] = freeze.Path,
            [AgenticCliEvidence.Key] = agenticCli,
            ["concurrency"] = concurrency,
            ["artifacts"] = artifacts,
        };
    }

    private static async Task StepAsync<T>(string description, TextWriter log, Func<Task<T>> step)
    {
        await log.WriteLineAsync($"[START] {description}").ConfigureAwait(false);
        var watch = Stopwatch.StartNew();
        try
        {
            await step().ConfigureAwait(false);
            await log.WriteLineAsync(string.Create(CultureInfo.InvariantCulture, $"[COMPLETE] {description} took={watch.Elapsed.TotalSeconds:N1}s")).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await log.WriteLineAsync(string.Create(CultureInfo.InvariantCulture, $"[FAILED] {description} took={watch.Elapsed.TotalSeconds:N1}s")).ConfigureAwait(false);
            throw new InvalidOperationException($"{description} failed: {ex.Message}", ex);
        }
    }

    private static (JsonObject Plan, JsonObject Concurrency) AssertState(string iteration, JsonObject manifest, PackageRunnerIdentity identity)
    {
        var statePath = Path.Combine(iteration, "orchestration-state.json");
        if (!File.Exists(statePath)) throw new InvalidOperationException("Finalization failed: orchestration-state.json is missing.");
        var plan = EvalOrchestration.CreatePlan(iteration, manifest, identity.Profile.Profile, identity.Descriptor);
        EvalOrchestration.AssertPlanContract(plan);
        var state = EvalPaths.ReadJsonNode(statePath).AsObject();
        if (PackageIntegrity.JsonText(state["plan_schema"]) != PackageIntegrity.JsonText(plan["schema"])
            || PackageIntegrity.JsonText(state["dispatch_owner"]) != PackageIntegrity.JsonText(plan["dispatch_owner"]))
        {
            throw new InvalidOperationException("Finalization failed: orchestration-state.json does not match the manifest execution plan.");
        }

        if ((state["pending_worker_ids"] as JsonArray)?.Count > 0 || (state["active"] as JsonObject)?.Count > 0)
        {
            throw new InvalidOperationException("Finalization failed: orchestration still has pending or active workers.");
        }

        var completed = state["completed"] as JsonObject ?? [];
        var arms = (plan["arms"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        if (completed.Count != arms.Count)
        {
            throw new InvalidOperationException("Finalization failed: orchestration terminal count does not match the manifest arm count.");
        }

        foreach (var arm in arms)
        {
            var workerId = PackageIntegrity.JsonText(arm["worker_id"]);
            if (completed[workerId] is not JsonObject terminal)
            {
                throw new InvalidOperationException($"Finalization failed: orchestration is missing terminal worker '{workerId}'.");
            }

            if (PackageIntegrity.JsonText(terminal["worker_id"]) != workerId
                || EvalPaths.ReadInt(terminal["eval_id"]) != EvalPaths.ReadInt(arm["eval_id"])
                || PackageIntegrity.JsonText(terminal["configuration"]) != PackageIntegrity.JsonText(arm["configuration"]))
            {
                throw new InvalidOperationException($"Finalization failed: terminal worker '{workerId}' does not match its exact plan identity.");
            }

            if (!EvalOrchestration.TerminalStatuses.Contains(PackageIntegrity.JsonText(terminal["status"]), StringComparer.Ordinal))
            {
                throw new InvalidOperationException($"Finalization failed: worker '{workerId}' is not terminal.");
            }
        }

        if (PackageIntegrity.JsonText((state["preflight"] as JsonObject)?["status"]) != "passed")
        {
            throw new InvalidOperationException("Finalization failed: Phase 1 preflight gate did not pass.");
        }

        return (plan, EvalOrchestration.AssertConcurrency(plan, state));
    }

    private static int AssertGrading(IReadOnlyList<ManifestRunRecord> records)
    {
        var graded = 0;
        foreach (var record in records)
        {
            var result = EvalPaths.ReadJsonNode(record.ResultPath).AsObject();
            if (PackageIntegrity.JsonText(result["execution_status"]) != "completed")
            {
                throw new InvalidOperationException($"Finalization failed: '{record.ResultRelative}' is not a completed execution.");
            }

            var assertions = (EvalPaths.ReadJsonNode(record.MetadataPath)["assertions"] as JsonArray ?? []).Count;
            var grading = result["grading"] as JsonArray ?? [];
            if (grading.Count != assertions)
            {
                throw new InvalidOperationException($"Finalization failed: '{record.ResultRelative}' has incomplete grading cardinality.");
            }

            foreach (var grade in grading)
            {
                if ((grade as JsonObject)?["passed"] is not JsonValue passed || passed.GetValueKind() is not (JsonValueKind.True or JsonValueKind.False))
                {
                    throw new InvalidOperationException($"Finalization failed: '{record.ResultRelative}' contains an ungraded assertion.");
                }

                graded++;
            }
        }

        return graded;
    }
}
