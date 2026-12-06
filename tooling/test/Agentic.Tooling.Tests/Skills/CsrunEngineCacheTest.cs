using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests.Skills;

/// <summary>
/// In-process tests of <c>skills/dotnet-csrun/scripts/EngineCache.cs</c> (<c>sample-tools.cs resolve-engine</c>) against a
/// loopback release server: single-fetch caching, TTL hits, ETag revalidation, rate-limit fallback, tamper and checksum
/// rejection, and the private cache directory checks. Each test owns its server and cache directory.
/// </summary>
public class CsrunEngineCacheTest : Test
{
    public CsrunEngineCacheTest(ITestOutputHelper output) : base(output)
    {
    }

    [Fact]
    public async Task FirstResolve_ShouldFetchVerifyAndThenServeTheCacheWithoutNetwork()
    {
        using var temp = new TempDirectory();
        await using var server = MockReleaseServer.ForEngine();
        var cache = temp.File("cache");

        var first = await ResolveAsync(server, cache);
        var second = await ResolveAsync(server, cache);

        Assert.Equal(("GitHub", "v0.2.1", Csrun.EngineSha256.ToUpperInvariant()), (first.Source, first.Tag, first.Sha256));
        Assert.Equal(Csrun.EnginePayload, File.ReadAllText(first.Path));
        Assert.Equal(("Cache", first.Path, first.Sha256), (second.Source, second.Path, second.Sha256));
        Assert.Equal((1, 1), (server.ApiCalls, server.DownloadCalls));
    }

    [Fact]
    public async Task ForceRefresh_ShouldRevalidateWithTheCachedEtagAndNotDownloadOn304()
    {
        using var temp = new TempDirectory();
        await using var server = MockReleaseServer.ForEngine();
        var cache = temp.File("cache");
        await ResolveAsync(server, cache);
        server.Mode = "304";

        var revalidated = await ResolveAsync(server, cache, forceRefresh: true);

        Assert.Equal("NotModified", revalidated.Source);
        Assert.Equal(server.Etag, server.LastIfNoneMatch);
        Assert.Equal((2, 1), (server.ApiCalls, server.DownloadCalls));
    }

