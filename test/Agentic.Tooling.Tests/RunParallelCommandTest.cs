using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Agentic.Tooling.Execution;
using Agentic.Tooling.Tests.Skills;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests;

/// <summary>
/// The <c>run-parallel</c> command: bounded scheduling, per-item results, failure and timeout handling, liveness, and
/// the file-based app build step. Items are the fake child process, held by readiness files rather than sleeps, so each
/// test observes the state it asserts instead of hoping a timer lines up.
/// </summary>
[Trait("Category", "Integration")]
public class RunParallelCommandTest : Test
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);

    public RunParallelCommandTest(ITestOutputHelper output) : base(output)
    {
    }

    [Fact]
    public async Task RunAsync_ShouldRunEveryItemAndReportResultsInDeclarationOrder()
    {
        using var fixture = new Fixture();
        fixture.Items(
            Item("alpha", Fake("--stdout", "alpha out")),
            Item("beta", Fake("--stderr", "beta err")),
            Item("gamma", Fake("--stdout", "gamma one"), Fake("--stdout", "gamma two")));

        var run = await fixture.RunAsync();

        Assert.Equal(0, run.ExitCode);
        Assert.Equal(fixture.ResultsPath, Assert.Single(run.Stdout.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries)));
        Assert.StartsWith("[START] items |", run.Stderr, StringComparison.Ordinal);
        Assert.Contains("[COMPLETE] items | 3/3 passed", run.Stderr, StringComparison.Ordinal);
        var results = fixture.Results();
        Assert.Equal(["alpha", "beta", "gamma"], results.Select(result => (string)result["name"]!));
        Assert.All(results, result => Assert.Equal("PASS", (string)result["status"]!));
        Assert.Contains("alpha out", File.ReadAllText(fixture.Log("alpha.stdout")), StringComparison.Ordinal);
        Assert.Contains("beta err", File.ReadAllText(fixture.Log("beta.log")), StringComparison.Ordinal);
        Assert.DoesNotContain("beta err", File.ReadAllText(fixture.Log("beta.stdout")), StringComparison.Ordinal);
        Assert.Equal("gamma one" + Environment.NewLine + "gamma two" + Environment.NewLine, File.ReadAllText(fixture.Log("gamma.stdout")));
        Assert.Equal("succeeded", (string)fixture.Progress()!["state"]!);
    }

    [Fact]
    public async Task RunAsync_ShouldNeverStartMoreItemsThanTheConcurrencyLimit()
    {
        using var fixture = new Fixture();
        var release = fixture.File("release");
        fixture.Items([.. Enumerable.Range(1, 4).Select(index => Item($"item{index}", Fake("--write-pid", fixture.File($"started{index}"), "--wait-file", release)))]);

        var running = fixture.RunAsync(maxConcurrency: 2);
        await fixture.WaitUntilAsync(() => Enumerable.Range(1, 4).Count(index => File.Exists(fixture.File($"started{index}"))) == 2, running);

        // An item counts as active from the moment the scheduler starts it, before its process runs, so a scheduler
        // that ignored the limit would already show all four here.
        var counts = fixture.Progress()!["counts"]!;
        Assert.Equal(2, (int)counts["active"]!);
        Assert.Equal(2, (int)counts["pending"]!);
        await File.WriteAllTextAsync(release, "go", TestContext.Current.CancellationToken);

        var run = await running;
        Assert.Equal(0, run.ExitCode);
        Assert.Contains("concurrency: 2", run.Stderr, StringComparison.Ordinal);
        Assert.All(Enumerable.Range(1, 4), index => Assert.True(File.Exists(fixture.File($"started{index}"))));
    }

    [Fact]
    public async Task RunAsync_ShouldReportAFailingItemAndStillRunTheOthers()
    {
        using var fixture = new Fixture();
        var skipped = fixture.File("skipped");
        fixture.Items(
            Item("broken", Fake("--stderr", "it broke", "--exit", "3"), Fake("--write-pid", skipped)),
            Item("fine", Fake("--stdout", "fine")));

        var run = await fixture.RunAsync();

        Assert.Equal(1, run.ExitCode);
        Assert.Contains("[FAILED] items | 1/2 passed", run.Stderr, StringComparison.Ordinal);
        var results = fixture.Results();
        Assert.Equal("FAIL", (string)results[0]["status"]!);
        Assert.Equal(3, (int)results[0]["exitCode"]!);
        Assert.Equal("PASS", (string)results[1]["status"]!);
        Assert.False(File.Exists(skipped), "a failing step ends its item");
        Assert.Equal("failed", (string)fixture.Progress()!["state"]!);
    }

    /// <summary>The item timeout starts with the item, so it covers starting the fake and its grandchild.</summary>
    [Collection(ProcessTimingCollection.Name)]
    public sealed class ItemTimeout(ITestOutputHelper output) : Test(output)
    {
        [Fact]
        public async Task RunAsync_ShouldTerminateTheWholeTreeOfAnItemThatExceedsItsTimeout()
        {
            using var fixture = new Fixture();
            var grandchild = fixture.File("grandchild.pid");
            fixture.Items(Item("stuck", Fake("--spawn-sleeper-pid", grandchild, "60000", "--wait-file", fixture.File("never"))));

            var clock = Stopwatch.StartNew();
            var run = await fixture.RunAsync(timeoutSeconds: 1);

            Assert.Equal(1, run.ExitCode);
            Assert.True(clock.Elapsed < Bound, $"the timeout ended the item ({clock.Elapsed})");
            var result = Assert.Single(fixture.Results());
            Assert.Equal("TIMEOUT", (string)result["status"]!);
            Assert.Contains("exceeded the 1s item timeout", result["details"]!.ToJsonString(), StringComparison.Ordinal);
            var pid = int.Parse(File.ReadAllText(grandchild), System.Globalization.CultureInfo.InvariantCulture);
            await fixture.WaitUntilAsync(() => !IsRunning(pid), null);
        }
    }

    [Fact]
    public async Task RunAsync_ShouldEmitLivenessHeartbeatsWhileAnItemIsSilent()
    {
        using var fixture = new Fixture();
        var release = fixture.File("release");
        fixture.Items(Item("silent", Fake("--wait-file", release)));

        var running = fixture.RunAsync(heartbeatSeconds: 1);
        await fixture.WaitUntilAsync(() => fixture.Stderr.Contains("[HEARTBEAT]"), running);
        await File.WriteAllTextAsync(release, "go", TestContext.Current.CancellationToken);

        var run = await running;
        Assert.Equal(0, run.ExitCode);
        var heartbeat = run.Stderr.Split('\n').First(line => line.StartsWith("[HEARTBEAT]", StringComparison.Ordinal));
        Assert.Contains("0/1 completed | 1 running: silent", heartbeat, StringComparison.Ordinal);
        Assert.Contains("liveness only, not progress", heartbeat, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task RunAsync_ShouldPrintNoHeartbeatWhenQuietOrDisabled(bool quiet, bool noHeartbeat)
    {
        using var fixture = new Fixture();
        var release = fixture.File("release");
        fixture.Items(Item("silent", Fake("--wait-file", release)));

        // The progress file keeps its own liveness refresh; two refreshes span a full silent heartbeat interval.
        var running = fixture.RunAsync(heartbeatSeconds: 1, quiet: quiet, noHeartbeat: noHeartbeat);
        await fixture.WaitUntilAsync(() => fixture.Progress() is { } snapshot && (string?)snapshot["lastEvent"] == "heartbeat" && (double)snapshot["elapsedSeconds"]! >= 2, running);
        await File.WriteAllTextAsync(release, "go", TestContext.Current.CancellationToken);

        var run = await running;
        Assert.Equal(0, run.ExitCode);
        Assert.DoesNotContain("[HEARTBEAT]", run.Stderr, StringComparison.Ordinal);
        Assert.Contains("[COMPLETE]", run.Stderr, StringComparison.Ordinal);
        Assert.Equal(quiet, !run.Stderr.Contains("[START]", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("""{ "schema": "other", "items": [ { "name": "a", "steps": [ { "command": ["x"] } ] } ] }""", "must declare schema")]
    [InlineData("""{ "schema": "codebeltnet/agentic/parallel-items/1", "items": [] }""", "holds no work items")]
    [InlineData("""{ "schema": "codebeltnet/agentic/parallel-items/1", "items": [ { "name": "a/b", "steps": [ { "command": ["x"] } ] } ] }""", "must be unique")]
    [InlineData("""{ "schema": "codebeltnet/agentic/parallel-items/1", "items": [ { "name": "a", "steps": [ { "command": ["x"] } ] }, { "name": "A", "steps": [ { "command": ["x"] } ] } ] }""", "must be unique")]
    [InlineData("""{ "schema": "codebeltnet/agentic/parallel-items/1", "items": [ { "name": "a", "steps": [] } ] }""", "has no steps")]
    [InlineData("""{ "schema": "codebeltnet/agentic/parallel-items/1", "items": [ { "name": "a", "steps": [ { "build": "x.cs", "command": ["x"] } ] } ] }""", "exactly one of")]
    [InlineData("""{ "schema": "codebeltnet/agentic/parallel-items/1", "items": [ { "name": "a", "steps": [ { "command": [] } ] } ] }""", "exactly one of")]
    [InlineData("""{ "schema": "codebeltnet/agentic/parallel-items/1", "items": [ { "name": "a", "steps": [ { "command": ["dotnet", "{build:0}"] } ] } ] }""", "does not name an earlier build step")]
    public async Task RunAsync_ShouldRejectAnInvalidItemFileWithoutRunningAnything(string json, string reason)
    {
        using var fixture = new Fixture();
        await File.WriteAllTextAsync(fixture.ItemsPath, json, TestContext.Current.CancellationToken);

        var run = await fixture.RunAsync();

        Assert.Equal(2, run.ExitCode);
        Assert.Contains(reason, run.Stderr, StringComparison.Ordinal);
        Assert.Empty(run.Stdout);
    }

    [Fact]
    public async Task RunAsync_ShouldResolveARelativeWorkingDirectoryForBuildAndCommandSteps()
    {
        using var fixture = new Fixture();
        var relative = Path.GetRelativePath(Directory.GetCurrentDirectory(), fixture.Root);
        var marker = fixture.File("ran-here");
        fixture.Items(
            new JsonObject { ["name"] = "build", ["workingDirectory"] = relative, ["steps"] = new JsonArray(new JsonObject { ["build"] = "missing.cs" }) },
            new JsonObject { ["name"] = "command", ["workingDirectory"] = relative, ["steps"] = new JsonArray(Fake("--write-pid", "ran-here")) });

        var run = await fixture.RunAsync();

        // A relative directory used to throw inside the build step and end the scheduler without any results.
        Assert.Equal(1, run.ExitCode);
        var results = fixture.Results();
        Assert.Equal("FAIL", (string)results[0]["status"]!);
        Assert.Contains(fixture.File("missing.cs"), (string)results[0]["details"]![0]!, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("PASS", (string)results[1]["status"]!);
        Assert.True(File.Exists(marker), "the command ran in the resolved working directory");
        Assert.Equal("failed", (string)fixture.Progress()!["state"]!);
    }

    [Fact]
    public async Task RunAsync_ShouldRejectAnInvalidWorkingDirectoryBeforeAnythingStarts()
    {
        using var fixture = new Fixture();
        var started = fixture.File("started");
        fixture.Items(
            Item("fine", Fake("--write-pid", started)),
            new JsonObject { ["name"] = "bad", ["workingDirectory"] = "bad\0path", ["steps"] = new JsonArray(new JsonObject { ["build"] = "app.cs" }) });

        var run = await fixture.RunAsync();

        Assert.Equal(2, run.ExitCode);
        Assert.Contains("'bad' has an invalid working directory", run.Stderr, StringComparison.Ordinal);
        Assert.False(File.Exists(started));
        Assert.False(File.Exists(fixture.ResultsPath));
    }

    [Theory]
    [InlineData("items.json")]
    [InlineData("out/results.json")]
    [InlineData("out/one.log")]
    [InlineData("out/one.stdout")]
    public async Task RunAsync_ShouldRefuseAProgressFileThatOverlapsTheInputOrAnOutput(string progress)
    {
        using var fixture = new Fixture();
        var started = fixture.File("started");
        fixture.Items(Item("one", Fake("--write-pid", started)));
        var items = await File.ReadAllTextAsync(fixture.ItemsPath, TestContext.Current.CancellationToken);

        var run = await fixture.RunAsync(progressFile: fixture.File(progress.Replace('/', Path.DirectorySeparatorChar)));

        Assert.Equal(2, run.ExitCode);
        Assert.Contains("choose a separate path", run.Stderr, StringComparison.Ordinal);
        Assert.Empty(run.Stdout);
        Assert.False(File.Exists(started));
        Assert.Equal(items, await File.ReadAllTextAsync(fixture.ItemsPath, TestContext.Current.CancellationToken));
        Assert.False(File.Exists(fixture.ResultsPath));
    }

    [Fact]
    public async Task RunAsync_ShouldKeepResultsAndASeparateProgressFileApart()
    {
        using var fixture = new Fixture();
        fixture.Items(Item("one", Fake("--stdout", "out")));
        var progress = fixture.File(Path.Combine("elsewhere", "progress.json"));

        var run = await fixture.RunAsync(progressFile: progress);

        Assert.Equal(0, run.ExitCode);
        Assert.Equal("PASS", (string)Assert.Single(fixture.Results())["status"]!);
        Assert.Equal("succeeded", (string)JsonNode.Parse(await File.ReadAllTextAsync(progress, TestContext.Current.CancellationToken))!["state"]!);
    }

    /// <summary>The one test that pays for real SDK builds: it is the boundary the build step exists for.</summary>
    [Fact]
    public async Task RunAsync_ShouldBuildAFileBasedAppAndRunItsAssembly()
    {
        using var fixture = new Fixture();
        var app = fixture.File("greeter.cs");
        await File.WriteAllTextAsync(app, "#:property TargetFramework=net10.0\n#:property RollForward=Major\nConsole.WriteLine($\"hello {args[0]}\");\n", TestContext.Current.CancellationToken);
        var broken = fixture.File("broken.cs");
        await File.WriteAllTextAsync(broken, "#:property TargetFramework=net10.0\nthis is not C#\n", TestContext.Current.CancellationToken);
        fixture.Items(
            new JsonObject { ["name"] = "app", ["steps"] = new JsonArray(new JsonObject { ["build"] = app }, Command("dotnet", "{build:0}", "parallel")) },
            new JsonObject { ["name"] = "broken", ["steps"] = new JsonArray(new JsonObject { ["build"] = broken }, Command("dotnet", "{build:0}")) });

        var run = await fixture.RunAsync(timeoutSeconds: 300, buildCache: fixture.File("build-cache"));

        TestOutput.WriteLine(run.Stderr);
        Assert.Equal(1, run.ExitCode);
        var results = fixture.Results();
        Assert.Equal("PASS", (string)results[0]["status"]!);
        Assert.Equal("hello parallel" + Environment.NewLine, File.ReadAllText(fixture.Log("app.stdout")));
        Assert.Equal("FAIL", (string)results[1]["status"]!);
        Assert.Contains("dotnet build", results[1]["details"]!.ToJsonString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Cli_ShouldKeepStdoutForTheResultsPathAndExitWithTheOutcome()
    {
        using var fixture = new Fixture();
        fixture.Items(Item("one", Fake("--stdout", "child output")));
        var tool = Path.Combine(AppContext.BaseDirectory, "agentic-tooling.dll");

        var run = await SkillScript.RunAsync("dotnet", [tool, "run-parallel", "--items", fixture.ItemsPath, "--out", fixture.Output, "--label", "cli"], fixture.Root, null, TestContext.Current.CancellationToken);
        var invalid = await SkillScript.RunAsync("dotnet", [tool, "run-parallel", "--items", fixture.ItemsPath], fixture.Root, null, TestContext.Current.CancellationToken);

        Assert.Equal(0, run.ExitCode);
        Assert.Equal(fixture.ResultsPath, run.Stdout.Trim());
        Assert.Contains("[COMPLETE] cli | 1/1 passed", run.Stderr, StringComparison.Ordinal);
        Assert.NotEqual(0, invalid.ExitCode);
        Assert.Contains("--out", invalid.Stderr + invalid.Stdout, StringComparison.Ordinal);
    }

    private static JsonObject Item(string name, params JsonObject[] steps) => new() { ["name"] = name, ["steps"] = new JsonArray(steps) };

    private static JsonObject Fake(params string[] script) => Command([FakeProcess.Executable, .. script]);

    private static JsonObject Command(params string[] command) => new() { ["command"] = new JsonArray([.. command.Select(argument => (JsonNode)argument)]) };

    private static bool IsRunning(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private sealed record RunOutcome(int ExitCode, string Stdout, string Stderr);

    private sealed class Fixture : IDisposable
    {
        private readonly TempDirectory root = new();
        private readonly LockedWriter stderr = new();

        public string Root => root.Path;

        public string ItemsPath => root.File("items.json");

        public string Output => root.File("out");

        public string ResultsPath => Path.Combine(Output, "results.json");

        public string Stderr => stderr.Text;

        public string File(string name) => root.File(name);

        public string Log(string name) => Path.Combine(Output, name);

        public void Items(params JsonObject[] items) =>
            System.IO.File.WriteAllText(ItemsPath, new JsonObject { ["schema"] = RunParallelCommand.ItemsSchema, ["items"] = new JsonArray(items) }.ToJsonString());

        public async Task<RunOutcome> RunAsync(int maxConcurrency = 4, int timeoutSeconds = 60, int heartbeatSeconds = 10, bool quiet = false, bool noHeartbeat = false, string? buildCache = null, string? progressFile = null)
        {
            var stdout = new StringWriter();
            var options = new RunParallelOptions
            {
                ItemsPath = ItemsPath,
                OutputDirectory = Output,
                MaxConcurrency = maxConcurrency,
                TimeoutSeconds = timeoutSeconds,
                HeartbeatSeconds = heartbeatSeconds,
                Label = "items",
                Quiet = quiet,
                NoHeartbeat = noHeartbeat,
                BuildCacheRoot = buildCache ?? root.File("unused-build-cache"),
                ProgressFile = progressFile,
            };
            var exitCode = await Task.Run(() => RunParallelCommand.RunAsync(options, stdout, stderr, TestContext.Current.CancellationToken));
            return new RunOutcome(exitCode, stdout.ToString(), stderr.Text);
        }

        public List<JsonNode> Results() => [.. JsonNode.Parse(System.IO.File.ReadAllText(ResultsPath))!["results"]!.AsArray().Select(result => result!)];

        public JsonNode? Progress()
        {
            try
            {
                using var stream = new FileStream(Path.Combine(Output, "progress.json"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                return JsonNode.Parse(stream);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
            {
                return null;
            }
        }

        /// <summary>Waits, bounded, for a condition; fails at once if the run being observed has already ended.</summary>
        public async Task WaitUntilAsync(Func<bool> condition, Task? running)
        {
            var clock = Stopwatch.StartNew();
            while (!condition())
            {
                Assert.False(running?.IsCompleted == true, $"the run ended before the awaited state: {Stderr}");
                Assert.True(clock.Elapsed < Bound, $"the awaited state did not occur within {Bound}: {Stderr}");
                await Task.Delay(20, TestContext.Current.CancellationToken);
            }
        }

        public void Dispose() => root.Dispose();
    }

    /// <summary>A stderr capture that the test can read while the command is still writing to it.</summary>
    private sealed class LockedWriter : TextWriter
    {
        private readonly StringBuilder text = new();

        public override Encoding Encoding => Encoding.UTF8;

        public string Text
        {
            get
            {
                lock (text)
                {
                    return text.ToString();
                }
            }
        }

        public override void Write(char value)
        {
            lock (text)
            {
                text.Append(value);
            }
        }

        public override void Write(string? value)
        {
            lock (text)
            {
                text.Append(value);
            }
        }

        public override void WriteLine(string? value)
        {
            lock (text)
            {
                text.Append(value).Append(NewLine);
            }
        }
    }
}
