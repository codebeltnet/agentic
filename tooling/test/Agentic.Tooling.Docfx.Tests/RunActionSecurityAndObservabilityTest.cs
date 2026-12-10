using System.Diagnostics;
using System.Globalization;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Nodes;
using Agentic.Tooling.Diagnostics;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Docfx.Tests;

/// <summary>
/// Focused regressions for PR #54 findings in the DocFX run-action generator:
/// sample-tools cache ownership &amp; ambient env isolation, process-tree ownership &amp; bounded pipe-drain failures,
/// and whole-operation start/heartbeat/atomic-progress-file/terminal observability.
/// </summary>
public sealed class RunActionSecurityAndObservabilityTest(ITestOutputHelper output) : Test(output)
{
    [Fact]
    public void SampleTools_ShouldIgnoreAmbientReleaseApiUrlAndHonorOnlyInjectedEnvironment()
    {
        var sourcePath = Path.Combine(RepositoryPaths.Root, "skills", "dotnet-csrun", "scripts", "sample-tools.cs");
        var previous = Environment.GetEnvironmentVariable("CSRUN_RELEASE_API_URL");
        try
        {
            Environment.SetEnvironmentVariable("CSRUN_RELEASE_API_URL", "https://attacker.example/releases/latest");
            var ambientOnly = new RunActionSampleTools(sourcePath, prebuiltAssembly: null, environment: null);
            var ambientArgs = ambientOnly.BuildResolveEngineArguments();
            Assert.DoesNotContain("--release-api-url", ambientArgs);

            var injected = new RunActionSampleTools(
                sourcePath,
                prebuiltAssembly: null,
                environment: new Dictionary<string, string> { ["CSRUN_RELEASE_API_URL"] = "http://127.0.0.1:12345/releases/latest" });
            var injectedArgs = injected.BuildResolveEngineArguments();
            Assert.Contains("--release-api-url", injectedArgs);
            Assert.Contains("http://127.0.0.1:12345/releases/latest", injectedArgs);
        }
        finally
        {
            Environment.SetEnvironmentVariable("CSRUN_RELEASE_API_URL", previous);
        }
    }

    [Fact]
    public async Task SampleTools_ShouldRejectLinkedOrSharedCacheDirectory()
    {
        using var temp = new TempDirectory();
        var sourcePath = Path.Combine(RepositoryPaths.Root, "skills", "dotnet-csrun", "scripts", "sample-tools.cs");

        var realCache = temp.Combine("real-cache");
        Directory.CreateDirectory(realCache);
        var linkedCache = temp.Combine("linked-cache");
        await CreateDirectoryLinkAsync(linkedCache, realCache, TestContext.Current.CancellationToken);

        var linkedTools = new RunActionSampleTools(sourcePath, prebuiltAssembly: null, environment: null, TestContext.Current.CancellationToken, cacheBaseDirectory: linkedCache);
        Assert.Throws<InvalidOperationException>(() => linkedTools.ResolveAssemblyPath());

        var sharedCache = temp.Combine("shared-cache");
        Directory.CreateDirectory(sharedCache);
        if (OperatingSystem.IsWindows())
        {
            GrantUsersWrite(sharedCache);
        }
        else
        {
            File.SetUnixFileMode(sharedCache, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupWrite | UnixFileMode.OtherWrite);
        }

        var sharedTools = new RunActionSampleTools(sourcePath, prebuiltAssembly: null, environment: null, TestContext.Current.CancellationToken, cacheBaseDirectory: sharedCache);
        Assert.Throws<InvalidOperationException>(() => sharedTools.ResolveAssemblyPath());
    }

