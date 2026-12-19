using System.Text.Encodings.Web;
using System.Text.Json;
using Codebelt.Extensions.Xunit;
using Xunit;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxScopeReporting;

namespace Agentic.Tooling.Docfx.Tests;

/// <summary>
/// Scope reporting: the JSON scope report for each run mode (shared-validation labels, packets, skipped projects and families,
/// dirty state, dry-run reproduction), the resumable project manifest with its review template, and the changed-page review gate.
/// </summary>
public sealed class ScopeReportingTest(ITestOutputHelper output) : Test(output)
{
    private static readonly JsonSerializerOptions Relaxed = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly ScopeRepository _repo = new();

    protected override void OnDisposeManagedResources() => _repo.Dispose();

    private Report NewReport() => new() { DocfxPath = Path.Combine(_repo.Docfx, "docfx.json") };

    private static List<SkippedFamily> Families() => [new SkippedFamily("Box-arity", "Demo.Core", "Demo.Core.Box`1", ["Demo.Core.Box`2"], "generic-arity") { Valid = true }];

    private GitState EveryKindOfChange() => DocfxModels.GitState(
        unstaged: [Path.Combine(_repo.Repo, "src/Core/Core.cs")],
        staged: [Path.Combine(_repo.Repo, "docs/free.md")],
        renamed: [Path.Combine(_repo.Repo, "docs/renamed.md")],
        deleted: [Path.Combine(_repo.Repo, "docs/deleted.md")],
        untracked: [Path.Combine(_repo.Repo, "docs/new.md")]);

    private string Build(ScopePlan plan, Options options, List<ProjectPacket> packets, GitState git, List<SkippedFamily>? families = null, Report? report = null) =>
        JsonSerializer.Serialize(BuildScopeReport(plan, options, packets, _repo.Groups(), git, families ?? [], _repo.Repo, report ?? NewReport()), Relaxed);

    [Fact]
    public void BuildScopeReport_ShouldDescribeARepositoryScopeWithEverySharedValidation()
    {
        var git = EveryKindOfChange();
        var report = NewReport();
        foreach (var (code, ns) in new[] { ("EXAMPLE_MISSING", "Demo.Core"), ("EXAMPLE_MISSING", "Demo.Core"), ("NAMESPACE_PAGE_MISSING", "Demo.Shared"), ("GLOBAL", (string?)null) })
        {
            report.Errors.Add(new Diagnostic(code, null, ns, "message", null, null));
        }

        var json = Build(new ScopePlan(), new Options { BuildApiModel = true, VerifyDocfxBuild = true, ValidateSamples = true, Operation = "audit" },
            _repo.Packets(git, "Demo.Core", "Demo.Empty", "Demo.Extra"), git, Families(), report);

        Assert.Equal(ExpectedFull, json);
    }

    private static ScopePlan DryRun(long? seed) => new() { Mode = "dry-run", ScopeKind = "dry-run", ScopeRestricted = true, Seed = seed };

    [Fact]
    public void BuildScopeReport_ShouldExplainSkippedProjectsAndReproduceASeededDryRun()
    {
        var git = EveryKindOfChange();

        var json = Build(DryRun(5), new Options { ValidateSamples = true }, _repo.Packets(git, "Demo.Extra"), git);

        Assert.Contains("\"SampleCompilation\":\"dry-run\",\"BehavioralReview\":\"none\"", json);
        Assert.Contains("\"SkippedProjects\":[{\"Project\":\"src/Core/Demo.Core.csproj\",\"Reason\":\"dirty-related-paths\",\"ConflictingPaths\":[\"src/Core/Core.cs\"]},{\"Project\":\"src/Empty/Demo.Empty.csproj\",\"Reason\":\"not-selected\",\"ConflictingPaths\":[]}]", json);
        Assert.Contains("\"ReproduceCommand\":\"dnx Codebelt.Agentic.Cli --yes -- docfx --repo-root <root> --dry-run --seed 5\"", json);
        Assert.Contains("\"SelectedUids\":null,\"SelectedExamples\":null", json);
    }

