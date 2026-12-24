using System.Text.Json.Nodes;
using Agentic.Evals;
using Agentic.Tooling.Diagnostics;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests.Evals;

[Trait("Category", "Integration")]
public sealed class RunnerOwnedFanoutTest(ITestOutputHelper output) : Test(output)
{
    [Theory]
    [InlineData(true, "cancelled")]
    [InlineData(false, "failed")]
    public async Task RunAsync_ShouldFinishTheSnapshotWhenPhaseOneDoesNotStart(bool cancel, string expectedState)
    {
        using var iteration = new TempDirectory();
        File.WriteAllText(iteration.File("manifest.json"), "{}");
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        if (cancel)
        {
            cancellation.Cancel();
        }

        var (summary, exitCode) = await RunnerOwnedFanout.RunAsync(iteration.Path, cancellation.Token);

        Assert.Equal(2, exitCode);
        Assert.False(summary["execution_started"]!.GetValue<bool>());
        var snapshot = JsonNode.Parse(File.ReadAllText(summary["progress_snapshot"]!.GetValue<string>()))!.AsObject();
        Assert.Equal(ProgressFile.Schema, snapshot["schema"]!.GetValue<string>());
        Assert.Equal(Environment.ProcessId, snapshot["pid"]!.GetValue<int>());
        Assert.True(Guid.TryParseExact(snapshot["operationId"]!.GetValue<string>(), "N", out _));
        Assert.Equal(expectedState, snapshot["state"]!.GetValue<string>());
        Assert.False(snapshot.ContainsKey("staleAfterUtc"));
        Assert.Contains("exit 2", snapshot["outcome"]!["detail"]!.GetValue<string>(), StringComparison.Ordinal);
    }
}
