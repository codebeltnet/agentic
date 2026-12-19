using Codebelt.Extensions.Xunit;
using Xunit;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxScopeResolver;

namespace Agentic.Tooling.Docfx.Tests;

/// <summary>
/// Scope resolution across repository, project-hint, seeded dry-run, UID-selector and resumed-manifest runs, and the project
/// manifest loader that resumes them. Invalid input always fails closed: it never widens to the full repository.
/// </summary>
public sealed class ScopeResolutionTest : Test
{
    private readonly ScopeRepository _repo = new();
    private readonly string _alt;

    public ScopeResolutionTest(ITestOutputHelper output) : base(output)
    {
        _alt = _repo.Write("src/Alt/Demo.Core.csproj", "<Project />"); // shares the core project's file name
        _repo.Write("src/Alt/Alt.cs", "namespace Demo.Alt;\n");
    }

    protected override void OnDisposeManagedResources() => _repo.Dispose();

    private ProjectInfo[] Projects() =>
    [
        DocfxModels.Project(_repo.Core, "Demo.Core"),
        DocfxModels.Project(_repo.Extra, "Demo.Extra", packageId: "Demo.Extra.Package"),
        DocfxModels.Project(_repo.Empty, "Demo.Empty"),
        DocfxModels.Project(_alt, "Demo.Core.Alt"),
        DocfxModels.Project(_repo.Tests, "Demo.Tests", isTest: true),
    ];

    private List<MetadataGroupInfo> Groups() =>
    [
        DocfxModels.MetadataGroup("api/g1", 0, _repo.Core, _repo.Extra),
        DocfxModels.MetadataGroup("api/g2", 1, _repo.Extra),
        DocfxModels.MetadataGroup("api/g3", 2),
        DocfxModels.MetadataGroup("api/g4", 3, _alt),
    ];

    private GitState Git(params string[] extraDirty) =>
        DocfxModels.GitState(unstaged: new[] { "src/Alt/Alt.cs" }.Concat(extraDirty).Select(p => Path.Combine(_repo.Repo, p)));

    private string Join(IEnumerable<string> values, bool paths = false) => string.Join(";", values.Select(s => paths ? _repo.Rel(s) : s).Order(StringComparer.Ordinal));

    private string Describe(ScopePlan plan) => string.Join("|",
        plan.Mode, plan.ScopeKind, plan.ScopeState, plan.ScopeRestricted, plan.HasUidScope, plan.Seed,
        "projects=" + Join(plan.SelectedProjectPaths, paths: true),
        "ns=" + Join(plan.SelectedNamespaces),
        "requested=" + string.Join(";", plan.RequestedUidSelectors),
        "canonical=" + string.Join(";", plan.CanonicalSelectors),
        "uids=" + Join(plan.SelectedUids),
        "examples=" + Join(plan.SelectedExampleIds),
        "owners=" + Join(plan.SelectedExampleOwnerUids),
        "nsuids=" + Join(plan.SelectedNamespaceUids),
        "files=" + Join(plan.SelectedOverwriteFiles, paths: true));

    private sealed record Outcome(string Plan, string Selected, string Errors, string Warnings, ScopePlan PlanObject);

    private Outcome Resolve(Action<Options>? configure = null, ApiModelSource source = ApiModelSource.DocfxYaml, ResumeProjectScope? resume = null, GitState? git = null)
    {
        var workspace = DocfxModels.Workspace(_repo.Repo, Projects(), _repo.Markdown);
        var groups = Groups();
        var report = new Report();
        var packets = DocfxProjectPackets.BuildProjectPackets(workspace, ScopeRepository.Api(), git ?? Git(), groups, _repo.Repo, _repo.Docfx, resume?.InitialDirtyPaths);
        var options = new Options();
        configure?.Invoke(options);
        var plan = ResolveScope(options, packets, groups, ScopeRepository.Api(), workspace, source, _repo.Repo, report, resume);
        return new Outcome(Describe(plan), string.Join(",", packets.Where(p => p.Selected).Select(p => p.Project.AssemblyName)),
            DocfxModels.Messages(report.Errors), DocfxModels.Messages(report.Warnings), plan);
    }

