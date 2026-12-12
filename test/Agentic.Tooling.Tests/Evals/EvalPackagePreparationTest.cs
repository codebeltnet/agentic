using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Agentic.Evals;
using Agentic.Tooling.Evals;
using Agentic.Tooling.Tests.Skills;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests.Evals;

/// <summary>
/// End-to-end preparation of portable eval packages, in process: execution selection, the package and handoff contract,
/// arm isolation, runner identity, fixture staging from a controlled repository, and a complete deterministic run through
/// the native fixture runner. Never invokes a real AI CLI or model API.
/// </summary>
public sealed class EvalPackagePreparationTest(ITestOutputHelper output) : Test(output)
{
    private const string Skill = "dotnet-strong-name-signing";
    private static readonly string RepoRoot = SkillScript.RepositoryRoot;
    private static readonly JsonObject ClaudeReference = EvalPaths.ReadJsonNode(Path.Combine(RepoRoot, "tooling", "eval-runners", "claude", "reference.json")).AsObject();

    private const string FullCatalog = """
        {
          "models": [
            { "id": "gpt-6-luna", "display_name": "GPT-6 Luna", "availability": "paid", "operation": "language" },
            { "id": "provider-free/free-model", "display_name": "Free Provider Model", "availability": "free", "operation": "language" },
            { "id": "provider-paid/Paid.Model", "display_name": "Paid Provider Model", "availability": "paid", "operation": "language" },
            { "id": "provider-unknown/Unknown_Model", "display_name": "Unknown Provider Model", "availability": "unknown", "operation": "language" }
          ]
        }
        """;

    private const string PaidCatalog = """
        {
          "models": [
            { "id": "provider-paid/Paid.Model", "display_name": "Paid Provider Model", "availability": "paid", "operation": "language" }
          ]
        }
        """;

    public static TheoryData<string> SelectionCases => new()
    {
        "codebelt-reference", "explicit-claude", "claude-alias", "codex-default", "explicit-codex", "missing-codex-model",
        "opencode-default", "opencode-explicit-concurrency", "missing-selection", "missing-runner", "missing-opencode-model", "retired-runner",
    };

    [Theory]
    [MemberData(nameof(SelectionCases))]
    public async Task RunAsync_ShouldResolveTheExecutionSelectionOrRefuseBeforeWritingAPackage(string selection)
    {
        var ct = TestContext.Current.CancellationToken;
        using var temp = new TempDirectory();
        var full = temp.File("catalog.json");
        var paid = temp.File("paid-catalog.json");
        await File.WriteAllTextAsync(full, FullCatalog, ct);
        await File.WriteAllTextAsync(paid, PaidCatalog, ct);
        var root = temp.File("package");
        var options = new EvalPreparationOptions { RepositoryRoot = RepoRoot, Skill = Skill, Evals = [1], OutputRoot = root, ModelCatalogPath = full, SkillCreatorPath = PlaceholderSkillCreator(temp) };
        var referenceModel = Text(ClaudeReference["model"]);
        var referenceEffort = Text(ClaudeReference["reasoning_effort"]);
        var (prepared, expected) = selection switch
        {
            "codebelt-reference" => (options with { CodebeltReference = true }, ("claude", referenceModel, referenceEffort, 16, "Concurrency: 16 (repository default)")),
            "explicit-claude" => (options with { Runner = "claude", Model = "claude-sonnet-5-5", ReasoningEffort = "low" }, ("claude", "claude-sonnet-5-5", "low", 16, (string?)null)),
            "claude-alias" => (options with { Runner = "claude", Model = "opus" }, Refused("not a full Claude model id")),
            "codex-default" => (options with { Runner = "codex" }, ("codex", "gpt-6-luna", "high", 16, null)),
            "explicit-codex" => (options with { Runner = "codex", Model = "gpt-6-luna", ReasoningEffort = "xhigh" }, ("codex", "gpt-6-luna", "xhigh", 16, null)),
            "missing-codex-model" => (options with { Runner = "codex", Model = "gpt-6-luna", ModelCatalogPath = paid }, Refused("model 'gpt-6-luna' could not be verified")),
            "opencode-default" => (options with { Runner = "opencode", Model = "provider-paid/Paid.Model" }, ("opencode", "provider-paid/Paid.Model", (string?)null, 2, "Concurrency: 2 (OpenCode safe default)")),
            "opencode-explicit-concurrency" => (options with { Runner = "opencode", Model = "provider-paid/Paid.Model", Concurrency = 16, ConcurrencyExplicit = true }, ("opencode", "provider-paid/Paid.Model", null, 16, "Concurrency: 16 (explicit --concurrency)")),
            "missing-selection" => (options, Refused("requires a resolved Harness + Model")),
            "missing-runner" => (options with { Runner = "missing-runner", Model = "fixture-model" }, Refused("Unsupported runner 'missing-runner'")),
            "missing-opencode-model" => (options with { Runner = "opencode" }, Refused("OpenCode requires an explicit --model selector")),
            "retired-runner" => (options with { Runner = "github-copilot", Model = "gpt-6-luna" }, Refused("Unsupported runner 'github-copilot'")),
            _ => throw new ArgumentOutOfRangeException(nameof(selection)),
        };

        var (exitCode, stdout, stderr) = await PrepareAsync(prepared, ct);

        var (runner, model, effort, concurrency, message) = expected;
        if (runner is null)
        {
            Assert.Equal(1, exitCode);
            Assert.Contains(message!, stdout + stderr, StringComparison.Ordinal);
            Assert.False(Directory.Exists(root), $"{selection} must not create a package");
            return;
        }

        Assert.True(exitCode == 0, stderr);
        var iteration = Path.Combine(root, "iteration-1");
        var profile = EvalPaths.ReadJsonNode(Path.Combine(iteration, "execution-profile.json"));
        Assert.Equal(runner, Text(profile["runner"]));
        Assert.Equal(model, Text(profile["model"]));
        Assert.Equal(effort, profile["reasoning_effort"] is null ? null : Text(profile["reasoning_effort"]));
        Assert.Equal(concurrency, EvalPaths.ReadInt(profile["concurrency"]));
        if (message is not null) Assert.Contains(message, stdout, StringComparison.Ordinal);
        var manifest = EvalPaths.ReadJsonNode(Path.Combine(iteration, "manifest.json")).AsObject();
        if (selection == "codebelt-reference")
        {
            Assert.Equal("Codebelt Reference", Text(ClaudeReference["preset"]));
            Assert.Equal("Codebelt Reference", Text(manifest["execution_selection"]!["preset"]));
            Assert.Equal("Claude Code", Text(manifest["execution_selection"]!["harness"]));
        }

        if (selection is "codebelt-reference" or "codex-default" or "explicit-codex" or "opencode-default")
        {
            var identity = await PackageIntegrity.AssertRunnerIdentityAsync(iteration, manifest, runner, ct);
            Assert.Equal(runner, identity.Runner);
            Assert.Equal(runner, identity.ManifestRunner);
            Assert.Equal(runner, Text(identity.Resolution["runner"]));
            Assert.Equal(runner, Text(identity.Descriptor["name"]));
            var plan = EvalOrchestration.CreatePlan(iteration, manifest, identity.Profile.Profile, identity.Descriptor);
            Assert.Equal(runner, Text(plan["runner"]));
            Assert.Equal(model, Text(plan["model"]));
            Assert.All(plan["arms"]!.AsArray(), arm =>
            {
                Assert.Equal(model, Text(arm!["worker"]!["model"]));
                Assert.Equal("required", Text(arm["worker"]!["runner_execute_invocation"]));
            });
            var prompt = File.ReadAllText(Path.Combine(iteration, "RUN-THIS.prompt.md"));
            Assert.Contains($"Selected runner: {runner}", prompt, StringComparison.Ordinal);
            Assert.Contains($"Selected model: {model}", prompt, StringComparison.Ordinal);
        }

        static (string?, string?, string?, int, string?) Refused(string message) => (null, null, null, 0, message);
    }

