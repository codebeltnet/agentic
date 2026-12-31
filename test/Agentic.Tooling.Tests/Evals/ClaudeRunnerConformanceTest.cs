using System.Text.Json.Nodes;
using Agentic.Evals;
using Agentic.Tooling.Tests.Skills;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests.Evals;

/// <summary>
/// Conformance of the native Claude Code Eval Runner. The shipped <c>eval-runner.dll</c> runs as a package starts it, with
/// a fake <c>claude</c> first on PATH; the suite refuses to continue unless the runner resolves that fake. It exercises
/// describe, preflight and execute for paired arms, scripted turns and fail-closed scenarios. It never starts the real
/// Claude Code CLI, never authenticates and never reaches a model: passing it proves protocol conformance only.
/// </summary>
[Trait("Category", "Integration")]
public sealed class ClaudeRunnerConformanceTest(RunnerToolsFixture tools, ITestOutputHelper output) : Test(output), IClassFixture<RunnerToolsFixture>
{
    private static readonly JsonObject Reference = EvalPaths.ReadJsonNode(SkillScript.Path("src/Codebelt.Agentic.Cli/Evals/Resources/eval-runners/claude/reference.json")).AsObject();
    private static readonly string ReferenceModel = PackageIntegrity.JsonText(Reference["model"]);
    private static readonly string ReferenceEffort = PackageIntegrity.JsonText(Reference["reasoning_effort"]);