    private const string AllProjects = "projects=src/Alt/Demo.Core.csproj;src/Core/Demo.Core.csproj;src/Empty/Demo.Empty.csproj;src/Extra/Demo.Extra.csproj";
    private const string NoSelection = "requested=|canonical=|uids=|examples=|owners=|nsuids=|files=";
    private const string HintNotFound = "PROJECT_HINT_NOT_FOUND|||Project hint 'Nope' did not match any documented project. Candidates: Demo.Core, Demo.Core.Alt, Demo.Empty, Demo.Extra.";
    private const string HintAmbiguous = "PROJECT_HINT_AMBIGUOUS|||Project hint 'Demo.Core' matched 2 projects: src/Alt/Demo.Core.csproj, src/Core/Demo.Core.csproj. Use a more specific path, assembly name, or package id.";

    [Fact]
    public void ResolveScope_ShouldCoverTheRepositoryWithoutScopeOptions()
    {
        var full = Resolve();

        Assert.Equal($"full|repository|authoritative|False|False||{AllProjects}|ns=Demo.Alt;Demo.Core;Demo.Extra;Demo.Shared|{NoSelection}", full.Plan);
        Assert.Equal("Demo.Core.Alt,Demo.Core,Demo.Empty,Demo.Extra", full.Selected);
        Assert.Equal(string.Empty, full.Errors + full.Warnings);
    }

    [Fact]
    public void ResolveScope_ShouldMarkASourceScannedRepositoryScopeProvisionalWithoutWarning()
    {
        var provisional = Resolve(source: ApiModelSource.SourceScan);

        Assert.Equal($"full|repository|provisional|False|False||{AllProjects}|ns=Demo.Alt;Demo.Core;Demo.Extra;Demo.Shared|{NoSelection}", provisional.Plan);
        Assert.Equal(string.Empty, provisional.Warnings); // no authoring intent
    }

    [Theory]
    [InlineData("dry-run")]
    [InlineData("project hint")]
    [InlineData("uid selector")]
    [InlineData("project manifest")]
    [InlineData("resume manifest")]
    public void ResolveScope_ShouldWarnThatAuthoringScopeFromASourceScanIsProvisional(string intent)
    {
        Action<Options> configure = intent switch
        {
            "dry-run" => o => o.DryRun = true,
            "project hint" => o => o.ProjectHints.Add("Demo.Extra"),
            "uid selector" => o => o.UidSelectors.Add("Demo.Extra.Gizmo"),
            "project manifest" => o => o.ProjectManifestPath = "manifest.json",
            _ => o => o.ResumeProjectManifestPath = "manifest.json",
        };

        Assert.Contains("BUILD_BACKED_SCOPE_REQUIRED|||Authoring scope was requested but the API model came from the conservative source scanner. Run --build-api-model (or generate DocFX managed-reference YAML) before authoring; the current packet inventory is provisional and may under-report public types.",
            Resolve(configure, ApiModelSource.SourceScan).Warnings);
    }

    [Fact]
    public void ResolveScope_ShouldNotWarnAboutABuildBackedModel()
    {
        Assert.DoesNotContain("BUILD_BACKED_SCOPE_REQUIRED", Resolve(o => o.DryRun = true, ApiModelSource.BuildBacked).Warnings, StringComparison.Ordinal);
    }

    [Fact]
    public void ResolveScope_ShouldSelectExactlyTheHintedProjects()
    {
        var scoped = Resolve(o => o.ProjectHints.AddRange(["Demo.Extra.Package", "src/Alt/Demo.Core.csproj"]));

        Assert.Equal($"scoped|project|authoritative|True|False||projects=src/Alt/Demo.Core.csproj;src/Extra/Demo.Extra.csproj|ns=Demo.Alt;Demo.Extra;Demo.Shared|{NoSelection}", scoped.Plan); // dirty ones too
        Assert.Equal("Demo.Core.Alt,Demo.Extra", scoped.Selected);
        Assert.Equal(string.Empty, scoped.Errors + scoped.Warnings);
    }

