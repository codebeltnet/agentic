using System.Text.Json.Nodes;
using Agentic.Evals;
using Agentic.Tooling.Tests.Skills;
using Xunit;

namespace Agentic.Tooling.Tests.Evals;

/// <summary>
/// A consumer directory with one skill, evaluated through the real commands with a fake <c>claude</c> that records the model of
/// every worker and grader session it is asked for. No model is ever reached.
/// </summary>
internal sealed class SkillEvaluationScope : IDisposable
{
    private readonly TempDirectory root = new();
    private readonly TempDirectory packages = new();
    private readonly TempDirectory verification = new();
    private readonly Dictionary<string, string> environment;
    private readonly string config;

    public SkillEvaluationScope(bool claude = true, int cases = 1, string instructions = "Format a label.")
    {
        var skill = Directory.CreateDirectory(Path.Combine(root.Path, "label")).FullName;
        File.WriteAllText(Path.Combine(skill, "SKILL.md"), $"---\nname: label\n---\n{instructions}");
        File.WriteAllText(root.File("cases.json"), new JsonObject
        {
            ["evals"] = new JsonArray([.. Enumerable.Range(1, cases).Select(id => (JsonNode)new JsonObject
            {
                ["id"] = id, ["prompt"] = id == 1 ? "Label this" : $"Label number {id}", ["expected_output"] = "Fixture", ["expectations"] = new JsonArray("Is a label"),
            })]),
        }.ToJsonString());
        var bin = root.File("bin");
        FakeHarness.WriteShim(bin, "codex", FakeHarness.Assembly("Agentic.Tooling.FakeCodex", "codex"));
        if (claude) FakeHarness.WriteShim(bin, "claude", FakeHarness.Assembly("Agentic.Tooling.FakeClaude", "claude"));
        config = Directory.CreateDirectory(root.File("fake-config")).FullName;
        environment = new Dictionary<string, string>
        {
            // Without the fake, no host directory may supply a real claude either.
            ["PATH"] = claude ? bin + Path.PathSeparator + FakeHarness.HostPathWithoutSandbox() : bin,
            ["CLAUDE_CONFIG_DIR"] = config,
            ["ANTHROPIC_API_KEY"] = string.Empty,
            ["CLAUDE_CODE_OAUTH_TOKEN"] = string.Empty,
        };
    }

    public string Root => root.Path;

    public string Iteration => packages.File("iteration-1");

    public string Manifest => Path.Combine(Iteration, "manifest.json");

    public IReadOnlyList<JsonNode> Sessions => Directory.Exists(Path.Combine(config, "fake-sessions"))
        ? [.. Directory.GetFiles(Path.Combine(config, "fake-sessions")).Select(EvalPaths.ReadJsonNode)]
        : [];

    public Task<SkillScriptResult> EvaluateAsync(string command, params string[] selection) => RunAsync(AgenticCli.Assembly,
        ["skill-evaluations", command, "--skill", "label", "--definitions", "cases.json", "--output-root", packages.Path, .. selection]);

    /// <summary>
    /// Scripts the next grader session whose task contains <paramref name="task"/>; without a scripted answer, the fake confirms
    /// every assertion. Each answer is used once, in the order in which it was added.
    /// </summary>
    public void ScriptGrader(string task, string answer)
    {
        var directory = Directory.CreateDirectory(Path.Combine(config, "fake-grader")).FullName;
        File.WriteAllText(Path.Combine(directory, $"{Directory.GetFiles(directory).Length:D3}.json"), new JsonObject { ["task"] = task, ["answer"] = answer }.ToJsonString());
    }

    /// <summary>Makes every worker with a staged tool acquire it as <c>dnx</c> would: <c>staged</c> bytes, or <c>foreign</c> ones under the same version.</summary>
    public void ScriptWorkerTool(string package) => File.WriteAllText(Path.Combine(config, "fake-worker-tool.txt"), package);

    /// <summary>Verifies <see cref="Iteration"/> against a freshly prepared package, which has its own output directory.</summary>
    public Task<SkillScriptResult> VerifyAsync(params string[] selection) => RunAsync(AgenticCli.Assembly,
        ["skill-evaluations", "verify", "--previous", Iteration, "--skill", "label", "--definitions", "cases.json", "--output-root", verification.Path, .. selection]);

    public Task<SkillScriptResult> ResumeAsync() => RunAsync(AgenticCli.Assembly, ["skill-evaluations", "resume", "--iteration", Iteration]);

    public Task<SkillScriptResult> RunToolAsync(params string[] arguments) => RunAsync(AgenticCli.Assembly, arguments);

    public async Task PrepareAsync(params string[] selection)
    {
        var result = await EvaluateAsync("prepare", selection);
        Assert.True(result.ExitCode == 0, result.Stderr);
    }

    public Task<SkillScriptResult> PackageAsync(params string[] arguments) =>
        RunAsync(Path.Combine(Iteration, "tools", "eval-runners", "cli", "eval-runner.dll"), arguments);

    public void AssertSessions(string model, int workers, int graders)
    {
        Assert.All(Sessions, session => Assert.Equal((model, EvalProfilePolicy.Reference.ReasoningEffort), (session["model"]!.GetValue<string>(), session["effort"]?.GetValue<string>())));
        Assert.Equal((workers, graders), (Sessions.Count(session => session["role"]!.GetValue<string>() == "worker"), Sessions.Count(session => session["role"]!.GetValue<string>() == "grader")));
    }

    public void Dispose()
    {
        root.Dispose();
        packages.Dispose();
        verification.Dispose();
    }

    private Task<SkillScriptResult> RunAsync(string assembly, IReadOnlyList<string> arguments) =>
        SkillScript.RunAsync(DotnetHost.Resolve(), [assembly, .. arguments], root.Path, environment, TestContext.Current.CancellationToken);
}
