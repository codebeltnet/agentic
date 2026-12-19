namespace Codebelt.Agentic.Cli.DotnetDocfxDigest;

internal static class DocfxCompletionEvaluator
{
    public static void Evaluate(Options options, Report report, ExitCode code)
    {
        if (report.Status is null)
        {
            report.Status = code == ExitCode.Success ? "passed" : "failed";
        }

        report.Summary.Errors = report.Errors.Count;
        report.Summary.Warnings = report.Warnings.Count;
        report.Summary.FullVerificationRan = options.BuildApiModel && options.ValidateSamples && options.VerifyDocfxBuild;
        report.Summary.RemainingGates = new List<string>();
        if (!options.BuildApiModel)
        {
            report.Summary.RemainingGates.Add("--build-api-model");
        }

        if (!options.ValidateSamples)
        {
            report.Summary.RemainingGates.Add("--validate-samples");
        }

        if (!options.VerifyDocfxBuild)
        {
            report.Summary.RemainingGates.Add("--verify-docfx-build");
        }

        var frameworkNarrowed = options.FrameworkExplicitlySpecified &&
                                report.Summary.OmittedFrameworks is { Count: > 0 };
        if (frameworkNarrowed)
        {
            report.Summary.RemainingGates.Add("unrestricted-multi-tfm");
        }

        var behavioralErrors = report.Errors.Count(e => e.Code.StartsWith("BEHAVIORAL_", StringComparison.Ordinal));
        var behavioralIncomplete = report.Summary.BehaviorReviewRequired && (
            behavioralErrors > 0 ||
            (report.Summary.ExamplesUnreviewed ?? 0) > 0 ||
            (report.Summary.BehavioralFindingsRemaining ?? 0) > 0 ||
            (report.Summary.BehavioralEvidenceMissing ?? 0) > 0 ||
            (report.Summary.BehavioralEvidenceStale ?? 0) > 0);
        if (behavioralIncomplete)
        {
            var gateName = report.Errors.Any(e => e.Code == "BEHAVIORAL_LEDGER_MISSING")
                ? "--behavioral-ledger"
                : "behavioral-review";
            report.Summary.RemainingGates.Add(gateName);
        }

        var deterministicErrorCount = report.Errors.Count - behavioralErrors;
        report.Summary.DeterministicGatesPassed =
            deterministicErrorCount == 0 &&
            report.Summary.FullVerificationRan &&
            !frameworkNarrowed;

        report.Summary.CanClaimCompletion = code == ExitCode.Success &&
                                            report.Errors.Count == 0 &&
                                            report.Summary.RemainingGates.Count == 0 &&
                                            !behavioralIncomplete;
        if (report.Summary.CanClaimCompletion)
        {
            report.Summary.CompletionState = "complete";
        }
        else if (behavioralIncomplete && report.Summary.DeterministicGatesPassed && (report.Summary.BehavioralFindingsRemaining ?? 0) == 0)
        {
            report.Summary.CompletionState = "behavioral-review-required";
        }
        else if (report.Errors.Count > 0)
        {
            report.Summary.CompletionState = "incomplete";
        }
        else
        {
            report.Summary.CompletionState = "verification-required";
        }

        // An explicit --framework that omits other target frameworks of a multi-TFM repository
        // reports explicit framework-scoped status and cannot satisfy a repository-wide completion claim.
        if (frameworkNarrowed && report.Summary.RunMode == "full")
        {
            report.Summary.CanClaimCompletion = false;
            var allOtherGatesPassed = report.Errors.Count == 0 &&
                                      report.Summary.RemainingGates.All(g => string.Equals(g, "unrestricted-multi-tfm", StringComparison.Ordinal));
            report.Summary.CompletionState = code == ExitCode.Success && allOtherGatesPassed
                ? "framework-scoped-passed"
                : "framework-scoped-failed";
        }

        // A dry run or an explicitly scoped run never claims repository-wide completion; it reports
        // only the state of the selected scope so a passing subset is not mistaken for a full digest.
        if (report.Summary.RunMode is "dry-run" or "scoped")
        {
            report.Summary.CanClaimCompletion = false;
            var prefix = report.Summary.RunMode;
            report.Summary.CompletionState = code == ExitCode.Success &&
                                             report.Errors.Count == 0 &&
                                             report.Summary.RemainingGates.Count == 0
                ? $"{prefix}-passed"
                : $"{prefix}-failed";
        }

        report.Summary.RemainingWorkItems = report.Errors.Count + report.Summary.RemainingGates.Count;
        report.Summary.RemainingDiagnosticsByCode = report.Errors
            .GroupBy(error => error.Code, StringComparer.Ordinal)
            .OrderBy(group => group.Key, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);
        report.Summary.WarningDiagnosticsByCode = report.Warnings
            .GroupBy(warning => warning.Code, StringComparer.Ordinal)
            .OrderBy(group => group.Key, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);
        report.Summary.InterimArtifacts = report.Summary.RemainingDiagnosticsByCode.GetValueOrDefault("INTERIM_ARTIFACT_IN_WORKTREE");
    }
}
