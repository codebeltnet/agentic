#!/usr/bin/env dotnet
#:property TargetFramework=net10.0
#:property Nullable=enable
#:property LangVersion=latest
#:property PublishAot=false

using System.Collections;
using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
CultureInfo.CurrentUICulture = CultureInfo.InvariantCulture;

var app = Assembly.LoadFrom(Path.GetFullPath(args[0]));
var host = new DocfxTestHost(app);

host.RunSuite("ReportModels", ReportModelsTests.Run);
host.RunSuite("CliOptions", CliOptionsTests.Run);
host.RunSuite("CompletionAndAssessmentQueue", CompletionAndAssessmentQueueTests.Run);
host.RunSuite("MarkdownParsing", MarkdownParsingTests.Run);
host.RunSuite("ApiNamingAndYaml", ApiNamingAndYamlTests.Run);
host.RunSuite("DocfxConfigLayout", DocfxConfigLayoutTests.Run);
host.RunSuite("NamespaceAndXrefValidation", NamespaceAndXrefValidationTests.Run);
host.RunSuite("ExampleQualityValidation", ExampleQualityValidationTests.Run);
host.RunSuite("BehavioralEvidence", BehavioralEvidenceTests.Run);
host.RunSuite("BehavioralInventory", BehavioralInventoryTests.Run);
host.RunSuite("BehavioralLedger", BehavioralLedgerTests.Run);

Console.WriteLine($"DocFX unit tests passed ({host.Assertions} assertions across {host.Suites} suite(s)).");
return 0;

internal sealed class DocfxTestHost(Assembly assembly)
{
    public Assembly Assembly { get; } = assembly;
    public int Assertions { get; private set; }
    public int Suites { get; private set; }

