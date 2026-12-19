using System.Globalization;
using System.Text;

namespace Codebelt.Agentic.Cli.DotnetDocfxDigest;

internal static class DocfxAssessmentQueueWriter
{
    private const string ReplaceScaffoldAction =
        "Inspect exact test, package README, sample, XML-comment, or source evidence; replace the scaffold with a consumer task that constructs or invokes the target in C# and exposes a result or next action.";

    private static readonly HashSet<string> ExampleQualityCodes = new(StringComparer.Ordinal)
    {
        "EXAMPLE_MISSING",
        "EXAMPLE_UID_DUPLICATE",
        "EXAMPLE_REDUNDANT_HEADING",
        "EXAMPLE_PLACEHOLDER",
        "EXAMPLE_REFLECTION_ONLY",
        "EXAMPLE_TARGET_NOT_USED",
        "EXTENSION_EXAMPLE_NOT_INVOKED",
        "EXAMPLE_DEFAULT_PLACEHOLDER",
        "EXAMPLE_NO_OBSERVABLE_OUTCOME",
        "EXAMPLE_FORWARDING_SCAFFOLD",
        "EXAMPLE_RUNTIME_TYPE_NAME_OUTCOME",
        "EXAMPLE_EMPTY_ENTRY_POINT_STUB",
        "EXAMPLE_TEMPLATE_REPETITION",
        "EXAMPLE_EXTENSION_CONTAINER_LANGUAGE_FOCUS",
        "EXAMPLE_FULLY_QUALIFIED_FRAMEWORK_TYPE",
        "EXAMPLE_LEAD_MISSING",
        "EXAMPLE_ADVANCED_LEAD_MISSING"
    };

    private static readonly HashSet<string> SampleCompilationCodes = new(StringComparer.Ordinal)
    {
        "SAMPLE_COMPILE_FAILED",
        "SAMPLE_CONTEXT_INVALID",
        "SAMPLE_SKIP_REASON_MISSING",
        "SAMPLE_SKIP_REASON_INSUFFICIENT",
        "SAMPLE_SKIP_NOT_ALLOWLISTED",
        "FAIL_NEW_SKIP_MARKER_INTRODUCED",
        "SAMPLE_STRUCTURE_INVALID",
        "SKIP_ALLOWLIST_INVALID"
    };

    private static readonly Dictionary<string, string> ExampleQualityActions = new(StringComparer.Ordinal)
    {
        ["EXAMPLE_UID_DUPLICATE"] = "Merge the duplicate mappings into one coherent example section for the UID, then rerun validation.",
        ["EXAMPLE_REDUNDANT_HEADING"] = "Remove the manual `Example`/`Examples` heading from the `example:`-mapped overwrite body (DocFX renders `Examples` automatically) and keep the complementary explanatory prose directly before the C# fence.",
        ["EXAMPLE_PLACEHOLDER"] = ReplaceScaffoldAction,
        ["EXAMPLE_REFLECTION_ONLY"] = ReplaceScaffoldAction,
        ["EXAMPLE_TARGET_NOT_USED"] = ReplaceScaffoldAction,
        ["EXAMPLE_DEFAULT_PLACEHOLDER"] = ReplaceScaffoldAction,
        ["EXAMPLE_NO_OBSERVABLE_OUTCOME"] = ReplaceScaffoldAction,
        ["EXAMPLE_FORWARDING_SCAFFOLD"] = ReplaceScaffoldAction,
        ["EXAMPLE_RUNTIME_TYPE_NAME_OUTCOME"] = ReplaceScaffoldAction,
        ["EXAMPLE_EMPTY_ENTRY_POINT_STUB"] = ReplaceScaffoldAction,
        ["EXAMPLE_EXTENSION_CONTAINER_LANGUAGE_FOCUS"] = "Rewrite the extension-container opening around the caller task and receiver outcome instead of foregrounding C# extension-block syntax.",
        ["EXAMPLE_FULLY_QUALIFIED_FRAMEWORK_TYPE"] = "Replace avoidable `System.*` / `Microsoft.*` fully qualified references with matching `using` directives so the sample stays focused on the documented API.",
        ["EXAMPLE_LEAD_MISSING"] = "Add a short human-written fly-in before the C# fence that names the consumer task and expected outcome.",
        ["EXAMPLE_ADVANCED_LEAD_MISSING"] = "Add a more in-depth lead before the C# fence that explains the setup, prerequisite, or workflow outcome for the larger scenario.",
        ["EXAMPLE_TEMPLATE_REPETITION"] = "Rewrite each implicated example around the distinct behavior of its own type; do not reuse one normalized skeleton across unrelated targets.",
        ["EXTENSION_EXAMPLE_NOT_INVOKED"] = "Replace prose-only or metadata-only coverage with a C# scenario that invokes the extension method on a valid receiver."
    };

