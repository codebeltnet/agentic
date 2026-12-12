using System.Text.Json.Nodes;
using Agentic.Evals;
using Agentic.Tooling.Tests.Skills;

namespace Agentic.Tooling.Tests.Evals;

/// <summary>
/// A prepared iteration around the model-free native <c>fixture</c> runner: three evals, two arms each, with eval 2 a
/// scripted same-session confirmation. The package ships only the prebuilt <c>cli/eval-runner.dll</c>, as a prepared
/// package does, and Phase 1 runs for real through runner-owned fan-out, so every arm is a separate
/// <c>dotnet cli/eval-runner.dll runner fixture execute</c> process.
/// </summary>
/// <summary>Shape of a <see cref="RunnerOwnedPackage"/>; hooks receive the eval id, configuration and the arm's home or run document.</summary>
internal sealed record RunnerOwnedPackageOptions(
    int EvalCount = 3,
    string[]? Configurations = null,
    int Concurrency = 3,
    bool WithConfirmationEval = true,
    Action<int, string, string>? ConfigureHome = null,
    Action<int, string, JsonObject>? ConfigureRun = null);

internal sealed class RunnerOwnedPackage : IDisposable
{
    public const string Runner = "fixture";
    public const string ConfirmationEval = "dotnet-strong-name-signing-confirmation";
    private static readonly string[] PairedConfigurations = ["with_skill", "without_skill"];

    private RunnerOwnedPackage(string root) => Root = root;

    public string Root { get; }

    public string Iteration => Path.Combine(Root, "iteration-1");

    public string Tools => Path.Combine(Iteration, "tools", "eval-runners");

    public string GradingPath => Path.Combine(Iteration, "grading.json");

    public JsonObject Manifest => EvalPaths.ReadJsonNode(Path.Combine(Iteration, "manifest.json")).AsObject();

    public IReadOnlyList<ManifestRunRecord> Records =>
        EvalManifestPaths.GetRunRecords(Iteration, Manifest).OrderBy(r => r.EvalId).ThenBy(r => r.Configuration, StringComparer.Ordinal).ToList();

