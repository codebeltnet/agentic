using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Docfx.Tests;

public sealed class AtomicFileTest(ITestOutputHelper output) : Test(output)
{
    [Fact]
    public void WriteAllText_ShouldReplaceTheFileOrKeepItAndLeaveNoTemporaryFile()
    {
        using var temp = new TempDirectory();
        var path = Path.Combine(temp.Path, "nested", "ledger.json");

        AtomicFile.WriteAllText(path, "first", pending => Assert.NotEqual(path, pending));
        Assert.Equal("first", File.ReadAllText(path));

        Assert.Throws<IOException>(() => AtomicFile.WriteAllText(path, "second", _ => throw new IOException("permissions could not be restricted")));
        Assert.Equal("first", File.ReadAllText(path));
        Assert.Equal([path], Directory.GetFiles(Path.GetDirectoryName(path)!));
    }
}
