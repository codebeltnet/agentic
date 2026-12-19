using System.Text.RegularExpressions;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxApiNaming;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxConfigLayout;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxMarkdownParser;

namespace Codebelt.Agentic.Cli.DotnetDocfxDigest;

internal sealed record ExtensionMethodInfo(string MethodName, string DisplayName, string ExtendedType, string DeclaringClass);

internal sealed record ExtensionTableRow(string TypeDisplay, List<string> Methods);

internal sealed record ApiTargetInfo(string Uid, string Namespace, ApiTargetKind Kind, string DisplayName, string? DeclaringTypeUid = null);

internal enum ApiTargetKind
{
    Type,
    ExtensionMethod
}

internal enum ApiModelSource
{
    DocfxYaml,
    SourceScan,
    BuildBacked
}

internal sealed class NamespaceInfo(string name)
{
    public string Name { get; } = name;
    public HashSet<string> TypeUids { get; } = new(StringComparer.Ordinal);
    public List<ApiTargetInfo> RequiredExampleTargets { get; } = new();
    public List<ExtensionMethodInfo> ExtensionMethods { get; } = new();
    public bool HasCSharp14ExtensionBlocks { get; set; }
}

internal sealed record ApiModel(List<NamespaceInfo> Namespaces, List<ApiTargetInfo> RequiredExampleTargets);

internal static class DocfxNamespaceAndXrefValidator
{
    // xref link detection: [label](xref:UID) and <xref:UID> patterns in DocFX markdown.
    private static readonly Regex XrefMarkdownLinkRegex = new(
        @"\[(?:[^\]]*)\]\(xref:([^)\s]+)\)",
        RegexOptions.CultureInvariant | RegexOptions.Compiled,
        TimeSpan.FromSeconds(5));
    private static readonly Regex XrefInlineTagRegex = new(
        @"<xref:([^>\s]+)>",
        RegexOptions.CultureInvariant | RegexOptions.Compiled,
        TimeSpan.FromSeconds(5));

    public static void ValidateNamespacePage(string repoRoot, string page, string text, NamespaceInfo ns, Report report,
        List<(string Namespace, string Path, string Fingerprint)>? proseFingerprints = null,
        HashSet<string>? globalExtensionMethodBaseNames = null)
    {
        var rel = Rel(repoRoot, page);
        if (string.IsNullOrEmpty(text))
        {
            report.Errors.Add(new Diagnostic("NAMESPACE_PAGE_MISSING", rel, ns.Name, "Unable to read namespace page."));
            return;
        }

        var (frontMatter, body) = SplitFrontMatter(text);
        var namespaceBody = TrimNamespaceBody(body);

        // uid
        var uid = ReadYamlScalar(frontMatter, "uid");
        if (uid is null)
        {
            report.Errors.Add(new Diagnostic("NAMESPACE_UID_MISSING", rel, ns.Name,
                $"Namespace page is missing a 'uid' in its DocFX overwrite front matter."));
        }
        else if (!string.Equals(uid, ns.Name, StringComparison.Ordinal))
        {
            report.Errors.Add(new Diagnostic("NAMESPACE_UID_MISMATCH", rel, ns.Name,
                $"Namespace page uid '{uid}' does not match the namespace '{ns.Name}'."));
        }

        // summary
        if (ReadYamlScalar(frontMatter, "summary") is null)
        {
            report.Errors.Add(new Diagnostic("NAMESPACE_SUMMARY_MISSING", rel, ns.Name,
                "Namespace page front matter is missing a 'summary' key (expected 'summary: *content')."));
        }

        ValidateNamespacePageOwnership(page, rel, text, ns, report);

        // Concept-led namespace prose. A namespace inventory is useful reference material, but it
        // is not a developer-facing overview unless it explains when to use the surface and where
        // a newcomer should begin.
        var proseParagraphs = ExtractNamespaceProseParagraphs(namespaceBody);
        if (proseParagraphs.Count == 0)
        {
            report.Errors.Add(new Diagnostic("NAMESPACE_FLYIN_MISSING", rel, ns.Name,
                "Namespace page has no human-written fly-in paragraph, or contains only placeholder text."));
        }
        else
        {
            var firstParagraph = proseParagraphs[0];
            var laterParagraphs = proseParagraphs.Skip(1).ToList();
            var prose = string.Join(" ", proseParagraphs.Take(3));
            if (IsInventoryOnlyNamespaceProse(firstParagraph))
            {
                report.Errors.Add(new Diagnostic("NAMESPACE_PROSE_INVENTORY_ONLY", rel, ns.Name,
                    "The namespace overview only inventories types or extension methods. Rewrite the opening around the developer problem it solves, the outcome it enables, and when a consumer should use it."));
            }

            // Append-only repair: a weak inventory-led opening was left intact while the real usage
            // or start-here guidance was tacked on in a later paragraph. The opening must be rewritten
            // around the developer problem rather than patched beneath, even when the lead contains a
            // generic verb such as "enable" or "provide".
            if (IsInventoryLedOpening(firstParagraph) && !HasNamespaceProblemFraming(firstParagraph) &&
                laterParagraphs.Any(p => HasNamespaceUsageGuidance(p) || HasNamespaceStartHereGuidance(p)))
            {
                report.Errors.Add(new Diagnostic("NAMESPACE_APPEND_ONLY_REPAIR", rel, ns.Name,
                    "The opening paragraph still leads with a type inventory while usage or start-here guidance is appended in a later paragraph. Rewrite the opening cohesively around the developer problem and outcome instead of leaving the weak lead intact beneath an appended sentence."));
            }

            if (!HasNamespaceUsageGuidance(prose))
            {
                report.Errors.Add(new Diagnostic("NAMESPACE_USAGE_GUIDANCE_MISSING", rel, ns.Name,
                    "The namespace overview does not explain when or why a developer should use this API surface. Add concrete usage guidance grounded in source, tests, or package documentation."));
            }

            var surfaceSize = ns.RequiredExampleTargets.Count + ns.ExtensionMethods.Count;
            if (surfaceSize > 1 && !HasNamespaceStartHereGuidance(prose))
            {
                report.Errors.Add(new Diagnostic("NAMESPACE_START_HERE_MISSING", rel, ns.Name,
                    "The namespace exposes multiple public entry points but does not direct a newcomer to a useful starting type or method. Name the API to start with and distinguish the nearby alternatives."));
            }

            var skeleton = NormalizeProseSkeleton(prose);
            if (proseFingerprints is not null && skeleton.Length >= 40)
            {
                proseFingerprints.Add((ns.Name, rel, "lexical:" + skeleton));
                var rhetoricalSkeleton = NormalizeNamespaceRhetoricalSkeleton(prose);
                if (rhetoricalSkeleton is not null)
                {
                    proseFingerprints.Add((ns.Name, rel, "rhetorical:" + rhetoricalSkeleton));
                }
            }
        }

        // availability
        if (!HasAvailability(namespaceBody))
        {
            report.Errors.Add(new Diagnostic("AVAILABILITY_MISSING", rel, ns.Name,
                "Namespace page has no availability information (expected an availability include or explicit 'Availability:' text)."));
        }

        // extension members
        if (ns.ExtensionMethods.Count > 0)
        {
            ValidateExtensionSection(rel, namespaceBody, ns, report, globalExtensionMethodBaseNames ?? []);
        }
    }