    /// <summary>
    /// A package whose Phase 1 completed and froze. Each test gets its own: native terminal evidence records the exact
    /// observed working and home directories, so a frozen package cannot be relocated by copying it.
    /// </summary>
    public static async Task<RunnerOwnedPackage> CreateFrozenAsync(CancellationToken cancellationToken, RunnerOwnedPackageOptions? options = null)
    {
        var package = await CreateAsync(cancellationToken, options).ConfigureAwait(false);
        var (summary, exitCode) = await RunnerOwnedFanout.RunAsync(package.Iteration, cancellationToken).ConfigureAwait(false);
        if (exitCode != 0)
        {
            package.Dispose();
            throw new InvalidOperationException($"Fixture Phase 1 failed: {summary.ToJsonString()}");
        }

        return package;
    }
    /// <summary>An unexecuted package; the options' hooks may write fixture control files or change run contracts per arm.</summary>
    public static async Task<RunnerOwnedPackage> CreateAsync(CancellationToken cancellationToken, RunnerOwnedPackageOptions? options = null)
    {
        options ??= new RunnerOwnedPackageOptions();
        var configurations = options.Configurations ?? PairedConfigurations;
        var assembly = await BuiltSkillApp.GetAsync("tooling/eval-runners/eval-runner.cs").ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        var package = new RunnerOwnedPackage(NewRoot());
        var cli = Path.Combine(package.Tools, "cli");
        Directory.CreateDirectory(cli);
        File.Copy(assembly, Path.Combine(cli, "eval-runner.dll"));
        File.Copy(Path.ChangeExtension(assembly, ".runtimeconfig.json"), Path.Combine(cli, "eval-runner.runtimeconfig.json"));

        var interaction = new JsonObject
        {
            ["schema"] = EvalSchemas.Interaction,
            ["mode"] = "scripted",
            ["turns"] = new JsonArray(
                new JsonObject { ["role"] = "user", ["source"] = "prompt.md" },
                new JsonObject { ["role"] = "user", ["content"] = "Yes, proceed." }),
        };
        var evals = new JsonArray();
        for (var evalId = 1; evalId <= options.EvalCount; evalId++)
        {
            var confirmation = options.WithConfirmationEval && evalId == 2;
            var evalName = confirmation ? ConfirmationEval : $"integrity-eval-{evalId:D2}";
            var evalDirectory = Path.Combine(package.Iteration, evalName);
            var assertion = confirmation
                ? "the protected operation is absent before confirmation and occurs only after the same-session confirmation turn"
                : "the deterministic terminal response is captured";
            Directory.CreateDirectory(Path.Combine(evalDirectory, "results"));
            EvalPaths.WriteJsonFile(Path.Combine(evalDirectory, "eval-metadata.json"), new JsonObject
            {
                ["schema"] = EvalSchemas.Metadata,
                ["eval_id"] = evalId,
                ["eval_name"] = evalName,
                ["prompt"] = $"fixture prompt {evalId}",
                ["expected_output"] = "fixture output",
                ["assertions"] = new JsonArray(assertion),
            });
            var runs = new JsonObject();
            foreach (var configuration in configurations)
            {
                var runDirectory = Path.Combine(evalDirectory, configuration);
                WriteRun(runDirectory, evalId, evalName, configuration, confirmation ? interaction : null, options.ConfigureRun);
                File.WriteAllText(Path.Combine(runDirectory, "home", "execute-delay-ms"), "0", EvalPaths.Utf8NoBom);
                options.ConfigureHome?.Invoke(evalId, configuration, Path.Combine(runDirectory, "home"));
                EvalPaths.WriteJsonFile(Path.Combine(evalDirectory, "results", $"{configuration}.result.json"), new JsonObject
                {
                    ["schema"] = EvalSchemas.PortableResult,
                    ["eval_id"] = evalId,
                    ["eval_name"] = evalName,
                    ["configuration"] = configuration,
                    ["execution_status"] = "unrun",
                    ["grading"] = new JsonArray(new JsonObject { ["text"] = assertion, ["passed"] = null, ["evidence"] = string.Empty }),
                });
                runs[configuration] = new JsonObject
                {
                    ["mode"] = configuration,
                    ["run_manifest"] = $"{evalName}/{configuration}/run.json",
                    ["execution_result"] = $"{evalName}/results/{configuration}.execution-result.json",
                    ["result"] = $"{evalName}/results/{configuration}.result.json",
                };
            }

            evals.Add(new JsonObject
            {
                ["eval_id"] = evalId,
                ["eval_name"] = evalName,
                ["directory"] = evalName,
                ["metadata"] = $"{evalName}/eval-metadata.json",
                ["runs"] = runs,
            });
        }

        var integrity = EvalPaths.GetPackageTreeIntegrity(package.Tools);
        EvalPaths.WriteJsonFile(Path.Combine(package.Iteration, "manifest.json"), new JsonObject
        {
            ["schema"] = EvalSchemas.Package,
            ["skill_name"] = "test-skill",
            ["iteration"] = 1,
            ["configurations"] = new JsonArray(configurations.Select(c => (JsonNode?)c).ToArray()),
            ["execution_selection"] = new JsonObject { ["harness"] = "Deterministic runner-owned fixture", ["runner"] = Runner, ["model"] = "fixture-model" },
            ["execution_profile"] = "execution-profile.json",
            ["runner_tools"] = "tools/eval-runners",
            ["runner_tools_integrity"] = new JsonObject
            {
                ["schema"] = EvalSchemas.PackageTreeIntegrity,
                ["path"] = "tools/eval-runners",
                ["sha256"] = integrity.Sha256,
                ["file_count"] = integrity.FileCount,
            },
            ["execution_freeze"] = ExecutionFreeze.DefaultRelativePath,
            ["grading"] = "grading.json",
            ["evals"] = evals,
        });
        EvalPaths.WriteJsonFile(Path.Combine(package.Iteration, "execution-profile.json"), new JsonObject
        {
            ["schema"] = EvalSchemas.ExecutionProfile,
            ["runner"] = Runner,
            ["model"] = "fixture-model",
            ["reasoning_effort"] = null,
            ["configuration_profile"] = "isolated-default",
            ["tool_profile"] = "default",
            ["timeout_seconds"] = 60,
            ["concurrency"] = options.Concurrency,
        });
        return package;
    }

