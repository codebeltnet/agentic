using System.Collections;
using System.Collections.Specialized;
using System.Text.Json.Nodes;
using Agentic.Evals;
using Agentic.Tooling.Evals;
using Agentic.Tooling.Tests.Skills;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests.Evals;

/// <summary>Tests that change process-wide environment variables, which every other test's child processes inherit.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
[Trait("Category", "Integration")]
public sealed class ProcessEnvironmentCollection
{
    public const string Name = "Process environment";
}

/// <summary>
/// Prerequisite readiness in the isolated shell environment a runner gives its harness: credentials stay with the
/// transport parent, host PATH order decides the .NET SDK, every declared probe runs under that environment, and a
/// deterministic build probe catches the SourceRoot defect that a restore alone misses. Ported from
/// <c>test-eval-readiness.ps1</c>.
/// </summary>
[Trait("Category", "Integration")]
public sealed class RunnerReadinessTest(ITestOutputHelper output) : Test(output)
{
    internal static readonly JsonObject PwshPrerequisites = new()
    {
        ["executables"] = new JsonArray("pwsh"),
        ["probes"] = new JsonArray(new JsonObject
        {
            ["id"] = "pwsh-version",
            ["command"] = new JsonArray("pwsh", "-NoProfile", "--version"),
            ["outputPattern"] = @"^PowerShell 7\.",
        }),
    };

    internal static ResolvedRunContract CreateRun(string iteration, JsonObject prerequisites) =>
        Resolve(TestRun.Create(iteration, "readiness", "without_skill"), prerequisites);

    private static ResolvedRunContract Resolve(TestRun run, JsonObject prerequisites)
    {
        var contract = EvalPaths.ReadJsonNode(run.Path).AsObject();
        contract["prerequisites"] = prerequisites.DeepClone();
        EvalPaths.WriteJsonFile(run.Path, contract);
        return RunnerContracts.ResolveRunContract(run.Path);
    }

    [Fact]
    public void InvokeProjectedReadiness_ShouldPassEveryDeclaredProbeUnderTheIsolatedEnvironment()
    {
        using var temp = new TempDirectory();
        var run = CreateRun(temp.File("iteration-1"), PwshPrerequisites);

        var observations = RunnerEnvironment.InvokeProjectedReadiness(run)!;

        Assert.Equal(["isolated-shell-environment", "executable:pwsh", "pwsh-version"], observations.Select(o => PackageIntegrity.JsonText(o["id"])));
        Assert.All(observations, o => Assert.True(PackageIntegrity.JsonText(o["status"]) == "ready", $"{o["id"]}: {o["diagnostic"]}"));
    }

    [Fact]
    public void Observe_ShouldBlockOnAFailureAVersionMismatchOrAMissingExitStatus()
    {
        var probe = EvalReadiness.CreateProbes(new JsonObject { ["prerequisites"] = PwshPrerequisites.DeepClone() }.ToJsonString(), new Hashtable(), "/run")
            .Single(p => (string)p["id"]! == "pwsh-version");

        var failed = EvalReadiness.Observe(probe, 127, string.Empty, "Missing tool", string.Empty, "runner-process");
        var mismatch = EvalReadiness.Observe(probe, 0, "PowerShell 6.0", string.Empty, string.Empty, "runner-process");
        var unavailable = EvalReadiness.Observe(probe, null!, string.Empty, string.Empty, "method not found", "runner-process");

        Assert.Equal("infrastructure_blocked", failed["status"]);
        Assert.Equal(127, failed["exit_code"]);
        Assert.Equal("pwsh", ((string[])failed["command"]!)[0]);
        Assert.Equal("Missing tool", failed["diagnostic"]);
        Assert.Equal("infrastructure_blocked", mismatch["status"]);
        Assert.Equal("infrastructure_blocked", unavailable["status"]);
        Assert.Equal("method not found", unavailable["diagnostic"]);
    }

