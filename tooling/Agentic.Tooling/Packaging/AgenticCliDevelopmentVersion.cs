using Agentic.Tooling.Execution;
using Codebelt.Agentic.Cli.DotnetNugetUpdate;
using Codebelt.Agentic.Cli.Installation;

namespace Agentic.Tooling.Packaging;

/// <summary>
/// The version that development builds of <c>Codebelt.Agentic.Cli</c> carry. It is deliberately not a
/// <see cref="ResolvedVersion"/>: nothing that needs release authority accepts it.
/// </summary>
/// <param name="Version">A stable version, because versionless <c>dnx</c> excludes prerelease packages.</param>
/// <param name="IsTemporary">Whether the version was derived from the latest official package because no intended one applies.</param>
/// <param name="Detail">What established the version.</param>
internal sealed record DevelopmentVersion(string Version, bool IsTemporary, string Detail);

/// <summary>The latest listed, stable version that a source publishes. <paramref name="Known"/> is false when the source could not be read.</summary>
internal sealed record OfficialVersion(bool Known, string? Latest, string Detail);

/// <summary>
/// Resolves the version for building, validating and evaluating a checkout: the authoritative one of
/// <see cref="AgenticCliVersion"/> where there is one, and otherwise the patch version after the latest official package.
/// That temporary version only makes the package usable. It never decides, predicts or reserves a release.
/// </summary>
internal static class AgenticCliDevelopmentVersion
{
    /// <summary>The SDK's own search, which leaves out unlisted versions, retries transient errors and names a source that it could not read.</summary>
    internal static readonly IReadOnlyList<string> SearchArguments = ["package", "search", AgenticCliVersion.PackageId, "--exact-match", "--format", "json"];

    private static readonly TimeSpan SearchTimeout = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Asks the official source only when no version is intended. An invalid explicit version throws
    /// <see cref="ArgumentException"/>; unusable version intent and an unknown official version throw <see cref="InvalidDataException"/>.
    /// </summary>
    public static async Task<DevelopmentVersion> ResolveAsync(
        string repositoryRoot,
        string? explicitVersion = null,
        string officialSource = ContributorPackageOptions.NuGetOrg,
        Func<string, string?>? getEnvironmentVariable = null,
        CancellationToken cancellationToken = default)
    {
        var resolution = await AgenticCliVersion.TryResolveAsync(repositoryRoot, explicitVersion, getEnvironmentVariable, cancellationToken).ConfigureAwait(false);
        if (resolution.Resolved is { } intended)
        {
            return new DevelopmentVersion(intended.Version, IsTemporary: false, intended.Detail);
        }

        if (!resolution.IsIntentAbsent)
        {
            throw new InvalidDataException(FormatUnusableIntent(resolution.Reason));
        }

        var official = await FindLatestOfficialAsync(officialSource, httpCache: null, cancellationToken).ConfigureAwait(false);
        return official.Latest is { } latest
            ? After(latest, resolution.Reason)
            : throw new InvalidDataException(FormatUnknownOfficial(official.Detail));
    }

    /// <summary>The temporary version for development after the official <paramref name="latest"/>.</summary>
    public static DevelopmentVersion After(string latest, string reason)
    {
        var version = NuGetVersion.Parse(latest);
        return new DevelopmentVersion($"{version.Major}.{version.Minor}.{version.Patch + 1}", IsTemporary: true,
            $"the official {latest} plus one patch, temporary and without release authority ({reason})");
    }

    public static string FormatUnusableIntent(string reason) =>
        $"Cannot determine the {AgenticCliVersion.PackageId} version to build: {reason}. A temporary development version replaces only a missing version, never an unusable one.";

    public static string FormatUnknownOfficial(string detail) =>
        $"Cannot derive a temporary {AgenticCliVersion.PackageId} development version: {detail}. Restore access to the source and run the command again, or work on a v<version>/<topic> branch, which needs no lookup.";

    /// <summary>Asks <paramref name="source"/> alone. Without <paramref name="httpCache"/>, NuGet's own HTTP cache applies.</summary>
    public static async Task<OfficialVersion> FindLatestOfficialAsync(string source, string? httpCache, CancellationToken cancellationToken)
    {
        var (exit, stdout, _) = await ContributorPackage.DotnetAsync(
            [source], SearchArguments, packages: null, httpCache, SearchTimeout, cancellationToken).ConfigureAwait(false);
        if (exit != 0)
        {
            return new OfficialVersion(false, null, exit is null ? $"{source} did not answer within {SearchTimeout.TotalSeconds:0} seconds" : $"the .NET SDK could not search {source} (exit {exit})");
        }

        var lookup = PackageLookup.Parse(stdout);
        if (lookup.Failure is not null || lookup.UnreadableSources().Count > 0)
        {
            return new OfficialVersion(false, null, lookup.Failure ?? $"{source} could not be read");
        }

        return new OfficialVersion(true, lookup.LatestStable, lookup.LatestStable ?? $"{source} publishes no stable {AgenticCliVersion.PackageId}");
    }
}
