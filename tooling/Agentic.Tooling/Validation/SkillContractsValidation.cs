using System.Text.Json;
using System.Text.RegularExpressions;
using Codebelt.Agentic.Cli.WorkflowConventions;

namespace Agentic.Tooling.Validation;

/// <summary>
/// Structural, metadata, executable, authorization, and security contract checks for repo-managed skills
/// in the <c>Templates</c> suite. Behavioral verification lives in xUnit tests under <c>test/</c>.
/// </summary>
internal static partial class SkillContractsValidation
{
    public static async Task RegisterAsync(
        RepoSourceReader source,
        Func<string, Func<Task>, Task> checkAsync,
        CancellationToken cancellationToken)
    {
        await checkAsync("Every file a skill document names ships with that skill",
            () => ValidateSkillResourcesAsync(source, cancellationToken)).ConfigureAwait(false);
        await checkAsync("dotnet-test keeps its Codebelt xUnit assets and fixture hygiene",
            () => ValidateDotnetTestAsync(source, cancellationToken)).ConfigureAwait(false);
        await checkAsync("dotnet-segregated-assets keeps its deployment assets, container security, and CI workflow contracts",
            () => ValidateDotnetSegregatedAssetsAsync(source, cancellationToken)).ConfigureAwait(false);
        await checkAsync("Every vendored helper copy matches its canonical source",
            () => VendoredSourceValidation.VerifyAsync(source, cancellationToken)).ConfigureAwait(false);
        await checkAsync("Every file-based app rolls forward to newer major runtimes",
            () => RepositoryPoliciesValidation.ValidateFileBasedAppRollForwardAsync(source, cancellationToken)).ConfigureAwait(false);
        await checkAsync("dotnet-benchmark keeps template placeholders and fixture hygiene",
            () => ValidateDotnetBenchmarkContractAsync(source, cancellationToken)).ConfigureAwait(false);
        await checkAsync("Agent Smith keeps its word-count budget and eval schema contracts",
            () => ValidateAgentSmithAsync(source, cancellationToken)).ConfigureAwait(false);
        await checkAsync("Strong-name evals keep their scripted confirmation interactions",
            () => ValidateStrongNameSigningAsync(source, cancellationToken)).ConfigureAwait(false);
        await checkAsync("git-remote-protect keeps human approval and explicit weakening in front of remote writes",
            () => ValidateGitRemoteProtectAsync(source, cancellationToken)).ConfigureAwait(false);
        await checkAsync("Git visual commits and squash summary ship the same commit-language reference",
            () => ValidateGitVisualSquashSummaryAsync(source, cancellationToken)).ConfigureAwait(false);
    }

    /// <summary>
    /// Agents open the <c>references/</c> and <c>assets/</c> files that <c>SKILL.md</c> and <c>FORMS.md</c> name at run time,
    /// so each named file must ship inside that skill. The Markdown links between those references are followed too, relative
    /// to the document that holds them. Only the paths are read; the surrounding text is free to change.
    /// </summary>
    internal static async Task ValidateSkillResourcesAsync(RepoSourceReader source, CancellationToken cancellationToken)
    {
        var missing = new List<string>();
        foreach (var path in (await source.ListTrackedPathsAsync(cancellationToken).ConfigureAwait(false)).Where(path => SkillEntryDocumentPattern().IsMatch(path)))
        {
            var skillRoot = path[..path.LastIndexOf('/')];
            var text = await source.ReadTextAsync(path, cancellationToken).ConfigureAwait(false);
            foreach (var resource in SkillResourcePattern().Matches(text).Select(match => match.Groups["path"].Value).Distinct(StringComparer.Ordinal))
            {
                // A parent segment could leave the skill, so it is reported without asking the file system.
                if (resource.Split('/').Contains("..", StringComparer.Ordinal) ||
                    !await source.ExistsAsync($"{skillRoot}/{resource}", cancellationToken).ConfigureAwait(false))
                {
                    missing.Add($"{path}: {resource}");
                }
            }
        }

        foreach (var path in (await source.ListTrackedPathsAsync(cancellationToken).ConfigureAwait(false)).Where(path => SkillReferenceDocumentPattern().IsMatch(path)))
        {
            var skillRoot = string.Join('/', path.Split('/')[..2]);
            // Fenced blocks hold example documents, whose links belong to a consumer repository.
            var text = FencedBlockPattern().Replace(await source.ReadTextAsync(path, cancellationToken).ConfigureAwait(false), string.Empty);
            foreach (var link in RelativeLinkPattern().Matches(text).Select(match => match.Groups["path"].Value).Distinct(StringComparer.Ordinal))
            {
                var target = ResolveLink(path, link);
                if (target is null || !target.StartsWith(skillRoot + "/", StringComparison.Ordinal) ||
                    !await source.ExistsAsync(target, cancellationToken).ConfigureAwait(false))
                {
                    missing.Add($"{path}: {link}");
                }
            }
        }

        if (missing.Count > 0)
        {
            throw new InvalidDataException($"Skills name resources they do not ship: {string.Join("; ", missing)}");
        }
    }

