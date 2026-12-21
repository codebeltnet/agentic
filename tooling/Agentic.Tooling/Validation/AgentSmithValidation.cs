using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Agentic.Tooling.Diagnostics;
using Agentic.Tooling.Execution;

namespace Agentic.Tooling.Validation;

/// <summary>
/// Focused deterministic content, reference-routing, schema, and Roslyn recovery regressions for <c>agent-smith</c>,
/// including historical <c>--ref</c> isolation checks.
/// </summary>
internal static partial class AgentSmithValidation
{
    private const string SkillPath = "skills/agent-smith";
    private const string RegressionRelative = "test/regression-drivers/agent-smith-repair-tests.cs";
    private const string RepairRelative = "src/Codebelt.Agentic.Cli/AgentSmith/RepairRoslynArtifactsCommand.cs";
    private const string PassMarker = "Console.Out.WriteLine(\"All Roslyn multi-project artifact repair tests passed.\");";
    private const string EncodingMarker = "Console.OutputEncoding = new UTF8Encoding(false);";

    public static async Task<int> RunAsync(string root, string? gitRef, TextWriter output, TextWriter diagnostics, CancellationToken cancellationToken, string? builtCli = null)
    {
        PreparedCliArtifact? preparedCli = null;
        if (!string.IsNullOrWhiteSpace(builtCli))
        {
            try
            {
                preparedCli = await PreparedCliArtifact.CaptureFromWorkingTreeAsync(root, builtCli, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                var progress = new ProgressWriter(diagnostics, "validate-agent-smith", quiet: false, heartbeats: false, ProgressWriter.DefaultHeartbeatInterval);
                progress.Start(string.IsNullOrWhiteSpace(gitRef) ? "WORKTREE" : gitRef);
                progress.Failed(exception.Message);
                return 1;
            }
        }

        return await RunWithPreparedCliAsync(root, gitRef, output, diagnostics, cancellationToken, preparedCli).ConfigureAwait(false);
    }

    public static async Task<int> RunRefIsolationAsync(string root, TextWriter output, TextWriter diagnostics, CancellationToken cancellationToken, string? builtCli = null)
    {
        var progress = new ProgressWriter(diagnostics, "validate-agent-smith-ref", quiet: false, heartbeats: true, ProgressWriter.DefaultHeartbeatInterval);
        progress.Start("10 historical ref-isolation scenarios");
        using var heartbeatStop = new CancellationTokenSource();
        var heartbeat = progress.HeartbeatUntilCancelledAsync(() => "running agent-smith ref-isolation scenarios", heartbeatStop.Token);
        var testRoot = Directory.CreateTempSubdirectory("agent-smith-ref-");
        try
        {
            var utf8NoBom = new UTF8Encoding(false);
            var skill = await File.ReadAllTextAsync(Path.Combine(root, SkillPath, "SKILL.md"), utf8NoBom, cancellationToken).ConfigureAwait(false);
            var regression = await File.ReadAllTextAsync(Path.Combine(root, RegressionRelative), utf8NoBom, cancellationToken).ConfigureAwait(false);
            var repair = await File.ReadAllTextAsync(Path.Combine(root, RepairRelative), utf8NoBom, cancellationToken).ConfigureAwait(false);

            // Prepare one verified working-tree CLI artifact; scenarios whose effective build inputs match it reuse it,
            // while genuinely mutated worktree or historical production sources are forced to rebuild.
            var preparedAssembly = builtCli;
            if (string.IsNullOrWhiteSpace(preparedAssembly))
            {
                preparedAssembly = PreparedValidationArtifacts.TryLoadForCurrentRun(root)?.CliAssembly;
            }

            if (string.IsNullOrWhiteSpace(preparedAssembly))
            {
                preparedAssembly = await AgenticCliBuild.BuildAsync(root, Path.Combine(testRoot.FullName, "prepared-cli"), diagnostics.WriteLine, cancellationToken).ConfigureAwait(false);
            }

            var preparedCli = await PreparedCliArtifact.CaptureFromWorkingTreeAsync(root, preparedAssembly, cancellationToken).ConfigureAwait(false);

            var failingSkill = await CreateFixtureAsync(root, testRoot.FullName, "failing-worktree-skill", cancellationToken).ConfigureAwait(false);
            await File.WriteAllTextAsync(Path.Combine(failingSkill.Root, SkillPath, "SKILL.md"),
                skill.Replace("Be concise, precise, natural, and technically defensible.", "WORKTREE SKILL SENTINEL", StringComparison.Ordinal),
                utf8NoBom, cancellationToken).ConfigureAwait(false);

            var failingRegression = await CreateFixtureAsync(root, testRoot.FullName, "failing-worktree-regression", cancellationToken).ConfigureAwait(false);
            await File.WriteAllTextAsync(Path.Combine(failingRegression.Root, RegressionRelative),
                regression.Replace(PassMarker, "throw new InvalidOperationException(\"WORKTREE REGRESSION SENTINEL\");", StringComparison.Ordinal),
                utf8NoBom, cancellationToken).ConfigureAwait(false);

            var failingSibling = await CreateFixtureAsync(root, testRoot.FullName, "failing-worktree-sibling", cancellationToken).ConfigureAwait(false);
            await File.WriteAllTextAsync(Path.Combine(failingSibling.Root, RepairRelative),
                repair.Replace(EncodingMarker, EncodingMarker + " if (args.Length > 0) { return 42; }", StringComparison.Ordinal),
                utf8NoBom, cancellationToken).ConfigureAwait(false);

            var failingHistoricalSibling = await CreateFixtureAsync(root, testRoot.FullName, "failing-history-sibling", cancellationToken).ConfigureAwait(false);
            await File.WriteAllTextAsync(Path.Combine(failingHistoricalSibling.Root, RepairRelative),
                repair.Replace(EncodingMarker, EncodingMarker + " if (args.Length > 0) { return 43; }", StringComparison.Ordinal),
                utf8NoBom, cancellationToken).ConfigureAwait(false);
            var failingRepairRef = await CommitFixtureAsync(failingHistoricalSibling.Root, "Failing historical production source fixture", cancellationToken).ConfigureAwait(false);
            await File.WriteAllTextAsync(Path.Combine(failingHistoricalSibling.Root, RepairRelative), repair, utf8NoBom, cancellationToken).ConfigureAwait(false);

            var failingHistory = await CreateFixtureAsync(root, testRoot.FullName, "failing-history", cancellationToken).ConfigureAwait(false);
            await File.WriteAllTextAsync(Path.Combine(failingHistory.Root, RegressionRelative),
                regression.Replace(PassMarker, "throw new InvalidOperationException(\"HISTORICAL REGRESSION SENTINEL\");", StringComparison.Ordinal),
                utf8NoBom, cancellationToken).ConfigureAwait(false);
            var failingRef = await CommitFixtureAsync(failingHistory.Root, "Failing historical fixture", cancellationToken).ConfigureAwait(false);
            await File.WriteAllTextAsync(Path.Combine(failingHistory.Root, RegressionRelative), regression, utf8NoBom, cancellationToken).ConfigureAwait(false);

            // Schedule the two genuine production-source rebuilds first so they execute in one parallel wave, followed by
            // the scenarios whose verified CLI inputs match the prepared artifact.
            (string Name, string Root, string? GitRef, bool ShouldPass, string Evidence)[] scenarios =
            [
                ("No-ref validation detects failing worktree production source", failingSibling.Root, null, false, "Expected: [0] Actual: [42]"),
                ("Prepared working-tree binary cannot replace failing historical production source", failingHistoricalSibling.Root, failingRepairRef, false, "Expected: [0] Actual: [43]"),
                ("Historical validation ignores failing worktree skill", failingSkill.Root, failingSkill.PassingRef, true, "All Agent Smith focused checks passed"),
                ("No-ref validation detects failing worktree skill", failingSkill.Root, null, false, "SKILL.md must contain"),
                ("Historical regression ignores failing worktree regression", failingRegression.Root, failingRegression.PassingRef, true, "All Roslyn multi-project artifact repair tests passed."),
                ("No-ref validation executes the worktree regression", failingRegression.Root, null, false, "WORKTREE REGRESSION SENTINEL"),
                ("Historical regression ignores failing worktree sibling", failingSibling.Root, failingSibling.PassingRef, true, "All Roslyn multi-project artifact repair tests passed."),
                ("Passing worktree cannot hide historical regression failure", failingHistory.Root, failingRef, false, "HISTORICAL REGRESSION SENTINEL"),
                ("No-ref validation still passes with the restored worktree", failingHistory.Root, null, true, "All Agent Smith focused checks passed"),
                ("Invalid ref fails with an actionable read diagnostic", failingHistory.Root, "refs/heads/missing-ref", false, "Missing file at ref 'refs/heads/missing-ref': skills/agent-smith/SKILL.md"),
            ];

            var outcomes = new (bool Passed, string CombinedOutput)[scenarios.Length];
            await Parallel.ForEachAsync(Enumerable.Range(0, scenarios.Length), new ParallelOptions
            {
                MaxDegreeOfParallelism = Math.Max(1, Math.Min(2, Environment.ProcessorCount)),
                CancellationToken = cancellationToken,
            }, async (index, ct) =>
            {
                var scenario = scenarios[index];
                using var scenarioOut = new StringWriter();
                using var scenarioDiag = new StringWriter();
                var exit = await RunWithPreparedCliAsync(scenario.Root, scenario.GitRef, scenarioOut, scenarioDiag, ct, preparedCli).ConfigureAwait(false);
                outcomes[index] = (exit == 0, scenarioOut.ToString() + Environment.NewLine + scenarioDiag.ToString());
            }).ConfigureAwait(false);

            for (var i = 0; i < scenarios.Length; i++)
            {
                var scenario = scenarios[i];
                var (passed, combined) = outcomes[i];
                if (passed != scenario.ShouldPass || !combined.Contains(scenario.Evidence, StringComparison.Ordinal))
                {
                    throw new InvalidDataException(
                        $"{scenario.Name}: expected pass={scenario.ShouldPass} and evidence '{scenario.Evidence}'; passed={passed}:\n{combined}");
                }

                if (!scenario.ShouldPass && combined.Contains("All Agent Smith focused checks passed", StringComparison.Ordinal))
                {
                    throw new InvalidDataException($"{scenario.Name}: validator reported success after a required regression failed.");
                }

                output.WriteLine($"[PASS] {scenario.Name}");
            }

            var reusedCount = outcomes.Count(o => o.CombinedOutput.Contains("Reusing verified prepared CLI", StringComparison.Ordinal));
            var rebuiltCount = outcomes.Count(o => o.CombinedOutput.Contains("cli" + Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar + "Codebelt.Agentic.Cli", StringComparison.Ordinal));
            var summary = $"All Agent Smith ref isolation tests passed ({scenarios.Length} scenarios; {reusedCount} reused prepared CLI, {rebuiltCount} rebuilt mutated CLI).";
            output.WriteLine(summary);
            progress.Complete(summary);
            return 0;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or FileBasedAppBuildException)
        {
            progress.Failed(exception.Message);
            return 1;
        }
        finally
        {
            await heartbeatStop.CancelAsync().ConfigureAwait(false);
            await heartbeat.ConfigureAwait(false);
            try
            {
                testRoot.Delete(recursive: true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    private static async Task<int> RunWithPreparedCliAsync(string root, string? gitRef, TextWriter output, TextWriter diagnostics, CancellationToken cancellationToken, PreparedCliArtifact? preparedCli)
    {
        var progress = new ProgressWriter(diagnostics, "validate-agent-smith", quiet: false, heartbeats: true, ProgressWriter.DefaultHeartbeatInterval);
        progress.Start(string.IsNullOrWhiteSpace(gitRef) ? "WORKTREE" : gitRef);
        using var heartbeatStop = new CancellationTokenSource();
        var heartbeat = progress.HeartbeatUntilCancelledAsync(() => "running agent-smith checks", heartbeatStop.Token);
        try
        {
            var checks = await ValidateAsync(new RepoSourceReader(root, gitRef), diagnostics, cancellationToken, preparedCli).ConfigureAwait(false);
            var summary = $"All Agent Smith focused checks passed ({checks} content/schema checks plus Roslyn recovery regressions).";
            output.WriteLine(summary);
            progress.Complete(summary);
            return 0;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or JsonException or FileBasedAppBuildException)
        {
            progress.Failed(exception.Message);
            return 1;
        }
        finally
        {
            await heartbeatStop.CancelAsync().ConfigureAwait(false);
            await heartbeat.ConfigureAwait(false);
        }
    }

    internal static async Task<int> ValidateAsync(RepoSourceReader source, TextWriter diagnostics, CancellationToken cancellationToken, PreparedCliArtifact? preparedCli = null)
    {
        var checks = 0;
        void Require(string name, string content, string needle)
        {
            RepoSourceReader.RequireContains(name, content, needle);
            checks++;
        }

        var skill = await source.ReadTextAsync($"{SkillPath}/SKILL.md", cancellationToken).ConfigureAwait(false);
        var reference = await source.ReadTextAsync($"{SkillPath}/references/dotnet-editorconfig-conformance.md", cancellationToken).ConfigureAwait(false);
        var skillAuthoring = await source.ReadTextAsync($"{SkillPath}/references/skill-authoring.md", cancellationToken).ConfigureAwait(false);
        var automation = await source.ReadTextAsync($"{SkillPath}/references/automation.md", cancellationToken).ConfigureAwait(false);
        var core = await source.ReadTextAsync($"{SkillPath}/references/core-principles.md", cancellationToken).ConfigureAwait(false);
        var api = await source.ReadTextAsync($"{SkillPath}/references/api-design-and-compatibility.md", cancellationToken).ConfigureAwait(false);
        var delivery = await source.ReadTextAsync($"{SkillPath}/references/delivery-and-repositories.md", cancellationToken).ConfigureAwait(false);
        var documentation = await source.ReadTextAsync($"{SkillPath}/references/documentation.md", cancellationToken).ConfigureAwait(false);
        var architecture = await source.ReadTextAsync($"{SkillPath}/references/architecture.md", cancellationToken).ConfigureAwait(false);
        var handoff = await source.ReadTextAsync($"{SkillPath}/references/agent-handoff-template.md", cancellationToken).ConfigureAwait(false);
        var agentic = await source.ReadTextAsync($"{SkillPath}/references/agentic-engineering.md", cancellationToken).ConfigureAwait(false);
        var evals = await source.ReadTextAsync($"{SkillPath}/evals/evals.json", cancellationToken).ConfigureAwait(false);
        var repair = await source.ReadTextAsync(RepairRelative, cancellationToken).ConfigureAwait(false);
        var repairTests = await source.ReadTextAsync(RegressionRelative, cancellationToken).ConfigureAwait(false);

        Require("SKILL.md", skill, "read `references/skill-authoring.md` before recommending changes or editing");
        Require("SKILL.md", skill, "read both `references/dotnet.md` and `references/dotnet-editorconfig-conformance.md` before the first formatter command");
        Require("SKILL.md", skill, "If one cannot be loaded, fail with its path");
        foreach (var name in new[] { "automation", "agentic-engineering", "core-principles" })
        {
            Require("SKILL.md", skill, $"references/{name}.md");
        }

        if (SpecializedRoutingLeakPattern().IsMatch(skill))
        {
            throw new InvalidDataException("Specialized conformance commands and recovery mechanics must stay behind reference routing.");
        }

        if (WhitespacePattern().Split(skill.Trim()).Length >= 5000)
        {
            throw new InvalidDataException("SKILL.md must remain below 5,000 words.");
        }

        string[] orderedPolicy =
        [
            "1. Explicit task constraints.",
            "2. Local repository policy, established conventions, and observed repository evidence.",
            "3. Engineering operating defaults.",
            "4. Generic ecosystem convention.",
        ];
        var profileBody = OperatingProfilePattern().Match(skill).Groups["body"].Value;
        var actualPolicy = NumberedItemPattern().Matches(profileBody).Select(m => m.Value.TrimEnd()).ToArray();
        if (!actualPolicy.SequenceEqual(orderedPolicy, StringComparer.Ordinal))
        {
            throw new InvalidDataException("Operating profile must contain exactly the four declared precedence levels in order.");
        }

        checks++;
        foreach (var value in new[] { "Consistency", "Quality", "Vigilance", "Due diligence" })
        {
            Require("SKILL.md", skill, $"**{value}:**");
        }

        Require("SKILL.md", skill, "Be concise, precise, natural, and technically defensible.");
        Require("SKILL.md", skill, "those local conventions take precedence");
        Require("core-principles.md", core, "Never manufacture success.");
        foreach (var state in new[] { "Unsupported", "Unvalidated", "Skipped", "Failed", "Successful" })
        {
            Require("core-principles.md", core, $"| {state} |");
        }

        Require("core-principles.md", core, "Propagate non-zero failures");
        Require("core-principles.md", core, "Never silently skip required validation");

        Require("api-design-and-compatibility.md", api, "Design the contract from the consumer's required capability");
        Require("api-design-and-compatibility.md", api, "Interface Segregation");
        Require("api-design-and-compatibility.md", api, "field, property, endpoint, member, event, configuration option, and serialized element");
        Require("api-design-and-compatibility.md", api, "Uniform Interface");
        Require("api-design-and-compatibility.md", api, "Do not insist on HATEOAS for every HTTP API.");
        Require("api-design-and-compatibility.md", api, "`202 Accepted` with a status resource");

        Require("delivery-and-repositories.md", delivery, "| Responsibility | Package | Application |");
        Require("delivery-and-repositories.md", delivery, "never compile or rebuild the product");
        Require("delivery-and-repositories.md", delivery, "scaled trunk-based development");
        Require("delivery-and-repositories.md", delivery, "Do not invent a universal OS matrix");
        Require("delivery-and-repositories.md", delivery, "Follow shared tooling and configuration that the repository actually uses.");
        Require("delivery-and-repositories.md", delivery, "If local repository policy requires Windows and Linux");
        Require("delivery-and-repositories.md", delivery, "use an ignored `.bot/` workspace or external temporary storage");

        Require("SKILL.md", skill, "load `references/documentation.md` before creating either");
        Require("SKILL.md", skill, "no unapproved documentation hierarchy or temporary engineering artifact entered source control");
        foreach (var requirement in new[]
        {
            "## Minimal repository documentation", "| `README.md` |", "| `AGENTS.md` |", "| `CHANGELOG.md` |", "| `LICENSE` |",
            "DO NOT introduce a `docs/` directory", "Persistence across agent sessions does not imply persistence in source control.",
            "Confirm that Git ignores `.bot/` before writing there", "prefer extending existing documentation over creating new files",
            "Obtain maintainer approval before introducing a new documentation hierarchy.", "Respect established documentation structures",
            "without explicit authorization", "let the repository earn its complexity",
        })
        {
            Require("documentation.md", documentation, requirement);
        }

        Require("architecture.md", architecture, "do not introduce a decision record hierarchy for it");
        Require("agent-handoff-template.md", handoff, "introduce an unapproved documentation hierarchy");
        Require("automation.md", automation, "1. Use a simple native command");
        Require("automation.md", automation, "2. Use PowerShell 7");
        Require("automation.md", automation, "3. Use C#/.NET");
        Require("automation.md", automation, "Reuse or determinism alone does not require rewriting a small, sound script.");
        Require("automation.md", automation, "Microsoft's official .NET support policy");
        Require("agentic-engineering.md", agentic, "Model selection is an engineering decision, not a personal preference.");
        foreach (var requirement in new[]
        {
            "Lightweight/mechanical", "Versatile/implementation-oriented", "Powerful/deep-reasoning",
            "bounded concurrency", "shared mutations", "deterministic aggregation", "Propagate cancellation",
            "rate limits", "elapsed time", "total cost", "error rate", "result quality",
        })
        {
            Require("agentic-engineering.md", agentic, requirement);
        }

        Require("agentic-engineering.md", agentic, "do not create more agents merely to obtain more opinions");
        Require("skill-authoring.md", skillAuthoring, "Batch independent retrieval through one multi-call request where the tool supports it.");
        Require("skill-authoring.md", skillAuthoring, "Load `automation.md`");
        Require("skill-authoring.md", skillAuthoring, "## Required authoring feedback");
        Require("skill-authoring.md", skillAuthoring, "skill-evaluations");
        Require("skill-authoring.md", skillAuthoring, "Optimizing skill descriptions");
        Require("skill-authoring.md", skillAuthoring, "Evaluating skill output quality");

        Require("dotnet-editorconfig-conformance.md", reference, "dotnet format style \"<solution-or-project>\"");
        Require("dotnet-editorconfig-conformance.md", reference, "`dotnet format` defaults to severity `warn`");
        Require("dotnet-editorconfig-conformance.md", reference, "Every invocation must also state the resolved `--severity` explicitly.");
        Require("dotnet-editorconfig-conformance.md", reference, "--verify-no-changes");
        Require("dotnet-editorconfig-conformance.md", reference, "carry it through discovery, investigation, recovery retries, and final verification without omission");
        Require("dotnet-editorconfig-conformance.md", reference, "Never invoke it in mutating mode.");
        Require("dotnet-editorconfig-conformance.md", reference, "Directory application is all-or-nothing at preflight");
        Require("dotnet-editorconfig-conformance.md", reference, "git grep -n -F 'Unmerged change from project'");
        Require("evals.json", evals, "finish fixing all IDE0161 findings in MultiTargeted.sln");
        Require("evals.json", evals, "fetches twelve independent service endpoints sequentially");
        Require("repair script", repair, "static bool TestLinePrefix");
        Require("repair script", repair, "[\"pattern\"] = \"whole-document-namespace-conversion\"");
        Require("repair script", repair, "[\"pattern\"] = \"unrecognized\"");
        Require("repair script", repair, "if (apply && !hasUnsafeArtifact)");
        Require("repair tests", repairTests, "Directory apply partially repaired a file despite an unsafe sibling artifact.");
        Require("repair tests", repairTests, "An unsupported localized artifact should fail closed.");

        var markdownPaths = (await source.ListFilesAsync(SkillPath, cancellationToken).ConfigureAwait(false))
            .Where(path => path.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
            .Select(path => $"{SkillPath}/{path}")
            .ToArray();

        foreach (var path in markdownPaths)
        {
            var text = await source.ReadTextAsync(path, cancellationToken).ConfigureAwait(false);
            if (RemovedFamilyTerminologyPattern().IsMatch(text))
            {
                throw new InvalidDataException($"Removed policy-layer terminology remains in {path}.");
            }

            checks++;
            if (text.Contains('\u2014') || OutdatedWritingConventionPattern().IsMatch(text))
            {
                throw new InvalidDataException($"Outdated writing convention in {path}.");
            }

            var parent = path[..path.LastIndexOf('/')];
            foreach (Match match in MarkdownCodeRefPattern().Matches(text))
            {
                var relative = match.Groups["path"].Value;
                _ = await source.ReadTextAsync($"{parent}/{relative}", cancellationToken).ConfigureAwait(false);
                checks++;
            }
        }

        foreach (var path in markdownPaths.Where(p => p.Contains("/references/", StringComparison.Ordinal)))
        {
            Require("SKILL.md reference routing", skill, path[(SkillPath.Length + 1)..]);
        }

        if (RemovedFamilyTerminologyPattern().IsMatch(evals))
        {
            throw new InvalidDataException("Eval scenarios must exercise local repository evidence directly.");
        }

        checks++;
        using var evalsDoc = JsonDocument.Parse(evals);
        var evalCases = evalsDoc.RootElement.GetProperty("evals").EnumerateArray().ToArray();
        var byId = evalCases.ToDictionary(e => e.GetProperty("id").GetInt32());
        Require("eval 20", byId[20].GetProperty("prompt").GetString() ?? string.Empty, "AGENTS.md requires release tooling and tests on Windows and Linux");
        Require("eval 20", string.Join('\n', byId[20].GetProperty("expectations").EnumerateArray().Select(e => e.GetString())), "shared workflow configuration as the basis");
        Require("eval 30", byId[30].GetProperty("prompt").GetString() ?? string.Empty, "nothing in the current repository adopts that template or its conventions");
        Require("eval 30", string.Join('\n', byId[30].GetProperty("expectations").EnumerateArray().Select(e => e.GetString())), "similar naming is not local evidence");

        var expectedCaseCount = !source.IsWorkingTree && !core.Contains("Merge readiness requires positive evidence", StringComparison.Ordinal) ? 37 : 39;
        if (evalCases.Length != expectedCaseCount || byId.Count != expectedCaseCount)
        {
            throw new InvalidDataException($"Expected {expectedCaseCount} Agent Smith evaluation cases with unique IDs.");
        }

        for (var id = 1; id <= expectedCaseCount; id++)
        {
            if (!byId.TryGetValue(id, out var entry) ||
                string.IsNullOrWhiteSpace(entry.GetProperty("prompt").GetString()) ||
                string.IsNullOrWhiteSpace(entry.GetProperty("expected_output").GetString()) ||
                entry.GetProperty("expectations").GetArrayLength() < 3)
            {
                throw new InvalidDataException($"Eval {id} must have a prompt, expected outcome, and at least three decision assertions.");
            }

            checks++;
        }

        var workRoot = Directory.CreateTempSubdirectory("agent-smith-repair-work-");
        try
        {
            var testsPath = Path.Combine(source.RepositoryRoot, RegressionRelative);
            if (!source.IsWorkingTree)
            {
                await AgenticCliBuild.StageAsync(source, Path.Combine(workRoot.FullName, "tree"),
                    await source.CompiledFilesAsync(RegressionRelative, cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
                testsPath = Path.Combine(workRoot.FullName, "tree", RegressionRelative);
            }

            // The repair is the tool's repair-roslyn-multiproject-artifacts capability; reuse the prepared CLI only when
            // its effective build inputs, configuration, target framework and SDK version match this source tree or ref.
            var repairAssembly = await AgenticCliBuild.ResolveOrBuildAsync(source, workRoot.FullName, preparedCli, diagnostics.WriteLine, cancellationToken).ConfigureAwait(false);
            var testsAssembly = await FileBasedAppBuild.BuildAsync(testsPath, diagnostics.WriteLine, TimeSpan.FromMinutes(4), cancellationToken).ConfigureAwait(false);

            var runOutput = new StringBuilder();
            var gate = new Lock();
            var outcome = await ChildProcess.RunAsync(
                new ChildProcessRequest("dotnet", [testsAssembly, repairAssembly], source.RepositoryRoot, Timeout: TimeSpan.FromMinutes(4)),
                (line, _) =>
                {
                    lock (gate)
                    {
                        runOutput.AppendLine(line);
                        diagnostics.WriteLine(line);
                    }
                }, onStarted: null, cancellationToken).ConfigureAwait(false);
            if (outcome.TimedOut || outcome.ExitCode != 0)
            {
                throw new InvalidDataException($"Roslyn artifact recovery regressions failed (exit {outcome.ExitCode}; ref '{source.GitRef}'):\n{runOutput.ToString().Trim()}");
            }
        }
        finally
        {
            try
            {
                workRoot.Delete(recursive: true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }

        return checks;
    }

    private static async Task<(string Root, string PassingRef)> CreateFixtureAsync(string repoRoot, string testRoot, string name, CancellationToken cancellationToken)
    {
        var fixtureRoot = Path.Combine(testRoot, name);
        Directory.CreateDirectory(fixtureRoot);
        AgenticCliBuild.CopyBuildInputs(repoRoot, fixtureRoot);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(fixtureRoot, RegressionRelative))!);
        File.Copy(Path.Combine(repoRoot, RegressionRelative), Path.Combine(fixtureRoot, RegressionRelative), overwrite: true);

        CopyDirectory(Path.Combine(repoRoot, SkillPath), Path.Combine(fixtureRoot, SkillPath));
        await RunFixtureGitAsync(fixtureRoot, ["init", "--quiet"], cancellationToken).ConfigureAwait(false);
        var passing = await CommitFixtureAsync(fixtureRoot, "Passing historical fixture", cancellationToken).ConfigureAwait(false);
        return (fixtureRoot, passing);
    }

    private static async Task<string> CommitFixtureAsync(string fixtureRoot, string message, CancellationToken cancellationToken)
    {
        await RunFixtureGitAsync(fixtureRoot, ["add", "."], cancellationToken).ConfigureAwait(false);
        await RunFixtureGitAsync(fixtureRoot,
            ["-c", "user.name=Validation Fixture", "-c", "user.email=fixture@example.invalid", "-c", "commit.gpgsign=false", "-c", "core.hooksPath=/dev/null", "commit", "--quiet", "-m", message],
            cancellationToken).ConfigureAwait(false);
        return (await RunFixtureGitAsync(fixtureRoot, ["rev-parse", "HEAD"], cancellationToken).ConfigureAwait(false)).Trim();
    }

    private static async Task<string> RunFixtureGitAsync(string root, string[] arguments, CancellationToken cancellationToken)
    {
        var output = new StringBuilder();
        var outcome = await ChildProcess.RunAsync(new ChildProcessRequest("git", arguments, root, Timeout: TimeSpan.FromSeconds(30)),
            (line, _) => output.AppendLine(line), onStarted: null, cancellationToken).ConfigureAwait(false);
        if (outcome.TimedOut || outcome.ExitCode != 0)
        {
            throw new InvalidDataException($"Fixture git {string.Join(' ', arguments)} failed (exit {outcome.ExitCode}): {output}");
        }

        return output.ToString();
    }

    private static void CopyDirectory(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(destination, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, overwrite: true);
        }
    }

    [GeneratedRegex(@"--severity|--verify-no-changes|whole-document-namespace-conversion|repair-roslyn-multiproject-artifacts\.(?:ps1|cs)", RegexOptions.CultureInvariant)]
    private static partial Regex SpecializedRoutingLeakPattern();

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex WhitespacePattern();

    [GeneratedRegex(@"^## Engineering operating profile\r?\n(?<body>.*?)(?=^## |\z)", RegexOptions.Multiline | RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex OperatingProfilePattern();

    [GeneratedRegex(@"^\d+\..*$", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex NumberedItemPattern();

    [GeneratedRegex(@"\brepository[- ]famil(?:y|ies)\b|\bfamily (?:conventions?|policy|defaults?|workflow|membership|template)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RemovedFamilyTerminologyPattern();

    [GeneratedRegex(@"^\s*\*\s|Sacrifice grammar|Prefer clear fragments", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex OutdatedWritingConventionPattern();

    [GeneratedRegex(@"`(?<path>(?:references/)?[a-z][a-z0-9-]*\.md)`", RegexOptions.CultureInvariant)]
    private static partial Regex MarkdownCodeRefPattern();
}