    internal static void ValidateNamespacePageOwnership(string page, string rel, string text, NamespaceInfo ns, Report report)
    {
        var sections = ExtractOverwriteSections(page, text);
        if (sections.Count <= 1)
        {
            return;
        }

        var embedded = sections.Skip(1).ToList();
        var offendingUids = embedded.Select(section => $"`{section.Uid}`")
            .Distinct(StringComparer.Ordinal)
            .Take(6)
            .ToList();
        var remaining = embedded.Select(section => section.Uid).Distinct(StringComparer.Ordinal).Count() - offendingUids.Count;
        var suffix = remaining > 0 ? $" and {remaining} more" : string.Empty;
        report.Errors.Add(new Diagnostic("NAMESPACE_EMBEDDED_OVERWRITE_SECTION", rel, ns.Name,
            $"Namespace page `{ns.Name}` contains additional overwrite section(s) after the namespace overview ({string.Join(", ", offendingUids)}{suffix}). " +
            "Keep namespace overview files single-UID and namespace-scoped. Move type/member `uid:` / `example:` mappings to readable files under `api/types/`, " +
            "typically the declaring extension class page, instead of appending them after `Extension Members`."));
    }

    internal static void ValidateExtensionSection(string rel, string body, NamespaceInfo ns, Report report, HashSet<string> globalExtensionMethodBaseNames)
    {
        var sectionMatch = Regex.Match(body, @"(?im)^#{2,4}\s+Extension\s+Members\s*$", RegexOptions.None, TimeSpan.FromSeconds(5));
        if (!sectionMatch.Success)
        {
            report.Errors.Add(new Diagnostic("EXTENSION_SECTION_MISSING", rel, ns.Name,
                $"Namespace {ns.Name} exposes public extension methods but the page has no 'Extension Members' section."));
            return;
        }

        var section = body[sectionMatch.Index..];
        // Stop at the next heading of equal-or-higher level.
        var nextHeading = Regex.Match(section[sectionMatch.Length..], @"(?im)^#{1,4}\s+\S", RegexOptions.None, TimeSpan.FromSeconds(5));
        if (nextHeading.Success)
        {
            section = section[..(sectionMatch.Length + nextHeading.Index)];
        }

        if (!Regex.IsMatch(section, @"\|\s*Type\s*\|\s*Ext\s*\|\s*Methods\s*\|", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(5)))
        {
            report.Errors.Add(new Diagnostic("EXTENSION_TABLE_MISSING", rel, ns.Name,
                $"The 'Extension Members' section for namespace {ns.Name} is missing the '|Type|Ext|Methods|' table header."));
            return;
        }

        // Validate that data rows use the correct ⬇️ emoji (U+2B07 U+FE0F) in the Ext column.
        // A missing or mojibake-encoded emoji passes the table-header check but renders incorrectly.
        bool dataRowChecked = false;
        foreach (Match row in Regex.Matches(section, @"^\|([^|\r\n]+)\|([^|\r\n]+)\|([^|\r\n]+)\|", RegexOptions.Multiline, TimeSpan.FromSeconds(5)))
        {
            var extCell = row.Groups[2].Value.Trim();
            // Skip the header row and separator rows.
            if (extCell.Equals("Ext", StringComparison.OrdinalIgnoreCase) ||
                Regex.IsMatch(extCell, @"^[\-: ]+$", RegexOptions.None, TimeSpan.FromSeconds(5)))
            {
                continue;
            }

            dataRowChecked = true;
            if (!extCell.Contains('\u2B07'))
            {
                report.Errors.Add(new Diagnostic("EXTENSION_TABLE_ENCODING", rel, ns.Name,
                    $"A data row in the 'Extension Members' table for namespace {ns.Name} is missing the ⬇️ (U+2B07) " +
                    $"character in the Ext column. Either the emoji is absent or it has been corrupted through an ANSI/OEM " +
                    $"encoding round-trip (mojibake). Use the literal ⬇️ character: |TypeName|⬇️|MethodName|. " +
                    $"Do not use HTML entities, Unicode escapes, or text substitutes. " +
                    $"If the file was recently written by PowerShell, check for ENCODING_CORRUPTION and restore with git checkout."));
                break;
            }
        }

        if (!dataRowChecked && ns.ExtensionMethods.Count > 0)
        {
            report.Errors.Add(new Diagnostic("EXTENSION_TABLE_MISSING", rel, ns.Name,
                $"The 'Extension Members' table for namespace {ns.Name} has a header row but no data rows listing extension methods."));
            return;
        }

        var tableRows = ParseExtensionTableRows(section);
        var rowsByType = tableRows
            .GroupBy(row => NormalizeTypeDisplay(row.TypeDisplay), StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.ToList(), StringComparer.Ordinal);
        var expectedMethodsByType = ns.ExtensionMethods
            .GroupBy(method => NormalizeTypeDisplay(method.ExtendedType), StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.ToList(), StringComparer.Ordinal);
        var expectedMethodBaseNames = new HashSet<string>(
            ns.ExtensionMethods.Select(method => method.MethodName),
            StringComparer.Ordinal);

        foreach (var row in tableRows)
        {
            expectedMethodsByType.TryGetValue(NormalizeTypeDisplay(row.TypeDisplay), out var expectedForType);
            if (expectedForType is null)
            {
                continue;
            }

            foreach (var actualMethod in row.Methods)
            {
                var actualBaseName = MethodBaseName(actualMethod);
                var matchesExpectedForType = expectedForType.Any(expected =>
                    string.Equals(NormalizeMethodDisplay(actualMethod), NormalizeMethodDisplay(expected.DisplayName), StringComparison.Ordinal));
                if (matchesExpectedForType || expectedMethodBaseNames.Contains(actualBaseName) || globalExtensionMethodBaseNames.Contains(actualBaseName))
                {
                    continue;
                }

                report.Errors.Add(new Diagnostic("EXTENSION_METHOD_UNKNOWN", rel, ns.Name,
                    $"The 'Extension Members' table for namespace {ns.Name} lists `{actualMethod}` under `{row.TypeDisplay}`, but no public extension method with that name exists in the namespace API model. Remove the invented method name or replace it with a source-backed public extension method."));
            }
        }

        foreach (var expectedTypeGroup in ns.ExtensionMethods.GroupBy(method => NormalizeTypeDisplay(method.ExtendedType), StringComparer.Ordinal))
        {
            var expectedMethods = expectedTypeGroup.ToList();
            var expectedTypeDisplay = expectedMethods[0].ExtendedType;
            if (!rowsByType.TryGetValue(expectedTypeGroup.Key, out var matchingRows))
            {
                if (TryUnwrapDecoratorDisplay(expectedTypeDisplay, out var wrappedTypeDisplay) &&
                    rowsByType.TryGetValue(NormalizeTypeDisplay(wrappedTypeDisplay), out var collapsedRows))
                {
                    var overlapping = expectedMethods
                        .Where(expected => collapsedRows.Any(row =>
                            row.Methods.Any(actual => string.Equals(MethodBaseName(actual), expected.MethodName, StringComparison.Ordinal))))
                        .ToList();
                    if (overlapping.Count > 0)
                    {
                        var actualRows = collapsedRows
                            .Select(row => $"`{row.TypeDisplay}`")
                            .Distinct(StringComparer.Ordinal)
                            .ToList();
                        var affectedMethods = overlapping
                            .Select(method => $"`{method.DisplayName}`")
                            .Distinct(StringComparer.Ordinal)
                            .Take(6)
                            .ToList();
                        var remaining = overlapping
                            .Select(method => method.DisplayName)
                            .Distinct(StringComparer.Ordinal)
                            .Count() - affectedMethods.Count;
                        var suffix = remaining > 0 ? $" and {remaining} more" : string.Empty;
                        report.Errors.Add(new Diagnostic("EXTENSION_RECEIVER_MISMATCH", rel, ns.Name,
                            $"Extension members that extend `{expectedTypeDisplay}` are listed under {string.Join(", ", actualRows)} in the 'Extension Members' table for namespace {ns.Name}. Keep the actual decorated receiver signature in the Type column instead of collapsing it to the wrapped type. Affected methods: {string.Join(", ", affectedMethods)}{suffix}."));
                    }
                }

                foreach (var expected in expectedMethods)
                {
                    if (HasGenericMethodSignature(expected.DisplayName) &&
                        SectionContainsMethodBase(section, expected.MethodName) &&
                        !SectionContainsMethodDisplay(section, expected.DisplayName))
                    {
                        report.Errors.Add(new Diagnostic("EXTENSION_METHOD_SIGNATURE_MISSING", rel, ns.Name,
                            $"Extension method `{expected.DisplayName}` (extending {expected.ExtendedType}) is listed without its generic signature in the 'Extension Members' table for namespace {ns.Name}. Preserve method type parameters in the Methods column, for example `{expected.DisplayName}` instead of bare `{expected.MethodName}`."));
                        continue;
                    }

                    if (!SectionContainsMethodBase(section, expected.MethodName))
                    {
                        report.Errors.Add(new Diagnostic("EXTENSION_METHOD_MISSING", rel, ns.Name,
                            $"Extension method `{expected.DisplayName}` (extending {expected.ExtendedType}) is not listed in the 'Extension Members' table for namespace {ns.Name}."));
                    }
                }

                continue;
            }

            foreach (var expected in expectedMethods)
            {
                if (matchingRows.Any(row =>
                        row.Methods.Any(actual =>
                            string.Equals(NormalizeMethodDisplay(actual), NormalizeMethodDisplay(expected.DisplayName), StringComparison.Ordinal))))
                {
                    continue;
                }

                if (HasGenericMethodSignature(expected.DisplayName) &&
                    matchingRows.Any(row =>
                        row.Methods.Any(actual => string.Equals(MethodBaseName(actual), expected.MethodName, StringComparison.Ordinal))))
                {
                    report.Errors.Add(new Diagnostic("EXTENSION_METHOD_SIGNATURE_MISSING", rel, ns.Name,
                        $"Extension method `{expected.DisplayName}` (extending {expected.ExtendedType}) is listed without its generic signature in the 'Extension Members' table for namespace {ns.Name}. Preserve method type parameters in the Methods column, for example `{expected.DisplayName}` instead of bare `{expected.MethodName}`."));
                    continue;
                }

                if (!SectionContainsMethodBase(section, expected.MethodName))
                {
                    report.Errors.Add(new Diagnostic("EXTENSION_METHOD_MISSING", rel, ns.Name,
                        $"Extension method `{expected.DisplayName}` (extending {expected.ExtendedType}) is not listed in the 'Extension Members' table for namespace {ns.Name}."));
                }
            }
        }
    }

