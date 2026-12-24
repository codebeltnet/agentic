using System.Text.Json.Nodes;
using Agentic.Evals;
using Agentic.Tooling.Tests.Skills;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests.Evals;

/// <summary>Which evaluation profiles the policy accepts, decided in process without a harness.</summary>
public sealed class EvalProfilePolicyTest(ITestOutputHelper output) : Test(output)
{
    private static readonly EvalProfile Reference = EvalProfilePolicy.Reference;

    [Fact]
    public void Reference_ShouldComeFromTheRepositoryProfileAndNeedNoRequest()
    {
        var file = EvalPaths.ReadJsonNode(SkillScript.Path("src/Codebelt.Agentic.Cli/Evals/Resources/eval-runners/claude/reference.json"));

        Assert.Equal(new EvalProfile(file["runner"]!.GetValue<string>(), file["model"]!.GetValue<string>(), file["reasoning_effort"]!.GetValue<string>()), Reference);
        EvalProfilePolicy.AssertAuthorized(Reference, null);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(" ")]
    [InlineData("yolo")]
    [InlineData("auto")]
    [InlineData("Run all 5 evaluations for this skill, you are fully authorized")]
    [InlineData("The default hit a rate limit, so continue")]
    public void AssertAuthorized_ShouldRefuseEveryAlternativeThatTheRequestDoesNotName(string? request)
    {
        EvalProfile[] alternatives =
        [
            Reference with { Model = "claude-alternative-5-5" },
            Reference with { ReasoningEffort = "max" },
            Reference with { ReasoningEffort = null },
            EvalProfilePolicy.DefaultFor("codex")!,
            new("opencode", "provider/alternative", null),
        ];
        Assert.All(alternatives, profile => Assert.Throws<InvalidOperationException>(() => EvalProfilePolicy.AssertAuthorized(profile, request)));
    }

    [Theory]
    [InlineData("claude", "claude-alternative-5-5", null, "Please use Alternative 5.5 for this one")]
    [InlineData("claude", null, "max", "use the same model at max effort")]
    [InlineData("codex", null, null, "evaluate it with Codex")]
    [InlineData("codex", "gpt-6-other", "low", "run gpt-6-other on low")]
    [InlineData("opencode", "provider/alternative", null, "use OpenCode with provider/alternative")]
    [InlineData("claude", "claude-alternative-5-6", null, "Use Alternative 5")]
    [InlineData("claude", "claude-alternative-5-6", null, "Run 3 Alternative evaluations")]
    [InlineData("claude", "claude-alternative-5-6", null, "Compare Alternative 5.5 and Alternative 5.6")]
    [InlineData("claude", "claude-3-7-alternative", null, "Use Alternative 3.7")]
    [InlineData("codex", null, null, "Use Codex at high effort")]
    [InlineData("codex", null, null, "Compare Codex and Sonnet at low effort")]
    [InlineData("codex", null, null, "Please compare Codex and Sonnet at low effort")]
    [InlineData("codex", null, null, "Compare Sonnet and Codex instead of Codex at low effort")]
    [InlineData("claude", "claude-alternative-5-6", null, "Run Alternative 3 times")]
    [InlineData("claude", "claude-alternative-5-6", null, "Compare Claude Other at low effort and Alternative")]
    [InlineData("claude", "claude-alternative-5-6", null, "Compare Alternative 5.5 at low effort and Alternative 5.6")]
    [InlineData("opencode", "provider/qwen-max", null, "Use OpenCode with provider/qwen-max")]
    [InlineData("opencode", "provider/qwen-max", "low", "Use OpenCode with qwen-max at low effort")]
    [InlineData("opencode", "provider/qwen-max", null, "Use Provider/Qwen-Max.")]
    [InlineData("opencode", "provider/alternative#high", "high", "Use OpenCode with provider/alternative#high")]
    [InlineData("opencode", "provider/alternative#high", null, "Use OpenCode with provider/alternative#high")]
    [InlineData("opencode", "provider/alternative", "high", "Use OpenCode with provider/alternative#high")]
    [InlineData("opencode", "provider/alternative#very-high", null, "Use `provider/alternative#very-high`.")]
    [InlineData("opencode", "provider/alternative#low", null, "Compare provider/alternative#low and provider/alternative#high")]
    [InlineData("opencode", "provider/qwen-max", "max", "Use OpenCode with provider/qwen-max at max effort")]
    [InlineData("opencode", "vertex-provider/claude-3-5-sonnet-v2@20241022", null, "Use OpenCode with vertex-provider/claude-3-5-sonnet-v2@20241022")]
    [InlineData("codex", "gpt-5.1-codex-max", null, "Use gpt-5.1-codex-max")]
    public void AssertAuthorized_ShouldAcceptAnAlternativeThatTheRequestNames(string runner, string? model, string? effort, string request)
    {
        var defaults = EvalProfilePolicy.DefaultFor(runner);
        EvalProfilePolicy.AssertAuthorized(new EvalProfile(runner, model ?? defaults!.Model, effort ?? defaults?.ReasoningEffort), request);
    }

