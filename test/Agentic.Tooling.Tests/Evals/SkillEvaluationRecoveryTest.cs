using System.Text.Json.Nodes;
using Agentic.Evals;
using Agentic.Tooling.Tests.Skills;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests.Evals;

/// <summary>Recovery through the real <c>skill-evaluations</c> command with a fake <c>claude</c>. No model is ever reached.</summary>
[Trait("Category", "Integration")]
public sealed class SkillEvaluationRecoveryTest(ITestOutputHelper output) : Test(output)
{
    private const string Malformed = "Every assertion passes.";
    private static readonly string Model = EvalProfilePolicy.Reference.Model;

    [Fact]
    public async Task Run_ShouldFinishAfterOneMalformedGraderResponse()
    {
        RequireReportTools();
        using var scope = new SkillEvaluationScope(cases: 2);
        scope.ScriptGrader("Label this", Malformed);

        var result = await scope.EvaluateAsync("run");

        Assert.True(result.ExitCode == 0, result.Stderr);
        scope.AssertSessions(Model, workers: 4, graders: 5);
    }

    [Fact]
    public async Task Resume_ShouldGradeOnlyTheOpenOperationsAndNeverRerunAWorker()
    {
        RequireReportTools();
        using var scope = new SkillEvaluationScope(cases: 2);
        // Both arms of the case answer malformed twice, whichever of them asks first.
        for (var answer = 0; answer < 4; answer++) scope.ScriptGrader("Label this", Malformed);

        var run = await scope.EvaluateAsync("run");

        Assert.Equal((1, string.Empty), (run.ExitCode, run.Stdout.Trim()));
        Assert.Contains("2 of 4 grading operations have no valid decision", run.Stderr, StringComparison.Ordinal);
        Assert.Contains("skill-evaluations resume --iteration", run.Stderr, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(scope.Iteration, "grading.json")));
        Assert.False(File.Exists(Path.Combine(scope.Iteration, "finalization.json")));
        scope.AssertSessions(Model, workers: 4, graders: 6);

        var resumed = await scope.ResumeAsync();

        Assert.True(resumed.ExitCode == 0, resumed.Stderr);
        scope.AssertSessions(Model, workers: 4, graders: 8);
        var verified = await scope.VerifyAsync();
        Assert.True(verified.ExitCode == 0, verified.Stderr);
        var again = await scope.ResumeAsync();
        Assert.Equal(1, again.ExitCode);
        Assert.Contains("already finalized", again.Stderr, StringComparison.Ordinal);
        scope.AssertSessions(Model, workers: 4, graders: 8);
    }

    [Fact]
    public async Task Resume_ShouldRefuseAnEvaluationWhoseWorkersNeverFinished()
    {
        using var scope = new SkillEvaluationScope();
        await scope.PrepareAsync();

        var result = await scope.ResumeAsync();

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("Worker sessions are never repeated by resume", result.Stderr, StringComparison.Ordinal);
        Assert.Empty(scope.Sessions);
    }

    [Theory]
    [InlineData("resume")]
    [InlineData("resume", "--iteration", "missing")]
    [InlineData("resume", "--iteration", ".", "--model", "another")]
    public async Task Resume_ShouldFollowTheCommandContract(params string[] arguments)
    {
        using var scope = new SkillEvaluationScope();

        Assert.Equal(2, (await scope.RunToolAsync(["skill-evaluations", .. arguments])).ExitCode);
    }

    internal static void RequireReportTools()
    {
        if (UpstreamReportTools.Find() is null) Assert.Skip("Python is unavailable on this host; CI provisions it and requires this test.");
    }
}

/// <summary>The tool under evaluation through the real commands, packed from this checkout. Separate from the recovery tests, so that both run at the same time.</summary>
[Trait("Category", "Integration")]
public sealed class SkillEvaluationProvenanceTest(ITestOutputHelper output) : Test(output)
{
    private const string CliVersion = "1.2.3";
    private const string CliInstructions = "Run `dnx Codebelt.Agentic.Cli --yes -- --version`.";
    private static readonly string Model = EvalProfilePolicy.Reference.Model;

    [Fact]
    public async Task Run_ShouldEvaluateWithTheBuildOfTheCheckoutItWasBuiltFrom()
    {
        SkillEvaluationRecoveryTest.RequireReportTools();
        using var scope = new SkillEvaluationScope(instructions: CliInstructions);
        scope.ScriptWorkerTool("staged");

        var result = await scope.EvaluateAsync("run", "--cli-version", CliVersion);

        Assert.True(result.ExitCode == 0, result.Stderr);
        var evidence = EvalPaths.ReadJsonNode(Path.Combine(scope.Iteration, "finalization.json"))[AgenticCliEvidence.Key]!;
        var build = $"{CliVersion}+local.{Agentic.Tooling.Validation.AgenticCliBuild.Fingerprint(SkillScript.RepositoryRoot)}";
        Assert.Equal(("resolved", build, "development", "checkout"), (evidence["status"]!.ToString(), evidence["intended"]!["build"]!.ToString(), evidence["intended"]!["kind"]!.ToString(), evidence["intended"]!["source"]!.ToString()));
        Assert.Equal(["resolved/1", "available/0"], evidence["arms"]!.AsArray().Select(arm => $"{arm!["status"]}/{arm["invocations"]}"));

        // Repacking the same sources gives other bytes and still verifies.
        var verified = await scope.VerifyAsync("--cli-version", CliVersion);
        Assert.True(verified.ExitCode == 0, verified.Stderr);
    }

    [Fact]
    public async Task Grade_ShouldStartNoGraderWhenAWorkerRanAnotherBuild()
    {
        using var scope = new SkillEvaluationScope(instructions: CliInstructions);
        scope.ScriptWorkerTool("foreign");
        await scope.PrepareAsync("--cli-version", CliVersion);
        foreach (var command in new[] { "fanout", "bridge" })
        {
            var phase = await scope.PackageAsync(command, "--iteration", scope.Iteration);
            Assert.True(phase.ExitCode == 0, phase.Stderr);
        }

        var result = await scope.PackageAsync("grade", "--iteration", scope.Iteration);

        Assert.Equal(2, result.ExitCode);
        Assert.Contains("CLI provenance failure", result.Stderr, StringComparison.Ordinal);
        scope.AssertSessions(Model, workers: 2, graders: 0);
    }
}
