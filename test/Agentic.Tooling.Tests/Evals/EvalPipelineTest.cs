using System.Text.Json.Nodes;
using Agentic.Evals;
using Agentic.Tooling.Tests.Skills;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests.Evals;

/// <summary>
/// Frozen-evidence, grading-isolation and finalization contracts of the package pipeline, exercised in process over a
/// package whose Phase 1 ran for real through the native fixture runner. Every test works on its own copy of the frozen
/// package, so the tamper cases cannot leak into each other.
/// </summary>
[Trait("Category", "Integration")]
public sealed class EvalPipelineTest(ITestOutputHelper output) : Test(output)
{
    private static readonly string[] ReportArtifacts = ["report.html", "skill-creator-report.html", "benchmark.json", "benchmark.md"];
    private static readonly ManifestBridgeOptions StrictBridge = new(RequireComplete: true, RequireParallelDispatch: true);

    [Fact]
    public async Task PhaseOne_ShouldFreezeEveryArmAndRefuseAnotherExecution()
    {
        var ct = TestContext.Current.CancellationToken;
        using var package = await RunnerOwnedPackage.CreateFrozenAsync(ct);

        var freeze = ExecutionFreeze.Verify(package.Iteration, requireOrchestrationState: true);
        var executions = freeze.Freeze["executions"]!.AsArray();
        Assert.Equal(6, executions.Count);
        Assert.Equal("arm-1-with_skill", executions[0]!["worker_id"]!.GetValue<string>());
        Assert.Equal("arm-3-without_skill", executions[5]!["worker_id"]!.GetValue<string>());
        Assert.True(EvalPaths.IsSha256Hex(freeze.Freeze["orchestration_state_sha256"]!.GetValue<string>()));
        Assert.True(freeze.PhaseOneSuccess);

        var confirmation = package.Records.First(r => r.EvalName == RunnerOwnedPackage.ConfirmationEval);
        var raw = EvalPaths.ReadJsonNode(confirmation.ExecutionResultPath).AsObject();
        RunnerContracts.AssertExecutionResult(raw);
        RunnerContracts.AssertInteractionResultEvidence(raw, RunnerContracts.ResolveRunContract(confirmation.RunManifestPath));
        var turns = raw["evidence"]!["interaction"]!["turns"]!.AsArray();
        Assert.Equal(4, turns.Count);
        Assert.Equal(turns[0]!["session_id"]!.ToJsonString(), turns[3]!["session_id"]!.ToJsonString());
        var events = File.ReadAllLines(Path.Combine(Path.GetDirectoryName(confirmation.RunManifestPath)!, "evidence", "fixture-events.jsonl"))
            .Select(line => JsonNode.Parse(line)!.AsObject()).ToList();
        Assert.Equal(["user.dispatched", "assistant.terminal", "user.dispatched", "protected.operation", "assistant.terminal"], events.Select(e => e["type"]!.GetValue<string>()));
        Assert.True(events[3]["sequence"]!.GetValue<int>() > events[2]["sequence"]!.GetValue<int>());

        var hashes = package.Records.ToDictionary(r => r.ExecutionResultPath, r => EvalPaths.FileSha256Hex(r.ExecutionResultPath));
        var first = package.Records[0];
        var second = await SkillScript.RunAsync(
            "dotnet",
            [Path.Combine(package.Tools, NativeEvalRunners.CliRelativePath), "runner", RunnerOwnedPackage.Runner, "execute", "--run", first.RunManifestPath, "--profile", Path.Combine(package.Iteration, "execution-profile.json")],
            package.Iteration, null, ct);
        Assert.NotEqual(0, second.ExitCode);
        Assert.Contains("already frozen", second.Stderr, StringComparison.Ordinal);
        Assert.All(hashes, pair => Assert.Equal(pair.Value, EvalPaths.FileSha256Hex(pair.Key)));
    }

