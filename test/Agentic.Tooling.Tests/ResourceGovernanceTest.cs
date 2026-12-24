using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Agentic.Tooling.Execution;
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
            Assert.Contains(limitation, new[] { BackgroundThrottling.ExplicitPolicy(true, false), BackgroundThrottling.ExplicitPolicy(false, true) });
            Assert.False(BackgroundThrottling.IsOptedOut(self), "a configured preference for efficiency is kept");
            return;
        }

        SkipUnlessThisHostGrantsAndReportsTheExemption();
        Assert.True(BackgroundThrottling.IsOptedOut(self), "the test host opted itself out");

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
    /// The published CLI asks for the exemption only for work that keeps processors busy, and only for as long as it runs:
    /// a build server that stays behind for other programs goes back to the system.
    /// </summary>
    [Theory]
    [InlineData("--build-api-model", "dotnet", true)]
    [InlineData("--changed-only", "git", false)]
    [Trait("Category", "Integration")]
    public async Task PublishedCli_ShouldExemptOnlyProcessorBoundOperationsAndOnlyWhileTheyRun(string option, string program, bool expected)
    {
        SkipUnlessThisHostGrantsAndReportsTheExemption();
        using var temp = new TempDirectory();
        var hold = Directory.CreateDirectory(temp.File("hold")).FullName;
        var repository = temp.File("repo");
        Directory.CreateDirectory(Path.Combine(repository, ".docfx"));
        Directory.CreateDirectory(Path.Combine(repository, "src", "Demo"));
        await File.WriteAllTextAsync(Path.Combine(repository, "src", "Demo", "Demo.csproj"),
            "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(repository, ".docfx", "docfx.json"),
            """{ "metadata": [ { "src": [ { "src": "../src", "files": [ "**/*.csproj" ] } ], "dest": "api" } ], "build": { "content": [ { "files": [ "*.md" ] } ], "dest": "_site" } }""", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(repository, ".docfx", "index.md"), "# Demo", TestContext.Current.CancellationToken);

        using var cli = await StartOutsideThisTreeAsync(Path.Combine(AppContext.BaseDirectory, "agentic.exe"),
            $"docfx --repo-root \"{repository}\" {option}", repository, hold, StandIn(temp, program));
        using var child = await HeldProcessAsync(hold, program);
        using var server = await HeldProcessAsync(hold, "server");

        Assert.Equal(expected, BackgroundThrottling.IsOptedOut(cli));
        if (expected)
        {
            await UntilAsync(() => BackgroundThrottling.IsOptedOut(child) && BackgroundThrottling.IsOptedOut(server), "the build and its server are exempt");
        }

        await ReleaseAsync(hold, cli);
        Assert.False(BackgroundThrottling.IsOptedOut(server), "a process that outlives the run is system-managed again");
        Directory.Delete(hold, recursive: true);
        await server.WaitForExitAsync(TestContext.Current.CancellationToken);
    }

    private static void SkipUnlessThisHostGrantsAndReportsTheExemption()
    {
        Assert.SkipUnless(OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000), "Only Windows throttles background processes, and Windows 10 cannot report the exemption.");
        Assert.SkipWhen(OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000) && BackgroundThrottling.CurrentPolicy() is not null, "Windows energy saver or efficiency mode is on, which the exemption respects.");
    }

    /// <summary>
    /// Starts a program that is no descendant of this test host, whose own exemption would otherwise cover it: Windows
    /// Management Instrumentation creates processes outside the job of the caller.
    /// </summary>
    private static async Task<Process> StartOutsideThisTreeAsync(string executable, string arguments, string workingDirectory, string hold, string? firstOnPath = null)
    {
        const string script = """
            $variables = Get-ChildItem Env: | ForEach-Object { "$($_.Name)=$($_.Value)" }
            $startup = New-CimInstance -ClassName Win32_ProcessStartup -ClientOnly -Property @{ ShowWindow = [uint16]0; EnvironmentVariables = [string[]]$variables }
            $created = Invoke-CimMethod -ClassName Win32_Process -MethodName Create -Arguments @{ CommandLine = $env:START_COMMAND; CurrentDirectory = $env:START_DIRECTORY; ProcessStartupInformation = $startup }
            if ($created.ReturnValue -ne 0) { throw "Win32_Process.Create returned $($created.ReturnValue)" }
            $created.ProcessId
            """;
        var environment = new Dictionary<string, string>
        {
            ["START_COMMAND"] = $"\"{executable}\" {arguments}",
            ["START_DIRECTORY"] = workingDirectory,
            ["FAKE_PROCESS_HOLD"] = hold,
        };
        if (firstOnPath is not null)
        {
            environment["PATH"] = firstOnPath + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH");
        }

        var started = await SkillScript.RunAsync("pwsh", ["-NoProfile", "-NonInteractive", "-Command", script], workingDirectory, environment, TestContext.Current.CancellationToken);
        Assert.True(started.ExitCode == 0, started.Stderr);
        return Process.GetProcessById(int.Parse(started.Stdout, CultureInfo.InvariantCulture));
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
}
