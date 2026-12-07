using Agentic.Tooling.Execution;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests;

/// <summary>
/// Private cache checks that must hold while another process legitimately uses the cache.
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
}
