using System.Text.Json;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxApiNaming;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxConfigLayout;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxExampleQualityValidator;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxMarkdownParser;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxProjectPackets;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxUidSelectors;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxValidationWorkspaces;

namespace Codebelt.Agentic.Cli.DotnetDocfxDigest;

internal sealed class ScopePlan
{
    public string Mode { get; set; } = "full";
    public string ScopeKind { get; set; } = "repository";
    public long? Seed { get; set; }
    public string ScopeState { get; set; } = "authoritative";
    public HashSet<string> SelectedProjectPaths { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> SelectedNamespaces { get; } = new(StringComparer.Ordinal);
    public bool ScopeRestricted { get; set; }
    public bool HasUidScope { get; set; }
    public List<string> RequestedUidSelectors { get; } = new();
    public List<string> CanonicalSelectors { get; } = new();
    public HashSet<string> SelectedUids { get; } = new(StringComparer.Ordinal);
    public HashSet<string> SelectedExampleIds { get; } = new(StringComparer.Ordinal);
    public HashSet<string> SelectedExampleOwnerUids { get; } = new(StringComparer.Ordinal);
    public HashSet<string> SelectedNamespaceUids { get; } = new(StringComparer.Ordinal);
    public HashSet<string> SelectedOverwriteFiles { get; } = new(StringComparer.OrdinalIgnoreCase);

    public bool IncludesNamespace(string ns) =>
        !ScopeRestricted ||
        (HasUidScope ? SelectedNamespaceUids.Contains(ns) : SelectedNamespaces.Contains(ns));

    public bool IncludesUid(string uid)
    {
        if (!ScopeRestricted)
        {
            return true;
        }

        if (!HasUidScope)
        {
            var ns = NamespaceFromUid(uid);
            var declaringNs = NamespaceFromUid(DeclaringTypeUidFromMethodUid(uid));
            return SelectedNamespaces.Contains(uid) || SelectedNamespaces.Contains(ns) || SelectedNamespaces.Contains(declaringNs);
        }

        if (SelectedUids.Contains(uid) || SelectedExampleOwnerUids.Contains(uid))
        {
            return true;
        }

        var declaringType = DeclaringTypeUidFromMethodUid(uid);
        if (!string.IsNullOrEmpty(declaringType) &&
            (SelectedUids.Contains(declaringType) || SelectedExampleOwnerUids.Contains(declaringType)))
        {
            return true;
        }

        var uidNs = NamespaceFromUid(uid);
        var declNs = NamespaceFromUid(declaringType);
        return SelectedNamespaceUids.Contains(uid) ||
               SelectedNamespaceUids.Contains(uidNs) ||
               SelectedNamespaceUids.Contains(declNs);
    }

    public bool IncludesTarget(ApiTargetInfo target)
    {
        if (!ScopeRestricted)
        {
            return true;
        }

        if (!HasUidScope)
        {
            return SelectedNamespaces.Contains(target.Namespace);
        }

        if (SelectedNamespaceUids.Contains(target.Namespace))
        {
            return true;
        }

        if (SelectedUids.Contains(target.Uid) || SelectedExampleOwnerUids.Contains(target.Uid))
        {
            return true;
        }

        return target.DeclaringTypeUid is not null &&
               (SelectedUids.Contains(target.DeclaringTypeUid) || SelectedExampleOwnerUids.Contains(target.DeclaringTypeUid));
    }

    public bool IncludesExample(string uidKey, string exampleId, string? ns)
    {
        if (!ScopeRestricted)
        {
            return true;
        }

        if (!HasUidScope)
        {
            return ns is not null && SelectedNamespaces.Contains(ns);
        }

        if (SelectedExampleIds.Contains(exampleId))
        {
            return true;
        }

        if (SelectedUids.Contains(uidKey))
        {
            return true;
        }

        var declaringType = DeclaringTypeUidFromMethodUid(uidKey);
        if (!string.IsNullOrEmpty(declaringType) && SelectedUids.Contains(declaringType))
        {
            return true;
        }

        return ns is not null && SelectedNamespaceUids.Contains(ns);
    }

    // The one fence-scope rule shared by validation and behavioral review: a UID scope selects examples by identity;
    // a project scope by selected namespace, selected overwrite page, or owning project.
    public bool IncludesFence(string uidKey, string exampleId, string? ns, string relFile,
        IReadOnlySet<string> selectedOverwritePaths, IEnumerable<string> ownerProjectPaths)
    {
        if (!ScopeRestricted)
        {
            return true;
        }

        if (HasUidScope)
        {
            return IncludesExample(uidKey, exampleId, ns);
        }

        var inSelectedNs = ns is not null && IncludesNamespace(ns);
        var inSelectedOverwrite = selectedOverwritePaths.Contains(relFile);
        var inSelectedProject = ownerProjectPaths.Any(p => SelectedProjectPaths.Contains(Path.GetFullPath(p)));
        return inSelectedNs || inSelectedOverwrite || inSelectedProject;
    }

    public bool IncludesMarkdownFile(string filePath)
    {
        if (!ScopeRestricted || !HasUidScope)
        {
            return true;
        }

        var full = Path.GetFullPath(filePath);
        if (SelectedOverwriteFiles.Contains(full))
        {
            return true;
        }

        var stem = Path.GetFileNameWithoutExtension(full);
        return SelectedNamespaceUids.Contains(stem) || SelectedUids.Contains(stem) || SelectedExampleOwnerUids.Contains(stem);
    }
}

internal sealed class ResumeProjectScope
{
    public string Mode { get; set; } = "dry-run";
    public long? Seed { get; set; }
    public List<string> UidSelectors { get; } = new();
    public HashSet<string> SelectedProjectPaths { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> InitialDirtyPaths { get; } = new(StringComparer.OrdinalIgnoreCase);
}

internal sealed record WorkspaceFenceInfo(
    SampleFence Sample,
    SampleOwnerInfo Owner,
    string UidKey,
    int Ordinal,
    string ExampleId,
    string RelFile);

internal static class DocfxScopeResolver
{
    public static ResumeProjectScope? LoadResumeProjectManifest(string path, string repoRoot, Report report)
    {
        string full;
        try
        {
            full = Path.GetFullPath(path, repoRoot);
        }
        catch (Exception ex)
        {
            report.Errors.Add(new Diagnostic("PROJECT_MANIFEST_INVALID", path, null,
                $"Unable to resolve the project manifest path: {ex.Message}"));
            return null;
        }

        if (!File.Exists(full))
        {
            report.Errors.Add(new Diagnostic("PROJECT_MANIFEST_INVALID", Rel(repoRoot, full), null,
                "The project manifest does not exist."));
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(full), new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip
            });
            var root = doc.RootElement;
            if (!root.TryGetProperty("schemaVersion", out var schema) || schema.GetInt32() is not (1 or 2) ||
                !root.TryGetProperty("packets", out var packets) || packets.ValueKind != JsonValueKind.Array)
            {
                report.Errors.Add(new Diagnostic("PROJECT_MANIFEST_INVALID", Rel(repoRoot, full), null,
                    "The project manifest must use schemaVersion 1 or 2 and contain a packets array."));
                return null;
            }

