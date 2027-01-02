using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Agentic.Evals;
using Agentic.Tooling.Evals;
using Agentic.Tooling.Execution;
using Agentic.Tooling.Tests.Skills;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests.Evals;

/// <summary>
/// End-to-end preparation of portable eval packages, in process: execution selection, the package and handoff contract,
/// arm isolation, runner identity, fixture staging from a controlled repository, and a complete deterministic run through
/// the native fixture runner. Never invokes a real AI CLI or model API.
/// </summary>
[Trait("Category", "Integration")]
public sealed class EvalPackagePreparationTest(ITestOutputHelper output, EvalPackagePreparationTest.PackedRepoCli repoCli)
    : Test(output), IClassFixture<EvalPackagePreparationTest.PackedRepoCli>
{
    private const string Skill = "dotnet-strong-name-signing";
    private const string PackageVersion = "1.2.3";
    private static readonly string RepoRoot = SkillScript.RepositoryRoot;
    private static readonly JsonObject ClaudeReference = EvalPaths.ReadJsonNode(Path.Combine(RepoRoot, "src", "Codebelt.Agentic.Cli", "Evals", "Resources", "eval-runners", "claude", "reference.json")).AsObject();

    /// <summary>Packs <c>Codebelt.Agentic.Cli</c> from the immutable repository checkout once per test class.</summary>
    public sealed class PackedRepoCli : IDisposable
    {
        private readonly SemaphoreSlim gate = new(1, 1);
        private AgenticCliPackage? cached;
        private string? cachedPackagePath;

        /// <summary>The shared CLI build output around the one pack of this class, whichever test triggers it.</summary>
        internal IReadOnlyList<string> SharedBuildBeforePack { get; private set; } = [];

        internal IReadOnlyList<string> SharedBuildAfterPack { get; private set; } = [];

        /// <summary>
        /// Path, write time and content hash of what other tests run and prepared validation verifies: the CLI output
        /// directory, its compiled intermediate and its restore result. Leaves out <c>publish/</c> and the nuspec, the
        /// staging of the <c>--no-build</c> pack that <see cref="AgenticCliPackageTest"/> may run at the same time.
        /// </summary>
        private static List<string> SharedBuild()
        {
            var output = new DirectoryInfo(Path.GetDirectoryName(AgenticCli.BuildOutput)!);
            var intermediate = Path.Combine(output.Parent!.Parent!.Parent!.FullName, "obj");
            return output.EnumerateFiles()
                .Append(new FileInfo(Path.Combine(intermediate, output.Parent.Name, output.Name, "agentic.dll")))
                .Append(new FileInfo(Path.Combine(intermediate, "project.assets.json")))
                .Select(file => $"{file.FullName} {file.LastWriteTimeUtc:O} {EvalPaths.Sha256Hex(File.ReadAllBytes(file.FullName))}")
                .Order(StringComparer.Ordinal).ToList();
        }

        internal async Task<AgenticCliPackage> ResolveAsync(
            string repoRoot, string skillDirectory, string? explicitVersion, CancellationToken cancellationToken)
        {
            if (!string.Equals(Path.GetFullPath(repoRoot), Path.GetFullPath(RepoRoot), StringComparison.OrdinalIgnoreCase) ||
                explicitVersion != PackageVersion)
            {
                return await RepositoryEvalPackage.PackAgenticCliAsync(repoRoot, explicitVersion, cancellationToken).ConfigureAwait(false);
            }

            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (cachedPackagePath is null)
                {
                    SharedBuildBeforePack = SharedBuild();
                    cached = await RepositoryEvalPackage.PackAgenticCliAsync(repoRoot, explicitVersion, cancellationToken).ConfigureAwait(false);
                    SharedBuildAfterPack = SharedBuild();
                    var feedDir = Directory.CreateTempSubdirectory("agentic-eval-cli-cache-").FullName;
                    var dummyHome = Path.Combine(feedDir, "stage");
                    cached.Stage(dummyHome);
                    cachedPackagePath = Directory.GetFiles(Path.Combine(dummyHome, "agentic-cli"), "Codebelt.Agentic.Cli.*.nupkg").Single();
                }

                // feed: null keeps the cached .nupkg intact when each preparation call disposes its handle.
                return new AgenticCliPackage(null, cachedPackagePath, cached!.Record["build"]!.ToString(), AgenticCliSource.Checkout, isExplicit: true);
            }
            finally
            {
                gate.Release();
            }
        }

        public void Dispose()
        {
            cached?.Dispose();
            if (cachedPackagePath is not null)
            {
                var root = Directory.GetParent(Directory.GetParent(Path.GetDirectoryName(cachedPackagePath)!)!.FullName)!.FullName;
                try { Directory.Delete(root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }

            gate.Dispose();
        }
    }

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
        "opencode-default", "opencode-explicit-concurrency", "implicit-reference", "missing-runner", "missing-opencode-model", "retired-runner",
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
        const string Comparison = "Compare Codex at xhigh, OpenCode with provider-paid/Paid.Model and Sonnet at low effort";
        var referenceModel = Text(ClaudeReference["model"]);
        var referenceEffort = Text(ClaudeReference["reasoning_effort"]);
        var (prepared, expected) = selection switch
        {
            "codebelt-reference" => (options with { CodebeltReference = true }, ("claude", referenceModel, referenceEffort, 16, "Concurrency: 16 (default)")),
            "explicit-claude" => (options with { Runner = "claude", Model = "claude-sonnet-5-5", ReasoningEffort = "low", AuthorizedProfile = "claude/claude-sonnet-5-5/low", HumanRequest = Comparison }, ("claude", "claude-sonnet-5-5", "low", 16, (string?)null)),
            "claude-alias" => (options with { Runner = "claude", Model = "opus" }, Refused("not a full Claude model id")),
            "codex-default" => (options with { Runner = "codex", AuthorizedProfile = "codex/gpt-6-luna/high", HumanRequest = "Use Codex" }, ("codex", "gpt-6-luna", "high", 16, null)),
            "explicit-codex" => (options with { Runner = "codex", Model = "gpt-6-luna", ReasoningEffort = "xhigh", AuthorizedProfile = "codex/gpt-6-luna/xhigh", HumanRequest = Comparison }, ("codex", "gpt-6-luna", "xhigh", 16, null)),
            "missing-codex-model" => (options with { Runner = "codex", Model = "gpt-6-luna", ModelCatalogPath = paid }, Refused("model 'gpt-6-luna' could not be verified")),
            "opencode-default" => (options with { Runner = "opencode", Model = "provider-paid/Paid.Model", AuthorizedProfile = "opencode/provider-paid/Paid.Model/default", HumanRequest = Comparison }, ("opencode", "provider-paid/Paid.Model", (string?)null, 2, "Concurrency: 2 (OpenCode safe default)")),
            "opencode-explicit-concurrency" => (options with { Runner = "opencode", Model = "provider-paid/Paid.Model", Concurrency = 16, ConcurrencyExplicit = true, AuthorizedProfile = "opencode/provider-paid/Paid.Model/default", HumanRequest = Comparison }, ("opencode", "provider-paid/Paid.Model", null, 16, "Concurrency: 16 (explicit --concurrency)")),
            "implicit-reference" => (options, ("claude", referenceModel, referenceEffort, 16, null)),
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
        if (selection is "codebelt-reference" or "implicit-reference")
        {
            Assert.Equal("Codebelt Reference", Text(ClaudeReference["preset"]));
            Assert.Equal("Codebelt Reference", Text(manifest["execution_selection"]!["preset"]));
            Assert.Equal("Claude Code", Text(manifest["execution_selection"]!["harness"]));
        }

        if (selection is "codebelt-reference" or "implicit-reference" or "codex-default" or "explicit-codex" or "opencode-default")
        {
            var identity = await PackageIntegrity.AssertRunnerIdentityAsync(iteration, manifest, runner, cancellationToken: ct);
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
            PackageIntegrity.AssertRunnerIdentityAsync(iteration, EvalPaths.ReadJsonNode(Path.Combine(iteration, "manifest.json")).AsObject(), "claude", cancellationToken: ct));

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
            ["codex"] = new() { RepositoryRoot = RepoRoot, Skill = Skill, Evals = [1], OutputRoot = temp.File("codex"), Runner = "codex", AuthorizedProfile = "codex/gpt-6-luna/high", HumanRequest = "use Codex", ModelCatalogPath = catalog, SkillCreatorPath = skillCreator },
            ["opencode"] = new() { RepositoryRoot = RepoRoot, Skill = Skill, Evals = [1], OutputRoot = temp.File("opencode"), Runner = "opencode", Model = "provider-paid/Paid.Model", AuthorizedProfile = "opencode/provider-paid/Paid.Model/default", HumanRequest = "use OpenCode with provider-paid/Paid.Model", ModelCatalogPath = catalog, SkillCreatorPath = skillCreator },
        };
        foreach (var (name, options) in packages)
        {
            var (exitCode, _, stderr) = await PrepareAsync(options, ct);
            Assert.True(exitCode == 0, $"{name}: {stderr}");
        }

        var iteration = temp.File("reference/iteration-1");
        // Written beside a repository's own global.json, the package must stop its SDK pin and test runner from reaching an arm.
        Assert.Empty(EvalPaths.ReadJsonNode(Path.Combine(iteration, "global.json")).AsObject());
        var manifest = EvalPaths.ReadJsonNode(Path.Combine(iteration, "manifest.json")).AsObject();
        AssertManifestAndTools(iteration, manifest);

        foreach (var name in packages.Keys)
        {
            var handoffIteration = temp.File($"{name}/iteration-1");
            AssertHandoff(name, handoffIteration, manifest);
        }

        var referencePrompt = File.ReadAllText(Path.Combine(iteration, "RUN-THIS.prompt.md"));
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
                RepositoryRoot = RepoRoot, Version = PackageVersion, Skill = docfx, Evals = [evalId], OutputRoot = clean, Runner = "codex", AuthorizedProfile = "codex/gpt-6-luna/high", HumanRequest = "use Codex", ModelCatalogPath = catalog, SkillCreatorPath = skillCreator,
            }, ct);
            Assert.True(cleanExit == 0, cleanErr);
            AssertArchitectureArms(Path.Combine(clean, "iteration-1"), [evalId], fixtureSource);
        }

        // A controlled, committed repository proves that -Changed selects an uncommitted skill change and stages it.
        var controlled = temp.File("repo");
        CopyTree(Path.Combine(RepoRoot, "skills", docfx), Path.Combine(controlled, "skills", docfx));
        // The skill runs the .NET tool, which preparation packs from the repository at the authoritative branch version,
        // through MinVer's override; a minimal tool project that takes its version from that override packs in seconds.
        var tool = Directory.CreateDirectory(Path.Combine(controlled, "src", "Codebelt.Agentic.Cli")).FullName;
        await File.WriteAllTextAsync(Path.Combine(tool, "Codebelt.Agentic.Cli.csproj"), """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net10.0</TargetFramework><PackAsTool>true</PackAsTool><Version>$(MinVerVersionOverride)</Version></PropertyGroup>
            </Project>
            """, ct);
        await File.WriteAllTextAsync(Path.Combine(tool, "Program.cs"), "System.Console.WriteLine(System.Reflection.CustomAttributeExtensions.GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>(typeof(Program).Assembly)!.InformationalVersion);", ct);
        var evalsPath = Path.Combine(controlled, "skills", docfx, "evals", "evals.json");
        var evals = EvalPaths.ReadJsonNode(evalsPath).AsObject();
        var kept = evals["evals"]!.AsArray().Where(e => architectureEvals.Contains(EvalPaths.ReadInt(e!["id"]))).Select(e => e!.DeepClone()).ToArray();
        Assert.Equal(architectureEvals.Length, kept.Length);
        evals["evals"] = new JsonArray(kept);
        EvalPaths.WriteJsonFile(evalsPath, evals);
        await GitAsync(controlled, ct, "init", "-b", "v0.0.1/eval-fixture", "--quiet");
        await GitAsync(controlled, ct, "add", "-A");
        await GitAsync(controlled, ct, "commit", "--quiet", "-m", "fixture");
        const string marker = "<!-- agentic fixture-preparation regression: uncommitted change -->";
        File.AppendAllText(Path.Combine(controlled, "skills", docfx, "references", "scripts.md"), $"\n{marker}\n");

        var changed = temp.File("changed");
        var (changedExit, changedOut, changedErr) = await PrepareAsync(new EvalPreparationOptions
        {
            RepositoryRoot = controlled, WorkingDirectory = controlled, Changed = true, BaseRef = "HEAD", OutputRoot = changed, Runner = "codex", AuthorizedProfile = "codex/gpt-6-luna/high", HumanRequest = "use Codex", ModelCatalogPath = catalog, SkillCreatorPath = skillCreator,
        }, ct);

        Assert.True(changedExit == 0, changedErr);
        Assert.Contains("Changed repo-managed skills in", changedOut, StringComparison.Ordinal);
        Assert.Matches($"(?m)^\\s+{Regex.Escape(docfx)}\\s*$", changedOut);
        var changedIteration = Path.Combine(changed, "iteration-1");
        AssertArchitectureArms(changedIteration, architectureEvals, fixtureSource);
        var stagedDocfx = Directory.EnumerateFiles(changedIteration, "scripts.md", SearchOption.AllDirectories).ToList();
        var withSkill = stagedDocfx.Where(p => Regex.IsMatch(p, @"[\\/]with_skill[\\/]skill[\\/]")).ToList();
        Assert.NotEmpty(withSkill);
        Assert.All(withSkill, p => Assert.Contains(marker, File.ReadAllText(p), StringComparison.Ordinal));
        Assert.DoesNotContain(stagedDocfx, p => Regex.IsMatch(p, @"[\\/]without_skill[\\/]"));

        // A skill-relative fixture outside evals/files/ is refused before a manifest is written.
        var firstEval = evals["evals"]![0]!.AsObject();
        var files = new JsonArray("references/scripts.md");
        foreach (var file in firstEval["files"] as JsonArray ?? []) files.Add(file!.DeepClone());
        firstEval["files"] = files;
        EvalPaths.WriteJsonFile(evalsPath, evals);
        var invalid = temp.File("invalid");
        var (invalidExit, invalidOut, invalidErr) = await PrepareAsync(new EvalPreparationOptions
        {
            RepositoryRoot = controlled, Skill = docfx, OutputRoot = invalid, Runner = "codex", AuthorizedProfile = "codex/gpt-6-luna/high", HumanRequest = "use Codex", ModelCatalogPath = catalog, SkillCreatorPath = skillCreator,
        }, ct);
        Assert.NotEqual(0, invalidExit);
        Assert.Contains("Fixture 'references/scripts.md' must live under evals/files/", invalidOut + invalidErr, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(invalid, "iteration-1", "manifest.json")));
    }

    [Fact]
    public async Task RunAsync_ShouldKeepDeclaredDeliverablesInTheGradingKeyAndRefuseUnsafeOnes()
    {
        var ct = TestContext.Current.CancellationToken;
        using var temp = new TempDirectory();
        using var packages = new TempDirectory();
        var catalog = temp.File("catalog.json");
        await File.WriteAllTextAsync(catalog, FullCatalog, ct);
        var skill = Directory.CreateDirectory(temp.File("label")).FullName;
        await File.WriteAllTextAsync(Path.Combine(skill, "SKILL.md"), "---\nname: label\ndescription: Formats a label.\n---\nFormat a label.", ct);

        async Task<(int ExitCode, string Stderr, string Iteration)> PrepareCaseAsync(string name, string deliverable)
        {
            var definitions = temp.File($"{name}.json");
            await File.WriteAllTextAsync(definitions, $$"""{"evals":[{"id":1,"prompt":"Label this","expected_output":"Fixture","expectations":["Is a label"],"deliverables":["{{deliverable}}"]}]}""", ct);
            var (exitCode, _, stderr) = await PrepareAsync(new EvalPreparationOptions
            {
                RepositoryRoot = temp.Path, SkillDirectory = skill, Definitions = definitions, Skill = "label", OutputRoot = packages.File(name), Runner = "codex", AuthorizedProfile = "codex/gpt-6-luna/high", HumanRequest = "use Codex", ModelCatalogPath = catalog, SkillCreatorPath = PlaceholderSkillCreator(temp),
            }, ct);
            return (exitCode, stderr, Path.Combine(packages.File(name), "iteration-1"));
        }

        var accepted = await PrepareCaseAsync("accepted", ".bot/label/*.md");
        var refused = await PrepareCaseAsync("refused", "../label.md");

        Assert.True(accepted.ExitCode == 0, accepted.Stderr);
        var record = Assert.Single(EvalManifestPaths.GetRunRecords(accepted.Iteration, EvalResultBridge.ReadManifest(accepted.Iteration)), r => r.Configuration == "with_skill");
        Assert.Equal([".bot/label/*.md"], ExecutionFreeze.ReadDeliverables(EvalPaths.ReadJsonNode(record.MetadataPath).AsObject()));
        Assert.All(new[] { "with_skill", "without_skill" }, arm => Assert.All(
            Directory.EnumerateFiles(Path.Combine(Path.GetDirectoryName(record.MetadataPath)!, arm), "*", SearchOption.AllDirectories),
            file => Assert.DoesNotContain(".bot/label", File.ReadAllText(file), StringComparison.Ordinal)));
        Assert.NotEqual(0, refused.ExitCode);
        Assert.Contains("Eval 1 cannot be prepared", refused.Stderr, StringComparison.Ordinal);
        Assert.False(Directory.Exists(refused.Iteration));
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
            RepositoryRoot = RepoRoot, Version = PackageVersion, Skill = "git-visual-commits", Evals = [1], OutputRoot = temp.File("package"), Runner = "codex", AuthorizedProfile = "codex/gpt-6-luna/high", HumanRequest = "use Codex", ModelCatalogPath = catalog, SkillCreatorPath = PlaceholderSkillCreator(temp),
        }, ct);
        Assert.True(exitCode == 0, stderr);
        var eval = Directory.GetDirectories(temp.File("package/iteration-1"), "eval-*").Single();
        var home = Path.Combine(eval, "with_skill", "home");

        Assert.True(File.Exists(Path.Combine(home, "agentic-cli", $"Codebelt.Agentic.Cli.{PackageVersion}.nupkg")));
        Assert.False(Directory.Exists(Path.Combine(eval, "without_skill", "home", "agentic-cli")));
        Assert.False(File.Exists(Path.Combine(eval, "without_skill", "home", ".nuget", "NuGet", "NuGet.Config")));

        // The manifest names the build without a path of this machine, and a package with another identity never gets this far.
        var record = EvalPaths.ReadJsonNode(temp.File("package/iteration-1/manifest.json"))[AgenticCliEvidence.Key]!;
        Assert.Equal((true, PackageVersion, $"{PackageVersion}+local.{Packaging.ContributorPackage.Fingerprint(RepoRoot)}", "development", "checkout", "explicit"),
            (record["required"]!.GetValue<bool>(), Text(record["version"]), Text(record["build"]), Text(record["kind"]), Text(record["source"]), Text(record["selection"])));
        var stagedPackage = Path.Combine(home, "agentic-cli", $"Codebelt.Agentic.Cli.{PackageVersion}.nupkg");
        Assert.Equal(EvalPaths.FileSha256Hex(stagedPackage), Text(record["sha256"]));
        Assert.DoesNotContain(":\\\\", record.ToJsonString(), StringComparison.Ordinal);
        using var mislabelled = new AgenticCliPackage(null, stagedPackage, $"{PackageVersion}+local.000000000000", AgenticCliSource.Checkout);
        var mismatch = await Assert.ThrowsAsync<InvalidOperationException>(() => mislabelled.VerifyResolutionAsync(ct));
        Assert.Contains("no model session was started", mismatch.Message, StringComparison.Ordinal);

        // Test package resolution inside the isolated arm independently of any PATH shim.
        var platformHome = new Dictionary<string, string>
        {
            ["HOME"] = home, ["USERPROFILE"] = home, ["APPDATA"] = Path.Combine(home, "AppData", "Roaming"), ["DOTNET_CLI_HOME"] = home,
            ["NUGET_PACKAGES"] = temp.File("packages"), ["NUGET_HTTP_CACHE_PATH"] = temp.File("http-cache"), ["DOTNET_NOLOGO"] = "1", ["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1",
        };
        var run = await SkillScript.RunAsync("dotnet", ["dnx", "Codebelt.Agentic.Cli", "--yes", "--", "--version"], Path.Combine(eval, "with_skill", "repo"), platformHome, ct);
        Assert.True(run.ExitCode == 0, run.Stderr);
        // The fingerprint proves that the arm runs this checkout, whatever nuget.org publishes under any version.
        Assert.Equal($"{PackageVersion}+local.{Packaging.ContributorPackage.Fingerprint(RepoRoot)}", run.Stdout.Trim());
    }

    [Fact]
    public async Task RunAsync_ShouldNeverPrepareASkillThatRunsTheToolWithoutAnEstablishedPackage()
    {
        using var temp = new TempDirectory();
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var catalog = temp.File("catalog.json");
        await File.WriteAllTextAsync(catalog, FullCatalog, TestContext.Current.CancellationToken);
        var options = new EvalPreparationOptions
        {
            RepositoryRoot = RepoRoot, Skill = "git-visual-commits", Evals = [1], OutputRoot = temp.File("package"), Runner = "codex", AuthorizedProfile = "codex/gpt-6-luna/high", HumanRequest = "use Codex", ModelCatalogPath = catalog, SkillCreatorPath = PlaceholderSkillCreator(temp),
        };

        var exitCode = -1;
        var message = string.Empty;
        try
        {
            exitCode = await EvalPreparationCommand.RunAsync(options, stdout, stderr, TestContext.Current.CancellationToken);
        }
        catch (InvalidOperationException exception)
        {
            message = exception.Message;
        }

        Assert.NotEqual(0, exitCode);
        Assert.Contains("names no package", message + stderr, StringComparison.Ordinal);
        Assert.False(File.Exists(temp.File("package/iteration-1/manifest.json")));
    }

    [Fact]
    public async Task RunAsync_ShouldRecordADefinitionHashThatChangesWithWhatACaseAsksOrHowItIsGraded()
    {
        var ct = TestContext.Current.CancellationToken;
        using var temp = new TempDirectory();
        using var packages = new TempDirectory();
        var catalog = temp.File("catalog.json");
        await File.WriteAllTextAsync(catalog, FullCatalog, ct);
        var skill = Directory.CreateDirectory(temp.File("label")).FullName;
        await File.WriteAllTextAsync(Path.Combine(skill, "SKILL.md"), "---\nname: label\n---\nFormat a label.", ct);

        async Task<(string Definition, string Fixtures)> HashesAsync(string name, string prompt = "Label this", string expected = "A label", string assertion = "Is a label", string extra = "")
        {
            var definitions = temp.File($"{name}.json");
            await File.WriteAllTextAsync(definitions, $$"""{"evals":[{"id":1,"prompt":"{{prompt}}","expected_output":"{{expected}}","expectations":["{{assertion}}"]{{extra}}}]}""", ct);
            var (exitCode, _, stderr) = await PrepareAsync(new EvalPreparationOptions
            {
                RepositoryRoot = temp.Path, SkillDirectory = skill, Definitions = definitions, Skill = "label", OutputRoot = packages.File(name), Runner = "codex", AuthorizedProfile = "codex/gpt-6-luna/high", HumanRequest = "use Codex", ModelCatalogPath = catalog, SkillCreatorPath = PlaceholderSkillCreator(temp),
            }, ct);
            Assert.True(exitCode == 0, stderr);
            var recorded = EvalPaths.ReadJsonNode(Path.Combine(packages.File(name), "iteration-1", "manifest.json"))["evals"]![0]!;
            return (recorded["definition_hash"]!.GetValue<string>(), recorded["fixture_hash"]!.GetValue<string>());
        }

        var original = await HashesAsync("original");
        Assert.Equal(original, await HashesAsync("repeated"));
        var changed = new[]
        {
            await HashesAsync("prompt", prompt: "Label that"),
            await HashesAsync("expected", expected: "Another label"),
            await HashesAsync("assertion", assertion: "Is a short label"),
            await HashesAsync("deliverables", extra: ""","deliverables":["out/*.md"]"""),
        };

        // Each change is told apart from the original and from the others, and none of them is mistaken for a fixture change.
        Assert.Equal(changed.Length + 1, changed.Append(original).Select(hashes => hashes.Definition).Distinct().Count());
        Assert.All(changed, hashes => Assert.Equal(original.Fixtures, hashes.Fixtures));
    }

    [Fact]
    public async Task RunAsync_ShouldNotAskForAToolThatTheSkillDoesNotRun()
    {
        var ct = TestContext.Current.CancellationToken;
        using var temp = new TempDirectory();
        using var packages = new TempDirectory();
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var skill = Directory.CreateDirectory(temp.File("skills/label")).FullName;
        await File.WriteAllTextAsync(Path.Combine(skill, "SKILL.md"), "---\nname: label\n---\nFormat a label.\n", ct);
        var cases = temp.File("cases.json");
        await File.WriteAllTextAsync(cases, """
            {"evals":[
              {"id":1,"prompt":"Repair the staged project.","expected_output":"Repaired","expectations":["Repaired"],"files":["evals/files/app/README.md"]},
              {"id":2,"prompt":"Create a temporary Git repository with two commits.","expected_output":"Created","expectations":["Created"]}
            ]}
            """, ct);
        Directory.CreateDirectory(Path.Combine(skill, "evals", "files", "app"));
        await File.WriteAllTextAsync(Path.Combine(skill, "evals", "files", "app", "README.md"), "# App\n", ct);
        var catalog = temp.File("catalog.json");
        await File.WriteAllTextAsync(catalog, FullCatalog, ct);

        var exitCode = await EvalPreparationCommand.RunAsync(new EvalPreparationOptions
        {
            RepositoryRoot = temp.Path, SkillDirectory = skill, Definitions = cases, Iteration = 1,
            PackageFactory = (_, _, _, _) => throw new InvalidOperationException("The factory was asked."),
            Skill = "label", OutputRoot = packages.Path, Runner = "codex", AuthorizedProfile = "codex/gpt-6-luna/high", HumanRequest = "use Codex", ModelCatalogPath = catalog, SkillCreatorPath = PlaceholderSkillCreator(temp),
        }, stdout, stderr, ct);

        Assert.True(exitCode == 0, stderr.ToString());
        var manifest = EvalPaths.ReadJsonNode(packages.File("iteration-1/manifest.json")).AsObject();
        Assert.Equal("""{"required":false}""", manifest[AgenticCliEvidence.Key]!.ToJsonString());

        // The same conditional rules reach a staged project, an empty workspace and both arms; no case gets wording of its own.
        var environments = EvalManifestPaths.GetRunRecords(packages.File("iteration-1"), manifest)
            .Select(record => File.ReadAllText(Path.Combine(Path.GetDirectoryName(record.RunManifestPath)!, "prompt.md")))
            .Select(prompt => prompt[prompt.IndexOf("# Working environment", StringComparison.Ordinal)..prompt.IndexOf("\n# Task\n", StringComparison.Ordinal)]).ToList();
        Assert.Equal(4, environments.Count);
        var environment = Assert.Single(environments.Distinct());
        Assert.Contains("Never start a nested evaluation", environment, StringComparison.Ordinal);
        Assert.Contains("Never look for a project, evidence or configuration elsewhere on the machine", environment, StringComparison.Ordinal);
        Assert.Contains("Files staged in your working directory are the project", environment, StringComparison.Ordinal);
        Assert.Contains("is missing from them, report it", environment, StringComparison.Ordinal);
        Assert.Contains("that request is your permission", environment, StringComparison.Ordinal);
        Assert.Contains("An empty directory alone never permits you to create it", environment, StringComparison.Ordinal);
        // The claim that made workers refuse to create the repository that their task asked for.
        Assert.DoesNotContain("is a repository that was staged", environment, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PackAgenticCli_ShouldLeaveTheSharedCliBuildUnchangedWhenItPacksAnotherVersion()
    {
        using var package = await repoCli.ResolveAsync(RepoRoot, Path.Combine(RepoRoot, "skills", "git-visual-commits"), PackageVersion, TestContext.Current.CancellationToken);

        Assert.NotNull(package);
        Assert.Contains(repoCli.SharedBuildBeforePack, entry => entry.StartsWith(AgenticCli.BuildOutput, StringComparison.Ordinal));
        Assert.Equal(repoCli.SharedBuildBeforePack, repoCli.SharedBuildAfterPack);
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
                RepositoryRoot = RepoRoot, Skill = Skill, Evals = [1], OutputRoot = botRoot, Runner = "codex", AuthorizedProfile = "codex/gpt-6-luna/high", HumanRequest = "use Codex", ModelCatalogPath = catalog, SkillCreatorPath = PlaceholderSkillCreator(temp),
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
        var iteration = Path.Combine(temp.File("package"), "iteration-1");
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

        // Exercise the generated commands in order, with only the fixture transport and typed arguments.
        var commands = new Queue<string>(File.ReadLines(Path.Combine(iteration, "RUN-THIS.prompt.md"))
            .Where(line => line.StartsWith("dotnet ", StringComparison.Ordinal)));
        var cli = Path.Combine(iteration, "tools", "eval-runners", "cli", "eval-runner.dll");
        async Task RunStepAsync(params string[] args)
        {
            var rendered = string.Join(" ", args.Select(arg => arg == iteration || arg == "grading.json" ? $"\"{arg}\"" : arg));
            Assert.Equal($"dotnet \"{cli}\" {rendered}", commands.Dequeue());
            var result = await SkillScript.RunAsync(DotnetHost.Resolve(), [cli, .. args], iteration, null, ct);
            Assert.True(result.ExitCode == 0, result.Stderr + result.Stdout);
        }

        await RunStepAsync("fanout", "--iteration", iteration);
        Assert.True(File.Exists(Path.Combine(iteration, "execution-freeze.json")));
        await RunStepAsync("bridge", "--iteration", iteration, "--require-complete", "--require-parallel-dispatch");
        // The fixture runner has no model to grade with, so this package takes the human-supplied grading path.
        Assert.Equal($"dotnet \"{cli}\" grade --iteration \"{iteration}\"", commands.Dequeue());
        await RunStepAsync("grading", "skeleton");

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
        await RunStepAsync("grading", "validate", "--iteration", iteration, "--grading", "grading.json");
        await RunStepAsync("finalize", "--iteration", iteration);
        Assert.Empty(commands);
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
            "eval-runner.dll\" fanout --iteration", "eval-runner.dll\" bridge --iteration", "eval-runner.dll\" grading skeleton",
            "eval-runner.dll\" grading validate --iteration", "eval-runner.dll\" finalize --iteration",
            "execution-freeze.json", "grading.json", EvalSchemas.Grading, "assertion_index", "passed", "evidence",
            "report.html", "skill-creator-report.html", "benchmark.json", "benchmark.md",
        })
        {
            Assert.True(prompt.Contains(needle, StringComparison.Ordinal), $"{name} RUN-THIS.prompt.md must name '{needle}'.");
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
        foreach (var prompt in new[] { withPrompt, withoutPrompt })
        {
            Assert.Contains(Text(metadata["prompt"]), prompt, StringComparison.Ordinal);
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

    private async Task<(int ExitCode, string Stdout, string Stderr)> PrepareAsync(EvalPreparationOptions options, CancellationToken cancellationToken)
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var exitCode = await EvalPreparationCommand.RunAsync(options with { PackageFactory = repoCli.ResolveAsync }, stdout, stderr, cancellationToken);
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
