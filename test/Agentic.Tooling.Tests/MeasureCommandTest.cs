using System.Text.Json;
using Agentic.Tooling.Measurement;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests;

[Trait("Category", "Integration")]
public class MeasureCommandTest : Test
{
    public MeasureCommandTest(ITestOutputHelper output) : base(output)
    {
    }

    [Fact]
    public async Task RunAsync_ShouldEmitProgressFileAndRefuseReusingExistingSessionDirectory()
    {
        using var workspace = new TempDirectory();
        var workloadsPath = WriteWorkloads(workspace, FakeProcess.Workload("fast", "--stdout", "ok"));
        var outDir = workspace.File("session");
        var progressPath = Path.Combine(outDir, "progress.json");

        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var options = new MeasureOptions
        {
            WorkloadsPath = workloadsPath,
            RepositoryRoot = workspace.Path,
            OutputDirectory = outDir,
            Runs = 1,
            HeartbeatSeconds = 1,
        };

        var exitCode = await MeasureCommand.RunAsync(options, stdout, stderr, TestContext.Current.CancellationToken);

        TestOutput.WriteLine(stderr.ToString());
        Assert.Equal(0, exitCode);
        Assert.StartsWith("[START] measure | 1 workload(s) x 1 run(s)", stderr.ToString(), StringComparison.Ordinal);
        Assert.Contains("[COMPLETE] measure | 1/1 runs measured", stderr.ToString(), StringComparison.Ordinal);
        var runsPath = stdout.ToString().Trim();
        Assert.Equal(Path.Combine(outDir, "runs.jsonl"), runsPath);
        var initialRuns = await File.ReadAllTextAsync(runsPath, TestContext.Current.CancellationToken);
        var initialEnv = await File.ReadAllTextAsync(Path.Combine(outDir, "environment.json"), TestContext.Current.CancellationToken);

        using (var progress = JsonDocument.Parse(await File.ReadAllTextAsync(progressPath, TestContext.Current.CancellationToken)))
        {
            Assert.Equal("codebeltnet/agentic/progress/1", progress.RootElement.GetProperty("schema").GetString());
            Assert.Equal("measure", progress.RootElement.GetProperty("operation").GetString());
            Assert.Equal("succeeded", progress.RootElement.GetProperty("state").GetString());
            Assert.False(progress.RootElement.TryGetProperty("staleAfterUtc", out _));
        }

        // Reusing --out must fail before appending to runs.jsonl or overwriting environment.json.
        var secondStdout = new StringWriter();
        var secondStderr = new StringWriter();
        var secondExit = await MeasureCommand.RunAsync(options, secondStdout, secondStderr, TestContext.Current.CancellationToken);

        Assert.Equal(2, secondExit);
        Assert.Equal(string.Empty, secondStdout.ToString());
        Assert.Contains("already contains a measurement session", secondStderr.ToString(), StringComparison.Ordinal);
        Assert.Equal(initialRuns, await File.ReadAllTextAsync(runsPath, TestContext.Current.CancellationToken));
        Assert.Equal(initialEnv, await File.ReadAllTextAsync(Path.Combine(outDir, "environment.json"), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task RunAsync_ShouldRecordCancelledTerminalProgressWhenInterrupted()
    {
        using var workspace = new TempDirectory();
        var workloadsPath = WriteWorkloads(workspace, FakeProcess.Workload("slow", "--sleep", "30000"));
        var outDir = workspace.File("cancelled-session");
        var progressPath = Path.Combine(outDir, "progress.json");
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cancellation.CancelAfter(TimeSpan.FromSeconds(2));

        var options = new MeasureOptions
        {
            WorkloadsPath = workloadsPath,
            RepositoryRoot = workspace.Path,
            OutputDirectory = outDir,
            Runs = 1,
            HeartbeatSeconds = 1,
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => MeasureCommand.RunAsync(options, stdout, stderr, cancellation.Token));

        Assert.StartsWith("[START] measure |", stderr.ToString(), StringComparison.Ordinal);
        using var progress = JsonDocument.Parse(await File.ReadAllTextAsync(progressPath, TestContext.Current.CancellationToken));
        Assert.Equal("cancelled", progress.RootElement.GetProperty("state").GetString());
        Assert.False(progress.RootElement.TryGetProperty("staleAfterUtc", out _));
    }

    [Fact]
    public async Task RunAsync_ShouldRejectProgressFileOverlappingMeasurementArtifacts()
    {
        using var workspace = new TempDirectory();
        var workloadsPath = WriteWorkloads(workspace, FakeProcess.Workload("fast", "--stdout", "ok"));
        var originalWorkloads = await File.ReadAllTextAsync(workloadsPath, TestContext.Current.CancellationToken);
        var outDir = workspace.File("overlap-session");

        var overlappingPaths = new[]
        {
            workloadsPath,
            Path.Combine(outDir, "runs.jsonl"),
            Path.Combine(outDir, "sub", "..", "runs.jsonl"),
            Path.Combine(outDir, "environment.json"),
            Path.Combine(outDir, "logs"),
            Path.Combine(outDir, "logs", "fast.1.log"),
            outDir,
        };

        foreach (var progressPath in overlappingPaths)
        {
            var stdout = new StringWriter();
            var stderr = new StringWriter();
            var options = new MeasureOptions
            {
                WorkloadsPath = workloadsPath,
                RepositoryRoot = workspace.Path,
                OutputDirectory = outDir,
                ProgressFile = progressPath,
                Runs = 1,
                HeartbeatSeconds = 1,
            };

            var exitCode = await MeasureCommand.RunAsync(options, stdout, stderr, TestContext.Current.CancellationToken);

            Assert.Equal(2, exitCode);
            Assert.Equal(string.Empty, stdout.ToString());
            Assert.Contains("overlaps", stderr.ToString(), StringComparison.Ordinal);
            Assert.False(Directory.Exists(outDir));
        }

        Assert.Equal(originalWorkloads, await File.ReadAllTextAsync(workloadsPath, TestContext.Current.CancellationToken));
    }

    private static string WriteWorkloads(TempDirectory workspace, params Workload[] workloads)
    {
        var path = workspace.File("workloads.json");
        var payload = new
        {
            schema = WorkloadSet.SchemaId,
            workloads = workloads.Select(w => new
            {
                name = w.Name,
                audience = w.Audience,
                command = w.Command,
                timeoutSeconds = w.TimeoutSeconds,
            }),
        };
        File.WriteAllText(path, JsonSerializer.Serialize(payload, MeasurementJson.Indented));
        return path;
    }
}
