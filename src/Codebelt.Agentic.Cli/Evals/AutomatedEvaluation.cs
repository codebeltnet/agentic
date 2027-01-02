using System.Text.Json.Nodes;
using Agentic.Evals;
using Agentic.Tooling.Diagnostics;

namespace Agentic.Tooling.Evals;

/// <summary>Only deterministic code sees the package. Each model sees a fresh runner projection.</summary>
internal static class AutomatedEvaluation
{
    private const string InputFile = "evaluation-input.json";

    internal static async Task<int> RunAsync(string iteration, CancellationToken token)
    {
        var manifest = EvalResultBridge.ReadManifest(iteration);
        _ = EvalReport.ResolvePython();
        // Workers change their disposable homes, so the identity of the inputs is kept for a later resume.
        EvalPaths.WriteJsonFile(Path.Combine(iteration, InputFile), new JsonObject { ["schema"] = EvalSchemas.EvaluationInput, ["input_sha256"] = InputIdentity(iteration) });
        var verifyDefinitions = EvalGrader.CaptureDefinitions(iteration, manifest);
        var (summary, status) = await RunnerOwnedFanout.RunAsync(iteration, token);
        if (status != 0)
        {
            Console.WriteLine(summary.ToJsonString(EvalPaths.PrettyJson));
            return status;
        }

        return await GradeAndFinalizeAsync(iteration, manifest, verifyDefinitions, token);
    }

    /// <summary>
    /// Completes an iteration whose workers all finished: it grades only what has no saved decision, and then finalizes. It never
    /// starts a worker, and it refuses an iteration that another build of this tool started.
    /// </summary>
    internal static async Task<int> ResumeAsync(string directory, CancellationToken token)
    {
        var iteration = EvalPaths.ResolveRealPath(directory);
        var manifest = EvalResultBridge.ReadManifest(iteration);
        if (File.Exists(Path.Combine(iteration, "finalization.json"))) throw new InvalidOperationException("The evaluation is already finalized. Use verify to check it.");
        if (!File.Exists(Path.Combine(iteration, InputFile)) || !File.Exists(ExecutionFreeze.GetPath(iteration)))
            throw new InvalidOperationException("Only an evaluation that 'run' started and whose workers all finished can be resumed. Worker sessions are never repeated by resume.");
        PackageIntegrity.AssertRunnerToolsIntegrity(iteration, manifest);
        var packaged = Path.Combine(iteration, "tools", "eval-runners", "cli", "eval-runner.dll");
        if (EvalPaths.FileSha256Hex(packaged) != EvalPaths.FileSha256Hex(typeof(EvalGrader).Assembly.Location))
            throw new InvalidOperationException("Another build of this tool started the evaluation, and its grading contract may differ. Resume with that build, or run the package's own 'eval-runner grade' and 'eval-runner finalize'.");
        _ = EvalReport.ResolvePython();
        return await GradeAndFinalizeAsync(iteration, manifest, EvalGrader.CaptureDefinitions(iteration, manifest), token);
    }

    private static async Task<int> GradeAndFinalizeAsync(string iteration, JsonObject manifest, Action verifyDefinitions, CancellationToken token)
    {
        if (ExecutionFreeze.Verify(iteration, requireOrchestrationState: true).PhaseOneSuccess != true)
            throw new InvalidOperationException("Some workers did not complete, so the evaluation cannot be graded.");
        await EvalResultBridge.BridgeManifestAsync(iteration, new ManifestBridgeOptions(
            RequireComplete: true, RequireNativeDelegation: true, RequireParallelDispatch: true), token);
        var progress = new ProgressWriter(Console.Error, "skill-evaluations", false, true, ProgressWriter.DefaultHeartbeatInterval);
        progress.Start("grading frozen evidence");
        using var stop = new CancellationTokenSource();
        var heartbeat = progress.HeartbeatUntilCancelledAsync(() => "grading and finalization", stop.Token);
        try
        {
            // A complete grading that was saved before finalization failed is used as it is.
            if (!File.Exists(Path.Combine(iteration, "grading.json")))
            {
                using var reservation = EvalGrader.Reserve(iteration);
                var grading = await EvalGrader.GradeAsync(iteration, manifest, verifyDefinitions, token);
                EvalRunnerCli.SaveNewGrading(Path.Combine(iteration, "grading.json"), grading);
            }

            var result = await EvalFinalizer.FinalizeAsync(iteration, log: Console.Error, cancellationToken: token);
            verifyDefinitions();
            result["input_sha256"] = EvalPaths.ReadJsonNode(Path.Combine(iteration, InputFile))["input_sha256"]?.ToString();
            result["evidence_sha256"] = EvidenceIdentity(iteration);
            EvalPaths.WriteJsonFile(Path.Combine(iteration, "finalization.json"), result);
            Console.WriteLine(result.ToJsonString(EvalPaths.PrettyJson));
            progress.Complete("verified paired reports");
            return 0;
        }
        finally
        {
            await stop.CancelAsync();
            await heartbeat;
            progress.EndIfUnfinished(token);
        }
    }

