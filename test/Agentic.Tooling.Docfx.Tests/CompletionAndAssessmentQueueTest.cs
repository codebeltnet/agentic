using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Docfx.Tests;

/// <summary>The completion state a run may claim, from its gates, behavioral review, framework scope and run mode.</summary>
[Collection(ConsoleCollection.Name)]
public sealed class CompletionStateTest(ITestOutputHelper output) : Test(output)
{
    private static Summary Emit(Action<Options, Report, Summary>? arrange = null, ExitCode exit = ExitCode.Success, bool gates = false)
    {
        var options = new Options { Json = true, BuildApiModel = gates, ValidateSamples = gates, VerifyDocfxBuild = gates };
        var report = new Report();
        arrange?.Invoke(options, report, report.Summary);
        ConsoleCapture.Run(() => DocfxValidator.Emit(options, report, DocfxProcessRunner.ForOptions(options, TimeSpan.FromMinutes(30)), exit, "unit"));
        return report.Summary;
    }

    private static Diagnostic Error(string code, string? path = null, string? ns = null) => new(code, path, ns, code + ".", null, null);

    [Fact]
    public void Emit_ShouldKeepAPresetStatusAndRequireEveryMissingGate()
    {
        Report? report = null;

        var summary = Emit((options, r, s) =>
        {
            r.Status = "custom-status";
            options.FrameworkExplicitlySpecified = true;
            s.OmittedFrameworks = [];
            report = r;
        });

        Assert.Equal("custom-status", report!.Status);
        Assert.Equal("verification-required", summary.CompletionState);
        Assert.False(summary.CanClaimCompletion);
        Assert.Equal(3, summary.RemainingGates.Count);
    }

    [Theory]
    [InlineData("BEHAVIORAL_LEDGER_MISSING", "--behavioral-ledger")]
    [InlineData("BEHAVIORAL_EVIDENCE_STALE", "behavioral-review")]
    public void Emit_ShouldTurnBehavioralErrorsIntoBehavioralGates(string code, string gate)
    {
        var summary = Emit((_, report, s) =>
        {
            s.BehaviorReviewRequired = true;
            report.Errors.Add(Error(code));
        }, ExitCode.ValidationFailed, gates: true);

        Assert.Contains(gate, summary.RemainingGates);
        Assert.Equal("behavioral-review-required", summary.CompletionState);
    }

    [Theory]
    [InlineData(nameof(Summary.ExamplesUnreviewed), "behavioral-review-required")]
    [InlineData(nameof(Summary.BehavioralFindingsRemaining), "verification-required")]
    [InlineData(nameof(Summary.BehavioralEvidenceMissing), "behavioral-review-required")]
    [InlineData(nameof(Summary.BehavioralEvidenceStale), "behavioral-review-required")]
    public void Emit_ShouldRequireBehavioralReviewForEachOutstandingObligation(string obligation, string state)
    {
        var summary = Emit((_, _, s) =>
        {
            s.BehaviorReviewRequired = true;
            typeof(Summary).GetProperty(obligation)!.SetValue(s, 1);
        }, gates: true);

        Assert.Contains("behavioral-review", summary.RemainingGates);
        Assert.Equal(state, summary.CompletionState);
    }

    [Fact]
    public void Emit_ShouldCompleteWhenEveryBehavioralObligationIsSatisfied()
    {
        var summary = Emit((_, _, s) =>
        {
            s.BehaviorReviewRequired = true;
            s.ExamplesUnreviewed = 0;
            s.BehavioralFindingsRemaining = 0;
            s.BehavioralEvidenceMissing = 0;
            s.BehavioralEvidenceStale = 0;
        }, gates: true);

        Assert.Equal("complete", summary.CompletionState);
        Assert.True(summary.CanClaimCompletion);
    }

