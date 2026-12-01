using System.Collections;

internal static class CompletionAndAssessmentQueueTests
{
    public static void Run(DocfxTestHost h)
    {
        var validatorType = h.Type("DocfxValidator");
        var queueWriterType = h.Type("DocfxAssessmentQueueWriter");
        var optionsType = h.Type("Options");
        var exitCodeType = h.Type("ExitCode");
        var reportType = h.Type("Report");
        var diagType = h.Type("Diagnostic");

        int EmitCase(Action<object, object, object>? configure = null, string exitName = "Success", bool gates = false)
        {
            var opts = h.New(optionsType);
            var report = h.New(reportType);
            var summary = h.GetObj(report, "Summary")!;
            h.Set(opts, "Json", true);
            h.Set(opts, "BuildApiModel", gates);
            h.Set(opts, "ValidateSamples", gates);
            h.Set(opts, "VerifyDocfxBuild", gates);
            configure?.Invoke(opts, report, summary);
            var exit = 0;
            h.CaptureConsoleOut(() =>
            {
                var runnerType = h.Assembly.GetType("DocfxProcessRunner");
                exit = runnerType is null
                    ? (int)h.InvokeStatic(validatorType, "Emit", opts, report, Enum.Parse(exitCodeType, exitName), "unit")!
                    : (int)h.InvokeStatic(validatorType, "Emit", opts, report,
                        h.InvokeStatic(runnerType, "ForOptions", opts, TimeSpan.FromMinutes(30))!,
                        Enum.Parse(exitCodeType, exitName), "unit")!;
            });
            return exit;
        }

        void AddDiag(object report, string prop, string code, string? path, string? ns, string msg)
        {
            ((IList)h.GetObj(report, prop)!).Add(h.New(diagType, code, path, ns, msg, null, null));
        }

        // 1. Pre-populated Status preserved + verification-required when gates missing
        object? capturedSummary = null;
        object? capturedReport = null;
        EmitCase((opts, report, summary) =>
        {
            h.Set(report, "Status", "custom-status");
            h.Set(opts, "FrameworkExplicitlySpecified", true);
            h.Set(summary, "OmittedFrameworks", new List<string>());
            capturedReport = report;
            capturedSummary = summary;
        });
        h.Equal("custom-status", h.Get<string>(capturedReport!, "Status"), "pre-set Status preserved");
        h.Equal("verification-required", h.Get<string>(capturedSummary!, "CompletionState"), "verification-required when gates missing");
        h.False(h.Get<bool>(capturedSummary!, "CanClaimCompletion"), "cannot claim completion with missing gates");
        h.Equal(3, h.Get<List<string>>(capturedSummary!, "RemainingGates").Count, "all 3 missing gates listed");

        // 2. Behavioral review required branches
        // 2a. BEHAVIORAL_LEDGER_MISSING -> --behavioral-ledger gate
        EmitCase((_, report, summary) =>
        {
            h.Set(summary, "BehaviorReviewRequired", true);
            AddDiag(report, "Errors", "BEHAVIORAL_LEDGER_MISSING", null, null, "Ledger missing.");
            capturedSummary = summary;
        }, exitName: "ValidationFailed", gates: true);
        h.True(h.Get<List<string>>(capturedSummary!, "RemainingGates").Contains("--behavioral-ledger"), "ledger missing gate");
        h.Equal("behavioral-review-required", h.Get<string>(capturedSummary!, "CompletionState"), "behavioral-review-required state");

        // 2b. Other BEHAVIORAL_* error -> behavioral-review gate
        EmitCase((_, report, summary) =>
        {
            h.Set(summary, "BehaviorReviewRequired", true);
            AddDiag(report, "Errors", "BEHAVIORAL_EVIDENCE_STALE", null, null, "Stale.");
            capturedSummary = summary;
        }, exitName: "ValidationFailed", gates: true);
        h.True(h.Get<List<string>>(capturedSummary!, "RemainingGates").Contains("behavioral-review"), "behavioral-review gate");

        // 2c. ExamplesUnreviewed / FindingsRemaining / EvidenceMissing / EvidenceStale triggers
        foreach (var prop in new[] { "ExamplesUnreviewed", "BehavioralFindingsRemaining", "BehavioralEvidenceMissing", "BehavioralEvidenceStale" })
        {
            EmitCase((_, _, summary) =>
            {
                h.Set(summary, "BehaviorReviewRequired", true);
                h.Set(summary, prop, 1);
                capturedSummary = summary;
            }, exitName: "Success", gates: true);
            h.True(h.Get<List<string>>(capturedSummary!, "RemainingGates").Contains("behavioral-review"), prop + " triggers behavioral-review");
            var expectedState = prop == "BehavioralFindingsRemaining" ? "verification-required" : "behavioral-review-required";
            h.Equal(expectedState, h.Get<string>(capturedSummary!, "CompletionState"), prop + " completion state");
        }

        // 2d. BehaviorReviewRequired = true with all obligations satisfied -> complete
        EmitCase((_, _, summary) =>
        {
            h.Set(summary, "BehaviorReviewRequired", true);
            h.Set(summary, "ExamplesUnreviewed", 0);
            h.Set(summary, "BehavioralFindingsRemaining", 0);
            h.Set(summary, "BehavioralEvidenceMissing", 0);
            h.Set(summary, "BehavioralEvidenceStale", 0);
            capturedSummary = summary;
        }, exitName: "Success", gates: true);
        h.Equal("complete", h.Get<string>(capturedSummary!, "CompletionState"), "behavioral complete");
        h.True(h.Get<bool>(capturedSummary!, "CanClaimCompletion"), "behavioral canClaimCompletion");

        // 2d-bis. BehaviorReviewRequired = true with explicit 0 findings remaining and unreviewed examples (gates true vs false)
        EmitCase((_, _, summary) =>
        {
            h.Set(summary, "BehaviorReviewRequired", true);
            h.Set(summary, "ExamplesUnreviewed", 1);
            h.Set(summary, "BehavioralFindingsRemaining", 0);
            capturedSummary = summary;
        }, exitName: "Success", gates: true);
        h.Equal("behavioral-review-required", h.Get<string>(capturedSummary!, "CompletionState"), "behavioral-review-required with explicit zero findings");

        EmitCase((_, _, summary) =>
        {
            h.Set(summary, "BehaviorReviewRequired", true);
            h.Set(summary, "ExamplesUnreviewed", 1);
            h.Set(summary, "BehavioralFindingsRemaining", 0);
            capturedSummary = summary;
        }, exitName: "Success", gates: false);
        h.Equal("verification-required", h.Get<string>(capturedSummary!, "CompletionState"), "verification-required when deterministic gates missing alongside behavioral review");

        // 2e. Non-behavioral error with BehaviorReviewRequired -> incomplete (DeterministicGatesPassed false)
        EmitCase((_, report, summary) =>
        {
            h.Set(summary, "BehaviorReviewRequired", true);
            AddDiag(report, "Errors", "EXAMPLE_MISSING", "a.md", "Demo", "Missing.");
            AddDiag(report, "Errors", "INTERIM_ARTIFACT_IN_WORKTREE", "scratch.tmp", null, "Scratch.");
            AddDiag(report, "Warnings", "WARN_A", null, null, "Warn A.");
            capturedSummary = summary;
        }, exitName: "ValidationFailed", gates: true);
        h.Equal("incomplete", h.Get<string>(capturedSummary!, "CompletionState"), "non-behavioral error incomplete");
        h.Equal(1, h.Get<int>(capturedSummary!, "InterimArtifacts"), "InterimArtifacts counted");
        h.Equal(1, h.Get<Dictionary<string, int>>(capturedSummary!, "WarningDiagnosticsByCode")["WARN_A"], "WarningDiagnosticsByCode");

        // 3. Framework-scoped passed vs failed (plus explicit framework with null OmittedFrameworks)
        EmitCase((opts, _, summary) =>
        {
            h.Set(opts, "FrameworkExplicitlySpecified", true);
            h.Set(summary, "OmittedFrameworks", null);
            capturedSummary = summary;
        }, exitName: "Success", gates: true);
        h.Equal("complete", h.Get<string>(capturedSummary!, "CompletionState"), "explicit framework with null OmittedFrameworks");

        EmitCase((opts, _, summary) =>
        {
            h.Set(opts, "FrameworkExplicitlySpecified", true);
            h.Set(summary, "OmittedFrameworks", new List<string> { "net8.0" });
            capturedSummary = summary;
        }, exitName: "Success", gates: true);
        h.Equal("framework-scoped-passed", h.Get<string>(capturedSummary!, "CompletionState"), "framework-scoped-passed");

        EmitCase((opts, _, summary) =>
        {
            h.Set(opts, "FrameworkExplicitlySpecified", true);
            h.Set(summary, "OmittedFrameworks", new List<string> { "net8.0" });
            capturedSummary = summary;
        }, exitName: "Success", gates: false);
        h.Equal("framework-scoped-failed", h.Get<string>(capturedSummary!, "CompletionState"), "framework-scoped-failed when gates missing");

        EmitCase((opts, _, summary) =>
        {
            h.Set(opts, "FrameworkExplicitlySpecified", true);
            h.Set(summary, "OmittedFrameworks", new List<string> { "net8.0" });
            capturedSummary = summary;
        }, exitName: "ValidationFailed", gates: true);
        h.Equal("framework-scoped-failed", h.Get<string>(capturedSummary!, "CompletionState"), "framework-scoped-failed on non-zero exit");

        EmitCase((opts, report, summary) =>
        {
            h.Set(opts, "FrameworkExplicitlySpecified", true);
            h.Set(summary, "OmittedFrameworks", new List<string> { "net8.0" });
            AddDiag(report, "Errors", "EXAMPLE_MISSING", "a.md", "Demo", "Missing.");
            capturedSummary = summary;
        }, exitName: "Success", gates: true);
        h.Equal("framework-scoped-failed", h.Get<string>(capturedSummary!, "CompletionState"), "framework-scoped-failed on errors");

        // 4. Scoped / dry-run failed branches (exit != 0, errors > 0, gates > 0)
        EmitCase((_, _, summary) =>
        {
            h.Set(summary, "RunMode", "scoped");
            capturedSummary = summary;
        }, exitName: "ValidationFailed", gates: true);
        h.Equal("scoped-failed", h.Get<string>(capturedSummary!, "CompletionState"), "scoped-failed exit");

        EmitCase((_, report, summary) =>
        {
            h.Set(summary, "RunMode", "scoped");
            AddDiag(report, "Errors", "EXAMPLE_MISSING", null, null, "Missing.");
            capturedSummary = summary;
        }, exitName: "Success", gates: true);
        h.Equal("scoped-failed", h.Get<string>(capturedSummary!, "CompletionState"), "scoped-failed errors");

        EmitCase((opts, _, summary) =>
        {
            h.Set(summary, "RunMode", "dry-run");
            h.Set(opts, "FrameworkExplicitlySpecified", true);
            h.Set(summary, "OmittedFrameworks", new List<string> { "net8.0" });
            capturedSummary = summary;
        }, exitName: "Success", gates: false);
        h.Equal("dry-run-failed", h.Get<string>(capturedSummary!, "CompletionState"), "dry-run-failed gates");

        // 5. Assessment queue writer: write success (existing RepoRoot + non-existing RepoRoot) and write failure
        var tempDir = Path.Combine(Path.GetTempPath(), "docfx-unit-queue-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            // 5a. Empty / minimal report with null Status, null CompletionState, no DocfxPath, no Allowlist, no packages, no candidates
            var emptyQueuePath = Path.Combine(tempDir, "nested", "empty-queue.md");
            var emptyOpts = h.New(optionsType);
            var emptyReport = h.New(reportType);
            h.Set(emptyOpts, "AssessmentQueuePath", emptyQueuePath);
            h.Set(emptyReport, "RepoRoot", Path.Combine(tempDir, "does-not-exist"));
            h.InvokeStatic(queueWriterType, "WriteIfRequested", emptyOpts, emptyReport);
            h.Equal(Path.GetFullPath(emptyQueuePath), h.Get<string>(emptyReport, "AssessmentQueuePath"), "empty queue path recorded");
            var emptyMd = File.ReadAllText(emptyQueuePath);
            h.Contains("Status: `unknown`", emptyMd, "null status -> unknown");
            h.Contains("Completion state: `unknown`", emptyMd, "null completion -> unknown");
            h.Contains("Remaining final-verification gates: none", emptyMd, "empty gates -> none");
            h.Contains("None.", emptyMd, "empty diagnostic sections");

            // 5b. Write failure (target path is an existing directory -> IOException/UnauthorizedAccessException)
            var failOpts = h.New(optionsType);
            var failReport = h.New(reportType);
            h.Set(failOpts, "AssessmentQueuePath", tempDir);
            h.Set(failReport, "RepoRoot", tempDir);
            h.InvokeStatic(queueWriterType, "WriteIfRequested", failOpts, failReport);
            h.Equal(1, ((IList)h.GetObj(failReport, "Warnings")!).Count, "write failure emits warning");
            h.Equal("ASSESSMENT_QUEUE_WRITE_FAILED", h.Get<string>(((IList)h.GetObj(failReport, "Warnings")!)[0]!, "Code"), "write failure code");

            // 5c. Rich report covering EVERY branch of BuildAssessmentQueue and helpers
            var richQueuePath = Path.Combine(tempDir, "rich-queue.md");
            var richOpts = h.New(optionsType);
            var richReport = h.New(reportType);
            var richSummary = h.GetObj(richReport, "Summary")!;
            var richScope = h.New("ScopeReport");
            h.Set(richScope, "ScopeKind", "uid");
            h.Set(richOpts, "AssessmentQueuePath", "rich-queue.md");
            h.Set(richReport, "RepoRoot", tempDir);
            h.Set(richReport, "DocfxPath", ".docfx/docfx.json");
            h.Set(richReport, "Status", "failed");
            h.Set(richReport, "SkipAllowlistPath", ".docfx/skip-compile-allowlist.json");
            h.Set(richReport, "Scope", richScope);
            h.Set(richSummary, "Operation", "repair");
            h.Set(richSummary, "RunMode", "scoped");
            h.Set(richSummary, "SelectedUids", new List<string> { "Demo.Widget" });
            h.Set(richSummary, "BehaviorReviewRequired", true);
            h.Set(richSummary, "CompletionState", "scoped-failed");
            h.Set(richSummary, "RemainingGates", new List<string> { "--verify-docfx-build" });
            ((IList)h.GetObj(richReport, "PackageIds")!).Add("Demo.Core");
            ((IList)h.GetObj(richReport, "ExampleSearchSnippets")!).Add("- Snippet line");

            // Add consumer API candidates (indirect eligible true and false)
            var tTarget = h.New("TargetConsumerApiReport");
            h.Set(tTarget, "Uid", "Demo.Widget");
            var c1 = h.New("ConsumerApiCandidateReport");
            h.Set(c1, "RelationshipScope", "direct-dependent");
            h.Set(c1, "RelationshipKind", "extension-factory");
            h.Set(c1, "MethodIdentity", "Demo.Ext.AddWidget()");
            h.Set(c1, "OwningPackage", "Demo.Extensions");
            h.Set(c1, "SourceLocation", "src/Ext.cs:10");
            h.Set(c1, "IndirectUsageEligible", true);
            h.Set(c1, "Evidence", "Constructs | Widget\nline2");
            var c2 = h.New("ConsumerApiCandidateReport");
            h.Set(c2, "RelationshipScope", "owning-project");
            h.Set(c2, "RelationshipKind", "helper");
            h.Set(c2, "MethodIdentity", "Demo.Helper.Inspect()");
            h.Set(c2, "OwningPackage", "Demo.Core");
            h.Set(c2, "SourceLocation", "src/Helper.cs:5");
            h.Set(c2, "IndirectUsageEligible", false);
            h.Set(c2, "Evidence", "Inspects metadata");
            ((IList)h.GetObj(tTarget, "Candidates")!).Add(c1);
            ((IList)h.GetObj(tTarget, "Candidates")!).Add(c2);
            var candidateList = Activator.CreateInstance(typeof(List<>).MakeGenericType(tTarget.GetType()))!;
            ((IList)candidateList).Add(tTarget);
            h.Set(richReport, "ConsumerApiCandidates", candidateList);

            // Add every diagnostic category and every example-quality switch arm
            AddDiag(richReport, "Errors", "AGENTS_BLOCK_MISSING", "AGENTS.md", null, "Missing block.");
            AddDiag(richReport, "Errors", "INTERIM_ARTIFACT_IN_WORKTREE", "tmp.txt", null, "Temp file.");
            AddDiag(richReport, "Errors", "ENCODING_CORRUPTION", "a.md", "Demo", "Bad UTF-8.");
            AddDiag(richReport, "Errors", "SYMBOL_COLLISION_UNRESOLVED", "a.md", "Demo", "Collision.");
            AddDiag(richReport, "Errors", "EXTENSION_OWNER_AMBIGUOUS", "a.md", "Demo", "Ambiguous.");
            AddDiag(richReport, "Errors", "NAMESPACE_MISSING", "ns.md", "Demo", "Missing ns.");
            AddDiag(richReport, "Errors", "EXTENSION_TABLE_MISSING", "ns.md", "Demo", "Missing ext table.");
            AddDiag(richReport, "Errors", "EXAMPLE_UID_DUPLICATE", "t.md", "Demo", "Dup.");
            AddDiag(richReport, "Errors", "EXAMPLE_REDUNDANT_HEADING", "t.md", "Demo", "Heading.");
            AddDiag(richReport, "Errors", "EXAMPLE_PLACEHOLDER", "t.md", "Demo", "Placeholder.");
            AddDiag(richReport, "Errors", "EXAMPLE_REFLECTION_ONLY", "t.md", "Demo", "Refl.");
            AddDiag(richReport, "Errors", "EXAMPLE_TARGET_NOT_USED", "t.md", "Demo", "Unused.");
            AddDiag(richReport, "Errors", "EXAMPLE_DEFAULT_PLACEHOLDER", "t.md", "Demo", "Default.");
            AddDiag(richReport, "Errors", "EXAMPLE_NO_OBSERVABLE_OUTCOME", "t.md", "Demo", "No outcome.");
            AddDiag(richReport, "Errors", "EXAMPLE_FORWARDING_SCAFFOLD", "t.md", "Demo", "Scaffold.");
            AddDiag(richReport, "Errors", "EXAMPLE_RUNTIME_TYPE_NAME_OUTCOME", "t.md", "Demo", "Type name.");
            AddDiag(richReport, "Errors", "EXAMPLE_EMPTY_ENTRY_POINT_STUB", "t.md", "Demo", "Empty stub.");
            AddDiag(richReport, "Errors", "EXAMPLE_EXTENSION_CONTAINER_LANGUAGE_FOCUS", "t.md", "Demo", "Lang focus.");
            AddDiag(richReport, "Errors", "EXAMPLE_FULLY_QUALIFIED_FRAMEWORK_TYPE", "t.md", "Demo", "FQ.");
            AddDiag(richReport, "Errors", "EXAMPLE_LEAD_MISSING", "t.md", "Demo", "Lead.");
            AddDiag(richReport, "Errors", "EXAMPLE_ADVANCED_LEAD_MISSING", "t.md", "Demo", "Adv lead.");
            AddDiag(richReport, "Errors", "EXAMPLE_TEMPLATE_REPETITION", "t.md", "Demo", "Repetition.");
            AddDiag(richReport, "Errors", "EXTENSION_EXAMPLE_NOT_INVOKED", null, null, "Ext not invoked.");
            AddDiag(richReport, "Errors", "EXAMPLE_MISSING", "t.md", "Demo", "Public non-abstraction type Demo.Widget is missing an example.");
            AddDiag(richReport, "Errors", "EXAMPLE_MISSING", "", "Demo", "Extension method Demo.Ext.DoWork is missing an example.");
            AddDiag(richReport, "Errors", "SAMPLE_COMPILE_FAILED", "t.md", "Demo", "CS0103.");
            AddDiag(richReport, "Errors", "SAMPLE_CONTEXT_INVALID", "t.md", "Demo", "Bad ctx.");
            AddDiag(richReport, "Errors", "SAMPLE_SKIP_REASON_MISSING", "t.md", "Demo", "Skip reason.");
            AddDiag(richReport, "Errors", "SAMPLE_SKIP_REASON_INSUFFICIENT", "t.md", "Demo", "Weak skip.");
            AddDiag(richReport, "Errors", "SAMPLE_SKIP_NOT_ALLOWLISTED", "t.md", "Demo", "Not allowlisted.");
            AddDiag(richReport, "Errors", "FAIL_NEW_SKIP_MARKER_INTRODUCED", "t.md", "Demo", "New skip.");
            AddDiag(richReport, "Errors", "SAMPLE_STRUCTURE_INVALID", "t.md", "Demo", "Bad struct.");
            AddDiag(richReport, "Errors", "SKIP_ALLOWLIST_INVALID", "allow.json", null, "Bad allowlist.");
            AddDiag(richReport, "Errors", "BEHAVIORAL_UNREVIEWED", "t.md", "Demo", "Unreviewed.");
            AddDiag(richReport, "Errors", "XREF_MEMBER_LINK", "t.md", "Demo", "Bad xref.");
            AddDiag(richReport, "Errors", "API_OVERWRITE_CONFIG_INVALID", "docfx.json", null, "Bad config.");
            AddDiag(richReport, "Warnings", "TEST_WARN", null, null, "Repo warning.");
            AddDiag(richReport, "Warnings", "TEST_WARN2", "w.md", "Demo", "Ns warning.");

            h.InvokeStatic(queueWriterType, "WriteIfRequested", richOpts, richReport);
            var richMd = File.ReadAllText(richQueuePath);
            h.Contains("DocFX config: `.docfx/docfx.json`", richMd, "DocfxPath rendered");
            h.Contains("(`uid`)", richMd, "ScopeKind rendered");
            h.Contains("Selected UIDs: `Demo.Widget`", richMd, "SelectedUids rendered");
            h.Contains("Skip allowlist: `.docfx/skip-compile-allowlist.json`", richMd, "SkipAllowlistPath rendered");
            h.Contains("Scoped run: completion applies only to the selected scope", richMd, "scoped note");
            h.Contains("direct-dependent (indirect-eligible)", richMd, "indirect-eligible label");
            h.Contains(@"Constructs \| Widget line2", richMd, "EscapeTable pipes and newlines");
            h.Contains("gh search code \"Demo.Core\"", richMd, "GitHub search command");
            h.Contains("- Snippet line", richMd, "search snippets rendered");
            h.Contains("`API_OVERWRITE_CONFIG_INVALID`", richMd, "Other Errors section");

            // 5d. Also test dry-run + empty ConsumerApiCandidates + non-null behavioral counts
            var dryReport = h.New(reportType);
            var drySummary = h.GetObj(dryReport, "Summary")!;
            h.Set(drySummary, "RunMode", "dry-run");
            h.Set(drySummary, "BehaviorReviewRequired", true);
            h.Set(drySummary, "ExamplesInScope", 2);
            h.Set(drySummary, "ExamplesReviewed", 1);
            h.Set(drySummary, "ExamplesBehaviorVerified", 1);
            h.Set(drySummary, "ExamplesSourceReviewedOnly", 0);
            h.Set(drySummary, "ExamplesUnreviewed", 1);
            h.Set(drySummary, "BehavioralFindingsRemaining", 0);
            h.Set(drySummary, "BehavioralEvidenceMissing", 1);
            h.Set(drySummary, "BehavioralEvidenceStale", 0);
            var emptyCandidates = Activator.CreateInstance(typeof(List<>).MakeGenericType(tTarget.GetType()))!;
            h.Set(dryReport, "ConsumerApiCandidates", emptyCandidates);
            var dryMd = (string)h.InvokeStatic(queueWriterType, "Build", dryReport)!;
            h.Contains("`dry-run-passed`", dryMd, "dry-run checklist");
            h.Contains("inScope=2, reviewed=1", dryMd, "non-null behavioral counts");
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }
}
