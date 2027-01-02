using System.Globalization;

namespace Agentic.Tooling.Execution;

/// <summary>One path of a Git comparison. The line counts are <see langword="null"/> for binary content.</summary>
/// <param name="Status">Git's status with its similarity score, such as <c>M</c>, <c>R087</c> or <c>C100</c>.</param>
/// <param name="OldPath">The source of a rename or copy, otherwise <see langword="null"/>.</param>
internal sealed record ChangedFile(string Status, string Path, string? OldPath, bool Binary = false, int? Additions = null, int? Deletions = null)
{
    /// <summary>
    /// Reads the output of one Git diff with <c>--raw --numstat -z</c>, which supplies the status, the paths and the line counts,
    /// so rename detection runs once. NUL separators keep every path literal.
    /// </summary>
    public static IReadOnlyList<ChangedFile> Parse(string output)
    {
        var fields = output.Split('\0');
        var files = new List<ChangedFile>();
        var byPath = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var index = 0; index < fields.Length && fields[index].Length > 0;)
        {
            var field = fields[index++];
            if (field[0] == ':')
            {
                var status = field[(field.LastIndexOf(' ') + 1)..];
                var oldPath = status[0] is 'R' or 'C' ? fields[index++] : null;
                var path = fields[index++];
                byPath.TryAdd(path, files.Count);
                files.Add(new(status, path, oldPath));
                continue;
            }

            var counts = field.Split('\t', 3);
            if (counts.Length < 3) throw new InvalidOperationException("Cannot parse Git diff --numstat output.");
            var changed = counts[2];
            if (changed.Length == 0)
            {
                index++;
                changed = fields[index++];
            }

            if (!byPath.TryGetValue(changed, out var position)) continue;
            files[position] = counts[0] == "-"
                ? files[position] with { Binary = true }
                : files[position] with
                {
                    Additions = int.Parse(counts[0], CultureInfo.InvariantCulture),
                    Deletions = int.Parse(counts[1], CultureInfo.InvariantCulture),
                };
        }

        return files;
    }
}
