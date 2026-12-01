using System.Diagnostics;

// Wave 7C process execution, isolated from real processes: execution settings (profiles, parallelism, timeouts and
// their environment overrides), the per-option permission guard, process accounting, progress rendering, and the
// lifecycle helpers. A refused permission throws before any process starts; an allowed permission is observed through
// a missing executable, which fails to start. Real process lifecycles are covered by the integration suite.
internal static class ProcessExecutionTests
{
    private static readonly string Missing = "docfx-missing-tool-" + Guid.NewGuid().ToString("N");

    public static void Run(DocfxTestHost h)
    {
        ExecutionSettings(h);
        EnvironmentOverrides(h);
        PermissionGuard(h);
        Accounting(h);
        ProgressRendering(h);
        LifecycleHelpers(h);
    }

    private static object Settings(DocfxTestHost h, params string[] args) =>
        ProcessUnderTest.CallStatic(h, "ResolveExecutionSettings", ProcessUnderTest.ParseOptions(h, args))!;

    private static string Describe(DocfxTestHost h, object s) =>
        $"{h.Get<string>(s, "Profile")}|{h.Get<int>(s, "BuildParallelism")}|{h.Get<int>(s, "SampleParallelism")}|{h.Get<int>(s, "ProcessTimeoutMinutes")}|{h.Get<bool>(s, "ConcurrentDocfxVerification")}";