    [Fact]
    public async Task SaveTranscriptAsync_ShouldPreserveBothStreamsBeforeHonoringCancellation()
    {
        using var root = new TempDirectory();
        const string events = "{\"type\":\"result\"}\n";
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ClaudeEvalRunner.SaveTranscriptAsync(root.Path, events, "diagnostic", new CancellationToken(canceled: true)));
        Assert.Equal(events, File.ReadAllText(Path.Combine(root.Path, "claude-events.jsonl")));
        Assert.Equal("diagnostic", File.ReadAllText(Path.Combine(root.Path, "claude-stderr.txt")));
    }

    private static JsonObject ScriptedInteraction() => new()
    {
        ["schema"] = EvalSchemas.Interaction,
        ["mode"] = "scripted",
        ["turns"] = new JsonArray(
            new JsonObject { ["role"] = "user", ["source"] = "prompt.md" },
            new JsonObject { ["role"] = "user", ["content"] = "Yes, proceed." }),
    };

    [Fact]
    public async Task Describe_ShouldResolveTheFakeTransportAndDeclareARunnerOwnedDescriptor()
    {
        using var scope = new Scope(tools);
        var describe = await scope.RunAsync("describe");

        Assert.Equal("9.9.9-fixture (Claude Code)", PackageIntegrity.JsonText(describe["harness"]!["version"]));
        RunnerContracts.AssertRunnerDescriptor(describe);
        Assert.Equal("runner", PackageIntegrity.JsonText(describe["delegation"]!["dispatch_owner"]));
        Assert.Equal("claude", PackageIntegrity.JsonText(describe["name"]));
    }

    [Fact]
    public async Task Preflight_ShouldFailClosedWithoutASignedInHarness()
    {
        using var scope = new Scope(tools, signedIn: false);
        var run = TestRun.Create(scope.Iteration, "no-login", "without_skill");

        var preflight = await scope.RunAsync("preflight", run);
        Assert.Equal("incompatible", PackageIntegrity.JsonText(preflight["status"]));
        Assert.Contains("signed-in Claude Code harness", preflight["reasons"]!.ToJsonString(), StringComparison.Ordinal);

        var result = await scope.RunAsync("execute", run);
        Assert.Equal("incompatible", PackageIntegrity.JsonText(result["status"]));
        Assert.False(File.Exists(Path.Combine(run.Repo, "claude-fake-cli-log.jsonl")), "no session starts without a harness login");
    }

    [Fact]
    public async Task Execute_ShouldRunPairedArmsInFreshIsolatedSessionsWithTheExactModel()
    {
        using var scope = new Scope(tools);
        var describe = await scope.RunAsync("describe");
        var with = TestRun.Create(scope.Iteration, "paired", "with_skill");
        var without = TestRun.Create(scope.Iteration, "paired", "without_skill");
        Assert.Equal("compatible", PackageIntegrity.JsonText((await scope.RunAsync("preflight", with))["status"]));

        var withResult = await scope.RunAsync("execute", with);
        var withoutResult = await scope.RunAsync("execute", without);
        foreach (var (name, run, result) in new[] { ("with_skill", with, withResult), ("without_skill", without, withoutResult) })
        {
            RunnerContracts.AssertExecutionResult(result);
            Assert.Equal("completed", PackageIntegrity.JsonText(result["status"]));
            Assert.StartsWith("Claude fixture final response", PackageIntegrity.JsonText(result["final_response"]!["text"]), StringComparison.Ordinal);
            var validation = RunnerContracts.ValidateNativeWorkerTerminalEvidence(result, RunnerContracts.ResolveRunContract(run.Path), ReferenceModel,
                expectedRunner: "claude", expectedMechanism: PackageIntegrity.JsonText(describe["delegation"]!["mechanism"]));
            Assert.True(validation.Valid, $"{name} terminal evidence: {string.Join(", ", validation.Failures)}");
            RunnerContracts.AssertNativeTerminalCaptureArtifact(result);
            Assert.Equal(470, EvalPaths.ReadInt(result["telemetry"]!["tokens"]!["value"]!["total_tokens"]));
            Assert.Equal(0.0125, result["telemetry"]!["cost"]!["value"]!.GetValue<double>());

            var log = ReadFakeLog(run);
            Assert.Single(log);
            var arguments = (log[0]["arguments"] as JsonArray)!.Select(n => PackageIntegrity.JsonText(n)).ToList();
            Assert.Equal(ReferenceModel, ArgumentAfter(arguments, "--model"));
            Assert.Equal(ReferenceEffort, ArgumentAfter(arguments, "--effort"));
            Assert.Equal(PackageIntegrity.JsonText(result["session"]!["id"]), ArgumentAfter(arguments, "--session-id"));
            Assert.DoesNotContain("--resume", arguments);
            Assert.DoesNotContain("--continue", arguments);
            Assert.DoesNotContain("--fallback-model", arguments);
            Assert.Contains("--safe-mode", arguments);
            Assert.Equal(ReferenceModel, PackageIntegrity.JsonText(log[0]["subagent_model"]));
            Assert.True(RunnerContracts.IsExactObservedPath(scope.HostConfig, PackageIntegrity.JsonText(log[0]["claude_config_dir"])), $"{name} authenticates with the harness's own configuration");
            Assert.False(RunnerContracts.IsExactObservedPath(PackageIntegrity.JsonText(log[0]["home"]), Path.GetDirectoryName(scope.HostConfig)!), $"{name} keeps HOME isolated");
            Assert.False(log[0]["credential_present"]!.GetValue<bool>(), $"{name} needs no exported credential");
            Assert.False(EvalPaths.IsPathInside(run.Root, PackageIntegrity.JsonText(log[0]["cwd"])), $"{name} runs from a projection outside the prepared run");
            Assert.Equal("purged", PackageIntegrity.JsonText(result["evidence"]!["claude_configuration"]!["session_data_cleanup"]));
            Assert.Contains(PackageIntegrity.JsonText(log[0]["cwd"]), File.ReadAllLines(Path.Combine(scope.HostConfig, "purge-log.txt")));
            Assert.False(log[0]["interaction_visible"]!.GetValue<bool>(), $"{name} projection never exposes interaction.json");
            Assert.False(Directory.Exists(PackageIntegrity.JsonText(result["evidence"]!["execution_paths"]!["physical_working_directory"])), $"{name} projection is removed");
        }

        Assert.NotEqual(PackageIntegrity.JsonText(withResult["session"]!["id"]), PackageIntegrity.JsonText(withoutResult["session"]!["id"]));
        Assert.True(ReadFakeLog(with)[0]["staged_skill_visible"]!.GetValue<bool>(), "with_skill keeps the staged skill path the prompt references");
        Assert.False(ReadFakeLog(without)[0]["staged_skill_visible"]!.GetValue<bool>(), "without_skill has no staged skill");
        Assert.False(Directory.Exists(Path.Combine(with.Repo, ".claude")), "no native skill is injected into or synced back to the logical repo");
    }

    [Fact]
    public async Task Execute_ShouldCopyAWorkspaceBackOverReadOnlyFilesSuchAsGitObjects()
    {
        using var scope = new Scope(tools);
        var run = TestRun.Create(scope.Iteration, "read-only", "without_skill");
        var file = Path.Combine(run.Repo, ".git", "objects", "0a", "17ff");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        await File.WriteAllTextAsync(file, "object", TestContext.Current.CancellationToken);
        File.SetAttributes(file, FileAttributes.ReadOnly);

        var result = await scope.RunAsync("execute", run);

        Assert.Equal("completed", PackageIntegrity.JsonText(result["status"]));
        Assert.True(File.Exists(file));
        EvalPaths.ClearReadOnlyAttributes(run.Repo);
    }

    [Theory]
    [InlineData("model-mismatch", "without_skill", "incompatible", "instead of the requested")]
    [InlineData("session-mismatch", "without_skill", "incompatible", "session other than")]
    [InlineData("candidate-leak", "without_skill", "incompatible", "without_skill .* listed the candidate")]
    [InlineData("candidate-leak", "with_skill", "incompatible", "with_skill .* listed the candidate")]
    [InlineData("ambient-leak", "without_skill", "incompatible", "host user skills despite --safe-mode: ambient-skill")]
    [InlineData("error", "without_skill", "failed", "error_during_execution")]
    public async Task Execute_ShouldFailClosedOnUntrustworthyEvidence(string scenario, string configuration, string status, string pattern)
    {
        using var scope = new Scope(tools);
        var run = TestRun.Create(scope.Iteration, scenario, configuration, scenario);

        var result = await scope.RunAsync("execute", run);

        Assert.Equal(status, PackageIntegrity.JsonText(result["status"]));
        Assert.Matches(pattern, PackageIntegrity.JsonText(result["exit"]!["failure"]!["message"]));
        Assert.NotEqual("available", PackageIntegrity.JsonText(result["final_response"]!["status"]));
    }

    [Fact]
    public async Task Execute_ShouldTerminateASessionThatExceedsTimeoutSeconds()
    {
        using var scope = new Scope(tools);
        var profile = TestRun.WriteProfile(Path.Combine(scope.Iteration, "timeout-profile.json"), "claude", ReferenceModel, ReferenceEffort, timeoutSeconds: 1);
        var run = TestRun.Create(scope.Iteration, "timeout", "without_skill", "timeout:30000");

        var result = await scope.RunAsync("execute", run, profile);

        Assert.Equal("timed_out", PackageIntegrity.JsonText(result["status"]));
    }

    [Fact]
    public async Task Preflight_ShouldRejectAModelAlias()
    {
        using var scope = new Scope(tools);
        var profile = TestRun.WriteProfile(Path.Combine(scope.Iteration, "alias-profile.json"), "claude", "opus", ReferenceEffort);
        var run = TestRun.Create(scope.Iteration, "alias", "without_skill");

        Assert.Equal("incompatible", PackageIntegrity.JsonText((await scope.RunAsync("preflight", run, profile))["status"]));
    }

    [Fact]
    public async Task Execute_ShouldContinueTheExactSessionForEveryScriptedTurn()
    {
        using var scope = new Scope(tools);
        var run = TestRun.Create(scope.Iteration, "scripted", "with_skill", interaction: ScriptedInteraction());

        var result = await scope.RunAsync("execute", run);

        Assert.Equal("completed", PackageIntegrity.JsonText(result["status"]));
        RunnerContracts.AssertInteractionResultEvidence(result, RunnerContracts.ResolveRunContract(run.Path));
        var log = ReadFakeLog(run);
        Assert.Equal(2, log.Count);
        var second = (log[1]["arguments"] as JsonArray)!.Select(n => PackageIntegrity.JsonText(n)).ToList();
        Assert.Equal(PackageIntegrity.JsonText(result["session"]!["id"]), ArgumentAfter(second, "--resume"));
        Assert.DoesNotContain("--session-id", second);
        Assert.Equal("Claude fixture final response turn 2", PackageIntegrity.JsonText(result["final_response"]!["text"]));
    }

    /// <summary>The per-turn timeout covers starting each turn's harness process.</summary>
    [Collection(ProcessTimingCollection.Name)]
    [Trait("Category", "Integration")]
    public sealed class TurnTimeout(RunnerToolsFixture tools, ITestOutputHelper output) : Test(output), IClassFixture<RunnerToolsFixture>
    {
        [Fact]
        public async Task Execute_ShouldGiveEveryScriptedTurnTheFullTimeout()
        {
            // Two 1.6-second turns under a 3-second timeout exceed one shared deadline (3.2 s of sleep alone) but fit the per-turn
            // budget with 1.4 s left for starting each turn.
            using var scope = new Scope(tools);
            var profile = TestRun.WriteProfile(Path.Combine(scope.Iteration, "slow-turns-profile.json"), "claude", ReferenceModel, ReferenceEffort, timeoutSeconds: 3);
            var run = TestRun.Create(scope.Iteration, "slow-turns", "without_skill", "slow-turns:1600", ScriptedInteraction());

            var result = await scope.RunAsync("execute", run, profile);

            Assert.Equal("completed", PackageIntegrity.JsonText(result["status"]));
            Assert.Equal(2, ReadFakeLog(run).Count);
        }
    }

    [Fact]
    public void ExecutionOverheadAllowance_ShouldCoverRepeatedPreflightProjectionAndPurge()
    {
        Assert.Equal(210, EvalSchemas.GetExecutionOverheadAllowanceSeconds("claude", hasPrerequisites: false));
        Assert.True(EvalSchemas.ClaudeExecutionOverheadAllowanceSeconds >= EvalSchemas.PreflightTimeoutSeconds + EvalSchemas.ClaudeSessionPurgeTimeoutSeconds);
    }

    [Fact]
    public async Task Preflight_ShouldVerifyDeclaredReadinessThroughTheRunnerProcessWithoutStartingASession()
    {
        using var scope = new Scope(tools);
        ReadinessFixtures.AddExecutables(scope.Bin);
        Task<JsonObject> Preflight(string path) => scope.RunAsync("preflight", path, scope.Profile);

        // Run each eval's paired arms concurrently while keeping the two multi-probe evals sequential to avoid excessive nested process bursts.
        var cases = new[] { 138, 139 }.ToDictionary(evalId => evalId, evalId => (IReadOnlyList<ReadinessFixtures.Arm>)
            [.. new[] { "with_skill", "without_skill" }.Select(mode => ReadinessFixtures.Create(TestRun.Create(scope.Iteration, $"readiness-{evalId}", mode), evalId))]);
        foreach (var arms in cases.Values)
        {
            await ReadinessFixtures.AssertPreflightsAsync(arms, Preflight, "runner-process");
        }
        Assert.All(cases.Values.SelectMany(arms => arms), arm => Assert.False(File.Exists(Path.Combine(arm.Run.Repo, "claude-fake-cli-log.jsonl")), "preflight never starts Claude print mode"));

        var changed = cases[139][0];
        var download = File.ReadAllBytes(changed.DownloadPath!);
        File.Delete(changed.DownloadPath!);
        var missing = await Preflight(changed.Run.Path);
        Assert.Equal("incompatible", PackageIntegrity.JsonText(missing["status"]));
        Assert.Matches("csrun\\.ps1", PackageIntegrity.JsonText(missing["readiness"]![0]!["diagnostic"]));

        File.WriteAllText(changed.DownloadPath!, "modified asset");
        var modified = await Preflight(changed.Run.Path);
        Assert.Equal("incompatible", PackageIntegrity.JsonText(modified["status"]));
        Assert.Matches("hash mismatch.*csrun\\.ps1", PackageIntegrity.JsonText(modified["readiness"]![0]!["diagnostic"]));
        File.WriteAllBytes(changed.DownloadPath!, download);

        var probes = (JsonArray)changed.Contract["prerequisites"]!["probes"]!;
        probes[0]!["outputPattern"] = "^PowerShell 0\\.";
        EvalPaths.WriteJsonFile(changed.Run.Path, changed.Contract);
        var other = cases[139][1];
        ((JsonArray)other.Contract["prerequisites"]!["executables"]!).Add("agentic-nonexistent-prerequisite");
        EvalPaths.WriteJsonFile(other.Run.Path, other.Contract);
        var outcomes = await Task.WhenAll(Preflight(changed.Run.Path), Preflight(other.Run.Path));
        var (badVersion, missingExecutable) = (outcomes[0], outcomes[1]);
        Assert.Equal("incompatible", PackageIntegrity.JsonText(badVersion["status"]));
        var lastCheck = (badVersion["readiness"] as JsonArray)!.Last()!;
        Assert.Equal("powershell", PackageIntegrity.JsonText(lastCheck["id"]));
        Assert.Matches("Observed: PowerShell 7", PackageIntegrity.JsonText(lastCheck["diagnostic"]));
        Assert.False(string.IsNullOrWhiteSpace(PackageIntegrity.JsonText(lastCheck["remediation"])));
        Assert.Equal("incompatible", PackageIntegrity.JsonText(missingExecutable["status"]));
        Assert.Equal("executable:agentic-nonexistent-prerequisite", PackageIntegrity.JsonText((missingExecutable["readiness"] as JsonArray)!.Last()!["id"]));
    }

    private static string ArgumentAfter(List<string> arguments, string name) => arguments[arguments.IndexOf(name) + 1];

    private static List<JsonObject> ReadFakeLog(TestRun run) =>
        File.ReadAllLines(Path.Combine(run.Repo, "claude-fake-cli-log.jsonl")).Where(l => l.Length > 0).Select(l => JsonNode.Parse(l)!.AsObject()).ToList();

    /// <summary>
    /// One isolated harness: a fake <c>claude</c> first on PATH, no exported credential, and a stand-in for the harness's
    /// own Claude Code configuration whose user skill mirrors this repository syncing its skills into ~/.claude/skills.
    /// </summary>
    private sealed class Scope : IDisposable
    {
        private readonly TempDirectory _root = new();
        private readonly RunnerToolsFixture _tools;
        private readonly Dictionary<string, string> _environment;

        public Scope(RunnerToolsFixture tools, bool signedIn = true)
        {
            _tools = tools;
            Bin = Path.Combine(_root.Path, "bin");
            Iteration = Directory.CreateDirectory(Path.Combine(_root.Path, "iteration-1")).FullName;
            HostConfig = Path.Combine(_root.Path, "host-claude-config");
            Directory.CreateDirectory(Path.Combine(HostConfig, "skills", "ambient-skill"));
            FakeHarness.WriteShim(Bin, "claude", FakeHarness.Assembly("Agentic.Tooling.FakeClaude", "claude"));
            Profile = TestRun.WriteProfile(Path.Combine(Iteration, "execution-profile.json"), "claude", ReferenceModel, ReferenceEffort);
            _environment = new Dictionary<string, string>
            {
                ["PATH"] = Bin + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH"),
                ["ANTHROPIC_API_KEY"] = string.Empty,
                ["CLAUDE_CODE_OAUTH_TOKEN"] = string.Empty,
                ["CLAUDE_CONFIG_DIR"] = signedIn ? HostConfig : Path.Combine(_root.Path, "missing-config"),
            };
        }

        public string Bin { get; }

        public string Iteration { get; }

        public string HostConfig { get; }

        public string Profile { get; }

        public Task<JsonObject> RunAsync(string command, TestRun? run = null, string? profile = null) =>
            _tools.RunAsync("claude", command, run?.Path, run is null ? null : profile ?? Profile, _environment, _root.Path);

        public Task<JsonObject> RunAsync(string command, string runPath, string profile) =>
            _tools.RunAsync("claude", command, runPath, profile, _environment, _root.Path);

        public void Dispose() => _root.Dispose();
    }
}