    [Fact]
    public void ResolveScope_ShouldReportUnknownAndAmbiguousHintsWithoutWidening()
    {
        var invalid = Resolve(o => o.ProjectHints.AddRange(["Nope", "Demo.Core"]));

        Assert.Equal($"scoped|project|authoritative|True|False||projects=|ns=|{NoSelection}", invalid.Plan);
        Assert.Equal(HintNotFound + "\n" + HintAmbiguous, invalid.Errors);
    }

    [Fact]
    public void ResolveScope_ShouldSkipADirtyHintedProjectInADryRun()
    {
        var dry = Resolve(o => { o.DryRun = true; o.ProjectHints.AddRange(["Demo.Core.Alt", "Demo.Extra"]); });

        Assert.Equal($"dry-run|dry-run|authoritative|True|False||projects=src/Extra/Demo.Extra.csproj|ns=Demo.Extra;Demo.Shared|{NoSelection}", dry.Plan);
        Assert.Equal("PROJECT_DIRTY_SKIPPED|src/Alt/Demo.Core.csproj||Explicitly selected project 'Demo.Core.Alt' has pre-existing changes to related files and was not selected for dry-run editing: src/Alt/Alt.cs. Resolve or deliberately continue in a later run.",
            dry.Warnings);
    }

    [Fact]
    public void ResolveScope_ShouldSampleOneCleanProjectPerGroupReproduciblyFromASeed()
    {
        var seeded = Resolve(o => { o.DryRun = true; o.Seed = 7L; });

        Assert.Equal(seeded.Plan, Resolve(o => { o.DryRun = true; o.Seed = 7L; }).Plan);
        Assert.Equal($"dry-run|dry-run|authoritative|True|False|7|projects=src/Extra/Demo.Extra.csproj|ns=Demo.Extra;Demo.Shared|{NoSelection}", seeded.Plan); // overlapping groups may sample the same project
        Assert.Equal("DRY_RUN_GROUP_UNSELECTED||api/g4|Metadata destination group 'api/g4' has no clean project to sample; every candidate has pre-existing related changes. No documentation was selected for this group.",
            seeded.Warnings);
        Assert.Equal($"dry-run|dry-run|authoritative|True|False|8|projects=src/Core/Demo.Core.csproj;src/Extra/Demo.Extra.csproj|ns=Demo.Core;Demo.Extra;Demo.Shared|{NoSelection}",
            Resolve(o => { o.DryRun = true; o.Seed = 8L; }).Plan);
        Assert.True(Resolve(o => o.DryRun = true).PlanObject.Seed >= 1); // an unseeded dry run records a generated seed
    }

