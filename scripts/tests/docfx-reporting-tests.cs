#:property TargetFramework=net10.0
#:property RollForward=Major
#:property Nullable=enable
#:property PublishAot=false

using System.Collections;
using System.Globalization;
using System.Reflection;
using System.Text.Json;

// Exercise report emission without running discovery, MSBuild, or sample validation.
var app = Assembly.LoadFrom(Path.GetFullPath(args[0]));
var validator = app.GetType("DocfxValidator", throwOnError: true)!;
var emit = validator.GetMethod("Emit", BindingFlags.Static | BindingFlags.NonPublic)!;
var optionType = app.GetType("Options", throwOnError: true)!;
var exitType = app.GetType("ExitCode", throwOnError: true)!;
var reportType = app.GetType("Report", throwOnError: true)!;
var diagnosticType = app.GetType("Diagnostic", throwOnError: true)!;
CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;

var (completed, completedExit) = Render(gates: true);
var expected = """
validate-docfx-digest: passed: reporting fixture
  Summary: operation=validate, runMode=full, completion=complete, canClaimCompletion=true, behaviorReviewRequired=false, remainingWorkItems=0, remainingGates=, mode=, apiModel=n/a, namespaces=0, pages=0, requiredExampleTargets=0, requiredExamples=0, extMethods=0, samplesCompiled=0, samplesSkipped=0, preApprovedSkips=0, newSkipMarkers=0, unapprovedSkips=0, interimArtifacts=0, fullVerificationRan=true, generatedMetadataRemoved=0, generatedOutputDirectoriesRemoved=0, docfxBuildsVerified=0, errors=0, warnings=0
  [execution] profile=conservative processors=0 memoryGiB=0.0 buildWorkers=0 sampleWorkers=0 timeoutMinutes=0 concurrentDocfx=false
  [processes] dotnet=0 msbuild=0 docfx=0 gh=0
""";
Equal(expected.ReplaceLineEndings("\n") + "\n", completed, "plain complete output");
Equal(0, completedExit, "complete exit");

foreach (var mode in new[] { "scoped", "dry-run" })
{
    var (scoped, exit) = Render(gates: true, arrange: (_, summary, _) =>
    {
        Set(summary, "RunMode", mode);
        Set(summary, "SelectedUids", new List<string> { "Demo.Widget#1", "Demo.Reader" });
    });
    Contains($"runMode={mode}, selectedUids=Demo.Widget#1,Demo.Reader, completion={mode}-passed, canClaimCompletion=false", scoped);
    Contains($"[completion] SCOPED PASS ({mode}-passed)", scoped);
    Equal(0, exit, mode + " exit");
}

var (framework, _) = Render(gates: true, arrange: (options, summary, _) =>
{
    Set(options, "FrameworkExplicitlySpecified", true);
    Set(summary, "OmittedFrameworks", new List<string> { "net8.0" });
});
Contains("[completion] SCOPED PASS (framework-scoped-passed)", framework);

var (failure, failureExit) = Render(exitName: "ValidationFailed", arrange: (_, summary, report) =>
{
    Set(summary, "BehaviorReviewRequired", true);
    Set(summary, "ApiModelSource", "source-scan");
    Set(summary, "SelectedUids", new List<string>());
    AddDiagnostic(report, "Errors", "TEST_ERROR", "docs/widget.md", "Demo", "Invalid example.", "Demo.Widget", "Ignored");
    AddDiagnostic(report, "Warnings", "TEST_WARN", null, null, "Inspect the example.", null, "Widget");
    AddDiagnostic(report, "Warnings", "PLAIN", null, null, "A plain warning.", null, null);
});
Contains("  ERROR  [TEST_ERROR] docs/widget.md: (Demo) [uid: Demo.Widget] Invalid example.\n"
    + "  WARN   [TEST_WARN] [symbol: Widget] Inspect the example.\n  WARN   [PLAIN] A plain warning.", failure);
Contains("runMode=full, completion=incomplete, canClaimCompletion=false", failure);
Contains("behaviorReviewRequired=true, examplesInScope=0, examplesReviewed=0, examplesBehaviorVerified=0, "
    + "examplesSourceReviewedOnly=0, examplesUnreviewed=0, behavioralFindingsRemaining=0, behavioralEvidenceMissing=0, behavioralEvidenceStale=0", failure);
Contains("apiModel=source-scan", failure);
Contains("[completion] INCOMPLETE", failure);
Equal(Convert.ToInt32(Enum.Parse(exitType, "ValidationFailed")), failureExit, "failure exit");

var (reviewed, _) = Render(gates: true, arrange: (_, summary, _) =>
{
    Set(summary, "BehaviorReviewRequired", true);
    Set(summary, "ExamplesInScope", 4);
    Set(summary, "ExamplesReviewed", 4);
    Set(summary, "ExamplesBehaviorVerified", 3);
    Set(summary, "ExamplesSourceReviewedOnly", 1);
    Set(summary, "ExamplesUnreviewed", 0);
    Set(summary, "BehavioralFindingsRemaining", 0);
    Set(summary, "BehavioralEvidenceMissing", 0);
    Set(summary, "BehavioralEvidenceStale", 0);
});
Contains("behaviorReviewRequired=true, examplesInScope=4, examplesReviewed=4, examplesBehaviorVerified=3, "
    + "examplesSourceReviewedOnly=1, examplesUnreviewed=0, behavioralFindingsRemaining=0, behavioralEvidenceMissing=0, behavioralEvidenceStale=0", reviewed);