    public void RunSuite(string name, Action<DocfxTestHost> action)
    {
        try
        {
            action(this);
            Suites++;
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"Suite '{name}' failed: {ex.Message}", ex);
        }
    }

    public Type Type(string fullName) => Assembly.GetType(fullName, throwOnError: true)!;

    public Type NestedType(string parentFullName, string nestedName) =>
        Type(parentFullName).GetNestedType(nestedName, BindingFlags.Public | BindingFlags.NonPublic)
        ?? throw new InvalidOperationException($"Nested type '{parentFullName}+{nestedName}' not found.");

    public object New(string fullName, params object?[] args) =>
        Activator.CreateInstance(Type(fullName), BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, args, null)
        ?? throw new InvalidOperationException($"Failed to instantiate '{fullName}'.");

    public object New(Type type, params object?[] args) =>
        Activator.CreateInstance(type, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, args, null)
        ?? throw new InvalidOperationException($"Failed to instantiate '{type.FullName}'.");

    public object? InvokeStatic(Type type, string methodName, params object?[] args)
    {
        var candidates = type.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
            .Where(m => m.Name == methodName && m.GetParameters().Length == args.Length)
            .ToArray();
        if (candidates.Length != 1)
        {
            throw new InvalidOperationException($"Expected 1 overload for {type.FullName}.{methodName} with {args.Length} arg(s), found {candidates.Length}.");
        }
        try
        {
            return candidates[0].Invoke(null, args);
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            throw ex.InnerException;
        }
    }

    public object? InvokeStatic(Type type, string methodName, Type[] parameterTypes, object?[] args)
    {
        var method = type.GetMethod(methodName, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic, null, parameterTypes, null)
            ?? throw new InvalidOperationException($"Method {type.FullName}.{methodName}({string.Join(", ", parameterTypes.Select(t => t.Name))}) not found.");
        try
        {
            return method.Invoke(null, args);
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            throw ex.InnerException;
        }
    }

    public T Get<T>(object target, string propertyName)
    {
        var prop = target.GetType().GetProperty(propertyName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException($"Property '{propertyName}' not found on {target.GetType().FullName}.");
        return (T)prop.GetValue(target)!;
    }

    public object? GetObj(object target, string propertyName)
    {
        var prop = target.GetType().GetProperty(propertyName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException($"Property '{propertyName}' not found on {target.GetType().FullName}.");
        return prop.GetValue(target);
    }

    public void Set(object target, string propertyName, object? value)
    {
        var prop = target.GetType().GetProperty(propertyName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException($"Property '{propertyName}' not found on {target.GetType().FullName}.");
        prop.SetValue(target, value);
    }

    public void Equal<T>(T expected, T actual, string context)
    {
        Assertions++;
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
        {
            throw new InvalidOperationException($"{context}: expected '{expected}', got '{actual}'.");
        }
    }

    public void True(bool condition, string context)
    {
        Assertions++;
        if (!condition)
        {
            throw new InvalidOperationException($"{context}: expected true, got false.");
        }
    }

    public void False(bool condition, string context)
    {
        Assertions++;
        if (condition)
        {
            throw new InvalidOperationException($"{context}: expected false, got true.");
        }
    }

    public void Contains(string expected, string actual, string context)
    {
        Assertions++;
        if (!actual.Contains(expected, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"{context}: expected '{expected}' in:\n{actual}");
        }
    }

    public string CaptureConsoleOut(Action action)
    {
        using var writer = new StringWriter(CultureInfo.InvariantCulture) { NewLine = "\n" };
        var original = Console.Out;
        try
        {
            Console.SetOut(writer);
            action();
            return writer.ToString();
        }
        finally
        {
            Console.SetOut(original);
        }
    }
}

internal static class ReportModelsTests
{
    public static void Run(DocfxTestHost h)
    {
        // Characterize default values and JSON serialization contract of every report DTO.
        var jsonOptions = new JsonSerializerOptions
        {
            WriteIndented = false,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        };

        var targetConsumer = h.New("TargetConsumerApiReport");
        h.Equal(string.Empty, h.Get<string>(targetConsumer, "Uid"), "TargetConsumerApiReport.Uid default");
        h.Equal(string.Empty, h.Get<string>(targetConsumer, "DisplayName"), "TargetConsumerApiReport.DisplayName default");
        h.Equal(0, ((IList)h.GetObj(targetConsumer, "Candidates")!).Count, "TargetConsumerApiReport.Candidates default");

        var candidate = h.New("ConsumerApiCandidateReport");
        h.Equal(string.Empty, h.Get<string>(candidate, "MethodIdentity"), "ConsumerApiCandidateReport.MethodIdentity default");
        h.Equal(string.Empty, h.Get<string>(candidate, "DeclaringType"), "ConsumerApiCandidateReport.DeclaringType default");
        h.Equal(string.Empty, h.Get<string>(candidate, "Namespace"), "ConsumerApiCandidateReport.Namespace default");
        h.Equal(string.Empty, h.Get<string>(candidate, "MethodName"), "ConsumerApiCandidateReport.MethodName default");
        h.Equal(string.Empty, h.Get<string>(candidate, "OwningPackage"), "ConsumerApiCandidateReport.OwningPackage default");
        h.Equal(string.Empty, h.Get<string>(candidate, "OwningProject"), "ConsumerApiCandidateReport.OwningProject default");
        h.Equal(string.Empty, h.Get<string>(candidate, "SourceLocation"), "ConsumerApiCandidateReport.SourceLocation default");
        h.Equal(string.Empty, h.Get<string>(candidate, "RelationshipScope"), "ConsumerApiCandidateReport.RelationshipScope default");
        h.Equal(string.Empty, h.Get<string>(candidate, "RelationshipKind"), "ConsumerApiCandidateReport.RelationshipKind default");
        h.Equal(string.Empty, h.Get<string>(candidate, "Evidence"), "ConsumerApiCandidateReport.Evidence default");
        h.Set(candidate, "MethodIdentity", "Demo.Extensions.AddWidget()");
        h.Set(candidate, "IndirectUsageEligible", true);
        ((IList)h.GetObj(targetConsumer, "Candidates")!).Add(candidate);

        var skipMarker = h.New("SkipMarkerReport");
        h.Equal("SAMPLE_COMPILE_FAILED", h.Get<string>(skipMarker, "DiagnosticCode"), "SkipMarkerReport.DiagnosticCode default");
        h.Equal(string.Empty, h.Get<string>(skipMarker, "FilePath"), "SkipMarkerReport.FilePath default");
        h.Equal(string.Empty, h.Get<string>(skipMarker, "MarkerText"), "SkipMarkerReport.MarkerText default");
        h.Equal(string.Empty, h.Get<string>(skipMarker, "Reason"), "SkipMarkerReport.Reason default");

        var scopeReport = h.New("ScopeReport");
        h.Equal("full", h.Get<string>(scopeReport, "Mode"), "ScopeReport.Mode default");
        h.Equal(0, ((IList)h.GetObj(scopeReport, "MetadataGroups")!).Count, "ScopeReport.MetadataGroups default");
        h.Equal(0, ((IList)h.GetObj(scopeReport, "SelectedProjects")!).Count, "ScopeReport.SelectedProjects default");
        h.Equal(0, ((IList)h.GetObj(scopeReport, "SkippedProjects")!).Count, "ScopeReport.SkippedProjects default");
        h.Equal(0, ((IList)h.GetObj(scopeReport, "Packets")!).Count, "ScopeReport.Packets default");
        h.Equal(0, ((IList)h.GetObj(scopeReport, "SkippedFamilies")!).Count, "ScopeReport.SkippedFamilies default");

        var sharedScope = h.New("SharedValidationScopeReport");
        h.Equal("repository", h.Get<string>(sharedScope, "ApiDiscovery"), "SharedValidationScopeReport.ApiDiscovery default");
        h.Equal("none", h.Get<string>(sharedScope, "DependencyBuild"), "SharedValidationScopeReport.DependencyBuild default");
        h.Equal("markdown-xref-only", h.Get<string>(sharedScope, "DocfxCrossReferenceValidation"), "SharedValidationScopeReport.DocfxCrossReferenceValidation default");
        h.Equal("none", h.Get<string>(sharedScope, "SampleCompilation"), "SharedValidationScopeReport.SampleCompilation default");
        h.Equal("none", h.Get<string>(sharedScope, "BehavioralReview"), "SharedValidationScopeReport.BehavioralReview default");

        var metaGroup = h.New("MetadataGroupReport");
        h.Equal(string.Empty, h.Get<string>(metaGroup, "Id"), "MetadataGroupReport.Id default");
        h.Equal(string.Empty, h.Get<string>(metaGroup, "Dest"), "MetadataGroupReport.Dest default");
        h.Equal(0, ((IList)h.GetObj(metaGroup, "Projects")!).Count, "MetadataGroupReport.Projects default");

        var skippedProj = h.New("SkippedProjectReport");
        h.Equal(string.Empty, h.Get<string>(skippedProj, "Project"), "SkippedProjectReport.Project default");
        h.Equal(string.Empty, h.Get<string>(skippedProj, "Reason"), "SkippedProjectReport.Reason default");
        h.Equal(0, ((IList)h.GetObj(skippedProj, "ConflictingPaths")!).Count, "SkippedProjectReport.ConflictingPaths default");

        var packet = h.New("PacketReport");
        h.Equal(string.Empty, h.Get<string>(packet, "Project"), "PacketReport.Project default");
        h.Equal(string.Empty, h.Get<string>(packet, "AssemblyName"), "PacketReport.AssemblyName default");
        h.Equal(0, ((IList)h.GetObj(packet, "MetadataGroups")!).Count, "PacketReport.MetadataGroups default");
        h.Equal(0, ((IList)h.GetObj(packet, "Namespaces")!).Count, "PacketReport.Namespaces default");
        h.Equal(0, ((IList)h.GetObj(packet, "SharedNamespaces")!).Count, "PacketReport.SharedNamespaces default");
        h.Equal(0, ((IList)h.GetObj(packet, "OverwritePaths")!).Count, "PacketReport.OverwritePaths default");
        h.Equal(0, ((IList)h.GetObj(packet, "ReviewPaths")!).Count, "PacketReport.ReviewPaths default");
        h.Equal(0, ((IList)h.GetObj(packet, "DirtyRelatedPaths")!).Count, "PacketReport.DirtyRelatedPaths default");
        h.Equal(0, ((IDictionary)h.GetObj(packet, "DiagnosticCounts")!).Count, "PacketReport.DiagnosticCounts default");

        var gitState = h.New("GitStateReport");
        h.Equal(0, ((IList)h.GetObj(gitState, "Staged")!).Count, "GitStateReport.Staged default");
        h.Equal(0, ((IList)h.GetObj(gitState, "Unstaged")!).Count, "GitStateReport.Unstaged default");
        h.Equal(0, ((IList)h.GetObj(gitState, "Renamed")!).Count, "GitStateReport.Renamed default");
        h.Equal(0, ((IList)h.GetObj(gitState, "Deleted")!).Count, "GitStateReport.Deleted default");
        h.Equal(0, ((IList)h.GetObj(gitState, "Untracked")!).Count, "GitStateReport.Untracked default");

        var skippedFamily = h.New("SkippedFamilyReport");
        h.Equal(string.Empty, h.Get<string>(skippedFamily, "FamilyId"), "SkippedFamilyReport.FamilyId default");
        h.Equal(string.Empty, h.Get<string>(skippedFamily, "NamespaceUid"), "SkippedFamilyReport.NamespaceUid default");
        h.Equal(string.Empty, h.Get<string>(skippedFamily, "AnchorUid"), "SkippedFamilyReport.AnchorUid default");
        h.Equal(0, ((IList)h.GetObj(skippedFamily, "CoveredUids")!).Count, "SkippedFamilyReport.CoveredUids default");
        h.Equal(string.Empty, h.Get<string>(skippedFamily, "Rationale"), "SkippedFamilyReport.Rationale default");

        // Verify full JSON round-trip shape through Report
        var report = h.New("Report");
        h.Set(scopeReport, "SharedValidation", sharedScope);
        h.Set(scopeReport, "Dirty", gitState);
        ((IList)h.GetObj(scopeReport, "MetadataGroups")!).Add(metaGroup);
        ((IList)h.GetObj(scopeReport, "SkippedProjects")!).Add(skippedProj);
        ((IList)h.GetObj(scopeReport, "Packets")!).Add(packet);
        ((IList)h.GetObj(scopeReport, "SkippedFamilies")!).Add(skippedFamily);
        h.Set(report, "Scope", scopeReport);
        ((IList)h.GetObj(report, "SkipMarkers")!).Add(skipMarker);
        var consumerList = Activator.CreateInstance(typeof(List<>).MakeGenericType(targetConsumer.GetType()))!;
        ((IList)consumerList).Add(targetConsumer);
        h.Set(report, "ConsumerApiCandidates", consumerList);

        var json = JsonSerializer.Serialize(report, report.GetType(), jsonOptions);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        h.Equal("full", root.GetProperty("scope").GetProperty("mode").GetString(), "serialized scope.mode");
        h.Equal("repository", root.GetProperty("scope").GetProperty("sharedValidation").GetProperty("apiDiscovery").GetString(), "serialized sharedValidation");
        h.Equal("SAMPLE_COMPILE_FAILED", root.GetProperty("skipMarkers")[0].GetProperty("diagnosticCode").GetString(), "serialized skipMarkers");
        h.Equal("Demo.Extensions.AddWidget()", root.GetProperty("consumerApiCandidates")[0].GetProperty("candidates")[0].GetProperty("methodIdentity").GetString(), "serialized consumerApiCandidates");
    }
}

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
                exit = (int)h.InvokeStatic(validatorType, "Emit", opts, report, Enum.Parse(exitCodeType, exitName), "unit")!;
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

internal static class MarkdownParsingTests
{
    public static void Run(DocfxTestHost h)
    {
        var t = h.Type("DocfxMarkdownParser");

        // 1. ExtractFences (file & text)
        var tempDir = Path.Combine(Path.GetTempPath(), "docfx-unit-md-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var mdPath = Path.Combine(tempDir, "sample.md");
            var mdContent = "Intro\r\n```bash\necho hi\n```\r```csharp\nConsole.WriteLine(1);\n```\n```cs\nvar x = 2;\n";
            File.WriteAllText(mdPath, mdContent);
            var fencesFromFile = (IList)h.InvokeStatic(t, "ExtractFences", [typeof(string)], [mdPath])!;
            h.Equal(2, fencesFromFile.Count, "fences from file");
            h.Equal(1, h.Get<int>(fencesFromFile[0]!, "FenceIndex"), "fence 1 index");
            h.Equal(5, h.Get<int>(fencesFromFile[0]!, "StartLine"), "fence 1 start line");
            h.Contains("Console.WriteLine(1);", h.Get<string>(fencesFromFile[0]!, "Code"), "fence 1 code");
            h.Equal(2, h.Get<int>(fencesFromFile[1]!, "FenceIndex"), "unclosed cs fence extracted");

            var missingFences = (IList)h.InvokeStatic(t, "ExtractFences", [typeof(string)], [Path.Combine(tempDir, "missing.md")])!;
            h.Equal(0, missingFences.Count, "missing file returns empty fences");

            var fencesFromText = (IList)h.InvokeStatic(t, "ExtractFences", [typeof(string), typeof(string)], ["mem.md", mdContent])!;
            h.Equal(2, fencesFromText.Count, "fences from text");

            // 2. ExtractOverwriteSections (file & text) + IsMappedToExample + GetLineNumberForIndex
            var owContent = "---\nuid: \n---\nIgnored\n---\nuid: Demo.A\nexample: *content\n---\nBody A\n---\nuid: Demo.B\nexample: [*content]\n---\nBody B\n---\nuid: Demo.C\nexample:\n  - *content\n---\nBody C\n---\nuid: Demo.D\nexample:\n  - other\nsummary: *content\n---";
            var owPath = Path.Combine(tempDir, "ow.md");
            File.WriteAllText(owPath, owContent);
            var owFromFile = (IList)h.InvokeStatic(t, "ExtractOverwriteSections", [typeof(string)], [owPath])!;
            h.Equal(4, owFromFile.Count, "4 valid overwrite sections");
            h.Equal(owPath, h.Get<string>(owFromFile[0]!, "File"), "OverwriteSection.File");
            h.Equal("Demo.A", h.Get<string>(owFromFile[0]!, "Uid"), "OverwriteSection.Uid");
            h.True(h.Get<int>(owFromFile[0]!, "BodyStartLine") > 0, "OverwriteSection.BodyStartLine");
            h.True(h.Get<bool>(owFromFile[0]!, "MappedToExample"), "Form A inline");
            h.True(h.Get<bool>(owFromFile[1]!, "MappedToExample"), "Form A flow sequence");
            h.True(h.Get<bool>(owFromFile[2]!, "MappedToExample"), "Form B block sequence");
            h.False(h.Get<bool>(owFromFile[3]!, "MappedToExample"), "summary-only not mapped to example");
            h.Equal(string.Empty, h.Get<string>(owFromFile[3]!, "Body"), "trailing empty body");

            var missingOw = (IList)h.InvokeStatic(t, "ExtractOverwriteSections", [typeof(string)], [Path.Combine(tempDir, "missing.md")])!;
            h.Equal(0, missingOw.Count, "missing file returns empty overwrite sections");

            var emptyOw = (IList)h.InvokeStatic(t, "ExtractOverwriteSections", [typeof(string), typeof(string)], ["empty.md", ""])!;
            h.Equal(0, emptyOw.Count, "empty text returns empty overwrite sections");

            // Trailing section with trailing newline only (bodyStart == bodyEnd)
            var trailingNlOw = (IList)h.InvokeStatic(t, "ExtractOverwriteSections", [typeof(string), typeof(string)], ["nl.md", "---\nuid: Demo.E\n---\n"])!;
            h.Equal(1, trailingNlOw.Count, "trailing newline overwrite section");
            h.Equal(string.Empty, h.Get<string>(trailingNlOw[0]!, "Body"), "trailing newline empty body");

            // GetLineNumberForIndex edge cases
            h.Equal(1, (int)h.InvokeStatic(t, "GetLineNumberForIndex", "a\nb", 0)!, "index 0 -> line 1");
            h.Equal(1, (int)h.InvokeStatic(t, "GetLineNumberForIndex", "a\nb", -5)!, "negative index -> line 1");
            h.Equal(2, (int)h.InvokeStatic(t, "GetLineNumberForIndex", "a\nb", 2)!, "after newline -> line 2");
            h.Equal(2, (int)h.InvokeStatic(t, "GetLineNumberForIndex", "a\nb", 100)!, "index past length -> clamped");

            // 3. TryFindRedundantExampleHeading + IsExampleHeading + ScanMarkdownLines
            var tryFindHeading = t.GetMethod("TryFindRedundantExampleHeading", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)!;
            (bool Found, int Offset, string Heading) FindHeading(string body)
            {
                var a = new object?[] { body, 0, string.Empty };
                var ok = (bool)tryFindHeading.Invoke(null, a)!;
                return (ok, (int)a[1]!, (string)a[2]!);
            }

            h.False(FindHeading("   ").Found, "whitespace body has no heading");
            var complexNoHeading = string.Join('\n',
                "Lead text with `## Example` inline code and <!-- ## Example --> comment.",
                "<!-- multi-line",
                "## Example",
                "end --> after comment",
                "\t## Example",
                "    ## Examples",
                "```csharp",
                "```not-closing",
                "~~~",
                "## Example",
                "```",
                "- list item",
                "  ~~~",
                "  ## Example",
                "dedent closes list fence",
                "Normal line");
            h.False(FindHeading(complexNoHeading).Found, "ignored headings inside code/comments/lists");

            // Also cover tab-indented nested list and fence closing by shorter marker (not closing) then closing
            var complexWithHeading = "  - item\n\t- nested\n\n    ````\n    ```\n    ````\n## Examples: ##\n";
            var foundHeading = FindHeading(complexWithHeading);
            h.True(foundHeading.Found, "real heading detected");
            h.Equal("## Examples: ##", foundHeading.Heading, "heading text");
            h.Equal(6, foundHeading.Offset, "heading line offset");

            // 4. SplitFrontMatter + ReadYamlScalar
            var splitNoFm = ((string FrontMatter, string Body))h.InvokeStatic(t, "SplitFrontMatter", "plain text")!;
            h.Equal(string.Empty, splitNoFm.FrontMatter, "no front matter");
            h.Equal("plain text", splitNoFm.Body, "plain body");

            var splitUnclosed = ((string FrontMatter, string Body))h.InvokeStatic(t, "SplitFrontMatter", "---\nuid: Demo.A\nbody")!;
            h.Equal(string.Empty, splitUnclosed.FrontMatter, "unclosed front matter");

            var splitClosed = ((string FrontMatter, string Body))h.InvokeStatic(t, "SplitFrontMatter", "---\r\nuid: Demo.A\r\n---\r\nHello")!;
            h.Equal("uid: Demo.A", splitClosed.FrontMatter, "closed front matter");
            h.Equal("Hello", splitClosed.Body, "closed body");

            var splitAtEof = ((string FrontMatter, string Body))h.InvokeStatic(t, "SplitFrontMatter", "---\nuid: Demo.A\n---")!;
            h.Equal("uid: Demo.A", splitAtEof.FrontMatter, "eof front matter");
            h.Equal(string.Empty, splitAtEof.Body, "eof empty body");

            h.Equal("Demo.A", (string?)h.InvokeStatic(t, "ReadYamlScalar", "uid: Demo.A\nempty:", "uid"), "ReadYamlScalar present");
            h.Equal((string?)null, (string?)h.InvokeStatic(t, "ReadYamlScalar", "uid: Demo.A\nempty:", "empty"), "ReadYamlScalar empty");
            h.Equal((string?)null, (string?)h.InvokeStatic(t, "ReadYamlScalar", "uid: Demo.A", "missing"), "ReadYamlScalar missing");

            // 5. ExtractCSharpCodeBlocks + ExtractExampleSection + StripCSharpFences
            h.Equal(0, ((IList)h.InvokeStatic(t, "ExtractCSharpCodeBlocks", "")!).Count, "empty code blocks");
            var blocks = (List<string>)h.InvokeStatic(t, "ExtractCSharpCodeBlocks", "```csharp\nvar a = 1;\n```\r\n```cs\nvar b = 2;\n```")!;
            h.Equal(2, blocks.Count, "2 C# blocks");

            h.Equal(string.Empty, (string)h.InvokeStatic(t, "ExtractExampleSection", "## Remarks\nNone")!, "no example section");
            h.Contains("var a = 1;", (string)h.InvokeStatic(t, "ExtractExampleSection", "## Example\nvar a = 1;")!, "example to EOF");
            var bounded = (string)h.InvokeStatic(t, "ExtractExampleSection", "### Examples\nbody\n## See Also\nother")!;
            h.Contains("body", bounded, "bounded example body");
            h.False(bounded.Contains("See Also"), "bounded stops at next heading");

            var stripped = (string)h.InvokeStatic(t, "StripCSharpFences",
                "Keep prose\n```csharp\nvar x = 1;\n```\n```\nkeep plain\n```\n~~~cs\nx\nvar y = 2;\nnotclose\n~~~\n```bash\necho 1\n```")!;
            h.Contains("Keep prose", stripped, "keeps prose");
            h.Contains("keep plain", stripped, "keeps bare fence");
            h.Contains("echo 1", stripped, "keeps bash fence");
            h.False(stripped.Contains("var x = 1;"), "strips csharp fence");
            h.False(stripped.Contains("var y = 2;"), "strips tilde cs fence");

            // 6. ValidateSampleStructure + IsProgramCsExample
            h.Equal((string?)null, (string?)h.InvokeStatic(t, "ValidateSampleStructure", "\n// intro\n#pragma warning disable\n// Program.cs\nConsole.WriteLine(1);"), "Program.cs valid");
            h.Equal((string?)null, (string?)h.InvokeStatic(t, "ValidateSampleStructure", "namespace Demo;\npublic class Sample { }"), "namespace + class valid");
            h.Contains("top-level statements", (string)h.InvokeStatic(t, "ValidateSampleStructure", "Console.WriteLine(1);")!, "missing both");
            h.Contains("missing a namespace", (string)h.InvokeStatic(t, "ValidateSampleStructure", "public class Sample { }")!, "missing namespace");
            h.Contains("no class, struct, or record", (string)h.InvokeStatic(t, "ValidateSampleStructure", "namespace Demo;")!, "missing type");

            // 7. FindSkip + IsInsufficientSkipReason + NormalizeSkipReason
            var noSkip = h.InvokeStatic(t, "FindSkip", "var x = 1;")!;
            h.False(h.Get<bool>(noSkip, "Found"), "no skip marker");

            var skipDash = h.InvokeStatic(t, "FindSkip", "// dotnet-docfx-digest:skip-compile - requires external GPU")!;
            h.True(h.Get<bool>(skipDash, "Found"), "skip marker found");
            h.Equal("requires external GPU", h.Get<string>(skipDash, "Reason"), "skip dash stripped");
            h.Equal(1, h.Get<int>(skipDash, "LineOffset"), "skip line offset");

            var skipNoDash = h.InvokeStatic(t, "FindSkip", "\n// dotnet-docfx-digest:skip-compile requires kernel driver")!;
            h.Equal("requires kernel driver", h.Get<string>(skipNoDash, "Reason"), "skip without dash");
            h.Equal(2, h.Get<int>(skipNoDash, "LineOffset"), "skip line offset 2");

            string[] insufficientReasons =
            [
                "Full example demonstrates middleware",
                "Requires external NuGet package",
                "Package dependency needed",
                "Needs transitive assembly",
                "Sample worker does not include this",
                "Missing assembly reference",
                "Needs referenced assembly",
                "Worker does not include that assembly",
                "Public signature includes third-party type",
                "Uses base class from a transitive assembly"
            ];
            foreach (var reason in insufficientReasons)
            {
                h.True((bool)h.InvokeStatic(t, "IsInsufficientSkipReason", reason)!, "insufficient: " + reason);
            }
            h.False((bool)h.InvokeStatic(t, "IsInsufficientSkipReason", "Requires live hardware HSM device")!, "legitimate skip reason");
            h.Equal("a b c", (string)h.InvokeStatic(t, "NormalizeSkipReason", "  a\t\n  b   c ")!, "NormalizeSkipReason");
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }
}

internal static class ApiNamingAndYamlTests
{
    public static void Run(DocfxTestHost h)
    {
        var t = h.Type("DocfxApiNaming");

        // 1. IsExampleRequiredKind + IsExampleRequiredSourceKind
        h.False((bool)h.InvokeStatic(t, "IsExampleRequiredKind", "Interface", "public interface IFoo")!, "interface yaml");
        h.False((bool)h.InvokeStatic(t, "IsExampleRequiredKind", "Class", "public static class Foo")!, "static yaml");
        h.False((bool)h.InvokeStatic(t, "IsExampleRequiredKind", "Class", "public abstract class Foo")!, "abstract yaml");
        h.True((bool)h.InvokeStatic(t, "IsExampleRequiredKind", "Class", "public sealed class Foo")!, "concrete class yaml");

        h.False((bool)h.InvokeStatic(t, "IsExampleRequiredSourceKind", "interface", "public")!, "interface source");
        h.False((bool)h.InvokeStatic(t, "IsExampleRequiredSourceKind", "class", "public static")!, "static source");
        h.False((bool)h.InvokeStatic(t, "IsExampleRequiredSourceKind", "class", "public abstract")!, "abstract source");
        h.True((bool)h.InvokeStatic(t, "IsExampleRequiredSourceKind", "class", "public sealed")!, "concrete source");

        // 2. TryParseExtensionSignature + ComposeMethodDisplayName + NormalizeGenericArgumentList + SplitTopLevelCommaSeparated
        var tryExt = t.GetMethod("TryParseExtensionSignature", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)!;
        (bool Ok, string Ext, string Name, string Display) ParseExt(string syntax)
        {
            var a = new object?[] { syntax, string.Empty, string.Empty, string.Empty };
            var ok = (bool)tryExt.Invoke(null, a)!;
            return (ok, (string)a[1]!, (string)a[2]!, (string)a[3]!);
        }

        h.False(ParseExt("internal static void Helper(this string s)").Ok, "non-public rejected");
        h.False(ParseExt("public static void Helper(string s)").Ok, "missing this rejected");
        var ext1 = ParseExt("public static string Format<T, U>([NotNull] this global::System.Collections.Generic.IDictionary<string, int?>?[] map, int x)");
        h.True(ext1.Ok, "complex extension parsed");
        h.Equal("Format", ext1.Name, "extension method name");
        h.Equal("Format<T, U>", ext1.Display, "extension display name");
        h.Equal("IDictionary<String, Int32?>?[]", ext1.Ext, "simplified extended type");

        var ext2 = ParseExt("public static void Touch(this int value)");
        h.True(ext2.Ok, "simple extension parsed");
        h.Equal("Touch", ext2.Display, "non-generic display name");
        h.Equal("Int32", ext2.Ext, "int -> Int32");

        h.Equal("", (string)h.InvokeStatic(t, "NormalizeGenericArgumentList", "  ")!, "empty generic list");
        h.Equal("T", (string)h.InvokeStatic(t, "NormalizeGenericArgumentList", "T")!, "unbracketed generic");
        h.Equal("T>", (string)h.InvokeStatic(t, "NormalizeGenericArgumentList", "T>")!, "missing open angle");
        h.Equal("<T", (string)h.InvokeStatic(t, "NormalizeGenericArgumentList", "<T")!, "missing close angle");
        h.Equal("", (string)h.InvokeStatic(t, "NormalizeGenericArgumentList", "<   >")!, "whitespace inside <>");
        h.Equal("", (string)h.InvokeStatic(t, "NormalizeGenericArgumentList", "< , >")!, "empty parts inside <>");
        h.Equal("<Dictionary<string, int>, T>", (string)h.InvokeStatic(t, "NormalizeGenericArgumentList", "< Dictionary<string, int> , T >")!, "nested generic args");

        // 3. SimplifyTypeReference + SimplifyTypeName (all 18 C# keyword aliases + modifiers + malformed generic)
        h.Equal("Foo<Bar", (string)h.InvokeStatic(t, "SimplifyTypeReference", "in Demo.Foo<Bar")!, "unclosed generic falls back");
        h.Equal("List", (string)h.InvokeStatic(t, "SimplifyTypeReference", "ref System.Collections.Generic.List`1")!, "backtick arity stripped");
        var aliasMap = new Dictionary<string, string>
        {
            ["bool"] = "Boolean", ["byte"] = "Byte", ["sbyte"] = "SByte",
            ["short"] = "Int16", ["ushort"] = "UInt16", ["int"] = "Int32", ["uint"] = "UInt32",
            ["long"] = "Int64", ["ulong"] = "UInt64", ["nint"] = "IntPtr", ["nuint"] = "UIntPtr",
            ["char"] = "Char", ["string"] = "String", ["object"] = "Object", ["decimal"] = "Decimal",
            ["float"] = "Single", ["double"] = "Double", ["void"] = "Void", ["CustomType"] = "CustomType"
        };
        foreach (var kv in aliasMap)
        {
            h.Equal(kv.Value, (string)h.InvokeStatic(t, "SimplifyTypeName", kv.Key)!, "alias " + kv.Key);
        }

        // 4. UID helpers
        h.Equal("Widget", (string)h.InvokeStatic(t, "SimpleNameFromUid", "Demo.Core.Widget`2")!, "SimpleNameFromUid dotted+generic");
        h.Equal("Widget", (string)h.InvokeStatic(t, "SimpleNameFromUid", "Widget")!, "SimpleNameFromUid bare");
        h.Equal("Demo.Core", (string)h.InvokeStatic(t, "NamespaceFromUid", "Demo.Core.Widget")!, "NamespaceFromUid dotted");
        h.Equal("", (string)h.InvokeStatic(t, "NamespaceFromUid", "Widget")!, "NamespaceFromUid bare");
        h.Equal("DoWork", (string)h.InvokeStatic(t, "MethodNameFromUid", "Demo.Widget.DoWork(System.Int32)")!, "MethodNameFromUid with parens");
        h.Equal("DoWork", (string)h.InvokeStatic(t, "MethodNameFromUid", "Demo.Widget.DoWork")!, "MethodNameFromUid without parens");
        h.Equal("Demo.Widget", (string)h.InvokeStatic(t, "DeclaringTypeUidFromMethodUid", "Demo.Widget.DoWork(System.Int32)")!, "DeclaringTypeUid with parens");
        h.Equal("Demo.Widget", (string)h.InvokeStatic(t, "DeclaringTypeUidFromMethodUid", "Demo.Widget.DoWork")!, "DeclaringTypeUid without parens");
        h.Equal("", (string)h.InvokeStatic(t, "DeclaringTypeUidFromMethodUid", "DoWork")!, "DeclaringTypeUid bare");

        // 5. C# 14 synthetic extension-block UID markers
        var yamlItemType = h.Type("YamlApiItem");
        var dictType = typeof(Dictionary<,>).MakeGenericType(typeof(string), yamlItemType);
        var map = (IDictionary)Activator.CreateInstance(dictType, StringComparer.Ordinal)!;
        map.Add("Demo.StaticExt", h.New(yamlItemType, "Demo.StaticExt", "Class", "Demo", "StaticExt", null, "public static class StaticExt"));
        map.Add("Demo.InstanceCls", h.New(yamlItemType, "Demo.InstanceCls", "Class", "Demo", "InstanceCls", null, "public class InstanceCls"));
        map.Add("Demo.Iface", h.New(yamlItemType, "Demo.Iface", "Interface", "Demo", "Iface", null, "public interface Iface"));

        var tryOwner = t.GetMethod("TryGetCSharp14ExtensionBlockOwnerUid", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)!;
        (bool Ok, string Owner) GetOwner(string uid)
        {
            var a = new object?[] { uid, map, string.Empty };
            var ok = (bool)tryOwner.Invoke(null, a)!;
            return (ok, (string)a[2]!);
        }

        h.False(GetOwner("Demo.StaticExt").Ok, "no marker");
        h.False(GetOwner("<G>$12345678").Ok, "marker at index 0");
        h.False(GetOwner("Demo.Unknown.<G>$12345678").Ok, "owner missing");
        h.False(GetOwner("Demo.Iface.<G>$12345678").Ok, "owner not class");
        h.False(GetOwner("Demo.InstanceCls.<G>$12345678").Ok, "owner not static");
        var validOwner = GetOwner("Demo.StaticExt.<G>$12345678");
        h.True(validOwner.Ok, "valid synthetic owner");
        h.Equal("Demo.StaticExt", validOwner.Owner, "resolved owner uid");
        h.True((bool)h.InvokeStatic(t, "ContainsSyntheticExtensionBlockUidMarker", "Demo.StaticExt.%3cM%3e%24ABCDEF01")!, "encoded marker detected");
        h.False((bool)h.InvokeStatic(t, "ContainsSyntheticExtensionBlockUidMarker", "Demo.Normal")!, "normal uid not synthetic");

        // 6. CountGenericArity + CountChar
        h.Equal(0, (int)h.InvokeStatic(t, "CountGenericArity", "")!, "empty arity");
        h.Equal(0, (int)h.InvokeStatic(t, "CountGenericArity", "<  >")!, "blank <> arity");
        h.Equal(1, (int)h.InvokeStatic(t, "CountGenericArity", "<T>")!, "arity 1");
        h.Equal(3, (int)h.InvokeStatic(t, "CountGenericArity", "T, Dictionary<K, V>, U")!, "nested arity 3");
        h.Equal(2, (int)h.InvokeStatic(t, "CountChar", "a{b{c", '{')!, "CountChar");

        // 7. StripCommentsAndStrings + SkipStringLiteral + SkipCharLiteral
        var stripped = (string[])h.InvokeStatic(t, "StripCommentsAndStrings", (object)new[]
        {
            "var a = 1 / 2; // comment {ignored}",
            "/* block * still block",
            "end */ var s = \"hi \\\" {x}\"; var c = '\\'';",
            "var unterm1 = \"abc",
            "var unterm2 = 'a"
        })!;
        h.Equal("var a = 1 / 2; ", stripped[0], "line comment stripped, division kept");
        h.Equal("", stripped[1], "block comment start stripped");
        h.Equal(" var s = \"\"; var c = ' ';", stripped[2], "block end + string/char blanked");
        h.Equal("var unterm1 = \"\"", stripped[3], "unterminated string handled");
        h.Equal("var unterm2 = ' '", stripped[4], "unterminated char handled");

        // 8. ParseManagedReferenceItems + StripYamlScalar
        var tempDir = Path.Combine(Path.GetTempPath(), "docfx-unit-yaml-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var missingItems = (IList)h.InvokeStatic(t, "ParseManagedReferenceItems", Path.Combine(tempDir, "missing.yml"))!;
            h.Equal(0, missingItems.Count, "missing yaml returns empty");

            var yamlPath = Path.Combine(tempDir, "Demo.yml");
            File.WriteAllText(yamlPath, string.Join('\n',
                "### YamlMime:ManagedReference",
                "items:",
                "  # comment before first item",
                "  orphan: ignored",
                "- uid: \"Demo.Widget\"",
                "  type: 'Class'",
                "  type: IgnoredSecondType",
                "  namespace: Demo",
                "  name: Widget",
                "  name: IgnoredSecondName",
                "  parent: Demo",
                "  other: value",
                "  syntax:",
                "    content: >-",
                "",
                "      public sealed class Widget",
                "      : IWidget",
                "    parameters:",
                "    content: ignored second content",
                "- uid: Demo.Inline",
                "  type: Struct",
                "  syntax:",
                "    content: \"public struct Inline\"",
                "- uid: Demo.NoSyntax",
                "  type: Enum",
                "references:",
                "- uid: IgnoredRef"));

            var parsed = (IList)h.InvokeStatic(t, "ParseManagedReferenceItems", yamlPath)!;
            h.Equal(3, parsed.Count, "3 managed reference items");
            h.Equal("Demo.Widget", h.Get<string>(parsed[0]!, "Uid"), "item 0 uid");
            h.Equal("Class", h.Get<string>(parsed[0]!, "Type"), "item 0 first type preserved");
            h.Equal("Demo", h.Get<string>(parsed[0]!, "Namespace"), "item 0 namespace");
            h.Equal("Widget", h.Get<string>(parsed[0]!, "Name"), "item 0 first name preserved");
            h.Equal("Demo", h.Get<string>(parsed[0]!, "Parent"), "item 0 parent");
            h.Equal("public sealed class Widget : IWidget", h.Get<string>(parsed[0]!, "Syntax"), "item 0 block scalar syntax");
            h.Equal("public struct Inline", h.Get<string>(parsed[1]!, "Syntax"), "item 1 inline syntax");
            h.Equal(string.Empty, h.Get<string>(parsed[2]!, "Syntax"), "item 2 empty syntax");

            // Also test block scalar hitting EOF inside loop + StripYamlScalar edge cases
            var eofYaml = Path.Combine(tempDir, "Eof.yml");
            File.WriteAllText(eofYaml, "items:\n- uid: Demo.Eof\n  syntax:\n    content:\n      public class Eof");
            var eofParsed = (IList)h.InvokeStatic(t, "ParseManagedReferenceItems", eofYaml)!;
            h.Equal("public class Eof", h.Get<string>(eofParsed[0]!, "Syntax"), "eof block scalar syntax");

            h.Equal("\"", (string)h.InvokeStatic(t, "StripYamlScalar", "\"")!, "single quote char length < 2");
            h.Equal("\"abc'", (string)h.InvokeStatic(t, "StripYamlScalar", "\"abc'")!, "mismatched quotes preserved");
            h.Equal("'abc\"", (string)h.InvokeStatic(t, "StripYamlScalar", "'abc\"")!, "mismatched single/double preserved");
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }
}

internal static class DocfxConfigLayoutTests
{
    public static void Run(DocfxTestHost h)
    {
        var t = h.Type("DocfxConfigLayout");
        var reportType = h.Type("Report");

        var tempDir = Path.Combine(Path.GetTempPath(), "docfx-unit-cfg-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            // 1. ResolveDocfxPath
            h.Equal((string?)null, (string?)h.InvokeStatic(t, "ResolveDocfxPath", tempDir, null), "no docfx.json");
            h.Equal((string?)null, (string?)h.InvokeStatic(t, "ResolveDocfxPath", tempDir, "missing.json"), "explicit missing");
            var rootDocfx = Path.Combine(tempDir, "docfx.json");
            File.WriteAllText(rootDocfx, "{}");
            h.Equal(rootDocfx, (string?)h.InvokeStatic(t, "ResolveDocfxPath", tempDir, null), "root docfx.json");
            var explicitDocfx = Path.Combine(tempDir, "custom.json");
            File.WriteAllText(explicitDocfx, "{}");
            h.Equal(explicitDocfx, (string?)h.InvokeStatic(t, "ResolveDocfxPath", tempDir, "custom.json"), "explicit docfx.json");
            var dotDocfxDir = Path.Combine(tempDir, ".docfx");
            Directory.CreateDirectory(dotDocfxDir);
            var convDocfx = Path.Combine(dotDocfxDir, "docfx.json");
            File.WriteAllText(convDocfx, "{}");
            h.Equal(convDocfx, (string?)h.InvokeStatic(t, "ResolveDocfxPath", tempDir, null), "conventional .docfx/docfx.json");

            // 2. ReadDocfxSiteBaseUrl (IOException + JsonException + missing/non-object/valid branches)
            h.Equal((string?)null, (string?)h.InvokeStatic(t, "ReadDocfxSiteBaseUrl", Path.Combine(tempDir, "missing-url.json")), "missing url file");
            var urlFile = Path.Combine(tempDir, "url.json");
            File.WriteAllText(urlFile, "not json");
            h.Equal((string?)null, (string?)h.InvokeStatic(t, "ReadDocfxSiteBaseUrl", urlFile), "invalid json url");
            File.WriteAllText(urlFile, "{}");
            h.Equal((string?)null, (string?)h.InvokeStatic(t, "ReadDocfxSiteBaseUrl", urlFile), "missing build");
            File.WriteAllText(urlFile, """{"build": 1}""");
            h.Equal((string?)null, (string?)h.InvokeStatic(t, "ReadDocfxSiteBaseUrl", urlFile), "non-object build");
            File.WriteAllText(urlFile, """{"build": {}}""");
            h.Equal((string?)null, (string?)h.InvokeStatic(t, "ReadDocfxSiteBaseUrl", urlFile), "missing sitemap");
            File.WriteAllText(urlFile, """{"build": {"sitemap": 1}}""");
            h.Equal((string?)null, (string?)h.InvokeStatic(t, "ReadDocfxSiteBaseUrl", urlFile), "non-object sitemap");
            File.WriteAllText(urlFile, """{"build": {"sitemap": {}}}""");
            h.Equal((string?)null, (string?)h.InvokeStatic(t, "ReadDocfxSiteBaseUrl", urlFile), "missing baseUrl");
            File.WriteAllText(urlFile, """{"build": {"sitemap": {"baseUrl": 42}}}""");
            h.Equal((string?)null, (string?)h.InvokeStatic(t, "ReadDocfxSiteBaseUrl", urlFile), "non-string baseUrl");
            File.WriteAllText(urlFile, """{"build": {"sitemap": {"baseUrl": " / "}}}""");
            h.Equal((string?)null, (string?)h.InvokeStatic(t, "ReadDocfxSiteBaseUrl", urlFile), "empty trimmed baseUrl");
            File.WriteAllText(urlFile, """{"build": {"sitemap": {"baseUrl": "https://docs.example.com/"}}}""");
            h.Equal("https://docs.example.com", (string?)h.InvokeStatic(t, "ReadDocfxSiteBaseUrl", urlFile), "valid baseUrl");

            // 3. ValidateApiOverwriteLayout + pattern/Levenshtein helpers
            // 3a. Non-.docfx workspace with no api/ directory -> skipped cleanly
            var otherWs = Path.Combine(tempDir, "other-ws");
            Directory.CreateDirectory(otherWs);
            var otherCfg = Path.Combine(otherWs, "docfx.json");
            File.WriteAllText(otherCfg, "{}");
            var r0 = h.New(reportType);
            h.InvokeStatic(t, "ValidateApiOverwriteLayout", tempDir, otherCfg, otherWs, r0);
            h.Equal(0, ((IList)h.GetObj(r0, "Errors")!).Count, "non-.docfx without api skipped");

            // 3b. Unreadable/invalid JSON -> warning
            var badCfg = Path.Combine(dotDocfxDir, "bad.json");
            File.WriteAllText(badCfg, "{ invalid");
            var r1 = h.New(reportType);
            h.InvokeStatic(t, "ValidateApiOverwriteLayout", tempDir, badCfg, dotDocfxDir, r1);
            h.Equal(1, ((IList)h.GetObj(r1, "Warnings")!).Count, "invalid json warning");

            // 3c. No build property -> returns early
            File.WriteAllText(convDocfx, "{}");
            var r2 = h.New(reportType);
            h.InvokeStatic(t, "ValidateApiOverwriteLayout", tempDir, convDocfx, dotDocfxDir, r2);
            h.Equal(0, ((IList)h.GetObj(r2, "Errors")!).Count, "no build object");

            // 3d. Valid config without api/ dir
            File.WriteAllText(convDocfx, """
            {
              "build": {
                "content": [{ "files": ["articles/**.md"], "exclude": ["api/namespaces/**", "api/types/**"] }],
                "overwrite": [{ "files": ["api/namespaces/**/*.md", "api/types/**/*.md"] }]
              }
            }
            """);
            var r3 = h.New(reportType);
            h.InvokeStatic(t, "ValidateApiOverwriteLayout", tempDir, convDocfx, dotDocfxDir, r3);
            h.Equal(0, ((IList)h.GetObj(r3, "Errors")!).Count, "valid overwrite config");

            // 3e. Invalid config + misplaced file + synthetic UID filename + toc.md ignored
            var apiDir = Path.Combine(dotDocfxDir, "api");
            var typesDir = Path.Combine(apiDir, "types");
            Directory.CreateDirectory(typesDir);
            File.WriteAllText(Path.Combine(apiDir, "toc.md"), "# toc");
            File.WriteAllText(Path.Combine(apiDir, "Misplaced.md"), "# misplaced");
            File.WriteAllText(Path.Combine(typesDir, "Demo.Ext.%3cG%3e%2412345678.md"), "# synthetic");
            File.WriteAllText(Path.Combine(typesDir, "Demo.Good.md"), "# good");
            File.WriteAllText(convDocfx, """
            {
              "build": {
                "content": ["api/**/*.md", "api/namespaces/**/*.md", "api/types/**/*.md", { "files": ["docs/*.md"], "exclude": ["api/namespaces/*.md", "api/types/*.md", " "] }, 123],
                "overwrite": "api/**/*.md"
              }
            }
            """);
            var r4 = h.New(reportType);
            h.InvokeStatic(t, "ValidateApiOverwriteLayout", tempDir, convDocfx, dotDocfxDir, r4);
            var errs4 = (IList)h.GetObj(r4, "Errors")!;
            h.Equal(3, errs4.Count, "config invalid + misplaced + synthetic filename");

            // Also cover non-.docfx with api/namespaces existing and api/ existing
            var nsWs = Path.Combine(tempDir, "ns-ws");
            Directory.CreateDirectory(Path.Combine(nsWs, "api", "namespaces"));
            var nsCfg = Path.Combine(nsWs, "docfx.json");
            File.WriteAllText(nsCfg, """{"build": {}}""");
            var rNs = h.New(reportType);
            h.InvokeStatic(t, "ValidateApiOverwriteLayout", tempDir, nsCfg, nsWs, rNs);
            h.Equal(1, ((IList)h.GetObj(rNs, "Errors")!).Count, "ns-ws validated");

            var apiOnlyWs = Path.Combine(tempDir, "api-ws");
            Directory.CreateDirectory(Path.Combine(apiOnlyWs, "api"));
            var apiCfg = Path.Combine(apiOnlyWs, "docfx.json");
            File.WriteAllText(apiCfg, """{"build": {}}""");
            var rApi = h.New(reportType);
            h.InvokeStatic(t, "ValidateApiOverwriteLayout", tempDir, apiCfg, apiOnlyWs, rApi);
            h.Equal(1, ((IList)h.GetObj(rApi, "Errors")!).Count, "api-ws validated");

            // Pattern/near-miss/Levenshtein edge cases
            h.Equal("", (string)h.InvokeStatic(t, "NormalizeDocfxPattern", (object?)null)!, "null pattern normalized");
            h.False((bool)h.InvokeStatic(t, "LooksLikeDocfxPatternNearMiss", " ", "api/foo")!, "blank actual not near miss");
            h.True((bool)h.InvokeStatic(t, "LooksLikeDocfxPatternNearMiss", "api/other", "api/foo")!, "api/ segment near miss");
            h.True((bool)h.InvokeStatic(t, "LooksLikeDocfxPatternNearMiss", "custom/fo", "custom/foo")!, "Levenshtein <= 3 near miss");
            h.False((bool)h.InvokeStatic(t, "LooksLikeDocfxPatternNearMiss", "completely/different", "custom/foo")!, "not near miss");

            // 4. ResolveDefaultFramework
            var fwFile = Path.Combine(tempDir, "fw.json");
            File.WriteAllText(fwFile, "{ bad");
            var rf1 = h.New(reportType);
            h.Equal((string?)null, (string?)h.InvokeStatic(t, "ResolveDefaultFramework", fwFile, rf1), "invalid fw json");
            h.Equal(1, ((IList)h.GetObj(rf1, "Warnings")!).Count, "invalid fw warning");

            File.WriteAllText(fwFile, "{}");
            h.Equal((string?)null, (string?)h.InvokeStatic(t, "ResolveDefaultFramework", fwFile, h.New(reportType)), "no metadata");

            File.WriteAllText(fwFile, """{"metadata": {"properties": {"TargetFramework": " net10.0 "}}}""");
            h.Equal("net10.0", (string?)h.InvokeStatic(t, "ResolveDefaultFramework", fwFile, h.New(reportType)), "single object metadata tfm");

            File.WriteAllText(fwFile, """{"metadata": [123, {}, {"properties": 1}, {"properties": {}}, {"properties": {"TargetFramework": 1}}, {"properties": {"TargetFramework": "  "}}]}""");
            h.Equal((string?)null, (string?)h.InvokeStatic(t, "ResolveDefaultFramework", fwFile, h.New(reportType)), "no valid tfms in array");

            File.WriteAllText(fwFile, """{"metadata": [{"properties": {"TargetFramework": "net8.0"}}, {"properties": {"TargetFramework": "net10.0"}}]}""");
            var rf2 = h.New(reportType);
            h.Equal((string?)null, (string?)h.InvokeStatic(t, "ResolveDefaultFramework", fwFile, rf2), "multi tfm returns null");
            h.Equal(1, ((IList)h.GetObj(rf2, "Warnings")!).Count, "multi tfm warning");

            // 5. ResolveMetadataDestinations + ResolveBuildOutputDestinations
            var destFile = Path.Combine(tempDir, "dest.json");
            File.WriteAllText(destFile, "{ bad");
            var rd1 = h.New(reportType);
            h.Equal(0, ((IEnumerable<string>)h.InvokeStatic(t, "ResolveMetadataDestinations", destFile, dotDocfxDir, rd1)!).Count(), "bad metadata dest");
            h.Equal(1, ((IList)h.GetObj(rd1, "Warnings")!).Count, "bad metadata dest warning");
            var rd2 = h.New(reportType);
            h.Equal(0, ((IEnumerable<string>)h.InvokeStatic(t, "ResolveBuildOutputDestinations", destFile, dotDocfxDir, rd2)!).Count(), "bad build dest");
            h.Equal(1, ((IList)h.GetObj(rd2, "Warnings")!).Count, "bad build dest warning");

            File.WriteAllText(destFile, "{}");
            h.Equal(0, ((IEnumerable<string>)h.InvokeStatic(t, "ResolveMetadataDestinations", destFile, dotDocfxDir, h.New(reportType))!).Count(), "no metadata prop");
            h.Equal(0, ((IEnumerable<string>)h.InvokeStatic(t, "ResolveBuildOutputDestinations", destFile, dotDocfxDir, h.New(reportType))!).Count(), "no build prop");

            File.WriteAllText(destFile, """{"metadata": [1, {}, {"dest": 1}, {"dest": "  "}], "build": {"dest": "  "}}""");
            var defaultDest = ((IEnumerable<string>)h.InvokeStatic(t, "ResolveMetadataDestinations", destFile, dotDocfxDir, h.New(reportType))!).ToList();
            h.Equal(1, defaultDest.Count, "default api dest fallback");
            h.Equal(0, ((IEnumerable<string>)h.InvokeStatic(t, "ResolveBuildOutputDestinations", destFile, dotDocfxDir, h.New(reportType))!).Count(), "blank build dest");

            File.WriteAllText(destFile, """{"metadata": [{"dest": "api-out"}], "build": {"dest": "_site"}}""");
            var explicitMetaDest = ((IEnumerable<string>)h.InvokeStatic(t, "ResolveMetadataDestinations", destFile, dotDocfxDir, h.New(reportType))!).ToList();
            h.Equal(Path.GetFullPath("api-out", dotDocfxDir), explicitMetaDest[0], "explicit metadata dest");
            var explicitBuildDest = ((IEnumerable<string>)h.InvokeStatic(t, "ResolveBuildOutputDestinations", destFile, dotDocfxDir, h.New(reportType))!).ToList();
            h.Equal(Path.GetFullPath("_site", dotDocfxDir), explicitBuildDest[0], "explicit build dest");

            // 6. EnumerateGeneratedMetadataFiles, IsInsideDirectory, PathsEqual, IsSafeGeneratedOutputDirectory, ContainsAuthoredOrSourceFiles, Rel
            var metaDir = Path.Combine(tempDir, "gen-meta");
            Directory.CreateDirectory(metaDir);
            File.WriteAllText(Path.Combine(metaDir, "a.yml"), "x");
            File.WriteAllText(Path.Combine(metaDir, ".manifest"), "x");
            File.WriteAllText(Path.Combine(metaDir, "api.manifest"), "x");
            h.Equal(3, ((IEnumerable<string>)h.InvokeStatic(t, "EnumerateGeneratedMetadataFiles", metaDir)!).Count(), "3 generated metadata files");

            h.True((bool)h.InvokeStatic(t, "IsSafeGeneratedOutputDirectory", metaDir, tempDir)!, "subdir is safe output dir");
            h.False((bool)h.InvokeStatic(t, "IsSafeGeneratedOutputDirectory", tempDir, tempDir)!, "repo root not safe output dir");
            h.False((bool)h.InvokeStatic(t, "IsSafeGeneratedOutputDirectory", Path.GetTempPath(), tempDir)!, "parent dir not safe output dir");

            var emptyDir = Path.Combine(tempDir, "empty-dir");
            Directory.CreateDirectory(emptyDir);
            h.False((bool)h.InvokeStatic(t, "ContainsAuthoredOrSourceFiles", emptyDir)!, "empty dir has no source files");
            h.True((bool)h.InvokeStatic(t, "ContainsAuthoredOrSourceFiles", apiDir)!, "api dir has md files");
            h.Equal("gen-meta/a.yml", (string)h.InvokeStatic(t, "Rel", tempDir, Path.Combine(metaDir, "a.yml"))!, "Rel normal");
            h.Equal("fallback", (string)h.InvokeStatic(t, "Rel", "", "fallback")!, "Rel catch fallback");

            // 7. DiscoverMarkdown + globbing + EnumerateFiles
            var mdRoot = Path.Combine(tempDir, "md-repo");
            var mdWs = Path.Combine(mdRoot, ".docfx");
            var docsDir = Path.Combine(mdWs, "docs");
            var subDir = Path.Combine(docsDir, "sub");
            var binDir = Path.Combine(docsDir, "bin");
            Directory.CreateDirectory(subDir);
            Directory.CreateDirectory(binDir);
            File.WriteAllText(Path.Combine(docsDir, "guide.md"), "# guide");
            File.WriteAllText(Path.Combine(docsDir, "a1.md"), "# a1");
            File.WriteAllText(Path.Combine(subDir, "deep.md"), "# deep");
            File.WriteAllText(Path.Combine(subDir, "skip.md"), "# skip");
            File.WriteAllText(Path.Combine(binDir, "ignored.md"), "# bin");
            File.WriteAllText(Path.Combine(mdWs, "root.md"), "# root");

            // 7a. Invalid JSON -> warning + fallback to workspace scan (mdWs != mdRoot)
            var mdBadCfg = Path.Combine(mdWs, "bad.json");
            File.WriteAllText(mdBadCfg, "{ bad");
            var rmd1 = h.New(reportType);
            var fallbackFiles = (List<string>)h.InvokeStatic(t, "DiscoverMarkdown", mdRoot, mdBadCfg, mdWs, rmd1)!;
            h.Equal(1, ((IList)h.GetObj(rmd1, "Warnings")!).Count, "bad markdown config warning");
            h.Equal(5, fallbackFiles.Count, "workspace fallback skips bin/");

            // 7b. No build property at repo root -> DOCFX_MARKDOWN_DISCOVERY_SKIPPED warning
            var rootOnlyCfg = Path.Combine(mdRoot, "docfx.json");
            File.WriteAllText(rootOnlyCfg, "{}");
            var rmd2 = h.New(reportType);
            var rootSkipped = (List<string>)h.InvokeStatic(t, "DiscoverMarkdown", mdRoot, rootOnlyCfg, mdRoot, rmd2)!;
            h.Equal(0, rootSkipped.Count, "root fallback skipped");
            h.Equal(1, ((IList)h.GetObj(rmd2, "Warnings")!).Count, "root fallback warning");

            // 7c. Full configured build.content + build.overwrite covering string, object, src, files, exclude, wildcards, non-md, missing root
            var mdCfg = Path.Combine(mdWs, "docfx.json");
            File.WriteAllText(mdCfg, """
            {
              "build": {
                "content": [
                  "root.md",
                  {
                    "src": "docs",
                    "files": ["a?.md", "**/*.md", "sub/**", "*.yml", " ", "no-such-dir/nope.md", 99],
                    "exclude": ["**/skip.md"]
                  },
                  {
                    "src": "docs",
                    "files": "guide.md"
                  },
                  {
                    "files": 42
                  },
                  123
                ],
                "overwrite": {
                  "files": ["*.md"]
                }
              }
            }
            """);
            var rmd3 = h.New(reportType);
            var configured = (List<string>)h.InvokeStatic(t, "DiscoverMarkdown", mdRoot, mdCfg, mdWs, rmd3)!;
            h.Equal(4, configured.Count, "configured markdown count (excludes skip.md and bin/)");

            // 7c2. Missing overwrite property + trailing single '*' glob
            var partialCfg = Path.Combine(mdWs, "partial.json");
            File.WriteAllText(partialCfg, """{"build": {"content": [{"files": ["docs/*"]}]}}""");
            var partialFiles = (List<string>)h.InvokeStatic(t, "DiscoverMarkdown", mdRoot, partialCfg, mdWs, h.New(reportType))!;
            h.True(partialFiles.Count >= 2, "trailing wildcard matches docs/*");

            // 7d. Cover non-existent searchRoot with exactFile existing? No, if searchRoot doesn't exist exactFile inside it cannot exist unless pattern has no dir;
            // Cover EnumerateFiles error branches (non-existent dir + invalid pattern with NUL)
            h.Equal(0, ((IEnumerable<string>)h.InvokeStatic(t, "EnumerateFiles", Path.Combine(tempDir, "nonexistent"), "*.md")!).Count(), "EnumerateFiles missing root");
            h.Equal(0, ((IEnumerable<string>)h.InvokeStatic(t, "EnumerateFiles", emptyDir, "bad\0pat")!).Count(), "EnumerateFiles bad pattern");
            // Cover ResolveGlobSearchRoot when GetDirectoryName is null/empty (root drive path like C:\)
            var rootPath = Path.GetPathRoot(tempDir)!;
            h.Equal(tempDir, (string)h.InvokeStatic(t, "ResolveGlobSearchRoot", tempDir, rootPath)!, "ResolveGlobSearchRoot drive root fallback");
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }
}


internal static class NamespaceAndXrefValidationTests
{
    public static void Run(DocfxTestHost h)
    {
        var v = h.Type("DocfxNamespaceAndXrefValidator");
        var reportType = h.Type("Report");
        var nsType = h.Type("NamespaceInfo");
        var extMethodType = h.Type("ExtensionMethodInfo");
        var apiTargetType = h.Type("ApiTargetInfo");
        var apiTargetKindType = h.Type("ApiTargetKind");
        var apiModelType = h.Type("ApiModel");
        var apiModelSourceType = h.Type("ApiModelSource");

        List<string> ErrorCodes(object report) =>
            ((IList)h.GetObj(report, "Errors")!).Cast<object>().Select(d => h.Get<string>(d, "Code")).ToList();

        List<string> ErrorMessages(object report) =>
            ((IList)h.GetObj(report, "Errors")!).Cast<object>().Select(d => h.Get<string>(d, "Message")).ToList();

        object MakeNs(string name, bool withTwoTargets = false)
        {
            var ns = h.New(nsType, name);
            if (withTwoTargets)
            {
                var targets = (IList)h.GetObj(ns, "RequiredExampleTargets")!;
                var typeKind = Enum.Parse(apiTargetKindType, "Type");
                targets.Add(h.New(apiTargetType, name + ".Alpha", name, typeKind, "Alpha", null));
                targets.Add(h.New(apiTargetType, name + ".Beta", name, typeKind, "Beta", null));
            }
            return ns;
        }

        void AddExt(object ns, string methodName, string displayName, string extendedType, string declaringClass = "DemoExtensions")
        {
            var list = (IList)h.GetObj(ns, "ExtensionMethods")!;
            list.Add(h.New(extMethodType, methodName, displayName, extendedType, declaringClass));
        }

        Func<string, string> MakeReader(Dictionary<string, string> texts) =>
            path => texts.TryGetValue(Path.GetFullPath(path), out var content) ? content : string.Empty;

        // Verify top-level API model record/class properties
        var modelCheckNs = MakeNs("Demo.Model", withTwoTargets: true);
        h.Set(modelCheckNs, "HasCSharp14ExtensionBlocks", true);
        h.True(h.Get<bool>(modelCheckNs, "HasCSharp14ExtensionBlocks"), "NamespaceInfo.HasCSharp14ExtensionBlocks");
        AddExt(modelCheckNs, "M1", "M1", "string", "ModelExt");
        var firstExt = ((IList)h.GetObj(modelCheckNs, "ExtensionMethods")!)[0]!;
        h.Equal("ModelExt", h.Get<string>(firstExt, "DeclaringClass"), "ExtensionMethodInfo.DeclaringClass");
        var firstTarget = ((IList)h.GetObj(modelCheckNs, "RequiredExampleTargets")!)[0]!;
        h.Equal("Demo.Model.Alpha", h.Get<string>(firstTarget, "Uid"), "ApiTargetInfo.Uid");
        h.Equal("Demo.Model", h.Get<string>(firstTarget, "Namespace"), "ApiTargetInfo.Namespace");
        h.Equal("Alpha", h.Get<string>(firstTarget, "DisplayName"), "ApiTargetInfo.DisplayName");
        h.Equal<string?>(null, h.GetObj(firstTarget, "DeclaringTypeUid") as string, "ApiTargetInfo.DeclaringTypeUid");
        h.Equal("Type", h.GetObj(firstTarget, "Kind")!.ToString()!, "ApiTargetInfo.Kind");

        var tempDir = Path.Combine(Path.GetTempPath(), "docfx-ns-xref-unit-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var docfxWs = Path.Combine(tempDir, ".docfx");
            var nsDir = Path.Combine(docfxWs, "api", "namespaces");
            var typesDir = Path.Combine(docfxWs, "api", "types");
            Directory.CreateDirectory(nsDir);
            Directory.CreateDirectory(typesDir);

            // 1. ValidateNamespacePage: empty/null text
            var rEmpty = h.New(reportType);
            var nsDemo = MakeNs("Demo.Core");
            var pagePath = Path.Combine(nsDir, "Demo.Core.md");
            h.InvokeStatic(v, "ValidateNamespacePage", tempDir, pagePath, "", nsDemo, rEmpty, null, null);
            h.Equal("NAMESPACE_PAGE_MISSING", ErrorCodes(rEmpty).Single(), "empty namespace page");

            // 2. Missing uid, missing summary, missing fly-in, missing availability
            var rMissing = h.New(reportType);
            h.InvokeStatic(v, "ValidateNamespacePage", tempDir, pagePath, "---\nfoo: bar\n---\nShort\n\nStill TODO here with enough length.\n\nEllipsis... enough length here.\n\nDemo.Core contains types that\n", nsDemo, rMissing, null, null);
            var missingCodes = ErrorCodes(rMissing);
            h.True(missingCodes.Contains("NAMESPACE_UID_MISSING"), "NAMESPACE_UID_MISSING");
            h.True(missingCodes.Contains("NAMESPACE_SUMMARY_MISSING"), "NAMESPACE_SUMMARY_MISSING");
            h.True(missingCodes.Contains("NAMESPACE_FLYIN_MISSING"), "NAMESPACE_FLYIN_MISSING");
            h.True(missingCodes.Contains("AVAILABILITY_MISSING"), "AVAILABILITY_MISSING");

            // 3. Mismatched uid + inventory-only opening + missing usage guidance + multi-surface missing start-here
            var rMismatch = h.New(reportType);
            var nsMulti = MakeNs("Demo.Core", withTwoTargets: true);
            var inventoryOnlyMd = "---\nuid: Demo.Other\nsummary: *content\n---\nThe Demo.Core namespace contains types and abstractions for serialization models.\n\nAvailability: Demo.Core NuGet package.\n";
            h.InvokeStatic(v, "ValidateNamespacePage", tempDir, pagePath, inventoryOnlyMd, nsMulti, rMismatch, null, null);
            var mismatchCodes = ErrorCodes(rMismatch);
            h.True(mismatchCodes.Contains("NAMESPACE_UID_MISMATCH"), "NAMESPACE_UID_MISMATCH");
            h.True(mismatchCodes.Contains("NAMESPACE_PROSE_INVENTORY_ONLY"), "NAMESPACE_PROSE_INVENTORY_ONLY");
            h.True(mismatchCodes.Contains("NAMESPACE_USAGE_GUIDANCE_MISSING"), "NAMESPACE_USAGE_GUIDANCE_MISSING");
            h.True(mismatchCodes.Contains("NAMESPACE_START_HERE_MISSING"), "NAMESPACE_START_HERE_MISSING");
            h.False(mismatchCodes.Contains("AVAILABILITY_MISSING"), "Availability: text accepted");

            // 4. Append-only repair: inventory-led opening + usage guidance in later paragraph, and start-here in later paragraph
            var rAppend1 = h.New(reportType);
            var appendMd1 = "---\nuid: Demo.Core\nsummary: *content\n---\nThe Demo.Core namespace provides helpers that enable formatting pipelines.\n\nUse this surface when your service needs consistent formatting across workers.\n\n[!INCLUDE [availability](../../includes/availability.md)]\n";
            h.InvokeStatic(v, "ValidateNamespacePage", tempDir, pagePath, appendMd1, nsDemo, rAppend1, null, null);
            h.True(ErrorCodes(rAppend1).Contains("NAMESPACE_APPEND_ONLY_REPAIR"), "append-only repair via usage guidance");
            h.False(ErrorCodes(rAppend1).Contains("AVAILABILITY_MISSING"), "[!INCLUDE accepted for availability");

            var rAppend2 = h.New(reportType);
            var appendMd2 = "---\nuid: Demo.Core\nsummary: *content\n---\nThe Demo.Core namespace contains types and classes for wire encoding.\n\nStart with `WireEncoder` before exploring the lower-level stream adapters.\n\nAvailability: Demo.Core\n";
            h.InvokeStatic(v, "ValidateNamespacePage", tempDir, pagePath, appendMd2, nsMulti, rAppend2, null, null);
            h.True(ErrorCodes(rAppend2).Contains("NAMESPACE_APPEND_ONLY_REPAIR"), "append-only repair via start-here guidance");

            // 5. Clean concept-led namespace page + proseFingerprints (short skeleton, long lexical, rhetorical)
            var fingerprints = new List<(string Namespace, string Path, string Fingerprint)>();
            var rClean = h.New(reportType);
            var cleanMd = """
                ---
                uid: Demo.Core
                summary: *content
                ---
                # Heading ignored
                | Table | Row |
                <!-- comment -->
                ---
                ```csharp
                var ignored = "code inside fence";
                ```
                Complements: Demo.Other
                Related: Demo.More

                Use `Alpha` when your application needs deterministic retry policies across background workers without boilerplate. Start with `Alpha` then move to `Beta` for advanced backoff tuning.

                [!INCLUDE [availability](../../includes/availability.md)]
                """;
            h.InvokeStatic(v, "ValidateNamespacePage", tempDir, pagePath, cleanMd, nsMulti, rClean, fingerprints, null);
            h.Equal(0, ErrorCodes(rClean).Count, "clean concept-led namespace page passes");
            h.True(fingerprints.Any(f => f.Fingerprint.StartsWith("lexical:", StringComparison.Ordinal)), "lexical fingerprint recorded");
            h.True(fingerprints.Any(f => f.Fingerprint == "rhetorical:start-code-then-navigation"), "rhetorical start-then fingerprint recorded");

            // Short skeleton (<40 chars) does not record fingerprint
            var shortFp = new List<(string Namespace, string Path, string Fingerprint)>();
            var rShort = h.New(reportType);
            var shortMd = "---\nuid: Demo.Short\nsummary: *content\n---\nUse `Alpha` when `Beta` fails.\n\nAvailability: Demo.Short\n";
            h.InvokeStatic(v, "ValidateNamespacePage", tempDir, pagePath, shortMd, MakeNs("Demo.Short"), rShort, shortFp, null);
            h.Equal(0, shortFp.Count, "short prose skeleton skipped");

            // Long prose with non-rhetorical cadence records lexical only
            var lexOnlyFp = new List<(string Namespace, string Path, string Fingerprint)>();
            var lexOnlyMd = "---\nuid: Demo.Lex\nsummary: *content\n---\nWhen scheduling work across isolated queues, reach for `Alpha` to control concurrency bounds and keep downstream workers responsive under load.\n\nAvailability: Demo.Lex\n";
            h.InvokeStatic(v, "ValidateNamespacePage", tempDir, pagePath, lexOnlyMd, MakeNs("Demo.Lex"), h.New(reportType), lexOnlyFp, null);
            h.Equal(1, lexOnlyFp.Count, "lexical-only fingerprint recorded");

            // 6. ValidateNamespacePageOwnership: <=6 embedded UIDs and >6 embedded UIDs
            var rOwnSmall = h.New(reportType);
            var embeddedSmall = "---\nuid: Demo.Core\nsummary: *content\n---\nUse `Alpha` when coordinating retries across services.\n\nAvailability: Demo.Core\n---\nuid: Demo.Core.A\nexample: *content\n---\nBody\n---\nuid: Demo.Core.B\nexample: *content\n---\nBody\n";
            h.InvokeStatic(v, "ValidateNamespacePage", tempDir, pagePath, embeddedSmall, nsDemo, rOwnSmall, null, null);
            h.True(ErrorCodes(rOwnSmall).Contains("NAMESPACE_EMBEDDED_OVERWRITE_SECTION"), "embedded section reported");
            h.False(ErrorMessages(rOwnSmall).Any(m => m.Contains(" more)")), "no 'and N more' for <=6 embedded UIDs");

            var rOwnLarge = h.New(reportType);
            var sbLarge = new System.Text.StringBuilder("---\nuid: Demo.Core\nsummary: *content\n---\nUse `Alpha` when coordinating retries across services.\n\nAvailability: Demo.Core\n");
            for (var i = 1; i <= 8; i++)
            {
                sbLarge.Append($"---\nuid: Demo.Core.T{i}\nexample: *content\n---\nBody {i}\n");
            }
            h.InvokeStatic(v, "ValidateNamespacePage", tempDir, pagePath, sbLarge.ToString(), nsDemo, rOwnLarge, null, null);
            h.True(ErrorMessages(rOwnLarge).Any(m => m.Contains("and 2 more")), "'and 2 more' for 8 embedded UIDs");

            // 7. ValidateExtensionSection: every branch
            var nsExt = MakeNs("Demo.Ext");
            AddExt(nsExt, "ToUpper", "ToUpper", "string");
            AddExt(nsExt, "Convert", "Convert<T>", "string");

            // 7a. Missing Extension Members section (invoked through ValidateNamespacePage with null globalExtensionMethodBaseNames)
            var rNoExtSec = h.New(reportType);
            var noExtMd = "---\nuid: Demo.Ext\nsummary: *content\n---\nUse `ToUpper` when normalizing user input across pipelines. Start with `ToUpper` for text cleaning.\n\nAvailability: Demo.Ext\n";
            h.InvokeStatic(v, "ValidateNamespacePage", tempDir, pagePath, noExtMd, nsExt, rNoExtSec, null, null);
            h.True(ErrorCodes(rNoExtSec).Contains("EXTENSION_SECTION_MISSING"), "EXTENSION_SECTION_MISSING");

            // 7b. Missing table header (with following heading to cover nextHeading branch)
            var rNoTable = h.New(reportType);
            var noTableMd = "---\nuid: Demo.Ext\nsummary: *content\n---\nUse `ToUpper` when normalizing input across pipelines. Start with `ToUpper`.\n\nAvailability: Demo.Ext\n\n## Extension Members\n\nNo table here.\n\n## Next Heading\n\nOther text.\n";
            h.InvokeStatic(v, "ValidateNamespacePage", tempDir, pagePath, noTableMd, nsExt, rNoTable, null, new HashSet<string>(StringComparer.Ordinal));
            h.True(ErrorCodes(rNoTable).Contains("EXTENSION_TABLE_MISSING"), "missing table header");

            // 7c. Table header + separator with no data rows
            var rNoRows = h.New(reportType);
            var noRowsMd = "---\nuid: Demo.Ext\nsummary: *content\n---\nUse `ToUpper` when normalizing input across pipelines. Start with `ToUpper`.\n\nAvailability: Demo.Ext\n\n### Extension Members\n\n|Type|Ext|Methods|\n|---|---|---|\n";
            h.InvokeStatic(v, "ValidateNamespacePage", tempDir, pagePath, noRowsMd, nsExt, rNoRows, null, new HashSet<string>(StringComparer.Ordinal));
            h.True(ErrorCodes(rNoRows).Contains("EXTENSION_TABLE_MISSING"), "table header with no data rows");

            // 7d. Encoding corruption (missing U+2B07)
            var rBadEmoji = h.New(reportType);
            var badEmojiMd = "---\nuid: Demo.Ext\nsummary: *content\n---\nUse `ToUpper` when normalizing input across pipelines. Start with `ToUpper`.\n\nAvailability: Demo.Ext\n\n### Extension Members\n\n|Type|Ext|Methods|\n|---|---|---|\n|string|->|`ToUpper`, `Convert<T>`|\n";
            h.InvokeStatic(v, "ValidateNamespacePage", tempDir, pagePath, badEmojiMd, nsExt, rBadEmoji, null, new HashSet<string>(StringComparer.Ordinal));
            h.True(ErrorCodes(rBadEmoji).Contains("EXTENSION_TABLE_ENCODING"), "missing down arrow emoji");

            // 7e. Valid table + unknown method + global-allowed method + same-ns-other-receiver method + unrelated receiver row
            var nsExtRich = MakeNs("Demo.Ext");
            AddExt(nsExtRich, "ToUpper", "ToUpper", "string");
            AddExt(nsExtRich, "Convert", "Convert<T>", "string");
            AddExt(nsExtRich, "SumAll", "SumAll", "int[]");
            var globalNames = new HashSet<string>(StringComparer.Ordinal) { "GlobalHelper" };
            var rRich = h.New(reportType);
            var richMd = "---\nuid: Demo.Ext\nsummary: *content\n---\nUse `ToUpper` when normalizing input across pipelines. Start with `ToUpper`.\n\nAvailability: Demo.Ext\n\n### Extension Members\n\n|Type|Ext|Methods|\n|---|---|---|\n|UnrelatedType|⬇️|`Whatever`|\n|string|⬇️|`GlobalHelper`, `InventedMethod`|\n|string|⬇️|`ToUpper`, `Convert`, `SumAll`|\n|int[]|⬇️|`SumAll`|\n";
            h.InvokeStatic(v, "ValidateNamespacePage", tempDir, pagePath, richMd, nsExtRich, rRich, null, globalNames);
            var richCodes = ErrorCodes(rRich);
            h.True(richCodes.Contains("EXTENSION_METHOD_UNKNOWN"), "InventedMethod flagged");
            h.True(richCodes.Contains("EXTENSION_METHOD_SIGNATURE_MISSING"), "bare Convert flagged for generic signature");
            h.False(richCodes.Contains("EXTENSION_METHOD_MISSING"), "all methods listed");

            // 7f. Matching receiver row where expected method is missing vs present elsewhere in section
            var nsExtMatchMiss = MakeNs("Demo.Ext");
            AddExt(nsExtMatchMiss, "ToUpper", "ToUpper", "string");
            AddExt(nsExtMatchMiss, "MissingOne", "MissingOne", "string");
            AddExt(nsExtMatchMiss, "ListedElsewhere", "ListedElsewhere", "string");
            var rMatchMiss = h.New(reportType);
            var matchMissMd = "---\nuid: Demo.Ext\nsummary: *content\n---\nUse `ToUpper` when normalizing input across pipelines. Start with `ToUpper`.\n\nAvailability: Demo.Ext\n\n### Extension Members\n\n|Type|Ext|Methods|\n|---|---|---|\n|string|⬇️|`ToUpper`|\n|Other|⬇️|`ListedElsewhere`|\n";
            h.InvokeStatic(v, "ValidateNamespacePage", tempDir, pagePath, matchMissMd, nsExtMatchMiss, rMatchMiss, null, new HashSet<string>(StringComparer.Ordinal));
            var matchMissMsgs = ErrorMessages(rMatchMiss);
            h.True(matchMissMsgs.Any(m => m.Contains("MissingOne")), "MissingOne flagged as missing");
            h.False(matchMissMsgs.Any(m => m.Contains("ListedElsewhere")), "ListedElsewhere found in section");

            // 7g. Missing receiver type: IDecorator<T> collapsed to T (<=6 methods and >6 methods), non-overlapping collapsed row, missing generic signature, present generic display, missing method
            var nsDecSmall = MakeNs("Demo.Dec");
            AddExt(nsDecSmall, "Wrap", "Wrap<T>", "IDecorator<string>");
            AddExt(nsDecSmall, "FullGen", "FullGen<T>", "IDecorator<string>");
            AddExt(nsDecSmall, "Unlisted", "Unlisted", "IDecorator<string>");
            AddExt(nsDecSmall, "NoWrapMatch", "NoWrapMatch", "IDecorator<int>");
            AddExt(nsDecSmall, "NonDecMiss", "NonDecMiss", "Guid");
            var rDecSmall = h.New(reportType);
            var decSmallMd = "---\nuid: Demo.Dec\nsummary: *content\n---\nUse `Wrap` when decorating values across pipelines. Start with `Wrap`.\n\nAvailability: Demo.Dec\n\n### Extension Members\n\n|Type|Ext|Methods|\n|---|---|---|\n|string|⬇️|`OtherStringOp`|\n|string|⬇️|`Wrap`, `FullGen`, `FullGen<T>`|\n|int|⬇️|`UnrelatedIntMethod`|\n";
            h.InvokeStatic(v, "ValidateNamespacePage", tempDir, pagePath, decSmallMd, nsDecSmall, rDecSmall, null, new HashSet<string>(StringComparer.Ordinal));
            var decSmallCodes = ErrorCodes(rDecSmall);
            h.True(decSmallCodes.Contains("EXTENSION_RECEIVER_MISMATCH"), "IDecorator<string> collapsed to string flagged");
            h.True(decSmallCodes.Contains("EXTENSION_METHOD_SIGNATURE_MISSING"), "Wrap generic signature missing on missing receiver path");
            h.True(decSmallCodes.Contains("EXTENSION_METHOD_MISSING"), "Unlisted/NoWrapMatch/NonDecMiss missing");
            h.False(ErrorMessages(rDecSmall).Any(m => m.Contains("FullGen<T>") && m.Contains("not listed")), "FullGen<T> satisfied when both base and display appear");
            h.False(ErrorMessages(rDecSmall).Any(m => m.Contains("IDecorator<int>") && m.Contains("collapsed")), "non-overlapping IDecorator<int> does not emit receiver mismatch");

            // >6 overlapping methods on collapsed IDecorator receiver -> 'and 1 more'
            var nsDecLarge = MakeNs("Demo.DecLarge");
            for (var i = 1; i <= 7; i++)
            {
                AddExt(nsDecLarge, $"Op{i}", $"Op{i}", "IDecorator<Stream>");
            }
            var rDecLarge = h.New(reportType);
            var decLargeMd = "---\nuid: Demo.DecLarge\nsummary: *content\n---\nUse `Op1` when decorating streams across pipelines. Start with `Op1`.\n\nAvailability: Demo.DecLarge\n\n### Extension Members\n\n|Type|Ext|Methods|\n|---|---|---|\n|Stream|⬇️|`Op1`, `Op2`, `Op3`, `Op4`, `Op5`, `Op6`, `Op7`|\n";
            h.InvokeStatic(v, "ValidateNamespacePage", tempDir, pagePath, decLargeMd, nsDecLarge, rDecLarge, null, new HashSet<string>(StringComparer.Ordinal));
            h.True(ErrorMessages(rDecLarge).Any(m => m.Contains("and 1 more")), "collapsed receiver mismatch truncates at 6 with 'and 1 more'");

            // 8. ParseExtensionTableRows plain comma-separated methods + separator rows + helpers
            var plainRows = (IList)h.InvokeStatic(v, "ParseExtensionTableRows", "|---|---|\n|Type|Ext|Methods|\n|---|---|---|\n|---|:---:|---|\n|string|⬇️|Alpha, , Beta|\n")!;
            h.Equal(1, plainRows.Count, "ParseExtensionTableRows parses plain comma-separated row");
            h.Equal(2, h.Get<List<string>>(plainRows[0]!, "Methods").Count, "empty comma parts stripped");

            h.True((bool)h.InvokeStatic(v, "HasGenericMethodSignature", "Foo<T>")!, "generic signature true");
            h.False((bool)h.InvokeStatic(v, "HasGenericMethodSignature", "Foo")!, "generic signature false");
            h.Equal("Foo", (string)h.InvokeStatic(v, "NormalizeMethodDisplay", " Foo ")!, "non-generic NormalizeMethodDisplay");
            h.Equal("Foo<T, U>", (string)h.InvokeStatic(v, "NormalizeMethodDisplay", "Foo<T,U>")!, "generic NormalizeMethodDisplay");
            h.Equal("Foo", (string)h.InvokeStatic(v, "MethodBaseName", "Foo<T>")!, "MethodBaseName generic");
            h.Equal("Foo", (string)h.InvokeStatic(v, "MethodBaseName", " Foo ")!, "MethodBaseName plain");

            var unwrapMethod = v.GetMethod("TryUnwrapDecoratorDisplay", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)!;
            object?[] uwArgs = ["IDecorator<string>", ""];
            h.True((bool)unwrapMethod.Invoke(null, uwArgs)!, "unwrap IDecorator<string>");
            h.Equal("string", (string)uwArgs[1]!, "unwrapped string");
            uwArgs = ["IDecorator<>", ""];
            h.False((bool)unwrapMethod.Invoke(null, uwArgs)!, "empty IDecorator<> returns false");
            uwArgs = ["IDecorator<string", ""];
            h.False((bool)unwrapMethod.Invoke(null, uwArgs)!, "unclosed IDecorator returns false");
            uwArgs = ["string", ""];
            h.False((bool)unwrapMethod.Invoke(null, uwArgs)!, "non-decorator returns false");

            // 9. Helper edge cases: IsInventoryLedOpening, HasNamespaceProblemFraming, NormalizeNamespaceRhetoricalSkeleton, ValidateNamespaceProseRepetition
            h.True((bool)h.InvokeStatic(v, "IsInventoryLedOpening", "The Demo namespace contains helpers without punctuation")!, "inventory-led without punctuation");
            h.True((bool)h.InvokeStatic(v, "IsInventoryLedOpening", "This area exposes a set of helpers for tasks.")!, "inventory-led second pattern");
            h.False((bool)h.InvokeStatic(v, "IsInventoryLedOpening", "Use Demo when formatting dates.")!, "non-inventory opening");
            h.True((bool)h.InvokeStatic(v, "HasNamespaceProblemFraming", "Use Demo when formatting dates without punctuation")!, "problem framing without punctuation");
            h.True((bool)h.InvokeStatic(v, "HasNamespaceProblemFraming", "Use Demo when formatting dates.")!, "problem framing with punctuation");
            h.False((bool)h.InvokeStatic(v, "HasNamespaceProblemFraming", "The Demo namespace provides types.")!, "inventory fails problem framing");
            h.False((bool)h.InvokeStatic(v, "HasNamespaceProblemFraming", "Formatting dates in memory.")!, "plain statement fails problem framing");

            h.Equal("start-code-then-navigation", (string?)h.InvokeStatic(v, "NormalizeNamespaceRhetoricalSkeleton", "Start with `Alpha` and then explore `Beta`."), "rhetorical start-then");
            h.Equal("namespace-helps-you|use-it-when|conditional-start-code", (string?)h.InvokeStatic(v, "NormalizeNamespaceRhetoricalSkeleton", "The `Demo` namespace helps you manage streams. Use it when buffering matters. If you handle HTTP bodies, start with `Reader`."), "rhetorical namespace-helps-you");
            h.Equal<string?>(null, (string?)h.InvokeStatic(v, "NormalizeNamespaceRhetoricalSkeleton", "Use the `Demo` namespace when parsing. The namespace helps keep pipelines clean. Choose this namespace when throughput matters."), "rhetorical third frame returns null when no start-then");
            h.Equal<string?>(null, (string?)h.InvokeStatic(v, "NormalizeNamespaceRhetoricalSkeleton", "Ordinary unique prose explaining a specific domain problem."), "no rhetorical skeleton");

            var repReport = h.New(reportType);
            var repList = new List<(string Namespace, string Path, string Fingerprint)>
            {
                ("Demo.A", "a.md", "rhetorical:start-code-then-navigation"),
                ("Demo.A", "a.md", "rhetorical:start-code-then-navigation"),
                ("Demo.B", "b.md", "rhetorical:start-code-then-navigation"),
                ("Demo.C", "c.md", "lexical:shared skeleton repeated across three namespaces here"),
                ("Demo.D", "d.md", "lexical:shared skeleton repeated across three namespaces here"),
                ("Demo.E", "e.md", "lexical:shared skeleton repeated across three namespaces here"),
                ("Demo.F", "f.md", "lexical:only two namespaces should not trigger repetition"),
                ("Demo.G", "g.md", "lexical:only two namespaces should not trigger repetition")
            };
            h.InvokeStatic(v, "ValidateNamespaceProseRepetition", repList, repReport);
            h.Equal(5, ErrorCodes(repReport).Count, "2 rhetorical + 3 lexical repetition errors");
            h.True(ErrorMessages(repReport).Any(m => m.Contains("rhetorical frame")), "rhetorical frame wording");
            h.True(ErrorMessages(repReport).Any(m => m.Contains("prose skeleton")), "prose skeleton wording");

            // 10. ValidateApiIncludePlacement
            var outsideMd = Path.Combine(tempDir, "README.md");
            var typeCleanMd = Path.Combine(typesDir, "Demo.Clean.md");
            var typeBadMd = Path.Combine(typesDir, "Demo.Bad.md");
            var nsBeforeMd = Path.Combine(nsDir, "Demo.Before.md");
            var nsAfterHeadingMd = Path.Combine(nsDir, "Demo.AfterHeading.md");
            var nsAfterFenceMd = Path.Combine(nsDir, "Demo.AfterFence.md");
            var nsEscapedMd = Path.Combine(nsDir, "Demo.Escaped.md");
            var includeFiles = new List<string> { outsideMd, typeCleanMd, typeBadMd, nsBeforeMd, nsAfterHeadingMd, nsAfterFenceMd, nsEscapedMd };
            var includeTexts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                [Path.GetFullPath(outsideMd)] = "[!INCLUDE [ok](inc.md)]",
                [Path.GetFullPath(typeCleanMd)] = "---\nuid: Demo.Clean\n---\nNo include here.",
                [Path.GetFullPath(typeBadMd)] = "---\nuid: Demo.Bad\n---\n[!INCLUDE [bad](../../includes/availability.md)]",
                [Path.GetFullPath(nsBeforeMd)] = "---\nuid: Demo.Before\n---\n[!INCLUDE [ok](../../includes/availability.md)]\n## Examples\n```csharp\nvar x = 1;\n```",
                [Path.GetFullPath(nsAfterHeadingMd)] = "---\nuid: Demo.AfterHeading\n---\n## Examples\n[!INCLUDE [bad](../../includes/availability.md)]",
                [Path.GetFullPath(nsAfterFenceMd)] = "---\nuid: Demo.AfterFence\n---\n```cs\nvar x = 1;\n```\n[!INCLUDE [bad](../../includes/availability.md)]",
                [Path.GetFullPath(nsEscapedMd)] = "---\nuid: Demo.Escaped\n---\n## Examples\n\\[!INCLUDE [escaped](inc.md)]\n[!INCLUDE not-valid"
            };
            var rInc = h.New(reportType);
            h.InvokeStatic(v, "ValidateApiIncludePlacement", tempDir, docfxWs, includeFiles, MakeReader(includeTexts), rInc);
            h.Equal(3, ErrorCodes(rInc).Count, "3 invalid API include placements");
            h.True(ErrorMessages(rInc).Any(m => m.Contains("outside `api/namespaces/`")), "outside namespaces message");
            h.True(ErrorMessages(rInc).Any(m => m.Contains("after the examples begin")), "after examples message");

            // 11. ValidateXrefMemberLinks, IsXrefMemberUid, EmitXrefMemberLinkDiagnostic
            var nsKnown = MakeNs("Demo.Known");
            ((HashSet<string>)h.GetObj(nsKnown, "TypeUids")!).Add("Demo.Known.Widget");
            var nsList = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(nsType))!;
            nsList.Add(nsKnown);
            var targetList = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(apiTargetType))!;
            var apiModel = h.New(apiModelType, nsList, targetList);
            h.Equal(0, ((IList)h.GetObj(apiModel, "RequiredExampleTargets")!).Count, "ApiModel.RequiredExampleTargets");

            var xrefEmptyMd = Path.Combine(tempDir, "empty-xref.md");
            var xrefMd = Path.Combine(tempDir, "xrefs.md");
            var xrefFiles = new List<string> { xrefEmptyMd, xrefMd };
            var xrefText = """
                Valid ns: [Demo.Known](xref:Demo.Known)
                Valid type: [Widget](xref:Demo.Known.Widget)
                Valid bare: <xref:SingleSegment>
                Method paren: [Call](xref:Demo.Known.Widget.Run(System.String))
                Method encoded: [Enc](xref:Demo.Known.Widget.Stop%28System.Int32%29)
                Method encoded dup: <xref:Demo.Known.Widget.Stop%28System.Int32%29>
                Inline method: <xref:Demo.Known.Widget.Go(System.Boolean)>
                Property member: [Prop](xref:Demo.Known.Widget.Count)
                Property duplicate: [Prop2](xref:Demo.Known.Widget.Count)
                Inline property: <xref:Demo.Known.Widget.Title>
                """;
            var xrefTexts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                [Path.GetFullPath(xrefEmptyMd)] = "",
                [Path.GetFullPath(xrefMd)] = xrefText
            };

            // BuildBacked with siteBaseUrl
            var rXrefBuilt = h.New(reportType);
            h.InvokeStatic(v, "ValidateXrefMemberLinks", tempDir, xrefFiles, MakeReader(xrefTexts), "https://docs.example.test", apiModel, Enum.Parse(apiModelSourceType, "BuildBacked"), rXrefBuilt);
            h.Equal(5, ErrorCodes(rXrefBuilt).Count, "BuildBacked flags 3 method + 2 property xrefs (deduped)");
            h.True(ErrorMessages(rXrefBuilt).All(m => m.Contains("https://docs.example.test/xrefmap.yml")), "siteBaseUrl guidance present");

            // SourceScan without siteBaseUrl
            var rXrefSource = h.New(reportType);
            h.InvokeStatic(v, "ValidateXrefMemberLinks", tempDir, xrefFiles, MakeReader(xrefTexts), null, apiModel, Enum.Parse(apiModelSourceType, "SourceScan"), rXrefSource);
            h.Equal(3, ErrorCodes(rXrefSource).Count, "SourceScan flags only 3 method xrefs");
            h.True(ErrorMessages(rXrefSource).All(m => m.Contains("Set `build.sitemap.baseUrl`")), "fallback guidance when siteBaseUrl null");

            // Direct IsXrefMemberUid empty string branch
            h.False((bool)h.InvokeStatic(v, "IsXrefMemberUid", "", new HashSet<string>(), new HashSet<string>(), Enum.Parse(apiModelSourceType, "BuildBacked"))!, "empty uid returns false");
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }
}


internal static class ExampleQualityValidationTests
{
    public static void Run(DocfxTestHost h)
    {
        var v = h.Type("DocfxExampleQualityValidator");
        var sectionType = h.Type("OverwriteSection");
        var apiTargetType = h.Type("ApiTargetInfo");
        var apiTargetKindType = h.Type("ApiTargetKind");
        var qualityResultType = h.Type("ExampleQualityResult");

        var typeKind = Enum.Parse(apiTargetKindType, "Type");
        var extKind = Enum.Parse(apiTargetKindType, "ExtensionMethod");

        object MakeSection(string uid, string body, bool mapped = true, string file = "C:\\repo\\.docfx\\api\\types\\Demo.md") =>
            h.New(sectionType, file, uid, body, mapped, 1, 1);

        object MakeTarget(string uid, string ns, object kind, string displayName, string? declaringTypeUid = null) =>
            h.New(apiTargetType, uid, ns, kind, displayName, declaringTypeUid);

        object EvalQuality(object section, object target, IReadOnlyList<string>? related = null, Delegate? indirectMatcher = null) =>
            h.InvokeStatic(v, "ValidateExampleQuality", section, target, related ?? Array.Empty<string>(), indirectMatcher)!;

        // 1. ExampleQualityResult.Success + properties + DescribeExtensionCandidates
        var successObj = qualityResultType.GetProperty("Success", BindingFlags.Public | BindingFlags.Static)!.GetValue(null)!;
        h.True(h.Get<bool>(successObj, "Valid"), "ExampleQualityResult.Success.Valid");
        h.Equal(int.MaxValue, h.Get<int>(successObj, "Priority"), "ExampleQualityResult.Success.Priority");
        h.Equal<string?>(null, h.GetObj(successObj, "Code") as string, "ExampleQualityResult.Success.Code");
        h.Equal<string?>(null, h.GetObj(successObj, "Message") as string, "ExampleQualityResult.Success.Message");

        var emptySections = Activator.CreateInstance(typeof(List<>).MakeGenericType(sectionType))!;
        var emptyResults = Activator.CreateInstance(typeof(List<>).MakeGenericType(qualityResultType))!;
        var noneDesc = (string)h.InvokeStatic(v, "DescribeExtensionCandidates", emptySections, emptyResults, "C:\\repo")!;
        h.Contains("none found", noneDesc, "DescribeExtensionCandidates empty");

        var candSections = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(sectionType))!;
        var candResults = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(qualityResultType))!;
        string?[] stageCodes = ["EXAMPLE_MISSING", "EXTENSION_EXAMPLE_NOT_INVOKED", "EXAMPLE_REFLECTION_ONLY", null, "EXAMPLE_PLACEHOLDER"];
        for (var i = 0; i < stageCodes.Length; i++)
        {
            candSections.Add(MakeSection($"Demo.S{i}", "body", true, $"C:\\repo\\f{i}.md"));
            candResults.Add(h.New(qualityResultType, stageCodes[i] is null, stageCodes[i], "msg", 10));
        }
        var stagesDesc = (string)h.InvokeStatic(v, "DescribeExtensionCandidates", candSections, candResults, "C:\\repo")!;
        h.Contains("no C# fence", stagesDesc, "DescribeExtensionCandidates EXAMPLE_MISSING");
        h.Contains("fence present but method never invoked", stagesDesc, "DescribeExtensionCandidates EXTENSION_EXAMPLE_NOT_INVOKED");
        h.Contains("reflection/metadata lookup instead of a call", stagesDesc, "DescribeExtensionCandidates EXAMPLE_REFLECTION_ONLY");
        h.Contains("(valid)", stagesDesc, "DescribeExtensionCandidates valid");
        h.Contains("(EXAMPLE_PLACEHOLDER)", stagesDesc, "DescribeExtensionCandidates fallback code");

        // 2. NormalizeExampleStructure
        h.Equal(string.Empty, (string)h.InvokeStatic(v, "NormalizeExampleStructure", "Plain text without code")!, "empty code structure");
        var skelA = (string)h.InvokeStatic(v, "NormalizeExampleStructure", "```csharp\n// comment\nvar alpha = new Widget(42, 3.14, \"hello\");\nreturn alpha.Run();\n```")!;
        var skelB = (string)h.InvokeStatic(v, "NormalizeExampleStructure", "```csharp\nvar beta = new Gadget(99, 1.5, \"world\");\nreturn beta.Execute();\n```")!;
        h.Equal(skelA, skelB, "structurally identical examples normalize identically");

        // 3. IsExampleCandidate
        var typeTarget = MakeTarget("Demo.Widget", "Demo", typeKind, "Widget");
        var extTarget = MakeTarget("Demo.WidgetExtensions.ToText(Demo.Widget)", "Demo", extKind, "ToText", "Demo.WidgetExtensions");
        h.True((bool)h.InvokeStatic(v, "IsExampleCandidate", MakeSection("Demo.Widget", ""), typeTarget)!, "exact type UID match");
        h.False((bool)h.InvokeStatic(v, "IsExampleCandidate", MakeSection("Demo.Other", ""), typeTarget)!, "non-matching type UID");
        h.True((bool)h.InvokeStatic(v, "IsExampleCandidate", MakeSection("Demo.WidgetExtensions.ToText(Demo.Widget)", ""), extTarget)!, "exact ext UID match");
        h.True((bool)h.InvokeStatic(v, "IsExampleCandidate", MakeSection("Demo.WidgetExtensions", ""), extTarget)!, "declaring type match");
        h.True((bool)h.InvokeStatic(v, "IsExampleCandidate", MakeSection("Demo", ""), extTarget)!, "namespace match for extension");
        h.False((bool)h.InvokeStatic(v, "IsExampleCandidate", MakeSection("Other.Ns", ""), extTarget)!, "non-matching extension");

        // 4. ValidateExampleQuality: missing fence, mapped vs summary-embedded
        var goodLead = "Configure a widget instance for a realistic worker request and print the formatted response to the console.";
        var rNoFence = EvalQuality(MakeSection("Demo.Widget", goodLead, mapped: true), typeTarget);
        h.Equal("EXAMPLE_MISSING", h.Get<string>(rNoFence, "Code"), "missing C# fence");

        var rSummaryMapped = EvalQuality(MakeSection("Demo.Widget", $"Intro text.\n\n## Examples\n\n{goodLead}\n\n```csharp\nvar w = new Widget();\nConsole.WriteLine(w.Format());\n```", mapped: false), typeTarget);
        h.True(h.Get<bool>(rSummaryMapped, "Valid"), "summary-mapped section extracts Examples section");

        // 5. Application assembly collapse (ManagedApplicationFixture`1 and ApplicationTest`2)
        var managedFixtureTarget = MakeTarget("Codebelt.Extensions.Xunit.Hosting.ManagedApplicationFixture`1", "Codebelt.Extensions.Xunit.Hosting", typeKind, "ManagedApplicationFixture");
        var appTestTarget = MakeTarget("Codebelt.Extensions.Xunit.Hosting.ApplicationTest`2", "Codebelt.Extensions.Xunit.Hosting", typeKind, "ApplicationTest");
        var collapsedCode = """
            using Codebelt.Extensions.Xunit.Hosting;
            public class Program { }
            public class MyTest : ApplicationTest<Program, ManagedApplicationFixture<Program>>
            {
                public void Run() => Console.WriteLine(typeof(ManagedApplicationFixture<Program>));
            }
            """;
        var rCollapsed1 = EvalQuality(MakeSection("Codebelt.Extensions.Xunit.Hosting.ManagedApplicationFixture`1", $"{goodLead}\n\n```csharp\n{collapsedCode}\n```"), managedFixtureTarget);
        h.Equal("EXAMPLE_APPLICATION_ASSEMBLY_COLLAPSED", h.Get<string>(rCollapsed1, "Code"), "collapsed ManagedApplicationFixture");
        var rCollapsed2 = EvalQuality(MakeSection("Codebelt.Extensions.Xunit.Hosting.ApplicationTest`2", $"{goodLead}\n\n```csharp\n{collapsedCode}\n```"), appTestTarget);
        h.Equal("EXAMPLE_APPLICATION_ASSEMBLY_COLLAPSED", h.Get<string>(rCollapsed2, "Code"), "collapsed ApplicationTest");

        var nonCollapsedCode = """
            using Codebelt.Extensions.Xunit.Hosting;
            public class MyTest : ApplicationTest<ExternalApp, ManagedApplicationFixture<ExternalApp>>
            {
                public void Run() => Console.WriteLine(new ManagedApplicationFixture<ExternalApp>().ToString());
            }
            """;
        var rNonCollapsed = EvalQuality(MakeSection("Codebelt.Extensions.Xunit.Hosting.ManagedApplicationFixture`1", $"{goodLead}\n\n```csharp\n{nonCollapsedCode}\n```"), managedFixtureTarget);
        h.True(h.Get<bool>(rNonCollapsed, "Valid"), "non-collapsed ManagedApplicationFixture passes");

        // FindLocalApplicationEntryPoint: all syntax branches
        h.Equal("AppEntry", (string?)h.InvokeStatic(v, "FindLocalApplicationEntryPoint", "using OtherAlias = System.String;\nusing Codebelt.Extensions.Xunit.Hosting;\nclass AppEntry {}\nclass T : ApplicationTest<AppEntry, ManagedApplicationFixture<AppEntry>> {}"), "unqualified imported fixture with prior alias");
        h.Equal<string?>(null, (string?)h.InvokeStatic(v, "FindLocalApplicationEntryPoint", "using static int[];\nusing (int, int);"), "non-name using directive handled safely");
        h.Equal("AppEntry", (string?)h.InvokeStatic(v, "FindLocalApplicationEntryPoint", "class AppEntry {}\nclass T : ApplicationTest<AppEntry, global::Codebelt.Extensions.Xunit.Hosting.ManagedApplicationFixture<AppEntry>> {}"), "global-qualified fixture");
        h.Equal<string?>(null, (string?)h.InvokeStatic(v, "FindLocalApplicationEntryPoint", "class AppEntry {}\nclass T : ApplicationTest<AppEntry, ManagedApplicationFixture<AppEntry>> {}"), "unimported fixture ignored");
        h.Equal<string?>(null, (string?)h.InvokeStatic(v, "FindLocalApplicationEntryPoint", "class AppEntry {}\nclass T : ApplicationTest<AppEntry, Other.Ns.ManagedApplicationFixture<AppEntry>> {}"), "wrong namespace qualifier ignored");
        h.Equal<string?>(null, (string?)h.InvokeStatic(v, "FindLocalApplicationEntryPoint", "using Codebelt.Extensions.Xunit.Hosting;\nclass AppEntry {}\nclass T { ManagedApplicationFixture<AppEntry> F; }"), "fixture outside base type ignored");
        h.Equal<string?>(null, (string?)h.InvokeStatic(v, "FindLocalApplicationEntryPoint", "using Codebelt.Extensions.Xunit.Hosting;\nclass AppEntry {}\nclass T : OtherBase<AppEntry, ManagedApplicationFixture<AppEntry>> {}"), "fixture under non-ApplicationTest base ignored");
        h.Equal<string?>(null, (string?)h.InvokeStatic(v, "FindLocalApplicationEntryPoint", "using Codebelt.Extensions.Xunit.Hosting;\nclass AppEntry {}\nclass T : ApplicationTest<ManagedApplicationFixture<AppEntry>, AppEntry> {}"), "fixture in wrong type arg position ignored");
        h.Equal<string?>(null, (string?)h.InvokeStatic(v, "FindLocalApplicationEntryPoint", "using Codebelt.Extensions.Xunit.Hosting;\nclass T : ApplicationTest<Ns.AppEntry, ManagedApplicationFixture<Ns.AppEntry>> {}"), "non-identifier entry point ignored");
        h.Equal<string?>(null, (string?)h.InvokeStatic(v, "FindLocalApplicationEntryPoint", "using Codebelt.Extensions.Xunit.Hosting;\nclass T : ApplicationTest<ExternalApp, ManagedApplicationFixture<ExternalApp>> {}"), "external unresolved entry point ignored");
        h.Equal<string?>(null, (string?)h.InvokeStatic(v, "FindLocalApplicationEntryPoint", "using Codebelt.Extensions.Xunit.Hosting;\nusing AppEntry = System.String;\nclass AppEntry {}\nclass T : ApplicationTest<AppEntry, ManagedApplicationFixture<AppEntry>> {}"), "aliased entry point ignored");
        h.Equal<string?>(null, (string?)h.InvokeStatic(v, "FindLocalApplicationEntryPoint", "using Codebelt.Extensions.Xunit.Hosting;\nclass ManagedApplicationFixture<T> {}\nclass AppEntry {}\nclass T : ApplicationTest<AppEntry, ManagedApplicationFixture<AppEntry>> {}"), "local ManagedApplicationFixture type ignored");

        // 6. Runtime type name outcome & placeholder checks
        var rRuntimeName = EvalQuality(MakeSection("Demo.Widget", $"{goodLead}\n\n```csharp\nvar w = new Widget();\nConsole.WriteLine(w.GetType().Name);\n```"), typeTarget);
        h.Equal("EXAMPLE_RUNTIME_TYPE_NAME_OUTCOME", h.Get<string>(rRuntimeName, "Code"), "GetType().Name rejected");

        var rPlaceholder1 = EvalQuality(MakeSection("Demo.Widget", "Demonstrates the documented type in a snippet.\n\n```csharp\nvar w = new Widget();\nConsole.WriteLine(w.Format());\n```"), typeTarget);
        h.Equal("EXAMPLE_PLACEHOLDER", h.Get<string>(rPlaceholder1, "Code"), "placeholder prose rejected");

        var rPlaceholder2 = EvalQuality(MakeSection("Demo.Widget", $"{goodLead}\n\n```csharp\nclass DocumentedTypeExample {{ void Run() {{ var w = new Widget(); Console.WriteLine(w.Format()); }} }}\n```"), typeTarget);
        h.Equal("EXAMPLE_PLACEHOLDER", h.Get<string>(rPlaceholder2, "Code"), "placeholder class name rejected");

        var rPlaceholder3 = EvalQuality(MakeSection("Demo.Widget", $"{goodLead}\n\n```csharp\nclass WidgetExampleHelper {{ public string Describe() => new Widget().Format(); }}\n```"), typeTarget);
        h.Equal("EXAMPLE_PLACEHOLDER", h.Get<string>(rPlaceholder3, "Code"), "Example Describe() scaffold rejected");

        // 7. Empty Program stub for application entry point targets
        var webFactoryTarget = MakeTarget("Demo.WebApplicationFactory", "Demo", typeKind, "WebApplicationFactory");
        var rEmptyStub = EvalQuality(MakeSection("Demo.WebApplicationFactory", $"{goodLead}\n\n```csharp\nvar f = new WebApplicationFactory<Program>();\nConsole.WriteLine(f.CreateClient());\npublic partial class Program {{ }}\n```"), webFactoryTarget);
        h.Equal("EXAMPLE_EMPTY_ENTRY_POINT_STUB", h.Get<string>(rEmptyStub, "Code"), "empty Program stub rejected");
        h.True((bool)h.InvokeStatic(v, "HasEmptyProgramStub", "class T : App<Program, int> {} record Program;")!, "HasEmptyProgramStub <Program, ...>");
        h.True((bool)h.InvokeStatic(v, "HasEmptyProgramStub", "class T : App<int, Program> {} struct Program {}")!, "HasEmptyProgramStub <..., Program>");
        h.False((bool)h.InvokeStatic(v, "HasEmptyProgramStub", "var x = new WebApplicationFactory<Startup>(); class Program {}")!, "HasEmptyProgramStub without <Program> arg");
        h.False((bool)h.InvokeStatic(v, "HasEmptyProgramStub", "var x = new WebApplicationFactory<Program>(); class Program { static void Main() {} }")!, "non-empty Program allowed");

        // 8. ExtensionMethod target paths
        var rExtRefl = EvalQuality(MakeSection("Demo.WidgetExtensions", $"{goodLead}\n\n```csharp\nvar t = Type.GetType(\"Demo.WidgetExtensions\");\nConsole.WriteLine(t);\n```"), extTarget);
        h.Equal("EXAMPLE_REFLECTION_ONLY", h.Get<string>(rExtRefl, "Code"), "extension reflection-only");

        var rExtRefl2 = EvalQuality(MakeSection("Demo.WidgetExtensions", $"{goodLead}\n\n```csharp\nvar t = typeof(string).Assembly.GetType(\"Demo.WidgetExtensions\");\nConsole.WriteLine(t);\n```"), extTarget);
        h.Equal("EXAMPLE_REFLECTION_ONLY", h.Get<string>(rExtRefl2, "Code"), "extension Assembly.GetType reflection-only");

        var rExtNotInvoked = EvalQuality(MakeSection("Demo.WidgetExtensions", $"{goodLead}\n\n```csharp\nvar w = new Widget();\nConsole.WriteLine(w.Format());\n```"), extTarget);
        h.Equal("EXTENSION_EXAMPLE_NOT_INVOKED", h.Get<string>(rExtNotInvoked, "Code"), "extension not invoked");

        var rExtQualified = EvalQuality(MakeSection("Demo.WidgetExtensions", $"{goodLead}\n\n```csharp\nvar w = new Widget();\nvar s = System.Text.Json.JsonSerializer.Serialize(w.ToText());\nConsole.WriteLine(s);\n```"), extTarget);
        h.Equal("EXAMPLE_FULLY_QUALIFIED_FRAMEWORK_TYPE", h.Get<string>(rExtQualified, "Code"), "extension fully qualified framework type");

        var rExtBadLead = EvalQuality(MakeSection("Demo.WidgetExtensions", "Short.\n\n```csharp\nvar w = new Widget();\nConsole.WriteLine(w.ToText());\n```"), extTarget);
        h.Equal("EXAMPLE_LEAD_MISSING", h.Get<string>(rExtBadLead, "Code"), "extension missing lead");

        var rExtGood = EvalQuality(MakeSection("Demo.WidgetExtensions", $"{goodLead}\n\n```csharp\nvar w = new Widget();\nConsole.WriteLine(w.ToText());\n```"), extTarget);
        h.True(h.Get<bool>(rExtGood, "Valid"), "valid extension example");

        // 9. Type target paths: reflection-only, not-used, metadata-only, default-placeholder, forwarding-scaffold, no-observable-outcome, extension-block lead, framework-qualified, narrative, valid
        var rTypeRefl = EvalQuality(MakeSection("Demo.Widget", $"{goodLead}\n\n```csharp\nvar t = Assembly.GetType(\"Demo.Other\");\nConsole.WriteLine(t);\n```"), typeTarget);
        h.Equal("EXAMPLE_REFLECTION_ONLY", h.Get<string>(rTypeRefl, "Code"), "type reflection-only");

        var rTypeNotUsed = EvalQuality(MakeSection("Demo.Widget", $"{goodLead}\n\n```csharp\nConsole.WriteLine(\"hello\");\n```"), typeTarget);
        h.Equal("EXAMPLE_TARGET_NOT_USED", h.Get<string>(rTypeNotUsed, "Code"), "type not used");

        var rTypeMetaOnly = EvalQuality(MakeSection("Demo.Widget", $"{goodLead}\n\n```csharp\nConsole.WriteLine(typeof(Widget));\nConsole.WriteLine(nameof(Widget));\n```"), typeTarget);
        h.Equal("EXAMPLE_TARGET_NOT_USED", h.Get<string>(rTypeMetaOnly, "Code"), "type metadata-only");

        var rDefaultHolder = EvalQuality(MakeSection("Demo.Widget", $"{goodLead}\n\n```csharp\nclass Holder {{ public Widget Item {{ get; set; }} = default!; void Show() => Console.WriteLine(Item); }}\n```"), typeTarget);
        h.Equal("EXAMPLE_DEFAULT_PLACEHOLDER", h.Get<string>(rDefaultHolder, "Code"), "default! holder rejected");
        h.False((bool)h.InvokeStatic(v, "IsDefaultTargetHolder", "class Holder { public Widget Item { get; set; } = default!; Widget Build() => new Widget(); }", "Widget")!, "constructed target not default placeholder");
        h.False((bool)h.InvokeStatic(v, "IsDefaultTargetHolder", "class Holder { public Widget Item = default!; Widget Build() => new();", "Widget")!, "target-typed new() not default placeholder");

        var rForwarding2 = EvalQuality(MakeSection("Demo.Widget", $"{goodLead}\n\n```csharp\nclass Wrapper {{ Widget A(Widget w) => w.One(); Widget B(Widget w) => w.Two(); }}\n```"), typeTarget);
        h.Equal("EXAMPLE_FORWARDING_SCAFFOLD", h.Get<string>(rForwarding2, "Code"), "2-forwarder scaffold rejected");
        h.False((bool)h.InvokeStatic(v, "IsForwardingScaffold", "class W { int A(int x) => x.ToString(); }")!, "1 forwarder allowed");
        h.False((bool)h.InvokeStatic(v, "IsForwardingScaffold", "class W { void A() { var x = 1; } int B(int x) => x.Foo(); int C(int x) => x.Bar(); }")!, "statement body prevents forwarding scaffold");
        h.False((bool)h.InvokeStatic(v, "IsForwardingScaffold", "class W { int A(int x) => x.Foo(); int B(int x) => x.Bar(); var y = 1; }")!, "2 forwarders with local allowed");
        h.True((bool)h.InvokeStatic(v, "IsForwardingScaffold", "class W { int A(int x) => x.Foo(); int B(int x) => x.Bar(); int C(int x) => x.Baz(); var y = 1; }")!, "3 forwarders without stmt/init/output rejected");
        h.False((bool)h.InvokeStatic(v, "IsForwardingScaffold", "class W { int A(int x) => x.Foo(); int B(int x) => x.Bar(); int C(int x) => x.Baz(); Widget D() => new Widget { Name = \"x\" }; }")!, "3 forwarders with initializer allowed");
        h.False((bool)h.InvokeStatic(v, "IsForwardingScaffold", "class W { int A(int x) => x.Foo(); int B(int x) => x.Bar(); int C(int x) => x.Baz(); void D() => Console.WriteLine(1); }")!, "3 forwarders with Console output allowed");

        var rNoOutcome = EvalQuality(MakeSection("Demo.Widget", $"{goodLead}\n\n```csharp\nWidget Create() => new Widget();\n```"), typeTarget);
        h.Equal("EXAMPLE_NO_OBSERVABLE_OUTCOME", h.Get<string>(rNoOutcome, "Code"), "no observable outcome rejected");
        h.True((bool)h.InvokeStatic(v, "HasObservableOutcome", "var w = new Widget { Name = \"demo\" };")!, "initializer is observable outcome");
        h.True((bool)h.InvokeStatic(v, "HasObservableOutcome", "await RunAsync();")!, "await is observable outcome");
        h.True((bool)h.InvokeStatic(v, "HasObservableOutcome", "Debug.WriteLine(x);")!, "Debug output is observable outcome");

        // Extension-container language focus (with relatedExtensionMethods)
        var rExtLangFocus = EvalQuality(
            MakeSection("Demo.WidgetExtensions", $"These helpers are declared via C# 14 extension blocks for strings.\n\n```csharp\nvar s = \"hi\".ToText();\nConsole.WriteLine(s);\n```"),
            typeTarget,
            ["ToText"]);
        h.Equal("EXAMPLE_EXTENSION_CONTAINER_LANGUAGE_FOCUS", h.Get<string>(rExtLangFocus, "Code"), "extension-block language focus rejected");
        h.False((bool)h.InvokeStatic(v, "HasExtensionBlockSyntaxLedProse", (string?)null)!, "null prose not extension-block led");
        h.True((bool)h.InvokeStatic(v, "HasExtensionBlockSyntaxLedProse", "Provides C# 14 extension blocks for arrays.")!, "C# 14 extension block pattern");
        h.False((bool)h.InvokeStatic(v, "HasExtensionBlockSyntaxLedProse", "Formats incoming text payloads before persisting them to storage.")!, "task-led prose allowed");

        var rExtRelValid = EvalQuality(
            MakeSection("Demo.WidgetExtensions", $"{goodLead}\n\n```csharp\nvar s = \"hi\".ToText();\nConsole.WriteLine(s);\n```"),
            typeTarget,
            ["ToText"]);
        h.True(h.Get<bool>(rExtRelValid, "Valid"), "related extension invocation satisfies type target");

        var rTypeQualified = EvalQuality(
            MakeSection("Demo.Widget", $"{goodLead}\n\n```csharp\nusing System.Text;\nglobal using System.IO;\nnamespace Demo;\nvar w = new Widget();\nvar j = Microsoft.Extensions.Primitives.StringValues.Empty;\nConsole.WriteLine(w.Format());\n```"),
            typeTarget);
        h.Equal("EXAMPLE_FULLY_QUALIFIED_FRAMEWORK_TYPE", h.Get<string>(rTypeQualified, "Code"), "type example framework qualification rejected");

        var rTypeBadLead = EvalQuality(
            MakeSection("Demo.Widget", "Too brief.\n\n```csharp\nvar w = new Widget();\nConsole.WriteLine(w.Format());\n```"),
            typeTarget);
        h.Equal("EXAMPLE_LEAD_MISSING", h.Get<string>(rTypeBadLead, "Code"), "type example short lead rejected");

        var rTypeAdvBadLead = EvalQuality(
            MakeSection("Demo.Widget", "Shows how a widget formats an incoming payload.\n\n```csharp\nvar w = new Widget();\nConsole.WriteLine(w.Format());\n```\n\n```csharp\nvar w2 = new Widget();\nConsole.WriteLine(w2.Format());\n```"),
            typeTarget);
        h.Equal("EXAMPLE_ADVANCED_LEAD_MISSING", h.Get<string>(rTypeAdvBadLead, "Code"), "advanced multi-fence example without context lead rejected");

        var rTypeAdvGoodLead = EvalQuality(
            MakeSection("Demo.Widget", "First build the widget with its configuration options. Then format the payload and write the result.\n\n```csharp\nvar w = new Widget();\nConsole.WriteLine(w.Format());\n```\n\n```csharp\nvar w2 = new Widget();\nConsole.WriteLine(w2.Format());\n```"),
            typeTarget);
        h.True(h.Get<bool>(rTypeAdvGoodLead, "Valid"), "advanced multi-fence example with 2-sentence lead passes");

        // 10. Lead/narrative & advanced helper edge cases
        var skipIntroBody = "\n\n[!INCLUDE [a](a.md)]\n\n<!-- comment -->\n\n# Heading\n\n```csharp\ncode\n```\n\n|a|b|\n\nAvailability: Demo\n\nRelated: Other\n\nReal leading paragraph across\ntwo lines.";
        h.Equal("Real leading paragraph across two lines.", (string?)h.InvokeStatic(v, "ExtractLeadingNarrativeParagraph", skipIntroBody), "ExtractLeadingNarrativeParagraph skips directives and collapses whitespace");
        h.Equal<string?>(null, (string?)h.InvokeStatic(v, "ExtractLeadingNarrativeParagraph", "# Only heading\n\nAvailability: Demo"), "ExtractLeadingNarrativeParagraph null when none");
        h.Equal("Only prose without fence.", (string?)h.InvokeStatic(v, "ExtractExampleLeadParagraph", "Only prose without fence."), "ExtractExampleLeadParagraph without fence");

        h.False((bool)h.InvokeStatic(v, "IsMeaningfulExampleLead", (string?)null)!, "null lead");
        h.False((bool)h.InvokeStatic(v, "IsMeaningfulExampleLead", "This TODO example explains how the documented API runs.")!, "placeholder lead");
        h.False((bool)h.InvokeStatic(v, "IsMeaningfulExampleLead", "Too few words here.")!, "short lead");
        h.True((bool)h.InvokeStatic(v, "IsMeaningfulExampleLead", "Configure a worker pipeline and write the formatted message to standard output.")!, "meaningful lead");

        var thirtyFiveLines = string.Join("\n", Enumerable.Range(1, 35).Select(i => $"var v{i} = {i};"));
        h.True((bool)h.InvokeStatic(v, "IsAdvancedExample", new List<string> { thirtyFiveLines })!, ">=35 lines is advanced");
        h.True((bool)h.InvokeStatic(v, "IsAdvancedExample", new List<string> { "class A {}\nstruct B {}\nrecord C();" })!, ">=3 type decls is advanced");
        var twentyHostLines = "var s = new ServiceCollection();\n" + string.Join("\n", Enumerable.Range(1, 19).Select(i => $"var v{i} = {i};"));
        h.True((bool)h.InvokeStatic(v, "IsAdvancedExample", new List<string> { twentyHostLines })!, ">=20 lines with ServiceCollection is advanced");
        var twentyPlainLines = string.Join("\n", Enumerable.Range(1, 20).Select(i => $"var v{i} = {i};"));
        h.False((bool)h.InvokeStatic(v, "IsAdvancedExample", new List<string> { twentyPlainLines })!, "20 plain lines not advanced");

        h.False((bool)h.InvokeStatic(v, "HasAdvancedExampleContext", (string?)null)!, "null advanced context");
        h.True((bool)h.InvokeStatic(v, "HasAdvancedExampleContext", "Configure the host builder when registering background workers so that incoming orders flow through the full processing pipeline without dropping state")!, "16+ words with context keyword");
        h.False((bool)h.InvokeStatic(v, "HasAdvancedExampleContext", "One long single sentence with sixteen plain ordinary words that never mentions any concrete technical topic at all")!, "16+ words without context keyword");
        h.False((bool)h.InvokeStatic(v, "HasAdvancedExampleContext", "Configure the pipeline quickly")!, "<16 words single sentence");

        // 11. Indirect consumer API matcher callback (true and false outcomes)
        var matcherDelegateType = typeof(Func<,,>).MakeGenericType(apiTargetType, typeof(List<string>), typeof(bool));
        var alwaysTrueMethod = typeof(ExampleQualityValidationTests).GetMethod(nameof(MatchIndirectAlwaysTrue), BindingFlags.Static | BindingFlags.NonPublic)!
            .MakeGenericMethod(apiTargetType);
        var alwaysFalseMethod = typeof(ExampleQualityValidationTests).GetMethod(nameof(MatchIndirectAlwaysFalse), BindingFlags.Static | BindingFlags.NonPublic)!
            .MakeGenericMethod(apiTargetType);
        var alwaysTrue = Delegate.CreateDelegate(matcherDelegateType, alwaysTrueMethod);
        var alwaysFalse = Delegate.CreateDelegate(matcherDelegateType, alwaysFalseMethod);

        var indirectTarget = MakeTarget("Demo.IndirectWidget", "Demo", typeKind, "IndirectWidget");
        var rIndirectOk = EvalQuality(
            MakeSection("Demo.IndirectWidget", $"{goodLead}\n\n```csharp\nusing Demo;\nvar w = \"alpha\".CreateIndirectWidget();\nConsole.WriteLine(w.Label);\n```"),
            indirectTarget,
            null,
            alwaysTrue);
        h.True(h.Get<bool>(rIndirectOk, "Valid"), "indirect consumer API matcher true satisfies type target");

        var rIndirectMiss = EvalQuality(
            MakeSection("Demo.IndirectWidget", $"{goodLead}\n\n```csharp\nConsole.WriteLine(\"unrelated\");\n```"),
            indirectTarget,
            null,
            alwaysFalse);
        h.Equal("EXAMPLE_TARGET_NOT_USED", h.Get<string>(rIndirectMiss, "Code"), "indirect consumer API matcher false still fails");
    }

    private static bool MatchIndirectAlwaysTrue<TTarget>(TTarget target, List<string> codeBlocks) => true;

    private static bool MatchIndirectAlwaysFalse<TTarget>(TTarget target, List<string> codeBlocks) => false;
}


