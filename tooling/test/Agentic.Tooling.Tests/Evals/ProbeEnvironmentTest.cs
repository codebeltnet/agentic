using System.Diagnostics;
using System.Text.Json.Nodes;
using Agentic.Evals;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests.Evals;

/// <summary>
/// The model-free probe environment and the model-backed OpenCode eval environment: a descriptor or version probe always
/// has a writable temporary directory outside the system directories, and it carries neither an isolated home nor an
/// eval skill policy, while the eval environment pins both inside the arm. Ported from <c>test-probe-environment.ps1</c>.
/// </summary>
public sealed class ProbeEnvironmentTest(ITestOutputHelper output) : Test(output)
{
    private static string Text(JsonNode? node) => PackageIntegrity.JsonText(node);

    [Fact]
    public void CreateProbeEnvironment_ShouldPinAWritableNonSystemTempAndNoEvalPolicy()
    {
        Assert.NotNull(ProbeEnvironment.GetSystemDirectorySet());
        var root = ProbeEnvironment.ResolveProbeTempRoot();
        Assert.True(ProbeEnvironment.IsDirectoryWritable(root));
        Assert.False(ProbeEnvironment.IsSystemDirectory(root));

        var environment = ProbeEnvironment.CreateProbeEnvironment();

        Assert.Equal(environment["TEMP"], environment["TMP"]);
        Assert.True(ProbeEnvironment.IsDirectoryWritable(environment["TEMP"]));
        Assert.False(ProbeEnvironment.IsSystemDirectory(environment["TEMP"]));
        foreach (var name in new[] { "HOME", "USERPROFILE", "XDG_CONFIG_HOME", "OPENCODE_CONFIG", "OPENCODE_DISABLE_EXTERNAL_SKILLS" })
        {
            Assert.False(environment.ContainsKey(name), $"the probe environment carries no {name}");
        }
    }

    [Fact]
    public async Task ProbeEnvironment_ShouldGiveAStrippedChildAWritableTemp()
    {
        var environment = ProbeEnvironment.CreateProbeEnvironment();
        var start = new ProcessStartInfo(RunnerEnvironment.ResolvePowerShellPath(), ["-NoProfile", "-NonInteractive", "-Command", "[IO.Path]::GetTempPath(); $PSVersionTable.PSVersion.Major"])
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        // Exactly as a runner starts a probe: a cleared environment holding only the probe dictionary.
        start.Environment.Clear();
        foreach (var (name, value) in environment) start.Environment[name] = value;
        using var process = Process.Start(start)!;
        var stdout = await process.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
        var stderr = await process.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
        await process.WaitForExitAsync(TestContext.Current.CancellationToken);

        Assert.True(process.ExitCode == 0, stderr);
        var lines = stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Assert.False(ProbeEnvironment.IsSystemDirectory(lines[0]), $"the child's temp '{lines[0]}' is not a system directory");
        Assert.Equal("7", lines[1]);
    }