    public static void WriteIfRequested(Options options, Report report)
    {
        if (string.IsNullOrWhiteSpace(options.AssessmentQueuePath))
        {
            return;
        }

        try
        {
            var basePath = Directory.Exists(report.RepoRoot) ? report.RepoRoot : Directory.GetCurrentDirectory();
            var planPath = Path.GetFullPath(options.AssessmentQueuePath, basePath);
            var directory = Path.GetDirectoryName(planPath);
            if (!string.IsNullOrWhiteSpace(directory))
            {
                Directory.CreateDirectory(directory);
            }

            File.WriteAllText(planPath, Build(report), new UTF8Encoding(false));
            report.AssessmentQueuePath = planPath;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            report.Warnings.Add(new Diagnostic("ASSESSMENT_QUEUE_WRITE_FAILED", options.AssessmentQueuePath, null,
                $"Unable to write assessment work queue: {ex.Message}"));
        }
    }

    public static string Build(Report report)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# DocFX Assessment Work Queue");
        sb.AppendLine();
        sb.AppendLine(CultureInfo.InvariantCulture, $"Repository: `{report.RepoRoot}`");
        if (!string.IsNullOrWhiteSpace(report.DocfxPath))
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"DocFX config: `{report.DocfxPath}`");
        }

        sb.AppendLine(CultureInfo.InvariantCulture, $"Status: `{report.Status ?? "unknown"}`");
        sb.AppendLine();
        sb.AppendLine("## Completion Contract");
        sb.AppendLine();
        sb.AppendLine(CultureInfo.InvariantCulture, $"- Operation: `{report.Summary.Operation}`");
        sb.AppendLine(CultureInfo.InvariantCulture, $"- Run mode: `{report.Summary.RunMode}`{(report.Scope?.ScopeKind is not null ? $" (`{report.Scope.ScopeKind}`)" : string.Empty)}");
        if (report.Summary.SelectedUids is { Count: > 0 })
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"- Selected UIDs: {string.Join(", ", report.Summary.SelectedUids.Select(u => $"`{u}`"))}");
        }
        sb.AppendLine(CultureInfo.InvariantCulture, $"- Behavior review required: `{report.Summary.BehaviorReviewRequired.ToString().ToLowerInvariant()}`");
        if (report.Summary.BehaviorReviewRequired)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"- Behavioral review counts: inScope={report.Summary.ExamplesInScope ?? 0}, reviewed={report.Summary.ExamplesReviewed ?? 0}, verified={report.Summary.ExamplesBehaviorVerified ?? 0}, sourceReviewedOnly={report.Summary.ExamplesSourceReviewedOnly ?? 0}, unreviewed={report.Summary.ExamplesUnreviewed ?? 0}");
            sb.AppendLine(CultureInfo.InvariantCulture, $"- Outstanding behavioral obligations: findingsRemaining={report.Summary.BehavioralFindingsRemaining ?? 0}, evidenceMissing={report.Summary.BehavioralEvidenceMissing ?? 0}, evidenceStale={report.Summary.BehavioralEvidenceStale ?? 0}");
        }
        sb.AppendLine(CultureInfo.InvariantCulture, $"- Completion state: `{report.Summary.CompletionState ?? "unknown"}`");
        sb.AppendLine(CultureInfo.InvariantCulture, $"- Can claim completion: `{report.Summary.CanClaimCompletion.ToString().ToLowerInvariant()}`");
        sb.AppendLine(CultureInfo.InvariantCulture, $"- Remaining work items: {report.Summary.RemainingWorkItems}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"- Remaining final-verification gates: {(report.Summary.RemainingGates.Count == 0 ? "none" : string.Join(", ", report.Summary.RemainingGates.Select(gate => $"`{gate}`")))}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"- Full verification ran: `{report.Summary.FullVerificationRan.ToString().ToLowerInvariant()}`");
        sb.AppendLine(CultureInfo.InvariantCulture, $"- Pre-existing approved skip markers: {report.Summary.PreExistingApprovedSkipMarkers}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"- Newly introduced skip markers: {report.Summary.NewlyIntroducedSkipMarkers}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"- Unapproved skip markers: {report.Summary.UnapprovedSkipMarkers}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"- Interim artifacts: {report.Summary.InterimArtifacts}");
        if (!string.IsNullOrWhiteSpace(report.SkipAllowlistPath))
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"- Skip allowlist: `{report.SkipAllowlistPath}`");
        }
        sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"- Execution profile: `{report.Summary.Execution.Profile}` ({report.Summary.Execution.LogicalProcessors} processors, {report.Summary.Execution.AvailableMemoryBytes / (1024d * 1024 * 1024):F1} GiB available, build workers {report.Summary.Execution.BuildParallelism}, sample workers {report.Summary.Execution.SampleParallelism}, timeout {report.Summary.Execution.ProcessTimeoutMinutes} minutes, concurrent DocFX `{report.Summary.Execution.ConcurrentDocfxVerification.ToString().ToLowerInvariant()}`)"));
        if (report.Summary.RunMode is "scoped" or "dry-run")
        {
            sb.AppendLine("- Scoped run: completion applies only to the selected scope (`scoped-passed`/`dry-run-passed`) with `canClaimCompletion: false` and never implies repository-wide completion.");
        }
        sb.AppendLine("- Every error below is an active repair item. Its age, pre-existing status, or the number of similar diagnostics does not make it a blocker or move it out of scope.");
        sb.AppendLine("- Do not relabel prose, cleanup, or unresolved ownership errors as quality backlog. `EXAMPLE_LEAD_MISSING`, `EXAMPLE_ADVANCED_LEAD_MISSING`, `FAMILY_ANCHOR_EXAMPLE_MISSING`, `SAMPLE_STRUCTURE_INVALID`, `INTERIM_ARTIFACT_IN_WORKTREE`, `SYMBOL_COLLISION_UNRESOLVED`, and `EXTENSION_OWNER_AMBIGUOUS` are blocking repair items until the completion contract is clean.");
        sb.AppendLine("- Do not stop after repairing only a subset of the active scope. Rerun the validator with the same `--operation` and scope until zero errors and zero remaining gates remain.");
        sb.AppendLine("- No premature handoff: while `remainingWorkItems` is greater than `0`, `remainingGates` is non-empty, fail-level diagnostics remain, full verification has not run, newly introduced skip markers are non-zero, or interim artifacts are non-zero, do not emit a final report, handoff, audit result, or completion-shaped summary.");
        sb.AppendLine("- Invalid stop reasons include large queues, many changed/generated files, an active queue, remaining prose/examples, missing full verification, repetitive next steps, or a run taking longer than expected. Those are repair-loop inputs, not blockers.");
        sb.AppendLine("- While `remainingWorkItems` is greater than `0`, the next action must be another remediation batch, a required validator rerun, a validator/tooling fix, or a true blocker with the exact command, exit code, and failure output.");
        sb.AppendLine("- Skip markers are waivers, not fixes. Only pre-existing approved entries from the deterministic skip allowlist count as real waivers; newly introduced or unapproved skip markers stay in the fail-level queue and do not suppress compilation.");
        sb.AppendLine("- An unrelated build or test failure may be reported separately, but it does not end documentation repair unless it prevents the validator or required evidence inspection from running.");
        sb.AppendLine("- Stop incomplete only when the user pauses the task or an external condition still prevents progress after concrete repair attempts. Report the exact command, exit code, blocker, and remaining diagnostic counts; never describe that state as complete.");
        sb.AppendLine();
        sb.AppendLine("## Summary");
        sb.AppendLine();
        sb.AppendLine(CultureInfo.InvariantCulture, $"- Public namespaces: {report.Summary.PublicNamespaces}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"- Namespace pages validated: {report.Summary.NamespacePagesValidated}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"- Required example targets: {report.Summary.RequiredExampleTargets}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"- Required examples found: {report.Summary.RequiredExamples}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"- Extension methods: {report.Summary.ExtensionMethods}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"- Samples compiled: {report.Summary.SamplesCompiled}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"- Samples skipped by pre-existing approved waivers: {report.Summary.SamplesSkipped}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"- DocFX builds verified: {report.Summary.DocfxBuildsVerified}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"- Errors: {report.Errors.Count}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"- Warnings: {report.Warnings.Count}");
        sb.AppendLine();
        sb.AppendLine("## Execution Gates");
        sb.AppendLine();
        sb.AppendLine("- Do not use broad restore or checkout commands to recover documentation files.");
        sb.AppendLine("- Before deleting generated artifacts, list the exact paths and verify they are generated metadata, generated site output, or build artifacts.");
        sb.AppendLine("- Preserve authored `.md` and `.mdoc` files, including files created earlier in the run.");
        sb.AppendLine("- Treat uncommitted documentation changes as user work; stop and report them if they cannot be preserved.");
        sb.AppendLine("- Keep captured validator output, project manifests, ledgers, queues, progress notes, and one-off helper scripts in temp/session storage instead of the repository. Run-action source such as `run-actions.settings.json` and `run-actions.manifest.json` beside `docfx.json` belongs in the repository.");
        sb.AppendLine("- An interim artifact or a problem with one gate is a repair item. Continue independent review, repair, and verification while it is open.");
        sb.AppendLine("- Treat `Extension Members` tables as incomplete until required examples exist.");
        sb.AppendLine("- Repair related namespace pages together; do not update only the first page that exposes a shared issue.");
        sb.AppendLine("- After edits, inspect `git diff` for the touched documentation paths before final verification.");
        sb.AppendLine("- If an example does not compile, inspect the API shape, project references, tests, and package evidence and repair it; a compile diagnostic is work, not a reason to skip the rest of the queue.");
        sb.AppendLine(report.Summary.BehaviorReviewRequired
            ? $"- Rerun build-backed validation with `--operation {report.Summary.Operation}`, the exact same scope flags, `--behavioral-ledger <temp-ledger>`, and `--build-api-model --validate-samples --verify-docfx-build` before claiming completion."
            : "- Rerun build-backed validation with `--build-api-model --validate-samples --verify-docfx-build` before claiming completion.");
        sb.AppendLine();

        AppendDiagnostics(sb, "Repository Guidance", report.Errors.Where(e => e.Code is "AGENTS_BLOCK_MISSING"));
        AppendDiagnostics(sb, "Interim Scratch Cleanup", report.Errors.Where(e => e.Code is "INTERIM_ARTIFACT_IN_WORKTREE"));
        AppendDiagnostics(sb, "Run-Action Delivery Repairs", report.Errors.Where(e =>
            e.Code.StartsWith("RUN_ACTION_", StringComparison.Ordinal)));
        AppendDiagnostics(sb, "Encoding Repairs", report.Errors.Where(e =>
            e.Code.StartsWith("ENCODING_", StringComparison.Ordinal)));
        AppendDiagnostics(sb, "Symbol Ownership Repairs", report.Errors.Where(e =>
            e.Code is "SYMBOL_COLLISION_UNRESOLVED" or "EXTENSION_OWNER_AMBIGUOUS"));
        AppendDiagnostics(sb, "Namespace And Extension Table Repairs", report.Errors.Where(e =>
            e.Code.StartsWith("NAMESPACE_", StringComparison.Ordinal) ||
            e.Code.StartsWith("EXTENSION_", StringComparison.Ordinal) &&
            e.Code is not "EXTENSION_OWNER_AMBIGUOUS" &&
            !IsExampleQualityDiagnostic(e)));
        AppendRequiredExampleDiagnostics(sb, report.Errors.Where(IsExampleQualityDiagnostic));
        AppendConsumerApiCandidates(sb, report.ConsumerApiCandidates);
        AppendGitHubExampleSources(sb, report.PackageIds, report.ExampleSearchSnippets);
        AppendDiagnostics(sb, "Sample Compilation Repairs", report.Errors.Where(e => SampleCompilationCodes.Contains(e.Code)));
        AppendDiagnostics(sb, "Behavioral Review Obligations", report.Errors.Where(e =>
            e.Code.StartsWith("BEHAVIORAL_", StringComparison.Ordinal)));
        AppendDiagnostics(sb, "Xref Member Link Repairs", report.Errors.Where(e => e.Code is "XREF_MEMBER_LINK"));
        AppendDiagnostics(sb, "Other Errors", report.Errors.Where(e =>
            e.Code is not "AGENTS_BLOCK_MISSING" &&
            e.Code is not "INTERIM_ARTIFACT_IN_WORKTREE" &&
            !e.Code.StartsWith("RUN_ACTION_", StringComparison.Ordinal) &&
            !e.Code.StartsWith("ENCODING_", StringComparison.Ordinal) &&
            !e.Code.StartsWith("NAMESPACE_", StringComparison.Ordinal) &&
            !e.Code.StartsWith("EXTENSION_", StringComparison.Ordinal) &&
            !e.Code.StartsWith("BEHAVIORAL_", StringComparison.Ordinal) &&
            e.Code is not "SYMBOL_COLLISION_UNRESOLVED" &&
            !IsExampleQualityDiagnostic(e) &&
            !SampleCompilationCodes.Contains(e.Code) &&
            e.Code is not "XREF_MEMBER_LINK"));
        AppendDiagnostics(sb, "Warnings", report.Warnings);

        sb.AppendLine("## Completion Checklist");
        sb.AppendLine();
        sb.AppendLine("- [ ] `dnx Codebelt.Agentic.Cli --yes -- docfx-agents` has run successfully when `AGENTS_BLOCK_MISSING` appears.");
        sb.AppendLine("- [ ] `ENCODING_CORRUPTION` files restored from git or rewritten using byte-level operations.");
        sb.AppendLine("- [ ] Every symbol-ownership, namespace, and extension diagnostic above has been resolved; zero remain in the final report.");
        sb.AppendLine("- [ ] GitHub example sources consulted before writing any new example (see 'GitHub Example Sources' section).");
        sb.AppendLine("- [ ] Every missing, duplicate, placeholder, reflection-only, target-use, lead, advanced-lead, family-anchor, and extension-invocation example diagnostic above has been resolved.");
        sb.AppendLine("- [ ] Changed C# examples pass structural validation (namespace + type declaration, or labelled `// Program.cs`).");
        sb.AppendLine("- [ ] Every sample that is not a pre-existing approved allowlist waiver compiles successfully.");
        sb.AppendLine("- [ ] Any remaining skip markers are pre-existing approved allowlist entries in `skip-compile-allowlist.json`; zero newly introduced or unapproved skip markers remain.");
        sb.AppendLine("- [ ] Every `XREF_MEMBER_LINK` diagnostic has been repaired: `xref:` links to method/member UIDs replaced with absolute anchor URLs resolved from `xrefmap.yml`.");
        sb.AppendLine("- [ ] Authored Markdown files still exist after generated-artifact cleanup.");
        sb.AppendLine(report.Summary.RunMode is "scoped" or "dry-run"
            ? $"- [ ] Final JSON reports `fullVerificationRan: true`, `completionState: \"{report.Summary.RunMode}-passed\"` (`canClaimCompletion: false`, since scoped runs never claim repository-wide completion), `remainingWorkItems: 0`, no remaining gates, no remaining fail-level diagnostic counts, `newlyIntroducedSkipMarkers: 0`, and `interimArtifacts: 0`."
            : "- [ ] Final JSON reports `fullVerificationRan: true`, `canClaimCompletion: true`, `remainingWorkItems: 0`, no remaining gates, no remaining fail-level diagnostic counts, `newlyIntroducedSkipMarkers: 0`, and `interimArtifacts: 0`.");
        sb.AppendLine("- [ ] Final validation command and exit code are reported.");

        return sb.ToString();
    }

    private static void AppendConsumerApiCandidates(StringBuilder sb, List<TargetConsumerApiReport>? targets)
    {
        if (targets is null || targets.Count == 0)
        {
            return;
        }

        sb.AppendLine("## Related Consumer API Candidates");
        sb.AppendLine();
        sb.AppendLine("Assess candidate suitability during behavioral review; do not assume every candidate fits every consumer scenario. Adopt a suitable established public consumer API or record why lower-level composition is intentional in the behavioral ledger (`authoritativeEvidence` or `findings`).");
        sb.AppendLine();

        foreach (var target in targets)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"### `{target.Uid}`");
            sb.AppendLine();
            sb.AppendLine("| Scope | Kind | Method identity | Package | Source | Evidence |");
            sb.AppendLine("|---|---|---|---|---|---|");
            foreach (var c in target.Candidates)
            {
                var scopeLabel = c.IndirectUsageEligible ? $"{c.RelationshipScope} (indirect-eligible)" : c.RelationshipScope;
                sb.AppendLine(CultureInfo.InvariantCulture, $"| {EscapeTable(scopeLabel)} | `{EscapeTable(c.RelationshipKind)}` | `{EscapeTable(c.MethodIdentity)}` | `{EscapeTable(c.OwningPackage)}` | `{EscapeTable(c.SourceLocation)}` | {EscapeTable(c.Evidence)} |");
            }
            sb.AppendLine();
        }
    }

    private static void AppendGitHubExampleSources(StringBuilder sb, List<string> packageIds, List<string> searchSnippets)
    {
        sb.AppendLine("## GitHub Example Sources");
        sb.AppendLine();
        sb.AppendLine("Search for real consumer usage of the documented packages **before** writing examples. " +
                      "Prefer hits from repositories other than the target repository. " +
                      "Use package-ID searches first, then type-name or method-name searches only as fallback.");
        sb.AppendLine();

        if (packageIds.Count > 0)
        {
            sb.AppendLine("### Search Commands");
            sb.AppendLine();
            sb.AppendLine("Run with the `gh` CLI (requires authentication):");
            sb.AppendLine();
            sb.AppendLine("```bash");
            foreach (var pkg in packageIds)
            {
                sb.AppendLine(CultureInfo.InvariantCulture, $"gh search code \"{pkg}\" --language \"C#\" --limit 10 --json path,repository,textMatches");
            }

            sb.AppendLine("```");
            sb.AppendLine();
            sb.AppendLine("### GitHub Search URLs");
            sb.AppendLine();
            foreach (var pkg in packageIds)
            {
                var encoded = Uri.EscapeDataString($"\"{pkg}\"");
                sb.AppendLine(CultureInfo.InvariantCulture, $"- [{pkg}](https://github.com/search?q={encoded}+language%3AC%23&type=code)");
            }

            sb.AppendLine();
        }

        if (searchSnippets.Count > 0)
        {
            foreach (var line in searchSnippets)
            {
                sb.AppendLine(line);
            }
        }
    }

    private static void AppendDiagnostics(StringBuilder sb, string title, IEnumerable<Diagnostic> diagnostics)
    {
        var items = diagnostics
            .OrderBy(d => d.Namespace ?? string.Empty, StringComparer.Ordinal)
            .ThenBy(d => d.Path ?? string.Empty, StringComparer.Ordinal)
            .ThenBy(d => d.Code, StringComparer.Ordinal)
            .ThenBy(d => d.Message, StringComparer.Ordinal)
            .ToList();

        sb.AppendLine(CultureInfo.InvariantCulture, $"## {title}");
        sb.AppendLine();
        if (items.Count == 0)
        {
            sb.AppendLine("None.");
            sb.AppendLine();
            return;
        }

        foreach (var group in items.GroupBy(d => d.Namespace ?? "(repository)", StringComparer.Ordinal))
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"### {group.Key}");
            sb.AppendLine();
            foreach (var diagnostic in group)
            {
                var path = string.IsNullOrWhiteSpace(diagnostic.Path) ? string.Empty : $" `{diagnostic.Path}`";
                sb.AppendLine(CultureInfo.InvariantCulture, $"- `{diagnostic.Code}`{path}: {diagnostic.Message}");
            }

            sb.AppendLine();
        }
    }

    private static void AppendRequiredExampleDiagnostics(StringBuilder sb, IEnumerable<Diagnostic> diagnostics)
    {
        var items = diagnostics
            .OrderBy(d => d.Namespace ?? string.Empty, StringComparer.Ordinal)
            .ThenBy(d => d.Path ?? string.Empty, StringComparer.Ordinal)
            .ThenBy(d => d.Message, StringComparer.Ordinal)
            .ToList();

        sb.AppendLine("## Required Example Inventory");
        sb.AppendLine();
        if (items.Count == 0)
        {
            sb.AppendLine("None.");
            sb.AppendLine();
            return;
        }

        sb.AppendLine("Treat this section as the authoritative example work queue. Namespace overview pages and `Extension Members` tables are not complete until each item below maps to a concrete overwrite example and rerunning `dnx Codebelt.Agentic.Cli --yes -- docfx --json` removes the diagnostic.");
        sb.AppendLine();
        sb.AppendLine("**Before writing any example:** search GitHub for real consumer usage using the 'GitHub Example Sources' section below. " +
                      "Base examples on actual evidence — do not invent API members, constructor signatures, or methods that are not verified in source or tests.");
        sb.AppendLine();
        sb.AppendLine("| Namespace | Expected overwrite location | Diagnostic | Required action |");
        sb.AppendLine("|---|---|---|---|");

        foreach (var diagnostic in items)
        {
            var ns = EscapeTable(diagnostic.Namespace ?? "(repository)");
            var path = EscapeTable(string.IsNullOrWhiteSpace(diagnostic.Path) ? "(method UID, declaring type UID, or namespace page)" : diagnostic.Path);
            var message = EscapeTable(diagnostic.Message);
            string action;
            if (ExampleQualityActions.TryGetValue(diagnostic.Code, out var mapped))
            {
                action = mapped;
            }
            else if (diagnostic.Message.Contains("Public non-abstraction type", StringComparison.Ordinal))
            {
                action = "Search GitHub (see below), verify public API surface, create or update the type-targeting overwrite file under `api/types/`, keep `api/types/**/*.md` under `build.overwrite` only, add a compiling Examples section, then rerun validation.";
            }
            else
            {
                action = "Search GitHub (see below), verify public API surface, add a compiling Examples section on the declaring extension class page or another readable overwrite file under `api/types/` that explicitly calls the extension method, then rerun validation.";
            }
            sb.AppendLine(CultureInfo.InvariantCulture, $"| {ns} | `{path}` | `{diagnostic.Code}` | {EscapeTable(action)} {message} |");
        }

        sb.AppendLine();
    }

    private static bool IsExampleQualityDiagnostic(Diagnostic diagnostic) =>
        ExampleQualityCodes.Contains(diagnostic.Code);

    private static string EscapeTable(string value) =>
        value.Replace("|", "\\|", StringComparison.Ordinal).ReplaceLineEndings(" ");
}
