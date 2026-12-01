using System.Collections;

// Project packets: namespace and target ownership per library project, shared namespaces, overwrite and dirty related
// paths, owning-packet lookup for UID selectors, stable <uid>#<ordinal> example identities, and fence scoping.
internal static class ProjectPacketTests
{
    public sealed record Fixture(string Repo, string Docfx, string Core, string Extra, string Empty, string Tests, string[] Markdown);

    public static Fixture CreateRepository(string root)
    {
        var repo = Path.Combine(root, "packets");
        var core = ScopeTarget.Write(repo, "src/Core/Demo.Core.csproj", "<Project />");
        ScopeTarget.Write(repo, "src/Core/Core.cs", "namespace Demo.Core;\npublic class Widget { }\n");
        ScopeTarget.Write(repo, "src/Core/Shared.cs", "namespace Demo.Shared\n{\n}\n");
        var extra = ScopeTarget.Write(repo, "src/Extra/Demo.Extra.csproj", "<Project />");
        ScopeTarget.Write(repo, "src/Extra/Extra.cs", "namespace Demo.Extra;\n");
        ScopeTarget.Write(repo, "src/Extra/Shared.cs", "namespace Demo.Shared;\n");
        var empty = ScopeTarget.Write(repo, "src/Empty/Demo.Empty.csproj", "<Project />");
        var tests = ScopeTarget.Write(repo, "test/T/Demo.Tests.csproj", "<Project />");
        ScopeTarget.Write(repo, "test/T/T.cs", "namespace Demo.Shared;\n");
        var markdown = new[]
        {
            ScopeTarget.Write(repo, ".docfx/api/namespaces/Demo.Core.md", "---\nuid: Demo.Core\n---\nIntro.\n\n```csharp\nvar w = new Demo.Core.Widget();\n```\n"),
            ScopeTarget.Write(repo, ".docfx/api/types/Demo.Core.Widget.md",
                "---\nuid: Demo.Core.Widget\n---\n```csharp\nvar a = 1;\n```\n\n```csharp\nvar b = 2;\n```\n" +
                "---\nuid: Demo.Core.Gauge\n---\n```csharp\nvar g = 3;\n```\n" +
                "---\nuid: Demo.Core.Widget.Run(System.Int32)\n---\n```csharp\nnew Demo.Core.Widget().Run(1);\n```\n"),
            ScopeTarget.Write(repo, ".docfx/api/types/Demo.Core.WidgetExtensions.md", "---\nuid: Demo.Core.WidgetExtensions\n---\n```csharp\nwidget.Tune();\n```\n"),
            ScopeTarget.Write(repo, ".docfx/api/types/Demo.Extra.Gizmo.md", "---\nuid: Demo.Extra.Gizmo\n---\nText only.\n"),
            ScopeTarget.Write(repo, "docs/shared.md", "---\nuid: Demo.Shared.Thing\n---\n```csharp\nvar t = 1;\n```\n"),
            ScopeTarget.Write(repo, "docs/free.md", "# Free\n\n```csharp\npublic class Loose { }\n```\n\n```cs\nvar x = 1;\n```\n"),
            ScopeTarget.Write(repo, "docs/lead.md", "```csharp\nvar lead = 0;\n```\n---\nuid: Demo.Core.Lead\n---\nBody.\n"),
        };
        return new Fixture(repo, Path.Combine(repo, ".docfx"), core, extra, empty, tests, markdown);
    }

    public static object[] Projects(DocfxTestHost h, Fixture f) =>
    [
        ScopeTarget.Project(h, f.Core, "Demo.Core"),
        ScopeTarget.Project(h, f.Extra, "Demo.Extra", packageId: "Demo.Extra.Package"),
        ScopeTarget.Project(h, f.Empty, "Demo.Empty"),
        ScopeTarget.Project(h, f.Tests, "Demo.Tests", isTest: true)
    ];

    public static object Api(DocfxTestHost h) => ScopeTarget.ApiModel(h, ["Demo.Core", "Demo.Extra", "Demo.Shared"],
    [
        ScopeTarget.TypeTarget(h, "Demo.Core.Widget", "Demo.Core"),
        ScopeTarget.TypeTarget(h, "Demo.Core.Gauge", "Demo.Core"),
        ScopeTarget.ExtensionTarget(h, "Demo.Core.WidgetExtensions.Tune(Demo.Core.Widget)", "Demo.Core", "Tune", "Demo.Core.WidgetExtensions"),
        ScopeTarget.TypeTarget(h, "Demo.Extra.Gizmo", "Demo.Extra"),
        ScopeTarget.TypeTarget(h, "Demo.Shared.Thing", "Demo.Shared"),
    ]);