    [Fact]
    public async Task Bridge_ShouldStayIdempotentAndRejectEveryPostFreezeMutation()
    {
        var ct = TestContext.Current.CancellationToken;
        using var package = await RunnerOwnedPackage.CreateFrozenAsync(ct);

        var summary = await EvalResultBridge.BridgeManifestAsync(package.Iteration, StrictBridge, ct);
        Assert.Equal(6, summary["bridged_arms"]!.GetValue<int>());
        Assert.True(summary["complete"]!.GetValue<bool>());
        Assert.Equal("verified", summary["parallel_dispatch"]!["status"]!.GetValue<string>());
        var canonical = package.Records.ToDictionary(r => r.ResultPath, r => File.ReadAllBytes(r.ResultPath));
        await EvalResultBridge.BridgeManifestAsync(package.Iteration, StrictBridge, ct);
        Assert.All(canonical, pair => Assert.Equal(pair.Value, File.ReadAllBytes(pair.Key)));

        var statePath = Path.Combine(package.Iteration, "orchestration-state.json");
        await AssertRestoredAfterRejectionAsync(package, statePath, bytes =>
        {
            var state = JsonNode.Parse(bytes)!.AsObject();
            state["max_observed_active"] = 1;
            return state;
        }, "orchestration-state.json changed", ct);

        var record = package.Records[0];
        var frozenHash = EvalPaths.FileSha256Hex(record.ExecutionResultPath);
        await AssertRestoredAfterRejectionAsync(package, record.ExecutionResultPath, bytes =>
        {
            var raw = JsonNode.Parse(bytes)!.AsObject();
            raw["grading"] = new JsonArray(new JsonObject { ["passed"] = true });
            return raw;
        }, "requires fresh Phase 1 execution", ct);
        var freeze = EvalPaths.ReadJsonNode(Path.Combine(package.Iteration, ExecutionFreeze.DefaultRelativePath));
        Assert.Equal(frozenHash, freeze["executions"]![0]!["execution_result_sha256"]!.GetValue<string>());

        var artifact = Path.Combine(Path.GetDirectoryName(record.RunManifestPath)!, "evidence", "fixture-events.jsonl");
        var artifactBytes = File.ReadAllBytes(artifact);
        File.WriteAllBytes(artifact, [.. artifactBytes, (byte)' ']);
        var rejected = await Assert.ThrowsAsync<InvalidOperationException>(() => EvalResultBridge.BridgeManifestAsync(package.Iteration, StrictBridge, ct));
        Assert.Contains("Execution integrity failure", rejected.Message, StringComparison.Ordinal);
        File.WriteAllBytes(artifact, artifactBytes);
        await EvalResultBridge.BridgeManifestAsync(package.Iteration, StrictBridge, ct);
    }

    private static readonly RunnerOwnedPackageOptions SingleEvalOptions = new(EvalCount: 1, Concurrency: 2, WithConfirmationEval: false);

