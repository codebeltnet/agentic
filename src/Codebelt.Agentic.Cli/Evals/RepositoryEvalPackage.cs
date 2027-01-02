using System.Text;
using Agentic.Evals;
using Agentic.Tooling.Packaging;
using Agentic.Tooling.Validation;

namespace Agentic.Tooling.Evals;

/// <summary>Packs the tool under evaluation from an Agentic checkout, for <c>prepare-evals</c> and for <c>skill-evaluations</c> run from a build.</summary>
internal static class RepositoryEvalPackage
{
    internal static async Task<AgenticCliPackage> PackAgenticCliAsync(string checkout, string? explicitVersion, CancellationToken cancellationToken)
    {
        // The checkout's own build, whether or not its version was ever published. The arm's feed holds nothing else.
        var version = (await AgenticCliDevelopmentVersion.ResolveAsync(checkout, explicitVersion, cancellationToken: cancellationToken).ConfigureAwait(false)).Version;
        var fingerprint = AgenticCliBuild.Fingerprint(checkout);

        var feed = Directory.CreateTempSubdirectory("agentic-eval-cli-");
        var artifacts = Directory.CreateTempSubdirectory("agentic-eval-cli-build-");
        var log = new StringBuilder();
        AgenticCliPackage? result = null;
        try
        {
            var package = await AgenticCliBuild.PackAsync(checkout, version, fingerprint, feed.FullName, artifacts.FullName,
                line => { lock (log) { log.AppendLine(line); } }, cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException($"Packing {AgenticCliVersion.PackageId} for the eval failed:\n{log}");
            if (AgenticCliBuild.Fingerprint(checkout) != fingerprint)
                throw new InvalidOperationException($"The sources of {AgenticCliVersion.PackageId} changed while they were packed, so the package cannot be identified. Nothing was prepared. Run the command again when they are stable.");
            return result = new AgenticCliPackage(feed.FullName, package, $"{version}{AgenticCliBuild.LocalMarker}{fingerprint}", AgenticCliSource.Checkout, explicitVersion is not null);
        }
        finally
        {
            if (result is null) IsolatedDotnet.DeleteScratch(feed);
            IsolatedDotnet.DeleteScratch(artifacts);
        }
    }
}
