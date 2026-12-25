using System.Text.Json.Nodes;
using Agentic.Evals;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests.Evals;

/// <summary>
/// In-process tests of <see cref="ExecutionFreeze"/>, the raw-evidence freeze that <c>eval-runner write-freeze</c>,
/// <c>freeze</c> and <c>verify-freeze</c> expose. The package is a two-arm fixture whose execution results come from the
/// deterministic fake runner, so no harness or model is involved.
/// </summary>
public sealed class ExecutionFreezeTest(ITestOutputHelper output) : Test(output)
{
    [Fact]
    public void Verify_ShouldAcceptTheFreezeItCreatedAndReportThePhaseOneAggregate()
    {
        using var package = FreezePackage.Create();
        package.WriteState(completedStatus: "completed");

        var reference = package.Freeze();
        var verification = ExecutionFreeze.Verify(package.Root, requireOrchestrationState: true);

        Assert.Equal(package.FreezePath, verification.Path);
        var executions = verification.Freeze["executions"]!.AsArray();
        Assert.Equal(["arm-1-with_skill", "arm-1-without_skill"], executions.Select(e => e!["worker_id"]!.GetValue<string>()));
        Assert.All(executions, e => Assert.Equal("fake", e!["runner"]!["name"]!.GetValue<string>()));
        Assert.Equal(ExecutionFreeze.StateFingerprint(package.ReadState()), verification.Freeze["orchestration_state_sha256"]!.GetValue<string>());
        Assert.Equal(EvalPaths.FileSha256Hex(package.FreezePath), reference["sha256"]!.GetValue<string>());
        Assert.True(verification.PhaseOneSuccess);
        Assert.Equal("completed", verification.Aggregate!["status"]!.GetValue<string>());
        Assert.Equal(2, verification.Aggregate["completed_count"]!.GetValue<int>());
    }

