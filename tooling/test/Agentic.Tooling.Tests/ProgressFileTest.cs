using System.Text.Json;
using Agentic.Tooling.Diagnostics;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests;

/// <summary>
/// A host that polls the progress file must never break the operation that writes it. On Windows, a reader that opens
/// the file without delete sharing (the .NET default) blocks the atomic replace; POSIX renames succeed regardless.
/// </summary>
public class ProgressFileTest : Test
{
    private static readonly ProgressCounts Counts = new(Total: 2, Completed: 1, Failed: 0, Active: 1, Pending: 0);

    public ProgressFileTest(ITestOutputHelper output) : base(output)
    {
    }

    [Fact]
    public async Task Running_ShouldPublishOnceABriefReaderLetsGo()
    {
        using var workspace = new TempDirectory();
        var progress = new ProgressFile(workspace.File("progress.json"), "test", TimeSpan.FromSeconds(1));
        Assert.True(progress.Running(Counts, [], "first"));

        var reader = new FileStream(progress.Path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var release = Task.Run(async () =>
        {
            await Task.Delay(100, CancellationToken.None);
            await reader.DisposeAsync();
        }, CancellationToken.None);

        Assert.True(progress.Running(Counts, [], "second"), "a reader holding the file briefly only delays the write");
        await release;
        Assert.Equal("second", LastEvent(progress.Path));
        Assert.Empty(Directory.GetFiles(workspace.Path, "*.tmp"));
    }

    [Fact]
    public void Running_ShouldKeepThePreviousSnapshotAndReportWhileAReaderHoldsTheFile()
    {
        using var workspace = new TempDirectory();
        var failures = new List<string>();
        var progress = new ProgressFile(workspace.File("progress.json"), "test", TimeSpan.FromSeconds(1), failures.Add);
        Assert.True(progress.Running(Counts, [], "first"));

        bool published;
        using (new FileStream(progress.Path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            published = progress.Running(Counts, [], "second");
        }

        TestOutput.WriteLines(failures);
        if (OperatingSystem.IsWindows())
        {
            Assert.False(published);
            var failure = Assert.Single(failures);
            Assert.Contains("kept its previous snapshot", failure, StringComparison.Ordinal);
            Assert.Equal("first", LastEvent(progress.Path));
        }
        else
        {
            Assert.True(published, "a POSIX rename replaces a file that a reader holds open");
            Assert.Empty(failures);
            Assert.Equal("second", LastEvent(progress.Path));
        }

        Assert.Empty(Directory.GetFiles(workspace.Path, "*.tmp"));
        Assert.True(progress.Running(Counts, [], "third"), "the next write succeeds once the reader is gone");
        Assert.Equal("third", LastEvent(progress.Path));
    }

    private static string? LastEvent(string path)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        return document.RootElement.GetProperty("lastEvent").GetString();
    }
}
