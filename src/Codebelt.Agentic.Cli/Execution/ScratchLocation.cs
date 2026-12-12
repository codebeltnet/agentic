using Agentic.Evals;

namespace Agentic.Tooling.Execution;

/// <summary>Whether generated output may be written to a path; see Scratch File Isolation in AGENTS.md.</summary>
internal enum ScratchVerdict
{
    /// <summary>Outside the repository, or under its <c>.bot/</c> directory while git ignores it.</summary>
    Allowed,

    /// <summary>Inside the repository but outside <c>.bot/</c>, where it would become part of the working tree.</summary>
    OutsideBot,

    /// <summary>Under <c>.bot/</c>, but git does not confirm that it ignores the path.</summary>
    NotIgnored,
}

/// <summary>The one implementation of the rule that generated output inside the repository stays under the git-ignored <c>.bot/</c>.</summary>
internal static class ScratchLocation
{
    /// <summary>
    /// Classifies <paramref name="path"/> relative to <paramref name="repositoryRoot"/>. In a Git checkout the check fails
    /// closed: when git cannot confirm that it ignores the path, because it fails or times out, the path is refused.
    /// </summary>
    public static async Task<ScratchVerdict> CheckAsync(string repositoryRoot, string path, CancellationToken cancellationToken)
    {
        if (!EvalPaths.IsPathInside(repositoryRoot, path))
        {
            return ScratchVerdict.Allowed;
        }

        if (!EvalPaths.IsPathInside(Path.Combine(repositoryRoot, ".bot"), path))
        {
            return ScratchVerdict.OutsideBot;
        }

        if (!Directory.Exists(Path.Combine(repositoryRoot, ".git")) && !File.Exists(Path.Combine(repositoryRoot, ".git")))
        {
            return ScratchVerdict.Allowed;
        }

        var outcome = await ChildProcess.RunAsync(
            new ChildProcessRequest("git", ["-C", repositoryRoot, "check-ignore", "-q", "--", path], repositoryRoot, Timeout: TimeSpan.FromSeconds(15)),
            static (_, _) => { },
            onStarted: null,
            cancellationToken).ConfigureAwait(false);
        return outcome.ExitCode == 0 ? ScratchVerdict.Allowed : ScratchVerdict.NotIgnored;
    }
}
