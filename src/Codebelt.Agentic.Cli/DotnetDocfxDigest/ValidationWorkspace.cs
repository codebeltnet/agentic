using System.Text.RegularExpressions;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxConfigLayout;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxProjectInputs;

namespace Codebelt.Agentic.Cli.DotnetDocfxDigest;

internal sealed class GitState
{
    public bool RepositoryFound { get; init; }
    public bool Available { get; init; }
    public HashSet<string>? ChangedFiles { get; set; }
    public HashSet<string> Added { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> Staged { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> Unstaged { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> Renamed { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> Deleted { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> Untracked { get; } = new(StringComparer.OrdinalIgnoreCase);

    public IEnumerable<string> AllDirty =>
        Staged.Concat(Unstaged).Concat(Renamed).Concat(Deleted).Concat(Untracked)
            .Distinct(StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// Per-run cache of repository and documentation inputs. Built once so callers never
/// re-parse <c>docfx.json</c>, re-enumerate Markdown, re-read Markdown, re-extract overwrite
/// sections, or re-scan project files. The namespace-to-project map is filled by whichever
/// API-model discovery runs and is used to scope sample compilation.
/// </summary>
internal sealed class ValidationWorkspace
{
    public required string RepoRoot { get; init; }
    public required string DocfxPath { get; init; }
    public required string DocfxWorkspace { get; init; }
    public required List<ProjectInfo> Projects { get; init; }
    public required List<ProjectInfo> LibraryProjects { get; init; }
    public required List<string> MarkdownFiles { get; init; }
    public required Dictionary<string, string> MarkdownTextByPath { get; init; }
    public required List<OverwriteSection> OverwriteSections { get; init; }
    public required List<ApprovedSkipEntry> SkipAllowlistEntries { get; init; }
    public Dictionary<string, List<ProjectInfo>> NamespaceProjects { get; } =
        new(StringComparer.Ordinal);
    public Dictionary<string, List<BaselineSkipMarker>> BaselineSkipMarkersByFile { get; } =
        new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, HashSet<int>> PreExistingSkipFencesByFile { get; } =
        new(StringComparer.OrdinalIgnoreCase);

    public string ReadMarkdown(string path)
    {
        var full = Path.GetFullPath(path);
        if (MarkdownTextByPath.TryGetValue(full, out var cached))
        {
            return cached;
        }

        try
        {
            cached = File.ReadAllText(full);
        }
        catch
        {
            cached = string.Empty;
        }

        MarkdownTextByPath[full] = cached;
        return cached;
    }
}

internal sealed record SampleOwnerInfo(string? Uid, string Symbol)
{
    public string DisplayName => Uid ?? Symbol;
}

internal sealed record ApprovedSkipEntry(
    string DiagnosticCode,
    string FilePath,
    string FullFilePath,
    string? Uid,
    string? Symbol,
    string Reason,
    string Approval,
    string Lifetime);

internal sealed record BaselineSkipMarker(int FenceIndex, string MarkerText, string Reason, string? Uid, string Symbol);

internal static class DocfxValidationWorkspaces
{
    public static void EnsureNamespaceProjectMap(ValidationWorkspace ws)
    {
        if (ws.NamespaceProjects.Count > 0)
        {
            return;
        }

        foreach (var project in ws.LibraryProjects)
        {
            foreach (var file in EnumerateProjectSourceFiles(project))
            {
                string text;
                try
                {
                    text = File.ReadAllText(file);
                }
                catch
                {
                    continue;
                }

                foreach (Match m in Regex.Matches(text, @"(?m)^\s*namespace\s+(?<ns>[\w.]+)", RegexOptions.None, TimeSpan.FromSeconds(5)))
                {
                    RegisterNamespaceProject(ws, m.Groups["ns"].Value, project);
                }
            }
        }
    }

    public static void RegisterNamespaceProject(ValidationWorkspace ws, string ns, ProjectInfo project)
    {
        if (string.IsNullOrEmpty(ns))
        {
            return;
        }

        if (!ws.NamespaceProjects.TryGetValue(ns, out var list))
        {
            list = new List<ProjectInfo>();
            ws.NamespaceProjects[ns] = list;
        }

        if (!list.Any(p => PathsEqual(p.Path, project.Path)))
        {
            list.Add(project);
        }
    }

    public static string? LongestNamespacePrefix(string uid, ValidationWorkspace ws) =>
        LongestNamespacePrefix(uid, ws.NamespaceProjects.Keys);

    public static string? LongestNamespacePrefix(string uid, IEnumerable<string> namespaces)
    {
        string? best = null;
        foreach (var ns in namespaces)
        {
            if ((string.Equals(uid, ns, StringComparison.Ordinal) ||
                 uid.StartsWith(ns + ".", StringComparison.Ordinal)) &&
                (best is null || ns.Length > best.Length))
            {
                best = ns;
            }
        }

        return best;
    }

    public static SampleOwnerInfo ResolveSampleOwner(ValidationWorkspace ws, SampleFence sample)
    {
        var sections = ws.OverwriteSections
            .Where(section => PathsEqual(section.File, sample.File))
            .OrderBy(section => section.BodyStartLine)
            .ToList();
        return ResolveSampleOwner(sections, sample);
    }

    public static SampleOwnerInfo ResolveSampleOwner(List<OverwriteSection> sections, SampleFence sample)
    {
        var owner = sections.FirstOrDefault(section =>
                        sample.StartLine >= section.BodyStartLine &&
                        sample.StartLine <= section.BodyEndLine) ??
                    sections.FirstOrDefault();

        var uid = owner?.Uid;
        var symbol = !string.IsNullOrWhiteSpace(uid)
            ? uid
            : ExtractPrimarySymbol(sample.Code) ?? Path.GetFileNameWithoutExtension(sample.File);

        return new SampleOwnerInfo(uid, symbol);
    }

    public static string? ExtractPrimarySymbol(string code)
    {
        var match = Regex.Match(code, @"\b(class|struct|record|interface|enum)\s+(?<name>\w+)", RegexOptions.None, TimeSpan.FromSeconds(5));
        return match.Success ? match.Groups["name"].Value : null;
    }
}
