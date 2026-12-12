using System.Text.Json;
using System.Text.Json.Serialization;
using Xunit;
using Codebelt.Extensions.Xunit;

namespace Agentic.Tooling.Docfx.Tests;

/// <summary>Default values and the JSON serialization contract of the report DTOs.</summary>
public sealed class ReportModelsTest(ITestOutputHelper output) : Test(output)
{
    [Fact]
    public void ConsumerApiReports_ShouldDefaultToEmptyValues()
    {
        var target = new TargetConsumerApiReport();
        Assert.Equal(string.Empty, target.Uid);
        Assert.Equal(string.Empty, target.DisplayName);
        Assert.Empty(target.Candidates);

        var candidate = new ConsumerApiCandidateReport();
        Assert.All(new[]
        {
            candidate.MethodIdentity, candidate.DeclaringType, candidate.Namespace, candidate.MethodName, candidate.OwningPackage,
            candidate.OwningProject, candidate.SourceLocation, candidate.RelationshipScope, candidate.RelationshipKind, candidate.Evidence,
        }, value => Assert.Equal(string.Empty, value));
    }

    [Fact]
    public void ScopeReports_ShouldDefaultToAFullRepositoryScope()
    {
        var skipMarker = new SkipMarkerReport();
        Assert.Equal("SAMPLE_COMPILE_FAILED", skipMarker.DiagnosticCode);
        Assert.Equal(string.Empty, skipMarker.FilePath);
        Assert.Equal(string.Empty, skipMarker.MarkerText);
        Assert.Equal(string.Empty, skipMarker.Reason);

        var scope = new ScopeReport();
        Assert.Equal("full", scope.Mode);
        Assert.Empty(scope.MetadataGroups);
        Assert.Empty(scope.SelectedProjects);
        Assert.Empty(scope.SkippedProjects);
        Assert.Empty(scope.Packets);
        Assert.Empty(scope.SkippedFamilies);

        var shared = new SharedValidationScopeReport();
        Assert.Equal("repository", shared.ApiDiscovery);
        Assert.Equal("none", shared.DependencyBuild);
        Assert.Equal("markdown-xref-only", shared.DocfxCrossReferenceValidation);
        Assert.Equal("none", shared.SampleCompilation);
        Assert.Equal("none", shared.BehavioralReview);

        var group = new MetadataGroupReport();
        Assert.Equal(string.Empty, group.Id);
        Assert.Equal(string.Empty, group.Dest);
        Assert.Empty(group.Projects);

        var skipped = new SkippedProjectReport();
        Assert.Equal(string.Empty, skipped.Project);
        Assert.Equal(string.Empty, skipped.Reason);
        Assert.Empty(skipped.ConflictingPaths);

        var packet = new PacketReport();
        Assert.Equal(string.Empty, packet.Project);
        Assert.Equal(string.Empty, packet.AssemblyName);
        Assert.Empty(packet.MetadataGroups);
        Assert.Empty(packet.Namespaces);
        Assert.Empty(packet.SharedNamespaces);
        Assert.Empty(packet.OverwritePaths);
        Assert.Empty(packet.ReviewPaths);
        Assert.Empty(packet.DirtyRelatedPaths);
        Assert.Empty(packet.DiagnosticCounts);

        var dirty = new GitStateReport();
        Assert.Empty(dirty.Staged);
        Assert.Empty(dirty.Unstaged);
        Assert.Empty(dirty.Renamed);
        Assert.Empty(dirty.Deleted);
        Assert.Empty(dirty.Untracked);

        var family = new SkippedFamilyReport();
        Assert.Equal(string.Empty, family.FamilyId);
        Assert.Equal(string.Empty, family.NamespaceUid);
        Assert.Equal(string.Empty, family.AnchorUid);
        Assert.Empty(family.CoveredUids);
        Assert.Equal(string.Empty, family.Rationale);
    }

    [Fact]
    public void Report_ShouldSerializeNestedScopeSkipMarkersAndConsumerCandidatesInCamelCase()
    {
        var report = new Report
        {
            Scope = new ScopeReport
            {
                SharedValidation = new SharedValidationScopeReport(),
                Dirty = new GitStateReport(),
                MetadataGroups = [new MetadataGroupReport()],
                SkippedProjects = [new SkippedProjectReport()],
                Packets = [new PacketReport()],
                SkippedFamilies = [new SkippedFamilyReport()],
            },
            SkipMarkers = [new SkipMarkerReport()],
            ConsumerApiCandidates =
            [
                new TargetConsumerApiReport
                {
                    Candidates = [new ConsumerApiCandidateReport { MethodIdentity = "Demo.Extensions.AddWidget()", IndirectUsageEligible = true }],
                },
            ],
        };
        var options = new JsonSerializerOptions
        {
            WriteIndented = false,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        };

        using var document = JsonDocument.Parse(JsonSerializer.Serialize(report, options));

        var root = document.RootElement;
        Assert.Equal("full", root.GetProperty("scope").GetProperty("mode").GetString());
        Assert.Equal("repository", root.GetProperty("scope").GetProperty("sharedValidation").GetProperty("apiDiscovery").GetString());
        Assert.Equal("SAMPLE_COMPILE_FAILED", root.GetProperty("skipMarkers")[0].GetProperty("diagnosticCode").GetString());
        Assert.Equal("Demo.Extensions.AddWidget()", root.GetProperty("consumerApiCandidates")[0].GetProperty("candidates")[0].GetProperty("methodIdentity").GetString());
    }
}
