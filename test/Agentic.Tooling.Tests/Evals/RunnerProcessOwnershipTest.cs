using System.Diagnostics;
using System.Text.Json.Nodes;
using Agentic.Evals;
using Agentic.Tooling.Tests.Skills;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests.Evals;

/// <summary>
/// Windows ownership of the whole runner process tree (the <c>validate-windows</c> CI job). A descendant that outlives
/// its launcher is terminated before completion is reported, a process outside the job survives, and concurrent .NET
/// builds in isolated arms leave no shared build server holding their workspace. Ported from
/// <c>test-windows-process-ownership.ps1</c>.
/// </summary>
[Trait("Category", "Integration")]
public sealed class RunnerProcessOwnershipTest(ITestOutputHelper output) : Test(output)
{
    [Fact]
    public void Complete_ShouldTerminateSurvivingDescendantsAndKeepTheLauncherResult()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Job Object ownership is Windows-specific; elsewhere the tree is killed directly.");
        using var scratch = new TempDirectory();
        using var unrelated = Process.Start(new ProcessStartInfo(FakeProcess.Executable, ["--sleep", "90000"]) { UseShellExecute = false, CreateNoWindow = true })!;
        try
        {
            var pidFile = scratch.File("descendant.pid");
            using var child = RunnerChildProcess.Start(FakeProcess.Executable, ["--spawn-sleeper-pid", pidFile, "60000", "--exit", "3"],
                scratch.Path, scratch.File("stdout"), scratch.File("stderr"), timeoutSeconds: 30);
            Assert.True(child.Process.WaitForExit(15000), "the launcher exits while its descendant keeps running");
            using var descendant = Process.GetProcessById(int.Parse(File.ReadAllText(pidFile), System.Globalization.CultureInfo.InvariantCulture));
            Assert.False(descendant.HasExited);

            Assert.Equal(3, child.Complete());
            Assert.Equal(3, child.Complete());
            Assert.False(child.TimedOut);
            Assert.True(descendant.WaitForExit(5000), "an owned descendant exits before completion is reported");
            Assert.True(child.TerminationObserved && child.OutputDrainCompleted);
            Assert.False(unrelated.HasExited, "terminating the job leaves a process outside it running");
        }
        finally
        {
            if (!unrelated.HasExited) unrelated.Kill();
        }
    }

    [Fact]
    public void Complete_ShouldReportTheActualWatchdogDeadline()
    {
        using var scratch = new TempDirectory();
        using var child = RunnerChildProcess.Start(FakeProcess.Executable, ["--sleep", "60000"], scratch.Path, scratch.File("stdout"), scratch.File("stderr"),
            timeoutSeconds: 1, phase: "runner-cli");

        Assert.Equal(0, RunnerChildProcess.WaitAny([child], cancellationToken: TestContext.Current.CancellationToken));
        Assert.Null(child.Complete());

        Assert.True(child.TimedOut);
        Assert.Matches("^runner-cli watchdog deadline reached at ", child.TerminationReason);
        Assert.True(child.TerminationObserved && child.OutputDrainCompleted);
    }

    [Fact]
    public async Task ConcurrentIsolatedBuilds_ShouldLeaveNoBuildServerHoldingTheWorkspace()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Locked build outputs are the Windows failure this guards.");
        var root = Directory.CreateTempSubdirectory("agentic-process-ownership-").FullName;
        var children = new List<RunnerChildProcess>();
        try
        {
            var sdk = await SkillScript.RunAsync("dotnet", ["--version"], root, null, TestContext.Current.CancellationToken);
            var framework = $"net{sdk.Stdout.Trim().Split('.')[0]}.0";
            var iteration = Path.Combine(root, "iteration-1");
            foreach (var (configuration, peer) in new[] { ("with_skill", "without_skill"), ("without_skill", "with_skill") })
            {
                var run = TestRun.Create(iteration, "ownership", configuration);
                var environment = RunnerEnvironment.CreateShellEnvironment(RunnerContracts.ResolveRunContract(run.Path));
                Assert.Equal("1", environment["MSBUILDDISABLENODEREUSE"]);
                Assert.Equal("0", environment["DOTNET_CLI_USE_MSBUILD_SERVER"]);
                Assert.Equal("false", environment["UseSharedCompilation"]);
                Assert.True(Path.EndsInDirectorySeparator(environment["NUGET_PACKAGES"]));
                EvalPaths.WriteJsonFile(Path.Combine(run.Root, "environment.json"), new JsonObject(environment.Select(p => KeyValuePair.Create(p.Key, (JsonNode?)p.Value))));
                File.WriteAllText(Path.Combine(run.Repo, "fixture.csproj"),
                    $"<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>{framework}</TargetFramework><Deterministic>true</Deterministic><ContinuousIntegrationBuild>true</ContinuousIntegrationBuild><NuGetAudit>false</NuGetAudit></PropertyGroup></Project>");
                File.WriteAllText(Path.Combine(run.Repo, "Fixture.cs"), "public sealed class Fixture {}");
                File.WriteAllText(Path.Combine(run.Repo, "NuGet.Config"), "<configuration><packageSources><clear /></packageSources></configuration>");
                // Both arms apply their isolated environment, then start restore and build together.
                var script = $$"""
                    $isolated = Get-Content -LiteralPath '{{Path.Combine(run.Root, "environment.json")}}' -Raw | ConvertFrom-Json -AsHashtable
                    foreach ($name in $isolated.Keys) { [Environment]::SetEnvironmentVariable($name, $isolated[$name]) }
                    Set-Content -LiteralPath '{{Path.Combine(run.Root, "building")}}' -Value 'true'
                    $clock = [Diagnostics.Stopwatch]::StartNew()
                    while (-not (Test-Path -LiteralPath '{{Path.Combine(iteration, "ownership", peer, "building")}}')) {
                        if ($clock.Elapsed.TotalSeconds -gt 15) { exit 8 }
                        Start-Sleep -Milliseconds 50
                    }
                    dotnet restore --configfile NuGet.Config
                    if ($LASTEXITCODE) { exit $LASTEXITCODE }
                    dotnet build --no-restore
                    exit $LASTEXITCODE
                    """;
                children.Add(RunnerChildProcess.Start(RunnerEnvironment.ResolvePowerShellPath(), ["-NoProfile", "-NonInteractive", "-Command", script],
                    run.Repo, Path.Combine(run.Root, "stdout"), Path.Combine(run.Root, "stderr"), timeoutSeconds: 120));
            }

            foreach (var build in children)
            {
                Assert.True(build.Complete() == 0 && build.CleanupFailures.Count == 0,
                    $"Concurrent .NET restore/build failed: {File.ReadAllText(build.StdoutPath)} {File.ReadAllText(build.StderrPath)}");
            }

            Assert.All(new[] { "with_skill", "without_skill" }, configuration =>
                Assert.True(File.Exists(Path.Combine(iteration, "ownership", configuration, "repo", "bin", "Debug", framework, "fixture.dll")), $"{configuration} built its assembly"));

            foreach (var build in children) build.Dispose();
            children.Clear();
            Directory.Delete(root, recursive: true);
            Assert.False(Directory.Exists(root), "parallel builds left the workspace locked");
        }
        finally
        {
            foreach (var child in children)
            {
                child.Complete("test cleanup");
                child.Dispose();
            }

            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }
}
