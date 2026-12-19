using System.Text;
using System.Text.RegularExpressions;

namespace Codebelt.Agentic.Cli.DotnetDocfxDigest;

internal sealed record SampleFence(string File, int FenceIndex, int StartLine, string Code);

internal sealed record OverwriteSection(
    string File,
    string Uid,
    string Body,
    bool MappedToExample = false,
    int BodyStartLine = 0,
    int BodyEndLine = 0);

internal sealed record SkipMarkerInfo(bool Found, string Text, string Reason, int LineOffset);

internal static class DocfxMarkdownParser
{
    public const string SkipMarker = "dotnet-docfx-digest:skip-compile";

    private static readonly Regex MarkdownLiteral = new(
        @"<!--|(?<![`\\])(?<ticks>`+)(?!`).*?(?<!`)\k<ticks>(?!`)", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(5));

    public static List<SampleFence> ExtractFences(string mdFile)
    {
        string[] lines;
        try
        {
            lines = File.ReadAllLines(mdFile);
        }
        catch
        {
            return new List<SampleFence>();
        }

        return ExtractFencesFromLines(mdFile, lines);
    }

    public static List<SampleFence> ExtractFences(string mdFile, string text)
    {
        var lines = text.Replace("\r\n", "\n").Replace("\r", "\n").Split('\n');
        return ExtractFencesFromLines(mdFile, lines);
    }

    private static List<SampleFence> ExtractFencesFromLines(string mdFile, string[] lines)
    {
        var fences = new List<SampleFence>();
        int fenceIndex = 0;
        int i = 0;
        while (i < lines.Length)
        {
            var trimmed = lines[i].TrimStart();
            if (!trimmed.StartsWith("```", StringComparison.Ordinal))
            {
                i++;
                continue;
            }

            var info = trimmed.TrimStart('`').Trim().ToLowerInvariant();
            int start = i;
            int j = i + 1;
            var content = new StringBuilder();
            while (j < lines.Length && !lines[j].TrimStart().StartsWith("```", StringComparison.Ordinal))
            {
                content.Append(lines[j]).Append('\n');
                j++;
            }

            if (info is "csharp" or "cs")
            {
                fenceIndex++;
                fences.Add(new SampleFence(mdFile, fenceIndex, start + 1, content.ToString()));
            }

            i = j + 1; // continue after the closing fence
        }

        return fences;
    }

    public static List<OverwriteSection> ExtractOverwriteSections(string mdFile)
    {
        string text;
        try
        {
            text = File.ReadAllText(mdFile);
        }
        catch
        {
            return new List<OverwriteSection>();
        }

        return ExtractOverwriteSections(mdFile, text);
    }

    public static List<OverwriteSection> ExtractOverwriteSections(string mdFile, string text)
    {
        var sections = new List<OverwriteSection>();
        if (string.IsNullOrEmpty(text))
        {
            return sections;
        }

        var normalized = text.Replace("\r\n", "\n").Replace("\r", "\n");
        var matches = Regex.Matches(normalized, @"(?ms)^---\s*\n(?<yaml>.*?)^---\s*$", RegexOptions.None, TimeSpan.FromSeconds(5));
        for (var i = 0; i < matches.Count; i++)
        {
            var match = matches[i];
            var yaml = match.Groups["yaml"].Value;
            var uid = ReadYamlScalar(yaml, "uid");
            if (string.IsNullOrWhiteSpace(uid))
            {
                continue;
            }

            var bodyStart = match.Index + match.Length;
            if (bodyStart < normalized.Length && normalized[bodyStart] == '\n')
            {
                bodyStart++;
            }

            var bodyEnd = i + 1 < matches.Count ? matches[i + 1].Index : normalized.Length;
            var body = bodyEnd > bodyStart ? normalized[bodyStart..bodyEnd] : string.Empty;
            var bodyStartLine = GetLineNumberForIndex(normalized, bodyStart);
            var bodyEndLine = Math.Max(bodyStartLine, GetLineNumberForIndex(normalized, Math.Max(bodyStart, bodyEnd - 1)));
            sections.Add(new OverwriteSection(mdFile, uid, body, IsMappedToExample(yaml), bodyStartLine, bodyEndLine));
        }

        return sections;
    }

    public static int GetLineNumberForIndex(string text, int index)
    {
        if (index <= 0)
        {
            return 1;
        }

        var line = 1;
        for (var i = 0; i < index && i < text.Length; i++)
        {
            if (text[i] == '\n')
            {
                line++;
            }
        }

        return line;
    }

