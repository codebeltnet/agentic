using System.Globalization;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxApiNaming;

namespace Codebelt.Agentic.Cli.DotnetDocfxDigest;

internal sealed record UidSelectorResolution(
    string? CanonicalSelector,
    string? CanonicalUid,
    bool IsExampleSelector,
    bool IsNamespaceUid,
    string? ErrorCode,
    string? ErrorMessage);

internal static class DocfxUidSelectors
{
    public static UidSelectorResolution ResolveSingleUidSelector(
        string rawSelector,
        HashSet<string> knownUids,
        HashSet<string> knownNamespaceUids,
        HashSet<string> knownExampleIds)
    {
        var selector = rawSelector.Trim();
        if (string.IsNullOrEmpty(selector))
        {
            return new UidSelectorResolution(null, null, false, false, "UID_SELECTOR_NOT_FOUND",
                "Empty --uid selector. Pass an exact DocFX UID or stable example identity (<uid>#<ordinal>).");
        }

        var hashIdx = selector.LastIndexOf('#');
        if (hashIdx >= 0)
        {
            var basePart = selector[..hashIdx].Trim();
            var ordPart = selector[(hashIdx + 1)..].Trim();
            if (string.IsNullOrEmpty(basePart) ||
                !int.TryParse(ordPart, NumberStyles.None, CultureInfo.InvariantCulture, out var ordinal) ||
                ordinal < 1)
            {
                return new UidSelectorResolution(null, null, true, false, "UID_SELECTOR_NOT_FOUND",
                    $"Invalid example selector '{selector}'. Expected '<uid>#<positive-ordinal>' (for example 'My.Namespace.MyType#1').");
            }

            var normalizedExampleSelector = $"{basePart}#{ordinal}";
            if (knownExampleIds.Contains(normalizedExampleSelector))
            {
                return new UidSelectorResolution(normalizedExampleSelector, basePart, true, false, null, null);
            }

            var ciExactExamples = knownExampleIds
                .Where(id => string.Equals(id, normalizedExampleSelector, StringComparison.OrdinalIgnoreCase))
                .OrderBy(id => id, StringComparer.Ordinal)
                .ToList();
            if (ciExactExamples.Count == 1)
            {
                var exactId = ciExactExamples[0];
                return new UidSelectorResolution(exactId, exactId[..exactId.LastIndexOf('#')], true, false, null, null);
            }
            if (ciExactExamples.Count > 1)
            {
                return new UidSelectorResolution(null, null, true, false, "UID_SELECTOR_AMBIGUOUS",
                    $"Example selector '{selector}' matched multiple example identities: {string.Join(", ", ciExactExamples)}. Pass an exact case-sensitive <uid>#<ordinal>.");
            }

            var ambiguousBaseMatches = FindNonExactUidMatches(basePart, knownUids)
                .Where(uid => knownExampleIds.Contains($"{uid}#{ordinal}"))
                .Select(uid => $"{uid}#{ordinal}")
                .OrderBy(id => id, StringComparer.Ordinal)
                .ToList();
            if (ambiguousBaseMatches.Count > 1)
            {
                return new UidSelectorResolution(null, null, true, false, "UID_SELECTOR_AMBIGUOUS",
                    $"Example selector '{selector}' matched multiple examples: {string.Join(", ", ambiguousBaseMatches)}. Pass an exact <uid>#<ordinal>.");
            }

            var availableForBase = knownExampleIds
                .Where(id => id.StartsWith(basePart + "#", StringComparison.OrdinalIgnoreCase))
                .OrderBy(id => id, StringComparer.Ordinal)
                .ToList();
            string hint;
            if (availableForBase.Count > 0)
            {
                hint = $" Available example identities for '{basePart}': {string.Join(", ", availableForBase)}.";
            }
            else if (ambiguousBaseMatches.Count == 1)
            {
                hint = $" Did you mean '{ambiguousBaseMatches[0]}'?";
            }
            else
            {
                hint = string.Empty;
            }
            return new UidSelectorResolution(null, null, true, false, "UID_SELECTOR_NOT_FOUND",
                $"Example selector '{selector}' did not match any in-repository example.{hint}");
        }

        // Exact ordinal UID match.
        if (knownUids.Contains(selector))
        {
            return new UidSelectorResolution(selector, selector, false, knownNamespaceUids.Contains(selector), null, null);
        }

        // Case-insensitive exact UID match.
        var ciMatches = knownUids
            .Where(u => string.Equals(u, selector, StringComparison.OrdinalIgnoreCase))
            .OrderBy(u => u, StringComparer.Ordinal)
            .ToList();
        if (ciMatches.Count == 1)
        {
            var matchedUid = ciMatches[0];
            return new UidSelectorResolution(matchedUid, matchedUid, false, knownNamespaceUids.Contains(matchedUid), null, null);
        }
        if (ciMatches.Count > 1)
        {
            return new UidSelectorResolution(null, null, false, false, "UID_SELECTOR_AMBIGUOUS",
                $"UID selector '{selector}' matched multiple UIDs differing only by case: {string.Join(", ", ciMatches)}. Pass an exact case-sensitive UID.");
        }

        // Check non-exact matches (arity-stripped base, dot-segment suffix, simple name) to reject ambiguity cleanly.
        var nearMatches = FindNonExactUidMatches(selector, knownUids);
        if (nearMatches.Count > 1)
        {
            return new UidSelectorResolution(null, null, false, false, "UID_SELECTOR_AMBIGUOUS",
                $"UID selector '{selector}' is ambiguous and matched {nearMatches.Count} UIDs: {string.Join(", ", nearMatches.Take(10))}{(nearMatches.Count > 10 ? ", ..." : string.Empty)}. Pass the exact fully qualified DocFX UID.");
        }

        var suggestion = nearMatches.Count == 1
            ? $" Did you mean exact UID '{nearMatches[0]}'?"
            : string.Empty;
        return new UidSelectorResolution(null, null, false, false, "UID_SELECTOR_NOT_FOUND",
            $"UID selector '{selector}' did not match any public API UID or authored DocFX overwrite UID.{suggestion}");
    }

    public static List<string> FindNonExactUidMatches(string selector, HashSet<string> knownUids)
    {
        var matches = new HashSet<string>(StringComparer.Ordinal);
        foreach (var uid in knownUids)
        {
            var (baseKey, arity) = SplitAritySuffix(uid);
            if (arity > 0 && string.Equals(baseKey, selector, StringComparison.OrdinalIgnoreCase))
            {
                matches.Add(uid);
                continue;
            }

            if (uid.EndsWith("." + selector, StringComparison.OrdinalIgnoreCase))
            {
                matches.Add(uid);
                continue;
            }

            var simple = SimpleNameFromUid(uid);
            if (string.Equals(simple, selector, StringComparison.OrdinalIgnoreCase))
            {
                matches.Add(uid);
            }
        }

        return matches.OrderBy(u => u, StringComparer.Ordinal).ToList();
    }
}
