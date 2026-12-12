using System.Text;
using Agentic.Tooling.Execution;
using Agentic.Tooling.Packaging;

namespace Agentic.Tooling.Evals;

internal static partial class EvalPreparationCommand
{
    internal static async Task<AgenticCliPackage?> PackAgenticCliAsync(string repoRoot, string skillDirectory, string? explicitVersion, CancellationToken cancellationToken)
    {
        var usesCli = EnumerateSkillFiles(skillDirectory)
            .Select(relative => (Path: $"skills/{Path.GetFileName(skillDirectory)}/{relative.Replace('\\', '/')}", File: Path.Combine(skillDirectory, relative)))
            .Where(entry => AgenticCliVersion.IsSkillDocument(entry.Path))
            .Any(entry => AgenticCliVersion.UsesAgenticCli(File.ReadAllText(entry.File)));
        if (!usesCli)
        {
            return null;
        }

        // The authoritative version of this checkout, packed whether or not it was ever published.
        var version = (await AgenticCliVersion.ResolveAsync(repoRoot, explicitVersion, cancellationToken: cancellationToken).ConfigureAwait(false)).Version;

        var feed = Directory.CreateTempSubdirectory("agentic-eval-cli-").FullName;
        var log = new StringBuilder();
        var pack = await ChildProcess.RunAsync(
            new ChildProcessRequest("dotnet", ["pack", Path.Combine(repoRoot, AgenticCliVersion.Project), "-c", "Release", "-o", feed, "--nologo", $"-p:MinVerVersionOverride={version}"],
                repoRoot, new Dictionary<string, string> { ["MSBUILDDISABLENODEREUSE"] = "1", ["DOTNET_CLI_USE_MSBUILD_SERVER"] = "0", ["UseSharedCompilation"] = "false", ["DOTNET_NOLOGO"] = "1" }, TimeSpan.FromMinutes(5)),
            (line, _) => { lock (log) { log.AppendLine(line); } }, null, cancellationToken).ConfigureAwait(false);
        var package = Directory.GetFiles(feed, $"Codebelt.Agentic.Cli.{version}.nupkg").SingleOrDefault();
        if (pack.ExitCode != 0 || package is null)
        {
            Directory.Delete(feed, recursive: true);
            throw new InvalidOperationException($"Packing Codebelt.Agentic.Cli for the eval failed:\n{log}");
        }

        return new AgenticCliPackage(feed, package);
    }

}
