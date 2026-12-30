using System.Text;
using Agentic.Tooling.Packaging;
using Agentic.Tooling.Validation;

namespace Agentic.Tooling.Evals;

internal static class RepositoryEvalPackage
{
    internal static async Task<EvalPreparationCommand.AgenticCliPackage?> PackAgenticCliAsync(string repoRoot, string skillDirectory, string? explicitVersion, CancellationToken cancellationToken)
    {
        var usesCli = EvalPreparationCommand.EnumerateSkillFiles(skillDirectory)
            .Select(relative => (Path: $"skills/{Path.GetFileName(skillDirectory)}/{relative.Replace('\\', '/')}", File: Path.Combine(skillDirectory, relative)))
            .Where(entry => AgenticCliVersion.IsSkillDocument(entry.Path))
            .Any(entry => AgenticCliVersion.UsesAgenticCli(File.ReadAllText(entry.File)));
        if (!usesCli)
        {
            return null;
        }

        // The checkout's own build, whether or not its version was ever published. The arm's feed holds nothing else.
        var version = (await AgenticCliDevelopmentVersion.ResolveAsync(repoRoot, explicitVersion, cancellationToken: cancellationToken).ConfigureAwait(false)).Version;

        var feed = Directory.CreateTempSubdirectory("agentic-eval-cli-").FullName;
        var artifacts = Directory.CreateTempSubdirectory("agentic-eval-cli-build-");
        var log = new StringBuilder();
        string? package = null;
        try
        {
            package = await AgenticCliBuild.PackAsync(repoRoot, version, ContributorPackage.Fingerprint(repoRoot), feed, artifacts.FullName,
                line => { lock (log) { log.AppendLine(line); } }, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (package is null)
            {
                Directory.Delete(feed, recursive: true);
            }

            try
            {
                artifacts.Delete(recursive: true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }

        if (package is null)
        {
            throw new InvalidOperationException($"Packing Codebelt.Agentic.Cli for the eval failed:\n{log}");
        }

        return new EvalPreparationCommand.AgenticCliPackage(feed, package);
    }

}