    [Theory]
    [InlineData("Demo.Core.Widget", "scoped|uid|authoritative|True|True||projects=src/Core/Demo.Core.csproj|ns=Demo.Core;Demo.Shared|requested=Demo.Core.Widget|canonical=Demo.Core.Widget|uids=Demo.Core.Widget|examples=|owners=|nsuids=|files=.docfx/api/types/Demo.Core.Widget.md")]
    [InlineData("Demo.Shared", "scoped|uid|authoritative|True|True||projects=src/Core/Demo.Core.csproj;src/Extra/Demo.Extra.csproj|ns=Demo.Core;Demo.Extra;Demo.Shared|requested=Demo.Shared|canonical=Demo.Shared|uids=Demo.Shared|examples=|owners=|nsuids=Demo.Shared|files=docs/shared.md")]
    [InlineData("demo.core.widget#2", "scoped|uid|authoritative|True|True||projects=src/Core/Demo.Core.csproj|ns=Demo.Core;Demo.Shared|requested=demo.core.widget#2|canonical=Demo.Core.Widget#2|uids=|examples=Demo.Core.Widget#2|owners=Demo.Core.Widget|nsuids=|files=.docfx/api/types/Demo.Core.Widget.md")]
    [InlineData("Demo.Core.Widget.Run(System.Int32)", "scoped|uid|authoritative|True|True||projects=src/Core/Demo.Core.csproj|ns=Demo.Core;Demo.Shared|requested=Demo.Core.Widget.Run(System.Int32)|canonical=Demo.Core.Widget.Run(System.Int32)|uids=Demo.Core.Widget.Run(System.Int32)|examples=|owners=|nsuids=|files=.docfx/api/types/Demo.Core.Widget.md")]
    [InlineData("Demo.Core.WidgetExtensions", "scoped|uid|authoritative|True|True||projects=src/Core/Demo.Core.csproj|ns=Demo.Core;Demo.Shared|requested=Demo.Core.WidgetExtensions|canonical=Demo.Core.WidgetExtensions|uids=Demo.Core.WidgetExtensions|examples=|owners=|nsuids=|files=.docfx/api/types/Demo.Core.WidgetExtensions.md")]
    [InlineData("Demo.Core.WidgetExtensions.Tune(Demo.Core.Widget)", "scoped|uid|authoritative|True|True||projects=src/Core/Demo.Core.csproj|ns=Demo.Core;Demo.Shared|requested=Demo.Core.WidgetExtensions.Tune(Demo.Core.Widget)|canonical=Demo.Core.WidgetExtensions.Tune(Demo.Core.Widget)|uids=Demo.Core.WidgetExtensions.Tune(Demo.Core.Widget)|examples=Demo.Core.WidgetExtensions#1|owners=|nsuids=|files=.docfx/api/types/Demo.Core.WidgetExtensions.md")]
    public void ResolveScope_ShouldSelectTheOwnersAndPagesOfAUidSelector(string selector, string expected)
    {
        var outcome = Resolve(o => o.UidSelectors.Add(selector));

        Assert.Equal(expected, outcome.Plan);
        Assert.Equal(string.Empty, outcome.Errors);
    }

    [Fact]
    public void ResolveScope_ShouldReportEveryUnknownSelectorWithoutWidening()
    {
        var invalid = Resolve(o => o.UidSelectors.AddRange(["Nope.Missing", "Gadget", "Demo.Core.Widget#9"]));

        Assert.Equal("scoped|uid|authoritative|True|True||projects=|ns=|requested=Nope.Missing;Gadget;Demo.Core.Widget#9|canonical=|uids=|examples=|owners=|nsuids=|files=", invalid.Plan);
        Assert.Equal(string.Join("\n",
            "UID_SELECTOR_NOT_FOUND|||UID selector 'Nope.Missing' did not match any public API UID or authored DocFX overwrite UID.",
            "UID_SELECTOR_NOT_FOUND|||UID selector 'Gadget' did not match any public API UID or authored DocFX overwrite UID.",
            "UID_SELECTOR_NOT_FOUND|||Example selector 'Demo.Core.Widget#9' did not match any in-repository example. Available example identities for 'Demo.Core.Widget': Demo.Core.Widget#1, Demo.Core.Widget#2."), invalid.Errors);
    }

    [Fact]
    public void ResolveScope_ShouldRestrictSelectorsToTheHintedProjects()
    {
        var hinted = Resolve(o => { o.UidSelectors.AddRange(["Demo.Shared", "Demo.Core.Widget", "Demo.Extra.Gizmo"]); o.ProjectHints.AddRange(["Demo.Extra", "Nope", "Demo.Core"]); });

        Assert.Equal("scoped|uid|authoritative|True|True||projects=src/Extra/Demo.Extra.csproj|ns=Demo.Extra;Demo.Shared|requested=Demo.Shared;Demo.Core.Widget;Demo.Extra.Gizmo|canonical=Demo.Extra.Gizmo;Demo.Shared|uids=Demo.Extra.Gizmo;Demo.Shared|examples=|owners=|nsuids=Demo.Shared|files=.docfx/api/types/Demo.Extra.Gizmo.md;docs/shared.md",
            hinted.Plan);
        Assert.Equal(string.Join("\n", HintNotFound, HintAmbiguous,
            "UID_SELECTOR_NOT_FOUND|||UID selector 'Demo.Core.Widget' belongs to project(s) outside the requested --project scope (Demo.Core)."), hinted.Errors);
    }