    /// <summary>Resolves a relative link of <paramref name="document"/> to a repository path; <see langword="null"/> when it leaves the repository.</summary>
    private static string? ResolveLink(string document, string link)
    {
        var segments = new List<string>(document.Split('/')[..^1]);
        foreach (var segment in link.Split('/'))
        {
            if (segment == "..")
            {
                if (segments.Count == 0)
                {
                    return null;
                }

                segments.RemoveAt(segments.Count - 1);
            }
            else if (segment.Length > 0 && segment != ".")
            {
                segments.Add(segment);
            }
        }

        return string.Join('/', segments);
    }

    /// <summary>
    /// The approval ID is stored in the plan output that the agent reads, so the skill document is the only step that puts
    /// a person before <c>apply</c>. This checks the approval phrase and the command options, not the wording around them.
    /// </summary>
    internal static async Task ValidateGitRemoteProtectAsync(RepoSourceReader source, CancellationToken cancellationToken)
    {
        const string document = "skills/git-remote-protect/SKILL.md";
        var skill = await source.ReadTextAsync(document, cancellationToken).ConfigureAwait(false);
        foreach (var contract in new[] { "`approve APR-...`", "--approval-id <APR-...>", "`--allow-weaken`" })
        {
            RepoSourceReader.RequireContains(document, skill, contract);
        }
    }