    [Fact]
    public void CreateEnvironment_ShouldPinTheOpenCodeEvalInsideTheArmAndExposeOnlyTheCandidate()
    {
        using var temp = new TempDirectory();
        var iteration = temp.File("iteration-1");
        var profile = RunnerContracts.ResolveExecutionProfile(TestRun.WriteProfile(temp.File("execution-profile.json"), "opencode", "opencode/fixture-model", "high"));
        var probe = ProbeEnvironment.CreateProbeEnvironment();
        foreach (var configuration in new[] { "without_skill", "with_skill" })
        {
            var run = RunnerContracts.ResolveRunContract(TestRun.Create(iteration, "separation", configuration).Path);
            var inputs = new OpenCodeEvalRunner.Inputs(run, profile);
            var skill = configuration == "with_skill" ? """{"*":"deny","candidate":"allow"}""" : "\"deny\"";

            var v1 = OpenCodeEvalRunner.CreateEnvironment(inputs);

            foreach (var name in new[] { "HOME", "USERPROFILE", "OPENCODE_CONFIG", "TEMP" })
            {
                Assert.True(EvalPaths.IsPathInside(run.HomeDirectoryPath, v1[name]), $"{configuration} {name} is inside the arm's home");
            }

            Assert.Equal("1", v1["OPENCODE_DISABLE_EXTERNAL_SKILLS"]);
            Assert.Equal("1", v1["OPENCODE_DISABLE_CLAUDE_CODE_SKILLS"]);
            Assert.False(v1.ContainsKey("NODE_PATH"));
            Assert.False(EvalPaths.IsPathInside(run.HomeDirectoryPath, probe["TEMP"]), "probe scratch is not the arm's home");
            Assert.NotEqual(v1["TEMP"], probe["TEMP"]);
            var permission = EvalPaths.ReadJsonNode(v1["OPENCODE_CONFIG"])["permission"]!.AsObject();
            Assert.Equal(["skill", "websearch", "webfetch"], permission.Select(p => p.Key));
            Assert.Equal(skill, permission["skill"]!.ToJsonString());
            Assert.Equal("allow", Text(permission["websearch"]));
            Assert.Equal("allow", Text(permission["webfetch"]));
            Assert.True(Bool(OpenCodeEvalRunner.ObserveSkillPolicy(run, v1)["permission_match"]), $"{configuration} v1 policy observation");
            var v1Debug = Debug(EvalPaths.ReadJsonNode(v1["OPENCODE_CONFIG"]).ToJsonString());
            Assert.True(Bool(OpenCodeEvalRunner.ObserveDebugConfig(v1Debug, run, v2: false)["permission_match"]), $"{configuration} v1 debug config");

            var v2 = OpenCodeEvalRunner.CreateEnvironment(inputs, v2: true);
            var v2Config = EvalPaths.ReadJsonNode(v2["OPENCODE_CONFIG"]);
            var rules = v2Config["permissions"]!.AsArray().Select(r => $"{Text(r!["action"])}|{Text(r["resource"])}|{Text(r["effect"])}");
            var skillRules = configuration == "with_skill" ? "skill|*|deny;skill|candidate|allow" : "skill|*|deny";
            Assert.Equal($"{skillRules};subagent|*|deny;websearch|*|allow;webfetch|*|allow", string.Join(';', rules));
            Assert.Equal("random", Text(v2Config["websearch"]!["provider"]));
            var v2Policy = OpenCodeEvalRunner.ObserveSkillPolicy(run, v2);
            Assert.True(Bool(v2Policy["permission_match"]), $"{configuration} v2 policy observation");
            Assert.Equal(skill, v2Policy["configured_permission_skill"]!.ToJsonString());
            var document = new JsonArray(new JsonObject { ["type"] = "document", ["path"] = v2["OPENCODE_CONFIG"], ["info"] = new JsonObject { ["permissions"] = v2Config["permissions"]!.DeepClone() } });
            Assert.True(Bool(OpenCodeEvalRunner.ObserveDebugConfig(Debug(document.ToJsonString()), run, v2: true)["permission_match"]), $"{configuration} v2 debug config");
        }
    }

    private static bool Bool(JsonNode? node) => node is JsonValue value && value.TryGetValue<bool>(out var b) && b;

    private static RunnerProcessResult Debug(string stdout) =>
        new(0, false, stdout, string.Empty, DateTime.UtcNow, DateTime.UtcNow, 0, false, true, true, true);
}

/// <summary>Probe-environment cases that redirect process-wide variables.</summary>
[Collection(ProcessEnvironmentCollection.Name)]
public sealed class ProbeEnvironmentOverrideTest(ITestOutputHelper output) : Test(output)
{
    [Fact]
    public void ResolveProbeTempRoot_ShouldRejectAWindowsDirectoryTempEvenWhenItIsWritable()
    {
        var windows = Environment.GetEnvironmentVariable("WINDIR");
        Assert.SkipWhen(string.IsNullOrWhiteSpace(windows), "Only Windows has a WINDIR to fall back to.");
        var previous = (Temp: Environment.GetEnvironmentVariable("TEMP"), Tmp: Environment.GetEnvironmentVariable("TMP"));
        try
        {
            Environment.SetEnvironmentVariable("TEMP", windows);
            Environment.SetEnvironmentVariable("TMP", windows);

            Assert.False(ProbeEnvironment.IsSystemDirectory(ProbeEnvironment.ResolveProbeTempRoot()));
            Assert.False(ProbeEnvironment.IsSystemDirectory(ProbeEnvironment.CreateProbeEnvironment()["TEMP"]));
        }
        finally
        {
            Environment.SetEnvironmentVariable("TEMP", previous.Temp);
            Environment.SetEnvironmentVariable("TMP", previous.Tmp);
        }
    }

    [Fact]
    public async Task Describe_ShouldProbeAPowerShellLauncherWhenTheHostOmitsPowerShellFromPath()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "A PowerShell-only launcher is a Windows package manager layout.");
        var installed = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PowerShell", "7", "pwsh.exe");
        Assert.SkipUnless(File.Exists(installed), "PowerShell 7 is not at its default installation path on this host.");
        using var temp = new TempDirectory();
        var shims = Directory.CreateDirectory(temp.File("shim-bin")).FullName;
        File.WriteAllText(Path.Combine(shims, "opencode.ps1"), "if ($args -contains '--version') { 'opencode v2.4.5' } else { throw 'Only the version probe is expected.' }");
        var previous = Environment.GetEnvironmentVariable("PATH");
        try
        {
            Environment.SetEnvironmentVariable("PATH", shims);

            var descriptor = await PackageIntegrity.DescribeAsync("opencode", TestContext.Current.CancellationToken);

            Assert.Equal("opencode v2.4.5", PackageIntegrity.JsonText(descriptor["harness"]!["version"]));
        }
        finally
        {
            Environment.SetEnvironmentVariable("PATH", previous);
        }
    }
}