internal static class BehavioralEvidenceTests
{
    public static void Run(DocfxTestHost h)
    {
        var v = h.Type("DocfxBehavioralEvidence");
        var sectionType = h.Type("OverwriteSection");
        var fenceType = h.Type("SampleFence");
        var candidateType = h.Type("ConsumerApiCandidateReport");

        static JsonElement ParseJson(string json)
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.Clone();
        }

        object MakeCandidate(
            string identity,
            string declaringType = "Demo.ReaderExtensions",
            string ns = "Demo",
            string methodName = "CreateReader",
            string owningPackage = "Demo.Core",
            string sourceLocation = "src/Demo.Core/ReaderExtensions.cs:14",
            string scope = "direct",
            string kind = "extension-factory",
            bool eligible = true,
            string? relatedSymbol = null)
        {
            var c = h.New(candidateType);
            h.Set(c, "MethodIdentity", identity);
            h.Set(c, "DeclaringType", declaringType);
            h.Set(c, "Namespace", ns);
            h.Set(c, "MethodName", methodName);
            h.Set(c, "IsExtensionMethod", true);
            h.Set(c, "ExtendedType", "System.String");
            h.Set(c, "OwningPackage", owningPackage);
            h.Set(c, "OwningProject", "src/Demo.Core/Demo.Core.csproj");
            h.Set(c, "SourceLocation", sourceLocation);
            h.Set(c, "RelationshipScope", scope);
            h.Set(c, "RelationshipKind", kind);
            h.Set(c, "IndirectUsageEligible", eligible);
            h.Set(c, "RelatedSymbol", relatedSymbol);
            h.Set(c, "Evidence", "returns Demo.TokenReader");
            return c;
        }

