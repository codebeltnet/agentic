using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Agentic.Evals;
using Agentic.Tooling.Execution;

namespace Agentic.Tooling.Evals;

internal sealed class EvalPreparationOptions
{
    public required string RepositoryRoot { get; init; }
    public string? WorkingDirectory { get; init; }
    public string? Skill { get; init; }
    public IReadOnlyList<int> Evals { get; init; } = [];
    public int? Iteration { get; init; }
    public bool Changed { get; init; }
    public string? BaseRef { get; init; }
    public string? OutputRoot { get; init; }
    public int MaxInlineBytes { get; init; } = 120000;
    public string SkillExposure { get; init; } = "entrypoint";
    public bool Force { get; init; }
    public string? Runner { get; init; }
    public string? Model { get; init; }
    public bool CodebeltReference { get; init; }
    public string? ModelCatalogPath { get; init; }
    public string? ReasoningEffort { get; init; }
    public string ConfigurationProfile { get; init; } = "isolated-default";
    public string ToolProfile { get; init; } = "default";
    public int TimeoutSeconds { get; init; } = 900;
    public int Concurrency { get; init; } = 16;
    public bool ConcurrencyExplicit { get; init; }
    public string? CollectResults { get; init; }

    /// <summary>The Anthropic skill-creator directory to package; when unset, SKILL_CREATOR_PATH and the local installs.</summary>
    public string? SkillCreatorPath { get; init; }
}

internal sealed record ExecutionSelection(string Runner, string Model, string Harness, string Preset, string? DefaultReasoningEffort);

internal sealed record EffectiveConcurrency(int Value, string Source, bool Explicit);

/// <summary>
/// Prepares portable with-skill and baseline evaluation packages and collects externally produced results
/// (ports <c>scripts/prepare-skill-evals.ps1</c>). Never executes prompts, spawns agents, or calls models.
/// </summary>
internal static partial class EvalPreparationCommand
{
    private const int MaxFixtureInlineBytes = 32768;
    private const string ReportToolRelativePath = "tools/generate-eval-report.ps1";
    private const string SkillCreatorToolRelativePath = "tools/skill-creator";
    private const string EvalRunnerToolRelativePath = "tools/eval-runners";
    private const string EvalRunnerCliDirectory = "cli";
    private static readonly TimeSpan EvalRunnerBuildTimeout = TimeSpan.FromMinutes(5);

    private const string EvalRunnerRuntimeConfig = """
        {
          "runtimeOptions": {
            "tfm": "net10.0",
            "rollForward": "Major",
            "framework": {
              "name": "Microsoft.NETCore.App",
              "version": "10.0.0"
            }
          }
        }

        """;

    internal static readonly string[] SkillCreatorEvalFiles =
    [
        "LICENSE.txt",
        "agents/grader.md",
        "agents/comparator.md",
        "agents/analyzer.md",
        "references/schemas.md",
        "scripts/aggregate_benchmark.py",
        "eval-viewer/generate_review.py",
        "eval-viewer/viewer.html",
    ];

    private static readonly HashSet<string> ForbiddenFixtureSegments = new(StringComparer.OrdinalIgnoreCase)
        { "bin", "obj", ".vs", ".bot", "__pycache__", "BenchmarkDotNet.Artifacts", "TestResults" };

    private const string ResponseContract = """
        # Response contract

        Respond in a single message.

        - Do the work in that message. If the task produces or changes files, write them to disk when the environment allows it. Unless the task or the operating instructions ask for a specific delivery, such as returning only a link or path to a file, also include every file path with its final content in fenced code blocks. When they do ask for one, follow that delivery and do not copy file contents into the reply.
        - If you would normally pause and ask before acting, say what you would ask and why, then stop there. That pause is a valid response.
        - State any assumption you had to make instead of waiting for an answer.
        """;

    private const string WithSkillPreamble = """
        # Operating instructions

        The instructions below are a skill: reusable operating instructions that a capable agent loads before doing this kind of work. Follow them for the task in this message. They are reproduced here in full, so you do not need to load anything else.
        """;

    private const string WithoutSkillPreamble = """
        # Operating instructions

        You have no special instructions for this task beyond your normal capabilities. Solve the task in this message the way you normally would.
        """;

    private const string WorkingEnvironmentSection = """
        # Working environment

        Your working directory is a repository that was staged for this task. Treat it as the project root. The files under it are real, complete, and the only source of truth. Read and edit those files directly.

        Do not look for the project anywhere else on the machine, and do not reconstruct it from the text of this prompt. This is a disposable copy prepared for a single run. Your home and configuration directories are isolated to this run as well, so anything you install, configure, or discover stays local to it. Work only inside your run package; nothing outside it is part of this task.
        """;