    [Fact]
    public async Task BuildReadiness_ShouldCatchTheSourceRootDefectThatRestoreAloneMisses()
    {
        var ct = TestContext.Current.CancellationToken;
        using var temp = new TempDirectory();
        var sdk = await SkillScript.RunAsync("dotnet", ["--version"], temp.Path, null, ct);
        var run = TestRun.Create(temp.File("iteration-1"), "build-readiness", "without_skill");
        var requirements = new JsonObject
        {
            ["executables"] = new JsonArray("dotnet"),
            ["restore"] = new JsonObject { ["framework"] = $"net{sdk.Stdout.Trim().Split('.')[0]}.0", ["packages"] = new JsonArray() },
        };
        var staged = (await EvalPrerequisites.InitializeAsync(requirements, run.Root, "readiness-test", SkillScript.RepositoryRoot, ct))!;
        // An empty offline source list keeps validation independent of the network; the staged tree hash covers it.
        var restoreProbe = Path.Combine(run.Root, "home", "restore-probe");
        File.WriteAllText(Path.Combine(restoreProbe, "NuGet.Config"), "<configuration><packageSources><clear/></packageSources></configuration>");
        staged["stagedHome"]!.AsArray().Single(a => PackageIntegrity.JsonText(a!["path"]) == "home/restore-probe")!["sha256"] = EvalReadiness.HashTree(restoreProbe, null!);
        var resolved = Resolve(run, staged);
        var environment = RunnerEnvironment.CreateShellEnvironment(resolved);
        var probes = EvalReadiness.CreateProbes(resolved.Contract.ToJsonString(), new Hashtable(environment), resolved.RunRoot);
        Assert.Contains(probes, p => (string)p["id"]! == "nuget-restore");
        Assert.Contains(probes, p => (string)p["id"]! == "dotnet-build");
        var persistentPath = OperatingSystem.IsWindows()
            ? (Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.User), Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.Machine))
            : default;

        async Task<OrderedDictionary> ProbeAsync(string id, IReadOnlyDictionary<string, string> env)
        {
            var probe = probes.Single(p => (string)p["id"]! == id);
            var process = await RunnerEnvironment.InvokeProcessAsync(RunnerEnvironment.ResolvePowerShellPath(), ["-NoProfile", "-NonInteractive", "-Command", (string)probe["script"]!],
                resolved.WorkingDirectoryPath, env, timeoutSeconds: 120, ownWindowsProcessTree: true, cancellationToken: ct);
            return EvalReadiness.Observe(probe, process.ExitCode, process.Stdout, process.Stderr, string.Empty, "runner-process");
        }

        foreach (var probe in probes)
        {
            var observation = await ProbeAsync((string)probe["id"]!, environment);
            Assert.True((string)observation["status"]! == "ready", $"{probe["id"]}: {observation["diagnostic"]}");
        }

        if (OperatingSystem.IsWindows())
        {
            Assert.Equal(persistentPath, (Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.User), Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.Machine)));
        }

        foreach (var output in new[] { "bin", "obj" })
        {
            var path = Path.Combine(run.Root, "home", "restore-probe", output);
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }

        var broken = new Dictionary<string, string>(environment, StringComparer.OrdinalIgnoreCase)
        {
            ["NUGET_PACKAGES"] = environment["NUGET_PACKAGES"].TrimEnd('\\', '/'),
        };
        Assert.Equal("infrastructure_blocked", (await ProbeAsync("isolated-shell-environment", broken))["status"]);
        Assert.Equal("ready", (await ProbeAsync("nuget-restore", broken))["status"]);
        var build = await ProbeAsync("dotnet-build", broken);
        Assert.Equal("infrastructure_blocked", build["status"]);
        Assert.Contains("SourceRoot paths are required to end with a slash or backslash", (string)build["diagnostic"]!, StringComparison.Ordinal);
    }

    [Fact]
    public void StagedDependencies_ShouldCountOnlySuccessfulNamedReadsAndRejectAModifiedTree()
    {
        using var temp = new TempDirectory();
        var dependency = Directory.CreateDirectory(temp.File(Path.Combine("dependencies", "helper", "references"))).Parent!.FullName;
        File.WriteAllText(Path.Combine(dependency, "references", "a.md"), "Used on demand");
        File.WriteAllText(Path.Combine(dependency, "references", "b.md"), "Unrelated");
        var contract = new JsonObject
        {
            ["candidateSkillName"] = "readiness-test",
            ["prerequisites"] = new JsonObject
            {
                ["skills"] = new JsonArray(new JsonObject { ["path"] = "dependencies/helper", ["sha256"] = EvalReadiness.HashTree(dependency, null!) }),
            },
        }.ToJsonString();
        EvalReadiness.AssertStagedDependencies(temp.Path, contract);
        JsonObject Command(string text, int exit, long bytes) => new() { ["command"] = text, ["exit_code"] = exit, ["output_bytes"] = bytes };

        var reads = RunnerEnvironment.GetObservedSkillReferenceReads(
        [
            Command("Get-ChildItem ../dependencies/helper/references/b.md", 0, 10),
            Command("Get-Content '../dependencies/helper/references/a.md'", 0, 14),
            Command("cat ../dependencies/helper/references/b.md", 1, 20),
            Command("cat ../dependencies/helper/references/b.md", 0, 0),
        ], dependency);

        Assert.Equal(["references/a.md"], reads);
        File.AppendAllText(Path.Combine(dependency, "references", "a.md"), "Modified");
        var rejected = Assert.Throws<InvalidOperationException>(() => EvalReadiness.AssertStagedDependencies(temp.Path, contract));
        Assert.Contains("hash mismatch", rejected.Message, StringComparison.Ordinal);
    }
}

