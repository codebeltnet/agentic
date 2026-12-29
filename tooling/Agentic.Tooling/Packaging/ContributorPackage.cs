using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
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
    public static string DefaultFeed =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "agentic-local-feed");
}

/// <summary>Whether the package that skills pin is usable, and why not.</summary>
internal sealed record PackageReadiness(bool Ready, string Summary);

/// <summary>
/// Makes the CLI implementation of a checkout runnable through versionless <c>dnx</c> before skills are synchronized, and
/// retires contributor interim builds that an official package replaces.
/// <list type="bullet">
/// <item>Only a contribution that changes CLI build inputs renews the CLI. Otherwise a working interim build that is newer than
/// the latest official package stays, whichever checkout it was built from, and only the skills are synchronized.</item>
/// <item>An intended version that is newer than the latest official one is used as it is. Without one, or when it is already
/// published or outdated, the checkout continues that interim version unless the branch of another worktree names it.
/// Without one it runs the official package if its build inputs equal that release's tag, and is otherwise packed as the
/// temporary version of <see cref="AgenticCliDevelopmentVersion"/>. An explicit version is never changed.</item>
/// <item>A build from the checkout goes into the contributor feed, stamped with a fingerprint of its
/// sources (<c>--version</c> reports <c>&lt;version&gt;+local.&lt;fingerprint&gt;</c>), and is acquired into the global packages folder
/// from that feed alone. It is rebuilt only when the fingerprint that the cached package executes differs.</item>
/// <item>A published version is first acquired and run from the official source alone, with empty caches. Only then are the
/// interim package and a cached copy whose content hash differs from the official package removed.</item>
/// <item>Other interim packages are retired only after the checkout's own implementation runs: one whose version was published,
/// and one that a newer official package has superseded.</item>
/// <item>NuGet never refreshes a cached version, so a replacement renames only <c>codebelt.agentic.cli/&lt;version&gt;</c>
/// away, and restores it with the previous feed package when packing, acquisition or execution fails, or when versionless
/// dnx would select another version.</item>
/// </list>
/// </summary>
internal static class ContributorPackage
{
    private const string LocalMarker = "+local.";
    private static readonly string LowerId = AgenticCliVersion.PackageId.ToLowerInvariant();
    private static readonly TimeSpan DnxTimeout = TimeSpan.FromMinutes(3);

