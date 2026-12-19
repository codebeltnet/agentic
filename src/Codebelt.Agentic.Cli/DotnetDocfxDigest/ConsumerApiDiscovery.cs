using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxApiNaming;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxConfigLayout;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxConsumerApiClassifier;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxConsumerApiSymbols;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxProjectInputs;

namespace Codebelt.Agentic.Cli.DotnetDocfxDigest;

internal static class DocfxConsumerApiDiscovery
{
    internal static readonly string[] ServiceResolutionMethodNames =
    [
        "GetRequiredService", "GetService", "GetServices", "GetKeyedService", "GetRequiredKeyedService"
    ];

    internal static readonly HashSet<string> WrapperTypeNames = new(StringComparer.Ordinal)
    {
        "IOptions", "IOptionsSnapshot", "IOptionsMonitor", "IOptionsFactory",
        "IEnumerable", "IReadOnlyCollection", "IReadOnlyList", "IList", "ICollection",
        "Lazy", "Action", "Func", "Nullable"
    };

    private static readonly HashSet<string> SkippedProjectScanSegments = new(StringComparer.OrdinalIgnoreCase)
    {
        "bin", "obj", "_site", ".git", ".vs", ".vscode", ".idea", "node_modules", ".bot",
        "test", "tests", "benchmark", "benchmarks", "tooling", "evals", "assets"
    };

    public static bool IsInsideConditionalElement(XElement element)
    {
        for (var cur = element; cur is not null; cur = cur.Parent)
        {
            var cond = cur.Attribute("Condition")?.Value;
            if (!string.IsNullOrWhiteSpace(cond))
            {
                return true;
            }
        }
        return false;
    }

    public static bool IsPathUnderDirectory(string path, string directory)
    {
        try
        {
            var relative = Path.GetRelativePath(directory, path);
            return relative != "." &&
                   !relative.StartsWith("..", StringComparison.Ordinal) &&
                   !Path.IsPathRooted(relative);
        }
        catch
        {
            return false;
        }
    }

    public static IEnumerable<string> EnumerateLibraryProjectFiles(string root)
    {
        if (!Directory.Exists(root))
        {
            yield break;
        }

        var stack = new Stack<string>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var dir = stack.Pop();
            IEnumerable<string> files;
            try { files = Directory.EnumerateFiles(dir, "*.csproj"); }
            catch { continue; }

            foreach (var f in files)
            {
                yield return f;
            }

            IEnumerable<string> subDirs;
            try { subDirs = Directory.EnumerateDirectories(dir); }
            catch { continue; }

            foreach (var sub in subDirs)
            {
                var name = Path.GetFileName(sub);
                if (SkippedProjectScanSegments.Contains(name))
                {
                    continue;
                }
                stack.Push(sub);
            }
        }
    }

    public static bool ReadUnconditionalProjectPackability(string projectPath, string repoRoot, bool isTest)
    {
        if (isTest)
        {
            return false;
        }

        bool? inherited = null;
        var projDir = Path.GetDirectoryName(projectPath);
        if (projDir is not null)
        {
            var chain = new List<string>();
            for (var dir = projDir;
                 dir is not null && (PathsEqual(dir, repoRoot) || IsPathUnderDirectory(dir, repoRoot));
                 dir = Path.GetDirectoryName(dir))
            {
                chain.Add(dir);
            }
            chain.Reverse();
            foreach (var dir in chain)
            {
                var props = Path.Combine(dir, "Directory.Build.props");
                if (!File.Exists(props)) { continue; }
                try
                {
                    foreach (var el in XDocument.Load(props).Descendants())
                    {
                        if (!IsInsideConditionalElement(el) &&
                            el.Name.LocalName == "IsPackable" &&
                            bool.TryParse(el.Value.Trim(), out var b))
                        {
                            inherited = b;
                        }
                    }
                }
                catch
                {
                    // Ignore unreadable Directory.Build.props; fall back to project-level or default packability.
                }
            }
        }

        bool? explicitPackable = null;
        var isExe = false;
        var packAsTool = false;
        try
        {
            foreach (var el in XDocument.Load(projectPath).Descendants())
            {
                if (IsInsideConditionalElement(el)) { continue; }
                if (el.Name.LocalName == "IsPackable" && bool.TryParse(el.Value.Trim(), out var b))
                {
                    explicitPackable = b;
                }
                else if (el.Name.LocalName == "PackAsTool" && bool.TryParse(el.Value.Trim(), out var tool))
                {
                    packAsTool = tool;
                }
                else if (el.Name.LocalName == "OutputType" &&
                         (el.Value.Trim().Equals("Exe", StringComparison.OrdinalIgnoreCase) ||
                          el.Value.Trim().Equals("WinExe", StringComparison.OrdinalIgnoreCase)))
                {
                    isExe = true;
                }
            }
        }
        catch
        {
            // Ignore unreadable project XML; fall back to inherited or default packability.
        }

        return explicitPackable ?? ((!isExe || packAsTool) && (inherited ?? true));
    }

    public static List<string> ReadProjectReferencePaths(string projectPath)
    {
        var refs = new List<string>();
        var projDir = Path.GetDirectoryName(projectPath);
        if (string.IsNullOrEmpty(projDir))
        {
            return refs;
        }

        try
        {
            var xdoc = XDocument.Load(projectPath);
            foreach (var el in xdoc.Descendants().Where(e => e.Name.LocalName == "ProjectReference"))
            {
                var include = el.Attribute("Include")?.Value?.Trim();
                if (string.IsNullOrWhiteSpace(include)) { continue; }
                var norm = include.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar);
                refs.Add(Path.GetFullPath(Path.Combine(projDir, norm)));
            }
        }
        catch
        {
            // Ignore unreadable project XML; return any references discovered so far.
        }

        return refs.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }
}