    [Theory]
    [InlineData(new[] { "Demo.Extra", "Demo.Empty" }, "dnx Codebelt.Agentic.Cli --yes -- docfx --repo-root <root> --dry-run --project src/Empty/Demo.Empty.csproj --project src/Extra/Demo.Extra.csproj")]
    [InlineData(new string[0], "dnx Codebelt.Agentic.Cli --yes -- docfx --repo-root <root> --dry-run")]
    public void BuildScopeReport_ShouldReproduceAnUnseededDryRunByItsProjects(string[] selected, string command)
    {
        var git = EveryKindOfChange();

        Assert.Contains($"\"ReproduceCommand\":\"{command}\"", Build(DryRun(null), new Options(), _repo.Packets(git, selected), git));
    }

    [Fact]
    public void BuildScopeReport_ShouldLabelAProjectScope()
    {
        var git = EveryKindOfChange();

        var json = Build(new ScopePlan { Mode = "scoped", ScopeKind = "project", ScopeRestricted = true }, new Options { Operation = "repair" }, _repo.Packets(git, "Demo.Core"), git);

        Assert.Contains("\"SampleCompilation\":\"none\",\"BehavioralReview\":\"project-scoped\"", json);
        Assert.Contains("\"ReproduceCommand\":null", json); // only dry runs reproduce
    }

    [Fact]
    public void BuildScopeReport_ShouldReportTheSelectorsAndOrderedExamplesOfAUidScope()
    {
        var git = EveryKindOfChange();
        var plan = new ScopePlan { Mode = "scoped", ScopeKind = "uid", ScopeRestricted = true, HasUidScope = true };
        plan.CanonicalSelectors.AddRange(["Demo.Core.Widget", "Demo.Core.Gauge#1"]);
        plan.SelectedExampleIds.UnionWith(["Demo.Core.Gauge#1", "Demo.Core.Gauge#0"]);

        var json = Build(plan, new Options { ValidateSamples = true, Operation = "repair-csrun" }, _repo.Packets(git, "Demo.Core"), git);

        Assert.Contains("\"SelectedUids\":[\"Demo.Core.Widget\",\"Demo.Core.Gauge#1\"],\"SelectedExamples\":[\"Demo.Core.Gauge#0\",\"Demo.Core.Gauge#1\"]", json);
        Assert.Contains("\"SampleCompilation\":\"uid-scoped\",\"BehavioralReview\":\"uid-scoped\"", json);
    }

    [Fact]
    public void BuildScopeReport_ShouldOrderListsIndependentlyOfInsertion()
    {
        string[] Paths(string kind) => [Path.Combine(_repo.Repo, $"z/{kind}.cs"), Path.Combine(_repo.Repo, $"a/{kind}.cs")];
        var git = DocfxModels.GitState(unstaged: Paths("u"), staged: Paths("s"), renamed: Paths("r"), deleted: Paths("d"), untracked: Paths("n"));
        var packets = _repo.Packets(git, "Demo.Core");
        packets[0].SharedNamespaces.Add("Demo.Alpha");

        var json = Build(new ScopePlan(), new Options(), packets, git);

        Assert.Contains("\"SharedNamespaces\":[\"Demo.Alpha\",\"Demo.Shared\"]", json);
        Assert.Contains("\"Dirty\":{\"Available\":true,\"Staged\":[\"a/s.cs\",\"z/s.cs\"],\"Unstaged\":[\"a/u.cs\",\"z/u.cs\"],\"Renamed\":[\"a/r.cs\",\"z/r.cs\"],\"Deleted\":[\"a/d.cs\",\"z/d.cs\"],\"Untracked\":[\"a/n.cs\",\"z/n.cs\"]}", json);
    }