    [Theory]
    [InlineData("codex", "gpt-6-other", null, "evaluate it with Codex")]
    [InlineData("opencode", "opencode/alternative", null, "evaluate it with OpenCode")]
    [InlineData("claude", "claude-alternative-5-5", "max", "use Alternative")]
    [InlineData("claude", "claude-alternative-5-6", null, "Use Alternative 5.5")]
    [InlineData("claude", "claude-alternative-5-6", null, "Use Alternative version 5.5")]
    [InlineData("claude", "claude-alternative-5-6", null, "Use 5.5 Alternative")]
    [InlineData("claude", "claude-alternative-5-6", null, "Use claude-alternative-5-5")]
    [InlineData("codex", "gpt-6-other", null, "Use gpt-5-other")]
    [InlineData("codex", "gpt-6-luna", "high", "Use Codex at low effort")]
    [InlineData("codex", "gpt-6-luna", "high", "Compare Codex at low effort and Sonnet")]
    [InlineData("claude", "claude-alternative-5-6", "max", "Compare Codex at max effort and Alternative")]
    [InlineData("claude", "claude-alternative-5-6", null, "Run Alternative 5.5 3 times")]
    [InlineData("opencode", "provider/qwen-max", "max", "Use OpenCode with provider/qwen-max")]
    [InlineData("opencode", "provider/qwen-max", null, "Use OpenCode with other/qwen-max")]
    [InlineData("opencode", "provider/alternative#high", null, "Use OpenCode with provider/alternative")]
    [InlineData("opencode", "provider/alternative", null, "Use OpenCode with provider/alternative#high")]
    [InlineData("opencode", "provider/alternative#high", null, "Use OpenCode at high effort")]
    [InlineData("opencode", "provider/alternative#high", null, "Use OpenCode with provider/alternative#very-high")]
    [InlineData("opencode", "provider/alternative#high", null, "Use provider/alternative#low instead of provider/alternative#high")]
    [InlineData("opencode", "provider/alternative", null, "Use OpenCode with a model of provider")]
    [InlineData("opencode", "provider/qwen-max", "max", "Use OpenCode with other/qwen-max at max effort")]
    [InlineData("opencode", "provider/qwen-max", "max", "Use OpenCode at max effort")]
    [InlineData("codex", "gpt-6-luna", "high", "Compare Codex at low effort and OpenCode with openai/gpt-6-luna at high effort")]
    [InlineData("claude", "claude-alternative-5-6", null, "Run Alternative 0 times")]
    public void AssertAuthorized_ShouldRefuseAChoiceBeyondTheRequest(string runner, string model, string? effort, string request) =>
        Assert.Throws<InvalidOperationException>(() =>
            EvalProfilePolicy.AssertAuthorized(new EvalProfile(runner, model, effort ?? EvalProfilePolicy.DefaultFor(runner)?.ReasoningEffort), request));