    [Fact]
    public async Task AssertRunnerIdentity_ShouldRejectAProfileThatDisagreesWithTheManifest()
    {
        var ct = TestContext.Current.CancellationToken;
        using var temp = new TempDirectory();
        var catalog = temp.File("catalog.json");
        await File.WriteAllTextAsync(catalog, FullCatalog, ct);
        var (exitCode, _, stderr) = await PrepareAsync(new EvalPreparationOptions
        {
            RepositoryRoot = RepoRoot, Skill = Skill, Evals = [1], OutputRoot = temp.File("package"), CodebeltReference = true,
            ModelCatalogPath = catalog, SkillCreatorPath = PlaceholderSkillCreator(temp),
        }, ct);
        Assert.True(exitCode == 0, stderr);
        var iteration = temp.File("package/iteration-1");
        var profilePath = Path.Combine(iteration, "execution-profile.json");
        var profile = EvalPaths.ReadJsonNode(profilePath).AsObject();
        profile["runner"] = "opencode";
        profile["model"] = "provider-paid/Paid.Model";
        profile["reasoning_effort"] = null;
        EvalPaths.WriteJsonFile(profilePath, profile);

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            PackageIntegrity.AssertRunnerIdentityAsync(iteration, EvalPaths.ReadJsonNode(Path.Combine(iteration, "manifest.json")).AsObject(), "claude", ct));

