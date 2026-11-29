using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using static DocfxApiNaming;
using static DocfxBehavioralEvidence;
using static DocfxConfigLayout;
using static DocfxConsumerApiInvocationAnalyzer;
using static DocfxConsumerApiSymbols;
using static DocfxMarkdownParser;

internal sealed record BehavioralInventoryItem(
    string ExampleId,
    string Uid,
    string File,
    int FenceOrdinal,
    int StartLine,
    bool ChangedPriority,
    string SourceSha256,
    string ClaimSha256,
    string DependencySha256,
    string RecipeSha256,
    string ExecutionTopology,
    bool ExecutionApplicable,
    List<string> ApplicableTransports,
    List<ConsumerApiCandidateReport> ConsumerApiCandidates,
    string? ConsumerApiCandidatesSha256,
    HashSet<string> InvokedConsumerApiIdentities);

internal sealed class BehavioralInventoryInputs
{
    public required string RepoRoot { get; init; }
    public required string DocfxWorkspace { get; init; }
    public required IReadOnlyList<string> MarkdownFiles { get; init; }
    public required Func<string, string> ReadMarkdown { get; init; }
    public required IReadOnlyDictionary<string, IReadOnlyList<string>> NamespaceProjectPaths { get; init; }
    public required IReadOnlyList<string> LibraryProjectPaths { get; init; }
    public required IReadOnlySet<string> SelectedOverwritePaths { get; init; }
    public required IReadOnlySet<string> DirtyFiles { get; init; }
    public required bool ScopeRestricted { get; init; }
    public required bool HasUidScope { get; init; }
    public required Func<string, string, string?, bool> IncludesExample { get; init; }
    public required Func<string, bool> IncludesNamespace { get; init; }
    public required IReadOnlySet<string> SelectedProjectPaths { get; init; }
    public Func<string, bool>? ShouldIncludeFile { get; init; }
    public required Func<SampleFence, (string Project, string Source)?> ResolveSampleContext { get; init; }
    public required Func<string, IEnumerable<string>> ResolveProjectInputs { get; init; }
    public ApiModel? ApiModel { get; init; }
    public ConsumerApiDiscoverySession? ConsumerApiSession { get; init; }
}

