#!/usr/bin/env dotnet
#:property TargetFramework=net10.0
#:property Nullable=enable
#:property LangVersion=latest
#:property PublishAot=false

using System.Collections;
using System.Globalization;
using System.Reflection;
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
