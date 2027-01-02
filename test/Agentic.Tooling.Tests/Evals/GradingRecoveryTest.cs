using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Agentic.Evals;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests.Evals;

/// <summary>Which grader responses follow the contract. A failed assertion always does.</summary>
public sealed class GraderResponseTest(ITestOutputHelper output) : Test(output)
{
    [Fact]
    public void ParseResponse_ShouldAcceptFailedAssertions()
    {
        var decisions = EvalGrader.ParseResponse("""[{"passed":false,"evidence":"Absent"},{"passed":true,"evidence":"Present"}]""", 2);

        Assert.Equal([false, true], decisions.Select(decision => decision!["passed"]!.GetValue<bool>()));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("  ")]
    [InlineData("All assertions pass.")]
    [InlineData("```json\n[{\"passed\":true,\"evidence\":\"x\"}]\n```")]
    [InlineData("""[{"passed":true,"evidence":"x"}""")]
    [InlineData("""{"passed":true,"evidence":"x"}""")]
    [InlineData("[]")]
    [InlineData("""[{"passed":true,"evidence":"x"},{"passed":true,"evidence":"y"}]""")]
    [InlineData("""[{"passed":"true","evidence":"x"}]""")]
    [InlineData("""[{"passed":true,"evidence":" "}]""")]
    [InlineData("""[{"passed":true}]""")]
    [InlineData("""[{"passed":true,"evidence":"x","note":"y"}]""")]
    [InlineData("""[{"passed":true,"passed":false,"evidence":"x"}]""")]
    [InlineData("[null]")]
    public void ParseResponse_ShouldRejectWhatBreaksTheContract(string? response) =>
        Assert.Throws<RejectedResponseException>(() => EvalGrader.ParseResponse(response, 1));
}

/// <summary>
/// Recovery of grading over really executed and frozen fixture workers, with scripted grader sessions in process. Every session goes
/// through the fixture runner, so its evidence is checked as in production, and no model is ever reached.
/// </summary>
[Trait("Category", "Integration")]
public sealed class GradingRecoveryTest(ITestOutputHelper output) : Test(output)
{
    private const string Pass = """[{"passed":true,"evidence":"Confirmed"}]""";
    private const string Fail = """[{"passed":false,"evidence":"Refuted"}]""";
    private const string Malformed = "Sure! Every assertion passes.";

    [Fact]
    public async Task GradeAsync_ShouldRetryOnlyTheMalformedOperationOnce()
    {
        using var scope = await GradingScope.CreateAsync(evals: 3);
        scope.Script("2-with_skill", Malformed, Pass);

        var grading = await scope.GradeAsync();

        Assert.Equal(6, grading["grading"]!.AsArray().Count);
        Assert.Equal(2, scope.Sessions["2-with_skill"]);
        Assert.All(scope.Sessions.Where(entry => entry.Key != "2-with_skill"), entry => Assert.Equal(1, entry.Value));
        var rejected = EvalPaths.ReadJsonNode(Path.Combine(scope.Decisions, "rejected", "2-with_skill-1.json"));
        Assert.Equal(Malformed, rejected["response"]!.GetValue<string>());
    }

    [Fact]
    public async Task GradeAsync_ShouldKeepLegitimateFailuresWithoutRetry()
    {
        using var scope = await GradingScope.CreateAsync(evals: 2);
        scope.Script("1-with_skill", Fail, Pass);

        var grading = await scope.GradeAsync();

        Assert.Equal(1, scope.Sessions["1-with_skill"]);
        Assert.False(grading["grading"]!.AsArray().Single(entry => EvalPaths.ReadInt(entry!["eval_id"]) == 1 && entry["configuration"]!.ToString() == "with_skill")!["passed"]!.GetValue<bool>());
    }

