using System.Globalization;
using System.Text.Json;
using Xunit;
using Codebelt.Extensions.Xunit;

namespace Agentic.Tooling.Docfx.Tests;

/// <summary>Report emission (text, JSON, completion diagnostics) without discovery, MSBuild or sample validation.</summary>
[Collection(ConsoleCollection.Name)]
public sealed class CliReportingTest(ITestOutputHelper output) : Test(output)
{
    [Fact]
    public void Emit_ShouldRenderACompletedFullRun()
    {
        var (output, exit) = Render(gates: true);

        const string expected = """
            validate-docfx-digest: passed: reporting fixture
              Summary: operation=validate, runMode=full, completion=complete, canClaimCompletion=true, behaviorReviewRequired=false, remainingWorkItems=0, remainingGates=, mode=, apiModel=n/a, namespaces=0, pages=0, requiredExampleTargets=0, requiredExamples=0, extMethods=0, samplesCompiled=0, samplesSkipped=0, preApprovedSkips=0, newSkipMarkers=0, unapprovedSkips=0, interimArtifacts=0, fullVerificationRan=true, generatedMetadataRemoved=0, generatedOutputDirectoriesRemoved=0, docfxBuildsVerified=0, errors=0, warnings=0
              [execution] profile=conservative processors=0 memoryGiB=0.0 buildWorkers=0 sampleWorkers=0 timeoutMinutes=0 concurrentDocfx=false
              [processes] dotnet=0 msbuild=0 docfx=0 gh=0
            """;
        Assert.Equal(expected.ReplaceLineEndings("\n") + "\n", output);
        Assert.Equal(0, exit);
    }

    [Theory]
    [InlineData("scoped")]
    [InlineData("dry-run")]
    public void Emit_ShouldNeverClaimCompletionForAScopedRun(string mode)
    {
        var (output, exit) = Render(gates: true, arrange: (_, summary, _) =>
        {
            summary.RunMode = mode;
            summary.SelectedUids = ["Demo.Widget#1", "Demo.Reader"];
        });

        Assert.Contains($"runMode={mode}, selectedUids=Demo.Widget#1,Demo.Reader, completion={mode}-passed, canClaimCompletion=false", output, StringComparison.Ordinal);
        Assert.Contains($"[completion] SCOPED PASS ({mode}-passed)", output, StringComparison.Ordinal);
        Assert.Equal(0, exit);
    }

    [Fact]
    public void Emit_ShouldReportAnExplicitFrameworkAsAScopedPass()
    {
        var (output, _) = Render(gates: true, arrange: (options, summary, _) =>
        {
            options.FrameworkExplicitlySpecified = true;
            summary.OmittedFrameworks = ["net8.0"];
        });

        Assert.Contains("[completion] SCOPED PASS (framework-scoped-passed)", output, StringComparison.Ordinal);
    }

    [Fact]
    public void Emit_ShouldListDiagnosticsAndReportIncompleteOnFailure()
    {
        var (output, exit) = Render(exit: ExitCode.ValidationFailed, arrange: (_, summary, report) =>
        {
            summary.BehaviorReviewRequired = true;
            summary.ApiModelSource = "source-scan";
            summary.SelectedUids = [];
            report.Errors.Add(new Diagnostic("TEST_ERROR", "docs/widget.md", "Demo", "Invalid example.", "Demo.Widget", "Ignored"));
            report.Warnings.Add(new Diagnostic("TEST_WARN", null, null, "Inspect the example.", null, "Widget"));
            report.Warnings.Add(new Diagnostic("PLAIN", null, null, "A plain warning.", null, null));
        });

        Assert.Contains("  ERROR  [TEST_ERROR] docs/widget.md: (Demo) [uid: Demo.Widget] Invalid example.\n"
            + "  WARN   [TEST_WARN] [symbol: Widget] Inspect the example.\n  WARN   [PLAIN] A plain warning.", output, StringComparison.Ordinal);
        Assert.Contains("runMode=full, completion=incomplete, canClaimCompletion=false", output, StringComparison.Ordinal);
        Assert.Contains("behaviorReviewRequired=true, examplesInScope=0, examplesReviewed=0, examplesBehaviorVerified=0, "
            + "examplesSourceReviewedOnly=0, examplesUnreviewed=0, behavioralFindingsRemaining=0, behavioralEvidenceMissing=0, behavioralEvidenceStale=0", output, StringComparison.Ordinal);
        Assert.Contains("apiModel=source-scan", output, StringComparison.Ordinal);
        Assert.Contains("[completion] INCOMPLETE", output, StringComparison.Ordinal);
        Assert.Equal((int)ExitCode.ValidationFailed, exit);
    }