    public static object Groups(DocfxTestHost h, Fixture f) => ScopeTarget.MetadataGroups(h,
        ScopeTarget.MetadataGroup(h, "api/g1", 0, f.Core, f.Extra),
        ScopeTarget.MetadataGroup(h, "api/g2", 1, f.Extra));

    public static IList Build(DocfxTestHost h, Fixture f, object workspace, object gitState, HashSet<string>? protectedDirty = null) =>
        (IList)ScopeTarget.Call(h, "BuildProjectPackets", workspace, Api(h), gitState, Groups(h, f), f.Repo, f.Docfx, protectedDirty)!;

    public static string Describe(DocfxTestHost h, object packet) =>
        string.Join("|",
            h.Get<string>(h.GetObj(packet, "Project")!, "AssemblyName"),
            string.Join(",", h.Get<List<string>>(packet, "MetadataGroupIds")),
            string.Join(",", h.Get<List<string>>(packet, "Namespaces")),
            string.Join(",", h.Get<List<string>>(packet, "SharedNamespaces")),
            string.Join(",", ((IEnumerable)h.GetObj(packet, "Targets")!).Cast<object>().Select(t => h.Get<string>(t, "Uid"))),
            string.Join(",", h.Get<List<string>>(packet, "OverwritePaths")),
            string.Join(",", h.Get<List<string>>(packet, "DirtyRelatedPaths")),
            h.Get<bool>(packet, "Dirty"),
            h.Get<bool>(packet, "Selected"));