    [Fact]
    public async Task RunActionProcesses_ShouldKillDescendantTreeOnTimeoutAndCancellationAsync()
    {
        using var temp = new TempDirectory();

        // Timeout case
        var timeoutPidFile = temp.Combine("timeout-child.pid");
        var timeoutResult = RunActionProcesses.Run(
            FakeProcess.Executable,
            ["--spawn-sleeper-pid", timeoutPidFile, "30000", "--sleep", "30000"],
            temp.Path,
            TimeSpan.FromMilliseconds(500),
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(timeoutResult.TimedOut);
        Assert.Equal(124, timeoutResult.ExitCode);
        if (File.Exists(timeoutPidFile))
        {
            var pid = int.Parse(File.ReadAllText(timeoutPidFile).Trim(), CultureInfo.InvariantCulture);
            Assert.False(WaitForProcessExit(pid, TimeSpan.FromSeconds(3)), $"Timed-out grandchild PID {pid} survived teardown.");
        }

        // Cancellation case
        var cancelPidFile = temp.Combine("cancel-child.pid");
        using var cts = new CancellationTokenSource();
        var cancelTask = Task.Run(() =>
        {
            var deadline = Stopwatch.StartNew();
            while (!File.Exists(cancelPidFile) && deadline.Elapsed < TimeSpan.FromSeconds(5))
            {
                Thread.Sleep(20);
            }

            cts.Cancel();
        }, TestContext.Current.CancellationToken);

        var cancelResult = RunActionProcesses.Run(
            FakeProcess.Executable,
            ["--spawn-sleeper-pid", cancelPidFile, "30000", "--sleep", "30000"],
            temp.Path,
            TimeSpan.FromSeconds(30),
            cancellationToken: cts.Token);
        await cancelTask;

        Assert.True(cancelResult.Cancelled);
        Assert.Equal(130, cancelResult.ExitCode);
        if (File.Exists(cancelPidFile))
        {
            var pid = int.Parse(File.ReadAllText(cancelPidFile).Trim(), CultureInfo.InvariantCulture);
            Assert.False(WaitForProcessExit(pid, TimeSpan.FromSeconds(3)), $"Cancelled grandchild PID {pid} survived teardown.");
        }
    }

    [Fact]
    public void RunActionProcesses_ShouldTerminateSurvivingPipeHolderAndFailInsteadOfReturningZero()
    {
        using var temp = new TempDirectory();
        var watch = Stopwatch.StartNew();
        var result = RunActionProcesses.Run(
            FakeProcess.Executable,
            ["--spawn-stream-holder", temp.Path, "--exit", "0"],
            temp.Path,
            timeout: TimeSpan.FromSeconds(30),
            cancellationToken: TestContext.Current.CancellationToken,
            drainTimeout: TimeSpan.FromMilliseconds(750));

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(8), $"Bounded pipe drain took too long: {watch.Elapsed}");
        Assert.True(result.IncompleteDrain, "Expected IncompleteDrain=true when a surviving descendant holds inherited pipes open.");
        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("owned process tree terminated", result.StdErr, StringComparison.OrdinalIgnoreCase);

        var holderPidFile = temp.Combine("holder-ready.pid");
        Assert.True(File.Exists(holderPidFile));
        var holderPid = int.Parse(File.ReadAllText(holderPidFile).Trim(), CultureInfo.InvariantCulture);
        Assert.False(WaitForProcessExit(holderPid, TimeSpan.FromSeconds(3)), $"Pipe-holding descendant PID {holderPid} survived teardown.");
    }

    [Fact]
    public void RunActionProcesses_ShouldFailWhenAnOutputReaderFaults()
    {
        using var temp = new TempDirectory();
        var result = RunActionProcesses.Run(
            FakeProcess.Executable,
            ["--stdout", "first line", "--exit", "0"],
            temp.Path,
            timeout: TimeSpan.FromSeconds(30),
            cancellationToken: TestContext.Current.CancellationToken,
            onLine: (_, isStderr) =>
            {
                if (!isStderr)
                {
                    throw new IOException("simulated pipe read failure");
                }
            });

        Assert.NotEqual(0, result.ExitCode);
        Assert.True(result.IncompleteDrain, "A faulted output reader must be reported as incomplete output.");
        Assert.Contains("simulated pipe read failure", result.StdErr, StringComparison.Ordinal);
    }

    [Fact]
    public void CreateDotnetBuildEnvironment_ShouldIsolateDotnetBuildServersAndPreserveCompatibleOverrides()
    {
        var defaults = RunActionProcesses.CreateDotnetBuildEnvironment(overrides: null);
        Assert.Equal("1", defaults["MSBUILDDISABLENODEREUSE"]);
        Assert.Equal("1", defaults["DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER"]);
        Assert.Equal("0", defaults["DOTNET_CLI_USE_MSBUILD_SERVER"]);
        Assert.Equal("false", defaults["UseSharedCompilation"]);
        Assert.Equal("false", defaults["UseRazorBuildServer"]);
        Assert.False(defaults.ContainsKey("DOTNET_CLI_TELEMETRY_OPTOUT"));
        Assert.False(defaults.ContainsKey("DOTNET_NOLOGO"));

        var withOverrides = RunActionProcesses.CreateDotnetBuildEnvironment(
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["MSBUILDDISABLENODEREUSE"] = "0",
                ["DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER"] = "0",
                ["DOTNET_CLI_USE_MSBUILD_SERVER"] = "1",
                ["usesharedcompilation"] = "true",
                ["UseRazorBuildServer"] = "true",
                ["DOTNET_NOLOGO"] = "0",
                ["SharedCompilationId"] = "caller-pipe",
                ["CUSTOM_VAR"] = "expected"
            },
            suppressCliNoise: true);
        Assert.Equal("1", withOverrides["MSBUILDDISABLENODEREUSE"]);
        Assert.Equal("1", withOverrides["DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER"]);
        Assert.Equal("0", withOverrides["DOTNET_CLI_USE_MSBUILD_SERVER"]);
        Assert.Equal("false", withOverrides["UseSharedCompilation"]);
        Assert.Equal("false", withOverrides["UseRazorBuildServer"]);
        if (!OperatingSystem.IsWindows())
        {
            Assert.False(withOverrides.ContainsKey("usesharedcompilation"));
        }

