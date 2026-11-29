using System.Collections;
using System.Reflection;

internal static class CliOptionsTests
{
    public static void Run(DocfxTestHost h)
    {
        var cliOptionsType = h.Type("DocfxCliOptions");
        var tryParse = cliOptionsType.GetMethod("TryParse", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)!;

        (bool Ok, object Options, string Error, bool WantHelp) Parse(params string[] cliArgs)
        {
            var invokeArgs = new object?[] { cliArgs, null, null, null };
            var ok = (bool)tryParse.Invoke(null, invokeArgs)!;
            return (ok, invokeArgs[1]!, (string)invokeArgs[2]!, (bool)invokeArgs[3]!);
        }

        // Defaults
        var defaults = Parse();
        h.True(defaults.Ok, "empty args");
        h.False(defaults.WantHelp, "default wantHelp");
        h.Equal("Release", h.Get<string>(defaults.Options, "Configuration"), "default Configuration");
        h.Equal("project", h.Get<string>(defaults.Options, "SampleReferenceMode"), "default SampleReferenceMode");
        h.Equal("validate", h.Get<string>(defaults.Options, "Operation"), "default Operation");
        h.False(h.Get<bool>(defaults.Options, "RequiresBehavioralReview"), "default RequiresBehavioralReview");
        h.False(h.Get<bool>(defaults.Options, "CsrunRequested"), "default CsrunRequested");

        // Help flags
        foreach (var helpFlag in new[] { "--help", "-h" })
        {
            var res = Parse(helpFlag);
            h.True(res.Ok, helpFlag);
            h.True(res.WantHelp, helpFlag + " wantHelp");
            h.True(h.Get<bool>(res.Options, "Help"), helpFlag + " Options.Help");
        }

        // All space-separated flags and booleans
        var full = Parse(
            "--repo-root", "/repo",
            "--run-action-inventory",
            "--docfx", "custom/docfx.json",
            "--configuration", "Debug",
            "--framework", "net10.0",
            "--validate-samples",
            "--no-validate-samples",
            "--validate-samples",
            "--changed-only",
            "--verify-docfx-build",
            "--assessment-queue", "queue.md",
            "--search-examples",
            "--build-api-model",
            "--strict-api-discovery",
            "--sample-reference-mode", "PACKAGE",
            "--sample-parallelism", "4",
            "--build-parallelism", "3",
            "--process-timeout-minutes", "45",
            "--quiet",
            "--no-heartbeat",
            "--execution-profile", "High-Capacity",
            "--clean-generated-metadata",
            "--no-clean-generated-metadata",
            "--clean-generated-metadata",
            "--project", "Demo.Core",
            "--uid", "Demo.Widget#1",
            "--dry-run",
            "--seed", "99",
            "--project-manifest", "manifest.json",
            "--resume-project-manifest", "resume.json",
            "--review-report", "review.json",
            "--operation", "repair-csrun",
            "--init-behavioral-ledger", "init.json",
            "--behavioral-ledger", "ledger.json",
            "--write-overwrite", "req.json",
            "--json");
        h.True(full.Ok, "full flags");
        h.Equal("/repo", h.Get<string>(full.Options, "RepoRoot"), "RepoRoot");
        h.True(h.Get<bool>(full.Options, "RunActionInventory"), "RunActionInventory");
        h.Equal("custom/docfx.json", h.Get<string>(full.Options, "DocfxPath"), "DocfxPath");
        h.Equal("Debug", h.Get<string>(full.Options, "Configuration"), "Configuration");
        h.Equal("net10.0", h.Get<string>(full.Options, "Framework"), "Framework");
        h.True(h.Get<bool>(full.Options, "FrameworkExplicitlySpecified"), "FrameworkExplicitlySpecified");
        h.False(h.Get<bool>(full.Options, "FrameworkFromDocfxDefault"), "FrameworkFromDocfxDefault default false");
        h.Set(full.Options, "FrameworkFromDocfxDefault", true);
        h.True(h.Get<bool>(full.Options, "FrameworkFromDocfxDefault"), "FrameworkFromDocfxDefault round-trip");
        h.True(h.Get<bool>(full.Options, "ValidateSamples"), "ValidateSamples");
        h.True(h.Get<bool>(full.Options, "ChangedOnly"), "ChangedOnly");
        h.True(h.Get<bool>(full.Options, "VerifyDocfxBuild"), "VerifyDocfxBuild");
        h.Equal("queue.md", h.Get<string>(full.Options, "AssessmentQueuePath"), "AssessmentQueuePath");
        h.True(h.Get<bool>(full.Options, "SearchExamples"), "SearchExamples");
        h.True(h.Get<bool>(full.Options, "BuildApiModel"), "BuildApiModel");
        h.Equal("package", h.Get<string>(full.Options, "SampleReferenceMode"), "SampleReferenceMode");
        h.Equal(4, h.Get<int?>(full.Options, "SampleParallelism"), "SampleParallelism");
        h.Equal(3, h.Get<int?>(full.Options, "BuildParallelism"), "BuildParallelism");
        h.Equal(45, h.Get<int?>(full.Options, "ProcessTimeoutMinutes"), "ProcessTimeoutMinutes");
        h.True(h.Get<bool>(full.Options, "QuietProgress"), "QuietProgress");
        h.Equal("high-capacity", h.Get<string>(full.Options, "ExecutionProfile"), "ExecutionProfile");
        h.True(h.Get<bool>(full.Options, "CleanGeneratedMetadata"), "CleanGeneratedMetadata");
        h.Equal(1, h.Get<List<string>>(full.Options, "ProjectHints").Count, "ProjectHints");
        h.Equal(1, h.Get<List<string>>(full.Options, "UidSelectors").Count, "UidSelectors");
        h.True(h.Get<bool>(full.Options, "DryRun"), "DryRun");
        h.Equal(99L, h.Get<long?>(full.Options, "Seed"), "Seed");
        h.Equal("manifest.json", h.Get<string>(full.Options, "ProjectManifestPath"), "ProjectManifestPath");
        h.Equal("resume.json", h.Get<string>(full.Options, "ResumeProjectManifestPath"), "ResumeProjectManifestPath");
        h.Equal("review.json", h.Get<string>(full.Options, "ReviewReportPath"), "ReviewReportPath");
        h.Equal("repair-csrun", h.Get<string>(full.Options, "Operation"), "Operation");
        h.True(h.Get<bool>(full.Options, "OperationExplicitlySpecified"), "OperationExplicitlySpecified");
        h.True(h.Get<bool>(full.Options, "RequiresBehavioralReview"), "RequiresBehavioralReview");
        h.True(h.Get<bool>(full.Options, "CsrunRequested"), "CsrunRequested");
        h.Equal("init.json", h.Get<string>(full.Options, "InitBehavioralLedgerPath"), "InitBehavioralLedgerPath");
        h.Equal("ledger.json", h.Get<string>(full.Options, "BehavioralLedgerPath"), "BehavioralLedgerPath");
        h.Equal("req.json", h.Get<string>(full.Options, "WriteOverwriteRequestPath"), "WriteOverwriteRequestPath");
        h.True(h.Get<bool>(full.Options, "Json"), "Json");

        // Implicit repair operation when ledger flags supplied without explicit --operation
        var implicitInit = Parse("--init-behavioral-ledger", "init.json");
        h.True(implicitInit.Ok, "implicit init ledger");
        h.Equal("repair", h.Get<string>(implicitInit.Options, "Operation"), "implicit init operation");
        h.True(h.Get<bool>(implicitInit.Options, "RequiresBehavioralReview"), "implicit init requires review");

        var implicitLedger = Parse("--behavioral-ledger", "ledger.json");
        h.True(implicitLedger.Ok, "implicit ledger");
        h.Equal("repair", h.Get<string>(implicitLedger.Options, "Operation"), "implicit ledger operation");

        // RequiresBehavioralReview branches for validate + ledger paths set directly
        var optDirectInit = Parse().Options;
        h.Set(optDirectInit, "InitBehavioralLedgerPath", "a.json");
        h.True(h.Get<bool>(optDirectInit, "RequiresBehavioralReview"), "RequiresBehavioralReview via InitBehavioralLedgerPath");
        var optDirectLedger = Parse().Options;
        h.Set(optDirectLedger, "BehavioralLedgerPath", "b.json");
        h.True(h.Get<bool>(optDirectLedger, "RequiresBehavioralReview"), "RequiresBehavioralReview via BehavioralLedgerPath");

        // Valid enum values for sample-reference-mode, execution-profile, operation
        foreach (var mode in new[] { "project", "package" })
        {
            h.True(Parse("--sample-reference-mode", mode).Ok, "mode " + mode);
        }
        foreach (var prof in new[] { "auto", "conservative", "high-capacity" })
        {
            h.True(Parse("--execution-profile", prof).Ok, "profile " + prof);
        }
        foreach (var op in new[] { "validate", "audit", "repair", "repair-csrun" })
        {
            var opRes = Parse("--operation", op);
            h.True(opRes.Ok, "op " + op);
            h.Equal(op != "validate", h.Get<bool>(opRes.Options, "RequiresBehavioralReview"), "review for " + op);
        }

        // All --flag=value inline forms (valid)
        var inline = Parse(
            "--repo-root=/r2",
            "--docfx=d2.json",
            "--configuration=Debug",
            "--framework=net9.0",
            "--assessment-queue=q2.md",
            "--sample-reference-mode=project",
            "--sample-parallelism=2",
            "--build-parallelism=2",
            "--process-timeout-minutes=15",
            "--execution-profile=conservative",
            "--project=P1",
            "--uid=U1",
            "--seed=7",
            "--project-manifest=pm.json",
            "--resume-project-manifest=rpm.json",
            "--review-report=rr.json",
            "--init-behavioral-ledger=ibl.json",
            "--behavioral-ledger=bl.json",
            "--write-overwrite=wo.json");
        h.True(inline.Ok, "inline flags");
        h.Equal("repair", h.Get<string>(inline.Options, "Operation"), "inline implicit repair");

        var inlineExplicitOp = Parse(
            "--operation=audit",
            "--init-behavioral-ledger=ibl.json",
            "--behavioral-ledger=bl.json");
        h.True(inlineExplicitOp.Ok, "inline explicit op");
        h.Equal("audit", h.Get<string>(inlineExplicitOp.Options, "Operation"), "inline explicit op preserved");

        // Missing value errors for every value flag
        string[] missingValueFlags =
        [
            "--repo-root", "--docfx", "--configuration", "--framework", "--assessment-queue",
            "--sample-reference-mode", "--sample-parallelism", "--build-parallelism",
            "--process-timeout-minutes", "--execution-profile", "--project", "--uid",
            "--seed", "--project-manifest", "--resume-project-manifest", "--review-report",
            "--operation", "--init-behavioral-ledger", "--behavioral-ledger", "--write-overwrite"
        ];
        foreach (var flag in missingValueFlags)
        {
            var err = Parse(flag);
            h.False(err.Ok, "missing value for " + flag);
            h.Contains(flag, err.Error, "missing value error text");
        }

        // Invalid value errors (space-separated)
        var invalidCases = new[]
        {
            new[] { "--sample-reference-mode", "invalid" },
            new[] { "--sample-parallelism", "abc" },
            new[] { "--sample-parallelism", "0" },
            new[] { "--build-parallelism", "abc" },
            new[] { "--build-parallelism", "0" },
            new[] { "--process-timeout-minutes", "abc" },
            new[] { "--process-timeout-minutes", "0" },
            new[] { "--process-timeout-minutes", "181" },
            new[] { "--execution-profile", "turbo" },
            new[] { "--seed", "not-a-number" },
            new[] { "--operation", "deploy" },
            new[] { "--sample-reference-mode=invalid" },
            new[] { "--operation=invalid" },
            new[] { "--sample-parallelism=abc" },
            new[] { "--sample-parallelism=0" },
            new[] { "--build-parallelism=abc" },
            new[] { "--build-parallelism=0" },
            new[] { "--process-timeout-minutes=abc" },
            new[] { "--process-timeout-minutes=0" },
            new[] { "--process-timeout-minutes=181" },
            new[] { "--execution-profile=bad" },
            new[] { "--project= " },
            new[] { "--uid= " },
            new[] { "--seed=abc" },
            new[] { "--project-manifest= " },
            new[] { "--resume-project-manifest= " },
            new[] { "--review-report= " },
            new[] { "--init-behavioral-ledger= " },
            new[] { "--behavioral-ledger= " },
            new[] { "--write-overwrite= " },
            new[] { "--unknown-option" }
        };
        foreach (var bad in invalidCases)
        {
            var err = Parse(bad);
            h.False(err.Ok, "invalid: " + string.Join(' ', bad));
            h.True(err.Error.Length > 0, "error message non-empty");
        }

        // PrintUsage
        var usage = h.CaptureConsoleOut(() => h.InvokeStatic(cliOptionsType, "PrintUsage", "validate-docfx-digest"));
        h.Contains("validate-docfx-digest - validate DocFX documentation", usage, "usage header");
        h.Contains("--operation <validate|audit|repair|repair-csrun>", usage, "usage operation flag");
        h.Contains("Exit codes:", usage, "usage exit codes");
    }
}
