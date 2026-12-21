using System.Text;
using System.Text.RegularExpressions;
using Agentic.Tooling.Execution;

namespace Agentic.Tooling.Validation;

/// <summary>
/// Reads repository files and inventories either from the working tree or from a Git revision (<c>--ref</c>).
/// </summary>
internal sealed partial class RepoSourceReader
{
    private readonly Func<string, CancellationToken, Task<string>>? customReader;
    private readonly Func<string, CancellationToken, Task<bool>>? customExists;
    private string[]? trackedPathsCache;

    public RepoSourceReader(string repositoryRoot, string? gitRef = null)
    {
        RepositoryRoot = Path.GetFullPath(repositoryRoot);
        GitRef = string.IsNullOrWhiteSpace(gitRef) ? null : gitRef.Trim();
    }

    internal RepoSourceReader(string repositoryRoot, string? gitRef,
        Func<string, CancellationToken, Task<string>> customReader,
        Func<string, CancellationToken, Task<bool>>? customExists = null)
    {
        RepositoryRoot = Path.GetFullPath(repositoryRoot);
        GitRef = string.IsNullOrWhiteSpace(gitRef) ? null : gitRef.Trim();
        this.customReader = customReader;
        this.customExists = customExists;
    }

    public string RepositoryRoot { get; }

    public string? GitRef { get; }

    public bool IsWorkingTree => GitRef is null;

