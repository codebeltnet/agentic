using System.Globalization;
using System.Net;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

// Verified local csrun engine resolution: private cache directory checks, TTL, ETag revalidation, rate-limit fallback and
// SHA-256 verification. sample-tools.cs reports the phases and warnings; repository tests call it in-process.
internal static class EngineCache
{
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

        if (!Path.IsPathFullyQualified(cacheDirectory))
        {
            throw new InvalidOperationException($"csrun engine cache directory must be an absolute path: {cacheDirectory}");
        }
        cacheDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(cacheDirectory));

        phase("verifying private cache directory");
        await EnsureAndValidatePrivateCacheDirectoryAsync(cacheDirectory, token);

        var scriptPath = Path.Combine(cacheDirectory, "csrun.ps1");
        var metaPath = Path.Combine(cacheDirectory, "engine.json");
        var lockPath = Path.Combine(cacheDirectory, "engine.lock");
        var utf8NoBom = new UTF8Encoding(false);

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
            SetPrivateFilePermissions(lockPath);
            var now = DateTimeOffset.UtcNow;
            var cached = await ReadVerifiedCacheAsync(scriptPath, metaPath, token);
            if (cached is not null && !forceRefresh && maxAgeMinutes > 0 && (now - cached.FetchedUtc).TotalMinutes < maxAgeMinutes)
            {
                return new ResolvedEngine(cached.Path, cached.Tag, cached.Sha256, cached.FetchedUtc.ToUniversalTime().ToString("O"), "Cache");
            }

            using var handler = new SocketsHttpHandler { AutomaticDecompression = DecompressionMethods.All };
            using var http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("codebeltnet-agentic-csrun/1.0");

            phase("checking csrun release metadata");
            using var request = new HttpRequestMessage(HttpMethod.Get, releaseApiUrl);
            request.Headers.Accept.ParseAdd("application/vnd.github+json");
            if (cached is not null && !string.IsNullOrWhiteSpace(cached.ETag))
            {
                request.Headers.TryAddWithoutValidation("If-None-Match", cached.ETag);
            }

            using var linked = CancellationTokenSource.CreateLinkedTokenSource(token);
            linked.CancelAfter(timeout);
            HttpResponseMessage response;
            try
            {
                response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linked.Token);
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
                    WriteCacheMetadata(cacheDirectory, metaPath, cached.Tag, cached.Sha256, effectiveEtag, cached.DownloadUrl, now, utf8NoBom);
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
                    || !Regex.IsMatch(digestProp.GetString() ?? string.Empty, @"^sha256:[0-9a-f]{64}$"))
                {
                    throw new InvalidOperationException($"csrun release {tagName} must publish one csrun.ps1 asset with a SHA-256 digest.");
                }

                var asset = matchingAssets[0];
                var digest = digestProp.GetString()!;
                var expectedSha = digest[7..].ToUpperInvariant();
                var downloadUrl = asset.GetProperty("browser_download_url").GetString() ?? string.Empty;

                if (cached is null || !string.Equals(cached.Sha256, expectedSha, StringComparison.OrdinalIgnoreCase))
                {
                    phase($"downloading csrun.ps1 ({tagName})");
                    tmpScript = Path.Combine(cacheDirectory, $"csrun-{Guid.NewGuid():N}.tmp");
                    using var dlCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                    dlCts.CancelAfter(timeout);
                    using var dlResponse = await http.GetAsync(downloadUrl, HttpCompletionOption.ResponseHeadersRead, dlCts.Token);
                    dlResponse.EnsureSuccessStatusCode();
                    var payload = await dlResponse.Content.ReadAsByteArrayAsync(dlCts.Token);
                    await File.WriteAllBytesAsync(tmpScript, payload, dlCts.Token);
                    var actualHash = SampleArtifacts.ComputeFileSha256(tmpScript);
                    if (!string.Equals($"sha256:{actualHash.ToLowerInvariant()}", digest, StringComparison.Ordinal))
                    {
                        throw new InvalidOperationException($"csrun asset checksum mismatch: {actualHash}");
                    }
                    SetPrivateFilePermissions(tmpScript);
                    File.Move(tmpScript, scriptPath, overwrite: true);
                    tmpScript = null;
                }

                WriteCacheMetadata(cacheDirectory, metaPath, tagName, expectedSha, responseEtag, downloadUrl, now, utf8NoBom);
                return new ResolvedEngine(scriptPath, tagName, expectedSha, now.ToString("O"), "GitHub");
            }
        }
        finally
        {
            if (tmpScript is not null && File.Exists(tmpScript))
            {
                try { File.Delete(tmpScript); } catch { }
            }
            lockStream.Dispose();
        }
    }

    private static void WriteCacheMetadata(string cacheDirectory, string metaPath, string tag, string sha256, string? etag, string? downloadUrl, DateTimeOffset fetchedUtc, UTF8Encoding utf8NoBom)
    {
        var tmpMeta = Path.Combine(cacheDirectory, $"engine-{Guid.NewGuid():N}.tmp");
        try
        {
            var payload = JsonSerializer.Serialize(new
            {
                tag,
                sha256 = sha256.ToUpperInvariant(),
                etag,
                downloadUrl,
                fetchedUtc = fetchedUtc.ToUniversalTime().ToString("O"),
            });
            File.WriteAllText(tmpMeta, payload, utf8NoBom);
            SetPrivateFilePermissions(tmpMeta);
            File.Move(tmpMeta, metaPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tmpMeta))
            {
                try { File.Delete(tmpMeta); } catch { }
            }
        }
    }

    private static async Task<CachedEngine?> ReadVerifiedCacheAsync(string scriptPath, string metaPath, CancellationToken token)
    {
        if (!await TestPrivateCachePathAsync(scriptPath, isDirectory: false, token) || !await TestPrivateCachePathAsync(metaPath, isDirectory: false, token)) return null;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(metaPath));
            var root = doc.RootElement;
            if (!root.TryGetProperty("sha256", out var shaProp)
                || !root.TryGetProperty("fetchedUtc", out var fetchedProp)
                || !root.TryGetProperty("tag", out var tagProp))
            {
                return null;
            }
            var expectedSha = shaProp.GetString() ?? string.Empty;
            if (!Regex.IsMatch(expectedSha, @"^[0-9A-Fa-f]{64}$")) return null;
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

    private static async Task EnsureAndValidatePrivateCacheDirectoryAsync(string cacheDirectory, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!Directory.Exists(cacheDirectory) && !File.Exists(cacheDirectory))
        {
            if (OperatingSystem.IsWindows())
            {
                CreatePrivateWindowsDirectory(cacheDirectory);
            }
            else
            {
                Directory.CreateDirectory(cacheDirectory);
                File.SetUnixFileMode(cacheDirectory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
        }

        if (!await TestPrivateCachePathAsync(cacheDirectory, isDirectory: true, token))
        {
            throw new InvalidOperationException($"csrun engine cache directory failed ownership, ACL, or symlink checks: {cacheDirectory}");
        }
    }

    private static void SetPrivateFilePermissions(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            SetPrivateWindowsFileAcl(path);
        }
        else
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    private static async Task<bool> TestPrivateCachePathAsync(string path, bool isDirectory, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        FileSystemInfo info = isDirectory ? new DirectoryInfo(path) : new FileInfo(path);
        if (!info.Exists) return false;
        if ((info.Attributes & FileAttributes.Directory) != 0 != isDirectory) return false;
        if ((info.Attributes & FileAttributes.ReparsePoint) != 0 || info.LinkTarget is not null) return false;

        if (OperatingSystem.IsWindows())
        {
            try { return TestPrivateWindowsAcl(path, isDirectory); }
            catch { return false; }
        }

        return await TestPrivateUnixPathAsync(path, isDirectory, token);
    }

    [SupportedOSPlatform("windows")]
    private static HashSet<string> GetWindowsTrustedSids(out string currentOwner)
    {
        currentOwner = WindowsIdentity.GetCurrent().User?.Value
            ?? throw new InvalidOperationException("Current Windows user SID is unavailable.");
        return new HashSet<string>(
        [
            currentOwner,
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null).Value,
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null).Value,
        ], StringComparer.OrdinalIgnoreCase);
    }

    [SupportedOSPlatform("windows")]
    private static void CreatePrivateWindowsDirectory(string cacheDirectory)
    {
        var parent = Path.GetDirectoryName(cacheDirectory);
        if (!string.IsNullOrWhiteSpace(parent) && !Directory.Exists(parent))
        {
            Directory.CreateDirectory(parent);
        }
        var trusted = GetWindowsTrustedSids(out _);
        var ds = new DirectorySecurity();
        ds.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        const InheritanceFlags inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        foreach (var sidValue in trusted)
        {
            ds.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(sidValue), FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
        }
        FileSystemAclExtensions.CreateDirectory(ds, cacheDirectory);
    }

    [SupportedOSPlatform("windows")]
    private static void SetPrivateWindowsFileAcl(string path)
    {
        var trusted = GetWindowsTrustedSids(out _);
        var fs = new FileSecurity();
        fs.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        foreach (var sidValue in trusted)
        {
            fs.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(sidValue), FileSystemRights.FullControl, AccessControlType.Allow));
        }
        new FileInfo(path).SetAccessControl(fs);
    }

    [SupportedOSPlatform("windows")]
    private static bool TestPrivateWindowsAcl(string path, bool isDirectory)
    {
        var trusted = GetWindowsTrustedSids(out var currentOwner);
        const long writeMask =
            (long)(FileSystemRights.WriteData |
                   FileSystemRights.AppendData |
                   FileSystemRights.WriteExtendedAttributes |
                   FileSystemRights.DeleteSubdirectoriesAndFiles |
                   FileSystemRights.WriteAttributes |
                   FileSystemRights.Delete |
                   FileSystemRights.ChangePermissions |
                   FileSystemRights.TakeOwnership)
            | 0x10000000L | 0x40000000L;

        FileSystemSecurity acl = isDirectory
            ? new DirectoryInfo(path).GetAccessControl()
            : new FileInfo(path).GetAccessControl();
        var owner = acl.GetOwner(typeof(SecurityIdentifier))?.Value;
        if (!string.Equals(owner, currentOwner, StringComparison.OrdinalIgnoreCase)) return false;

        foreach (FileSystemAccessRule rule in acl.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier)))
        {
            if (rule.AccessControlType != AccessControlType.Allow) continue;
            var sid = rule.IdentityReference.Value;
            if (trusted.Contains(sid)) continue;
            if (string.Equals(sid, "S-1-3-0", StringComparison.OrdinalIgnoreCase) && (rule.PropagationFlags & PropagationFlags.InheritOnly) != 0) continue;
            if (((long)rule.FileSystemRights & writeMask) != 0) return false;
        }
        return true;
    }

    private static async Task<bool> TestPrivateUnixPathAsync(string path, bool isDirectory, CancellationToken token)
    {
        var uid = await RunProbeAsync("id", ["-u"], token);
        if (string.IsNullOrWhiteSpace(uid)) return false;
        string[] statArgs = OperatingSystem.IsMacOS() ? ["-f", "%u %l %p", path] : ["-c", "%u %h %f", "--", path];
        var meta = await RunProbeAsync("stat", statArgs, token);
        if (meta is null) return false;
        var match = Regex.Match(meta, @"\A(\d+) (\d+) ([0-9a-fA-F]+)\z");
        if (!match.Success) return false;
        var owner = match.Groups[1].Value;
        var links = int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
        var mode = Convert.ToInt32(match.Groups[3].Value, OperatingSystem.IsMacOS() ? 8 : 16);
        return string.Equals(owner, uid, StringComparison.Ordinal)
            && (mode & 63) == 0
            && (isDirectory || ((mode & 0xF000) == 0x8000 && links == 1));

        static async Task<string?> RunProbeAsync(string exe, string[] args, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(token);
            probeCts.CancelAfter(TimeSpan.FromSeconds(5));
            try
            {
                var startInfo = Git.CreateStartInfo(exe, Path.GetTempPath(), args);
                var result = await Git.RunProcessAsync(startInfo, probeCts.Token);
                return result.Code == 0 ? result.Output.Trim() : null;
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

}

internal sealed record ResolvedEngine(string Path, string Tag, string Sha256, string FetchedUtc, string Source);
internal sealed record CachedEngine(string Path, string Tag, string Sha256, string? ETag, string? DownloadUrl, DateTimeOffset FetchedUtc);
