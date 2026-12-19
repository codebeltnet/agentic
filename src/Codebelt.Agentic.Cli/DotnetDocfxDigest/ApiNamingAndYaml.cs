using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Codebelt.Agentic.Cli.DotnetDocfxDigest;

internal sealed record YamlApiItem(string Uid, string? Type, string? Namespace, string? Name, string? Parent, string Syntax);

internal static class DocfxApiNaming
{
    private static readonly Regex SyntheticExtensionBlockUidMarkerRegex = new(
        @"(?:^|\.)(?:<[GM]>|\uF03C[GM]\uF03E|%3c[GM]%3e)(?:\$|%24)[0-9A-Fa-f]{8,}",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled,
        TimeSpan.FromSeconds(5));

    private static readonly HashSet<string> YamlBlockScalarIndicators = new(StringComparer.Ordinal)
    {
        ">", ">-", ">+", "|", "|-", "|+"
    };

    public static bool IsExampleRequiredKind(string yamlType, string syntax)
    {
        if (string.Equals(yamlType, "Interface", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (Regex.IsMatch(syntax, @"\bstatic\b"))
        {
            // Static containers are added separately only when they declare extension methods.
            return false;
        }

        if (Regex.IsMatch(syntax, @"\babstract\b"))
        {
            return false;
        }

        return true;
    }

    public static bool IsExampleRequiredSourceKind(string kind, string mods)
    {
        if (string.Equals(kind, "interface", StringComparison.Ordinal))
        {
            return false;
        }

        if (Regex.IsMatch(mods, @"\bstatic\b") || Regex.IsMatch(mods, @"\babstract\b"))
        {
            return false;
        }

        return true;
    }

    public static bool TryParseExtensionSignature(string syntax, out string extendedType, out string methodName, out string methodDisplayName)
    {
        extendedType = string.Empty;
        methodName = string.Empty;
        methodDisplayName = string.Empty;
        // Require 'public' as the leading visibility modifier so 'private', 'protected', and
        // 'internal' 'static' helpers with 'this' parameters are not surfaced as extension
        // methods. Implementation helpers in those visibility tiers are not part of the
        // documented public API and must not appear as required extension method targets.
        if (!Regex.IsMatch(syntax, @"\bpublic\s+([\w]+\s+)*?static\b", RegexOptions.None, TimeSpan.FromSeconds(5)))
        {
            return false;
        }

        var m = Regex.Match(syntax,
            @"\bpublic\s+([\w]+\s+)*?static\b[^\r\n{;=]*?\b(?<name>\w+)\s*(?<generic><[^>(]*>)?\s*\(\s*(?:\[[^\]]*\]\s*)*this\s+(?<ext>.+?)\s+\w+\s*(?:,|\))",
            RegexOptions.None,
            TimeSpan.FromSeconds(5));
        if (!m.Success)
        {
            return false;
        }

        methodName = m.Groups["name"].Value;
        methodDisplayName = ComposeMethodDisplayName(methodName, m.Groups["generic"].Value);
        extendedType = SimplifyTypeReference(m.Groups["ext"].Value);
        return true;
    }

    public static string ComposeMethodDisplayName(string methodName, string genericPart)
    {
        var normalizedGenericPart = NormalizeGenericArgumentList(genericPart);
        return normalizedGenericPart.Length == 0 ? methodName : methodName + normalizedGenericPart;
    }

    public static string NormalizeGenericArgumentList(string genericPart)
    {
        var trimmed = genericPart.Trim();
        if (trimmed.Length == 0)
        {
            return string.Empty;
        }

        if (!trimmed.StartsWith('<') || !trimmed.EndsWith('>'))
        {
            return trimmed;
        }

        var inner = trimmed[1..^1].Trim();
        if (inner.Length == 0)
        {
            return string.Empty;
        }

        var parts = SplitTopLevelCommaSeparated(inner)
            .Select(part => part.Trim())
            .Where(part => part.Length > 0)
            .ToList();
        return parts.Count == 0 ? string.Empty : "<" + string.Join(", ", parts) + ">";
    }

    public static List<string> SplitTopLevelCommaSeparated(string text)
    {
        var parts = new List<string>();
        var depth = 0;
        var start = 0;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '<')
            {
                depth++;
            }
            else if (c == '>')
            {
                depth--;
            }
            else if (c == ',' && depth == 0)
            {
                parts.Add(text[start..i]);
                start = i + 1;
            }
        }

        parts.Add(text[start..]);
        return parts;
    }