    private const string ExpectedFull = """
        {"Mode":"full","ScopeKind":"repository","Seed":null,"ScopeState":"authoritative","MetadataGroups":[{"Id":"api/g1","MetadataIndex":0,"Dest":"api/g1","Projects":["src/Core/Demo.Core.csproj","src/Extra/Demo.Extra.csproj"],"SelectedProject":"src/Core/Demo.Core.csproj"},{"Id":"api/g2","MetadataIndex":1,"Dest":"api/g2","Projects":["src/Extra/Demo.Extra.csproj"],"SelectedProject":"src/Extra/Demo.Extra.csproj"}],"SelectedProjects":["src/Core/Demo.Core.csproj","src/Empty/Demo.Empty.csproj","src/Extra/Demo.Extra.csproj"],"SelectedUids":null,"SelectedExamples":null,"SharedValidation":{"ApiDiscovery":"repository","DependencyBuild":"repository","DocfxCrossReferenceValidation":"repository","SampleCompilation":"repository","BehavioralReview":"repository"},"SkippedProjects":[],"Packets":[{"Project":"src/Core/Demo.Core.csproj","AssemblyName":"Demo.Core","PackageId":null,"MetadataGroups":["api/g1"],"Namespaces":["Demo.Core","Demo.Shared"],"SharedNamespaces":["Demo.Shared"],"TypeTargets":3,"ExtensionTargets":1,"OverwritePaths":[".docfx/api/namespaces/Demo.Core.md",".docfx/api/types/Demo.Core.Widget.md",".docfx/api/types/Demo.Core.WidgetExtensions.md","docs/lead.md","docs/shared.md"],"ReviewPaths":[".docfx/api/namespaces/Demo.Core.md",".docfx/api/namespaces/Demo.Shared.md",".docfx/api/types/Demo.Core.Gauge.md",".docfx/api/types/Demo.Core.Widget.md",".docfx/api/types/Demo.Core.WidgetExtensions.md",".docfx/api/types/Demo.Shared.Thing.md","docs/lead.md","docs/shared.md"],"DirtyRelatedPaths":["src/Core/Core.cs"],"Dirty":true,"Selected":true,"DiagnosticCounts":{"EXAMPLE_MISSING":2,"NAMESPACE_PAGE_MISSING":1}},{"Project":"src/Empty/Demo.Empty.csproj","AssemblyName":"Demo.Empty","PackageId":null,"MetadataGroups":[],"Namespaces":[],"SharedNamespaces":[],"TypeTargets":0,"ExtensionTargets":0,"OverwritePaths":[],"ReviewPaths":[],"DirtyRelatedPaths":[],"Dirty":false,"Selected":true,"DiagnosticCounts":{}},{"Project":"src/Extra/Demo.Extra.csproj","AssemblyName":"Demo.Extra","PackageId":"Demo.Extra.Package","MetadataGroups":["api/g1","api/g2"],"Namespaces":["Demo.Extra","Demo.Shared"],"SharedNamespaces":["Demo.Shared"],"TypeTargets":2,"ExtensionTargets":0,"OverwritePaths":[".docfx/api/types/Demo.Extra.Gizmo.md","docs/shared.md"],"ReviewPaths":[".docfx/api/namespaces/Demo.Extra.md",".docfx/api/namespaces/Demo.Shared.md",".docfx/api/types/Demo.Extra.Gizmo.md",".docfx/api/types/Demo.Shared.Thing.md","docs/shared.md"],"DirtyRelatedPaths":[],"Dirty":false,"Selected":true,"DiagnosticCounts":{"NAMESPACE_PAGE_MISSING":1}}],"Dirty":{"Available":true,"Staged":["docs/free.md"],"Unstaged":["src/Core/Core.cs"],"Renamed":["docs/renamed.md"],"Deleted":["docs/deleted.md"],"Untracked":["docs/new.md"]},"SkippedFamilies":[{"FamilyId":"Box-arity","NamespaceUid":"Demo.Core","AnchorUid":"Demo.Core.Box`1","CoveredUids":["Demo.Core.Box`2"],"Rationale":"generic-arity","Valid":true}],"ReproduceCommand":null,"ResumeCommand":null}
        """;

    private ScopeReport ManifestScope(string mode, long? seed, params string[] uids)
    {
        var git = DocfxModels.GitState(unstaged: [Path.Combine(_repo.Repo, "src/Core/Core.cs")]);
        var plan = new ScopePlan { Mode = mode, Seed = seed, HasUidScope = uids.Length > 0, ScopeRestricted = true };
        plan.CanonicalSelectors.AddRange(uids);
        return BuildScopeReport(plan, new Options(), _repo.Packets(git, "Demo.Extra"), _repo.Groups(), git, Families(), _repo.Repo, NewReport());
    }

    private void Write(string path, ScopeReport scope, string apiModelSource, Report? report = null) =>
        WriteProjectManifest(path, _repo.Repo, Path.Combine(_repo.Docfx, "docfx.json"), scope, apiModelSource, report ?? NewReport(), DocfxValidator.JsonOptions);