            var result = new ResumeProjectScope();
            if (root.TryGetProperty("selectedUids", out var selectors))
            {
                if (selectors.ValueKind != JsonValueKind.Array || selectors.GetArrayLength() == 0)
                {
                    throw new JsonException("The selectedUids field must contain at least one UID selector.");
                }
                foreach (var selector in selectors.EnumerateArray())
                {
                    if (selector.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(selector.GetString()))
                    {
                        throw new JsonException("Every selected UID must be a non-empty string.");
                    }
                    result.UidSelectors.Add(selector.GetString()!);
                }
            }
            if (root.TryGetProperty("runMode", out var mode) && mode.ValueKind == JsonValueKind.String)
            {
                result.Mode = mode.GetString() is "dry-run" ? "dry-run" : "scoped";
            }

            if (root.TryGetProperty("seed", out var seed) && seed.ValueKind == JsonValueKind.Number && seed.TryGetInt64(out var seedValue))
            {
                result.Seed = seedValue;
            }

            foreach (var packet in packets.EnumerateArray())
            {
                if (!packet.TryGetProperty("selected", out var selected) || selected.ValueKind != JsonValueKind.True ||
                    !packet.TryGetProperty("project", out var project) || project.ValueKind != JsonValueKind.String)
                {
                    continue;
                }

                var projectPath = project.GetString();
                if (!string.IsNullOrWhiteSpace(projectPath))
                {
                    var selectedPath = Path.GetFullPath(projectPath, repoRoot);
                    if (!IsInsideDirectory(selectedPath, repoRoot))
                    {
                        report.Errors.Add(new Diagnostic("PROJECT_MANIFEST_INVALID", Rel(repoRoot, full), null,
                            $"Selected project path '{projectPath}' resolves outside the repository root."));
                        return null;
                    }

                    result.SelectedProjectPaths.Add(selectedPath);
                }
            }