    public static bool TryFindRedundantExampleHeading(string body, out int relativeLineOffset, out string headingLine)
    {
        relativeLineOffset = 0;
        headingLine = string.Empty;
        if (string.IsNullOrWhiteSpace(body))
        {
            return false;
        }

        foreach (var (line, offset, _) in ScanMarkdownLines(body))
        {
            if (IsExampleHeading(line))
            {
                relativeLineOffset = offset;
                headingLine = line.Trim();
                return true;
            }
        }

        return false;
    }

    public static bool IsExampleHeading(string line) =>
        Regex.IsMatch(line, @"^ {0,3}#{1,6}\s+Examples?:?(?:\s+#+)?\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(5));

    public static IEnumerable<(string Text, int Offset, string? FenceInfo)> ScanMarkdownLines(string text)
    {
        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');
        var inComment = false;
        var fenceChar = '\0';
        var fenceLength = 0;
        var fenceListDepth = 0;
        var listIndents = new Stack<int>();

        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            if (!inComment)
            {
                var leadingLength = 0;
                var indent = 0;
                while (leadingLength < line.Length && line[leadingLength] is ' ' or '\t')
                {
                    indent += line[leadingLength++] == '\t' ? 4 - indent % 4 : 1;
                }
                if (leadingLength < line.Length)
                {
                    while (listIndents.TryPeek(out var listIndent) && indent < listIndent)
                    {
                        listIndents.Pop();
                    }
                    if (listIndents.Count < fenceListDepth)
                    {
                        fenceLength = 0;
                        fenceListDepth = 0;
                    }
                    var contentIndent = indent - (listIndents.TryPeek(out var activeIndent) ? activeIndent : 0);
                    var content = line[leadingLength..];
                    var marker = fenceLength == 0 && contentIndent < 4
                        ? Regex.Match(content, @"^(?:[-+*]|[0-9]{1,9}[.)]) {1,4}(?=\S)", RegexOptions.None, TimeSpan.FromSeconds(5))
                        : Match.Empty;
                    if (marker.Success)
                    {
                        listIndents.Push(indent + marker.Length);
                        line = content[marker.Length..];
                    }
                    else
                    {
                        line = new string(' ', contentIndent) + content;
                    }
                }
                var fence = Regex.Match(line, @"^ {0,3}(?<marker>`{3,}|~{3,})(?<info>.*)$", RegexOptions.None, TimeSpan.FromSeconds(5));
                if (fenceLength != 0)
                {
                    if (fence.Success && fence.Groups["marker"].Value[0] == fenceChar &&
                        fence.Groups["marker"].Length >= fenceLength && string.IsNullOrWhiteSpace(fence.Groups["info"].Value))
                    {
                        fenceLength = 0;
                        fenceListDepth = 0;
                    }
                    continue;
                }
                if (fence.Success)
                {
                    fenceChar = fence.Groups["marker"].Value[0];
                    fenceLength = fence.Groups["marker"].Length;
                    fenceListDepth = listIndents.Count;
                    yield return (string.Empty, i, fence.Groups["info"].Value.Trim().ToLowerInvariant());
                    continue;
                }
                if (Regex.IsMatch(line, @"^(?: {4}| {0,3}\t)", RegexOptions.None, TimeSpan.FromSeconds(5)))
                {
                    continue;
                }
            }

            // Consume inline code and comments in source order, so delimiters inside either are literal.
            var visible = new StringBuilder();
            var start = 0;
            while (start < line.Length)
            {
                if (inComment)
                {
                    var close = line.IndexOf("-->", start, StringComparison.Ordinal);
                    if (close < 0) break;
                    inComment = false;
                    start = close + 3;
                    continue;
                }

                var token = MarkdownLiteral.Match(line, start);
                if (!token.Success)
                {
                    visible.Append(line.AsSpan(start));
                    break;
                }
                visible.Append(line.AsSpan(start, token.Index - start));
                inComment = token.Value == "<!--";
                if (!inComment) visible.Append('\uFFFD');
                start = token.Index + token.Length;
            }
            yield return (visible.ToString(), i, null);
        }
    }

