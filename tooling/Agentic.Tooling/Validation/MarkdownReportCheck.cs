using System.Text;
using System.Text.RegularExpressions;

namespace Agentic.Tooling.Validation;

/// <summary>
/// Finds what makes a generated Markdown report incomplete once it is copied away from the machine that wrote it: internal links
/// without a target, links to neighboring files, unclosed code blocks and paths of one machine. It says nothing about the quality
/// of the text, which only a reader can judge.
/// </summary>
internal static partial class MarkdownReportCheck
{
    internal static IReadOnlyList<string> Inspect(string markdown)
    {
        var findings = new List<string>();
        var prose = new List<(int Number, string Text)>();
        string? fence = null;
        var fenceLine = 0;
        var number = 0;
        foreach (var line in markdown.ReplaceLineEndings("\n").Split('\n'))
        {
            number++;
            foreach (Match path in MachinePath().Matches(line))
            {
                findings.Add($"line {number}: '{path.Value}' is a path of one machine");
            }

            var marker = Fence().Match(line);
            if (fence is null)
            {
                if (marker.Success)
                {
                    fence = marker.Groups["marker"].Value;
                    fenceLine = number;
                }
                else
                {
                    prose.Add((number, InlineCode().Replace(line, match => match.Groups["code"].Value.Contains("](", StringComparison.Ordinal) ? string.Empty : match.Value)));
                }
            }
            else if (marker.Success && marker.Groups["marker"].Value.StartsWith(fence, StringComparison.Ordinal) && marker.Groups["info"].Value.Trim().Length == 0)
            {
                fence = null;
            }
        }

        if (fence is not null)
        {
            findings.Add($"line {fenceLine}: the code block is never closed");
        }

        var anchors = ReadAnchors(prose.Select(line => line.Text));
        foreach (var (lineNumber, text) in prose)
        {
            foreach (var target in Link().Matches(text).Select(match => match.Groups["target"].Value))
            {
                if (target.StartsWith('#'))
                {
                    if (!anchors.Contains(Uri.UnescapeDataString(target[1..])))
                    {
                        findings.Add($"line {lineNumber}: '{target}' has no target in the document");
                    }
                }
                else if (!AbsoluteLink().IsMatch(target))
                {
                    findings.Add($"line {lineNumber}: '{target}' needs a file beside the document");
                }
            }
        }

        return findings;
    }

    internal static async Task<int> RunAsync(string path, TextWriter output, TextWriter diagnostics, CancellationToken cancellationToken)
    {
        string markdown;
        try
        {
            markdown = await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            await diagnostics.WriteLineAsync($"[FAILED] check-report | {exception.Message}").ConfigureAwait(false);
            return 1;
        }

        var findings = Inspect(markdown);
        foreach (var finding in findings)
        {
            await output.WriteLineAsync(finding).ConfigureAwait(false);
        }

        await diagnostics.WriteLineAsync(findings.Count == 0
            ? "[COMPLETE] check-report | the document is self-contained; its quality needs a reader"
            : $"[FAILED] check-report | {findings.Count} finding(s)").ConfigureAwait(false);
        return findings.Count == 0 ? 0 : 1;
    }

    private static HashSet<string> ReadAnchors(IEnumerable<string> lines)
    {
        var anchors = new HashSet<string>(StringComparer.Ordinal);
        var repeated = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var line in lines)
        {
            foreach (Match id in ExplicitAnchor().Matches(line))
            {
                anchors.Add(id.Groups["id"].Value);
            }

            var heading = Heading().Match(line);
            if (heading.Success)
            {
                var slug = Slug(heading.Groups["text"].Value);
                var count = repeated.GetValueOrDefault(slug);
                repeated[slug] = count + 1;
                anchors.Add(count == 0 ? slug : $"{slug}-{count}");
            }
        }

        return anchors;
    }

    /// <summary>The anchor that GitHub derives from a heading: lower case, spaces as hyphens, punctuation and symbols removed.</summary>
    private static string Slug(string heading)
    {
        var text = Link().Replace(heading.Trim(), match => match.Groups["text"].Value);
        var slug = new StringBuilder(text.Length);
        foreach (var rune in text.EnumerateRunes())
        {
            if (rune.Value == ' ')
            {
                slug.Append('-');
            }
            else if (rune.Value is '-' or '_' || Rune.IsLetterOrDigit(rune))
            {
                slug.Append(Rune.ToLowerInvariant(rune));
            }
        }

        return slug.ToString();
    }

    [GeneratedRegex(@"^ {0,3}(?<marker>`{3,}|~{3,})(?<info>.*)$", RegexOptions.CultureInvariant)]
    private static partial Regex Fence();

    [GeneratedRegex(@"^ {0,3}#{1,6}[ \t]+(?<text>.+?)[ \t]*#*$", RegexOptions.CultureInvariant)]
    private static partial Regex Heading();

    [GeneratedRegex(@"\[(?<text>(?:[^\[\]]|\[[^\[\]]*\])*)\]\((?<target>[^()\s]+(?:\([^()\s]*\)[^()\s]*)*)(?:[ \t]+""[^""]*"")?\)", RegexOptions.CultureInvariant)]
    private static partial Regex Link();

    [GeneratedRegex(@"^(?:https?://|mailto:)", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex AbsoluteLink();

    [GeneratedRegex(@"<a\s+(?:id|name)=""(?<id>[^""]+)""", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex ExplicitAnchor();

    [GeneratedRegex(@"(?<ticks>`+)(?<code>[^`]+)\k<ticks>", RegexOptions.CultureInvariant)]
    private static partial Regex InlineCode();

    [GeneratedRegex(@"\b[A-Za-z]:[\\/]Users[\\/][^\\/\s`'""]+|(?<![\w.:/])/(?:home|Users|tmp)/[^/\s`'""]+", RegexOptions.CultureInvariant)]
    private static partial Regex MachinePath();
}
