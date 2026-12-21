using System.Text.Json;
using System.Text.RegularExpressions;
using Agentic.Tooling.Packaging;
using Codebelt.Agentic.Cli.WorkflowConventions;

namespace Agentic.Tooling.Validation;

/// <summary>
/// Structural, metadata, executable, authorization, and security contract checks for repo-managed skills
/// in the <c>Templates</c> suite. Behavioral verification lives in xUnit tests under <c>test/</c>.
/// </summary>
internal static partial class SkillContractsValidation
{
    public static async Task RegisterPreScaffoldAsync(
        RepoSourceReader source,
        Func<string, Func<Task>, Task> checkAsync,
        CancellationToken cancellationToken)
    {
        await checkAsync("dotnet-csrun source fixtures and published example stay coherent",
            () => ValidateDotnetCsrunAsync(source, cancellationToken)).ConfigureAwait(false);
        await checkAsync("git-remote-release keeps CLI commands, isolation, and co-author contracts",
            () => ValidateGitRemoteReleaseAsync(source, cancellationToken)).ConfigureAwait(false);
        await checkAsync("dotnet-nuget-update skill documents the .NET tool without legacy scripts",
            () => ValidateDotnetNuGetUpdateSkillAsync(source, cancellationToken)).ConfigureAwait(false);
    }

    public static async Task RegisterPostPolicyAsync(
        RepoSourceReader source,
        Func<string, Func<Task>, Task> checkAsync,
        CancellationToken cancellationToken)
    {
        await checkAsync("dotnet-test keeps Codebelt xUnit assets, form fields, and fixture hygiene",
            () => ValidateDotnetTestAsync(source, cancellationToken)).ConfigureAwait(false);
        await checkAsync("dotnet-remote-testing keeps required references, exit-code table, and form contract",
            () => ValidateDotnetRemoteTestingAsync(source, cancellationToken)).ConfigureAwait(false);
        await checkAsync("dotnet-segregated-assets keeps its deployment assets, container security, and CI workflow contracts",
            () => ValidateDotnetSegregatedAssetsAsync(source, cancellationToken)).ConfigureAwait(false);
        await checkAsync("Every vendored helper copy matches its canonical source",
            () => VendoredSourceValidation.VerifyAsync(source, cancellationToken)).ConfigureAwait(false);
        await checkAsync("Every file-based app rolls forward to newer major runtimes",
            () => RepositoryPoliciesValidation.ValidateFileBasedAppRollForwardAsync(source, cancellationToken)).ConfigureAwait(false);
        await checkAsync("dotnet-benchmark keeps CLI commands, template placeholders, and fixture hygiene",
            () => ValidateDotnetBenchmarkContractAsync(source, cancellationToken)).ConfigureAwait(false);
        await checkAsync("Agent Smith keeps word-count budget, reference routing, and eval schema contracts",
            () => ValidateAgentSmithAsync(source, cancellationToken)).ConfigureAwait(false);
        await checkAsync("Strong-name skill enforces confirmation gate and scripted confirmation evals",
            () => ValidateStrongNameSigningAsync(source, cancellationToken)).ConfigureAwait(false);
        await checkAsync("Git visual commits skill enforces routing, CLI validation, identity, and trailer locks",
            () => ValidateGitVisualCommitsLocksAsync(source, cancellationToken)).ConfigureAwait(false);
        await checkAsync("Git visual squash summary shares commit-language reference and CLI summary validator",
            () => ValidateGitVisualSquashSummaryAsync(source, cancellationToken)).ConfigureAwait(false);
        await checkAsync("Git keep a changelog skill keeps CLI commands, confirmation gate, and version-transition contract",
            () => ValidateGitKeepAChangelogAsync(source, cancellationToken)).ConfigureAwait(false);
        await checkAsync("Git summary skills preserve final-state and package-coverage invariants",
            () => ValidateGitSummarySkillsAsync(source, cancellationToken)).ConfigureAwait(false);
        await checkAsync("Git remote PR routing and deterministic CLI verbs stay integrated",
            () => ValidateGitRemotePrAsync(source, cancellationToken)).ConfigureAwait(false);
        await checkAsync("Git remote protect skill keeps distinct lifecycle commands and safety invariants",
            () => ValidateGitRemoteProtectAsync(source, cancellationToken)).ConfigureAwait(false);
    }