    private static void WithEnvironment(Dictionary<string, string?> values, Action action)
    {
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

    private static readonly Dictionary<string, string?> ClearedEnvironment = new()
    {
        ["DOCFX_DIGEST_EXECUTION_PROFILE"] = null,
        ["DOCFX_DIGEST_BUILD_PARALLELISM"] = null,
        ["DOCFX_DIGEST_SAMPLE_PARALLELISM"] = null,
        ["DOCFX_DIGEST_PROCESS_TIMEOUT_MINUTES"] = null
    };

    private static void ExecutionSettings(DocfxTestHost h)
    {
        var processors = Math.Max(1, Environment.ProcessorCount);
        var highCapacityParallelism = Math.Clamp(Math.Clamp(processors / 2, 4, 16), 1, Math.Min(processors, 16));
        var conservativeParallelism = Math.Min(2, processors);
        var detectedHigh = processors > 8 && GC.GetGCMemoryInfo().TotalAvailableMemoryBytes > 32L * 1024 * 1024 * 1024;
        WithEnvironment(ClearedEnvironment, () =>
        {
            var high = Settings(h, "--execution-profile", "high-capacity", "--verify-docfx-build");
            h.Equal($"high-capacity|{highCapacityParallelism}|{highCapacityParallelism}|30|True", Describe(h, high),
                "the high-capacity profile scales parallelism and verifies DocFX concurrently");
            h.Equal(processors, h.Get<int>(high, "LogicalProcessors"), "logical processors are reported");
            h.True(h.Get<long>(high, "AvailableMemoryBytes") > 0, "available memory is reported");
            h.Equal($"high-capacity|{highCapacityParallelism}|{highCapacityParallelism}|30|False", Describe(h, Settings(h, "--execution-profile", "high-capacity")),
                "concurrent DocFX verification also requires --verify-docfx-build");

            h.Equal($"conservative|{conservativeParallelism}|{conservativeParallelism}|30|False", Describe(h, Settings(h, "--execution-profile", "conservative", "--verify-docfx-build")),
                "the conservative profile keeps two runners and never verifies DocFX concurrently");

            var auto = Settings(h, "--execution-profile", "auto");
            h.Equal(detectedHigh ? "high-capacity" : "conservative", h.Get<string>(auto, "Profile"),
                "auto detects capacity from processors (> 8) and available memory (> 32 GiB)");
            h.Equal(h.Get<string>(auto, "Profile"), h.Get<string>(Settings(h), "Profile"), "no profile means auto");

            h.Equal($"conservative|1|3|7|False", Describe(h, Settings(h, "--execution-profile", "conservative", "--build-parallelism", "1", "--sample-parallelism", "3", "--process-timeout-minutes", "7")),
                "explicit parallelism and timeout options win");
        });
    }

    private static void EnvironmentOverrides(DocfxTestHost h)
    {
        var processors = Math.Max(1, Environment.ProcessorCount);
        WithEnvironment(new Dictionary<string, string?>
        {
            ["DOCFX_DIGEST_EXECUTION_PROFILE"] = "conservative",
            ["DOCFX_DIGEST_BUILD_PARALLELISM"] = "1",
            ["DOCFX_DIGEST_SAMPLE_PARALLELISM"] = "1",
            ["DOCFX_DIGEST_PROCESS_TIMEOUT_MINUTES"] = "12"
        }, () =>
        {
            h.Equal("conservative|1|1|12|False", Describe(h, Settings(h)), "environment variables supply profile, parallelism, and timeout");
            h.Equal($"high-capacity|{Math.Min(2, processors)}|1|12|False", Describe(h, Settings(h, "--execution-profile", "high-capacity", "--build-parallelism", "2")),
                "options take precedence over environment variables");
        });

        // The CLI rejects out-of-range options, so only environment values reach the clamps.
        WithEnvironment(new Dictionary<string, string?>
        {
            ["DOCFX_DIGEST_EXECUTION_PROFILE"] = "conservative",
            ["DOCFX_DIGEST_BUILD_PARALLELISM"] = "999",
            ["DOCFX_DIGEST_SAMPLE_PARALLELISM"] = "999",
            ["DOCFX_DIGEST_PROCESS_TIMEOUT_MINUTES"] = "999"
        }, () =>
        {
            var max = Math.Min(processors, 16);
            h.Equal($"conservative|{max}|{max}|180|False", Describe(h, Settings(h)),
                "environment parallelism is clamped to the processor count and 16, and the timeout to 180 minutes");
        });

        WithEnvironment(new Dictionary<string, string?>
        {
            ["DOCFX_DIGEST_EXECUTION_PROFILE"] = "conservative",
            ["DOCFX_DIGEST_BUILD_PARALLELISM"] = "zero",
            ["DOCFX_DIGEST_SAMPLE_PARALLELISM"] = "0",
            ["DOCFX_DIGEST_PROCESS_TIMEOUT_MINUTES"] = "-5"
        }, () =>
        {
            var conservative = Math.Min(2, processors);
            h.Equal($"conservative|{conservative}|{conservative}|30|False", Describe(h, Settings(h)),
                "non-numeric and non-positive environment values fall back to the profile defaults");
        });
    }

    private static void PermissionGuard(DocfxTestHost h)
    {
        var temp = Path.GetTempPath();
        string Refusal(ProcessUnderTest runner, string permission)
        {
            try
            {
                runner.Run(Missing, "", temp, permission: permission);
                return "allowed";
            }
            catch (InvalidOperationException ex)
            {
                return ex.Message;
            }
        }

        var fast = ProcessUnderTest.ForOptions(h, ProcessUnderTest.ParseOptions(h), TimeSpan.FromMinutes(1));
        var expectations = new (string Permission, string Option)[]
        {
            ("NoBuild", "an explicit build option"),
            ("MsBuildEval", "--run-action-inventory, --build-api-model, or --validate-samples"),
            ("BuildApiModel", "--build-api-model"),
            ("SampleCompile", "--validate-samples"),
            ("DocfxBuild", "--verify-docfx-build"),
            ("GitHubSearch", "--search-examples")
        };
        foreach (var (permission, option) in expectations)
        {
            var message = Refusal(fast, permission);
            h.Contains($"was blocked by the no-build guard (permission '{permission}')", message, $"the fast path refuses {permission}");
            h.Contains($"Enable the matching option ({option}) to allow it.", message, $"the {permission} refusal names its option");
            h.Contains("must not run dotnet, msbuild, docfx, or gh", message, $"the {permission} refusal explains the fast-path contract");
        }

        var git = fast.Run(Missing, "--x", temp, permission: "Git");
        h.Equal(-1, git.ExitCode, "git is always allowed; a missing executable reports exit -1");
        h.Contains($"Failed to run '{Missing} --x':", git.StdErr, "a start failure names the command line");
        h.Equal("", git.StdOut, "a start failure has no standard output");

        void Allowed(string[] args, params string[] permissions)
        {
            var runner = ProcessUnderTest.ForOptions(h, ProcessUnderTest.ParseOptions(h, args), TimeSpan.FromMinutes(1));
            foreach (var p in expectations.Select(e => e.Permission).Append("Git"))
            {
                var allowed = Refusal(runner, p) == "allowed";
                h.Equal(p == "Git" || permissions.Contains(p), allowed, $"{string.Join(' ', args)} -> {p}");
            }
        }

        Allowed(["--build-api-model"], "BuildApiModel", "MsBuildEval");
        Allowed(["--validate-samples"], "SampleCompile", "MsBuildEval");
        Allowed(["--verify-docfx-build"], "DocfxBuild");
        Allowed(["--run-action-inventory"], "MsBuildEval");
        Allowed(["--search-examples"], "GitHubSearch");
        Allowed(["--build-api-model", "--validate-samples", "--verify-docfx-build", "--search-examples"],
            "BuildApiModel", "SampleCompile", "DocfxBuild", "MsBuildEval", "GitHubSearch");
    }

    private static void Accounting(DocfxTestHost h)
    {
        var temp = Path.GetTempPath();
        var runner = ProcessUnderTest.Create(h, ["Git"], TimeSpan.FromMinutes(1), quiet: true);
        var initial = runner.Counts();
        h.True(new[] { "dotnet", "msbuild", "docfx", "gh", "git" }.All(initial.ContainsKey) && initial.Values.All(v => v == 0),
            "a new run starts with every tracked tool at zero");

        runner.Run(Path.Combine(temp, "GIT.EXE"), "", temp, permission: "Git");
        runner.Run(Path.Combine(temp, Missing, "git"), "", temp, permission: "Git");
        try { runner.Run("dotnet", "", temp, permission: "SampleCompile"); } catch (InvalidOperationException) { }
        runner.Run(Missing + ".cmd", "", temp, permission: "Git");
        runner.Run("", "", temp, permission: "Git");
        runner.Run(".exe", "", temp, permission: "Git");
        var counts = runner.Counts();
        h.Equal(2, counts["git"], "process keys use the lower-cased file name without directory or extension");
        h.Equal(1, counts["dotnet"], "a refused process is still counted");
        h.Equal(1, counts[Missing], "an untracked tool gets its own key");
        h.Equal(1, counts[""], "an empty file name keeps the empty key");
        h.Equal(1, counts[".exe"], "a file name without a stem keeps the original name");

        var snapshot = runner.Counts();
        snapshot["git"] = 99;
        h.Equal(2, runner.Counts()["git"], "a count snapshot is a copy");
        h.True(runner.Counts().Comparer.Equals("GIT", "git"), "count snapshots compare tool names case-insensitively");

        var fresh = ProcessUnderTest.ForOptions(h, ProcessUnderTest.ParseOptions(h), TimeSpan.FromMinutes(1));
        h.Equal(0, fresh.Counts()["git"], "configuring a new run resets the accounting");
        if (ProcessUnderTest.Extracted(h))
        {
            h.Equal(2, runner.Counts()["git"], "a new run's runner does not clear an earlier run's accounting");
        }
    }

    private static void ProgressRendering(DocfxTestHost h)
    {
        var loud = ProcessUnderTest.Create(h, ["Git"], TimeSpan.FromMinutes(1), quiet: false);
        var progress = loud.Progress("API build", "2 project(s)");
        var redirected = Console.IsErrorRedirected;
        string Marker(string plain, string color) => redirected ? plain : $"\u001b[{color}m{plain}\u001b[0m";

        var lines = ProcessUnderTest.CaptureConsoleError(() =>
        {
            loud.WriteProgress("pending", progress, 41, TimeSpan.FromSeconds(3), TimeSpan.Zero, null);
            loud.WriteProgress("working", progress, 41, TimeSpan.FromSeconds(65), TimeSpan.FromSeconds(4), "  \u001b[32mRestoring\u001b[0m   packages\t now ");
            loud.WriteProgress("completed", progress, 41, TimeSpan.FromHours(1) + TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(1), " ");
            loud.WriteProgress("failed", progress, 41, TimeSpan.FromSeconds(9), TimeSpan.FromSeconds(2), "exit 3");
        }).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        h.Equal(4, lines.Length, "every state prints one line when progress is not quiet");
        h.Equal("  [ ] API build | 2 project(s) | pid 41 | elapsed 00:03", lines[0], "pending has no idle time and no status");
        h.Equal($"  {Marker("[ ]", "33")} API build | 2 project(s) | pid 41 | elapsed 01:05 | last output 00:04 ago | current: Restoring packages now", lines[1],
            "working reports idle time and the sanitized current output");
        h.Equal($"  {Marker("[✓]", "32")} API build | 2 project(s) | pid 41 | elapsed 01:00:02 | last output 00:01 ago", lines[2],
            "elapsed time switches to hours after one hour; blank status is omitted");
        h.Equal($"  {Marker("[x]", "31")} API build | 2 project(s) | pid 41 | elapsed 00:09 | last output 00:02 ago | current: exit 3", lines[3],
            "failed reports its reason");

        var quiet = ProcessUnderTest.Create(h, ["Git"], TimeSpan.FromMinutes(1), quiet: true);
        var quietLines = ProcessUnderTest.CaptureConsoleError(() =>
        {
            quiet.WriteProgress("pending", progress, 7, TimeSpan.Zero, TimeSpan.Zero, null);
            quiet.WriteProgress("working", progress, 7, TimeSpan.Zero, TimeSpan.Zero, "busy");
            quiet.WriteProgress("completed", progress, 7, TimeSpan.Zero, TimeSpan.Zero, null);
            quiet.WriteProgress("failed", progress, 7, TimeSpan.Zero, TimeSpan.Zero, "exit 1");
        }).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        h.Equal(2, quietLines.Length, "quiet progress suppresses pending and working lines but keeps terminal states");
        h.Contains("pid 7", quietLines[0], "quiet progress still reports completion");

        var longText = new string('a', 200);
        h.Equal(new string('a', 180) + "...", (string)ProcessUnderTest.CallStatic(h, "SanitizeProgressText", longText)!, "status text is truncated to 180 characters");
        h.Equal(new string('a', 180), (string)ProcessUnderTest.CallStatic(h, "SanitizeProgressText", new string('a', 180))!, "status text of exactly 180 characters is kept");
        h.Equal("00:00", (string)ProcessUnderTest.CallStatic(h, "FormatElapsed", TimeSpan.Zero)!, "elapsed time under an hour uses minutes and seconds");
        // hh renders the hours component; process timeouts cap a run at 180 minutes, so a day is never reached.
        h.Equal("01:00:00", (string)ProcessUnderTest.CallStatic(h, "FormatElapsed", TimeSpan.FromHours(25))!, "elapsed time over a day renders only the hours component");
        h.Equal(redirected ? "[m]" : "\u001b[35m[m]\u001b[0m", (string)ProcessUnderTest.CallStatic(h, "ColorizeProgressMarker", "[m]", "35")!,
            "markers are colored only when standard error is a terminal");
    }

    private static void LifecycleHelpers(DocfxTestHost h)
    {
        // Killing a Process without an associated OS process throws; process ownership cleanup is best effort.
        ProcessUnderTest.CallStatic(h, "TryKillProcess", new Process());
        h.True(true, "killing an unstarted process is swallowed");

        var state = h.New(ProcessUnderTest.Model(h, "ProcessProgressState"));
        Thread.Sleep(20);
        h.True(h.Get<TimeSpan>(state, "TimeSinceLastOutput") >= TimeSpan.FromMilliseconds(15), "idle time grows from construction");
        h.InvokeInstance(state, "Record", "   ");
        var blank = h.InvokeInstance(state, "Snapshot")!;
        h.Equal(null, (string?)blank.GetType().GetField("Item2")!.GetValue(blank), "blank output lines do not replace the last output");
        h.InvokeInstance(state, "Record", "building widget");
        var snapshot = h.InvokeInstance(state, "Snapshot")!;
        h.Equal("building widget", (string?)snapshot.GetType().GetField("Item2")!.GetValue(snapshot), "the last non-blank output line is tracked");
        h.True((TimeSpan)snapshot.GetType().GetField("Item1")!.GetValue(snapshot)! < TimeSpan.FromSeconds(5), "recording output resets the idle time");
        h.True(h.Get<TimeSpan>(state, "TimeSinceLastOutput") < TimeSpan.FromSeconds(5), "idle time reflects the last recorded output");
    }
}