    private static async Task ValidateDotnetTestAsync(RepoSourceReader source, CancellationToken cancellationToken)
    {
        var evals = await source.ReadTextAsync("skills/dotnet-test/evals/evals.json", cancellationToken).ConfigureAwait(false);
        var fixtureFiles = await source.ListFilesAsync("skills/dotnet-test/evals/files", cancellationToken).ConfigureAwait(false);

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
        })
        {
            _ = await source.ReadTextAsync(asset, cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task ValidateDotnetSegregatedAssetsAsync(RepoSourceReader source, CancellationToken cancellationToken)
    {
        const string root = "skills/dotnet-segregated-assets";
        foreach (var relative in new[]
        {
            "assets/Dockerfile", "assets/LocalDevelopment.Dockerfile", "assets/Assets.Dockerfile", "assets/compose.assets.yml", "assets/.dockerignore",
            "assets/docker-compose.dcproj", "assets/launchSettings.json", "assets/LocalPublishTarget.targets", "assets/ci-artifact-jobs.yml", "assets/ci-pipeline.yml",
        })
        {
            if (!await source.ExistsAsync($"{root}/{relative}", cancellationToken).ConfigureAwait(false))
            {
                throw new InvalidDataException($"Missing required dotnet-segregated-assets file: {relative}");
            }
        }

        var layout = await source.ReadTextAsync($"{root}/evals/files/cuemon-app/Views/Shared/_Layout.cshtml", cancellationToken).ConfigureAwait(false);
        foreach (var stale in new[] { "app-href", "cdn-src", "app-src", "cdn-href", "app-image", "cdn-image" })
        {
            if (layout.Contains(stale, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"The dotnet-segregated-assets Cuemon fixture uses the stale tag-helper syntax '{stale}'.");
            }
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
        var comparison = await source.ReadTextAsync("skills/dotnet-benchmark/assets/comparison-benchmark.cs", cancellationToken).ConfigureAwait(false);
        var operation = await source.ReadTextAsync("skills/dotnet-benchmark/assets/operation-benchmark.cs", cancellationToken).ConfigureAwait(false);
        var program = await source.ReadTextAsync("skills/dotnet-benchmark/assets/benchmark-program.cs", cancellationToken).ConfigureAwait(false);
        var fixtureFiles = await source.ListFilesAsync("skills/dotnet-benchmark/evals/files", cancellationToken).ConfigureAwait(false);

        foreach (var placeholder in new[] { "public class Program", "return c{RUNTIME_JOBS};", "{RUNTIME_USINGS}", "{RUNTIME_SETUP}" })
        {
            RepoSourceReader.RequireContains("benchmark-program.cs", program, placeholder);
        }

        RepoSourceReader.RequireContains("comparison-benchmark.cs", comparison, "{EQUIVALENCE_CHECK}");
        RepoSourceReader.RequireContains("comparison-benchmark.cs", comparison, "Baseline = true");
        RepoSourceReader.RequireNotContains("operation-benchmark.cs measured method",
            string.Join('\n', operation.Split('\n').Where(line => !line.TrimStart().StartsWith("//", StringComparison.Ordinal))),
            "Baseline = true");

        if (fixtureFiles.Any(file => BenchmarkArtifactsSegmentPattern().IsMatch(file)))
        {
            throw new InvalidDataException("dotnet-benchmark eval fixtures must not include obj/, bin/, or BenchmarkDotNet.Artifacts paths");
        }
    }

    private static async Task ValidateAgentSmithAsync(RepoSourceReader source, CancellationToken cancellationToken)
    {
        const string skillPath = "skills/agent-smith";
        var skill = await source.ReadTextAsync($"{skillPath}/SKILL.md", cancellationToken).ConfigureAwait(false);
        var evals = await source.ReadTextAsync($"{skillPath}/evals/evals.json", cancellationToken).ConfigureAwait(false);

        if (WhitespacePattern().Split(skill.Trim()).Length >= 5000)
        {
            throw new InvalidDataException("agent-smith SKILL.md must remain below 5,000 words.");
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
        var evals = await source.ReadTextAsync("skills/dotnet-strong-name-signing/evals/evals.json", cancellationToken).ConfigureAwait(false);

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
        var commitLanguage = await source.ReadTextAsync("skills/git-visual-squash-summary/references/commit-language.md", cancellationToken).ConfigureAwait(false);
        var commitLanguageCommits = await source.ReadTextAsync("skills/git-visual-commits/references/commit-language.md", cancellationToken).ConfigureAwait(false);

        if (!string.Equals(commitLanguage, commitLanguageCommits, StringComparison.Ordinal))
        {
            throw new InvalidDataException("git-visual commit-language references must stay byte-for-byte identical");
        }
    }

    [GeneratedRegex(@"^skills/[^/]+/(?:SKILL|FORMS)\.md$", RegexOptions.CultureInvariant)]
    private static partial Regex SkillEntryDocumentPattern();

    [GeneratedRegex(@"^skills/[^/]+/references/.+\.md$", RegexOptions.CultureInvariant)]
    private static partial Regex SkillReferenceDocumentPattern();

    [GeneratedRegex(@"^(?<fence>`{3,}|~{3,})[^\n]*\n.*?^\k<fence>[`~]*[ \t]*\r?$", RegexOptions.Multiline | RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex FencedBlockPattern();

    // URLs and absolute or placeholder destinations hold characters outside the path class, so none of them match.
    [GeneratedRegex(@"\]\((?<path>[\w.][\w./-]*\.\w+)(?:#[^)\s]*)?\)", RegexOptions.CultureInvariant)]
    private static partial Regex RelativeLinkPattern();

    // Linked or code-formatted file paths relative to the skill. Placeholders and globs hold characters outside the path class,
    // and URLs, other skills and consumer paths put a prefix before the folder, so none of them match.
    [GeneratedRegex(@"(?:\]\(|`)(?:\./)?(?<path>(?:references|assets)/[\w./-]+\.\w+)(?:#[^)`]*)?[)`]", RegexOptions.CultureInvariant)]
    private static partial Regex SkillResourcePattern();

    [GeneratedRegex(@"(^|[\\/])(bin|obj)([\\/]|$)", RegexOptions.CultureInvariant)]
    private static partial Regex BinObjSegmentPattern();

    [GeneratedRegex(@"(^|/)(obj|bin|BenchmarkDotNet\.Artifacts)(/|$)", RegexOptions.CultureInvariant)]
    private static partial Regex BenchmarkArtifactsSegmentPattern();

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex WhitespacePattern();
}
