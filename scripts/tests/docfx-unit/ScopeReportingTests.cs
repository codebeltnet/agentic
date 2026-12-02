using System.Collections;
using System.Text.Encodings.Web;
using System.Text.Json;

// Scope reporting: the JSON scope report for each run mode (shared-validation labels, packets, skipped projects and
// families, dirty state, dry-run reproduction), the resumable project manifest with its review template, and the
// changed-page review gate that scoped resumption must pass.
internal static class ScopeReportingTests
{
    public static void Run(DocfxTestHost h)
    {
        var root = RunActionTarget.NewTempRoot("docfx-unit-scope-reporting");
        try
        {
            var f = ProjectPacketTests.CreateRepository(root);
            ScopeReports(h, f);
            Manifest(h, f, root);
            Review(h, f);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static IList Packets(DocfxTestHost h, ProjectPacketTests.Fixture f, object git, params string[] selected)
    {
        var ws = ScopeTarget.Workspace(h, f.Repo, ProjectPacketTests.Projects(h, f), f.Markdown);
        var packets = ProjectPacketTests.Build(h, f, ws, git);
        foreach (var packet in packets)
        {
            if (selected.Contains(h.Get<string>(h.GetObj(packet!, "Project")!, "AssemblyName")))
            {
                h.Set(packet!, "Selected", true);
            }
        }
        return packets;
    }

    private static object Report(DocfxTestHost h, ProjectPacketTests.Fixture f)
    {
        var report = ScopeTarget.Report(h);
        h.Set(report, "DocfxPath", Path.Combine(f.Docfx, "docfx.json"));
        return report;
    }

    private static IList Families(DocfxTestHost h)
    {
        var family = h.New(ScopeTarget.Model(h, "SkippedFamily"), "Box-arity", "Demo.Core", "Demo.Core.Box`1", new List<string> { "Demo.Core.Box`2" }, "generic-arity");
        h.Set(family, "Valid", true);
        return ScopeTarget.List(ScopeTarget.Model(h, "SkippedFamily"), [family]);
    }

    private static string Build(DocfxTestHost h, ProjectPacketTests.Fixture f, object plan, Action<object>? configureOptions, IList packets, object git, IList families, object report) =>
        JsonSerializer.Serialize(ScopeTarget.Call(h, "BuildScopeReport", plan, ScopeTarget.Options(h, configureOptions), packets,
            ProjectPacketTests.Groups(h, f), git, families, f.Repo, report), Relaxed);

    private static readonly JsonSerializerOptions Relaxed = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static void ScopeReports(DocfxTestHost h, ProjectPacketTests.Fixture f)
    {
        using var a = new SoftAssert(h);
        var git = ScopeTarget.GitState(h,
            unstaged: [Path.Combine(f.Repo, "src/Core/Core.cs")],
            staged: [Path.Combine(f.Repo, "docs/free.md")],
            renamed: [Path.Combine(f.Repo, "docs/renamed.md")],
            deleted: [Path.Combine(f.Repo, "docs/deleted.md")],
            untracked: [Path.Combine(f.Repo, "docs/new.md")]);

        var fullReport = Report(h, f);
        foreach (var (code, ns) in new[] { ("EXAMPLE_MISSING", "Demo.Core"), ("EXAMPLE_MISSING", "Demo.Core"), ("NAMESPACE_PAGE_MISSING", "Demo.Shared"), ("GLOBAL", (string?)null) })
        {
            ((IList)h.GetObj(fullReport, "Errors")!).Add(h.New("Diagnostic", code, null, ns, "message", null, null));
        }
        var full = Build(h, f, ScopeTarget.ScopePlan(h),
            o => { h.Set(o, "BuildApiModel", true); h.Set(o, "VerifyDocfxBuild", true); h.Set(o, "ValidateSamples", true); h.Set(o, "Operation", "audit"); },
            Packets(h, f, git, "Demo.Core", "Demo.Empty", "Demo.Extra"), git, Families(h), fullReport);
        a.Equal(ExpectedFull, full, "a repository scope report with every shared validation enabled");

        var dryPlan = ScopeTarget.ScopePlan(h, p => { h.Set(p, "Mode", "dry-run"); h.Set(p, "ScopeKind", "dry-run"); h.Set(p, "ScopeRestricted", true); h.Set(p, "Seed", 5L); });
        var dry = Build(h, f, dryPlan, o => h.Set(o, "ValidateSamples", true), Packets(h, f, git, "Demo.Extra"), git,
            ScopeTarget.List(ScopeTarget.Model(h, "SkippedFamily"), []), Report(h, f));
        a.Contains("\"SampleCompilation\":\"dry-run\",\"BehavioralReview\":\"none\"", dry, "a dry run labels sample compilation dry-run scoped");
        a.Contains("\"SkippedProjects\":[{\"Project\":\"src/Core/Demo.Core.csproj\",\"Reason\":\"dirty-related-paths\",\"ConflictingPaths\":[\"src/Core/Core.cs\"]},{\"Project\":\"src/Empty/Demo.Empty.csproj\",\"Reason\":\"not-selected\",\"ConflictingPaths\":[]}]",
            dry, "unselected dirty and clean projects explain why they were skipped");
        a.Contains("\"ReproduceCommand\":\"docfx.cs --repo-root <root> --dry-run --seed 5\"", dry, "a seeded dry run reproduces by seed");
        a.Contains("\"SelectedUids\":null,\"SelectedExamples\":null", dry, "a dry run has no UID or example selection");

        h.Set(dryPlan, "Seed", null);
        var unseeded = Build(h, f, dryPlan, null, Packets(h, f, git, "Demo.Extra", "Demo.Empty"), git,
            ScopeTarget.List(ScopeTarget.Model(h, "SkippedFamily"), []), Report(h, f));
        a.Contains("\"ReproduceCommand\":\"docfx.cs --repo-root <root> --dry-run --project src/Empty/Demo.Empty.csproj --project src/Extra/Demo.Extra.csproj\"", unseeded,
            "an unseeded dry run reproduces by its selected projects");
        var none = Build(h, f, dryPlan, null, Packets(h, f, git), git, ScopeTarget.List(ScopeTarget.Model(h, "SkippedFamily"), []), Report(h, f));
        a.Contains("\"ReproduceCommand\":\"docfx.cs --repo-root <root> --dry-run\"", none, "an empty dry-run selection reproduces without trailing arguments");

        var projectPlan = ScopeTarget.ScopePlan(h, p => { h.Set(p, "Mode", "scoped"); h.Set(p, "ScopeKind", "project"); h.Set(p, "ScopeRestricted", true); });
        var project = Build(h, f, projectPlan, o => h.Set(o, "Operation", "repair"), Packets(h, f, git, "Demo.Core"), git,
            ScopeTarget.List(ScopeTarget.Model(h, "SkippedFamily"), []), Report(h, f));
        a.Contains("\"SampleCompilation\":\"none\",\"BehavioralReview\":\"project-scoped\"", project, "a project scope labels behavioral review project-scoped");
        a.Contains("\"ReproduceCommand\":null", project, "only dry runs carry a reproduce command");

        var uidPlan = ScopeTarget.ScopePlan(h, p => { h.Set(p, "Mode", "scoped"); h.Set(p, "ScopeKind", "uid"); h.Set(p, "ScopeRestricted", true); h.Set(p, "HasUidScope", true); });
        h.Get<List<string>>(uidPlan, "CanonicalSelectors").AddRange(["Demo.Core.Widget", "Demo.Core.Gauge#1"]);
        ((HashSet<string>)h.GetObj(uidPlan, "SelectedExampleIds")!).Add("Demo.Core.Gauge#1");
        ((HashSet<string>)h.GetObj(uidPlan, "SelectedExampleIds")!).Add("Demo.Core.Gauge#0");
        var uid = Build(h, f, uidPlan, o => { h.Set(o, "ValidateSamples", true); h.Set(o, "Operation", "repair-csrun"); }, Packets(h, f, git, "Demo.Core"), git,
            ScopeTarget.List(ScopeTarget.Model(h, "SkippedFamily"), []), Report(h, f));
        a.Contains("\"SelectedUids\":[\"Demo.Core.Widget\",\"Demo.Core.Gauge#1\"],\"SelectedExamples\":[\"Demo.Core.Gauge#0\",\"Demo.Core.Gauge#1\"]", uid,
            "a UID scope reports its canonical selectors and ordered example identities");
        a.Contains("\"SampleCompilation\":\"uid-scoped\",\"BehavioralReview\":\"uid-scoped\"", uid, "a UID scope labels sample compilation and behavioral review uid-scoped");

        // Report lists are ordered independently of insertion order.
        var unordered = ScopeTarget.GitState(h,
            unstaged: [Path.Combine(f.Repo, "z/u.cs"), Path.Combine(f.Repo, "a/u.cs")],
            staged: [Path.Combine(f.Repo, "z/s.cs"), Path.Combine(f.Repo, "a/s.cs")],
            renamed: [Path.Combine(f.Repo, "z/r.cs"), Path.Combine(f.Repo, "a/r.cs")],
            deleted: [Path.Combine(f.Repo, "z/d.cs"), Path.Combine(f.Repo, "a/d.cs")],
            untracked: [Path.Combine(f.Repo, "z/n.cs"), Path.Combine(f.Repo, "a/n.cs")]);
        var orderedPackets = Packets(h, f, unordered, "Demo.Core");
        h.Get<List<string>>(orderedPackets[0]!, "SharedNamespaces").Add("Demo.Alpha");
        var ordered = Build(h, f, ScopeTarget.ScopePlan(h), null, orderedPackets, unordered, ScopeTarget.List(ScopeTarget.Model(h, "SkippedFamily"), []), Report(h, f));
        a.Contains("\"SharedNamespaces\":[\"Demo.Alpha\",\"Demo.Shared\"]", ordered, "shared namespaces are reported in ordinal order");
        a.Contains("\"Dirty\":{\"Available\":true,\"Staged\":[\"a/s.cs\",\"z/s.cs\"],\"Unstaged\":[\"a/u.cs\",\"z/u.cs\"],\"Renamed\":[\"a/r.cs\",\"z/r.cs\"],\"Deleted\":[\"a/d.cs\",\"z/d.cs\"],\"Untracked\":[\"a/n.cs\",\"z/n.cs\"]}",
            ordered, "dirty paths are reported relative and ordered per category");
    }

    private const string ExpectedFull = """
        {"Mode":"full","ScopeKind":"repository","Seed":null,"ScopeState":"authoritative","MetadataGroups":[{"Id":"api/g1","MetadataIndex":0,"Dest":"api/g1","Projects":["src/Core/Demo.Core.csproj","src/Extra/Demo.Extra.csproj"],"SelectedProject":"src/Core/Demo.Core.csproj"},{"Id":"api/g2","MetadataIndex":1,"Dest":"api/g2","Projects":["src/Extra/Demo.Extra.csproj"],"SelectedProject":"src/Extra/Demo.Extra.csproj"}],"SelectedProjects":["src/Core/Demo.Core.csproj","src/Empty/Demo.Empty.csproj","src/Extra/Demo.Extra.csproj"],"SelectedUids":null,"SelectedExamples":null,"SharedValidation":{"ApiDiscovery":"repository","DependencyBuild":"repository","DocfxCrossReferenceValidation":"repository","SampleCompilation":"repository","BehavioralReview":"repository"},"SkippedProjects":[],"Packets":[{"Project":"src/Core/Demo.Core.csproj","AssemblyName":"Demo.Core","PackageId":null,"MetadataGroups":["api/g1"],"Namespaces":["Demo.Core","Demo.Shared"],"SharedNamespaces":["Demo.Shared"],"TypeTargets":3,"ExtensionTargets":1,"OverwritePaths":[".docfx/api/namespaces/Demo.Core.md",".docfx/api/types/Demo.Core.Widget.md",".docfx/api/types/Demo.Core.WidgetExtensions.md","docs/lead.md","docs/shared.md"],"ReviewPaths":[".docfx/api/namespaces/Demo.Core.md",".docfx/api/namespaces/Demo.Shared.md",".docfx/api/types/Demo.Core.Gauge.md",".docfx/api/types/Demo.Core.Widget.md",".docfx/api/types/Demo.Core.WidgetExtensions.md",".docfx/api/types/Demo.Shared.Thing.md","docs/lead.md","docs/shared.md"],"DirtyRelatedPaths":["src/Core/Core.cs"],"Dirty":true,"Selected":true,"DiagnosticCounts":{"EXAMPLE_MISSING":2,"NAMESPACE_PAGE_MISSING":1}},{"Project":"src/Empty/Demo.Empty.csproj","AssemblyName":"Demo.Empty","PackageId":null,"MetadataGroups":[],"Namespaces":[],"SharedNamespaces":[],"TypeTargets":0,"ExtensionTargets":0,"OverwritePaths":[],"ReviewPaths":[],"DirtyRelatedPaths":[],"Dirty":false,"Selected":true,"DiagnosticCounts":{}},{"Project":"src/Extra/Demo.Extra.csproj","AssemblyName":"Demo.Extra","PackageId":"Demo.Extra.Package","MetadataGroups":["api/g1","api/g2"],"Namespaces":["Demo.Extra","Demo.Shared"],"SharedNamespaces":["Demo.Shared"],"TypeTargets":2,"ExtensionTargets":0,"OverwritePaths":[".docfx/api/types/Demo.Extra.Gizmo.md","docs/shared.md"],"ReviewPaths":[".docfx/api/namespaces/Demo.Extra.md",".docfx/api/namespaces/Demo.Shared.md",".docfx/api/types/Demo.Extra.Gizmo.md",".docfx/api/types/Demo.Shared.Thing.md","docs/shared.md"],"DirtyRelatedPaths":[],"Dirty":false,"Selected":true,"DiagnosticCounts":{"NAMESPACE_PAGE_MISSING":1}}],"Dirty":{"Available":true,"Staged":["docs/free.md"],"Unstaged":["src/Core/Core.cs"],"Renamed":["docs/renamed.md"],"Deleted":["docs/deleted.md"],"Untracked":["docs/new.md"]},"SkippedFamilies":[{"FamilyId":"Box-arity","NamespaceUid":"Demo.Core","AnchorUid":"Demo.Core.Box`1","CoveredUids":["Demo.Core.Box`2"],"Rationale":"generic-arity","Valid":true}],"ReproduceCommand":null,"ResumeCommand":null}
        """;

    private static void Manifest(DocfxTestHost h, ProjectPacketTests.Fixture f, string root)
    {
        using var a = new SoftAssert(h);
        var git = ScopeTarget.GitState(h, unstaged: [Path.Combine(f.Repo, "src/Core/Core.cs")]);
        object ScopeReport(string mode, long? seed, params string[] uids)
        {
            var plan = ScopeTarget.ScopePlan(h, p => { h.Set(p, "Mode", mode); h.Set(p, "Seed", seed); h.Set(p, "HasUidScope", uids.Length > 0); h.Set(p, "ScopeRestricted", true); });
            h.Get<List<string>>(plan, "CanonicalSelectors").AddRange(uids);
            return ScopeTarget.Call(h, "BuildScopeReport", plan, ScopeTarget.Options(h), Packets(h, f, git, "Demo.Extra"), ProjectPacketTests.Groups(h, f), git,
                Families(h), f.Repo, Report(h, f))!;
        }

        var manifestPath = Path.Combine(".bot", "scope", "manifest.json");
        var report = Report(h, f);
        var scope = ScopeReport("dry-run", 11);
        WriteManifest(h, manifestPath, f.Repo, Path.Combine(f.Docfx, "docfx.json"), scope, "build-backed", report);
        var manifestFull = Path.Combine(f.Repo, manifestPath);
        var reviewFull = Path.Combine(f.Repo, ".bot", "scope", "manifest.review.json");
        a.Equal(Normalize(ExpectedManifest), Normalize(File.ReadAllText(manifestFull)), "the project manifest records scope, packets, dirty baseline and families");
        a.Equal(Normalize(ExpectedReviewTemplate), Normalize(File.ReadAllText(reviewFull)), "a review template lists every selected packet's review pages");
        a.Equal(".bot/scope/manifest.json|.bot/scope/manifest.review.json", $"{h.GetObj(report, "ProjectManifestPath")}|{h.GetObj(report, "ReviewReportPath")}", "the report names the manifest and its review report");
        a.Equal($"docfx.cs --repo-root <root> --resume-project-manifest \"{Path.GetFullPath(manifestFull)}\" --review-report \"{Path.GetFullPath(reviewFull)}\" --build-api-model --validate-samples --verify-docfx-build --json",
            h.GetObj(scope, "ResumeCommand"), "the scope report carries the full resume command");

        // An existing review report is never overwritten, and a selector scope is saved for resumption.
        File.WriteAllText(reviewFull, "kept");
        var uidScope = ScopeReport("scoped", null, "Demo.Extra.Gizmo");
        WriteManifest(h, manifestPath, f.Repo, Path.Combine(f.Docfx, "docfx.json"), uidScope, "source-scan", Report(h, f));
        a.Equal("kept", File.ReadAllText(reviewFull), "an existing review report is preserved");
        a.Contains("\"selectedUids\": [\n    \"Demo.Extra.Gizmo\"\n  ]", Normalize(File.ReadAllText(manifestFull)), "a UID scope saves its selectors");

        // A manifest at the repository root needs no directory to be created.
        WriteManifest(h, "root-manifest.json", f.Repo, Path.Combine(f.Docfx, "docfx.json"), ScopeReport("scoped", null), "source-scan", Report(h, f));
        a.True(!File.ReadAllText(Path.Combine(f.Repo, "root-manifest.json")).Contains("selectedUids", StringComparison.Ordinal), "a scope without selectors omits them");

        // A UID scope whose selectors all failed to resolve saves no selectors rather than an empty list.
        var failedUidScope = ScopeReport("scoped", null);
        h.Set(failedUidScope, "SelectedUids", new List<string>());
        WriteManifest(h, "failed-manifest.json", f.Repo, Path.Combine(f.Docfx, "docfx.json"), failedUidScope, "source-scan", Report(h, f));
        a.True(!File.ReadAllText(Path.Combine(f.Repo, "failed-manifest.json")).Contains("selectedUids", StringComparison.Ordinal), "an empty selector list is omitted");
    }

    private static string Normalize(string json) => json.ReplaceLineEndings("\n");

    // Before extraction the manifest writer uses DocfxValidator's serializer options; once extracted it receives them.
    private static void WriteManifest(DocfxTestHost h, string path, string repoRoot, string docfxPath, object scope, string apiModelSource, object report)
    {
        var jsonOptions = h.Type("DocfxValidator").GetField("JsonOptions", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public)!.GetValue(null);
        var extracted = h.Assembly.GetType("DocfxScopeReporting") is not null;
        if (extracted)
        {
            ScopeTarget.Call(h, "WriteProjectManifest", path, repoRoot, docfxPath, scope, apiModelSource, report, jsonOptions);
        }
        else
        {
            ScopeTarget.Call(h, "WriteProjectManifest", path, repoRoot, docfxPath, scope, apiModelSource, report);
        }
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

    private static void Review(DocfxTestHost h, ProjectPacketTests.Fixture f)
    {
        using var a = new SoftAssert(h);
        var git = ScopeTarget.GitState(h, unstaged: [f.Markdown[0], f.Markdown[1], f.Markdown[4], Path.Combine(f.Docfx, "api/types/Demo.Core.Gauge.md")]);
        string Validate(string? reviewPath, object? plan = null, string? content = null)
        {
            if (content is not null)
            {
                ScopeTarget.Write(f.Repo, reviewPath!, content);
            }
            var report = Report(h, f);
            ScopeTarget.Call(h, "ValidateChangedPageReview", reviewPath, f.Repo, Packets(h, f, git, "Demo.Core"), git, plan ?? ScopeTarget.ScopePlan(h), report);
            return ScopeTarget.Messages(h, report) + "|" + h.GetObj(report, "ReviewReportPath");
        }

        a.Equal("REVIEW_REPORT_MISSING|||Resumed project authoring requires --review-report <path>. Complete the template emitted beside the project manifest so every changed page is reviewed before scoped completion.|",
            Validate(null), "resumed authoring requires a review report");
        a.Equal("REVIEW_REPORT_MISSING|||Resumed project authoring requires --review-report <path>. Complete the template emitted beside the project manifest so every changed page is reviewed before scoped completion.|",
            Validate("  "), "a blank review report path is missing");
        a.Equal("REVIEW_REPORT_MISSING|review/none.json||The changed-page review report does not exist.|", Validate("review/none.json"), "a missing review report is reported");
        const string Invalid = "REVIEW_REPORT_INVALID|review/{0}||The review report must use schemaVersion 1 and contain a pages array.|";
        a.Equal(string.Format(Invalid, "noschema.json"), Validate("review/noschema.json", content: """{"pages":[]}"""), "a review report needs a schema version");
        a.Equal(string.Format(Invalid, "schema2.json"), Validate("review/schema2.json", content: """{"schemaVersion":2,"pages":[]}"""), "a review report needs schema version 1");
        a.Equal(string.Format(Invalid, "nopages.json"), Validate("review/nopages.json", content: """{"schemaVersion":1}"""), "a review report needs pages");
        a.Equal(string.Format(Invalid, "objpages.json"), Validate("review/objpages.json", content: """{"schemaVersion":1,"pages":{}}"""), "pages must be an array");
        a.Contains("REVIEW_REPORT_INVALID|review/text.json||Unable to read the changed-page review report: ", Validate("review/text.json", content: """{"schemaVersion":"1","pages":[]}"""),
            "a non-numeric schema version is unreadable");
        a.Contains("REVIEW_REPORT_INVALID|review/bad.json||Unable to read the changed-page review report: ", Validate("review/bad.json", content: "{"), "malformed JSON is unreadable");

        const string Complete = """{"path":"%P","evidence":"tests/WidgetTest.cs","purpose":"Shows how a worker configures the widget before use.","observableOutcome":"Prints the formatted widget.","patternComparison":"Matches the repository's widget integration tests."}""";
        string Page(string path) => Complete.Replace("%P", path);
        var review = $$"""
            {
              // comments and trailing commas are accepted
              "schemaVersion": 1,
              "pages": [
                {{Page(".docfx/api/namespaces/Demo.Core.md")}},
                {"path":".docfx/api/types/Demo.Core.Widget.md","evidence":"todo","purpose":"","observableOutcome":"same as above","patternComparison":"Looks good!"},
                {"path":"  "},
                {"evidence":"no path"},
              ],
            }
            """;
        a.Equal(string.Join("\n",
                "REVIEW_REPORT_INCOMPLETE|.docfx/api/types/Demo.Core.Widget.md||Review field 'evidence' must contain page-specific evidence or analysis (minimum 5 characters).",
                "REVIEW_REPORT_INCOMPLETE|.docfx/api/types/Demo.Core.Widget.md||Review field 'purpose' must contain page-specific evidence or analysis (minimum 20 characters).",
                "REVIEW_REPORT_INCOMPLETE|.docfx/api/types/Demo.Core.Widget.md||Review field 'observableOutcome' must contain page-specific evidence or analysis (minimum 10 characters).",
                "REVIEW_REPORT_INCOMPLETE|.docfx/api/types/Demo.Core.Widget.md||Review field 'patternComparison' must contain page-specific evidence or analysis (minimum 20 characters).",
                "REVIEW_REPORT_INCOMPLETE|docs/shared.md||The changed page is missing from the review report.|review/review.json"),
            Validate("review/review.json", content: review),
            "every changed, existing page of the selected packets needs specific, non-placeholder review fields");

        var uidPlan = ScopeTarget.ScopePlan(h, p => { h.Set(p, "ScopeRestricted", true); h.Set(p, "HasUidScope", true); });
        ((HashSet<string>)h.GetObj(uidPlan, "SelectedOverwriteFiles")!).Add(Path.GetFullPath(f.Markdown[0]));
        a.Equal("|review/review.json", Validate("review/review.json", uidPlan), "a UID scope reviews only its selected overwrite pages");
    }
}
