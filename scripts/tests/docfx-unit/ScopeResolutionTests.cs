using System.Collections;

// Scope resolution across repository, project-hint, seeded dry-run, UID-selector and resumed-manifest runs, and the
// project manifest loader that resumes them. Invalid input always fails closed: it never widens to the full repository.
internal static class ScopeResolutionTests
{
    public static void Run(DocfxTestHost h)
    {
        var root = RunActionTarget.NewTempRoot("docfx-unit-scope-resolution");
        try
        {
            var f = ProjectPacketTests.CreateRepository(root);
            var alt = ScopeTarget.Write(f.Repo, "src/Alt/Demo.Core.csproj", "<Project />");
            ScopeTarget.Write(f.Repo, "src/Alt/Alt.cs", "namespace Demo.Alt;\n");
            var context = new Context(h, f, alt);
            ResumeManifest(h, context);
            Repository(h, context);
            ProjectHints(h, context);
            DryRun(h, context);
            UidSelectors(h, context);
            Resume(h, context);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private sealed class Context(DocfxTestHost h, ProjectPacketTests.Fixture f, string alt)
    {
        public ProjectPacketTests.Fixture F { get; } = f;
        public string Alt { get; } = alt;
        public string Repo => F.Repo;

        public object[] Projects() =>
        [
            ScopeTarget.Project(h, F.Core, "Demo.Core"),
            ScopeTarget.Project(h, F.Extra, "Demo.Extra", packageId: "Demo.Extra.Package"),
            ScopeTarget.Project(h, F.Empty, "Demo.Empty"),
            ScopeTarget.Project(h, Alt, "Demo.Core.Alt"),
            ScopeTarget.Project(h, F.Tests, "Demo.Tests", isTest: true)
        ];

        public object Workspace() => ScopeTarget.Workspace(h, Repo, Projects(), F.Markdown);

        public object Groups() => ScopeTarget.MetadataGroups(h,
            ScopeTarget.MetadataGroup(h, "api/g1", 0, F.Core, F.Extra),
            ScopeTarget.MetadataGroup(h, "api/g2", 1, F.Extra),
            ScopeTarget.MetadataGroup(h, "api/g3", 2),
            ScopeTarget.MetadataGroup(h, "api/g4", 3, Alt));

        public object Git(params string[] extraDirty) =>
            ScopeTarget.GitState(h, unstaged: new[] { Path.Combine(Repo, "src/Alt/Alt.cs") }.Concat(extraDirty.Select(p => Path.Combine(Repo, p))));
    }

    private static string Rel(Context c, string path) => Path.GetRelativePath(c.Repo, path).Replace('\\', '/');

    private static string Join(DocfxTestHost h, Context c, object set, bool paths = false) =>
        string.Join(";", ((IEnumerable)set).Cast<string>().Select(s => paths ? Rel(c, s) : s).OrderBy(s => s, StringComparer.Ordinal));

    private static string Plan(DocfxTestHost h, Context c, object plan) => string.Join("|",
        h.Get<string>(plan, "Mode"), h.Get<string>(plan, "ScopeKind"), h.Get<string>(plan, "ScopeState"),
        h.Get<bool>(plan, "ScopeRestricted"), h.Get<bool>(plan, "HasUidScope"), h.GetObj(plan, "Seed"),
        "projects=" + Join(h, c, h.GetObj(plan, "SelectedProjectPaths")!, paths: true),
        "ns=" + Join(h, c, h.GetObj(plan, "SelectedNamespaces")!),
        "requested=" + string.Join(";", h.Get<List<string>>(plan, "RequestedUidSelectors")),
        "canonical=" + string.Join(";", h.Get<List<string>>(plan, "CanonicalSelectors")),
        "uids=" + Join(h, c, h.GetObj(plan, "SelectedUids")!),
        "examples=" + Join(h, c, h.GetObj(plan, "SelectedExampleIds")!),
        "owners=" + Join(h, c, h.GetObj(plan, "SelectedExampleOwnerUids")!),
        "nsuids=" + Join(h, c, h.GetObj(plan, "SelectedNamespaceUids")!),
        "files=" + Join(h, c, h.GetObj(plan, "SelectedOverwriteFiles")!, paths: true));

    private static string Selected(DocfxTestHost h, IList packets) =>
        string.Join(",", packets.Cast<object>().Where(p => h.Get<bool>(p, "Selected")).Select(p => h.Get<string>(h.GetObj(p, "Project")!, "AssemblyName")));

    private sealed record Outcome(string Plan, string Selected, string Errors, string Warnings, object PlanObject);

    private static Outcome Resolve(DocfxTestHost h, Context c, Action<object>? configure = null, string apiSource = "DocfxYaml",
        object? resume = null, object? git = null)
    {
        var ws = c.Workspace();
        var groups = c.Groups();
        var report = ScopeTarget.Report(h);
        var packets = (IList)ScopeTarget.Call(h, "BuildProjectPackets", ws, ProjectPacketTests.Api(h), git ?? c.Git(), groups, c.Repo, c.F.Docfx,
            resume is null ? null : h.GetObj(resume, "InitialDirtyPaths"))!;
        var options = ScopeTarget.Options(h, configure);
        var plan = ScopeTarget.Call(h, "ResolveScope", options, packets, groups, ProjectPacketTests.Api(h), ws,
            Enum.Parse(h.Type("ApiModelSource"), apiSource), c.Repo, report, resume)!;
        return new Outcome(Plan(h, c, plan), Selected(h, packets), ScopeTarget.Messages(h, report), ScopeTarget.Messages(h, report, "Warnings"), plan);
    }

    private static void Hint(object options, params string[] hints) => ((List<string>)options.GetType().GetProperty("ProjectHints")!.GetValue(options)!).AddRange(hints);

    private static void Uid(object options, params string[] selectors) => ((List<string>)options.GetType().GetProperty("UidSelectors")!.GetValue(options)!).AddRange(selectors);

    private const string AllProjects = "projects=src/Alt/Demo.Core.csproj;src/Core/Demo.Core.csproj;src/Empty/Demo.Empty.csproj;src/Extra/Demo.Extra.csproj";
    private const string NoSelection = "requested=|canonical=|uids=|examples=|owners=|nsuids=|files=";

    private static void Repository(DocfxTestHost h, Context c)
    {
        using var a = new SoftAssert(h);
        var full = Resolve(h, c);
        a.Equal($"full|repository|authoritative|False|False||{AllProjects}|ns=Demo.Alt;Demo.Core;Demo.Extra;Demo.Shared|{NoSelection}", full.Plan, "a run without scope options covers the repository");
        a.Equal("Demo.Core.Alt,Demo.Core,Demo.Empty,Demo.Extra", full.Selected, "every packet is selected in a repository run");
        a.Equal(string.Empty, full.Errors + full.Warnings, "a repository run reports nothing");

        var provisional = Resolve(h, c, apiSource: "SourceScan");
        a.Equal($"full|repository|provisional|False|False||{AllProjects}|ns=Demo.Alt;Demo.Core;Demo.Extra;Demo.Shared|{NoSelection}", provisional.Plan, "a source-scanned model makes the scope provisional");
        a.Equal(string.Empty, provisional.Warnings, "a provisional repository run without authoring intent does not warn");

        foreach (var (label, configure) in new (string, Action<object>)[]
                 {
                     ("dry-run", o => h.Set(o, "DryRun", true)),
                     ("project hint", o => Hint(o, "Demo.Extra")),
                     ("uid selector", o => Uid(o, "Demo.Extra.Gizmo")),
                     ("project manifest", o => h.Set(o, "ProjectManifestPath", "manifest.json")),
                     ("resume manifest", o => h.Set(o, "ResumeProjectManifestPath", "manifest.json")),
                 })
        {
            a.Contains("BUILD_BACKED_SCOPE_REQUIRED|||Authoring scope was requested but the API model came from the conservative source scanner. Run --build-api-model (or generate DocFX managed-reference YAML) before authoring; the current packet inventory is provisional and may under-report public types.",
                Resolve(h, c, configure, apiSource: "SourceScan").Warnings, $"{label} with a source-scanned model warns that scope is provisional");
        }

        a.True(!Resolve(h, c, o => h.Set(o, "DryRun", true), apiSource: "BuildBacked").Warnings.Contains("BUILD_BACKED_SCOPE_REQUIRED", StringComparison.Ordinal),
            "a build-backed model never warns about provisional scope");
    }

    private static void ProjectHints(DocfxTestHost h, Context c)
    {
        using var a = new SoftAssert(h);
        var scoped = Resolve(h, c, o => Hint(o, "Demo.Extra.Package", "src/Alt/Demo.Core.csproj"));
        a.Equal($"scoped|project|authoritative|True|False||projects=src/Alt/Demo.Core.csproj;src/Extra/Demo.Extra.csproj|ns=Demo.Alt;Demo.Extra;Demo.Shared|{NoSelection}", scoped.Plan,
            "explicit hints select exactly the named projects, including dirty ones outside a dry run");
        a.Equal("Demo.Core.Alt,Demo.Extra", scoped.Selected, "only hinted packets are selected");
        a.Equal(string.Empty, scoped.Errors + scoped.Warnings, "valid hints report nothing");

        var invalid = Resolve(h, c, o => Hint(o, "Nope", "Demo.Core"));
        a.Equal($"scoped|project|authoritative|True|False||projects=|ns=|{NoSelection}", invalid.Plan, "unknown and ambiguous hints never widen the scope");
        a.Equal(string.Join("\n",
                "PROJECT_HINT_NOT_FOUND|||Project hint 'Nope' did not match any documented project. Candidates: Demo.Core, Demo.Core.Alt, Demo.Empty, Demo.Extra.",
                $"PROJECT_HINT_AMBIGUOUS|||Project hint 'Demo.Core' matched 2 projects: src/Alt/Demo.Core.csproj, src/Core/Demo.Core.csproj. Use a more specific path, assembly name, or package id."),
            invalid.Errors, "unknown and ambiguous hints are reported");

        var dry = Resolve(h, c, o => { h.Set(o, "DryRun", true); Hint(o, "Demo.Core.Alt", "Demo.Extra"); });
        a.Equal($"dry-run|dry-run|authoritative|True|False||projects=src/Extra/Demo.Extra.csproj|ns=Demo.Extra;Demo.Shared|{NoSelection}", dry.Plan,
            "a dry-run hint skips a project with pre-existing related changes");
        a.Equal("PROJECT_DIRTY_SKIPPED|src/Alt/Demo.Core.csproj||Explicitly selected project 'Demo.Core.Alt' has pre-existing changes to related files and was not selected for dry-run editing: src/Alt/Alt.cs. Resolve or deliberately continue in a later run.",
            dry.Warnings, "the skipped dirty project is reported");
    }

    private static void DryRun(DocfxTestHost h, Context c)
    {
        using var a = new SoftAssert(h);
        var seeded = Resolve(h, c, o => { h.Set(o, "DryRun", true); h.Set(o, "Seed", 7L); });
        var again = Resolve(h, c, o => { h.Set(o, "DryRun", true); h.Set(o, "Seed", 7L); });
        a.Equal(seeded.Plan, again.Plan, "the same seed reproduces the dry-run selection");
        a.Equal($"dry-run|dry-run|authoritative|True|False|7|projects=src/Extra/Demo.Extra.csproj|ns=Demo.Extra;Demo.Shared|{NoSelection}", seeded.Plan,
            "a seeded dry run samples one clean project per metadata group, and overlapping groups may sample the same project");
        a.Equal("DRY_RUN_GROUP_UNSELECTED||api/g4|Metadata destination group 'api/g4' has no clean project to sample; every candidate has pre-existing related changes. No documentation was selected for this group.",
            seeded.Warnings, "a group whose every candidate is dirty is reported and left unselected");

        var otherSeed = Resolve(h, c, o => { h.Set(o, "DryRun", true); h.Set(o, "Seed", 8L); });
        a.Equal($"dry-run|dry-run|authoritative|True|False|8|projects=src/Core/Demo.Core.csproj;src/Extra/Demo.Extra.csproj|ns=Demo.Core;Demo.Extra;Demo.Shared|{NoSelection}", otherSeed.Plan,
            "another seed samples a different clean project");

        var generated = Resolve(h, c, o => h.Set(o, "DryRun", true));
        a.True(h.GetObj(generated.PlanObject, "Seed") is long seed && seed >= 1, "an unseeded dry run generates and records a seed");
    }

    private static void UidSelectors(DocfxTestHost h, Context c)
    {
        using var a = new SoftAssert(h);
        var type = Resolve(h, c, o => Uid(o, "Demo.Core.Widget"));
        a.Equal("scoped|uid|authoritative|True|True||projects=src/Core/Demo.Core.csproj|ns=Demo.Core;Demo.Shared|requested=Demo.Core.Widget|canonical=Demo.Core.Widget|uids=Demo.Core.Widget|examples=|owners=|nsuids=|files=.docfx/api/types/Demo.Core.Widget.md",
            type.Plan, "a type selector selects its owning packet and its own pages, not the namespace");
        a.Equal(string.Empty, type.Errors, "a valid type selector reports nothing");

        var ns = Resolve(h, c, o => Uid(o, "Demo.Shared"));
        a.Equal("scoped|uid|authoritative|True|True||projects=src/Core/Demo.Core.csproj;src/Extra/Demo.Extra.csproj|ns=Demo.Core;Demo.Extra;Demo.Shared|requested=Demo.Shared|canonical=Demo.Shared|uids=Demo.Shared|examples=|owners=|nsuids=Demo.Shared|files=docs/shared.md",
            ns.Plan, "a namespace selector selects every owning packet and the namespace's pages");

        var example = Resolve(h, c, o => Uid(o, "demo.core.widget#2"));
        a.Equal("scoped|uid|authoritative|True|True||projects=src/Core/Demo.Core.csproj|ns=Demo.Core;Demo.Shared|requested=demo.core.widget#2|canonical=Demo.Core.Widget#2|uids=|examples=Demo.Core.Widget#2|owners=Demo.Core.Widget|nsuids=|files=.docfx/api/types/Demo.Core.Widget.md",
            example.Plan, "an example selector selects exactly that example and is canonicalized");

        var member = Resolve(h, c, o => Uid(o, "Demo.Core.Widget.Run(System.Int32)"));
        a.Equal("scoped|uid|authoritative|True|True||projects=src/Core/Demo.Core.csproj|ns=Demo.Core;Demo.Shared|requested=Demo.Core.Widget.Run(System.Int32)|canonical=Demo.Core.Widget.Run(System.Int32)|uids=Demo.Core.Widget.Run(System.Int32)|examples=|owners=|nsuids=|files=.docfx/api/types/Demo.Core.Widget.md",
            member.Plan, "a member selector selects its section's page");

        var declaring = Resolve(h, c, o => Uid(o, "Demo.Core.WidgetExtensions"));
        a.Equal("scoped|uid|authoritative|True|True||projects=src/Core/Demo.Core.csproj|ns=Demo.Core;Demo.Shared|requested=Demo.Core.WidgetExtensions|canonical=Demo.Core.WidgetExtensions|uids=Demo.Core.WidgetExtensions|examples=|owners=|nsuids=|files=.docfx/api/types/Demo.Core.WidgetExtensions.md",
            declaring.Plan, "a declaring-type selector selects its own page");

        var extension = Resolve(h, c, o => Uid(o, "Demo.Core.WidgetExtensions.Tune(Demo.Core.Widget)"));
        a.Equal("scoped|uid|authoritative|True|True||projects=src/Core/Demo.Core.csproj|ns=Demo.Core;Demo.Shared|requested=Demo.Core.WidgetExtensions.Tune(Demo.Core.Widget)|canonical=Demo.Core.WidgetExtensions.Tune(Demo.Core.Widget)|uids=Demo.Core.WidgetExtensions.Tune(Demo.Core.Widget)|examples=Demo.Core.WidgetExtensions#1|owners=|nsuids=|files=.docfx/api/types/Demo.Core.WidgetExtensions.md",
            extension.Plan, "an extension selector adds the declaring-type examples that invoke it");

        var invalid = Resolve(h, c, o => Uid(o, "Nope.Missing", "Gadget", "Demo.Core.Widget#9"));
        a.Equal("scoped|uid|authoritative|True|True||projects=|ns=|requested=Nope.Missing;Gadget;Demo.Core.Widget#9|canonical=|uids=|examples=|owners=|nsuids=|files=", invalid.Plan,
            "unknown selectors never widen the scope");
        a.Equal(string.Join("\n",
                "UID_SELECTOR_NOT_FOUND|||UID selector 'Nope.Missing' did not match any public API UID or authored DocFX overwrite UID.",
                "UID_SELECTOR_NOT_FOUND|||UID selector 'Gadget' did not match any public API UID or authored DocFX overwrite UID.",
                "UID_SELECTOR_NOT_FOUND|||Example selector 'Demo.Core.Widget#9' did not match any in-repository example. Available example identities for 'Demo.Core.Widget': Demo.Core.Widget#1, Demo.Core.Widget#2."),
            invalid.Errors, "every unknown selector is reported");

        var hinted = Resolve(h, c, o => { Uid(o, "Demo.Shared", "Demo.Core.Widget", "Demo.Extra.Gizmo"); Hint(o, "Demo.Extra", "Nope", "Demo.Core"); });
        a.Equal("scoped|uid|authoritative|True|True||projects=src/Extra/Demo.Extra.csproj|ns=Demo.Extra;Demo.Shared|requested=Demo.Shared;Demo.Core.Widget;Demo.Extra.Gizmo|canonical=Demo.Extra.Gizmo;Demo.Shared|uids=Demo.Extra.Gizmo;Demo.Shared|examples=|owners=|nsuids=Demo.Shared|files=.docfx/api/types/Demo.Extra.Gizmo.md;docs/shared.md",
            hinted.Plan, "--project hints restrict which owning packets a selector may select");
        a.Equal(string.Join("\n",
                "PROJECT_HINT_NOT_FOUND|||Project hint 'Nope' did not match any documented project. Candidates: Demo.Core, Demo.Core.Alt, Demo.Empty, Demo.Extra.",
                "PROJECT_HINT_AMBIGUOUS|||Project hint 'Demo.Core' matched 2 projects: src/Alt/Demo.Core.csproj, src/Core/Demo.Core.csproj. Use a more specific path, assembly name, or package id.",
                "UID_SELECTOR_NOT_FOUND|||UID selector 'Demo.Core.Widget' belongs to project(s) outside the requested --project scope (Demo.Core)."),
            hinted.Errors, "hint errors and selectors outside the hinted projects are reported");

        var unowned = Resolve(h, c, o => { Uid(o, "docs/free.md#1"); Hint(o, "Demo.Extra"); });
        a.Equal("scoped|uid|authoritative|True|True||projects=|ns=|requested=docs/free.md#1|canonical=docs/free.md#1|uids=|examples=docs/free.md#1|owners=docs/free.md|nsuids=|files=docs/free.md",
            unowned.Plan, "an example on an unowned page is selected without selecting any packet");
    }

    private static object ResumeScope(DocfxTestHost h, Context c, string mode, long? seed, string[] uids, string[] projects, string[]? dirty = null)
    {
        var scope = h.New(ScopeTarget.Model(h, "ResumeProjectScope"));
        h.Set(scope, "Mode", mode);
        h.Set(scope, "Seed", seed);
        h.Get<List<string>>(scope, "UidSelectors").AddRange(uids);
        foreach (var project in projects)
        {
            ((HashSet<string>)h.GetObj(scope, "SelectedProjectPaths")!).Add(Path.GetFullPath(Path.Combine(c.Repo, project)));
        }
        foreach (var path in dirty ?? [])
        {
            ((HashSet<string>)h.GetObj(scope, "InitialDirtyPaths")!).Add(Path.GetFullPath(Path.Combine(c.Repo, path)));
        }
        return scope;
    }

    private static void Resume(DocfxTestHost h, Context c)
    {
        using var a = new SoftAssert(h);
        void Manifest(object o) => h.Set(o, "ResumeProjectManifestPath", "manifest.json");

        var dry = Resolve(h, c, Manifest, resume: ResumeScope(h, c, "dry-run", 7, [], ["src/Extra/Demo.Extra.csproj"]));
        a.Equal($"dry-run|dry-run|authoritative|True|False|7|projects=src/Extra/Demo.Extra.csproj|ns=Demo.Extra;Demo.Shared|{NoSelection}", dry.Plan,
            "a resumed dry run keeps its seed and selects exactly the saved projects");

        var scoped = Resolve(h, c, o => { Manifest(o); Hint(o, "Demo.Core"); }, resume: ResumeScope(h, c, "scoped", null,
            [], ["src/Core/Demo.Core.csproj", "src/Missing/Missing.csproj", "src/Alt/Demo.Core.csproj"], ["src/Alt/Alt.cs"]));
        a.Equal($"scoped|project|authoritative|True|False||projects=src/Core/Demo.Core.csproj|ns=Demo.Core;Demo.Shared|{NoSelection}", scoped.Plan,
            "a resumed project scope ignores new hints and drops missing or baseline-dirty projects");
        a.Equal(string.Join("\n",
                "PROJECT_MANIFEST_PROJECT_MISSING|src/Missing/Missing.csproj||The resumed project manifest selects a project that is no longer present in the active DocFX metadata graph. Regenerate the manifest before continuing.",
                "PROJECT_MANIFEST_DIRTY_CONFLICT|src/Alt/Demo.Core.csproj||The resumed project was already dirty when the manifest baseline was created and remains protected: src/Alt/Alt.cs."),
            scoped.Errors, "missing and baseline-dirty resumed projects are reported");

        var later = Resolve(h, c, Manifest, resume: ResumeScope(h, c, "scoped", null, [], ["src/Core/Demo.Core.csproj"], []),
            git: c.Git("src/Core/Core.cs"));
        a.Equal("Demo.Core", later.Selected, "files that became dirty after the baseline do not block a resumed project");

        var mismatch = Resolve(h, c, o => { Manifest(o); Uid(o, "Demo.Core.Gauge"); }, resume: ResumeScope(h, c, "scoped", null, ["Demo.Core.Widget"], ["src/Core/Demo.Core.csproj"]));
        a.Equal($"scoped|project|authoritative|True|False||projects=|ns=|{NoSelection}", mismatch.Plan, "selectors that differ from the saved scope fail closed");
        a.Equal("PROJECT_MANIFEST_INVALID|manifest.json||The requested UID selectors do not match the manifest's saved scope. Resume with the saved selectors or create a new manifest.",
            mismatch.Errors, "the selector mismatch is reported");

        var invalid = Resolve(h, c, Manifest);
        a.Equal($"scoped|project|authoritative|True|False||projects=|ns=|{NoSelection}", invalid.Plan, "an unreadable manifest never falls back to the repository");

        var uids = Resolve(h, c, o => { Manifest(o); Uid(o, "Demo.Core.Widget", "demo.core.gauge", "Demo.Extra.Gizmo"); },
            resume: ResumeScope(h, c, "scoped", null, ["Demo.Core.Widget", "demo.core.gauge", "Demo.Extra.Gizmo"], ["src/Core/Demo.Core.csproj"]));
        a.Equal("scoped|uid|authoritative|True|True||projects=src/Core/Demo.Core.csproj|ns=Demo.Core;Demo.Shared|requested=Demo.Core.Widget;demo.core.gauge;Demo.Extra.Gizmo|canonical=Demo.Core.Widget|uids=Demo.Core.Widget|examples=|owners=|nsuids=|files=.docfx/api/types/Demo.Core.Widget.md",
            uids.Plan, "saved selectors resolve only when exact and inside the saved packets");
        a.Equal(string.Join("\n",
                "UID_SELECTOR_NOT_FOUND|||Saved UID selector 'demo.core.gauge' no longer resolves inside the selected project manifest packets. Create a new manifest.",
                "UID_SELECTOR_NOT_FOUND|||Saved UID selector 'Demo.Extra.Gizmo' no longer resolves inside the selected project manifest packets. Create a new manifest."),
            uids.Errors, "inexact or relocated saved selectors require a new manifest");

        var savedOnly = Resolve(h, c, Manifest, resume: ResumeScope(h, c, "dry-run", 3, ["Demo.Core.Widget"], ["src/Core/Demo.Core.csproj"]));
        a.Equal("scoped|uid|authoritative|True|True|3|projects=src/Core/Demo.Core.csproj|ns=Demo.Core;Demo.Shared|requested=Demo.Core.Widget|canonical=Demo.Core.Widget|uids=Demo.Core.Widget|examples=|owners=|nsuids=|files=.docfx/api/types/Demo.Core.Widget.md",
            savedOnly.Plan, "a resumed UID scope uses the saved selectors when none are passed");
    }

    private static string Load(DocfxTestHost h, Context c, string name, string? json)
    {
        var path = Path.Combine("manifests", name);
        if (json is not null)
        {
            ScopeTarget.Write(c.Repo, path, json);
        }

        var report = ScopeTarget.Report(h);
        var scope = ScopeTarget.Call(h, "LoadResumeProjectManifest", path, c.Repo, report);
        var described = scope is null
            ? "null"
            : string.Join("|", h.Get<string>(scope, "Mode"), h.GetObj(scope, "Seed"), string.Join(";", h.Get<List<string>>(scope, "UidSelectors")),
                Join(h, c, h.GetObj(scope, "SelectedProjectPaths")!, paths: true), Join(h, c, h.GetObj(scope, "InitialDirtyPaths")!, paths: true),
                h.GetObj(report, "ResumedProjectManifestPath"));
        return described + "\n" + ScopeTarget.Messages(h, report);
    }

    private const string Project = """{"selected":true,"project":"src/Core/Demo.Core.csproj"}""";

    private static void ResumeManifest(DocfxTestHost h, Context c)
    {
        using var a = new SoftAssert(h);
        const string Schema = "The project manifest must use schemaVersion 1 or 2 and contain a packets array.";
        a.Contains("null\nPROJECT_MANIFEST_INVALID|bad\0name.json||Unable to resolve the project manifest path: ", LoadRaw(h, c, "bad\0name.json"), "an unresolvable path is rejected");
        a.Equal("null\nPROJECT_MANIFEST_INVALID|manifests/missing.json||The project manifest does not exist.", Load(h, c, "missing.json", null), "a missing manifest is rejected");
        a.Equal($"null\nPROJECT_MANIFEST_INVALID|manifests/noschema.json||{Schema}", Load(h, c, "noschema.json", """{"packets":[]}"""), "a manifest without a schema version is rejected");
        a.Equal($"null\nPROJECT_MANIFEST_INVALID|manifests/schema3.json||{Schema}", Load(h, c, "schema3.json", """{"schemaVersion":3,"packets":[]}"""), "an unknown schema version is rejected");
        a.Equal($"null\nPROJECT_MANIFEST_INVALID|manifests/nopackets.json||{Schema}", Load(h, c, "nopackets.json", """{"schemaVersion":2}"""), "a manifest without packets is rejected");
        a.Equal($"null\nPROJECT_MANIFEST_INVALID|manifests/objpackets.json||{Schema}", Load(h, c, "objpackets.json", """{"schemaVersion":1,"packets":{}}"""), "a non-array packets field is rejected");
        a.Contains("null\nPROJECT_MANIFEST_INVALID|manifests/textschema.json||Unable to read the project manifest: ", Load(h, c, "textschema.json", """{"schemaVersion":"1","packets":[]}"""),
            "a non-numeric schema version is unreadable");
        a.Contains("null\nPROJECT_MANIFEST_INVALID|manifests/malformed.json||Unable to read the project manifest: ", Load(h, c, "malformed.json", "{"), "malformed JSON is unreadable");
        foreach (var (name, selectors, message) in new[]
                 {
                     ("uidsobject.json", "{}", "The selectedUids field must contain at least one UID selector."),
                     ("uidsempty.json", "[]", "The selectedUids field must contain at least one UID selector."),
                     ("uidsnumber.json", "[1]", "Every selected UID must be a non-empty string."),
                     ("uidsblank.json", "[\"  \"]", "Every selected UID must be a non-empty string."),
                 })
        {
            a.Equal($"null\nPROJECT_MANIFEST_INVALID|manifests/{name}||Unable to read the project manifest: {message}",
                Load(h, c, name, $$"""{"schemaVersion":2,"selectedUids":{{selectors}},"packets":[{{Project}}]}"""), $"selectedUids {selectors} is rejected");
        }

        a.Equal("null\nPROJECT_MANIFEST_INVALID|manifests/noselection.json||The project manifest contains no selected project packets to resume.",
            Load(h, c, "noselection.json", """{"schemaVersion":2,"packets":[{"selected":false,"project":"src/Core/Demo.Core.csproj"},{"selected":true},{"selected":true,"project":5},{"selected":true,"project":"  "},{"project":"src/Core/Demo.Core.csproj"}]}"""),
            "unselected, unnamed and blank packets select nothing");
        a.Equal("null\nPROJECT_MANIFEST_INVALID|manifests/outside.json||Selected project path '../outside/X.csproj' resolves outside the repository root.",
            Load(h, c, "outside.json", """{"schemaVersion":2,"packets":[{"selected":true,"project":"../outside/X.csproj"}]}"""), "a selected project outside the repository is rejected");
        a.Equal("null\nPROJECT_MANIFEST_INVALID|manifests/dirtyoutside.json||Dirty baseline path '../x.cs' resolves outside the repository root.",
            Load(h, c, "dirtyoutside.json", $$$"""{"schemaVersion":2,"packets":[{{{Project}}}],"dirty":{"deleted":["../x.cs"]}}"""), "a dirty baseline path outside the repository is rejected");

        a.Equal("scoped|42|Demo.Core.Widget;Demo.Shared|src/Core/Demo.Core.csproj|docs/free.md;src/Core/Core.cs;src/Extra/Extra.cs|manifests/full.json\n",
            Load(h, c, "full.json", $$"""
                {
                  // comments and trailing commas are accepted
                  "schemaVersion": 2,
                  "runMode": "scoped",
                  "seed": 42,
                  "selectedUids": ["Demo.Core.Widget", "Demo.Shared"],
                  "packets": [{{Project}}, {"selected":false,"project":"src/Extra/Demo.Extra.csproj"},],
                  "dirty": {"staged":["src/Core/Core.cs"],"unstaged":"not-an-array","renamed":["src/Extra/Extra.cs"],"untracked":[3,"  ","docs/free.md"]},
                }
                """), "a complete manifest restores mode, seed, selectors, projects and the dirty baseline");
        a.Equal("dry-run|||src/Core/Demo.Core.csproj||manifests/defaults.json\n",
            Load(h, c, "defaults.json", $$"""{"schemaVersion":1,"runMode":7,"seed":"9","packets":[{{Project}}],"dirty":[]}"""),
            "non-string run modes, non-numeric seeds and a non-object dirty field fall back to defaults");
        a.Equal("dry-run|||src/Core/Demo.Core.csproj||manifests/dryrun.json\n",
            Load(h, c, "dryrun.json", $$"""{"schemaVersion":2,"runMode":"dry-run","seed":1.5,"packets":[{{Project}}]}"""), "a fractional seed is ignored");
        a.Equal("scoped|||src/Core/Demo.Core.csproj||manifests/other.json\n",
            Load(h, c, "other.json", $$"""{"schemaVersion":2,"runMode":"full","packets":[{{Project}}]}"""), "any run mode other than dry-run resumes as scoped");
    }

    private static string LoadRaw(DocfxTestHost h, Context c, string path)
    {
        var report = ScopeTarget.Report(h);
        var scope = ScopeTarget.Call(h, "LoadResumeProjectManifest", path, c.Repo, report);
        return (scope is null ? "null" : "scope") + "\n" + ScopeTarget.Messages(h, report);
    }
}