            if (root.TryGetProperty("dirty", out var dirty) && dirty.ValueKind == JsonValueKind.Object)
            {
                foreach (var propertyName in new[] { "staged", "unstaged", "renamed", "deleted", "untracked" })
                {
                    if (!dirty.TryGetProperty(propertyName, out var paths) || paths.ValueKind != JsonValueKind.Array)
                    {
                        continue;
                    }

                    foreach (var item in paths.EnumerateArray())
                    {
                        if (item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
                        {
                            var dirtyPath = Path.GetFullPath(item.GetString()!, repoRoot);
                            if (!IsInsideDirectory(dirtyPath, repoRoot))
                            {
                                report.Errors.Add(new Diagnostic("PROJECT_MANIFEST_INVALID", Rel(repoRoot, full), null,
                                    $"Dirty baseline path '{item.GetString()}' resolves outside the repository root."));
                                return null;
                            }

                            result.InitialDirtyPaths.Add(dirtyPath);
                        }
                    }
                }
            }

            if (result.SelectedProjectPaths.Count == 0)
            {
                report.Errors.Add(new Diagnostic("PROJECT_MANIFEST_INVALID", Rel(repoRoot, full), null,
                    "The project manifest contains no selected project packets to resume."));
                return null;
            }

            report.ResumedProjectManifestPath = Rel(repoRoot, full);
            return result;
        }
        catch (Exception ex) when (ex is IOException or JsonException or InvalidOperationException or ArgumentException or NotSupportedException)
        {
            report.Errors.Add(new Diagnostic("PROJECT_MANIFEST_INVALID", Rel(repoRoot, full), null,
                $"Unable to read the project manifest: {ex.Message}"));
            return null;
        }
    }

    public static List<WorkspaceFenceInfo> EnumerateWorkspaceFences(ValidationWorkspace workspace)
    {
        var result = new List<WorkspaceFenceInfo>();
        var orderedFiles = workspace.MarkdownFiles
            .OrderBy(f => Rel(workspace.RepoRoot, f), StringComparer.OrdinalIgnoreCase)
            .ToList();

        foreach (var file in orderedFiles)
        {
            var relFile = NormalizeDocfxPath(Rel(workspace.RepoRoot, file));
            var text = workspace.ReadMarkdown(file);
            var sections = ExtractOverwriteSections(file, text);
            var fences = ExtractFences(file, text);
            if (fences.Count == 0)
            {
                continue;
            }

            var seenByUid = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var sample in fences)
            {
                var owner = ResolveSampleOwner(sections, sample);
                var uidKey = owner.Uid ?? relFile;
                seenByUid.TryGetValue(uidKey, out var ordinal);
                ordinal++;
                seenByUid[uidKey] = ordinal;
                var exampleId = $"{uidKey}#{ordinal}";
                result.Add(new WorkspaceFenceInfo(sample, owner, uidKey, ordinal, exampleId, relFile));
            }
        }

        return result;
    }

