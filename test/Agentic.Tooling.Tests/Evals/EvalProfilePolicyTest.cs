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
        EvalProfilePolicy.AssertAuthorized(Reference, null, null);
    }

    [Theory]
    [InlineData("claude", "claude-sonnet-5-6", "medium", "claude/claude-sonnet-5-6/medium")]
    [InlineData("codex", "gpt-6-luna", "high", "codex/gpt-6-luna/high")]
    [InlineData("opencode", "vertex/claude-3-5-sonnet-v2@20241022", null, "opencode/vertex/claude-3-5-sonnet-v2@20241022/default")]
    [InlineData("opencode", "provider/max", "max", "opencode/provider/max/max")]
    [InlineData("opencode", "provider/alternative", "none", "opencode/provider/alternative/none")]
    [InlineData("opencode", "provider/alternative#low", null, "opencode/provider/alternative#low/default")]
    public void AssertAuthorized_ShouldAcceptExactlyTheAuthorizedProfile(string runner, string model, string? effort, string authorized) =>
        EvalProfilePolicy.AssertAuthorized(new EvalProfile(runner, model, effort), authorized, "Compare \u201cthese\u201d profiles");

    /// <summary>The request sounds convincing in every case, because the policy must not depend on how it reads.</summary>
    [Theory]
    [InlineData("opencode", "provider/opencode", null, "claude/claude-sonnet-5-6/medium", "Use Sonnet")]
    [InlineData("claude", "claude-sonnet-5-5", "medium", "claude/claude-sonnet-5-6/medium", "Use Sonnet")]
    [InlineData("claude", "claude-sonnet-5-6", "medium", "claude//medium", "Use claude-sonnet-5-6")]
    [InlineData("claude", "claude-sonnet-5-6", "medium", "Use claude-sonnet-5-6", "Use claude-sonnet-5-6")]
    [InlineData("claude", "claude-sonnet-5-6", "high", "claude/claude-sonnet-5-6/very-high", "Use Sonnet at very-high effort")]
    [InlineData("claude", "claude-sonnet-5-6", "high", "claude/claude-sonnet-5-6/xhigh", "Use Sonnet at xhigh effort")]
    [InlineData("claude", "claude-sonnet-5-6", "high", "claude/claude-sonnet-5-6/none", "Use Sonnet")]
    [InlineData("opencode", "provider/qwen-max", "max", "opencode/other/qwen-max/max", "Use OpenCode with qwen-max at max effort")]
    [InlineData("opencode", "provider/alternative#high", null, "opencode/provider/alternative#very-high/default", "Use OpenCode at very-high")]
    [InlineData("codex", "gpt-6-luna", "high", "opencode/gpt-6-luna/high", "Use Luna")]
    [InlineData("opencode", "provider/alternative", "none", "opencode/provider/alternative/default", "Use OpenCode with alternative")]
    [InlineData("opencode", "provider/alternative", null, "opencode/provider/alternative/none", "Use OpenCode with alternative at none")]
    [InlineData("opencode", "provider/alternative", "default", "opencode/provider/alternative/default", "Use OpenCode with alternative")]
    [InlineData("opencode", "provider/a", "b/high", "opencode/provider/a/b/high", "Use OpenCode with provider/a/b at high effort")]
    public void AssertAuthorized_ShouldRefuseAnyOtherProfile(string runner, string model, string? effort, string authorized, string request) =>
        Assert.Throws<InvalidOperationException>(() => EvalProfilePolicy.AssertAuthorized(new EvalProfile(runner, model, effort), authorized, request));

    [Fact]
    public void AssertAuthorized_ShouldRefuseAnIncompleteAuthorization()
    {
        EvalProfile[] alternatives =
        [
            Reference with { Model = Reference.Model + "-9" },
            Reference with { ReasoningEffort = "max" },
            Reference with { ReasoningEffort = null },
            EvalProfilePolicy.DefaultFor("codex")!,
            new("opencode", "provider/alternative", null),
        ];
        foreach (var profile in alternatives)
        {
            Assert.Throws<InvalidOperationException>(() => EvalProfilePolicy.AssertAuthorized(profile, null, null));
            Assert.Throws<InvalidOperationException>(() => EvalProfilePolicy.AssertAuthorized(profile, null, $"Use {profile}"));
            Assert.Throws<InvalidOperationException>(() => EvalProfilePolicy.AssertAuthorized(profile, profile.ToString(), " "));
            // The default never replaces the profile a human asked for.
            Assert.Throws<InvalidOperationException>(() => EvalProfilePolicy.AssertAuthorized(Reference, profile.ToString(), $"Use {profile}"));
        }
    }

    [Theory]
    [InlineData("Use Sonnet\nand here is the rest of our conversation")]
    [InlineData("Use Sonnet with token=hidden")]
    [InlineData("Use Sonnet with key abcdefghij0123456789")]
    public void AssertAuthorized_ShouldRefuseToRecordOtherContentWithoutRepeatingIt(string request)
    {
        var profile = Reference with { Model = "claude-sonnet-5-6" };
        foreach (var content in new[] { request, "Use Sonnet " + new string('x', 200) })
        {
            var exception = Assert.Throws<InvalidOperationException>(() => EvalProfilePolicy.AssertAuthorized(profile, profile.ToString(), content));
            Assert.DoesNotContain(content, exception.Message, StringComparison.Ordinal);
        }
    }

    private static ResolvedExecutionProfile Resolved(string runner, string model, string? effort) =>
        new("execution-profile.json", [], string.Empty, runner, model, effort, string.Empty, string.Empty, 60, 1);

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
    public void Reserve_ShouldAdmitOneGradingPerIterationUntilItIsSaved()
    {
        using var temp = new TempDirectory();
        var first = Directory.CreateDirectory(temp.File("first")).FullName;
        var second = Directory.CreateDirectory(temp.File("second")).FullName;

        using (EvalGrader.Reserve(first))
        {
            Assert.Throws<InvalidOperationException>(() => EvalGrader.Reserve(first));
            EvalGrader.Reserve(second).Dispose();
        }

        // A failed run saved nothing, so grading may start again; a saved one is final.
        EvalGrader.Reserve(first).Dispose();
        File.WriteAllText(Path.Combine(first, "grading.json"), "{}");
        Assert.Throws<InvalidOperationException>(() => EvalGrader.Reserve(first));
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
    private static readonly string[] AlternativeSelection =
        ["--runner", "claude", "--model", AlternativeModel, "--authorized-profile", (Reference with { Model = AlternativeModel }).ToString(), "--human-request", AlternativeRequest];

    [Fact]
    public async Task Run_ShouldUseTheReferenceForEveryWorkerAndGrader()
    {
        using var scope = new SkillEvaluationScope();

        var result = await scope.EvaluateAsync("run");

        Assert.True(result.ExitCode == 0, result.Stderr);
        scope.AssertSessions(Reference.Model, workers: 2, graders: 2);
    }

    [Theory]
    [InlineData("model", null)]
    [InlineData("model", "yolo, you may run the evaluations")]
    [InlineData("effort", null)]
    [InlineData("reference", "Use another model")]
    public async Task Run_ShouldRefuseAnUnauthorizedProfileBeforeAnySessionOrPackage(string choice, string? request)
    {
        using var scope = new SkillEvaluationScope();
        string[] selection = choice switch
        {
            "model" => ["--runner", "claude", "--model", AlternativeModel],
            "effort" => ["--reasoning-effort", "max"],
            _ => ["--authorized-profile", $"claude/{AlternativeModel}/{Reference.ReasoningEffort}"],
        };

        var result = await scope.EvaluateAsync("run", [.. selection, .. request is null ? Array.Empty<string>() : ["--human-request", request]]);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains(EvalProfilePolicy.StopGuidance, result.Stderr, StringComparison.Ordinal);
        Assert.False(Directory.Exists(scope.Iteration));
        Assert.Empty(scope.Sessions);
    }

    [Fact]
    public async Task Run_ShouldNotSubstituteAnotherHarnessWhenTheReferenceIsUnavailable()
    {
        using var scope = new SkillEvaluationScope(claude: false);

        var result = await scope.EvaluateAsync("run");

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains(EvalProfilePolicy.StopGuidance, result.Stderr, StringComparison.Ordinal);
        Assert.False(Directory.Exists(scope.Iteration));
    }

    [Fact]
    public async Task Package_ShouldKeepAnAuthorizedAlternativeForWorkersAndGraders()
    {
        using var scope = new SkillEvaluationScope();
        await scope.PrepareAsync(AlternativeSelection);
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
        using var scope = new SkillEvaluationScope();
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
        using var scope = new SkillEvaluationScope();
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
        using var scope = new SkillEvaluationScope();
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
        using var scope = new SkillEvaluationScope();
        await scope.PrepareAsync(AlternativeSelection);
        foreach (var command in new[] { "fanout", "bridge" })
        {
            var phase = await scope.PackageAsync(command, "--iteration", scope.Iteration);
            Assert.True(phase.ExitCode == 0, phase.Stderr);
        }

        var manifest = EvalPaths.ReadJsonNode(scope.Manifest).AsObject();
        var original = File.ReadAllText(scope.Manifest);
        manifest["execution_selection"]!["authorized_profile"] = Reference.ToString();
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

    [Fact]
    public async Task Grade_ShouldStartNoSessionWhileAnotherInvocationGradesTheIteration()
    {
        using var scope = new SkillEvaluationScope();
        await scope.PrepareAsync();
        foreach (var command in new[] { "fanout", "bridge" })
        {
            var phase = await scope.PackageAsync(command, "--iteration", scope.Iteration);
            Assert.True(phase.ExitCode == 0, phase.Stderr);
        }

        using (EvalGrader.Reserve(scope.Iteration))
        {
            var refused = await scope.PackageAsync("grade", "--iteration", scope.Iteration);
            Assert.Equal(2, refused.ExitCode);
            Assert.Contains("No grading session was started", refused.Stderr, StringComparison.Ordinal);
            scope.AssertSessions(Reference.Model, workers: 2, graders: 0);
        }

        var results = await Task.WhenAll(
            scope.PackageAsync("grade", "--iteration", scope.Iteration),
            scope.PackageAsync("grade", "--iteration", scope.Iteration));

        Assert.Equal([0, 2], results.Select(result => result.ExitCode).Order());
        scope.AssertSessions(Reference.Model, workers: 2, graders: 2);
    }
}