    private static string Normalize(string json) => json.ReplaceLineEndings("\n");

    [Fact]
    public void WriteProjectManifest_ShouldRecordTheScopeAndEmitAReviewTemplate()
    {
        var manifest = Path.Combine(".bot", "scope", "manifest.json");
        var report = NewReport();
        var scope = ManifestScope("dry-run", 11);

        Write(manifest, scope, "build-backed", report);

        var manifestFull = Path.Combine(_repo.Repo, manifest);
        var reviewFull = Path.Combine(_repo.Repo, ".bot", "scope", "manifest.review.json");
        Assert.Equal(Normalize(ExpectedManifest), Normalize(File.ReadAllText(manifestFull)));
        Assert.Equal(Normalize(ExpectedReviewTemplate), Normalize(File.ReadAllText(reviewFull))); // every selected packet's review pages
        Assert.Equal((".bot/scope/manifest.json", ".bot/scope/manifest.review.json"), (report.ProjectManifestPath, report.ReviewReportPath));
        Assert.Equal($"dnx Codebelt.Agentic.Cli --yes -- docfx --repo-root <root> --resume-project-manifest \"{Path.GetFullPath(manifestFull)}\" --review-report \"{Path.GetFullPath(reviewFull)}\" --build-api-model --validate-samples --verify-docfx-build --json",
            scope.ResumeCommand);
    }

    [Fact]
    public void WriteProjectManifest_ShouldKeepAnExistingReviewAndSaveTheSelectors()
    {
        var manifest = Path.Combine(".bot", "scope", "manifest.json");
        var review = _repo.Write(".bot/scope/manifest.review.json", "kept");

        Write(manifest, ManifestScope("scoped", null, "Demo.Extra.Gizmo"), "source-scan");

        Assert.Equal("kept", File.ReadAllText(review));
        Assert.Contains("\"selectedUids\": [\n    \"Demo.Extra.Gizmo\"\n  ]", Normalize(File.ReadAllText(Path.Combine(_repo.Repo, manifest))));
    }

    [Theory]
    [InlineData(false)] // a scope without selectors, at the repository root
    [InlineData(true)] // a UID scope whose selectors all failed to resolve
    public void WriteProjectManifest_ShouldOmitAnEmptySelectorList(bool failedUidScope)
    {
        var scope = ManifestScope("scoped", null);
        if (failedUidScope)
        {
            scope.SelectedUids = [];
        }

        Write("root-manifest.json", scope, "source-scan");

        Assert.DoesNotContain("selectedUids", File.ReadAllText(Path.Combine(_repo.Repo, "root-manifest.json")), StringComparison.Ordinal);
    }