    public static bool IsFenceInScope(
        WorkspaceFenceInfo fenceInfo,
        ValidationWorkspace workspace,
        ScopePlan scope,
        HashSet<string> selectedOverwritePaths)
    {
        if (!scope.ScopeRestricted)
        {
            return true;
        }

        var ns = LongestNamespacePrefix(fenceInfo.Owner.Uid ?? Path.GetFileNameWithoutExtension(fenceInfo.Sample.File), workspace);
        var ownerProjects = ns is not null && workspace.NamespaceProjects.TryGetValue(ns, out var nsProjs)
            ? nsProjs
            : workspace.LibraryProjects;
        return scope.IncludesFence(fenceInfo.UidKey, fenceInfo.ExampleId, ns, fenceInfo.RelFile, selectedOverwritePaths,
            ownerProjects.Select(p => p.Path));
    }

    public static ScopePlan ResolveScope(Options options, List<ProjectPacket> packets, List<MetadataGroupInfo> groups,
        ApiModel api, ValidationWorkspace workspace, ApiModelSource apiSource, string repoRoot, Report report, ResumeProjectScope? resumeScope)
    {
        var plan = new ScopePlan();
        var authoringIntent = options.DryRun || options.ProjectHints.Count > 0 || options.UidSelectors.Count > 0 ||
                              options.ProjectManifestPath is not null || options.ResumeProjectManifestPath is not null;
        var authoritative = apiSource != ApiModelSource.SourceScan;
        plan.ScopeState = authoritative ? "authoritative" : "provisional";

        if (authoringIntent && !authoritative)
        {
            report.Warnings.Add(new Diagnostic("BUILD_BACKED_SCOPE_REQUIRED", null, null,
                "Authoring scope was requested but the API model came from the conservative source scanner. Run --build-api-model (or generate DocFX managed-reference YAML) before authoring; the current packet inventory is provisional and may under-report public types."));
        }

        if (resumeScope is not null && options.UidSelectors.Count > 0 &&
            !new HashSet<string>(resumeScope.UidSelectors, StringComparer.Ordinal).SetEquals(options.UidSelectors))
        {
            report.Errors.Add(new Diagnostic("PROJECT_MANIFEST_INVALID", options.ResumeProjectManifestPath, null,
                "The requested UID selectors do not match the manifest's saved scope. Resume with the saved selectors or create a new manifest."));
            resumeScope = null;
        }

        var uidSelectors = resumeScope?.UidSelectors ?? options.UidSelectors;
        HashSet<string>? resumedProjectPaths = null;
        if (resumeScope is not null)
        {
            plan.Seed = resumeScope.Seed;
            resumedProjectPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var projectPath in resumeScope.SelectedProjectPaths)
            {
                var packet = packets.FirstOrDefault(p => PathsEqual(p.NormalizedPath, projectPath));
                if (packet is null)
                {
                    report.Errors.Add(new Diagnostic("PROJECT_MANIFEST_PROJECT_MISSING", Rel(repoRoot, projectPath), null,
                        "The resumed project manifest selects a project that is no longer present in the active DocFX metadata graph. Regenerate the manifest before continuing."));
                    continue;
                }

                if (packet.Dirty)
                {
                    report.Errors.Add(new Diagnostic("PROJECT_MANIFEST_DIRTY_CONFLICT", Rel(repoRoot, packet.NormalizedPath), null,
                        $"The resumed project was already dirty when the manifest baseline was created and remains protected: {string.Join(", ", packet.DirtyRelatedPaths)}."));
                    continue;
                }

                resumedProjectPaths.Add(packet.NormalizedPath);
            }
        }

        if (options.ResumeProjectManifestPath is not null && resumeScope is null)
        {
            // An invalid baseline never falls back to repository-wide validation.
            plan.Mode = "scoped";
            plan.ScopeKind = "project";
            plan.ScopeRestricted = true;
        }
        else if (uidSelectors.Count > 0)
        {
            plan.Mode = "scoped";
            plan.ScopeKind = "uid";
            plan.ScopeRestricted = true;
            plan.HasUidScope = true;
            plan.RequestedUidSelectors.AddRange(uidSelectors);

            // Optional --project hints restrict which projects a --uid selector may belong to.
            HashSet<string>? allowedProjectPaths = resumedProjectPaths;
            if (resumeScope is null && options.ProjectHints.Count > 0)
            {
                allowedProjectPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var hint in options.ProjectHints)
                {
                    var matches = packets.Where(p => HintMatches(p, hint)).ToList();
                    if (matches.Count == 0)
                    {
                        report.Errors.Add(new Diagnostic("PROJECT_HINT_NOT_FOUND", null, null,
                            $"Project hint '{hint}' did not match any documented project. Candidates: {string.Join(", ", packets.Select(p => p.Project.AssemblyName).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(n => n, StringComparer.OrdinalIgnoreCase))}."));
                        continue;
                    }

                    if (matches.Count > 1)
                    {
                        report.Errors.Add(new Diagnostic("PROJECT_HINT_AMBIGUOUS", null, null,
                            $"Project hint '{hint}' matched {matches.Count} projects: {string.Join(", ", matches.Select(m => Rel(repoRoot, m.NormalizedPath)))}. Use a more specific path, assembly name, or package id."));
                        continue;
                    }

                    allowedProjectPaths.Add(matches[0].NormalizedPath);
                }
            }

