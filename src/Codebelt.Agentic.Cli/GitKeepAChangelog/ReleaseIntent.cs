using System.Text.RegularExpressions;
using Agentic.Tooling.Versioning;

namespace Codebelt.Agentic.Cli.GitKeepAChangelog;

/// <summary>
/// Reads the release that a merged pull request was intended for from the subject of its merge or squash commit.
/// Only a version prefix in the position where the Codebelt branch and pull request conventions put it counts; a version
/// that a subject merely mentions, such as a dependency update, does not. Intent is history, never version authority.
/// </summary>
internal static class ReleaseIntent
{
    private const string Version = ReleaseVersionConvention.SemanticVersionPattern;

    // V0.19.0/deliver (#66), 0.19.0/deliver (#66), v0.17.2 proportionate validation (#61). Prose after a version is
    // only a pull request title when the hosting service appended the pull request number.
    private static readonly Regex TitleRegex = new(
        $@"^(?:[vV](?<version>{Version})/\S.*|(?<version>{Version})/\S.*\(#\d+\)|[vV](?<version>{Version})(?:[\s:].*)?\(#\d+\))$",
        RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture, TimeSpan.FromSeconds(2));

    // Merge pull request #66 from owner/v0.19.0/deliver; Merge branch 'v0.19.0/deliver' into main;
    // Merge remote-tracking branch 'origin/v0.19.0/deliver'. The branch that a merge goes into is not what was merged.
    private static readonly Regex MergeRegex = new(
        @"^Merge (?:pull request #\d+ from [^/\s]+/(?<branch>\S+)|branch '(?<branch>[^']+)'.*|remote-tracking branch '[^/']+/(?<branch>[^']+)'.*)$",
        RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture, TimeSpan.FromSeconds(2));

    /// <summary>Extracts the canonical intended version from a commit <paramref name="subject"/>.</summary>
    public static bool TryParse(string subject, out string version)
    {
        var title = TitleRegex.Match(subject);
        if (title.Success)
        {
            return ReleaseVersionConvention.TryParseVersion(title.Groups["version"].Value, out version);
        }

        var merge = MergeRegex.Match(subject);
        if (merge.Success)
        {
            var branch = merge.Groups["branch"].Value;
            return ReleaseVersionConvention.TryParseBranchVersion(branch.StartsWith('V') ? $"v{branch[1..]}" : branch, out version);
        }

        version = string.Empty;
        return false;
    }
}
