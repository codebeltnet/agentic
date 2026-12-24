using System.Globalization;

namespace Codebelt.Agentic.Cli.GitRemotePr;

/// <summary>
/// The line changes between two descriptions, in order and with context, for the reviewer of a preview. A moved or repeated
/// line is a change, because it can end up under another heading or inside a code block.
/// </summary>
internal sealed class DescriptionChanges
{
    private const int ContextLines = 3;

    // Far above any description that GitHub accepts in practice; beyond it, the differing part is shown as replaced.
    private const long MaximumComparisons = 16_000_000;

    private readonly string[] before;
    private readonly string[] after;
    private readonly List<Entry> entries = [];

    private DescriptionChanges(string current, string proposed)
    {
        before = current.Split('\n');
        after = proposed.Split('\n');
        Compare();
    }

    /// <summary>Whether any text of the current description remains where it was.</summary>
    public bool KeepsText => entries.Any(entry => entry.Kind == ' ' && !string.IsNullOrWhiteSpace(before[entry.Before]));

    public static DescriptionChanges Between(string current, string proposed) => new(current, proposed);

    /// <summary>The changes as Markdown. Indentation keeps the lines literal in the preview.</summary>
    public IEnumerable<string> Describe()
    {
        yield return string.Empty;
        yield return "## Changed description lines";
        yield return string.Empty;
        var endings = entries.Count(entry => entry.Kind == ' ' && before[entry.Before].Length != after[entry.After].Length);
        if (endings > 0) yield return string.Create(CultureInfo.InvariantCulture, $"Line endings (CRLF or LF) also change on {endings} otherwise unchanged lines.");
        if (entries.Any(entry => entry.Kind != ' ' && Visible(Content(entry)) != Content(entry))) yield return "Trailing spaces are shown as ·, tabs at the edge of a line as →.";
        foreach (var hunk in Hunks())
        {
            yield return string.Empty;
            yield return string.Create(CultureInfo.InvariantCulture, $"    @@ current line {hunk[0].Before + 1}, proposed line {hunk[0].After + 1} @@");
            foreach (var entry in hunk) yield return $"    {entry.Kind} {(entry.Kind == ' ' ? Content(entry) : Visible(Content(entry)))}";
        }
    }

    /// <summary>Each run of changes with the lines around it; runs whose context touches are one hunk.</summary>
    private IEnumerable<List<Entry>> Hunks()
    {
        var hunk = new List<Entry>();
        var end = 0;
        for (var index = 0; index < entries.Count; index++)
        {
            if (entries[index].Kind == ' ') continue;
            var start = Math.Max(end, index - ContextLines);
            if (hunk.Count > 0 && start > end)
            {
                yield return hunk;
                hunk = [];
            }

            end = Math.Min(entries.Count, index + 1 + ContextLines);
            hunk.AddRange(entries[start..end]);
        }

        if (hunk.Count > 0) yield return hunk;
    }

    /// <summary>A longest common subsequence, between the lines that both share at the start and at the end.</summary>
    private void Compare()
    {
        var first = 0;
        while (first < before.Length && first < after.Length && Same(first, first)) first++;
        var (beforeEnd, afterEnd) = (before.Length, after.Length);
        while (beforeEnd > first && afterEnd > first && Same(beforeEnd - 1, afterEnd - 1)) (beforeEnd, afterEnd) = (beforeEnd - 1, afterEnd - 1);

        for (var index = 0; index < first; index++) entries.Add(new Entry(' ', index, index));
        CompareMiddle(first, beforeEnd, afterEnd);
        for (var index = 0; index < before.Length - beforeEnd; index++) entries.Add(new Entry(' ', beforeEnd + index, afterEnd + index));
    }

    private void CompareMiddle(int first, int beforeEnd, int afterEnd)
    {
        var (rows, columns) = (beforeEnd - first, afterEnd - first);
        var common = (long)rows * columns <= MaximumComparisons ? CommonLengths(first, rows, columns) : null;
        var (left, right) = (0, 0);
        while (left < rows || right < columns)
        {
            var (current, proposed) = (first + left, first + right);
            if (common is not null && left < rows && right < columns && Same(current, proposed))
            {
                entries.Add(new Entry(' ', current, proposed));
                left++;
                right++;
            }
            else if (left < rows && (right == columns || common is null || common[left + 1, right] >= common[left, right + 1]))
            {
                entries.Add(new Entry('-', current, proposed));
                left++;
            }
            else
            {
                entries.Add(new Entry('+', current, proposed));
                right++;
            }
        }
    }

    /// <summary>How many lines the remainders from each pair of positions have in common.</summary>
    private int[,] CommonLengths(int first, int rows, int columns)
    {
        var common = new int[rows + 1, columns + 1];
        for (var row = rows - 1; row >= 0; row--)
        {
            for (var column = columns - 1; column >= 0; column--)
            {
                common[row, column] = Same(first + row, first + column) ? common[row + 1, column + 1] + 1 : Math.Max(common[row + 1, column], common[row, column + 1]);
            }
        }

        return common;
    }

    private bool Same(int current, int proposed) => Text(before[current]).SequenceEqual(Text(after[proposed]));

    private string Content(Entry entry) => Text(entry.Kind == '+' ? after[entry.After] : before[entry.Before]).ToString();

    /// <summary>A line without the carriage return of its line ending, which is reported separately.</summary>
    private static ReadOnlySpan<char> Text(string line) => line.EndsWith('\r') ? line.AsSpan(0, line.Length - 1) : line;

    private static string Visible(string line)
    {
        var trimmed = line.TrimEnd(' ', '\t');
        var text = trimmed.TrimStart(' ', '\t');
        var lead = trimmed.Length - text.Length;
        return line[..lead].Replace('\t', '→') + text + line[trimmed.Length..].Replace(' ', '·').Replace('\t', '→');
    }

    private readonly record struct Entry(char Kind, int Before, int After);
}