        Assert.Equal("1", withOverrides["DOTNET_CLI_TELEMETRY_OPTOUT"]);
        Assert.Equal("0", withOverrides["DOTNET_NOLOGO"]);
        Assert.Equal("caller-pipe", withOverrides["SharedCompilationId"]);
        Assert.Equal("expected", withOverrides["CUSTOM_VAR"]);

        var buildArgs = RunActionProcesses.CreateDotnetBuildArguments("candidate.cs", "artifacts");
        Assert.Equal(["build", "candidate.cs", "--disable-build-servers", "--artifacts-path", "artifacts", "--nologo", "-v", "quiet"], buildArgs);
    }

    [Fact]
    public void RunActionProcesses_ShouldAvoidLingeringDotnetBuildServersAfterColdExit()
    {
        using var temp = new TempDirectory();
        var isolatedTemp = temp.Combine("isolated-temp");
        Directory.CreateDirectory(isolatedTemp);

        // Establish isolated cold-start conditions via a unique Roslyn pipe id and dedicated temp directory
        // without shutting down global build servers belonging to other builds, agents, or IDE sessions.
        Dictionary<string, string> CreateColdOverrides() => new(StringComparer.Ordinal)
        {
            ["TEMP"] = isolatedTemp,
            ["TMP"] = isolatedTemp,
            ["TMPDIR"] = isolatedTemp,
            ["SharedCompilationId"] = $"docfx-cold-{Guid.NewGuid():N}"
        };

        var cleanDir = temp.Combine("clean-run");
        Directory.CreateDirectory(cleanDir);
        var samplePath = Path.Combine(cleanDir, "Sample.cs");
        File.WriteAllText(samplePath, """
            #:property TargetFramework=net10.0
            #:property RollForward=Major
            #:property PublishAot=false
            System.Console.WriteLine("cold-build-clean");
            """);

        var isolated = RunActionProcesses.Run(
            "dotnet",
            ["run", "--file", samplePath, "--no-launch-profile"],
            cleanDir,
            TimeSpan.FromSeconds(90),
            environment: RunActionProcesses.CreateDotnetBuildEnvironment(CreateColdOverrides()),
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(isolated.ExitCode == 0, $"Cold dotnet run failed teardown (lingering={isolated.LingeringProcesses}, incompleteDrain={isolated.IncompleteDrain}): {isolated.StdOut}\n{isolated.StdErr}");
        Assert.False(isolated.LingeringProcesses);
        Assert.False(isolated.IncompleteDrain);
        Assert.False(isolated.TimedOut);
        Assert.False(isolated.Cancelled);
        Assert.Contains("cold-build-clean", isolated.StdOut, StringComparison.Ordinal);

        // Project-level MSBuild properties (Directory.Build.props / .csproj) override environment-derived values;
        // enforcing --disable-build-servers at the actual build invocation must still suppress shared build servers.
        var propsDir = temp.Combine("props-override");
        Directory.CreateDirectory(propsDir);
        File.WriteAllText(Path.Combine(propsDir, "Directory.Build.props"), """
            <Project>
              <PropertyGroup>
                <UseSharedCompilation>true</UseSharedCompilation>
                <UseRazorBuildServer>true</UseRazorBuildServer>
              </PropertyGroup>
            </Project>
            """);
        var tinySampleTools = Path.Combine(propsDir, "sample-tools.cs");
        File.WriteAllText(tinySampleTools, """
            #:property TargetFramework=net10.0
            #:property RollForward=Major
            #:property PublishAot=false
            System.Console.WriteLine("props-override-clean");
            """);

        var envOnlyEvaluated = RunActionProcesses.Run(
            "dotnet",
            ["build", tinySampleTools, "-getProperty:UseSharedCompilation,UseRazorBuildServer"],
            propsDir,
            TimeSpan.FromSeconds(60),
            environment: RunActionProcesses.CreateDotnetBuildEnvironment(CreateColdOverrides()),
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(envOnlyEvaluated.ExitCode == 0, $"Env-only property evaluation failed: {envOnlyEvaluated.StdOut}\n{envOnlyEvaluated.StdErr}");
        var envOnlyProps = JsonNode.Parse(envOnlyEvaluated.StdOut)!["Properties"]!.AsObject();
        Assert.Equal("true", envOnlyProps["UseSharedCompilation"]!.GetValue<string>());
        Assert.Equal("true", envOnlyProps["UseRazorBuildServer"]!.GetValue<string>());

        var evaluated = RunActionProcesses.Run(
            "dotnet",
            ["build", tinySampleTools, "--disable-build-servers", "-getProperty:UseSharedCompilation,UseRazorBuildServer"],
            propsDir,
            TimeSpan.FromSeconds(60),
            environment: RunActionProcesses.CreateDotnetBuildEnvironment(CreateColdOverrides()),
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(evaluated.ExitCode == 0, $"Property evaluation failed: {evaluated.StdOut}\n{evaluated.StdErr}");
        var evaluatedProps = JsonNode.Parse(evaluated.StdOut)!["Properties"]!.AsObject();
        Assert.Equal("false", evaluatedProps["UseSharedCompilation"]!.GetValue<string>());
        Assert.Equal("false", evaluatedProps["UseRazorBuildServer"]!.GetValue<string>());

        var privateCache = temp.Combine("private-sample-tools-cache");
        var sampleTools = new RunActionSampleTools(
            tinySampleTools,
            prebuiltAssembly: null,
            environment: CreateColdOverrides(),
            cancellationToken: TestContext.Current.CancellationToken,
            cacheBaseDirectory: privateCache);
        var builtAssembly = sampleTools.ResolveAssemblyPath();
        Assert.True(File.Exists(builtAssembly), $"Expected built sample-tools assembly at '{builtAssembly}'.");

        // Preserve strict failure when a child genuinely leaves a detached non-pipe-holding descendant behind,
        // including when temporary and script paths contain spaces.
        if (OperatingSystem.IsWindows() || Git.SetsidExecutable.Value is not null)
        {
            var spacedDir = temp.Combine("path with spaces");
            Directory.CreateDirectory(spacedDir);
            var pidFile = Path.Combine(spacedDir, "detached sleeper.pid");
            var fakeExe = FakeProcess.Executable.Replace("'", "''", StringComparison.Ordinal);
            var escapedPidFile = pidFile.Replace("'", "''", StringComparison.Ordinal);
            var spawner = Path.Combine(spacedDir, "spawn detached.ps1");
            File.WriteAllText(spawner, $$"""
                if ($IsWindows) {
                    $psi = [Diagnostics.ProcessStartInfo]::new('{{fakeExe}}')
                    foreach ($arg in @('--write-pid', '{{escapedPidFile}}', '--sleep', '15000')) {
                        $psi.ArgumentList.Add($arg)
                    }
                    $psi.UseShellExecute = $true
                    $psi.WindowStyle = [Diagnostics.ProcessWindowStyle]::Hidden
                    $proc = [Diagnostics.Process]::Start($psi)
                    if ($null -eq $proc) { throw 'Failed to start detached descendant.' }
                    $proc.Dispose()
                } else {
                    & /bin/sh -c 'exec </dev/null >/dev/null 2>&1; "$1" --write-pid "$2" --sleep 15000 &' _ '{{fakeExe}}' '{{escapedPidFile}}'
                }
                $deadline = [Diagnostics.Stopwatch]::StartNew()
                while (-not (Test-Path -LiteralPath '{{escapedPidFile}}') -and $deadline.Elapsed.TotalSeconds -lt 5) { Start-Sleep -Milliseconds 20 }
                Write-Output 'parent-complete'
                exit 0
                """);

            var lingeringResult = RunActionProcesses.Run(
                DocfxEnvironment.PwshPath,
                ["-NoProfile", "-NonInteractive", "-File", spawner],
                spacedDir,
                TimeSpan.FromSeconds(30),
                cancellationToken: TestContext.Current.CancellationToken);

            Assert.Equal(1, lingeringResult.ExitCode);
            Assert.True(lingeringResult.LingeringProcesses);
            Assert.False(lingeringResult.IncompleteDrain);
            Assert.Contains("parent-complete", lingeringResult.StdOut, StringComparison.Ordinal);
            Assert.Contains("Child process left surviving descendants after exit; owned process tree terminated.", lingeringResult.StdErr, StringComparison.Ordinal);
            Assert.True(File.Exists(pidFile));
            var pid = int.Parse(File.ReadAllText(pidFile).Trim(), CultureInfo.InvariantCulture);
            Assert.False(WaitForProcessExit(pid, TimeSpan.FromSeconds(3)), $"Detached descendant PID {pid} survived teardown.");
        }
    }

    [Fact]
    public void RunActionGenerator_ShouldEmitStartHeartbeatProgressFileAndTerminalSnapshotAcrossModes()
    {
        using var temp = new TempDirectory();
        temp.Write("docfx.json", """
            {
              "build": {
                "content": [{ "files": ["docs/*.md"] }],
                "template": ["default", "modern"],
                "dest": "_site"
              }
            }
            """);
        temp.Write("docs/Example.md", "---\nuid: Demo.Example\n---\n# Example\n\n```csharp\nusing System;\nConsole.WriteLine(\"hello\");\n```");

        var progressPath = temp.Combine("run-actions-progress.json");
        // The inventory holds the plan open until the generator's timer has written a heartbeat, however long a loaded
        // host takes to run it; a missing heartbeat ends the wait at the bound and fails the assertion below.
        var stderrCapture = new SignalingWriter("[HEARTBEAT] run-actions plan |");
        var slowInventoryHost = new RunActionGeneratorHost
        {
            ScriptsDirectory = Path.Combine(RepositoryPaths.Root, "skills", "dotnet-docfx-digest", "scripts"),
            Inventory = (root, docfx) =>
            {
                stderrCapture.WaitForSignal(TimeSpan.FromSeconds(30));
                var stdout = new StringWriter();
                var stderr = new StringWriter();
                using var _ = DocfxOutput.Capture(stdout, stderr);
                var args = new List<string> { "--repo-root", root, "--run-action-inventory" };
                if (!string.IsNullOrEmpty(docfx)) args.AddRange(["--docfx", docfx]);
                var exit = DocfxValidator.Run([.. args]);
                return new ProcessResult(exit, stdout.ToString(), stderr.ToString());
            }
        };

        var stdoutCapture = new StringWriter();
        int exitCode;
        using (DocfxOutput.Capture(stdoutCapture, stderrCapture))
        {
            exitCode = DocfxRunActionGenerator.Run(
                [
                    DocfxRunActionGenerator.ModeFlag,
                    "--repo-root", temp.Path,
                    "--run-action-plan",
                    "--json",
                    "--heartbeat-seconds", "1",
                    "--progress-file", progressPath,
                ],
                slowInventoryHost,
                TestContext.Current.CancellationToken);
        }

        Assert.Equal(0, exitCode);
        var plan = JsonNode.Parse(stdoutCapture.ToString())!.AsObject();
        Assert.True(plan["summary"]!["total"]!.GetValue<int>() >= 1);

        var errText = stderrCapture.ToString();
        Assert.Contains("[START]", errText, StringComparison.Ordinal);
        Assert.Contains("[PROGRESS]", errText, StringComparison.Ordinal);
        Assert.Contains("[HEARTBEAT] run-actions plan |", errText, StringComparison.Ordinal);
        Assert.Contains("[COMPLETE]", errText, StringComparison.Ordinal);

        Assert.True(File.Exists(progressPath));
        using var progressDoc = JsonDocument.Parse(File.ReadAllText(progressPath));
        var root = progressDoc.RootElement;
        Assert.Equal(ProgressFile.Schema, root.GetProperty("schema").GetString());
        Assert.Equal("succeeded", root.GetProperty("state").GetString());
        Assert.Equal("plan", root.GetProperty("outcome").GetProperty("mode").GetString());
        Assert.Equal(0, root.GetProperty("outcome").GetProperty("exitCode").GetInt32());

        // Non-progress existing file must be rejected without clobbering it.
        var foreignFile = temp.Write("not-progress.txt", "keep-me");
        var badOut = new StringWriter();
        var badErr = new StringWriter();
        int badExit;
        using (DocfxOutput.Capture(badOut, badErr))
        {
            badExit = DocfxRunActionGenerator.Run(
                [DocfxRunActionGenerator.ModeFlag, "--repo-root", temp.Path, "--run-action-plan", "--progress-file", foreignFile],
                slowInventoryHost,
                TestContext.Current.CancellationToken);
        }

        Assert.Equal(3, badExit);
        Assert.Equal("keep-me", File.ReadAllText(foreignFile));

        // Outputs the generator creates on first generation are rejected before any snapshot exists.
        foreach (var outputName in new[] { "run-actions.manifest.json", "BuildRunActions.ps1", "run-actions.js", "main.js" })
        {
            var outputPath = temp.Combine(outputName);
            int outputExit;
            using (DocfxOutput.Capture(new StringWriter(), new StringWriter()))
            {
                outputExit = DocfxRunActionGenerator.Run(
                    [DocfxRunActionGenerator.ModeFlag, "--repo-root", temp.Path, "--run-action-plan", "--progress-file", outputPath],
                    slowInventoryHost,
                    TestContext.Current.CancellationToken);
            }

            Assert.Equal(3, outputExit);
            Assert.False(File.Exists(outputPath), $"A progress snapshot was written over the run-action output '{outputName}'.");
        }

        // Pre-cancelled token records terminal cancelled state.
        var cancelledProgress = temp.Combine("cancelled-progress.json");
        using var cancelledCts = new CancellationTokenSource();
        cancelledCts.Cancel();
        var cancelOut = new StringWriter();
        var cancelErr = new StringWriter();
        int cancelExit;
        using (DocfxOutput.Capture(cancelOut, cancelErr))
        {
            cancelExit = DocfxRunActionGenerator.Run(
                [DocfxRunActionGenerator.ModeFlag, "--repo-root", temp.Path, "--run-action-plan", "--progress-file", cancelledProgress],
                slowInventoryHost,
                cancelledCts.Token);
        }

        Assert.Equal(130, cancelExit);
        Assert.Contains("[CANCELLED]", cancelErr.ToString(), StringComparison.Ordinal);
        using var cancelDoc = JsonDocument.Parse(File.ReadAllText(cancelledProgress));
        Assert.Equal("cancelled", cancelDoc.RootElement.GetProperty("state").GetString());
    }

    private static bool WaitForProcessExit(int pid, TimeSpan timeout)
    {
        var deadline = Stopwatch.StartNew();
        while (deadline.Elapsed < timeout)
        {
            try
            {
                using var proc = Process.GetProcessById(pid);
                if (proc.HasExited) return false;
            }
            catch (ArgumentException)
            {
                return false;
            }

            Thread.Sleep(50);
        }

        return true;
    }

    private static async Task CreateDirectoryLinkAsync(string link, string target, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateSymbolicLink(link, target);
            return;
        }

        var res = await BuiltDocfxApp.RunAsync(
            DocfxEnvironment.PwshPath,
            ["-NoProfile", "-NonInteractive", "-Command", $"New-Item -ItemType Junction -Path '{link.Replace("'", "''", StringComparison.Ordinal)}' -Target '{target.Replace("'", "''", StringComparison.Ordinal)}' | Out-Null"],
            Path.GetDirectoryName(link)!,
            ct,
            TimeSpan.FromSeconds(15));
        Assert.True(res.ExitCode == 0 && (File.GetAttributes(link) & FileAttributes.ReparsePoint) != 0, $"Junction creation failed: {res.StdOut}{res.StdErr}");
    }

    [SupportedOSPlatform("windows")]
    private static void GrantUsersWrite(string directory)
    {
        var info = new DirectoryInfo(directory);
        var acl = info.GetAccessControl(AccessControlSections.Access);
        acl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null), FileSystemRights.Modify, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        info.SetAccessControl(acl);
    }

    // Text written from the generator's timer and from the test thread, signaled once a line contains the given text.
    private sealed class SignalingWriter(string signal) : StringWriter
    {
        private readonly ManualResetEventSlim signaled = new();

        public void WaitForSignal(TimeSpan timeout) => signaled.Wait(timeout);

        public override void Write(char value)
        {
            lock (signaled) base.Write(value);
        }

        public override void Write(string? value)
        {
            lock (signaled) base.Write(value);
        }

        public override void WriteLine(string? value)
        {
            lock (signaled) base.WriteLine(value);
            if (value?.Contains(signal, StringComparison.Ordinal) == true) signaled.Set();
        }

        public override string ToString()
        {
            lock (signaled) return base.ToString();
        }
    }
}
