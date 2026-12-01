using System.Text.Json;

internal static class DocfxCliReport
{
    public static void WritePhase(bool json, Report report, string name, TimeSpan elapsed, string? detail = null)
    {
        report.Summary.Phases.Add(new PhaseTiming(name, Math.Round(elapsed.TotalSeconds, 2), detail));
        if (!json)
        {
            var suffix = string.IsNullOrEmpty(detail) ? string.Empty : $" {detail}";
            Console.WriteLine($"  [phase] {name}: {elapsed.TotalSeconds:F2}s{suffix}");
        }
    }

    public static void WriteSkippedPhase(bool json, Report report, string name, string reason)
    {
        report.Summary.Phases.Add(new PhaseTiming(name, 0, reason));
        if (!json)
        {
            Console.WriteLine($"  [phase] {name}: skipped ({reason})");
        }
    }

    public static void WritePhaseStart(bool json, string name, int workers, int count)
    {
        if (!json)
        {
            Console.WriteLine($"  [phase] {name}: {count} sample(s), {workers} worker(s)");
        }
    }

    public static void Write(Report report, bool json, string scriptId, string consoleMessage,
        JsonSerializerOptions jsonOptions)
    {
        if (json)
        {
            Console.WriteLine(JsonSerializer.Serialize(report, jsonOptions));
        }
        else
        {
            Console.WriteLine($"{scriptId}: {report.Status}: {consoleMessage}");
            foreach (var error in report.Errors)
            {
                Console.WriteLine($"  ERROR  [{error.Code}] {Describe(error)}");
            }

            foreach (var warning in report.Warnings)
            {
                Console.WriteLine($"  WARN   [{warning.Code}] {Describe(warning)}");
            }

            var selectedUidsText = report.Summary.SelectedUids is { Count: > 0 }
                ? $", selectedUids={string.Join(',', report.Summary.SelectedUids)}"
                : string.Empty;
            var behavioralText = report.Summary.BehaviorReviewRequired
                ? $", examplesInScope={report.Summary.ExamplesInScope ?? 0}, examplesReviewed={report.Summary.ExamplesReviewed ?? 0}, " +
                  $"examplesBehaviorVerified={report.Summary.ExamplesBehaviorVerified ?? 0}, examplesSourceReviewedOnly={report.Summary.ExamplesSourceReviewedOnly ?? 0}, " +
                  $"examplesUnreviewed={report.Summary.ExamplesUnreviewed ?? 0}, behavioralFindingsRemaining={report.Summary.BehavioralFindingsRemaining ?? 0}, " +
                  $"behavioralEvidenceMissing={report.Summary.BehavioralEvidenceMissing ?? 0}, behavioralEvidenceStale={report.Summary.BehavioralEvidenceStale ?? 0}"
                : string.Empty;
            Console.WriteLine(
                $"  Summary: operation={report.Summary.Operation}, runMode={report.Summary.RunMode}{selectedUidsText}, " +
                $"completion={report.Summary.CompletionState}, canClaimCompletion={report.Summary.CanClaimCompletion.ToString().ToLowerInvariant()}, " +
                $"behaviorReviewRequired={report.Summary.BehaviorReviewRequired.ToString().ToLowerInvariant()}{behavioralText}, " +
                $"remainingWorkItems={report.Summary.RemainingWorkItems}, remainingGates={string.Join(',', report.Summary.RemainingGates)}, " +
                $"mode={report.Summary.ValidationMode}, apiModel={report.Summary.ApiModelSource ?? "n/a"}, " +
                $"namespaces={report.Summary.PublicNamespaces}, pages={report.Summary.NamespacePagesValidated}, " +
                $"requiredExampleTargets={report.Summary.RequiredExampleTargets}, requiredExamples={report.Summary.RequiredExamples}, " +
                $"extMethods={report.Summary.ExtensionMethods}, samplesCompiled={report.Summary.SamplesCompiled}, " +
                $"samplesSkipped={report.Summary.SamplesSkipped}, preApprovedSkips={report.Summary.PreExistingApprovedSkipMarkers}, " +
                $"newSkipMarkers={report.Summary.NewlyIntroducedSkipMarkers}, unapprovedSkips={report.Summary.UnapprovedSkipMarkers}, " +
                $"interimArtifacts={report.Summary.InterimArtifacts}, fullVerificationRan={report.Summary.FullVerificationRan.ToString().ToLowerInvariant()}, " +
                $"generatedMetadataRemoved={report.Summary.GeneratedMetadataFilesRemoved}, " +
                $"generatedOutputDirectoriesRemoved={report.Summary.GeneratedOutputDirectoriesRemoved}, " +
                $"docfxBuildsVerified={report.Summary.DocfxBuildsVerified}, errors={report.Summary.Errors}, warnings={report.Summary.Warnings}");

            Console.WriteLine(
                $"  [execution] profile={report.Summary.Execution.Profile} processors={report.Summary.Execution.LogicalProcessors} " +
                $"memoryGiB={report.Summary.Execution.AvailableMemoryBytes / (1024d * 1024 * 1024):F1} " +
                $"buildWorkers={report.Summary.Execution.BuildParallelism} sampleWorkers={report.Summary.Execution.SampleParallelism} " +
                $"timeoutMinutes={report.Summary.Execution.ProcessTimeoutMinutes} " +
                $"concurrentDocfx={report.Summary.Execution.ConcurrentDocfxVerification.ToString().ToLowerInvariant()}");

            Console.WriteLine(
                $"  [processes] dotnet={report.Summary.Processes["dotnet"]} msbuild={report.Summary.Processes["msbuild"]} " +
                $"docfx={report.Summary.Processes["docfx"]} gh={report.Summary.Processes["gh"]}");

            if (!report.Summary.CanClaimCompletion)
            {
                if (report.Summary.CompletionState is "scoped-passed" or "dry-run-passed" or "framework-scoped-passed")
                {
                    Console.WriteLine(
                        $"  [completion] SCOPED PASS ({report.Summary.CompletionState}): selected scope passed all gates, " +
                        "but canClaimCompletion remains false because this run did not cover the full repository.");
                }
                else
                {
                    Console.WriteLine(
                        "  [completion] INCOMPLETE: treat every remaining diagnostic as repair work. " +
                        "Diagnostic age or volume is not a blocker and does not justify stopping after a partial digest.");
                }
            }
        }
    }

    private static string Describe(Diagnostic d)
    {
        var location = d.Namespace is not null ? $"({d.Namespace}) " : string.Empty;
        var uid = d.Uid is not null ? $"[uid: {d.Uid}] " : string.Empty;
        var symbol = d.Symbol is not null && d.Uid is null ? $"[symbol: {d.Symbol}] " : string.Empty;
        var path = d.Path is not null ? $"{d.Path}: " : string.Empty;
        return $"{path}{location}{uid}{symbol}{d.Message}";
    }

    public static string TrimDiagnostic(string text)
    {
        const int max = 4000;
        text = text.Trim();
        return text.Length <= max ? text : text[..max] + "\n... (truncated)";
    }
}