        object MakeCandidateList(params object[] items)
        {
            var list = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(candidateType))!;
            foreach (var item in items) { list.Add(item); }
            return list;
        }

        // 0. ReadJsonString & ReadJsonStringArray
        var sampleObj = ParseJson("""{"s":"val","n":42,"arr":[" a "," ",99,"b"],"notArr":"x"}""");
        h.Equal("val", (string?)h.InvokeStatic(v, "ReadJsonString", sampleObj, "s"), "ReadJsonString string");
        h.Equal<string?>(null, (string?)h.InvokeStatic(v, "ReadJsonString", sampleObj, "n"), "ReadJsonString non-string");
        h.Equal<string?>(null, (string?)h.InvokeStatic(v, "ReadJsonString", sampleObj, "missing"), "ReadJsonString missing");
        var arrRes = (List<string>)h.InvokeStatic(v, "ReadJsonStringArray", sampleObj, "arr")!;
        h.Equal("a,b", string.Join(",", arrRes), "ReadJsonStringArray trims and skips blank/non-string");
        h.Equal(0, ((List<string>)h.InvokeStatic(v, "ReadJsonStringArray", sampleObj, "notArr")!).Count, "ReadJsonStringArray non-array");
        h.Equal(0, ((List<string>)h.InvokeStatic(v, "ReadJsonStringArray", sampleObj, "missing")!).Count, "ReadJsonStringArray missing");

        // 1. ResolveSectionBodyForFence
        var sections = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(sectionType))!;
        sections.Add(h.New(sectionType, "a.md", "Demo.A", "Body A", true, 5, 12));
        sections.Add(h.New(sectionType, "a.md", "Demo.B", "Body B open-ended", true, 20, 0));
        var fInA = h.New(fenceType, "a.md", 0, 8, "var x = 1;");
        var fInB = h.New(fenceType, "a.md", 1, 25, "var y = 2;");
        var fOutside = h.New(fenceType, "a.md", 2, 2, "var z = 3;");
        h.Equal("Body A", (string)h.InvokeStatic(v, "ResolveSectionBodyForFence", sections, fInA, "Full")!, "matching bounded section");
        h.Equal("Body B open-ended", (string)h.InvokeStatic(v, "ResolveSectionBodyForFence", sections, fInB, "Full")!, "matching BodyEndLine==0 section");
        h.Equal("Full", (string)h.InvokeStatic(v, "ResolveSectionBodyForFence", sections, fOutside, "Full")!, "fallback to full markdown");

        // 2. ComputeClaimSha256 & ComputeSha256Hex
        var hashA = (string)h.InvokeStatic(v, "ComputeSha256Hex", "hello")!;
        h.Equal("2CF24DBA5FB0A30E26E83B2AC5B9E29E1B161E5C1FA7425E73043362938B9824", hashA, "SHA-256 hex uppercase");

        var claim1 = (string)h.InvokeStatic(v, "ComputeClaimSha256",
            "Expected output:   \r\n<!-- docfx-run-actions:start -->\n<div>btn1</div>\n<!-- docfx-run-actions:end -->\r```csharp\nConsole.WriteLine(1);\n```\n```text\nok\n```\t")!;
        var claim2 = (string)h.InvokeStatic(v, "ComputeClaimSha256",
            "Expected output:\n<!-- docfx-run-actions:start -->\n<div>btn2</div>\n<!-- docfx-run-actions:end -->\n```cs\nConsole.WriteLine(999);\n```\n```text\nok\n```")!;
        var claim3 = (string)h.InvokeStatic(v, "ComputeClaimSha256",
            "Expected output:\n```text\nchanged\n```")!;
        h.Equal(claim1, claim2, "run-actions block, trailing spaces, EOLs, and C# fence edits do not alter claimSha256");
        h.True(claim1 != claim3, "non-C# expected output fence edit invalidates claimSha256");

        // 3. CanonicalizeJsonElement
        var canonA = (string)h.InvokeStatic(v, "CanonicalizeJsonElement", ParseJson("""{"b":2,"a":[true,null,"x",{"z":1,"y":2}]}"""))!;
        var canonB = (string)h.InvokeStatic(v, "CanonicalizeJsonElement", ParseJson("""{"a":[true,null,"x",{"y":2,"z":1}],"b":2}"""))!;
        h.Equal(canonA, canonB, "canonical JSON sorts object keys recursively while preserving array order");

        // 4. AppendRecipeDependencyFingerprint
        var sb = new StringBuilder();
        h.InvokeStatic(v, "AppendRecipeDependencyFingerprint", sb, null, ParseJson("123"));
        h.Equal(string.Empty, sb.ToString(), "null and non-object entries append nothing");

        var richSettings = ParseJson("""
        {
          "repository": "acme/repo",
          "commit": "abc123",
          "project": "src/App.csproj",
          "test": "AppTest",
          "framework": "net10.0",
          "image": "mcr.microsoft.com/dotnet/sdk:10.0",
          "csrunImage": "ghcr.io/codebeltnet/csrun:10",
          "manifest": {
            "framework": "net9.0",
            "sdk": "Microsoft.NET.Sdk",
            "dependsOn": ["Z.Pkg", "A.Pkg", 42]
          },
          "hostHarness": {
            "framework": "net8.0",
            "sdk": "Microsoft.NET.Sdk.Web",
            "dependsOn": ["B.Pkg"]
          }
        }
        """);
        var emptyManifestObj = ParseJson("""{"manifest": {}, "hostHarness": {}}""");
        h.InvokeStatic(v, "AppendRecipeDependencyFingerprint", sb, richSettings, emptyManifestObj);
        var fpText = sb.ToString();
        h.Contains("settings.repository=acme/repo", fpText, "repository fingerprinted");
        h.Contains("settings.commit=abc123", fpText, "commit fingerprinted");
        h.Contains("settings.csrunImage=ghcr.io/codebeltnet/csrun:10", fpText, "csrunImage fingerprinted");
        h.Contains("settings.manifest.framework=net9.0", fpText, "manifest framework fingerprinted");
        h.Contains("settings.manifest.sdk=Microsoft.NET.Sdk", fpText, "manifest sdk fingerprinted");
        h.Contains("settings.manifest.dependsOn=A.Pkg;Z.Pkg", fpText, "dependsOn sorted and non-strings ignored");
        h.Contains("settings.hostHarness.framework=net8.0", fpText, "hostHarness framework fingerprinted");
        h.Contains("settings.hostHarness.dependsOn=B.Pkg", fpText, "hostHarness dependsOn fingerprinted");

        // 5. ClassifyBehavioralTopology: every branch
        (string Topology, bool Applicable, List<string> Transports) Classify(
            JsonElement? settings, JsonElement? manifest, bool hasSampleContext, bool standalone, bool isTest)
        {
            var res = h.InvokeStatic(v, "ClassifyBehavioralTopology", settings, manifest, hasSampleContext, standalone, isTest)!;
            var t = res.GetType();
            return (
                (string)t.GetField("Item1")!.GetValue(res)!,
                (bool)t.GetField("Item2")!.GetValue(res)!,
                (List<string>)t.GetField("Item3")!.GetValue(res)!
            );
        }

        // Settings: intrinsicLimitation
        var cIntrinsic = Classify(ParseJson("""{"intrinsicLimitation":"Requires hardware HSM"}"""), null, false, true, false);
        h.Equal("intrinsic", cIntrinsic.Topology, "intrinsic topology");
        h.False(cIntrinsic.Applicable, "intrinsic not execution applicable");
        h.Equal(0, cIntrinsic.Transports.Count, "intrinsic has no transports");

        // Settings: repository + unsupportedTransports (one valid reason, one blank ignored) + net48 framework
        var cRepoNet48 = Classify(
            ParseJson("""{"repository":"acme/demo","framework":"net48","unsupportedTransports":{"native":" ","custom":"reason"}}"""),
            null, false, false, false);
        h.Equal("repository", cRepoNet48.Topology, "settings repository topology");
        h.True(cRepoNet48.Applicable, "repository executable");
        h.Equal("native", string.Join(",", cRepoNet48.Transports), "net48 excludes docker, blank unsupported reason ignored");

        // Settings: mode=host with framework from hostHarness (net472 -> native only)
        var cHostMode = Classify(
            ParseJson("""{"mode":"host","hostHarness":{"framework":"net472"}}"""),
            null, false, false, false);
        h.Equal("host", cHostMode.Topology, "settings mode=host");
        h.Equal("native", string.Join(",", cHostMode.Transports), "hostHarness net472 excludes docker");

        // Settings: hostHarness object without mode=host + unsupported native -> docker only
        var cHostHarness = Classify(
            ParseJson("""{"hostHarness":{"entry":"Program.cs"},"unsupportedTransports":{"native":"Linux container only"}}"""),
            null, false, false, false);
        h.Equal("host", cHostHarness.Topology, "settings hostHarness object");
        h.Equal("docker", string.Join(",", cHostHarness.Transports), "unsupported native leaves docker");

        // Settings: manifest.mode == test vs console + framework from settings.manifest
        var cSettingsTest = Classify(
            ParseJson("""{"manifest":{"mode":"test","framework":"net10.0"}}"""),
            null, false, false, false);
        h.Equal("standalone-test", cSettingsTest.Topology, "settings manifest test");
        h.Equal("native,docker", string.Join(",", cSettingsTest.Transports), "net10.0 allows native and docker");

        var cSettingsConsole = Classify(
            ParseJson("""{"manifest":{"mode":"console"}}"""),
            ParseJson("""{"framework":"net48","transports":["native","docker","native","",123]}"""),
            false, false, false);
        h.Equal("standalone-console", cSettingsConsole.Topology, "settings manifest console");
        h.Equal("native", string.Join(",", cSettingsConsole.Transports), "manifest explicit transports deduped & filtered by net48");

        // Manifest explicit transports all filtered out -> fallback to BuildTransports default (empty when both unsupported)
        var cAllUnsupported = Classify(
            ParseJson("""{"repository":"x","unsupportedTransports":{"native":"no","docker":"no"}}"""),
            ParseJson("""{"transports":["native","docker"]}"""),
            false, false, false);
        h.Equal(0, cAllUnsupported.Transports.Count, "all transports unsupported yields empty list");

        // Manifest strategies: repository, host, standalone (test, console, missing nested manifest) + framework from manifest.manifest
        var cManRepo = Classify(null, ParseJson("""{"strategy":"repository","manifest":{"framework":"net48"}}"""), false, false, false);
        h.Equal("repository", cManRepo.Topology, "manifest strategy repository");
        h.Equal("native", string.Join(",", cManRepo.Transports), "manifest.manifest net48 excludes docker");

        var cManHost = Classify(null, ParseJson("""{"strategy":"host"}"""), false, false, false);
        h.Equal("host", cManHost.Topology, "manifest strategy host");
        h.Equal("native,docker", string.Join(",", cManHost.Transports), "manifest host default transports");

        var cManStandaloneTest = Classify(null, ParseJson("""{"strategy":"standalone","manifest":{"mode":"test"}}"""), false, false, false);
        h.Equal("standalone-test", cManStandaloneTest.Topology, "manifest standalone test");

        var cManStandaloneConsole = Classify(null, ParseJson("""{"strategy":"standalone"}"""), false, false, false);
        h.Equal("standalone-console", cManStandaloneConsole.Topology, "manifest standalone without nested manifest defaults console");

        var cManStandaloneNullManifest = Classify(null, ParseJson("""{"strategy":"standalone","manifest":null}"""), false, false, false);
        h.Equal("standalone-console", cManStandaloneNullManifest.Topology, "manifest standalone with non-object manifest defaults console");

        // Context / syntax fallbacks (settings object with no matching keys falls through to manifest/context/syntax)
        var cProjectBound = Classify(ParseJson("{}"), ParseJson("""{"strategy":"unknown"}"""), true, true, true);
        h.Equal("project-bound", cProjectBound.Topology, "sample context yields project-bound");
        h.False(cProjectBound.Applicable, "project-bound not execution applicable");

        var cSyntaxTest = Classify(null, null, false, false, true);
        h.Equal("standalone-test", cSyntaxTest.Topology, "test syntax fallback");
        h.True(cSyntaxTest.Applicable, "test syntax executable");

        var cSyntaxConsole = Classify(null, null, false, true, false);
        h.Equal("standalone-console", cSyntaxConsole.Topology, "standalone syntax fallback");
        h.True(cSyntaxConsole.Applicable, "standalone syntax executable");

        var cLibrary = Classify(null, null, false, false, false);
        h.Equal("library-snippet", cLibrary.Topology, "library-snippet fallback");
        h.False(cLibrary.Applicable, "library-snippet not executable");

        // 6. CountOpenBehavioralFindings
        h.Equal(0, (int)h.InvokeStatic(v, "CountOpenBehavioralFindings", ParseJson("{}"))!, "no findings property");
        h.Equal(0, (int)h.InvokeStatic(v, "CountOpenBehavioralFindings", ParseJson("""{"findings":"not-array"}"""))!, "non-array findings");
        var mixedFindings = ParseJson("""
        {
          "findings": [
            "Open string finding",
            "   ",
            42,
            {"id":"F1","resolved":true},
            {"id":"F2","status":"resolved"},
            {"id":"F3","status":"repaired"},
            {"id":"F4","status":"already-resolved"},
            {"id":"F5","status":"inapplicable"},
            {"id":"F6","status":"open"},
            {"id":"F7"}
          ]
        }
        """);
        h.Equal(3, (int)h.InvokeStatic(v, "CountOpenBehavioralFindings", mixedFindings)!, "counts open string + 2 open objects");

        // 7. IsSubstantiveBehavioralText
        h.False((bool)h.InvokeStatic(v, "IsSubstantiveBehavioralText", null, 4)!, "null text");
        h.False((bool)h.InvokeStatic(v, "IsSubstantiveBehavioralText", "   ", 4)!, "whitespace text");
        h.False((bool)h.InvokeStatic(v, "IsSubstantiveBehavioralText", "abc", 4)!, "below min length");
        h.False((bool)h.InvokeStatic(v, "IsSubstantiveBehavioralText", "looks good!", 4)!, "placeholder rejected");
        h.False((bool)h.InvokeStatic(v, "IsSubstantiveBehavioralText", "N/A", 2)!, "N/A rejected");
        h.True((bool)h.InvokeStatic(v, "IsSubstantiveBehavioralText", "Parses JSON tokens into fields.", 8)!, "substantive text accepted");

        // 8. IsTransportOnlyObservation
        h.True((bool)h.InvokeStatic(v, "IsTransportOnlyObservation", "Process exited with exit code 0.")!, "exit code 0 rejected");
        h.True((bool)h.InvokeStatic(v, "IsTransportOnlyObservation", "Native and docker transports verified.")!, "transports verified rejected");
        h.True((bool)h.InvokeStatic(v, "IsTransportOnlyObservation", "cached native verification is green")!, "cached status rejected");
        h.False((bool)h.InvokeStatic(v, "IsTransportOnlyObservation", "Console printed 'Sum=42' matching the expected arithmetic output.")!, "concrete behavior accepted");

        // 9. ContainsCaseInsensitiveIdentifier, ReferencesAnyCandidate, HasSubstantiveAssessmentRationale, HasRecordedConsumerApiAssessment
        h.False((bool)h.InvokeStatic(v, "ContainsCaseInsensitiveIdentifier", "hello world", "")!, "empty identifier false");
        h.False((bool)h.InvokeStatic(v, "ContainsCaseInsensitiveIdentifier", "MyCreateReaderEx _CreateReader CreateReader_2", "CreateReader")!, "boundary rejects embedded identifiers");
        h.True((bool)h.InvokeStatic(v, "ContainsCaseInsensitiveIdentifier", "MyCreateReaderEx then call createreader(x)", "CreateReader")!, "skips embedded match and matches standalone identifier");

        var cand1 = MakeCandidate("Demo.ReaderExtensions.CreateReader(System.String)");
        var candNoColon = MakeCandidate("Demo.Other.Build()", declaringType: "Demo.Other", methodName: "Build", sourceLocation: "BuilderFile.cs");
        var candEmptyLoc = MakeCandidate("Demo.Bare.Run()", declaringType: "Demo.Bare", methodName: "Run", sourceLocation: "");
        var cands = MakeCandidateList(cand1);

        h.False((bool)h.InvokeStatic(v, "ReferencesAnyCandidate", "  ", cands)!, "blank text references nothing");
        h.True((bool)h.InvokeStatic(v, "ReferencesAnyCandidate", "Assessed Demo.ReaderExtensions.CreateReader(System.String) directly.", cands)!, "matches MethodIdentity");
        h.True((bool)h.InvokeStatic(v, "ReferencesAnyCandidate", "Checked CreateReader helper before composing.", cands)!, "matches MethodName");
        h.True((bool)h.InvokeStatic(v, "ReferencesAnyCandidate", "Reviewed ReaderExtensions implementation.", cands)!, "matches DeclaringType simple name");
        h.True((bool)h.InvokeStatic(v, "ReferencesAnyCandidate", "Inspected ReaderExtensions.cs source file.", cands)!, "matches SourceLocation file name with :line");
        h.True((bool)h.InvokeStatic(v, "ReferencesAnyCandidate", "Checked BuilderFile.cs directly.", MakeCandidateList(candNoColon))!, "matches SourceLocation without colon");
        h.False((bool)h.InvokeStatic(v, "ReferencesAnyCandidate", "Unrelated text with no match.", MakeCandidateList(candEmptyLoc))!, "no match with empty SourceLocation");

        h.False((bool)h.InvokeStatic(v, "HasSubstantiveAssessmentRationale", "short", cands)!, "rationale < 20 chars false");
        h.False((bool)h.InvokeStatic(v, "HasSubstantiveAssessmentRationale", "src/Demo.Core/ReaderExtensions.cs:14 CreateReader Demo.Core ok verified", cands)!, "candidate tokens and stopwords alone < 4 words");
        h.True((bool)h.InvokeStatic(v, "HasSubstantiveAssessmentRationale", "Reviewed CreateReader in src/Demo.Core/ReaderExtensions.cs:14; lower-level composition is intentional because callers configure custom buffer pools.", cands)!, "substantive rationale >= 4 words");

        // HasRecordedConsumerApiAssessment: authoritativeEvidence, consumerApiAssessment, resolved finding early return, unresolved finding skipped, non-object skipped, empty resolved finding skipped
        h.True((bool)h.InvokeStatic(v, "HasRecordedConsumerApiAssessment",
            ParseJson("""{"authoritativeEvidence":"Reviewed CreateReader; lower-level composition is intentional because custom streaming options are demonstrated."}"""),
            cands)!, "assessed via authoritativeEvidence");
        h.True((bool)h.InvokeStatic(v, "HasRecordedConsumerApiAssessment",
            ParseJson("""{"consumerApiAssessment":"Evaluated ReaderExtensions and retained direct constructor because the page documents lifecycle disposal semantics."}"""),
            cands)!, "assessed via consumerApiAssessment");
        h.True((bool)h.InvokeStatic(v, "HasRecordedConsumerApiAssessment",
            ParseJson("""{"findings":["str",{"id":"F_FALSE","resolved":false,"notes":"CreateReader skipped because of custom buffer ownership."},{"id":"F0","status":"open","notes":"CreateReader skipped because of custom buffer ownership."},{"id":"F1","status":"resolved"},{"id":"F2","resolved":true,"rationale":"Evaluated CreateReader and retained direct construction because the documented type exposes custom streaming controls."}]}"""),
            cands)!, "assessed via resolved finding (early return)");
        h.True((bool)h.InvokeStatic(v, "HasRecordedConsumerApiAssessment",
            ParseJson("""{"findings":[{"status":"inapplicable","summary":"Evaluated CreateReader and retained direct construction because the page documents low-level buffer allocation."}]}"""),
            cands)!, "assessed via inapplicable finding status");
        h.True((bool)h.InvokeStatic(v, "HasRecordedConsumerApiAssessment",
            ParseJson("""{"authoritativeEvidence":"Lower-level composition is intentional because custom streaming options are required.","findings":[{"resolved":true,"notes":"CreateReader"}]}"""),
            cands)!, "combined authoritativeEvidence + resolved finding satisfies assessment");
        h.False((bool)h.InvokeStatic(v, "HasRecordedConsumerApiAssessment",
            ParseJson("""{"authoritativeEvidence":"General source review completed without mentioning alternatives."}"""),
            cands)!, "unreferenced candidate fails assessment");
    }
}