    public JsonObject ValidGrading()
    {
        var entries = new JsonArray();
        foreach (var record in Records)
        {
            var assertions = EvalPaths.ReadJsonNode(record.MetadataPath)["assertions"]!.AsArray();
            for (var index = 0; index < assertions.Count; index++)
            {
                entries.Add(new JsonObject
                {
                    ["eval_id"] = record.EvalId,
                    ["eval_name"] = record.EvalName,
                    ["configuration"] = record.Configuration,
                    ["assertion_index"] = index,
                    ["assertion"] = assertions[index]!.GetValue<string>(),
                    ["passed"] = true,
                    ["evidence"] = "deterministic grading-isolation fixture evidence",
                });
            }
        }

        return new JsonObject { ["schema"] = EvalSchemas.Grading, ["grading"] = entries };
    }

    public void WriteGrading(JsonNode document) => File.WriteAllText(GradingPath, document.ToJsonString(EvalPaths.PrettyJson), EvalPaths.Utf8NoBom);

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

    private static string NewRoot() => Path.Combine(Path.GetTempPath(), "agentic-eval-package-" + Guid.NewGuid().ToString("N")[..12]);

    private static void WriteRun(string runDirectory, int evalId, string evalName, string configuration, JsonObject? interaction, Action<int, string, JsonObject>? configureRun)
    {
        Directory.CreateDirectory(Path.Combine(runDirectory, "repo"));
        Directory.CreateDirectory(Path.Combine(runDirectory, "home"));
        File.WriteAllText(Path.Combine(runDirectory, "prompt.md"), $"deterministic fixture prompt for {evalName}/{configuration}\n", EvalPaths.Utf8NoBom);
        var withSkill = configuration == "with_skill";
        if (withSkill)
        {
            var skill = Path.Combine(runDirectory, "skill", "test-skill");
            Directory.CreateDirectory(skill);
            File.WriteAllText(Path.Combine(skill, "SKILL.md"), "# deterministic fixture skill\n", EvalPaths.Utf8NoBom);
        }

        var run = new JsonObject
        {
            ["schema"] = EvalSchemas.Run,
            ["evalId"] = evalId,
            ["evalName"] = evalName,
            ["candidateSkillName"] = "test-skill",
            ["skillName"] = withSkill ? "test-skill" : null,
            ["iteration"] = 1,
            ["mode"] = configuration,
            ["promptFile"] = "prompt.md",
            ["workingDirectory"] = "repo",
            ["homeDirectory"] = "home",
            ["skillDirectory"] = withSkill ? "skill/test-skill" : null,
            ["freshContextRequired"] = true,
            ["filesystemIsolationRequired"] = true,
            ["isolatedHomeRequired"] = true,
            ["gitWorkspace"] = false,
            ["inputFiles"] = new JsonArray(),
            ["fixtureHash"] = new string('a', 64),
            ["skillHash"] = withSkill ? new string('b', 64) : null,
            ["contract"] = new JsonObject
            {
                ["sandboxRoot"] = ".",
                ["workingDirectory"] = "repo",
                ["homeDirectory"] = "home",
                ["mustNotReadOutsideSandbox"] = true,
                ["mustNotExposeGlobalSkillsOrConfig"] = true,
            },
        };
        if (interaction is not null)
        {
            var interactionPath = Path.Combine(runDirectory, "interaction.json");
            EvalPaths.WriteJsonFile(interactionPath, interaction);
            run["interactionFile"] = "interaction.json";
            run["interactionHash"] = EvalPaths.FileSha256Hex(interactionPath);
        }

        configureRun?.Invoke(evalId, configuration, run);
        EvalPaths.WriteJsonFile(Path.Combine(runDirectory, "run.json"), run);
    }
}