    private const string ExpectedManifest = """
        {
          "schemaVersion": 2,
          "repoRoot": ".",
          "docfxPath": ".docfx/docfx.json",
          "apiModelSource": "build-backed",
          "runMode": "dry-run",
          "seed": 11,
          "scopeState": "authoritative",
          "metadataGroups": [
            {
              "id": "api/g1",
              "metadataIndex": 0,
              "dest": "api/g1",
              "projects": [
                "src/Core/Demo.Core.csproj",
                "src/Extra/Demo.Extra.csproj"
              ],
              "selectedProject": "src/Extra/Demo.Extra.csproj"
            },
            {
              "id": "api/g2",
              "metadataIndex": 1,
              "dest": "api/g2",
              "projects": [
                "src/Extra/Demo.Extra.csproj"
              ],
              "selectedProject": "src/Extra/Demo.Extra.csproj"
            }
          ],
          "packets": [
            {
              "project": "src/Core/Demo.Core.csproj",
              "assemblyName": "Demo.Core",
              "metadataGroups": [
                "api/g1"
              ],
              "namespaces": [
                "Demo.Core",
                "Demo.Shared"
              ],
              "sharedNamespaces": [
                "Demo.Shared"
              ],
              "typeTargets": 3,
              "extensionTargets": 1,
              "overwritePaths": [
                ".docfx/api/namespaces/Demo.Core.md",
                ".docfx/api/types/Demo.Core.Widget.md",
                ".docfx/api/types/Demo.Core.WidgetExtensions.md",
                "docs/lead.md",
                "docs/shared.md"
              ],
              "reviewPaths": [
                ".docfx/api/namespaces/Demo.Core.md",
                ".docfx/api/namespaces/Demo.Shared.md",
                ".docfx/api/types/Demo.Core.Gauge.md",
                ".docfx/api/types/Demo.Core.Widget.md",
                ".docfx/api/types/Demo.Core.WidgetExtensions.md",
                ".docfx/api/types/Demo.Shared.Thing.md",
                "docs/lead.md",
                "docs/shared.md"
              ],
              "dirtyRelatedPaths": [
                "src/Core/Core.cs"
              ],
              "dirty": true,
              "selected": false,
              "diagnosticCounts": {}
            },
            {
              "project": "src/Empty/Demo.Empty.csproj",
              "assemblyName": "Demo.Empty",
              "metadataGroups": [],
              "namespaces": [],
              "sharedNamespaces": [],
              "typeTargets": 0,
              "extensionTargets": 0,
              "overwritePaths": [],
              "reviewPaths": [],
              "dirtyRelatedPaths": [],
              "dirty": false,
              "selected": false,
              "diagnosticCounts": {}
            },
            {
              "project": "src/Extra/Demo.Extra.csproj",
              "assemblyName": "Demo.Extra",
              "packageId": "Demo.Extra.Package",
              "metadataGroups": [
                "api/g1",
                "api/g2"
              ],
              "namespaces": [
                "Demo.Extra",
                "Demo.Shared"
              ],
              "sharedNamespaces": [
                "Demo.Shared"
              ],
              "typeTargets": 2,
              "extensionTargets": 0,
              "overwritePaths": [
                ".docfx/api/types/Demo.Extra.Gizmo.md",
                "docs/shared.md"
              ],
              "reviewPaths": [
                ".docfx/api/namespaces/Demo.Extra.md",
                ".docfx/api/namespaces/Demo.Shared.md",
                ".docfx/api/types/Demo.Extra.Gizmo.md",
                ".docfx/api/types/Demo.Shared.Thing.md",
                "docs/shared.md"
              ],
              "dirtyRelatedPaths": [],
              "dirty": false,
              "selected": true,
              "diagnosticCounts": {}
            }
          ],
          "dirty": {
            "available": true,
            "staged": [],
            "unstaged": [
              "src/Core/Core.cs"
            ],
            "renamed": [],
            "deleted": [],
            "untracked": []
          },
          "skippedFamilies": [
            {
              "familyId": "Box-arity",
              "namespaceUid": "Demo.Core",
              "anchorUid": "Demo.Core.Box\u00601",
              "coveredUids": [
                "Demo.Core.Box\u00602"
              ],
              "rationale": "generic-arity",
              "valid": true
            }
          ]
        }
        """;

    private const string ExpectedReviewTemplate = """
        {
          "schemaVersion": 1,
          "pages": [
            {
              "path": ".docfx/api/namespaces/Demo.Extra.md",
              "evidence": "",
              "purpose": "",
              "observableOutcome": "",
              "patternComparison": ""
            },
            {
              "path": ".docfx/api/namespaces/Demo.Shared.md",
              "evidence": "",
              "purpose": "",
              "observableOutcome": "",
              "patternComparison": ""
            },
            {
              "path": ".docfx/api/types/Demo.Extra.Gizmo.md",
              "evidence": "",
              "purpose": "",
              "observableOutcome": "",
              "patternComparison": ""
            },
            {
              "path": ".docfx/api/types/Demo.Shared.Thing.md",
              "evidence": "",
              "purpose": "",
              "observableOutcome": "",
              "patternComparison": ""
            },
            {
              "path": "docs/shared.md",
              "evidence": "",
              "purpose": "",
              "observableOutcome": "",
              "patternComparison": ""
            }
          ]
        }
        """;

    private string Validate(string? reviewPath, ScopePlan? plan = null, string? content = null)
    {
        if (content is not null)
        {
            _repo.Write(reviewPath!, content);
        }
        var git = DocfxModels.GitState(unstaged: [_repo.Markdown[0], _repo.Markdown[1], _repo.Markdown[4], Path.Combine(_repo.Docfx, "api/types/Demo.Core.Gauge.md")]);
        var report = NewReport();
        ValidateChangedPageReview(reviewPath, _repo.Repo, _repo.Packets(git, "Demo.Core"), git, plan ?? new ScopePlan(), report);
        return DocfxModels.Messages(report.Errors) + "|" + report.ReviewReportPath;
    }

