using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Agentic.Tooling.Execution;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Docfx.Tests;

/// <summary>
/// Cached verification evidence is reused only when no other account could have planted or altered it: the full
/// private check applies, not only the owner.
/// </summary>
public sealed class RunActionEvidenceCacheTest(ITestOutputHelper output) : Test(output)
{
    private readonly TempDirectory _temp = new();

    [Fact]
    public async Task IsPrivateFile_ShouldTrustOnlyAPrivateFileInsideTheEvidenceDirectory()
    {
        var token = TestContext.Current.CancellationToken;
        var directory = await PrivateCacheDirectory.EnsurePrivateDirectoryAsync(_temp.Combine("evidence"), "evidence", token);
        var receipt = Path.Combine(directory, "receipt.json");
        PrivateCacheDirectory.WritePrivateTextAtomic(receipt, "{}");
        var outside = _temp.Combine("outside.json");
        PrivateCacheDirectory.WritePrivateTextAtomic(outside, "{}");

        Assert.True(RunActionEvidenceCache.IsPrivateFile(receipt, directory));
        Assert.False(RunActionEvidenceCache.IsPrivateFile(outside, directory), "a file outside the evidence directory was trusted");
        Assert.False(RunActionEvidenceCache.IsPrivateFile(Path.Combine(directory, "missing.json"), directory));
    }

    [Fact]
    public async Task IsPrivateFile_ShouldRefuseEvidenceThatAnotherAccountCanWrite()
    {
        var token = TestContext.Current.CancellationToken;
        var directory = await PrivateCacheDirectory.EnsurePrivateDirectoryAsync(_temp.Combine("evidence"), "evidence", token);
        var receipt = Path.Combine(directory, "receipt.json");
        PrivateCacheDirectory.WritePrivateTextAtomic(receipt, "{}");

        // The owner is still the current user; only the ACL or mode lets another account write the file.
        if (OperatingSystem.IsWindows())
        {
            GrantUsersWrite(receipt);
        }
        else
        {
            File.SetUnixFileMode(receipt, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.OtherWrite);
        }

        Assert.False(RunActionEvidenceCache.IsPrivateFile(receipt, directory), "evidence writable by another account was trusted");
    }

    [SupportedOSPlatform("windows")]
    private static void GrantUsersWrite(string path)
    {
        var info = new FileInfo(path);
        var security = info.GetAccessControl();
        security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null), FileSystemRights.Write, AccessControlType.Allow));
        info.SetAccessControl(security);
    }

    protected override void OnDisposeManagedResources()
    {
        _temp.Dispose();
        base.OnDisposeManagedResources();
    }
}
