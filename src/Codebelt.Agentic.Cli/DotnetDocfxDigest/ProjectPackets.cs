using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxApiNaming;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxConfigLayout;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxProjectInputs;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxValidationWorkspaces;

namespace Codebelt.Agentic.Cli.DotnetDocfxDigest;

internal sealed record MetadataGroupInfo(string Id, int MetadataIndex, string Dest)
{
    public Dictionary<string, string> Properties { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<string> ProjectPaths { get; } = new();
}

internal sealed class ProjectPacket
{
    public required ProjectInfo Project { get; init; }
    public required string NormalizedPath { get; init; }
    public List<string> MetadataGroupIds { get; } = new();
    public List<string> Namespaces { get; } = new();
    public List<string> SharedNamespaces { get; } = new();
    public List<ApiTargetInfo> Targets { get; } = new();
    public List<string> OverwritePaths { get; } = new();
    public List<string> DirtyRelatedPaths { get; } = new();
    public bool Selected { get; set; }
    public bool Dirty => DirtyRelatedPaths.Count > 0;
}

internal static class DocfxProjectPackets
{
    public static List<ProjectPacket> BuildProjectPackets(ValidationWorkspace ws, ApiModel api, GitState gitState,
        List<MetadataGroupInfo> groups, string repoRoot, string docfxWorkspace,
        HashSet<string>? protectedDirtyPaths = null)
    {
        EnsureNamespaceProjectMap(ws);

        var projectNamespaces = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var sharedNamespaces = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (ns, owners) in ws.NamespaceProjects)
        {
            var libOwners = owners.Where(o => !o.IsTest).ToList();
            if (libOwners.Count > 1)
            {
                sharedNamespaces.Add(ns);
            }

            foreach (var owner in libOwners)
            {
                var key = Path.GetFullPath(owner.Path);
                if (!projectNamespaces.TryGetValue(key, out var list))
                {
                    list = new List<string>();
                    projectNamespaces[key] = list;
                }

                if (!list.Contains(ns, StringComparer.Ordinal))
                {
                    list.Add(ns);
                }
            }
        }

        var targetsByNs = api.RequiredExampleTargets
            .GroupBy(t => t.Namespace, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);

        // A resumed authoring session protects only paths that were dirty when its manifest was
        // created. Files authored after that baseline must remain selectable for scoped
        // verification; otherwise the validator would mistake its own dry-run output for
        // pre-existing user work and make completion impossible.
        var dirty = protectedDirtyPaths is null
            ? new HashSet<string>(gitState.AllDirty, StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(protectedDirtyPaths, StringComparer.OrdinalIgnoreCase);

        var packets = new List<ProjectPacket>();
        foreach (var project in ws.LibraryProjects.OrderBy(p => NormalizeDocfxPath(p.Path), StringComparer.OrdinalIgnoreCase))
        {
            var key = Path.GetFullPath(project.Path);
            var packet = new ProjectPacket { Project = project, NormalizedPath = key };

            foreach (var group in groups)
            {
                if (group.ProjectPaths.Any(p => PathsEqual(p, key)))
                {
                    packet.MetadataGroupIds.Add(group.Id);
                }
            }

            var ownedUids = new HashSet<string>(StringComparer.Ordinal);
            if (projectNamespaces.TryGetValue(key, out var nss))
            {
                foreach (var ns in nss.OrderBy(n => n, StringComparer.Ordinal))
                {
                    packet.Namespaces.Add(ns);
                    ownedUids.Add(ns);
                    if (sharedNamespaces.Contains(ns))
                    {
                        packet.SharedNamespaces.Add(ns);
                    }

                    if (targetsByNs.TryGetValue(ns, out var ts))
                    {
                        foreach (var t in ts)
                        {
                            packet.Targets.Add(t);
                            ownedUids.Add(t.Uid);
                            if (t.DeclaringTypeUid is not null)
                            {
                                ownedUids.Add(t.DeclaringTypeUid);
                            }
                        }
                    }
                }
            }

            foreach (var section in ws.OverwriteSections)
            {
                if (ownedUids.Contains(section.Uid) || packet.Namespaces.Contains(NamespaceFromUid(section.Uid), StringComparer.Ordinal))
                {
                    var rel = Rel(repoRoot, section.File);
                    if (!packet.OverwritePaths.Contains(rel, StringComparer.OrdinalIgnoreCase))
                    {
                        packet.OverwritePaths.Add(rel);
                    }
                }
            }

            packet.OverwritePaths.Sort(StringComparer.OrdinalIgnoreCase);

            var related = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in EnumerateProjectSourceFiles(project))
            {
                related.Add(Path.GetFullPath(file));
            }

            foreach (var ns in packet.Namespaces)
            {
                related.Add(Path.GetFullPath(Path.Combine(docfxWorkspace, "api", "namespaces", ns + ".md")));
            }

            foreach (var target in packet.Targets.Where(t => t.Kind == ApiTargetKind.Type))
            {
                related.Add(Path.GetFullPath(Path.Combine(docfxWorkspace, "api", "types", target.Uid + ".md")));
            }

            foreach (var rel in packet.OverwritePaths)
            {
                related.Add(Path.GetFullPath(Path.Combine(repoRoot, rel)));
            }

            foreach (var path in related)
            {
                if (dirty.Contains(path))
                {
                    packet.DirtyRelatedPaths.Add(Rel(repoRoot, path));
                }
            }

            packet.DirtyRelatedPaths.Sort(StringComparer.OrdinalIgnoreCase);
            packets.Add(packet);
        }

