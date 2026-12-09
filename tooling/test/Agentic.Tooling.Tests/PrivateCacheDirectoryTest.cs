using System.Runtime.Versioning;
using Agentic.Tooling.Execution;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests;

/// <summary>
/// Private cache checks that must hold while another process legitimately uses the cache, and for output the current
/// user has just built under a private root regardless of the umask the build ran with.
/// </summary>
public class PrivateCacheDirectoryTest : Test
{
    public PrivateCacheDirectoryTest(ITestOutputHelper output) : base(output)
    {
    }

    [Fact]
    public async Task IsPrivatePathAsync_ShouldAcceptAPrivateFileThatAnotherHolderLockedExclusively()
    {
        using var temp = new TempDirectory();
        var token = TestContext.Current.CancellationToken;
        var root = await PrivateCacheDirectory.EnsurePrivateDirectoryAsync(temp.File("cache"), "test cache", token);
        var lockPath = Path.Combine(root, "app.lock");
        PrivateCacheDirectory.WritePrivateTextAtomic(lockPath, string.Empty);
        Assert.True(await PrivateCacheDirectory.IsPrivatePathAsync(lockPath, isDirectory: false, requirePrivateRead: true, token));

        await using var holder = new FileStream(lockPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        Assert.True(await PrivateCacheDirectory.IsPrivatePathAsync(lockPath, isDirectory: false, requirePrivateRead: true, token), "A held build lock was reported as unsafe.");
    }

    [Fact]
    [UnsupportedOSPlatform("windows")]
    public async Task RestrictBuiltOutputWrites_ShouldMakeGroupWritableBuildOutputPassThePrivateTreeCheck()
    {
        Assert.SkipUnless(!OperatingSystem.IsWindows(), "Unix modes only.");
        using var temp = new TempDirectory();
        var token = TestContext.Current.CancellationToken;
        var root = await PrivateCacheDirectory.EnsurePrivateDirectoryAsync(temp.File("cache"), "test cache", token);
        const UnixFileMode umask0002Directory = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute;
        const UnixFileMode umask0002File = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.OtherRead;
        var output = Path.Combine(root, "app-key", "bin", "release");
        Directory.CreateDirectory(output);
        foreach (var directory in new[] { Path.Combine(root, "app-key"), Path.Combine(root, "app-key", "bin"), output })
        {
            File.SetUnixFileMode(directory, umask0002Directory);
        }

        var assembly = Path.Combine(output, "app.dll");
        await File.WriteAllTextAsync(assembly, "built", token);
        File.SetUnixFileMode(assembly, umask0002File);
        Assert.False(await PrivateCacheDirectory.IsPrivatePathTreeAsync(assembly, root, isDirectory: false, requirePrivateRead: false, token));

        PrivateCacheDirectory.RestrictBuiltOutputWrites(assembly, root);

        Assert.True(await PrivateCacheDirectory.IsPrivatePathTreeAsync(assembly, root, isDirectory: false, requirePrivateRead: false, token));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead, File.GetUnixFileMode(assembly));
    }

    [Fact]
    [UnsupportedOSPlatform("windows")]
    public async Task RestrictBuiltOutputWrites_ShouldNotFollowALinkOrLeaveTheVerifiedRoot()
    {
        Assert.SkipUnless(!OperatingSystem.IsWindows(), "Unix modes only.");
        using var temp = new TempDirectory();
        var token = TestContext.Current.CancellationToken;
        var root = await PrivateCacheDirectory.EnsurePrivateDirectoryAsync(temp.File("cache"), "test cache", token);
        const UnixFileMode shared = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupWrite | UnixFileMode.OtherWrite;
        var outside = temp.File("outside");
        Directory.CreateDirectory(outside);
        File.SetUnixFileMode(outside, shared);
        Directory.CreateSymbolicLink(Path.Combine(root, "linked"), outside);

        PrivateCacheDirectory.RestrictBuiltOutputWrites(Path.Combine(root, "linked", "app.dll"), root);
        PrivateCacheDirectory.RestrictBuiltOutputWrites(Path.Combine(outside, "app.dll"), root);

        Assert.Equal(shared, File.GetUnixFileMode(outside));
    }

    [Theory]
    [InlineData("read", false, true)]
    [InlineData("write", false, false)]
    public async Task IsPrivatePathAsync_ShouldRefuseAFileAnotherAccountCanReadOnlyWhenPrivateReadIsRequired(string grant, bool privateReadResult, bool writeOnlyResult)
    {
        using var temp = new TempDirectory();
        var token = TestContext.Current.CancellationToken;
        var root = await PrivateCacheDirectory.EnsurePrivateDirectoryAsync(temp.File("cache"), "test cache", token);
        var file = Path.Combine(root, "receipt.json");
        PrivateCacheDirectory.WritePrivateTextAtomic(file, "{}");
        Assert.True(await PrivateCacheDirectory.IsPrivatePathAsync(file, isDirectory: false, requirePrivateRead: true, token));

        if (OperatingSystem.IsWindows())
        {
            GrantUsers(file, grant == "read" ? System.Security.AccessControl.FileSystemRights.Read : System.Security.AccessControl.FileSystemRights.Write);
        }
        else
        {
            File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite | (grant == "read" ? UnixFileMode.OtherRead : UnixFileMode.OtherWrite));
        }

        Assert.Equal(privateReadResult, await PrivateCacheDirectory.IsPrivatePathAsync(file, isDirectory: false, requirePrivateRead: true, token));
        Assert.Equal(writeOnlyResult, await PrivateCacheDirectory.IsPrivatePathAsync(file, isDirectory: false, requirePrivateRead: false, token));

        [SupportedOSPlatform("windows")]
        static void GrantUsers(string path, System.Security.AccessControl.FileSystemRights rights)
        {
            var info = new FileInfo(path);
            var security = info.GetAccessControl();
            var users = new System.Security.Principal.SecurityIdentifier(System.Security.Principal.WellKnownSidType.BuiltinUsersSid, null);
            security.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(users, rights, System.Security.AccessControl.AccessControlType.Allow));
            info.SetAccessControl(security);
        }
    }
}