    private const string ReviewRequired = "REVIEW_REPORT_MISSING|||Resumed project authoring requires --review-report <path>. Complete the template emitted beside the project manifest so every changed page is reviewed before scoped completion.|";
    private const string InvalidReview = "The review report must use schemaVersion 1 and contain a pages array.";

    [Theory]
    [InlineData(null, null, ReviewRequired)]
    [InlineData("  ", null, ReviewRequired)]
    [InlineData("review/none.json", null, "REVIEW_REPORT_MISSING|review/none.json||The changed-page review report does not exist.|")]
    [InlineData("review/noschema.json", """{"pages":[]}""", "REVIEW_REPORT_INVALID|review/noschema.json||" + InvalidReview + "|")]
    [InlineData("review/schema2.json", """{"schemaVersion":2,"pages":[]}""", "REVIEW_REPORT_INVALID|review/schema2.json||" + InvalidReview + "|")]
    [InlineData("review/nopages.json", """{"schemaVersion":1}""", "REVIEW_REPORT_INVALID|review/nopages.json||" + InvalidReview + "|")]
    [InlineData("review/objpages.json", """{"schemaVersion":1,"pages":{}}""", "REVIEW_REPORT_INVALID|review/objpages.json||" + InvalidReview + "|")]
    public void ValidateChangedPageReview_ShouldRequireAValidReviewReport(string? path, string? content, string expected)
    {
        Assert.Equal(expected, Validate(path, content: content));
    }

    [Theory]
    [InlineData("review/text.json", """{"schemaVersion":"1","pages":[]}""")]
    [InlineData("review/bad.json", "{")]
    public void ValidateChangedPageReview_ShouldRejectAnUnreadableReviewReport(string path, string content)
    {
        Assert.StartsWith($"REVIEW_REPORT_INVALID|{path}||Unable to read the changed-page review report: ", Validate(path, content: content));
    }

    private const string Review = """
        {
          // comments and trailing commas are accepted
          "schemaVersion": 1,
          "pages": [
            {"path":".docfx/api/namespaces/Demo.Core.md","evidence":"tests/WidgetTest.cs","purpose":"Shows how a worker configures the widget before use.","observableOutcome":"Prints the formatted widget.","patternComparison":"Matches the repository's widget integration tests."},
            {"path":".docfx/api/types/Demo.Core.Widget.md","evidence":"todo","purpose":"","observableOutcome":"same as above","patternComparison":"Looks good!"},
            {"path":"  "},
            {"evidence":"no path"},
          ],
        }
        """;

    [Fact]
    public void ValidateChangedPageReview_ShouldRequireSpecificReviewOfEveryChangedPage()
    {
        Assert.Equal(string.Join("\n",
            "REVIEW_REPORT_INCOMPLETE|.docfx/api/types/Demo.Core.Widget.md||Review field 'evidence' must contain page-specific evidence or analysis (minimum 5 characters).",
            "REVIEW_REPORT_INCOMPLETE|.docfx/api/types/Demo.Core.Widget.md||Review field 'purpose' must contain page-specific evidence or analysis (minimum 20 characters).",
            "REVIEW_REPORT_INCOMPLETE|.docfx/api/types/Demo.Core.Widget.md||Review field 'observableOutcome' must contain page-specific evidence or analysis (minimum 10 characters).",
            "REVIEW_REPORT_INCOMPLETE|.docfx/api/types/Demo.Core.Widget.md||Review field 'patternComparison' must contain page-specific evidence or analysis (minimum 20 characters).",
            "REVIEW_REPORT_INCOMPLETE|docs/shared.md||The changed page is missing from the review report.|review/review.json"),
            Validate("review/review.json", content: Review)); // the deleted Gauge page needs no review
    }

    [Fact]
    public void ValidateChangedPageReview_ShouldReviewOnlyTheSelectedPagesOfAUidScope()
    {
        var plan = new ScopePlan { ScopeRestricted = true, HasUidScope = true };
        plan.SelectedOverwriteFiles.Add(Path.GetFullPath(_repo.Markdown[0]));

        Assert.Equal("|review/review.json", Validate("review/review.json", plan, Review));
    }
}