    [Theory]
    [InlineData(true, "behavioral-review-required")]
    [InlineData(false, "verification-required")] // missing deterministic gates outrank behavioral review
    public void Emit_ShouldRankMissingGatesAboveUnreviewedExamples(bool gates, string state)
    {
        var summary = Emit((_, _, s) =>
        {
            s.BehaviorReviewRequired = true;
            s.ExamplesUnreviewed = 1;
            s.BehavioralFindingsRemaining = 0;
        }, gates: gates);

        Assert.Equal(state, summary.CompletionState);
    }

    [Fact]
    public void Emit_ShouldReportANonBehavioralErrorAsIncompleteAndCountItsDiagnostics()
    {
        var summary = Emit((_, report, s) =>
        {
            s.BehaviorReviewRequired = true;
            report.Errors.Add(Error("EXAMPLE_MISSING", "a.md", "Demo"));
            report.Errors.Add(Error("INTERIM_ARTIFACT_IN_WORKTREE", "scratch.tmp"));
            report.Warnings.Add(Error("WARN_A"));
        }, ExitCode.ValidationFailed, gates: true);

        Assert.Equal("incomplete", summary.CompletionState);
        Assert.Equal(1, summary.InterimArtifacts);
        Assert.Equal(1, summary.WarningDiagnosticsByCode["WARN_A"]);
    }

    [Theory]
    [InlineData(false, false, true, false, "complete")] // an explicit framework with nothing omitted
    [InlineData(true, false, true, false, "framework-scoped-passed")]
    [InlineData(true, false, false, false, "framework-scoped-failed")]
    [InlineData(true, true, true, false, "framework-scoped-failed")]
    [InlineData(true, false, true, true, "framework-scoped-failed")]
    public void Emit_ShouldScopeCompletionToAnExplicitFramework(bool omitted, bool failed, bool gates, bool error, string state)
    {
        var summary = Emit((options, report, s) =>
        {
            options.FrameworkExplicitlySpecified = true;
            s.OmittedFrameworks = omitted ? ["net8.0"] : null;
            if (error)
            {
                report.Errors.Add(Error("EXAMPLE_MISSING", "a.md", "Demo"));
            }
        }, failed ? ExitCode.ValidationFailed : ExitCode.Success, gates);

        Assert.Equal(state, summary.CompletionState);
    }

    [Theory]
    [InlineData("scoped", true, true, false, false, "scoped-failed")]
    [InlineData("scoped", false, true, true, false, "scoped-failed")]
    [InlineData("dry-run", false, false, false, true, "dry-run-failed")]
    public void Emit_ShouldFailAScopedRunOnAnyExitErrorOrMissingGate(string mode, bool failed, bool gates, bool error, bool framework, string state)
    {
        var summary = Emit((options, report, s) =>
        {
            s.RunMode = mode;
            if (error)
            {
                report.Errors.Add(Error("EXAMPLE_MISSING"));
            }
            if (framework)
            {
                options.FrameworkExplicitlySpecified = true;
                s.OmittedFrameworks = ["net8.0"];
            }
        }, failed ? ExitCode.ValidationFailed : ExitCode.Success, gates);

        Assert.Equal(state, summary.CompletionState);
    }
}

/// <summary>The Markdown assessment queue: where it is written, what a failed write reports, and what each section renders.</summary>
public sealed class AssessmentQueueTest(ITestOutputHelper output) : Test(output)
{
    private readonly TempDirectory _temp = new();

    protected override void OnDisposeManagedResources() => _temp.Dispose();

    private static Diagnostic Diagnostic(string code, string? path, string? ns, string message) => new(code, path, ns, message, null, null);

    [Fact]
    public void WriteIfRequested_ShouldRenderUnknownStateForAMinimalReport()
    {
        var path = _temp.Combine("nested", "empty-queue.md");
        var report = new Report { RepoRoot = _temp.Combine("does-not-exist") };

        DocfxAssessmentQueueWriter.WriteIfRequested(new Options { AssessmentQueuePath = path }, report);
        var markdown = File.ReadAllText(path);

        Assert.Equal(Path.GetFullPath(path), report.AssessmentQueuePath);
        Assert.Contains("Status: `unknown`", markdown);
        Assert.Contains("Completion state: `unknown`", markdown);
        Assert.Contains("Remaining final-verification gates: none", markdown);
        Assert.Contains("None.", markdown);
    }

