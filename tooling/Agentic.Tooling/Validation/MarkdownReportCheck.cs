using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Agentic.Tooling.Diagnostics;
using Markdig;
using Markdig.Extensions.EmphasisExtras;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace Agentic.Tooling.Validation;

/// <summary>
/// Finds what makes a generated Markdown report incomplete once it is copied away from the machine that wrote it: internal links
/// without a target, links to neighboring files, unclosed code blocks and paths of one machine. A Markdown parser decides what is a
/// link, an image, HTML or literal code; paths are looked for in the whole text, because replay commands stand in code blocks. The
/// check says nothing about the quality of the text, which only a reader can judge.
/// </summary>
internal static partial class MarkdownReportCheck
{
    /// <summary>CommonMark with the extensions that GitHub renders.</summary>
    private static readonly MarkdownPipeline GitHubMarkdown = new MarkdownPipelineBuilder()
        .UsePreciseSourceLocation()
        .UsePipeTables()
        .UseTaskLists()
        .UseAutoLinks()
        .UseFootnotes()
        .UseAlertBlocks()
        .UseEmphasisExtras(EmphasisExtraOptions.Strikethrough)
        .Build();

    internal static IReadOnlyList<string> Inspect(string markdown)
    {
        var text = markdown.ReplaceLineEndings("\n");
        var findings = new List<(int Line, string Text)>();
        var links = new List<(int Line, string Target)>();
        var anchors = new HashSet<string>(StringComparer.Ordinal);
        var repeated = new Dictionary<string, int>(StringComparer.Ordinal);

        foreach (var (index, line) in text.Split('\n').Index())
        {
            findings.AddRange(MachinePath().Matches(line).Select(path => (index, $"'{path.Value}' is a path of one machine")));
        }

        foreach (var node in Markdown.Parse(text, GitHubMarkdown).Descendants())
        {
            switch (node)
            {
                case FencedCodeBlock { ClosingFencedCharCount: 0 }:
                    findings.Add((node.Line, "the code block is never closed"));
                    break;
                case HeadingBlock heading:
                    var slug = Slug(heading);
                    var count = repeated.GetValueOrDefault(slug);
                    repeated[slug] = count + 1;
                    anchors.Add(count == 0 ? slug : $"{slug}-{count}");
                    break;
                case LinkReferenceDefinition { Url: { } target }:
                    links.Add((node.Line, target));
                    break;
                case LinkInline { Reference: null } link:
                    links.Add((node.Line, link.Url ?? string.Empty));
                    break;
                case HtmlBlock block:
                    ReadHtml(block.Lines.ToString(), block.Line, links, anchors);
                    break;
                case HtmlInline inline:
                    ReadHtml(inline.Tag, inline.Line, links, anchors);
                    break;
            }
        }

        foreach (var (line, target) in links)
        {
            if (target.StartsWith('#'))
            {
                if (!anchors.Contains(Uri.UnescapeDataString(target[1..])))
                {
                    findings.Add((line, $"'{target}' has no target in the document"));
                }
            }
            else if (!SelfContainedTarget().IsMatch(target))
            {
                findings.Add((line, $"'{target}' needs a file beside the document"));
            }
        }

        return findings.OrderBy(finding => finding.Line).Select(finding => $"line {finding.Line + 1}: {finding.Text}").ToList();
    }

    internal static async Task<int> RunAsync(string path, TextWriter output, TextWriter diagnostics, CancellationToken cancellationToken)
    {
        using var progress = new ProgressWriter(diagnostics, "check-report", quiet: false, heartbeats: false, ProgressWriter.DefaultHeartbeatInterval);
        progress.Start(path);
        string markdown;
        try
        {
            markdown = await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            progress.Failed(exception.Message);
            return 1;
        }

        var findings = Inspect(markdown);
        foreach (var finding in findings)
        {
            await output.WriteLineAsync(finding).ConfigureAwait(false);
        }

        progress.Finish(findings.Count == 0, findings.Count == 0
            ? "the document is self-contained; its quality needs a reader"
            : $"{findings.Count} finding(s)");
        return findings.Count == 0 ? 0 : 1;
    }