            // Build authoritative UID & exampleId universe from API model, overwrite sections, and extracted fences.
            var knownNamespaceUids = new HashSet<string>(api.Namespaces.Select(n => n.Name), StringComparer.Ordinal);
            var knownUids = new HashSet<string>(knownNamespaceUids, StringComparer.Ordinal);
            foreach (var ns in api.Namespaces)
            {
                foreach (var typeUid in ns.TypeUids)
                {
                    knownUids.Add(typeUid);
                }
            }

            foreach (var target in api.RequiredExampleTargets)
            {
                knownUids.Add(target.Uid);
                if (!string.IsNullOrWhiteSpace(target.DeclaringTypeUid))
                {
                    knownUids.Add(target.DeclaringTypeUid);
                }
            }

            foreach (var section in workspace.OverwriteSections)
            {
                if (!string.IsNullOrWhiteSpace(section.Uid))
                {
                    knownUids.Add(section.Uid);
                }
            }

            var workspaceFences = EnumerateWorkspaceFences(workspace);
            var knownExampleIds = new HashSet<string>(StringComparer.Ordinal);
            var fencesByExampleId = new Dictionary<string, WorkspaceFenceInfo>(StringComparer.Ordinal);
            foreach (var fence in workspaceFences)
            {
                knownExampleIds.Add(fence.ExampleId);
                fencesByExampleId[fence.ExampleId] = fence;
                if (!string.IsNullOrWhiteSpace(fence.Owner.Uid))
                {
                    knownUids.Add(fence.Owner.Uid);
                }
            }