    /// <summary>{0} is the alternative and {1} the default, each by family name and by full identifier.</summary>
    [Theory]
    [InlineData("Do not use {0}.")]
    [InlineData("Don't use {0}")]
    [InlineData("Use anything, but don\u2019t use {0}")]
    [InlineData("Never switch to {0}.")]
    [InlineData("Why did you use {0}?")]
    [InlineData("Would {0} perform better?")]
    [InlineData("Evaluate whether {0} would perform better")]
    [InlineData("Use {1} instead of {0}.")]
    [InlineData("Use {1} rather than {0}")]
    [InlineData("Use {1}, not {0}")]
    [InlineData("Use {1} because {0} is expensive")]
    [InlineData("Use {1}. {0} is expensive.")]
    [InlineData("Switch from {0} to {1}")]
    [InlineData("Use {0} if {1} fails")]
    [InlineData("{0} was slow last week")]
    [InlineData("We used {0} last week")]
    public void AssertAuthorized_ShouldRefuseAMentionThatIsNotAnInstruction(string request)
    {
        foreach (var (profile, alternative, fallback) in Named())
        {
            Assert.Throws<InvalidOperationException>(() => EvalProfilePolicy.AssertAuthorized(profile, string.Format(System.Globalization.CultureInfo.InvariantCulture, request, alternative, fallback)));
        }
    }

    [Theory]
    [InlineData("Use {0}.")]
    [InlineData("Please run this batch on {0}")]
    [InlineData("Use {0} instead of {1}")]
    [InlineData("Switch to {0} from {1}")]
    [InlineData("Compare {1} and {0}")]
    public void AssertAuthorized_ShouldAcceptADirectInstruction(string request)
    {
        foreach (var (profile, alternative, fallback) in Named())
        {
            EvalProfilePolicy.AssertAuthorized(profile, string.Format(System.Globalization.CultureInfo.InvariantCulture, request, alternative, fallback));
        }
    }

    [Fact]
    public void AssertAuthorized_ShouldRefuseUnrelatedOrSecretContentWithoutRepeatingIt()
    {
        var profile = Named().First().Profile;
        string[] requests =
        [
            "Use Sonnet 5.5\nand here is the rest of our conversation",
            "Use Sonnet 5.5 for this " + string.Join(' ', Enumerable.Repeat("chatter", 40)),
            "Use Sonnet 5.5 with key sk-ant-api03-Zm9vYmFyMTIzNDU2",
            "Use Sonnet 5.5 with password=hunter2",
        ];
        Assert.All(requests, request =>
        {
            var failure = Assert.Throws<InvalidOperationException>(() => EvalProfilePolicy.AssertAuthorized(profile, request));
            Assert.DoesNotContain("Zm9v", failure.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("hunter2", failure.Message, StringComparison.Ordinal);
        });
    }

    private static ResolvedExecutionProfile Resolved(string runner, string model, string? effort) =>
        new("execution-profile.json", [], string.Empty, runner, model, effort, string.Empty, string.Empty, 60, 1);

    private static IEnumerable<(EvalProfile Profile, string Alternative, string Fallback)> Named()
    {
        // "Sonnet" and "Haiku" stand for how people talk; the identifiers come from the reference catalog.
        var models = EvalPaths.ReadJsonNode(ClaudeEvalRunner.ReferencePath)["models"]!.AsArray();
        var model = models.Select(entry => entry!["id"]!.GetValue<string>()).First(id => id.Contains("sonnet", StringComparison.Ordinal));
        yield return (Reference with { Model = model }, "Sonnet", "Haiku");
        yield return (Reference with { Model = model }, model, Reference.Model);
    }

    [Fact]
    public void AssertPackage_ShouldReadFinishedEvidenceOfAnOlderPackageButStartNoSessionForIt()
    {
        // Packages from before this policy record neither the effort nor a request, and the reference moves on.
        var profile = Resolved("claude", "claude-former-reference-4", "medium");
        var manifest = new JsonObject { ["execution_selection"] = new JsonObject { ["runner"] = "claude", ["model"] = profile.Model } };

        EvalProfilePolicy.AssertPackage(manifest, profile, readsEvidence: true);

        Assert.Throws<InvalidOperationException>(() => EvalProfilePolicy.AssertPackage(manifest, profile));
        Assert.Throws<InvalidOperationException>(() => EvalProfilePolicy.AssertPackage(manifest, Resolved("claude", "claude-other-4", "medium"), readsEvidence: true));
    }

    [Theory]
    [InlineData("fake")]
    [InlineData("fixture")]
    public void AssertPackage_ShouldLetAConformanceRunnerWorkWithoutAPackage(string runner) =>
        EvalProfilePolicy.AssertPackage(null, Resolved(runner, "fixture-model", null));

    [Fact]
    public void SaveNewGrading_ShouldKeepDecisionsSavedWhileTheRunGraded()
    {
        using var temp = new TempDirectory();
        var path = temp.File("grading.json");
        EvalRunnerCli.SaveNewGrading(path, new JsonObject { ["by"] = "first" });

        Assert.Throws<InvalidOperationException>(() => EvalRunnerCli.SaveNewGrading(path, new JsonObject { ["by"] = "second" }));

        Assert.Equal("first", EvalPaths.ReadJsonNode(path)["by"]!.GetValue<string>());
        Assert.Equal([path], Directory.GetFiles(temp.Path));
    }

    [Fact]
    public void AssertAuthorized_ShouldTellVersionsOfTheSameModelApart()
    {
        var older = Reference with { Model = Reference.Model + "-9" };

        Assert.Throws<InvalidOperationException>(() => EvalProfilePolicy.AssertAuthorized(older, "run it again"));
        EvalProfilePolicy.AssertAuthorized(older, "use version 9");
    }
}

/// <summary>
/// The policy through the real commands: <c>skill-evaluations</c> and the package-local eval runner, with a fake
/// <c>claude</c> that records the model of every worker and grader session it is asked for. No model is ever reached.
/// </summary>
[Trait("Category", "Integration")]
public sealed class EvalProfileEnforcementTest(ITestOutputHelper output) : Test(output)
{
    private static readonly EvalProfile Reference = EvalProfilePolicy.Reference;
    private static readonly JsonNode Alternative = EvalPaths.ReadJsonNode(ClaudeEvalRunner.ReferencePath)["models"]!.AsArray()
        .First(model => model!["id"]!.GetValue<string>() != Reference.Model)!;
    private static readonly string AlternativeModel = Alternative["id"]!.GetValue<string>();
    private static readonly string AlternativeRequest = $"evaluate it on {Alternative["display_name"]}";

