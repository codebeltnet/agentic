namespace Agentic.Tooling.Docfx.Tests;

/// <summary>Builders for the validator's own model types, filled the way the validator fills them.</summary>
internal static class DocfxModels
{
    // Type targets carry the simple name as their display name, like the validator's API model ("Box" for "Ns.Box`1").
    public static ApiTargetInfo TypeTarget(string uid, string ns) =>
        new(uid, ns, ApiTargetKind.Type, DocfxApiNaming.SimpleNameFromUid(uid));

    public static ApiTargetInfo ExtensionTarget(string uid, string ns, string displayName, string declaringTypeUid) =>
        new(uid, ns, ApiTargetKind.ExtensionMethod, displayName, declaringTypeUid);

    /// <summary>An API model with one <see cref="NamespaceInfo"/> per namespace; each target is also listed on its namespace.</summary>
    public static ApiModel ApiModel(IEnumerable<string> namespaces, IEnumerable<ApiTargetInfo> targets)
    {
        var targetList = targets.ToList();
        var infos = new List<NamespaceInfo>();
        foreach (var ns in namespaces)
        {
            var info = new NamespaceInfo(ns);
            foreach (var target in targetList.Where(t => t.Namespace == ns))
            {
                info.RequiredExampleTargets.Add(target);
                if (target.Kind == ApiTargetKind.Type)
                {
                    info.TypeUids.Add(target.Uid);
                }
            }

            infos.Add(info);
        }

        return new ApiModel(infos, targetList);
    }

    public static ProjectInfo Project(string path, string assemblyName, bool isTest = false, string? packageId = null) =>
        new(path, assemblyName, ["net8.0"], isTest, packageId);

    /// <summary>A workspace over real files: Markdown is read and its overwrite sections extracted like the validator does.</summary>
    public static ValidationWorkspace Workspace(string repoRoot, IEnumerable<ProjectInfo> projects, IEnumerable<string> markdownFiles,
        IDictionary<string, ProjectInfo[]>? namespaceProjects = null)
    {
        var all = projects.ToList();
        var files = markdownFiles.Select(Path.GetFullPath).ToList();
        var workspace = new ValidationWorkspace
        {
            RepoRoot = repoRoot,
            DocfxPath = Path.Combine(repoRoot, ".docfx", "docfx.json"),
            DocfxWorkspace = Path.Combine(repoRoot, ".docfx"),
            Projects = all,
            LibraryProjects = all.Where(p => !p.IsTest).ToList(),
            MarkdownFiles = files,
            MarkdownTextByPath = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
            OverwriteSections = files.SelectMany(file => DocfxMarkdownParser.ExtractOverwriteSections(file)).ToList(),
            SkipAllowlistEntries = [],
        };
        foreach (var (ns, owners) in namespaceProjects ?? new Dictionary<string, ProjectInfo[]>())
        {
            workspace.NamespaceProjects[ns] = owners.ToList();
        }

        return workspace;
    }

    /// <summary>A discovery workspace over a docfx.json: no Markdown read, every project is a library project.</summary>
    public static ValidationWorkspace DiscoveryWorkspace(string repoRoot, string docfxPath, string docfxWorkspace, params ProjectInfo[] libraryProjects) => new()
    {
        RepoRoot = repoRoot,
        DocfxPath = docfxPath,
        DocfxWorkspace = docfxWorkspace,
        Projects = [.. libraryProjects],
        LibraryProjects = [.. libraryProjects],
        MarkdownFiles = [],
        MarkdownTextByPath = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
        OverwriteSections = [],
        SkipAllowlistEntries = [],
    };

    public static GitState GitState(IEnumerable<string>? unstaged = null, IEnumerable<string>? staged = null,
        IEnumerable<string>? renamed = null, IEnumerable<string>? deleted = null, IEnumerable<string>? untracked = null, bool available = true)
    {
        var state = new GitState { Available = available };
        Fill(state.Unstaged, unstaged);
        Fill(state.Staged, staged);
        Fill(state.Renamed, renamed);
        Fill(state.Deleted, deleted);
        Fill(state.Untracked, untracked);
        return state;

        static void Fill(HashSet<string> set, IEnumerable<string>? paths)
        {
            foreach (var path in paths ?? [])
            {
                set.Add(Path.GetFullPath(path));
            }
        }
    }

    public static MetadataGroupInfo MetadataGroup(string id, int index, params string[] projectPaths)
    {
        var group = new MetadataGroupInfo(id, index, id);
        group.ProjectPaths.AddRange(projectPaths.Select(Path.GetFullPath));
        return group;
    }

    public static string Codes(IEnumerable<Diagnostic> diagnostics) => string.Join(",", diagnostics.Select(d => d.Code));

    /// <summary>One line per diagnostic: <c>code|path|namespace|message</c>.</summary>
    public static string Messages(IEnumerable<Diagnostic> diagnostics) =>
        string.Join("\n", diagnostics.Select(d => $"{d.Code}|{d.Path}|{d.Namespace}|{d.Message}"));
}