    public static string SimplifyTypeReference(string typeRef)
    {
        var trimmed = typeRef.Trim();
        trimmed = Regex.Replace(trimmed, @"^(?:ref|in|out|scoped|params|readonly)\s+", string.Empty, RegexOptions.None, TimeSpan.FromSeconds(5));
        trimmed = trimmed.Replace("global::", string.Empty, StringComparison.Ordinal);

        var arraySuffix = new StringBuilder();
        while (trimmed.EndsWith("[]", StringComparison.Ordinal))
        {
            arraySuffix.Append("[]");
            trimmed = trimmed[..^2].TrimEnd();
        }

        var nullableSuffix = string.Empty;
        if (trimmed.EndsWith('?'))
        {
            nullableSuffix = "?";
            trimmed = trimmed[..^1].TrimEnd();
        }

        var genericStart = trimmed.IndexOf('<');
        if (genericStart >= 0)
        {
            var genericEnd = trimmed.LastIndexOf('>');
            if (genericEnd > genericStart)
            {
                var baseName = SimplifyTypeName(trimmed[..genericStart]);
                var inner = trimmed[(genericStart + 1)..genericEnd];
                var args = SplitTopLevelCommaSeparated(inner)
                    .Select(arg => SimplifyTypeReference(arg))
                    .ToList();
                return $"{baseName}<{string.Join(", ", args)}>{nullableSuffix}{arraySuffix}";
            }
        }

        return SimplifyTypeName(trimmed) + nullableSuffix + arraySuffix.ToString();
    }

    public static string SimplifyTypeName(string typeName)
    {
        var trimmed = typeName.Trim();
        var lastDot = trimmed.LastIndexOf('.');
        if (lastDot >= 0)
        {
            trimmed = trimmed[(lastDot + 1)..];
        }

        var tick = trimmed.IndexOf('`');
        if (tick >= 0)
        {
            trimmed = trimmed[..tick];
        }

        return trimmed switch
        {
            "bool" => "Boolean",
            "byte" => "Byte",
            "sbyte" => "SByte",
            "short" => "Int16",
            "ushort" => "UInt16",
            "int" => "Int32",
            "uint" => "UInt32",
            "long" => "Int64",
            "ulong" => "UInt64",
            "nint" => "IntPtr",
            "nuint" => "UIntPtr",
            "char" => "Char",
            "string" => "String",
            "object" => "Object",
            "decimal" => "Decimal",
            "float" => "Single",
            "double" => "Double",
            "void" => "Void",
            _ => trimmed
        };
    }

    public static string SimpleNameFromUid(string uid)
    {
        var beforeGeneric = uid;
        var tick = beforeGeneric.IndexOf('`');
        if (tick >= 0)
        {
            beforeGeneric = beforeGeneric[..tick];
        }

        var lastDot = beforeGeneric.LastIndexOf('.');
        return lastDot >= 0 ? beforeGeneric[(lastDot + 1)..] : beforeGeneric;
    }

    public static string NamespaceFromUid(string uid)
    {
        var lastDot = uid.LastIndexOf('.');
        return lastDot > 0 ? uid[..lastDot] : string.Empty;
    }

    public static string MethodNameFromUid(string methodUid)
    {
        var paren = methodUid.IndexOf('(');
        var head = paren >= 0 ? methodUid[..paren] : methodUid;
        return SimpleNameFromUid(head);
    }

    public static string DeclaringTypeUidFromMethodUid(string methodUid)
    {
        var paren = methodUid.IndexOf('(');
        var head = paren >= 0 ? methodUid[..paren] : methodUid;
        var lastDot = head.LastIndexOf('.');
        return lastDot > 0 ? head[..lastDot] : string.Empty;
    }

