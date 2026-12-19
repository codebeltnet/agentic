using System.Globalization;
using System.Text.Json;
using System.Threading;

namespace Codebelt.Agentic.Cli.DotnetDocfxDigest;

internal static class DocfxOutput
{
    private static readonly AsyncLocal<TextWriter?> OutOverride = new();
    private static readonly AsyncLocal<TextWriter?> ErrorOverride = new();

    public static TextWriter Out => OutOverride.Value ?? Console.Out;
    public static TextWriter Error => ErrorOverride.Value ?? Console.Error;
    public static bool IsErrorRedirected => ErrorOverride.Value is not null || Console.IsErrorRedirected;

    public static IDisposable Capture(TextWriter? stdout, TextWriter? stderr = null)
    {
        var previousOut = OutOverride.Value;
        var previousError = ErrorOverride.Value;
        if (stdout is not null)
        {
            OutOverride.Value = stdout;
        }

        if (stderr is not null)
        {
            ErrorOverride.Value = stderr;
        }

        return new Scope(previousOut, previousError);
    }

    private sealed class Scope(TextWriter? previousOut, TextWriter? previousError) : IDisposable
    {
        public void Dispose()
        {
            OutOverride.Value = previousOut;
            ErrorOverride.Value = previousError;
        }
    }
}

internal static class DocfxCliReport
{
    private const int MaxExamplesPerBehavioralCode = 10;
    private const int MaxConsumerApiCandidates = 100;
    private const int MaxPacketPaths = 200;

    // A repository-wide report repeats what the ledger and the project manifest already hold. Printing all of
    // it overflows an agent's context before the first example is reviewed, so the output names the source instead.
    // Every count in the summary is computed before this runs and stays complete.
    public static void BoundOutput(Options options, Report report)
    {
        var omitted = new List<string>();
        var excess = report.Errors
            .Where(e => e.Code.StartsWith("BEHAVIORAL_", StringComparison.Ordinal))
            .GroupBy(e => e.Code, StringComparer.Ordinal)
            .SelectMany(g => g.Skip(MaxExamplesPerBehavioralCode))
            .ToHashSet();
        if (excess.Count > 0)
        {
            report.Errors.RemoveAll(excess.Contains);
            omitted.Add($"errors: {excess.Count} further behavioral review diagnostic(s), counted in summary.remainingDiagnosticsByCode. Get them as work with nextAction.command.");
        }

        var candidates = report.ConsumerApiCandidates?.Sum(c => c.Candidates.Count) ?? 0;
        if (candidates > MaxConsumerApiCandidates && (options.RequiresBehavioralReview || report.ConsumerApiCandidates!.Count > 1))
        {
            report.ConsumerApiCandidates = null;
            omitted.Add($"consumerApiCandidates: {candidates} candidate(s). List the ones of one example with --consumer-apis <uid#ordinal>.");
        }

        if (report.Scope is { } scope)
        {
            var trimmed = scope.Packets.Where(p => scope.Mode == "full" || scope.ScopeKind == "uid" || !p.Selected).ToList();
            var paths = trimmed.Sum(p => p.OverwritePaths.Count + p.ReviewPaths.Count);
            if (paths > MaxPacketPaths)
            {
                foreach (var packet in trimmed)
                {
                    packet.OverwritePaths = [];
                    packet.ReviewPaths = [];
                }

                omitted.Add($"scope.packets: {paths} overwrite and review path(s). Pass --project-manifest <path> to write them to a file.");
            }
        }

        report.OmittedFromOutput = omitted.Count > 0 ? omitted : null;
    }

    public static void WritePhase(bool json, Report report, string name, TimeSpan elapsed, string? detail = null)
    {
        report.Summary.Phases.Add(new PhaseTiming(name, Math.Round(elapsed.TotalSeconds, 2), detail));
        if (!json)
        {
            var suffix = string.IsNullOrEmpty(detail) ? string.Empty : $" {detail}";
            DocfxOutput.Out.WriteLine(string.Create(CultureInfo.InvariantCulture, $"  [phase] {name}: {elapsed.TotalSeconds:F2}s{suffix}"));
        }
    }

    public static void WriteSkippedPhase(bool json, Report report, string name, string reason)
    {
        report.Summary.Phases.Add(new PhaseTiming(name, 0, reason));
        if (!json)
        {
            DocfxOutput.Out.WriteLine($"  [phase] {name}: skipped ({reason})");
        }
    }

    public static void WritePhaseStart(bool json, string name, int workers, int count)
    {
        if (!json)
        {
            DocfxOutput.Out.WriteLine($"  [phase] {name}: {count} sample(s), {workers} worker(s)");
        }
    }

    public static void Write(Report report, bool json, string scriptId, string consoleMessage,
        JsonSerializerOptions jsonOptions)
    {
        if (json)
        {
            DocfxOutput.Out.WriteLine(JsonSerializer.Serialize(report, jsonOptions));
        }
        else
        {
            DocfxOutput.Out.WriteLine($"{scriptId}: {report.Status}: {consoleMessage}");
            foreach (var error in report.Errors)
            {
                DocfxOutput.Out.WriteLine($"  ERROR  [{error.Code}] {Describe(error)}");
            }

            foreach (var warning in report.Warnings)
            {
                DocfxOutput.Out.WriteLine($"  WARN   [{warning.Code}] {Describe(warning)}");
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
            DocfxOutput.Out.WriteLine(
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

            DocfxOutput.Out.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"  [execution] profile={report.Summary.Execution.Profile} processors={report.Summary.Execution.LogicalProcessors} " +
                $"memoryGiB={report.Summary.Execution.AvailableMemoryBytes / (1024d * 1024 * 1024):F1} " +
                $"buildWorkers={report.Summary.Execution.BuildParallelism} sampleWorkers={report.Summary.Execution.SampleParallelism} " +
                $"timeoutMinutes={report.Summary.Execution.ProcessTimeoutMinutes} " +
                $"concurrentDocfx={report.Summary.Execution.ConcurrentDocfxVerification.ToString().ToLowerInvariant()}"));

            DocfxOutput.Out.WriteLine(
                $"  [processes] dotnet={report.Summary.Processes["dotnet"]} msbuild={report.Summary.Processes["msbuild"]} " +
                $"docfx={report.Summary.Processes["docfx"]} gh={report.Summary.Processes["gh"]}");

            if (!report.Summary.CanClaimCompletion)
            {
                if (report.Summary.CompletionState is "scoped-passed" or "dry-run-passed" or "framework-scoped-passed")
                {
                    DocfxOutput.Out.WriteLine(
                        $"  [completion] SCOPED PASS ({report.Summary.CompletionState}): selected scope passed all gates, " +
                        "but canClaimCompletion remains false because this run did not cover the full repository.");
                }
                else
                {
                    DocfxOutput.Out.WriteLine(
                        "  [completion] INCOMPLETE: treat every remaining diagnostic as repair work. " +
                        "Diagnostic age or volume is not a blocker and does not justify stopping after a partial digest.");
                }
            }

            foreach (var line in report.OmittedFromOutput ?? [])
            {
                DocfxOutput.Out.WriteLine($"  [omitted] {line}");
            }

            if (report.NextAction is { } next)
            {
                DocfxOutput.Out.WriteLine($"  [next] {next.State}: {next.Instruction}{(next.Command is null ? string.Empty : $" {next.Command}")}");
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
