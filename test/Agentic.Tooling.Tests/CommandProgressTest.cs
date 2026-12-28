using System.Text.Json;
using Agentic.Tooling.Diagnostics;
using Agentic.Tooling.Tests.Skills;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests;

/// <summary>
/// Whole-command observability for hosts that buffer stderr: <see cref="ProgressWriter"/> mirrors its events into an
/// atomic progress snapshot that is running while the command works and ends in exactly one truthful terminal state.
/// </summary>
public sealed class CommandProgressTest(ITestOutputHelper output) : Test(output)
{
    [Theory]
    [InlineData("succeeded")]
    [InlineData("failed")]
    [InlineData("cancelled")]
    public void ProgressWriter_ShouldMirrorEventsIntoOneTerminalSnapshot(string outcome)
    {
        using var temp = new TempDirectory();
        var path = temp.File("progress.json");
        using var stderr = new StringWriter();
        var progress = new ProgressWriter(stderr, "demo", quiet: false, heartbeats: true, TimeSpan.FromSeconds(10));
        progress.MirrorTo(new ProgressFile(path, "demo", progress.HeartbeatInterval, progress.Warning));

        progress.Start("scope");
        Assert.Equal("running", State(path, out var running));
        Assert.Equal(Environment.ProcessId, running.GetProperty("pid").GetInt32());
        Assert.Equal("scope", running.GetProperty("lastEvent").GetString());
        Assert.True(running.TryGetProperty("staleAfterUtc", out _));

        progress.Heartbeat("still working");
        Assert.Equal("running", State(path, out var refreshed));
        Assert.Equal("scope", refreshed.GetProperty("lastEvent").GetString());
        Assert.Equal("still working", refreshed.GetProperty("active")[0].GetProperty("name").GetString());

        using var cancellation = new CancellationTokenSource();
        switch (outcome)
        {
            case "succeeded":
                progress.Complete("done");
                break;
            case "failed":
                progress.Failed("broken");
                break;
            default:
                cancellation.Cancel();
                progress.EndIfUnfinished(cancellation.Token);
                break;
        }

        progress.EndIfUnfinished(CancellationToken.None);
        progress.Failed("a later failure must not replace the terminal state");

        Assert.Equal(outcome, State(path, out var terminal));
        Assert.False(terminal.TryGetProperty("staleAfterUtc", out _));
        Assert.Contains(outcome switch { "succeeded" => "[COMPLETE] demo | done", "failed" => "[FAILED] demo | broken", _ => "[CANCELLED] demo" }, stderr.ToString(), StringComparison.Ordinal);
        // The later failure adds no second, contradicting terminal line to stderr either.
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(stderr.ToString(), @"(?m)^\[(COMPLETE|FAILED|CANCELLED)\] demo "));
    }

    [Fact]
    public void Heartbeat_ShouldReportNothingOnceTheOperationHasEnded()
    {
        // A timer tick can already be on its way when the operation ends. No interval, so only the terminal state can suppress a line.
        using var stderr = new StringWriter();
        using var progress = new ProgressWriter(stderr, "demo", quiet: false, heartbeats: true, TimeSpan.Zero);
        progress.Heartbeat("still working");
        Assert.Contains("[HEARTBEAT] demo | still working", stderr.ToString(), StringComparison.Ordinal);

        progress.Complete("done");
        var ended = stderr.ToString();
        progress.Heartbeat("late tick");

        Assert.Equal(ended, stderr.ToString());
    }

    [Fact]
    public async Task ProgressWriter_ShouldRefreshTheSnapshotWhenStderrHeartbeatsAreOff()
    {
        using var temp = new TempDirectory();
        var path = temp.File("progress.json");
        using var stderr = new StringWriter();
        var progress = new ProgressWriter(stderr, "demo", quiet: true, heartbeats: false, TimeSpan.FromMilliseconds(50));
        progress.MirrorTo(new ProgressFile(path, "demo", progress.HeartbeatInterval, progress.Warning));
        progress.Start("scope");
        State(path, out var first);
        var firstUpdate = first.GetProperty("updatedUtc").GetString();

        using var stop = new CancellationTokenSource();
        var heartbeat = progress.HeartbeatUntilCancelledAsync(() => "quiet work", stop.Token);
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        string? update = firstUpdate;
        while (update == firstUpdate && DateTime.UtcNow < deadline)
        {
            await Task.Delay(25, TestContext.Current.CancellationToken);
            State(path, out var current);
            update = current.GetProperty("updatedUtc").GetString();
        }

        await stop.CancelAsync();
        await heartbeat;
        Assert.NotEqual(firstUpdate, update);
        Assert.DoesNotContain("[HEARTBEAT]", stderr.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Cli_ShouldKeepStdoutForTheResultAndRecordTheTerminalStateOfTheWholeCommand()
    {
        using var temp = new TempDirectory();
        Directory.CreateDirectory(temp.File("repo"));
        var tool = Path.Combine(AppContext.BaseDirectory, "agentic-tooling.dll");
        var token = TestContext.Current.CancellationToken;
        string[] Stage(string requirements, string progressFile) =>
            [tool, "eval-stage-prerequisites", "--repository-root", temp.File("repo"), "--run-root", temp.File("run"), "--candidate-name", "demo",
                "--requirements-json", requirements, "--progress-file", progressFile];

        var passed = await SkillScript.RunAsync("dotnet", Stage("{}", temp.File("passed.json")), temp.Path, null, token);
        var failed = await SkillScript.RunAsync("dotnet", Stage("""{"skills":["Bad Name"]}""", temp.File("failed.json")), temp.Path, null, token);
        File.WriteAllText(temp.File("foreign.json"), "keep");
        var refused = await SkillScript.RunAsync("dotnet", Stage("{}", temp.File("foreign.json")), temp.Path, null, token);

        Assert.Equal(0, passed.ExitCode);
        using (JsonDocument.Parse(passed.Stdout)) { }
        Assert.Contains("[START] eval-stage-prerequisites | demo", passed.Stderr, StringComparison.Ordinal);
        Assert.Contains("[COMPLETE] eval-stage-prerequisites", passed.Stderr, StringComparison.Ordinal);
        Assert.Equal("succeeded", State(temp.File("passed.json"), out _));
        Assert.NotEqual(0, failed.ExitCode);
        Assert.Contains("[FAILED] eval-stage-prerequisites", failed.Stderr, StringComparison.Ordinal);
        Assert.Equal("failed", State(temp.File("failed.json"), out _));
        Assert.NotEqual(0, refused.ExitCode);
        Assert.Equal("keep", File.ReadAllText(temp.File("foreign.json")));
    }

    [Theory]
    [InlineData("prepare-evals", "out/iteration-1/manifest.json")]
    [InlineData("prepare-evals", "repo/.bot/demo-workspace/progress.json")]
    [InlineData("eval-stage-prerequisites", "run/progress.json")]
    public async Task Cli_ShouldRefuseAProgressFileInsideTheCommandOutputBeforeWritingAnything(string command, string progressFile)
    {
        using var temp = new TempDirectory();
        Directory.CreateDirectory(temp.File("repo"));
        var tool = Path.Combine(AppContext.BaseDirectory, "agentic-tooling.dll");
        var progress = temp.File(progressFile);
        string[] arguments = command == "prepare-evals"
            ? [tool, command, "--repository-root", temp.File("repo"), "--skill", "demo", "--iteration", "1", "--force",
                .. progressFile.StartsWith("out/", StringComparison.Ordinal) ? ["--output-root", temp.File("out")] : Array.Empty<string>(),
                "--progress-file", progress]
            : [tool, command, "--repository-root", temp.File("repo"), "--run-root", temp.File("run"), "--candidate-name", "demo",
                "--requirements-json", "{}", "--progress-file", progress];

        var result = await SkillScript.RunAsync("dotnet", arguments, temp.Path, null, TestContext.Current.CancellationToken);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("overlaps the " + command + " output", result.Stderr, StringComparison.Ordinal);
        Assert.False(File.Exists(progress), "A progress snapshot was written inside the command output.");
        Assert.False(Directory.Exists(Path.GetDirectoryName(progress)), "The progress file created a directory inside the command output.");
    }

    // A read that meets the atomic replace can be refused or find no file for an instant, so readers retry (K7).
    private static string State(string path, out JsonElement root)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                using var document = JsonDocument.Parse(File.ReadAllText(path));
                root = document.RootElement.Clone();
                return root.GetProperty("state").GetString()!;
            }
            catch (Exception exception) when (attempt < 100 && exception is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(10);
            }
        }
    }
}
