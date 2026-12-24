using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Agentic.Tooling.Diagnostics;
using Agentic.Tooling.Execution;
using Agentic.Tooling.Versioning;

namespace Agentic.Tooling.Packaging;

/// <summary>Where the contributor-local lifecycle keeps, resolves and retires <c>Codebelt.Agentic.Cli</c>.</summary>
/// <param name="RepositoryRoot">The Agentic checkout whose Git authority and sources define the intended package.</param>
/// <param name="Feed">The contributor-owned local folder feed that holds the interim package.</param>
/// <param name="OfficialSource">The source that publishes official packages; nuget.org outside tests.</param>
/// <param name="GlobalPackagesFolder">The NuGet global packages folder dnx runs from; resolved from NuGet when null.</param>
/// <param name="Version">Optional explicit intended version when no authoritative branch or release tag exists.</param>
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
/// Makes the authoritative version of <c>Codebelt.Agentic.Cli</c> runnable through <c>dnx</c> before skills are
/// synchronized, and retires contributor interim builds once the same version is officially published.
/// <list type="bullet">
/// <item>The intended version comes from explicit <c>--version</c>, the checked-out <c>v&lt;version&gt;/&lt;topic&gt;</c>
/// feature branch, <c>GITHUB_HEAD_REF</c>, or an exact <c>v&lt;version&gt;</c> release tag on <c>HEAD</c>; it is never
/// guessed from the latest tag or read from skill files.</item>
/// <item>An unpublished version is packed from the checkout into the contributor feed, stamped with a fingerprint of its
/// sources (<c>--version</c> reports <c>&lt;version&gt;+local.&lt;fingerprint&gt;</c>), and acquired into the global packages folder
/// from that feed alone. It is rebuilt only when the fingerprint that the cached package executes differs.</item>
/// <item>A published version is first acquired and run from the official source alone, with empty caches. Only then are the
/// interim package and a cached copy whose content hash differs from the official package removed.</item>
/// <item>On untagged <c>main</c> or detached <c>HEAD</c> without <c>--version</c>, existing interim packages are reconciled
/// against the official source and retired once published; no guessed development version is ever packed.</item>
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

    public static async Task<PackageReadiness> EnsureAsync(ContributorPackageOptions options, bool verifyOnly, ProgressWriter progress, CancellationToken cancellationToken)
    {
        var (resolved, missingReason) = await AgenticCliVersion.TryResolveAsync(options.RepositoryRoot, options.Version, options.GetEnvironmentVariable, cancellationToken).ConfigureAwait(false);
        Directory.CreateDirectory(options.Feed);
        using var gate = await AcquireLockAsync(options.Feed, progress, cancellationToken).ConfigureAwait(false);
        var packages = options.GlobalPackagesFolder ?? await ResolveGlobalPackagesFolderAsync(cancellationToken).ConfigureAwait(false);

        if (resolved is null)
        {
            return await ReconcileWithoutDevelopmentVersionAsync(options, packages, missingReason, verifyOnly, progress, cancellationToken).ConfigureAwait(false);
        }

        var version = resolved.Version;
        var id = $"{AgenticCliVersion.PackageId} {version}";
        progress.Progress($"{id}: resolved from {resolved.Detail}");

        // Retire any published interim packages left behind from earlier branches so stale builds never linger in the feed.
        if (!verifyOnly)
        {
            foreach (var stale in EnumerateFeedVersions(options.Feed).Where(candidate => !string.Equals(candidate, version, StringComparison.Ordinal)))
            {
                var staleOfficial = await ProbeOfficialAsync(options.OfficialSource, stale, cancellationToken).ConfigureAwait(false);
                if (staleOfficial.Published)
                {
                    var staleInterim = Path.Combine(options.Feed, $"{AgenticCliVersion.PackageId}.{stale}.nupkg");
                    var staleCached = Path.Combine(packages, LowerId, stale);
                    var retired = await ReconcilePublishedAsync(options, stale, staleInterim, staleCached, packages, staleOfficial.ContentHash!, verifyOnly: false, progress, cancellationToken).ConfigureAwait(false);
                    if (retired.Ready)
                    {
                        progress.Progress(retired.Summary);
                    }
                    else
                    {
                        progress.Warning(retired.Summary);
                    }
                }
            }
        }

        var interim = Path.Combine(options.Feed, $"{AgenticCliVersion.PackageId}.{version}.nupkg");
        var cached = Path.Combine(packages, LowerId, version);

        progress.Progress($"{id}: checking official availability at {options.OfficialSource}");
        var official = await ProbeOfficialAsync(options.OfficialSource, version, cancellationToken).ConfigureAwait(false);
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
                var executable = Directory.Exists(cached) ? await RunAsync([options.OfficialSource], packages, version, cancellationToken).ConfigureAwait(false) : null;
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

                return new PackageReadiness(false, $"{id} is not available locally and its publication could not be established: {official.Detail}");
            }

            progress.Warning($"{id}: publication could not be established ({official.Detail}); keeping the interim package line.");
        }

        var fingerprint = Fingerprint(options.RepositoryRoot);
        var expected = $"{version}{LocalMarker}{fingerprint}";
        if (File.Exists(interim) && ContentHash(cached) == Sha512(interim) &&
            await RunAsync([options.Feed], packages, version, cancellationToken).ConfigureAwait(false) == expected)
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
            return new PackageReadiness(false, $"{id} is not published and the cached package does not run the current sources ({expected}); run the sync without --verify-only.");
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

    private static async Task<PackageReadiness> ReconcileWithoutDevelopmentVersionAsync(ContributorPackageOptions options, string packages,
        string missingReason, bool verifyOnly, ProgressWriter progress, CancellationToken cancellationToken)
    {
        var retiredVersions = new List<string>();
        var remainingInterim = new List<string>();
        foreach (var candidate in EnumerateFeedVersions(options.Feed))
        {
            var id = $"{AgenticCliVersion.PackageId} {candidate}";
            progress.Progress($"{id}: reconciling interim package against {options.OfficialSource}");
            var official = await ProbeOfficialAsync(options.OfficialSource, candidate, cancellationToken).ConfigureAwait(false);
            if (official.Published)
            {
                var interim = Path.Combine(options.Feed, $"{AgenticCliVersion.PackageId}.{candidate}.nupkg");
                var cached = Path.Combine(packages, LowerId, candidate);
                var result = await ReconcilePublishedAsync(options, candidate, interim, cached, packages, official.ContentHash!, verifyOnly, progress, cancellationToken).ConfigureAwait(false);
                if (!result.Ready)
                {
                    return result;
                }

                retiredVersions.Add(candidate);
            }
            else
            {
                remainingInterim.Add(candidate);
            }
        }

        if (remainingInterim.Count > 0)
        {
            return new PackageReadiness(false,
                $"{AgenticCliVersion.FormatMissingAuthority(missingReason)} Unpublished interim package(s) remain in {options.Feed}: {string.Join(", ", remainingInterim)}.");
        }

        var running = await RunAsync([options.OfficialSource], packages, version: null, cancellationToken).ConfigureAwait(false);
        if (running is not null && ReleaseVersionConvention.TryParseVersion(running, out var stable) && !running.Contains(LocalMarker, StringComparison.Ordinal))
        {
            var prefix = retiredVersions.Count > 0
                ? $"Retired interim package(s) ({string.Join(", ", retiredVersions)}); "
                : string.Empty;
            return new PackageReadiness(true, $"{prefix}{AgenticCliVersion.PackageId} {stable} runs from the official source (no branch or tag development version active).");
        }

        return new PackageReadiness(false,
            $"{AgenticCliVersion.FormatMissingAuthority(missingReason)} No published {AgenticCliVersion.PackageId} package is runnable from {options.OfficialSource}.");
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
        var files = Validation.AgenticCliBuild.SourceFiles(repositoryRoot)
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
            // A private bin and obj: the local build marker must not reach the checkout's own build, which validation reuses.
            var pack = await ChildProcess.RunAsync(
                new ChildProcessRequest("dotnet",
                    ["pack", Path.Combine(options.RepositoryRoot, AgenticCliVersion.Project), "-c", "Release", "-o", staging.FullName,
                        "--artifacts-path", Path.Combine(staging.FullName, "build"), "--nologo",
                        $"-p:MinVerVersionOverride={version}", $"-p:SourceRevisionId={LocalMarker[1..]}{fingerprint}",
                        "-p:IncludeSourceRevisionInInformationalVersion=true"],
                    options.RepositoryRoot, DotnetEnvironment(null), TimeSpan.FromMinutes(5)),
                (line, _) => { lock (log) { log.AppendLine(line); } }, onStarted: null, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            var packed = Path.Combine(staging.FullName, Path.GetFileName(interim));
            if (pack.ExitCode != 0 || !File.Exists(packed))
            {
                return new PackageReadiness(false, $"{id}: packing failed (exit {pack.ExitCode?.ToString() ?? "timeout"}); the installed package was kept.{Environment.NewLine}{Tail(log)}");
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
            try
            {
                staging.Delete(recursive: true);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // A scanner or indexer can hold a build output briefly; the temp folder is the operating system's to clean.
            }
        }
    }

    private sealed record OfficialProbe(bool Known, bool Published, string? ContentHash, string Detail);

    /// <summary>
    /// Acquires and runs the version from <paramref name="source"/> alone, with an empty global packages folder and HTTP
    /// cache, as a clean consumer would. Not found means unpublished; any other failure leaves publication unknown.
    /// </summary>
    private static async Task<OfficialProbe> ProbeOfficialAsync(string source, string version, CancellationToken cancellationToken)
    {
        var scratch = Directory.CreateTempSubdirectory("agentic-official-probe-");
        try
        {
            var packages = Path.Combine(scratch.FullName, "packages");
            var (exit, output) = await DnxAsync([source], packages, version, Path.Combine(scratch.FullName, "http-cache"), cancellationToken).ConfigureAwait(false);
            var first = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
            if (exit == 0 && first == version)
            {
                return new OfficialProbe(true, true, ContentHash(Path.Combine(packages, LowerId, version)), "published");
            }

            return output.Contains("is not found in NuGet feeds", StringComparison.Ordinal)
                ? new OfficialProbe(true, false, null, "not published")
                : new OfficialProbe(false, false, null, Tail(new StringBuilder(output)).Trim());
        }
        finally
        {
            try
            {
                scratch.Delete(recursive: true);
            }
            catch (IOException)
            {
                // A scanner or indexer can hold a file briefly; the temp folder is the operating system's to clean.
            }
        }
    }

    /// <summary>Runs <c>dotnet dnx &lt;id&gt;[@&lt;version&gt;] --yes -- --version</c> with only <paramref name="sources"/>; returns its first stdout line.</summary>
    private static async Task<string?> RunAsync(IReadOnlyList<string> sources, string packages, string? version, CancellationToken cancellationToken)
    {
        var (exit, output) = await DnxAsync(sources, packages, version, httpCache: null, cancellationToken).ConfigureAwait(false);
        return exit == 0 ? output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() : null;
    }

    private static async Task<(int? Exit, string Output)> DnxAsync(IReadOnlyList<string> sources, string packages, string? version, string? httpCache, CancellationToken cancellationToken)
    {
        // A consumer directory of its own: no repository nuget.config or global.json applies, so dotnet selects the
        // newest SDK and NuGet sees exactly these sources.
        var consumer = Directory.CreateTempSubdirectory("agentic-dnx-");
        try
        {
            var entries = string.Concat(sources.Select((source, index) => $"<add key=\"source{index}\" value=\"{System.Security.SecurityElement.Escape(source)}\" />"));
            await File.WriteAllTextAsync(Path.Combine(consumer.FullName, "nuget.config"),
                $"<configuration><packageSources><clear />{entries}</packageSources></configuration>", cancellationToken).ConfigureAwait(false);
            var package = version is null ? AgenticCliVersion.PackageId : $"{AgenticCliVersion.PackageId}@{version}";
            var output = new StringBuilder();
            var outcome = await ChildProcess.RunAsync(
                new ChildProcessRequest("dotnet", ["dnx", package, "--yes", "--", "--version"], consumer.FullName,
                    DotnetEnvironment(packages, httpCache), DnxTimeout),
                (line, _) => { lock (output) { output.AppendLine(line); } }, onStarted: null, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            return (outcome.TimedOut ? null : outcome.ExitCode, output.ToString());
        }
        finally
        {
            consumer.Delete(recursive: true);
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

    private static async Task<IDisposable> AcquireLockAsync(string feed, ProgressWriter progress, CancellationToken cancellationToken)
    {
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