/// <summary>The isolated shell environment, read while this test owns the process environment it is derived from.</summary>
[Collection(ProcessEnvironmentCollection.Name)]
[Trait("Category", "Integration")]
public sealed class RunnerShellEnvironmentTest(ITestOutputHelper output) : Test(output)
{
    private static string[] PathEntries(string path) => path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);

    [Fact]
    public void GetLinuxSandboxArguments_ShouldLeaveProviderCredentialsOffTheCommandLine()
    {
        using var temp = new TempDirectory();
        var run = RunnerReadinessTest.CreateRun(temp.File("iteration-1"), RunnerReadinessTest.PwshPrerequisites);
        var command = new ResolvedExternalCommand("/usr/bin/codex", [], "/usr/bin/codex");
        var inside = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["HOME"] = "/run/home",
            ["OPENAI_API_KEY"] = "sandbox-test-sentinel",
            ["ANTHROPIC_API_KEY"] = "sandbox-test-sentinel",
        };

        var arguments = RunnerEnvironment.GetLinuxSandboxArguments(run, command, inside, readOnlyRoots: []);

        var home = arguments.IndexOf("HOME");
        Assert.True(home > 0 && arguments[home - 1] == "--setenv" && arguments[home + 1] == "/run/home", "ordinary variables are still set inside the sandbox");
        Assert.DoesNotContain(arguments, argument => argument.Contains("sandbox-test-sentinel", StringComparison.Ordinal) || argument.EndsWith("_API_KEY", StringComparison.Ordinal));
    }

    [Fact]
    public void CreateShellEnvironment_ShouldKeepCredentialsWithTheParentAndHostPathOrder()
    {
        using var temp = new TempDirectory();
        var names = new[] { "OPENAI_API_KEY", "NODE_PATH", "PATH" };
        var previous = names.ToDictionary(n => n, Environment.GetEnvironmentVariable);
        try
        {
            Environment.SetEnvironmentVariable("OPENAI_API_KEY", "readiness-test-sentinel");
            Environment.SetEnvironmentVariable("NODE_PATH", temp.File("ambient-modules"));
            var run = RunnerReadinessTest.CreateRun(temp.File("iteration-1"), RunnerReadinessTest.PwshPrerequisites);

            var shell = RunnerEnvironment.CreateShellEnvironment(run);
            var parent = RunnerEnvironment.CreateRunnerEnvironment(run, ["OPENAI_API_KEY"]);

            Assert.Equal("false", shell["DOTNET_ADD_GLOBAL_TOOLS_TO_PATH"]);
            Assert.Equal("false", parent["DOTNET_ADD_GLOBAL_TOOLS_TO_PATH"]);
            Assert.Contains(Path.Combine(run.HomeDirectoryPath, ".dotnet", "tools"), PathEntries(shell["PATH"]));
            Assert.Equal("readiness-test-sentinel", parent["OPENAI_API_KEY"]);
            Assert.False(shell.ContainsKey("OPENAI_API_KEY"), "credentials belong to the transport parent only");
            Assert.False(shell.ContainsKey("NODE_PATH"), "ambient Node configuration stays out of the shell");
            Assert.True(Path.EndsInDirectorySeparator(shell["NUGET_PACKAGES"]), "MSBuild SourceRoot needs the trailing separator");
            Assert.True(EvalPaths.IsPathInside(run.HomeDirectoryPath, shell["NUGET_PACKAGES"]));

            // A directory holding both commands must not shadow an earlier dotnet.
            var first = Directory.CreateDirectory(temp.File("first-bin")).FullName;
            var shared = Directory.CreateDirectory(temp.File("shared-bin")).FullName;
            var extension = OperatingSystem.IsWindows() ? ".cmd" : string.Empty;
            foreach (var file in new[] { Path.Combine(first, "dotnet" + extension), Path.Combine(shared, "dotnet" + extension), Path.Combine(shared, "pwsh" + extension) })
            {
                File.WriteAllText(file, string.Empty);
                if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }

            Environment.SetEnvironmentVariable("PATH", string.Join(Path.PathSeparator, first, shared, previous["PATH"]));
            var ordered = PathEntries(RunnerEnvironment.CreateShellEnvironment(run)["PATH"]).ToList();
            Assert.InRange(ordered.IndexOf(first), 0, ordered.IndexOf(shared) - 1);
            Assert.Equal(first, RunnerEnvironment.CreateShellEnvironment(run)["DOTNET_ROOT"]);
        }
        finally
        {
            foreach (var (name, value) in previous) Environment.SetEnvironmentVariable(name, value);
        }
    }
}
