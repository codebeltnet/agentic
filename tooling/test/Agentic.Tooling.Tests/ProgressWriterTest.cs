using System.Text.Json;
using System.Text.RegularExpressions;
using Agentic.Tooling.Diagnostics;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests;

/// <summary>
/// <see cref="ProgressWriter"/> is the one progress reporter of every first-party tool, vendored into each skill. These
/// cases cover what the skills rely on: counted work, heartbeats that only fill silence, one terminal state, and the
/// shared <c>--progress-file</c> replacement rule.
/// </summary>
public sealed class ProgressWriterTest(ITestOutputHelper output) : Test(output)
{
    [Fact]
    public void Count_ShouldThrottleLinesButAlwaysReportTheLastAndCarryCountsIntoTheSnapshot()
    {
        using var temp = new TempDirectory();
        var path = temp.File("progress.json");
        using var stderr = new StringWriter();
        using var progress = ProgressWriter.Begin("tool run", "repo", path, "skill:run", TimeSpan.FromSeconds(30), quiet: false, noHeartbeat: false, stderr);

        progress.Count("feed reads", new ProgressCounts(3, 0, 0, 3, 0));
        progress.Count("feed reads", new ProgressCounts(3, 1, 0, 2, 0));
        progress.Count("feed reads", new ProgressCounts(3, 1, 0, 2, 0));
        using (var running = JsonDocument.Parse(File.ReadAllText(path)))
        {
            Assert.Equal(1, running.RootElement.GetProperty("counts").GetProperty("completed").GetInt32());
            Assert.Equal("feed reads", running.RootElement.GetProperty("active")[0].GetProperty("name").GetString());
        }

        progress.Count("feed reads", new ProgressCounts(3, 2, 1, 0, 0));
        progress.Complete("3 feeds read", new { succeeded = true });

        var lines = stderr.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.StartsWith("[START] tool run | repo | progressFile=", lines[0], StringComparison.Ordinal);
        Assert.Equal(["feed reads: 0/3 done, 0 failed, 3 active", "feed reads: 2/3 done, 1 failed, 0 active"],
            lines.Where(line => line.StartsWith("[PROGRESS]", StringComparison.Ordinal)).Select(line => line.Split(" | ")[1]));
        Assert.StartsWith("[COMPLETE] tool run | 3 feeds read | elapsed: ", lines[^1], StringComparison.Ordinal);
        using var terminal = JsonDocument.Parse(File.ReadAllText(path));
        Assert.Equal("succeeded", terminal.RootElement.GetProperty("state").GetString());
        Assert.Equal(0, terminal.RootElement.GetProperty("counts").GetProperty("active").GetInt32());
        Assert.True(terminal.RootElement.GetProperty("outcome").GetProperty("succeeded").GetBoolean());
    }

    [Fact]
    public async Task Begin_ShouldHeartbeatOnlyIntoSilenceAndNeverAfterTheTerminalLine()
    {
        using var stderr = new SignalledWriter();
        var progress = ProgressWriter.Begin("tool run", "repo", null, "skill:run", TimeSpan.FromMilliseconds(40), quiet: false, noHeartbeat: false, stderr);
        progress.Progress("reading");
        await stderr.WaitForAsync("[HEARTBEAT] tool run | still reading |", TestContext.Current.CancellationToken);
        progress.Failed("broken");
        progress.Dispose();
        await Task.Delay(120, TestContext.Current.CancellationToken);

        var lines = stderr.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.StartsWith("[FAILED] tool run | broken", lines[^1], StringComparison.Ordinal);
        Assert.Single(lines, line => Regex.IsMatch(line, @"^\[(COMPLETE|FAILED|CANCELLED)\]"));
    }

