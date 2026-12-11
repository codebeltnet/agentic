using Agentic.Tooling.Execution;

namespace Agentic.Tooling.Validation;

/// <summary>
/// Builds the <c>Codebelt.Agentic.Cli</c> project of a repository tree (the working tree, or files staged from a Git
/// revision) into a private artifacts path, so regression drivers run the exact capabilities of that tree.
/// </summary>
internal static class AgenticCliBuild
{
    public const string Project = "tooling/src/Codebelt.Agentic.Cli/Codebelt.Agentic.Cli.csproj";

    /// <summary>The tracked files a build of the tool needs: its project, the sources it links, and the tooling build settings.</summary>
    public static bool IsBuildInput(string path) =>
        path.StartsWith("tooling/src/", StringComparison.Ordinal) ||
        path is "tooling/Directory.Build.props" or "tooling/Directory.Packages.props" or "tooling/global.json" ||
        (path.StartsWith("scripts/eval-runners/", StringComparison.Ordinal) && path.EndsWith(".cs", StringComparison.Ordinal));

    /// <summary>
    /// Builds the tool of <paramref name="source"/> under <paramref name="work"/> and returns its <c>agentic.dll</c>. A
    /// revision's tracked build inputs are staged under <c>work/tree</c> first, so the build sees exactly that revision.
    /// </summary>
    public static async Task<string> BuildAsync(RepoSourceReader source, string work, Action<string> onLine, CancellationToken cancellationToken)
    {
        var root = source.RepositoryRoot;
        if (!source.IsWorkingTree)
        {
            root = Path.Combine(work, "tree");
            await StageAsync(source, root, (await source.ListTrackedPathsAsync(cancellationToken).ConfigureAwait(false)).Where(IsBuildInput), cancellationToken)
                .ConfigureAwait(false);
        }

        return await BuildAsync(root, Path.Combine(work, "cli"), onLine, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Writes <paramref name="paths"/> as <paramref name="source"/> has them under <paramref name="tree"/>.</summary>
    public static async Task StageAsync(RepoSourceReader source, string tree, IEnumerable<string> paths, CancellationToken cancellationToken)
    {
        var utf8NoBom = new System.Text.UTF8Encoding(false);
        foreach (var relative in paths.Distinct(StringComparer.Ordinal))
        {
            var destination = Path.Combine(tree, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            await File.WriteAllTextAsync(destination, await source.ReadTextAsync(relative, cancellationToken).ConfigureAwait(false), utf8NoBom, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    /// <summary>Copies the working tree's build inputs, without build output, from <paramref name="root"/> to <paramref name="destination"/>.</summary>
    public static void CopyBuildInputs(string root, string destination)
    {
        var files = Directory.EnumerateFiles(Path.Combine(root, "tooling", "src"), "*", SearchOption.AllDirectories)
            .Concat(Directory.EnumerateFiles(Path.Combine(root, "tooling"), "*", SearchOption.TopDirectoryOnly))
            .Concat(Directory.EnumerateFiles(Path.Combine(root, "scripts", "eval-runners"), "*.cs", SearchOption.AllDirectories));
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