    public static void Run(DocfxTestHost h)
    {
        var root = RunActionTarget.NewTempRoot("docfx-unit-packets");
        try
        {
            var f = CreateRepository(root);
            var ws = ScopeTarget.Workspace(h, f.Repo, Projects(h, f), f.Markdown);
            var git = ScopeTarget.GitState(h, unstaged: [Path.Combine(f.Repo, "src/Core/Core.cs"), f.Markdown[0], f.Markdown[4]]);
            var packets = Build(h, f, ws, git);
            h.Equal(string.Join("\n",
                    "Demo.Core|api/g1|Demo.Core,Demo.Shared|Demo.Shared|Demo.Core.Widget,Demo.Core.Gauge,Demo.Core.WidgetExtensions.Tune(Demo.Core.Widget),Demo.Shared.Thing|.docfx/api/namespaces/Demo.Core.md,.docfx/api/types/Demo.Core.Widget.md,.docfx/api/types/Demo.Core.WidgetExtensions.md,docs/lead.md,docs/shared.md|.docfx/api/namespaces/Demo.Core.md,docs/shared.md,src/Core/Core.cs|True|False",
                    "Demo.Empty|||||||False|False",
                    "Demo.Extra|api/g1,api/g2|Demo.Extra,Demo.Shared|Demo.Shared|Demo.Extra.Gizmo,Demo.Shared.Thing|.docfx/api/types/Demo.Extra.Gizmo.md,docs/shared.md|docs/shared.md|True|False"),
                string.Join("\n", packets.Cast<object>().Select(p => Describe(h, p))),
                "packets own their namespaces, targets, overwrite pages and dirty related paths; test projects never own a packet");
            var nsMap = (IDictionary)h.GetObj(ws, "NamespaceProjects")!;
            h.Equal("Demo.Core:Demo.Core|Demo.Extra:Demo.Extra|Demo.Shared:Demo.Core,Demo.Extra",
                string.Join("|", nsMap.Keys.Cast<string>()
                    .OrderBy(k => k, StringComparer.Ordinal)
                    .Select(k => $"{k}:{string.Join(",", ((IEnumerable)nsMap[k]!).Cast<object>().Select(p => h.Get<string>(p, "AssemblyName")))}")),
                "an empty namespace map is filled from library project sources");

            var resumed = Build(h, f, ws, git, new HashSet<string>([Path.GetFullPath(Path.Combine(f.Repo, "src/Extra/Extra.cs"))], StringComparer.OrdinalIgnoreCase));
            h.Equal("|False||False|src/Extra/Extra.cs|True", string.Join("|", resumed.Cast<object>().Select(p =>
                    string.Join(",", h.Get<List<string>>(p, "DirtyRelatedPaths")) + "|" + h.Get<bool>(p, "Dirty"))),
                "a resumed manifest protects only its baseline dirty paths, not files authored since");

            // A pre-filled namespace map is used as-is, and a test-project owner never makes a namespace shared.
            var mapped = ScopeTarget.Workspace(h, f.Repo, Projects(h, f), f.Markdown, new Dictionary<string, object[]>
            {
                ["Demo.Core"] = [Projects(h, f)[0]],
                ["Demo.Shared"] = [Projects(h, f)[0], Projects(h, f)[3]],
            });
            h.Equal("Demo.Core|api/g1|Demo.Core,Demo.Shared||Demo.Core.Widget,Demo.Core.Gauge,Demo.Core.WidgetExtensions.Tune(Demo.Core.Widget),Demo.Shared.Thing|.docfx/api/namespaces/Demo.Core.md,.docfx/api/types/Demo.Core.Widget.md,.docfx/api/types/Demo.Core.WidgetExtensions.md,docs/lead.md,docs/shared.md||False|False",
                Describe(h, Build(h, f, mapped, ScopeTarget.GitState(h))[0]!), "a pre-filled namespace map is not rescanned");
            h.Equal(2, ((IDictionary)h.GetObj(mapped, "NamespaceProjects")!).Count, "the pre-filled namespace map is left unchanged");

            Fences(h, f, ws, packets);
            Owners(h, f, ws, packets);
            FenceScope(h, f, ws);
            NamespaceMap(h, f);
            WorkspaceModels(h, f);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    public static List<object> EnumerateFences(DocfxTestHost h, object ws) =>
        ((IEnumerable)ScopeTarget.Call(h, "EnumerateWorkspaceFences", ws)!).Cast<object>().ToList();

    private static void Fences(DocfxTestHost h, Fixture f, object ws, IList packets)
    {
        var fences = EnumerateFences(h, ws);
        h.Equal(string.Join("\n",
                "Demo.Core#1|Demo.Core|1|.docfx/api/namespaces/Demo.Core.md|Demo.Core|6",
                "Demo.Core.Widget#1|Demo.Core.Widget|1|.docfx/api/types/Demo.Core.Widget.md|Demo.Core.Widget|4",
                "Demo.Core.Widget#2|Demo.Core.Widget|2|.docfx/api/types/Demo.Core.Widget.md|Demo.Core.Widget|8",
                "Demo.Core.Gauge#1|Demo.Core.Gauge|1|.docfx/api/types/Demo.Core.Widget.md|Demo.Core.Gauge|14",
                "Demo.Core.Widget.Run(System.Int32)#1|Demo.Core.Widget.Run(System.Int32)|1|.docfx/api/types/Demo.Core.Widget.md|Demo.Core.Widget.Run(System.Int32)|20",
                "Demo.Core.WidgetExtensions#1|Demo.Core.WidgetExtensions|1|.docfx/api/types/Demo.Core.WidgetExtensions.md|Demo.Core.WidgetExtensions|4",
                "docs/free.md#1|docs/free.md|1|docs/free.md|Loose|3",
                "docs/free.md#2|docs/free.md|2|docs/free.md|free|7",
                "Demo.Core.Lead#1|Demo.Core.Lead|1|docs/lead.md|Demo.Core.Lead|1",
                "Demo.Shared.Thing#1|Demo.Shared.Thing|1|docs/shared.md|Demo.Shared.Thing|4"),
            string.Join("\n", fences.Select(x =>
            {
                var owner = h.GetObj(x, "Owner")!;
                return $"{h.Get<string>(x, "ExampleId")}|{h.Get<string>(x, "UidKey")}|{h.Get<int>(x, "Ordinal")}|{h.Get<string>(x, "RelFile")}|{h.Get<string>(owner, "DisplayName")}|{h.Get<int>(h.GetObj(x, "Sample")!, "StartLine")}";
            })),
            "fences are ordered by page, numbered per owner, and fall back to the first section or the page itself");
        h.Equal("Loose", h.Get<string>(h.GetObj(fences[6], "Owner")!, "Symbol"), "an unowned fence takes its primary declared symbol");
        h.Equal(null, h.GetObj(h.GetObj(fences[6], "Owner")!, "Uid"), "an unowned fence has no owner UID");

        // The workspace overload resolves the owner from the workspace's cached sections for the same file.
        var sample = h.GetObj(fences[3], "Sample")!;
        h.Equal("Demo.Core.Gauge", h.GetObj(ScopeTarget.Call(h, "ResolveSampleOwner", ws, sample)!, "Uid"), "the workspace overload finds the containing section");
    }

    private static string Names(DocfxTestHost h, object owners) =>
        string.Join(",", ((IEnumerable)owners).Cast<object>().Select(p => h.Get<string>(h.GetObj(p, "Project")!, "AssemblyName")));

    private static void Owners(DocfxTestHost h, Fixture f, object ws, IList packets)
    {
        string Find(string uid, bool isNamespace, object? fence = null) =>
            Names(h, ScopeTarget.Call(h, "FindOwningPacketsForUid", uid, isNamespace, fence, packets, ws, f.Repo)!);
        h.Equal("Demo.Core,Demo.Extra", Find("Demo.Shared", true), "a shared namespace UID is owned by every packet declaring it");
        h.Equal("Demo.Core", Find("Demo.Core.Widget", false), "a type UID is owned by its target's packet");
        h.Equal("Demo.Core", Find("Demo.Core.WidgetExtensions", false), "an extension container is owned through its declaring-type UID");
        h.Equal("Demo.Core", Find("Demo.Core.Widget.Run(System.Int32)", false), "a member UID is owned through its declaring type's namespace");
        h.Equal("Demo.Extra", Find("Demo.Extra.Unknown.Deep", false), "the longest declared namespace prefix owns an unknown nested UID");
        h.Equal(string.Empty, Find("Root", false), "a UID without a namespace has no owner");
        var sharedFence = EnumerateFences(h, ws).Single(x => h.Get<string>(x, "ExampleId") == "Demo.Shared.Thing#1");
        h.Equal("Demo.Core,Demo.Extra", Find("Zed", false, sharedFence), "an example selector is owned by every packet listing its page");
        var freeFence = EnumerateFences(h, ws).Single(x => h.Get<string>(x, "ExampleId") == "docs/free.md#1");
        h.Equal(string.Empty, Find("Zed", false, freeFence), "a page outside every packet does not establish ownership");
    }

    // The namespace-to-project map: registration skips blank namespaces and duplicate owners, an unreadable source file is
    // skipped while the map is filled, and the longest declared namespace prefix owns a UID.
    private static void NamespaceMap(DocfxTestHost h, Fixture f)
    {
        var core = Projects(h, f)[0];
        var ws = ScopeTarget.Workspace(h, f.Repo, [core], []);
        var map = (IDictionary)h.GetObj(ws, "NamespaceProjects")!;
        ScopeTarget.Call(h, "RegisterNamespaceProject", ws, "", core);
        h.Equal(0, map.Count, "a blank namespace is never registered");
        ScopeTarget.Call(h, "RegisterNamespaceProject", ws, "Demo", core);
        ScopeTarget.Call(h, "RegisterNamespaceProject", ws, "Demo", ScopeTarget.Project(h, Path.Combine(f.Repo, "src", "Core", ".", "Demo.Core.csproj"), "Demo.Core"));
        h.Equal(1, ((IList)map["Demo"]!).Count, "the same project path is registered once per namespace");

        // On Windows an exclusively locked source file is unreadable and skipped; elsewhere the lock is advisory and the
        // file is read. Its namespace is also declared by a readable file, so the map is the same either way.
        var locked = ScopeTarget.Write(f.Repo, "src/Core/Locked.cs", "namespace Demo.Core;\n");
        try
        {
            var fresh = ScopeTarget.Workspace(h, f.Repo, [core], []);
            using (new FileStream(locked, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                ScopeTarget.Call(h, "EnsureNamespaceProjectMap", fresh);
            }
            h.Equal("Demo.Core|Demo.Shared", string.Join("|", ((IDictionary)h.GetObj(fresh, "NamespaceProjects")!).Keys.Cast<string>().OrderBy(k => k, StringComparer.Ordinal)),
                "an unreadable source file does not stop the namespace map from being filled");
        }
        finally
        {
            File.Delete(locked);
        }

        ScopeTarget.Call(h, "RegisterNamespaceProject", ws, "Demo.Core.Deep", core);
        ScopeTarget.Call(h, "RegisterNamespaceProject", ws, "Demo.Core", core);
        string? Longest(string uid) => (string?)ScopeTarget.Call(h, "LongestNamespacePrefix", uid, ws);
        h.Equal("Demo.Core.Deep", Longest("Demo.Core.Deep.Type"), "the longest declared namespace prefix wins over shorter ones declared earlier");
        h.Equal("Demo.Core", Longest("Demo.Core.Type"), "a shorter prefix wins when the longer one does not match");
        h.Equal("Demo.Core", Longest("Demo.Core"), "a namespace UID is its own prefix");
        h.Equal("Demo", Longest("Demo.CoreX.Type"), "a prefix must end on a namespace segment boundary, so a lookalike falls back to its parent");
        h.Equal(null, Longest("Other.Type"), "a UID outside every declared namespace has no prefix");
    }

    // Workspace inputs: Markdown is read once and cached, an unreadable path reads as empty, and the skip records keep
    // every field they were created with.
    private static void WorkspaceModels(DocfxTestHost h, Fixture f)
    {
        var ws = ScopeTarget.Workspace(h, f.Repo, [], []);
        var page = ScopeTarget.Write(f.Repo, "docs/cached.md", "first");
        h.Equal("first", h.InvokeInstance(ws, "ReadMarkdown", page), "Markdown is read from disk");
        File.WriteAllText(page, "second");
        h.Equal("first", h.InvokeInstance(ws, "ReadMarkdown", Path.Combine(f.Repo, "docs", ".", "cached.md")), "Markdown is cached by full path for the run");
        File.Delete(page);
        h.Equal(string.Empty, h.InvokeInstance(ws, "ReadMarkdown", Path.Combine(f.Repo, "docs")), "an unreadable path reads as empty");
        h.Equal(0, ((IDictionary)h.GetObj(ws, "BaselineSkipMarkersByFile")!).Count, "a new workspace has no baseline skip markers");

        var entry = h.New(ScopeTarget.Model(h, "ApprovedSkipEntry"), "SAMPLE_COMPILE_FAILED", "docs/a.md", "C:/repo/docs/a.md", "Demo.A", "A", "needs host", "reviewer", "until-1.0");
        h.Equal("ApprovedSkipEntry { DiagnosticCode = SAMPLE_COMPILE_FAILED, FilePath = docs/a.md, FullFilePath = C:/repo/docs/a.md, Uid = Demo.A, Symbol = A, Reason = needs host, Approval = reviewer, Lifetime = until-1.0 }",
            entry.ToString(), "an approved skip entry keeps every field");
        var marker = h.New(ScopeTarget.Model(h, "BaselineSkipMarker"), 2, "<!-- skip -->", "needs host", null, "A");
        h.Equal("BaselineSkipMarker { FenceIndex = 2, MarkerText = <!-- skip -->, Reason = needs host, Uid = , Symbol = A }", marker.ToString(), "a baseline skip marker keeps every field");
    }

    private static void FenceScope(DocfxTestHost h, Fixture f, object ws)
    {
        var fences = EnumerateFences(h, ws).ToDictionary(x => h.Get<string>(x, "ExampleId"));
        var overwrite = new HashSet<string>(["docs/lead.md"], StringComparer.OrdinalIgnoreCase);
        bool InScope(object plan, string exampleId) => (bool)ScopeTarget.Call(h, "IsFenceInScope", fences[exampleId], ws, plan, overwrite)!;

        h.True(InScope(ScopeTarget.ScopePlan(h), "docs/free.md#2"), "an unrestricted run includes every fence");

        var uidPlan = ScopeTarget.ScopePlan(h, p => { h.Set(p, "ScopeRestricted", true); h.Set(p, "HasUidScope", true); });
        ((HashSet<string>)h.GetObj(uidPlan, "SelectedUids")!).Add("Demo.Core.Widget");
        h.True(InScope(uidPlan, "Demo.Core.Widget#2"), "a UID scope includes every example of the selected UID");
        h.False(InScope(uidPlan, "Demo.Core.Gauge#1"), "a UID scope excludes a sibling type's example on the same page");
        h.False(InScope(uidPlan, "docs/lead.md#1".Replace("docs/lead.md", "Demo.Core.Lead")), "a UID scope ignores the selected overwrite paths");

        var projectPlan = ScopeTarget.ScopePlan(h, p => h.Set(p, "ScopeRestricted", true));
        ((HashSet<string>)h.GetObj(projectPlan, "SelectedProjectPaths")!).Add(Path.GetFullPath(f.Extra));
        h.False(InScope(projectPlan, "Demo.Core#1"), "a project scope excludes another project's namespace example");
        h.True(InScope(projectPlan, "Demo.Core.Lead#1"), "a project scope includes a fence on a selected overwrite page");
        h.True(InScope(projectPlan, "Demo.Shared.Thing#1"), "a project scope includes a fence in a namespace its project shares");
        h.True(InScope(projectPlan, "docs/free.md#1"), "an unowned page fence belongs to every library project");
        ((HashSet<string>)h.GetObj(projectPlan, "SelectedNamespaces")!).Add("Demo.Core");
        h.True(InScope(projectPlan, "Demo.Core#1"), "a project scope includes a fence in a selected namespace");
    }
}
