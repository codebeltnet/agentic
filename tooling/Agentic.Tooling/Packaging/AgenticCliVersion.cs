using System.Text.RegularExpressions;
using Agentic.Tooling.Validation;

namespace Agentic.Tooling.Packaging;

/// <summary>
/// The intended release version of <c>Codebelt.Agentic.Cli</c>: the one version every skill pins as
/// <c>dnx Codebelt.Agentic.Cli@&lt;version&gt;</c>. It is the single declaration of that version. Development packs it with
/// <c>-p:MinVerVersionOverride=&lt;version&gt;</c>, the release tag must name it, and the Templates suite rejects mixed pins.
/// </summary>
internal static partial class AgenticCliVersion
{
    public const string PackageId = "Codebelt.Agentic.Cli";

    public const string Project = "src/Codebelt.Agentic.Cli/Codebelt.Agentic.Cli.csproj";

    /// <summary>The skill files that may pin the tool: Markdown, JSON and C# under <c>skills/</c>.</summary>
    public static bool IsPinningDocument(string relativePath) =>
        relativePath.StartsWith("skills/", StringComparison.Ordinal) &&
        (relativePath.EndsWith(".md", StringComparison.Ordinal) || relativePath.EndsWith(".json", StringComparison.Ordinal) || relativePath.EndsWith(".cs", StringComparison.Ordinal));

    /// <summary>The distinct versions <paramref name="content"/> pins.</summary>
    public static IEnumerable<string> FindPins(string content) => Pin().Matches(content).Select(match => match.Groups[1].Value);

    /// <summary>Returns the single version that <paramref name="documents"/> pin, or fails naming every version found.</summary>
    public static string Resolve(IEnumerable<(string Path, string Content)> documents)
    {
        var versions = documents.SelectMany(document => FindPins(document.Content).Select(version => (version, document.Path)))
            .GroupBy(pin => pin.version, StringComparer.Ordinal)
            .ToArray();
        return versions switch
        {
            [var single] => single.Key,
            [] => throw new InvalidDataException($"No skill pins {PackageId}@<version>, so the intended release version is unknown."),
            _ => throw new InvalidDataException($"Skills must pin one {PackageId} version, the intended release version; found " +
                string.Join("; ", versions.Select(group => $"{group.Key} in {string.Join(", ", group.Select(pin => pin.Path).Distinct(StringComparer.Ordinal).Take(3))}"))),
        };
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<RepoSourceReader, Task<string>> Versions = new();

    /// <summary>Reads the intended release version from the tracked skills of <paramref name="source"/>, once per reader.</summary>
    public static Task<string> ReadAsync(RepoSourceReader source, CancellationToken cancellationToken) =>
        Versions.GetValue(source, reader => ReadCoreAsync(reader, cancellationToken));

    /// <summary>The documented invocation prefix for <paramref name="version"/>: <c>dnx Codebelt.Agentic.Cli@&lt;version&gt; --yes --</c>.</summary>
    public static string Command(string version) => $"dnx {PackageId}@{version} --yes --";

    private static async Task<string> ReadCoreAsync(RepoSourceReader source, CancellationToken cancellationToken)
    {
        var documents = new List<(string, string)>();
        foreach (var path in (await source.ListTrackedPathsAsync(cancellationToken).ConfigureAwait(false)).Where(IsPinningDocument))
        {
            documents.Add((path, await source.ReadTextAsync(path, cancellationToken).ConfigureAwait(false)));
        }

        return Resolve(documents);
    }

    /// <summary>Reads the intended release version from the skills in the working tree at <paramref name="repositoryRoot"/>.</summary>
    public static string Read(string repositoryRoot)
    {
        var skills = Path.Combine(repositoryRoot, "skills");
        return Resolve(Directory.EnumerateFiles(skills, "*", SearchOption.AllDirectories)
            .Select(file => (Path: Path.GetRelativePath(repositoryRoot, file).Replace('\\', '/'), File: file))
            .Where(entry => IsPinningDocument(entry.Path) && !entry.Path.Split('/').Any(part => part is "bin" or "obj"))
            .Select(entry => (entry.Path, File.ReadAllText(entry.File))));
    }

    [GeneratedRegex(@"Codebelt\.Agentic\.Cli@(\d+\.\d+\.\d+(?:-[0-9A-Za-z.-]+)?)", RegexOptions.CultureInvariant)]
    private static partial Regex Pin();
}
