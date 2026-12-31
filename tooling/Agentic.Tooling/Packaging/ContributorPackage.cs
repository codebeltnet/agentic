using System.Security.Cryptography;
using System.Text;
using Agentic.Tooling.Diagnostics;
using Agentic.Tooling.Execution;
using Agentic.Tooling.Validation;
using Agentic.Tooling.Versioning;
using Codebelt.Agentic.Cli.DotnetNugetUpdate;

namespace Agentic.Tooling.Packaging;

/// <summary>Where the contributor-local lifecycle keeps, resolves and retires <c>Codebelt.Agentic.Cli</c>.</summary>
/// <param name="RepositoryRoot">The Agentic checkout whose Git authority and sources define the intended package.</param>
/// <param name="Feed">The contributor-owned local folder feed that holds the interim package.</param>
/// <param name="OfficialSource">The source that publishes official packages; nuget.org outside tests.</param>
/// <param name="GlobalPackagesFolder">The NuGet global packages folder dnx runs from; resolved from NuGet when null.</param>
/// <param name="Version">Optional explicit version, used as given; a checkout without one needs none.</param>
/// <param name="GetEnvironmentVariable">Optional environment variable lookup override for isolating tests from ambient CI variables.</param>
internal sealed record ContributorPackageOptions(
    string RepositoryRoot,
    string Feed,
    string OfficialSource,
    string? GlobalPackagesFolder = null,
    string? Version = null,
    Func<string, string?>? GetEnvironmentVariable = null)
{
    public const string NuGetOrg = "https://api.nuget.org/v3/index.json";

    /// <summary>The name contributors register the feed under in their user-level NuGet configuration.</summary>
    public const string SourceName = "codebelt-agentic-local";

    /// <summary><c>~/.nuget/agentic-local-feed</c>, beside the default global packages folder.</summary>
    public static string DefaultFeed => FeedOf(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));

    public static string FeedOf(string profileRoot) => Path.Combine(profileRoot, ".nuget", "agentic-local-feed");
}

/// <summary>Whether the package that skills pin is usable, and why not.</summary>
internal sealed record PackageReadiness(bool Ready, string Summary);

/// <summary>
/// Makes the CLI implementation of a checkout runnable through versionless <c>dnx</c> before skills are synchronized, and
/// retires contributor interim builds that an official package replaces.
/// <list type="bullet">
/// <item>A sync activates the CLI of the checkout it runs from, whatever other worktrees exist and whichever versions their
/// branches name: the version identifies a release, the fingerprint a build. It says which build it replaced.</item>
/// <item>A contribution without CLI changes of its own keeps the working build of another checkout, when that build contains the
/// CLI which the contribution started from. Every interim package records the checkout and commit that built it.</item>
/// <item>An intended version that is newer than the latest official one is used as it is. Without one, or when it is already
/// published or outdated, the checkout continues the interim version. Without one it runs the official package if its build
/// inputs equal that release's tag, and is otherwise packed as the temporary version of
/// <see cref="AgenticCliDevelopmentVersion"/>. An explicit version is never changed.</item>
/// <item>A build from the checkout goes into the contributor feed, stamped with a fingerprint of its
/// sources (<c>--version</c> reports <c>&lt;version&gt;+local.&lt;fingerprint&gt;</c>), and is acquired into the global packages folder
/// from that feed alone. It is rebuilt only when the fingerprint that the cached package executes differs.</item>
/// <item>A published version is first acquired and run from the official source alone, with empty caches. Only then are the
/// interim package and a cached copy whose content hash differs from the official package removed.</item>
/// <item>Other interim packages are retired only when the checkout's own implementation runs: one whose version was published,
/// one that a newer official package has superseded, and a build of this sync that versionless dnx would select instead.</item>
/// <item>NuGet never refreshes a cached version, so a replacement renames only <c>codebelt.agentic.cli/&lt;version&gt;</c>
/// away, and restores it with the previous feed package when packing, acquisition or execution fails, or when versionless
/// dnx would select another version.</item>
/// </list>
/// </summary>
internal static class ContributorPackage
{
    /// <summary>What separates the version from the source fingerprint in the version that a build of this tooling reports.</summary>
    internal const string LocalMarker = "+local.";
    private static readonly string LowerId = AgenticCliVersion.PackageId.ToLowerInvariant();
    private const string ProbeProject = "probe.proj";
    private static readonly TimeSpan DnxTimeout = TimeSpan.FromMinutes(3);