    internal static List<ExtensionTableRow> ParseExtensionTableRows(string section)
    {
        var rows = new List<ExtensionTableRow>();
        foreach (Match row in Regex.Matches(section, @"^\|([^|\r\n]+)\|([^|\r\n]+)\|([^|\r\n]+)\|", RegexOptions.Multiline, TimeSpan.FromSeconds(5)))
        {
            var typeCell = row.Groups[1].Value.Trim();
            var extCell = row.Groups[2].Value.Trim();
            var methodCell = row.Groups[3].Value.Trim();
            if (Regex.IsMatch(typeCell, @"^[\-: ]+$", RegexOptions.None, TimeSpan.FromSeconds(5)) ||
                extCell.Equals("Ext", StringComparison.OrdinalIgnoreCase) ||
                Regex.IsMatch(extCell, @"^[\-: ]+$", RegexOptions.None, TimeSpan.FromSeconds(5)))
            {
                continue;
            }

            var methods = Regex.Matches(methodCell, @"`(?<name>[^`]+)`", RegexOptions.None, TimeSpan.FromSeconds(5))
                .Cast<Match>()
                .Select(match => match.Groups["name"].Value.Trim())
                .Where(name => name.Length > 0)
                .ToList();
            if (methods.Count == 0)
            {
                methods = methodCell.Split(',')
                    .Select(part => part.Trim())
                    .Where(part => part.Length > 0)
                    .ToList();
            }

            rows.Add(new ExtensionTableRow(typeCell, methods));
        }

        return rows;
    }