    public static bool IsMappedToExample(string yaml)
    {
        // Form A: example: *content (inline scalar) or example: [*content] (flow sequence)
        var scalar = ReadYamlScalar(yaml, "example");
        if (scalar is "*content" ||
            (scalar is not null && Regex.IsMatch(scalar, @"^\[\s*\*content\s*\]$", RegexOptions.None, TimeSpan.FromSeconds(5))))
        {
            return true;
        }

        // Form B: example:\n  - *content (block sequence / list form)
        var lines = yaml.Split('\n');
        for (var i = 0; i < lines.Length - 1; i++)
        {
            if (lines[i].Trim() == "example:")
            {
                var next = lines[i + 1].Trim();
                if (Regex.IsMatch(next, @"^-\s+\*content$", RegexOptions.None, TimeSpan.FromSeconds(5)))
                {
                    return true;
                }
            }
        }

        return false;
    }

    public static (string FrontMatter, string Body) SplitFrontMatter(string text)
    {
        var normalized = text.Replace("\r\n", "\n").Replace("\r", "\n");
        if (!normalized.StartsWith("---\n", StringComparison.Ordinal))
        {
            return (string.Empty, normalized);
        }

        var end = normalized.IndexOf("\n---", 3, StringComparison.Ordinal);
        if (end < 0)
        {
            return (string.Empty, normalized);
        }

        var frontMatter = normalized[4..end];
        var afterIdx = normalized.IndexOf('\n', end + 1);
        var body = afterIdx >= 0 ? normalized[(afterIdx + 1)..] : string.Empty;
        return (frontMatter, body);
    }

    public static string? ReadYamlScalar(string frontMatter, string key)
    {
        foreach (var raw in frontMatter.Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith(key + ":", StringComparison.Ordinal))
            {
                var value = line[(key.Length + 1)..].Trim();
                return value.Length == 0 ? null : value;
            }
        }