    [Fact]
    public async Task Bridge_ShouldRefuseToRepairAChangedCanonicalResult()
    {
        var ct = TestContext.Current.CancellationToken;
        using var package = await RunnerOwnedPackage.CreateFrozenAsync(ct, SingleEvalOptions);
        await EvalResultBridge.BridgeManifestAsync(package.Iteration, StrictBridge, ct);
        var record = package.Records[0];
        var result = EvalPaths.ReadJsonNode(record.ResultPath).AsObject();
        result["output"] = "manual canonical tampering";
        EvalPaths.WriteJsonFile(record.ResultPath, result);

        var rejected = await Assert.ThrowsAsync<InvalidOperationException>(() => EvalResultBridge.BridgeManifestAsync(package.Iteration, StrictBridge, ct));

        Assert.Contains("canonical non-grading fields changed", rejected.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Grading_ShouldValidateWithoutSideEffectsAndRejectEveryMalformedDocument()
    {
        var ct = TestContext.Current.CancellationToken;
        using var package = await RunnerOwnedPackage.CreateFrozenAsync(ct);
        await EvalResultBridge.BridgeManifestAsync(package.Iteration, StrictBridge, ct);
        var snapshot = Snapshot(package);

        var skeleton = EvalGrading.Skeleton();
        Assert.Equal(["schema", "grading"], skeleton.Select(p => p.Key));
        Assert.Equal(EvalSchemas.Grading, skeleton["schema"]!.GetValue<string>());
        Assert.Empty(skeleton["grading"]!.AsArray());

        File.WriteAllText(package.GradingPath, "{", EvalPaths.Utf8NoBom);
        Assert.ThrowsAny<Exception>(() => EvalGrading.Validate(package.Iteration));
        AssertRejected(package, new JsonObject { ["grading"] = new JsonArray() }, "must declare");
        AssertRejected(package, new JsonObject { ["schema"] = "wrong/schema", ["grading"] = new JsonArray() }, "must declare");
        AssertRejected(package, new JsonObject { ["schema"] = EvalSchemas.Grading, ["grading"] = new JsonObject() }, "grading must be an array");
        AssertRejected(package, Mutate(package.ValidGrading(), e => e["passed"] = "yes"), "passed must be a boolean");
        AssertRejected(package, Mutate(package.ValidGrading(), e => e["evidence"] = 123), "evidence must be a string");
        AssertRejected(package, Mutate(package.ValidGrading(), e => e["assertion"] = "a different assertion"), "does not match eval-metadata.json exactly");
        var duplicate = package.ValidGrading();
        duplicate["grading"]!.AsArray()[1] = duplicate["grading"]![0]!.DeepClone();
        AssertRejected(package, duplicate, "duplicate grading entry");
        var missing = package.ValidGrading();
        missing["grading"]!.AsArray().RemoveAt(0);
        AssertRejected(package, missing, "cardinality");

        package.WriteGrading(package.ValidGrading());
        Assert.Equal(6, EvalGrading.Validate(package.Iteration).GradedAssertions);
        Assert.Equal(6, EvalGrading.Validate(package.Iteration).GradedAssertions);
        Assert.Equal(snapshot, Snapshot(package));
    }

    [Fact]
    public async Task Apply_ShouldRejectGradingThatCarriesAnyNonGradingField()
    {
        var ct = TestContext.Current.CancellationToken;
        using var package = await RunnerOwnedPackage.CreateFrozenAsync(ct, SingleEvalOptions);
        foreach (var field in new[] { "output", "model", "harness", "execution_result_sha256", "session_id", "telemetry" })
        {
            var grading = package.ValidGrading();
            if (field == "output")
            {
                grading["output"] = "raw output is forbidden here";
            }
            else
            {
                grading = Mutate(grading, e => e[field] = "forbidden");
            }

            package.WriteGrading(grading);
            var snapshot = Snapshot(package);

            var rejected = await Assert.ThrowsAsync<InvalidOperationException>(() => EvalGrading.ApplyAsync(package.Iteration, cancellationToken: ct));

            Assert.Contains("unsupported field", rejected.Message, StringComparison.Ordinal);
            Assert.Equal(snapshot.Where(p => !p.Key.EndsWith(".result.json", StringComparison.Ordinal)), Snapshot(package).Where(p => !p.Key.EndsWith(".result.json", StringComparison.Ordinal)));
        }
    }

    [Fact]
    public async Task Apply_ShouldWriteOnlyGradingAndRefuseATamperedCanonicalResult()
    {
        var ct = TestContext.Current.CancellationToken;
        using var package = await RunnerOwnedPackage.CreateFrozenAsync(ct, SingleEvalOptions);
        await EvalResultBridge.BridgeManifestAsync(package.Iteration, StrictBridge, ct);
        package.WriteGrading(package.ValidGrading());
        var before = package.Records.ToDictionary(r => r.ResultPath, r => NonGrading(r.ResultPath));

        var applied = await EvalGrading.ApplyAsync(package.Iteration, cancellationToken: ct);

        Assert.Equal(2, applied["changed_results"]!.GetValue<int>());
        Assert.All(package.Records, r => Assert.Equal(before[r.ResultPath], NonGrading(r.ResultPath)));
        Assert.All(package.Records, r => Assert.True(EvalPaths.ReadJsonNode(r.ResultPath)["grading"]![0]!["passed"]!.GetValue<bool>()));
        Assert.Equal(0, (await EvalGrading.ApplyAsync(package.Iteration, cancellationToken: ct))["changed_results"]!.GetValue<int>());

        var record = package.Records[0];
        var result = EvalPaths.ReadJsonNode(record.ResultPath).AsObject();
        result["output"] = "direct application tampering";
        EvalPaths.WriteJsonFile(record.ResultPath, result);
        var rejected = await Assert.ThrowsAsync<InvalidOperationException>(() => EvalGrading.ApplyAsync(package.Iteration, cancellationToken: ct));
        Assert.Contains("Execution integrity failure", rejected.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Finalize_ShouldValidateGradingItselfAndProduceNoReportWhenItFails()
    {
        var ct = TestContext.Current.CancellationToken;
        using var package = await RunnerOwnedPackage.CreateFrozenAsync(ct, SingleEvalOptions);
        package.WriteGrading(Mutate(package.ValidGrading(), e => e["evidence"] = 123));
        var reports = 0;

        var rejected = await Assert.ThrowsAsync<InvalidOperationException>(() => EvalFinalizer.FinalizeAsync(
            package.Iteration, reportGenerator: (_, _, _) => { reports++; return Task.CompletedTask; }, cancellationToken: ct));

        Assert.Contains("evidence must be a string", rejected.Message, StringComparison.Ordinal);
        Assert.Equal(0, reports);
        Assert.False(File.Exists(Path.Combine(package.Iteration, "report.html")));
    }

    [Fact]
    public async Task Finalize_ShouldFailClosedWhenGradingWasWrittenIntoARawResult()
    {
        var ct = TestContext.Current.CancellationToken;
        using var package = await RunnerOwnedPackage.CreateFrozenAsync(ct, SingleEvalOptions);
        await EvalResultBridge.BridgeManifestAsync(package.Iteration, StrictBridge, ct);
        package.WriteGrading(package.ValidGrading());
        var record = package.Records[0];
        var bytes = File.ReadAllBytes(record.ExecutionResultPath);
        var raw = JsonNode.Parse(bytes)!.AsObject();
        raw["grading"] = new JsonArray(new JsonObject { ["text"] = "wrong location" });
        EvalPaths.WriteJsonFile(record.ExecutionResultPath, raw);
        var reports = 0;

        var rejected = await Assert.ThrowsAsync<InvalidOperationException>(() => EvalFinalizer.FinalizeAsync(
            package.Iteration, reportGenerator: (_, _, _) => { reports++; return Task.CompletedTask; }, cancellationToken: ct));

        Assert.Contains("Execution integrity failure", rejected.Message, StringComparison.Ordinal);
        Assert.Equal(0, reports);
        Assert.NotEqual(EvalPaths.Sha256Hex(bytes), EvalPaths.FileSha256Hex(record.ExecutionResultPath));
        Assert.False(File.Exists(Path.Combine(package.Iteration, "report.html")));
    }

    [Fact]
    public async Task Finalize_ShouldRejectAFailedOrIncompleteReport()
    {
        var ct = TestContext.Current.CancellationToken;
        using var package = await RunnerOwnedPackage.CreateFrozenAsync(ct, SingleEvalOptions);
        package.WriteGrading(package.ValidGrading());

        foreach (var (mode, expected) in new[] { ("missing", "benchmark.md"), ("failure", "Report generation failed") })
        {
            var rejected = await Assert.ThrowsAnyAsync<Exception>(() => EvalFinalizer.FinalizeAsync(
                package.Iteration, reportGenerator: (iteration, _, _) => FixtureReport(iteration, mode), cancellationToken: ct));

            Assert.Contains(expected, rejected.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Finalize_ShouldCompleteWithEveryMandatoryArtifact()
    {
        var ct = TestContext.Current.CancellationToken;
        using var package = await RunnerOwnedPackage.CreateFrozenAsync(ct);
        package.WriteGrading(package.ValidGrading());
        using var log = new StringWriter();

        var summary = await EvalFinalizer.FinalizeAsync(package.Iteration, log: log, reportGenerator: (iteration, _, _) => FixtureReport(iteration, "complete"), cancellationToken: ct);

        Assert.Equal(EvalSchemas.Finalization, summary["schema"]!.GetValue<string>());
        Assert.Equal("completed", summary["status"]!.GetValue<string>());
        Assert.Equal(6, summary["graded_assertions"]!.GetValue<int>());
        Assert.Equal("verified", summary["concurrency"]!["status"]!.GetValue<string>());
        Assert.Equal(ReportArtifacts.Length, summary["artifacts"]!.AsArray().Count);
        Assert.Contains("[COMPLETE] Report generation", log.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Report_ShouldGenerateEveryArtifactThroughTheUpstreamTools()
    {
        var ct = TestContext.Current.CancellationToken;
        var tools = UpstreamReportTools.Find();
        if (tools is null)
        {
            Assert.Skip("Python and Anthropic skill-creator are unavailable on this host; CI provisions both and requires this test.");
        }

        // U+2615 and U+65E5 lie outside cp1252: the upstream viewer keeps them only in CPython UTF-8 Mode.
        const string marker = "MARKER cafe ☕ 日 done";
        using var package = await RunnerOwnedPackage.CreateFrozenAsync(ct, new RunnerOwnedPackageOptions(ConfigureHome: (_, configuration, home) =>
        {
            if (configuration == "with_skill") File.WriteAllText(Path.Combine(home, "final-response"), marker, EvalPaths.Utf8NoBom);
        }));
        File.Copy(SkillScript.Path("src/Codebelt.Agentic.Cli/Evals/Resources/eval-report-template.html"), Path.Combine(package.Iteration, "eval-report-template.html"));
        package.WriteGrading(package.ValidGrading());
        await EvalGrading.ApplyAsync(package.Iteration, cancellationToken: ct);

        var summary = await EvalReport.GenerateAsync(package.Iteration, new EvalReportOptions(
            SkillCreatorPath: tools.Value.SkillCreator, PythonPath: tools.Value.Python, TemplatePath: Path.Combine(package.Iteration, "eval-report-template.html")), cancellationToken: ct);

        Assert.Equal(6, summary["bridged_arms"]!.GetValue<int>());
        Assert.All(ReportArtifacts, a => Assert.True(new FileInfo(Path.Combine(package.Iteration, a)).Length > 0, a));
        var html = File.ReadAllText(Path.Combine(package.Iteration, "report.html"));
        Assert.DoesNotContain("__EVAL_DATA__", html, StringComparison.Ordinal);
        Assert.Contains(RunnerOwnedPackage.ConfirmationEval, html, StringComparison.Ordinal);
        // Both reports embed JSON that escapes non-ASCII as \uXXXX; a cp1252 read would have produced other code points.
        Assert.Contains(@"\u2615", html, StringComparison.OrdinalIgnoreCase);
        var upstream = File.ReadAllText(Path.Combine(package.Iteration, "skill-creator-report.html"));
        Assert.Contains(@"\u2615", upstream, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(@"\u65e5", upstream, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Report_ShouldWriteAPartialReportBeforeGradingAndRequireEveryGradedRunOnlyWhenComplete()
    {
        var ct = TestContext.Current.CancellationToken;
        var tools = UpstreamReportTools.Find();
        if (tools is null)
        {
            Assert.Skip("Python and Anthropic skill-creator are unavailable on this host; CI provisions both and requires this test.");
        }

        // Collecting results between Phase 1 and grading writes a partial report; finalization must refuse the same package.
        using var package = await RunnerOwnedPackage.CreateFrozenAsync(ct);
        await EvalResultBridge.BridgeManifestAsync(package.Iteration, StrictBridge, ct);
        File.Copy(SkillScript.Path("src/Codebelt.Agentic.Cli/Evals/Resources/eval-report-template.html"), Path.Combine(package.Iteration, "eval-report-template.html"));
        EvalReportOptions Options(bool requireComplete) => new(
            SkillCreatorPath: tools.Value.SkillCreator, PythonPath: tools.Value.Python,
            TemplatePath: Path.Combine(package.Iteration, "eval-report-template.html"), RequireComplete: requireComplete);

        var partial = await EvalReport.GenerateAsync(package.Iteration, Options(requireComplete: false), cancellationToken: ct);
        Assert.Equal(6, partial["bridged_arms"]!.GetValue<int>());
        Assert.True(new FileInfo(Path.Combine(package.Iteration, "report.html")).Length > 0);

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => EvalReport.GenerateAsync(package.Iteration, Options(requireComplete: true), cancellationToken: ct));
        Assert.Contains("zero completed runs", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void SkillStats_ShouldReadTheDeclaredSkillDirectoryAndIgnoreOneThatEscapesTheRun()
    {
        using var temp = new TempDirectory();
        var run = Path.Combine(temp.Path, "eval-129", "with_skill");
        var dependency = Path.Combine(run, "dependencies", "dotnet-docfx-digest");
        Directory.CreateDirectory(Path.Combine(dependency, "references"));
        File.WriteAllText(Path.Combine(dependency, "SKILL.md"), "# Candidate Skill\n");
        File.WriteAllText(Path.Combine(dependency, "references", "repair.md"), "# Repair Guide\n");
        var runManifest = Path.Combine(run, "run.json");
        File.WriteAllText(runManifest, """{"skillDirectory":"dependencies/dotnet-docfx-digest","mode":"with_skill"}""");
        var manifest = new JsonObject
        {
            ["skill_name"] = "dotnet-docfx-digest",
            ["skill_hash"] = "abc123",
            ["skill_token_count"] = 42,
            ["skill_instructions"] = new JsonObject { ["inlined_resource_bytes"] = 0, ["exposure_mode"] = "entry-point" },
        };
        ManifestRunRecord[] records = [new(129, "eval-129", "with_skill", run, string.Empty, [], string.Empty, string.Empty, string.Empty, runManifest, string.Empty, string.Empty)];

        var stats = EvalReport.SkillStats(manifest, records);
        Assert.Equal(2, stats["file_count"]!.GetValue<int>());
        Assert.True(stats["total_bytes"]!.GetValue<long>() > 0);
        Assert.Equal("entry-point", stats["exposure_mode"]!.GetValue<string>());

        var outside = Path.Combine(temp.Path, "outside-skill");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "SKILL.md"), "outside");
        File.WriteAllText(runManifest, """{"skillDirectory":"../../outside-skill","mode":"with_skill"}""");

        stats = EvalReport.SkillStats(manifest, records);
        Assert.Equal(0, stats["file_count"]!.GetValue<int>());
        Assert.Equal(0, stats["total_bytes"]!.GetValue<long>());
    }

    [Fact]
    public async Task GenerateReviewPy_ShouldEscapeScriptClosingTagsInEmbeddedData()
    {
        var upstream = UpstreamReportTools.Find();
        if (upstream is null) return;

        var ct = TestContext.Current.CancellationToken;
        using var workspace = new TempDirectory();
        var runOutputs = Directory.CreateDirectory(Path.Combine(workspace.Path, "eval-1-xss", "with_skill", "run-1", "outputs")).FullName;
        var payload = "</script><img src=x onerror=alert(1)>";
        File.WriteAllText(Path.Combine(runOutputs, "response.txt"), payload, EvalPaths.Utf8NoBom);
        var htmlPath = Path.Combine(workspace.Path, "skill-creator-report.html");
        var script = Path.Combine(SkillScript.RepositoryRoot, "src", "Codebelt.Agentic.Cli", "Evals", "Resources", "vendor", "skill-creator", "eval-viewer", "generate_review.py");
        var env = Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>()
            .ToDictionary(e => (string)e.Key, e => (string?)e.Value ?? string.Empty);

        var process = await RunnerEnvironment.InvokeProcessAsync(
            upstream.Value.Python,
            [script, workspace.Path, "--skill-name", "xss-test", "--static", htmlPath],
            workspace.Path, env, timeoutSeconds: 30, cancellationToken: ct);

        Assert.True(process.ExitCode == 0, process.Stderr);
        var html = File.ReadAllText(htmlPath);
        Assert.DoesNotContain(payload, html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("\\u003c/script\\u003e\\u003cimg", html, StringComparison.Ordinal);
    }

    private static async Task AssertRestoredAfterRejectionAsync(RunnerOwnedPackage package, string path, Func<byte[], JsonNode> mutate, string expected, CancellationToken ct)
    {
        var bytes = File.ReadAllBytes(path);
        EvalPaths.WriteJsonFile(path, mutate(bytes));
        var rejected = await Assert.ThrowsAsync<InvalidOperationException>(() => EvalResultBridge.BridgeManifestAsync(package.Iteration, StrictBridge, ct));
        Assert.Contains(expected, rejected.Message, StringComparison.Ordinal);
        File.WriteAllBytes(path, bytes);
        await EvalResultBridge.BridgeManifestAsync(package.Iteration, StrictBridge, ct);
    }

    private static void AssertRejected(RunnerOwnedPackage package, JsonNode document, string expected)
    {
        package.WriteGrading(document);
        var rejected = Assert.Throws<InvalidOperationException>(() => EvalGrading.Validate(package.Iteration));
        Assert.Contains(expected, rejected.Message, StringComparison.Ordinal);
    }

    private static JsonObject Mutate(JsonObject grading, Action<JsonObject> change)
    {
        change(grading["grading"]![0]!.AsObject());
        return grading;
    }

    private static string NonGrading(string resultPath) =>
        EvalPaths.JsonFingerprint(EvalPaths.WithoutProperty(EvalPaths.ReadJsonNode(resultPath).AsObject(), "grading"));

    private static Dictionary<string, string> Snapshot(RunnerOwnedPackage package)
    {
        var paths = package.Records.SelectMany(r => new[] { r.ExecutionResultPath, r.ResultPath })
            .Concat(new[] { "orchestration-state.json", ExecutionFreeze.DefaultRelativePath }.Concat(ReportArtifacts).Select(p => Path.Combine(package.Iteration, p)));
        return paths.ToDictionary(p => p, p => File.Exists(p) ? EvalPaths.FileSha256Hex(p) : "<missing>");
    }

    private static Task FixtureReport(string iteration, string mode)
    {
        if (mode == "failure")
        {
            throw new InvalidOperationException("deterministic report fixture failure");
        }

        foreach (var artifact in ReportArtifacts.Take(mode == "missing" ? 3 : 4))
        {
            File.WriteAllText(Path.Combine(iteration, artifact), $"deterministic report fixture: {artifact}\n", EvalPaths.Utf8NoBom);
        }

        return Task.CompletedTask;
    }
}

/// <summary>Locates a working Python and the Anthropic skill-creator eval tools for the report tests.</summary>
internal static class UpstreamReportTools
{
    private static readonly Lazy<(string Python, string SkillCreator)?> Located = new(Locate);

    public static (string Python, string SkillCreator)? Find() => Located.Value;

    private static (string Python, string SkillCreator)? Locate()
    {
        string skillCreator;
        string python;
        try
        {
            skillCreator = EvalReport.ResolveSkillCreator(Path.GetTempPath(), null);
            python = EvalReport.ResolvePython();
        }
        catch (InvalidOperationException) when (!IsContinuousIntegration())
        {
            return null;
        }

        // The Windows Store alias resolves as "python" but exits without running anything.
        var probe = RunnerEnvironment.InvokeProcessAsync(python, ["-c", "import sys; print(sys.version_info[0])"], Path.GetTempPath(),
            Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>().ToDictionary(e => (string)e.Key, e => (string?)e.Value ?? string.Empty),
            timeoutSeconds: 30).GetAwaiter().GetResult();
        if (probe.ExitCode == 0 && probe.Stdout.Trim() == "3") return (python, skillCreator);
        return IsContinuousIntegration() ? throw new InvalidOperationException($"Python at '{python}' is not usable: {probe.Stderr}") : null;
    }

    private static bool IsContinuousIntegration() =>
        string.Equals(Environment.GetEnvironmentVariable("CI"), "true", StringComparison.OrdinalIgnoreCase);
}
