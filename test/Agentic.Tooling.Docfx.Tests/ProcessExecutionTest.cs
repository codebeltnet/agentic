using System.Diagnostics;
using System.Globalization;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Docfx.Tests;

/// <summary>
/// Process execution without real tools: execution settings and their environment overrides, the per-option permission guard,
/// process accounting, progress rendering, and lifecycle helpers. A refused permission throws before any process starts; an allowed
/// one is observed through a missing executable, which fails to start. Real process lifecycles are in the integration tests.
/// These tests change environment variables and capture standard error, so they run in the non-parallel console collection.
/// </summary>
[Collection(ConsoleCollection.Name)]
public sealed class ProcessExecutionTest(ITestOutputHelper output) : Test(output)
{
    private static readonly string Missing = "docfx-missing-tool-" + Guid.NewGuid().ToString("N");
    private static readonly string Temp = Path.GetTempPath();
    private static readonly int Processors = Math.Max(1, Environment.ProcessorCount);

    private static readonly (ProcessPermission Permission, string Option)[] Guarded =
    [
        (ProcessPermission.NoBuild, "an explicit build option"),
        (ProcessPermission.MsBuildEval, "--run-action-inventory, --build-api-model, or --validate-samples"),
        (ProcessPermission.BuildApiModel, "--build-api-model"),
        (ProcessPermission.SampleCompile, "--validate-samples"),
        (ProcessPermission.DocfxBuild, "--verify-docfx-build"),
        (ProcessPermission.GitHubSearch, "--search-examples"),
    ];

    private static Options Parse(params string[] args)
    {
        Assert.True(DocfxCliOptions.TryParse(args, out var options, out var error, out _), error);
        return options;
    }

    private static string Settings(params string[] args)
    {
        var s = DocfxExecutionSettings.ResolveExecutionSettings(Parse(args));
        return $"{s.Profile}|{s.BuildParallelism}|{s.SampleParallelism}|{s.ProcessTimeoutMinutes}|{s.ConcurrentDocfxVerification}";
    }

    private static void WithEnvironment(string? profile, string? build, string? sample, string? timeout, Action action)
    {
        var values = new Dictionary<string, string?>
        {
            ["DOCFX_DIGEST_EXECUTION_PROFILE"] = profile,
            ["DOCFX_DIGEST_BUILD_PARALLELISM"] = build,
            ["DOCFX_DIGEST_SAMPLE_PARALLELISM"] = sample,
            ["DOCFX_DIGEST_PROCESS_TIMEOUT_MINUTES"] = timeout,
        };
        var previous = values.Keys.ToDictionary(k => k, Environment.GetEnvironmentVariable);
        try
        {
            foreach (var (k, v) in values)
            {
                Environment.SetEnvironmentVariable(k, v);
            }

            action();
        }
        finally
        {
            foreach (var (k, v) in previous)
            {
                Environment.SetEnvironmentVariable(k, v);
            }
        }
    }

    [Fact]
    public void ResolveExecutionSettings_ShouldScaleByProfileAndLetExplicitOptionsWin()
    {
        var high = Math.Clamp(Math.Clamp(Processors / 2, 4, 16), 1, Math.Min(Processors, 16));
        var conservative = Math.Min(2, Processors);
        var detectedHigh = Processors > 8 && GC.GetGCMemoryInfo().TotalAvailableMemoryBytes > 32L * 1024 * 1024 * 1024;

        WithEnvironment(null, null, null, null, () =>
        {
            var settings = DocfxExecutionSettings.ResolveExecutionSettings(Parse("--execution-profile", "high-capacity", "--verify-docfx-build"));
            Assert.Equal($"high-capacity|{high}|{high}|30|True", Settings("--execution-profile", "high-capacity", "--verify-docfx-build"));
            Assert.Equal(Processors, settings.LogicalProcessors);
            Assert.True(settings.AvailableMemoryBytes > 0);
            Assert.Equal($"high-capacity|{high}|{high}|30|False", Settings("--execution-profile", "high-capacity")); // concurrency also needs --verify-docfx-build
            Assert.Equal($"conservative|{conservative}|{conservative}|30|False", Settings("--execution-profile", "conservative", "--verify-docfx-build"));
            Assert.Equal(detectedHigh ? "high-capacity" : "conservative", Settings("--execution-profile", "auto").Split('|')[0]); // > 8 processors and > 32 GiB
            Assert.Equal(Settings("--execution-profile", "auto").Split('|')[0], Settings().Split('|')[0]); // no profile means auto
            Assert.Equal("conservative|1|3|7|False", Settings("--execution-profile", "conservative", "--build-parallelism", "1", "--sample-parallelism", "3", "--process-timeout-minutes", "7"));
        });
    }