        return packets;
    }

    public static bool HintMatches(ProjectPacket packet, string hint)
    {
        var h = hint.Trim();
        if (string.IsNullOrEmpty(h))
        {
            return false;
        }

        if (string.Equals(packet.Project.AssemblyName, h, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(packet.Project.PackageId, h, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(Path.GetFileNameWithoutExtension(packet.NormalizedPath), h, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var nh = NormalizeDocfxPath(h);
        var np = NormalizeDocfxPath(packet.NormalizedPath);
        return string.Equals(np, nh, StringComparison.OrdinalIgnoreCase) ||
               np.EndsWith("/" + nh, StringComparison.OrdinalIgnoreCase) ||
               np.EndsWith(nh, StringComparison.OrdinalIgnoreCase) && nh.Contains('/');
    }

    public static List<ProjectPacket> FindOwningPacketsForUid(
        string uid,
        bool isNamespaceUid,
        WorkspaceFenceInfo? fence,
        List<ProjectPacket> packets,
        ValidationWorkspace workspace,
        string repoRoot)
    {
        var candidateNamespaces = new HashSet<string>(StringComparer.Ordinal);
        if (isNamespaceUid)
        {
            candidateNamespaces.Add(uid);
        }
        else
        {
            var directNs = NamespaceFromUid(uid);
            if (!string.IsNullOrWhiteSpace(directNs)) { candidateNamespaces.Add(directNs); }
            var declaringNs = NamespaceFromUid(DeclaringTypeUidFromMethodUid(uid));
            if (!string.IsNullOrWhiteSpace(declaringNs)) { candidateNamespaces.Add(declaringNs); }
            var longestNs = LongestNamespacePrefix(uid, workspace);
            if (!string.IsNullOrWhiteSpace(longestNs)) { candidateNamespaces.Add(longestNs); }
        }

        var fenceRel = fence is null ? null : NormalizeDocfxPath(Rel(repoRoot, fence.Sample.File));
        var owners = new List<ProjectPacket>();
        foreach (var packet in packets)
        {
            var ownsTarget = packet.Targets.Any(t =>
                string.Equals(t.Uid, uid, StringComparison.Ordinal) ||
                string.Equals(t.DeclaringTypeUid, uid, StringComparison.Ordinal));
            var ownsNs = packet.Namespaces.Any(ns => candidateNamespaces.Contains(ns));
            var ownsFile = fenceRel is not null &&
                           packet.OverwritePaths.Any(p => string.Equals(NormalizeDocfxPath(p), fenceRel, StringComparison.OrdinalIgnoreCase));
            if (ownsTarget || ownsNs || ownsFile)
            {
                owners.Add(packet);
            }
        }

        return owners;
    }
}
