using Codebelt.Extensions.Xunit;
using Xunit;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxProjectPackets;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxScopeResolver;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxValidationWorkspaces;

namespace Agentic.Tooling.Docfx.Tests;

/// <summary>
/// Project packets: namespace and target ownership per library project, shared namespaces, overwrite and dirty related paths,
/// owning-packet lookup for UID selectors, stable &lt;uid&gt;#&lt;ordinal&gt; example identities, and fence scoping.
/// </summary>
public sealed class ProjectPacketsTest(ITestOutputHelper output) : Test(output)
{
    private readonly ScopeRepository _repo = new();

    protected override void OnDisposeManagedResources() => _repo.Dispose();

    private GitState DirtyCoreAndPages() => DocfxModels.GitState(unstaged: [Path.Combine(_repo.Repo, "src/Core/Core.cs"), _repo.Markdown[0], _repo.Markdown[4]]);

    [Fact]
    public void BuildProjectPackets_ShouldAssignNamespacesTargetsPagesAndDirtyPathsToLibraryProjects()
    {
        var workspace = _repo.Workspace();

        var packets = _repo.Build(workspace, DirtyCoreAndPages());

        Assert.Equal([
            "Demo.Core|api/g1|Demo.Core,Demo.Shared|Demo.Shared|Demo.Core.Widget,Demo.Core.Gauge,Demo.Core.WidgetExtensions.Tune(Demo.Core.Widget),Demo.Shared.Thing|.docfx/api/namespaces/Demo.Core.md,.docfx/api/types/Demo.Core.Widget.md,.docfx/api/types/Demo.Core.WidgetExtensions.md,docs/lead.md,docs/shared.md|.docfx/api/namespaces/Demo.Core.md,docs/shared.md,src/Core/Core.cs|True|False",
            "Demo.Empty|||||||False|False",
            "Demo.Extra|api/g1,api/g2|Demo.Extra,Demo.Shared|Demo.Shared|Demo.Extra.Gizmo,Demo.Shared.Thing|.docfx/api/types/Demo.Extra.Gizmo.md,docs/shared.md|docs/shared.md|True|False",
        ], packets.Select(ScopeRepository.Describe)); // test projects never own a packet
        Assert.Equal(["Demo.Core:Demo.Core", "Demo.Extra:Demo.Extra", "Demo.Shared:Demo.Core,Demo.Extra"], // an empty namespace map is filled from library sources
            workspace.NamespaceProjects.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => $"{kv.Key}:{string.Join(",", kv.Value.Select(p => p.AssemblyName))}"));
    }

    [Fact]
    public void BuildProjectPackets_ShouldProtectOnlyTheBaselineDirtyPathsOfAResumedManifest()
    {
        var packets = _repo.Build(_repo.Workspace(), DirtyCoreAndPages(), new HashSet<string>([_repo.Full("src/Extra/Extra.cs")], StringComparer.OrdinalIgnoreCase));

        Assert.Equal(["|False", "|False", "src/Extra/Extra.cs|True"], packets.Select(p => string.Join(",", p.DirtyRelatedPaths) + "|" + p.Dirty));
    }

    [Fact]
    public void BuildProjectPackets_ShouldUseAPrefilledNamespaceMapAsIs()
    {
        var projects = _repo.Projects();
        var workspace = _repo.Workspace(new Dictionary<string, ProjectInfo[]> { ["Demo.Core"] = [projects[0]], ["Demo.Shared"] = [projects[0], projects[3]] });

        var core = _repo.Build(workspace, DocfxModels.GitState())[0];

        Assert.Equal("Demo.Core|api/g1|Demo.Core,Demo.Shared||Demo.Core.Widget,Demo.Core.Gauge,Demo.Core.WidgetExtensions.Tune(Demo.Core.Widget),Demo.Shared.Thing|.docfx/api/namespaces/Demo.Core.md,.docfx/api/types/Demo.Core.Widget.md,.docfx/api/types/Demo.Core.WidgetExtensions.md,docs/lead.md,docs/shared.md||False|False",
            ScopeRepository.Describe(core)); // a test-project owner never makes a namespace shared
        Assert.Equal(2, workspace.NamespaceProjects.Count);
    }

    [Fact]
    public void EnumerateWorkspaceFences_ShouldNumberFencesPerOwnerInPageOrder()
    {
        var workspace = _repo.Workspace();

        var fences = EnumerateWorkspaceFences(workspace);

        Assert.Equal([
            "Demo.Core#1|Demo.Core|1|.docfx/api/namespaces/Demo.Core.md|Demo.Core|6",
            "Demo.Core.Widget#1|Demo.Core.Widget|1|.docfx/api/types/Demo.Core.Widget.md|Demo.Core.Widget|4",
            "Demo.Core.Widget#2|Demo.Core.Widget|2|.docfx/api/types/Demo.Core.Widget.md|Demo.Core.Widget|8",
            "Demo.Core.Gauge#1|Demo.Core.Gauge|1|.docfx/api/types/Demo.Core.Widget.md|Demo.Core.Gauge|14",
            "Demo.Core.Widget.Run(System.Int32)#1|Demo.Core.Widget.Run(System.Int32)|1|.docfx/api/types/Demo.Core.Widget.md|Demo.Core.Widget.Run(System.Int32)|20",
            "Demo.Core.WidgetExtensions#1|Demo.Core.WidgetExtensions|1|.docfx/api/types/Demo.Core.WidgetExtensions.md|Demo.Core.WidgetExtensions|4",
            "docs/free.md#1|docs/free.md|1|docs/free.md|Loose|3",
            "docs/free.md#2|docs/free.md|2|docs/free.md|free|7",
            "Demo.Core.Lead#1|Demo.Core.Lead|1|docs/lead.md|Demo.Core.Lead|1", // a leading fence belongs to the first section
            "Demo.Shared.Thing#1|Demo.Shared.Thing|1|docs/shared.md|Demo.Shared.Thing|4",
        ], fences.Select(x => $"{x.ExampleId}|{x.UidKey}|{x.Ordinal}|{x.RelFile}|{x.Owner.DisplayName}|{x.Sample.StartLine}"));
        Assert.Equal(new SampleOwnerInfo(null, "Loose"), fences[6].Owner); // an unowned fence takes its primary declared symbol
        Assert.Equal("Demo.Core.Gauge", ResolveSampleOwner(workspace, fences[3].Sample).Uid); // from the workspace's cached sections
    }

    [Theory]
    [InlineData("Demo.Shared", true, null, "Demo.Core,Demo.Extra")] // every packet declaring a shared namespace
    [InlineData("Demo.Core.Widget", false, null, "Demo.Core")]
    [InlineData("Demo.Core.WidgetExtensions", false, null, "Demo.Core")] // through its declaring-type UID
    [InlineData("Demo.Core.Widget.Run(System.Int32)", false, null, "Demo.Core")] // through its declaring type's namespace
    [InlineData("Demo.Extra.Unknown.Deep", false, null, "Demo.Extra")] // the longest declared namespace prefix
    [InlineData("Root", false, null, "")]
    [InlineData("Zed", false, "Demo.Shared.Thing#1", "Demo.Core,Demo.Extra")] // every packet listing the example's page
    [InlineData("Zed", false, "docs/free.md#1", "")] // a page outside every packet
    public void FindOwningPacketsForUid_ShouldResolveOwnersByTargetNamespaceOrPage(string uid, bool isNamespace, string? exampleId, string expected)
    {
        var workspace = _repo.Workspace();
        var packets = _repo.Build(workspace, DirtyCoreAndPages());
        var fence = exampleId is null ? null : EnumerateWorkspaceFences(workspace).Single(x => x.ExampleId == exampleId);

        Assert.Equal(expected, string.Join(",", FindOwningPacketsForUid(uid, isNamespace, fence, packets, workspace, _repo.Repo).Select(p => p.Project.AssemblyName)));
    }

    [Fact]
    public void RegisterNamespaceProject_ShouldSkipBlankNamespacesAndDuplicateProjects()
    {
        var core = _repo.Projects()[0];
        var workspace = DocfxModels.Workspace(_repo.Repo, [core], []);

        RegisterNamespaceProject(workspace, "", core);
        Assert.Empty(workspace.NamespaceProjects);

        RegisterNamespaceProject(workspace, "Demo", core);
        RegisterNamespaceProject(workspace, "Demo", DocfxModels.Project(Path.Combine(_repo.Repo, "src", "Core", ".", "Demo.Core.csproj"), "Demo.Core"));
        Assert.Single(workspace.NamespaceProjects["Demo"]);
    }

    [Fact]
    public void EnsureNamespaceProjectMap_ShouldSkipAnUnreadableSourceFile()
    {
        // On Windows an exclusively locked source file is unreadable and skipped; elsewhere the lock is advisory and the
        // file is read. Its namespace is also declared by a readable file, so the map is the same either way.
        var locked = _repo.Write("src/Core/Locked.cs", "namespace Demo.Core;\n");
        var workspace = DocfxModels.Workspace(_repo.Repo, [_repo.Projects()[0]], []);

        using (new FileStream(locked, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            EnsureNamespaceProjectMap(workspace);
        }

        Assert.Equal(["Demo.Core", "Demo.Shared"], workspace.NamespaceProjects.Keys.Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData("Demo.Core.Deep.Type", "Demo.Core.Deep")] // the longest prefix, though declared later
    [InlineData("Demo.Core.Type", "Demo.Core")]
    [InlineData("Demo.Core", "Demo.Core")]
    [InlineData("Demo.CoreX.Type", "Demo")] // a prefix ends on a segment boundary
    [InlineData("Other.Type", null)]
    public void LongestNamespacePrefix_ShouldPickTheLongestDeclaredNamespace(string uid, string? expected)
    {
        var core = _repo.Projects()[0];
        var workspace = DocfxModels.Workspace(_repo.Repo, [core], []);
        RegisterNamespaceProject(workspace, "Demo", core);
        RegisterNamespaceProject(workspace, "Demo.Core.Deep", core);
        RegisterNamespaceProject(workspace, "Demo.Core", core);

        Assert.Equal(expected, LongestNamespacePrefix(uid, workspace));
    }

    [Fact]
    public void ReadMarkdown_ShouldCacheByFullPathAndReadUnreadablePathsAsEmpty()
    {
        var workspace = DocfxModels.Workspace(_repo.Repo, [], []);
        var page = _repo.Write("docs/cached.md", "first");

        Assert.Equal("first", workspace.ReadMarkdown(page));
        File.WriteAllText(page, "second");
        Assert.Equal("first", workspace.ReadMarkdown(Path.Combine(_repo.Repo, "docs", ".", "cached.md")));
        File.Delete(page);
        Assert.Equal(string.Empty, workspace.ReadMarkdown(Path.Combine(_repo.Repo, "docs")));
        Assert.Empty(workspace.BaselineSkipMarkersByFile);
    }

    public static TheoryData<string, string, bool> FenceScopes => new()
    {
        { "none", "docs/free.md#2", true }, // an unrestricted run includes every fence
        { "uid", "Demo.Core.Widget#2", true },
        { "uid", "Demo.Core.Gauge#1", false }, // a sibling type on the same page
        { "uid", "Demo.Core.Lead#1", false }, // a UID scope ignores the selected overwrite paths
        { "project", "Demo.Core#1", false }, // another project's namespace
        { "project", "Demo.Core.Lead#1", true }, // a selected overwrite page
        { "project", "Demo.Shared.Thing#1", true }, // a namespace the project shares
        { "project", "docs/free.md#1", true }, // an unowned page belongs to every library project
        { "project+namespace", "Demo.Core#1", true },
    };

    [Theory]
    [MemberData(nameof(FenceScopes))]
    public void IsFenceInScope_ShouldApplyUidProjectNamespaceAndOverwriteSelection(string kind, string exampleId, bool expected)
    {
        var workspace = _repo.Workspace();
        _repo.Build(workspace, DirtyCoreAndPages()); // fills the namespace map
        var plan = new ScopePlan { ScopeRestricted = kind != "none", HasUidScope = kind == "uid" };
        if (kind == "uid")
        {
            plan.SelectedUids.Add("Demo.Core.Widget");
        }
        else if (kind != "none")
        {
            plan.SelectedProjectPaths.Add(Path.GetFullPath(_repo.Extra));
            if (kind == "project+namespace")
            {
                plan.SelectedNamespaces.Add("Demo.Core");
            }
        }
        var fence = EnumerateWorkspaceFences(workspace).Single(x => x.ExampleId == exampleId);

        Assert.Equal(expected, IsFenceInScope(fence, workspace, plan, new HashSet<string>(["docs/lead.md"], StringComparer.OrdinalIgnoreCase)));
    }
}
