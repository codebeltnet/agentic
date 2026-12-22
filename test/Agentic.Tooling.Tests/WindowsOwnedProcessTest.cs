using System.Runtime.InteropServices;
using System.Text.Json;
using Agentic.Evals;
using Agentic.Tooling.Tests.Skills;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests;

/// <summary>
/// WindowsOwnedProcess serializes its starts with the runtime's private Process.Start lock (a recorded v0.14.0
/// compatibility exception) and refuses a runtime that does not expose it. These cases keep that dependency verified on
/// both supported runtimes: the test host (.NET 10, or .NET 11 where it rolls forward), and the built tool rolled forward
/// to the latest major runtime.
/// </summary>
[Trait("Category", "Integration")]
public class WindowsOwnedProcessTest : Test
{
    public WindowsOwnedProcessTest(ITestOutputHelper output) : base(output)
    {
    }

    [Fact]
    public void SerializesWithProcessStart_ShouldFindTheStartLockOnTheTestHostRuntime()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "WindowsOwnedProcess runs only on Windows.");
        Assert.SkipUnless(Environment.Version.Major is 10 or 11, $"{RuntimeInformation.FrameworkDescription} is not a runtime the start lock is verified for; Start refuses it.");

        Assert.True(WindowsOwnedProcess.SerializesWithProcessStart, $"{RuntimeInformation.FrameworkDescription} exposes the Process.Start lock");
    }

    [Fact]
    public async Task Start_ShouldUseTheCurrentDirectoryWhenTheStartInfoNamesNone()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "WindowsOwnedProcess runs only on Windows.");
        var ct = TestContext.Current.CancellationToken;
        var startInfo = new System.Diagnostics.ProcessStartInfo(FakeProcess.Executable)
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
        };
        startInfo.ArgumentList.Add("--stdout");
        startInfo.ArgumentList.Add("owned child");
        Assert.Equal(string.Empty, startInfo.WorkingDirectory);

        using var process = new WindowsOwnedProcess { StartInfo = startInfo };
        process.Start();
        var output = await process.StandardOutput.ReadToEndAsync(ct);
        await process.WaitForExitAsync(ct);

        Assert.Equal(0, process.ExitCode);
        Assert.Contains("owned child", output);
    }

    [Fact]
    public async Task HasDrainedPromptly_ShouldReportASurvivingDescendantUntilTheTreeHasEnded()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "WindowsOwnedProcess runs only on Windows.");
        var ct = TestContext.Current.CancellationToken;
        using var workspace = new TempDirectory();
        var startInfo = new System.Diagnostics.ProcessStartInfo(FakeProcess.Executable)
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
        };
        foreach (var argument in new[] { "--spawn-sleeper-pid", workspace.File("descendant.pid"), "60000" }) startInfo.ArgumentList.Add(argument);

        using var process = new WindowsOwnedProcess { StartInfo = startInfo };
        process.Start();
        await process.WaitForExitAsync(ct);

        Assert.False(process.HasDrainedPromptly(), "a descendant that outlives the root is never reported as ended");
        process.StopOwnedProcesses(10000);
        Assert.True(process.HasDrainedPromptly(), "the terminated tree has ended");
        Assert.Equal(0u, process.QueryAccounting().ActiveProcesses);
    }

    [Fact]
    public async Task Start_ShouldOwnAChildWhenTheToolRunsOnDotNet11()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "WindowsOwnedProcess runs only on Windows.");
        using var workspace = new TempDirectory();
        var workloads = workspace.File("workloads.json");
        await File.WriteAllTextAsync(workloads, JsonSerializer.Serialize(new
        {
            schema = "codebeltnet/agentic/workloads/1",
            workloads = new[] { new { name = "owned", audience = "maintainer", command = new[] { FakeProcess.Executable, "--stdout", "owned child" }, timeoutSeconds = 60 } },
        }), TestContext.Current.CancellationToken);
        var session = workspace.File("session");
        var tool = Path.Combine(AppContext.BaseDirectory, "agentic-tooling.dll");

        // measure starts its workload through ChildProcess, that is WindowsOwnedProcess, and records its own runtime.
        var run = await SkillScript.RunAsync("dotnet",
            ["exec", "--roll-forward", "LatestMajor", tool, "measure", "--workloads", workloads, "--repo-root", workspace.Path, "--out", session, "--runs", "1"],
            workspace.Path, null, TestContext.Current.CancellationToken);

        TestOutput.WriteLine(run.Stderr);
        using var environment = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(session, "environment.json"), TestContext.Current.CancellationToken));
        var runtime = environment.RootElement.GetProperty("harnessRuntime").GetString()!;
        Assert.SkipWhen(runtime.StartsWith(".NET 10.", StringComparison.Ordinal), "No .NET 11 or later runtime is installed; CI installs the STS runtime.");
        Assert.StartsWith(".NET 11.", runtime, StringComparison.Ordinal);
        Assert.Equal(0, run.ExitCode);
        using var result = JsonDocument.Parse((await File.ReadAllLinesAsync(Path.Combine(session, "runs.jsonl"), TestContext.Current.CancellationToken)).Single());
        Assert.Equal(0, result.RootElement.GetProperty("exitCode").GetInt32());
    }
}