    // Compare a newly prepared, unexecuted package. Workers can change their disposable copies during execution.
    internal static string InputIdentity(string iteration)
    {
        var manifest = EvalResultBridge.ReadManifest(iteration);
        // The wording of a profile request does not change what ran; the profile itself is compared below.
        var selection = manifest["execution_selection"] as JsonObject;
        selection?.Remove("human_request");
        selection?.Remove("authorized_profile");
        // Packing is not reproducible byte for byte. A development build is identified by its version and source fingerprint,
        // which stay in the manifest record; a published package by its digest.
        var cli = manifest[AgenticCliEvidence.Key] as JsonObject;
        var isDevelopment = cli?["kind"]?.ToString() == AgenticCliEvidence.Development;
        if (isDevelopment) cli!.Remove("sha256");
        var identity = new JsonArray(EvalPaths.WithoutProperty(manifest, "generated_utc"),
            EvalPaths.FileSha256Hex(Path.Combine(iteration, "execution-profile.json")),
            EvalPaths.TreeSha256Hex(Path.Combine(iteration, "tools")));
        foreach (var record in EvalManifestPaths.GetRunRecords(iteration, manifest))
        {
            identity.Add(EvalPaths.FileSha256Hex(record.MetadataPath));
            identity.Add(EvalPaths.TreeSha256Hex(Path.GetDirectoryName(record.RunManifestPath)!, [".git"], isDevelopment ? $"home/{AgenticCliEvidence.StagedDirectory}" : null));
        }

        return EvalPaths.JsonFingerprint(identity);
    }

    private static string EvidenceIdentity(string iteration)
    {
        var files = new JsonObject();
        foreach (var file in new[] { "manifest.json", "execution-profile.json", "execution-freeze.json", "grading.json",
            "report.html", "skill-creator-report.html", "benchmark.json", "benchmark.md" })
            files[file] = EvalPaths.FileSha256Hex(Path.Combine(iteration, file));
        foreach (var record in EvalManifestPaths.GetRunRecords(iteration, EvalResultBridge.ReadManifest(iteration)))
        {
            files[record.ResultRelative] = EvalPaths.FileSha256Hex(record.ResultPath);
            files[record.RunManifestRelative] = EvalPaths.FileSha256Hex(record.RunManifestPath);
            files[Path.GetRelativePath(iteration, record.MetadataPath)] = EvalPaths.FileSha256Hex(record.MetadataPath);
        }

        return EvalPaths.JsonFingerprint(files);
    }

    internal static int Verify(string prepared, string previous)
    {
        var iteration = EvalPaths.ResolveRealPath(previous);
        var result = EvalPaths.ReadJsonNode(Path.Combine(iteration, "finalization.json"));
        if (result["schema"]?.ToString() != EvalSchemas.Finalization || result["status"]?.ToString() != "completed"
            || result["iteration"]?.ToString() != iteration || result["input_sha256"]?.ToString() != InputIdentity(prepared)
            || result["evidence_sha256"]?.ToString() != EvidenceIdentity(iteration))
            throw new InvalidOperationException("The selected inputs, profile or finalized evidence do not match.");
        PackageIntegrity.AssertRunnerToolsIntegrity(iteration, EvalResultBridge.ReadManifest(iteration));
        var validation = EvalGrading.Validate(iteration);
        if (validation.Freeze.PhaseOneSuccess != true || validation.GradedAssertions != EvalPaths.ReadInt(result["graded_assertions"]))
            throw new InvalidOperationException("The prior evaluation is incomplete.");
        Console.WriteLine(result.ToJsonString(EvalPaths.PrettyJson));
        return 0;
    }
}