    internal static bool HasGenericMethodSignature(string methodDisplayName)
    {
        return methodDisplayName.Contains('<');
    }

    internal static bool SectionContainsMethodBase(string section, string methodName)
    {
        return Regex.IsMatch(section, "`" + Regex.Escape(methodName) + @"[`(]", RegexOptions.None, TimeSpan.FromSeconds(5));
    }

    internal static bool SectionContainsMethodDisplay(string section, string methodDisplayName)
    {
        return Regex.IsMatch(section, "`" + Regex.Escape(methodDisplayName) + @"`", RegexOptions.None, TimeSpan.FromSeconds(5));
    }

    internal static string NormalizeTypeDisplay(string typeDisplay)
    {
        return Regex.Replace(SimplifyTypeReference(typeDisplay), @"\s+", string.Empty, RegexOptions.None, TimeSpan.FromSeconds(5));
    }

    internal static string NormalizeMethodDisplay(string methodDisplayName)
    {
        var trimmed = methodDisplayName.Trim();
        var genericStart = trimmed.IndexOf('<');
        if (genericStart < 0)
        {
            return MethodBaseName(trimmed);
        }

        return MethodBaseName(trimmed) + NormalizeGenericArgumentList(trimmed[genericStart..]);
    }

    internal static string MethodBaseName(string methodDisplayName)
    {
        var trimmed = methodDisplayName.Trim();
        var genericStart = trimmed.IndexOf('<');
        return genericStart >= 0 ? trimmed[..genericStart].Trim() : trimmed;
    }

