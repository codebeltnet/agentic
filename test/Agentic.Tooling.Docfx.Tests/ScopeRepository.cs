namespace Agentic.Tooling.Docfx.Tests;

/// <summary>
/// A repository with a core, an extra (with a package id), an empty and a test project, a namespace both library projects
/// declare, and overwrite pages that exercise owners, ordinals, unowned fences and leading fences.
/// </summary>
internal sealed class ScopeRepository : IDisposable
{
    private readonly TempDirectory _temp = new();

    public ScopeRepository()
    {
        Repo = _temp.Combine("packets");
        Core = Write("src/Core/Demo.Core.csproj", "<Project />");
        Write("src/Core/Core.cs", "namespace Demo.Core;\npublic class Widget { }\n");
        Write("src/Core/Shared.cs", "namespace Demo.Shared\n{\n}\n");
        Extra = Write("src/Extra/Demo.Extra.csproj", "<Project />");
        Write("src/Extra/Extra.cs", "namespace Demo.Extra;\n");
        Write("src/Extra/Shared.cs", "namespace Demo.Shared;\n");
        Empty = Write("src/Empty/Demo.Empty.csproj", "<Project />");
        Tests = Write("test/T/Demo.Tests.csproj", "<Project />");
        Write("test/T/T.cs", "namespace Demo.Shared;\n");
        Markdown =
        [
            Write(".docfx/api/namespaces/Demo.Core.md", "---\nuid: Demo.Core\n---\nIntro.\n\n```csharp\nvar w = new Demo.Core.Widget();\n```\n"),
            Write(".docfx/api/types/Demo.Core.Widget.md",
                "---\nuid: Demo.Core.Widget\n---\n```csharp\nvar a = 1;\n```\n\n```csharp\nvar b = 2;\n```\n" +
                "---\nuid: Demo.Core.Gauge\n---\n```csharp\nvar g = 3;\n```\n" +
                "---\nuid: Demo.Core.Widget.Run(System.Int32)\n---\n```csharp\nnew Demo.Core.Widget().Run(1);\n```\n"),
            Write(".docfx/api/types/Demo.Core.WidgetExtensions.md", "---\nuid: Demo.Core.WidgetExtensions\n---\n```csharp\nwidget.Tune();\n```\n"),
            Write(".docfx/api/types/Demo.Extra.Gizmo.md", "---\nuid: Demo.Extra.Gizmo\n---\nText only.\n"),
            Write("docs/shared.md", "---\nuid: Demo.Shared.Thing\n---\n```csharp\nvar t = 1;\n```\n"),
            Write("docs/free.md", "# Free\n\n```csharp\npublic class Loose { }\n```\n\n```cs\nvar x = 1;\n```\n"),
            Write("docs/lead.md", "```csharp\nvar lead = 0;\n```\n---\nuid: Demo.Core.Lead\n---\nBody.\n"),
        ];
    }

    public string Repo { get; }

    public string Docfx => Path.Combine(Repo, ".docfx");

    public string Core { get; }

    public string Extra { get; }

    public string Empty { get; }

    public string Tests { get; }

    public string[] Markdown { get; }

    public string Write(string relativePath, string content)
    {
        var path = Path.Combine(Repo, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    public string Full(string relativePath) => Path.GetFullPath(Path.Combine(Repo, relativePath));

    public string Rel(string path) => Path.GetRelativePath(Repo, path).Replace('\\', '/');

    internal ProjectInfo[] Projects() =>
    [
        DocfxModels.Project(Core, "Demo.Core"),
        DocfxModels.Project(Extra, "Demo.Extra", packageId: "Demo.Extra.Package"),
        DocfxModels.Project(Empty, "Demo.Empty"),
        DocfxModels.Project(Tests, "Demo.Tests", isTest: true),
    ];

    internal static ApiModel Api() => DocfxModels.ApiModel(["Demo.Core", "Demo.Extra", "Demo.Shared"],
    [
        DocfxModels.TypeTarget("Demo.Core.Widget", "Demo.Core"),
        DocfxModels.TypeTarget("Demo.Core.Gauge", "Demo.Core"),
        DocfxModels.ExtensionTarget("Demo.Core.WidgetExtensions.Tune(Demo.Core.Widget)", "Demo.Core", "Tune", "Demo.Core.WidgetExtensions"),
        DocfxModels.TypeTarget("Demo.Extra.Gizmo", "Demo.Extra"),
        DocfxModels.TypeTarget("Demo.Shared.Thing", "Demo.Shared"),
    ]);

    internal List<MetadataGroupInfo> Groups() => [DocfxModels.MetadataGroup("api/g1", 0, Core, Extra), DocfxModels.MetadataGroup("api/g2", 1, Extra)];

    internal ValidationWorkspace Workspace(IDictionary<string, ProjectInfo[]>? namespaceProjects = null) => DocfxModels.Workspace(Repo, Projects(), Markdown, namespaceProjects);

    internal List<ProjectPacket> Build(ValidationWorkspace workspace, GitState gitState, HashSet<string>? protectedDirty = null) =>
        DocfxProjectPackets.BuildProjectPackets(workspace, Api(), gitState, Groups(), Repo, Docfx, protectedDirty);

    /// <summary>The packets with the named projects selected.</summary>
    internal List<ProjectPacket> Packets(GitState gitState, params string[] selected)
    {
        var packets = Build(Workspace(), gitState);
        foreach (var packet in packets.Where(p => selected.Contains(p.Project.AssemblyName)))
        {
            packet.Selected = true;
        }

        return packets;
    }

    public static string Describe(ProjectPacket packet) => string.Join("|",
        packet.Project.AssemblyName,
        string.Join(",", packet.MetadataGroupIds),
        string.Join(",", packet.Namespaces),
        string.Join(",", packet.SharedNamespaces),
        string.Join(",", packet.Targets.Select(t => t.Uid)),
        string.Join(",", packet.OverwritePaths),
        string.Join(",", packet.DirtyRelatedPaths),
        packet.Dirty,
        packet.Selected);

    public void Dispose() => _temp.Dispose();
}