    [Fact]
    public void Emit_ShouldReportReviewedBehaviorCounts()
    {
        var (output, _) = Render(gates: true, arrange: (_, summary, _) =>
        {
            summary.BehaviorReviewRequired = true;
            summary.ExamplesInScope = 4;
            summary.ExamplesReviewed = 4;
            summary.ExamplesBehaviorVerified = 3;
            summary.ExamplesSourceReviewedOnly = 1;
            summary.ExamplesUnreviewed = 0;
            summary.BehavioralFindingsRemaining = 0;
            summary.BehavioralEvidenceMissing = 0;
            summary.BehavioralEvidenceStale = 0;
        });

        Assert.Contains("behaviorReviewRequired=true, examplesInScope=4, examplesReviewed=4, examplesBehaviorVerified=3, "
            + "examplesSourceReviewedOnly=1, examplesUnreviewed=0, behavioralFindingsRemaining=0, behavioralEvidenceMissing=0, behavioralEvidenceStale=0", output, StringComparison.Ordinal);
    }

    [Fact]
    public void Emit_ShouldWriteOneJsonDocumentWithoutNullFields()
    {
        var (json, jsonExit) = Render(json: true, exit: ExitCode.ValidationFailed, arrange: (_, _, report) =>
            report.Errors.Add(new Diagnostic("TEST_ERROR", "docs/widget.md", null, "Invalid example.", "Demo.Widget", null)));

        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        Assert.Equal("failed", root.GetProperty("status").GetString());
        var summary = root.GetProperty("summary");
        Assert.Equal("incomplete", summary.GetProperty("completionState").GetString());
        Assert.Equal(1, summary.GetProperty("remainingDiagnosticsByCode").GetProperty("TEST_ERROR").GetInt32());
        var diagnostic = root.GetProperty("errors")[0];
        Assert.Equal("docs/widget.md", diagnostic.GetProperty("path").GetString());
        Assert.Equal("Demo.Widget", diagnostic.GetProperty("uid").GetString());
        Assert.False(diagnostic.TryGetProperty("symbol", out _), "JSON omits null fields");
        Assert.Equal((int)ExitCode.ValidationFailed, jsonExit);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Phases_ShouldBeRecordedAndPrintedOnlyInTextMode(bool json)
    {
        var report = new Report();

        var output = ConsoleCapture.Run(() =>
        {
            DocfxCliReport.WritePhase(json, report, "config", TimeSpan.FromMilliseconds(1234));
            DocfxCliReport.WritePhase(json, report, "discovery", TimeSpan.FromMilliseconds(1278), "2 projects");
            DocfxCliReport.WriteSkippedPhase(json, report, "build", "disabled");
            DocfxCliReport.WritePhaseStart(json, "samples", 2, 5);
        });

        const string expectedProgress = "  [phase] config: 1.23s\n  [phase] discovery: 1.28s 2 projects\n"
            + "  [phase] build: skipped (disabled)\n  [phase] samples: 5 sample(s), 2 worker(s)\n";
        Assert.Equal(json ? "" : expectedProgress, output);
        var phases = report.Summary.Phases;
        Assert.Equal(3, phases.Count);
        AssertPhase(phases[0], "config", 1.23, null);
        AssertPhase(phases[1], "discovery", 1.28, "2 projects");
        AssertPhase(phases[2], "build", 0, "disabled");
    }

    [Fact]
    public void TextAndQueueFormatting_ShouldUseInvariantCultureUnderCommaDecimalLocale()
    {
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("da-DK");

            var (output, exit) = Render(gates: true, arrange: (_, summary, _) =>
            {
                summary.Execution.AvailableMemoryBytes = (long)(16.5 * 1024 * 1024 * 1024);
            });
            Assert.Equal(0, exit);
            Assert.Contains("memoryGiB=16.5 ", output, StringComparison.Ordinal);

            var phaseOutput = ConsoleCapture.Run(() =>
                DocfxCliReport.WritePhase(false, new Report(), "config", TimeSpan.FromMilliseconds(1250)));
            Assert.Equal("  [phase] config: 1.25s\n", phaseOutput);

            var report = new Report();
            report.Summary.Execution.AvailableMemoryBytes = (long)(16.5 * 1024 * 1024 * 1024);
            Assert.Contains("16.5 GiB available", DocfxAssessmentQueueWriter.Build(report), StringComparison.Ordinal);
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    private static void AssertPhase(PhaseTiming phase, string name, double seconds, string? detail)
    {
        Assert.Equal(name, phase.Name);
        Assert.Equal(seconds, phase.Seconds);
        Assert.Equal(detail, phase.Detail);
    }

    private static (string Output, int ExitCode) Render(bool gates = false, bool json = false, ExitCode exit = ExitCode.Success,
        Action<Options, Summary, Report>? arrange = null)
    {
        var options = new Options { Json = json, BuildApiModel = gates, ValidateSamples = gates, VerifyDocfxBuild = gates };
        var report = new Report();
        arrange?.Invoke(options, report.Summary, report);
        var code = 0;
        var output = ConsoleCapture.Run(() =>
        {
            var runner = DocfxProcessRunner.ForOptions(options, TimeSpan.FromMinutes(30));
            code = DocfxValidator.Emit(options, report, runner, exit, "reporting fixture");
        });
        return (output, code);
    }
}