    internal static bool TryUnwrapDecoratorDisplay(string typeDisplay, out string wrappedTypeDisplay)
    {
        const string prefix = "IDecorator<";
        wrappedTypeDisplay = string.Empty;
        var trimmed = typeDisplay.Trim();
        if (!trimmed.StartsWith(prefix, StringComparison.Ordinal) || !trimmed.EndsWith('>'))
        {
            return false;
        }

        wrappedTypeDisplay = trimmed[prefix.Length..^1].Trim();
        return wrappedTypeDisplay.Length > 0;
    }

    internal static List<string> ExtractNamespaceProseParagraphs(string body)
    {
        var paragraphs = new List<string>();
        var current = new List<string>();
        var inFence = false;

        void Flush()
        {
            if (current.Count == 0)
            {
                return;
            }

            var paragraph = string.Join(" ", current).Trim();
            current.Clear();
            if (paragraph.Length >= 20 &&
                !paragraph.Contains("...", StringComparison.Ordinal) &&
                !paragraph.Contains("TODO", StringComparison.OrdinalIgnoreCase) &&
                !paragraph.EndsWith("contains types that", StringComparison.OrdinalIgnoreCase))
            {
                paragraphs.Add(paragraph);
            }
        }

        foreach (var raw in body.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith("```", StringComparison.Ordinal))
            {
                Flush();
                inFence = !inFence;
                continue;
            }

            if (inFence)
            {
                continue;
            }

            if (line.Length == 0)
            {
                Flush();
                continue;
            }

            if (line.StartsWith('#') || line.StartsWith('|') || line.StartsWith("[!INCLUDE", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("---", StringComparison.Ordinal) || line.StartsWith("<!--", StringComparison.Ordinal) ||
                line.StartsWith("Availability:", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("Complements:", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("Related:", StringComparison.OrdinalIgnoreCase))
            {
                Flush();
                continue;
            }

            current.Add(line);
        }

        Flush();
        return paragraphs;
    }

    internal static string TrimNamespaceBody(string body)
    {
        var nextOverwrite = Regex.Match(body, @"(?im)^---\s*$\nuid\s*:", RegexOptions.None, TimeSpan.FromSeconds(5));
        return nextOverwrite.Success ? body[..nextOverwrite.Index] : body;
    }

    internal static bool IsInventoryOnlyNamespaceProse(string paragraph)
    {
        return Regex.IsMatch(paragraph,
            @"(?i)^(?:the\s+)?(?:`?[\w.]+`?\s+)?namespace\s+(?:contains|provides|includes|exposes|groups|collects)\b",
            RegexOptions.None, TimeSpan.FromSeconds(5)) &&
               !HasNamespaceUsageGuidance(paragraph);
    }

    // An inventory-led opening begins by listing what the surface holds ("contains types",
    // "provides helpers", "the X namespace exposes ..."). This is independent of generic guidance
    // verbs, so it still matches a lead that ends with "... to enable Y".
    internal static bool IsInventoryLedOpening(string paragraph)
    {
        var firstSentence = Regex.Match(paragraph, @"^(.*?[.!?])(?:\s|$)", RegexOptions.None, TimeSpan.FromSeconds(5)).Groups[1].Value;
        if (string.IsNullOrEmpty(firstSentence))
        {
            firstSentence = paragraph;
        }

        return Regex.IsMatch(firstSentence,
            @"(?i)^(?:the\s+)?(?:`?[\w.]+`?\s+)?namespace\s+(?:contains|provides|includes|exposes|groups|collects|offers|defines|holds)\b",
            RegexOptions.None, TimeSpan.FromSeconds(5)) ||
               Regex.IsMatch(firstSentence,
            @"(?i)\b(?:contains|provides|includes|exposes|groups|collects|offers|defines|holds)\s+(?:a\s+(?:set|collection|number|group)\s+of\s+)?(?:the\s+)?(?:types|classes|helpers?|members?|utilities|extension\s+methods|functionality|apis?|abstractions?)\b",
            RegexOptions.None, TimeSpan.FromSeconds(5));
    }

    // Problem framing means the opening explains the developer problem or outcome rather than the
    // surface contents: it leads with the reader's task ("use X when ...", "to ... without ...").
    internal static bool HasNamespaceProblemFraming(string paragraph)
    {
        var firstSentence = Regex.Match(paragraph, @"^(.*?[.!?])(?:\s|$)", RegexOptions.None, TimeSpan.FromSeconds(5)).Groups[1].Value;
        if (string.IsNullOrEmpty(firstSentence))
        {
            firstSentence = paragraph;
        }

        return !IsInventoryLedOpening(firstSentence) &&
               Regex.IsMatch(firstSentence,
                   @"(?i)\b(?:use\b|when\b|need\b|want\b|choose\b|prefer\b|reach for\b|so that\b|without having to\b|without\b|to\s+\w+\s+(?:a|an|the|your))\b",
                   RegexOptions.None, TimeSpan.FromSeconds(5));
    }

    // Collapses namespace prose to a sentence skeleton: inline code, identifiers, namespace names
    // and numbers become placeholders so two pages that share a mechanical template (only type names
    // substituted) normalize to the same value.
    internal static string NormalizeProseSkeleton(string prose)
    {
        var text = Regex.Replace(prose, @"`[^`]*`", " CODE ", RegexOptions.None, TimeSpan.FromSeconds(5));
        text = Regex.Replace(text, @"\b[A-Z][A-Za-z0-9_]*(?:\.[A-Z][A-Za-z0-9_]*)+\b", " QNAME ", RegexOptions.None, TimeSpan.FromSeconds(5));
        text = Regex.Replace(text, @"\b[A-Z][A-Za-z0-9_]{2,}\b", " NAME ", RegexOptions.None, TimeSpan.FromSeconds(5));
        text = Regex.Replace(text, @"\d+(?:\.\d+)?", " NUM ", RegexOptions.None, TimeSpan.FromSeconds(5));
        text = text.ToLowerInvariant();
        text = Regex.Replace(text, @"[^a-z ]", " ", RegexOptions.None, TimeSpan.FromSeconds(5));
        text = Regex.Replace(text, @"\s+", " ", RegexOptions.None, TimeSpan.FromSeconds(5)).Trim();
        return text;
    }

    // Detects the specific mass-authoring cadence that survived the broader lexical fingerprint:
    // "The X namespace helps you ..." followed by "Use it when ..." and "Start with Y ...".
    // The content words may differ completely, but repeating this three-part rhetorical frame across
    // even two unrelated namespaces reads as substituted boilerplate. Ordinary shared guidance such
    // as a standalone "Use X when ..." sentence does not produce this signature.
    internal static string? NormalizeNamespaceRhetoricalSkeleton(string prose)
    {
        var text = Regex.Replace(prose, @"`[^`]*`", " CODE ", RegexOptions.None, TimeSpan.FromSeconds(5));
        text = Regex.Replace(text, @"\s+", " ", RegexOptions.None, TimeSpan.FromSeconds(5)).Trim();
        var hasStartThen = Regex.IsMatch(text,
            @"(?i)(?:^|[.!?]\s+)(?:start|begin)\s+with\s+CODE\b[^.!?]{0,220}\bthen\b",
            RegexOptions.None, TimeSpan.FromSeconds(5));
        if (hasStartThen)
        {
            return "start-code-then-navigation";
        }

        var hasNamespaceHelpsLead = Regex.IsMatch(text,
            @"(?i)^(?:the\s+)?(?:CODE|[\w.]+)\s+namespace\s+helps\s+you\b",
            RegexOptions.None, TimeSpan.FromSeconds(5));
        var hasUseItWhen = Regex.IsMatch(text, @"(?i)(?:^|[.!?]\s+)use\s+it\s+when\b", RegexOptions.None, TimeSpan.FromSeconds(5));
        var hasConditionalStart = Regex.IsMatch(text,
            @"(?i)(?:^|[.!?]\s+)(?:start|begin)\s+with\s+CODE\b|(?:^|[.!?]\s+)if\s+you\b[^.!?]{0,160}\b(?:start|begin)\s+with\s+CODE\b",
            RegexOptions.None, TimeSpan.FromSeconds(5));
        if (hasNamespaceHelpsLead && hasUseItWhen && hasConditionalStart)
        {
            return "namespace-helps-you|use-it-when|conditional-start-code";
        }

        return null;
    }

    public static void ValidateNamespaceProseRepetition(
        List<(string Namespace, string Path, string Fingerprint)> proseFingerprints, Report report)
    {
        foreach (var group in proseFingerprints
                     .GroupBy(entry => entry.Fingerprint, StringComparer.Ordinal)
                     .Where(group => group.Select(entry => entry.Namespace).Distinct(StringComparer.Ordinal).Count() >=
                         (group.Key.StartsWith("rhetorical:", StringComparison.Ordinal) ? 2 : 3)))
        {
            var namespaces = group.Select(entry => entry.Namespace)
                .Distinct(StringComparer.Ordinal)
                .OrderBy(name => name, StringComparer.Ordinal)
                .ToList();
            foreach (var entry in group.GroupBy(e => e.Path, StringComparer.OrdinalIgnoreCase).Select(g => g.First()))
            {
                report.Errors.Add(new Diagnostic("NAMESPACE_PROSE_TEMPLATE_REPETITION", entry.Path, entry.Namespace,
                    $"This namespace overview shares a normalized {(group.Key.StartsWith("rhetorical:", StringComparison.Ordinal) ? "rhetorical frame" : "prose skeleton")} with {namespaces.Count - 1} other namespace page(s) ({string.Join(", ", namespaces.Where(n => !string.Equals(n, entry.Namespace, StringComparison.Ordinal)))}). Write each opening from the namespace's own purpose instead of a substituted template."));
            }
        }
    }

    internal static bool HasNamespaceUsageGuidance(string prose)
    {
        return Regex.IsMatch(prose,
            @"(?i)\b(?:use(?:ful)?\b|when\b|choose\b|prefer\b|reach for\b|designed for\b|suited for\b|helps?\b|enables?\b|lets?\s+you\b|so that\b|without having to\b)",
            RegexOptions.None, TimeSpan.FromSeconds(5));
    }

    internal static bool HasNamespaceStartHereGuidance(string prose)
    {
        return Regex.IsMatch(prose,
            @"(?i)\b(?:start with|begin with|entry point|first reach for|reach for|choose|prefer|use\s+`?[A-Z][A-Za-z0-9_]*(?:<[^>]+>)?`?\s+(?:to|when|for|as))\b",
            RegexOptions.None, TimeSpan.FromSeconds(5));
    }

    internal static bool HasAvailability(string body)
    {
        if (body.Contains("[!INCLUDE", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return Regex.IsMatch(body, @"(?im)^\s*Availability\s*:", RegexOptions.None, TimeSpan.FromSeconds(5));
    }

    public static void ValidateApiIncludePlacement(
        string repoRoot,
        string docfxWorkspace,
        IReadOnlyList<string> markdownFiles,
        Func<string, string> readMarkdown,
        Report report)
    {
        var apiRoot = Path.GetFullPath(Path.Combine(docfxWorkspace, "api"))
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var namespacesRoot = Path.GetFullPath(Path.Combine(docfxWorkspace, "api", "namespaces"))
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;

        foreach (var md in markdownFiles)
        {
            var fullPath = Path.GetFullPath(md);
            if (!fullPath.StartsWith(apiRoot, StringComparison.OrdinalIgnoreCase))
            {
                // Rule applies strictly under .docfx/api/; Markdown outside .docfx/api/ is allowed to use includes freely.
                continue;
            }

            var isNamespace = fullPath.StartsWith(namespacesRoot, StringComparison.OrdinalIgnoreCase);
            var text = readMarkdown(md);
            if (!text.Contains("[!INCLUDE", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var afterExamples = false;
            foreach (var (line, offset, fenceInfo) in ScanMarkdownLines(text))
            {
                afterExamples |= IsExampleHeading(line) || fenceInfo is "cs" or "csharp";
                if ((isNamespace && !afterExamples) ||
                    !Regex.IsMatch(line, @"(?<!\\)\[!INCLUDE[ \t]+\[[^\]\r\n]*\]\([^)\r\n]+\)\]", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(5)))
                {
                    continue;
                }

                var placement = isNamespace ? "after the examples begin" : "outside `api/namespaces/`";
                report.Errors.Add(new Diagnostic(
                    "API_INCLUDE_OUTSIDE_NAMESPACES",
                    Rel(repoRoot, md),
                    null,
                    $"Line {offset + 1} uses a `[!INCLUDE ...]` directive {placement}. " +
                    "Under `.docfx/api/`, directives are only allowed before examples on namespace overview pages."));
                break;
            }
        }
    }

    /// <summary>
    /// Scans all DocFX Markdown files for <c>xref:</c> links that point to method or member UIDs.
    /// Such links do not resolve outside a DocFX build (GitHub, NuGet README, and other Markdown
    /// renderers render them as broken links) and must be replaced with absolute anchor URLs
    /// built from the deployed site's <c>xrefmap.yml</c>.
    /// </summary>
    public static void ValidateXrefMemberLinks(
        string repoRoot,
        IReadOnlyList<string> markdownFiles,
        Func<string, string> readMarkdown,
        string? siteBaseUrl,
        ApiModel api,
        ApiModelSource apiModelSource,
        Report report)
    {
        // On the build-backed path, build a UID lookup so we can also flag non-method member UIDs
        // (properties, fields, events) that are not types or namespaces in the discovered API.
        var knownTypeUids = new HashSet<string>(StringComparer.Ordinal);
        var knownNamespaceUids = new HashSet<string>(StringComparer.Ordinal);
        if (apiModelSource == ApiModelSource.BuildBacked)
        {
            foreach (var ns in api.Namespaces)
            {
                knownNamespaceUids.Add(ns.Name);
                foreach (var uid in ns.TypeUids)
                {
                    knownTypeUids.Add(uid);
                }
            }
        }

        // Track (relPath, uid) pairs so the same broken xref in the same file is reported once.
        var seen = new HashSet<(string, string)>();

        foreach (var md in markdownFiles)
        {
            var text = readMarkdown(md);
            if (string.IsNullOrEmpty(text))
            {
                continue;
            }

            var rel = Rel(repoRoot, md);

            // [label](xref:UID) — standard Markdown link with xref protocol.
            foreach (Match m in XrefMarkdownLinkRegex.Matches(text))
            {
                var uid = m.Groups[1].Value.Trim();
                if (seen.Add((rel, uid)) && IsXrefMemberUid(uid, knownTypeUids, knownNamespaceUids, apiModelSource))
                {
                    EmitXrefMemberLinkDiagnostic(rel, uid, m.Value, siteBaseUrl, report);
                }
            }

            // <xref:UID> — inline DocFX xref tag (supports literal parentheses in the UID).
            foreach (Match m in XrefInlineTagRegex.Matches(text))
            {
                var uid = m.Groups[1].Value.Trim();
                if (seen.Add((rel, uid)) && IsXrefMemberUid(uid, knownTypeUids, knownNamespaceUids, apiModelSource))
                {
                    EmitXrefMemberLinkDiagnostic(rel, uid, m.Value, siteBaseUrl, report);
                }
            }
        }
    }

    /// <summary>
    /// Returns <see langword="true"/> when the xref UID refers to a method or other member (not a
    /// type or namespace) and will therefore produce a broken link outside a DocFX build.
    /// </summary>
    internal static bool IsXrefMemberUid(
        string uid,
        HashSet<string> knownTypeUids,
        HashSet<string> knownNamespaceUids,
        ApiModelSource apiModelSource)
    {
        if (string.IsNullOrEmpty(uid))
        {
            return false;
        }

        // Method UIDs always contain '(' (literal or URL-encoded) — reliably detectable without
        // the API model and always broken outside a DocFX build.
        if (uid.Contains('(') || uid.Contains("%28", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // On the build-backed path, also flag dotted UIDs that are not known types or namespaces.
        // A UID with at least two segments that resolves to neither a type nor a namespace is
        // a property, field, event, or parameterless method reference.
        if (apiModelSource == ApiModelSource.BuildBacked &&
            uid.Contains('.') &&
            !knownTypeUids.Contains(uid) &&
            !knownNamespaceUids.Contains(uid))
        {
            return true;
        }

        return false;
    }

    internal static void EmitXrefMemberLinkDiagnostic(
        string rel,
        string uid,
        string rawLink,
        string? siteBaseUrl,
        Report report)
    {
        string fixGuidance;
        if (siteBaseUrl is not null)
        {
            fixGuidance =
                $"Replace with an absolute anchor URL. " +
                $"Fetch `{siteBaseUrl}/xrefmap.yml`, find the entry where `uid: {uid}`, " +
                $"extract the `href` value, and construct: `[label]({siteBaseUrl}/{{href}})`. " +
                $"The `href` follows the pattern `api/TypePage.html#TypePage_Member_ParamTypes_` " +
                $"with namespace and type dots, parentheses, and commas replaced by underscores.";
        }
        else
        {
            fixGuidance =
                $"Replace with an absolute anchor URL. " +
                $"Fetch `xrefmap.yml` from the deployed docs site, find the entry where `uid: {uid}`, " +
                $"extract the `href` value, and construct `{{siteBaseUrl}}/{{href}}`. " +
                $"The `href` follows the pattern `api/TypePage.html#TypePage_Member_ParamTypes_` " +
                $"with dots, parentheses, and commas replaced by underscores. " +
                $"Set `build.sitemap.baseUrl` in `docfx.json` to enable site-aware resolution guidance.";
        }

        report.Errors.Add(new Diagnostic(
            "XREF_MEMBER_LINK",
            rel,
            null,
            $"Member-level `xref:` link `{rawLink}` (UID: `{uid}`) does not resolve outside a DocFX build. " +
            $"In GitHub, NuGet README, and other Markdown renderers, `xref:` links to method and member UIDs " +
            $"render as broken links rather than deep anchor links. " + fixGuidance,
            uid: uid,
            symbol: rawLink));
    }
}