    public async Task<string> ReadTextAsync(string relativePath, CancellationToken cancellationToken)
    {
        var normalized = NormalizeRelativePath(relativePath);
        if (customReader is not null)
        {
            return await customReader(normalized, cancellationToken).ConfigureAwait(false);
        }

        if (GitRef is null)
        {
            var fullPath = Path.Combine(RepositoryRoot, normalized);
            if (!File.Exists(fullPath))
            {
                throw new InvalidDataException($"Missing file: {normalized}");
            }

            return await File.ReadAllTextAsync(fullPath, Encoding.UTF8, cancellationToken).ConfigureAwait(false);
        }

        return await GitAsync(["show", $"{GitRef}:{normalized}"], $"Missing file at ref '{GitRef}': {normalized}", cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<bool> ExistsAsync(string relativePath, CancellationToken cancellationToken)
    {
        var normalized = NormalizeRelativePath(relativePath);
        if (customExists is not null)
        {
            return await customExists(normalized, cancellationToken).ConfigureAwait(false);
        }

        if (GitRef is null)
        {
            return File.Exists(Path.Combine(RepositoryRoot, normalized));
        }

        var tracked = await ListTrackedPathsAsync(cancellationToken).ConfigureAwait(false);
        return tracked.Contains(normalized, StringComparer.Ordinal);
    }

    /// <summary>
    /// The sources a file-based app compiles, read at this reader's ref: <paramref name="relativePath"/> and every file
    /// its <c>#:include</c> lines name, as repository-relative paths.
    /// </summary>
    public async Task<IEnumerable<string>> CompiledFilesAsync(string relativePath, CancellationToken cancellationToken)
    {
        var text = await ReadTextAsync(relativePath, cancellationToken).ConfigureAwait(false);
        var directory = Path.Combine(RepositoryRoot, Path.GetDirectoryName(relativePath)!);
        return text.Split('\n').Select(line => line.Trim()).Where(line => line.StartsWith("#:include ", StringComparison.Ordinal))
            .Select(line => Path.GetRelativePath(RepositoryRoot, Path.GetFullPath(Path.Combine(directory, line["#:include ".Length..].Trim()))).Replace('\\', '/'))
            .Prepend(relativePath);
    }

    public async Task<string[]> ListFilesAsync(string relativeDirectory, CancellationToken cancellationToken)
    {
        var normalized = NormalizeRelativePath(relativeDirectory).TrimEnd('/');
        if (GitRef is null)
        {
            var fullPath = Path.Combine(RepositoryRoot, normalized);
            if (!Directory.Exists(fullPath))
            {
                throw new InvalidDataException($"Missing path: {normalized}");
            }

            return Directory.EnumerateFiles(fullPath, "*", SearchOption.AllDirectories)
                .Select(file => Path.GetRelativePath(fullPath, file).Replace('\\', '/'))
                .Order(StringComparer.Ordinal)
                .ToArray();
        }

        var prefix = normalized + "/";
        var tracked = await ListTrackedPathsAsync(cancellationToken).ConfigureAwait(false);
        var matches = tracked
            .Where(path => path.StartsWith(prefix, StringComparison.Ordinal))
            .Select(path => path[prefix.Length..])
            .Order(StringComparer.Ordinal)
            .ToArray();
        if (matches.Length == 0)
        {
            throw new InvalidDataException($"Missing path at ref '{GitRef}': {normalized}");
        }

        return matches;
    }

    public async Task<string[]> ListTrackedPathsAsync(CancellationToken cancellationToken)
    {
        if (trackedPathsCache is not null)
        {
            return trackedPathsCache;
        }

        string[] arguments = GitRef is null
            ? ["ls-files", "-z"]
            : ["ls-tree", "-r", "-z", "--name-only", GitRef];
        var output = await GitAsync(arguments, "Unable to enumerate tracked repository files for validation.", cancellationToken)
            .ConfigureAwait(false);
        trackedPathsCache = output
            .TrimEnd('\n')
            .Split('\0', StringSplitOptions.RemoveEmptyEntries)
            .Select(NormalizeRelativePath)
            .Order(StringComparer.Ordinal)
            .ToArray();
        return trackedPathsCache;
    }

    /// <summary>
    /// Lists every tracked blob path and its Git blob SHA-1 at <see cref="GitRef"/> in a single <c>git ls-tree</c> call.
    /// </summary>
    internal async Task<IReadOnlyDictionary<string, string>> ListTrackedBlobHashesAsync(CancellationToken cancellationToken)
    {
        if (GitRef is null)
        {
            throw new InvalidOperationException("ListTrackedBlobHashesAsync requires a Git ref.");
        }

        var output = await GitAsync(["ls-tree", "-r", "-z", GitRef], $"Unable to inspect Git tree at ref '{GitRef}'.", cancellationToken)
            .ConfigureAwait(false);
        var hashes = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var record in output.TrimEnd('\n').Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            var tab = record.IndexOf('\t');
            if (tab <= 0 || tab + 1 >= record.Length)
            {
                continue;
            }

            var header = record[..tab].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (header.Length == 3 && header[1] == "blob")
            {
                hashes[NormalizeRelativePath(record[(tab + 1)..])] = header[2];
            }
        }

        return hashes;
    }

    public async Task<string[]> ListWorktreeOrTrackedSubtreesAsync(string[] roots, CancellationToken cancellationToken)
    {
        if (GitRef is not null)
        {
            return await ListTrackedPathsAsync(cancellationToken).ConfigureAwait(false);
        }

        var paths = new List<string>();
        foreach (var root in roots)
        {
            var fullPath = Path.Combine(RepositoryRoot, root);
            if (!Directory.Exists(fullPath))
            {
                continue;
            }

            foreach (var file in Directory.EnumerateFiles(fullPath, "*", SearchOption.AllDirectories))
            {
                paths.Add(Path.GetRelativePath(RepositoryRoot, file).Replace('\\', '/'));
            }
        }

        return paths.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
    }

    public static string NormalizeRelativePath(string path)
    {
        var normalized = path.Replace('\\', '/');
        return normalized.StartsWith("./", StringComparison.Ordinal) ? normalized[2..] : normalized;
    }

    public static void RequireContains(string name, string content, string needle)
    {
        if (!content.Contains(needle, StringComparison.Ordinal))
        {
            throw new InvalidDataException($"{name} must contain '{needle}'");
        }
    }

    public static void RequireNotContains(string name, string content, string needle)
    {
        if (content.Contains(needle, StringComparison.Ordinal))
        {
            throw new InvalidDataException($"{name} must not contain '{needle}'");
        }
    }

    public static void RequireMatch(string name, string content, string pattern, RegexOptions options = RegexOptions.CultureInvariant)
    {
        if (!Regex.IsMatch(content, pattern, options))
        {
            throw new InvalidDataException($"{name} must match regex '{pattern}'");
        }
    }

    public static void RequireNormalizedEqual(string left, string right, string message)
    {
        if (!string.Equals(left.ReplaceLineEndings("\n"), right.ReplaceLineEndings("\n"), StringComparison.Ordinal))
        {
            throw new InvalidDataException(message);
        }
    }

    public static string ApplyReplacements(string content, IReadOnlyDictionary<string, string> replacements)
    {
        var updated = content;
        foreach (var (key, value) in replacements)
        {
            updated = updated.Replace(key, value, StringComparison.Ordinal);
        }

        return updated;
    }

    public static void RequireNoUnexpectedPlaceholders(string name, string content, params string[] allowed)
    {
        var allowedSet = allowed.Length == 0 ? null : new HashSet<string>(allowed, StringComparer.Ordinal);
        var remaining = PlaceholderPattern().Matches(content)
            .Select(match => match.Value)
            .Distinct(StringComparer.Ordinal)
            .Where(token => allowedSet is null || !allowedSet.Contains(token))
            .Order(StringComparer.Ordinal)
            .ToArray();
        if (remaining.Length > 0)
        {
            throw new InvalidDataException($"{name} still has unresolved placeholders: {string.Join(", ", remaining)}");
        }
    }

    private async Task<string> GitAsync(string[] arguments, string errorMessage, CancellationToken cancellationToken)
    {
        var output = new StringBuilder();
        var errors = new StringBuilder();
        var result = await ChildProcess.RunAsync(new ChildProcessRequest("git", arguments, RepositoryRoot, Timeout: TimeSpan.FromSeconds(30)),
            (line, isError) => (isError ? errors : output).Append(line).Append('\n'), onStarted: null, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (result.ExitCode != 0 || result.TimedOut)
        {
            var detail = errors.ToString().Trim();
            throw new InvalidDataException(string.IsNullOrEmpty(detail) ? errorMessage : $"{errorMessage} ({detail})");
        }

        // Preserve exact file content for git show while stripping the single trailing line terminator added by the line callback.
        if (output.Length > 0 && output[^1] == '\n')
        {
            output.Length--;
        }

        return output.ToString();
    }

    [GeneratedRegex(@"\{[A-Za-z0-9_]+\}", RegexOptions.CultureInvariant)]
    private static partial Regex PlaceholderPattern();
}
