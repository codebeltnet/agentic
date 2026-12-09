using Agentic.Tooling.Diagnostics;
using Agentic.Tooling.Measurement;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests;

public class MeasurementModelTest : Test
{
    public MeasurementModelTest(ITestOutputHelper output) : base(output)
    {
    }

    [Fact]
    public void Median_ShouldIgnoreMissingValuesAndAverageTheMiddlePair()
    {
        Assert.Equal(2, SummarizeCommand.Median([3, null, 1, 2]));
        Assert.Equal(2.5, SummarizeCommand.Median([4, 1, 2, 3]));
        Assert.Null(SummarizeCommand.Median([null, null]));
    }

    [Fact]
    public void Summarize_ShouldReportSamplesRangeFirstRunAndFailures()
    {
        MeasuredRun Run(int run, double wall, int? exit) => new()
        {
            Workload = "w", Audience = "consumer", Run = run, StartedUtc = "t", Platform = "p", ExitCode = exit,
            WallSeconds = wall, MaxSilenceSeconds = 1, MaxStderrSilenceSeconds = 2, StdoutLines = 0, StderrLines = 0,
            Ownership = "suspended-start-job", Command = "c",
        };

        var summary = Assert.Single(SummarizeCommand.Summarize([Run(1, 9, 0), Run(2, 3, 0), Run(3, 4, 1)]));

        Assert.Equal(3, summary.Samples);
        Assert.Equal(1, summary.NonZeroOrTimedOut);
        Assert.Equal(4, summary.MedianWallSeconds);
        Assert.Equal(3, summary.MinWallSeconds);
        Assert.Equal(9, summary.MaxWallSeconds);
        Assert.Equal(9, summary.FirstRunWallSeconds);
        Assert.Null(summary.MedianProcessesCreated);
        Assert.Contains("n/a", SummarizeCommand.ToMarkdown([summary]));

        // A memory figure means different things per platform, so the table names what it measured.
        var measured = Assert.Single(SummarizeCommand.Summarize([Run(1, 1, 0) with { PeakMemoryMiB = 512, PeakMemorySemantics = "windows-job-peak-commit" }]));
        Assert.Contains("512 (windows-job-peak-commit)", SummarizeCommand.ToMarkdown([measured]));
    }

    [Theory]
    [InlineData("""{"schema":"codebeltnet/agentic/measurement/0","workload":"w"}""")]
    [InlineData("""{"workload":"w"}""")]
    public void Read_ShouldRefuseARecordOfAnotherOrNoSchema(string record)
    {
        using var workspace = new TempDirectory();
        var path = workspace.File("runs.jsonl");
        File.WriteAllText(path, record + "\n");

        Assert.Contains("must declare schema", Assert.Throws<InvalidDataException>(() => SummarizeCommand.Read(path)).Message);
    }

    [Fact]
    public void Load_ShouldRejectDuplicateNamesUnknownAudiencesAndNonPositiveTimeouts()
    {
        using var workspace = new TempDirectory();
        var duplicate = workspace.File("dup.json");
        File.WriteAllText(duplicate, """{ "schema": "codebeltnet/agentic/workloads/1", "workloads": [ { "name": "a", "audience": "consumer", "command": ["x"] }, { "name": "a", "audience": "consumer", "command": ["x"] } ] }""");
        var audience = workspace.File("audience.json");
        File.WriteAllText(audience, """{ "schema": "codebeltnet/agentic/workloads/1", "workloads": [ { "name": "a", "audience": "everyone", "command": ["x"] } ] }""");

        Assert.Contains("more than once", Assert.Throws<InvalidDataException>(() => WorkloadSet.Load(duplicate)).Message);
        Assert.Contains("audience", Assert.Throws<InvalidDataException>(() => WorkloadSet.Load(audience)).Message);
        foreach (var timeout in new[] { 0, -1 })
        {
            var untimed = workspace.File($"timeout{timeout}.json");
            File.WriteAllText(untimed, $$"""{ "schema": "codebeltnet/agentic/workloads/1", "workloads": [ { "name": "a", "audience": "consumer", "command": ["x"], "timeoutSeconds": {{timeout}} } ] }""");
            Assert.Contains("timeoutSeconds must be positive", Assert.Throws<InvalidDataException>(() => WorkloadSet.Load(untimed)).Message);
        }
    }

    [Fact]
    public void Select_ShouldRunApprovalGatedWorkloadsOnlyWhenNamed()
    {
        var set = new WorkloadSet
        {
            Schema = WorkloadSet.SchemaId,
            Workloads =
            [
                new Workload { Name = "routine", Audience = "maintainer", Command = ["x"] },
                new Workload { Name = "matrix", Audience = "maintainer", Command = ["x"], RequiresExplicitSelection = true },
                new Workload { Name = "elsewhere", Audience = "maintainer", Command = ["x"], Platforms = [OperatingSystem.IsWindows() ? "linux" : "windows"] },
            ],
        };

        Assert.Equal(["routine"], MeasureCommand.Select(set, []).Select(w => w.Name));
        Assert.Equal(["matrix"], MeasureCommand.Select(set, ["matrix"]).Select(w => w.Name));
        Assert.Empty(MeasureCommand.Select(set, ["elsewhere"]));
    }

    [Fact]
    public void Timeline_ShouldIgnoreLinesFromADescendantThatOutlivesTheRun()
    {
        // ChildProcess returns while a lingering descendant still feeds its pumps; the caller then disposes the log.
        var log = new StringWriter();
        var timeline = new OutputTimeline(System.Diagnostics.Stopwatch.StartNew(), log);
        timeline.Record("during the run", isStderr: false);
        timeline.Complete(1);
        log.Dispose();

        timeline.Record("after the run", isStderr: true);

        Assert.Equal(1, timeline.TotalLines());
        Assert.Equal(0, timeline.StderrLines);
        Assert.Null(timeline.FirstStderr);
        Assert.DoesNotContain("after the run", log.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ProgressWriter_ShouldHeartbeatOnScheduleAndHonourQuiet()
    {
        var loud = new StringWriter();
        var progress = new ProgressWriter(loud, "op", quiet: false, heartbeats: true, TimeSpan.FromMilliseconds(50));
        using (var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
        {
            // Stop after the third tick rather than after a fixed window, so a starved timer cannot fail the case; every
            // tick during silence must still produce its heartbeat line.
            var ticks = 0;
            await progress.HeartbeatUntilCancelledAsync(() =>
            {
                if (Interlocked.Increment(ref ticks) == 3)
                {
                    stop.Cancel();
                }

                return "waiting";
            }, stop.Token);
        }

        var quiet = new StringWriter();
        var silent = new ProgressWriter(quiet, "op", quiet: true, heartbeats: true, TimeSpan.FromMilliseconds(50));
        silent.Start("s");
        silent.Progress("p");
        silent.Heartbeat("h");
        silent.Complete("done");

        Assert.Equal(3, loud.ToString().Split('\n').Count(l => l.StartsWith("[HEARTBEAT] op | waiting", StringComparison.Ordinal)));
        Assert.Equal("[COMPLETE] op | done", quiet.ToString().Trim().Split(" | elapsed")[0]);
    }

    [Fact]
    public void ArgumentReader_ShouldRejectUnrecognizedArguments()
    {
        var reader = new ArgumentReader(["--known", "1", "--stray"]);
        Assert.Equal("1", reader.Required("--known"));
        Assert.Throws<ArgumentException>(reader.EnsureConsumed);
    }
}