var (json, jsonExit) = Render(json: true, exitName: "ValidationFailed", arrange: (_, _, report) =>
    AddDiagnostic(report, "Errors", "TEST_ERROR", "docs/widget.md", null, "Invalid example.", "Demo.Widget", null));
using var document = JsonDocument.Parse(json);
var root = document.RootElement;
Equal("failed", root.GetProperty("status").GetString(), "JSON status");
var summary = root.GetProperty("summary");
Equal("incomplete", summary.GetProperty("completionState").GetString(), "JSON completion");
Equal(1, summary.GetProperty("remainingDiagnosticsByCode").GetProperty("TEST_ERROR").GetInt32(), "JSON diagnostics");
var diagnostic = root.GetProperty("errors")[0];
Equal("docs/widget.md", diagnostic.GetProperty("path").GetString(), "JSON diagnostic path");
Equal("Demo.Widget", diagnostic.GetProperty("uid").GetString(), "JSON diagnostic UID");
Equal(false, diagnostic.TryGetProperty("symbol", out _), "JSON omits null fields");
Equal(failureExit, jsonExit, "JSON failure exit");
VerifyPhaseReporting();
Console.WriteLine("DocFX CLI reporting unit tests passed.");

void VerifyPhaseReporting()
{
    var reporter = app.GetType("DocfxCliReport", throwOnError: true)!;
    foreach (var jsonMode in new[] { false, true })
    {
        var report = Activator.CreateInstance(reportType)!;
        using var output = new StringWriter(CultureInfo.InvariantCulture) { NewLine = "\n" };
        var original = Console.Out;
        try
        {
            Console.SetOut(output);
            InvokePhase("WritePhase", [report, "config", TimeSpan.FromMilliseconds(1234), null]);
            InvokePhase("WritePhase", [report, "discovery", TimeSpan.FromMilliseconds(1278), "2 projects"]);
            InvokePhase("WriteSkippedPhase", [report, "build", "disabled"]);
            InvokePhase("WritePhaseStart", ["samples", 2, 5]);
        }
        finally
        {
            Console.SetOut(original);
        }

        const string expectedProgress = "  [phase] config: 1.23s\n  [phase] discovery: 1.28s 2 projects\n"
            + "  [phase] build: skipped (disabled)\n  [phase] samples: 5 sample(s), 2 worker(s)\n";
        Equal(jsonMode ? "" : expectedProgress, output.ToString(), $"phase output with JSON={jsonMode}");
        var summary = reportType.GetProperty("Summary")!.GetValue(report)!;
        var phases = ((IEnumerable)summary.GetType().GetProperty("Phases")!.GetValue(summary)!).Cast<object>().ToArray();
        Equal(3, phases.Length, "completed and skipped phases only");
        AssertPhase(phases[0], "config", 1.23, null);
        AssertPhase(phases[1], "discovery", 1.28, "2 projects");
        AssertPhase(phases[2], "build", 0, "disabled");

        void InvokePhase(string name, object?[] arguments)
        {
            var method = reporter.GetMethod(name, BindingFlags.Static | BindingFlags.Public)!;
            method.Invoke(null, [jsonMode, .. arguments]);
        }
    }
}

static void AssertPhase(object phase, string name, double seconds, string? detail)
{
    var type = phase.GetType();
    Equal(name, (string?)type.GetProperty("Name")!.GetValue(phase), "phase name");
    Equal(seconds, (double)type.GetProperty("Seconds")!.GetValue(phase)!, name + " seconds");
    Equal(detail, (string?)type.GetProperty("Detail")!.GetValue(phase), name + " detail");
}

(string Output, int ExitCode) Render(bool gates = false, bool json = false, string exitName = "Success",
    Action<object, object, object>? arrange = null)
{
    var options = Activator.CreateInstance(optionType)!;
    var report = Activator.CreateInstance(reportType)!;
    var summary = reportType.GetProperty("Summary")!.GetValue(report)!;
    Set(options, "Json", json);
    Set(options, "BuildApiModel", gates);
    Set(options, "ValidateSamples", gates);
    Set(options, "VerifyDocfxBuild", gates);
    arrange?.Invoke(options, summary, report);
    using var output = new StringWriter(CultureInfo.InvariantCulture) { NewLine = "\n" };
    var original = Console.Out;
    try
    {
        Console.SetOut(output);
        var runnerType = app.GetType("DocfxProcessRunner", throwOnError: true)!;
        var runner = runnerType.GetMethod("ForOptions", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!
            .Invoke(null, [options, TimeSpan.FromMinutes(30)])!;
        var exit = (int)emit.Invoke(null, [options, report, runner, Enum.Parse(exitType, exitName), "reporting fixture"])!;
        return (output.ToString(), exit);
    }
    finally
    {
        Console.SetOut(original);
    }
}

void AddDiagnostic(object report, string list, string code, string? path, string? ns, string message, string? uid, string? symbol)
{
    var diagnostics = (IList)reportType.GetProperty(list)!.GetValue(report)!;
    diagnostics.Add(Activator.CreateInstance(diagnosticType, [code, path, ns, message, uid, symbol]));
}

static void Set(object subject, string name, object value) =>
    subject.GetType().GetProperty(name)!.SetValue(subject, value);

static void Equal<T>(T expected, T actual, string context)
{
    if (!EqualityComparer<T>.Default.Equals(expected, actual))
    {
        throw new InvalidOperationException($"{context}: expected {expected}, got {actual}");
    }
}

static void Contains(string expected, string actual)
{
    if (!actual.Contains(expected, StringComparison.Ordinal))
    {
        throw new InvalidOperationException($"Expected output containing {expected}:\n{actual}");
    }
}