internal sealed class ConsumerApiDiscoverySession
{
    private readonly string _repoRoot;
    private readonly IReadOnlyList<ProjectInfo> _libraryProjects;
    private readonly IReadOnlyDictionary<string, List<ProjectInfo>> _namespaceProjects;
    private readonly string? _preferredFramework;
    private readonly Action<string, string?, HashSet<string>> _addDotNetPackResolverPaths;
    private readonly Dictionary<string, TargetConsumerApiDiscovery> _targetCache = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _sourceTextCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, SyntaxTree> _syntaxTreeCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<string>> _projectSourceFilesCache = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, ConsumerApiProjectNode>? _projectGraph;
    private Dictionary<string, List<ProjectInfo>>? _companionNamespaceProjects;
    private MetadataReference[]? _sharedReferences;

    public HashSet<string> ProjectsInspected { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> FilesRead { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> FilesParsed { get; } = new(StringComparer.OrdinalIgnoreCase);
    public int TargetsAnalyzed => _targetCache.Count;

    public ConsumerApiDiscoverySession(
        string repoRoot,
        IReadOnlyList<ProjectInfo> libraryProjects,
        IReadOnlyDictionary<string, List<ProjectInfo>> namespaceProjects,
        string? preferredFramework,
        Action<string, string?, HashSet<string>>? addDotNetPackResolverPaths = null)
    {
        _repoRoot = repoRoot;
        _libraryProjects = libraryProjects;
        _namespaceProjects = namespaceProjects;
        _preferredFramework = preferredFramework;
        _addDotNetPackResolverPaths = addDotNetPackResolverPaths ?? DocfxReferenceAssemblyResolver.AddDotNetPackResolverPaths;
    }

    private Dictionary<string, ConsumerApiProjectNode> GetProjectGraph()
    {
        if (_projectGraph is not null)
        {
            return _projectGraph;
        }

        var graph = new Dictionary<string, ConsumerApiProjectNode>(StringComparer.OrdinalIgnoreCase);
        var candidatePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in _libraryProjects)
        {
            candidatePaths.Add(Path.GetFullPath(p.Path));
        }

        // Also discover sibling non-test library .csproj files (e.g., companion extension projects
        // outside docfx.json metadata inputs) strictly as read-only graph nodes; never expand repair scope.
        var scanRoot = Directory.Exists(Path.Combine(_repoRoot, "src"))
            ? Path.Combine(_repoRoot, "src")
            : _repoRoot;
        foreach (var csproj in DocfxConsumerApiDiscovery.EnumerateLibraryProjectFiles(scanRoot))
        {
            candidatePaths.Add(Path.GetFullPath(csproj));
        }

        // Follow transitive ProjectReference targets even outside src/.
        var queue = new Queue<string>(candidatePaths);
        var rawRefsByProject = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        while (queue.Count > 0)
        {
            var projPath = queue.Dequeue();
            if (graph.ContainsKey(projPath) || !File.Exists(projPath))
            {
                continue;
            }

            var info = _libraryProjects.FirstOrDefault(p => PathsEqual(p.Path, projPath)) ?? ReadProject(projPath);
            if (info.IsTest)
            {
                continue;
            }

            var isPackable = DocfxConsumerApiDiscovery.ReadUnconditionalProjectPackability(projPath, _repoRoot, info.IsTest);
            var packageId = string.IsNullOrWhiteSpace(info.PackageId) ? info.AssemblyName : info.PackageId;
            graph[projPath] = new ConsumerApiProjectNode
            {
                Project = info,
                FullPath = projPath,
                RelPath = NormalizeDocfxPath(Rel(_repoRoot, projPath)),
                PackageId = packageId,
                IsPackable = isPackable
            };

            var refs = DocfxConsumerApiDiscovery.ReadProjectReferencePaths(projPath);
            rawRefsByProject[projPath] = refs;
            foreach (var refPath in refs)
            {
                if (!graph.ContainsKey(refPath) && File.Exists(refPath))
                {
                    queue.Enqueue(refPath);
                }
            }
        }

        foreach (var (projPath, refs) in rawRefsByProject)
        {
            if (!graph.TryGetValue(projPath, out var node)) { continue; }
            foreach (var refPath in refs)
            {
                if (graph.TryGetValue(refPath, out var targetNode))
                {
                    node.DirectReferences.Add(refPath);
                    targetNode.ReverseReferences.Add(projPath);
                }
            }
        }

        _projectGraph = graph;
        return graph;
    }

    private MetadataReference[] GetSharedMetadataReferences()
    {
        if (_sharedReferences is not null)
        {
            return _sharedReferences;
        }

        var refs = new List<MetadataReference>();
        var seenFileNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void TryAddDll(string dllPath)
        {
            var name = Path.GetFileName(dllPath);
            if (string.IsNullOrEmpty(name) || !seenFileNames.Add(name) || !File.Exists(dllPath))
            {
                return;
            }
            try
            {
                refs.Add(MetadataReference.CreateFromFile(dllPath));
            }
            catch
            {
                // Skip unreadable metadata assemblies.
            }
        }

        var tpa = (string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES");
        if (!string.IsNullOrWhiteSpace(tpa))
        {
            foreach (var p in tpa.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                var name = Path.GetFileName(p);
                if (name.StartsWith("System.", StringComparison.OrdinalIgnoreCase) ||
                    name.StartsWith("Microsoft.CSharp", StringComparison.OrdinalIgnoreCase) ||
                    name is "netstandard.dll" or "mscorlib.dll")
                {
                    TryAddDll(p);
                }
            }
        }

        // Add installed Microsoft.AspNetCore.App reference/shared assemblies from local SDK packs
        // without spawning any external process so ASP.NET Core / DI / MVC extension receivers bind by symbol.
        // Assembly.Location is empty when the host runs as a single-file bundle. That host cannot be reproduced
        // in-process, so the empty-directory branch is a documented environment-dependent coverage limitation.
        var runtimeDir = Path.GetDirectoryName(typeof(object).Assembly.Location);
        if (!string.IsNullOrEmpty(runtimeDir))
        {
            var packPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var tfm = !string.IsNullOrWhiteSpace(_preferredFramework) ? _preferredFramework : $"net{Environment.Version.Major}.{Environment.Version.Minor}";
            _addDotNetPackResolverPaths(runtimeDir, tfm, packPaths);
            foreach (var dll in packPaths
                .Where(p => p.Contains("AspNetCore", StringComparison.OrdinalIgnoreCase) ||
                            Path.GetFileName(p).StartsWith("Microsoft.Extensions.", StringComparison.OrdinalIgnoreCase))
                .OrderBy(p => p.Contains("packs", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                .ThenBy(p => p, StringComparer.OrdinalIgnoreCase))
            {
                TryAddDll(dll);
            }
        }

        _sharedReferences = refs.ToArray();
        return _sharedReferences;
    }

    private List<string> GetProjectSourceFiles(ConsumerApiProjectNode node)
    {
        if (_projectSourceFilesCache.TryGetValue(node.FullPath, out var cached))
        {
            return cached;
        }

        var files = EnumerateProjectSourceFiles(node.Project)
            .Select(Path.GetFullPath)
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ToList();
        _projectSourceFilesCache[node.FullPath] = files;
        return files;
    }

    private string ReadSourceCached(string fullPath)
    {
        if (_sourceTextCache.TryGetValue(fullPath, out var cached))
        {
            return cached;
        }

        FilesRead.Add(fullPath);
        try
        {
            cached = File.ReadAllText(fullPath);
        }
        catch
        {
            cached = string.Empty;
        }

        _sourceTextCache[fullPath] = cached;
        return cached;
    }

    private SyntaxTree ParseTreeCached(string fullPath)
    {
        if (_syntaxTreeCache.TryGetValue(fullPath, out var cached))
        {
            return cached;
        }

        var text = ReadSourceCached(fullPath);
        FilesParsed.Add(fullPath);
        cached = CSharpSyntaxTree.ParseText(text, path: fullPath);
        _syntaxTreeCache[fullPath] = cached;
        return cached;
    }

    public IReadOnlyList<ProjectInfo> FindCompanionProjects(string importedNamespace)
    {
        if (_companionNamespaceProjects is null)
        {
            var index = new Dictionary<string, List<ProjectInfo>>(StringComparer.Ordinal);
            var documentedProjects = new HashSet<string>(_libraryProjects.Select(p => Path.GetFullPath(p.Path)),
                StringComparer.OrdinalIgnoreCase);
            foreach (var node in GetProjectGraph().Values.OrderBy(n => n.FullPath, StringComparer.OrdinalIgnoreCase))
            {
                if (documentedProjects.Contains(node.FullPath)) { continue; }

                var namespaces = GetProjectSourceFiles(node)
                    .SelectMany(file => ParseTreeCached(file).GetCompilationUnitRoot()
                        .DescendantNodes().OfType<BaseNamespaceDeclarationSyntax>())
                    .Select(ns => string.Join('.', ns.AncestorsAndSelf().OfType<BaseNamespaceDeclarationSyntax>()
                        .Reverse().Select(decl => decl.Name.ToString())))
                    .Distinct(StringComparer.Ordinal);
                foreach (var ns in namespaces)
                {
                    if (!index.TryGetValue(ns, out var projects))
                    {
                        projects = new List<ProjectInfo>();
                        index.Add(ns, projects);
                    }
                    projects.Add(node.Project);
                }
            }
            _companionNamespaceProjects = index;
        }
        return _companionNamespaceProjects.TryGetValue(importedNamespace, out var matches) ? matches : [];
    }

    private static HashSet<string> CollectTransitiveProjects(
        IEnumerable<string> seeds,
        Dictionary<string, ConsumerApiProjectNode> graph,
        Func<ConsumerApiProjectNode, IEnumerable<string>> neighborSelector,
        bool includeSeeds)
    {
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var queue = new Queue<string>();
        foreach (var seed in seeds)
        {
            if (graph.ContainsKey(seed))
            {
                if (includeSeeds) { visited.Add(seed); }
                queue.Enqueue(seed);
            }
        }

        var expanded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (queue.Count > 0)
        {
            var cur = queue.Dequeue();
            if (!expanded.Add(cur) || !graph.TryGetValue(cur, out var node)) { continue; }
            foreach (var next in neighborSelector(node))
            {
                if (graph.ContainsKey(next) && visited.Add(next))
                {
                    queue.Enqueue(next);
                }
            }
        }

        return visited;
    }

    public TargetConsumerApiDiscovery DiscoverForTarget(ApiTargetInfo target)
    {
        if (_targetCache.TryGetValue(target.Uid, out var cached))
        {
            return cached;
        }

        var empty = new TargetConsumerApiDiscovery(target.Uid, target.DisplayName, null, new List<ConsumerApiCandidate>(), null);
        if (target.Kind != ApiTargetKind.Type)
        {
            _targetCache[target.Uid] = empty;
            return empty;
        }

        var graph = GetProjectGraph();
        var targetSimpleName = SimpleNameFromUid(target.Uid);
        if (string.IsNullOrWhiteSpace(targetSimpleName))
        {
            _targetCache[target.Uid] = empty;
            return empty;
        }

        // 1. Locate owning project(s) and declaring source file(s) of the documented type.
        var candidateOwnerPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (_namespaceProjects.TryGetValue(target.Namespace, out var nsProjs))
        {
            foreach (var p in nsProjs.Where(p => !p.IsTest))
            {
                candidateOwnerPaths.Add(Path.GetFullPath(p.Path));
            }
        }

        var declaringFilesByProject = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var declaringTypeNodes = new List<(string ProjectPath, string FilePath, BaseTypeDeclarationSyntax Decl)>();
        foreach (var ownerPath in candidateOwnerPaths.OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
        {
            if (!graph.TryGetValue(ownerPath, out var ownerNode)) { continue; }
            ProjectsInspected.Add(ownerPath);
            foreach (var csFile in GetProjectSourceFiles(ownerNode))
            {
                var text = ReadSourceCached(csFile);
                if (!ContainsIdentifier(text, targetSimpleName)) { continue; }

                var tree = ParseTreeCached(csFile);
                var matchingDecls = FindMatchingTypeDeclarations(tree, target.Uid);
                if (matchingDecls.Count > 0)
                {
                    if (!declaringFilesByProject.TryGetValue(ownerPath, out var list))
                    {
                        list = new List<string>();
                        declaringFilesByProject[ownerPath] = list;
                    }
                    if (!list.Contains(csFile, StringComparer.OrdinalIgnoreCase))
                    {
                        list.Add(csFile);
                    }
                    foreach (var decl in matchingDecls)
                    {
                        declaringTypeNodes.Add((ownerPath, csFile, decl));
                    }
                }
            }
        }

        if (declaringTypeNodes.Count == 0)
        {
            var owningPkgFallback = candidateOwnerPaths
                .Where(graph.ContainsKey)
                .Select(p => graph[p].PackageId)
                .FirstOrDefault();
            var noSourceResult = new TargetConsumerApiDiscovery(target.Uid, target.DisplayName, owningPkgFallback, new List<ConsumerApiCandidate>(), null);
            _targetCache[target.Uid] = noSourceResult;
            return noSourceResult;
        }

        var owningProjectPaths = declaringFilesByProject.Keys.OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList();
        var primaryOwningPackage = graph[owningProjectPaths[0]].PackageId;

        // Skip static extension containers and enums (neither is instantiated/registered as a target object).
        if (declaringTypeNodes.All(x =>
                x.Decl is EnumDeclarationSyntax ||
                (x.Decl is TypeDeclarationSyntax td && td.Modifiers.Any(m => m.IsKind(SyntaxKind.StaticKeyword)))))
        {
            var skipped = new TargetConsumerApiDiscovery(target.Uid, target.DisplayName, primaryOwningPackage, new List<ConsumerApiCandidate>(), null);
            _targetCache[target.Uid] = skipped;
            return skipped;
        }

        // 2. Extract concrete related repo types (interfaces, options, DI service dependencies)
        //    supported by target's own C# source in owning + dependency projects.
        var dependencyProjects = CollectTransitiveProjects(owningProjectPaths, graph, n => n.DirectReferences, includeSeeds: true);
        var relatedTypes = ExtractRelatedRepoTypes(target.Uid, declaringTypeNodes, dependencyProjects, graph);

        // 3. Build scoped candidate project sets:
        //    - Direct relationships: owning project(s) + transitive reverse dependents.
        //    - Related relationships: each related type's owning project + its transitive reverse dependents.
        var directProjectSet = CollectTransitiveProjects(owningProjectPaths, graph, n => n.ReverseReferences, includeSeeds: true);
        var relatedProjectSets = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var rel in relatedTypes)
        {
            relatedProjectSets[rel.Uid] = CollectTransitiveProjects([rel.OwningProjectFullPath], graph, n => n.ReverseReferences, includeSeeds: true);
        }

        // 4. Cheap text pre-filter across scoped candidate projects only (never repository-wide!).
        var treeToProject = new Dictionary<SyntaxTree, ConsumerApiProjectNode>();
        var candidateTrees = new HashSet<SyntaxTree>();
        void IncludeFile(string filePath, ConsumerApiProjectNode node, bool isCandidateFile)
        {
            var tree = ParseTreeCached(filePath);
            treeToProject[tree] = node;
            if (isCandidateFile)
            {
                candidateTrees.Add(tree);
            }
        }

        foreach (var (ownerPath, files) in declaringFilesByProject)
        {
            var ownerNode = graph[ownerPath];
            foreach (var f in files)
            {
                IncludeFile(f, ownerNode, isCandidateFile: true);
            }
        }

        foreach (var rel in relatedTypes)
        {
            var relOwnerNode = graph[rel.OwningProjectFullPath];
            foreach (var f in rel.DeclaringFiles)
            {
                IncludeFile(f, relOwnerNode, isCandidateFile: false);
            }
        }

        // Pre-filter direct candidate files by targetSimpleName.
        foreach (var projPath in directProjectSet.OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
        {
            var node = graph[projPath];
            if (!node.IsPackable && !owningProjectPaths.Contains(projPath, StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }
            ProjectsInspected.Add(projPath);
            foreach (var csFile in GetProjectSourceFiles(node))
            {
                var text = ReadSourceCached(csFile);
                if (ContainsIdentifier(text, targetSimpleName))
                {
                    IncludeFile(csFile, node, isCandidateFile: true);
                }
            }
        }

        // Pre-filter related candidate files by each related type's simple name.
        foreach (var rel in relatedTypes)
        {
            var relProjs = relatedProjectSets[rel.Uid];
            foreach (var projPath in relProjs.OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
            {
                var node = graph[projPath];
                if (!node.IsPackable && !PathsEqual(projPath, rel.OwningProjectFullPath))
                {
                    continue;
                }
                ProjectsInspected.Add(projPath);
                foreach (var csFile in GetProjectSourceFiles(node))
                {
                    var text = ReadSourceCached(csFile);
                    if (ContainsIdentifier(text, rel.SimpleName))
                    {
                        IncludeFile(csFile, node, isCandidateFile: true);
                    }
                }
            }
        }

        // 5. Build a lightweight Roslyn CSharpCompilation over ONLY the pre-filtered trees + shared framework refs.
        var compilation = CSharpCompilation.Create(
            "DocfxConsumerApi",
            treeToProject.Keys,
            GetSharedMetadataReferences(),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        var targetSymbol = FindNamedTypeByCanonicalUid(compilation, target.Uid);
        if (targetSymbol is null)
        {
            var unresolved = new TargetConsumerApiDiscovery(target.Uid, target.DisplayName, primaryOwningPackage, new List<ConsumerApiCandidate>(), compilation);
            _targetCache[target.Uid] = unresolved;
            return unresolved;
        }

        var relatedSymbols = new List<(RelatedTargetDescriptor Descriptor, INamedTypeSymbol Symbol)>();
        foreach (var rel in relatedTypes)
        {
            var relSym = FindNamedTypeByCanonicalUid(compilation, rel.Uid);
            if (relSym is not null && !SymbolEqualityComparer.Default.Equals(relSym.OriginalDefinition, targetSymbol.OriginalDefinition))
            {
                relatedSymbols.Add((rel, relSym));
            }
        }

        // 6. Inspect candidate methods in two passes (direct source evidence + intra-compilation delegation).
        var allAnalyzedMethods = new List<(MethodDeclarationSyntax Syntax, IMethodSymbol Symbol, SemanticModel Model, ConsumerApiProjectNode Project, SyntaxTree Tree)>();
        foreach (var tree in candidateTrees.OrderBy(t => t.FilePath, StringComparer.OrdinalIgnoreCase))
        {
            // candidateTrees is a set, so each tree gets exactly one semantic model.
            var model = compilation.GetSemanticModel(tree);
            var projNode = treeToProject[tree];
            foreach (var methodSyntax in tree.GetCompilationUnitRoot().DescendantNodes().OfType<MethodDeclarationSyntax>())
            {
                if (methodSyntax.Body is null && methodSyntax.ExpressionBody is null)
                {
                    continue;
                }
                if (model.GetDeclaredSymbol(methodSyntax) is IMethodSymbol methodSymbol &&
                    methodSymbol.MethodKind == MethodKind.Ordinary)
                {
                    allAnalyzedMethods.Add((methodSyntax, methodSymbol, model, projNode, tree));
                }
            }
        }

        var directHits = ComputeMethodHitsForSymbol(allAnalyzedMethods, targetSymbol, directProjectSet);
        var relatedHitsByUid = new Dictionary<string, Dictionary<string, MethodRelationshipHit>>(StringComparer.Ordinal);
        foreach (var (desc, sym) in relatedSymbols)
        {
            relatedHitsByUid[desc.Uid] = ComputeMethodHitsForSymbol(allAnalyzedMethods, sym, relatedProjectSets[desc.Uid]);
        }

        var candidatesByIdentity = new Dictionary<string, ConsumerApiCandidate>(StringComparer.Ordinal);
        foreach (var (methodSyntax, methodSymbol, _, projNode, tree) in allAnalyzedMethods)
        {
            if (!IsPubliclyAccessibleMethod(methodSymbol))
            {
                continue;
            }

            // Skip methods declared on the target itself or on a related target itself.
            var containingOrig = methodSymbol.ContainingType?.OriginalDefinition;
            if (containingOrig is null || SymbolEqualityComparer.Default.Equals(containingOrig, targetSymbol.OriginalDefinition))
            {
                continue;
            }

            var methodIdentity = CanonicalMethodIdentity(methodSymbol);
            var line = tree.GetLineSpan(methodSyntax.Identifier.Span).StartLinePosition.Line + 1;
            var sourceLoc = $"{NormalizeDocfxPath(Rel(_repoRoot, tree.FilePath))}:{line}";

            if (directProjectSet.Contains(projNode.FullPath) && directHits.TryGetValue(methodIdentity, out var directHit))
            {
                candidatesByIdentity[methodIdentity] = BuildCandidateRecord(
                    methodSymbol, methodIdentity, projNode, sourceLoc,
                    relationshipScope: "direct",
                    relationshipKind: directHit.Kind,
                    indirectUsageEligible: true,
                    relatedSymbol: null,
                    evidence: directHit.Evidence);
                continue;
            }

            // Check related symbols (only if not already a direct candidate).
            if (candidatesByIdentity.ContainsKey(methodIdentity))
            {
                continue;
            }

            MethodRelationshipHit? bestRelatedHit = null;
            RelatedTargetDescriptor? bestRelatedDesc = null;
            var extraEvidence = new List<string>();
            foreach (var (desc, relSym) in relatedSymbols)
            {
                if (SymbolEqualityComparer.Default.Equals(containingOrig, relSym.OriginalDefinition))
                {
                    continue;
                }
                if (!relatedProjectSets[desc.Uid].Contains(projNode.FullPath))
                {
                    continue;
                }
                if (relatedHitsByUid[desc.Uid].TryGetValue(methodIdentity, out var relHit))
                {
                    if (bestRelatedHit is null || relHit.Priority < bestRelatedHit.Priority)
                    {
                        bestRelatedHit = relHit;
                        bestRelatedDesc = desc;
                    }
                    extraEvidence.Add($"{relHit.Evidence} ({desc.Role}: {desc.SimpleName})");
                }
            }

            if (bestRelatedHit is not null && bestRelatedDesc is not null)
            {
                var combinedEvidence = string.Join("; ", extraEvidence.Distinct(StringComparer.Ordinal));
                candidatesByIdentity[methodIdentity] = BuildCandidateRecord(
                    methodSymbol, methodIdentity, projNode, sourceLoc,
                    relationshipScope: "related",
                    relationshipKind: bestRelatedHit.Kind,
                    indirectUsageEligible: false,
                    relatedSymbol: bestRelatedDesc.Uid,
                    evidence: combinedEvidence);
            }
        }

        var orderedCandidates = candidatesByIdentity.Values
            .OrderBy(c => c.RelationshipScope == "direct" ? 0 : 1)
            .ThenBy(c => c.OwningPackage, StringComparer.OrdinalIgnoreCase)
            .ThenBy(c => c.MethodIdentity, StringComparer.Ordinal)
            .ToList();

        var discoveryResult = new TargetConsumerApiDiscovery(
            target.Uid,
            target.DisplayName,
            primaryOwningPackage,
            orderedCandidates,
            compilation);
        _targetCache[target.Uid] = discoveryResult;
        return discoveryResult;
    }

    private List<RelatedTargetDescriptor> ExtractRelatedRepoTypes(
        string targetUid,
        List<(string ProjectPath, string FilePath, BaseTypeDeclarationSyntax Decl)> declaringTypeNodes,
        HashSet<string> dependencyProjects,
        Dictionary<string, ConsumerApiProjectNode> graph)
    {
        var candidateNames = new Dictionary<string, string>(StringComparer.Ordinal);
        void AddCandidateName(string? name, string role)
        {
            if (string.IsNullOrWhiteSpace(name)) { return; }
            var simple = ExtractSimpleTypeName(name);
            if (string.IsNullOrWhiteSpace(simple) || IsCommonFrameworkOrPrimitiveName(simple)) { return; }
            if (!candidateNames.ContainsKey(simple))
            {
                candidateNames[simple] = role;
            }
        }

        void ExtractFromTypeSyntax(TypeSyntax? typeSyntax, string defaultRole, bool unwrapWrappers)
        {
            if (typeSyntax is null) { return; }
            switch (typeSyntax)
            {
                case NullableTypeSyntax nt:
                    ExtractFromTypeSyntax(nt.ElementType, defaultRole, unwrapWrappers);
                    break;
                case ArrayTypeSyntax at:
                    ExtractFromTypeSyntax(at.ElementType, defaultRole, unwrapWrappers);
                    break;
                case GenericNameSyntax gn:
                    var gName = gn.Identifier.ValueText;
                    if (gName is "ILogger" or "ILoggerFactory")
                    {
                        return;
                    }
                    if (unwrapWrappers && DocfxConsumerApiDiscovery.WrapperTypeNames.Contains(gName))
                    {
                        var innerRole = gName.StartsWith("IOptions", StringComparison.Ordinal) || gName == "Action"
                            ? "options"
                            : defaultRole;
                        foreach (var arg in gn.TypeArgumentList.Arguments)
                        {
                            ExtractFromTypeSyntax(arg, innerRole, unwrapWrappers: true);
                        }
                    }
                    else if (defaultRole == "base-type")
                    {
                        // For generic base classes like ConfigurableActionFilter<ServerTimingOptions>,
                        // extract the concrete options/model type argument rather than the generic base class.
                        foreach (var arg in gn.TypeArgumentList.Arguments)
                        {
                            ExtractFromTypeSyntax(arg, "options", unwrapWrappers: true);
                        }
                    }
                    else
                    {
                        AddCandidateName(gName, defaultRole);
                    }
                    break;
                case QualifiedNameSyntax qn:
                    ExtractFromTypeSyntax(qn.Right, defaultRole, unwrapWrappers);
                    break;
                case AliasQualifiedNameSyntax aqn:
                    ExtractFromTypeSyntax(aqn.Name, defaultRole, unwrapWrappers);
                    break;
                case IdentifierNameSyntax id:
                    AddCandidateName(id.Identifier.ValueText, defaultRole);
                    break;
            }
        }

        foreach (var (_, _, decl) in declaringTypeNodes)
        {
            if (decl.BaseList is not null)
            {
                foreach (var bt in decl.BaseList.Types)
                {
                    ExtractFromTypeSyntax(bt.Type, "base-type", unwrapWrappers: false);
                }
            }

            if (decl is TypeDeclarationSyntax td)
            {
                if (td.ParameterList is not null)
                {
                    foreach (var p in td.ParameterList.Parameters)
                    {
                        ExtractFromTypeSyntax(p.Type, "ctor-dependency", unwrapWrappers: true);
                    }
                }

                foreach (var ctor in td.Members.OfType<ConstructorDeclarationSyntax>())
                {
                    if (!ctor.Modifiers.Any(m => m.IsKind(SyntaxKind.PublicKeyword))) { continue; }
                    foreach (var p in ctor.ParameterList.Parameters)
                    {
                        ExtractFromTypeSyntax(p.Type, "ctor-dependency", unwrapWrappers: true);
                    }
                }

                foreach (var inv in td.DescendantNodes().OfType<InvocationExpressionSyntax>())
                {
                    GenericNameSyntax? genericName = inv.Expression switch
                    {
                        MemberAccessExpressionSyntax ma when ma.Name is GenericNameSyntax g => g,
                        GenericNameSyntax g => g,
                        _ => null
                    };
                    if (genericName is null ||
                        !DocfxConsumerApiDiscovery.ServiceResolutionMethodNames.Contains(genericName.Identifier.ValueText, StringComparer.Ordinal) ||
                        genericName.TypeArgumentList.Arguments.Count != 1)
                    {
                        continue;
                    }

                    ExtractFromTypeSyntax(genericName.TypeArgumentList.Arguments[0], "service-dependency", unwrapWrappers: true);
                }
            }
        }

        if (candidateNames.Count == 0)
        {
            return new List<RelatedTargetDescriptor>();
        }

        // Locate candidate related declarations ONLY inside owning + dependency projects.
        var trees = new List<SyntaxTree>();
        var fileToProject = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (_, filePath, _) in declaringTypeNodes)
        {
            var t = ParseTreeCached(filePath);
            if (!trees.Contains(t)) { trees.Add(t); }
        }

        foreach (var projPath in dependencyProjects.OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
        {
            var node = graph[projPath];
            ProjectsInspected.Add(projPath);
            foreach (var csFile in GetProjectSourceFiles(node))
            {
                var text = ReadSourceCached(csFile);
                if (!candidateNames.Keys.Any(n => ContainsIdentifier(text, n)))
                {
                    continue;
                }

                var tree = ParseTreeCached(csFile);
                if (!trees.Contains(tree)) { trees.Add(tree); }
                fileToProject[csFile] = projPath;
            }
        }

        var miniComp = CSharpCompilation.Create(
            "DocfxRelatedTypeResolver",
            trees,
            GetSharedMetadataReferences(),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        var targetSym = FindNamedTypeByCanonicalUid(miniComp, targetUid);
        if (targetSym is null)
        {
            return new List<RelatedTargetDescriptor>();
        }

        var discovered = new Dictionary<string, RelatedTargetDescriptor>(StringComparer.Ordinal);
        void TryRegisterSymbol(ITypeSymbol? sym, string role)
        {
            if (sym is not INamedTypeSymbol named || named.TypeKind == TypeKind.Error)
            {
                return;
            }

            var orig = named.OriginalDefinition;
            if (orig.DeclaredAccessibility != Accessibility.Public)
            {
                return;
            }

            var uid = CanonicalTypeUid(orig);
            if (string.Equals(uid, targetUid, StringComparison.Ordinal))
            {
                return;
            }

            var declFiles = orig.DeclaringSyntaxReferences
                .Select(r => r.SyntaxTree.FilePath)
                .Where(p => !string.IsNullOrEmpty(p) && fileToProject.ContainsKey(p))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (declFiles.Count == 0)
            {
                return;
            }

            // Filter roles so we only pull high-signal interfaces, options/config types, or DI dependencies.
            var isInterface = orig.TypeKind == TypeKind.Interface;
            var isOptionsNamed = orig.Name.EndsWith("Options", StringComparison.Ordinal) ||
                                 orig.Name.EndsWith("Settings", StringComparison.Ordinal) ||
                                 orig.Name.EndsWith("Configuration", StringComparison.Ordinal) ||
                                 orig.Name.EndsWith("Config", StringComparison.Ordinal);
            var keep = role switch
            {
                "base-type" => isInterface,
                "options" => true,
                "service-dependency" => true,
                "ctor-dependency" => isInterface || isOptionsNamed,
                _ => false
            };
            if (!keep)
            {
                return;
            }

            var ownerProj = fileToProject[declFiles[0]];
            if (!discovered.ContainsKey(uid))
            {
                discovered[uid] = new RelatedTargetDescriptor(uid, orig.Name, role, ownerProj, declFiles);
            }
        }

        // Re-inspect target declarations semantically so symbol identity (not just simple name!) governs related types.
        foreach (var (_, filePath, decl) in declaringTypeNodes)
        {
            var tree = ParseTreeCached(filePath);
            var model = miniComp.GetSemanticModel(tree);

            if (decl.BaseList is not null)
            {
                foreach (var bt in decl.BaseList.Types)
                {
                    var btSym = model.GetTypeInfo(bt.Type).Type as INamedTypeSymbol;
                    if (btSym is not null)
                    {
                        if (btSym.TypeKind == TypeKind.Interface)
                        {
                            TryRegisterSymbol(btSym, "base-type");
                        }
                        if (btSym.IsGenericType)
                        {
                            foreach (var ta in btSym.TypeArguments)
                            {
                                TryRegisterSymbol(ta, "options");
                            }
                        }
                    }
                }
            }

            if (decl is TypeDeclarationSyntax td)
            {
                void InspectParamType(TypeSyntax? ts)
                {
                    if (ts is null) { return; }
                    var pType = model.GetTypeInfo(ts).Type as INamedTypeSymbol;
                    if (pType is null) { return; }
                    if (pType.Name is "ILogger" or "ILoggerFactory") { return; }
                    if (DocfxConsumerApiDiscovery.WrapperTypeNames.Contains(pType.Name) && pType.IsGenericType)
                    {
                        var role = pType.Name.StartsWith("IOptions", StringComparison.Ordinal) || pType.Name == "Action"
                            ? "options"
                            : "ctor-dependency";
                        foreach (var ta in pType.TypeArguments)
                        {
                            TryRegisterSymbol(ta, role);
                        }
                    }
                    else
                    {
                        TryRegisterSymbol(pType, "ctor-dependency");
                    }
                }

                if (td.ParameterList is not null)
                {
                    foreach (var p in td.ParameterList.Parameters) { InspectParamType(p.Type); }
                }
                foreach (var ctor in td.Members.OfType<ConstructorDeclarationSyntax>()
                             .Where(c => c.Modifiers.Any(m => m.IsKind(SyntaxKind.PublicKeyword))))
                {
                    foreach (var p in ctor.ParameterList.Parameters) { InspectParamType(p.Type); }
                }

                foreach (var inv in td.DescendantNodes().OfType<InvocationExpressionSyntax>())
                {
                    GenericNameSyntax? genericName = inv.Expression switch
                    {
                        MemberAccessExpressionSyntax ma when ma.Name is GenericNameSyntax g => g,
                        GenericNameSyntax g => g,
                        _ => null
                    };
                    if (genericName is null ||
                        !DocfxConsumerApiDiscovery.ServiceResolutionMethodNames.Contains(genericName.Identifier.ValueText, StringComparer.Ordinal) ||
                        genericName.TypeArgumentList.Arguments.Count != 1)
                    {
                        continue;
                    }

                    var argType = model.GetTypeInfo(genericName.TypeArgumentList.Arguments[0]).Type as INamedTypeSymbol;
                    if (argType is null || argType.Name is "ILogger" or "ILoggerFactory") { continue; }
                    if (DocfxConsumerApiDiscovery.WrapperTypeNames.Contains(argType.Name) && argType.IsGenericType)
                    {
                        foreach (var ta in argType.TypeArguments)
                        {
                            TryRegisterSymbol(ta, argType.Name.StartsWith("IOptions", StringComparison.Ordinal) ? "options" : "service-dependency");
                        }
                    }
                    else
                    {
                        TryRegisterSymbol(argType, "service-dependency");
                    }
                }
            }
        }

        return discovered.Values.OrderBy(r => r.Uid, StringComparer.Ordinal).ToList();
    }
}