internal static class BehavioralInventoryTests
{
    public static void Run(DocfxTestHost h)
    {
        var v = h.Type("DocfxValidator");
        var wsType = h.NestedType("DocfxValidator", "ValidationWorkspace");
        var projectInfoType = h.NestedType("DocfxValidator", "ProjectInfo");
        var packetType = h.NestedType("DocfxValidator", "ProjectPacket");
        var gitStateType = h.NestedType("DocfxValidator", "GitState");
        var scopePlanType = h.NestedType("DocfxValidator", "ScopePlan");
        var sessionType = h.NestedType("DocfxValidator", "ConsumerApiDiscoverySession");
        var apiModelType = h.Type("ApiModel");
        var nsInfoType = h.Type("NamespaceInfo");
        var apiTargetType = h.Type("ApiTargetInfo");
        var apiTargetKindType = h.Type("ApiTargetKind");
        var sectionType = h.Type("OverwriteSection");
        var skipEntryType = h.NestedType("DocfxValidator", "ApprovedSkipEntry");

        var tempDir = Path.Combine(Path.GetTempPath(), "docfx-beh-inv-unit-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var docfxWs = Path.Combine(tempDir, ".docfx");
            var typesDir = Path.Combine(docfxWs, "api", "types");
            var nsDir = Path.Combine(docfxWs, "api", "namespaces");
            var srcA = Path.Combine(tempDir, "src", "Demo.Core");
            var srcB = Path.Combine(tempDir, "src", "Demo.Dep");
            var srcBad = Path.Combine(tempDir, "src", "Demo.Bad");
            var srcApp = Path.Combine(tempDir, "app", "Demo.App");
            Directory.CreateDirectory(typesDir);
            Directory.CreateDirectory(nsDir);
            Directory.CreateDirectory(srcA);
            Directory.CreateDirectory(srcB);
            Directory.CreateDirectory(srcBad);
            Directory.CreateDirectory(srcApp);

            File.WriteAllText(Path.Combine(tempDir, "Directory.Packages.props"), "<Project />");

            var projAPath = Path.Combine(srcA, "Demo.Core.csproj");
            var projBPath = Path.Combine(srcB, "Demo.Dep.csproj");
            var projBadPath = Path.Combine(srcBad, "Demo.Bad.csproj");
            var projMissingPath = Path.Combine(tempDir, "src", "Missing", "Missing.csproj");
            var projAppPath = Path.Combine(srcApp, "Demo.App.csproj");

            // Project A <-> Project B cycle + duplicate ref + blank Include ref
            File.WriteAllText(projAPath, """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                  <ItemGroup>
                    <ProjectReference Include="..\Demo.Dep\Demo.Dep.csproj" />
                    <ProjectReference Include="..\Demo.Dep\Demo.Dep.csproj" />
                    <ProjectReference Include="   " />
                    <ProjectReference />
                  </ItemGroup>
                </Project>
                """);
            File.WriteAllText(projBPath, """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                  <ItemGroup>
                    <ProjectReference Include="..\Demo.Core\Demo.Core.csproj" />
                  </ItemGroup>
                </Project>
                """);
            File.WriteAllText(projBadPath, "<Project><Broken");
            File.WriteAllText(projAppPath, "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>");

            File.WriteAllText(Path.Combine(srcA, "TokenReader.cs"), """
                namespace Demo.Core;

                public sealed class TokenReader
                {
                    public TokenReader(string input) => Input = input;
                    public string Input { get; }
                }

                public static class TokenReaderExtensions
                {
                    public static TokenReader CreateReader(this string input) => new TokenReader(input);
                }
                """);
            File.WriteAllText(Path.Combine(srcA, "PlainModel.cs"), """
                namespace Demo.Core;

                public sealed class PlainModel
                {
                    public string Name { get; set; } = string.Empty;
                }
                """);
            File.WriteAllText(Path.Combine(srcB, "Helper.cs"), "namespace Demo.Dep; public static class Helper {}");
            var appProgPath = Path.Combine(srcApp, "Program.cs");
            File.WriteAllText(appProgPath, "using System;\nConsole.WriteLine(\"bound\");\n");

            // Markdown files covering:
            // - Type with 2 fences (matched by exampleId + unmatched ordinal 2)
            // - Type matched by uid|sourceSha256
            // - Type matched by sole uid (ordinal 1)
            // - Context-bound example
            // - Standalone Main + top-level + Fact + Theory + syntax error + library snippet
            // - Namespace page (uid == ns)
            // - No-fence page (skipped)
            // - Frontmatter-less page (owner.Uid == null)
            var mdReader = Path.Combine(typesDir, "Demo.Core.TokenReader.md");
            File.WriteAllText(mdReader, """
                ---
                uid: Demo.Core.TokenReader
                example: *content
                ---
                Demonstrates reading tokens.

                ```csharp
                using System;
                using Demo.Core;
                var reader = "abc".CreateReader();
                Console.WriteLine(reader.Input);
                ```

                Second snippet:

                ```csharp
                public static class Runner { public static void Main() => System.Console.WriteLine("main"); }
                ```
                """);

            var mdHashMatch = Path.Combine(typesDir, "Demo.Core.PlainModel.md");
            var hashSnippet = "var model = new PlainModel();\nSystem.Console.WriteLine(model.Name);";
            var hashSnippetSha = (string)h.InvokeStatic(h.Type("DocfxBehavioralEvidence"), "ComputeSha256Hex", hashSnippet)!;
            File.WriteAllText(mdHashMatch, $"""
                ---
                uid: Demo.Core.PlainModel
                example: *content
                ---
                Plain model usage.

                ```csharp
                {hashSnippet}
                ```
                """);

            var mdSole = Path.Combine(typesDir, "Demo.Core.SoleType.md");
            File.WriteAllText(mdSole, """
                ---
                uid: Demo.Core.SoleType
                example: *content
                ---
                Sole UID settings match and Fact test.

                ```csharp
                using Xunit;
                public class SoleTests { [Fact] public void Works() {} }
                ```
                """);

            var mdBound = Path.Combine(typesDir, "Demo.Core.BoundType.md");
            File.WriteAllText(mdBound, """
                ---
                uid: Demo.Core.BoundType
                example: *content
                ---
                Maintained source binding.

                ```csharp
                // docfx-context: app/Demo.App/Demo.App.csproj
                // docfx-source: app/Demo.App/Program.cs
                using System;
                Console.WriteLine("bound");
                ```
                """);

            var mdSyntax = Path.Combine(typesDir, "Demo.Bad.BrokenType.md");
            File.WriteAllText(mdSyntax, """
                ---
                uid: Demo.Bad.BrokenType
                example: *content
                ---
                Syntax error and library snippet.

                ```csharp
                class Broken { void M(
                ```

                ```csharp
                public class LibOnly { public int Value => 1; }
                ```
                """);

            var mdNs = Path.Combine(nsDir, "Demo.Core.md");
            File.WriteAllText(mdNs, """
                ---
                uid: Demo.Core
                summary: *content
                ---
                Namespace overview with code.

                ```csharp
                using Xunit;
                public class NsTests { [TheoryAttribute] public void T() {} }
                ```
                """);

            var mdNoFence = Path.Combine(typesDir, "Demo.Empty.md");
            File.WriteAllText(mdNoFence, "---\nuid: Demo.Empty\n---\nNo fences here.\n");

            var mdNoUid = Path.Combine(typesDir, "Unowned.md");
            File.WriteAllText(mdNoUid, "Just a standalone fence without frontmatter.\n\n```csharp\nSystem.Console.WriteLine(42);\n```\n");

            var mdMultiSection = Path.Combine(typesDir, "Demo.Core.Multi.md");
            File.WriteAllText(mdMultiSection, """
                Preamble snippet before first overwrite section:

                ```csharp
                System.Console.WriteLine("Pre");
                ```

                ---
                uid: Demo.Core.MultiA
                example: *content
                ---
                First section.

                ```csharp
                System.Console.WriteLine("A");
                ```

                ---
                uid: Demo.Core.MultiB
                example: *content
                ---
                Second section.

                ```csharp
                System.Console.WriteLine("B");
                ```
                """);

            // Settings & manifest JSON
            var settingsPath = Path.Combine(docfxWs, "run-actions.settings.json");
            var manifestPath = Path.Combine(docfxWs, "run-actions.manifest.json");
            File.WriteAllText(settingsPath, $$"""
            {
              "examples": [
                { "exampleId": "Demo.Core.TokenReader#1", "uid": "Demo.Core.TokenReader", "manifest": { "mode": "console", "framework": "net10.0" } },
                { "exampleId": "Demo.Core.TokenReader#1", "uid": "Demo.Core.TokenReader", "manifest": { "mode": "test" } },
                { "exampleId": " ", "uid": "Demo.Core.PlainModel", "sourceSha256": "{{hashSnippetSha}}", "repository": "acme/demo" },
                { "uid": "Demo.Core.PlainModel", "sourceSha256": "OTHER", "repository": "acme/other" },
                { "uid": "Demo.Core.SoleType", "manifest": { "mode": "test" } },
                { "uid": " " }
              ]
            }
            """);
            File.WriteAllText(manifestPath, """
            {
              "examples": [
                { "exampleId": "Demo.Core.TokenReader#1", "strategy": "standalone", "transports": ["native", "docker"] },
                { "exampleId": "  ", "strategy": "host" }
              ]
            }
            """);

            object MakeProjectInfo(string path, string asm, bool isTest = false, string? pkg = null) =>
                h.New(projectInfoType, path, asm, new List<string> { "net10.0" }, isTest, pkg ?? asm);

            var pCore = MakeProjectInfo(projAPath, "Demo.Core");
            var pDep = MakeProjectInfo(projBPath, "Demo.Dep");
            var pBad = MakeProjectInfo(projBadPath, "Demo.Bad");
            var pMissing = MakeProjectInfo(projMissingPath, "Missing");
            var allProjects = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(projectInfoType))!;
            allProjects.Add(pCore);
            allProjects.Add(pDep);
            allProjects.Add(pBad);
            allProjects.Add(pMissing);

            var libProjects = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(projectInfoType))!;
            libProjects.Add(pCore);
            libProjects.Add(pDep);
            libProjects.Add(pBad);
            libProjects.Add(pMissing);