internal static class DocfxBehavioralInventory
{
    public static List<BehavioralInventoryItem> Build(BehavioralInventoryInputs inputs)
    {
        var settingsByExampleId = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        var settingsByUidAndHash = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        var settingsBySoleUid = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        var settingsDocs = new List<JsonDocument>();

        var manifestByExampleId = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        JsonDocument? manifestDoc = null;

        try
        {
            LoadRunActionSettings(inputs.DocfxWorkspace, settingsDocs, settingsByExampleId, settingsByUidAndHash, settingsBySoleUid);
            manifestDoc = LoadRunActionManifest(inputs.DocfxWorkspace, manifestByExampleId);

            var fileContentHashCache = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var projectClosureHashCache = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var typeTargetsByUid = new Dictionary<string, ApiTargetInfo>(StringComparer.Ordinal);
            if (inputs.ConsumerApiSession is not null && inputs.ApiModel is not null)
            {
                foreach (var target in inputs.ApiModel.RequiredExampleTargets.Where(t => t.Kind == ApiTargetKind.Type))
                {
                    typeTargetsByUid.TryAdd(target.Uid, target);
                }
            }

            var items = new List<BehavioralInventoryItem>();
            var orderedFiles = inputs.MarkdownFiles
                .OrderBy(f => Rel(inputs.RepoRoot, f), StringComparer.OrdinalIgnoreCase)
                .ToList();

            foreach (var file in orderedFiles)
            {
                if (!inputs.HasUidScope && inputs.ShouldIncludeFile is not null && !inputs.ShouldIncludeFile(file))
                {
                    continue;
                }

                var relFile = NormalizeDocfxPath(Rel(inputs.RepoRoot, file));
                var text = inputs.ReadMarkdown(file);
                var sections = ExtractOverwriteSections(file, text);
                var fences = ExtractFences(file, text);
                if (fences.Count == 0)
                {
                    continue;
                }

                var seenByUid = new Dictionary<string, int>(StringComparer.Ordinal);
                var isDirtyFile = inputs.DirtyFiles.Contains(Path.GetFullPath(file));

                foreach (var sample in fences)
                {
                    var ownerUid = ResolveOwnerUid(sections, sample);
                    var uidKey = ownerUid ?? relFile;
                    seenByUid.TryGetValue(uidKey, out var ordinal);
                    ordinal++;
                    seenByUid[uidKey] = ordinal;
                    var exampleId = $"{uidKey}#{ordinal}";

                    var ns = LongestNamespacePrefix(ownerUid ?? Path.GetFileNameWithoutExtension(file), inputs.NamespaceProjectPaths.Keys);
                    var ownerProjectPaths = ns is not null && inputs.NamespaceProjectPaths.TryGetValue(ns, out var nsProjs)
                        ? nsProjs
                        : inputs.LibraryProjectPaths;

                    if (inputs.ScopeRestricted)
                    {
                        if (inputs.HasUidScope)
                        {
                            if (!inputs.IncludesExample(uidKey, exampleId, ns))
                            {
                                continue;
                            }
                        }
                        else
                        {
                            var inSelectedNs = ns is not null && inputs.IncludesNamespace(ns);
                            var inSelectedOverwrite = inputs.SelectedOverwritePaths.Contains(relFile);
                            var inSelectedProject = ownerProjectPaths.Any(p => inputs.SelectedProjectPaths.Contains(Path.GetFullPath(p)));
                            if (!inSelectedNs && !inSelectedOverwrite && !inSelectedProject)
                            {
                                continue;
                            }
                        }
                    }

                    var context = inputs.ResolveSampleContext(sample);
                    var code = context is null ? sample.Code : string.Join("\n", sample.Code.Split('\n').Skip(2));
                    var normalizedCode = code.Replace("\r\n", "\n").TrimEnd('\r', '\n');
                    var sourceSha256 = ComputeSha256Hex(normalizedCode);

                    var sectionBody = ResolveSectionBodyForFence(sections, sample, text);
                    var claimSha256 = ComputeClaimSha256(sectionBody);

                    JsonElement? settingsEntry = null;
                    if (settingsByExampleId.TryGetValue(exampleId, out var byExId))
                    {
                        settingsEntry = byExId;
                    }
                    else if (settingsByUidAndHash.TryGetValue($"{uidKey}|{sourceSha256}", out var byUidHash))
                    {
                        settingsEntry = byUidHash;
                    }
                    else if (ordinal == 1 && settingsBySoleUid.TryGetValue(uidKey, out var bySole))
                    {
                        settingsEntry = bySole;
                    }

                    JsonElement? manifestEntry = manifestByExampleId.TryGetValue(exampleId, out var mEntry) ? mEntry : null;

                    var tree = CSharpSyntaxTree.ParseText(code);
                    var syntax = tree.GetCompilationUnitRoot();
                    var isStandaloneSyntax = !tree.GetDiagnostics().Any(d => d.Severity == DiagnosticSeverity.Error) &&
                        (syntax.Members.OfType<GlobalStatementSyntax>().Any() ||
                         syntax.DescendantNodes().OfType<MethodDeclarationSyntax>().Any(m => m.Identifier.ValueText == "Main"));
                    var isTestSyntax = syntax.DescendantNodes().OfType<AttributeSyntax>().Any(a =>
                        a.Name.GetLastToken().ValueText is "Fact" or "Theory" or "FactAttribute" or "TheoryAttribute");

                    var (topology, executionApplicable, applicableTransports) = ClassifyBehavioralTopology(
                        settingsEntry, manifestEntry, context is not null, isStandaloneSyntax, isTestSyntax);

                    var depBuilder = new StringBuilder();
                    foreach (var projPath in ownerProjectPaths.OrderBy(p => Rel(inputs.RepoRoot, p), StringComparer.OrdinalIgnoreCase))
                    {
                        depBuilder.Append("proj-closure:").Append(NormalizeDocfxPath(Rel(inputs.RepoRoot, projPath)))
                            .Append('=').Append(HashProjectClosure(inputs.RepoRoot, projPath, inputs.ResolveProjectInputs, fileContentHashCache, projectClosureHashCache)).Append('\n');
                    }

                    if (context is { } ctx)
                    {
                        depBuilder.Append("ctx-proj-closure:").Append(NormalizeDocfxPath(Rel(inputs.RepoRoot, ctx.Project)))
                            .Append('=').Append(HashProjectClosure(inputs.RepoRoot, ctx.Project, inputs.ResolveProjectInputs, fileContentHashCache, projectClosureHashCache)).Append('\n');
                        depBuilder.Append("ctx-src:").Append(NormalizeDocfxPath(Rel(inputs.RepoRoot, ctx.Source)))
                            .Append('=').Append(HashFileIfExists(ctx.Source, fileContentHashCache)).Append('\n');
                    }

                    AppendRecipeDependencyFingerprint(depBuilder, settingsEntry, manifestEntry);
                    var dependencySha256 = ComputeSha256Hex(depBuilder.ToString());
                    var recipeSha256 = ComputeRecipeSha256(topology, applicableTransports, settingsEntry, manifestEntry);

                    var discoveredCandidates = new List<ConsumerApiCandidateReport>();
                    string? candidatesSha256 = null;
                    var invokedCandidateIds = new HashSet<string>(StringComparer.Ordinal);
                    if (inputs.ConsumerApiSession is not null)
                    {
                        if (!typeTargetsByUid.TryGetValue(uidKey, out var typeTarget) &&
                            ownerUid is not null &&
                            !string.IsNullOrWhiteSpace(ns) &&
                            !string.Equals(uidKey, ns, StringComparison.Ordinal))
                        {
                            typeTarget = new ApiTargetInfo(uidKey, ns, ApiTargetKind.Type, SimpleNameFromUid(uidKey));
                        }

                        if (typeTarget is not null)
                        {
                            var discovery = inputs.ConsumerApiSession.DiscoverForTarget(typeTarget);
                            if (discovery.Candidates.Count > 0)
                            {
                                discoveredCandidates = discovery.Candidates.Select(c => c.ToReport()).ToList();
                                candidatesSha256 = ComputeConsumerApiCandidatesSha256(discovery.Candidates);
                                invokedCandidateIds = MatchInvokedConsumerApiCandidates(discovery, [code], directEligibleOnly: false);
                            }
                        }
                    }

                    items.Add(new BehavioralInventoryItem(
                        ExampleId: exampleId,
                        Uid: uidKey,
                        File: relFile,
                        FenceOrdinal: ordinal,
                        StartLine: sample.StartLine,
                        ChangedPriority: isDirtyFile,
                        SourceSha256: sourceSha256,
                        ClaimSha256: claimSha256,
                        DependencySha256: dependencySha256,
                        RecipeSha256: recipeSha256,
                        ExecutionTopology: topology,
                        ExecutionApplicable: executionApplicable,
                        ApplicableTransports: applicableTransports,
                        ConsumerApiCandidates: discoveredCandidates,
                        ConsumerApiCandidatesSha256: candidatesSha256,
                        InvokedConsumerApiIdentities: invokedCandidateIds));
                }
            }

            return items
                .OrderBy(i => i.ChangedPriority ? 0 : 1)
                .ThenBy(i => i.File, StringComparer.OrdinalIgnoreCase)
                .ThenBy(i => i.StartLine)
                .ThenBy(i => i.ExampleId, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        finally
        {
            foreach (var doc in settingsDocs)
            {
                doc.Dispose();
            }

            manifestDoc?.Dispose();
        }
    }

    private static void LoadRunActionSettings(
        string docfxWorkspace,
        List<JsonDocument> settingsDocs,
        Dictionary<string, JsonElement> settingsByExampleId,
        Dictionary<string, JsonElement> settingsByUidAndHash,
        Dictionary<string, JsonElement> settingsBySoleUid)
    {
        var settingsPath = Path.Combine(docfxWorkspace, "run-actions.settings.json");
        if (!File.Exists(settingsPath))
        {
            return;
        }

        try
        {
            var doc = JsonDocument.Parse(File.ReadAllText(settingsPath), new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip
            });
            settingsDocs.Add(doc);
            if (!doc.RootElement.TryGetProperty("examples", out var examplesEl) || examplesEl.ValueKind != JsonValueKind.Array)
            {
                return;
            }

            var byUidList = new Dictionary<string, List<JsonElement>>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in examplesEl.EnumerateArray())
            {
                var exId = ReadJsonString(item, "exampleId");
                if (!string.IsNullOrWhiteSpace(exId))
                {
                    settingsByExampleId.TryAdd(exId.Trim(), item);
                }

                var uid = ReadJsonString(item, "uid");
                var sha = ReadJsonString(item, "sourceSha256");
                if (!string.IsNullOrWhiteSpace(uid) && !string.IsNullOrWhiteSpace(sha))
                {
                    settingsByUidAndHash.TryAdd($"{uid.Trim()}|{sha.Trim().ToUpperInvariant()}", item);
                }

                if (!string.IsNullOrWhiteSpace(uid))
                {
                    if (!byUidList.TryGetValue(uid.Trim(), out var list))
                    {
                        list = new List<JsonElement>();
                        byUidList[uid.Trim()] = list;
                    }

                    list.Add(item);
                }
            }

            foreach (var kv in byUidList)
            {
                if (kv.Value.Count == 1)
                {
                    settingsBySoleUid[kv.Key] = kv.Value[0];
                }
            }
        }
        catch
        {
            // Invalid settings file is handled by run-actions tooling; fall back to no recipes.
        }
    }