    public static bool TryGetCSharp14ExtensionBlockOwnerUid(string uid, IReadOnlyDictionary<string, YamlApiItem> yamlTypeItemsByUid, out string ownerUid)
    {
        ownerUid = string.Empty;

        var markerIndex = IndexOfSyntheticExtensionBlockUidMarker(uid);
        if (markerIndex <= 0)
        {
            return false;
        }

        var candidateOwnerUid = uid[..markerIndex];
        if (!yamlTypeItemsByUid.TryGetValue(candidateOwnerUid, out var ownerItem) ||
            !string.Equals(ownerItem.Type, "Class", StringComparison.OrdinalIgnoreCase) ||
            !Regex.IsMatch(ownerItem.Syntax, @"\bstatic\b"))
        {
            return false;
        }

        ownerUid = candidateOwnerUid;
        return true;
    }

    public static int IndexOfSyntheticExtensionBlockUidMarker(string value)
    {
        var match = SyntheticExtensionBlockUidMarkerRegex.Match(value);
        return match.Success ? match.Index : -1;
    }

    public static bool ContainsSyntheticExtensionBlockUidMarker(string value)
    {
        return SyntheticExtensionBlockUidMarkerRegex.IsMatch(value);
    }

    // Splits a DocFX type UID into its arity-stripped base key and generic arity.
    // "Cuemon.MutableTuple`1" -> ("Cuemon.MutableTuple", 1). A UID whose trailing backtick is not
    // followed by digits returns arity 0 and the UID unchanged, so non-generic types never group.
    public static (string BaseKey, int Arity) SplitAritySuffix(string uid)
    {
        var tick = uid.LastIndexOf('`');
        if (tick < 0)
        {
            return (uid, 0);
        }

        var suffix = uid[(tick + 1)..];
        if (suffix.Length == 0 || !suffix.All(char.IsDigit))
        {
            return (uid, 0);
        }

        return (uid[..tick], int.Parse(suffix, CultureInfo.InvariantCulture));
    }

    public static int CountGenericArity(string generic)
    {
        if (string.IsNullOrEmpty(generic))
        {
            return 0;
        }

        var inner = generic.Trim();
        if (inner.StartsWith('<') && inner.EndsWith('>'))
        {
            inner = inner[1..^1];
        }

        if (string.IsNullOrWhiteSpace(inner))
        {
            return 0;
        }

        var depth = 0;
        var count = 1;
        foreach (var c in inner)
        {
            if (c == '<')
            {
                depth++;
            }
            else if (c == '>')
            {
                depth--;
            }
            else if (c == ',' && depth == 0)
            {
                count++;
            }
        }

        return count;
    }

    public static int CountChar(string text, char c)
    {
        var count = 0;
        foreach (var ch in text)
        {
            if (ch == c)
            {
                count++;
            }
        }

        return count;
    }

    /// <summary>
    /// Returns a copy of <paramref name="lines"/> with line comments, block comments, and string
    /// and character literals blanked so brace counting and declaration matching ignore braces or
    /// keywords that appear inside comments or strings. Conservative, not a full C# lexer.
    /// </summary>
    public static string[] StripCommentsAndStrings(string[] lines)
    {
        var result = new string[lines.Length];
        var inBlockComment = false;
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            var sb = new StringBuilder(line.Length);
            var j = 0;
            while (j < line.Length)
            {
                var c = line[j];
                if (inBlockComment)
                {
                    if (c == '*' && j + 1 < line.Length && line[j + 1] == '/')
                    {
                        inBlockComment = false;
                        j += 2;
                    }
                    else
                    {
                        j++;
                    }

                    continue;
                }

                if (c == '/' && j + 1 < line.Length && line[j + 1] == '/')
                {
                    break;
                }

                if (c == '/' && j + 1 < line.Length && line[j + 1] == '*')
                {
                    inBlockComment = true;
                    j += 2;
                    continue;
                }

                if (c == '"')
                {
                    j = SkipStringLiteral(line, j) + 1;
                    sb.Append("\"\"");
                    continue;
                }

                if (c == '\'')
                {
                    j = SkipCharLiteral(line, j) + 1;
                    sb.Append("' '");
                    continue;
                }

                sb.Append(c);
                j++;
            }

            result[i] = sb.ToString();
        }