    [Theory]
    [InlineData("403")]
    [InlineData("429")]
    public async Task RateLimit_ShouldFallBackToTheVerifiedCacheWithAWarning(string status)
    {
        using var temp = new TempDirectory();
        await using var server = MockReleaseServer.ForEngine();
        var cache = temp.File("cache");
        var first = await ResolveAsync(server, cache);
        server.Mode = status;
        var warnings = new List<string>();

        var fallback = await ResolveAsync(server, cache, forceRefresh: true, warnings: warnings);

        Assert.Equal(("StaleCacheFallback", first.Sha256), (fallback.Source, fallback.Sha256));
        Assert.Contains(warnings, warning => warning.Contains($"HTTP {status}", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RateLimit_ShouldFailClosedWithoutACachedEngine()
    {
        using var temp = new TempDirectory();
        await using var server = MockReleaseServer.ForEngine();
        server.Mode = "403";

        await Assert.ThrowsAsync<InvalidOperationException>(() => ResolveAsync(server, temp.File("empty-cache")));
    }

    [Fact]
    public async Task TamperedCachedEngine_ShouldBeFetchedAgainInsteadOfTrusted()
    {
        using var temp = new TempDirectory();
        await using var server = MockReleaseServer.ForEngine();
        var cache = temp.File("cache");
        var first = await ResolveAsync(server, cache);
        File.WriteAllText(first.Path, "# tampered", new UTF8Encoding(false));

        var repaired = await ResolveAsync(server, cache);

        Assert.Equal("GitHub", repaired.Source);
        Assert.Equal(2, server.DownloadCalls);
        Assert.Equal(Csrun.EnginePayload, File.ReadAllText(first.Path));
    }

    [Fact]
    public async Task ChecksumMismatch_ShouldFailWithoutLeavingAnEngineBehind()
    {
        using var temp = new TempDirectory();
        await using var server = MockReleaseServer.ForEngine();
        server.Digest = "sha256:" + new string('0', 64);
        var cache = temp.File("bad-digest");

        await Assert.ThrowsAsync<InvalidOperationException>(() => ResolveAsync(server, cache));

        Assert.False(File.Exists(Path.Combine(cache, "csrun.ps1")));
    }

    [Fact]
    public async Task LinkedCacheDirectory_ShouldBeRejected()
    {
        using var temp = new TempDirectory();
        await using var server = MockReleaseServer.ForEngine();
        var cache = temp.File("cache");
        await ResolveAsync(server, cache);
        var linked = temp.File("linked-cache");
        await CreateDirectoryLinkAsync(linked, cache);

        await Assert.ThrowsAsync<InvalidOperationException>(() => ResolveAsync(server, linked));
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public async Task NewWindowsCacheDirectory_ShouldDisableAclInheritance()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows ACLs only.");
        using var temp = new TempDirectory();
        await using var server = MockReleaseServer.ForEngine();
        var cache = temp.File("cache");

        await ResolveAsync(server, cache);

        Assert.True(ProtectedAcl(cache));
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public async Task WindowsCacheDirectoryInheritingUsersWriteAccess_ShouldBeRejected()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows ACLs only.");
        using var temp = new TempDirectory();
        await using var server = MockReleaseServer.ForEngine();
        var parent = temp.File("shared-parent");
        var cache = Path.Combine(parent, "inherited-cache");
        Directory.CreateDirectory(cache);
        GrantUsersInheritedModify(parent);

        await Assert.ThrowsAsync<InvalidOperationException>(() => ResolveAsync(server, cache));
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public async Task CachedEngineWritableByUsers_ShouldNotBeTrustedOnACacheHit()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows ACLs only.");
        using var temp = new TempDirectory();
        await using var server = MockReleaseServer.ForEngine();
        var cache = temp.File("file-acl-cache");
        var first = await ResolveAsync(server, cache);
        GrantUsersWrite(first.Path);

        var second = await ResolveAsync(server, cache);

        Assert.Equal("GitHub", second.Source);
        Assert.Equal(2, server.ApiCalls);
    }

    [Theory]
    [InlineData("http://api.github.com/repos/codebeltnet/csrun/releases/latest")]
    [InlineData("https://attacker.example/repos/codebeltnet/csrun/releases/latest")]
    [InlineData("https://api.github.com/repos/attacker/csrun/releases/latest")]
    [InlineData("https://api.github.com:8443/repos/codebeltnet/csrun/releases/latest")]
    [InlineData("https://user:pass@api.github.com/repos/codebeltnet/csrun/releases/latest")]
    [InlineData("https://api.github.com/repos/codebeltnet/csrun/releases/../../attacker")]
    [InlineData("file:///etc/passwd")]
    public async Task UntrustedReleaseApiUrl_ShouldBeRejectedBeforeTouchingNetwork(string releaseApiUrl)
    {
        using var temp = new TempDirectory();
        var cache = temp.File("rejected-api-cache");

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            EngineCache.ResolveAsync(
                cache,
                maxAgeMinutes: 60,
                forceRefresh: true,
                releaseApiUrl,
                TimeSpan.FromSeconds(5),
                phase: static _ => { },
                warning: static _ => { },
                TestContext.Current.CancellationToken));
    }

    [Fact]
    public void OfficialGitHubUrls_ShouldPassValidationAndUntrustedDownloadUrlsShouldFail()
    {
        var (apiUri, isLoopback) = EngineCache.ValidateReleaseApiUrl(EngineCache.OfficialReleaseApiUrl);
        Assert.False(isLoopback);
        Assert.Equal("api.github.com", apiUri.Host);

        Assert.Equal("github.com", EngineCache.ValidateDownloadUrl("https://github.com/codebeltnet/csrun/releases/download/v1.0.0/csrun.ps1", releaseApiWasLoopback: false).Host);
        Assert.Equal("objects.githubusercontent.com", EngineCache.ValidateDownloadUrl("https://objects.githubusercontent.com/github-production-release-asset-123/csrun.ps1", releaseApiWasLoopback: false).Host);
        Assert.Equal("release-assets.githubusercontent.com", EngineCache.ValidateDownloadUrl("https://release-assets.githubusercontent.com/asset/csrun.ps1", releaseApiWasLoopback: false).Host);

        Assert.Throws<InvalidOperationException>(() => EngineCache.ValidateDownloadUrl("http://github.com/codebeltnet/csrun/releases/download/v1.0.0/csrun.ps1", releaseApiWasLoopback: false));
        Assert.Throws<InvalidOperationException>(() => EngineCache.ValidateDownloadUrl("https://github.com/attacker/csrun/releases/download/v1.0.0/csrun.ps1", releaseApiWasLoopback: false));
        Assert.Throws<InvalidOperationException>(() => EngineCache.ValidateDownloadUrl("https://attacker.example/csrun.ps1", releaseApiWasLoopback: false));
    }

    [Fact]
    public async Task UntrustedAssetDownloadUrlInReleaseMetadata_ShouldBeRejected()
    {
        using var temp = new TempDirectory();
        await using var server = MockReleaseServer.ForEngine();
        server.DownloadUrlOverride = "https://attacker.example/csrun.ps1";
        var cache = temp.File("bad-download-url");

        await Assert.ThrowsAsync<InvalidOperationException>(() => ResolveAsync(server, cache));
        Assert.Equal(0, server.DownloadCalls);
        Assert.False(File.Exists(Path.Combine(cache, "csrun.ps1")));
    }

    [Fact]
    public async Task DownloadRedirectToUntrustedHost_ShouldBeRejected()
    {
        using var temp = new TempDirectory();
        await using var server = MockReleaseServer.ForEngine();
        server.DownloadRedirectLocation = "https://attacker.example/csrun.ps1";
        var cache = temp.File("bad-redirect");

        await Assert.ThrowsAsync<InvalidOperationException>(() => ResolveAsync(server, cache));
        Assert.Equal(1, server.DownloadCalls);
        Assert.False(File.Exists(Path.Combine(cache, "csrun.ps1")));
    }

    private static Task<ResolvedEngine> ResolveAsync(MockReleaseServer server, string cache, bool forceRefresh = false, List<string>? warnings = null) =>
        EngineCache.ResolveAsync(
            cache,
            maxAgeMinutes: 60,
            forceRefresh,
            server.ReleaseUrl,
            TimeSpan.FromSeconds(30),
            phase: static _ => { },
            warning: message => warnings?.Add(message),
            TestContext.Current.CancellationToken);

    private static async Task CreateDirectoryLinkAsync(string link, string target)
    {
        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateSymbolicLink(link, target);
            return;
        }

        // A junction needs no symlink privilege, but .NET has no API that creates one.
        var result = await SkillScript.RunAsync(
            "pwsh",
            ["-NoProfile", "-NonInteractive", "-Command", "New-Item -ItemType Junction -Path $env:CSRUN_LINK_PATH -Target $env:CSRUN_LINK_TARGET | Out-Null"],
            Path.GetDirectoryName(link)!,
            new Dictionary<string, string> { ["CSRUN_LINK_PATH"] = link, ["CSRUN_LINK_TARGET"] = target },
            TestContext.Current.CancellationToken);
        Assert.True(result.ExitCode == 0 && (File.GetAttributes(link) & FileAttributes.ReparsePoint) != 0, $"Junction creation failed: {result.Stdout} {result.Stderr}");
    }

    [SupportedOSPlatform("windows")]
    private static bool ProtectedAcl(string directory) => new DirectoryInfo(directory).GetAccessControl().AreAccessRulesProtected;

    [SupportedOSPlatform("windows")]
    private static void GrantUsersInheritedModify(string directory)
    {
        var info = new DirectoryInfo(directory);
        var acl = info.GetAccessControl(AccessControlSections.Access);
        acl.AddAccessRule(new FileSystemAccessRule(UsersSid(), FileSystemRights.Modify, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        info.SetAccessControl(acl);
    }

    [SupportedOSPlatform("windows")]
    private static void GrantUsersWrite(string file)
    {
        var info = new FileInfo(file);
        var acl = info.GetAccessControl(AccessControlSections.Access);
        acl.AddAccessRule(new FileSystemAccessRule(UsersSid(), FileSystemRights.Write, AccessControlType.Allow));
        info.SetAccessControl(acl);
    }

    [SupportedOSPlatform("windows")]
    private static SecurityIdentifier UsersSid() => new(WellKnownSidType.BuiltinUsersSid, null);
}