        Assert.Matches("execution-profile\\.json runner .+ does not match manifest\\.execution_selection\\.runner", failure.Message);
    }

    [Fact]
    public async Task RunAsync_ShouldPrepareAPackageWhoseHandoffToolsAndArmsHonorTheIsolationContract()
    {
        var ct = TestContext.Current.CancellationToken;
        using var temp = new TempDirectory();
        var catalog = temp.File("catalog.json");
        await File.WriteAllTextAsync(catalog, FullCatalog, ct);
        var skillCreator = PlaceholderSkillCreator(temp);
        var packages = new Dictionary<string, EvalPreparationOptions>(StringComparer.Ordinal)
        {
            ["reference"] = new() { RepositoryRoot = RepoRoot, Skill = Skill, OutputRoot = temp.File("reference"), CodebeltReference = true, ModelCatalogPath = catalog, SkillCreatorPath = skillCreator },
            ["codex"] = new() { RepositoryRoot = RepoRoot, Skill = Skill, Evals = [1], OutputRoot = temp.File("codex"), Runner = "codex", ModelCatalogPath = catalog, SkillCreatorPath = skillCreator },
            ["opencode"] = new() { RepositoryRoot = RepoRoot, Skill = Skill, Evals = [1], OutputRoot = temp.File("opencode"), Runner = "opencode", Model = "provider-paid/Paid.Model", ModelCatalogPath = catalog, SkillCreatorPath = skillCreator },
        };
        foreach (var (name, options) in packages)
        {
            var (exitCode, _, stderr) = await PrepareAsync(options, ct);
            Assert.True(exitCode == 0, $"{name}: {stderr}");
        }

        var iteration = temp.File("reference/iteration-1");
        var manifest = EvalPaths.ReadJsonNode(Path.Combine(iteration, "manifest.json")).AsObject();
        AssertManifestAndTools(iteration, manifest);

        foreach (var name in packages.Keys)
        {
            var handoffIteration = temp.File($"{name}/iteration-1");
            AssertHandoff(name, handoffIteration, manifest);
        }

        var opencodePrompt = File.ReadAllText(temp.File("opencode/iteration-1/RUN-THIS.prompt.md"));
        foreach (var forbidden in new[] { "OpenCode NATIVE TASK DISPATCH", "native `Task` tool", "full-capability built-in `General` worker", "sibling `Task` tool calls", "same assistant turn", "Want me to re-dispatch" })
        {
            Assert.DoesNotContain(forbidden, opencodePrompt, StringComparison.Ordinal);
        }

        var referencePrompt = File.ReadAllText(Path.Combine(iteration, "RUN-THIS.prompt.md"));
        foreach (var forbidden in new[] { "general-purpose", "fleet", "native `Task` tool", "sibling `Task` tool calls" })
        {
            Assert.DoesNotContain(forbidden, referencePrompt, StringComparison.Ordinal);
        }

        foreach (var entry in manifest["evals"]!.AsArray().Select(e => e!.AsObject()))
        {
            AssertArmIsolation(iteration, manifest, entry, referencePrompt);
        }
    }

    [Fact]
    public async Task RunAsync_ShouldStageFixturesIdenticallyForBothArmsIncludingUncommittedSkillChanges()
    {
        var ct = TestContext.Current.CancellationToken;
        const string docfx = "dotnet-docfx-digest";
        int[] architectureEvals = [115, 121];
        using var temp = new TempDirectory();
        var catalog = temp.File("catalog.json");
        await File.WriteAllTextAsync(catalog, """{"models":[{"id":"gpt-6-luna","display_name":"GPT-6 Luna","availability":"paid","operation":"language"}]}""", ct);
        var skillCreator = PlaceholderSkillCreator(temp);
        var fixtureSource = Path.Combine(RepoRoot, "skills", docfx, "evals", "files", "example-architecture");

        // -Skill preparation never consults git state, so the maintained skill is prepared in place.
        foreach (var evalId in architectureEvals)
        {
            var clean = temp.File($"clean-{evalId}");
            var (cleanExit, _, cleanErr) = await PrepareAsync(new EvalPreparationOptions
            {
                RepositoryRoot = RepoRoot, Skill = docfx, Evals = [evalId], OutputRoot = clean, Runner = "codex", ModelCatalogPath = catalog, SkillCreatorPath = skillCreator,
            }, ct);
            Assert.True(cleanExit == 0, cleanErr);
            AssertArchitectureArms(Path.Combine(clean, "iteration-1"), [evalId], fixtureSource);
        }

        // A controlled, committed repository proves that -Changed selects an uncommitted skill change and stages it.
        var controlled = temp.File("repo");
        CopyTree(Path.Combine(RepoRoot, "tooling", "eval-runners"), Path.Combine(controlled, "tooling", "eval-runners"));
        File.Copy(Path.Combine(RepoRoot, "tooling", "eval-report-template.html"), Path.Combine(controlled, "tooling", "eval-report-template.html"));
        CopyTree(Path.Combine(RepoRoot, "skills", docfx), Path.Combine(controlled, "skills", docfx));
        // The skill runs the .NET tool, which preparation packs from the repository at the authoritative branch version,
        // through MinVer's override; a minimal tool project that takes its version from that override packs in seconds.
        var tool = Directory.CreateDirectory(Path.Combine(controlled, "src", "Codebelt.Agentic.Cli")).FullName;
        await File.WriteAllTextAsync(Path.Combine(tool, "Codebelt.Agentic.Cli.csproj"), """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net10.0</TargetFramework><PackAsTool>true</PackAsTool><Version>$(MinVerVersionOverride)</Version></PropertyGroup>
            </Project>
            """, ct);
        await File.WriteAllTextAsync(Path.Combine(tool, "Program.cs"), "return 0;", ct);
        var evalsPath = Path.Combine(controlled, "skills", docfx, "evals", "evals.json");
        var evals = EvalPaths.ReadJsonNode(evalsPath).AsObject();
        var kept = evals["evals"]!.AsArray().Where(e => architectureEvals.Contains(EvalPaths.ReadInt(e!["id"]))).Select(e => e!.DeepClone()).ToArray();
        Assert.Equal(architectureEvals.Length, kept.Length);
        evals["evals"] = new JsonArray(kept);
        EvalPaths.WriteJsonFile(evalsPath, evals);
        await GitAsync(controlled, ct, "init", "-b", "v0.0.1/eval-fixture", "--quiet");
        await GitAsync(controlled, ct, "add", "-A");
        await GitAsync(controlled, ct, "commit", "--quiet", "-m", "fixture");
        const string marker = "// agentic fixture-preparation regression: uncommitted change";
        File.AppendAllText(Path.Combine(controlled, "skills", docfx, "scripts", "docfx.cs"), $"\n{marker}\n");

        var changed = temp.File("changed");
        var (changedExit, changedOut, changedErr) = await PrepareAsync(new EvalPreparationOptions
        {
            RepositoryRoot = controlled, WorkingDirectory = controlled, Changed = true, BaseRef = "HEAD", OutputRoot = changed, Runner = "codex", ModelCatalogPath = catalog, SkillCreatorPath = skillCreator,
        }, ct);

        Assert.True(changedExit == 0, changedErr);
        Assert.Contains("Changed repo-managed skills in", changedOut, StringComparison.Ordinal);
        Assert.Matches($"(?m)^\\s+{Regex.Escape(docfx)}\\s*$", changedOut);
        var changedIteration = Path.Combine(changed, "iteration-1");
        AssertArchitectureArms(changedIteration, architectureEvals, fixtureSource);
        var stagedDocfx = Directory.EnumerateFiles(changedIteration, "docfx.cs", SearchOption.AllDirectories).ToList();
        var withSkill = stagedDocfx.Where(p => Regex.IsMatch(p, @"[\\/]with_skill[\\/]skill[\\/]")).ToList();
        Assert.NotEmpty(withSkill);
        Assert.All(withSkill, p => Assert.Contains(marker, File.ReadAllText(p), StringComparison.Ordinal));
        Assert.DoesNotContain(stagedDocfx, p => Regex.IsMatch(p, @"[\\/]without_skill[\\/]"));

        // A skill-relative fixture outside evals/files/ is refused before a manifest is written.
        var firstEval = evals["evals"]![0]!.AsObject();
        var files = new JsonArray("scripts/docfx.cs");
        foreach (var file in firstEval["files"] as JsonArray ?? []) files.Add(file!.DeepClone());
        firstEval["files"] = files;
        EvalPaths.WriteJsonFile(evalsPath, evals);
        var invalid = temp.File("invalid");
        var (invalidExit, invalidOut, invalidErr) = await PrepareAsync(new EvalPreparationOptions
        {
            RepositoryRoot = controlled, Skill = docfx, OutputRoot = invalid, Runner = "codex", ModelCatalogPath = catalog, SkillCreatorPath = skillCreator,
        }, ct);
        Assert.NotEqual(0, invalidExit);
        Assert.Contains("Fixture 'scripts/docfx.cs' must live under evals/files/", invalidOut + invalidErr, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(invalid, "iteration-1", "manifest.json")));
    }

    [Fact]
    public async Task RunAsync_ShouldGiveOnlyTheWithSkillArmTheToolPackageUnderEvaluation()
    {
        var ct = TestContext.Current.CancellationToken;
        using var temp = new TempDirectory();
        var catalog = temp.File("catalog.json");
        await File.WriteAllTextAsync(catalog, FullCatalog, ct);
        var (exitCode, _, stderr) = await PrepareAsync(new EvalPreparationOptions
        {
            RepositoryRoot = RepoRoot, Skill = "git-visual-commits", Evals = [1], OutputRoot = temp.File("package"), Runner = "codex", ModelCatalogPath = catalog, SkillCreatorPath = PlaceholderSkillCreator(temp),
        }, ct);
        Assert.True(exitCode == 0, stderr);
        var eval = Directory.GetDirectories(temp.File("package/iteration-1"), "eval-*").Single();
        var home = Path.Combine(eval, "with_skill", "home");
        var version = System.Diagnostics.FileVersionInfo.GetVersionInfo(AgenticCli.Assembly).ProductVersion!;

        Assert.True(File.Exists(Path.Combine(home, "agentic-cli", $"Codebelt.Agentic.Cli.{version}.nupkg")));
        Assert.False(Directory.Exists(Path.Combine(eval, "without_skill", "home", "agentic-cli")));
        Assert.False(File.Exists(Path.Combine(eval, "without_skill", "home", ".nuget", "NuGet", "NuGet.Config")));

        // The arm's own isolated home resolves the unpublished package through dnx, as the skill documents it.
        var platformHome = new Dictionary<string, string>
        {
            ["HOME"] = home, ["USERPROFILE"] = home, ["APPDATA"] = Path.Combine(home, "AppData", "Roaming"), ["DOTNET_CLI_HOME"] = home,
            ["NUGET_PACKAGES"] = temp.File("packages"), ["NUGET_HTTP_CACHE_PATH"] = temp.File("http-cache"), ["DOTNET_NOLOGO"] = "1", ["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1",
        };
        var run = await SkillScript.RunAsync("dnx", ["Codebelt.Agentic.Cli", "--yes", "--", "--version"], Path.Combine(eval, "with_skill", "repo"), platformHome, ct);
        Assert.True(run.ExitCode == 0, run.Stderr);
        Assert.Equal(version, run.Stdout.Trim());
    }

    [Fact]
    public async Task RunAsync_ShouldAcceptAnOutputRootUnderTheIgnoredBotDirectory()
    {
        var ct = TestContext.Current.CancellationToken;
        using var temp = new TempDirectory();
        var catalog = temp.File("catalog.json");
        await File.WriteAllTextAsync(catalog, FullCatalog, ct);
        var botRoot = Path.Combine(RepoRoot, ".bot", $"agentic-eval-bot-check-{Guid.NewGuid():N}");
        try
        {
            var (exitCode, _, stderr) = await PrepareAsync(new EvalPreparationOptions
            {
                RepositoryRoot = RepoRoot, Skill = Skill, Evals = [1], OutputRoot = botRoot, Runner = "codex", ModelCatalogPath = catalog, SkillCreatorPath = PlaceholderSkillCreator(temp),
            }, ct);

            Assert.True(exitCode == 0, stderr);
            var status = await SkillScript.RunAsync("git", ["-C", RepoRoot, "status", "--porcelain", "--untracked-files=all", "--", ".bot"], RepoRoot, null, ct);
            Assert.Equal(0, status.ExitCode);
            Assert.Equal(string.Empty, status.Stdout.Trim());
        }
        finally
        {
            if (Directory.Exists(botRoot)) Directory.Delete(botRoot, recursive: true);
        }
    }

    [Fact]
    public async Task Package_ShouldCompleteEndToEndThroughTheNativeFixtureRunner()
    {
        var ct = TestContext.Current.CancellationToken;
        var tools = UpstreamReportTools.Find();
        if (tools is null)
        {
            Assert.Skip("Python and Anthropic skill-creator are unavailable on this host; CI provisions both and requires this test.");
        }

        using var temp = new TempDirectory();
        var catalog = temp.File("catalog.json");
        await File.WriteAllTextAsync(catalog, FullCatalog, ct);
        var (exitCode, _, stderr) = await PrepareAsync(new EvalPreparationOptions
        {
            RepositoryRoot = RepoRoot, Skill = Skill, OutputRoot = temp.File("package"), CodebeltReference = true, ModelCatalogPath = catalog, SkillCreatorPath = tools.Value.SkillCreator,
        }, ct);
        Assert.True(exitCode == 0, stderr);
        var iteration = temp.File("package/iteration-1");
        var collect = new EvalPreparationOptions { RepositoryRoot = RepoRoot, CollectResults = iteration };

        var (unrunExit, unrunOut, _) = await PrepareAsync(collect, ct);
        Assert.Equal(1, unrunExit);
        Assert.Contains("Completion gate", unrunOut, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(iteration, "comparison.md")));
        Assert.All(new[] { "report.html", "skill-creator-report.html", "benchmark.json", "benchmark.md" }, a => Assert.False(File.Exists(Path.Combine(iteration, a))));

        // The native fixture runner ships inside the package CLI, so switching to it leaves the tool tree unchanged.
        var manifestPath = Path.Combine(iteration, "manifest.json");
        var manifest = EvalPaths.ReadJsonNode(manifestPath).AsObject();
        var profilePath = Path.Combine(iteration, "execution-profile.json");
        var profile = EvalPaths.ReadJsonNode(profilePath).AsObject();
        profile["runner"] = RunnerOwnedPackage.Runner;
        profile["model"] = "fixture-model";
        EvalPaths.WriteJsonFile(profilePath, profile);
        var selection = manifest["execution_selection"]!.AsObject();
        selection["runner"] = RunnerOwnedPackage.Runner;
        selection["model"] = "fixture-model";
        selection["harness"] = "Deterministic runner-owned fixture";
        selection["preset"] = "Deterministic validator";
        EvalPaths.WriteJsonFile(manifestPath, manifest);
        foreach (var record in EvalManifestPaths.GetRunRecords(iteration, manifest))
        {
            var home = Path.Combine(Path.GetDirectoryName(record.RunManifestPath)!, "home");
            File.WriteAllText(Path.Combine(home, "final-response"), "validator output");
            File.WriteAllText(Path.Combine(home, "duration-seconds"), "1.25");
            File.WriteAllText(Path.Combine(home, "metrics"), string.Empty);
        }

        var (phaseOne, phaseOneExit) = await RunnerOwnedFanout.RunAsync(iteration, ct);
        Assert.True(phaseOneExit == 0, phaseOne.ToJsonString());
        var (bridgedExit, bridgedOut, bridgedErr) = await PrepareAsync(collect, ct);
        Assert.True(bridgedExit == 0, bridgedOut + bridgedErr);

        var grading = new JsonArray();
        foreach (var entry in manifest["evals"]!.AsArray().Select(e => e!.AsObject()))
        {
            var assertions = EvalPaths.ReadJsonNode(Path.Combine(iteration, Text(entry["metadata"])))["assertions"]!.AsArray();
            foreach (var configuration in new[] { "with_skill", "without_skill" })
            {
                for (var index = 0; index < assertions.Count; index++)
                {
                    grading.Add(new JsonObject
                    {
                        ["eval_id"] = EvalPaths.ReadInt(entry["eval_id"]), ["eval_name"] = Text(entry["eval_name"]), ["configuration"] = configuration,
                        ["assertion_index"] = index, ["assertion"] = Text(assertions[index]), ["passed"] = true, ["evidence"] = "validator evidence",
                    });
                }
            }
        }

        EvalPaths.WriteJsonFile(Path.Combine(iteration, Text(manifest["grading"])), new JsonObject { ["schema"] = EvalSchemas.Grading, ["grading"] = grading });
        _ = EvalGrading.Validate(iteration, Text(manifest["grading"]));
        await EvalFinalizer.FinalizeAsync(iteration, Text(manifest["grading"]), TextWriter.Null, cancellationToken: ct);
        var (metricsExit, metricsOut, metricsErr) = await PrepareAsync(collect, ct);
        Assert.True(metricsExit == 0, metricsOut + metricsErr);

        var comparison = File.ReadAllText(Path.Combine(iteration, "comparison.md"));
        foreach (var needle in new[] { "## Run metrics", "| 1.25 | 123 | 2 | recorded |", "## Isolation reported", "fresh=Y home=Y cwd=Y fs=N skill=Y tx=Y", "fresh=Y home=Y cwd=Y fs=N skill=N tx=Y" })
        {
            Assert.Contains(needle, comparison, StringComparison.Ordinal);
        }

        var report = File.ReadAllText(Path.Combine(iteration, "report.html"));
        foreach (var needle in new[] { "validator output", "Formal grades", "Benchmark", "Base input tokens", "WITH SKILL", "WITHOUT SKILL" })
        {
            Assert.Contains(needle, report, StringComparison.Ordinal);
        }

        var upstream = File.ReadAllText(Path.Combine(iteration, "skill-creator-report.html"));
        foreach (var needle in new[] { "Formal Grades", "Benchmark Results", "EMBEDDED_DATA" })
        {
            Assert.Contains(needle, upstream, StringComparison.Ordinal);
        }

        var benchmark = EvalPaths.ReadJsonNode(Path.Combine(iteration, "benchmark.json"));
        var evalCount = manifest["evals"]!.AsArray().Count;
        Assert.Equal(1, EvalPaths.ReadInt(benchmark["metadata"]!["runs_per_configuration"]));
        Assert.Equal(evalCount, benchmark["metadata"]!["evals_run"]!.AsArray().Count);
        Assert.Equal(evalCount * 2, benchmark["runs"]!.AsArray().Count);
        Assert.Equal("123", benchmark["run_summary"]!["with_skill"]!["tokens"]!["mean"]!.ToJsonString().Split('.')[0]);
        Assert.Equal("123", benchmark["run_summary"]!["without_skill"]!["tokens"]!["mean"]!.ToJsonString().Split('.')[0]);
    }

    [Fact]
    public void Documentation_ShouldDescribeAPortableHandoffThatPreparesInsteadOfExecuting()
    {
        var agents = ReadRepositoryFile("AGENTS.md");
        var readme = ReadRepositoryFile("README.md");
        var contributing = ReadRepositoryFile("CONTRIBUTING.md");
        var runnerReadme = ReadRepositoryFile("tooling/eval-runners/README.md");
        var liveSkill = ReadRepositoryFile("skills/skill-evaluations/SKILL.md");
        var prepare = ReadRepositoryFile("tooling/Agentic.Tooling/Evals/EvalPreparationCommand.cs");
        var expectations = new (string Name, string Content, string[] Needles)[]
        {
            ("AGENTS.md", agents,
            [
                "## Portable Eval Handoff",
                "Explicit requests such as `eval <skill>` and `evaluate <skill>` authorize package preparation.",
                "Resolve the harness and model before preparation. Honor explicit choices.",
                "OpenCode requires the user's exact `provider/model` selector.",
                "present the entire discovered catalog and wait for their choice",
                "absolute path to the generated `RUN-THIS.prompt.md` and stop",
                "Authorization must come from the user's current request",
                "that delegates the package once to a fresh evaluator",
                "Run the requested package only in a fresh external context. The agent that prepared it cannot execute it.",
                "the same harness, model version, configuration, tools, limits, and inputs",
                "Keep the candidate skill exclusive to its own arm and the grading key outside both.",
                "Read the grading key only after the execution freeze validates.",
                "Claude Code is the canonical reference harness",
                "`.bot/<skill-name>-workspace/` — the default.",
                "Anywhere else inside the repository is forbidden",
            ]),
            ("skills/skill-evaluations/SKILL.md", liveSkill,
            [
                "If this skill loaded implicitly, require an explicit live request before dispatch.",
                "--codebelt-reference",
                "--runner codex --model gpt-6-luna --reasoning-effort xhigh",
                "confirmed free access, and a score from 22 through 28 inclusive",
                "After a launch attempt, observe the same evaluator handle and follow the package's interruption rules.",
            ]),
            ("README.md", readme,
            [
                "Package preparation is optional and happens only when the user explicitly asks for an evaluation",
                "prepares the paired candidate and baseline inputs as a portable package and stops",
                "OpenCode discovery mirrors every model exposed by all configured providers",
                "the user must choose from the discovered selectors before package preparation",
                "full operational permission inside each isolated behavioral harness configuration",
                "Hard filesystem confinement is a separate optional outer capability",
            ]),
            ("CONTRIBUTING.md", contributing,
            [
                "Package preparation is optional and happens only after an explicit eval request",
                "dotnet run --project tooling/Agentic.Tooling -c Release -- prepare-evals --changed",
                "dotnet run --project tooling/Agentic.Tooling -c Release -- prepare-evals --skill <skill-name> --runner <runner-id> --model <runner-native-model>",
                "choose a Harness + Model when the user did not already do so",
                "OpenCode mirrors every model exposed by all configured providers",
                "ask the user to choose one, and wait",
                "Normalize explicit harness wording immediately",
            ]),
            ("tooling/eval-runners/README.md", runnerReadme,
            [
                "OpenCode v2 through `opencode models` and `opencode api model.list`",
                "without filtering the selectable catalog",
                "full harness operational permission inside each isolated eval boundary",
                "sandboxPolicy.type=dangerFullAccess",
                "`claude/reference.json` is the single source of truth for the Codebelt Reference",
                "`codex` with `gpt-6-luna` and high reasoning",
            ]),
            ("EvalPreparationCommand.cs", prepare,
            [
                "Eval packages inside this repository must live under .bot/.",
                "git does not ignore it",
                "It did not run them, and nothing here will.",
            ]),
        };

        foreach (var (name, content, needles) in expectations)
        {
            Assert.All(needles, needle => Assert.True(content.Contains(needle, StringComparison.Ordinal), $"{name} must state '{needle}'."));
        }

        Assert.DoesNotContain("a completion gate an agent cannot skip", readme, StringComparison.Ordinal);
        Assert.DoesNotContain("run-skill-benchmark.ps1", contributing, StringComparison.Ordinal);
        foreach (var (name, content) in new[] { ("AGENTS.md", agents), ("README.md", readme), ("CONTRIBUTING.md", contributing), ("tooling/eval-runners/README.md", runnerReadme), ("skills/skill-evaluations/SKILL.md", liveSkill) })
        {
            foreach (var retired in new[] { "OpenCode discovery is " + "free-only", "OpenCode is " + "free-only", "opencode models " + "opencode --verbose",
                "prepare-skill-evals.ps1", "Get-HarnessModels.ps1", "validate-skill-templates.ps1", "validate-local.ps1", "agentic-tooling.ps1", "runner.ps1" })
            {
                Assert.False(content.Contains(retired, StringComparison.Ordinal), $"{name} must not state '{retired}'.");
            }
        }

        static string ReadRepositoryFile(string relative) => File.ReadAllText(Path.Combine(RepoRoot, relative.Replace('/', Path.DirectorySeparatorChar)));
    }

    private static void AssertManifestAndTools(string iteration, JsonObject manifest)
    {
        Assert.NotEmpty(manifest["evals"]!.AsArray());
        Assert.Equal(EvalSchemas.Package, Text(manifest["schema"]));
        var integrity = manifest["runner_tools_integrity"]!;
        Assert.Equal(EvalSchemas.PackageTreeIntegrity, Text(integrity["schema"]));
        Assert.Equal("tools/eval-runners", Text(integrity["path"]));
        Assert.Matches("^[0-9a-f]{64}$", Text(integrity["sha256"]));
        var actual = EvalPaths.GetPackageTreeIntegrity(Path.Combine(iteration, "tools", "eval-runners"));
        Assert.Equal(actual.Sha256, Text(integrity["sha256"]));
        Assert.Equal(actual.FileCount, EvalPaths.ReadInt(integrity["file_count"]));

        const string cli = "tools/eval-runners/cli/eval-runner.dll";
        var expected = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["execution"] = "runner_handoff",
            ["execution_profile"] = "execution-profile.json",
            ["runner_protocol"] = EvalSchemas.Protocol,
            ["runner_tools"] = "tools/eval-runners",
            ["grading_validator"] = $"{cli} grading validate",
            ["grading_contract"] = "tools/eval-runners/contracts/grading.schema.json",
            ["finalizer"] = $"{cli} finalize",
            ["execution_result_schema"] = EvalSchemas.ExecutionResult,
        };
        foreach (var (field, value) in expected) Assert.Equal(value, Text(manifest[field]));
        var report = manifest["report"]!;
        var expectedReport = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["tool"] = $"{cli} report",
            ["template"] = "tools/eval-report-template.html",
            ["skill_creator"] = "tools/skill-creator",
            ["aggregator"] = "tools/skill-creator/scripts/aggregate_benchmark.py",
            ["viewer"] = "tools/skill-creator/eval-viewer/generate_review.py",
            ["viewer_template"] = "tools/skill-creator/eval-viewer/viewer.html",
            ["html"] = "report.html",
            ["upstream_html"] = "skill-creator-report.html",
            ["benchmark"] = "benchmark.json",
            ["benchmark_markdown"] = "benchmark.md",
        };
        foreach (var (field, value) in expectedReport) Assert.Equal(value, Text(report[field]));
        foreach (var field in new[] { "fresh_context_required", "isolated_home_required", "isolated_cwd_required" })
        {
            Assert.True(manifest["isolation"]![field]!.GetValue<bool>(), field);
        }

        var packaged = new List<string>
        {
            "tools/eval-report-template.html",
            "tools/skill-creator/scripts/aggregate_benchmark.py",
            "tools/skill-creator/eval-viewer/generate_review.py",
            "tools/skill-creator/eval-viewer/viewer.html",
            cli,
            "tools/eval-runners/cli/eval-runner.runtimeconfig.json",
            "tools/eval-runners/contracts/execution-profile.schema.json",
            "tools/eval-runners/contracts/execution-result.schema.json",
            "tools/eval-runners/contracts/execution-freeze.schema.json",
            "tools/eval-runners/contracts/grading.schema.json",
            "tools/eval-runners/contracts/interaction.schema.json",
        };
        Assert.All(packaged, relative => Assert.True(File.Exists(Path.Combine(iteration, relative)), $"missing {relative}"));
        Assert.False(File.Exists(Path.Combine(iteration, "tools", "generate-eval-report.ps1")));

        var profile = EvalPaths.ReadJsonNode(Path.Combine(iteration, "execution-profile.json")).AsObject();
        foreach (var field in new[] { "schema", "runner", "model", "reasoning_effort", "configuration_profile", "tool_profile", "timeout_seconds", "concurrency" })
        {
            Assert.True(profile.ContainsKey(field), field);
        }

        Assert.False(profile.ContainsKey("provider"));
        Assert.Equal(EvalSchemas.ExecutionProfile, Text(profile["schema"]));
        Assert.True(EvalPaths.ReadInt(profile["timeout_seconds"]) >= 1 && EvalPaths.ReadInt(profile["concurrency"]) >= 1);
    }

    private static void AssertHandoff(string name, string iteration, JsonObject referenceManifest)
    {
        var prompt = File.ReadAllText(Path.Combine(iteration, "RUN-THIS.prompt.md"));
        foreach (var needle in new[]
        {
            "START NOW. You are the external Eval Orchestrator", "Do not execute an eval prompt in your own context.", "execution-freeze.json",
            "delegation.dispatch_owner", "eval-runner.dll\" fanout --iteration", "package-computed Phase 1 allowance", "must be started exactly once",
            "If execution is interrupted and no valid `execution-freeze.json` exists", "Do not create outer workers", "edit raw result/evidence files",
            "Only after Phase 1 returns a successful terminal JSON summary", "eval-runner.dll\" bridge --iteration", "Only if that bridge succeeds",
            "grading.json", EvalSchemas.Grading, "assertion_index", "passed", "evidence", "eval-runner.dll\" grading skeleton",
            "eval-runner.dll\" grading validate --iteration", "Write `grading.json`, then validate it before finalization",
            "Grading validation is retryable; finalization is not", "only after grading validation succeeds",
            "the finalizer applies grading deterministically", "eval-runner.dll\" finalize --iteration", "machine-readable JSON summary",
            "evaluation is incomplete and must fail closed", "Only persisted runner-produced evidence at the manifest-declared paths may proceed",
            "report.html", "skill-creator-report.html", "benchmark.json", "benchmark.md",
        })
        {
            Assert.True(prompt.Contains(needle, StringComparison.Ordinal), $"{name} RUN-THIS.prompt.md must state '{needle}'.");
        }

        foreach (var forbidden in new[]
        {
            "pwsh", ".ps1", "this context has read the runner instructions and can no longer produce a clean run", "## If you can only hold one context",
            "If you truly cannot, this package is not for you", "Choose evaluation configuration", "Codebelt Reference", "discover current models",
            "<result-file>", "manufacture a native envelope", "recompute or re-bless", "hand-author preflight", "paste-ready JSON", "-WaitSeconds",
            "SAME controller command again", "bring back the result objects", "If the harness cannot write to the package machine", "state it in chat", "-CollectResults",
        })
        {
            Assert.False(prompt.Contains(forbidden, StringComparison.Ordinal), $"{name} RUN-THIS.prompt.md must not contain '{forbidden}'.");
        }

        var readme = File.ReadAllText(Path.Combine(iteration, "README.md"));
        foreach (var needle in new[] { "evaluation is incomplete and must fail closed", "timeout_seconds=", "concurrency_source=", "eval-runner.dll\"` `fanout --iteration`" })
        {
            Assert.True(readme.Contains(needle, StringComparison.Ordinal), $"{name} package README must state '{needle}'.");
        }

        foreach (var forbidden in new[] { "paste-ready JSON array", "-CollectResults", ".ps1" })
        {
            Assert.False(readme.Contains(forbidden, StringComparison.Ordinal), $"{name} package README must not contain '{forbidden}'.");
        }

        foreach (var entry in referenceManifest["evals"]!.AsArray())
        {
            var metadataPath = Path.Combine(iteration, Text(entry!["metadata"]));
            if (File.Exists(metadataPath))
            {
                Assert.DoesNotContain(Text(EvalPaths.ReadJsonNode(metadataPath)["expected_output"]), prompt, StringComparison.Ordinal);
            }
        }
    }

    private static void AssertArmIsolation(string iteration, JsonObject manifest, JsonObject entry, string runnerPrompt)
    {
        var evalName = Text(entry["eval_name"]);
        var evalDirectory = Path.Combine(iteration, Text(entry["directory"]));
        var metadata = EvalPaths.ReadJsonNode(Path.Combine(evalDirectory, "eval-metadata.json")).AsObject();
        var assertions = metadata["assertions"]!.AsArray().Select(a => Text(a)).ToList();
        foreach (var configuration in new[] { "with_skill", "without_skill" })
        {
            var run = entry["runs"]![configuration]!.AsObject();
            foreach (var property in new[] { "prompt", "run_manifest", "result", "working_directory", "home_directory", "execution_result" })
            {
                Assert.True(run.ContainsKey(property), $"{evalName}/{configuration} declares {property}");
            }

            foreach (var mustExist in new[] { "prompt", "run_manifest", "working_directory", "home_directory" })
            {
                var path = Path.Combine(iteration, Text(run[mustExist]));
                Assert.True(File.Exists(path) || Directory.Exists(path), $"{evalName}/{configuration} {mustExist} exists");
            }

            var stub = EvalPaths.ReadJsonNode(Path.Combine(iteration, Text(run["result"]))).AsObject();
            Assert.Equal(configuration, Text(stub["configuration"]));
            Assert.Equal(assertions.Count, stub["grading"]!.AsArray().Count);
            foreach (var property in new[] { "transcript", "shell_commands", "files_read", "files_written", "exit_status", "duration_seconds", "total_tokens", "tool_calls", "turns", "base_input_tokens", "output_tokens", "cache_read_tokens", "cache_write_tokens", "cache_write_1h_tokens", "estimated_cost_usd", "model_effort", "isolation" })
            {
                Assert.True(stub.ContainsKey(property), $"{evalName}/{configuration} result stub exposes {property}");
            }

            foreach (var flag in new[] { "fresh_context", "isolated_home", "isolated_cwd", "filesystem_sandbox", "candidate_skill_exposed", "transcript_captured" })
            {
                Assert.True(stub["isolation"]!.AsObject().ContainsKey(flag), $"{evalName}/{configuration} result stub exposes isolation.{flag}");
            }
        }

        var withDir = Path.Combine(evalDirectory, "with_skill");
        var withoutDir = Path.Combine(evalDirectory, "without_skill");
        Assert.True(File.Exists(Path.Combine(withDir, "skill", Skill, "SKILL.md")));
        Assert.False(Directory.Exists(Path.Combine(withoutDir, "skill")));
        Assert.False(File.Exists(Path.Combine(withoutDir, "SKILL.md")));
        foreach (var runDir in new[] { withDir, withoutDir })
        {
            foreach (var required in new[] { "repo", "home", "prompt.md", "run.json" })
            {
                var path = Path.Combine(runDir, required);
                Assert.True(File.Exists(path) || Directory.Exists(path), $"{runDir} contains {required}");
            }
        }

        var withRunText = File.ReadAllText(Path.Combine(withDir, "run.json"));
        var withoutRunText = File.ReadAllText(Path.Combine(withoutDir, "run.json"));
        var withRun = JsonNode.Parse(withRunText)!.AsObject();
        var withoutRun = JsonNode.Parse(withoutRunText)!.AsObject();
        foreach (var run in new[] { withRun, withoutRun })
        {
            Assert.True(run["freshContextRequired"]!.GetValue<bool>() && run["filesystemIsolationRequired"]!.GetValue<bool>() && run["isolatedHomeRequired"]!.GetValue<bool>());
            Assert.Equal("repo", Text(run["workingDirectory"]));
            Assert.Equal("home", Text(run["homeDirectory"]));
            Assert.Equal(Text(manifest["skill_name"]), Text(run["candidateSkillName"]));
        }

        Assert.Equal($"skill/{Skill}", Text(withRun["skillDirectory"]));
        Assert.Equal(Text(manifest["skill_name"]), Text(withRun["skillName"]));
        Assert.Null(withoutRun["skillDirectory"]);
        Assert.Null(withoutRun["skillName"]);
        foreach (var runText in new[] { withRunText, withoutRunText })
        {
            foreach (var leak in new[] { $"skills/{Skill}", ".agents", ".claude", ".codex" })
            {
                Assert.DoesNotContain(leak, runText, StringComparison.Ordinal);
            }
        }

        Assert.Equal(Text(withRun["fixtureHash"]), Text(withoutRun["fixtureHash"]));
        var withPrompt = File.ReadAllText(Path.Combine(withDir, "prompt.md"));
        var withoutPrompt = File.ReadAllText(Path.Combine(withoutDir, "prompt.md"));
        const string fileOnlyDelivery = "When they do ask for one, follow that delivery and do not copy file contents into the reply.";
        foreach (var prompt in new[] { withPrompt, withoutPrompt })
        {
            Assert.Contains(Text(metadata["prompt"]), prompt, StringComparison.Ordinal);
            Assert.Contains("# Working environment", prompt, StringComparison.Ordinal);
            Assert.Contains("# Response contract", prompt, StringComparison.Ordinal);
            Assert.Contains(fileOnlyDelivery, prompt, StringComparison.Ordinal);
            Assert.DoesNotContain("codebeltnet/agentic portable eval prompt", prompt, StringComparison.Ordinal);
            Assert.DoesNotContain("include every file path with its final content in fenced code blocks, and also", prompt, StringComparison.Ordinal);
            Assert.DoesNotContain(Text(metadata["expected_output"]), prompt, StringComparison.Ordinal);
            Assert.All(assertions, a => Assert.DoesNotContain(a, prompt, StringComparison.Ordinal));
        }

        const string taskMarker = "\n# Task\n";
        var withTask = withPrompt.IndexOf(taskMarker, StringComparison.Ordinal);
        var withoutTask = withoutPrompt.IndexOf(taskMarker, StringComparison.Ordinal);
        Assert.True(withTask >= 0 && withoutTask >= 0, $"{evalName} opens its task with '# Task'");
        Assert.Equal(withPrompt[withTask..], withoutPrompt[withoutTask..]);
        Assert.DoesNotContain(Text(manifest["skill_name"]), withoutPrompt, StringComparison.Ordinal);
        Assert.DoesNotContain(Text(metadata["expected_output"]), runnerPrompt, StringComparison.Ordinal);

        if (EvalPaths.ReadInt(entry["eval_id"]) == 2)
        {
            // This eval writes concurrently; its identical logical destination must resolve separately in each arm.
            var request = Text(metadata["prompt"]);
            var match = Regex.Match(request, "^Create a 4096-bit strong name key called signing-key in the relative directory (?<directory>[^ ]+) under this repository\\.$", RegexOptions.None, TimeSpan.FromSeconds(2));
            Assert.True(match.Success, request);
            var destination = Path.Combine(match.Groups["directory"].Value, "signing-key.snk");
            Assert.False(Path.IsPathRooted(destination));
            var outputs = new[] { withDir, withoutDir }.Select(arm =>
            {
                var cwd = Path.GetFullPath(Path.Combine(arm, "repo"));
                var resolved = Path.GetFullPath(Path.Combine(cwd, destination));
                Assert.StartsWith(cwd + Path.DirectorySeparatorChar, resolved, StringComparison.Ordinal);
                return resolved;
            }).ToArray();
            Assert.NotEqual(outputs[0], outputs[1]);
        }
    }

    private static void AssertArchitectureArms(string iteration, int[] evalIds, string fixtureSource)
    {
        foreach (var evalId in evalIds)
        {
            var directories = Directory.EnumerateDirectories(iteration, "eval-*")
                .Where(d => File.Exists(Path.Combine(d, "eval-metadata.json")) && EvalPaths.ReadInt(EvalPaths.ReadJsonNode(Path.Combine(d, "eval-metadata.json"))["eval_id"]) == evalId)
                .ToList();
            Assert.Single(directories);
            var withRepo = Path.Combine(directories[0], "with_skill", "repo");
            var withoutRepo = Path.Combine(directories[0], "without_skill", "repo");
            var withFiles = RelativeFiles(withRepo);
            Assert.Equal(withFiles, RelativeFiles(withoutRepo));
            Assert.All(withFiles, file => Assert.Equal(Hash(Path.Combine(withRepo, file)), Hash(Path.Combine(withoutRepo, file))));
            foreach (var expected in new[] { "app/InventoryWorker/InventoryWorker.csproj", "app/InventoryWorker/Program.cs", "test/InventoryWorker.Tests/InventoryWorker.Tests.csproj", "test/InventoryWorker.Tests/InventoryWorkerTest.cs", "evidence.md" })
            {
                var staged = Path.Combine(withRepo, expected);
                Assert.True(File.Exists(staged), $"eval {evalId} stages {expected}");
                Assert.Equal(Hash(Path.Combine(fixtureSource, expected)), Hash(staged));
            }
        }

        static List<string> RelativeFiles(string root) => Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(root, f).Replace('\\', '/')).OrderBy(f => f, StringComparer.Ordinal).ToList();

        static string Hash(string path) => EvalPaths.Sha256Hex(File.ReadAllBytes(path));
    }

    private static async Task<(int ExitCode, string Stdout, string Stderr)> PrepareAsync(EvalPreparationOptions options, CancellationToken cancellationToken)
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var exitCode = await EvalPreparationCommand.RunAsync(options, stdout, stderr, cancellationToken);
        return (exitCode, stdout.ToString(), stderr.ToString());
    }

    /// <summary>Placeholder skill-creator assets: preparation only copies them.</summary>
    private static string PlaceholderSkillCreator(TempDirectory temp)
    {
        var root = temp.File("skill-creator");
        foreach (var relative in EvalPreparationCommand.SkillCreatorEvalFiles)
        {
            var asset = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
            if (File.Exists(asset)) continue;
            Directory.CreateDirectory(Path.GetDirectoryName(asset)!);
            File.WriteAllText(asset, $"fixture {relative}");
        }

        return root;
    }

    private static void CopyTree(string source, string destination)
    {
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(source, file);
            if (relative.Split(Path.DirectorySeparatorChar).Any(part => part is "bin" or "obj")) continue;
            var target = Path.Combine(destination, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
        }
    }

    private static async Task GitAsync(string repository, CancellationToken cancellationToken, params string[] arguments)
    {
        string[] identity = ["-c", "core.autocrlf=false", "-c", "core.safecrlf=false", "-c", "user.name=agentic-fixture", "-c", "user.email=fixture@example.invalid", "-c", "commit.gpgsign=false"];
        var result = await SkillScript.RunAsync("git", ["-C", repository, .. identity, .. arguments], repository, null, cancellationToken);
        Assert.True(result.ExitCode == 0, $"git {string.Join(' ', arguments)}: {result.Stderr}");
    }

    private static string Text(JsonNode? node) => PackageIntegrity.JsonText(node);
}
