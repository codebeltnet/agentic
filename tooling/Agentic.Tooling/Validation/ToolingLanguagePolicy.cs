using System.Text;
using Agentic.Tooling.Execution;

namespace Agentic.Tooling.Validation;

internal static class ToolingLanguagePolicy
{
    private static readonly HashSet<string> OtherLanguages = new(StringComparer.OrdinalIgnoreCase)
    {
        // Shells and scripting languages.
        ".ps1", ".psm1", ".sh", ".bash", ".zsh", ".fish", ".ksh", ".csh", ".cmd", ".bat", ".vbs", ".wsf", ".py", ".js", ".mjs", ".cjs",
        ".jsx", ".ts", ".tsx", ".rb", ".pl", ".php", ".lua", ".r", ".jl", ".tcl", ".awk", ".groovy",
        // Compiled languages other than C#.
        ".go", ".rs", ".fs", ".fsx", ".vb", ".java", ".kt", ".kts", ".scala", ".c", ".h", ".cc", ".cpp", ".cxx", ".hpp",
        ".m", ".swift", ".dart", ".ex", ".exs", ".zig",
        // Prebuilt executables and libraries.
        ".exe", ".dll", ".so", ".dylib", ".jar",
    };

    /// <summary>
    /// Minimal parameter-forwarding PowerShell entry points that hold no substantive logic.
    /// </summary>
    internal static readonly HashSet<string> AcceptedMinimalWrappers = new(StringComparer.Ordinal)
    {
        "tooling/sync-skill-install.ps1",
    };

    /// <summary>
    /// Scripts in a language that their platform requires. Git runs its hooks in its own POSIX shell, and an installed hook works
    /// without .NET, the CLI or the skill.
    /// </summary>
    internal static readonly HashSet<string> PlatformRequiredScripts = new(StringComparer.Ordinal)
    {
        "skills/git-worktree-hardlink/scripts/worktree-hardlink.sh",
    };

    private static bool IsExempt(string path) =>
        AcceptedMinimalWrappers.Contains(path) || PlatformRequiredScripts.Contains(path);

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
                return HasForeignExtension(path);
            }

            using var reader = File.OpenText(file);
            return reader.Read() == '#' && reader.Read() == '!';
        });
    }

    internal static bool HasForeignExtension(string path) => OtherLanguages.Contains(Path.GetExtension(path));

    internal static string[] FindViolations(IEnumerable<string> paths, Func<string, bool> isForeignExecutable) => paths
        .Where(IsFirstPartyToolPath)
        .Where(path => !IsExempt(path) && isForeignExecutable(path))
        .Distinct(StringComparer.Ordinal)
        .Order(StringComparer.Ordinal)
        .ToArray();

    private static bool IsFirstPartyToolPath(string path)
    {
        var parts = path.Split('/');
        var owned = parts[0] is "src" or "test" or "tooling" or "scripts" ||
            (parts.Length >= 4 && parts[0] == "skills" && parts[1] != "skill-creator" && parts[2] == "scripts");
        return owned && !parts.SkipLast(1).Any(part => part is "fixtures" or "TestFixtures" or "vendor" or "third-party" or "bin" or "obj");
    }
}