    [Fact]
    public void ResolveScope_ShouldSelectAnExampleOnAnUnownedPageWithoutSelectingAPacket()
    {
        Assert.Equal("scoped|uid|authoritative|True|True||projects=|ns=|requested=docs/free.md#1|canonical=docs/free.md#1|uids=|examples=docs/free.md#1|owners=docs/free.md|nsuids=|files=docs/free.md",
            Resolve(o => { o.UidSelectors.Add("docs/free.md#1"); o.ProjectHints.Add("Demo.Extra"); }).Plan);
    }

    private ResumeProjectScope Saved(string mode, long? seed, string[] uids, string[] projects, string[]? dirty = null)
    {
        var scope = new ResumeProjectScope { Mode = mode, Seed = seed };
        scope.UidSelectors.AddRange(uids);
        scope.SelectedProjectPaths.UnionWith(projects.Select(_repo.Full));
        scope.InitialDirtyPaths.UnionWith((dirty ?? []).Select(_repo.Full));
        return scope;
    }

    private static void Manifest(Options options) => options.ResumeProjectManifestPath = "manifest.json";

    [Fact]
    public void ResolveScope_ShouldResumeADryRunWithItsSeedAndProjects()
    {
        Assert.Equal($"dry-run|dry-run|authoritative|True|False|7|projects=src/Extra/Demo.Extra.csproj|ns=Demo.Extra;Demo.Shared|{NoSelection}",
            Resolve(Manifest, resume: Saved("dry-run", 7, [], ["src/Extra/Demo.Extra.csproj"])).Plan);
    }

    [Fact]
    public void ResolveScope_ShouldIgnoreNewHintsAndDropMissingOrBaselineDirtyResumedProjects()
    {
        var scoped = Resolve(o => { Manifest(o); o.ProjectHints.Add("Demo.Core"); },
            resume: Saved("scoped", null, [], ["src/Core/Demo.Core.csproj", "src/Missing/Missing.csproj", "src/Alt/Demo.Core.csproj"], ["src/Alt/Alt.cs"]));

        Assert.Equal($"scoped|project|authoritative|True|False||projects=src/Core/Demo.Core.csproj|ns=Demo.Core;Demo.Shared|{NoSelection}", scoped.Plan);
        Assert.Equal(string.Join("\n",
            "PROJECT_MANIFEST_PROJECT_MISSING|src/Missing/Missing.csproj||The resumed project manifest selects a project that is no longer present in the active DocFX metadata graph. Regenerate the manifest before continuing.",
            "PROJECT_MANIFEST_DIRTY_CONFLICT|src/Alt/Demo.Core.csproj||The resumed project was already dirty when the manifest baseline was created and remains protected: src/Alt/Alt.cs."), scoped.Errors);
    }

    [Fact]
    public void ResolveScope_ShouldNotBlockAResumedProjectOnChangesMadeAfterTheBaseline()
    {
        Assert.Equal("Demo.Core", Resolve(Manifest, resume: Saved("scoped", null, [], ["src/Core/Demo.Core.csproj"], []), git: Git("src/Core/Core.cs")).Selected);
    }

    [Fact]
    public void ResolveScope_ShouldFailClosedOnSelectorsThatDifferFromTheSavedScope()
    {
        var mismatch = Resolve(o => { Manifest(o); o.UidSelectors.Add("Demo.Core.Gauge"); }, resume: Saved("scoped", null, ["Demo.Core.Widget"], ["src/Core/Demo.Core.csproj"]));

        Assert.Equal($"scoped|project|authoritative|True|False||projects=|ns=|{NoSelection}", mismatch.Plan);
        Assert.Equal("PROJECT_MANIFEST_INVALID|manifest.json||The requested UID selectors do not match the manifest's saved scope. Resume with the saved selectors or create a new manifest.", mismatch.Errors);
    }

