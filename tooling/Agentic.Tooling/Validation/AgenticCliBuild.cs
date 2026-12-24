using Agentic.Tooling.Execution;

namespace Agentic.Tooling.Validation;

/// <summary>
/// Builds the <c>Codebelt.Agentic.Cli</c> project of a repository tree into a private artifacts path, so callers run the
/// exact capabilities of that tree.
/// </summary>
internal static class AgenticCliBuild
{
    public const string Project = Packaging.AgenticCliVersion.Project;

    // Output templates are embedded at build time and are not distributed with the skill.
    private const string DocfxAssets = "assets/dotnet-docfx-digest/";

    internal static IEnumerable<string> SourceFiles(string root)
    {
        var assets = Path.Combine(root, DocfxAssets);
        return Directory.EnumerateFiles(Path.Combine(root, "src"), "*", SearchOption.AllDirectories)
            .Concat(Directory.Exists(assets) ? Directory.EnumerateFiles(assets) : []);
    }

    /// <summary>The tracked files a build of the tool needs: the distributable sources and the root build and analyzer settings.</summary>
    public static bool IsBuildInput(string path) =>
        path.StartsWith("src/", StringComparison.Ordinal) || path.StartsWith(DocfxAssets, StringComparison.Ordinal) ||
        path is ".editorconfig" or "Directory.Build.props" or "Directory.Build.targets" or "Directory.Packages.props";

    /// <summary>Copies the working tree's build inputs, without build output, from <paramref name="root"/> to <paramref name="destination"/>.</summary>
    public static void CopyBuildInputs(string root, string destination)
    {
        var files = SourceFiles(root)
            .Concat(Directory.EnumerateFiles(root));
        foreach (var file in files)
        {
            var relative = Path.GetRelativePath(root, file).Replace('\\', '/');
            if (IsBuildInput(relative) && !relative.Split('/').Any(part => part is "bin" or "obj"))
            {
                var target = Path.Combine(destination, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(file, target, overwrite: true);
            }
        }
    }

    /// <summary>Builds the tool under <paramref name="root"/> and returns the path of its built <c>agentic.dll</c>.</summary>
    public static async Task<string> BuildAsync(string root, string artifacts, Action<string> onLine, CancellationToken cancellationToken)
    {
        string? targetPath = null;
        var outcome = await ChildProcess.RunAsync(
            new ChildProcessRequest(
                "dotnet",
                ["build", Path.Combine(root, Project), "-c", "Release", "--artifacts-path", artifacts, "--nologo", "-v", "quiet", "-t:Build", "-getProperty:TargetPath"],
                root,
                new Dictionary<string, string> { ["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1", ["DOTNET_NOLOGO"] = "1", ["MSBUILDDISABLENODEREUSE"] = "1" },
                TimeSpan.FromMinutes(4)),
            (line, isStderr) =>
            {
                if (!isStderr && line.Trim() is { Length: > 0 } trimmed)
                {
                    targetPath = trimmed;
                }

                onLine(line);
            },
            onStarted: null,
            cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return outcome.TimedOut || outcome.ExitCode != 0 || !File.Exists(targetPath)
            ? throw new InvalidDataException($"Building {Project} failed (exit {outcome.ExitCode?.ToString() ?? "timeout"}).")
            : targetPath;
    }
}
