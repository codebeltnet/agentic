using Xunit;
using Codebelt.Extensions.Xunit;
namespace Agentic.Tooling.Docfx.Tests;

/// <summary>Command-line parsing: defaults, every flag in both spellings, implicit repair, value validation and usage.</summary>
public sealed class CliOptionsTest(ITestOutputHelper output) : Test(output)
{
    [Fact]
    public void TryParse_ShouldApplyDefaults()
    {
        var options = Parse();

        Assert.Equal("Release", options.Configuration);
        Assert.Equal("project", options.SampleReferenceMode);
        Assert.Equal("validate", options.Operation);
        Assert.False(options.RequiresBehavioralReview);
        Assert.False(options.CsrunRequested);
    }

    [Theory]
    [InlineData("--help")]
    [InlineData("-h")]
    public void TryParse_ShouldRecognizeHelp(string flag)
    {
        Assert.True(DocfxCliOptions.TryParse([flag], out var options, out _, out var wantHelp));
        Assert.True(wantHelp);
        Assert.True(options.Help);
    }

    [Fact]
    public void TryParse_ShouldReadEverySpaceSeparatedFlag()
    {
        var options = Parse(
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

        Assert.Equal("/repo", options.RepoRoot);
        Assert.True(options.RunActionInventory);
        Assert.Equal("custom/docfx.json", options.DocfxPath);
        Assert.Equal("Debug", options.Configuration);
        Assert.Equal("net10.0", options.Framework);
        Assert.True(options.FrameworkExplicitlySpecified);
        Assert.False(options.FrameworkFromDocfxDefault);
        Assert.True(options.ValidateSamples);
        Assert.True(options.ChangedOnly);
        Assert.True(options.VerifyDocfxBuild);
        Assert.Equal("queue.md", options.AssessmentQueuePath);
        Assert.True(options.SearchExamples);
        Assert.True(options.BuildApiModel);
        Assert.Equal("package", options.SampleReferenceMode);
        Assert.Equal(4, options.SampleParallelism);
        Assert.Equal(3, options.BuildParallelism);
        Assert.Equal(45, options.ProcessTimeoutMinutes);
        Assert.True(options.QuietProgress);
        Assert.Equal("high-capacity", options.ExecutionProfile);
        Assert.True(options.CleanGeneratedMetadata);
        Assert.Single(options.ProjectHints);
        Assert.Single(options.UidSelectors);
        Assert.True(options.DryRun);
        Assert.Equal(99L, options.Seed);
        Assert.Equal("manifest.json", options.ProjectManifestPath);
        Assert.Equal("resume.json", options.ResumeProjectManifestPath);
        Assert.Equal("review.json", options.ReviewReportPath);
        Assert.Equal("repair-csrun", options.Operation);
        Assert.True(options.OperationExplicitlySpecified);
        Assert.True(options.RequiresBehavioralReview);
        Assert.True(options.CsrunRequested);
        Assert.Equal("init.json", options.InitBehavioralLedgerPath);
        Assert.Equal("ledger.json", options.BehavioralLedgerPath);
        Assert.Equal("req.json", options.WriteOverwriteRequestPath);
        Assert.True(options.Json);

        options.FrameworkFromDocfxDefault = true;
        Assert.True(options.FrameworkFromDocfxDefault);
    }

    [Theory]
    [InlineData("--init-behavioral-ledger", "init.json")]
    [InlineData("--behavioral-ledger", "ledger.json")]
    public void TryParse_ShouldImplyRepairForALedgerWithoutAnExplicitOperation(string flag, string value)
    {
        var options = Parse(flag, value);

        Assert.Equal("repair", options.Operation);
        Assert.True(options.RequiresBehavioralReview);
    }

    [Theory]
    [InlineData("--next-packet", "--run-action-inventory")]
    [InlineData("--record-reviews=reviews.json", "--run-action-inventory")]
    [InlineData("--next-packet", "--write-overwrite=request.json")]
    [InlineData("--consumer-apis=example-1", "--write-overwrite=request.json")]
    public void TryParse_ShouldRefuseAWorkQueueRequestThatAnEarlierModeWouldSkip(string workQueue, string mode)
    {
        Assert.False(DocfxCliOptions.TryParse([workQueue, mode], out _, out var error, out _));
        Assert.Contains("cannot be combined with --run-action-inventory or --write-overwrite", error, StringComparison.Ordinal);
    }

    [Fact]
    public void RequiresBehavioralReview_ShouldFollowLedgerPathsSetDirectly()
    {
        var init = Parse();
        init.InitBehavioralLedgerPath = "a.json";
        var ledger = Parse();
        ledger.BehavioralLedgerPath = "b.json";

        Assert.True(init.RequiresBehavioralReview);
        Assert.True(ledger.RequiresBehavioralReview);
    }

    [Theory]
    [InlineData("--sample-reference-mode", "project")]
    [InlineData("--sample-reference-mode", "package")]
    [InlineData("--execution-profile", "auto")]
    [InlineData("--execution-profile", "conservative")]
    [InlineData("--execution-profile", "high-capacity")]
    public void TryParse_ShouldAcceptEveryDocumentedValue(string flag, string value)
    {
        Assert.True(DocfxCliOptions.TryParse([flag, value], out _, out _, out _));
    }

    [Theory]
    [InlineData("validate", false)]
    [InlineData("audit", true)]
    [InlineData("repair", true)]
    [InlineData("repair-csrun", true)]
    public void TryParse_ShouldRequireBehavioralReviewForEveryOperationButValidate(string operation, bool review)
    {
        Assert.Equal(review, Parse("--operation", operation).RequiresBehavioralReview);
    }

    [Fact]
    public void TryParse_ShouldReadEveryInlineFlag()
    {
        var implicitRepair = Parse(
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
        var explicitOperation = Parse("--operation=audit", "--init-behavioral-ledger=ibl.json", "--behavioral-ledger=bl.json");

        Assert.Equal("repair", implicitRepair.Operation);
        Assert.Equal("audit", explicitOperation.Operation);
    }

    [Theory]
    [InlineData("--repo-root")]
    [InlineData("--docfx")]
    [InlineData("--configuration")]
    [InlineData("--framework")]
    [InlineData("--assessment-queue")]
    [InlineData("--sample-reference-mode")]
    [InlineData("--sample-parallelism")]
    [InlineData("--build-parallelism")]
    [InlineData("--process-timeout-minutes")]
    [InlineData("--execution-profile")]
    [InlineData("--project")]
    [InlineData("--uid")]
    [InlineData("--seed")]
    [InlineData("--project-manifest")]
    [InlineData("--resume-project-manifest")]
    [InlineData("--review-report")]
    [InlineData("--operation")]
    [InlineData("--init-behavioral-ledger")]
    [InlineData("--behavioral-ledger")]
    [InlineData("--write-overwrite")]
    public void TryParse_ShouldNameAValueFlagWithoutItsValue(string flag)
    {
        Assert.False(DocfxCliOptions.TryParse([flag], out _, out var error, out _));
        Assert.Contains(flag, error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("--sample-reference-mode", "invalid")]
    [InlineData("--sample-parallelism", "abc")]
    [InlineData("--sample-parallelism", "0")]
    [InlineData("--build-parallelism", "abc")]
    [InlineData("--build-parallelism", "0")]
    [InlineData("--process-timeout-minutes", "abc")]
    [InlineData("--process-timeout-minutes", "0")]
    [InlineData("--process-timeout-minutes", "181")]
    [InlineData("--execution-profile", "turbo")]
    [InlineData("--seed", "not-a-number")]
    [InlineData("--operation", "deploy")]
    [InlineData("--sample-reference-mode=invalid")]
    [InlineData("--operation=invalid")]
    [InlineData("--sample-parallelism=abc")]
    [InlineData("--sample-parallelism=0")]
    [InlineData("--build-parallelism=abc")]
    [InlineData("--build-parallelism=0")]
    [InlineData("--process-timeout-minutes=abc")]
    [InlineData("--process-timeout-minutes=0")]
    [InlineData("--process-timeout-minutes=181")]
    [InlineData("--execution-profile=bad")]
    [InlineData("--project= ")]
    [InlineData("--uid= ")]
    [InlineData("--seed=abc")]
    [InlineData("--project-manifest= ")]
    [InlineData("--resume-project-manifest= ")]
    [InlineData("--review-report= ")]
    [InlineData("--init-behavioral-ledger= ")]
    [InlineData("--behavioral-ledger= ")]
    [InlineData("--write-overwrite= ")]
    [InlineData("--unknown-option")]
    public void TryParse_ShouldRejectAnInvalidValueWithAnError(params string[] args)
    {
        Assert.False(DocfxCliOptions.TryParse(args, out _, out var error, out _));
        Assert.NotEmpty(error);
    }

    private static Options Parse(params string[] args)
    {
        Assert.True(DocfxCliOptions.TryParse(args, out var options, out var error, out var wantHelp), error);
        Assert.False(wantHelp);
        return options;
    }
}

/// <summary>Usage text goes to the console, so it is captured in the console collection.</summary>
[Collection(ConsoleCollection.Name)]
public sealed class CliUsageTest(ITestOutputHelper output) : Test(output)
{
    [Fact]
    public void PrintUsage_ShouldDescribeOperationsAndExitCodes()
    {
        var usage = ConsoleCapture.Run(() => DocfxCliOptions.PrintUsage("validate-docfx-digest"));

        Assert.Contains("validate-docfx-digest - validate DocFX documentation", usage, StringComparison.Ordinal);
        Assert.Contains("--operation <validate|audit|repair|repair-csrun>", usage, StringComparison.Ordinal);
        Assert.Contains("Exit codes:", usage, StringComparison.Ordinal);
    }
}