    [Fact]
    public void ResolveExecutionSettings_ShouldReadClampAndFallBackFromEnvironmentVariables()
    {
        WithEnvironment("conservative", "1", "1", "12", () =>
        {
            Assert.Equal("conservative|1|1|12|False", Settings());
            Assert.Equal($"high-capacity|{Math.Min(2, Processors)}|1|12|False", Settings("--execution-profile", "high-capacity", "--build-parallelism", "2")); // options win
        });

        // The CLI rejects out-of-range options, so only environment values reach the clamps.
        var max = Math.Min(Processors, 16);
        WithEnvironment("conservative", "999", "999", "999", () => Assert.Equal($"conservative|{max}|{max}|180|False", Settings()));

        var conservative = Math.Min(2, Processors);
        WithEnvironment("conservative", "zero", "0", "-5", () => Assert.Equal($"conservative|{conservative}|{conservative}|30|False", Settings()));
    }

    private static string Refusal(DocfxProcessRunner runner, ProcessPermission permission)
    {
        try
        {
            runner.Run(Missing, "", Temp, permission: permission, cancellationToken: TestContext.Current.CancellationToken);
            return "allowed";
        }
        catch (InvalidOperationException ex)
        {
            return ex.Message;
        }
    }

    [Fact]
    public void FastPath_ShouldRefuseEveryBuildPermissionAndNameItsOption()
    {
        var fast = DocfxProcessRunner.ForOptions(Parse(), TimeSpan.FromMinutes(1));

        foreach (var (permission, option) in Guarded)
        {
            var message = Refusal(fast, permission);
            Assert.Contains($"was blocked by the no-build guard (permission '{permission}')", message);
            Assert.Contains($"Enable the matching option ({option}) to allow it.", message);
            Assert.Contains("must not run dotnet, msbuild, docfx, or gh", message);
        }

        var git = fast.Run(Missing, "--x", Temp, permission: ProcessPermission.Git, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(-1, git.ExitCode); // git is always allowed; a missing executable reports exit -1
        Assert.Contains($"Failed to run '{Missing} --x':", git.StdErr);
        Assert.Equal("", git.StdOut);
    }

    [Theory]
    [InlineData("--build-api-model", "BuildApiModel,MsBuildEval")]
    [InlineData("--validate-samples", "SampleCompile,MsBuildEval")]
    [InlineData("--verify-docfx-build", "DocfxBuild")]
    [InlineData("--run-action-inventory", "MsBuildEval")]
    [InlineData("--search-examples", "GitHubSearch")]
    [InlineData("--build-api-model --validate-samples --verify-docfx-build --search-examples", "BuildApiModel,SampleCompile,DocfxBuild,MsBuildEval,GitHubSearch")]
    public void Options_ShouldAllowExactlyTheirPermissions(string args, string permissions)
    {
        var runner = DocfxProcessRunner.ForOptions(Parse(args.Split(' ')), TimeSpan.FromMinutes(1));
        var allowed = permissions.Split(',').Select(Enum.Parse<ProcessPermission>).Append(ProcessPermission.Git).ToHashSet();

        foreach (var permission in Guarded.Select(g => g.Permission).Append(ProcessPermission.Git))
        {
            Assert.Equal(allowed.Contains(permission), Refusal(runner, permission) == "allowed");
        }
    }

    [Fact]
    public void Accounting_ShouldCountEveryProcessByItsLowerCasedStem()
    {
        var runner = new DocfxProcessRunner([ProcessPermission.Git], TimeSpan.FromMinutes(1), quietProgress: true);
        var initial = runner.SnapshotCounts();
        Assert.True(new[] { "dotnet", "msbuild", "docfx", "gh", "git" }.All(initial.ContainsKey) && initial.Values.All(v => v == 0));

        runner.Run(Path.Combine(Temp, "GIT.EXE"), "", Temp, permission: ProcessPermission.Git, cancellationToken: TestContext.Current.CancellationToken);
        runner.Run(Path.Combine(Temp, Missing, "git"), "", Temp, permission: ProcessPermission.Git, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Throws<InvalidOperationException>(() => runner.Run("dotnet", "", Temp, permission: ProcessPermission.SampleCompile, cancellationToken: TestContext.Current.CancellationToken));
        runner.Run(Missing + ".cmd", "", Temp, permission: ProcessPermission.Git, cancellationToken: TestContext.Current.CancellationToken);
        runner.Run("", "", Temp, permission: ProcessPermission.Git, cancellationToken: TestContext.Current.CancellationToken);
        runner.Run(".exe", "", Temp, permission: ProcessPermission.Git, cancellationToken: TestContext.Current.CancellationToken);
        var counts = runner.SnapshotCounts();

        Assert.Equal(2, counts["git"]); // lower-cased file name without directory or extension
        Assert.Equal(1, counts["dotnet"]); // a refused process is still counted
        Assert.Equal(1, counts[Missing]);
        Assert.Equal(1, counts[""]);
        Assert.Equal(1, counts[".exe"]); // a name without a stem keeps the original name
        counts["git"] = 99;
        Assert.Equal(2, runner.SnapshotCounts()["git"]); // a snapshot is a copy
        Assert.True(runner.SnapshotCounts().Comparer.Equals("GIT", "git"));
        Assert.Equal(0, DocfxProcessRunner.ForOptions(Parse(), TimeSpan.FromMinutes(1)).SnapshotCounts()["git"]);
        Assert.Equal(2, runner.SnapshotCounts()["git"]); // a new run's runner does not clear an earlier run's accounting
    }

    [Fact]
    public void Run_ShouldStartTheExecutableThatTheLaunchEnvironmentsPathSelects()
    {
        var bin = Directory.CreateDirectory(Path.Combine(Temp, "launch-path-" + Guid.NewGuid().ToString("N"))).FullName;
        var tool = "launch-path-probe";
        if (OperatingSystem.IsWindows())
        {
            File.WriteAllText(Path.Combine(bin, tool + ".cmd"), "@echo selected by the launch PATH");
        }
        else
        {
            var script = Path.Combine(bin, tool);
            File.WriteAllText(script, "#!/bin/sh\necho selected by the launch PATH\n");
            File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        try
        {
            var runner = new DocfxProcessRunner([ProcessPermission.Git], TimeSpan.FromMinutes(1), quietProgress: true);
            var environment = new Dictionary<string, string> { ["PATH"] = bin + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH") };

            // The tool is not on this process's PATH: only resolution against the child's PATH can find it.
            var result = runner.Run(tool, "", Temp, environment, ProcessPermission.Git, TestContext.Current.CancellationToken);

            Assert.True(result.ExitCode == 0, result.StdErr);
            Assert.Contains("selected by the launch PATH", result.StdOut, StringComparison.Ordinal);
            Assert.Contains("was not found on PATH", runner.Run(tool, "", Temp, permission: ProcessPermission.Git, cancellationToken: TestContext.Current.CancellationToken).StdErr, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(bin, recursive: true);
        }
    }

    private static string[] CaptureError(Action action)
    {
        using var writer = new StringWriter(CultureInfo.InvariantCulture) { NewLine = "\n" };
        var original = Console.Error;
        try
        {
            Console.SetError(TextWriter.Synchronized(writer));
            action();
            return writer.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        }
        finally
        {
            Console.SetError(original);
        }
    }

    [Fact]
    public void Progress_ShouldRenderEveryStateUnlessQuiet()
    {
        var progress = new ProcessProgress("API build", "2 project(s)");
        var redirected = Console.IsErrorRedirected;
        string Marker(string plain, string color) => redirected ? plain : $"\u001b[{color}m{plain}\u001b[0m";
        var loud = new DocfxProcessRunner([ProcessPermission.Git], TimeSpan.FromMinutes(1), quietProgress: false);
        var quiet = new DocfxProcessRunner([ProcessPermission.Git], TimeSpan.FromMinutes(1), quietProgress: true);

        var lines = CaptureError(() =>
        {
            loud.WriteProcessProgress("pending", progress, 41, TimeSpan.FromSeconds(3), TimeSpan.Zero, null);
            loud.WriteProcessProgress("working", progress, 41, TimeSpan.FromSeconds(65), TimeSpan.FromSeconds(4), "  \u001b[32mRestoring\u001b[0m   packages\t now ");
            loud.WriteProcessProgress("completed", progress, 41, TimeSpan.FromHours(1) + TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(1), " ");
            loud.WriteProcessProgress("failed", progress, 41, TimeSpan.FromSeconds(9), TimeSpan.FromSeconds(2), "exit 3");
        });
        var quietLines = CaptureError(() =>
        {
            quiet.WriteProcessProgress("pending", progress, 7, TimeSpan.Zero, TimeSpan.Zero, null);
            quiet.WriteProcessProgress("working", progress, 7, TimeSpan.Zero, TimeSpan.Zero, "busy");
            quiet.WriteProcessProgress("completed", progress, 7, TimeSpan.Zero, TimeSpan.Zero, null);
            quiet.WriteProcessProgress("failed", progress, 7, TimeSpan.Zero, TimeSpan.Zero, "exit 1");
        });

        Assert.Equal(
        [
            "  [ ] API build | 2 project(s) | pid 41 | elapsed 00:03",
            $"  {Marker("[ ]", "33")} API build | 2 project(s) | pid 41 | elapsed 01:05 | last output 00:04 ago | current: Restoring packages now",
            $"  {Marker("[✓]", "32")} API build | 2 project(s) | pid 41 | elapsed 01:00:02 | last output 00:01 ago",
            $"  {Marker("[x]", "31")} API build | 2 project(s) | pid 41 | elapsed 00:09 | last output 00:02 ago | current: exit 3",
        ], lines);
        Assert.Equal(2, quietLines.Length); // quiet keeps only the terminal states
        Assert.Contains("pid 7", quietLines[0]);
    }

    [Fact]
    public void ProgressText_ShouldBeTruncatedFormattedAndColoredOnlyOnATerminal()
    {
        Assert.Equal(new string('a', 180) + "...", DocfxProcessRunner.SanitizeProgressText(new string('a', 200)));
        Assert.Equal(new string('a', 180), DocfxProcessRunner.SanitizeProgressText(new string('a', 180)));
        Assert.Equal("00:00", DocfxProcessRunner.FormatElapsed(TimeSpan.Zero));
        // hh renders the hours component; process timeouts cap a run at 180 minutes, so a day is never reached.
        Assert.Equal("01:00:00", DocfxProcessRunner.FormatElapsed(TimeSpan.FromHours(25)));
        Assert.Equal(Console.IsErrorRedirected ? "[m]" : "\u001b[35m[m]\u001b[0m", DocfxProcessRunner.ColorizeProgressMarker("[m]", "35"));
    }

    [Fact]
    public void Lifecycle_ShouldSwallowKillFailuresAndTrackTheLastNonBlankOutput()
    {
        DocfxProcessRunner.TryKillProcess(new Process()); // no associated OS process: killing it throws, and cleanup is best effort

        var state = new ProcessProgressState();
        Thread.Sleep(20);
        Assert.True(state.TimeSinceLastOutput >= TimeSpan.FromMilliseconds(15)); // idle time grows from construction
        state.Record("   ");
        Assert.Null(state.Snapshot().LastOutputLine); // blank lines do not replace the last output
        state.Record("building widget");
        var snapshot = state.Snapshot();
        Assert.Equal("building widget", snapshot.LastOutputLine);
        Assert.True(snapshot.TimeSinceLastOutput < TimeSpan.FromSeconds(5));
        Assert.True(state.TimeSinceLastOutput < TimeSpan.FromSeconds(5));
    }
}