    [Fact]
    public void WriteIfRequested_ShouldWarnWhenTheQueueCannotBeWritten()
    {
        var report = new Report { RepoRoot = _temp.Path };

        DocfxAssessmentQueueWriter.WriteIfRequested(new Options { AssessmentQueuePath = _temp.Path }, report); // the path is a directory

        Assert.Equal("ASSESSMENT_QUEUE_WRITE_FAILED", Assert.Single(report.Warnings).Code);
    }

    [Fact]
    public void WriteIfRequested_ShouldRenderScopeCandidatesSearchCommandsAndEveryDiagnosticSection()
    {
        var report = new Report
        {
            RepoRoot = _temp.Path,
            DocfxPath = ".docfx/docfx.json",
            Status = "failed",
            SkipAllowlistPath = ".docfx/skip-compile-allowlist.json",
            Scope = new ScopeReport { ScopeKind = "uid" },
        };
        report.Summary.Operation = "repair";
        report.Summary.RunMode = "scoped";
        report.Summary.SelectedUids = ["Demo.Widget"];
        report.Summary.BehaviorReviewRequired = true;
        report.Summary.CompletionState = "scoped-failed";
        report.Summary.RemainingGates = ["--verify-docfx-build"];
        report.PackageIds.Add("Demo.Core");
        report.ExampleSearchSnippets.Add("- Snippet line");
        report.ConsumerApiCandidates =
        [
            new TargetConsumerApiReport
            {
                Uid = "Demo.Widget",
                Candidates =
                [
                    new ConsumerApiCandidateReport { RelationshipScope = "direct-dependent", RelationshipKind = "extension-factory", MethodIdentity = "Demo.Ext.AddWidget()",
                        OwningPackage = "Demo.Extensions", SourceLocation = "src/Ext.cs:10", IndirectUsageEligible = true, Evidence = "Constructs | Widget\nline2" },
                    new ConsumerApiCandidateReport { RelationshipScope = "owning-project", RelationshipKind = "helper", MethodIdentity = "Demo.Helper.Inspect()",
                        OwningPackage = "Demo.Core", SourceLocation = "src/Helper.cs:5", IndirectUsageEligible = false, Evidence = "Inspects metadata" },
                ],
            },
        ];
        foreach (var (code, path, ns) in new (string, string?, string?)[]
                 {
                     ("AGENTS_BLOCK_MISSING", "AGENTS.md", null), ("INTERIM_ARTIFACT_IN_WORKTREE", "tmp.txt", null), ("ENCODING_CORRUPTION", "a.md", "Demo"),
                     ("SYMBOL_COLLISION_UNRESOLVED", "a.md", "Demo"), ("EXTENSION_OWNER_AMBIGUOUS", "a.md", "Demo"), ("NAMESPACE_MISSING", "ns.md", "Demo"),
                     ("EXTENSION_TABLE_MISSING", "ns.md", "Demo"), ("EXAMPLE_UID_DUPLICATE", "t.md", "Demo"), ("EXAMPLE_REDUNDANT_HEADING", "t.md", "Demo"),
                     ("EXAMPLE_PLACEHOLDER", "t.md", "Demo"), ("EXAMPLE_REFLECTION_ONLY", "t.md", "Demo"), ("EXAMPLE_TARGET_NOT_USED", "t.md", "Demo"),
                     ("EXAMPLE_DEFAULT_PLACEHOLDER", "t.md", "Demo"), ("EXAMPLE_NO_OBSERVABLE_OUTCOME", "t.md", "Demo"), ("EXAMPLE_FORWARDING_SCAFFOLD", "t.md", "Demo"),
                     ("EXAMPLE_RUNTIME_TYPE_NAME_OUTCOME", "t.md", "Demo"), ("EXAMPLE_EMPTY_ENTRY_POINT_STUB", "t.md", "Demo"),
                     ("EXAMPLE_EXTENSION_CONTAINER_LANGUAGE_FOCUS", "t.md", "Demo"), ("EXAMPLE_FULLY_QUALIFIED_FRAMEWORK_TYPE", "t.md", "Demo"),
                     ("EXAMPLE_LEAD_MISSING", "t.md", "Demo"), ("EXAMPLE_ADVANCED_LEAD_MISSING", "t.md", "Demo"), ("EXAMPLE_TEMPLATE_REPETITION", "t.md", "Demo"),
                     ("EXTENSION_EXAMPLE_NOT_INVOKED", null, null), ("SAMPLE_COMPILE_FAILED", "t.md", "Demo"), ("SAMPLE_CONTEXT_INVALID", "t.md", "Demo"),
                     ("SAMPLE_SKIP_REASON_MISSING", "t.md", "Demo"), ("SAMPLE_SKIP_REASON_INSUFFICIENT", "t.md", "Demo"), ("SAMPLE_SKIP_NOT_ALLOWLISTED", "t.md", "Demo"),
                     ("FAIL_NEW_SKIP_MARKER_INTRODUCED", "t.md", "Demo"), ("SAMPLE_STRUCTURE_INVALID", "t.md", "Demo"), ("SKIP_ALLOWLIST_INVALID", "allow.json", null),
                     ("BEHAVIORAL_UNREVIEWED", "t.md", "Demo"), ("XREF_MEMBER_LINK", "t.md", "Demo"), ("API_OVERWRITE_CONFIG_INVALID", "docfx.json", null),
                 })
        {
            report.Errors.Add(Diagnostic(code, path, ns, code + "."));
        }
        report.Errors.Add(Diagnostic("EXAMPLE_MISSING", "t.md", "Demo", "Public non-abstraction type Demo.Widget is missing an example."));
        report.Errors.Add(Diagnostic("EXAMPLE_MISSING", "", "Demo", "Extension method Demo.Ext.DoWork is missing an example."));
        report.Warnings.Add(Diagnostic("TEST_WARN", null, null, "Repo warning."));
        report.Warnings.Add(Diagnostic("TEST_WARN2", "w.md", "Demo", "Ns warning."));

        DocfxAssessmentQueueWriter.WriteIfRequested(new Options { AssessmentQueuePath = "rich-queue.md" }, report); // relative to the repository root
        var markdown = File.ReadAllText(_temp.Combine("rich-queue.md"));

        Assert.Contains("DocFX config: `.docfx/docfx.json`", markdown);
        Assert.Contains("(`uid`)", markdown);
        Assert.Contains("Selected UIDs: `Demo.Widget`", markdown);
        Assert.Contains("Skip allowlist: `.docfx/skip-compile-allowlist.json`", markdown);
        Assert.Contains("Scoped run: completion applies only to the selected scope", markdown);
        Assert.Contains("direct-dependent (indirect-eligible)", markdown);
        Assert.Contains(@"Constructs \| Widget line2", markdown); // table cells escape pipes and fold newlines
        Assert.Contains("gh search code \"Demo.Core\"", markdown);
        Assert.Contains("- Snippet line", markdown);
        Assert.Contains("`API_OVERWRITE_CONFIG_INVALID`", markdown); // the other-errors section
    }

    [Fact]
    public void Build_ShouldRenderADryRunChecklistAndBehavioralCounts()
    {
        var report = new Report { ConsumerApiCandidates = [] };
        var s = report.Summary;
        s.RunMode = "dry-run";
        s.BehaviorReviewRequired = true;
        s.ExamplesInScope = 2;
        s.ExamplesReviewed = 1;
        s.ExamplesBehaviorVerified = 1;
        s.ExamplesSourceReviewedOnly = 0;
        s.ExamplesUnreviewed = 1;
        s.BehavioralFindingsRemaining = 0;
        s.BehavioralEvidenceMissing = 1;
        s.BehavioralEvidenceStale = 0;

        var markdown = DocfxAssessmentQueueWriter.Build(report);

        Assert.Contains("`dry-run-passed`", markdown);
        Assert.Contains("inScope=2, reviewed=1", markdown);
    }
}
