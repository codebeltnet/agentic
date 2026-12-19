using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Agentic.Tooling.Execution;

namespace Codebelt.Agentic.Cli.DotnetCsrun;

// Verified local csrun engine resolution: trusted GitHub release/download origin validation, private cache directory checks,
// TTL, ETag revalidation, rate-limit fallback and SHA-256 verification. sample-tools.cs reports the phases and warnings;
// repository tests call it in-process.
internal static class EngineCache
{
#pragma warning disable S1075 // Canonical public GitHub Releases API default; overridable via --release-api-url.
    public const string OfficialReleaseApiUrl = "https://api.github.com/repos/codebeltnet/csrun/releases/latest";
#pragma warning restore S1075

    private const int MaxRedirects = 5;
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(2);

    private static readonly HashSet<string> AllowedGitHubDownloadHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "github.com",
        "objects.githubusercontent.com",
        "release-assets.githubusercontent.com",
    };

    /// <summary>
    /// Validates a release API URL. Accepts only official HTTPS GitHub release endpoints for <c>codebeltnet/csrun</c>,
    /// or loopback endpoints (<c>127.0.0.1</c>, <c>::1</c>, <c>localhost</c>) for local test servers.
    /// </summary>
    internal static (Uri Uri, bool IsLoopback) ValidateReleaseApiUrl(string releaseApiUrl)
    {
        if (!TryParseAbsoluteUrl(releaseApiUrl, out var uri))
        {
            throw new InvalidOperationException($"csrun release API URL is invalid: '{releaseApiUrl}'.");
        }

        if (IsLoopbackUri(uri))
        {
            if (uri.Scheme is not ("http" or "https"))
            {
                throw new InvalidOperationException($"csrun loopback release API URL must use http or https: '{releaseApiUrl}'.");
            }

            return (uri, true);
        }

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            || !uri.IsDefaultPort
            || !string.Equals(uri.Host, "api.github.com", StringComparison.OrdinalIgnoreCase)
            || !IsAllowedReleaseApiPath(uri.AbsolutePath))
        {
            throw new InvalidOperationException(
                $"Untrusted csrun release API URL '{releaseApiUrl}'. Only https://api.github.com/repos/codebeltnet/csrun/releases/... (or a loopback test server) is allowed.");
        }

        return (uri, false);
    }

    /// <summary>
    /// Validates an asset download URL (and any redirect target). Official runs require HTTPS on pinned GitHub release
    /// asset hosts; loopback test runs stay confined to loopback.
    /// </summary>
    internal static Uri ValidateDownloadUrl(string downloadUrl, bool releaseApiWasLoopback)
    {
        if (!TryParseAbsoluteUrl(downloadUrl, out var uri))
        {
            throw new InvalidOperationException($"csrun asset download URL is invalid: '{downloadUrl}'.");
        }

        if (releaseApiWasLoopback)
        {
            if (!IsLoopbackUri(uri) || uri.Scheme is not ("http" or "https"))
            {
                throw new InvalidOperationException($"Loopback csrun release metadata must only point to a loopback download URL: '{downloadUrl}'.");
            }

            return uri;
        }

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            || !uri.IsDefaultPort
            || !AllowedGitHubDownloadHosts.Contains(uri.Host)
            || (string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase) && !IsAllowedGitHubDownloadPath(uri.AbsolutePath)))
        {
            throw new InvalidOperationException(
                $"Untrusted csrun download URL '{downloadUrl}'. Only official HTTPS GitHub release asset hosts are allowed.");
        }

        return uri;
    }

    public static async Task<ResolvedEngine> ResolveAsync(
        string? cacheDirectory,
        int maxAgeMinutes,
        bool forceRefresh,
        string releaseApiUrl,
        TimeSpan timeout,
        Action<string> phase,
        Action<string> warning,
        CancellationToken token)
    {
        var (validatedApiUri, isLoopbackApi) = ValidateReleaseApiUrl(releaseApiUrl);

        if (string.IsNullOrWhiteSpace(cacheDirectory))
        {
            var envDir = Environment.GetEnvironmentVariable("CSRUN_CACHE_DIR");
            if (!string.IsNullOrWhiteSpace(envDir))
            {
                cacheDirectory = envDir;
            }
            else if (OperatingSystem.IsWindows())
            {
                var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                if (string.IsNullOrWhiteSpace(localAppData)) throw new InvalidOperationException("LocalApplicationData is unavailable for the csrun engine cache.");
                cacheDirectory = Path.Combine(localAppData, "codebeltnet", "csrun-cache");
            }
            else
            {
                var home = Environment.GetEnvironmentVariable("HOME");
                if (string.IsNullOrWhiteSpace(home)) throw new InvalidOperationException("HOME is unavailable for the csrun engine cache.");
                cacheDirectory = Path.Combine(home, ".cache", "codebeltnet", "csrun-cache");
            }
        }

        phase("verifying private cache directory");
        cacheDirectory = await PrivateCacheDirectory.EnsurePrivateDirectoryAsync(cacheDirectory, "csrun engine cache directory", token);

        var scriptPath = Path.Combine(cacheDirectory, "csrun.ps1");
        var metaPath = Path.Combine(cacheDirectory, "engine.json");
        var lockPath = Path.Combine(cacheDirectory, "engine.lock");
        var utf8NoBom = new UTF8Encoding(false);

        if ((File.Exists(lockPath) || Directory.Exists(lockPath))
            && !await PrivateCacheDirectory.IsPrivatePathAsync(lockPath, isDirectory: false, requirePrivateRead: true, token))
        {
            throw new InvalidOperationException($"csrun engine cache lock failed ownership, ACL, or symlink checks: {lockPath}");
        }

        FileStream? lockStream = null;
        var deadline = DateTimeOffset.UtcNow.AddSeconds(30);
        while (lockStream is null)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                lockStream = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException)
            {
                if (DateTimeOffset.UtcNow >= deadline)
                {
                    throw new TimeoutException($"Timed out waiting for csrun engine cache lock: {lockPath}");
                }
                await Task.Delay(100, token);
            }
        }

        string? tmpScript = null;
        try
        {
            PrivateCacheDirectory.SetPrivateFilePermissions(lockPath);
            var now = DateTimeOffset.UtcNow;
            var cached = await ReadVerifiedCacheAsync(scriptPath, metaPath, token);
            if (cached is not null && !forceRefresh && maxAgeMinutes > 0 && (now - cached.FetchedUtc).TotalMinutes < maxAgeMinutes)
            {
                return new ResolvedEngine(cached.Path, cached.Tag, cached.Sha256, cached.FetchedUtc.ToUniversalTime().ToString("O"), "Cache");
            }

            using var handler = new SocketsHttpHandler
            {
                AutomaticDecompression = DecompressionMethods.All,
                AllowAutoRedirect = false,
            };
            using var http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("codebeltnet-agentic-csrun/1.0");

            phase("checking csrun release metadata");
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(token);
            linked.CancelAfter(timeout);
            HttpResponseMessage response;
            try
            {
                response = await SendWithValidatedRedirectsAsync(
                    http,
                    validatedApiUri,
                    acceptGitHubJson: true,
                    ifNoneMatch: cached?.ETag,
                    validateNext: next => ValidateReleaseApiUrl(next).Uri,
                    linked.Token);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                throw new TimeoutException($"Timed out after {timeout.TotalSeconds:0.#}s requesting {releaseApiUrl}.");
            }

            using (response)
            {
                var statusCode = (int)response.StatusCode;
                var responseEtag = response.Headers.ETag?.ToString();
                if (responseEtag is null && response.Headers.TryGetValues("ETag", out var etagValues))
                {
                    responseEtag = etagValues.FirstOrDefault();
                }

                if (statusCode == 304)
                {
                    if (cached is null) throw new InvalidOperationException("Received HTTP 304 Not Modified without a verified cached csrun engine.");
                    var effectiveEtag = !string.IsNullOrWhiteSpace(responseEtag) ? responseEtag : cached.ETag;
                    WriteCacheMetadata(metaPath, cached.Tag, cached.Sha256, effectiveEtag, cached.DownloadUrl, now, utf8NoBom);
                    var reverified = SampleArtifacts.ComputeFileSha256(scriptPath);
                    if (!string.Equals(reverified, cached.Sha256, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidOperationException($"Cached csrun engine checksum changed unexpectedly: {reverified}");
                    }
                    return new ResolvedEngine(scriptPath, cached.Tag, reverified.ToUpperInvariant(), now.ToString("O"), "NotModified");
                }

                if (statusCode is 403 or 429)
                {
                    if (cached is not null)
                    {
                        warning($"GitHub API returned HTTP {statusCode} while checking csrun releases; reusing locally verified cached engine {cached.Tag} (SHA256 {cached.Sha256}, fetched {cached.FetchedUtc.ToUniversalTime():O}).");
                        return new ResolvedEngine(cached.Path, cached.Tag, cached.Sha256, cached.FetchedUtc.ToUniversalTime().ToString("O"), "StaleCacheFallback");
                    }
                    throw new InvalidOperationException($"GitHub API returned HTTP {statusCode} while resolving csrun release and no verified cached engine is available.");
                }

                if (statusCode != 200)
                {
                    throw new InvalidOperationException($"Failed to resolve csrun release from {releaseApiUrl} (HTTP {statusCode}).");
                }

                var body = await response.Content.ReadAsStringAsync(linked.Token);
                using var releaseDoc = JsonDocument.Parse(body);
                var release = releaseDoc.RootElement;
                var tagName = release.GetProperty("tag_name").GetString() ?? string.Empty;
                var matchingAssets = release.GetProperty("assets").EnumerateArray()
                    .Where(a => a.TryGetProperty("name", out var n) && string.Equals(n.GetString(), "csrun.ps1", StringComparison.Ordinal))
                    .ToList();
                if (matchingAssets.Count != 1
                    || !matchingAssets[0].TryGetProperty("digest", out var digestProp)
                    || !Regex.IsMatch(digestProp.GetString() ?? string.Empty, @"^sha256:[0-9a-f]{64}$", RegexOptions.None, RegexTimeout))
                {
                    throw new InvalidOperationException($"csrun release {tagName} must publish one csrun.ps1 asset with a SHA-256 digest.");
                }

                var asset = matchingAssets[0];
                var digest = digestProp.GetString()!;
                var expectedSha = digest[7..].ToUpperInvariant();
                var downloadUrl = asset.GetProperty("browser_download_url").GetString() ?? string.Empty;
                var validatedDownloadUri = ValidateDownloadUrl(downloadUrl, isLoopbackApi);

                if (cached is null || !string.Equals(cached.Sha256, expectedSha, StringComparison.OrdinalIgnoreCase))
                {
                    phase($"downloading csrun.ps1 ({tagName})");
                    tmpScript = Path.Combine(cacheDirectory, $"csrun-{Guid.NewGuid():N}.tmp");
                    using var dlCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                    dlCts.CancelAfter(timeout);
                    using var dlResponse = await SendWithValidatedRedirectsAsync(
                        http,
                        validatedDownloadUri,
                        acceptGitHubJson: false,
                        ifNoneMatch: null,
                        validateNext: next => ValidateDownloadUrl(next, isLoopbackApi),
                        dlCts.Token);
                    dlResponse.EnsureSuccessStatusCode();
                    var payload = await dlResponse.Content.ReadAsByteArrayAsync(dlCts.Token);
                    await File.WriteAllBytesAsync(tmpScript, payload, dlCts.Token);
                    var actualHash = SampleArtifacts.ComputeFileSha256(tmpScript);
                    if (!string.Equals($"sha256:{actualHash.ToLowerInvariant()}", digest, StringComparison.Ordinal))
                    {
                        throw new InvalidOperationException($"csrun asset checksum mismatch: {actualHash}");
                    }
                    PrivateCacheDirectory.SetPrivateFilePermissions(tmpScript);
                    File.Move(tmpScript, scriptPath, overwrite: true);
                    tmpScript = null;
                }

                WriteCacheMetadata(metaPath, tagName, expectedSha, responseEtag, downloadUrl, now, utf8NoBom);
                return new ResolvedEngine(scriptPath, tagName, expectedSha, now.ToString("O"), "GitHub");
            }
        }
        finally
        {
            if (tmpScript is not null && File.Exists(tmpScript))
            {
                try { File.Delete(tmpScript); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    System.Diagnostics.Debug.WriteLine(ex.Message);
                }
            }
            await lockStream.DisposeAsync();
        }
    }

    private static async Task<HttpResponseMessage> SendWithValidatedRedirectsAsync(
        HttpClient http,
        Uri initialUri,
        bool acceptGitHubJson,
        string? ifNoneMatch,
        Func<string, Uri> validateNext,
        CancellationToken token)
    {
        var current = initialUri;
        for (var hop = 0; hop <= MaxRedirects; hop++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, current);
            if (acceptGitHubJson)
            {
                request.Headers.Accept.ParseAdd("application/vnd.github+json");
            }
            if (!string.IsNullOrWhiteSpace(ifNoneMatch))
            {
                request.Headers.TryAddWithoutValidation("If-None-Match", ifNoneMatch);
            }

            var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
            var status = (int)response.StatusCode;
            if (status is 301 or 302 or 303 or 307 or 308 && response.Headers.Location is { } location)
            {
                var nextUri = location.IsAbsoluteUri ? location : new Uri(current, location);
                response.Dispose();
                if (hop == MaxRedirects)
                {
                    throw new InvalidOperationException($"Too many redirects while requesting {initialUri}.");
                }

                current = validateNext(nextUri.AbsoluteUri);
                continue;
            }

            return response;
        }

        throw new InvalidOperationException($"Too many redirects while requesting {initialUri}.");
    }

    private static bool TryParseAbsoluteUrl(string url, out Uri uri)
    {
        uri = null!;
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var parsed))
        {
            return false;
        }

        if (!string.IsNullOrEmpty(parsed.UserInfo))
        {
            return false;
        }

        uri = parsed;
        return true;
    }

    private static bool IsLoopbackUri(Uri uri) =>
        uri.IsLoopback
        || string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase)
        || string.Equals(uri.Host, "127.0.0.1", StringComparison.Ordinal)
        || string.Equals(uri.Host, "::1", StringComparison.Ordinal);

    private static bool IsAllowedReleaseApiPath(string path)
    {
        if (HasDotSegment(path)) return false;
        return path.Equals("/repos/codebeltnet/csrun/releases/latest", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith("/repos/codebeltnet/csrun/releases/", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsAllowedGitHubDownloadPath(string path) =>
        !HasDotSegment(path)
        && path.StartsWith("/codebeltnet/csrun/releases/download/", StringComparison.OrdinalIgnoreCase);

    private static bool HasDotSegment(string path) =>
        path.Split('/', StringSplitOptions.RemoveEmptyEntries).Any(segment => segment is "." or "..");

    private static void WriteCacheMetadata(string metaPath, string tag, string sha256, string? etag, string? downloadUrl, DateTimeOffset fetchedUtc, UTF8Encoding utf8NoBom)
    {
        var payload = JsonSerializer.Serialize(new
        {
            tag,
            sha256 = sha256.ToUpperInvariant(),
            etag,
            downloadUrl,
            fetchedUtc = fetchedUtc.ToUniversalTime().ToString("O"),
        });
        PrivateCacheDirectory.WritePrivateTextAtomic(metaPath, payload, utf8NoBom);
    }

    private static async Task<CachedEngine?> ReadVerifiedCacheAsync(string scriptPath, string metaPath, CancellationToken token)
    {
        if (!await PrivateCacheDirectory.IsPrivatePathAsync(scriptPath, isDirectory: false, requirePrivateRead: true, token)
            || !await PrivateCacheDirectory.IsPrivatePathAsync(metaPath, isDirectory: false, requirePrivateRead: true, token))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(metaPath, token));
            var root = doc.RootElement;
            if (!root.TryGetProperty("sha256", out var shaProp)
                || !root.TryGetProperty("fetchedUtc", out var fetchedProp)
                || !root.TryGetProperty("tag", out var tagProp))
            {
                return null;
            }
            var expectedSha = shaProp.GetString() ?? string.Empty;
            if (!Regex.IsMatch(expectedSha, @"^[0-9A-Fa-f]{64}$", RegexOptions.None, TimeSpan.FromSeconds(2))) return null;
            var fetched = DateTimeOffset.Parse(fetchedProp.GetString()!, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
            var actualSha = SampleArtifacts.ComputeFileSha256(scriptPath);
            if (!string.Equals(actualSha, expectedSha, StringComparison.OrdinalIgnoreCase)) return null;
            return new CachedEngine(
                Path: scriptPath,
                Tag: tagProp.GetString() ?? string.Empty,
                Sha256: actualSha.ToUpperInvariant(),
                ETag: root.TryGetProperty("etag", out var etagProp) ? etagProp.GetString() : null,
                DownloadUrl: root.TryGetProperty("downloadUrl", out var urlProp) ? urlProp.GetString() : null,
                FetchedUtc: fetched);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }
}

internal sealed record ResolvedEngine(string Path, string Tag, string Sha256, string FetchedUtc, string Source);
internal sealed record CachedEngine(string Path, string Tag, string Sha256, string? ETag, string? DownloadUrl, DateTimeOffset FetchedUtc);