    [Fact]
    public void ResolveScope_ShouldNeverFallBackToTheRepositoryWithoutAReadableManifest()
    {
        Assert.Equal($"scoped|project|authoritative|True|False||projects=|ns=|{NoSelection}", Resolve(Manifest).Plan);
    }

    [Fact]
    public void ResolveScope_ShouldResolveSavedSelectorsOnlyWhenExactAndInsideTheSavedPackets()
    {
        string[] selectors = ["Demo.Core.Widget", "demo.core.gauge", "Demo.Extra.Gizmo"];

        var uids = Resolve(o => { Manifest(o); o.UidSelectors.AddRange(selectors); }, resume: Saved("scoped", null, selectors, ["src/Core/Demo.Core.csproj"]));

        Assert.Equal("scoped|uid|authoritative|True|True||projects=src/Core/Demo.Core.csproj|ns=Demo.Core;Demo.Shared|requested=Demo.Core.Widget;demo.core.gauge;Demo.Extra.Gizmo|canonical=Demo.Core.Widget|uids=Demo.Core.Widget|examples=|owners=|nsuids=|files=.docfx/api/types/Demo.Core.Widget.md",
            uids.Plan);
        Assert.Equal(string.Join("\n",
            "UID_SELECTOR_NOT_FOUND|||Saved UID selector 'demo.core.gauge' no longer resolves inside the selected project manifest packets. Create a new manifest.",
            "UID_SELECTOR_NOT_FOUND|||Saved UID selector 'Demo.Extra.Gizmo' no longer resolves inside the selected project manifest packets. Create a new manifest."), uids.Errors);
    }

    [Fact]
    public void ResolveScope_ShouldUseTheSavedSelectorsWhenNoneArePassed()
    {
        Assert.Equal("scoped|uid|authoritative|True|True|3|projects=src/Core/Demo.Core.csproj|ns=Demo.Core;Demo.Shared|requested=Demo.Core.Widget|canonical=Demo.Core.Widget|uids=Demo.Core.Widget|examples=|owners=|nsuids=|files=.docfx/api/types/Demo.Core.Widget.md",
            Resolve(Manifest, resume: Saved("dry-run", 3, ["Demo.Core.Widget"], ["src/Core/Demo.Core.csproj"])).Plan);
    }

    private string Load(string name, string? json)
    {
        var path = Path.Combine("manifests", name);
        if (json is not null)
        {
            _repo.Write(path, json);
        }

        var report = new Report();
        var scope = LoadResumeProjectManifest(path, _repo.Repo, report);
        var described = scope is null
            ? "null"
            : string.Join("|", scope.Mode, scope.Seed, string.Join(";", scope.UidSelectors), Join(scope.SelectedProjectPaths, paths: true), Join(scope.InitialDirtyPaths, paths: true), report.ResumedProjectManifestPath);
        return described + "\n" + DocfxModels.Messages(report.Errors);
    }

    private const string Project = """{"selected":true,"project":"src/Core/Demo.Core.csproj"}""";
    private const string Schema = "The project manifest must use schemaVersion 1 or 2 and contain a packets array.";

    [Fact]
    public void LoadResumeProjectManifest_ShouldRejectAnUnresolvablePath()
    {
        var report = new Report();

        Assert.Null(LoadResumeProjectManifest("bad\0name.json", _repo.Repo, report));
        Assert.StartsWith("PROJECT_MANIFEST_INVALID|bad\0name.json||Unable to resolve the project manifest path: ", DocfxModels.Messages(report.Errors));
    }