    public static async Task<int> RunAsync(
        EvalPreparationOptions options,
        TextWriter stdout,
        TextWriter stderr,
        CancellationToken cancellationToken)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(options.CollectResults))
            {
                return await CollectAsync(options, stdout, cancellationToken).ConfigureAwait(false);
            }

            if (options.Changed)
            {
                await PrepareChangedAsync(options, stdout, cancellationToken).ConfigureAwait(false);
                return 0;
            }

            if (string.IsNullOrWhiteSpace(options.Skill))
            {
                throw new InvalidOperationException("Specify --skill <name>, --changed, or --collect-results <dir>.");
            }

            await PrepareSkillAsync(options, options.Skill, stdout, cancellationToken).ConfigureAwait(false);
            return 0;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            await stderr.WriteLineAsync(ex.Message).ConfigureAwait(false);
            return 1;
        }
    }

    internal static (string? Scenario, List<(string EvalPath, string RepoRelative)> Files) ResolveFixtureLayout(IReadOnlyList<string> fixturePaths)
    {
        var normalized = fixturePaths
            .Select(p => p.Trim().Replace('\\', '/'))
            .Where(p => p.Length > 0)
            .ToList();
        var underFiles = new List<string>(normalized.Count);
        foreach (var path in normalized)
        {
            if (!path.StartsWith("evals/files/", StringComparison.Ordinal) || path.Length <= "evals/files/".Length)
            {
                throw new InvalidOperationException($"Fixture '{path}' must live under evals/files/.");
            }

            underFiles.Add(path["evals/files/".Length..]);
        }

        var firstSegments = underFiles.Select(p => p.Split('/')[0]).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        string? scenario = null;
        if (firstSegments.Count == 1)
        {
            var candidate = firstSegments[0];
            if (underFiles.Any(p => p.StartsWith(candidate + "/", StringComparison.OrdinalIgnoreCase)))
            {
                scenario = candidate;
            }
        }

        var map = new List<(string EvalPath, string RepoRelative)>(normalized.Count);
        for (var i = 0; i < normalized.Count; i++)
        {
            var evalRel = underFiles[i];
            var repoRel = scenario is not null && evalRel.StartsWith(scenario + "/", StringComparison.OrdinalIgnoreCase)
                ? evalRel[(scenario.Length + 1)..]
                : evalRel;
            if (string.IsNullOrWhiteSpace(repoRel))
            {
                throw new InvalidOperationException($"Fixture '{normalized[i]}' resolves to an empty repository path.");
            }

            map.Add((normalized[i], repoRel));
        }

        return (scenario, map);
    }

    internal static void AssertRepoRelativeIsSafe(string repoRelative)
    {
        var segments = repoRelative.Split('/');
        if (segments.Contains("..", StringComparer.Ordinal))
        {
            throw new InvalidOperationException($"Fixture path '{repoRelative}' escapes the repository root.");
        }

        foreach (var segment in segments)
        {
            if (ForbiddenFixtureSegments.Contains(segment))
            {
                throw new InvalidOperationException(
                    $"Fixture path '{repoRelative}' includes generated build state ('{segment}'); eval fixtures must not carry {string.Join(", ", ForbiddenFixtureSegments)}.");
            }
        }
    }

    internal static async Task AssertWorkspaceLocationAsync(string repoRoot, string workspaceRoot, CancellationToken cancellationToken)
    {
        if (!EvalPaths.IsPathInside(repoRoot, workspaceRoot))
        {
            return;
        }

        var botRoot = Path.Combine(repoRoot, ".bot");
        if (!EvalPaths.IsPathInside(botRoot, workspaceRoot))
        {
            throw new InvalidOperationException(
                $"Eval packages inside this repository must live under .bot/. '{workspaceRoot}' does not, so it would become part of the working tree. Use .bot/<skill>-workspace or a path outside the repository.");
        }

        var outcome = await ChildProcess.RunAsync(
            new ChildProcessRequest("git", ["-C", repoRoot, "check-ignore", "-q", "--", workspaceRoot], repoRoot, Timeout: TimeSpan.FromSeconds(15)),
            static (_, _) => { },
            onStarted: null,
            cancellationToken).ConfigureAwait(false);
        if (outcome.ExitCode == 1)
        {
            throw new InvalidOperationException(
                $"'{workspaceRoot}' is inside the repository but git does not ignore it. Restore the .bot/ ignore rule before writing eval packages there.");
        }
    }

    internal static string BuildRunnerPrompt(
        string iterationDirectory,
        int iterationNumber,
        IReadOnlyList<JsonObject> manifestEvals,
        ExecutionSelection selection,
        int requestedConcurrency,
        int perArmTimeoutSeconds = 900,
        int runnerGraceSeconds = 30)
    {
        var profilePath = Path.Combine(iterationDirectory, "execution-profile.json");
        var runnerOwnedFanoutPath = Path.Combine(iterationDirectory, EvalRunnerToolRelativePath.Replace('/', Path.DirectorySeparatorChar), "invoke-runner-owned-arms.ps1");
        var manifestBridgePath = Path.Combine(iterationDirectory, EvalRunnerToolRelativePath.Replace('/', Path.DirectorySeparatorChar), "bridge-manifest-results.ps1");
        var gradingValidatorPath = Path.Combine(iterationDirectory, EvalRunnerToolRelativePath.Replace('/', Path.DirectorySeparatorChar), "validate-eval-grading.ps1");
        var finalizerPath = Path.Combine(iterationDirectory, EvalRunnerToolRelativePath.Replace('/', Path.DirectorySeparatorChar), "finalize-eval-package.ps1");

        var maxScriptedUserTurns = ComputeMaxScriptedUserTurns(iterationDirectory, manifestEvals);
        var armCount = Math.Max(1, manifestEvals.Count * 2);
        var effectiveConcurrency = Math.Max(1, requestedConcurrency);
        var executionBatches = Math.Max(1, (int)Math.Ceiling(armCount / (double)effectiveConcurrency));
        var preflightTimeoutSeconds = EvalSchemas.PreflightTimeoutSeconds;
        var serialPreflightAllowanceSeconds = armCount * preflightTimeoutSeconds;
        var hasPrerequisites = manifestEvals.Any(e => e["has_prerequisites"]?.GetValue<bool>() == true);
        var startupAllowance = EvalSchemas.GetExecutionOverheadAllowanceSeconds(selection.Runner, hasPrerequisites);
        var startupDetail = selection.Runner.ToLowerInvariant() switch
        {
            "codex" => $" + {startupAllowance} seconds Codex preflight/discovery/startup",
            "claude" => $" + {startupAllowance} seconds Claude Code preflight/projection/session purge",
            "opencode" => startupAllowance > 0 ? $" + {startupAllowance} seconds OpenCode preflight and projection readiness" : string.Empty,
            _ => string.Empty,
        };
        var clampedGrace = Math.Max(0, runnerGraceSeconds);
        var longestChildAllowanceSeconds = (Math.Max(1, maxScriptedUserTurns) * Math.Max(1, perArmTimeoutSeconds)) + startupAllowance + clampedGrace;
        var executionAllowanceSeconds = executionBatches * longestChildAllowanceSeconds;
        var orchestrationGraceSeconds = Math.Max(1, runnerGraceSeconds);
        var phaseOneAllowanceSeconds = serialPreflightAllowanceSeconds + executionAllowanceSeconds + orchestrationGraceSeconds;

        var sb = new StringBuilder();
        sb.AppendLine("# Execute, grade, and report this evaluation package");
        sb.AppendLine();
        sb.AppendLine("START NOW. You are the external Eval Orchestrator for this user-directed handoff. Do not execute an eval prompt in your own context. The repository preparation and validation flow remain model-free.");
        sb.AppendLine();
        sb.AppendLine($"Package: {iterationDirectory}");
        sb.AppendLine($"Profile: {profilePath}");
        sb.AppendLine($"Selected runner: {selection.Runner}");
        sb.AppendLine($"Selected model: {selection.Model}");
        sb.AppendLine("Use PowerShell 7 for the commands below. If the current PowerShell 7 session cannot resolve `pwsh` on PATH, invoke its executable by using `& ([Environment]::ProcessPath)` in place of `pwsh`.");
        sb.AppendLine();
        sb.AppendLine("## Phase 1 — blind execution");
        sb.AppendLine();
        sb.AppendLine(string.Format(
            CultureInfo.InvariantCulture,
            "Phase 1 is one long-running foreground command. Set the caller shell/tool timeout to at least the package-computed Phase 1 allowance of {0} seconds ({1} arm(s) × {2}-second fixed model-free runner preflight timeout = {3}-second serial preflight allowance + {4}-second execution allowance across {5} batch(es) at concurrency {6}; each child allows {7} scripted user turn(s) × profile.timeout_seconds {8}{11} + {9} seconds runner grace; + {10} seconds orchestration grace), not a default short timeout. For OpenCode, pass this allowance to the shell tool's explicit timeout setting before invoking the command.",
            phaseOneAllowanceSeconds, armCount, preflightTimeoutSeconds, serialPreflightAllowanceSeconds,
            executionAllowanceSeconds, executionBatches, effectiveConcurrency, maxScriptedUserTurns,
            perArmTimeoutSeconds, clampedGrace, orchestrationGraceSeconds, startupDetail));
        sb.AppendLine("A caller-side shell timeout is not permission to invoke Phase 1 again. `invoke-runner-owned-arms.ps1` must be started exactly once for this iteration. If execution is interrupted and no valid `execution-freeze.json` exists, the package is incomplete and requires a fresh iteration.");
        sb.AppendLine();
        sb.AppendLine("Read the selected runner descriptor and its `delegation.dispatch_owner`. For runner-owned behavioral transport, invoke:");
        sb.AppendLine($"pwsh -NoProfile -NonInteractive -File \"{runnerOwnedFanoutPath}\" -IterationDirectory \"{iterationDirectory}\"");
        sb.AppendLine("It performs every preflight before any execute process, preserves exact manifest paths, owns concurrency/backpressure, timeout/watchdog handling, terminal registration, orchestration evidence, and immutable `execution-freeze.json` before Phase 2. Consume its terminal JSON summary. If Phase 1 reports incompatible or fails, stop: the evaluation is incomplete and must fail closed. The evaluation is incomplete and a fresh package/code fix is required. Never patch package-local runner code, delete orchestration state, delete execution results, delete or replace `execution-freeze.json`, rerun Phase 1, or manually broaden a capability check. Do not create outer workers, execute an arm yourself, write orchestration state, or edit raw result/evidence files. If dispatch ownership is orchestrator-owned, use only the descriptor-declared native worker transport, the exact manifest paths, and then run the shared freeze boundary; do not synthesize or repair transport evidence. Only persisted runner-produced evidence at the manifest-declared paths may proceed.");
        sb.AppendLine("Workers receive only their isolated run directory. Keep the paired arm, metadata, expected output, assertions, grading, reports, and orchestration files out of Phase 1. Preserve runner-owned terminal results and all referenced raw transcript/event artifacts exactly as written.");
        sb.AppendLine();
        sb.AppendLine("## Phase 2 — grading and finalization");
        sb.AppendLine();
        sb.AppendLine("Only after Phase 1 returns a successful terminal JSON summary, invoke the deterministic manifest bridge to validate the freeze and populate the canonical result paths before grading:");
        sb.AppendLine($"pwsh -NoProfile -NonInteractive -File \"{manifestBridgePath}\" -IterationDirectory \"{iterationDirectory}\" -RequireComplete -RequireParallelDispatch");
        sb.AppendLine("Only if that bridge succeeds, reveal the grading key in `eval-metadata.json` to the Grader. The Grader may author exactly one package-root `grading.json` with schema `codebeltnet/agentic/eval-grading/1`; each entry contains only `eval_id`, `eval_name`, `configuration`, `assertion_index`, `assertion`, `passed`, and `evidence`. It must not edit raw execution results, canonical non-grading fields, hashes, paths, telemetry, or orchestration state.");
        sb.AppendLine("To display the authoritative top-level grading skeleton, run:");
        sb.AppendLine($"pwsh -NoProfile -NonInteractive -File \"{gradingValidatorPath}\" -ShowSkeleton");
        sb.AppendLine("Write `grading.json`, then validate it before finalization:");
        sb.AppendLine($"pwsh -NoProfile -NonInteractive -File \"{gradingValidatorPath}\" -IterationDirectory \"{iterationDirectory}\" -GradingPath \"grading.json\"");
        sb.AppendLine("Grading validation is retryable; finalization is not. If validation fails, correct `grading.json` and rerun the validation command as many times as required. Do not invoke the application helper separately; the finalizer invokes `apply-eval-grading.ps1` deterministically after revalidating grading. Invoke finalization exactly once, and only after grading validation succeeds:");
        sb.AppendLine($"pwsh -NoProfile -NonInteractive -File \"{finalizerPath}\" -IterationDirectory \"{iterationDirectory}\"");
        sb.AppendLine("The finalizer revalidates the manifest, profile, terminal orchestration/concurrency evidence, immutable freeze, raw artifacts, bridge, canonical results, and grading; it then generates and verifies all required reports. Return only its machine-readable JSON summary and artifact paths. A non-zero exit, missing artifact, integrity error, or report error means the evaluation is incomplete. Never repair, re-freeze, re-bridge a changed raw result, or report prose success.");
        sb.AppendLine();
        sb.AppendLine("The four required package-root artifacts are `report.html`, `skill-creator-report.html`, `benchmark.json`, and `benchmark.md`. Same-session scripted evals, when present in a run, are handled by the selected runner only if its descriptor/preflight proves `scripted_multi_turn_same_session`; otherwise preflight fails before execution. The paired configurations receive identical scripted user turns.");
        sb.AppendLine();
        sb.AppendLine($"This package contains {manifestEvals.Count} eval case(s), each with paired `with_skill` and `without_skill` runs. The human reviewer remains the final evaluator.");
        return sb.ToString();
    }

    internal static IReadOnlyList<string> CopySkillTree(string skillDirectory, string destinationSkillRoot)
    {
        Directory.CreateDirectory(destinationSkillRoot);
        var files = EnumerateSkillFiles(skillDirectory);
        foreach (var relative in files)
        {
            var source = Path.Combine(skillDirectory, relative.Replace('/', Path.DirectorySeparatorChar));
            var destination = Path.Combine(destinationSkillRoot, relative.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(source, destination, overwrite: true);
        }

        return files;
    }

    private static async Task PrepareChangedAsync(EvalPreparationOptions options, TextWriter stdout, CancellationToken cancellationToken)
    {
        var repoRoot = Path.GetFullPath(options.RepositoryRoot);
        var baseRef = await ResolveBaseRefAsync(repoRoot, options.BaseRef, cancellationToken).ConfigureAwait(false);
        var changedSkills = await GetChangedSkillNamesAsync(repoRoot, baseRef, cancellationToken).ConfigureAwait(false);

        var scope = string.IsNullOrWhiteSpace(baseRef) ? "the working tree" : $"{baseRef}...HEAD plus the working tree";
        await stdout.WriteLineAsync($"Changed repo-managed skills in {scope}").ConfigureAwait(false);

        if (changedSkills.Count == 0)
        {
            await stdout.WriteLineAsync("  none").ConfigureAwait(false);
            await stdout.WriteLineAsync().ConfigureAwait(false);
            await stdout.WriteLineAsync("No skill changed, so there is nothing to evaluate. The eval gate is satisfied.").ConfigureAwait(false);
            return;
        }

        foreach (var skill in changedSkills)
        {
            await stdout.WriteLineAsync($"  {skill}").ConfigureAwait(false);
        }

        await stdout.WriteLineAsync().ConfigureAwait(false);

        foreach (var skill in changedSkills)
        {
            await PrepareSkillAsync(options, skill, stdout, cancellationToken).ConfigureAwait(false);
            await stdout.WriteLineAsync().ConfigureAwait(false);
        }

        await stdout.WriteLineAsync($"Prepared eval packages for {changedSkills.Count} changed skill(s). Hand these prompts to the user; do not run them.").ConfigureAwait(false);
    }

    private static async Task PrepareSkillAsync(EvalPreparationOptions options, string skill, TextWriter stdout, CancellationToken cancellationToken)
    {
        var repoRoot = Path.GetFullPath(options.RepositoryRoot);
        var skillDirectory = Path.Combine(repoRoot, "skills", skill);
        if (!Directory.Exists(skillDirectory))
        {
            throw new InvalidOperationException($"Unknown repo-managed skill '{skill}'. Expected skills/{skill}/ under {repoRoot}.");
        }

        var skillMarkdownPath = Path.Combine(skillDirectory, "SKILL.md");
        if (!File.Exists(skillMarkdownPath))
        {
            throw new InvalidOperationException($"Missing skills/{skill}/SKILL.md.");
        }

        var evalsPath = Path.Combine(skillDirectory, "evals", "evals.json");
        if (!File.Exists(evalsPath))
        {
            throw new InvalidOperationException($"Missing skills/{skill}/evals/evals.json.");
        }

        var evalsDoc = EvalPaths.ReadJsonNode(evalsPath).AsObject();
        var allEvals = (evalsDoc["evals"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        List<JsonObject> selectedEvals;
        if (options.Evals.Count > 0)
        {
            var requestedSet = new HashSet<int>(options.Evals);
            var existingIds = new HashSet<int>(allEvals.Select(e => EvalPaths.ReadInt(e["id"])));
            var missing = options.Evals.Where(id => !existingIds.Contains(id)).ToList();
            if (missing.Count > 0)
            {
                throw new InvalidOperationException($"Unknown eval id(s) for '{skill}': {string.Join(", ", missing)}.");
            }

            selectedEvals = allEvals.Where(e => requestedSet.Contains(EvalPaths.ReadInt(e["id"]))).ToList();
        }
        else
        {
            selectedEvals = allEvals;
        }

        if (selectedEvals.Count == 0)
        {
            throw new InvalidOperationException($"No evals selected for '{skill}'.");
        }

        foreach (var evalEntry in selectedEvals)
        {
            if (evalEntry["prerequisites"] is JsonObject reqs)
            {
                try
                {
                    EvalReadiness.AssertDeclarations(reqs.ToJsonString(EvalPaths.CompactJson));
                }
                catch (Exception ex)
                {
                    throw new InvalidOperationException($"Eval {evalEntry["id"]} cannot be prepared. {ex.Message}", ex);
                }
            }
        }

        var selection = await ResolveExecutionSelectionAsync(options, repoRoot, cancellationToken).ConfigureAwait(false);
        var effectiveConcurrency = ResolveEffectiveConcurrency(selection.Runner, options.Concurrency, options.ConcurrencyExplicit);

        var cwd = string.IsNullOrWhiteSpace(options.WorkingDirectory) ? Environment.CurrentDirectory : options.WorkingDirectory;
        var workspaceRoot = string.IsNullOrWhiteSpace(options.OutputRoot)
            ? Path.Combine(repoRoot, ".bot", $"{skill}-workspace")
            : Path.GetFullPath(options.OutputRoot, cwd);
        await AssertWorkspaceLocationAsync(repoRoot, workspaceRoot, cancellationToken).ConfigureAwait(false);
        Directory.CreateDirectory(workspaceRoot);

        int iterationNumber;
        if (options.Iteration.HasValue)
        {
            iterationNumber = options.Iteration.Value;
        }
        else
        {
            var existing = Directory.EnumerateDirectories(workspaceRoot, "iteration-*")
                .Select(Path.GetFileName)
                .Select(name => name is not null && IterationNamePattern().Match(name) is { Success: true } m
                    ? int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture)
                    : 0)
                .Where(n => n > 0)
                .ToList();
            iterationNumber = existing.Count == 0 ? 1 : existing.Max() + 1;
        }

        if (iterationNumber < 1)
        {
            throw new InvalidOperationException($"Iteration must be 1 or greater; got {iterationNumber}.");
        }

        var iterationDirectory = Path.Combine(workspaceRoot, $"iteration-{iterationNumber}");
        if (Directory.Exists(iterationDirectory))
        {
            if (!options.Force)
            {
                throw new InvalidOperationException($"'{iterationDirectory}' already exists. Pass -Force to replace it, or -Iteration <n> to write a new one.");
            }

            Directory.Delete(iterationDirectory, recursive: true);
        }

        Directory.CreateDirectory(iterationDirectory);
        CopyReportTool(repoRoot, iterationDirectory);
        var skillCreatorSource = ResolveSkillCreatorSourcePath(repoRoot, options.SkillCreatorPath);
        CopySkillCreatorEvalTools(iterationDirectory, skillCreatorSource);
        var copiedRunnerTools = CopyEvalRunnerTools(repoRoot, iterationDirectory);
        await StageEvalRunnerAssemblyAsync(repoRoot, copiedRunnerTools, cancellationToken).ConfigureAwait(false);
        var runnerToolsIntegrity = EvalPaths.GetPackageTreeIntegrity(copiedRunnerTools);
        var runnerToolsIntegrityJson = new JsonObject
        {
            ["schema"] = EvalSchemas.PackageTreeIntegrity,
            ["path"] = EvalRunnerToolRelativePath,
            ["sha256"] = runnerToolsIntegrity.Sha256,
            ["file_count"] = runnerToolsIntegrity.FileCount,
        };

        var profile = new JsonObject
        {
            ["schema"] = EvalSchemas.ExecutionProfile,
            ["runner"] = selection.Runner,
            ["model"] = selection.Model,
            ["reasoning_effort"] = !string.IsNullOrWhiteSpace(options.ReasoningEffort)
                ? options.ReasoningEffort
                : !string.IsNullOrWhiteSpace(selection.DefaultReasoningEffort)
                    ? selection.DefaultReasoningEffort
                    : null,
            ["configuration_profile"] = options.ConfigurationProfile,
            ["tool_profile"] = options.ToolProfile,
            ["timeout_seconds"] = options.TimeoutSeconds,
            ["concurrency"] = effectiveConcurrency.Value,
        };
        EvalPaths.WriteJsonFile(Path.Combine(iterationDirectory, "execution-profile.json"), profile);

        var skillText = File.ReadAllText(skillMarkdownPath, EvalPaths.Utf8NoBom);
        var bodyMatch = FrontmatterBodyPattern().Match(skillText);
        var skillBody = bodyMatch.Success ? bodyMatch.Groups["body"].Value : skillText;
        var candidateSkillName = GetCandidateSkillName(skillDirectory, skill, skillText);

        var inlineBudget = string.Equals(options.SkillExposure, "full-inline", StringComparison.OrdinalIgnoreCase) ? options.MaxInlineBytes : 0;
        var inventory = GetSkillFileInventory(skillDirectory, skillBody, inlineBudget);
        var skillHash = GetCandidateSkillHash(skillDirectory);

        var generatedUtc = EvalPaths.FormatUtcTimestamp(DateTime.UtcNow);
        var manifestEvals = new List<JsonObject>();

        foreach (var evalEntry in selectedEvals)
        {
            var evalId = EvalPaths.ReadInt(evalEntry["id"]);
            var evalName = GetEvalName(evalEntry);
            var evalDirectory = Path.Combine(iterationDirectory, evalName);
            Directory.CreateDirectory(evalDirectory);

            var wantsGit = evalEntry["workspace"] is JsonObject ws && ws["git"]?.GetValue<bool>() == true;
            var requirements = evalEntry["prerequisites"] as JsonObject;
            var dependencySkills = requirements?["skills"] as JsonArray;
            var candidateRoot = dependencySkills is { Count: > 0 } ? $"dependencies/{skill}" : $"skill/{skill}";
            JsonObject? stagedPrerequisites = null;

            var fixturePaths = (evalEntry["files"] as JsonArray ?? [])
                .Select(n => n?.GetValue<string>() ?? string.Empty)
                .Where(s => s.Length > 0)
                .ToList();

            var fixtures = new List<PreparedFixture>();
            List<(string EvalPath, string RepoRelative)>? layoutFiles = null;
            if (fixturePaths.Count > 0)
            {
                var layout = ResolveFixtureLayout(fixturePaths);
                layoutFiles = layout.Files;
                foreach (var (evalPath, repoRel) in layoutFiles)
                {
                    var sourcePath = Path.Combine(skillDirectory, evalPath.Replace('/', Path.DirectorySeparatorChar));
                    if (!File.Exists(sourcePath))
                    {
                        throw new InvalidOperationException($"Missing fixture 'skills/{skill}/{evalPath}' referenced by eval {evalId}.");
                    }

                    var bytes = new FileInfo(sourcePath).Length;
                    var isBinary = EvalPaths.IsBinaryFile(sourcePath);
                    var skipReason = isBinary
                        ? "not text"
                        : bytes > MaxFixtureInlineBytes
                            ? $"over the {MaxFixtureInlineBytes}-byte inline cap"
                            : null;
                    fixtures.Add(new PreparedFixture(
                        evalPath,
                        repoRel,
                        bytes,
                        skipReason is null,
                        skipReason,
                        GetFenceLanguage(sourcePath),
                        skipReason is null ? File.ReadAllText(sourcePath, EvalPaths.Utf8NoBom) : string.Empty));
                }
            }

            var repoFiles = fixtures.Select(f => f.RepoRelative).OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList();

            foreach (var configuration in new[] { "with_skill", "without_skill" })
            {
                var runDir = Path.Combine(evalDirectory, configuration);
                Directory.CreateDirectory(runDir);
                var repoDir = Path.Combine(runDir, "repo");
                if (layoutFiles is not null)
                {
                    CopyFixtureRepo(skillDirectory, layoutFiles, repoDir, evalId);
                }
                else
                {
                    Directory.CreateDirectory(repoDir);
                }

                if (wantsGit)
                {
                    await InitializeGitWorkspaceAsync(repoDir, cancellationToken).ConfigureAwait(false);
                }

                var homeDir = Path.Combine(runDir, "home");
                Directory.CreateDirectory(homeDir);
                EvalPaths.WriteUtf8Lf(
                    Path.Combine(homeDir, "README.txt"),
                    "This is an isolated, deliberately empty home directory for one eval run. A harness sets HOME - and the platform-equivalent profile and config roots - here so the worker cannot see the machine's global agent configuration, skills, plugins, MCP servers, or memories.\n");

                if (configuration == "with_skill")
                {
                    stagedPrerequisites = await EvalPrerequisites.InitializeAsync(requirements, runDir, skill, repoRoot, cancellationToken).ConfigureAwait(false);
                }
                else if (stagedPrerequisites is not null)
                {
                    var firstArm = Path.Combine(evalDirectory, "with_skill");
                    var repoPrereqPath = stagedPrerequisites["repository"]?["path"]?.GetValue<string>() ?? string.Empty;
                    foreach (var relative in new[] { "dependencies", "home/tools", "home/restore-probe", repoPrereqPath })
                    {
                        if (string.IsNullOrWhiteSpace(relative)) continue;
                        var source = Path.Combine(firstArm, relative.Replace('/', Path.DirectorySeparatorChar));
                        if (Directory.Exists(source))
                        {
                            EvalPaths.CopyDirectory(source, Path.Combine(runDir, relative.Replace('/', Path.DirectorySeparatorChar)));
                        }
                    }
                }
            }

            var stagedSkillRoot = Path.Combine(evalDirectory, "with_skill", candidateRoot.Replace('/', Path.DirectorySeparatorChar));
            CopySkillTree(skillDirectory, stagedSkillRoot);

            var fixtureHash = EvalPaths.TreeSha256Hex(Path.Combine(evalDirectory, "with_skill", "repo"), [".git"]) ?? string.Empty;
            var inputFilesSection = BuildInputFilesSection(fixtures, stagedPrerequisites);
            var assertions = (evalEntry["expectations"] as JsonArray ?? [])
                .Select(n => n?.GetValue<string>() ?? string.Empty)
                .ToList();
            var interactionDoc = BuildInteractionDocument(evalEntry, evalId);

            var withSkillInstructions = BuildSkillInstructionSection(skill, skillBody, inventory.Inlined, candidateRoot);
            var withSkillPrompt = BuildPromptDocument(evalEntry, withSkillInstructions, inputFilesSection);
            var withoutSkillPrompt = BuildPromptDocument(evalEntry, WithoutSkillPreamble, inputFilesSection);

            EvalPaths.WriteUtf8Lf(Path.Combine(evalDirectory, "with_skill", "prompt.md"), withSkillPrompt);
            EvalPaths.WriteUtf8Lf(Path.Combine(evalDirectory, "without_skill", "prompt.md"), withoutSkillPrompt);

            var interactionFile = string.Empty;
            var interactionHash = string.Empty;
            if (interactionDoc is not null)
            {
                interactionFile = "interaction.json";
                foreach (var configuration in new[] { "with_skill", "without_skill" })
                {
                    var interactionPath = Path.Combine(evalDirectory, configuration, interactionFile);
                    EvalPaths.WriteJsonFile(interactionPath, interactionDoc);
                    var hash = EvalPaths.FileSha256Hex(interactionPath);
                    if (string.IsNullOrEmpty(interactionHash)) interactionHash = hash;
                    if (!string.Equals(hash, interactionHash, StringComparison.Ordinal))
                    {
                        throw new InvalidOperationException($"Scripted interaction sidecar diverged between configurations for '{evalName}'.");
                    }
                }
            }

            var withRunManifest = BuildRunManifest(skill, candidateSkillName, iterationNumber, evalId, evalName, "with_skill", repoFiles, fixtureHash, skillHash, wantsGit, options.SkillExposure, interactionFile, interactionHash, candidateRoot, stagedPrerequisites);
            var withoutRunManifest = BuildRunManifest(skill, candidateSkillName, iterationNumber, evalId, evalName, "without_skill", repoFiles, fixtureHash, null, wantsGit, options.SkillExposure, interactionFile, interactionHash, candidateRoot, stagedPrerequisites);
            EvalPaths.WriteJsonFile(Path.Combine(evalDirectory, "with_skill", "run.json"), withRunManifest);
            EvalPaths.WriteJsonFile(Path.Combine(evalDirectory, "without_skill", "run.json"), withoutRunManifest);

            var assumptions = new JsonArray
            {
                "Run with_skill and without_skill on the same model, same version, and same configuration. Different models measure the model, not the skill.",
                "Each run is isolated: launch a fresh worker with its run directory as the staged root, its repo/ as the working directory, and its home/ as the isolated profile. The runner reports strict confidence when it also proves hard filesystem confinement and pragmatic confidence when it does not.",
                $"Both runs share an identical materialized repository. Only the with_skill run exposes the candidate skill under skill/{skill}/.",
            };
            var notInlinedCount = fixtures.Count(f => !f.Inlined);
            if (notInlinedCount > 0)
            {
                assumptions.Add($"{notInlinedCount} input file(s) are large or binary; they are materialized in repo/ but not inlined in the prompt.");
            }

            if (wantsGit)
            {
                assumptions.Add("This eval stages a real .git in repo/ so repository-root detection and version-deriving tools behave as on a developer machine.");
            }

            assumptions.Add("The expected output and assertions in this file are the grading key. They live outside every run directory and must never reach a worker.");
            if (interactionDoc is not null)
            {
                assumptions.Add("This eval uses a deterministic scripted same-session interaction sidecar. Every configuration receives the same ordered user turns; the runner must continue the same session and capture every user/assistant turn.");
            }

            var metadata = new JsonObject
            {
                ["schema"] = EvalSchemas.Metadata,
                ["skill_name"] = skill,
                ["iteration"] = iterationNumber,
                ["eval_id"] = evalId,
                ["eval_name"] = evalName,
                ["prompt"] = evalEntry["prompt"]?.GetValue<string>() ?? string.Empty,
                ["expected_output"] = evalEntry["expected_output"]?.GetValue<string>() ?? string.Empty,
                ["assertions"] = ToJsonArray(assertions),
                ["fixture_hash"] = fixtureHash,
                ["skill_hash"] = skillHash,
                ["git_workspace"] = wantsGit,
                ["input_files"] = new JsonArray(fixtures.Select(f => (JsonNode)new JsonObject
                {
                    ["eval_path"] = f.EvalPath,
                    ["repo_path"] = f.RepoRelative,
                    ["bytes"] = f.Bytes,
                    ["inlined"] = f.Inlined,
                }).ToArray()),
                ["configurations"] = new JsonObject
                {
                    ["with_skill"] = new JsonObject
                    {
                        ["run_directory"] = "with_skill",
                        ["prompt_file"] = "with_skill/prompt.md",
                        ["run_manifest"] = "with_skill/run.json",
                        ["result_file"] = "results/with-skill.result.json",
                        ["execution_result_file"] = "results/with-skill.execution-result.json",
                    },
                    ["without_skill"] = new JsonObject
                    {
                        ["run_directory"] = "without_skill",
                        ["prompt_file"] = "without_skill/prompt.md",
                        ["run_manifest"] = "without_skill/run.json",
                        ["result_file"] = "results/without-skill.result.json",
                        ["execution_result_file"] = "results/without-skill.execution-result.json",
                    },
                },
                ["assumptions"] = assumptions,
            };
            if (interactionDoc is not null) metadata["interaction"] = interactionDoc.DeepClone();

            EvalPaths.WriteJsonFile(Path.Combine(evalDirectory, "eval-metadata.json"), metadata);
            EvalPaths.WriteJsonFile(Path.Combine(evalDirectory, "results", "with-skill.result.json"), BuildResultStub(skill, iterationNumber, evalId, evalName, "with_skill", assertions));
            EvalPaths.WriteJsonFile(Path.Combine(evalDirectory, "results", "without-skill.result.json"), BuildResultStub(skill, iterationNumber, evalId, evalName, "without_skill", assertions));

            AssertRunIsolation(evalName, skill, evalDirectory, skillHash, wantsGit);

            manifestEvals.Add(new JsonObject
            {
                ["eval_id"] = evalId,
                ["eval_name"] = evalName,
                ["directory"] = evalName,
                ["metadata"] = $"{evalName}/eval-metadata.json",
                ["fixture_hash"] = fixtureHash,
                ["skill_hash"] = skillHash,
                ["git_workspace"] = wantsGit,
                ["input_files"] = ToJsonArray(repoFiles),
                ["has_prerequisites"] = stagedPrerequisites is not null,
                ["runs"] = new JsonObject
                {
                    ["with_skill"] = new JsonObject
                    {
                        ["mode"] = "with_skill",
                        ["directory"] = $"{evalName}/with_skill",
                        ["run_manifest"] = $"{evalName}/with_skill/run.json",
                        ["prompt"] = $"{evalName}/with_skill/prompt.md",
                        ["working_directory"] = $"{evalName}/with_skill/repo",
                        ["home_directory"] = $"{evalName}/with_skill/home",
                        ["skill_directory"] = $"{evalName}/with_skill/{candidateRoot}",
                        ["result"] = $"{evalName}/results/with-skill.result.json",
                        ["execution_result"] = $"{evalName}/results/with-skill.execution-result.json",
                    },
                    ["without_skill"] = new JsonObject
                    {
                        ["mode"] = "without_skill",
                        ["directory"] = $"{evalName}/without_skill",
                        ["run_manifest"] = $"{evalName}/without_skill/run.json",
                        ["prompt"] = $"{evalName}/without_skill/prompt.md",
                        ["working_directory"] = $"{evalName}/without_skill/repo",
                        ["home_directory"] = $"{evalName}/without_skill/home",
                        ["skill_directory"] = null,
                        ["result"] = $"{evalName}/results/without-skill.result.json",
                        ["execution_result"] = $"{evalName}/results/without-skill.execution-result.json",
                    },
                },
            });
        }

        var inlinedList = new JsonArray("SKILL.md");
        foreach (var item in inventory.Inlined) inlinedList.Add(item.RelativePath);

        var manifest = new JsonObject
        {
            ["schema"] = EvalSchemas.Package,
            ["skill_name"] = skill,
            ["skill_source"] = $"skills/{skill}",
            ["iteration"] = iterationNumber,
            ["generated_utc"] = generatedUtc,
            ["configurations"] = new JsonArray("with_skill", "without_skill"),
            ["execution"] = "runner_handoff",
            ["execution_selection"] = new JsonObject
            {
                ["harness"] = selection.Harness,
                ["runner"] = selection.Runner,
                ["model"] = selection.Model,
                ["preset"] = selection.Preset,
            },
            ["runner_prompt"] = "RUN-THIS.prompt.md",
            ["execution_profile"] = "execution-profile.json",
            ["runner_protocol"] = EvalSchemas.Protocol,
            ["runner_tools"] = EvalRunnerToolRelativePath,
            ["runner_tools_integrity"] = runnerToolsIntegrityJson,
            ["execution_result_schema"] = EvalSchemas.ExecutionResult,
            ["execution_freeze"] = "execution-freeze.json",
            ["grading"] = "grading.json",
            ["grading_validator"] = $"{EvalRunnerToolRelativePath}/validate-eval-grading.ps1",
            ["grading_contract"] = $"{EvalRunnerToolRelativePath}/contracts/grading.schema.json",
            ["finalizer"] = $"{EvalRunnerToolRelativePath}/finalize-eval-package.ps1",
            ["report"] = new JsonObject
            {
                ["tool"] = ReportToolRelativePath,
                ["template"] = "tools/eval-report-template.html",
                ["skill_creator"] = SkillCreatorToolRelativePath,
                ["aggregator"] = $"{SkillCreatorToolRelativePath}/scripts/aggregate_benchmark.py",
                ["viewer"] = $"{SkillCreatorToolRelativePath}/eval-viewer/generate_review.py",
                ["viewer_template"] = $"{SkillCreatorToolRelativePath}/eval-viewer/viewer.html",
                ["html"] = "report.html",
                ["upstream_html"] = "skill-creator-report.html",
                ["benchmark"] = "benchmark.json",
                ["benchmark_markdown"] = "benchmark.md",
            },
            ["max_inline_bytes"] = options.MaxInlineBytes,
            ["skill_hash"] = skillHash,
            ["isolation"] = new JsonObject
            {
                ["fresh_context_required"] = true,
                ["isolated_home_required"] = true,
                ["isolated_cwd_required"] = true,
                ["filesystem_sandbox_recommended"] = true,
                ["candidate_skill_exposure"] = "run_directory",
                ["transcript_capture_requested"] = true,
                ["sandbox_root"] = "each run directory",
                ["working_directory"] = "repo",
                ["home_directory"] = "home",
            },
            ["harness_contract"] = new JsonArray(
                "fresh context",
                "isolated HOME/config",
                "isolated CWD",
                "staged filesystem/workspace boundary",
                "candidate skill exposure",
                "transcript capture"),
            ["skill_instructions"] = new JsonObject
            {
                ["exposure_mode"] = options.SkillExposure,
                ["inlined"] = inlinedList,
                ["inlined_resource_bytes"] = inventory.InlinedBytes,
                ["staged_full_tree"] = true,
            },
            ["evals"] = new JsonArray(manifestEvals.Select(e => (JsonNode)e).ToArray()),
        };

        EvalPaths.WriteJsonFile(Path.Combine(iterationDirectory, "manifest.json"), manifest);
        EvalPaths.WriteUtf8Lf(Path.Combine(iterationDirectory, "README.md"), BuildPackageReadme(skill, iterationNumber, iterationDirectory, manifestEvals, selection, effectiveConcurrency, options.TimeoutSeconds));
        var runnerPromptPath = Path.Combine(iterationDirectory, "RUN-THIS.prompt.md");
        EvalPaths.WriteUtf8Lf(runnerPromptPath, BuildRunnerPrompt(iterationDirectory, iterationNumber, manifestEvals, selection, effectiveConcurrency.Value, options.TimeoutSeconds));

        AssertPackageRunnerToolsIntegrity(iterationDirectory, manifest);
        await AssertPackageRunnerIdentityAsync(iterationDirectory, manifest, selection.Runner, cancellationToken).ConfigureAwait(false);

        await stdout.WriteLineAsync("Evaluation package prepared.").ConfigureAwait(false);
        await stdout.WriteLineAsync().ConfigureAwait(false);
        await stdout.WriteLineAsync("Execution:").ConfigureAwait(false);
        await stdout.WriteLineAsync($"  Harness: {selection.Harness}").ConfigureAwait(false);
        await stdout.WriteLineAsync($"  Runner:  {selection.Runner}").ConfigureAwait(false);
        await stdout.WriteLineAsync($"  Model:   {selection.Model}").ConfigureAwait(false);
        await stdout.WriteLineAsync($"  Timeout: {options.TimeoutSeconds} seconds").ConfigureAwait(false);
        await stdout.WriteLineAsync($"  Concurrency: {effectiveConcurrency.Value} ({effectiveConcurrency.Source})").ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(selection.Preset))
        {
            await stdout.WriteLineAsync($"  Preset:  {selection.Preset}").ConfigureAwait(false);
        }

        await stdout.WriteLineAsync().ConfigureAwait(false);
        await stdout.WriteLineAsync($"Cases: {manifestEvals.Count}").ConfigureAwait(false);
        await stdout.WriteLineAsync($"Arms:  {manifestEvals.Count * 2}").ConfigureAwait(false);
        await stdout.WriteLineAsync().ConfigureAwait(false);
        await stdout.WriteLineAsync($"Prepared {manifestEvals.Count} eval case(s) for '{skill}' (iteration {iterationNumber}) as {manifestEvals.Count * 2} isolated run package(s).").ConfigureAwait(false);
        await stdout.WriteLineAsync($"Package: {iterationDirectory}").ConfigureAwait(false);
        await stdout.WriteLineAsync().ConfigureAwait(false);
        await stdout.WriteLineAsync("Every run is a self-contained directory: repo/ is the working tree and home/ is an isolated").ConfigureAwait(false);
        await stdout.WriteLineAsync("profile. The candidate arm also holds the staged skill. A harness runs a worker from that").ConfigureAwait(false);
        await stdout.WriteLineAsync("directory alone and never needs the source repository or a globally installed skill.").ConfigureAwait(false);
        await stdout.WriteLineAsync().ConfigureAwait(false);
        await stdout.WriteLineAsync("Hand this one file to the agent of your choice. It drives the whole package:").ConfigureAwait(false);
        await stdout.WriteLineAsync($"  {runnerPromptPath}").ConfigureAwait(false);
        await stdout.WriteLineAsync().ConfigureAwait(false);
        await stdout.WriteLineAsync("Point the harness at that path. Do not reproduce its contents in chat: a pasted copy").ConfigureAwait(false);
        await stdout.WriteLineAsync("loses the absolute paths it depends on, and the harness then cannot find the package.").ConfigureAwait(false);
        await stdout.WriteLineAsync().ConfigureAwait(false);
        await stdout.WriteLineAsync("The runner-aware handoff uses execution-profile.json, the package-local Eval Runner protocol,").ConfigureAwait(false);
        await stdout.WriteLineAsync("and deterministic result bridging so the external Eval Orchestrator runs blind isolated arms,").ConfigureAwait(false);
        await stdout.WriteLineAsync("grades only after execution, and generates the paired report.").ConfigureAwait(false);
        await stdout.WriteLineAsync("The orchestrator coordinates; it must not execute an eval arm in its own model context or nest a runner-owned model execution inside another worker.").ConfigureAwait(false);
        await stdout.WriteLineAsync("Independent workers run concurrently up to execution-profile.json.concurrency; harness capacity remains authoritative.").ConfigureAwait(false);
        await stdout.WriteLineAsync().ConfigureAwait(false);
        await stdout.WriteLineAsync("This script prepared prompts only. It did not run them, and nothing here will.").ConfigureAwait(false);
        await stdout.WriteLineAsync("The selected evaluator must write valid runner-produced execution results back into this package.").ConfigureAwait(false);
        await stdout.WriteLineAsync("If it cannot, the evaluation is incomplete and must fail closed; only persisted runner-produced evidence at").ConfigureAwait(false);
        await stdout.WriteLineAsync("the manifest-declared paths may proceed.").ConfigureAwait(false);
    }

    private static async Task<int> CollectAsync(EvalPreparationOptions options, TextWriter stdout, CancellationToken cancellationToken)
    {
        var collectPath = options.CollectResults!;
        if (!Directory.Exists(collectPath))
        {
            throw new InvalidOperationException($"Missing eval package directory '{collectPath}'.");
        }

        var iterationDirectory = Path.GetFullPath(collectPath);
        var manifestPath = Path.Combine(iterationDirectory, "manifest.json");
        if (!File.Exists(manifestPath))
        {
            throw new InvalidOperationException($"'{iterationDirectory}' is not a prepared eval package; manifest.json is missing.");
        }

        var manifest = EvalPaths.ReadJsonNode(manifestPath).AsObject();
        var errors = new List<string>();
        var warnings = new List<string>();
        var rows = new List<CollectedEvalRow>();
        var manifestRecords = EvalManifestPaths.GetRunRecords(iterationDirectory, manifest);

        var runnerAware = manifest.ContainsKey("execution_profile");
        if (runnerAware)
        {
            var runnerToolsRel = manifest["runner_tools"]?.GetValue<string>() ?? EvalRunnerToolRelativePath;
            var packageBridgePath = Path.Combine(iterationDirectory, runnerToolsRel.Replace('/', Path.DirectorySeparatorChar), "bridge-manifest-results.ps1");
            if (!File.Exists(packageBridgePath))
            {
                packageBridgePath = Path.Combine(options.RepositoryRoot, "scripts", "eval-runners", "bridge-manifest-results.ps1");
            }

            if (!File.Exists(packageBridgePath))
            {
                errors.Add($"Manifest-driven bridge is missing at '{packageBridgePath}'.");
            }
            else
            {
                var requireNativeDelegation = true;
                var profileRel = manifest["execution_profile"]?.GetValue<string>() ?? string.Empty;
                var profilePath = Path.Combine(iterationDirectory, profileRel.Replace('/', Path.DirectorySeparatorChar));
                if (File.Exists(profilePath))
                {
                    var profileDoc = EvalPaths.ReadJsonNode(profilePath).AsObject();
                    if (string.Equals(profileDoc["runner"]?.GetValue<string>(), "fake", StringComparison.OrdinalIgnoreCase))
                    {
                        requireNativeDelegation = false;
                    }
                }

                var bridgeArgs = new List<string> { "-NoProfile", "-NonInteractive", "-File", packageBridgePath, "-IterationDirectory", iterationDirectory };
                if (requireNativeDelegation) bridgeArgs.Add("-RequireNativeDelegation");
                var bridgeOutcome = await RunPwshHelperAsync(bridgeArgs, iterationDirectory, TimeSpan.FromMinutes(2), cancellationToken).ConfigureAwait(false);
                if (bridgeOutcome.ExitCode != 0)
                {
                    var detail = string.IsNullOrWhiteSpace(bridgeOutcome.Stderr) ? bridgeOutcome.Stdout.Trim() : bridgeOutcome.Stderr.Trim();
                    errors.Add($"Manifest-driven execution-result bridge failed (exit {bridgeOutcome.ExitCode}). {detail}");
                }
                else if (!string.IsNullOrWhiteSpace(bridgeOutcome.Stdout))
                {
                    await stdout.WriteLineAsync(bridgeOutcome.Stdout.TrimEnd()).ConfigureAwait(false);
                }
            }
        }

        var configurations = EvalManifestPaths.GetConfigurations(manifest);
        foreach (var entryNode in manifest["evals"] as JsonArray ?? [])
        {
            if (entryNode is not JsonObject entry) continue;
            var evalId = EvalPaths.ReadInt(entry["eval_id"]);
            var evalName = entry["eval_name"]!.GetValue<string>();
            var entryRecords = manifestRecords.Where(r => r.EvalId == evalId).ToList();
            if (entryRecords.Count == 0)
            {
                errors.Add($"{evalName} has no manifest-declared arm paths.");
                continue;
            }

            var metadata = EvalPaths.ReadJsonNode(entryRecords[0].MetadataPath).AsObject();
            var metadataEvalId = EvalPaths.ReadInt(metadata["eval_id"]);
            var metadataAssertions = (metadata["assertions"] as JsonArray)?.Count ?? 0;
            var observed = new Dictionary<string, ObservedArm>(StringComparer.Ordinal);

            foreach (var configuration in configurations)
            {
                var runRecords = entryRecords.Where(r => string.Equals(r.Configuration, configuration, StringComparison.Ordinal)).ToList();
                if (runRecords.Count != 1)
                {
                    errors.Add($"{evalName}/{configuration} must have exactly one manifest-declared arm path set.");
                    continue;
                }

                var record = runRecords[0];
                if (!File.Exists(record.ResultPath))
                {
                    warnings.Add($"{evalName}/{configuration} - no result file at the manifest path '{record.ResultRelative}'.");
                    continue;
                }

                JsonObject result;
                try
                {
                    result = EvalPaths.ReadJsonNode(record.ResultPath).AsObject();
                }
                catch (Exception ex)
                {
                    errors.Add($"{evalName}/{configuration} - manifest result '{record.ResultRelative}' is not valid JSON: {ex.Message}");
                    continue;
                }

                var resultConfig = result["configuration"]?.GetValue<string>() ?? string.Empty;
                if (!string.Equals(resultConfig, configuration, StringComparison.Ordinal))
                {
                    errors.Add($"{evalName}/{configuration} - manifest result '{record.ResultRelative}' declares configuration '{resultConfig}'.");
                    continue;
                }

                var resultEvalId = EvalPaths.ReadInt(result["eval_id"]);
                if (resultEvalId != metadataEvalId)
                {
                    errors.Add($"{evalName}/{configuration} - manifest result '{record.ResultRelative}' declares eval_id {resultEvalId} but the package says {metadataEvalId}.");
                    continue;
                }

                var outputText = result["output"]?.GetValue<string>() ?? string.Empty;
                var outputFiles = result["output_files"] as JsonArray ?? [];
                var executionStatus = result["execution_status"]?.GetValue<string>() ?? string.Empty;
                var hasExecution = !string.IsNullOrWhiteSpace(executionStatus) && !string.Equals(executionStatus, "unrun", StringComparison.Ordinal);
                if (string.IsNullOrWhiteSpace(outputText) && outputFiles.Count == 0 && !hasExecution)
                {
                    warnings.Add($"{evalName}/{configuration} - not run yet (empty output and no output_files).");
                    continue;
                }

                var model = result["model"]?.GetValue<string>() ?? string.Empty;
                if (string.IsNullOrWhiteSpace(model))
                {
                    warnings.Add($"{evalName}/{configuration} - no model recorded, so this arm cannot back a controlled comparison.");
                }

                var grading = result["grading"] as JsonArray ?? [];
                List<JsonObject> graded;
                if (string.Equals(executionStatus, "incompatible", StringComparison.Ordinal))
                {
                    warnings.Add($"{evalName}/{configuration} - execution is incompatible; its output is diagnostic only and cannot contribute grading evidence.");
                    graded = [];
                }
                else
                {
                    graded = grading.OfType<JsonObject>().Where(g => g["passed"] is not null).ToList();
                }

                var passed = graded.Count(g => g["passed"]?.GetValue<bool>() == true);
                var total = grading.Count > 0 ? grading.Count : metadataAssertions;
                if (graded.Count == 0)
                {
                    warnings.Add($"{evalName}/{configuration} - ran but nothing is graded yet; {total} assertion(s) still need a deterministic check or human judgement.");
                }

                var transcriptText = result["transcript"]?.GetValue<string>() ?? string.Empty;
                var shellCommands = result["shell_commands"] as JsonArray ?? [];
                var filesRead = result["files_read"] as JsonArray ?? [];
                var filesWritten = result["files_written"] as JsonArray ?? [];
                var hasProcessEvidence = !string.IsNullOrWhiteSpace(transcriptText) || shellCommands.Count > 0 || filesRead.Count > 0 || filesWritten.Count > 0;
                if (!hasProcessEvidence)
                {
                    warnings.Add($"{evalName}/{configuration} - no transcript or process evidence recorded; assertions about tool, shell, or file behavior are ungradeable for this run and must not be inferred from the model's self-report.");
                }

                observed[configuration] = new ObservedArm(
                    model,
                    graded.Count,
                    passed,
                    total,
                    !string.IsNullOrWhiteSpace(transcriptText),
                    hasProcessEvidence,
                    FormatIsolationReport(result["isolation"] as JsonObject),
                    FormatMetric(result["duration_seconds"]),
                    FormatMetric(result["total_tokens"]),
                    FormatMetric(result["tool_calls"]));
            }

            observed.TryGetValue("with_skill", out var withSkill);
            observed.TryGetValue("without_skill", out var withoutSkill);
            if (withSkill is not null && withoutSkill is not null)
            {
                if (!string.Equals(withSkill.Model, withoutSkill.Model, StringComparison.Ordinal))
                {
                    warnings.Add($"{evalName} - with_skill ran on '{withSkill.Model}' and without_skill on '{withoutSkill.Model}'. That comparison measures the model as well as the skill.");
                }
            }
            else if (withSkill is not null || withoutSkill is not null)
            {
                warnings.Add($"{evalName} - only one configuration has a result, so there is no controlled comparison yet.");
            }

            rows.Add(new CollectedEvalRow(evalName, withSkill, withoutSkill, metadataAssertions));
        }

        var completion = EvalManifestPaths.ValidateManifestResults(iterationDirectory, manifest, manifestRecords, requireComplete: true);
        if (!completion.Complete)
        {
            foreach (var completionError in completion.Errors)
            {
                errors.Add($"Completion gate: {completionError}");
            }
        }

        var sb = new StringBuilder();
        var comparisonKind = errors.Count > 0 ? "Diagnostic comparison (incomplete)" : "Eval comparison";
        sb.AppendLine($"# {comparisonKind}: {manifest["skill_name"]?.GetValue<string>()} (iteration {EvalPaths.ReadInt(manifest["iteration"])})");
        sb.AppendLine();
        sb.AppendLine("This repository-side comparison validates recorded grading and never invokes a model. Grading may have been performed by the user-directed external evaluator before this report was generated.");
        if (errors.Count > 0)
        {
            sb.AppendLine("This package did not pass the completion gate. The rows below are diagnostic evidence only and must not be treated as a valid paired benchmark.");
        }

        sb.AppendLine();
        sb.AppendLine("| Eval | Assertions | with_skill model | with_skill graded | without_skill model | without_skill graded |");
        sb.AppendLine("| --- | --- | --- | --- | --- | --- |");
        foreach (var row in rows)
        {
            var withModel = row.WithSkill?.Model ?? "-";
            var withGraded = row.WithSkill is not null ? $"{row.WithSkill.Passed}/{row.WithSkill.Graded} of {row.WithSkill.Total}" : "not run";
            var withoutModel = row.WithoutSkill?.Model ?? "-";
            var withoutGraded = row.WithoutSkill is not null ? $"{row.WithoutSkill.Passed}/{row.WithoutSkill.Graded} of {row.WithoutSkill.Total}" : "not run";
            sb.AppendLine($"| {row.EvalName} | {row.Assertions} | {withModel} | {withGraded} | {withoutModel} | {withoutGraded} |");
        }

        sb.AppendLine();
        sb.AppendLine("## Run metrics");
        sb.AppendLine();
        sb.AppendLine("| Eval | Configuration | Duration (s) | Tokens | Tool calls | Transcript |");
        sb.AppendLine("| --- | --- | --- | --- | --- | --- |");
        foreach (var row in rows)
        {
            foreach (var (config, arm) in new[] { ("with_skill", row.WithSkill), ("without_skill", row.WithoutSkill) })
            {
                var transcript = arm is not null && arm.TranscriptRecorded ? "recorded" : "-";
                sb.AppendLine($"| {row.EvalName} | {config} | {arm?.Duration ?? "-"} | {arm?.TotalTokens ?? "-"} | {arm?.ToolCalls ?? "-"} | {transcript} |");
            }
        }

        sb.AppendLine();
        sb.AppendLine("## Isolation reported");
        sb.AppendLine();
        sb.AppendLine("Flags each run's harness confirmed: fresh context, isolated home, isolated cwd, filesystem confinement (strict when a hard sandbox is proven, otherwise pragmatic), candidate skill exposure, transcript capture (Y/N, ? unknown). Process-dependent assertions are only gradeable from a run with process evidence.");
        sb.AppendLine();
        sb.AppendLine("| Eval | Configuration | Isolation | Process evidence |");
        sb.AppendLine("| --- | --- | --- | --- |");
        foreach (var row in rows)
        {
            foreach (var (config, arm) in new[] { ("with_skill", row.WithSkill), ("without_skill", row.WithoutSkill) })
            {
                var evidence = arm is null ? "-" : arm.ProcessEvidence ? "yes" : "none";
                sb.AppendLine($"| {row.EvalName} | {config} | {arm?.IsolationReport ?? "-"} | {evidence} |");
            }
        }

        if (warnings.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("## Open items");
            sb.AppendLine();
            foreach (var warning in warnings)
            {
                sb.AppendLine($"- {warning}");
            }
        }

        var comparisonText = sb.ToString().TrimEnd();
        var comparisonPath = Path.Combine(iterationDirectory, "comparison.md");
        EvalPaths.WriteUtf8Lf(comparisonPath, comparisonText + "\n");

        await stdout.WriteLineAsync(comparisonText).ConfigureAwait(false);
        await stdout.WriteLineAsync().ConfigureAwait(false);
        await stdout.WriteLineAsync($"Wrote {comparisonPath}").ConfigureAwait(false);

        if (errors.Count == 0)
        {
            var reportScript = Path.Combine(options.RepositoryRoot, "scripts", "generate-eval-report.ps1");
            var reportOutcome = await RunPwshHelperAsync(
                ["-NoProfile", "-NonInteractive", "-File", reportScript, "-IterationDirectory", iterationDirectory],
                iterationDirectory,
                TimeSpan.FromMinutes(2),
                cancellationToken).ConfigureAwait(false);
            if (reportOutcome.ExitCode != 0)
            {
                var detail = string.IsNullOrWhiteSpace(reportOutcome.Stderr) ? reportOutcome.Stdout.Trim() : reportOutcome.Stderr.Trim();
                errors.Add($"Report generation failed (exit {reportOutcome.ExitCode}). {detail}");
            }
            else if (!string.IsNullOrWhiteSpace(reportOutcome.Stdout))
            {
                await stdout.WriteLineAsync(reportOutcome.Stdout.TrimEnd()).ConfigureAwait(false);
            }
        }
        else
        {
            await stdout.WriteLineAsync("Skipping report generation because the completion gate failed; comparison.md is diagnostic only.").ConfigureAwait(false);
        }

        if (errors.Count > 0)
        {
            await stdout.WriteLineAsync().ConfigureAwait(false);
            await stdout.WriteLineAsync("Result files rejected:").ConfigureAwait(false);
            foreach (var error in errors)
            {
                await stdout.WriteLineAsync($"  {error}").ConfigureAwait(false);
            }

            return 1;
        }

        return 0;
    }

    private static async Task<ExecutionSelection> ResolveExecutionSelectionAsync(EvalPreparationOptions options, string repoRoot, CancellationToken cancellationToken)
    {
        var referencePath = Path.Combine(repoRoot, "scripts", "eval-runners", "claude", "reference.json");
        if (!File.Exists(referencePath))
        {
            throw new InvalidOperationException($"Codebelt Reference configuration '{referencePath}' is missing.");
        }

        var reference = EvalPaths.ReadJsonNode(referencePath).AsObject();
        var referenceRunner = reference["runner"]?.GetValue<string>() ?? string.Empty;
        var referenceModel = reference["model"]?.GetValue<string>() ?? string.Empty;
        var referencePreset = reference["preset"]?.GetValue<string>() ?? string.Empty;
        var referenceEffort = reference["reasoning_effort"]?.GetValue<string>();
        const string codexDefaultModel = "gpt-6-luna";

        var supportedRunners = GetSupportedRunnerIds(repoRoot);
        var supportedText = supportedRunners.Count > 0 ? string.Join(", ", supportedRunners) : "(none found)";

        if (options.CodebeltReference && (!string.IsNullOrWhiteSpace(options.Runner) || !string.IsNullOrWhiteSpace(options.Model)))
        {
            throw new InvalidOperationException("Choose either -CodebeltReference or an explicit -Runner/-Model pair, not both.");
        }

        if (options.CodebeltReference)
        {
            if (!supportedRunners.Contains(referenceRunner, StringComparer.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"Codebelt Reference requires runner '{referenceRunner}', but it is unavailable. Supported runner IDs: {supportedText}.");
            }

            await ConfirmHarnessModelAsync(repoRoot, referenceRunner, referenceModel, options.ModelCatalogPath, cancellationToken).ConfigureAwait(false);
            return new ExecutionSelection(referenceRunner, referenceModel, GetHarnessName(referenceRunner), referencePreset, referenceEffort);
        }

        var hasRunner = !string.IsNullOrWhiteSpace(options.Runner);
        var hasModel = !string.IsNullOrWhiteSpace(options.Model);
        if (!hasRunner && !hasModel)
        {
            throw new InvalidOperationException(
                $"Evaluation preparation requires a resolved Harness + Model before RUN-THIS.prompt.md can be generated. Pass -Runner with an explicit model or a runner that has a repository-defined default, or use -CodebeltReference. Supported runner IDs: {supportedText}.");
        }

        if (!hasRunner && hasModel)
        {
            throw new InvalidOperationException("Runner/model selection requires -Runner when -Model is supplied.");
        }

        var resolvedRunner = supportedRunners.FirstOrDefault(r => string.Equals(r, options.Runner, StringComparison.OrdinalIgnoreCase));
        if (resolvedRunner is null)
        {
            throw new InvalidOperationException($"Unsupported runner '{options.Runner}'. Supported runner IDs: {supportedText}.");
        }

        var resolvedModel = hasModel ? options.Model! : null;
        var preset = "Custom";
        if (!hasModel)
        {
            switch (resolvedRunner)
            {
                case "claude":
                    resolvedModel = referenceModel;
                    preset = "Claude Code default";
                    break;
                case "codex":
                    resolvedModel = codexDefaultModel;
                    preset = "Codex default";
                    break;
                case "opencode":
                    throw new InvalidOperationException("OpenCode requires an explicit -Model selector from the discovered provider/model catalog.");
                default:
                    throw new InvalidOperationException($"Runner '{resolvedRunner}' has no repository-defined default model. Pass -Model.");
            }
        }

        await ConfirmHarnessModelAsync(repoRoot, resolvedRunner, resolvedModel!, options.ModelCatalogPath, cancellationToken).ConfigureAwait(false);
        var defaultEffort = resolvedRunner switch
        {
            "claude" => referenceEffort,
            "codex" => "high",
            _ => null,
        };
        return new ExecutionSelection(resolvedRunner, resolvedModel!, GetHarnessName(resolvedRunner), preset, defaultEffort);
    }

    private static async Task ConfirmHarnessModelAsync(
        string repoRoot,
        string runner,
        string model,
        string? modelCatalogPath,
        CancellationToken cancellationToken)
    {
        try
        {
            _ = await HarnessModelsCommand.DiscoverAsync(
                new HarnessModelsOptions(runner, modelCatalogPath, model, Refresh: false, repoRoot),
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"Runner '{runner}' model '{model}' could not be verified against current harness discovery. {ex.Message}", ex);
        }
    }

    private static List<string> GetSupportedRunnerIds(string repoRoot)
    {
        var runnerRoot = Path.Combine(repoRoot, "scripts", "eval-runners");
        if (!Directory.Exists(runnerRoot)) return [];
        return Directory.EnumerateDirectories(runnerRoot)
            .Where(d => File.Exists(Path.Combine(d, "runner.ps1")))
            .Select(Path.GetFileName)
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Select(name => name!)
            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static string GetHarnessName(string runner) => runner switch
    {
        "claude" => "Claude Code",
        "codex" => "Codex CLI",
        "opencode" => "OpenCode",
        "fake" => "Deterministic fake runner",
        _ => runner,
    };

    private static EffectiveConcurrency ResolveEffectiveConcurrency(string runner, int requested, bool explicitFlag) =>
        runner == "opencode" && !explicitFlag
            ? new EffectiveConcurrency(2, "OpenCode safe default", false)
            : new EffectiveConcurrency(requested, explicitFlag ? "explicit -Concurrency" : "repository default", explicitFlag);

    private static string GetEvalName(JsonObject evalEntry)
    {
        var evalId = evalEntry["id"]!.GetValue<int>();
        var name = evalEntry["name"]?.GetValue<string>();
        string source;
        if (!string.IsNullOrWhiteSpace(name))
        {
            source = name;
        }
        else
        {
            var prompt = evalEntry["prompt"]?.GetValue<string>() ?? string.Empty;
            var words = WhitespacePattern().Split(prompt).Where(w => w.Length > 0).Take(8);
            source = string.Join(" ", words);
        }

        var slug = NonSlugPattern().Replace(source.ToLowerInvariant(), "-").Trim('-');
        if (slug.Length > 48)
        {
            slug = slug[..48].Trim('-');
        }

        if (string.IsNullOrWhiteSpace(slug))
        {
            slug = "eval";
        }

        return string.Format(CultureInfo.InvariantCulture, "eval-{0:d2}-{1}", evalId, slug);
    }

    private static List<string> EnumerateSkillFiles(string skillDirectory)
    {
        var fullRoot = Path.GetFullPath(skillDirectory);
        return Directory.EnumerateFiles(fullRoot, "*", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(fullRoot, f).Replace('\\', '/'))
            .Where(rel => !rel.StartsWith("evals/", StringComparison.OrdinalIgnoreCase)
                && !IgnoredSkillSegmentPattern().IsMatch(rel))
            .OrderBy(rel => rel, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static (List<SkillInventoryItem> Inlined, List<SkillInventoryItem> Bundled, long InlinedBytes) GetSkillFileInventory(
        string skillDirectory,
        string skillBody,
        int budget)
    {
        var items = EnumerateSkillFiles(skillDirectory)
            .Where(rel => !string.Equals(rel, "SKILL.md", StringComparison.OrdinalIgnoreCase))
            .Select(rel =>
            {
                var full = Path.Combine(skillDirectory, rel.Replace('/', Path.DirectorySeparatorChar));
                var idx = skillBody.IndexOf(rel, StringComparison.Ordinal);
                return new SkillInventoryItem(rel, full, new FileInfo(full).Length, idx >= 0, idx >= 0 ? idx : int.MaxValue);
            })
            .OrderBy(i => i.Order)
            .ThenBy(i => i.RelativePath, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var inlined = new List<SkillInventoryItem>();
        var bundled = new List<SkillInventoryItem>();
        long used = 0;
        foreach (var item in items)
        {
            var ext = Path.GetExtension(item.RelativePath).ToLowerInvariant();
            var candidate = item.Referenced && ext is ".md" or ".txt" && !EvalPaths.IsBinaryFile(item.FullPath);
            if (candidate && used + item.Bytes <= budget)
            {
                used += item.Bytes;
                inlined.Add(item);
            }
            else
            {
                bundled.Add(item);
            }
        }

        return (inlined, bundled, used);
    }

    private static string GetCandidateSkillHash(string skillDirectory)
    {
        var entries = EnumerateSkillFiles(skillDirectory)
            .Select(rel => $"{rel}:{EvalPaths.FileSha256Hex(Path.Combine(skillDirectory, rel.Replace('/', Path.DirectorySeparatorChar)))}")
            .OrderBy(e => e, StringComparer.OrdinalIgnoreCase);
        return EvalPaths.Sha256Hex(EvalPaths.Utf8NoBom.GetBytes(string.Join("\n", entries)));
    }

    private static string GetCandidateSkillName(string skillDirectory, string folderName, string skillText)
    {
        var declaredName = string.Empty;
        var fm = FrontmatterOnlyPattern().Match(skillText);
        if (fm.Success)
        {
            foreach (var line in fm.Groups["frontmatter"].Value.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
            {
                var m = FrontmatterNamePattern().Match(line);
                if (m.Success)
                {
                    declaredName = m.Groups["value"].Value.Trim().Trim('"', '\'');
                    break;
                }
            }
        }

        var candidateName = string.IsNullOrWhiteSpace(declaredName) ? folderName : declaredName;
        if (!CandidateSkillNamePattern().IsMatch(candidateName))
        {
            throw new InvalidOperationException($"Skill '{folderName}' declares unsupported Codex-visible candidate skill name '{candidateName}'.");
        }

        if (!File.Exists(Path.Combine(skillDirectory, "SKILL.md")))
        {
            throw new InvalidOperationException($"Candidate skill '{folderName}' is missing SKILL.md.");
        }

        return candidateName;
    }

    private static string BuildSkillInstructionSection(string skillName, string skillBody, List<SkillInventoryItem> inlined, string relativeSkillRoot)
    {
        var sb = new StringBuilder();
        sb.AppendLine(WithSkillPreamble);
        sb.AppendLine();
        sb.AppendLine($"## Skill: {skillName}");
        sb.AppendLine();
        sb.AppendLine(skillBody.Trim());
        sb.AppendLine();
        sb.AppendLine($"The staged skill root is `../{relativeSkillRoot}/` relative to the working directory. Resolve the skill's relative paths from that root. Follow its instructions about when to read supporting files.");
        sb.AppendLine();

        foreach (var item in inlined)
        {
            var text = File.ReadAllText(item.FullPath, EvalPaths.Utf8NoBom).TrimEnd();
            var fence = GetFence(text);
            sb.AppendLine($"## Skill resource: {item.RelativePath}");
            sb.AppendLine();
            sb.AppendLine(fence + "markdown");
            sb.AppendLine(text);
            sb.AppendLine(fence);
            sb.AppendLine();
        }

        return sb.ToString().TrimEnd();
    }

    private static string? BuildInputFilesSection(List<PreparedFixture> fixtures, JsonObject? stagedPrerequisites)
    {
        var sb = new StringBuilder();
        if (fixtures.Count > 0)
        {
            sb.AppendLine("# Input files");
            sb.AppendLine();
            sb.AppendLine("These files already exist as real files in your working directory, at the paths shown. They are the input for the task. Read and edit them there; the copies below are only for reference.");
            sb.AppendLine();

            foreach (var fixture in fixtures)
            {
                sb.AppendLine($"## `{fixture.RepoRelative}`");
                sb.AppendLine();
                if (fixture.Inlined)
                {
                    var text = fixture.Content.TrimEnd();
                    var fence = GetFence(text);
                    sb.AppendLine(fence + fixture.Language);
                    sb.AppendLine(text);
                    sb.AppendLine(fence);
                }
                else
                {
                    sb.AppendLine($"Present in your working directory at `{fixture.RepoRelative}` ({fixture.Bytes} bytes, {fixture.SkipReason}); read it there.");
                }

                sb.AppendLine();
            }
        }

        var result = sb.Length > 0 ? sb.ToString().TrimEnd() : string.Empty;
        if (stagedPrerequisites is not null)
        {
            var sharedPaths = new List<string>();
            if (stagedPrerequisites["skills"] is JsonArray skillsArr)
            {
                foreach (var item in skillsArr.OfType<JsonObject>())
                {
                    var p = item["path"]?.GetValue<string>();
                    if (!string.IsNullOrWhiteSpace(p)) sharedPaths.Add($"../{p}/");
                }
            }

            if (stagedPrerequisites["downloads"] is JsonArray dlArr)
            {
                foreach (var item in dlArr.OfType<JsonObject>())
                {
                    var p = item["path"]?.GetValue<string>();
                    if (!string.IsNullOrWhiteSpace(p)) sharedPaths.Add($"../{p}");
                }
            }

            var repoPath = stagedPrerequisites["repository"]?["path"]?.GetValue<string>();
            if (!string.IsNullOrWhiteSpace(repoPath) && repoPath.StartsWith("repo/", StringComparison.Ordinal))
            {
                sharedPaths.Add(repoPath["repo/".Length..] + "/");
            }

            if (sharedPaths.Count > 0)
            {
                result += "\n\nShared prerequisites staged for this task:\n" + string.Join("\n", sharedPaths.Select(p => $"- `{p}`"));
            }
        }

        return string.IsNullOrWhiteSpace(result) ? null : result;
    }

    private static string BuildPromptDocument(JsonObject evalEntry, string instructionSection, string? inputFilesSection)
    {
        var sections = new List<string>
        {
            instructionSection,
            WorkingEnvironmentSection,
            $"# Task\n\n{(evalEntry["prompt"]?.GetValue<string>() ?? string.Empty).Trim()}",
        };
        if (!string.IsNullOrWhiteSpace(inputFilesSection))
        {
            sections.Add(inputFilesSection);
        }

        sections.Add(ResponseContract);
        return string.Join("\n\n", sections).TrimEnd() + "\n";
    }

    private static JsonObject? BuildInteractionDocument(JsonObject evalEntry, int evalId)
    {
        if (evalEntry["interaction"] is not JsonObject declared) return null;
        var mode = declared["mode"]?.GetValue<string>() ?? "scripted";
        if (!string.Equals(mode, "scripted", StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"Eval {evalId} interaction mode must be 'scripted'.");
        }

        var turns = (declared["turns"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        if (turns.Count < 2)
        {
            throw new InvalidOperationException($"Eval {evalId} scripted interaction must contain at least two turns.");
        }

        var normalized = new JsonArray();
        foreach (var turn in turns)
        {
            var role = turn["role"]?.GetValue<string>() ?? "user";
            if (!string.Equals(role, "user", StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"Eval {evalId} interaction turns must all be user turns.");
            }

            var source = turn["source"]?.GetValue<string>() ?? string.Empty;
            var content = turn["content"]?.GetValue<string>() ?? string.Empty;
            var hasSource = !string.IsNullOrWhiteSpace(source);
            var hasContent = !string.IsNullOrWhiteSpace(content);
            if (hasSource == hasContent)
            {
                throw new InvalidOperationException($"Eval {evalId} interaction turns must declare exactly one source or content.");
            }

            var item = new JsonObject { ["role"] = "user" };
            if (hasSource) item["source"] = source;
            else item["content"] = content;
            normalized.Add(item);
        }

        return new JsonObject
        {
            ["schema"] = EvalSchemas.Interaction,
            ["mode"] = "scripted",
            ["turns"] = normalized,
        };
    }

    private static JsonObject BuildRunManifest(
        string skillName,
        string candidateSkillName,
        int iterationNumber,
        int evalId,
        string evalName,
        string configuration,
        List<string> repoFiles,
        string fixtureHash,
        string? skillHash,
        bool gitWorkspace,
        string skillExposure,
        string interactionFile,
        string interactionHash,
        string candidateRoot,
        JsonObject? prerequisites)
    {
        var isWithSkill = configuration == "with_skill";
        var effectiveCandidate = string.IsNullOrWhiteSpace(candidateSkillName) ? skillName : candidateSkillName;
        var manifest = new JsonObject
        {
            ["schema"] = EvalSchemas.Run,
            ["evalId"] = evalId,
            ["evalName"] = evalName,
            ["candidateSkillName"] = effectiveCandidate,
            ["skillName"] = isWithSkill ? effectiveCandidate : null,
            ["iteration"] = iterationNumber,
            ["mode"] = configuration,
            ["promptFile"] = "prompt.md",
            ["workingDirectory"] = "repo",
            ["homeDirectory"] = "home",
            ["skillDirectory"] = isWithSkill ? candidateRoot : null,
            ["freshContextRequired"] = true,
            ["filesystemIsolationRequired"] = true,
            ["isolatedHomeRequired"] = true,
            ["gitWorkspace"] = gitWorkspace,
            ["inputFiles"] = ToJsonArray(repoFiles),
            ["fixtureHash"] = fixtureHash,
            ["skillHash"] = isWithSkill ? skillHash : null,
            ["skillExposure"] = isWithSkill ? skillExposure : "none",
            ["contract"] = new JsonObject
            {
                ["sandboxRoot"] = ".",
                ["workingDirectory"] = "repo",
                ["homeDirectory"] = "home",
                ["mustNotReadOutsideSandbox"] = true,
                ["mustNotExposeGlobalSkillsOrConfig"] = true,
            },
        };
        if (prerequisites is not null) manifest["prerequisites"] = prerequisites.DeepClone();
        if (!string.IsNullOrWhiteSpace(interactionFile))
        {
            manifest["interactionFile"] = interactionFile;
            manifest["interactionHash"] = interactionHash;
        }

        return manifest;
    }

    private static JsonObject BuildResultStub(string skillName, int iterationNumber, int evalId, string evalName, string configuration, List<string> assertions)
    {
        var grading = new JsonArray();
        foreach (var assertion in assertions)
        {
            grading.Add(new JsonObject
            {
                ["text"] = assertion,
                ["passed"] = null,
                ["evidence"] = string.Empty,
            });
        }

        return new JsonObject
        {
            ["schema"] = EvalSchemas.PortableResult,
            ["skill_name"] = skillName,
            ["iteration"] = iterationNumber,
            ["eval_id"] = evalId,
            ["eval_name"] = evalName,
            ["configuration"] = configuration,
            ["model"] = string.Empty,
            ["harness"] = string.Empty,
            ["executed_utc"] = string.Empty,
            ["output"] = string.Empty,
            ["output_files"] = new JsonArray(),
            ["transcript"] = string.Empty,
            ["shell_commands"] = new JsonArray(),
            ["files_read"] = new JsonArray(),
            ["files_written"] = new JsonArray(),
            ["stdout"] = string.Empty,
            ["stderr"] = string.Empty,
            ["exit_status"] = null,
            ["execution_status"] = "unrun",
            ["execution_run_id"] = string.Empty,
            ["execution_result_file"] = string.Empty,
            ["duration_seconds"] = null,
            ["total_tokens"] = null,
            ["tool_calls"] = null,
            ["turns"] = null,
            ["base_input_tokens"] = null,
            ["output_tokens"] = null,
            ["cache_read_tokens"] = null,
            ["cache_write_tokens"] = null,
            ["cache_write_1h_tokens"] = null,
            ["estimated_cost_usd"] = null,
            ["model_effort"] = string.Empty,
            ["isolation"] = new JsonObject
            {
                ["fresh_context"] = null,
                ["isolated_home"] = null,
                ["isolated_cwd"] = null,
                ["filesystem_sandbox"] = null,
                ["candidate_skill_exposed"] = null,
                ["transcript_captured"] = null,
            },
            ["grading"] = grading,
            ["notes"] = string.Empty,
        };
    }

    private static void AssertRunIsolation(string evalName, string skillName, string evalCaseDirectory, string skillHash, bool gitWorkspace)
    {
        var withSkillDir = Path.Combine(evalCaseDirectory, "with_skill");
        var withoutSkillDir = Path.Combine(evalCaseDirectory, "without_skill");
        var withRunJson = File.ReadAllText(Path.Combine(withSkillDir, "run.json"), EvalPaths.Utf8NoBom);
        var withoutRunJson = File.ReadAllText(Path.Combine(withoutSkillDir, "run.json"), EvalPaths.Utf8NoBom);
        EvalReadiness.AssertStagedDependencies(withSkillDir, withRunJson);
        EvalReadiness.AssertStagedDependencies(withoutSkillDir, withoutRunJson);

        var withRun = JsonNode.Parse(withRunJson)!.AsObject();
        var pinnedRepoPath = withRun["prerequisites"]?["repository"]?["path"]?.GetValue<string>();

        foreach (var configuration in new[] { "with_skill", "without_skill" })
        {
            var runDir = Path.Combine(evalCaseDirectory, configuration);
            var repoDir = Path.Combine(runDir, "repo");
            var homeDir = Path.Combine(runDir, "home");
            var promptPath = Path.Combine(runDir, "prompt.md");
            var runJsonPath = Path.Combine(runDir, "run.json");

            if (!Directory.Exists(repoDir)) throw new InvalidOperationException($"{evalName}/{configuration} is missing its materialized repo/.");
            foreach (var dir in Directory.EnumerateDirectories(repoDir, "*", SearchOption.AllDirectories))
            {
                var dirName = Path.GetFileName(dir);
                var insidePinned = !string.IsNullOrWhiteSpace(pinnedRepoPath)
                    && EvalPaths.IsPathInside(Path.Combine(runDir, pinnedRepoPath.Replace('/', Path.DirectorySeparatorChar)), dir);
                if (ForbiddenFixtureSegments.Contains(dirName) && !insidePinned)
                {
                    throw new InvalidOperationException($"{evalName}/{configuration} staged generated build state under repo/ ('{dirName}').");
                }

                var isPinnedGit = !string.IsNullOrWhiteSpace(pinnedRepoPath)
                    && string.Equals(Path.GetFullPath(dir), Path.GetFullPath(Path.Combine(runDir, pinnedRepoPath.Replace('/', Path.DirectorySeparatorChar), ".git")), StringComparison.OrdinalIgnoreCase);
                if (string.Equals(dirName, ".git", StringComparison.OrdinalIgnoreCase) && !gitWorkspace && !isPinnedGit)
                {
                    throw new InvalidOperationException($"{evalName}/{configuration} staged an unexpected .git directory.");
                }
            }

            if (gitWorkspace && !Directory.Exists(Path.Combine(repoDir, ".git")))
            {
                throw new InvalidOperationException($"{evalName}/{configuration} declared a git workspace but no .git was staged.");
            }

            if (!File.Exists(promptPath)) throw new InvalidOperationException($"{evalName}/{configuration} is missing prompt.md.");
            if (!File.Exists(runJsonPath)) throw new InvalidOperationException($"{evalName}/{configuration} is missing run.json.");
            if (!Directory.Exists(homeDir)) throw new InvalidOperationException($"{evalName}/{configuration} is missing its isolated home/.");

            var runManifest = EvalPaths.ReadJsonNode(runJsonPath).AsObject();
            if (runManifest["freshContextRequired"]?.GetValue<bool>() != true)
            {
                throw new InvalidOperationException($"{evalName}/{configuration} run.json must require fresh context.");
            }

            if (runManifest["filesystemIsolationRequired"]?.GetValue<bool>() != true || runManifest["isolatedHomeRequired"]?.GetValue<bool>() != true)
            {
                throw new InvalidOperationException($"{evalName}/{configuration} run.json must require the staged workspace boundary and isolated home.");
            }

            var runPathContract = EvalPaths.WithoutProperty(runManifest, "prerequisites").ToJsonString(EvalPaths.CompactJson);
            foreach (var needle in new[] { "skills/", ".agents", ".claude", ".codex", ".gemini", ":\\", ":/" })
            {
                if (configuration == "with_skill" && needle == "skills/") continue;
                if (runPathContract.Contains(needle, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException($"{evalName}/{configuration} run.json references '{needle}', which points outside the run package.");
                }
            }
        }

        var stagedSkillDirRel = withRun["skillDirectory"]?.GetValue<string>() ?? string.Empty;
        var stagedSkillRoot = Path.Combine(withSkillDir, stagedSkillDirRel.Replace('/', Path.DirectorySeparatorChar));
        if (!File.Exists(Path.Combine(stagedSkillRoot, "SKILL.md")))
        {
            throw new InvalidOperationException($"{evalName}/with_skill is missing the candidate skill (skill/{skillName}/SKILL.md).");
        }

        if (!string.Equals(EvalPaths.TreeSha256Hex(stagedSkillRoot), skillHash, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"{evalName}/with_skill staged a candidate skill that does not match the source revision.");
        }

        if (Directory.Exists(Path.Combine(withoutSkillDir, "skill")))
        {
            throw new InvalidOperationException($"{evalName}/without_skill must not contain a skill/ directory.");
        }

        if (File.Exists(Path.Combine(withoutSkillDir, "SKILL.md")))
        {
            throw new InvalidOperationException($"{evalName}/without_skill must not contain a SKILL.md.");
        }

        var withHash = EvalPaths.TreeSha256Hex(Path.Combine(withSkillDir, "repo"), [".git"]);
        var withoutHash = EvalPaths.TreeSha256Hex(Path.Combine(withoutSkillDir, "repo"), [".git"]);
        if (!string.Equals(withHash, withoutHash, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"{evalName} repositories differ between with_skill and without_skill; the only difference must be the skill.");
        }
    }

    private static void CopyFixtureRepo(string skillDirectory, List<(string EvalPath, string RepoRelative)> files, string repoDirectory, int evalId)
    {
        Directory.CreateDirectory(repoDirectory);
        foreach (var (evalPath, repoRel) in files)
        {
            AssertRepoRelativeIsSafe(repoRel);
            var source = Path.Combine(skillDirectory, evalPath.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(source))
            {
                throw new InvalidOperationException($"Missing fixture 'skills/*/{evalPath}' referenced by eval {evalId}.");
            }

            var destination = Path.Combine(repoDirectory, repoRel.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(source, destination, overwrite: true);
        }
    }

    private static async Task InitializeGitWorkspaceAsync(string repoDirectory, CancellationToken cancellationToken)
    {
        string[] identity = ["-c", "user.name=Eval Harness", "-c", "user.email=eval-harness@localhost", "-c", "commit.gpgsign=false", "-c", "core.autocrlf=false"];
        var env = new Dictionary<string, string>
        {
            ["GIT_AUTHOR_DATE"] = "2020-01-01T00:00:00Z",
            ["GIT_COMMITTER_DATE"] = "2020-01-01T00:00:00Z",
        };

        var init = await ChildProcess.RunAsync(
            new ChildProcessRequest("git", [.. identity, "init", "-b", "main", "--quiet", "--", repoDirectory], repoDirectory, env, TimeSpan.FromSeconds(30)),
            static (_, _) => { }, null, cancellationToken).ConfigureAwait(false);
        if (init.ExitCode != 0)
        {
            init = await ChildProcess.RunAsync(
                new ChildProcessRequest("git", [.. identity, "init", "--quiet", "--", repoDirectory], repoDirectory, env, TimeSpan.FromSeconds(30)),
                static (_, _) => { }, null, cancellationToken).ConfigureAwait(false);
            if (init.ExitCode != 0)
            {
                throw new InvalidOperationException($"git init failed while staging a workspace at '{repoDirectory}'.");
            }
        }

        _ = await ChildProcess.RunAsync(
            new ChildProcessRequest("git", [.. identity, "-C", repoDirectory, "add", "-A"], repoDirectory, env, TimeSpan.FromSeconds(30)),
            static (_, _) => { }, null, cancellationToken).ConfigureAwait(false);
        var commit = await ChildProcess.RunAsync(
            new ChildProcessRequest("git", [.. identity, "-C", repoDirectory, "commit", "-m", "Staged eval workspace", "--quiet"], repoDirectory, env, TimeSpan.FromSeconds(30)),
            static (_, _) => { }, null, cancellationToken).ConfigureAwait(false);
        if (commit.ExitCode != 0)
        {
            throw new InvalidOperationException($"git commit failed while staging a workspace at '{repoDirectory}'.");
        }

        _ = await ChildProcess.RunAsync(
            new ChildProcessRequest("git", [.. identity, "-C", repoDirectory, "tag", "v1.0.0"], repoDirectory, env, TimeSpan.FromSeconds(30)),
            static (_, _) => { }, null, cancellationToken).ConfigureAwait(false);
    }

    private static void CopyReportTool(string repoRoot, string iterationDirectory)
    {
        var source = Path.Combine(repoRoot, "scripts", "generate-eval-report.ps1");
        if (!File.Exists(source)) throw new InvalidOperationException($"Missing report tool '{source}'.");
        var destination = Path.Combine(iterationDirectory, ReportToolRelativePath.Replace('/', Path.DirectorySeparatorChar));
        var destinationDir = Path.GetDirectoryName(destination)!;
        Directory.CreateDirectory(destinationDir);
        File.Copy(source, destination, overwrite: true);

        var template = Path.Combine(repoRoot, "scripts", "eval-report-template.html");
        if (!File.Exists(template)) throw new InvalidOperationException($"Missing first-party eval report template '{template}'.");
        File.Copy(template, Path.Combine(destinationDir, "eval-report-template.html"), overwrite: true);
    }

    private static string ResolveSkillCreatorSourcePath(string repoRoot, string? requestedPath)
    {
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(requestedPath)) candidates.Add(requestedPath);
        var envPath = Environment.GetEnvironmentVariable("SKILL_CREATOR_PATH");
        if (!string.IsNullOrWhiteSpace(envPath)) candidates.Add(envPath);
        candidates.Add(Path.Combine(repoRoot, "skills", "skill-creator"));

        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(profile))
        {
            candidates.Add(Path.Combine(profile, ".agents", "skills", "skill-creator"));
            candidates.Add(Path.Combine(profile, ".claude", "skills", "skill-creator"));
            candidates.Add(Path.Combine(profile, ".gemini", "antigravity-cli", "skills", "skill-creator"));
        }

        foreach (var candidate in candidates)
        {
            if (SkillCreatorEvalFiles.All(rel => File.Exists(Path.Combine(candidate, rel.Replace('/', Path.DirectorySeparatorChar)))))
            {
                return Path.GetFullPath(candidate);
            }
        }

        throw new InvalidOperationException(
            $"Anthropic skill-creator eval assets were not found. Install skill-creator or set SKILL_CREATOR_PATH before preparing an eval package. Required files: {string.Join(", ", SkillCreatorEvalFiles)}.");
    }

    private static void CopySkillCreatorEvalTools(string iterationDirectory, string sourcePath)
    {
        var destinationRoot = Path.Combine(iterationDirectory, SkillCreatorToolRelativePath.Replace('/', Path.DirectorySeparatorChar));
        foreach (var relative in SkillCreatorEvalFiles)
        {
            var source = Path.Combine(sourcePath, relative.Replace('/', Path.DirectorySeparatorChar));
            var destination = Path.Combine(destinationRoot, relative.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(source, destination, overwrite: true);
        }
    }

    private static string CopyEvalRunnerTools(string repoRoot, string iterationDirectory)
    {
        var sourceRoot = Path.Combine(repoRoot, "scripts", "eval-runners");
        if (!Directory.Exists(sourceRoot)) throw new InvalidOperationException($"Missing Eval Runner protocol source '{sourceRoot}'.");

        var destinationRoot = Path.Combine(iterationDirectory, EvalRunnerToolRelativePath.Replace('/', Path.DirectorySeparatorChar));
        foreach (var file in Directory.EnumerateFiles(sourceRoot, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(sourceRoot, file).Replace('\\', '/');
            if (rel.StartsWith("tests/", StringComparison.OrdinalIgnoreCase) || rel.Contains("/tests/", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var destination = Path.Combine(destinationRoot, rel.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(file, destination, overwrite: true);
        }

        return destinationRoot;
    }

    /// <summary>
    /// Ships <c>eval-runner.cs</c> prebuilt in <c>cli/</c>, so package scripts start it with <c>dotnet</c> instead of
    /// building their own copy: the SDK caches a file-based app by path, and every package is a new path. One build of
    /// the repository source serves every package. The runtime configuration is written here because the SDK's copy
    /// records the absolute path of the source on this machine.
    /// </summary>
    private static async Task StageEvalRunnerAssemblyAsync(string repoRoot, string runnerToolsDirectory, CancellationToken cancellationToken)
    {
        var source = Path.Combine(repoRoot, "scripts", "eval-runners", "eval-runner.cs");
        var output = new StringBuilder();
        var gate = new Lock();
        string assembly;
        try
        {
            assembly = await FileBasedAppBuild.BuildAsync(
                source,
                line => { lock (gate) output.AppendLine(line); },
                EvalRunnerBuildTimeout,
                cancellationToken).ConfigureAwait(false);
        }
        catch (FileBasedAppBuildException ex)
        {
            throw new InvalidOperationException($"{ex.Message} {output}".TrimEnd(), ex);
        }

        var cli = Directory.CreateDirectory(Path.Combine(runnerToolsDirectory, EvalRunnerCliDirectory)).FullName;
        File.Copy(assembly, Path.Combine(cli, "eval-runner.dll"), overwrite: true);
        await File.WriteAllTextAsync(Path.Combine(cli, "eval-runner.runtimeconfig.json"), EvalRunnerRuntimeConfig, cancellationToken).ConfigureAwait(false);
    }

    private static void AssertPackageRunnerToolsIntegrity(string iterationDirectory, JsonObject manifest)
    {
        var declared = manifest["runner_tools_integrity"] as JsonObject;
        if (declared is null || !string.Equals(declared["schema"]?.GetValue<string>(), EvalSchemas.PackageTreeIntegrity, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("manifest.json does not declare the versioned package-local Eval Runner tool integrity record.");
        }

        var runnerToolsRel = manifest["runner_tools"]?.GetValue<string>() ?? string.Empty;
        var declaredPath = declared["path"]?.GetValue<string>() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(runnerToolsRel) || !string.Equals(declaredPath, runnerToolsRel, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("manifest.runner_tools_integrity.path does not match manifest.runner_tools.");
        }

        var runnerToolsPath = EvalPaths.ResolveContainedPath(iterationDirectory, runnerToolsRel, "runner_tools", "Directory");
        var actual = EvalPaths.GetPackageTreeIntegrity(runnerToolsPath);
        var declaredHash = declared["sha256"]?.GetValue<string>() ?? string.Empty;
        var declaredCount = EvalPaths.ReadInt(declared["file_count"], -1);
        if (!string.Equals(declaredHash, actual.Sha256, StringComparison.Ordinal) || declaredCount != actual.FileCount)
        {
            throw new InvalidOperationException(
                $"Package-local Eval Runner tools changed after preparation (expected hash {declaredHash}/{declaredCount} files, found {actual.Sha256}/{actual.FileCount} files). Requires a fresh package.");
        }
    }

    private static async Task AssertPackageRunnerIdentityAsync(string iterationDirectory, JsonObject manifest, string expectedRunner, CancellationToken cancellationToken)
    {
        var runnerToolsRel = manifest["runner_tools"]?.GetValue<string>() ?? string.Empty;
        var runnerToolsDir = EvalPaths.ResolveContainedPath(iterationDirectory, runnerToolsRel, "runner_tools", "Directory");
        var resolution = RunnerResolver.Resolve(expectedRunner, runnerToolsDir);
        var runnerRel = resolution["path"]?.GetValue<string>() ?? string.Empty;
        var runnerPath = EvalPaths.ResolveContainedPath(runnerToolsDir, runnerRel, "resolved runner path", "File");

        var probeEnv = EvalProbeEnvironment.CreateProbeEnvironment();

        var describeResult = await RunPwshProbeAsync(["-NoProfile", "-NonInteractive", "-File", runnerPath, "describe"], runnerToolsDir, probeEnv, TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
        if (describeResult.ExitCode != 0)
        {
            throw new InvalidOperationException($"Package-local runner '{expectedRunner}' descriptor failed: {describeResult.Stdout} {describeResult.Stderr}");
        }

        var descriptor = JsonNode.Parse(describeResult.Stdout)?.AsObject()
            ?? throw new InvalidOperationException($"Package-local runner '{expectedRunner}' returned invalid descriptor JSON.");
        var descriptorName = descriptor["name"]?.GetValue<string>() ?? string.Empty;
        if (!string.Equals(descriptorName, expectedRunner, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"Package-local runner descriptor name '{descriptorName}' does not match selected runner '{expectedRunner}'.");
        }
    }

    private static string BuildPackageReadme(
        string skillName,
        int iterationNumber,
        string iterationDirectory,
        List<JsonObject> manifestEvals,
        ExecutionSelection selection,
        EffectiveConcurrency effectiveConcurrency,
        int timeoutSeconds)
    {
        var maxScriptedUserTurns = ComputeMaxScriptedUserTurns(iterationDirectory, manifestEvals);
        var armCount = Math.Max(1, manifestEvals.Count * 2);
        var requestedConcurrency = Math.Max(1, effectiveConcurrency.Value);
        var executionBatches = Math.Max(1, (int)Math.Ceiling(armCount / (double)requestedConcurrency));
        const int runnerGraceSeconds = 30;
        var preflightTimeoutSeconds = EvalSchemas.PreflightTimeoutSeconds;
        var serialPreflightAllowanceSeconds = armCount * preflightTimeoutSeconds;
        var hasPrerequisites = manifestEvals.Any(e => e["has_prerequisites"]?.GetValue<bool>() == true);
        var longestChildAllowanceSeconds = (Math.Max(1, maxScriptedUserTurns) * Math.Max(1, timeoutSeconds))
            + EvalSchemas.GetExecutionOverheadAllowanceSeconds(selection.Runner, hasPrerequisites)
            + runnerGraceSeconds;
        var executionAllowanceSeconds = executionBatches * longestChildAllowanceSeconds;
        var phaseOneAllowanceSeconds = serialPreflightAllowanceSeconds + executionAllowanceSeconds + runnerGraceSeconds;

        var toolsDir = Path.Combine(iterationDirectory, EvalRunnerToolRelativePath.Replace('/', Path.DirectorySeparatorChar));
        var sb = new StringBuilder();
        sb.AppendLine($"# Eval package: {skillName} (iteration {iterationNumber})");
        sb.AppendLine();
        sb.AppendLine("Prepared by `scripts/prepare-skill-evals.ps1` in `codebeltnet/agentic`. Nothing in this package was executed. `execution-profile.json` selects the user-chosen Eval Runner, runner-native model, and limits; the external Eval Orchestrator follows the selected descriptor's `delegation.dispatch_owner`, using either orchestrator-owned native workers or runner-owned native transports, then grades and generates the report.");
        sb.AppendLine();
        sb.AppendLine($"Execution selection: runner={selection.Runner}; model={selection.Model}; timeout_seconds={timeoutSeconds}; concurrency={effectiveConcurrency.Value}; concurrency_source={effectiveConcurrency.Source}.");
        sb.AppendLine();
        sb.AppendLine("## What is here");
        sb.AppendLine();
        foreach (var entry in manifestEvals)
        {
            sb.AppendLine($"- `{entry["eval_name"]?.GetValue<string>()}/` - eval {EvalPaths.ReadInt(entry["eval_id"])}");
        }

        sb.AppendLine();
        sb.AppendLine("Each eval directory holds the grading key (`eval-metadata.json`), result stubs under `results/`, and two isolated run directories: `with_skill/` and `without_skill/`. A run directory holds `prompt.md`, a `run.json` contract, a `repo/` working tree materialized from the fixtures, an isolated `home/`, and - for `with_skill` only - a `skill/` directory with the candidate skill. The grading key and results sit outside both run directories, so a worker that stays within its run directory is never handed them.");
        sb.AppendLine("The package root also holds `execution-profile.json`, the package-local Eval Runner protocol and deterministic native-worker queue under `tools/eval-runners/`, and raw `execution-result.json` paths beside the existing result stubs. `run.json` defines what one blind arm must execute; the profile defines with what runner/model/configuration; the selected runner defines how its native worker is created.");
        sb.AppendLine();
        sb.AppendLine("## Orchestration topology");
        sb.AppendLine();
        sb.AppendLine("```text");
        sb.AppendLine("Eval Orchestrator");
        sb.AppendLine("    |");
        sb.AppendLine("    +-- Eval Worker -> one eval arm");
        sb.AppendLine("    +-- Eval Worker -> one eval arm");
        sb.AppendLine("    +-- Eval Worker -> one eval arm");
        sb.AppendLine("    +-- ...");
        sb.AppendLine("```");
        sb.AppendLine("The Eval Orchestrator coordinates and collects; it never executes an eval arm in its own model context. One arm equals one fresh native Eval Worker and one model-backed eval execution. With `dispatch_owner=orchestrator`, the native subagent/task is the worker; with `dispatch_owner=runner`, the runner process/thread is the worker and no outer model subagent is created. Independent workers must run concurrently up to `execution-profile.json.concurrency` when capacity permits; harness capacity is authoritative, so a rejected dispatch stays queued and is not an attempt. A serial result without persisted capacity-limit evidence fails the completion gate.");
        sb.AppendLine("The package also carries the exact Anthropic skill-creator assets used after execution under `tools/skill-creator`: `tools/skill-creator/agents/grader.md`, `tools/skill-creator/agents/comparator.md`, `tools/skill-creator/agents/analyzer.md`, `tools/skill-creator/references/schemas.md`, `tools/skill-creator/scripts/aggregate_benchmark.py`, and `tools/skill-creator/eval-viewer/generate_review.py` plus `tools/skill-creator/eval-viewer/viewer.html`.");
        sb.AppendLine();
        sb.AppendLine("## Isolation model");
        sb.AppendLine();
        sb.AppendLine("The package guarantees what a generator can: identical materialized repositories for both runs, the candidate skill staged only under `with_skill/skill/`, an empty isolated `home/` per run, and a `run.json` that names only paths inside the run directory. Fixture and skill hashes are recorded so you can prove what each worker received.");
        sb.AppendLine();
        sb.AppendLine("The harness must supply the rest at runtime: a fresh context per run, the run directory as the working and config root (working directory `repo/`, HOME `home/`), controlled candidate-skill exposure, prompt fidelity, and sufficient response capture. Because global skills, global config, the source repository, the paired run, and the grading key are never staged inside a run directory, a worker that stays within its run directory is not handed them. The selected runner enforces these controls - prompt wording alone does not - and reports strict confidence when it also proves hard filesystem confinement or pragmatic confidence when the mandatory controls hold without it. Hard filesystem confinement is an added confidence signal, not a prerequisite, so Windows and other hosts without a hard sandbox run in pragmatic mode.");
        sb.AppendLine();
        sb.AppendLine("## How to run");
        sb.AppendLine();
        sb.AppendLine(string.Format(
            CultureInfo.InvariantCulture,
            "Phase 1 allowance: {0} seconds ({1} arm(s) × {2}-second fixed model-free runner preflight timeout = {3}-second serial preflight allowance + {4}-second execution allowance across {5} batch(es) at concurrency {6}; each child allows {7} scripted user turn(s) × profile.timeout_seconds {8} + {9} seconds runner grace; + {10} seconds orchestration grace). For OpenCode, use the shell tool's explicit timeout setting with at least this value.",
            phaseOneAllowanceSeconds, armCount, preflightTimeoutSeconds, serialPreflightAllowanceSeconds,
            executionAllowanceSeconds, executionBatches, requestedConcurrency, maxScriptedUserTurns,
            timeoutSeconds, runnerGraceSeconds, runnerGraceSeconds));
        sb.AppendLine();
        sb.AppendLine($"1. Read `execution-profile.json` and the selected runner descriptor. If `runner` or `model` is missing or unsupported, fail clearly instead of guessing. For `delegation.dispatch_owner=runner`, invoke {Path.Combine(toolsDir, "invoke-runner-owned-arms.ps1")} exactly once with the caller shell/tool timeout set to at least the package-computed Phase 1 allowance. It performs all preflight, native dispatch, concurrency, terminal registration, timeout handling, and raw-evidence freezing. For `delegation.dispatch_owner=orchestrator`, use only the descriptor-declared native worker mechanism, then invoke {Path.Combine(toolsDir, "freeze-execution-evidence.ps1")} after every arm is terminal.");
        sb.AppendLine("2. A caller/tool timeout or interrupted conversation does not authorize rerunning Phase 1. Do not execute an arm in the parent context, create a second worker for a runner-owned arm, expose grading material during execution, or author/repair raw evidence. If Phase 1 reports incompatible or Phase 1/freezing fails, stop: the evaluation is incomplete and a fresh package/code fix is required. Never patch package-local runner code, delete orchestration state, delete execution results, delete or replace `execution-freeze.json`, rerun Phase 1, or manually broaden a capability check.");
        sb.AppendLine($"3. After the freeze succeeds, invoke {Path.Combine(toolsDir, "bridge-manifest-results.ps1")} with `-RequireComplete -RequireParallelDispatch` and add `-RequireNativeDelegation` when the selected descriptor has `dispatch_owner=runner`. Only after that deterministic bridge succeeds, give the grading key to the Grader. The Grader writes only the package-root `grading.json` grading-only artifact. It must not modify execution results, canonical non-grading fields, hashes, paths, telemetry, or orchestration state.");
        sb.AppendLine($"4. To display the authoritative grading skeleton, invoke {Path.Combine(toolsDir, "validate-eval-grading.ps1")} with `-ShowSkeleton`. After writing `grading.json`, invoke the same helper with `-IterationDirectory \"{iterationDirectory}\" -GradingPath \"grading.json\"` before finalization. Grading validation is retryable; finalization is not. Correct and rerun validation until it succeeds.");
        sb.AppendLine($"5. Invoke {Path.Combine(toolsDir, "finalize-eval-package.ps1")} exactly once, only after grading validation succeeds. It invokes the deterministic apply-eval-grading boundary, validates the frozen evidence, idempotent bridge, complete grading, and report outputs. Return only its machine-readable summary.");
        sb.AppendLine();
        sb.AppendLine("`RUN-THIS.prompt.md` is the external Eval Orchestrator handoff. It never executes an eval arm in its own model context. Same-session scripted interactions are allowed only when the selected runner proves that capability; paired runs receive identical deterministic turns. The package is complete only when the finalizer exits successfully.");
        sb.AppendLine();
        sb.AppendLine("A harness that cannot provide fresh, independent sessions with isolated working and config roots is incompatible with these evals. If the selected external process cannot write valid runner-produced execution results back into the package, the evaluation is incomplete and must fail closed. Only persisted runner-produced evidence at the manifest-declared paths may proceed to Phase 2.");
        sb.AppendLine();
        sb.AppendLine("A with_skill run on one model compared against a baseline on another measures both the model and the skill. That is not a skill-effectiveness result, so do not report it as one. If you do mix models, say so explicitly and treat the comparison as directional only.");
        sb.AppendLine();
        sb.AppendLine("## Report artifacts");
        sb.AppendLine();
        sb.AppendLine("The package bridge writes each `results/*.result.json` from the runner-produced execution result at its exact manifest-declared path. The external Grader authors only the package-root grading artifact; the deterministic application helper projects it onto canonical results without changing any other field:");
        sb.AppendLine();
        sb.AppendLine("- `model`, `harness` - what actually ran it, as specifically as you know");
        sb.AppendLine("- `executed_utc` - when");
        sb.AppendLine("- `output` - the produced output, or a summary plus paths in `output_files`");
        sb.AppendLine("- `transcript`, `shell_commands`, `files_read`, `files_written`, `exit_status`, `duration_seconds`, `total_tokens`, `tool_calls` - include the values the harness exposes; omit unavailable values rather than estimating them");
        sb.AppendLine("- Optional efficiency telemetry: `turns`, `base_input_tokens`, `output_tokens`, `cache_read_tokens`, `cache_write_tokens` or `cache_write_1h_tokens`, `estimated_cost_usd`, and `model_effort`. These are shown when recorded and never inferred from totals.");
        sb.AppendLine("- `isolation` - the guarantees the harness satisfied for this run; process-dependent assertions can only be graded from a run that captured the needed evidence");
        sb.AppendLine("- `grading.json` - schema `codebeltnet/agentic/eval-grading/1`, with exact assertion identities and only `passed` plus `evidence` decisions");
        sb.AppendLine("- `notes` - anything that would change how the result reads");
        sb.AppendLine();
        sb.AppendLine("The normal handoff finishes with these package-root artifacts:");
        sb.AppendLine();
        sb.AppendLine("```text");
        sb.AppendLine("report.html     first-party side-by-side review with paired outputs, grades, evidence, telemetry, and feedback");
        sb.AppendLine("skill-creator-report.html  exact Anthropic skill-creator static viewer for compatibility");
        sb.AppendLine("benchmark.json  Anthropic skill-creator machine-readable quality and runtime summary");
        sb.AppendLine("benchmark.md    Anthropic skill-creator human-readable benchmark summary");
        sb.AppendLine("```");
        sb.AppendLine();
        sb.AppendLine();
        sb.AppendLine("This workspace is temporary. Do not commit it to the repository unless someone explicitly asks for a checked-in example.");
        return sb.ToString();
    }

    private static int ComputeMaxScriptedUserTurns(string iterationDirectory, IReadOnlyList<JsonObject> manifestEvals)
    {
        var max = 1;
        foreach (var entry in manifestEvals)
        {
            var metadataRel = entry["metadata"]?.GetValue<string>() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(metadataRel)) continue;
            var metadataPath = Path.Combine(iterationDirectory, metadataRel.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(metadataPath)) continue;
            try
            {
                var doc = EvalPaths.ReadJsonNode(metadataPath).AsObject();
                var count = (doc["interaction"]?["turns"] as JsonArray)?.Count ?? 0;
                if (count > max) max = count;
            }
            catch
            {
            }
        }

        return max;
    }

    private static async Task<string?> ResolveBaseRefAsync(string repoRoot, string? requestedBase, CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(requestedBase))
        {
            var verify = await ChildProcess.RunAsync(
                new ChildProcessRequest("git", ["-C", repoRoot, "rev-parse", "--verify", "--quiet", $"{requestedBase}^{{commit}}"], repoRoot, Timeout: TimeSpan.FromSeconds(15)),
                static (_, _) => { }, null, cancellationToken).ConfigureAwait(false);
            if (verify.ExitCode != 0) throw new InvalidOperationException($"Unknown base ref '{requestedBase}'.");
            return requestedBase;
        }

        foreach (var candidate in new[] { "origin/main", "main" })
        {
            var verify = await ChildProcess.RunAsync(
                new ChildProcessRequest("git", ["-C", repoRoot, "rev-parse", "--verify", "--quiet", $"{candidate}^{{commit}}"], repoRoot, Timeout: TimeSpan.FromSeconds(15)),
                static (_, _) => { }, null, cancellationToken).ConfigureAwait(false);
            if (verify.ExitCode == 0) return candidate;
        }

        return null;
    }

    private static async Task<List<string>> GetChangedSkillNamesAsync(string repoRoot, string? baseRef, CancellationToken cancellationToken)
    {
        var paths = new List<string>();
        var statusLines = new List<string>();
        var status = await ChildProcess.RunAsync(
            new ChildProcessRequest("git", ["-C", repoRoot, "status", "--porcelain", "--untracked-files=all", "--", "skills"], repoRoot, Timeout: TimeSpan.FromSeconds(15)),
            (line, isErr) => { if (!isErr) statusLines.Add(line); }, null, cancellationToken).ConfigureAwait(false);
        if (status.ExitCode == 0)
        {
            foreach (var line in statusLines)
            {
                if (string.IsNullOrWhiteSpace(line) || line.Length < 4) continue;
                var entry = line[2..].Trim();
                var arrow = entry.IndexOf(" -> ", StringComparison.Ordinal);
                if (arrow >= 0)
                {
                    paths.Add(entry[..arrow].Trim('"'));
                    paths.Add(entry[(arrow + 4)..].Trim('"'));
                }
                else
                {
                    paths.Add(entry.Trim('"'));
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(baseRef))
        {
            var diffLines = new List<string>();
            var diff = await ChildProcess.RunAsync(
                new ChildProcessRequest("git", ["-C", repoRoot, "diff", "--name-only", $"{baseRef}...HEAD", "--", "skills"], repoRoot, Timeout: TimeSpan.FromSeconds(15)),
                (line, isErr) => { if (!isErr) diffLines.Add(line); }, null, cancellationToken).ConfigureAwait(false);
            if (diff.ExitCode == 0)
            {
                foreach (var line in diffLines)
                {
                    if (!string.IsNullOrWhiteSpace(line)) paths.Add(line.Trim('"'));
                }
            }
        }

        return paths
            .Select(p => p.Replace('\\', '/').Split('/'))
            .Where(seg => seg.Length >= 2 && seg[0] == "skills")
            .Select(seg => seg[1])
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(name => Directory.Exists(Path.Combine(repoRoot, "skills", name)))
            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static async Task<(int ExitCode, string Stdout, string Stderr)> RunPwshProbeAsync(
        IReadOnlyList<string> args,
        string workingDir,
        IReadOnlyDictionary<string, string> env,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var pwsh = EvalProbeEnvironment.ResolveExternalCommand("pwsh")?.FileName ?? "pwsh";
        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        var gate = new Lock();
        var outcome = await ChildProcess.RunAsync(
            new ChildProcessRequest(pwsh, args, workingDir, env, timeout, ClearEnvironment: true),
            (line, isErr) => { lock (gate) (isErr ? stderr : stdout).AppendLine(line); },
            null,
            cancellationToken).ConfigureAwait(false);
        if (outcome.Cancelled) throw new OperationCanceledException(cancellationToken);
        return (outcome.TimedOut ? 124 : outcome.ExitCode ?? 1, stdout.ToString(), stderr.ToString());
    }

    private static async Task<(int ExitCode, string Stdout, string Stderr)> RunPwshHelperAsync(
        IReadOnlyList<string> args,
        string workingDir,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var pwsh = EvalProbeEnvironment.ResolveExternalCommand("pwsh")?.FileName ?? "pwsh";
        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        var gate = new Lock();
        var outcome = await ChildProcess.RunAsync(
            new ChildProcessRequest(pwsh, args, workingDir, Environment: null, Timeout: timeout),
            (line, isErr) => { lock (gate) (isErr ? stderr : stdout).AppendLine(line); },
            null,
            cancellationToken).ConfigureAwait(false);
        if (outcome.Cancelled) throw new OperationCanceledException(cancellationToken);
        return (outcome.TimedOut ? 124 : outcome.ExitCode ?? 1, stdout.ToString(), stderr.ToString());
    }

    private static string FormatIsolationReport(JsonObject? isolation)
    {
        if (isolation is null) return "not reported";
        (string Key, string Field)[] flags =
        [
            ("fresh", "fresh_context"),
            ("home", "isolated_home"),
            ("cwd", "isolated_cwd"),
            ("fs", "filesystem_sandbox"),
            ("skill", "candidate_skill_exposed"),
            ("tx", "transcript_captured"),
        ];
        return string.Join(" ", flags.Select(f =>
        {
            var node = isolation[f.Field];
            var mark = node is null ? "?" : node.GetValue<bool>() ? "Y" : "N";
            return $"{f.Key}={mark}";
        }));
    }

    private static string FormatMetric(JsonNode? node)
    {
        if (node is null) return "-";
        var text = node.ToString();
        return string.IsNullOrWhiteSpace(text) ? "-" : text;
    }

    private static string GetFence(string content)
    {
        var longest = 0;
        foreach (Match m in BacktickRunPattern().Matches(content))
        {
            if (m.Length > longest) longest = m.Length;
        }

        return new string('`', Math.Max(3, longest + 1));
    }

    private static string GetFenceLanguage(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".cs" => "csharp",
        ".csproj" or ".props" or ".targets" or ".slnx" or ".xml" => "xml",
        ".cshtml" or ".razor" or ".html" => "html",
        ".css" => "css",
        ".js" => "javascript",
        ".json" => "json",
        ".md" => "markdown",
        ".ps1" or ".psm1" => "powershell",
        ".py" => "python",
        ".sh" => "bash",
        ".yml" or ".yaml" => "yaml",
        _ => "text",
    };

    private static JsonArray ToJsonArray(IEnumerable<string> values)
    {
        var arr = new JsonArray();
        foreach (var v in values) arr.Add(v);
        return arr;
    }

    private sealed record SkillInventoryItem(string RelativePath, string FullPath, long Bytes, bool Referenced, int Order);
    private sealed record PreparedFixture(string EvalPath, string RepoRelative, long Bytes, bool Inlined, string? SkipReason, string Language, string Content);
    private sealed record ObservedArm(string Model, int Graded, int Passed, int Total, bool TranscriptRecorded, bool ProcessEvidence, string IsolationReport, string Duration, string TotalTokens, string ToolCalls);
    private sealed record CollectedEvalRow(string EvalName, ObservedArm? WithSkill, ObservedArm? WithoutSkill, int Assertions);

    [GeneratedRegex(@"`+", RegexOptions.CultureInvariant)]
    private static partial Regex BacktickRunPattern();

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex WhitespacePattern();

    [GeneratedRegex(@"[^a-z0-9]+", RegexOptions.CultureInvariant)]
    private static partial Regex NonSlugPattern();

    [GeneratedRegex(@"(^|/)(bin|obj|__pycache__)/", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex IgnoredSkillSegmentPattern();

    [GeneratedRegex(@"^iteration-(\d+)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex IterationNamePattern();

    [GeneratedRegex(@"\A---\r?\n.*?\r?\n---\r?\n(?<body>.*)\z", RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex FrontmatterBodyPattern();

    [GeneratedRegex(@"\A---\r?\n(?<frontmatter>.*?)\r?\n---\r?\n", RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex FrontmatterOnlyPattern();

    [GeneratedRegex(@"^\s*name\s*:\s*(?<value>.+?)\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex FrontmatterNamePattern();

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._-]*$", RegexOptions.CultureInvariant)]
    private static partial Regex CandidateSkillNamePattern();
}