    [Fact]
    public void Verify_ShouldRejectAnExecutionResultChangedAfterTheFreeze()
    {
        using var package = FreezePackage.Create();
        package.WriteState(completedStatus: "completed");
        package.Freeze();
        File.AppendAllText(package.ExecutionResultPath("with_skill"), " ");

        var failure = Assert.Throws<InvalidOperationException>(() => ExecutionFreeze.Verify(package.Root));

        Assert.Contains("frozen raw execution result changed for arm-1-with_skill", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Verify_ShouldRejectAnOrchestrationStateChangedAfterTheFreeze()
    {
        using var package = FreezePackage.Create();
        package.WriteState(completedStatus: "completed");
        package.Freeze();
        var state = package.ReadState();
        state["max_observed_active"] = 1;
        EvalPaths.WriteJsonFile(package.StatePath, state);

        var failure = Assert.Throws<InvalidOperationException>(() => ExecutionFreeze.Verify(package.Root));

        Assert.Contains("orchestration-state.json changed after the Phase 1 freeze", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Verify_ShouldRejectExecutionsOutOfDeterministicOrder()
    {
        using var package = FreezePackage.Create();
        package.Freeze();
        var freeze = EvalPaths.ReadJsonNode(package.FreezePath).AsObject();
        var executions = freeze["executions"]!.AsArray();
        var first = executions[0]!.DeepClone();
        executions.RemoveAt(0);
        executions.Add(first);
        EvalPaths.WriteJsonFile(package.FreezePath, freeze);

        var failure = Assert.Throws<InvalidOperationException>(() => ExecutionFreeze.Verify(package.Root));

        Assert.Contains("deterministic eval_id/configuration order", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Verify_ShouldRequireTheOrchestrationStateWhenAsked()
    {
        using var package = FreezePackage.Create();
        package.Freeze();

        Assert.True(ExecutionFreeze.Verify(package.Root).PhaseOneSuccess is null);
        var failure = Assert.Throws<InvalidOperationException>(() => ExecutionFreeze.Verify(package.Root, requireOrchestrationState: true));

        Assert.Contains("orchestration-state.json is missing", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Create_ShouldRejectATerminalLedgerWhoseStatusDiffersFromTheRawResult()
    {
        using var package = FreezePackage.Create();
        package.WriteState(completedStatus: "incompatible");

        var failure = Assert.Throws<InvalidOperationException>(() => package.Freeze());

        Assert.Contains("terminal ledger status for 'arm-1-with_skill' does not match its frozen raw result", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Write_ShouldRefuseToReplaceAnExistingFreeze()
    {
        using var package = FreezePackage.Create();
        package.Freeze();

        var failure = Assert.Throws<InvalidOperationException>(() => package.Freeze());

        Assert.Contains("a second freeze would re-bless a new raw-evidence state", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Verify_ShouldFreezeAndStageReadOnlyWorkspaceOutputsForGrading()
    {
        using var package = FreezePackage.Create();
        var produced = Path.Combine(package.Root, "eval", "with_skill", "repo", "docs", "output.md");
        Directory.CreateDirectory(Path.GetDirectoryName(produced)!);
        File.WriteAllText(produced, "Generated report content\n", EvalPaths.Utf8NoBom);
        var gitDir = Directory.CreateDirectory(Path.Combine(package.Root, "eval", "with_skill", "repo", ".git")).FullName;
        File.WriteAllText(Path.Combine(gitDir, "index"), "ignored", EvalPaths.Utf8NoBom);
        package.WriteState(completedStatus: "completed");

        package.Freeze();

        var manifest = EvalResultBridge.ReadManifest(package.Root);
        var record = EvalManifestPaths.GetRunRecords(package.Root, manifest).Single(r => r.Configuration == "with_skill");
        var graderWork = Directory.CreateTempSubdirectory("grader-stage-test-");
        try
        {
            var evidence = new JsonObject();
            EvalGrader.StageGraderEvidence(package.Root, record, graderWork.FullName, evidence);

            var stagedEvents = Path.Combine(graderWork.FullName, "events.jsonl");
            var stagedOutput = Path.Combine(graderWork.FullName, "outputs", "docs", "output.md");
            Assert.True(File.Exists(stagedEvents));
            Assert.True(File.Exists(stagedOutput));
            Assert.Equal("Generated report content\n", File.ReadAllText(stagedOutput));
            Assert.True(File.GetAttributes(stagedEvents).HasFlag(FileAttributes.ReadOnly));
            Assert.True(File.GetAttributes(stagedOutput).HasFlag(FileAttributes.ReadOnly));
            Assert.False(File.Exists(Path.Combine(graderWork.FullName, "outputs", ".git", "index")));
            Assert.Equal(["outputs/docs/output.md"], evidence["staged_files"]!.AsArray().Select(n => n!.GetValue<string>()));

            File.WriteAllText(produced, "Tampered after freeze\n", EvalPaths.Utf8NoBom);
            var failure = Assert.Throws<InvalidOperationException>(() => ExecutionFreeze.Verify(package.Root, requireOrchestrationState: true));
            Assert.Contains("frozen workspace file changed", failure.Message, StringComparison.Ordinal);
        }
        finally
        {
            foreach (var file in graderWork.EnumerateFiles("*", SearchOption.AllDirectories))
            {
                file.Attributes &= ~FileAttributes.ReadOnly;
            }

            graderWork.Delete(recursive: true);
        }
    }

    [Fact]
    public void Freeze_ShouldStageOnlyDeclaredDeliverablesOfIgnoredDirectoriesAndShowTheArmThatLeftNone()
    {
        const string pattern = "acme/.bot/retrospective/*/*.md";
        using var package = FreezePackage.Create(pattern);
        package.WriteWorkspaceFile("with_skill", "acme/.bot/retrospective/pr-7/report.md");
        package.WriteWorkspaceFile("with_skill", "acme/.bot/retrospective/pr-7/report.txt");
        package.WriteWorkspaceFile("with_skill", "acme/.bot/retrospective/pr-7/notes/case.md");
        package.WriteWorkspaceFile("with_skill", "acme/.bot/retrospective/.git/config.md");
        package.WriteWorkspaceFile("with_skill", "acme/.bot/session.md");
        package.WriteWorkspaceFile("with_skill", "acme/src/Code.cs");
        package.WriteWorkspaceFile("without_skill", "retrospective.md");
        package.WriteState(completedStatus: "completed");

        package.Freeze();

        ExecutionFreeze.Verify(package.Root, requireOrchestrationState: true);
        using var withSkill = package.Stage("with_skill");
        using var withoutSkill = package.Stage("without_skill");
        Assert.Equal(["outputs/acme/.bot/retrospective/pr-7/report.md", "outputs/acme/src/Code.cs"], withSkill.StagedFiles);
        Assert.Equal(["outputs/retrospective.md"], withoutSkill.StagedFiles);
        Assert.Equal([(pattern, "outputs/acme/.bot/retrospective/pr-7/report.md")], withSkill.Deliverables);
        Assert.Equal([(pattern, "")], withoutSkill.Deliverables);

        package.WriteWorkspaceFile("with_skill", "acme/.bot/retrospective/pr-7/report.md", "changed");
        var failure = Assert.Throws<InvalidOperationException>(() => ExecutionFreeze.Verify(package.Root, requireOrchestrationState: true));
        Assert.Contains("frozen workspace file changed", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Freeze_ShouldNotFollowLinksOutOfTheWorkspace()
    {
        using var outside = new TempDirectory();
        Directory.CreateDirectory(outside.File("pr-7"));
        File.WriteAllText(outside.File("pr-7/report.md"), "not produced by the arm", EvalPaths.Utf8NoBom);
        using var package = FreezePackage.Create(".bot/*/*.md");
        package.WriteWorkspaceFile("with_skill", "docs/output.md");
        var repo = Path.Combine(package.Root, "eval", "with_skill", "repo");
        Directory.CreateDirectory(Path.Combine(repo, ".bot"));
        await DirectoryLink.CreateAsync(Path.Combine(repo, "linked"), outside.Path);
        await DirectoryLink.CreateAsync(Path.Combine(repo, ".bot", "linked"), outside.File("pr-7"));
        package.WriteState(completedStatus: "completed");

        package.Freeze();

        ExecutionFreeze.Verify(package.Root, requireOrchestrationState: true);
        using var stage = package.Stage("with_skill");
        Assert.Equal(["outputs/docs/output.md"], stage.StagedFiles);
        Assert.Equal([(".bot/*/*.md", "")], stage.Deliverables);
    }

    [Theory]
    [InlineData("""["../report.md"]""")]
    [InlineData("""["/tmp/report.md"]""")]
    [InlineData("""["acme/.git/config"]""")]
    [InlineData("""["acme\\report.md"]""")]
    [InlineData("""["acme/**/report.md"]""")]
    [InlineData("""[" "]""")]
    [InlineData("""[7]""")]
    [InlineData("""[]""")]
    [InlineData("\"report.md\"")]
    public void ReadDeliverables_ShouldRejectWhatIsNotANarrowRelativePath(string declaration)
    {
        var definition = new JsonObject { ["deliverables"] = JsonNode.Parse(declaration) };

        Assert.Throws<InvalidOperationException>(() => ExecutionFreeze.ReadDeliverables(definition));
    }

    [Fact]
    public void InputIdentity_ShouldIgnoreGitIndexDifferences()
    {
        using var package = FreezePackage.Create();
        Directory.CreateDirectory(Path.Combine(package.Root, "tools"));
        File.WriteAllText(Path.Combine(package.Root, "tools", "placeholder.txt"), "same", EvalPaths.Utf8NoBom);
        var gitDir = Directory.CreateDirectory(Path.Combine(package.Root, "eval", "with_skill", "repo", ".git")).FullName;
        File.WriteAllBytes(Path.Combine(gitDir, "index"), [1, 2, 3]);
        var before = Agentic.Tooling.Evals.AutomatedEvaluation.InputIdentity(package.Root);

        File.WriteAllBytes(Path.Combine(gitDir, "index"), [4, 5, 6]);
        var after = Agentic.Tooling.Evals.AutomatedEvaluation.InputIdentity(package.Root);

        Assert.Equal(before, after);
    }

    [Theory]
    [InlineData("completed", "completed", true)]
    [InlineData("completed", "timed_out", false)]
    public void CreatePhaseOneAggregate_ShouldSucceedOnlyWhenEveryArmCompletedWithValidEvidence(string first, string second, bool success)
    {
        var state = new JsonObject
        {
            ["completed"] = new JsonObject
            {
                ["arm-1-without_skill"] = Terminal(second),
                ["arm-1-with_skill"] = Terminal(first),
            },
        };

        var aggregate = ExecutionFreeze.CreatePhaseOneAggregate(2, state);

        Assert.Equal(success, ExecutionFreeze.IsPhaseOneSuccess(aggregate));
        Assert.Equal(success ? "completed" : "failed", aggregate["status"]!.GetValue<string>());
        Assert.Equal(success ? 0 : 1, aggregate["evidence_validation_failed_count"]!.GetValue<int>());

        static JsonObject Terminal(string status) => new()
        {
            ["status"] = status,
            ["evidence_validation"] = new JsonObject { ["status"] = status == "completed" ? "passed" : "failed" },
        };
    }

    /// <summary>What the grader of one arm receives.</summary>
    private sealed class GraderStage : IDisposable
    {
        private readonly TempDirectory work = new();
        private readonly JsonObject evidence = [];

        public GraderStage(string root, ManifestRunRecord record) => EvalGrader.StageGraderEvidence(root, record, work.Path, evidence);

        /// <summary>The files on disk, which must be the files that the evidence lists.</summary>
        public string[] StagedFiles
        {
            get
            {
                var listed = evidence["staged_files"]!.AsArray().Select(file => file!.GetValue<string>()).ToArray();
                Assert.Equal(listed, Directory.EnumerateFiles(work.File("outputs"), "*", SearchOption.AllDirectories)
                    .Select(file => Path.GetRelativePath(work.Path, file).Replace('\\', '/')).Order(StringComparer.Ordinal));
                return listed;
            }
        }

        public (string Path, string Files)[] Deliverables => [.. evidence["deliverables"]!.AsArray()
            .Select(item => (item!["path"]!.GetValue<string>(), string.Join(' ', item["files"]!.AsArray().Select(file => file!.GetValue<string>()))))];

        public void Dispose()
        {
            EvalPaths.ClearReadOnlyAttributes(work.Path);
            work.Dispose();
        }
    }

    /// <summary>A prepared two-arm package with fake-runner execution results, in its own temp directory.</summary>
    private sealed class FreezePackage : IDisposable
    {
        private static readonly string[] Configurations = ["with_skill", "without_skill"];

        private FreezePackage(string root) => Root = root;

        public string Root { get; }

        public string FreezePath => Path.Combine(Root, ExecutionFreeze.DefaultRelativePath);

        public string StatePath => Path.Combine(Root, ExecutionFreeze.OrchestrationStateFileName);

        public string ExecutionResultPath(string configuration) => Path.Combine(Root, "eval", "results", $"{configuration}.execution-result.json");

        public static FreezePackage Create(params string[] deliverables)
        {
            var package = new FreezePackage(Path.Combine(Path.GetTempPath(), "agentic-freeze-test-" + Guid.NewGuid().ToString("N")));
            Directory.CreateDirectory(package.Root);
            var profilePath = Path.Combine(package.Root, "execution-profile.json");
            EvalPaths.WriteJsonFile(profilePath, new JsonObject
            {
                ["schema"] = EvalSchemas.ExecutionProfile,
                ["runner"] = "fake",
                ["model"] = "fixture-model",
                ["reasoning_effort"] = "high",
                ["configuration_profile"] = "isolated-default",
                ["tool_profile"] = "default",
                ["timeout_seconds"] = 30,
                ["concurrency"] = 2,
            });
            Directory.CreateDirectory(Path.Combine(package.Root, "eval", "results"));
            var metadata = new JsonObject();
            if (deliverables.Length > 0) metadata["deliverables"] = new JsonArray(deliverables.Select(path => (JsonNode?)path).ToArray());
            EvalPaths.WriteJsonFile(Path.Combine(package.Root, "eval", "eval-metadata.json"), metadata);
            var runs = new JsonObject();
            foreach (var configuration in Configurations)
            {
                package.WriteRun(configuration);
                File.WriteAllText(Path.Combine(package.Root, "eval", "results", $"{configuration}.result.json"), "{}", EvalPaths.Utf8NoBom);
                runs[configuration] = new JsonObject
                {
                    ["mode"] = configuration,
                    ["run_manifest"] = $"eval/{configuration}/run.json",
                    ["execution_result"] = $"eval/results/{configuration}.execution-result.json",
                    ["result"] = $"eval/results/{configuration}.result.json",
                };
            }

            EvalPaths.WriteJsonFile(Path.Combine(package.Root, "manifest.json"), new JsonObject
            {
                ["schema"] = EvalSchemas.Package,
                ["configurations"] = new JsonArray("with_skill", "without_skill"),
                ["execution_selection"] = new JsonObject { ["runner"] = "fake", ["model"] = "fixture-model" },
                ["execution_profile"] = "execution-profile.json",
                ["execution_freeze"] = ExecutionFreeze.DefaultRelativePath,
                ["evals"] = new JsonArray(new JsonObject
                {
                    ["eval_id"] = 1,
                    ["eval_name"] = "freeze",
                    ["directory"] = "eval",
                    ["metadata"] = "eval/eval-metadata.json",
                    ["runs"] = runs,
                }),
            });

            var profile = RunnerContracts.ResolveExecutionProfile(profilePath);
            foreach (var configuration in Configurations)
            {
                var run = RunnerContracts.ResolveRunContract(Path.Combine(package.Root, "eval", configuration, "run.json"));
                EvalPaths.WriteJsonFile(package.ExecutionResultPath(configuration), FakeRunner.Execute(run, profile));
            }

            return package;
        }

        public void WriteWorkspaceFile(string configuration, string relative, string content = "content")
        {
            var path = Path.Combine(Root, "eval", configuration, "repo", relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content, EvalPaths.Utf8NoBom);
        }

        public GraderStage Stage(string configuration) =>
            new(Root, EvalManifestPaths.GetRunRecords(Root, EvalResultBridge.ReadManifest(Root)).Single(r => r.Configuration == configuration));

        public JsonObject Freeze()
        {
            var manifest = EvalPaths.ReadJsonNode(Path.Combine(Root, "manifest.json")).AsObject();
            var profile = RunnerContracts.ResolveExecutionProfile(Path.Combine(Root, "execution-profile.json"));
            var path = ExecutionFreeze.Write(Root, ExecutionFreeze.Create(Root, manifest, profile));
            var reference = new JsonObject
            {
                ["schema"] = EvalSchemas.ExecutionFreeze,
                ["path"] = ExecutionFreeze.DefaultRelativePath,
                ["sha256"] = EvalPaths.FileSha256Hex(path),
            };
            if (File.Exists(StatePath))
            {
                var state = ReadState();
                state["execution_freeze"] = reference.DeepClone();
                EvalPaths.WriteJsonFile(StatePath, state);
            }

            return reference;
        }

        public void WriteState(string completedStatus)
        {
            var completed = new JsonObject();
            foreach (var configuration in Configurations)
            {
                var raw = EvalPaths.ReadJsonNode(ExecutionResultPath(configuration)).AsObject();
                var workerId = $"arm-1-{configuration}";
                completed[workerId] = new JsonObject
                {
                    ["worker_id"] = workerId,
                    ["eval_id"] = 1,
                    ["configuration"] = configuration,
                    ["status"] = configuration == "with_skill" ? completedStatus : "completed",
                    ["worker_session_id"] = raw["session"]!["id"]!.GetValue<string>(),
                    ["evidence_validation"] = new JsonObject { ["status"] = "passed", ["reasons"] = new JsonArray() },
                };
            }

            EvalPaths.WriteJsonFile(StatePath, new JsonObject
            {
                ["schema"] = EvalOrchestration.StateSchema,
                ["pending_worker_ids"] = new JsonArray(),
                ["active"] = new JsonObject(),
                ["completed"] = completed,
                ["max_observed_active"] = 2,
                ["capacity_limit_reported"] = false,
                ["execution_freeze"] = null,
            });
        }

        public JsonObject ReadState() => EvalPaths.ReadJsonNode(StatePath).AsObject();

        public void Dispose()
        {
            try
            {
                Directory.Delete(Root, recursive: true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }

        private void WriteRun(string configuration)
        {
            var runRoot = Path.Combine(Root, "eval", configuration);
            Directory.CreateDirectory(Path.Combine(runRoot, "repo"));
            Directory.CreateDirectory(Path.Combine(runRoot, "home"));
            File.WriteAllText(Path.Combine(runRoot, "prompt.md"), "# task\n", EvalPaths.Utf8NoBom);
            string? skillHash = null;
            if (configuration == "with_skill")
            {
                var skill = Path.Combine(runRoot, "skill", "candidate");
                Directory.CreateDirectory(skill);
                File.WriteAllText(Path.Combine(skill, "SKILL.md"), "# candidate", EvalPaths.Utf8NoBom);
                skillHash = EvalPaths.GetPackageTreeIntegrity(skill).Sha256;
            }

            EvalPaths.WriteJsonFile(Path.Combine(runRoot, "run.json"), new JsonObject
            {
                ["schema"] = EvalSchemas.Run,
                ["evalId"] = 1,
                ["evalName"] = "freeze",
                ["candidateSkillName"] = "candidate",
                ["skillName"] = configuration == "with_skill" ? "candidate" : null,
                ["iteration"] = 1,
                ["mode"] = configuration,
                ["promptFile"] = "prompt.md",
                ["workingDirectory"] = "repo",
                ["homeDirectory"] = "home",
                ["skillDirectory"] = configuration == "with_skill" ? "skill/candidate" : null,
                ["freshContextRequired"] = true,
                ["filesystemIsolationRequired"] = true,
                ["isolatedHomeRequired"] = true,
                ["gitWorkspace"] = false,
                ["inputFiles"] = new JsonArray(),
                ["fixtureHash"] = new string('0', 64),
                ["skillHash"] = skillHash,
                ["contract"] = new JsonObject
                {
                    ["sandboxRoot"] = ".",
                    ["workingDirectory"] = "repo",
                    ["homeDirectory"] = "home",
                    ["mustNotReadOutsideSandbox"] = true,
                    ["mustNotExposeGlobalSkillsOrConfig"] = true,
                },
            });
        }
    }
}