    /// <summary>The caller holds <see cref="AcquireLockAsync"/>, so the package and the skills that need it change together.</summary>
    public static async Task<PackageReadiness> EnsureAsync(ContributorPackageOptions options, bool verifyOnly, ProgressWriter progress, CancellationToken cancellationToken)
    {
        var resolution = await AgenticCliVersion.TryResolveAsync(options.RepositoryRoot, options.Version, options.GetEnvironmentVariable, cancellationToken).ConfigureAwait(false);
        if (resolution is { Resolved: null, IsIntentAbsent: false })
        {
            return new PackageReadiness(false, AgenticCliDevelopmentVersion.FormatUnusableIntent(resolution.Reason));
        }

        Directory.CreateDirectory(options.Feed);
        var packages = options.GlobalPackagesFolder ?? await ResolveGlobalPackagesFolderAsync(cancellationToken).ConfigureAwait(false);
        var latest = await FindLatestOfficialAsync(options, cancellationToken).ConfigureAwait(false);
        var interim = resolution.Resolved?.Source == VersionAuthoritySource.Explicit ? null
            : await FindInterimAsync(options, latest, packages, verifyOnly, progress, cancellationToken).ConfigureAwait(false);
        var intended = resolution.Resolved is { } named && IsNewer(named.Version, latest) ? named.Version : null;
        var isOwnBuild = interim?.Fingerprint == Fingerprint(options.RepositoryRoot);
        var worktrees = interim is null || isOwnBuild ? [] : await ListOtherWorktreesAsync(options.RepositoryRoot, cancellationToken).ConfigureAwait(false);

        string version;
        PackageReadiness readiness;
        if (interim is not null && (isOwnBuild || await NeedsNoOtherCliAsync(options.RepositoryRoot, interim, intended, worktrees, progress, cancellationToken).ConfigureAwait(false)))
        {
            if (!latest.Known)
            {
                progress.Warning($"{AgenticCliVersion.PackageId} {interim.Version}: publication could not be established ({latest.Detail}); keeping the interim package line.");
            }

            version = interim.Version;
            readiness = await VerifyVersionlessSelectionAsync(options, version, interim.Reported, packages, latest.Known, cancellationToken).ConfigureAwait(false) ??
                new PackageReadiness(true, isOwnBuild
                    ? $"{AgenticCliVersion.PackageId} {version} interim package is current ({interim.Reported}); nothing to rebuild."
                    : $"{AgenticCliVersion.PackageId} {interim.Reported} was kept: this contribution changes no CLI build inputs.");
            await WarnWhenNotEnrolledAsync(options.Feed, progress, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            DevelopmentVersion? target;
            if (interim is not null && intended is null && latest.Known)
            {
                if (worktrees.FirstOrDefault(worktree => worktree.Version == interim.Version) is { } owner)
                {
                    return new PackageReadiness(false,
                        $"{AgenticCliVersion.PackageId} {interim.Version} is the version of '{owner.Branch}' in {owner.Path}, and this checkout's CLI build inputs changed: its build would replace that CLI ({interim.Reported}). Sync that worktree or merge the changes first, or take the version over deliberately with --version {interim.Version} (-Version in tooling/sync-skill-install.ps1).");
                }

                target = new DevelopmentVersion(interim.Version, IsTemporary: true, $"the unpublished interim package {interim.Reported}, which this checkout continues without release authority");
            }
            else
            {
                target = await SelectTargetAsync(options, resolution, latest, cancellationToken).ConfigureAwait(false);
            }

            if (target is null)
            {
                return new PackageReadiness(false, AgenticCliDevelopmentVersion.FormatUnknownOfficial(latest.Detail));
            }

            version = target.Version;
            readiness = await ActivateAsync(options, target, isUnpublished: version == interim?.Version, latest, packages, verifyOnly, progress, cancellationToken).ConfigureAwait(false);
            if (readiness.Ready && resolution.Resolved?.Source == VersionAuthoritySource.Explicit && version == latest.Latest &&
                !await MatchesReleaseAsync(options.RepositoryRoot, version, cancellationToken).ConfigureAwait(false))
            {
                progress.Warning($"{AgenticCliVersion.PackageId} {version} was selected explicitly and is the official package: it does not contain the CLI of this checkout, whose build inputs are not known to equal that release.");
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
    /// its version was not published, listed or not. A copy missing from the package cache is acquired from the feed again.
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

        var official = latest.Known ? await ProbeOfficialAsync(options.OfficialSource, version, cancellationToken).ConfigureAwait(false) : null;
        if (official is { IsUnlisted: true })
        {
            progress.Warning($"{AgenticCliVersion.PackageId} {version} was published and is unlisted now, so its interim package is not reused.");
        }

        return official is { Published: true } or { IsUnlisted: true } ? null : new InterimBuild(version, reported, reported[(version.Length + LocalMarker.Length)..]);
    }

    /// <summary>
    /// Whether the contribution of this checkout can keep <paramref name="interim"/>, a build of other sources. A different
    /// fingerprint alone says nothing, because another contribution may have made the difference. What counts is whether this
    /// checkout changed CLI build inputs since it parted from the worktree that has the sources of the build.
    /// </summary>
    private static async Task<bool> NeedsNoOtherCliAsync(string repositoryRoot, InterimBuild interim, string? intended, IReadOnlyList<Worktree> worktrees, ProgressWriter progress, CancellationToken cancellationToken)
    {
        if (worktrees.FirstOrDefault(worktree => HasFingerprint(worktree.Path, interim.Fingerprint)) is { } builder)
        {
            progress.Progress($"{AgenticCliVersion.PackageId} {interim.Reported} has the sources of {builder.Path}");
            return await IsUnchangedSinceSplitAsync(repositoryRoot, builder.Head, cancellationToken).ConfigureAwait(false);
        }

        // No worktree has these sources any more. The build of a version that only this checkout names is its own, and outdated.
        var owners = worktrees.Where(worktree => worktree.Version == interim.Version).Select(worktree => worktree.Head).ToArray();
        if (owners.Length == 0 && intended == interim.Version)
        {
            return false;
        }

        foreach (var baseline in (string[])[.. owners, "refs/remotes/origin/HEAD", "refs/heads/main"])
        {
            if (await IsUnchangedSinceSplitAsync(repositoryRoot, baseline, cancellationToken).ConfigureAwait(false))
            {
                progress.Warning($"{AgenticCliVersion.PackageId} {interim.Reported} was built from sources that no worktree has now, so it is not proven to contain the CLI that this checkout started from, or may be an earlier state of this checkout. To run this checkout's CLI instead, pass --version {interim.Version} (-Version in tooling/sync-skill-install.ps1).");
                return true;
            }
        }

        return false;
    }

    /// <summary>The other checkouts of this repository, as Git knows them.</summary>
    private static async Task<IReadOnlyList<Worktree>> ListOtherWorktreesAsync(string repositoryRoot, CancellationToken cancellationToken)
    {
        var self = (await AgenticCliVersion.RunGitAsync(repositoryRoot, ["rev-parse", "--show-toplevel"], cancellationToken).ConfigureAwait(false)).Lines.FirstOrDefault();
        var worktrees = new List<Worktree>();
        var (path, head) = (string.Empty, string.Empty);
        foreach (var line in (await AgenticCliVersion.RunGitAsync(repositoryRoot, ["worktree", "list", "--porcelain"], cancellationToken).ConfigureAwait(false)).Lines)
        {
            // Each entry names its path, its commit, and then a branch or that it is detached.
            var separator = line.IndexOf(' ');
            var value = line[(separator + 1)..];
            switch (separator < 0 ? line : line[..separator])
            {
                case "worktree": path = value; break;
                case "HEAD": head = value; break;
                case "branch" or "detached" when path != self && Directory.Exists(path):
                    worktrees.Add(new Worktree(path, head, value.Replace("refs/heads/", string.Empty, StringComparison.Ordinal), ReleaseVersionConvention.TryParseBranchVersion(value, out var version, requireVPrefix: true) ? version : null));
                    break;
            }
        }

        return worktrees;
    }

    /// <summary>Another worktree can be edited while it is read; then its sources are not known.</summary>
    private static bool HasFingerprint(string worktree, string fingerprint)
    {
        try
        {
            return Fingerprint(worktree) == fingerprint;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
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

    /// <summary>What this checkout must run, or <see langword="null"/> when no version can be established.</summary>
    private static async Task<DevelopmentVersion?> SelectTargetAsync(ContributorPackageOptions options, VersionResolution resolution, OfficialVersion latest, CancellationToken cancellationToken)
    {
        var intended = resolution.Resolved;
        if (intended is not null && (intended.Source == VersionAuthoritySource.Explicit || latest.Latest is null || NuGetVersion.Compare(intended.Version, latest.Latest) > 0))
        {
            return new DevelopmentVersion(intended.Version, IsTemporary: false, intended.Detail);
        }

        if (latest.Latest is null)
        {
            return null;
        }

        var reason = intended is null ? resolution.Reason : $"{intended.Detail} is not newer than the official {latest.Latest}";
        var development = AgenticCliDevelopmentVersion.After(latest.Latest, reason);
        // Another checkout's build of the temporary version outranks the official package, so this checkout replaces it instead.
        return !File.Exists(InterimPath(options, development.Version)) && await MatchesReleaseAsync(options.RepositoryRoot, latest.Latest, cancellationToken).ConfigureAwait(false)
            ? new DevelopmentVersion(latest.Latest, IsTemporary: false, $"release tag 'v{latest.Latest}', whose build inputs this checkout has unchanged ({reason})")
            : development;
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

        // A temporary version always stands for this checkout, so an official package of that number is never its substitute.
        OfficialProbe official;
        if (target.IsTemporary || isUnpublished || !latest.Known)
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

            return await VerifyVersionlessSelectionAsync(options, version, version, packages, officialKnown: true, cancellationToken).ConfigureAwait(false) ?? published;
        }

        if (!official.Known)
        {
            if (!File.Exists(interim))
            {
                // A cached official package stands in for this checkout only when it was asked for or has the same sources.
                var isAcceptable = !string.IsNullOrWhiteSpace(options.Version) || await MatchesReleaseAsync(options.RepositoryRoot, version, cancellationToken).ConfigureAwait(false);
                var executable = isAcceptable && Directory.Exists(cached) ? await RunAsync([options.OfficialSource], packages, version, cancellationToken).ConfigureAwait(false) : null;
                if (executable == version)
                {
                    if (EnumerateFeedVersions(options.Feed).Count > 0)
                    {
                        var conflict = await VerifyVersionlessSelectionAsync(options, version, version, packages, officialKnown: false, cancellationToken).ConfigureAwait(false);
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
            var conflict = await VerifyVersionlessSelectionAsync(options, version, expected, packages, official.Known, cancellationToken).ConfigureAwait(false);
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

    private static async Task<PackageReadiness?> VerifyVersionlessSelectionAsync(
        ContributorPackageOptions options,
        string version,
        string expected,
        string packages,
        bool officialKnown,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<string> sources = officialKnown ? [options.OfficialSource, options.Feed] : [options.Feed];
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
            details.Add("Remove the competing package(s) from the local feed and global packages cache, or switch back to that version's branch.");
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
            var isCachedCopy = ContentHash(cached) == Sha512(interim);
            replacement.Remove(interim);
            if (isCachedCopy)
            {
                replacement.Remove(cached);
            }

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
        var project = Path.GetDirectoryName(AgenticCliVersion.Project)!;
        var files = AgenticCliBuild.SourceFiles(repositoryRoot)
            .Concat(Directory.EnumerateFiles(repositoryRoot, "Directory.*", SearchOption.TopDirectoryOnly))
            .Concat(Directory.Exists(Path.Combine(repositoryRoot, ".nuget")) ? Directory.EnumerateFiles(Path.Combine(repositoryRoot, ".nuget"), "*", SearchOption.AllDirectories) : [])
            .Select(file => (Relative: Path.GetRelativePath(repositoryRoot, file).Replace('\\', '/'), File: file))
            .Where(entry => !entry.Relative.Split('/').Any(part => part is "bin" or "obj"))
            .Where(entry => !entry.Relative.StartsWith(".nuget/", StringComparison.Ordinal) || entry.Relative == ".nuget/icon.png" ||
                entry.Relative.StartsWith($".nuget/{Path.GetFileName(project)}/", StringComparison.Ordinal))
            .OrderBy(entry => entry.Relative, StringComparer.Ordinal);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var (relative, file) in files)
        {
            hash.AppendData(Encoding.UTF8.GetBytes(relative + "\0"));
            hash.AppendData(File.ReadAllBytes(file));
            hash.AppendData("\0"u8);
        }

        return Convert.ToHexStringLower(hash.GetHashAndReset())[..12];
    }

    /// <summary>Whether this checkout has the CLI build inputs of the release tag, which the official package was built from. A tag that is absent proves nothing.</summary>
    internal static Task<bool> MatchesReleaseAsync(string repositoryRoot, string version, CancellationToken cancellationToken) =>
        HasBuildInputsOfAsync(repositoryRoot, $"refs/tags/v{version}", cancellationToken);

    /// <summary>
    /// Whether the working tree has the <see cref="Fingerprint"/> inputs of <paramref name="commit"/>: committed, staged,
    /// unstaged and untracked additions, modifications and deletions all count.
    /// </summary>
    private static async Task<bool> HasBuildInputsOfAsync(string repositoryRoot, string commit, CancellationToken cancellationToken)
    {
        string[] inputs = ["--", "src", "assets/dotnet-docfx-digest", "Directory.*", ".nuget/icon.png", $".nuget/{AgenticCliVersion.PackageId}"];
        var changed = await AgenticCliVersion.RunGitAsync(repositoryRoot, ["diff", "--quiet", commit, .. inputs], cancellationToken).ConfigureAwait(false);
        if (changed.ExitCode != 0)
        {
            return false;
        }

        var untracked = await AgenticCliVersion.RunGitAsync(repositoryRoot, ["ls-files", "--others", "--exclude-standard", .. inputs], cancellationToken).ConfigureAwait(false);
        return untracked is { ExitCode: 0, Lines.Length: 0 };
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

            using var replacement = new Replacement();
            try
            {
                replacement.Remove(interim);
                replacement.Remove(cached);
                File.Copy(packed, interim + ".tmp", overwrite: true);
                File.Move(interim + ".tmp", interim, overwrite: true);
                progress.Progress($"{id}: acquiring {expected} into {packages} from the local feed");
                var output = await RunAsync([options.Feed], packages, version, cancellationToken).ConfigureAwait(false);
                if (output != expected || ContentHash(cached) != Sha512(interim))
                {
                    replacement.Rollback();
                    return new PackageReadiness(false, $"{id}: the new package did not run as {expected} (it reported {output ?? "nothing"}); the previous package was restored.");
                }

                // Only a package that versionless dnx selects may replace the working one; skills run what it selects.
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

    private sealed record InterimBuild(string Version, string Reported, string Fingerprint);

    private sealed record Worktree(string Path, string Head, string Branch, string? Version);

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
            // dnx does not see an unlisted version either; an exact download does.
            (exit, output) = await DownloadAsync(source, version, cancellationToken).ConfigureAwait(false);
            if (exit == 0 || output.Contains("Unable to find a valid package version", StringComparison.Ordinal))
            {
                return new OfficialProbe(true, false, null, exit == 0 ? "unlisted" : "not published", IsUnlisted: exit == 0);
            }
        }

        return new OfficialProbe(false, false, null, Tail(new StringBuilder(output)).Trim());
    }

    private static async Task<(int? Exit, string Output)> DownloadAsync(string source, string version, CancellationToken cancellationToken)
    {
        var scratch = Directory.CreateTempSubdirectory("agentic-official-download-");
        try
        {
            var (exit, _, output) = await DotnetAsync([source], ["package", "download", $"{AgenticCliVersion.PackageId}@{version}", "--output", scratch.FullName],
                packages: null, Path.Combine(scratch.FullName, "http-cache"), DnxTimeout, cancellationToken).ConfigureAwait(false);
            return (exit, output);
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
    /// selects the newest SDK and NuGet sees exactly <paramref name="sources"/>. <c>Output</c> holds both streams.
    /// </summary>
    internal static async Task<(int? Exit, string Stdout, string Output)> DotnetAsync(IReadOnlyList<string> sources, IReadOnlyList<string> arguments, string? packages, string? httpCache,
        TimeSpan timeout, CancellationToken cancellationToken)
    {
        var consumer = Directory.CreateTempSubdirectory("agentic-dnx-");
        try
        {
            // Plain HTTP stays refused, except to this machine.
            var entries = string.Concat(sources.Select((source, index) =>
                $"<add key=\"source{index}\" value=\"{System.Security.SecurityElement.Escape(source)}\"{(Uri.TryCreate(source, UriKind.Absolute, out var uri) && uri is { Scheme: "http", IsLoopback: true } ? " allowInsecureConnections=\"true\"" : "")} />"));
            await File.WriteAllTextAsync(Path.Combine(consumer.FullName, "nuget.config"),
                $"<configuration><packageSources><clear />{entries}</packageSources></configuration>", cancellationToken).ConfigureAwait(false);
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

    /// <summary>One sync at a time changes the shared package and the installed skills that go with it.</summary>
    internal static async Task<IDisposable> AcquireLockAsync(string feed, ProgressWriter progress, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(feed);
        var path = Path.Combine(feed, ".agentic-sync.lock");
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
                    progress.Progress("another sync holds the local feed; waiting for it to finish");
                }

                await Task.Delay(TimeSpan.FromMilliseconds(500), cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>The base64 SHA-512 that NuGet records in <c>.nupkg.metadata</c> for a cached package, or null.</summary>
    internal static string? ContentHash(string cachedPackage)
    {
        var metadata = Path.Combine(cachedPackage, ".nupkg.metadata");
        if (!File.Exists(metadata))
        {
            return null;
        }

        using var document = JsonDocument.Parse(File.ReadAllText(metadata));
        return document.RootElement.TryGetProperty("contentHash", out var hash) ? hash.GetString() : null;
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

        public void Commit()
        {
            foreach (var (_, backup) in _entries)
            {
                Delete(backup);
            }

            _entries.Clear();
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