    [Fact]
    public void Heartbeat_ShouldStaySilentRightAfterASubstantiveLine()
    {
        using var stderr = new StringWriter();
        var progress = new ProgressWriter(stderr, "op", quiet: false, heartbeats: true, TimeSpan.FromSeconds(30));
        progress.Progress("working");
        progress.Heartbeat("still working");
        Assert.DoesNotContain("[HEARTBEAT]", stderr.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Heartbeat_ShouldReportALateTickAndTheTickRightAfterIt()
    {
        // A caller's timer that fires late is followed at once by its next tick; silence is measured from the last
        // substantive line, so neither tick is swallowed by the heartbeat written just before it.
        using var stderr = new StringWriter();
        var progress = new ProgressWriter(stderr, "op", quiet: false, heartbeats: true, TimeSpan.FromMilliseconds(20));
        progress.Progress("working");
        await Task.Delay(60, TestContext.Current.CancellationToken);
        progress.Heartbeat("late tick");
        progress.Heartbeat("next tick");
        Assert.Equal(2, stderr.ToString().Split('\n').Count(line => line.StartsWith("[HEARTBEAT] op |", StringComparison.Ordinal)));
    }

    [Fact]
    public void Dispose_ShouldEndAnUnfinishedOperationAsFailed()
    {
        using var temp = new TempDirectory();
        var path = temp.File("progress.json");
        using var stderr = new StringWriter();
        ProgressWriter.Begin("tool run", "repo", path, "skill:run", TimeSpan.FromSeconds(30), quiet: true, noHeartbeat: true, stderr).Dispose();

        Assert.StartsWith("[FAILED] tool run | ended without reporting a result", stderr.ToString(), StringComparison.Ordinal);
        using var terminal = JsonDocument.Parse(File.ReadAllText(path));
        Assert.Equal("failed", terminal.RootElement.GetProperty("state").GetString());
    }

    [Fact]
    public void IsReplaceable_ShouldAcceptOnlyNothingAnEmptyFileOrAnEarlierSnapshot()
    {
        using var temp = new TempDirectory();
        var snapshot = temp.File("snapshot.json");
        new ProgressFile(snapshot, "op", TimeSpan.FromSeconds(1)).Running(new ProgressCounts(1, 0, 0, 1, 0), [], "started");
        File.WriteAllText(temp.File("empty.json"), string.Empty);
        File.WriteAllText(temp.File("data.json"), """{"schema":"someone/else/1"}""");
        File.WriteAllText(temp.File("notes.txt"), "keep me");

        Assert.True(ProgressFile.IsReplaceable(temp.File("absent.json")));
        Assert.True(ProgressFile.IsReplaceable(temp.File("missing-directory/absent.json")));
        Assert.True(ProgressFile.IsReplaceable(temp.File("empty.json")));
        Assert.True(ProgressFile.IsReplaceable(snapshot));
        Assert.False(ProgressFile.IsReplaceable(temp.File("data.json")));
        Assert.False(ProgressFile.IsReplaceable(temp.File("notes.txt")));
        Assert.False(ProgressFile.IsReplaceable(temp.Path));
    }

    [Fact]
    public void CheckTarget_ShouldRefuseDirectoriesGuardedPathsAndForeignFiles()
    {
        using var temp = new TempDirectory();
        var repo = Directory.CreateDirectory(temp.File("repo")).FullName;
        var cache = Directory.CreateDirectory(temp.File("cache")).FullName;
        File.WriteAllText(Path.Combine(repo, "Program.cs"), "class A;");
        File.WriteAllText(Path.Combine(repo, ".gitkeep"), string.Empty);
        File.WriteAllText(temp.File("notes.txt"), "keep me");
        var output = temp.File("out.json");
        ProgressGuardPath[] guards =
        [
            new("--output", output),
            new("--cache-directory", cache, ProgressGuard.Tree),
            new("--repo-root", repo, ProgressGuard.ExistingFiles),
            new("--unset", null, ProgressGuard.Tree),
        ];

        string Problem(string requested) => Assert.Throws<ArgumentException>(() => ProgressFile.CheckTarget(requested, guards)).Message;

        Assert.Contains("cannot be empty", Problem(" "), StringComparison.Ordinal);
        Assert.Contains("points to a directory", Problem(repo + Path.DirectorySeparatorChar), StringComparison.Ordinal);
        Assert.Contains("overlaps --output", Problem(output), StringComparison.Ordinal);
        Assert.Contains("overlaps --cache-directory", Problem(Path.Combine(cache, "absent.json")), StringComparison.Ordinal);
        Assert.Contains("overlaps --repo-root", Problem(Path.Combine(repo, "Program.cs")), StringComparison.Ordinal);
        Assert.Contains("overlaps --repo-root", Problem(Path.Combine(repo, ".gitkeep")), StringComparison.Ordinal);
        Assert.Contains("is not a progress snapshot", Problem(temp.File("notes.txt")), StringComparison.Ordinal);
        Assert.EndsWith("Choose a separate --progress-file path; nothing was written.", Problem(output), StringComparison.Ordinal);
        Assert.Equal(Path.Combine(repo, "progress.json"), ProgressFile.CheckTarget(Path.Combine(repo, "progress.json"), guards));
        Assert.Equal(temp.File("progress.json"), ProgressFile.CheckTarget(temp.File("progress.json"), guards));
    }

    /// <summary>A stderr stand-in that lets a test wait for a line instead of sleeping.</summary>
    private sealed class SignalledWriter : StringWriter
    {
        private readonly Lock gate = new();
        private readonly List<(string Text, TaskCompletionSource Seen)> waits = [];

        public override void WriteLine(string? value)
        {
            lock (gate)
            {
                base.WriteLine(value);
                foreach (var wait in waits.Where(wait => value?.StartsWith(wait.Text, StringComparison.Ordinal) == true))
                {
                    wait.Seen.TrySetResult();
                }
            }
        }

        public Task WaitForAsync(string text, CancellationToken cancellationToken)
        {
            var seen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (gate)
            {
                if (ToString().Split('\n').Any(line => line.StartsWith(text, StringComparison.Ordinal)))
                {
                    return Task.CompletedTask;
                }

                waits.Add((text, seen));
            }

            return seen.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
        }
    }
}