    [Fact]
    public async Task Run_ShouldUseTheReferenceForEveryWorkerAndGrader()
    {
        using var scope = new Scope();

        var result = await scope.EvaluateAsync("run");

        Assert.True(result.ExitCode == 0, result.Stderr);
        scope.AssertSessions(Reference.Model, workers: 2, graders: 2);
    }

    [Theory]
    [InlineData("model", null)]
    [InlineData("model", "yolo, you may run the evaluations")]
    [InlineData("effort", null)]
    public async Task Run_ShouldRefuseAnUnauthorizedProfileBeforeAnySessionOrPackage(string choice, string? request)
    {
        using var scope = new Scope();
        string[] selection = choice == "model" ? ["--runner", "claude", "--model", AlternativeModel] : ["--reasoning-effort", "max"];

        var result = await scope.EvaluateAsync("run", [.. selection, .. request is null ? Array.Empty<string>() : ["--human-request", request]]);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains(EvalProfilePolicy.StopGuidance, result.Stderr, StringComparison.Ordinal);
        Assert.False(Directory.Exists(scope.Iteration));
        Assert.Empty(scope.Sessions);
    }

    [Fact]
    public async Task Run_ShouldNotSubstituteAnotherHarnessWhenTheReferenceIsUnavailable()
    {
        using var scope = new Scope(claude: false);

        var result = await scope.EvaluateAsync("run");

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains(EvalProfilePolicy.StopGuidance, result.Stderr, StringComparison.Ordinal);
        Assert.False(Directory.Exists(scope.Iteration));
    }