    [Theory]
    [InlineData("missing.json", null, "The project manifest does not exist.")]
    [InlineData("noschema.json", """{"packets":[]}""", Schema)]
    [InlineData("schema3.json", """{"schemaVersion":3,"packets":[]}""", Schema)]
    [InlineData("nopackets.json", """{"schemaVersion":2}""", Schema)]
    [InlineData("objpackets.json", """{"schemaVersion":1,"packets":{}}""", Schema)]
    [InlineData("uidsobject.json", """{"schemaVersion":2,"selectedUids":{},"packets":[""" + Project + "]}", "Unable to read the project manifest: The selectedUids field must contain at least one UID selector.")]
    [InlineData("uidsempty.json", """{"schemaVersion":2,"selectedUids":[],"packets":[""" + Project + "]}", "Unable to read the project manifest: The selectedUids field must contain at least one UID selector.")]
    [InlineData("uidsnumber.json", """{"schemaVersion":2,"selectedUids":[1],"packets":[""" + Project + "]}", "Unable to read the project manifest: Every selected UID must be a non-empty string.")]
    [InlineData("uidsblank.json", """{"schemaVersion":2,"selectedUids":["  "],"packets":[""" + Project + "]}", "Unable to read the project manifest: Every selected UID must be a non-empty string.")]
    [InlineData("noselection.json", """{"schemaVersion":2,"packets":[{"selected":false,"project":"src/Core/Demo.Core.csproj"},{"selected":true},{"selected":true,"project":5},{"selected":true,"project":"  "},{"project":"src/Core/Demo.Core.csproj"}]}""",
        "The project manifest contains no selected project packets to resume.")]
    [InlineData("outside.json", """{"schemaVersion":2,"packets":[{"selected":true,"project":"../outside/X.csproj"}]}""", "Selected project path '../outside/X.csproj' resolves outside the repository root.")]
    [InlineData("dirtyoutside.json", """{"schemaVersion":2,"packets":[""" + Project + """],"dirty":{"deleted":["../x.cs"]}}""", "Dirty baseline path '../x.cs' resolves outside the repository root.")]
    public void LoadResumeProjectManifest_ShouldRejectAnInvalidManifest(string name, string? json, string message)
    {
        Assert.Equal($"null\nPROJECT_MANIFEST_INVALID|manifests/{name}||{message}", Load(name, json));
    }

    [Theory]
    [InlineData("textschema.json", """{"schemaVersion":"1","packets":[]}""")]
    [InlineData("malformed.json", "{")]
    public void LoadResumeProjectManifest_ShouldRejectAnUnreadableManifest(string name, string json)
    {
        Assert.StartsWith($"null\nPROJECT_MANIFEST_INVALID|manifests/{name}||Unable to read the project manifest: ", Load(name, json));
    }

    [Theory]
    [InlineData("full.json", """
        {
          // comments and trailing commas are accepted
          "schemaVersion": 2,
          "runMode": "scoped",
          "seed": 42,
          "selectedUids": ["Demo.Core.Widget", "Demo.Shared"],
          "packets": [{"selected":true,"project":"src/Core/Demo.Core.csproj"}, {"selected":false,"project":"src/Extra/Demo.Extra.csproj"},],
          "dirty": {"staged":["src/Core/Core.cs"],"unstaged":"not-an-array","renamed":["src/Extra/Extra.cs"],"untracked":[3,"  ","docs/free.md"]},
        }
        """, "scoped|42|Demo.Core.Widget;Demo.Shared|src/Core/Demo.Core.csproj|docs/free.md;src/Core/Core.cs;src/Extra/Extra.cs|manifests/full.json")]
    [InlineData("defaults.json", """{"schemaVersion":1,"runMode":7,"seed":"9","packets":[""" + Project + """],"dirty":[]}""", "dry-run|||src/Core/Demo.Core.csproj||manifests/defaults.json")] // defaults for wrong types
    [InlineData("dryrun.json", """{"schemaVersion":2,"runMode":"dry-run","seed":1.5,"packets":[""" + Project + "]}", "dry-run|||src/Core/Demo.Core.csproj||manifests/dryrun.json")] // a fractional seed is ignored
    [InlineData("other.json", """{"schemaVersion":2,"runMode":"full","packets":[""" + Project + "]}", "scoped|||src/Core/Demo.Core.csproj||manifests/other.json")] // anything but dry-run resumes scoped
    public void LoadResumeProjectManifest_ShouldRestoreModeSeedSelectorsProjectsAndTheDirtyBaseline(string name, string json, string expected)
    {
        Assert.Equal(expected + "\n", Load(name, json));
    }
}