            object MakeWs(List<string> mdFiles)
            {
                var ws = Activator.CreateInstance(wsType, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, null, null)!;
                h.Set(ws, "RepoRoot", tempDir);
                h.Set(ws, "DocfxPath", Path.Combine(docfxWs, "docfx.json"));
                h.Set(ws, "DocfxWorkspace", docfxWs);
                h.Set(ws, "Projects", allProjects);
                h.Set(ws, "LibraryProjects", libProjects);
                h.Set(ws, "MarkdownFiles", mdFiles);
                h.Set(ws, "MarkdownTextByPath", new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));
                h.Set(ws, "OverwriteSections", Activator.CreateInstance(typeof(List<>).MakeGenericType(sectionType))!);
                h.Set(ws, "SkipAllowlistEntries", Activator.CreateInstance(typeof(List<>).MakeGenericType(skipEntryType))!);

                var nsMap = (IDictionary)h.GetObj(ws, "NamespaceProjects")!;
                var coreList = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(projectInfoType))!;
                coreList.Add(pCore);
                nsMap["Demo.Core"] = coreList;
                nsMap["Demo"] = coreList;
                var badList = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(projectInfoType))!;
                badList.Add(pBad);
                badList.Add(pMissing);
                nsMap["Demo.Bad"] = badList;
                return ws;
            }

            var allMdFiles = new List<string> { mdReader, mdHashMatch, mdSole, mdBound, mdSyntax, mdNs, mdNoFence, mdNoUid, mdMultiSection };
            var ws = MakeWs(allMdFiles);

            // ApiModel with Type target (and duplicate + ExtensionMethod target to cover filter & TryAdd)
            var typeKind = Enum.Parse(apiTargetKindType, "Type");
            var extKind = Enum.Parse(apiTargetKindType, "ExtensionMethod");
            var targetList = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(apiTargetType))!;
            targetList.Add(h.New(apiTargetType, "Demo.Core.TokenReader", "Demo.Core", typeKind, "TokenReader", null));
            targetList.Add(h.New(apiTargetType, "Demo.Core.TokenReader", "Demo.Core", typeKind, "TokenReader", null));
            targetList.Add(h.New(apiTargetType, "Demo.Core.TokenReaderExtensions.CreateReader(System.String)", "Demo.Core", extKind, "CreateReader", "Demo.Core.TokenReaderExtensions"));
            var nsList = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(nsInfoType))!;
            var apiModel = h.New(apiModelType, nsList, targetList);

            var consumerSession = h.New(sessionType, ws, null);
            var gitState = h.New(gitStateType);
            ((HashSet<string>)h.GetObj(gitState, "Unstaged")!).Add(Path.GetFullPath(mdSole));
            var fullScope = h.New(scopePlanType);
            var packets = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(packetType))!;

            // Lock Helper.cs exclusively so HashFileIfExists hits the UNREADABLE catch branch!
            IList fullInventory;
            using (var lockStream = new FileStream(Path.Combine(srcB, "Helper.cs"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                fullInventory = (IList)h.InvokeStatic(v, "BuildBehavioralExampleInventory",
                    ws, docfxWs, tempDir, fullScope, packets, gitState, null, apiModel, consumerSession)!;
            }

            // 9 files -> mdNoFence skipped; 12 fences total
            h.Equal(12, fullInventory.Count, "full inventory collects all 12 fences");

            // First item must be ChangedPriority=true (mdSole)
            var firstItem = fullInventory[0]!;
            h.True(h.Get<bool>(firstItem, "ChangedPriority"), "dirty file sorted first");
            h.Equal("Demo.Core.SoleType#1", h.Get<string>(firstItem, "ExampleId"), "sole-UID exampleId");
            h.Equal("Demo.Core.SoleType", h.Get<string>(firstItem, "Uid"), "sole-UID uid");
            h.Equal(1, h.Get<int>(firstItem, "FenceOrdinal"), "sole-UID ordinal");
            h.True(h.Get<int>(firstItem, "StartLine") > 0, "StartLine populated");
            h.Equal("standalone-test", h.Get<string>(firstItem, "ExecutionTopology"), "sole-UID matched settings manifest test");
            h.True(h.Get<bool>(firstItem, "ExecutionApplicable"), "ExecutionApplicable true");
            h.Equal(2, h.Get<List<string>>(firstItem, "ApplicableTransports").Count, "ApplicableTransports native+docker");
            h.True(h.Get<string>(firstItem, "SourceSha256").Length == 64, "SourceSha256");
            h.True(h.Get<string>(firstItem, "ClaimSha256").Length == 64, "ClaimSha256");
            h.True(h.Get<string>(firstItem, "DependencySha256").Length == 64, "DependencySha256");
            h.True(h.Get<string>(firstItem, "RecipeSha256").Length == 64, "RecipeSha256");

            // TokenReader#1 has discovered consumer API candidate CreateReader AND invoked it!
            var reader1 = fullInventory.Cast<object>().Single(x => h.Get<string>(x, "ExampleId") == "Demo.Core.TokenReader#1");
            h.True(((IList)h.GetObj(reader1, "ConsumerApiCandidates")!).Count > 0, "consumer API candidates discovered for TokenReader");
            h.True(!string.IsNullOrEmpty(h.GetObj(reader1, "ConsumerApiCandidatesSha256") as string), "ConsumerApiCandidatesSha256 populated");
            h.True(h.Get<HashSet<string>>(reader1, "InvokedConsumerApiIdentities").Count > 0, "CreateReader matched as invoked");

            // PlainModel#1 matched by uid|sourceSha256 -> repository topology; synthesized typeTarget had 0 candidates
            var plainItem = fullInventory.Cast<object>().Single(x => h.Get<string>(x, "ExampleId") == "Demo.Core.PlainModel#1");
            h.Equal("repository", h.Get<string>(plainItem, "ExecutionTopology"), "PlainModel matched settings by uid|sourceSha256");
            h.Equal<string?>(null, h.GetObj(plainItem, "ConsumerApiCandidatesSha256") as string, "no consumer API candidates for PlainModel");

            // BoundType#1 -> project-bound
            var boundItem = fullInventory.Cast<object>().Single(x => h.Get<string>(x, "ExampleId") == "Demo.Core.BoundType#1");
            h.Equal("project-bound", h.Get<string>(boundItem, "ExecutionTopology"), "context-bound topology");

            // BrokenType#1 (syntax error) and BrokenType#2 (library) -> library-snippet
            var broken1 = fullInventory.Cast<object>().Single(x => h.Get<string>(x, "ExampleId") == "Demo.Bad.BrokenType#1");
            h.Equal("library-snippet", h.Get<string>(broken1, "ExecutionTopology"), "syntax error falls back to library-snippet");

            // Demo.Core#1 (namespace page with TheoryAttribute) -> standalone-test
            var nsItem = fullInventory.Cast<object>().Single(x => h.Get<string>(x, "ExampleId") == "Demo.Core#1");
            h.Equal("standalone-test", h.Get<string>(nsItem, "ExecutionTopology"), "namespace page TheoryAttribute standalone-test");

            // Unowned.md (no frontmatter -> uidKey falls back to relFile)
            h.True(fullInventory.Cast<object>().Any(x => h.Get<string>(x, "Uid").EndsWith("Unowned.md", StringComparison.OrdinalIgnoreCase)), "unowned page uses relFile as Uid");

            // 2. Changed-only filtering + UID scope + Project/Overwrite/Namespace scope
            var changedSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Path.GetFullPath(mdReader) };
            var changedInv = (IList)h.InvokeStatic(v, "BuildBehavioralExampleInventory",
                ws, docfxWs, tempDir, fullScope, packets, gitState, changedSet, null, null)!;
            h.Equal(2, changedInv.Count, "changedFiles restricts inventory to mdReader's 2 fences");

            // UID scope
            var uidScope = h.New(scopePlanType);
            h.Set(uidScope, "ScopeRestricted", true);
            h.Set(uidScope, "HasUidScope", true);
            ((HashSet<string>)h.GetObj(uidScope, "SelectedExampleIds")!).Add("Demo.Core.TokenReader#1");
            var uidInv = (IList)h.InvokeStatic(v, "BuildBehavioralExampleInventory",
                ws, docfxWs, tempDir, uidScope, packets, gitState, null, null, null)!;
            h.Equal(1, uidInv.Count, "UID scope selects exact example");

            // Project/Namespace/Overwrite scope (non-UID restricted scope)
            var projScope = h.New(scopePlanType);
            h.Set(projScope, "ScopeRestricted", true);
            ((HashSet<string>)h.GetObj(projScope, "SelectedNamespaces")!).Add("Demo.Bad");
            ((HashSet<string>)h.GetObj(projScope, "SelectedProjectPaths")!).Add(Path.GetFullPath(projAPath));
            var selectedPacket = Activator.CreateInstance(packetType, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, null, null)!;
            h.Set(selectedPacket, "Project", pCore);
            h.Set(selectedPacket, "NormalizedPath", "src/Demo.Core/Demo.Core.csproj");
            h.Set(selectedPacket, "Selected", true);
            ((List<string>)h.GetObj(selectedPacket, "OverwritePaths")!).Add(".docfx/api/types/Unowned.md");
            packets.Add(selectedPacket);

            // Also include an unselected packet to cover packets.Where(p => p.Selected) false branch
            var unselectedPacket = Activator.CreateInstance(packetType, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, null, null)!;
            h.Set(unselectedPacket, "Project", pDep);
            h.Set(unselectedPacket, "NormalizedPath", "src/Demo.Dep/Demo.Dep.csproj");
            h.Set(unselectedPacket, "Selected", false);
            packets.Add(unselectedPacket);

            // Scope that excludes Unowned.md (via another scope without overwrite path) to test skip branch
            var narrowScope = h.New(scopePlanType);
            h.Set(narrowScope, "ScopeRestricted", true);
            ((HashSet<string>)h.GetObj(narrowScope, "SelectedNamespaces")!).Add("Demo.Bad");
            var narrowPackets = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(packetType))!;
            var narrowInv = (IList)h.InvokeStatic(v, "BuildBehavioralExampleInventory",
                ws, docfxWs, tempDir, narrowScope, narrowPackets, gitState, null, null, null)!;
            h.Equal(2, narrowInv.Count, "narrow namespace scope selects only Demo.Bad fences");

            // Scope matching via selectedOverwritePaths + selectedProjectPaths
            var broadScopedInv = (IList)h.InvokeStatic(v, "BuildBehavioralExampleInventory",
                ws, docfxWs, tempDir, projScope, packets, gitState, null, null, null)!;
            h.True(broadScopedInv.Count >= 8, "project + namespace + overwrite scope includes matching items");

            // 3. Invalid settings/manifest JSON + missing settings/manifest files
            File.WriteAllText(settingsPath, "{ broken json");
            File.WriteAllText(manifestPath, "{ broken json");
            var corruptInv = (IList)h.InvokeStatic(v, "BuildBehavioralExampleInventory",
                MakeWs(new List<string> { mdSole }), docfxWs, tempDir, fullScope, narrowPackets, gitState, null, null, null)!;
            h.Equal(1, corruptInv.Count, "corrupt settings/manifest ignored gracefully");

            File.WriteAllText(settingsPath, "{}");
            File.WriteAllText(manifestPath, "{}");
            var noExamplesArrInv = (IList)h.InvokeStatic(v, "BuildBehavioralExampleInventory",
                MakeWs(new List<string> { mdSole }), docfxWs, tempDir, fullScope, narrowPackets, gitState, null, null, null)!;
            h.Equal(1, noExamplesArrInv.Count, "settings/manifest without examples array ignored gracefully");

            File.Delete(settingsPath);
            File.Delete(manifestPath);
            var noFilesInv = (IList)h.InvokeStatic(v, "BuildBehavioralExampleInventory",
                MakeWs(new List<string> { mdSole }), docfxWs, tempDir, fullScope, narrowPackets, gitState, null, null, null)!;
            h.Equal(1, noFilesInv.Count, "missing settings/manifest files handled gracefully");
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }
}