            var canonicalSelectors = new HashSet<string>(StringComparer.Ordinal);
            foreach (var rawSelector in uidSelectors)
            {
                var resolution = ResolveSingleUidSelector(rawSelector, knownUids, knownNamespaceUids, knownExampleIds);
                if (resolution.ErrorCode is not null)
                {
                    report.Errors.Add(new Diagnostic(resolution.ErrorCode, null, null, resolution.ErrorMessage!));
                    continue;
                }

                var canonicalUid = resolution.CanonicalUid!;
                var candidatePackets = FindOwningPacketsForUid(canonicalUid, resolution.IsNamespaceUid,
                    resolution.IsExampleSelector ? fencesByExampleId.GetValueOrDefault(resolution.CanonicalSelector!) : null,
                    packets, workspace, repoRoot);

                if (resumedProjectPaths is not null &&
                    (rawSelector != resolution.CanonicalSelector ||
                     !candidatePackets.Any(p => resumedProjectPaths.Contains(p.NormalizedPath))))
                {
                    report.Errors.Add(new Diagnostic("UID_SELECTOR_NOT_FOUND", null, null,
                        $"Saved UID selector '{rawSelector}' no longer resolves inside the selected project manifest packets. Create a new manifest."));
                    continue;
                }

                if (allowedProjectPaths is not null &&
                    candidatePackets.Count > 0 &&
                    !candidatePackets.Any(p => allowedProjectPaths.Contains(p.NormalizedPath)))
                {
                    report.Errors.Add(new Diagnostic("UID_SELECTOR_NOT_FOUND", null, null,
                        $"UID selector '{rawSelector}' belongs to project(s) outside the requested --project scope ({string.Join(", ", candidatePackets.Select(p => p.Project.AssemblyName))})."));
                    continue;
                }

                canonicalSelectors.Add(resolution.CanonicalSelector!);
                if (resolution.IsExampleSelector)
                {
                    plan.SelectedExampleIds.Add(resolution.CanonicalSelector!);
                    plan.SelectedExampleOwnerUids.Add(canonicalUid);
                    if (fencesByExampleId.TryGetValue(resolution.CanonicalSelector!, out var matchedFence))
                    {
                        plan.SelectedOverwriteFiles.Add(Path.GetFullPath(matchedFence.Sample.File));
                    }
                }
                else
                {
                    plan.SelectedUids.Add(canonicalUid);
                    var selectedExtension = api.RequiredExampleTargets.FirstOrDefault(t =>
                        t.Kind == ApiTargetKind.ExtensionMethod && t.Uid == canonicalUid);
                    if (resolution.IsNamespaceUid)
                    {
                        plan.SelectedNamespaceUids.Add(canonicalUid);
                    }

                    foreach (var section in workspace.OverwriteSections)
                    {
                        if (string.Equals(section.Uid, canonicalUid, StringComparison.Ordinal) ||
                            string.Equals(DeclaringTypeUidFromMethodUid(section.Uid), canonicalUid, StringComparison.Ordinal) ||
                            (resolution.IsNamespaceUid && string.Equals(NamespaceFromUid(section.Uid), canonicalUid, StringComparison.Ordinal)))
                        {
                            plan.SelectedOverwriteFiles.Add(Path.GetFullPath(section.File));
                        }
                    }

                    foreach (var fence in workspaceFences)
                    {
                        if (string.Equals(fence.UidKey, canonicalUid, StringComparison.Ordinal) ||
                            string.Equals(DeclaringTypeUidFromMethodUid(fence.UidKey), canonicalUid, StringComparison.Ordinal) ||
                            (resolution.IsNamespaceUid && string.Equals(LongestNamespacePrefix(fence.Owner.Uid ?? Path.GetFileNameWithoutExtension(fence.Sample.File), workspace), canonicalUid, StringComparison.Ordinal)))
                        {
                            plan.SelectedOverwriteFiles.Add(Path.GetFullPath(fence.Sample.File));
                        }
                        else if (selectedExtension is not null &&
                                 (fence.Owner.Uid == selectedExtension.DeclaringTypeUid ||
                                  fence.Owner.Uid == selectedExtension.Namespace) &&
                                 HasMethodInvocation(KeepExecutableCode(fence.Sample.Code), selectedExtension.DisplayName))
                        {
                            plan.SelectedExampleIds.Add(fence.ExampleId);
                            plan.SelectedOverwriteFiles.Add(Path.GetFullPath(fence.Sample.File));
                        }
                    }
                }

                foreach (var pkt in candidatePackets)
                {
                    if (allowedProjectPaths is not null && !allowedProjectPaths.Contains(pkt.NormalizedPath))
                    {
                        continue;
                    }

                    pkt.Selected = true;
                    plan.SelectedProjectPaths.Add(pkt.NormalizedPath);
                }
            }