    internal static async Task ValidateGitVisualCommitsLocksAsync(RepoSourceReader source, CancellationToken cancellationToken)
    {
        var skill = await source.ReadTextAsync("skills/git-visual-commits/SKILL.md", cancellationToken).ConfigureAwait(false);
        _ = await source.ReadTextAsync("skills/git-visual-commits/references/commit-language.md", cancellationToken).ConfigureAwait(false);
        var groupingExamplesName = "git-visual-commits/SKILL.md";
        var groupingExamples = skill;
        if (source.IsWorkingTree || skill.Contains("references/grouping-examples.md", StringComparison.Ordinal))
        {
            groupingExamplesName = "git-visual-commits/references/grouping-examples.md";
            groupingExamples = await source.ReadTextAsync("skills/" + groupingExamplesName, cancellationToken).ConfigureAwait(false);
            RepoSourceReader.RequireContains("git-visual-commits/SKILL.md", skill, "[grouping-examples.md](references/grouping-examples.md)");
        }

        var agents = await source.ReadTextAsync("AGENTS.md", cancellationToken).ConfigureAwait(false);

        foreach (var needle in new[]
        {
            "-- validate-commit subject --subject",
            "-- validate-commit trailers --message",
            "--allow-verified-co-authors",
            "trailers --commit HEAD",
            "Never silently downgrade a requested `git bot commit` to `git commit`.",
            "references/commit-language.md",
        })
        {
            RepoSourceReader.RequireContains("git-visual-commits/SKILL.md", skill, needle);
        }

        RepoSourceReader.RequireNotContains("git-visual-commits/SKILL.md", skill, "### Allowed Prefixes");
        RepoSourceReader.RequireNotContains("git-visual-commits/SKILL.md", skill, "### Emoji Selection");
        RepoSourceReader.RequireContains(groupingExamplesName, groupingExamples, ".nuget/*/PackageReleaseNotes.txt");

        RepoSourceReader.RequireContains("AGENTS.md", agents, "### Commit Skill Routing");
        RepoSourceReader.RequireContains("AGENTS.md", agents, "git-visual-commits");
    }

