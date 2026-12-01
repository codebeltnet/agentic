using System.Collections;
using System.Text.Json;
using System.Text.Json.Serialization;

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
