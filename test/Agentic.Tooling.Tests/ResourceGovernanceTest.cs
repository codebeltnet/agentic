using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text.Json;
using Agentic.Evals;
using Agentic.Tooling.Execution;
using Agentic.Tooling.Tests.Evals;
using Agentic.Tooling.Tests.Skills;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests;

/// <summary>
/// The concurrency defaults of <see cref="ResourceBudget"/> for hosts of any size, and the exemption from Windows background
/// throttling that <see cref="BackgroundThrottling"/> gives a whole process tree. No assertion depends on timing or load.
/// </summary>
public sealed class ResourceGovernanceTest(ITestOutputHelper output) : Test(output)
{
    private const long GiB = 1L << 30;

    [Fact]
    public void Budget_ShouldGrowWithProcessorsAndLeaveHeadroomForChildProcesses()
    {
        var previousWorkers = 0;
        var previousSuites = 0;
        for (var processors = 1; processors <= 256; processors++)
        {
            var workers = ResourceBudget.Workers(processors, 1024 * GiB);
            var suites = ResourceBudget.Suites(processors, 1024 * GiB, ResourceBudget.DefaultConcurrency(processors), suites: 100);

            Assert.InRange(workers, Math.Max(1, previousWorkers), Math.Max(1, processors - 1));
            Assert.InRange(suites, Math.Max(1, previousSuites), Math.Max(1, processors / ResourceBudget.ProcessorsPerSuiteFloor));
            previousWorkers = workers;
            previousSuites = suites;
        }

        Assert.True(previousWorkers > 32, "a large host is not held to a fixed ceiling");
        Assert.Equal(8, ResourceBudget.Workers(24, 128 * GiB));
        Assert.True(ResourceBudget.Workers(4, 16 * GiB) > 1, "a CI-sized host does not run its tests serially");
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 1)]
    [InlineData(3, 2)]
    [InlineData(4, 3)]
    public void Budget_ShouldKeepOneProcessorFreeOnASmallHostThatHasMoreThanOne(int processors, int expected)
    {
        Assert.Equal(expected, ResourceBudget.Workers(processors, 16 * GiB));
        Assert.Equal(1, ResourceBudget.Suites(processors, 16 * GiB, ResourceBudget.DefaultConcurrency(processors), suites: 5));
        Assert.Equal(1, ResourceBudget.Workers(processors, GiB / 2));
    }

    [Fact]
    public void Budget_ShouldFitTheAvailableMemoryOnAnyHost()
    {
        foreach (var memory in new[] { 0, GiB, 2 * GiB, 4 * GiB, 8 * GiB, 64 * GiB })
        {
            Assert.InRange(ResourceBudget.Workers(64, memory), 1, Math.Max(1, memory / ResourceBudget.MemoryPerWorkerBytes));
            Assert.InRange(ResourceBudget.Suites(64, memory, maxConcurrency: 16, suites: 5), 1, Math.Max(1, memory / ResourceBudget.MemoryPerSuiteBytes));
        }

        Assert.True(ResourceBudget.Workers(64, 2 * GiB) < ResourceBudget.Workers(64, 64 * GiB), "scarce memory lowers the worker budget");
    }

    [Theory]
    [InlineData(64, 1, 5, 1)]
    [InlineData(64, 3, 5, 3)]
    [InlineData(64, 16, 2, 2)]
    [InlineData(4, 16, 5, 1)]
    public void Suites_ShouldNotExceedTheRequestTheWorkOrTheHost(int processors, int maxConcurrency, int suites, int expected) =>
        Assert.Equal(expected, ResourceBudget.Suites(processors, 128 * GiB, maxConcurrency, suites));

    [Theory]
    [InlineData("12", 12)]
    [InlineData("0", null)]
    [InlineData("-1", null)]
    [InlineData("many", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void RequestedTestThreads_ShouldAcceptOnlyAPositiveNumber(string? value, int? expected) =>
        Assert.Equal(expected, ResourceBudget.RequestedTestThreads(value));

    [Fact]
    public void WithTestThreads_ShouldLimitTheHostUnlessTheCallerDid()
    {
        Assert.Equal(["--filter-class", "X", "--max-threads", "6"], ResourceBudget.WithTestThreads(["--filter-class", "X"], 6));
        foreach (string[] arguments in new string[][] { ["--max-threads", "2"], ["--max-threads=2x"], ["--MAX-THREADS:unlimited"], ["-max-threads", "2"] })
        {
            Assert.Equal(arguments, ResourceBudget.WithTestThreads(arguments, 6));
        }
    }

    /// <summary>What a test does with processes: an owned child in its own job, and a grandchild nobody here started.</summary>
    [Fact]
    [Trait("Category", "Integration")]
    public async Task ProcessTree_ShouldBeExemptFromBackgroundThrottlingWithoutChangingItsPriority()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 16299))
        {
            Assert.Null(BackgroundThrottling.OptOutProcessTree());
            return;
        }

        using var self = Process.GetCurrentProcess();
        // The host asked once, when it started, so its answer counts here and not a policy that changed since.
        if (BackgroundThrottling.OptOutProcessTree() is { } limitation)
        {
            Assert.Contains(limitation.Reason, new[] { BackgroundThrottling.ExplicitPolicy(true, false), BackgroundThrottling.ExplicitPolicy(false, true) });
            Assert.False(BackgroundThrottling.IsOptedOut(self), "a configured preference for efficiency is kept");
            return;
        }

        SkipUnlessThisHostGrantsAndReportsTheExemption();
        BackgroundThrottling.Initialize("test host");
        Assert.True(BackgroundThrottling.IsOptedOut(self), "the test host opted itself out, and asking again changes nothing");

        using var temp = new TempDirectory();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var childPid = temp.File("child.pid");
        var grandchildPid = temp.File("grandchild.pid");
        var tree = ChildProcess.RunAsync(
            new ChildProcessRequest(FakeProcess.Executable, ["--spawn-sleeper-pid", grandchildPid, "60000", "--write-pid", childPid, "--sleep", "60000"], temp.Path),
            (_, _) => { }, null, stop.Token);
        try
        {
            foreach (var pidFile in new[] { childPid, grandchildPid })
            {
                await UntilAsync(() => File.Exists(pidFile), $"{Path.GetFileName(pidFile)} is written");
                using var process = Process.GetProcessById(int.Parse(await File.ReadAllTextAsync(pidFile, stop.Token), CultureInfo.InvariantCulture));
                await UntilAsync(() => BackgroundThrottling.IsOptedOut(process), $"the process of {Path.GetFileName(pidFile)} is exempt");
                Assert.Equal(self.PriorityClass, process.PriorityClass);
                Assert.Equal(self.ProcessorAffinity, process.ProcessorAffinity);
            }
        }
        finally
        {
            await stop.CancelAsync();
            await tree;
        }
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    public void ExplicitPolicy_ShouldKeepAConfiguredPreferenceForEfficiency(bool energySaverIsOn, bool processIsThrottled, bool expected) =>
        Assert.Equal(expected, BackgroundThrottling.ExplicitPolicy(energySaverIsOn, processIsThrottled) is { Length: > 0 });

    [Fact]
    public void Warning_ShouldReportAFailureAlwaysAndARespectedPreferenceOnlyOnRequest()
    {
        var failure = new BackgroundThrottling.Limitation("refused", IsFailure: true);
        var preference = new BackgroundThrottling.Limitation("energy saver", IsFailure: false);

        Assert.Equal("[WARN] agentic | refused", BackgroundThrottling.Warning("agentic", failure, reportPolicy: false));
        Assert.Equal("[WARN] agentic-tooling | energy saver", BackgroundThrottling.Warning("agentic-tooling", preference, reportPolicy: true));
        Assert.Null(BackgroundThrottling.Warning("agentic", preference, reportPolicy: false));
        Assert.Null(BackgroundThrottling.Warning("agentic", null, reportPolicy: true));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RepositoryTooling_ShouldExemptItsProcessTree()
    {
        SkipUnlessThisHostGrantsAndReportsTheExemption();
        using var temp = new TempDirectory();
        var hold = Directory.CreateDirectory(temp.File("hold")).FullName;
        await File.WriteAllTextAsync(temp.File("items.json"), JsonSerializer.Serialize(new
        {
            schema = "codebeltnet/agentic/parallel-items/1",
            items = new[] { new { name = "held", steps = new[] { new { command = new[] { FakeProcess.Executable } } } } },
        }), TestContext.Current.CancellationToken);

        using var tool = await StartOutsideThisTreeAsync(Path.Combine(AppContext.BaseDirectory, "agentic-tooling.exe"),
            $"run-parallel --items \"{temp.File("items.json")}\" --out \"{temp.File("out")}\"", temp.Path, hold);
        using var child = await HeldProcessAsync(hold, "agentic-fake-process");

        Assert.True(BackgroundThrottling.IsOptedOut(tool));
        await UntilAsync(() => BackgroundThrottling.IsOptedOut(child), "the child of the tool is exempt");
        await ReleaseAsync(hold, tool);
        Directory.Delete(hold, recursive: true);
    }

    /// <summary>
    /// The entry point governs the process whatever the arguments name, even a command that does not exist (yet), and the
    /// output stays exactly the command's own. The commands end within milliseconds, so a startup hook of the .NET runtime
    /// holds the published program at its end until this test has inspected it.
    /// </summary>
    [Theory]
    [InlineData("--version")]
    [InlineData("version")]
    [InlineData("a-command-of-the-future")]
    [Trait("Category", "Integration")]
    public async Task PublishedCli_ShouldBeExemptWhateverItDispatches(string command)
    {
        SkipUnlessThisHostGrantsAndReportsTheExemption();
        using var temp = new TempDirectory();
        var hold = Directory.CreateDirectory(temp.File("hold")).FullName;
        var pipeName = $"agentic-hold-{Guid.NewGuid():N}";
        await using var gate = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        using var shell = await StartOutsideThisTreeAsync(Path.Combine(Environment.SystemDirectory, "cmd.exe"),
            $"/d /s /c \"\"{Agentic}\" {command} > \"{temp.File("output.txt")}\" 2>&1\"", temp.Path, hold, holdPipe: pipeName);
        using (var cli = await WaitForHeldCliAsync(gate))
        {
            Assert.False(cli.HasExited, "the startup hook holds the real CLI until the test releases it");
            Assert.True(BackgroundThrottling.IsOptedOut(cli), $"'agentic {command}' is exempt");
            Assert.False(BackgroundThrottling.IsOptedOut(shell), "the exemption is its own, not that of its parent");
            await ReleaseHeldCliAsync(gate, shell);
        }

        var expected = await SkillScript.RunAsync(Agentic, [command], temp.Path, null, TestContext.Current.CancellationToken);
        Assert.Equal(Lines(expected.Stdout + "\n" + expected.Stderr), Lines(await File.ReadAllTextAsync(temp.File("output.txt"), TestContext.Current.CancellationToken)));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task StartupHook_ShouldExitPromptlyWhenTheTestClosesThePipeWithoutReleasing()
    {
        SkipUnlessThisHostGrantsAndReportsTheExemption();
        using var temp = new TempDirectory();
        var hold = Directory.CreateDirectory(temp.File("hold")).FullName;
        var pipeName = $"agentic-hold-{Guid.NewGuid():N}";
        Process cli;
        Process shell;
        await using (var gate = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous))
        {
            shell = await StartOutsideThisTreeAsync(Path.Combine(Environment.SystemDirectory, "cmd.exe"),
                $"/d /s /c \"\"{Agentic}\" --version > \"{temp.File("output.txt")}\" 2>&1\"", temp.Path, hold, holdPipe: pipeName);
            cli = await WaitForHeldCliAsync(gate);
            Assert.False(cli.HasExited, "the CLI is held while the pipe stays open");
        }

        using (shell)
        using (cli)
        {
            using var bounded = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            bounded.CancelAfter(TimeSpan.FromSeconds(10));
            await cli.WaitForExitAsync(bounded.Token);
            await shell.WaitForExitAsync(bounded.Token);
        }
    }

    /// <summary>
    /// Work that keeps processors busy and work that waits for Git get the same exemption, for as long as the CLI runs: a
    /// build server that stays behind for other programs goes back to the system.
    /// </summary>
    [Theory]
    [InlineData("--build-api-model", "dotnet")]
    [InlineData("--changed-only", "git")]
    [Trait("Category", "Integration")]
    public async Task PublishedCli_ShouldExemptItsProcessTreeOnlyWhileItRuns(string option, string program)
    {
        SkipUnlessThisHostGrantsAndReportsTheExemption();
        using var temp = new TempDirectory();
        var hold = Directory.CreateDirectory(temp.File("hold")).FullName;
        var repository = await DocfxRepositoryAsync(temp);

        using var cli = await StartOutsideThisTreeAsync(Agentic, $"docfx --repo-root \"{repository}\" {option}", repository, hold, StandIn(temp, program));
        using var child = await HeldProcessAsync(hold, program);
        using var server = await HeldProcessAsync(hold, "server");

        Assert.True(BackgroundThrottling.IsOptedOut(cli));
        await UntilAsync(() => BackgroundThrottling.IsOptedOut(child) && BackgroundThrottling.IsOptedOut(server), "the child and its server are exempt");

        await ReleaseAsync(hold, cli);
        Assert.False(BackgroundThrottling.IsOptedOut(server), "a process that outlives the run is system-managed again");
        Directory.Delete(hold, recursive: true);
        await server.WaitForExitAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>A CLI that this governed test host starts must not take the exemption from a server that its siblings still use.</summary>
    [Fact]
    [Trait("Category", "Integration")]
    public async Task PublishedCli_ShouldLeaveSurvivorsToTheAncestorThatGovernsItsTree()
    {
        SkipUnlessThisHostGrantsAndReportsTheExemption();
        using var temp = new TempDirectory();
        var hold = Directory.CreateDirectory(temp.File("hold")).FullName;
        var repository = await DocfxRepositoryAsync(temp);
        var start = new ProcessStartInfo(Agentic, ["docfx", "--repo-root", repository, "--changed-only"]) { WorkingDirectory = repository, CreateNoWindow = true };
        start.Environment["FAKE_PROCESS_HOLD"] = hold;
        start.Environment["PATH"] = StandIn(temp, "git") + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH");

        using var cli = Process.Start(start)!;
        using var child = await HeldProcessAsync(hold, "git");
        using var server = await HeldProcessAsync(hold, "server");
        await UntilAsync(() => BackgroundThrottling.IsOptedOut(child) && BackgroundThrottling.IsOptedOut(server), "the tree is exempt");

        await ReleaseAsync(hold, cli);
        await UntilAsync(() => BackgroundThrottling.IsOptedOut(server), "the ancestor still governs the server");
        Directory.Delete(hold, recursive: true);
        await server.WaitForExitAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task PublishedCli_ShouldKeepTheEfficiencyModeSomebodyChoseForIt()
    {
        SkipUnlessThisHostGrantsAndReportsTheExemption();
        using var temp = new TempDirectory();
        var hold = Directory.CreateDirectory(temp.File("hold")).FullName;
        var repository = await DocfxRepositoryAsync(temp);

        using var cli = await StartOutsideThisTreeAsync(Agentic, $"docfx --repo-root \"{repository}\" --changed-only", repository, hold, StandIn(temp, "git"), suspended: true);
        Scheduling.Set(cli, isThrottled: true);
        Scheduling.Resume(cli);
        using var child = await HeldProcessAsync(hold, "git");
        // The child starts it, so a CLI that governed its tree would have had both reported by now.
        using var server = await HeldProcessAsync(hold, "server");

        var states = $"CLI {Scheduling.Describe(cli)}, child {Scheduling.Describe(child)}, server {Scheduling.Describe(server)}";
        Assert.True(Scheduling.IsThrottled(cli), $"the choice is kept: {states}");
        Assert.False(BackgroundThrottling.IsOptedOut(child), $"and its children stay system-managed: {states}");
        Assert.False(BackgroundThrottling.IsOptedOut(server), $"and so do their children: {states}");
        await ReleaseAsync(hold, cli);
        Directory.Delete(hold, recursive: true);
    }

    /// <summary>
    /// An exemption that a program without a governed tree gave to the CLI covers only the CLI, because Windows does not pass
    /// it on. The CLI governs its descendants all the same, and leaves what it did not set as it was.
    /// </summary>
    [Fact]
    [Trait("Category", "Integration")]
    public async Task PublishedCli_ShouldGovernItsDescendantsWhenAnUnrelatedLauncherExemptedOnlyTheCli()
    {
        SkipUnlessThisHostGrantsAndReportsTheExemption();
        using var temp = new TempDirectory();
        var hold = Directory.CreateDirectory(temp.File("hold")).FullName;
        var repository = await DocfxRepositoryAsync(temp);

        using var cli = await StartOutsideThisTreeAsync(Agentic, $"docfx --repo-root \"{repository}\" --changed-only", repository, hold, StandIn(temp, "git"), suspended: true);
        Scheduling.Set(cli, isThrottled: false);
        Scheduling.Resume(cli);
        using var child = await HeldProcessAsync(hold, "git");
        using var server = await HeldProcessAsync(hold, "server");
        await UntilAsync(() => BackgroundThrottling.IsOptedOut(child) && BackgroundThrottling.IsOptedOut(server), "the child and its server are exempt");

        await ReleaseAsync(hold, cli);
        Assert.False(BackgroundThrottling.IsOptedOut(server), "a process that outlives the run is system-managed again");
        Directory.Delete(hold, recursive: true);
    }

    /// <summary>
    /// Windows may report a process late. Pausing the ancestor makes the nested CLI exempt its descendants first; a marker,
    /// started last and reported in order, then shows that the ancestor has read every report before the CLI ends.
    /// </summary>
    [Fact]
    [Trait("Category", "Integration")]
    public async Task RepositoryTooling_ShouldKeepASurvivorExemptThatANestedCliExemptedFirst()
    {
        SkipUnlessThisHostGrantsAndReportsTheExemption();
        using var temp = new TempDirectory();
        var hold = Directory.CreateDirectory(temp.File("hold")).FullName;
        var repository = await DocfxRepositoryAsync(temp);
        await File.WriteAllTextAsync(temp.File("steps.ps1"), $$"""
            function Wait-File($name) { while (-not (Test-Path "$PSScriptRoot/$name")) { Start-Sleep -Milliseconds 20 } }
            $PID | Set-Content "$PSScriptRoot/shell.tmp"; Move-Item "$PSScriptRoot/shell.tmp" "$PSScriptRoot/shell.pid"
            Wait-File start
            $cli = Start-Process '{{Agentic}}' 'docfx --repo-root "{{repository}}" --changed-only' -NoNewWindow -PassThru
            $cli.Id | Set-Content "$PSScriptRoot/cli.tmp"; Move-Item "$PSScriptRoot/cli.tmp" "$PSScriptRoot/cli.pid"
            Wait-File mark
            $env:FAKE_PROCESS_HOLD = $null
            & '{{FakeProcess.Executable}}' --write-pid "$PSScriptRoot/marker.pid" --wait-file "$PSScriptRoot/finish"
            """, TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(temp.File("items.json"), JsonSerializer.Serialize(new
        {
            schema = "codebeltnet/agentic/parallel-items/1",
            items = new[] { new { name = "nested", steps = new[] { new { command = new[] { "pwsh", "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", temp.File("steps.ps1") } } } } },
        }), TestContext.Current.CancellationToken);

        using var tool = await StartOutsideThisTreeAsync(Path.Combine(AppContext.BaseDirectory, "agentic-tooling.exe"),
            $"run-parallel --items \"{temp.File("items.json")}\" --out \"{temp.File("out")}\"", temp.Path, hold, StandIn(temp, "git"));
        try
        {
            using var shell = await HeldProcessAsync(temp.Path, "shell");
            Scheduling.Suspend(tool);
            await File.WriteAllTextAsync(temp.File("start"), string.Empty, TestContext.Current.CancellationToken);
            using var cli = await HeldProcessAsync(temp.Path, "cli");
            using var server = await HeldProcessAsync(hold, "server");
            await UntilAsync(() => BackgroundThrottling.IsOptedOut(server), "the nested CLI exempts its descendants");

            Scheduling.Resume(tool);
            await File.WriteAllTextAsync(temp.File("mark"), string.Empty, TestContext.Current.CancellationToken);
            using var marker = await HeldProcessAsync(temp.Path, "marker");
            await UntilAsync(() => BackgroundThrottling.IsOptedOut(marker), "the ancestor has read all reports");
            await ReleaseAsync(hold, cli);
            await UntilAsync(() => BackgroundThrottling.IsOptedOut(server), "the ancestor takes over the survivor");

            await File.WriteAllTextAsync(temp.File("finish"), string.Empty, TestContext.Current.CancellationToken);
            await tool.WaitForExitAsync(TestContext.Current.CancellationToken);
            Directory.Delete(hold, recursive: true);
        }
        finally
        {
            // A failure must not leave the tool, paused or waiting, behind.
            tool.Kill(entireProcessTree: true);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task PublishedCli_ShouldReturnSurvivorsToTheSystemOnCtrlC()
    {
        SkipUnlessThisHostGrantsAndReportsTheExemption();
        using var temp = new TempDirectory();
        var hold = Directory.CreateDirectory(temp.File("hold")).FullName;
        var repository = await DocfxRepositoryAsync(temp);
        using var cli = await StartOutsideThisTreeAsync(Agentic, $"docfx --repo-root \"{repository}\" --changed-only", repository, hold, StandIn(temp, "git"));
        using var child = await HeldProcessAsync(hold, "git");
        using var server = await HeldProcessAsync(hold, "server");
        await UntilAsync(() => BackgroundThrottling.IsOptedOut(server), "the server is exempt");

        // Only a process attached to the console of the CLI can press Ctrl+C there.
        const string script = """
            $console = Add-Type -Name Console -Namespace Native -PassThru -MemberDefinition '
              [DllImport("kernel32.dll")] public static extern bool FreeConsole();
              [DllImport("kernel32.dll")] public static extern bool AttachConsole(uint id);
              [DllImport("kernel32.dll")] public static extern bool SetConsoleCtrlHandler(IntPtr handler, bool add);
              [DllImport("kernel32.dll")] public static extern bool GenerateConsoleCtrlEvent(uint kind, uint group);'
            $null = $console::FreeConsole()
            if (-not ($console::AttachConsole([uint32]$env:TARGET) -and $console::SetConsoleCtrlHandler([IntPtr]::Zero, $true) -and $console::GenerateConsoleCtrlEvent(0, 0))) { exit 9 }
            """;
        var pressed = await SkillScript.RunAsync("pwsh", ["-NoProfile", "-NonInteractive", "-Command", script], temp.Path,
            new Dictionary<string, string> { ["TARGET"] = cli.Id.ToString(CultureInfo.InvariantCulture) }, TestContext.Current.CancellationToken);
        Assert.True(pressed.ExitCode == 0, pressed.Stderr);
        await cli.WaitForExitAsync(TestContext.Current.CancellationToken);

        Assert.False(server.HasExited);
        Assert.False(BackgroundThrottling.IsOptedOut(server), "an interrupted run gives the server back too");
        Directory.Delete(hold, recursive: true);
    }

    /// <summary>
    /// Both forms of the evaluation runner, the published assembly that a package ships and the file-based app, with a
    /// stand-in for a harness: no harness and no model runs.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("Category", "Integration")]
    public async Task EvalRunner_ShouldExemptTheHarnessItStartsAndItsDescendants(bool isPublishedAssembly)
    {
        SkipUnlessThisHostGrantsAndReportsTheExemption();
        await using var tools = new RunnerToolsFixture();
        await tools.InitializeAsync();
        if (isPublishedAssembly)
        {
            File.Copy(AgenticCli.BuildOutput, tools.Cli, overwrite: true);
        }

        using var temp = new TempDirectory();
        var hold = Directory.CreateDirectory(temp.File("hold")).FullName;
        var bin = Directory.CreateDirectory(temp.File("bin")).FullName;
        // The runner starts a harness with an environment of its own, so the shim carries the instruction to hold.
        await File.WriteAllTextAsync(Path.Combine(bin, "claude.cmd"), $"@set \"FAKE_PROCESS_HOLD={hold}\"\r\n@\"{FakeProcess.Executable}\"\r\n", TestContext.Current.CancellationToken);

        using var runner = await StartOutsideThisTreeAsync(DotnetHost.Resolve(), $"\"{tools.Cli}\" runner claude describe", temp.Path, temp.Path, bin);
        using var harness = await HeldProcessAsync(hold, "agentic-fake-process");
        using var descendant = await HeldProcessAsync(hold, "server");

        Assert.True(BackgroundThrottling.IsOptedOut(runner));
        await UntilAsync(() => BackgroundThrottling.IsOptedOut(harness) && BackgroundThrottling.IsOptedOut(descendant), "the harness and its descendant are exempt");
        await ReleaseAsync(hold, runner);
        Directory.Delete(hold, recursive: true);
    }

    private static string Agentic => Path.Combine(AppContext.BaseDirectory, "agentic.exe");

    private static string[] Lines(string text) => text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);

    private static async Task<string> DocfxRepositoryAsync(TempDirectory temp)
    {
        var repository = temp.File("repo");
        Directory.CreateDirectory(Path.Combine(repository, ".docfx"));
        Directory.CreateDirectory(Path.Combine(repository, "src", "Demo"));
        await File.WriteAllTextAsync(Path.Combine(repository, "src", "Demo", "Demo.csproj"),
            "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(repository, ".docfx", "docfx.json"),
            """{ "metadata": [ { "src": [ { "src": "../src", "files": [ "**/*.csproj" ] } ], "dest": "api" } ], "build": { "content": [ { "files": [ "*.md" ] } ], "dest": "_site" } }""", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(repository, ".docfx", "index.md"), "# Demo", TestContext.Current.CancellationToken);
        return repository;
    }

    private static void SkipUnlessThisHostGrantsAndReportsTheExemption()
    {
        Assert.SkipUnless(OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000), "Only Windows throttles background processes, and Windows 10 cannot report the exemption.");
        Assert.SkipWhen(OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000) && BackgroundThrottling.CurrentPolicy() is not null, "Windows energy saver or efficiency mode is on, which the exemption respects.");
    }

    /// <summary>
    /// Starts a program that is no descendant of this test host, whose own exemption would otherwise cover it: Windows
    /// Management Instrumentation creates processes outside the job of the caller. A <paramref name="suspended"/> program has
    /// not run yet, so what a test sets then is what the program finds when it starts.
    /// </summary>
    private static async Task<Process> StartOutsideThisTreeAsync(string executable, string arguments, string workingDirectory, string hold, string? firstOnPath = null, bool suspended = false, string? holdPipe = null)
    {
        const string script = """
            $ErrorActionPreference = 'Stop'
            $variables = Get-ChildItem Env: | ForEach-Object { "$($_.Name)=$($_.Value)" }
            if ($env:START_HOOK) { $variables += "DOTNET_STARTUP_HOOKS=$env:START_HOOK" }
            $properties = @{ ShowWindow = [uint16]0; EnvironmentVariables = [string[]]$variables }
            # CREATE_SUSPENDED. The instance has only the properties it is created with, so this cannot be added to it afterwards.
            if ($env:START_SUSPENDED) { $properties.CreateFlags = [uint32]4 }
            $startup = New-CimInstance -ClassName Win32_ProcessStartup -ClientOnly -Property $properties
            $created = Invoke-CimMethod -ClassName Win32_Process -MethodName Create -Arguments @{ CommandLine = $env:START_COMMAND; CurrentDirectory = $env:START_DIRECTORY; ProcessStartupInformation = $startup }
            if ($created.ReturnValue -ne 0) { throw "Win32_Process.Create returned $($created.ReturnValue)" }
            $created.ProcessId
            """;
        var environment = new Dictionary<string, string>
        {
            ["START_COMMAND"] = $"\"{executable}\" {arguments}",
            ["START_DIRECTORY"] = workingDirectory,
            ["START_SUSPENDED"] = suspended ? "1" : string.Empty,
            // Not under its real name, which would hold the PowerShell process below.
            ["START_HOOK"] = holdPipe is not null ? Path.ChangeExtension(FakeProcess.Executable, ".dll") : string.Empty,
            ["FAKE_PROCESS_HOLD"] = hold,
            ["FAKE_PROCESS_HOLD_PIPE"] = holdPipe ?? string.Empty,
        };
        if (firstOnPath is not null)
        {
            environment["PATH"] = firstOnPath + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH");
        }

        var started = await SkillScript.RunAsync("pwsh", ["-NoProfile", "-NonInteractive", "-Command", script], workingDirectory, environment, TestContext.Current.CancellationToken);
        Assert.True(started.ExitCode == 0, started.Stderr);
        var process = Process.GetProcessById(int.Parse(started.Stdout, CultureInfo.InvariantCulture));
        Assert.True(!suspended || Scheduling.IsSuspended(process), "the program waits to be resumed, so it has not read its scheduling yet");
        return process;
    }

    private static async Task<Process> WaitForHeldCliAsync(NamedPipeServerStream gate)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        await gate.WaitForConnectionAsync(timeout.Token);
        var pidBytes = new byte[sizeof(int)];
        await gate.ReadExactlyAsync(pidBytes, timeout.Token);
        return Process.GetProcessById(BinaryPrimitives.ReadInt32LittleEndian(pidBytes));
    }

    private static async Task ReleaseHeldCliAsync(NamedPipeServerStream gate, Process program)
    {
        await gate.WriteAsync(new byte[] { 1 }, TestContext.Current.CancellationToken);
        await gate.FlushAsync(TestContext.Current.CancellationToken);
        await program.WaitForExitAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>A directory with the fake process under the name of a program, to put first on the path.</summary>
    private static string StandIn(TempDirectory temp, string program)
    {
        var directory = Directory.CreateDirectory(temp.File("bin")).FullName;
        foreach (var file in Directory.EnumerateFiles(Path.GetDirectoryName(FakeProcess.Executable)!, "agentic-fake-process.*"))
        {
            File.Copy(file, Path.Combine(directory, Path.GetFileName(file)));
        }

        File.Copy(FakeProcess.Executable, Path.Combine(directory, program + ".exe"));
        return directory;
    }

    private static async Task<Process> HeldProcessAsync(string hold, string name)
    {
        var pidFile = Path.Combine(hold, name + ".pid");
        var processId = 0;
        await UntilAsync(() => TryReadPid(pidFile, out processId), $"{name} runs");
        return Process.GetProcessById(processId);
    }

    /// <summary>Windows can refuse to open a file for a moment after it was renamed into place.</summary>
    private static bool TryReadPid(string path, out int processId)
    {
        processId = 0;
        try
        {
            return File.Exists(path) && int.TryParse(File.ReadAllText(path), CultureInfo.InvariantCulture, out processId);
        }
        catch (IOException)
        {
            return false;
        }
    }

    private static async Task ReleaseAsync(string hold, Process program)
    {
        await File.WriteAllTextAsync(Path.Combine(hold, "release"), string.Empty, TestContext.Current.CancellationToken);
        await program.WaitForExitAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>Waits for a state another process or the operating system reports asynchronously.</summary>
    private static async Task UntilAsync(Func<bool> condition, string expectation)
    {
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(30), $"expected that {expectation}");
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }
    }

    /// <summary>What another program can do to a process: choose efficiency mode or full speed for it, and pause it.</summary>
    private static class Scheduling
    {
        private const int PowerThrottling = 4;
        private const uint ExecutionSpeed = 1;

        public static void Set(Process process, bool isThrottled)
        {
            var state = new State { Version = 1, ControlMask = ExecutionSpeed, StateMask = isThrottled ? ExecutionSpeed : 0 };
            Assert.True(SetProcessInformation(process.Handle, PowerThrottling, ref state, Marshal.SizeOf<State>()));
        }

        public static bool IsThrottled(Process process)
        {
            var state = new State { Version = 1 };
            return GetProcessInformation(process.Handle, PowerThrottling, ref state, Marshal.SizeOf<State>()) && (state.ControlMask & state.StateMask & ExecutionSpeed) != 0;
        }

        /// <summary>The raw masks that a failure needs to show who chose what: control 1 is a choice, state 1 is efficiency mode.</summary>
        public static string Describe(Process process)
        {
            var state = new State { Version = 1 };
            return GetProcessInformation(process.Handle, PowerThrottling, ref state, Marshal.SizeOf<State>())
                ? $"{process.ProcessName} {process.Id} (control {state.ControlMask}, state {state.StateMask}, started {process.StartTime:HH:mm:ss.fff})"
                : $"{process.Id} (error {Marshal.GetLastPInvokeError()})";
        }

        public static bool IsSuspended(Process process) =>
            process.Threads.Cast<ProcessThread>().All(thread => thread is { ThreadState: System.Diagnostics.ThreadState.Wait, WaitReason: ThreadWaitReason.Suspended });

        public static void Suspend(Process process) => Assert.Equal(0, NtSuspendProcess(process.Handle));

        public static void Resume(Process process) => Assert.Equal(0, NtResumeProcess(process.Handle));

        [StructLayout(LayoutKind.Sequential)]
        private struct State
        {
            public uint Version, ControlMask, StateMask;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetProcessInformation(IntPtr process, int kind, ref State value, int size);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetProcessInformation(IntPtr process, int kind, ref State value, int size);

        [DllImport("ntdll.dll")]
        private static extern int NtSuspendProcess(IntPtr process);

        [DllImport("ntdll.dll")]
        private static extern int NtResumeProcess(IntPtr process);
    }
}