            plan.CanonicalSelectors.AddRange(canonicalSelectors.OrderBy(s => s, StringComparer.Ordinal));
        }
        else if (resumeScope is not null)
        {
            plan.Mode = resumeScope.Mode;
            plan.ScopeKind = resumeScope.Mode == "dry-run" ? "dry-run" : "project";
            plan.ScopeRestricted = true;
            foreach (var packet in packets.Where(p => resumedProjectPaths!.Contains(p.NormalizedPath)))
            {
                packet.Selected = true;
                plan.SelectedProjectPaths.Add(packet.NormalizedPath);
            }
        }
        else if (options.ProjectHints.Count > 0)
        {
            plan.Mode = options.DryRun ? "dry-run" : "scoped";
            plan.ScopeKind = options.DryRun ? "dry-run" : "project";
            plan.ScopeRestricted = true;
            foreach (var hint in options.ProjectHints)
            {
                var matches = packets.Where(p => HintMatches(p, hint)).ToList();
                if (matches.Count == 0)
                {
                    report.Errors.Add(new Diagnostic("PROJECT_HINT_NOT_FOUND", null, null,
                        $"Project hint '{hint}' did not match any documented project. Candidates: {string.Join(", ", packets.Select(p => p.Project.AssemblyName).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(n => n, StringComparer.OrdinalIgnoreCase))}."));
                    continue;
                }

                if (matches.Count > 1)
                {
                    report.Errors.Add(new Diagnostic("PROJECT_HINT_AMBIGUOUS", null, null,
                        $"Project hint '{hint}' matched {matches.Count} projects: {string.Join(", ", matches.Select(m => Rel(repoRoot, m.NormalizedPath)))}. Use a more specific path, assembly name, or package id."));
                    continue;
                }

                var packet = matches[0];
                // Protect pre-existing in-flight changes during dry-run authoring selection,
                // but never exclude an explicitly requested project from non-dry-run scoped verification
                // after expected documentation edits.
                if (options.DryRun && packet.Dirty)
                {
                    report.Warnings.Add(new Diagnostic("PROJECT_DIRTY_SKIPPED", Rel(repoRoot, packet.NormalizedPath), null,
                        $"Explicitly selected project '{packet.Project.AssemblyName}' has pre-existing changes to related files and was not selected for dry-run editing: {string.Join(", ", packet.DirtyRelatedPaths)}. Resolve or deliberately continue in a later run."));
                    continue;
                }

                packet.Selected = true;
                plan.SelectedProjectPaths.Add(packet.NormalizedPath);
            }
        }
        else if (options.DryRun)
        {
            plan.Mode = "dry-run";
            plan.ScopeKind = "dry-run";
            plan.ScopeRestricted = true;
            var seed = options.Seed ?? GenerateSeed();
            plan.Seed = seed;
#pragma warning disable S2245 // Deterministic, non-security seeded sampling for reproducible --dry-run selection.
            var rng = new Random(unchecked((int)(seed ^ (seed >> 32))));
#pragma warning restore S2245
            foreach (var group in groups.OrderBy(g => g.Id, StringComparer.Ordinal))
            {
                var candidates = packets
                    .Where(p => p.MetadataGroupIds.Contains(group.Id, StringComparer.Ordinal))
                    .OrderBy(p => NormalizeDocfxPath(p.NormalizedPath), StringComparer.OrdinalIgnoreCase)
                    .ToList();
                if (candidates.Count == 0)
                {
                    continue;
                }

                var clean = SeededShuffle(candidates, rng).FirstOrDefault(p => !p.Dirty);
                if (clean is null)
                {
                    report.Warnings.Add(new Diagnostic("DRY_RUN_GROUP_UNSELECTED", null, group.Id,
                        $"Metadata destination group '{group.Id}' has no clean project to sample; every candidate has pre-existing related changes. No documentation was selected for this group."));
                    continue;
                }

                clean.Selected = true;
                plan.SelectedProjectPaths.Add(clean.NormalizedPath);
            }
        }
        else
        {
            plan.Mode = "full";
            plan.ScopeKind = "repository";
            foreach (var packet in packets)
            {
                packet.Selected = true;
                plan.SelectedProjectPaths.Add(packet.NormalizedPath);
            }
        }

        foreach (var packet in packets.Where(p => p.Selected))
        {
            foreach (var ns in packet.Namespaces)
            {
                plan.SelectedNamespaces.Add(ns);
            }
        }

        return plan;
    }

    public static List<ProjectPacket> SeededShuffle(List<ProjectPacket> source, Random rng)
    {
        var list = new List<ProjectPacket>(source);
        for (var i = list.Count - 1; i > 0; i--)
        {
            var j = rng.Next(i + 1);
            (list[i], list[j]) = (list[j], list[i]);
        }

        return list;
    }

    public static long GenerateSeed() => Random.Shared.NextInt64(1, long.MaxValue);

    public static BehavioralLedgerScope ToBehavioralLedgerScope(ScopePlan scope) =>
        new(
            scope.Mode,
            scope.ScopeKind,
            scope.ScopeRestricted,
            scope.HasUidScope,
            scope.SelectedProjectPaths.ToList(),
            scope.CanonicalSelectors.ToList());
}
