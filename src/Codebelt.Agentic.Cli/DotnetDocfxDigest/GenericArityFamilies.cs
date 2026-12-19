using System.Text.RegularExpressions;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxApiNaming;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxConfigLayout;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxConsumerApiInvocationAnalyzer;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxExampleQualityValidator;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxMarkdownParser;

namespace Codebelt.Agentic.Cli.DotnetDocfxDigest;

internal sealed record SkippedFamily(
    string FamilyId,
    string NamespaceUid,
    string AnchorUid,
    List<string> CoveredUids,
    string Rationale)
{
    public bool Valid { get; set; }
}

internal static class DocfxGenericArityFamilies
{
    // Auto-detected generic-arity families: a type series that shares one base name and differs
    // only by generic arity (Foo`1, Foo`2, ... Foo`N) may replace redundant standalone sibling
    // examples with one anchor example plus deep namespace guidance. The family is detected from
    // the public API surface — no manifest file is written into the target repository.
    public static List<SkippedFamily> DetectGenericArityFamilies(string repoRoot, string docfxWorkspace,
        ApiModel api, ValidationWorkspace ws, Dictionary<string, string> namespacePages, ScopePlan scope, Report report,
        ConsumerApiDiscoverySession? consumerApiSession = null)
    {
        var result = new List<SkippedFamily>();

        // Group non-abstraction type targets by their arity-stripped base key. Only types whose
        // UID carries a trailing `N arity suffix (N >= 1) are candidates; a non-generic type with
        // the same base name keeps its own standalone-example obligation.
        var groups = new Dictionary<string, List<ApiTargetInfo>>(StringComparer.Ordinal);
        foreach (var target in api.RequiredExampleTargets.Where(t => t.Kind == ApiTargetKind.Type))
        {
            var (baseKey, arity) = SplitAritySuffix(target.Uid);
            if (arity < 1)
            {
                continue;
            }
            if (!groups.TryGetValue(baseKey, out var list))
            {
                list = new List<ApiTargetInfo>();
                groups[baseKey] = list;
            }
            list.Add(target);
        }

        foreach (var group in groups.Values)
        {
            if (group.Count < 2)
            {
                continue;
            }

            // Anchor = lowest arity present. Covered siblings = the remaining members.
            var ordered = group.OrderBy(t => SplitAritySuffix(t.Uid).Arity)
                .ThenBy(t => t.Uid, StringComparer.Ordinal).ToList();
            var anchorUid = ordered[0].Uid;
            var coveredUids = ordered.Skip(1).Select(t => t.Uid).ToList();
            var namespaceUid = NamespaceFromUid(anchorUid);
            var familyId = SimpleNameFromUid(anchorUid) + "-arity";

            // The anchor must still carry a real, behavioral example before siblings can be skipped.
            // Keep consumer API discovery strictly scoped: never trigger Roslyn discovery for out-of-scope families.
            var familyInScope = !scope.ScopeRestricted ||
                                scope.IncludesNamespace(namespaceUid) ||
                                (scope.HasUidScope &&
                                 (scope.SelectedUids.Contains(anchorUid) ||
                                  coveredUids.Any(u => scope.SelectedUids.Contains(u))));
            var anchorPath = Rel(repoRoot, Path.Combine(docfxWorkspace, "api", "types", anchorUid + ".md"));
            var anchorHasExample = AnchorHasValidExample(anchorUid, ws, api, familyInScope ? consumerApiSession : null);
            if (!anchorHasExample)
            {
                report.Errors.Add(new Diagnostic("FAMILY_ANCHOR_EXAMPLE_MISSING", anchorPath, namespaceUid,
                    $"Auto-detected generic-arity family '{familyId}' anchor '{anchorUid}' has no valid, behavioral example. The anchor must demonstrate the shared workflow before siblings can be skipped from standalone examples."));
            }

            // The namespace page must name the anchor and explain how consumers choose among siblings.
            string? guidancePath = namespacePages.TryGetValue(namespaceUid, out var page) ? Rel(repoRoot, page) : null;
            if (!NamespaceExplainsFamily(namespaceUid, anchorUid, namespacePages, ws))
            {
                report.Errors.Add(new Diagnostic("FAMILY_NAMESPACE_GUIDANCE_MISSING", guidancePath, namespaceUid,
                    $"Auto-detected generic-arity family '{familyId}' requires the namespace page '{namespaceUid}' to name the anchor '{SimpleNameFromUid(anchorUid)}' and explain how consumers choose among the arity siblings."));
            }

            var valid = anchorHasExample && NamespaceExplainsFamily(namespaceUid, anchorUid, namespacePages, ws);
            result.Add(new SkippedFamily(familyId, namespaceUid, anchorUid, coveredUids, "generic-arity")
            {
                Valid = valid
            });
        }

        return result;
    }

    public static bool AnchorHasValidExample(string anchorUid, ValidationWorkspace ws, ApiModel api,
        ConsumerApiDiscoverySession? consumerApiSession = null)
    {
        var target = api.RequiredExampleTargets.FirstOrDefault(t => string.Equals(t.Uid, anchorUid, StringComparison.Ordinal));
        if (target is null)
        {
            return false;
        }

        var candidates = ws.OverwriteSections.Where(s => IsExampleCandidate(s, target)).ToList();
        var indirectMatcher = CreateIndirectConsumerApiMatcher(consumerApiSession);
        return candidates.Any(section => ValidateExampleQuality(section, target, new List<string>(), indirectMatcher).Valid);
    }

    public static bool NamespaceExplainsFamily(string namespaceUid, string anchorUid,
        Dictionary<string, string> namespacePages, ValidationWorkspace ws)
    {
        if (!namespacePages.TryGetValue(namespaceUid, out var page))
        {
            return false;
        }

        var text = ws.ReadMarkdown(page);
        var (_, body) = SplitFrontMatter(text);
        var anchorName = SimpleNameFromUid(anchorUid);
        var namesAnchor = body.Contains(anchorName, StringComparison.Ordinal);
        var explainsSelection = Regex.IsMatch(body,
            @"(?i)\b(?:choose|select|pick|which|differ|arity|overload|type parameter|specialization|when you need|use\s+\w+\s+when)\b",
            RegexOptions.None, TimeSpan.FromSeconds(5));
        return namesAnchor && explainsSelection;
    }

    public static void ApplySkippedFamilies(ApiModel api, List<SkippedFamily> families)
    {
        var covered = new HashSet<string>(
            families.Where(f => f.Valid).SelectMany(f => f.CoveredUids),
            StringComparer.Ordinal);
        if (covered.Count == 0)
        {
            return;
        }

        api.RequiredExampleTargets.RemoveAll(t => t.Kind == ApiTargetKind.Type && covered.Contains(t.Uid));
        foreach (var ns in api.Namespaces)
        {
            ns.RequiredExampleTargets.RemoveAll(t => t.Kind == ApiTargetKind.Type && covered.Contains(t.Uid));
        }
    }
}