    /// <summary>Collects the links, embedded files and anchors of HTML that the parser has already told apart from literal code.</summary>
    private static void ReadHtml(string html, int firstLine, List<(int Line, string Target)> links, HashSet<string> anchors)
    {
        foreach (Match tag in HtmlTag().Matches(html))
        {
            var line = firstLine + html.AsSpan(0, tag.Index).Count('\n');
            foreach (Match attribute in HtmlAttribute().Matches(tag.Groups["attributes"].Value))
            {
                var value = WebUtility.HtmlDecode(attribute.Groups["value"].Value);
                switch (attribute.Groups["name"].Value.ToLowerInvariant())
                {
                    case "id":
                    case "name" when tag.Groups["tag"].Value.Equals("a", StringComparison.OrdinalIgnoreCase):
                        anchors.Add(value);
                        break;
                    case "href" or "src" or "poster":
                        links.Add((line, value.Trim()));
                        break;
                    case "srcset":
                        links.AddRange(ImageCandidate().Matches(value).Select(candidate => (line, candidate.Groups["url"].Value)));
                        break;
                }
            }
        }
    }

    /// <summary>The anchor that GitHub derives from the text of a heading: lower case, spaces as hyphens, punctuation and symbols removed.</summary>
    private static string Slug(HeadingBlock heading)
    {
        var slug = new StringBuilder();
        foreach (var inline in heading.Inline?.Descendants() ?? [])
        {
            var text = inline switch
            {
                LiteralInline literal => literal.Content.ToString(),
                CodeInline code => code.Content,
                HtmlEntityInline entity => entity.Transcoded.ToString(),
                AutolinkInline link => link.Url,
                LineBreakInline => " ",
                _ => string.Empty,
            };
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
        }

        return slug.ToString();
    }

    [GeneratedRegex("^(?:https?://|mailto:|data:)", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex SelfContainedTarget();

    /// <summary>One HTML comment, which has no attributes, or one opening tag.</summary>
    [GeneratedRegex("""<!--.*?(?:-->|$)|<(?<tag>[a-z][^\s/>]*)(?<attributes>(?:"[^"]*"|'[^']*'|[^"'>])*)>""", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex HtmlTag();

    [GeneratedRegex("""(?<name>[^\s"'<>/=]+)(?:\s*=\s*(?:"(?<value>[^"]*)"|'(?<value>[^']*)'|(?<value>[^\s"'=<>`]+)))?""", RegexOptions.CultureInvariant)]
    private static partial Regex HtmlAttribute();

    /// <summary>One entry of a <c>srcset</c>: a URL, which may contain commas, with an optional width or density.</summary>
    [GeneratedRegex(@"(?<url>[^\s,]\S*?)(?:,+(?:\s|$)|\s+[^,]*(?:,|$)|$)", RegexOptions.CultureInvariant)]
    private static partial Regex ImageCandidate();

    /// <summary>
    /// A home or temporary directory of Windows, Linux or macOS with the name of something in it. A name with a variable, a
    /// placeholder or a <c>mktemp</c> template belongs to no particular machine.
    /// </summary>
    [GeneratedRegex("""
        (?: \b(?i:[a-z]:[\\/]{1,2}(?:Users|Te?mp|Windows[\\/]{1,2}Temp))[\\/]{1,2}
          | (?:(?<![\w.:/~})%])|(?<=\bfile://))(?:/(?:mnt/)?[a-z])?/(?:home|Users|(?:private/)?(?:tmp|var/(?:tmp|folders)))/ )
        (?![^\\/\s`'"<>]*(?:[$%{*]|XXX))
        \.?\w[^\\/\s`'"<>]*
        """, RegexOptions.CultureInvariant | RegexOptions.IgnorePatternWhitespace)]
    private static partial Regex MachinePath();
}