        return null;
    }

    public static List<string> ExtractCSharpCodeBlocks(string body)
    {
        if (string.IsNullOrEmpty(body))
        {
            return new List<string>();
        }

        var normalized = body.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        return Regex.Matches(normalized,
                @"(?ms)^```\s*(?:csharp|cs)\s*$\n(?<code>.*?)^```\s*$",
                RegexOptions.None,
                TimeSpan.FromSeconds(5))
            .Select(match => match.Groups["code"].Value)
            .ToList();
    }

    public static string ExtractExampleSection(string body)
    {
        var match = Regex.Match(body, @"(?im)^#{2,5}\s+Examples?\s*$", RegexOptions.None, TimeSpan.FromSeconds(5));
        if (!match.Success)
        {
            return string.Empty;
        }

        var section = body[match.Index..];
        var nextHeading = Regex.Match(section[match.Length..], @"(?im)^#{1,5}\s+\S", RegexOptions.None, TimeSpan.FromSeconds(5));
        if (nextHeading.Success)
        {
            section = section[..(match.Length + nextHeading.Index)];
        }

        return section;
    }

    public static string StripCSharpFences(string normalizedMarkdown)
    {
        var lines = normalizedMarkdown.Split('\n');
        var kept = new List<string>(lines.Length);
        var inFence = false;
        var stripCurrentFence = false;
        var fenceChar = '\0';
        var fenceLength = 0;

        foreach (var line in lines)
        {
            if (!inFence)
            {
                var openMatch = Regex.Match(line, @"^[ \t]*(`{3,}|~{3,})[ \t]*([^\n]*)$", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(5));
                if (openMatch.Success)
                {
                    var marker = openMatch.Groups[1].Value;
                    var info = openMatch.Groups[2].Value.Trim();
                    var langToken = info.Length == 0
                        ? string.Empty
                        : info.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries)[0];
                    inFence = true;
                    fenceChar = marker[0];
                    fenceLength = marker.Length;
                    stripCurrentFence = string.Equals(langToken, "csharp", StringComparison.OrdinalIgnoreCase) ||
                                        string.Equals(langToken, "cs", StringComparison.OrdinalIgnoreCase);
                    if (!stripCurrentFence)
                    {
                        kept.Add(line);
                    }

                    continue;
                }

                kept.Add(line);
            }
            else
            {
                var trimmed = line.Trim();
                var isClose = trimmed.Length >= fenceLength && trimmed.All(c => c == fenceChar);
                if (!stripCurrentFence)
                {
                    kept.Add(line);
                }

                if (isClose)
                {
                    inFence = false;
                    stripCurrentFence = false;
                }
            }
        }

        return string.Join("\n", kept);
    }

    public static string? ValidateSampleStructure(string code)
    {
        // Examples explicitly labelled // Program.cs may use top-level statements.
        if (IsProgramCsExample(code))
        {
            return null;
        }

        // A namespace declaration: file-scoped (namespace X;) or block-scoped (namespace X {)
        bool hasNamespace = Regex.IsMatch(code, @"^\s*namespace\s+[\w.]+", RegexOptions.Multiline, TimeSpan.FromSeconds(5));

        // A type declaration: class Foo, struct Foo, or record Foo (with or without access modifiers)
        bool hasTypeDeclaration = Regex.IsMatch(code, @"\b(class|struct|record)\s+\w+", RegexOptions.None, TimeSpan.FromSeconds(5));

        if (!hasNamespace && !hasTypeDeclaration)
        {
            return "Example uses top-level statements without a namespace or type declaration. " +
                   "All csharp code blocks must include a file-scoped namespace declaration (e.g., 'namespace X.Y;') " +
                   "and at least one class, struct, or record declaration wrapping the usage code. " +
                   "Label the example '// Program.cs' at the very top to allow top-level statements for console app examples.";
        }

        if (!hasNamespace)
        {
            return "Example has a type declaration but is missing a namespace declaration. " +
                   "Add a file-scoped namespace such as 'namespace X.Y;' before the type declaration.";
        }

        if (!hasTypeDeclaration)
        {
            return "Example declares a namespace but contains no class, struct, or record declaration. " +
                   "Wrap the usage code inside a class.";
        }

        return null;
    }

    public static bool IsProgramCsExample(string code)
    {
        foreach (var line in code.Split('\n'))
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith("//", StringComparison.Ordinal) &&
                trimmed.Contains("Program.cs", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            // Stop checking once non-blank, non-comment, non-directive content begins.
            if (trimmed.Length > 0 &&
                !trimmed.StartsWith("//", StringComparison.Ordinal) &&
                !trimmed.StartsWith('#'))
            {
                break;
            }
        }

        return false;
    }

    public static SkipMarkerInfo FindSkip(string code)
    {
        var lines = code.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            var idx = line.IndexOf(SkipMarker, StringComparison.Ordinal);
            if (idx < 0)
            {
                continue;
            }

            var after = line[(idx + SkipMarker.Length)..].Trim();
            if (after.StartsWith('-'))
            {
                after = after[1..].Trim();
            }

            return new SkipMarkerInfo(true, line.Trim(), after, i + 1);
        }

        return new SkipMarkerInfo(false, string.Empty, string.Empty, 0);
    }

    public static bool IsInsufficientSkipReason(string reason)
    {
        if (Regex.IsMatch(reason, @"(?i)\b(full\s+)?example\s+(shows|demonstrates|requires)\b", RegexOptions.None, TimeSpan.FromSeconds(5)))
        {
            return true;
        }

        if (Regex.IsMatch(reason, @"(?i)\brequires\b.*\b(package|nuget|reference|dependency)\b", RegexOptions.None, TimeSpan.FromSeconds(5)))
        {
            return true;
        }

        if (Regex.IsMatch(reason, @"(?i)\b(package|nuget)\b.*\b(required|dependency|reference)\b", RegexOptions.None, TimeSpan.FromSeconds(5)))
        {
            return true;
        }

        // Missing compile-time references are validator defects, not valid skip reasons.
        // All ordinary NuGet, project, and framework references resolve through ProjectReference items.
        if (Regex.IsMatch(reason, @"(?i)\btransitive\s+(assembly|dependency)\b", RegexOptions.None, TimeSpan.FromSeconds(5)))
        {
            return true;
        }

        if (Regex.IsMatch(reason, @"(?i)\bsample\s+worker\s+does\s+not\s+include\b", RegexOptions.None, TimeSpan.FromSeconds(5)))
        {
            return true;
        }

        if (Regex.IsMatch(reason, @"(?i)\bmissing\s+assembly\b", RegexOptions.None, TimeSpan.FromSeconds(5)))
        {
            return true;
        }

        if (Regex.IsMatch(reason, @"(?i)\breferenced\s+assembly\b", RegexOptions.None, TimeSpan.FromSeconds(5)))
        {
            return true;
        }

        if (Regex.IsMatch(reason, @"(?i)\bdoes\s+not\s+include\s+that\s+assembly\b", RegexOptions.None, TimeSpan.FromSeconds(5)))
        {
            return true;
        }

        if (Regex.IsMatch(reason, @"(?i)\bpublic\s+signature\s+includes\b", RegexOptions.None, TimeSpan.FromSeconds(5)))
        {
            return true;
        }

        return false;
    }

    public static string NormalizeSkipReason(string reason) =>
        Regex.Replace(reason.Trim(), @"\s+", " ", RegexOptions.None, TimeSpan.FromSeconds(5));
}
