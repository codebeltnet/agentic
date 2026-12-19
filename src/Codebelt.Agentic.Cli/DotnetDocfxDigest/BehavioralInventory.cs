using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxApiNaming;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxBehavioralEvidence;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxConfigLayout;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxConsumerApiInvocationAnalyzer;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxConsumerApiSymbols;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxMarkdownParser;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxProjectInputs;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxValidationWorkspaces;

namespace Codebelt.Agentic.Cli.DotnetDocfxDigest;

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
    HashSet<string> InvokedConsumerApiIdentities)
{
    public IReadOnlyList<string> OwnerProjects { get; init; } = [];
    public string? BoundRunActionId { get; init; }
    public bool HasOwnerUid { get; init; } = true;
    public string? Namespace { get; init; }
    public string Code { get; init; } = string.Empty;

    // False while consumer API discovery is deferred. Candidate freshness is unknown then, so it is
    // neither confirmed nor rejected until EvaluateConsumerApiCandidates runs for the item.
    public bool CandidatesEvaluated { get; init; } = true;
}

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
    public required ScopePlan Scope { get; init; }
    public Func<string, bool>? ShouldIncludeFile { get; init; }
    public required Func<SampleFence, (SampleContext? Context, string? Error)> ResolveSampleContext { get; init; }
    public ApiModel? ApiModel { get; init; }
    public ConsumerApiDiscoverySession? ConsumerApiSession { get; init; }

    // Work packets review a few examples at a time, so they discover candidates per packet, not for every example.
    public bool DeferConsumerApiCandidates { get; init; }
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
            var typeTargetsByUid = BuildTypeTargets(inputs);

            var items = new List<BehavioralInventoryItem>();
            var orderedFiles = inputs.MarkdownFiles
                .OrderBy(f => Rel(inputs.RepoRoot, f), StringComparer.OrdinalIgnoreCase)
                .ToList();

            foreach (var file in orderedFiles)
            {
                if (!inputs.Scope.HasUidScope && inputs.ShouldIncludeFile is not null && !inputs.ShouldIncludeFile(file))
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
                    var ownerUid = ResolveSampleOwner(sections, sample).Uid;
                    var uidKey = ownerUid ?? relFile;
                    seenByUid.TryGetValue(uidKey, out var ordinal);
                    ordinal++;
                    seenByUid[uidKey] = ordinal;
                    var exampleId = $"{uidKey}#{ordinal}";

                    var ns = LongestNamespacePrefix(ownerUid ?? Path.GetFileNameWithoutExtension(file), inputs.NamespaceProjectPaths.Keys);
                    var ownerProjectPaths = ns is not null && inputs.NamespaceProjectPaths.TryGetValue(ns, out var nsProjs)
                        ? nsProjs
                        : inputs.LibraryProjectPaths;

                    if (!inputs.Scope.IncludesFence(uidKey, exampleId, ns, relFile, inputs.SelectedOverwritePaths, ownerProjectPaths))
                    {
                        continue;
                    }

                    var (context, contextError) = inputs.ResolveSampleContext(sample);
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

                    var (topology, executionApplicable, applicableTransports) = contextError is null
                        ? ClassifyBehavioralTopology(settingsEntry, manifestEntry, context is not null, isStandaloneSyntax, isTestSyntax)
                        : ("invalid-source-context", false, new List<string>());

                    var depBuilder = new StringBuilder();
                    foreach (var projPath in ownerProjectPaths.OrderBy(p => Rel(inputs.RepoRoot, p), StringComparer.OrdinalIgnoreCase))
                    {
                        depBuilder.Append("proj-closure:").Append(NormalizeDocfxPath(Rel(inputs.RepoRoot, projPath)))
                            .Append('=').Append(HashProjectClosure(inputs.RepoRoot, projPath, fileContentHashCache, projectClosureHashCache)).Append('\n');
                    }

                    if (context is { } ctx)
                    {
                        depBuilder.Append("ctx-proj-closure:").Append(NormalizeDocfxPath(Rel(inputs.RepoRoot, ctx.Project)))
                            .Append('=').Append(HashProjectClosure(inputs.RepoRoot, ctx.Project, fileContentHashCache, projectClosureHashCache)).Append('\n');
                        depBuilder.Append("ctx-src:").Append(NormalizeDocfxPath(Rel(inputs.RepoRoot, ctx.Source)))
                            .Append('=').Append(HashFileIfExists(ctx.Source, fileContentHashCache)).Append('\n');
                    }

                    AppendRecipeDependencyFingerprint(depBuilder, settingsEntry, manifestEntry);
                    var dependencySha256 = ComputeSha256Hex(depBuilder.ToString());
                    var recipeSha256 = ComputeRecipeSha256(topology, applicableTransports, settingsEntry, manifestEntry);

                    var item = new BehavioralInventoryItem(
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
                        ConsumerApiCandidates: new List<ConsumerApiCandidateReport>(),
                        ConsumerApiCandidatesSha256: null,
                        InvokedConsumerApiIdentities: new HashSet<string>(StringComparer.Ordinal))
                    {
                        OwnerProjects = ownerProjectPaths
                            .Select(p => NormalizeDocfxPath(Rel(inputs.RepoRoot, p)))
                            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                            .ToList(),
                        BoundRunActionId = context is null ? null : BoundRunActionId(inputs.RepoRoot, context, exampleId, relFile,
                            sourceSha256, fileContentHashCache, projectClosureHashCache),
                        HasOwnerUid = ownerUid is not null,
                        Namespace = ns,
                        Code = code,
                        CandidatesEvaluated = false
                    };
                    items.Add(inputs.DeferConsumerApiCandidates
                        ? item
                        : EvaluateConsumerApiCandidates(item, inputs.ConsumerApiSession, typeTargetsByUid));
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

    public static Dictionary<string, ApiTargetInfo> BuildTypeTargets(BehavioralInventoryInputs inputs)
    {
        var typeTargetsByUid = new Dictionary<string, ApiTargetInfo>(StringComparer.Ordinal);
        if (inputs.ConsumerApiSession is not null && inputs.ApiModel is not null)
        {
            foreach (var target in inputs.ApiModel.RequiredExampleTargets.Where(t => t.Kind == ApiTargetKind.Type))
            {
                typeTargetsByUid.TryAdd(target.Uid, target);
            }
        }

        return typeTargetsByUid;
    }

    public static BehavioralInventoryItem EvaluateConsumerApiCandidates(
        BehavioralInventoryItem item,
        ConsumerApiDiscoverySession? session,
        IReadOnlyDictionary<string, ApiTargetInfo> typeTargetsByUid)
    {
        if (item.CandidatesEvaluated)
        {
            return item;
        }

        var evaluated = item with { CandidatesEvaluated = true };
        if (session is null)
        {
            return evaluated;
        }

        if (!typeTargetsByUid.TryGetValue(item.Uid, out var typeTarget) &&
            item.HasOwnerUid &&
            !string.IsNullOrWhiteSpace(item.Namespace) &&
            !string.Equals(item.Uid, item.Namespace, StringComparison.Ordinal))
        {
            typeTarget = new ApiTargetInfo(item.Uid, item.Namespace, ApiTargetKind.Type, SimpleNameFromUid(item.Uid));
        }

        if (typeTarget is null)
        {
            return evaluated;
        }

        var discovery = session.DiscoverForTarget(typeTarget);
        return discovery.Candidates.Count == 0
            ? evaluated
            : evaluated with
            {
                ConsumerApiCandidates = discovery.Candidates.Select(c => c.ToReport()).ToList(),
                ConsumerApiCandidatesSha256 = ComputeConsumerApiCandidatesSha256(discovery.Candidates),
                InvokedConsumerApiIdentities = MatchInvokedConsumerApiCandidates(discovery, [item.Code], directEligibleOnly: false)
            };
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
            // DocfxRunActionDeliverables reports an invalid settings file; the inventory continues without recipes.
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
            // DocfxRunActionDeliverables reports an unreadable manifest.
            return null;
        }
    }

    // A repository command can stay byte-identical while its bound source or dependencies change.
    internal static string BoundRunActionId(string root, SampleContext context, string exampleId, string file, string sourceHash,
        Dictionary<string, string> files, Dictionary<string, string> projects)
    {
        var project = NormalizeDocfxPath(Rel(root, context.Project));
        var source = NormalizeDocfxPath(Rel(root, context.Source));
        var closure = HashProjectClosure(root, context.Project, files, projects);
        var content = HashFileIfExists(context.Source, files);
        return ComputeSha256Hex($"{exampleId}|{file}|{project}|{closure}|{source}|{content}|{sourceHash}")[..24].ToLowerInvariant();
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

            foreach (var inputRel in RunActionProjectInputs(repoRoot, fullProject).OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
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
                        .Append('=').Append(HashProjectClosure(repoRoot, refProj, fileContentHashCache, projectClosureHashCache, visiting)).Append('\n');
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
}