internal static class BehavioralLedgerTests
{
    public static void Run(DocfxTestHost h)
    {
        var v = h.Type("DocfxValidator");
        var ledger = h.Type("DocfxBehavioralLedger");
        var invItemType = h.Type("BehavioralInventoryItem");
        var candidateType = h.Type("ConsumerApiCandidateReport");
        var scopePlanType = h.NestedType("DocfxValidator", "ScopePlan");
        var optionsType = h.Type("Options");
        var reportType = h.Type("Report");

        var jsonOptions = new JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        };

        object ToLedgerScope(object scopePlan) => h.InvokeStatic(v, "ToBehavioralLedgerScope", scopePlan)!;

        void InitLedger(string path, object opts, string root, string docfx, object scopePlan, object inv, object rep) =>
            h.InvokeStatic(ledger, "Initialize", path, opts, root, docfx, ToLedgerScope(scopePlan), inv, rep, jsonOptions);

        void ReconcileLedger(string? path, object opts, string root, string docfx, object scopePlan, object inv, object rep) =>
            h.InvokeStatic(ledger, "Reconcile", path, opts, root, docfx, ToLedgerScope(scopePlan), inv, rep);

        object MakeCandidate(string identity, string scope, string methodName = "Create", string declaringType = "Demo.Factory", string sourceLocation = "src/Demo/Factory.cs:10")
        {
            var c = h.New(candidateType);
            h.Set(c, "MethodIdentity", identity);
            h.Set(c, "DeclaringType", declaringType);
            h.Set(c, "Namespace", "Demo");
            h.Set(c, "MethodName", methodName);
            h.Set(c, "IsExtensionMethod", true);
            h.Set(c, "ExtendedType", "System.String");
            h.Set(c, "OwningPackage", "Demo.Core");
            h.Set(c, "OwningProject", "src/Demo/Demo.csproj");
            h.Set(c, "SourceLocation", sourceLocation);
            h.Set(c, "RelationshipScope", scope);
            h.Set(c, "RelationshipKind", "factory");
            h.Set(c, "IndirectUsageEligible", scope == "direct");
            h.Set(c, "RelatedSymbol", null);
            h.Set(c, "Evidence", "composes target");
            return c;
        }