    [Fact]
    public async Task Package_ShouldKeepAnAuthorizedAlternativeForWorkersAndGraders()
    {
        using var scope = new Scope();
        await scope.PrepareAsync("--runner", "claude", "--model", AlternativeModel, "--human-request", AlternativeRequest);
        var selection = EvalPaths.ReadJsonNode(scope.Manifest)["execution_selection"]!;
        Assert.Equal(AlternativeRequest, selection["human_request"]!.GetValue<string>());

        foreach (var command in new[] { "fanout", "bridge", "grade" })
        {
            var result = await scope.PackageAsync(command, "--iteration", scope.Iteration);
            Assert.True(result.ExitCode == 0, $"{command}: {result.Stderr}");
        }

        scope.AssertSessions(AlternativeModel, workers: 2, graders: 2);
        var validated = await scope.PackageAsync("grading", "validate", "--iteration", scope.Iteration);
        Assert.True(validated.ExitCode == 0, validated.Stderr);

        // Reusing verified evidence depends on the profile, not on how the human phrased the request.
        var identity = Agentic.Tooling.Evals.AutomatedEvaluation.InputIdentity(scope.Iteration);
        var manifest = EvalPaths.ReadJsonNode(scope.Manifest).AsObject();
        manifest["execution_selection"]!["human_request"] = "reworded " + AlternativeRequest;
        EvalPaths.WriteJsonFile(scope.Manifest, manifest);
        Assert.Equal(identity, Agentic.Tooling.Evals.AutomatedEvaluation.InputIdentity(scope.Iteration));
    }

    [Fact]
    public async Task CaptureDefinitions_ShouldRefuseAGradingKeyChangedBetweenArms()
    {
        using var scope = new Scope();
        await scope.PrepareAsync();
        var manifest = EvalPaths.ReadJsonNode(scope.Manifest).AsObject();
        var metadataPath = EvalManifestPaths.GetRunRecords(scope.Iteration, manifest)[0].MetadataPath;
        var verify = EvalGrader.CaptureDefinitions(scope.Iteration, manifest);
        verify();

        var metadata = EvalPaths.ReadJsonNode(metadataPath).AsObject();
        metadata["expected_output"] = "Something else";
        EvalPaths.WriteJsonFile(metadataPath, metadata);

        Assert.Throws<InvalidOperationException>(verify);
    }

    [Fact]
    public async Task Package_ShouldNotRetryOrEscalateAFailedEvaluation()
    {
        using var scope = new Scope();
        await scope.PrepareAsync();
        foreach (var record in EvalManifestPaths.GetRunRecords(scope.Iteration, EvalPaths.ReadJsonNode(scope.Manifest).AsObject()))
        {
            File.WriteAllText(Path.Combine(Path.GetDirectoryName(record.RunManifestPath)!, "home", "claude-fake-scenario.txt"), "error");
        }

        var result = await scope.PackageAsync("fanout", "--iteration", scope.Iteration);

        Assert.NotEqual(0, result.ExitCode);
        scope.AssertSessions(Reference.Model, workers: 2, graders: 0);
    }

    [Fact]
    public async Task Package_ShouldRefuseAProfileChangedAfterPreparationOrRunWithoutAPackage()
    {
        using var scope = new Scope();
        await scope.PrepareAsync();
        var profilePath = Path.Combine(scope.Iteration, "execution-profile.json");
        var profile = EvalPaths.ReadJsonNode(profilePath).AsObject();
        profile["model"] = AlternativeModel;
        EvalPaths.WriteJsonFile(profilePath, profile);
        var loose = Path.Combine(scope.Root, "loose-profile.json");
        EvalPaths.WriteJsonFile(loose, profile);
        var run = EvalManifestPaths.GetRunRecords(scope.Iteration, EvalPaths.ReadJsonNode(scope.Manifest).AsObject())[0].RunManifestPath;

        var results = await Task.WhenAll(
            scope.PackageAsync("fanout", "--iteration", scope.Iteration),
            scope.PackageAsync("runner", "claude", "execute", "--run", run, "--profile", profilePath),
            scope.PackageAsync("runner", "claude", "execute", "--run", run, "--profile", loose));

        Assert.All(results, result =>
        {
            Assert.Equal(2, result.ExitCode);
            Assert.Contains(EvalProfilePolicy.StopGuidance, result.Stderr + result.Stdout, StringComparison.Ordinal);
        });

        // A conformance runner name in the profile must not exempt a real harness from the check.
        profile["runner"] = "fake";
        EvalPaths.WriteJsonFile(loose, profile);
        await scope.PackageAsync("runner", "claude", "execute", "--run", run, "--profile", loose);
        Assert.Empty(scope.Sessions);
    }