    /// <summary>The caller holds <see cref="AcquireLockAsync"/>, so the package and the skills that need it change together.</summary>
    public static async Task<PackageReadiness> EnsureAsync(ContributorPackageOptions options, bool verifyOnly, ProgressWriter progress, CancellationToken cancellationToken)
    {
        var resolution = await AgenticCliVersion.TryResolveAsync(options.RepositoryRoot, options.Version, options.GetEnvironmentVariable, cancellationToken).ConfigureAwait(false);
        if (resolution is { Resolved: null, IsIntentAbsent: false })
        {
            return new PackageReadiness(false, AgenticCliDevelopmentVersion.FormatUnusableIntent(resolution.Reason));
        }

        if (!verifyOnly)
        {
            Directory.CreateDirectory(options.Feed);
        }

        var packages = options.GlobalPackagesFolder ?? await ResolveGlobalPackagesFolderAsync(cancellationToken).ConfigureAwait(false);
        var latest = await FindLatestOfficialAsync(options, cancellationToken).ConfigureAwait(false);
        // An explicit version is never taken from what is active, but the build that it displaces is still reported.
        var isExplicit = resolution.Resolved?.Source == VersionAuthoritySource.Explicit;
        InterimBuild? active;
        try
        {
            active = await FindInterimAsync(options, latest, packages, verifyOnly, progress, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (isExplicit && exception is IOException or UnauthorizedAccessException)
        {
            progress.Warning($"{AgenticCliVersion.PackageId}: the active build could not be identified, so it is not named if this sync replaces it: {exception.Message}");
            active = null;
        }

        var interim = isExplicit ? null : active;
        var intended = resolution.Resolved is { } named && IsNewer(named.Version, latest) ? named.Version : null;
        var isOwnBuild = interim?.Fingerprint == Fingerprint(options.RepositoryRoot);

        string version;
        PackageReadiness readiness;
        if (interim is not null && (isOwnBuild || await NeedsNoOtherCliAsync(options.RepositoryRoot, interim, cancellationToken).ConfigureAwait(false)))
        {
            if (interim.PublicationFailure is not null)
            {
                progress.Warning($"{AgenticCliVersion.PackageId} {interim.Version}: publication could not be established ({interim.PublicationFailure}); keeping the interim package line.");
            }

            version = interim.Version;
            readiness = await VerifyVersionlessSelectionAsync(options, version, interim.Reported, packages, latest.Known, cancellationToken).ConfigureAwait(false) ??
                new PackageReadiness(true, isOwnBuild
                    ? $"{AgenticCliVersion.PackageId} {version} interim package is current ({interim.Reported}); nothing to rebuild."
                    : $"{AgenticCliVersion.PackageId} {interim.Reported} from {interim.Builder!.Path} was kept: this contribution changes no CLI build inputs.");
            await WarnWhenNotEnrolledAsync(options.Feed, progress, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            // A changed checkout may continue an interim version only when that version is known to be unpublished.
            var continued = intended is null ? interim : null;
            var (target, failure) = continued is null
                ? await SelectTargetAsync(options, resolution, latest, cancellationToken).ConfigureAwait(false)
                : (new DevelopmentVersion(continued.Version, IsTemporary: true, $"the unpublished interim package {continued.Reported}, which this checkout continues without release authority"), continued.PublicationFailure);
            if (failure is not null || target is null)
            {
                return new PackageReadiness(false, AgenticCliDevelopmentVersion.FormatUnknownOfficial(failure ?? latest.Detail));
            }

            version = target.Version;
            readiness = await ActivateAsync(options, target, isUnpublished: target.IsTemporary || (version == interim?.Version && interim.PublicationFailure is null), latest, packages, verifyOnly, progress, cancellationToken).ConfigureAwait(false);
            if (readiness.Ready && !verifyOnly && active is not null && (active.Version != version || active.Fingerprint != Fingerprint(options.RepositoryRoot)))
            {
                readiness = readiness with { Summary = $"{readiness.Summary} It replaced {active.Reported}{(active.Builder is { } builder ? $", built from {builder.Path}" : string.Empty)}." };
            }

            // Without an interim package the official one runs, also when the search does not list it yet or cannot be reached.
            if (readiness.Ready && resolution.Resolved?.Source == VersionAuthoritySource.Explicit && !File.Exists(InterimPath(options, version)) &&
                !await MatchesReleaseAsync(options.RepositoryRoot, version, cancellationToken).ConfigureAwait(false))
            {
                progress.Warning($"{AgenticCliVersion.PackageId} {version} was selected explicitly and is no build of this checkout: it may differ from the checkout's CLI, because their build inputs could not be verified as identical.");
            }
        }

        if (readiness.Ready && !verifyOnly && latest.Known)
        {
            await RetireReplacedAsync(options, version, latest.Latest, packages, progress, cancellationToken).ConfigureAwait(false);
        }

        return readiness;
    }

    private static bool IsNewer(string version, OfficialVersion latest) => latest.Latest is null || NuGetVersion.Compare(version, latest.Latest) > 0;

    /// <summary>
    /// The interim package that versionless <c>dnx</c> selects over the official one, when it runs as a build of this sync and
    /// its version is not known to be published, listed or not. A copy missing from the package cache is acquired from the feed again.
    /// </summary>
    private static async Task<InterimBuild?> FindInterimAsync(ContributorPackageOptions options, OfficialVersion latest, string packages, bool verifyOnly, ProgressWriter progress, CancellationToken cancellationToken)
    {
        var version = EnumerateFeedVersions(options.Feed)
            .Where(candidate => !candidate.Contains('-', StringComparison.Ordinal))
            .Max(Comparer<string>.Create(NuGetVersion.Compare));
        if (version is null || !IsNewer(version, latest))
        {
            return null;
        }

        var hash = Sha512(InterimPath(options, version));
        var cached = CachedPath(packages, version);
        if (Directory.Exists(cached) ? ContentHash(cached) != hash : verifyOnly)
        {
            return null;
        }

        var reported = await RunAsync([options.Feed], packages, version, cancellationToken).ConfigureAwait(false);
        if (reported?.StartsWith(version + LocalMarker, StringComparison.Ordinal) != true || ContentHash(cached) != hash)
        {
            return null;
        }

        var official = latest.Known
            ? await ProbeOfficialAsync(options.OfficialSource, version, cancellationToken).ConfigureAwait(false)
            : new OfficialProbe(false, false, null, latest.Detail);
        if (official.IsUnlisted)
        {
            progress.Warning($"{AgenticCliVersion.PackageId} {version} was published and is unlisted now, so its interim package is not reused.");
        }

        return official.Published || official.IsUnlisted
            ? null
            : new InterimBuild(version, reported, reported[(version.Length + LocalMarker.Length)..], official.Known ? null : official.Detail, ReadBuilder(InterimPath(options, version), reported));
    }

    /// <summary>
    /// Whether this checkout can keep <paramref name="interim"/>, a build of other sources. It must come from another checkout
    /// that still exists, because an outdated build of this one is replaced. This checkout must have no CLI changes of its own,
    /// and none that the build lacks: it may have started from a later CLI than the builder.
    /// </summary>
    private static async Task<bool> NeedsNoOtherCliAsync(string repositoryRoot, InterimBuild interim, CancellationToken cancellationToken)
    {
        if (interim.Builder is not { } builder || IsSamePath(builder.Path, repositoryRoot) || !Directory.Exists(builder.Path) ||
            !await IsUnchangedSinceSplitAsync(repositoryRoot, builder.Head, cancellationToken).ConfigureAwait(false))
        {
            return false;
        }

        var (isDefaultBranch, baselines) = await ListDefaultBranchAsync(repositoryRoot, cancellationToken).ConfigureAwait(false);
        foreach (var baseline in baselines)
        {
            if (await IsUnchangedSinceSplitAsync(repositoryRoot, baseline, cancellationToken).ConfigureAwait(false))
            {
                return true;
            }
        }

        // Without a remote one, the local default branch is the baseline itself, so nothing on it is a contribution of its own.
        return isDefaultBranch && baselines.Length == 0;
    }

    private static bool IsSamePath(string first, string second) => string.Equals(
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(first)),
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(second)),
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private static string BuilderPath(string interim) => interim + ".builder";

    /// <summary>Who built the interim package, or null when that is not recorded for exactly this build.</summary>
    private static Builder? ReadBuilder(string interim, string reported) =>
        File.Exists(BuilderPath(interim)) && File.ReadAllLines(BuilderPath(interim)) is [var build, var path, var head] && build == reported
            ? new Builder(path, head)
            : null;

    private static async Task WriteBuilderAsync(string repositoryRoot, string interim, string reported, CancellationToken cancellationToken)
    {
        var (exit, lines) = await AgenticCliVersion.RunGitAsync(repositoryRoot, ["rev-parse", "--verify", "HEAD"], cancellationToken).ConfigureAwait(false);
        if (exit == 0 && lines is [var head, ..])
        {
            await File.WriteAllLinesAsync(BuilderPath(interim), [reported, Path.GetFullPath(repositoryRoot), head], cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Whether the checkout is on the default branch, and the existing refs of that branch, remote and local: either may be
    /// ahead, and what a checkout shares with one of them is not its own change. A branch is no baseline for itself, so on the
    /// local one only the remote counts. Git sets <c>origin/HEAD</c> only when it clones.
    /// </summary>
    private static async Task<(bool IsCurrent, string[] Refs)> ListDefaultBranchAsync(string repositoryRoot, CancellationToken cancellationToken)
    {
        const string local = "refs/heads/main";
        const string guess = "refs/remotes/origin/main";
        var head = await AgenticCliVersion.RunGitAsync(repositoryRoot, ["symbolic-ref", "--quiet", "HEAD"], cancellationToken).ConfigureAwait(false);
        var isCurrent = head.Lines is [local, ..];
        var refs = new List<string>();
        foreach (var candidate in new[] { "refs/remotes/origin/HEAD", guess, local })
        {
            // The guess about the remote only stands in for the branch that origin/HEAD would name.
            if ((candidate == local && isCurrent) || (candidate == guess && refs.Count > 0)) continue;
            var (exit, _) = await AgenticCliVersion.RunGitAsync(repositoryRoot, ["rev-parse", "--verify", "--quiet", candidate], cancellationToken).ConfigureAwait(false);
            if (exit == 0) refs.Add(candidate);
        }

        return (isCurrent, [.. refs]);
    }

    private static async Task<bool> IsUnchangedSinceSplitAsync(string repositoryRoot, string other, CancellationToken cancellationToken)
    {
        var (exit, lines) = await AgenticCliVersion.RunGitAsync(repositoryRoot, ["merge-base", "HEAD", other], cancellationToken).ConfigureAwait(false);
        return exit == 0 && lines is [var split, ..] && await HasBuildInputsOfAsync(repositoryRoot, split, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The latest official version, read past the HTTP cache: a release of the last half hour must count.</summary>
    private static async Task<OfficialVersion> FindLatestOfficialAsync(ContributorPackageOptions options, CancellationToken cancellationToken)
    {
        var httpCache = Directory.CreateTempSubdirectory("agentic-official-search-");
        try
        {
            return await AgenticCliDevelopmentVersion.FindLatestOfficialAsync(options.OfficialSource, httpCache.FullName, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            DeleteScratch(httpCache);
        }
    }

    /// <summary>What this checkout must run, or why no version can be established.</summary>
    private static async Task<(DevelopmentVersion? Target, string? Failure)> SelectTargetAsync(ContributorPackageOptions options, VersionResolution resolution, OfficialVersion latest, CancellationToken cancellationToken)
    {
        var intended = resolution.Resolved;
        if (intended is not null && (intended.Source == VersionAuthoritySource.Explicit || IsNewer(intended.Version, latest)))
        {
            return (new DevelopmentVersion(intended.Version, IsTemporary: false, intended.Detail), null);
        }

        if (latest.Latest is null)
        {
            return (null, latest.Detail);
        }

        var reason = intended is null ? resolution.Reason : $"{intended.Detail} is not newer than the official {latest.Latest}";
        var development = AgenticCliDevelopmentVersion.After(latest.Latest, reason);
        // Another checkout's build of the temporary version outranks the official package, so this checkout replaces it instead.
        if (!File.Exists(InterimPath(options, development.Version)) && await MatchesReleaseAsync(options.RepositoryRoot, latest.Latest, cancellationToken).ConfigureAwait(false))
        {
            return (new DevelopmentVersion(latest.Latest, IsTemporary: false, $"release tag 'v{latest.Latest}', whose build inputs this checkout has unchanged ({reason})"), null);
        }

        // The search leaves out unlisted versions, but their numbers are taken.
        while (true)
        {
            var (isTaken, detail) = await ExistsAsync(options.OfficialSource, development.Version, cancellationToken).ConfigureAwait(false);
            if (isTaken != true)
            {
                return isTaken is null ? (null, detail) : (development, null);
            }

            development = AgenticCliDevelopmentVersion.After(development.Version, reason);
        }
    }

    private static async Task<bool> IsCurrentAsync(ContributorPackageOptions options, string version, string expected, string packages, CancellationToken cancellationToken)
    {
        var interim = InterimPath(options, version);
        return File.Exists(interim) && ContentHash(CachedPath(packages, version)) == Sha512(interim) &&
            await RunAsync([options.Feed], packages, version, cancellationToken).ConfigureAwait(false) == expected;
    }

    private static string InterimPath(ContributorPackageOptions options, string version) => Path.Combine(options.Feed, $"{AgenticCliVersion.PackageId}.{version}.nupkg");

    private static string CachedPath(string packages, string version) => Path.Combine(packages, LowerId, version);

    private static async Task<PackageReadiness> ActivateAsync(ContributorPackageOptions options, DevelopmentVersion target, bool isUnpublished, OfficialVersion latest, string packages,
        bool verifyOnly, ProgressWriter progress, CancellationToken cancellationToken)
    {
        var version = target.Version;
        var id = $"{AgenticCliVersion.PackageId} {version}";
        progress.Progress($"{id}: resolved from {target.Detail}");
        var interim = InterimPath(options, version);
        var cached = CachedPath(packages, version);

        // What was established as unpublished, as every temporary version is, needs no second lookup.
        OfficialProbe official;
        if (isUnpublished || !latest.Known)
        {
            official = new OfficialProbe(latest.Known, false, null, latest.Detail);
        }
        else
        {
            progress.Progress($"{id}: checking official availability at {options.OfficialSource}");
            official = await ProbeOfficialAsync(options.OfficialSource, version, cancellationToken).ConfigureAwait(false);
        }

        if (official.IsUnlisted)
        {
            return new PackageReadiness(false, $"{id} was published and is unlisted now, so nothing else may be built under that version; use a newer one.");
        }

        if (official.Published)
        {
            var published = await ReconcilePublishedAsync(options, version, interim, cached, packages, official.ContentHash!, verifyOnly, progress, cancellationToken).ConfigureAwait(false);
            if (!published.Ready)
            {
                return published;
            }

            return await SelectVersionlessAsync(options, version, version, packages, officialKnown: true, verifyOnly, cancellationToken).ConfigureAwait(false) ?? published;
        }

        if (!official.Known)
        {
            if (!File.Exists(interim))
            {
                // A cached official package stands in for this checkout only when it was asked for or has the same sources.
                var isAcceptable = options.Version is not null || await MatchesReleaseAsync(options.RepositoryRoot, version, cancellationToken).ConfigureAwait(false);
                var executable = isAcceptable && Directory.Exists(cached) ? await RunAsync([options.OfficialSource], packages, version, cancellationToken).ConfigureAwait(false) : null;
                if (executable == version)
                {
                    if (EnumerateFeedVersions(options.Feed).Count > 0)
                    {
                        var conflict = await SelectVersionlessAsync(options, version, version, packages, officialKnown: false, verifyOnly, cancellationToken).ConfigureAwait(false);
                        if (conflict is not null)
                        {
                            return conflict;
                        }
                    }

                    return new PackageReadiness(true, $"{id} runs from the package cache; whether it is the official package could not be checked: {official.Detail}");
                }

                return new PackageReadiness(false, $"{id}: no local package is known to run the sources of this checkout, and its publication could not be established: {official.Detail}");
            }

            progress.Warning($"{id}: publication could not be established ({official.Detail}); keeping the interim package line.");
        }

        var fingerprint = Fingerprint(options.RepositoryRoot);
        var expected = $"{version}{LocalMarker}{fingerprint}";
        if (await IsCurrentAsync(options, version, expected, packages, cancellationToken).ConfigureAwait(false))
        {
            var conflict = await SelectVersionlessAsync(options, version, expected, packages, official.Known, verifyOnly, cancellationToken).ConfigureAwait(false);
            if (conflict is not null)
            {
                return conflict;
            }

            await WarnWhenNotEnrolledAsync(options.Feed, progress, cancellationToken).ConfigureAwait(false);
            return new PackageReadiness(true, $"{id} interim package is current ({expected}); nothing to rebuild.");
        }

        if (verifyOnly)
        {
            return new PackageReadiness(false, $"{id}: the cached package does not run the current sources ({expected}); run the sync without --verify-only.");
        }

        var readiness = await RefreshInterimAsync(options, version, fingerprint, interim, cached, packages, official.Known, progress, cancellationToken).ConfigureAwait(false);
        if (readiness.Ready)
        {
            await WarnWhenNotEnrolledAsync(options.Feed, progress, cancellationToken).ConfigureAwait(false);
        }

        return readiness;
    }

    /// <summary>Makes versionless <c>dnx</c> select the working package of <paramref name="version"/>, or says why it does not.</summary>
    private static async Task<PackageReadiness?> SelectVersionlessAsync(ContributorPackageOptions options, string version, string expected, string packages,
        bool officialKnown, bool verifyOnly, CancellationToken cancellationToken)
    {
        var conflict = await VerifyVersionlessSelectionAsync(options, version, expected, packages, officialKnown, cancellationToken).ConfigureAwait(false);
        if (conflict is null || verifyOnly)
        {
            return conflict;
        }

        using var replacement = new Replacement();
        try
        {
            if (await SetHigherBuildsAsideAsync(options, version, packages, replacement, cancellationToken).ConfigureAwait(false))
            {
                conflict = await VerifyVersionlessSelectionAsync(options, version, expected, packages, officialKnown, cancellationToken).ConfigureAwait(false);
                if (conflict is null)
                {
                    replacement.Commit();
                }
            }

            return conflict;
        }
        catch (IOException exception)
        {
            replacement.Rollback();
            return conflict! with { Summary = $"{conflict.Summary} The competing build was kept: {InUse(exception)}" };
        }
    }

    /// <summary>
    /// Sets aside the builds of this sync that outrank <paramref name="version"/>, because versionless <c>dnx</c> always selects
    /// the highest one. Their checkouts can build them again; any other package stays and is reported.
    /// </summary>
    private static async Task<bool> SetHigherBuildsAsideAsync(ContributorPackageOptions options, string version, string packages, Replacement replacement, CancellationToken cancellationToken)
    {
        var any = false;
        foreach (var higher in EnumerateFeedVersions(options.Feed).Where(candidate => !candidate.Contains('-', StringComparison.Ordinal) && NuGetVersion.Compare(candidate, version) > 0))
        {
            var (_, output, _) = await RunCleanAsync(options.Feed, higher, cancellationToken).ConfigureAwait(false);
            if (FirstLine(output)?.StartsWith(higher + LocalMarker, StringComparison.Ordinal) == true)
            {
                RemoveInterim(replacement, InterimPath(options, higher), CachedPath(packages, higher));
                any = true;
            }
        }

        return any;
    }

    /// <summary>Removes an interim package with what belongs to it: its builder record and the cached copy of exactly that package.</summary>
    private static void RemoveInterim(Replacement replacement, string interim, string cached)
    {
        var isCachedCopy = ContentHash(cached) == Sha512(interim);
        replacement.Remove(interim);
        replacement.Remove(BuilderPath(interim));
        if (isCachedCopy)
        {
            replacement.Remove(cached);
        }
    }

    private static async Task<PackageReadiness?> VerifyVersionlessSelectionAsync(
        ContributorPackageOptions options,
        string version,
        string expected,
        string packages,
        bool officialKnown,
        CancellationToken cancellationToken)
    {
        string[] feed = Directory.Exists(options.Feed) ? [options.Feed] : [];
        IReadOnlyList<string> sources = officialKnown ? [options.OfficialSource, .. feed] : feed;
        var actual = await RunAsync(sources, packages, version: null, cancellationToken).ConfigureAwait(false);
        if (actual == expected)
        {
            return null;
        }

        var competing = EnumerateFeedVersions(options.Feed)
            .Where(candidate => !string.Equals(candidate, version, StringComparison.Ordinal))
            .ToArray();
        var actualVersion = actual?.Split('+', 2)[0];
        var competingCache = !string.IsNullOrEmpty(actualVersion)
            && !string.Equals(actualVersion, version, StringComparison.Ordinal)
            && Directory.Exists(Path.Combine(packages, LowerId, actualVersion))
            ? Path.Combine(packages, LowerId, actualVersion)
            : null;
        var details = new List<string>();
        if (competing.Length > 0)
        {
            details.Add($"Competing interim package(s) in {options.Feed}: {string.Join(", ", competing.Select(candidate => $"{AgenticCliVersion.PackageId}.{candidate}.nupkg"))}.");
        }

        if (competingCache is not null)
        {
            details.Add($"Competing cached package directory: {competingCache}.");
        }

        if (details.Count > 0)
        {
            details.Add("This sync replaces only its own builds. Remove the competing package(s) from the local feed and the global packages folder.");
        }

        var suffix = details.Count > 0 ? " " + string.Join(' ', details) : string.Empty;
        return new PackageReadiness(false,
            $"Versionless '{AgenticCliVersion.CommandPrefix} --version' ran '{actual ?? "nothing"}' instead of expected '{expected}'.{suffix}");
    }

    /// <summary>
    /// Retires the interim packages of other versions, now that <paramref name="active"/> runs. A version that is neither
    /// published nor older than the latest official one still belongs to other work and stays.
    /// </summary>
    private static async Task RetireReplacedAsync(ContributorPackageOptions options, string active, string? latest, string packages, ProgressWriter progress, CancellationToken cancellationToken)
    {
        bool? isLatestUsable = null;
        foreach (var version in EnumerateFeedVersions(options.Feed).Where(candidate => !string.Equals(candidate, active, StringComparison.Ordinal)))
        {
            var official = await ProbeOfficialAsync(options.OfficialSource, version, cancellationToken).ConfigureAwait(false);
            PackageReadiness? retired = null;
            if (official.Published)
            {
                retired = await ReconcilePublishedAsync(options, version, InterimPath(options, version), CachedPath(packages, version), packages, official.ContentHash!, verifyOnly: false, progress, cancellationToken).ConfigureAwait(false);
            }
            else if (official.Known && latest is not null && NuGetVersion.Compare(version, latest) < 0)
            {
                isLatestUsable ??= (await ProbeOfficialAsync(options.OfficialSource, latest, cancellationToken).ConfigureAwait(false)).Published;
                retired = isLatestUsable.Value
                    ? await RetireSupersededAsync(options, version, latest, packages, cancellationToken).ConfigureAwait(false)
                    : new PackageReadiness(false, $"{AgenticCliVersion.PackageId} {version} was kept: the newer official {latest} could not be acquired and run.");
            }

            if (retired is { Ready: true })
            {
                progress.Progress(retired.Summary);
            }
            else if (retired is not null)
            {
                progress.Warning(retired.Summary);
            }
        }
    }

    /// <summary>Removes an interim package whose version no source offers, with the cached copy of exactly that package.</summary>
    private static async Task<PackageReadiness> RetireSupersededAsync(ContributorPackageOptions options, string version, string latest, string packages, CancellationToken cancellationToken)
    {
        var id = $"{AgenticCliVersion.PackageId} {version}";
        var interim = InterimPath(options, version);
        var cached = CachedPath(packages, version);
        var (_, output, _) = await RunCleanAsync(options.Feed, version, cancellationToken).ConfigureAwait(false);
        if (FirstLine(output)?.StartsWith(version + LocalMarker, StringComparison.Ordinal) != true)
        {
            return new PackageReadiness(false, $"{id} in {options.Feed} was kept: it does not identify itself as a build of this sync.");
        }

        using var replacement = new Replacement();
        try
        {
            RemoveInterim(replacement, interim, cached);
            replacement.Commit();
            return new PackageReadiness(true, $"{id} is superseded by the official {latest}; the interim package was retired.");
        }
        catch (IOException exception)
        {
            replacement.Rollback();
            return new PackageReadiness(false, $"{id} could not be retired, the interim package was kept: {InUse(exception)}");
        }
    }

    private static IReadOnlyList<string> EnumerateFeedVersions(string feed)
    {
        var prefix = AgenticCliVersion.PackageId + ".";
        const string suffix = ".nupkg";
        var versions = new List<string>();
        if (!Directory.Exists(feed))
        {
            return versions;
        }

        foreach (var file in Directory.EnumerateFiles(feed, $"{prefix}*{suffix}", SearchOption.TopDirectoryOnly))
        {
            var name = Path.GetFileName(file);
            if (name.Length <= prefix.Length + suffix.Length)
            {
                continue;
            }

            var rawVersion = name[prefix.Length..^suffix.Length];
            if (ReleaseVersionConvention.TryParseVersion(rawVersion, out var parsed) && string.Equals(rawVersion, parsed, StringComparison.Ordinal))
            {
                versions.Add(parsed);
            }
        }

        versions.Sort(StringComparer.Ordinal);
        return versions;
    }

    /// <summary>
    /// A short SHA-256 over every input that changes the packed tool: the distributable sources, the root build settings
    /// and the package metadata under <c>.nuget/</c>. Paths and bytes are hashed in ordinal path order.
    /// </summary>
    public static string Fingerprint(string repositoryRoot)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var relative in EnumeratePackageInputs(repositoryRoot).Order(StringComparer.Ordinal))
        {
            hash.AppendData(Encoding.UTF8.GetBytes(relative + "\0"));
            hash.AppendData(File.ReadAllBytes(Path.Combine(repositoryRoot, relative)));
            hash.AppendData("\0"u8);
        }

        return Convert.ToHexStringLower(hash.GetHashAndReset())[..12];
    }

    /// <summary>
    /// The one definition of what changes the packed tool. <see cref="AgenticCliBuild.IsBuildInput"/> answers another question:
    /// what an unpackaged build needs, which includes analyzer settings and leaves out the package metadata.
    /// </summary>
    private static bool IsPackageInput(string relative) =>
        !relative.Split('/').Any(part => part is "bin" or "obj") &&
        (relative.StartsWith("src/", StringComparison.Ordinal) ||
            Path.GetDirectoryName(relative)?.Replace('\\', '/') == "assets/dotnet-docfx-digest" ||
            (relative.StartsWith("Directory.", StringComparison.Ordinal) && !relative.Contains('/', StringComparison.Ordinal)) ||
            relative == ".nuget/icon.png" || relative.StartsWith($".nuget/{AgenticCliVersion.PackageId}/", StringComparison.Ordinal));

    /// <summary>The package inputs on disk, relative to the root, whether or not Git tracks or ignores them: the build reads them all.</summary>
    private static IEnumerable<string> EnumeratePackageInputs(string repositoryRoot)
    {
        var metadata = Path.Combine(repositoryRoot, ".nuget");
        return AgenticCliBuild.SourceFiles(repositoryRoot)
            .Concat(Directory.EnumerateFiles(repositoryRoot))
            .Concat(Directory.Exists(metadata) ? Directory.EnumerateFiles(metadata, "*", SearchOption.AllDirectories) : [])
            .Select(file => Path.GetRelativePath(repositoryRoot, file).Replace('\\', '/'))
            .Where(IsPackageInput);
    }

    /// <summary>Whether this checkout has the CLI build inputs of the release tag, which the official package was built from. A tag that is absent proves nothing.</summary>
    internal static Task<bool> MatchesReleaseAsync(string repositoryRoot, string version, CancellationToken cancellationToken) =>
        HasBuildInputsOfAsync(repositoryRoot, $"refs/tags/v{version}", cancellationToken);

    /// <summary>
    /// Whether the working tree has the <see cref="Fingerprint"/> inputs of <paramref name="commit"/>: committed, staged,
    /// unstaged, untracked and ignored additions, modifications and deletions all count.
    /// </summary>
    private static async Task<bool> HasBuildInputsOfAsync(string repositoryRoot, string commit, CancellationToken cancellationToken)
    {
        var changed = await AgenticCliVersion.RunGitAsync(repositoryRoot, ["-c", "core.quotepath=off", "diff", "--name-only", "--no-renames", commit, "--"], cancellationToken).ConfigureAwait(false);
        if (changed.ExitCode != 0 || changed.Lines.Any(IsPackageInput))
        {
            return false;
        }

        var tracked = await AgenticCliVersion.RunGitAsync(repositoryRoot, ["-c", "core.quotepath=off", "ls-files"], cancellationToken).ConfigureAwait(false);
        return tracked.ExitCode == 0 && !EnumeratePackageInputs(repositoryRoot).Except(tracked.Lines, StringComparer.Ordinal).Any();
    }

    private static async Task<PackageReadiness> ReconcilePublishedAsync(ContributorPackageOptions options, string version, string interim, string cached,
        string packages, string officialHash, bool verifyOnly, ProgressWriter progress, CancellationToken cancellationToken)
    {
        var id = $"{AgenticCliVersion.PackageId} {version}";
        var retire = File.Exists(interim) || (Directory.Exists(cached) && ContentHash(cached) != officialHash);
        if (!retire && Directory.Exists(cached) && await RunAsync([options.OfficialSource], packages, version, cancellationToken).ConfigureAwait(false) == version)
        {
            return new PackageReadiness(true, $"{id} is published; the official package runs.");
        }

        if (verifyOnly)
        {
            return new PackageReadiness(false, $"{id} is published, but the cached package is not the official one; run the sync without --verify-only to retire the interim package.");
        }

        progress.Progress($"{id} is published and runs from {options.OfficialSource} alone; switching to the official package");
        using var replacement = new Replacement();
        try
        {
            replacement.Remove(interim);
            replacement.Remove(BuilderPath(interim));
            if (ContentHash(cached) != officialHash)
            {
                replacement.Remove(cached);
            }

            var output = await RunAsync([options.OfficialSource], packages, version, cancellationToken).ConfigureAwait(false);
            if (output != version || ContentHash(cached) != officialHash)
            {
                replacement.Rollback();
                return new PackageReadiness(false, $"{id} is published, but acquiring it into the package cache failed ({output ?? "no output"}); the interim package was kept.");
            }

            replacement.Commit();
            return new PackageReadiness(true, $"{id} is published; the interim package was retired and the official package runs.");
        }
        catch (IOException exception)
        {
            replacement.Rollback();
            return new PackageReadiness(false, $"{id} could not be retired, the interim package was kept: {InUse(exception)}");
        }
    }

    private static async Task<PackageReadiness> RefreshInterimAsync(ContributorPackageOptions options, string version, string fingerprint, string interim,
        string cached, string packages, bool officialKnown, ProgressWriter progress, CancellationToken cancellationToken)
    {
        var id = $"{AgenticCliVersion.PackageId} {version}";
        var expected = $"{version}{LocalMarker}{fingerprint}";
        var staging = Directory.CreateTempSubdirectory("agentic-local-pack-");
        try
        {
            progress.Progress($"{id}: packing {expected} from {AgenticCliVersion.Project}");
            var log = new StringBuilder();
            var packed = await AgenticCliBuild.PackAsync(options.RepositoryRoot, version, fingerprint, staging.FullName, Path.Combine(staging.FullName, "build"),
                line => { lock (log) { log.AppendLine(line); } }, cancellationToken).ConfigureAwait(false);
            if (packed is null)
            {
                return new PackageReadiness(false, $"{id}: packing failed; the installed package was kept.{Environment.NewLine}{Tail(log)}");
            }

            if (Fingerprint(options.RepositoryRoot) != fingerprint)
            {
                return new PackageReadiness(false, $"{id}: the sources changed while they were packed, so the package has no certain fingerprint; the installed package was kept. Sync again.");
            }

            using var replacement = new Replacement();
            try
            {
                replacement.Remove(interim);
                replacement.Remove(BuilderPath(interim));
                replacement.Remove(cached);
                File.Copy(packed, interim + ".tmp", overwrite: true);
                File.Move(interim + ".tmp", interim, overwrite: true);
                await WriteBuilderAsync(options.RepositoryRoot, interim, expected, cancellationToken).ConfigureAwait(false);
                progress.Progress($"{id}: acquiring {expected} into {packages} from the local feed");
                var output = await RunAsync([options.Feed], packages, version, cancellationToken).ConfigureAwait(false);
                if (output != expected || ContentHash(cached) != Sha512(interim))
                {
                    replacement.Rollback();
                    return new PackageReadiness(false, $"{id}: the new package did not run as {expected} (it reported {output ?? "nothing"}); the previous package was restored.");
                }

                // Only a package that versionless dnx selects may replace the working one; skills run what it selects.
                await SetHigherBuildsAsideAsync(options, version, packages, replacement, cancellationToken).ConfigureAwait(false);
                var conflict = await VerifyVersionlessSelectionAsync(options, version, expected, packages, officialKnown, cancellationToken).ConfigureAwait(false);
                if (conflict is not null)
                {
                    replacement.Rollback();
                    return conflict with { Summary = $"{conflict.Summary} The previous package was restored." };
                }

                replacement.Commit();
                return new PackageReadiness(true, $"{id}: interim package {expected} packed, acquired and verified.");
            }
            catch (IOException exception)
            {
                replacement.Rollback();
                return new PackageReadiness(false, $"{id}: the package could not be replaced, the previous one was kept: {InUse(exception)}");
            }
        }
        finally
        {
            DeleteScratch(staging);
        }
    }

    /// <param name="PublicationFailure">Why it is unknown whether the version was published, or <see langword="null"/> when it was not.</param>
    /// <param name="Builder">The checkout that built it, or <see langword="null"/> when that is not recorded.</param>
    private sealed record InterimBuild(string Version, string Reported, string Fingerprint, string? PublicationFailure, Builder? Builder);

    /// <param name="Path">The root of the checkout.</param>
    /// <param name="Head">Its commit when it was built, which its working tree may have extended.</param>
    private sealed record Builder(string Path, string Head);

    private sealed record OfficialProbe(bool Known, bool Published, string? ContentHash, string Detail, bool IsUnlisted = false);

    /// <summary>
    /// Acquires and runs the version from <paramref name="source"/> alone, with an empty global packages folder and HTTP
    /// cache, as a clean consumer would. Not found means unpublished; any other failure leaves publication unknown.
    /// </summary>
    private static async Task<OfficialProbe> ProbeOfficialAsync(string source, string version, CancellationToken cancellationToken)
    {
        var (exit, output, contentHash) = await RunCleanAsync(source, version, cancellationToken).ConfigureAwait(false);
        if (exit == 0 && FirstLine(output) == version)
        {
            return new OfficialProbe(true, true, contentHash, "published");
        }

        if (output.Contains("is not found in NuGet feeds", StringComparison.Ordinal))
        {
            // dnx does not see an unlisted version either.
            var (exists, detail) = await ExistsAsync(source, version, cancellationToken).ConfigureAwait(false);
            return new OfficialProbe(exists is not null, false, null, detail, IsUnlisted: exists == true);
        }

        return new OfficialProbe(false, false, null, Tail(new StringBuilder(output)).Trim());
    }

    /// <summary>
    /// Whether <paramref name="source"/> has exactly this version, listed or not; <see langword="null"/> when it could not
    /// tell. An exact restore does this with every .NET 10 SDK, unlike <c>dotnet package download</c>, and reports an absent
    /// version by error code.
    /// </summary>
    private static async Task<(bool? Exists, string Detail)> ExistsAsync(string source, string version, CancellationToken cancellationToken)
    {
        var scratch = Directory.CreateTempSubdirectory("agentic-official-restore-");
        try
        {
            var project = $"""
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>netstandard2.0</TargetFramework><DisableImplicitFrameworkReferences>true</DisableImplicitFrameworkReferences><NuGetAudit>false</NuGetAudit></PropertyGroup>
                  <ItemGroup><PackageDownload Include="{AgenticCliVersion.PackageId}" Version="[{version}]" /></ItemGroup>
                </Project>
                """;
            var (exit, _, output) = await DotnetAsync([source], ["restore", ProbeProject, "--nologo"], Path.Combine(scratch.FullName, "packages"),
                Path.Combine(scratch.FullName, "http-cache"), DnxTimeout, cancellationToken, project).ConfigureAwait(false);
            return exit == 0 ? (true, "published")
                : output.Contains("NU1101", StringComparison.Ordinal) || output.Contains("NU1102", StringComparison.Ordinal) ? (false, "not published")
                : (null, Tail(new StringBuilder(output)).Trim());
        }
        finally
        {
            DeleteScratch(scratch);
        }
    }

    /// <summary>Acquires and runs <paramref name="version"/> from <paramref name="source"/> alone, with empty caches of its own.</summary>
    private static async Task<(int? Exit, string Output, string? ContentHash)> RunCleanAsync(string source, string version, CancellationToken cancellationToken)
    {
        var scratch = Directory.CreateTempSubdirectory("agentic-official-probe-");
        try
        {
            var packages = Path.Combine(scratch.FullName, "packages");
            var (exit, output) = await DnxAsync([source], packages, version, Path.Combine(scratch.FullName, "http-cache"), cancellationToken).ConfigureAwait(false);
            return (exit, output, ContentHash(CachedPath(packages, version)));
        }
        finally
        {
            DeleteScratch(scratch);
        }
    }

    private static void DeleteScratch(DirectoryInfo scratch)
    {
        try
        {
            scratch.Delete(recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // A scanner or indexer can hold a file briefly; the temp folder is the operating system's to clean.
        }
    }

    private static string? FirstLine(string output) =>
        output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();

    /// <summary>Runs <c>dotnet dnx &lt;id&gt;[@&lt;version&gt;] --yes -- --version</c> with only <paramref name="sources"/>; returns its first stdout line.</summary>
    private static async Task<string?> RunAsync(IReadOnlyList<string> sources, string packages, string? version, CancellationToken cancellationToken)
    {
        var (exit, output) = await DnxAsync(sources, packages, version, httpCache: null, cancellationToken).ConfigureAwait(false);
        return exit == 0 ? FirstLine(output) : null;
    }

    private static async Task<(int? Exit, string Output)> DnxAsync(IReadOnlyList<string> sources, string packages, string? version, string? httpCache, CancellationToken cancellationToken)
    {
        var package = version is null ? AgenticCliVersion.PackageId : $"{AgenticCliVersion.PackageId}@{version}";
        var (exit, _, output) = await DotnetAsync(sources, ["dnx", package, "--yes", "--", "--version"], packages, httpCache, DnxTimeout, cancellationToken).ConfigureAwait(false);
        return (exit, output);
    }

    /// <summary>
    /// Runs <c>dotnet</c> in a consumer directory of its own: no repository nuget.config or global.json applies, so dotnet
    /// selects the newest SDK and NuGet sees exactly <paramref name="sources"/>. <paramref name="project"/> is written there as
    /// <see cref="ProbeProject"/>. <c>Output</c> holds both streams.
    /// </summary>
    internal static async Task<(int? Exit, string Stdout, string Output)> DotnetAsync(IReadOnlyList<string> sources, IReadOnlyList<string> arguments, string? packages, string? httpCache,
        TimeSpan timeout, CancellationToken cancellationToken, string? project = null)
    {
        var consumer = Directory.CreateTempSubdirectory("agentic-dnx-");
        try
        {
            // Plain HTTP stays refused, except to this machine.
            var entries = string.Concat(sources.Select((source, index) =>
                $"<add key=\"source{index}\" value=\"{System.Security.SecurityElement.Escape(source)}\"{(Uri.TryCreate(source, UriKind.Absolute, out var uri) && uri is { Scheme: "http", IsLoopback: true } ? " allowInsecureConnections=\"true\"" : "")} />"));
            await File.WriteAllTextAsync(Path.Combine(consumer.FullName, "nuget.config"),
                $"<configuration><packageSources><clear />{entries}</packageSources></configuration>", cancellationToken).ConfigureAwait(false);
            if (project is not null)
            {
                await File.WriteAllTextAsync(Path.Combine(consumer.FullName, ProbeProject), project, cancellationToken).ConfigureAwait(false);
            }

            var stdout = new StringBuilder();
            var output = new StringBuilder();
            var outcome = await ChildProcess.RunAsync(
                new ChildProcessRequest("dotnet", [.. arguments], consumer.FullName, DotnetEnvironment(packages, httpCache), timeout),
                (line, isStderr) =>
                {
                    lock (output)
                    {
                        output.AppendLine(line);
                        if (!isStderr)
                        {
                            stdout.AppendLine(line);
                        }
                    }
                },
                onStarted: null,
                cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            return (outcome.TimedOut ? null : outcome.ExitCode, stdout.ToString(), output.ToString());
        }
        finally
        {
            DeleteScratch(consumer);
        }
    }

    private static Dictionary<string, string> DotnetEnvironment(string? packages, string? httpCache = null)
    {
        var environment = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["DOTNET_CLI_UI_LANGUAGE"] = "en",
            ["DOTNET_NOLOGO"] = "1",
            ["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1",
            ["MSBUILDDISABLENODEREUSE"] = "1",
            // .NET 11 versionless dnx probes feeds with a 100 ms default timeout when a version is already cached and silently falls back to the cache.
            ["DNX_FEED_TIMEOUT_MILLISECONDS"] = "30000",
        };
        if (packages is not null)
        {
            environment["NUGET_PACKAGES"] = packages;
        }

        if (httpCache is not null)
        {
            environment["NUGET_HTTP_CACHE_PATH"] = httpCache;
        }

        return environment;
    }

    private static async Task<string> ResolveGlobalPackagesFolderAsync(CancellationToken cancellationToken)
    {
        var output = new StringBuilder();
        var outcome = await ChildProcess.RunAsync(
            new ChildProcessRequest("dotnet", ["nuget", "locals", "global-packages", "--list", "--force-english-output"], Path.GetTempPath(), DotnetEnvironment(null), TimeSpan.FromMinutes(1)),
            (line, isStderr) => { if (!isStderr) lock (output) { output.AppendLine(line); } }, onStarted: null, cancellationToken).ConfigureAwait(false);
        var line = output.ToString().Split('\n').Select(value => value.Trim()).FirstOrDefault(value => value.StartsWith("global-packages:", StringComparison.Ordinal));
        return outcome.ExitCode == 0 && line is not null
            ? Path.TrimEndingDirectorySeparator(line["global-packages:".Length..].Trim())
            : throw new InvalidOperationException($"Could not resolve the NuGet global packages folder: {output}");
    }

    /// <summary>The source registration that lets every SDK, also .NET 10 and a repository's own sources, find the interim package.</summary>
    private static async Task WarnWhenNotEnrolledAsync(string feed, ProgressWriter progress, CancellationToken cancellationToken)
    {
        var output = new StringBuilder();
        await ChildProcess.RunAsync(
            new ChildProcessRequest("dotnet", ["nuget", "list", "source", "--format", "short"], Path.GetTempPath(), DotnetEnvironment(null), TimeSpan.FromMinutes(1)),
            (line, _) => { lock (output) { output.AppendLine(line); } }, onStarted: null, cancellationToken).ConfigureAwait(false);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var target = Path.TrimEndingDirectorySeparator(Path.GetFullPath(feed));
        var enrolled = output.ToString().Split('\n').Select(line => line.Trim()).Where(line => line.StartsWith("E ", StringComparison.Ordinal))
            .Any(line => string.Equals(Path.TrimEndingDirectorySeparator(line[2..].Trim()), target, comparison));
        if (!enrolled)
        {
            progress.Warning($"The local feed is not an enabled NuGet source, so only the .NET 11 SDK runs the interim package from the cache. Enroll once: dotnet nuget add source \"{target}\" --name {ContributorPackageOptions.SourceName}");
        }
    }

    /// <summary>
    /// One sync of a profile at a time changes the shared package and the installed skills that go with it, whatever feed it
    /// uses. The lock is in the default feed, where syncs of older checkouts take it too.
    /// </summary>
    internal static async Task<IDisposable> AcquireLockAsync(string profileRoot, ProgressWriter progress, CancellationToken cancellationToken)
    {
        var path = Path.Combine(Directory.CreateDirectory(ContributorPackageOptions.FeedOf(profileRoot)).FullName, ".agentic-sync.lock");
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
            }
            catch (IOException) when (attempt < 240)
            {
                if (attempt == 0)
                {
                    progress.Progress("another sync of this profile is running; waiting for it to finish");
                }

                await Task.Delay(TimeSpan.FromMilliseconds(500), cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// The hash of the package that a completed cache folder was extracted from, or null. The hash that NuGet records in
    /// <c>.nupkg.metadata</c> does not serve: the .NET 10 SDK records another one for the same local package than .NET 11.
    /// </summary>
    internal static string? ContentHash(string cachedPackage)
    {
        var package = Path.Combine(cachedPackage, $"{LowerId}.{Path.GetFileName(cachedPackage)}.nupkg");
        return File.Exists(Path.Combine(cachedPackage, ".nupkg.metadata")) && File.Exists(package) ? Sha512(package) : null;
    }

    internal static string Sha512(string file)
    {
        using var stream = File.OpenRead(file);
        return Convert.ToBase64String(SHA512.HashData(stream));
    }

    private static string InUse(IOException exception) =>
        $"{exception.Message} A running process may be using the package; retry when it has finished.";

    private static string Tail(StringBuilder log) =>
        string.Join(Environment.NewLine, log.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).TakeLast(12).Select(line => line.TrimEnd()));

    /// <summary>
    /// Moves paths aside instead of deleting them, so a failed replacement restores exactly the previous state. A path
    /// that is in use cannot be moved on Windows; that fails before anything was changed.
    /// </summary>
    private sealed class Replacement : IDisposable
    {
        private readonly List<(string Path, string? Backup)> _entries = [];

        public void Dispose() => Rollback();

        public void Remove(string path)
        {
            if (!File.Exists(path) && !Directory.Exists(path))
            {
                _entries.Add((path, null));
                return;
            }

            var backup = $"{path}.agentic-previous-{Guid.NewGuid():N}";
            if (Directory.Exists(path))
            {
                Directory.Move(path, backup);
            }
            else
            {
                File.Move(path, backup);
            }

            _entries.Add((path, backup));
        }

        /// <summary>The replacement works from here on. A backup that cannot be deleted is only litter, and no reason to undo it.</summary>
        public void Commit()
        {
            string?[] backups = [.. _entries.Select(entry => entry.Backup)];
            _entries.Clear();
            foreach (var backup in backups)
            {
                try
                {
                    Delete(backup);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    // Neither NuGet nor this sync reads a path with the name of a backup.
                }
            }
        }

        public void Rollback()
        {
            foreach (var (path, backup) in Enumerable.Reverse(_entries))
            {
                Delete(path);
                Delete(path + ".tmp");
                if (backup is not null && Directory.Exists(backup))
                {
                    Directory.Move(backup, path);
                }
                else if (backup is not null && File.Exists(backup))
                {
                    File.Move(backup, path);
                }
            }

            _entries.Clear();
        }

        private static void Delete(string? path)
        {
            if (path is null)
            {
                return;
            }

            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
            else if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }
}