    private static async Task ValidateDotnetCsrunAsync(RepoSourceReader source, CancellationToken cancellationToken)
    {
        var skill = await source.ReadTextAsync("skills/dotnet-csrun/SKILL.md", cancellationToken).ConfigureAwait(false);
        using var fixtureJson = JsonDocument.Parse(await source.ReadTextAsync("skills/dotnet-csrun/evals/files/console.json", cancellationToken).ConfigureAwait(false));
        var fixtureSource = fixtureJson.RootElement.GetProperty("source").GetString() ?? string.Empty;
        var published = CsrunPublishedSourcePattern().Match(skill).Groups[1].Value;
        RepoSourceReader.RequireNormalizedEqual(published, fixtureSource, "dotnet-csrun published source differs from its console fixture.");

        foreach (Match link in MarkdownLinkPattern().Matches(skill))
        {
            var path = link.Groups[1].Value;
            if (!path.Contains("://", StringComparison.Ordinal))
            {
                _ = await source.ReadTextAsync($"skills/dotnet-csrun/{path}", cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private static async Task ValidateGitRemoteReleaseAsync(RepoSourceReader source, CancellationToken cancellationToken)
    {
        const string cli = AgenticCliVersion.CommandPrefix;
        var skill = await source.ReadTextAsync("skills/git-remote-release/SKILL.md", cancellationToken).ConfigureAwait(false);
        RepoSourceReader.RequireContains("git-remote-release/SKILL.md", skill, $"{cli} collect-release-evidence collect <owner/repo> <previous-ref> <current-ref>");
        RepoSourceReader.RequireContains("git-remote-release/SKILL.md", skill, $"{cli} collect-release-evidence verify");
        RepoSourceReader.RequireNotContains("git-remote-release/SKILL.md", skill, "or the repository's ignored `.bot/` directory");
        RepoSourceReader.RequireNotContains("git-remote-release/SKILL.md", skill, "An unmapped trailer retains its recorded name in Sources");
    }

    private static async Task ValidateDotnetNuGetUpdateSkillAsync(RepoSourceReader source, CancellationToken cancellationToken)
    {
        const string cli = AgenticCliVersion.CommandPrefix;
        var skill = await source.ReadTextAsync("skills/dotnet-nuget-update/SKILL.md", cancellationToken).ConfigureAwait(false);
        RepoSourceReader.RequireContains("dotnet-nuget-update/SKILL.md", skill, $"{cli} nuget-update audit \"<repo-root>\"");
        RepoSourceReader.RequireNotContains("dotnet-nuget-update/SKILL.md", skill, ".ps1");
    }

    private static async Task ValidateDotnetTestAsync(RepoSourceReader source, CancellationToken cancellationToken)
    {
        var skill = await source.ReadTextAsync("skills/dotnet-test/SKILL.md", cancellationToken).ConfigureAwait(false);
        var forms = await source.ReadTextAsync("skills/dotnet-test/FORMS.md", cancellationToken).ConfigureAwait(false);
        var modernization = await source.ReadTextAsync("skills/dotnet-test/references/xunit-v3-modernization.md", cancellationToken).ConfigureAwait(false);
        var evals = await source.ReadTextAsync("skills/dotnet-test/evals/evals.json", cancellationToken).ConfigureAwait(false);
        var fixtureFiles = await source.ListFilesAsync("skills/dotnet-test/evals/files", cancellationToken).ConfigureAwait(false);

        foreach (var api in new[]
        {
            "WebApplicationTestFactory.Create<TEntryPoint>",
            "WebApplicationTest<TEntryPoint, ManagedWebApplicationFixture<TEntryPoint>>",
            "ApplicationTestFactory.Create<TEntryPoint>",
            "ApplicationTest<TEntryPoint, ManagedApplicationFixture<TEntryPoint>>",
            "--expected-web-pattern",
            "--expected-application-pattern",
        })
        {
            RepoSourceReader.RequireContains("dotnet-test/SKILL.md", skill, api);
        }

        foreach (var field in new[] { "### project_selection", "### operation_mode", "### test_role", "### host_ownership" })
        {
            RepoSourceReader.RequireContains("dotnet-test/FORMS.md", forms, field);
        }

        RepoSourceReader.RequireContains("dotnet-test/xunit-v3-modernization.md", modernization, "<UseMicrosoftTestingPlatformRunner>true</UseMicrosoftTestingPlatformRunner>");

        using var evalDocument = JsonDocument.Parse(evals);
        var evalCount = evalDocument.RootElement.GetProperty("evals").GetArrayLength();
        if (evalCount < 8)
        {
            throw new InvalidDataException($"dotnet-test must define at least 8 eval scenarios; found {evalCount}");
        }

        if (fixtureFiles.Any(file => BinObjSegmentPattern().IsMatch(file)))
        {
            throw new InvalidDataException("dotnet-test eval fixtures must not include bin/ or obj/ paths");
        }

        foreach (var asset in new[]
        {
            "skills/dotnet-test/assets/unit/BehaviorTest.cs",
            "skills/dotnet-test/assets/web/FocusedWebApplicationTest.cs",
            "skills/dotnet-test/assets/web/SharedWebApplicationTest.cs",
            "skills/dotnet-test/assets/application/FocusedApplicationTest.cs",
            "skills/dotnet-test/assets/application/SharedApplicationTest.cs",
            "skills/dotnet-test/assets/bootstrapper/console/Program.cs",
            "skills/dotnet-test/assets/bootstrapper/console/Startup.cs",
            "skills/dotnet-test/assets/bootstrapper/worker/Program.cs",
            "skills/dotnet-test/assets/bootstrapper/worker/Startup.cs",
            "skills/dotnet-test/assets/bootstrapper/worker/Worker.cs",
            "skills/dotnet-test/assets/bootstrapper/console-minimal/Program.cs",
            "skills/dotnet-test/assets/bootstrapper/worker-minimal/Program.cs",
            "skills/dotnet-test/assets/bootstrapper/web-minimal/Program.cs",
            "skills/dotnet-test/references/unit-tests.md",
            "skills/dotnet-test/references/web-functional-tests.md",
            "skills/dotnet-test/references/application-functional-tests.md",
            "skills/dotnet-test/references/bootstrapper-hosts.md",
            "skills/dotnet-test/references/migration-invariants.md",
        })
        {
            _ = await source.ReadTextAsync(asset, cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task ValidateDotnetRemoteTestingAsync(RepoSourceReader source, CancellationToken cancellationToken)
    {
        const string cli = AgenticCliVersion.CommandPrefix;
        const string root = "skills/dotnet-remote-testing";
        foreach (var relative in new[] { "evals/evals.json", "references/testenvironments-json.md", "references/release-discovery.md", "references/docker-execution.md" })
        {
            if (!await source.ExistsAsync($"{root}/{relative}", cancellationToken).ConfigureAwait(false))
            {
                throw new InvalidDataException($"Missing required dotnet-remote-testing file: {relative}");
            }
        }

        var skill = await source.ReadTextAsync($"{root}/SKILL.md", cancellationToken).ConfigureAwait(false);
        RepoSourceReader.RequireContains("dotnet-remote-testing/SKILL.md", skill, $"{cli} remote-test");
        RepoSourceReader.RequireContains("dotnet-remote-testing/SKILL.md", skill, "testenvironments.json");

        for (var code = 0; code <= 16; code++)
        {
            RepoSourceReader.RequireMatch("dotnet-remote-testing/SKILL.md exit-code table", skill, $@"(?m)^\|\s*`{code}`\s*\|");
        }

        var forms = await source.ReadTextAsync($"{root}/FORMS.md", cancellationToken).ConfigureAwait(false);
        var project = Regex.Match(forms, @"^### project\s*(?<body>.*?)(?=^### |\z)", RegexOptions.Multiline | RegexOptions.Singleline).Groups["body"].Value;
        RepoSourceReader.RequireContains("dotnet-remote-testing/FORMS.md project field", project, "- **choices:**");
    }

    private static async Task ValidateDotnetSegregatedAssetsAsync(RepoSourceReader source, CancellationToken cancellationToken)
    {
        const string cli = AgenticCliVersion.CommandPrefix;
        const string root = "skills/dotnet-segregated-assets";
        foreach (var relative in new[]
        {
            "SKILL.md", "FORMS.md", "evals/evals.json",
            "references/app-vs-cdn.md", "references/local-development.md", "references/production-image.md", "references/static-web-assets-guardrail.md",
            "assets/Dockerfile", "assets/LocalDevelopment.Dockerfile", "assets/Assets.Dockerfile", "assets/compose.assets.yml", "assets/.dockerignore",
            "assets/docker-compose.dcproj", "assets/launchSettings.json", "assets/LocalPublishTarget.targets", "assets/ci-artifact-jobs.yml", "assets/ci-pipeline.yml",
        })
        {
            if (!await source.ExistsAsync($"{root}/{relative}", cancellationToken).ConfigureAwait(false))
            {
                throw new InvalidDataException($"Missing required dotnet-segregated-assets file: {relative}");
            }
        }

        var skill = await source.ReadTextAsync($"{root}/SKILL.md", cancellationToken).ConfigureAwait(false);
        var forms = await source.ReadTextAsync($"{root}/FORMS.md", cancellationToken).ConfigureAwait(false);
        var appVsCdn = await source.ReadTextAsync($"{root}/references/app-vs-cdn.md", cancellationToken).ConfigureAwait(false);
        var production = await source.ReadTextAsync($"{root}/references/production-image.md", cancellationToken).ConfigureAwait(false);

        RepoSourceReader.RequireContains("dotnet-segregated-assets/SKILL.md", skill, $"{cli} segregate-assets");
        RepoSourceReader.RequireContains("dotnet-segregated-assets/SKILL.md", skill, $"{cli} validate-workflows --repo-root <root>");

        var layout = await source.ReadTextAsync($"{root}/evals/files/cuemon-app/Views/Shared/_Layout.cshtml", cancellationToken).ConfigureAwait(false);
        foreach (var stale in new[] { "app-href", "cdn-src", "app-src", "cdn-href", "app-image", "cdn-image" })
        {
            if (appVsCdn.Contains(stale, StringComparison.OrdinalIgnoreCase) || layout.Contains(stale, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"dotnet-segregated-assets guidance or its Cuemon fixture uses the stale tag-helper syntax '{stale}'.");
            }
        }

        foreach (var vendor in new[] { "azure-pipelines", "gitlab-ci", "Jenkinsfile", "bitbucket-pipelines", "circleci", "teamcity" })
        {
            if (production.Contains(vendor, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"references/production-image.md branches into another CI vendor: {vendor}");
            }
        }

        foreach (var field in new[] { "### cdn_equivalent", "### visual_studio_compose", "### web_host_port" })
        {
            RepoSourceReader.RequireContains("dotnet-segregated-assets/FORMS.md", forms, field);
        }

        foreach (var dockerfile in new[] { "Dockerfile", "LocalDevelopment.Dockerfile" })
        {
            var text = await source.ReadTextAsync($"{root}/assets/{dockerfile}", cancellationToken).ConfigureAwait(false);
            RepoSourceReader.RequireContains($"assets/{dockerfile}", text, "COPY --chown=65532:65532 artifacts/publish/ .");
            RepoSourceReader.RequireContains($"assets/{dockerfile}", text, "dhi.io/aspnetcore:");
            foreach (var forbidden in new[] { "dotnet/sdk", "dotnet publish", "dotnet build", "dotnet restore", "adduser", "addgroup", "mcr.microsoft.com" })
            {
                if (text.Contains(forbidden, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException($"assets/{dockerfile} must copy a published artifact, not build or customize the image: {forbidden}");
                }
            }
        }

        RepoSourceReader.RequireContains("assets/Assets.Dockerfile", await source.ReadTextAsync($"{root}/assets/Assets.Dockerfile", cancellationToken).ConfigureAwait(false),
            "FROM codebeltnet/web-cdn-origin:2.0.0");
        var compose = await source.ReadTextAsync($"{root}/assets/compose.assets.yml", cancellationToken).ConfigureAwait(false);
        foreach (var needle in new[] { "web-app:", "app-assets:", "com.microsoft.visual-studio.project-name: \"\"", "read_only: true", "no-new-privileges:true", "LocalDevelopment.Dockerfile", "Assets.Dockerfile" })
        {
            RepoSourceReader.RequireContains("assets/compose.assets.yml", compose, needle);
        }

        RepoSourceReader.RequireNotContains("assets/compose.assets.yml", compose, "version:");
        RepoSourceReader.RequireNotContains("assets/compose.assets.yml", compose, "networks:");
        if (Regex.IsMatch(await source.ReadTextAsync($"{root}/assets/.dockerignore", cancellationToken).ConfigureAwait(false), @"(?m)^\s*(\*\*/)?artifacts"))
        {
            throw new InvalidDataException("assets/.dockerignore must not exclude artifacts/, which the image copies.");
        }

        var ciPipeline = await source.ReadTextAsync($"{root}/assets/ci-pipeline.yml", cancellationToken).ConfigureAwait(false);
        var ciJobs = await source.ReadTextAsync($"{root}/assets/ci-artifact-jobs.yml", cancellationToken).ConfigureAwait(false);
        var ciMap = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["{ProjectDirectory}"] = "src/Acme.WebApp",
            ["{ProjectName}"] = "Acme.WebApp",
            ["{WebImageName}"] = "acme-webapp",
            ["{AssetImageName}"] = "acme-webapp-assets",
        };
        var renderedPipeline = RepoSourceReader.ApplyReplacements(ciPipeline, ciMap);
        var renderedArtifactJobs = "name: CI\non:\n  workflow_dispatch:\njobs:\n" + RepoSourceReader.ApplyReplacements(ciJobs, ciMap);
        var ciReport = WorkflowConventionsValidator.ValidateFiles([
            ($"{root}/assets/ci-pipeline.yml", renderedPipeline),
            ($"{root}/assets/ci-artifact-jobs.yml", renderedArtifactJobs),
        ]);
        if (!ciReport.Passed)
        {
            throw new InvalidDataException("dotnet-segregated-assets CI workflow templates failed naming validation:\n" +
                string.Join('\n', ciReport.Violations.Select(v => $"{v.File}:{v.Line}: [{v.Rule}] {v.Message}")));
        }
    }

    private static async Task ValidateDotnetBenchmarkContractAsync(RepoSourceReader source, CancellationToken cancellationToken)
    {
        const string cli = AgenticCliVersion.CommandPrefix;
        var skill = await source.ReadTextAsync("skills/dotnet-benchmark/SKILL.md", cancellationToken).ConfigureAwait(false);
        var forms = await source.ReadTextAsync("skills/dotnet-benchmark/FORMS.md", cancellationToken).ConfigureAwait(false);
        var runnerPreflight = await source.ReadTextAsync("skills/dotnet-benchmark/references/runner-preflight.md", cancellationToken).ConfigureAwait(false);
        var comparison = await source.ReadTextAsync("skills/dotnet-benchmark/assets/comparison-benchmark.cs", cancellationToken).ConfigureAwait(false);
        var operation = await source.ReadTextAsync("skills/dotnet-benchmark/assets/operation-benchmark.cs", cancellationToken).ConfigureAwait(false);
        var program = await source.ReadTextAsync("skills/dotnet-benchmark/assets/benchmark-program.cs", cancellationToken).ConfigureAwait(false);
        var fixtureFiles = await source.ListFilesAsync("skills/dotnet-benchmark/evals/files", cancellationToken).ConfigureAwait(false);

        RepoSourceReader.RequireContains("dotnet-benchmark/SKILL.md", skill, $"{cli} check-benchmark-requirements --repo-root \"<repo-root>\"");
        RepoSourceReader.RequireContains("dotnet-benchmark/FORMS.md", forms, "### candidate_plan_confirmation");
        RepoSourceReader.RequireContains("runner-preflight.md", runnerPreflight, $"{cli} check-benchmark-requirements --repo-root \"<repo-root>\" --benchmark-type <Namespace.TypeBenchmark>");

        foreach (var placeholder in new[] { "public class Program", "return c{RUNTIME_JOBS};", "{RUNTIME_USINGS}", "{RUNTIME_SETUP}" })
        {
            RepoSourceReader.RequireContains("benchmark-program.cs", program, placeholder);
        }

        RepoSourceReader.RequireContains("comparison-benchmark.cs", comparison, "{EQUIVALENCE_CHECK}");
        RepoSourceReader.RequireContains("comparison-benchmark.cs", comparison, "Baseline = true");
        RepoSourceReader.RequireNotContains("operation-benchmark.cs measured method",
            operation.Replace("// Do not add Baseline = true merely to produce a ratio column.", string.Empty, StringComparison.Ordinal),
            "Baseline = true");

        if (fixtureFiles.Any(file => BenchmarkArtifactsSegmentPattern().IsMatch(file)))
        {
            throw new InvalidDataException("dotnet-benchmark eval fixtures must not include obj/, bin/, or BenchmarkDotNet.Artifacts paths");
        }
    }

    internal static async Task ValidateAgentSmithAsync(RepoSourceReader source, CancellationToken cancellationToken)
    {
        const string skillPath = "skills/agent-smith";
        var skill = await source.ReadTextAsync($"{skillPath}/SKILL.md", cancellationToken).ConfigureAwait(false);
        var evals = await source.ReadTextAsync($"{skillPath}/evals/evals.json", cancellationToken).ConfigureAwait(false);

        if (WhitespacePattern().Split(skill.Trim()).Length >= 5000)
        {
            throw new InvalidDataException("agent-smith SKILL.md must remain below 5,000 words.");
        }

        var markdownPaths = (await source.ListFilesAsync(skillPath, cancellationToken).ConfigureAwait(false))
            .Where(path => path.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
            .Select(path => $"{skillPath}/{path}")
            .ToArray();

        foreach (var path in markdownPaths)
        {
            var text = await source.ReadTextAsync(path, cancellationToken).ConfigureAwait(false);
            if (RemovedFamilyTerminologyPattern().IsMatch(text))
            {
                throw new InvalidDataException($"Removed policy-layer terminology remains in {path}.");
            }

            var parent = path[..path.LastIndexOf('/')];
            foreach (Match match in MarkdownCodeRefPattern().Matches(text))
            {
                var relative = match.Groups["path"].Value;
                _ = await source.ReadTextAsync($"{parent}/{relative}", cancellationToken).ConfigureAwait(false);
            }
        }

        foreach (var path in markdownPaths.Where(p => p.Contains("/references/", StringComparison.Ordinal)))
        {
            RepoSourceReader.RequireContains("agent-smith SKILL.md reference routing", skill, path[(skillPath.Length + 1)..]);
        }

        if (RemovedFamilyTerminologyPattern().IsMatch(evals))
        {
            throw new InvalidDataException("agent-smith eval scenarios must exercise local repository evidence directly.");
        }

        using var evalsDoc = JsonDocument.Parse(evals);
        var evalCases = evalsDoc.RootElement.GetProperty("evals").EnumerateArray().ToArray();
        var seenIds = new HashSet<int>();
        foreach (var entry in evalCases)
        {
            var id = entry.GetProperty("id").GetInt32();
            if (!seenIds.Add(id) ||
                string.IsNullOrWhiteSpace(entry.GetProperty("prompt").GetString()) ||
                string.IsNullOrWhiteSpace(entry.GetProperty("expected_output").GetString()) ||
                entry.GetProperty("expectations").GetArrayLength() < 3)
            {
                throw new InvalidDataException($"Agent Smith eval {id} must have a unique ID, prompt, expected outcome, and at least three assertions.");
            }
        }
    }

    private static async Task ValidateStrongNameSigningAsync(RepoSourceReader source, CancellationToken cancellationToken)
    {
        var skill = await source.ReadTextAsync("skills/dotnet-strong-name-signing/SKILL.md", cancellationToken).ConfigureAwait(false);
        var evals = await source.ReadTextAsync("skills/dotnet-strong-name-signing/evals/evals.json", cancellationToken).ConfigureAwait(false);

        RepoSourceReader.RequireContains("dotnet-strong-name-signing/SKILL.md", skill, "default: 1024");
        RepoSourceReader.RequireNotContains("dotnet-strong-name-signing/SKILL.md", skill, "default: 4096");

        using var document = JsonDocument.Parse(evals);
        var byId = document.RootElement.GetProperty("evals").EnumerateArray()
            .ToDictionary(e => e.GetProperty("id").GetInt32());
        if (!byId.TryGetValue(1, out var eval1) || !byId.TryGetValue(2, out var eval2) || !byId.TryGetValue(3, out var eval3))
        {
            throw new InvalidDataException("dotnet-strong-name-signing evals must define eval ids 1, 2, and 3.");
        }

        foreach (var (id, eval) in new[] { (1, eval1), (2, eval2) })
        {
            var interaction = eval.GetProperty("interaction");
            var turns = interaction.GetProperty("turns").EnumerateArray().ToArray();
            if (!string.Equals(interaction.GetProperty("mode").GetString(), "scripted", StringComparison.Ordinal) ||
                turns.Length != 2 ||
                !string.Equals(turns[1].GetProperty("role").GetString(), "user", StringComparison.Ordinal))
            {
                throw new InvalidDataException($"Strong-name eval {id} must retain its 2-turn scripted confirmation interaction.");
            }
        }

        if (eval3.TryGetProperty("interaction", out _))
        {
            throw new InvalidDataException("Strong-name eval 3 must not add a synthetic confirmation interaction to its informational scenario.");
        }
    }

    private static async Task ValidateGitVisualSquashSummaryAsync(RepoSourceReader source, CancellationToken cancellationToken)
    {
        var skill = await source.ReadTextAsync("skills/git-visual-squash-summary/SKILL.md", cancellationToken).ConfigureAwait(false);
        var commitLanguage = await source.ReadTextAsync("skills/git-visual-squash-summary/references/commit-language.md", cancellationToken).ConfigureAwait(false);
        var commitLanguageCommits = await source.ReadTextAsync("skills/git-visual-commits/references/commit-language.md", cancellationToken).ConfigureAwait(false);

        if (!string.Equals(commitLanguage, commitLanguageCommits, StringComparison.Ordinal))
        {
            throw new InvalidDataException("git-visual commit-language references must stay byte-for-byte identical");
        }

        RepoSourceReader.RequireContains("git-visual-squash-summary/SKILL.md", skill, $"{AgenticCliVersion.CommandPrefix} validate-commit summary --line");
        RepoSourceReader.RequireNotContains("git-visual-squash-summary/SKILL.md", skill, "check the same rules by hand");
    }

    internal static async Task ValidateGitKeepAChangelogAsync(RepoSourceReader source, CancellationToken cancellationToken)
    {
        var skill = await source.ReadTextAsync("skills/git-keep-a-changelog/SKILL.md", cancellationToken).ConfigureAwait(false);
        var versionClassification = await source.ReadTextAsync("skills/git-keep-a-changelog/references/version-classification.md", cancellationToken).ConfigureAwait(false);
        _ = await source.ReadTextAsync("skills/git-keep-a-changelog/FORMS.md", cancellationToken).ConfigureAwait(false);

        RepoSourceReader.RequireContains("git-keep-a-changelog/SKILL.md", skill, "resolve-release-entity");
        RepoSourceReader.RequireContains("git-keep-a-changelog/SKILL.md", skill, "--entities-file");
        RepoSourceReader.RequireContains("git-keep-a-changelog/SKILL.md", skill, "Never infer it from the changes or change the target version.");
        RepoSourceReader.RequireNotContains("git-keep-a-changelog/SKILL.md", skill, "Infer the SemVer class from the surviving change set.");
        RepoSourceReader.RequireContains("git-keep-a-changelog/references/version-classification.md", versionClassification, "During initial development there is no incompatibility to report");
    }

    private static async Task ValidateGitSummarySkillsAsync(RepoSourceReader source, CancellationToken cancellationToken)
    {
        var nugetSkill = await source.ReadTextAsync("skills/git-nuget-release-notes/SKILL.md", cancellationToken).ConfigureAwait(false);
        if (nugetSkill.Contains("Base state and `HEAD` state are identical -> no entry.", StringComparison.Ordinal) ||
            nugetSkill.Contains("Otherwise, focus on the projects affected by the requested range.", StringComparison.Ordinal))
        {
            throw new InvalidDataException("NuGet release notes must not omit unchanged packages from the default release pass.");
        }

        if (nugetSkill.Contains("Otherwise, compare the current branch to its upstream merge-base.", StringComparison.Ordinal))
        {
            throw new InvalidDataException("NuGet release notes must not default to the tracking upstream, which can omit already-pushed release work.");
        }
    }

    private static async Task ValidateGitRemotePrAsync(RepoSourceReader source, CancellationToken cancellationToken)
    {
        var agents = await source.ReadTextAsync("AGENTS.md", cancellationToken).ConfigureAwait(false);
        var skill = await source.ReadTextAsync("skills/git-remote-pr/SKILL.md", cancellationToken).ConfigureAwait(false);
        RepoSourceReader.RequireContains("AGENTS.md", agents, "### PR Skill Routing");
        foreach (var verb in new[] { "prepare", "themes", "plan", "execute" })
        {
            RepoSourceReader.RequireContains("git-remote-pr/SKILL.md", skill, $"-- git-remote-pr {verb} ");
        }
    }

    private static async Task ValidateGitRemoteProtectAsync(RepoSourceReader source, CancellationToken cancellationToken)
    {
        const string cli = AgenticCliVersion.CommandPrefix;
        const string root = "skills/git-remote-protect";
        var skill = await source.ReadTextAsync($"{root}/SKILL.md", cancellationToken).ConfigureAwait(false);
        _ = await source.ReadTextAsync($"{root}/references/github-policy-model.md", cancellationToken).ConfigureAwait(false);
        _ = await source.ReadTextAsync($"{root}/references/recovery-and-export.md", cancellationToken).ConfigureAwait(false);

        foreach (var verb in new[] { "discover", "assess", "plan", "apply", "verify", "export" })
        {
            RepoSourceReader.RequireContains("git-remote-protect/SKILL.md", skill, $"{cli} git-remote-protect {verb}");
        }

        RepoSourceReader.RequireContains("git-remote-protect/SKILL.md", skill, "approve APR-...");
        RepoSourceReader.RequireContains("git-remote-protect/SKILL.md", skill, "--allow-weaken");
    }

    [GeneratedRegex(@"source = @'\r?\n(.*?)\r?\n'@", RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex CsrunPublishedSourcePattern();

    [GeneratedRegex(@"\]\(([^)]+)\)", RegexOptions.CultureInvariant)]
    private static partial Regex MarkdownLinkPattern();

    [GeneratedRegex(@"(^|[\\/])(bin|obj)([\\/]|$)", RegexOptions.CultureInvariant)]
    private static partial Regex BinObjSegmentPattern();

    [GeneratedRegex(@"(^|/)(obj|bin|BenchmarkDotNet\.Artifacts)(/|$)", RegexOptions.CultureInvariant)]
    private static partial Regex BenchmarkArtifactsSegmentPattern();

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex WhitespacePattern();

    [GeneratedRegex(@"\brepository[- ]famil(?:y|ies)\b|\bfamily (?:conventions?|policy|defaults?|workflow|membership|template)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RemovedFamilyTerminologyPattern();

    [GeneratedRegex(@"`(?<path>(?:references/)?[a-z][a-z0-9-]*\.md)`", RegexOptions.CultureInvariant)]
    private static partial Regex MarkdownCodeRefPattern();
}
