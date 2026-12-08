using System.Text;
using Agentic.Tooling.Execution;

namespace Agentic.Tooling.Validation;

internal static class ToolingLanguagePolicy
{
    private static readonly HashSet<string> OtherLanguages = new(StringComparer.OrdinalIgnoreCase)
    {
        ".ps1", ".psm1", ".sh", ".bash", ".zsh", ".fish", ".cmd", ".bat", ".py", ".js", ".mjs", ".cjs",
        ".ts", ".go", ".rs", ".fs", ".fsx", ".vb", ".rb", ".pl", ".php", ".exe",
    };

    /// <summary>
    /// Minimal parameter-forwarding / consumer-compatibility PowerShell entry points that hold no substantive logic.
    /// </summary>
    internal static readonly HashSet<string> AcceptedMinimalWrappers = new(StringComparer.Ordinal)
    {
        "scripts/sync-skill-install.ps1",
        "scripts/validate-dotnet-csrun.ps1",
    };

    private static bool IsExempt(string path) =>
        AcceptedMinimalWrappers.Contains(path);

    internal static async Task<IReadOnlyList<string>> InspectAsync(string root, CancellationToken cancellationToken)
    {
        var files = new StringBuilder();
        var errors = new StringBuilder();
        var git = await ChildProcess.RunAsync(new ChildProcessRequest("git", ["ls-files", "-z", "--cached", "--others", "--exclude-standard"], root,
                Timeout: TimeSpan.FromSeconds(30)),
            (line, isError) => (isError ? errors : files).Append(line).Append('\n'), onStarted: null, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (git.ExitCode != 0 || git.TimedOut)
        {
            throw new InvalidDataException($"Unable to inventory repository tooling with git ls-files: {errors.ToString().Trim()}");
        }

        return FindViolations(files.ToString().TrimEnd('\n').Split('\0', StringSplitOptions.RemoveEmptyEntries), path =>
        {
            var file = Path.Combine(root, path);
            if (!File.Exists(file))
            {
                return false;
            }

            if (Path.HasExtension(path))
            {
                return OtherLanguages.Contains(Path.GetExtension(path));
            }

            using var reader = File.OpenText(file);
            return reader.Read() == '#' && reader.Read() == '!';
        });
    }

    internal static string[] FindViolations(IEnumerable<string> paths, Func<string, bool> isForeignExecutable) => paths
        .Where(IsFirstPartyToolPath)
        .Where(path => !IsExempt(path) && isForeignExecutable(path))
        .Distinct(StringComparer.Ordinal)
        .Order(StringComparer.Ordinal)
        .ToArray();

    private static bool IsFirstPartyToolPath(string path)
    {
        var parts = path.Split('/');
        var owned = parts[0] is "scripts" or "tooling" ||
            (parts.Length >= 4 && parts[0] == "skills" && parts[1] != "skill-creator" && parts[2] == "scripts");
        return owned && !parts.SkipLast(1).Any(part => part is "fixtures" or "TestFixtures" or "vendor" or "third-party" or "bin" or "obj");
    }
}