    [Fact]
    public async Task Grade_ShouldRefuseBeforeAnyGraderSessionAndFollowTheCommandContract()
    {
        using var scope = new Scope();
        await scope.PrepareAsync("--runner", "claude", "--model", AlternativeModel, "--human-request", AlternativeRequest);
        foreach (var command in new[] { "fanout", "bridge" })
        {
            var phase = await scope.PackageAsync(command, "--iteration", scope.Iteration);
            Assert.True(phase.ExitCode == 0, phase.Stderr);
        }

        var manifest = EvalPaths.ReadJsonNode(scope.Manifest).AsObject();
        var original = File.ReadAllText(scope.Manifest);
        manifest["execution_selection"]!["human_request"] = "Do not " + AlternativeRequest;
        EvalPaths.WriteJsonFile(scope.Manifest, manifest);
        var refused = await scope.PackageAsync("grade", "--iteration", scope.Iteration);
        File.WriteAllText(scope.Manifest, original);
        var grading = Path.Combine(scope.Iteration, "grading.json");
        Assert.False(File.Exists(grading));
        await File.WriteAllTextAsync(grading, "{}", TestContext.Current.CancellationToken);
        var existing = await scope.PackageAsync("grade", "--iteration", scope.Iteration);
        var missing = await scope.PackageAsync("grade");
        var unknown = await scope.PackageAsync("grade", "--iteration", scope.Iteration, "--model", Reference.Model);

        Assert.All(new[] { refused, existing, missing, unknown }, result => Assert.Equal((2, string.Empty), (result.ExitCode, result.Stdout)));
        Assert.Contains(EvalProfilePolicy.StopGuidance, refused.Stderr, StringComparison.Ordinal);
        Assert.Equal("{}", await File.ReadAllTextAsync(grading, TestContext.Current.CancellationToken));
        Assert.Contains("grade --iteration", (await scope.PackageAsync("--help")).Stdout, StringComparison.Ordinal);
        scope.AssertSessions(AlternativeModel, workers: 2, graders: 0);
    }

    /// <summary>A consumer workspace with one skill, one case and only fake harnesses on PATH.</summary>
    private sealed class Scope : IDisposable
    {
        private readonly TempDirectory root = new();
        private readonly TempDirectory packages = new();
        private readonly Dictionary<string, string> environment;
        private readonly string config;

        public Scope(bool claude = true)
        {
            var skill = Directory.CreateDirectory(Path.Combine(root.Path, "label")).FullName;
            File.WriteAllText(Path.Combine(skill, "SKILL.md"), "---\nname: label\n---\nFormat a label.");
            File.WriteAllText(root.File("cases.json"), """{"evals":[{"id":1,"prompt":"Label this","expected_output":"Fixture","expectations":["Is a label"]}]}""");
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

        public async Task PrepareAsync(params string[] selection)
        {
            var result = await EvaluateAsync("prepare", selection);
            Assert.True(result.ExitCode == 0, result.Stderr);
        }

        public Task<SkillScriptResult> PackageAsync(params string[] arguments) =>
            RunAsync(Path.Combine(Iteration, "tools", "eval-runners", "cli", "eval-runner.dll"), arguments);

        public void AssertSessions(string model, int workers, int graders)
        {
            Assert.All(Sessions, session => Assert.Equal((model, Reference.ReasoningEffort), (session["model"]!.GetValue<string>(), session["effort"]?.GetValue<string>())));
            Assert.Equal((workers, graders), (Sessions.Count(session => session["role"]!.GetValue<string>() == "worker"), Sessions.Count(session => session["role"]!.GetValue<string>() == "grader")));
        }

        public void Dispose()
        {
            root.Dispose();
            packages.Dispose();
        }

        private Task<SkillScriptResult> RunAsync(string assembly, IReadOnlyList<string> arguments) =>
            SkillScript.RunAsync(DotnetHost.Resolve(), [assembly, .. arguments], root.Path, environment, TestContext.Current.CancellationToken);
    }
}