        return result;
    }

    private static int SkipStringLiteral(string line, int start)
    {
        var j = start + 1;
        while (j < line.Length)
        {
            if (line[j] == '\\')
            {
                j += 2;
                continue;
            }

            if (line[j] == '"')
            {
                return j;
            }

            j++;
        }

        return line.Length - 1;
    }

    private static int SkipCharLiteral(string line, int start)
    {
        var j = start + 1;
        while (j < line.Length)
        {
            if (line[j] == '\\')
            {
                j += 2;
                continue;
            }

            if (line[j] == '\'')
            {
                return j;
            }

            j++;
        }

        return line.Length - 1;
    }

    public static List<YamlApiItem> ParseManagedReferenceItems(string yamlFile)
    {
        string[] lines;
        try
        {
            lines = File.ReadAllLines(yamlFile);
        }
        catch
        {
            return new List<YamlApiItem>();
        }

        var items = new List<YamlApiItem>();
        var inItems = false;
        string? uid = null, type = null, ns = null, name = null, parent = null, syntax = null;

        void Flush()
        {
            if (uid is not null)
            {
                items.Add(new YamlApiItem(uid, type, ns, name, parent, syntax ?? string.Empty));
            }

            uid = type = ns = name = parent = syntax = null;
        }

        var i = 0;
        while (i < lines.Length)
        {
            var line = lines[i];
            if (!inItems)
            {
                if (line.StartsWith("items:", StringComparison.Ordinal))
                {
                    inItems = true;
                }

                i++;
                continue;
            }

            if (line.Length > 0 && line[0] != ' ' && line[0] != '-' && line[0] != '#')
            {
                // references: / shouldSkipMarkup: etc. — end of the items section.
                break;
            }

            var itemStart = Regex.Match(line, @"^- uid:\s*(.+?)\s*$", RegexOptions.None, TimeSpan.FromSeconds(5));
            if (itemStart.Success)
            {
                Flush();
                uid = StripYamlScalar(itemStart.Groups[1].Value);
                i++;
                continue;
            }

            if (uid is null)
            {
                i++;
                continue;
            }

            var prop = Regex.Match(line, @"^  (?<key>[\w.]+):\s?(?<val>.*)$", RegexOptions.None, TimeSpan.FromSeconds(5));
            if (prop.Success)
            {
                var key = prop.Groups["key"].Value;
                var val = prop.Groups["val"].Value;
                switch (key)
                {
                    case "type":
                        type ??= StripYamlScalar(val.Trim());
                        break;
                    case "namespace":
                        ns = StripYamlScalar(val.Trim());
                        break;
                    case "name":
                        name ??= StripYamlScalar(val.Trim());
                        break;
                    case "parent":
                        parent = StripYamlScalar(val.Trim());
                        break;
                }

                i++;
                continue;
            }

            var content = Regex.Match(line, @"^    content:\s?(?<val>.*)$", RegexOptions.None, TimeSpan.FromSeconds(5));
            if (content.Success && syntax is null)
            {
                var val = content.Groups["val"].Value.Trim();
                if (val.Length == 0 || YamlBlockScalarIndicators.Contains(val))
                {
                    var sb = new StringBuilder();
                    var j = i + 1;
                    while (j < lines.Length)
                    {
                        var bl = lines[j];
                        if (bl.Trim().Length == 0)
                        {
                            j++;
                            continue;
                        }

                        var indent = bl.Length - bl.TrimStart().Length;
                        if (indent <= 4)
                        {
                            break;
                        }

                        if (sb.Length > 0)
                        {
                            sb.Append(' ');
                        }

                        sb.Append(bl.Trim());
                        j++;
                    }

                    syntax = sb.ToString();
                    i = j;
                    continue;
                }
                else
                {
                    syntax = StripYamlScalar(val);
                }
            }

            i++;
        }

        Flush();
        return items;
    }

    public static string StripYamlScalar(string value)
    {
        var v = value.Trim();
        if (v.Length >= 2 && ((v[0] == '"' && v[^1] == '"') || (v[0] == '\'' && v[^1] == '\'')))
        {
            v = v[1..^1];
        }

        return v;
    }
}