        object MakeInvItem(
            string exampleId = "Demo.Widget#1",
            string uid = "Demo.Widget",
            string file = ".docfx/api/types/Demo.Widget.md",
            int ordinal = 1,
            int startLine = 10,
            bool changedPriority = false,
            string sourceSha = "SRC1",
            string claimSha = "CLM1",
            string depSha = "DEP1",
            string recipeSha = "RCP1",
            string topology = "standalone-console",
            bool execApplicable = true,
            List<string>? transports = null,
            object[]? candidates = null,
            string? candidatesSha = null,
            HashSet<string>? invokedIds = null)
        {
            var candList = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(candidateType))!;
            if (candidates is not null)
            {
                foreach (var c in candidates) { candList.Add(c); }
            }
            return h.New(invItemType,
                exampleId, uid, file, ordinal, startLine, changedPriority,
                sourceSha, claimSha, depSha, recipeSha,
                topology, execApplicable, transports ?? new List<string> { "native", "docker" },
                candList, candidatesSha, invokedIds ?? new HashSet<string>(StringComparer.Ordinal));
        }

        object MakeInvList(params object[] items)
        {
            var list = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(invItemType))!;
            foreach (var item in items) { list.Add(item); }
            return list;
        }

        List<string> ErrorCodes(object report) =>
            ((IList)h.GetObj(report, "Errors")!).Cast<object>().Select(d => h.Get<string>(d, "Code")).ToList();

        List<string> ErrorMessages(object report) =>
            ((IList)h.GetObj(report, "Errors")!).Cast<object>().Select(d => h.Get<string>(d, "Message")).ToList();

        object MakeOptions(string operation = "repair", bool changedOnly = false)
        {
            var o = h.New(optionsType);
            h.Set(o, "Operation", operation);
            h.Set(o, "ChangedOnly", changedOnly);
            return o;
        }

        var tempDir = Path.Combine(Path.GetTempPath(), "docfx-beh-ledger-unit-" + Guid.NewGuid().ToString("N"));
        var outsideDir = Path.Combine(Path.GetTempPath(), "docfx-beh-ledger-out-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        Directory.CreateDirectory(outsideDir);
        try
        {
            var docfxPath = Path.Combine(tempDir, ".docfx", "docfx.json");
            Directory.CreateDirectory(Path.GetDirectoryName(docfxPath)!);
            File.WriteAllText(docfxPath, "{}");

            var fullScope = h.New(scopePlanType);
            var directCand = MakeCandidate("Demo.Factory.Create(System.String)", "direct", "Create", "Demo.Factory");
            var relatedCand = MakeCandidate("Demo.Companion.Inspect(Demo.Widget)", "related", "Inspect", "Demo.Companion", "src/Demo/Companion.cs:20");

            // ================================================================
            // PART 1: InitializeBehavioralLedger
            // ================================================================
            var item1 = MakeInvItem(candidates: [directCand], candidatesSha: "CAND1");
            var item2 = MakeInvItem(exampleId: "Demo.Other#1", uid: "Demo.Other", file: ".docfx/api/types/Demo.Other.md");
            var invTwo = MakeInvList(item1, item2);

            // 1a. Create fresh ledger in non-existent nested dir outside repoRoot (full path reported)
            var outLedger = Path.Combine(outsideDir, "nested", "ledger.json");
            var rInit1 = h.New(reportType);
            InitLedger(outLedger, MakeOptions("repair"), tempDir, docfxPath, fullScope, invTwo, rInit1);
            h.True(File.Exists(outLedger), "ledger file created atomically");
            h.Equal(Path.GetFullPath(outLedger), h.Get<string>(rInit1, "BehavioralLedgerPath"), "outside repo reports full path");

            // 1b. Re-initialize when entry 1 matches (preserved with updated startLine/changedPriority/transports/candidates)
            //     and entry 2 is stale (findings preserved, evidence reset)
            var editedLedger = """
            {
              "schemaVersion": 1,
              "examples": [
                {
                  "exampleId": "Demo.Widget#1",
                  "uid": "Demo.Widget",
                  "file": ".docfx/api/types/Demo.Widget.md",
                  "sourceSha256": "SRC1",
                  "claimSha256": "CLM1",
                  "dependencySha256": "DEP1",
                  "recipeSha256": "RCP1",
                  "executionTopology": "standalone-console",
                  "consumerApiCandidatesSha256": "CAND1",
                  "disposition": "verified-behavior",
                  "actualObservation": "Printed Widget=42 cleanly."
                },
                {
                  "exampleId": "Demo.Widget#1",
                  "uid": "Demo.Widget"
                },
                {
                  "exampleId": "   "
                },
                {
                  "exampleId": "Demo.Other#1",
                  "uid": "Demo.Other",
                  "file": ".docfx/api/types/Demo.Other.md",
                  "sourceSha256": "OLD_SRC",
                  "claimSha256": "CLM1",
                  "dependencySha256": "DEP1",
                  "recipeSha256": "RCP1",
                  "executionTopology": "standalone-console",
                  "disposition": "verified-behavior",
                  "actualObservation": "Old stale observation.",
                  "findings": [{"id":"F-OPEN","status":"open","summary":"Keep me across re-init"}]
                }
              ]
            }
            """;
            File.WriteAllText(outLedger, editedLedger);
            var item1Moved = MakeInvItem(startLine: 25, changedPriority: true, candidates: [directCand], candidatesSha: "CAND1");
            var item2Current = MakeInvItem(exampleId: "Demo.Other#1", uid: "Demo.Other", file: ".docfx/api/types/Demo.Other.md");
            var rInit2 = h.New(reportType);
            InitLedger(outLedger, MakeOptions("repair"), tempDir, docfxPath, fullScope, MakeInvList(item1Moved, item2Current), rInit2);
            using (var parsed = JsonDocument.Parse(File.ReadAllText(outLedger)))
            {
                var arr = parsed.RootElement.GetProperty("examples");
                h.Equal("verified-behavior", arr[0].GetProperty("disposition").GetString(), "matching entry preserved");
                h.Equal(25, arr[0].GetProperty("startLine").GetInt32(), "preserved entry updated startLine");
                h.True(arr[0].GetProperty("changedPriority").GetBoolean(), "preserved entry updated changedPriority");
                h.Equal("unreviewed", arr[1].GetProperty("disposition").GetString(), "stale entry reset to unreviewed");
                h.Equal(1, arr[1].GetProperty("findings").GetArrayLength(), "stale entry preserved findings");
                h.Equal("Unverified", arr[1].GetProperty("transportStatus").GetProperty("native").GetString(), "stale entry reset transports");
            }

            // 1c. Stale check on every remaining field (claimSha, depSha, recipeSha, topology, file, candidatesSha mismatch, missing candidatesSha, non-array findings)
            // Also test inside repoRoot (relative BehavioralLedgerPath) + UID scope + preserved item with NO candidates
            var inRepoLedger = Path.Combine(tempDir, ".tmp-ledger.json");
            var uidScope = h.New(scopePlanType);
            h.Set(uidScope, "Mode", "scoped");
            h.Set(uidScope, "ScopeKind", "uid");
            h.Set(uidScope, "ScopeRestricted", true);
            h.Set(uidScope, "HasUidScope", true);
            ((List<string>)h.GetObj(uidScope, "CanonicalSelectors")!).Add("Demo.Widget#1");
            ((List<string>)h.GetObj(uidScope, "CanonicalSelectors")!).Add("Demo.Alpha#1");
            ((HashSet<string>)h.GetObj(uidScope, "SelectedProjectPaths")!).Add(Path.Combine(tempDir, "src", "B.csproj"));
            ((HashSet<string>)h.GetObj(uidScope, "SelectedProjectPaths")!).Add(Path.Combine(tempDir, "src", "A.csproj"));

            File.WriteAllText(inRepoLedger, """
            {
              "schemaVersion": 1,
              "examples": [
                {"exampleId":"A#1","file":"a.md","sourceSha256":"S","claimSha256":"C","dependencySha256":"D","recipeSha256":"R","executionTopology":"standalone-console","disposition":"verified-behavior"},
                {"exampleId":"B#1","file":"b.md","sourceSha256":"S","claimSha256":"DIFF","dependencySha256":"D","recipeSha256":"R","executionTopology":"standalone-console","findings":"not-array"},
                {"exampleId":"C#1","file":"c.md","sourceSha256":"S","claimSha256":"C","dependencySha256":"DIFF","recipeSha256":"R","executionTopology":"standalone-console"},
                {"exampleId":"D#1","file":"d.md","sourceSha256":"S","claimSha256":"C","dependencySha256":"D","recipeSha256":"DIFF","executionTopology":"standalone-console"},
                {"exampleId":"E#1","file":"e.md","sourceSha256":"S","claimSha256":"C","dependencySha256":"D","recipeSha256":"R","executionTopology":"host"},
                {"exampleId":"F#1","sourceSha256":"S","claimSha256":"C","dependencySha256":"D","recipeSha256":"R","executionTopology":"standalone-console"},
                {"exampleId":"G#1","file":"g.md","sourceSha256":"S","claimSha256":"C","dependencySha256":"D","recipeSha256":"R","executionTopology":"standalone-console","consumerApiCandidatesSha256":"OLD"}
              ]
            }
            """);
            var rInit3 = h.New(reportType);
            var invMany = MakeInvList(
                MakeInvItem("A#1", "A", "a.md", sourceSha: "S", claimSha: "C", depSha: "D", recipeSha: "R"),
                MakeInvItem("B#1", "B", "b.md", sourceSha: "S", claimSha: "C", depSha: "D", recipeSha: "R"),
                MakeInvItem("C#1", "C", "c.md", sourceSha: "S", claimSha: "C", depSha: "D", recipeSha: "R"),
                MakeInvItem("D#1", "D", "d.md", sourceSha: "S", claimSha: "C", depSha: "D", recipeSha: "R"),
                MakeInvItem("E#1", "E", "e.md", sourceSha: "S", claimSha: "C", depSha: "D", recipeSha: "R"),
                MakeInvItem("F#1", "F", "f.md", sourceSha: "S", claimSha: "C", depSha: "D", recipeSha: "R"),
                MakeInvItem("G#1", "G", "g.md", sourceSha: "S", claimSha: "C", depSha: "D", recipeSha: "R"));
            InitLedger(inRepoLedger, MakeOptions("repair"), tempDir, docfxPath, uidScope, invMany, rInit3);
            h.Equal(".tmp-ledger.json", h.Get<string>(rInit3, "BehavioralLedgerPath"), "inside repo reports relative path");
            using (var parsed = JsonDocument.Parse(File.ReadAllText(inRepoLedger)))
            {
                var arr = parsed.RootElement.GetProperty("examples");
                h.Equal("verified-behavior", arr[0].GetProperty("disposition").GetString(), "A#1 preserved without candidates");
                for (var i = 1; i < 7; i++)
                {
                    h.Equal("unreviewed", arr[i].GetProperty("disposition").GetString(), $"stale item #{i} reset");
                }
                h.Equal(2, parsed.RootElement.GetProperty("selectedUids").GetArrayLength(), "UID scope serialized selectedUids");
            }

            // 1d. Corrupt existing file & wrong schemaVersion -> clean regeneration
            File.WriteAllText(inRepoLedger, "{ broken");
            InitLedger(inRepoLedger, MakeOptions("repair"), tempDir, docfxPath, fullScope, MakeInvList(item2), h.New(reportType));
            File.WriteAllText(inRepoLedger, """{"schemaVersion":2,"examples":[]}""");
            InitLedger(inRepoLedger, MakeOptions("repair"), tempDir, docfxPath, fullScope, MakeInvList(item2), h.New(reportType));
            File.WriteAllText(inRepoLedger, """{"schemaVersion":1,"examples":"not-array"}""");
            InitLedger(inRepoLedger, MakeOptions("repair"), tempDir, docfxPath, fullScope, MakeInvList(item2), h.New(reportType));

            // ================================================================
            // PART 2: ReconcileBehavioralLedger
            // ================================================================
            // 2a. Null ledgerPath with empty vs non-empty inventory
            var rEmptyNull = h.New(reportType);
            ReconcileLedger(null, MakeOptions("repair"), tempDir, docfxPath, fullScope, MakeInvList(), rEmptyNull);
            h.Equal(0, ErrorCodes(rEmptyNull).Count, "null ledger with 0 examples has no errors");

            var rMissingNull = h.New(reportType);
            ReconcileLedger(null, MakeOptions("repair"), tempDir, docfxPath, fullScope, MakeInvList(item2), rMissingNull);
            h.Equal("BEHAVIORAL_LEDGER_MISSING", ErrorCodes(rMissingNull).Single(), "null ledger with examples emits BEHAVIORAL_LEDGER_MISSING");

            // 2b. Missing file (outside repo)
            var rMissingFile = h.New(reportType);
            ReconcileLedger(Path.Combine(outsideDir, "no-such.json"), MakeOptions("repair"), tempDir, docfxPath, fullScope, MakeInvList(item2), rMissingFile);
            h.Equal("BEHAVIORAL_LEDGER_MISSING", ErrorCodes(rMissingFile).Single(), "missing file emits BEHAVIORAL_LEDGER_MISSING");

            // 2c. Corrupt JSON + invalid root shapes
            var badLedger = Path.Combine(tempDir, "bad-ledger.json");
            File.WriteAllText(badLedger, "{ invalid");
            var rBadJson = h.New(reportType);
            ReconcileLedger(badLedger, MakeOptions("repair"), tempDir, docfxPath, fullScope, MakeInvList(item2), rBadJson);
            h.Equal("BEHAVIORAL_LEDGER_INVALID", ErrorCodes(rBadJson).Single(), "corrupt JSON emits BEHAVIORAL_LEDGER_INVALID");

            foreach (var invalidRoot in new[] { "[]", "{}", """{"schemaVersion":"1","examples":[]}""", """{"schemaVersion":2,"examples":[]}""", """{"schemaVersion":1}""", """{"schemaVersion":1,"examples":{}}""" })
            {
                File.WriteAllText(badLedger, invalidRoot);
                var rInvRoot = h.New(reportType);
                ReconcileLedger(badLedger, MakeOptions("repair"), tempDir, docfxPath, fullScope, MakeInvList(), rInvRoot);
                h.Equal("BEHAVIORAL_LEDGER_INVALID", ErrorCodes(rInvRoot).Single(), $"invalid root '{invalidRoot}' rejected");
            }

            // 2d. Scope mismatches: docfxPath, full scope (mode/changedOnly/selectedUids), UID scope (mode/kind/uids), project scope (mode/uids/projects), changedOnly bypass
            var scopeLedger = Path.Combine(tempDir, "scope-ledger.json");
            File.WriteAllText(scopeLedger, """{"schemaVersion":1,"docfxPath":".docfx/other.json","scopeMode":"scoped","changedOnly":true,"selectedUids":["X"],"examples":[]}""");
            var rFullScopeMismatch = h.New(reportType);
            ReconcileLedger(scopeLedger, MakeOptions("repair", changedOnly: false), tempDir, docfxPath, fullScope, MakeInvList(), rFullScopeMismatch);
            h.Equal(2, ErrorCodes(rFullScopeMismatch).Count(c => c == "BEHAVIORAL_LEDGER_SCOPE_MISMATCH"), "docfxPath + full scope mismatch");

            File.WriteAllText(scopeLedger, """{"schemaVersion":1,"changedOnly":true,"examples":[]}""");
            var rFullChangedMismatch = h.New(reportType);
            ReconcileLedger(scopeLedger, MakeOptions("repair", changedOnly: false), tempDir, docfxPath, fullScope, MakeInvList(), rFullChangedMismatch);
            h.True(ErrorMessages(rFullChangedMismatch).Single().Contains("scopeMode='unknown'"), "missing scopeMode reports unknown");

            File.WriteAllText(scopeLedger, """{"schemaVersion":1,"scopeMode":"full","selectedUids":["Demo.X"],"examples":[]}""");
            var rFullUidMismatch = h.New(reportType);
            ReconcileLedger(scopeLedger, MakeOptions("repair", changedOnly: false), tempDir, docfxPath, fullScope, MakeInvList(), rFullUidMismatch);
            h.Equal("BEHAVIORAL_LEDGER_SCOPE_MISMATCH", ErrorCodes(rFullUidMismatch).Single(), "full scope rejects selectedUids");

            // Full + changedOnly=true skips full scope check
            var rFullChangedOnlyOk = h.New(reportType);
            ReconcileLedger(scopeLedger, MakeOptions("repair", changedOnly: true), tempDir, docfxPath, fullScope, MakeInvList(), rFullChangedOnlyOk);
            h.Equal(0, ErrorCodes(rFullChangedOnlyOk).Count, "changedOnly=true skips full scope check");

            // UID scope mismatches (mode, kind, uids) & exact match
            File.WriteAllText(scopeLedger, """{"schemaVersion":1,"scopeMode":"full","scopeKind":"uid","selectedUids":["Demo.Widget#1"],"examples":[]}""");
            var rUidMode = h.New(reportType);
            ReconcileLedger(scopeLedger, MakeOptions("repair"), tempDir, docfxPath, uidScope, MakeInvList(), rUidMode);
            h.Equal("BEHAVIORAL_LEDGER_SCOPE_MISMATCH", ErrorCodes(rUidMode).Single(), "UID scope mode mismatch");

            File.WriteAllText(scopeLedger, """{"schemaVersion":1,"scopeMode":"scoped","scopeKind":"project","selectedUids":["Demo.Widget#1"],"examples":[]}""");
            var rUidKind = h.New(reportType);
            ReconcileLedger(scopeLedger, MakeOptions("repair"), tempDir, docfxPath, uidScope, MakeInvList(), rUidKind);
            h.Equal("BEHAVIORAL_LEDGER_SCOPE_MISMATCH", ErrorCodes(rUidKind).Single(), "UID scope kind mismatch");

            File.WriteAllText(scopeLedger, """{"schemaVersion":1,"selectedUids":["Demo.Other#1"],"examples":[]}""");
            var rUidList = h.New(reportType);
            ReconcileLedger(scopeLedger, MakeOptions("repair"), tempDir, docfxPath, uidScope, MakeInvList(), rUidList);
            h.True(ErrorMessages(rUidList).Single().Contains("scopeMode='unknown'"), "UID scope uids mismatch with null mode");

            File.WriteAllText(scopeLedger, """{"schemaVersion":1,"docfxPath":".docfx/docfx.json","scopeMode":"scoped","scopeKind":"uid","selectedUids":["Demo.Widget#1","Demo.Alpha#1"],"examples":[]}""");
            var rUidOk = h.New(reportType);
            ReconcileLedger(scopeLedger, MakeOptions("repair"), tempDir, docfxPath, uidScope, MakeInvList(), rUidOk);
            h.Equal(0, ErrorCodes(rUidOk).Count, "matching UID scope passes");

            // Project scope mismatches (mode, selectedUids, selectedProjects) & match (with projects and with empty projects)
            var projScope = h.New(scopePlanType);
            h.Set(projScope, "Mode", "scoped");
            h.Set(projScope, "ScopeRestricted", true);
            ((HashSet<string>)h.GetObj(projScope, "SelectedProjectPaths")!).Add(Path.Combine(tempDir, "src", "B.csproj"));
            ((HashSet<string>)h.GetObj(projScope, "SelectedProjectPaths")!).Add(Path.Combine(tempDir, "src", "A.csproj"));

            File.WriteAllText(scopeLedger, """{"schemaVersion":1,"scopeMode":"full","selectedProjects":["src/B.csproj","src/A.csproj"],"examples":[]}""");
            var rProjMode = h.New(reportType);
            ReconcileLedger(scopeLedger, MakeOptions("repair"), tempDir, docfxPath, projScope, MakeInvList(), rProjMode);
            h.Equal("BEHAVIORAL_LEDGER_SCOPE_MISMATCH", ErrorCodes(rProjMode).Single(), "project scope mode mismatch");

            File.WriteAllText(scopeLedger, """{"schemaVersion":1,"selectedUids":["Demo.B","Demo.A"],"examples":[]}""");
            var rProjUids = h.New(reportType);
            ReconcileLedger(scopeLedger, MakeOptions("repair"), tempDir, docfxPath, projScope, MakeInvList(), rProjUids);
            h.True(ErrorMessages(rProjUids).Single().Contains("scopeMode='unknown'"), "project scope rejects selectedUids");

            File.WriteAllText(scopeLedger, """{"schemaVersion":1,"scopeMode":"scoped","selectedProjects":["src/C.csproj","src/A.csproj"],"examples":[]}""");
            var rProjDiff = h.New(reportType);
            ReconcileLedger(scopeLedger, MakeOptions("repair"), tempDir, docfxPath, projScope, MakeInvList(), rProjDiff);
            h.Equal("BEHAVIORAL_LEDGER_SCOPE_MISMATCH", ErrorCodes(rProjDiff).Single(), "project scope selectedProjects mismatch");

            File.WriteAllText(scopeLedger, """{"schemaVersion":1,"scopeMode":"scoped","selectedProjects":["src/B.csproj","src/A.csproj"],"examples":[]}""");
            var rProjOk = h.New(reportType);
            ReconcileLedger(scopeLedger, MakeOptions("repair"), tempDir, docfxPath, projScope, MakeInvList(), rProjOk);
            h.Equal(0, ErrorCodes(rProjOk).Count, "matching project scope passes");

            File.WriteAllText(scopeLedger, """{"schemaVersion":1,"scopeMode":"scoped","examples":[]}""");
            var rProjEmptyOk = h.New(reportType);
            ReconcileLedger(scopeLedger, MakeOptions("repair"), tempDir, docfxPath, projScope, MakeInvList(), rProjEmptyOk);
            h.Equal(0, ErrorCodes(rProjEmptyOk).Count, "project scope with omitted selectedProjects passes");

            // 2e. Comprehensive entry reconciliation covering every disposition, staleness reason, evidence rule, candidates, and transports
            var evidenceDir = Path.Combine(outsideDir, "evidence");
            Directory.CreateDirectory(evidenceDir);
            var rootedEvidence = Path.Combine(evidenceDir, "rooted.txt");
            var ledgerRelEvidence = Path.Combine(outsideDir, "ledger-rel.txt");
            var repoRelEvidence = Path.Combine(tempDir, "repo-rel.txt");
            var emptyEvidence = Path.Combine(outsideDir, "empty.txt");
            File.WriteAllText(rootedEvidence, "Output: 42");
            File.WriteAllText(ledgerRelEvidence, "Output: ok");
            File.WriteAllText(repoRelEvidence, "Output: repo");
            File.WriteAllText(emptyEvidence, "");

            var masterInv = MakeInvList(
                MakeInvItem("Dup#1", "Demo.Dup", "dup.md"),
                MakeInvItem("Missing#1", "Demo.Missing", "missing.md"),
                MakeInvItem("NoDisp#1", "Demo.NoDisp", "nodisp.md"),
                MakeInvItem("Unrev#1", "Demo.Unrev", "unrev.md"),
                MakeInvItem("UnresNoOpen#1", "Demo.UnresNoOpen", "unres1.md"),
                MakeInvItem("UnresWithOpen#1", "Demo.UnresWithOpen", "unres2.md"),
                MakeInvItem("UnavailReason#1", "Demo.Unavail1", "u1.md"),
                MakeInvItem("UnavailObs#1", "Demo.Unavail2", "u2.md"),
                MakeInvItem("UnavailNone#1", "Demo.Unavail3", "u3.md"),
                MakeInvItem("BadDisp#1", "Demo.BadDisp", "bad.md"),
                MakeInvItem("StaleAll#1", "Demo.StaleAll", "stale1.md", sourceSha: "S1", claimSha: "C1", depSha: "D1", recipeSha: "R1", candidatesSha: "CS1"),
                MakeInvItem("StaleNullCand#1", "Demo.StaleNullCand", "stale2.md", candidatesSha: null),
                MakeInvItem("MissFields#1", "Demo.MissFields", "mf.md"),
                MakeInvItem("UnassessedCands#1", "Demo.Unassessed", "uc.md", candidates: [directCand, relatedCand], candidatesSha: "C2"),
                MakeInvItem("AssessedInvoked#1", "Demo.AssessedInvoked", "ai.md", candidates: [directCand, relatedCand], candidatesSha: "C2",
                    invokedIds: new HashSet<string>(StringComparer.Ordinal) { "Demo.Factory.Create(System.String)", "Demo.Companion.Inspect(Demo.Widget)" }),
                MakeInvItem("SrcRevNonExec#1", "Demo.SrcRev1", "sr1.md", execApplicable: false, topology: "library-snippet", transports: []),
                MakeInvItem("SrcRevExec#1", "Demo.SrcRev2", "sr2.md", execApplicable: true),
                MakeInvItem("NoActual#1", "Demo.NoActual", "na.md"),
                MakeInvItem("TransportOnly#1", "Demo.TransportOnly", "to.md"),
                MakeInvItem("MissEvidenceFile#1", "Demo.MissEv", "me.md"),
                MakeInvItem("EmptyEvidenceFile#1", "Demo.EmptyEv", "ee.md"),
                MakeInvItem("NoEvOrCmd#1", "Demo.NoEvCmd", "nec.md"),
                MakeInvItem("GoodRooted#1", "Demo.GoodRooted", "gr.md"),
                MakeInvItem("GoodLedgerRel#1", "Demo.GoodLedgerRel", "glr.md"),
                MakeInvItem("GoodRepoRel#1", "Demo.GoodRepoRel", "grr.md"),
                MakeInvItem("GoodCmdWithOpen#1", "Demo.GoodCmdOpen", "gco.md", transports: []),
                MakeInvItem("UnverifiedTransports#1", "Demo.UnvTr", "ut.md"),
                MakeInvItem("MissingTransportMap#1", "Demo.MissTr", "mt.md")
            );

            string GoodFields(string extra = "") =>
                $$"""
                "sourceSha256":"SRC1","claimSha256":"CLM1","dependencySha256":"DEP1","recipeSha256":"RCP1","executionTopology":"standalone-console",
                "documentedOperation":"Formats widget records","consumerScenario":"Caller formats a widget for console display",
                "authoritativeEvidence":"Reviewed Widget.cs implementation directly","expectedObservation":"Prints formatted widget output"{{(string.IsNullOrEmpty(extra) ? "" : "," + extra)}}
                """;

            var masterLedgerPath = Path.Combine(outsideDir, "master-ledger.json");
            var masterJson = $$"""
            {
              "schemaVersion": 1,
              "docfxPath": ".docfx/docfx.json",
              "scopeMode": "full",
              "changedOnly": false,
              "examples": [
                "not-an-object",
                {"uid":"Demo.NoId"},
                {"exampleId":"Dup#1","uid":"Demo.Dup"},
                {"exampleId":"Dup#1","uid":"Demo.Dup"},
                {"exampleId":"Dup#1","uid":"Demo.Dup"},
                {"exampleId":"Orphan#1","uid":"Demo.Orphan"},
                {"exampleId":"NoDisp#1"},
                {"exampleId":"Unrev#1","disposition":"unreviewed"},
                {"exampleId":"UnresNoOpen#1","disposition":"unresolved-finding"},
                {"exampleId":"UnresWithOpen#1","disposition":"unresolved-finding","findings":["Broken output"]},
                {"exampleId":"UnavailReason#1","disposition":"unavailable-execution","unavailabilityReason":"Docker daemon unavailable"},
                {"exampleId":"UnavailObs#1","disposition":"unavailable-execution","actualObservation":"No Windows net48 runtime"},
                {"exampleId":"UnavailNone#1","disposition":"unavailable-execution"},
                {"exampleId":"BadDisp#1","disposition":"skipped"},
                {"exampleId":"StaleAll#1","disposition":"verified-behavior","file":"other.md","sourceSha256":"X","claimSha256":"X","dependencySha256":"X","recipeSha256":"X","executionTopology":"host","consumerApiCandidatesSha256":"X"},
                {"exampleId":"StaleNullCand#1","disposition":"verified-behavior","sourceSha256":"SRC1","claimSha256":"CLM1","dependencySha256":"DEP1","recipeSha256":"RCP1","executionTopology":"standalone-console","consumerApiCandidatesSha256":"OLD"},
                {"exampleId":"MissFields#1","disposition":"verified-behavior","sourceSha256":"SRC1","claimSha256":"CLM1","dependencySha256":"DEP1","recipeSha256":"RCP1","executionTopology":"standalone-console","documentedOperation":"ok","consumerScenario":"short","authoritativeEvidence":"tbd","expectedObservation":"n/a"},
                {"exampleId":"UnassessedCands#1","disposition":"verified-behavior",{{GoodFields("\"consumerApiCandidatesSha256\":\"C2\"")}}},
                {"exampleId":"AssessedInvoked#1","disposition":"verified-behavior",{{GoodFields("\"consumerApiCandidatesSha256\":\"C2\",\"actualObservation\":\"Observed formatted output matching expectation.\",\"executionCommand\":\"dotnet run\",\"transportStatus\":{\"native\":\"Verified\",\"docker\":\"Verified\"}")}}},
                {"exampleId":"SrcRevNonExec#1","disposition":"source-reviewed-only","sourceSha256":"SRC1","claimSha256":"CLM1","dependencySha256":"DEP1","recipeSha256":"RCP1","executionTopology":"library-snippet","documentedOperation":"Documents snippet","consumerScenario":"Caller configures library options","authoritativeEvidence":"Verified against source file","expectedObservation":"Configures options cleanly"},
                {"exampleId":"SrcRevExec#1","disposition":"source-reviewed-only",{{GoodFields()}}},
                {"exampleId":"NoActual#1","disposition":"verified-behavior",{{GoodFields("\"actualObservation\":\"ok\"")}}},
                {"exampleId":"TransportOnly#1","disposition":"verified-behavior",{{GoodFields("\"actualObservation\":\"Process exited with exit code 0.\"")}}},
                {"exampleId":"MissEvidenceFile#1","disposition":"verified-behavior",{{GoodFields("\"actualObservation\":\"Printed expected formatted widget output.\",\"observationEvidencePath\":\"missing-ev.txt\"")}}},
                {"exampleId":"EmptyEvidenceFile#1","disposition":"verified-behavior",{{GoodFields("\"actualObservation\":\"Printed expected formatted widget output.\",\"observationEvidencePath\":\"empty.txt\"")}}},
                {"exampleId":"NoEvOrCmd#1","disposition":"verified-behavior",{{GoodFields("\"actualObservation\":\"Printed expected formatted widget output.\"")}}},
                {"exampleId":"GoodRooted#1","disposition":"verified-behavior",{{GoodFields($"\"actualObservation\":\"Printed rooted formatted widget output.\",\"observationEvidencePath\":{JsonSerializer.Serialize(rootedEvidence)},\"transportStatus\":{{\"native\":\"Verified\",\"docker\":\"Verified\"}}")}}},
                {"exampleId":"GoodLedgerRel#1","disposition":"verified-behavior",{{GoodFields("\"actualObservation\":\"Printed ledger-rel formatted widget output.\",\"observationEvidencePath\":\"ledger-rel.txt\",\"transportStatus\":{\"native\":\"Verified\",\"docker\":\"Verified\"}")}}},
                {"exampleId":"GoodRepoRel#1","disposition":"verified-behavior",{{GoodFields("\"actualObservation\":\"Printed repo-rel formatted widget output.\",\"observationEvidencePath\":\"repo-rel.txt\",\"transportStatus\":{\"native\":\"Verified\",\"docker\":\"Verified\"}")}}},
                {"exampleId":"GoodCmdWithOpen#1","disposition":"verified-behavior",{{GoodFields("\"actualObservation\":\"Printed command output with open finding.\",\"executionCommand\":\"dotnet run\",\"findings\":[\"Still open note\"]")}}},
                {"exampleId":"UnverifiedTransports#1","disposition":"verified-behavior",{{GoodFields("\"actualObservation\":\"Printed native output only.\",\"executionCommand\":\"dotnet run\",\"transportStatus\":{\"native\":\"Verified\",\"docker\":\"Unverified\"}")}}},
                {"exampleId":"MissingTransportMap#1","disposition":"verified-behavior",{{GoodFields("\"actualObservation\":\"Printed output without transport map.\",\"executionCommand\":\"dotnet run\"")}}}
              ]
            }
            """;
            File.WriteAllText(masterLedgerPath, masterJson);

            // Reconcile under repair-csrun (enforces transportStatus)
            var rCsrun = h.New(reportType);
            ReconcileLedger(masterLedgerPath, MakeOptions("repair-csrun"), tempDir, docfxPath, fullScope, masterInv, rCsrun);
            var csrunCodes = ErrorCodes(rCsrun);
            h.True(csrunCodes.Contains("BEHAVIORAL_LEDGER_INVALID"), "invalid entries/dispositions reported");
            h.True(csrunCodes.Contains("BEHAVIORAL_LEDGER_DUPLICATE"), "duplicate entry reported once");
            h.Equal(1, csrunCodes.Count(c => c == "BEHAVIORAL_LEDGER_DUPLICATE"), "duplicate reported exactly once even with 3 occurrences");
            h.True(csrunCodes.Contains("BEHAVIORAL_LEDGER_ORPHANED"), "orphaned entry reported");
            h.True(csrunCodes.Contains("BEHAVIORAL_REVIEW_INCOMPLETE"), "missing & unreviewed reported");
            h.True(csrunCodes.Contains("BEHAVIORAL_FINDING_UNRESOLVED"), "open findings reported");
            h.True(csrunCodes.Contains("BEHAVIORAL_EVIDENCE_UNAVAILABLE"), "unavailable-execution reported");
            h.True(csrunCodes.Contains("BEHAVIORAL_EVIDENCE_STALE"), "stale entries reported");
            h.True(csrunCodes.Contains("BEHAVIORAL_EVIDENCE_MISSING"), "missing fields/candidates/evidence reported");
            h.True(csrunCodes.Contains("BEHAVIORAL_EXECUTION_REQUIRED"), "executable source-reviewed-only rejected");
            h.True(csrunCodes.Contains("BEHAVIORAL_TRANSPORT_ONLY_REJECTED"), "transport-only observation rejected");
            h.Equal(2, csrunCodes.Count(c => c == "BEHAVIORAL_TRANSPORT_UNVERIFIED"), "both unverified & missing transportStatus reported under repair-csrun");

            var summaryCsrun = h.GetObj(rCsrun, "Summary")!;
            h.Equal(4, h.Get<int>(summaryCsrun, "ExamplesBehaviorVerified"), "4 verified-behavior items without open findings");
            h.Equal(2, h.Get<int>(summaryCsrun, "ExamplesSourceReviewedOnly"), "2 source-reviewed-only items counted");
            h.Equal(2, h.Get<int>(summaryCsrun, "BehavioralEvidenceStale"), "2 stale items counted");

            // Reconcile under repair (non-csrun): UnverifiedTransports#1 and MissingTransportMap#1 pass!
            var rRepair = h.New(reportType);
            ReconcileLedger(masterLedgerPath, MakeOptions("repair"), tempDir, docfxPath, fullScope, masterInv, rRepair);
            h.Equal(0, ErrorCodes(rRepair).Count(c => c == "BEHAVIORAL_TRANSPORT_UNVERIFIED"), "repair does not enforce csrun transportStatus");
            h.Equal(6, h.Get<int>(h.GetObj(rRepair, "Summary")!, "ExamplesBehaviorVerified"), "6 verified-behavior items under repair");

            // Also cover recorded consumerApiAssessment passing for both direct & related candidates (not invoked)
            var assessedItem = MakeInvItem("AssessedNote#1", "Demo.AssessedNote", "an.md", candidates: [directCand, relatedCand], candidatesSha: "C2");
            var assessedLedger = Path.Combine(outsideDir, "assessed-ledger.json");
            File.WriteAllText(assessedLedger, $$"""
            {
              "schemaVersion": 1,
              "docfxPath": ".docfx/docfx.json",
              "scopeMode": "full",
              "examples": [
                {
                  "exampleId": "AssessedNote#1",
                  "disposition": "verified-behavior",
                  "file": "an.md",
                  {{GoodFields("\"consumerApiCandidatesSha256\":\"C2\",\"consumerApiAssessment\":\"Reviewed Factory.Create and Companion.Inspect; direct construction is intentional because this example teaches option binding semantics.\",\"actualObservation\":\"Printed expected bound options to stdout.\",\"executionCommand\":\"dotnet run\"")}}
                }
              ]
            }
            """);
            var rAssessed = h.New(reportType);
            ReconcileLedger(assessedLedger, MakeOptions("repair"), tempDir, docfxPath, fullScope, MakeInvList(assessedItem), rAssessed);
            h.Equal(0, ErrorCodes(rAssessed).Count, "assessed direct+related candidates pass cleanly");
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
            Directory.Delete(outsideDir, recursive: true);
        }
    }
}