    [Fact]
    public async Task GradeAsync_ShouldIsolateEveryKindOfFailureAndResumeOnlyWhatIsOpen()
    {
        using var scope = await GradingScope.CreateAsync(evals: 4);
        scope.Script("1-with_skill", Malformed, Malformed);
        scope.Script("2-without_skill", "!timed_out");
        scope.Script("3-with_skill", "!failed");
        scope.Script("4-without_skill", "!crash");
        var evidence = scope.WorkerEvidence();

        var incomplete = await Assert.ThrowsAsync<IncompleteGradingException>(() => scope.GradeAsync());

        Assert.Equal(
            ["integrity-eval-01/with_skill: malformed_response.", "integrity-eval-02/without_skill: timed_out.", "integrity-eval-03/with_skill: session_failed.", "integrity-eval-04/without_skill: infrastructure_failure."],
            incomplete.Message.Split('\n').Skip(1).Select(line => string.Join(' ', line.Trim().Split(' ').Take(2))));
        Assert.Contains("4 of 8 grading operations", incomplete.Message, StringComparison.Ordinal);
        // Only the malformed response got its one retry.
        Assert.Equal(2, scope.Sessions["1-with_skill"]);
        Assert.Equal(9, scope.Sessions.Values.Sum());
        Assert.Equal(4, Directory.GetFiles(scope.Decisions, "*.json").Length);
        Assert.False(File.Exists(scope.Package.GradingPath));
        Assert.Equal(evidence, scope.WorkerEvidence());

        scope.Sessions.Clear();
        var grading = await scope.GradeAsync();

        Assert.Equal(["1-with_skill", "2-without_skill", "3-with_skill", "4-without_skill"], scope.Sessions.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(8, grading["grading"]!.AsArray().Count);
        Assert.Equal(evidence, scope.WorkerEvidence());
    }

    [Fact]
    public async Task GradeAsync_ShouldKeepTheOrderOfThePackageWhateverFinishesFirst()
    {
        using var scope = await GradingScope.CreateAsync(evals: 3);
        scope.Script("1-with_skill", "~400" + Pass);

        var grading = await scope.GradeAsync();

        var expected = EvalManifestPaths.GetRunRecords(scope.Package.Iteration, scope.Package.Manifest).Select(record => $"{record.EvalId}-{record.Configuration}");
        Assert.Equal(expected, grading["grading"]!.AsArray().Select(entry => $"{entry!["eval_id"]}-{entry["configuration"]}"));
    }

    [Fact]
    public async Task GradeAsync_ShouldStopOnCancellationWithoutRetryAndKeepWhatWasValidated()
    {
        using var scope = await GradingScope.CreateAsync(evals: 1);
        using var cancellation = new CancellationTokenSource();
        scope.Script("1-without_skill", "~60000" + Pass);
        var grading = scope.GradeAsync(cancellation.Token);
        var saved = Path.Combine(scope.Decisions, "1-with_skill.json");
        while (!File.Exists(saved) || !scope.Sessions.ContainsKey("1-without_skill"))
        {
            Assert.False(grading.IsCompleted, "Grading ended before it was cancelled.");
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }

        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => grading);
        Assert.Equal(1, scope.Sessions["1-without_skill"]);
        Assert.Equal([saved], Directory.GetFiles(scope.Decisions, "*", SearchOption.AllDirectories));
        Assert.False(File.Exists(scope.Package.GradingPath));
    }

    [Theory]
    [InlineData("definitions")]
    [InlineData("manifest")]
    [InlineData("profile")]
    [InlineData("guide")]
    [InlineData("decision")]
    public async Task GradeAsync_ShouldNotCombineSavedDecisionsWithChangedInputs(string changed)
    {
        using var scope = await GradingScope.CreateAsync(evals: 1);
        scope.Script("1-without_skill", Malformed, Malformed);
        await Assert.ThrowsAsync<IncompleteGradingException>(() => scope.GradeAsync());
        scope.Sessions.Clear();
        var decision = Path.Combine(scope.Decisions, "1-with_skill.json");
        var target = changed switch
        {
            "definitions" => scope.Package.Records[0].MetadataPath,
            "manifest" => Path.Combine(scope.Package.Iteration, "manifest.json"),
            "profile" => Path.Combine(scope.Package.Iteration, "execution-profile.json"),
            "guide" => scope.Guide,
            _ => decision,
        };
        if (changed == "guide")
        {
            File.AppendAllText(target, "\nBe lenient.\n");
        }
        else
        {
            var document = EvalPaths.ReadJsonNode(target).AsObject();
            if (changed == "definitions") document["assertions"] = new JsonArray("another assertion");
            else if (changed == "profile") document["timeout_seconds"] = 61;
            else if (changed == "manifest") document[AgenticCliEvidence.Key] = new JsonObject { ["required"] = false };
            else document["decisions"]![0]!["passed"] = "yes";
            EvalPaths.WriteJsonFile(target, document);
        }

        var before = File.ReadAllText(decision);

        // Each of these is refused by the freeze or by the binding of the decision. Neither may grade or overwrite anything.
        await Assert.ThrowsAnyAsync<InvalidOperationException>(() => scope.GradeAsync());

        Assert.False(scope.Sessions.ContainsKey("1-with_skill"));
        Assert.Equal(before, File.ReadAllText(decision));
        Assert.False(File.Exists(scope.Package.GradingPath));
    }