    private static JsonDocument? LoadRunActionManifest(
        string docfxWorkspace,
        Dictionary<string, JsonElement> manifestByExampleId)
    {
        var manifestPath = Path.Combine(docfxWorkspace, "run-actions.manifest.json");
        if (!File.Exists(manifestPath))
        {
            return null;
        }

        try
        {
            var manifestDoc = JsonDocument.Parse(File.ReadAllText(manifestPath), new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip
            });
            if (manifestDoc.RootElement.TryGetProperty("examples", out var examplesEl) && examplesEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in examplesEl.EnumerateArray())
                {
                    var exId = ReadJsonString(item, "exampleId");
                    if (!string.IsNullOrWhiteSpace(exId))
                    {
                        manifestByExampleId.TryAdd(exId.Trim(), item);
                    }
                }
            }

            return manifestDoc;
        }
        catch
        {
            // Ignore unreadable manifest.
            return null;
        }
    }

    internal static string HashFileIfExists(string path, Dictionary<string, string> cache)
    {
        var full = Path.GetFullPath(path);
        if (cache.TryGetValue(full, out var cached))
        {
            return cached;
        }

        string hash;
        if (!File.Exists(full))
        {
            hash = "MISSING";
        }
        else
        {
            try
            {
                var text = File.ReadAllText(full).Replace("\r\n", "\n").Replace("\r", "\n");
                hash = ComputeSha256Hex(text);
            }
            catch
            {
                hash = "UNREADABLE";
            }
        }

        cache[full] = hash;
        return hash;
    }

    internal static string HashProjectClosure(
        string repoRoot,
        string projectPath,
        Func<string, IEnumerable<string>> resolveProjectInputs,
        Dictionary<string, string> fileContentHashCache,
        Dictionary<string, string> projectClosureHashCache,
        HashSet<string>? visiting = null)
    {
        var fullProject = Path.GetFullPath(projectPath);
        if (projectClosureHashCache.TryGetValue(fullProject, out var cachedClosure))
        {
            return cachedClosure;
        }

        visiting ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!visiting.Add(fullProject))
        {
            return "CYCLE";
        }

        try
        {
            var closureBuilder = new StringBuilder();
            closureBuilder.Append("csproj:").Append(NormalizeDocfxPath(Rel(repoRoot, fullProject)))
                .Append('=').Append(HashFileIfExists(fullProject, fileContentHashCache)).Append('\n');

            foreach (var inputRel in resolveProjectInputs(fullProject).OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
            {
                var inputFull = Path.GetFullPath(inputRel, repoRoot);
                closureBuilder.Append("input:").Append(NormalizeDocfxPath(inputRel))
                    .Append('=').Append(HashFileIfExists(inputFull, fileContentHashCache)).Append('\n');
            }

            var projDir = Path.GetDirectoryName(fullProject);
            if (!string.IsNullOrEmpty(projDir) && Directory.Exists(projDir))
            {
                foreach (var csFile in EnumerateFiles(projDir, "*.cs")
                             .OrderBy(p => NormalizeDocfxPath(Rel(repoRoot, p)), StringComparer.OrdinalIgnoreCase))
                {
                    closureBuilder.Append("src:").Append(NormalizeDocfxPath(Rel(repoRoot, csFile)))
                        .Append('=').Append(HashFileIfExists(csFile, fileContentHashCache)).Append('\n');
                }
            }

            if (File.Exists(fullProject) && !string.IsNullOrEmpty(projDir))
            {
                var referencedProjects = new List<string>();
                try
                {
                    var projXml = XDocument.Load(fullProject);
                    foreach (var el in projXml.Descendants())
                    {
                        if (el.Name.LocalName != "ProjectReference")
                        {
                            continue;
                        }

                        var include = el.Attribute("Include")?.Value.Trim();
                        if (string.IsNullOrWhiteSpace(include))
                        {
                            continue;
                        }

                        var refFull = Path.GetFullPath(include.Replace('\\', Path.DirectorySeparatorChar), projDir);
                        referencedProjects.Add(refFull);
                    }
                }
                catch
                {
                    // Ignore malformed project XML; the .csproj hash above still tracks changes.
                }

                foreach (var refProj in referencedProjects
                             .Distinct(StringComparer.OrdinalIgnoreCase)
                             .OrderBy(p => NormalizeDocfxPath(Rel(repoRoot, p)), StringComparer.OrdinalIgnoreCase))
                {
                    closureBuilder.Append("pref:").Append(NormalizeDocfxPath(Rel(repoRoot, refProj)))
                        .Append('=').Append(HashProjectClosure(repoRoot, refProj, resolveProjectInputs, fileContentHashCache, projectClosureHashCache, visiting)).Append('\n');
                }
            }

            var closureHash = ComputeSha256Hex(closureBuilder.ToString());
            projectClosureHashCache[fullProject] = closureHash;
            return closureHash;
        }
        finally
        {
            visiting.Remove(fullProject);
        }
    }

    private static string? ResolveOwnerUid(List<OverwriteSection> sections, SampleFence sample)
    {
        var owner = sections.FirstOrDefault(section =>
                        sample.StartLine >= section.BodyStartLine &&
                        sample.StartLine <= section.BodyEndLine) ??
                    sections.FirstOrDefault();
        return owner?.Uid;
    }

    private static string? LongestNamespacePrefix(string uid, IEnumerable<string> namespaces)
    {
        string? best = null;
        foreach (var ns in namespaces)
        {
            if (string.Equals(uid, ns, StringComparison.Ordinal) ||
                uid.StartsWith(ns + ".", StringComparison.Ordinal))
            {
                if (best is null || ns.Length > best.Length)
                {
                    best = ns;
                }
            }
        }

        return best;
    }
}