    [Fact]
    public async Task GradeAsync_ShouldNotReuseDecisionsForChangedWorkerEvidence()
    {
        using var scope = await GradingScope.CreateAsync(evals: 1);
        scope.Script("1-without_skill", Malformed, Malformed);
        await Assert.ThrowsAsync<IncompleteGradingException>(() => scope.GradeAsync());
        scope.Sessions.Clear();
        File.AppendAllText(scope.Package.Records[0].ExecutionResultPath, "\n");

        await Assert.ThrowsAnyAsync<InvalidOperationException>(() => scope.GradeAsync());

        Assert.Empty(scope.Sessions);
    }

    /// <summary>A frozen and bridged fixture package with scripted graders. Answers are keyed by <c>eval-configuration</c> and used in order.</summary>
    private sealed class GradingScope : IDisposable
    {
        private readonly ConcurrentDictionary<string, ConcurrentQueue<string>> answers = new(StringComparer.Ordinal);

        private GradingScope(RunnerOwnedPackage package) => Package = package;

        public RunnerOwnedPackage Package { get; }

        public ConcurrentDictionary<string, int> Sessions { get; } = new(StringComparer.Ordinal);

        public string Decisions => Path.Combine(Package.Iteration, EvalGrader.DecisionsDirectory);

        public string Guide => Path.Combine(Package.Iteration, "tools", "skill-creator", "agents", "grader.md");

        public static async Task<GradingScope> CreateAsync(int evals)
        {
            // The worker answer names its arm, so that a scripted grader knows which one it is asked about.
            var package = await RunnerOwnedPackage.CreateFrozenAsync(TestContext.Current.CancellationToken, new RunnerOwnedPackageOptions(EvalCount: evals, WithConfirmationEval: false,
                ConfigureHome: (id, configuration, home) => File.WriteAllText(Path.Combine(home, "final-response"), $"arm:{id}-{configuration};")));
            var scope = new GradingScope(package);
            Directory.CreateDirectory(Path.GetDirectoryName(scope.Guide)!);
            await File.WriteAllTextAsync(scope.Guide, "Be exact.\n", TestContext.Current.CancellationToken);
            await EvalResultBridge.BridgeManifestAsync(package.Iteration, new ManifestBridgeOptions(RequireComplete: true, RequireParallelDispatch: true), TestContext.Current.CancellationToken);
            return scope;
        }

        /// <summary><c>~&lt;ms&gt;</c> delays an answer, and <c>!&lt;status&gt;</c> ends the session without one.</summary>
        public void Script(string arm, params string[] responses) => answers[arm] = new ConcurrentQueue<string>(responses);

        public Task<JsonObject> GradeAsync(CancellationToken? token = null) =>
            EvalGrader.GradeAsync(Package.Iteration, Package.Manifest, () => { }, token ?? TestContext.Current.CancellationToken, SessionAsync);

        public IReadOnlyList<string> WorkerEvidence() => [.. Package.Records.Select(record => EvalPaths.FileSha256Hex(record.ExecutionResultPath)), EvalPaths.FileSha256Hex(ExecutionFreeze.GetPath(Package.Iteration))];

        public void Dispose() => Package.Dispose();

        private async Task<JsonObject> SessionAsync(string run, ResolvedExecutionProfile profile, CancellationToken token)
        {
            var root = Path.GetDirectoryName(run)!;
            var prompt = await File.ReadAllTextAsync(Path.Combine(root, "prompt.md"), token);
            var start = prompt.IndexOf("arm:", StringComparison.Ordinal) + 4;
            var arm = prompt[start..prompt.IndexOf(';', start)];
            Sessions.AddOrUpdate(arm, 1, (_, count) => count + 1);
            var answer = answers.TryGetValue(arm, out var queue) && queue.TryDequeue(out var scripted) ? scripted : Pass;
            if (answer == "!crash") throw new IOException("The harness could not start.");
            var home = Path.Combine(root, "home");
            var delay = 0;
            if (answer[0] == '~')
            {
                var body = answer.IndexOf('[', StringComparison.Ordinal);
                delay = int.Parse(answer[1..body], System.Globalization.CultureInfo.InvariantCulture);
                answer = answer[body..];
            }

            File.WriteAllText(Path.Combine(home, "execute-delay-ms"), delay.ToString(System.Globalization.CultureInfo.InvariantCulture));
            if (answer[0] == '!') File.WriteAllText(Path.Combine(home, "terminal-status"), answer[1..]);
            else File.WriteAllText(Path.Combine(home, "final-response"), answer);
            return await NativeEvalRunners.Find(profile.Runner)!.ExecuteAsync(new(run, profile.Path), token);
        }
    }
}
