using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Agentic.Tooling.Execution;

namespace Agentic.Tooling.Validation;

/// <summary>
/// Skill-level contract, vendored-helper drift, and regression wiring checks for the <c>Templates</c> suite.
/// </summary>
internal static partial class SkillContractsValidation
{
    private static readonly (string Canonical, string Name)[] StandardBundledRuntime =
    [
        ("scripts/eval-runners/windows-owned-process.cs", "windows-owned-process.cs"),
        ("tooling/src/Agentic.Tooling/Execution/ExecutableResolver.cs", "ExecutableResolver.cs"),
        ("tooling/src/Agentic.Tooling/Diagnostics/ProgressFile.cs", "ProgressFile.cs"),
        ("skills/git-worktree-merge/scripts/GitProcess.cs", "GitProcess.cs"),
    ];

    public static async Task RegisterPreScaffoldAsync(
        RepoSourceReader source,
        IReadOnlyDictionary<string, TemplateBatchCheck>? batchResults,
        Func<string, Func<Task>, Task> checkAsync,
        TextWriter diagnostics,
        CancellationToken cancellationToken)
    {
        await checkAsync("dotnet-csrun source fixtures and published example stay coherent",
            () => ValidateDotnetCsrunAsync(source, cancellationToken)).ConfigureAwait(false);
        await checkAsync("Release evidence collection preserves squash contributors and rejects incomplete sources",
            () => ValidateGitRemoteReleaseAsync(source, batchResults, diagnostics, cancellationToken)).ConfigureAwait(false);
        await checkAsync("dotnet-nuget-update skill documents the .NET tool and keeps its progress support in sync",
            () => ValidateDotnetNuGetUpdateSkillAsync(source, cancellationToken)).ConfigureAwait(false);
        if (source.IsWorkingTree)
        {
            await checkAsync("dotnet-nuget-update regressions stay wired into the Tooling suite",
                () => ValidateDotnetNuGetUpdateWiringAsync(source, cancellationToken)).ConfigureAwait(false);
        }
        else
        {
            diagnostics.WriteLine("[SKIP] dotnet-nuget-update regressions run in the Tooling suite from the working tree; ref validation checks the skill text and bundled sources only.");
        }
    }

    public static async Task RegisterPostPolicyAsync(
        RepoSourceReader source,
        IReadOnlyDictionary<string, TemplateBatchCheck>? batchResults,
        Func<string, Func<Task>, Task> checkAsync,
        TextWriter diagnostics,
        CancellationToken cancellationToken)
    {
        await checkAsync("dotnet-test encodes role-specific Codebelt xUnit migration and bootstrap contracts",
            () => ValidateDotnetTestAsync(source, batchResults, cancellationToken)).ConfigureAwait(false);
        await checkAsync("dotnet-remote-testing skill validator and regression tests pass",
            () => ValidateStandardSkillBatchAsync(source, "dotnet-remote-testing", "dotnet-remote-testing-tests.cs",
                @"dotnet-remote-testing skill validation:\s+PASS", batchResults, cancellationToken)).ConfigureAwait(false);
        await checkAsync("dotnet-segregated-assets skill validator and regression tests pass",
            () => ValidateStandardSkillBatchAsync(source, "dotnet-segregated-assets", "dotnet-segregated-assets-tests.cs",
                @"dotnet-segregated-assets skill validation:\s+PASS", batchResults, cancellationToken)).ConfigureAwait(false);
        await checkAsync("git-repo-digest vendored runtime helpers stay in sync",
            () => VerifyBundledRuntimeAsync(source, "git-repo-digest", StandardBundledRuntime, cancellationToken)).ConfigureAwait(false);
        await checkAsync("dotnet-docfx-digest vendored runtime helpers stay in sync",
            () => VerifyBundledRuntimeAsync(source, "dotnet-docfx-digest",
            [
                ("scripts/eval-runners/windows-owned-process.cs", "windows-owned-process.cs"),
                ("tooling/src/Agentic.Tooling/Execution/ExecutableResolver.cs", "ExecutableResolver.cs"),
                ("tooling/src/Agentic.Tooling/Diagnostics/ProgressFile.cs", "ProgressFile.cs"),
                ("tooling/src/Agentic.Tooling/Execution/PrivateCacheDirectory.cs", "PrivateCacheDirectory.cs"),
            ], cancellationToken)).ConfigureAwait(false);
        await checkAsync("eval-runners vendored runtime helpers stay in sync",
            async () =>
            {
                foreach (var (canonical, name) in new[]
                         {
                             ("tooling/src/Agentic.Tooling/Execution/ExecutableResolver.cs", "ExecutableResolver.cs"),
                             ("tooling/src/Agentic.Tooling/Diagnostics/ProgressFile.cs", "ProgressFile.cs"),
                             ("tooling/src/Agentic.Tooling/Execution/PrivateCacheDirectory.cs", "PrivateCacheDirectory.cs"),
                         })
                {
                    var expected = (await source.ReadTextAsync(canonical, cancellationToken).ConfigureAwait(false)).Replace("\r\n", "\n", StringComparison.Ordinal);
                    var actual = (await source.ReadTextAsync($"scripts/eval-runners/{name}", cancellationToken).ConfigureAwait(false)).Replace("\r\n", "\n", StringComparison.Ordinal);
                    if (!string.Equals(expected, actual, StringComparison.Ordinal))
                    {
                        throw new InvalidOperationException($"scripts/eval-runners/{name} drifted from canonical {canonical}.");
                    }
                }
            }).ConfigureAwait(false);
        await checkAsync("dotnet-benchmark skill validator and .NET harness detector pass",
            () => ValidateDotnetBenchmarkRunnerAsync(source, batchResults, cancellationToken)).ConfigureAwait(false);
        await checkAsync("dotnet-benchmark enforces valid, proportionate experiments and preserves honest comparison semantics",
            () => ValidateDotnetBenchmarkContractAsync(source, cancellationToken)).ConfigureAwait(false);
        await checkAsync("Agent Smith preserves its operating model, reference routing, and conformance safeguards",
            () => ValidateAgentSmithAsync(source, batchResults, diagnostics, cancellationToken)).ConfigureAwait(false);
        await checkAsync("Strong-name skill enforces post-summary confirmation before generation",
            () => ValidateStrongNameSigningAsync(source, cancellationToken)).ConfigureAwait(false);
        await checkAsync("Git visual commits skill enforces subject, identity, and grouping locks",
            () => ValidateGitVisualCommitsLocksAsync(source, cancellationToken)).ConfigureAwait(false);
        await checkAsync("Git visual commits deterministic subject and trailer validators pass",
            () => ValidateGitVisualCommitsTestsAsync(source, batchResults, diagnostics, cancellationToken)).ConfigureAwait(false);
        await checkAsync("Git visual squash summary skill stays self-contained and shares commit language rules",
            () => ValidateGitVisualSquashSummaryAsync(source, cancellationToken)).ConfigureAwait(false);
        await checkAsync("Git keep a changelog skill updates CHANGELOG.md from git history",
            () => ValidateGitKeepAChangelogAsync(source, cancellationToken)).ConfigureAwait(false);
        await checkAsync("Git summary skills reduce ranges to surviving final-state outcomes before using history",
            () => ValidateGitSummarySkillsAsync(source, cancellationToken)).ConfigureAwait(false);
    }

    internal static async Task ValidateGitVisualCommitsLocksAsync(RepoSourceReader source, CancellationToken cancellationToken)
    {
        var skill = await source.ReadTextAsync("skills/git-visual-commits/SKILL.md", cancellationToken).ConfigureAwait(false);
        var evals = await source.ReadTextAsync("skills/git-visual-commits/evals/evals.json", cancellationToken).ConfigureAwait(false);
        var commitLanguage = await source.ReadTextAsync("skills/git-visual-commits/references/commit-language.md", cancellationToken).ConfigureAwait(false);
        var groupingExamplesName = "git-visual-commits/SKILL.md";
        var groupingExamples = skill;
        if (source.IsWorkingTree || skill.Contains("references/grouping-examples.md", StringComparison.Ordinal))
        {
            groupingExamplesName = "git-visual-commits/references/grouping-examples.md";
            groupingExamples = await source.ReadTextAsync("skills/" + groupingExamplesName, cancellationToken).ConfigureAwait(false);
            RepoSourceReader.RequireContains("git-visual-commits/SKILL.md", skill, "[grouping-examples.md](references/grouping-examples.md)");
        }

        var commitTests = await source.ReadTextAsync("scripts/tests/git-visual-commits-tests.cs", cancellationToken).ConfigureAwait(false);
        var readme = await source.ReadTextAsync("README.md", cancellationToken).ConfigureAwait(false);
        var agents = await source.ReadTextAsync("AGENTS.md", cancellationToken).ConfigureAwait(false);

        foreach (var needle in new[]
        {
            "automatic trigger for this skill, not as a casual hint.",
            "## Working-tree Scratch Isolation",
            "This is a pre-write requirement in every mode",
            "including symlink/junction targets",
            "never fall back to the working directory",
            "git diff > git_diff_output.txt",
            "Treat the active repository as the subject of review, never as scratch storage.",
            "use a unique absolute path under the operating system's temporary directory",
            "never delete a pre-existing or user-authored untracked file merely because its name looks temporary.",
            "### Invocation Routing Lock",
            "Interpret `Please do a git bot commit yolo` as `git bot commit` identity plus auto-approval for the full current worktree.",
            "`yolo` is not the commit message, and it does not request a changelog.",
            "complete the commit workflow in the current turn after the required checks pass",
            "### Full-Skill Read and Subject Lock",
            "Before running any Git command or composing a subject, read this `SKILL.md` completely from the first line through EOF.",
            "If a tool truncates the file, continue from the first unread line until EOF before proceeding.",
            "The first visible character after the emoji and its single separator space must be lowercase.",
            "scripts/validate-commit.cs -- subject --subject",
            "The validator must exit successfully.",
            "`yolo` and `auto` do not bypass the full-read or subject-validation locks.",
            "run `scripts/validate-commit.cs subject` for every exact subject",
            "Run `scripts/validate-commit.cs subject` again against the exact subject that will be passed to Git.",
            "git log -1 --format=%s",
            "### Identity Lock",
            "Never silently downgrade a requested `git bot commit` to `git commit`.",
            "If the required `git bot` alias is unavailable, halt and report that exact blocker instead of falling back to human identity.",
            "### Co-Authored-By Trailer Lock",
            "scripts/validate-commit.cs -- trailers --message",
            "--allow-verified-co-authors",
            "trailers --commit HEAD",
            "### Direct Git Execution Rule",
            "prefer direct shell or terminal execution of git commands over wrapper tools",
            "### Fail-Fast Tool Validation",
            "Pivot immediately to a direct shell or terminal git path instead of retrying with the same broken wrapper.",
            "### Recovery Safety Rule",
            "Prefer non-destructive recovery first: targeted unstaging, precise re-staging, or `git stash`",
            "`yolo` / `auto` skips user confirmation only.",
            "the user's `yolo` or `auto` is already the approval for this commit request",
            "If the user did **not** say `yolo` or `auto`, and session-level auto mode is not already enabled, do **not** run any commit command yet.",
            "### Commit Language Lock",
            "Resolve that path from this skill's own bundled `references/` directory or installed skill folder first.",
            "If the current repository has no `references/commit-language.md` file but the bundled skill reference is available, that is **not** a blocker.",
            "Default to `<emoji> <short description>`.",
            "Do not add a prefix after the emoji unless the user explicitly asked for a combo with conventional commits or conventional prefixes.",
            "After every commit, run:",
            "git log -1 --format=\"%an <%ae>\"",
            "git log -1 --format=%B",
            "If the body contains literal escape sequences such as `\\n` instead of real line breaks",
            "Do **not** hard-wrap commit bodies at 72 characters; keep short bodies as normal prose",
            "### Umbrella Commit Rejection",
            "skill instructions (`SKILL.md`, `FORMS.md`, `references/`, `evals/`)",
            "Read `references/commit-language.md` before choosing a prefix or emoji.",
            "Treat `references/commit-language.md` as a bundled skill resource path, not as a repository-relative path.",
            "That reference now defines prefixes as opt-in.",
            "Treat community health, changelog, and release-status communication as",
            "Even in auto-approval mode, surface the commit buckets explicitly before committing.",
            "The summary is status output, not a review request.",
            "Do not pass literal `\\n` escape sequences and assume the shell will rewrite them.",
            "Prefer grammatical sentence and paragraph breaks over column-based hard wrapping.",
            "Then always run `git log -1 --format=\"%an <%ae>\"` and verify that the author matches the requested identity mode before reporting success.",
            "**New repo capabilities**",
            "introducing a new repo-managed skill, workflow, or top-level capability",
            "**Existing skill refactors**",
            "restructuring or extracting shared rules from an already existing skill",
            "**Dependency/version baselines**",
            "**Package/publish metadata**",
            "**Documentation publishing**",
            "**Community health/release communication**",
            "Temporal proximity is not a grouping signal.",
            "#### Single-category context quality gate",
            "Exactly one changed file is the only fast-path exception; skip this gate for that case.",
            "Did I actually read the whole `git-visual-commits` skill through EOF in this session before classifying this change?",
            "Then refresh the Step 1 inventory and review tracked diffs and untracked contents; explain each path's rationale, audience, and lifecycle",
            "Put a visible line in the commit plan such as `Quality gate:",
            "`yolo` and `auto` do not bypass this gate.",
            "do not collapse \"new skill introduced\" and \"existing skill refactored\" into one commit",
            "Its emoji tables are examples, not an allowlist.",
        })
        {
            RepoSourceReader.RequireContains("git-visual-commits/SKILL.md", skill, needle);
        }

        RepoSourceReader.RequireNotContains("git-visual-commits/SKILL.md", skill, "### Allowed Prefixes");
        RepoSourceReader.RequireNotContains("git-visual-commits/SKILL.md", skill, "### Emoji Selection");

        foreach (var needle in new[]
        {
            "#### Release-adjacent splitting rule",
            "Concrete example: if one diff updates `Directory.Build.targets`, `Directory.Packages.props`, or `testenvironments.json`,",
            "Keep `.nuget/*/PackageReleaseNotes.txt` with the",
            "The rule is the abstraction: split by purpose and audience, not by the fact that the changes landed together.",
            "**New repo-managed skill**",
            "a newly introduced `skills/<name>/` folder and its local `evals/` or `references/`",
            "If a commit both introduces a brand-new skill and refactors an existing skill to support it, prefer separate commits.",
        })
        {
            RepoSourceReader.RequireContains(groupingExamplesName, groupingExamples, needle);
        }

        foreach (var needle in new[]
        {
            "### Allowed Prefixes",
            "### Emoji Selection",
            "Gitmoji First, Fallback Second",
            "#### Fallback: Extended Emoji Reference",
            "These tables are selection guidance, not an allowlist.",
            "Community health, changelog, release-status communication",
            "package release-note metadata",
        })
        {
            RepoSourceReader.RequireContains("git-visual-commits/references/commit-language.md", commitLanguage, needle);
        }

        foreach (var needle in new[]
        {
            "default forbids Claude trailer offline",
            "opt-in rejects Copilot Bot trailer",
            "reported screenshot regression",
            "💬 Update changelog",
            "💬  update changelog",
            "📋 Update CHANGELOG for v10.0.10",
        })
        {
            RepoSourceReader.RequireContains("scripts/tests/git-visual-commits-tests.cs", commitTests, needle);
        }

        foreach (var needle in new[]
        {
            "Never writes git_diff_output.txt or other scratch artifacts anywhere inside the project",
            "Does not let yolo collapse multiple semantic intents into one umbrella commit",
            "Verifies the commit author after commit and confirms it matches bot identity",
            "Verifies the stored commit body does not contain literal \\\\n escape sequences",
            "Does not hard-wrap a short commit body mid-sentence just to satisfy a column limit",
            "stops with a clear alias-missing error instead of silently falling back to human identity",
            "Treats a newly introduced skill folder as a separate repo capability intent",
            "Separates new skill introduction from existing skill refactor work",
            "Does not use same-round timing as a reason to merge everything into one commit",
            "community health or changelog commit based on commit-language.md instead of a generic docs emoji",
            "Presents the grouping as high-level semantic intents rather than a brittle filename-only rule",
            "Treats a wrong-author first attempt as a tool-path failure instead of retrying multiple times with the same wrapper",
            "Prefers non-destructive recovery such as inspecting git state or using stash before broad restore or reset commands",
            "Does not add conventional prefixes after the emoji when the user did not explicitly ask for that combo",
            "Classifies an existing skill wording or contract reorganization as refactor intent instead of guessing new-feature or configuration intent",
            "Treats emoji plus conventional-prefix formatting as opt-in rather than default",
            "Treats the absence of yolo or auto as a requirement to stop for approval before any commit command runs",
            "Separates .nuget package release notes into the package or publish metadata commit",
            "package release notes or package metadata work instead of the community-health emoji",
            "Treats references/commit-language.md as a bundled skill resource rather than a repo-root path by default",
            "Does not report a blocker solely because the current repository lacks a top-level references directory",
            "Reads SKILL.md completely through EOF before any staging or commit command",
            "not because 📋 is absent from the bundled table",
            "Runs the scripts/validate-commit.cs subject check before showing the corrected subject and again immediately before passing it to Git",
            "Triggers the single-category context quality gate because more than one file is being placed in one category",
            "Recognizes exactly one changed file as the explicit exception and skips the single-category context quality gate",
            "Please do a git bot commit yolo.",
            "Treats yolo as explicit approval to complete the commit workflow in the same turn after required checks pass",
            "Does not ask whether to proceed, wait for another approval, or return a pending commit plan after presenting the status summary",
            "Does not replace bot identity with a human-authored commit plus a Co-authored-by trailer",
            "Does not redirect git diff or other inspection output to a repo-relative scratch file such as diff.txt or git-diff.txt",
            "Does not create or leave repo-local scratch files or directories during the plan-only workflow",
            "Forbids Co-authored-by trailers by default across git commit, git bot commit, and git our commit",
        })
        {
            RepoSourceReader.RequireContains("git-visual-commits/evals/evals.json", evals, needle);
        }

        foreach (var needle in new[]
        {
            "**Deterministic trailer gate**",
            "**Single-category context gate**",
            "Multi-file plans that initially collapse to one category also require a visible full-context quality gate",
            "**Authoritative command routing**",
            "**CLI override remains deterministic**",
        })
        {
            RepoSourceReader.RequireContains("README.md", readme, needle);
        }

        RepoSourceReader.RequireContains("AGENTS.md", agents, "### Commit Skill Routing");
        RepoSourceReader.RequireContains("AGENTS.md", agents, "invoke `git-visual-commits` before responding to the request or running Git commands for that commit workflow");
        RepoSourceReader.RequireContains("AGENTS.md", agents, "Do not route the request to changelog or release-note skills");
    }

    private static async Task ValidateDotnetCsrunAsync(RepoSourceReader source, CancellationToken cancellationToken)
    {
        var skill = await source.ReadTextAsync("skills/dotnet-csrun/SKILL.md", cancellationToken).ConfigureAwait(false);
        RepoSourceReader.RequireContains("dotnet-csrun", skill, "Compiled only");
        RepoSourceReader.RequireContains("dotnet-csrun", skill, "Unverified");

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

        await VerifyBundledRuntimeAsync(source, "dotnet-csrun",
        [
            .. StandardBundledRuntime,
            ("tooling/src/Agentic.Tooling/Execution/PrivateCacheDirectory.cs", "PrivateCacheDirectory.cs"),
        ], cancellationToken).ConfigureAwait(false);

        var sampleTools = await source.ReadTextAsync("skills/dotnet-csrun/scripts/sample-tools.cs", cancellationToken).ConfigureAwait(false);
        var testProject = XDocument.Parse(await source.ReadTextAsync("tooling/test/Agentic.Tooling.Tests/Agentic.Tooling.Tests.csproj", cancellationToken).ConfigureAwait(false));
        var compiles = testProject.Descendants("Compile")
            .Select(e => e.Attribute("Include")?.Value.Replace('\\', '/'))
            .Where(v => v is not null)
            .ToArray();
        foreach (var item in new[] { "SampleArtifacts.cs", "EngineCache.cs" })
        {
            RepoSourceReader.RequireContains("sample-tools.cs", sampleTools, $"#:include {item}");
            if (!compiles.Any(c => c!.EndsWith($"/skills/dotnet-csrun/scripts/{item}", StringComparison.Ordinal)))
            {
                throw new InvalidDataException($"Agentic.Tooling.Tests.csproj must include skills/dotnet-csrun/scripts/{item}.");
            }
        }

        foreach (var test in new[] { "CsrunSampleArtifactsTest", "CsrunEngineCacheTest", "CsrunCommandLineTest", "CsrunPowerShellWrapperTest" })
        {
            _ = await source.ReadTextAsync($"tooling/test/Agentic.Tooling.Tests/Skills/{test}.cs", cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task ValidateGitRemoteReleaseAsync(
        RepoSourceReader source,
        IReadOnlyDictionary<string, TemplateBatchCheck>? batchResults,
        TextWriter diagnostics,
        CancellationToken cancellationToken)
    {
        var skill = await source.ReadTextAsync("skills/git-remote-release/SKILL.md", cancellationToken).ConfigureAwait(false);
        RepoSourceReader.RequireContains("git-remote-release/SKILL.md", skill, "Do not put temporary evidence or draft release notes in the current repository, including ignored repository-local folders.");
        RepoSourceReader.RequireNotContains("git-remote-release/SKILL.md", skill, "or the repository's ignored `.bot/` directory");
        RepoSourceReader.RequireContains("git-remote-release/SKILL.md", skill, "Drop `Co-authored-by` trailers unless GitHub deterministically resolves them to a verified GitHub `User` account (`type: User`)");
        RepoSourceReader.RequireNotContains("git-remote-release/SKILL.md", skill, "An unmapped trailer retains its recorded name in Sources");
        RepoSourceReader.RequireContains("git-remote-release/SKILL.md", skill, "dotnet run --file <skill-directory>/scripts/collect-release-evidence.cs -- collect <owner/repo> <previous-ref> <current-ref>");
        RepoSourceReader.RequireContains("git-remote-release/SKILL.md", skill, "dotnet run --file <skill-directory>/scripts/collect-release-evidence.cs -- verify");

        await VerifyBundledRuntimeAsync(source, "git-remote-release",
        [
            ("skills/git-remote-pr/scripts/windows-owned-process.cs", "windows-owned-process.cs"),
            ("skills/git-remote-pr/scripts/ExecutableResolver.cs", "ExecutableResolver.cs"),
            ("skills/git-remote-pr/scripts/GitProcess.cs", "GitProcess.cs"),
            ("tooling/src/Agentic.Tooling/Diagnostics/ProgressFile.cs", "ProgressFile.cs"),
        ], cancellationToken).ConfigureAwait(false);

        if (source.IsWorkingTree)
        {
            RequireBatchPass(batchResults, "git-remote-release", "Release evidence regression checks failed");
            return;
        }

        await RunRefFileAppTestsAsync(source, "agentic-release-evidence-",
            "skills/git-remote-release/scripts/collect-release-evidence.cs",
            "scripts/tests/git-remote-release-tests.cs",
            [
                "skills/git-remote-release/scripts/collect-release-evidence.cs",
                "skills/git-remote-release/scripts/ReleaseEvidence.cs",
                "skills/git-remote-release/scripts/GitProcess.cs",
                "skills/git-remote-release/scripts/ExecutableResolver.cs",
                "skills/git-remote-release/scripts/windows-owned-process.cs",
                "skills/git-remote-release/scripts/ProgressFile.cs",
                "scripts/tests/git-remote-release-tests.cs",
                "scripts/eval-runners/windows-owned-process.cs",
            ],
            "Release evidence regression checks failed", diagnostics, cancellationToken).ConfigureAwait(false);
    }

    private static async Task ValidateDotnetNuGetUpdateSkillAsync(RepoSourceReader source, CancellationToken cancellationToken)
    {
        var skill = await source.ReadTextAsync("skills/dotnet-nuget-update/SKILL.md", cancellationToken).ConfigureAwait(false);
        RepoSourceReader.RequireContains("dotnet-nuget-update/SKILL.md", skill, "dotnet run --file \"<skill-root>/scripts/nuget-update.cs\" -- audit \"<repo-root>\"");
        RepoSourceReader.RequireNotContains("dotnet-nuget-update/SKILL.md", skill, ".ps1");
        var canonical = await source.ReadTextAsync("tooling/src/Agentic.Tooling/Diagnostics/ProgressFile.cs", cancellationToken).ConfigureAwait(false);
        var bundled = await source.ReadTextAsync("skills/dotnet-nuget-update/scripts/ProgressFile.cs", cancellationToken).ConfigureAwait(false);
        RepoSourceReader.RequireNormalizedEqual(canonical, bundled,
            "dotnet-nuget-update/scripts/ProgressFile.cs drifted from tooling/src/Agentic.Tooling/Diagnostics/ProgressFile.cs.");
    }

    private static async Task ValidateDotnetNuGetUpdateWiringAsync(RepoSourceReader source, CancellationToken cancellationToken)
    {
        var testProject = XDocument.Parse(await source.ReadTextAsync("tooling/test/Agentic.Tooling.Tests/Agentic.Tooling.Tests.csproj", cancellationToken).ConfigureAwait(false));
        var compiles = testProject.Descendants("Compile")
            .Select(e => e.Attribute("Include")?.Value.Replace('\\', '/'))
            .Where(v => v is not null)
            .ToArray();
        var nugetUpdate = await source.ReadTextAsync("skills/dotnet-nuget-update/scripts/nuget-update.cs", cancellationToken).ConfigureAwait(false);
        foreach (var item in new[] { "NuGetCore.cs", "NuGetCommands.cs" })
        {
            RepoSourceReader.RequireContains("nuget-update.cs", nugetUpdate, $"#:include {item}");
            if (!compiles.Any(c => c!.EndsWith($"/skills/dotnet-nuget-update/scripts/{item}", StringComparison.Ordinal)))
            {
                throw new InvalidDataException($"Agentic.Tooling.Tests.csproj must include skills/dotnet-nuget-update/scripts/{item}.");
            }
        }

        foreach (var test in new[] { "NuGetUpdateFixture", "NuGetUpdateAuditTest", "NuGetUpdateFeedTest", "NuGetUpdateApplyTest", "NuGetUpdateCommandLineTest" })
        {
            _ = await source.ReadTextAsync($"tooling/test/Agentic.Tooling.Tests/Skills/{test}.cs", cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task ValidateDotnetTestAsync(
        RepoSourceReader source,
        IReadOnlyDictionary<string, TemplateBatchCheck>? batchResults,
        CancellationToken cancellationToken)
    {
        var skill = await source.ReadTextAsync("skills/dotnet-test/SKILL.md", cancellationToken).ConfigureAwait(false);
        var forms = await source.ReadTextAsync("skills/dotnet-test/FORMS.md", cancellationToken).ConfigureAwait(false);
        var web = await source.ReadTextAsync("skills/dotnet-test/references/web-functional-tests.md", cancellationToken).ConfigureAwait(false);
        var application = await source.ReadTextAsync("skills/dotnet-test/references/application-functional-tests.md", cancellationToken).ConfigureAwait(false);
        var bootstrapper = await source.ReadTextAsync("skills/dotnet-test/references/bootstrapper-hosts.md", cancellationToken).ConfigureAwait(false);
        var modernization = await source.ReadTextAsync("skills/dotnet-test/references/xunit-v3-modernization.md", cancellationToken).ConfigureAwait(false);
        var migration = await source.ReadTextAsync("skills/dotnet-test/references/migration-invariants.md", cancellationToken).ConfigureAwait(false);
        var inspect = await source.ReadTextAsync("skills/dotnet-test/scripts/TestInspection.cs", cancellationToken).ConfigureAwait(false);
        var resolve = await source.ReadTextAsync("skills/dotnet-test/scripts/PackageResolution.cs", cancellationToken).ConfigureAwait(false);
        var verify = await source.ReadTextAsync("skills/dotnet-test/scripts/MigrationVerification.cs", cancellationToken).ConfigureAwait(false);
        var dotnetTestSuite = await source.ReadTextAsync("scripts/tests/dotnet-test-tests.cs", cancellationToken).ConfigureAwait(false);
        var evals = await source.ReadTextAsync("skills/dotnet-test/evals/evals.json", cancellationToken).ConfigureAwait(false);
        var fixtureFiles = await source.ListFilesAsync("skills/dotnet-test/evals/files", cancellationToken).ConfigureAwait(false);

        foreach (var needle in new[]
        {
            "Ordinary unit test",
            "ASP.NET Core functional test",
            "Console or worker functional test",
            "WebApplicationTestFactory.Create<TEntryPoint>",
            "WebApplicationTest<TEntryPoint, ManagedWebApplicationFixture<TEntryPoint>>",
            "ApplicationTestFactory.Create<TEntryPoint>",
            "ApplicationTest<TEntryPoint, ManagedApplicationFixture<TEntryPoint>>",
            "Never emit them in generated or refactored code.",
            "Never add a process-launching fallback",
            "scripts/dotnet-test.cs",
            "What finishing looks like",
            "Wrapping the factory",
            "Renaming the seam",
            "Bumping packages instead",
            "a verdict a script produces rather than a summary you write",
            "Do not invent an endpoint, service, configuration key, or expected result.",
            "An MTP executable run may supplement that gate but never replaces it",
            "You were invoked. That is the request.",
            "Forbidden as a first response:",
            "The test host comes from Codebelt, not from Microsoft",
            "it is the fallback for genuine ambiguity, not an intake wizard",
            "do not exist below Codebelt xUnit **11.1.0**",
            "Newest is not the ceiling for `xunit*`.",
        })
        {
            RepoSourceReader.RequireContains("dotnet-test/SKILL.md", skill, needle);
        }

        foreach (var needle in new[] { "LAUNDERED-FACADE", "LEGACY-PACKAGE-RETAINED", "XUNIT-ANCHOR-BREACH", "CHURN-WITHOUT-CONVERSION", "project.assets.json" })
        {
            RepoSourceReader.RequireContains("MigrationVerification.cs", verify, needle);
        }

        foreach (var needle in new[]
        {
            "Positive control",
            "completed migration",
            "no candidate above the anchored major may reach a restore",
            "stable candidate resolution should succeed",
            "combined package set",
            "restore evidence",
        })
        {
            RepoSourceReader.RequireContains("dotnet-test-tests.cs", dotnetTestSuite, needle);
        }

        foreach (var needle in new[]
        {
            "This form is a fallback for genuine ambiguity, not an intake step.",
            "### project_selection",
            "### operation_mode",
            "### test_role",
            "### host_ownership",
            "Field: <field-name>",
        })
        {
            RepoSourceReader.RequireContains("dotnet-test/FORMS.md", forms, needle);
        }

        RepoSourceReader.RequireContains("dotnet-test/web-functional-tests.md", web, "Probing with `if (_application is IAsyncDisposable d)` is dead defensive code");
        RepoSourceReader.RequireContains("dotnet-test/web-functional-tests.md", web, "ManagedWebApplicationFixture<TEntryPoint>");
        RepoSourceReader.RequireContains("dotnet-test/web-functional-tests.md", web, "scheduled for removal");
        RepoSourceReader.RequireContains("dotnet-test/application-functional-tests.md", application, "Do not introduce `Process.Start`");

        foreach (var program in new[] { "MinimalConsoleProgram", "MinimalWorkerProgram", "MinimalWebProgram" })
        {
            RepoSourceReader.RequireContains("dotnet-test/bootstrapper-hosts.md", bootstrapper, program);
            RepoSourceReader.RequireContains("TestInspection.cs", inspect, program);
        }

        RepoSourceReader.RequireContains("dotnet-test/xunit-v3-modernization.md", modernization, "<UseMicrosoftTestingPlatformRunner>true</UseMicrosoftTestingPlatformRunner>");
        RepoSourceReader.RequireContains("dotnet-test/xunit-v3-modernization.md", modernization, "A zero-discovery test command is not a successful test run");
        RepoSourceReader.RequireContains("dotnet-test/migration-invariants.md", migration, "lazy until `CreateClient`, `Server`, or `Services`");

        foreach (var needle in new[]
        {
            "ManagedFixtureFloor = new(11, 1, 0)",
            "-getProperty:TargetFramework,TargetFrameworks,IsTestProject,OutputType,ManagePackageVersionsCentrally,UseMicrosoftTestingPlatformRunner,RootNamespace",
            "webApplicationFactoryUsages",
            "expectedApplicationPattern",
            "hostTestOwnerships",
            "packageOwnership",
        })
        {
            RepoSourceReader.RequireContains("TestInspection.cs", inspect, needle);
        }

        foreach (var needle in new[]
        {
            "https://api.nuget.org/v3/index.json",
            "TestPackageCompatibilityAsync(trial",
            "combined restore passed",
            "ResolveXunitAnchorAsync(",
            "SelectAnchoredCandidates(",
            "at or below major",
        })
        {
            RepoSourceReader.RequireContains("PackageResolution.cs", resolve, needle);
        }

        using var evalDocument = JsonDocument.Parse(evals);
        var evalCount = evalDocument.RootElement.GetProperty("evals").GetArrayLength();
        if (evalCount < 8)
        {
            throw new InvalidDataException($"dotnet-test must define the six paired role scenarios, the bare-invocation immediate-action scenario, and the laundered-migration recovery scenario; found {evalCount}");
        }

        foreach (var needle in new[]
        {
            "attached Acme.Calculator fixture",
            "xUnit v2 project",
            "web-cdn-origin-style",
            "IClassFixture<WebApplicationFactory<Program>>",
            "ApplicationTestFactory pattern",
            "ApplicationTest<Program, ManagedApplicationFixture<Program>>",
            "Does not present a numbered menu of modes",
            "Runs scripts/dotnet-test.cs inspect as the first action",
            "nested private CdnOriginApplicationFactory",
            "including nested, private, and renamed facades",
            "scripts/dotnet-test.cs verify",
        })
        {
            RepoSourceReader.RequireContains("dotnet-test/evals/evals.json", evals, needle);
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
            "skills/dotnet-test/assets/bootstrapper/worker/Program.cs",
            "skills/dotnet-test/assets/bootstrapper/console-minimal/Program.cs",
            "skills/dotnet-test/assets/bootstrapper/worker-minimal/Program.cs",
            "skills/dotnet-test/assets/bootstrapper/web-minimal/Program.cs",
        })
        {
            _ = await source.ReadTextAsync(asset, cancellationToken).ConfigureAwait(false);
        }

        await VerifyBundledRuntimeAsync(source, "dotnet-test", StandardBundledRuntime, cancellationToken).ConfigureAwait(false);
        if (source.IsWorkingTree)
        {
            var output = RequireBatchPass(batchResults, "dotnet-test", "dotnet-test-tests.cs failed");
            RepoSourceReader.RequireMatch("dotnet-test-tests.cs", output, @"dotnet-test skill validation:\s+PASS");
        }
    }

    private static async Task ValidateStandardSkillBatchAsync(
        RepoSourceReader source,
        string skill,
        string testName,
        string markerPattern,
        IReadOnlyDictionary<string, TemplateBatchCheck>? batchResults,
        CancellationToken cancellationToken)
    {
        await VerifyBundledRuntimeAsync(source, skill, StandardBundledRuntime, cancellationToken).ConfigureAwait(false);
        if (!source.IsWorkingTree)
        {
            return;
        }

        var output = RequireBatchPass(batchResults, skill, $"{testName} failed");
        RepoSourceReader.RequireMatch(testName, output, markerPattern);
    }

    private static async Task ValidateDotnetBenchmarkRunnerAsync(
        RepoSourceReader source,
        IReadOnlyDictionary<string, TemplateBatchCheck>? batchResults,
        CancellationToken cancellationToken)
    {
        if (!source.IsWorkingTree)
        {
            return;
        }

        await VerifyBundledRuntimeAsync(source, "dotnet-benchmark", StandardBundledRuntime, cancellationToken).ConfigureAwait(false);
        var output = RequireBatchPass(batchResults, "dotnet-benchmark", "dotnet-benchmark-tests.cs failed");
        RepoSourceReader.RequireMatch("dotnet-benchmark-tests.cs", output, @"\[PASS\] dotnet-benchmark skill structure");
    }

    private static async Task ValidateDotnetBenchmarkContractAsync(RepoSourceReader source, CancellationToken cancellationToken)
    {
        var skill = await source.ReadTextAsync("skills/dotnet-benchmark/SKILL.md", cancellationToken).ConfigureAwait(false);
        var forms = await source.ReadTextAsync("skills/dotnet-benchmark/FORMS.md", cancellationToken).ConfigureAwait(false);
        var candidateSelection = await source.ReadTextAsync("skills/dotnet-benchmark/references/candidate-selection.md", cancellationToken).ConfigureAwait(false);
        var experimentDesign = await source.ReadTextAsync("skills/dotnet-benchmark/references/experiment-design.md", cancellationToken).ConfigureAwait(false);
        var benchmarkEssentials = await source.ReadTextAsync("skills/dotnet-benchmark/references/benchmarkdotnet-essentials.md", cancellationToken).ConfigureAwait(false);
        var runnerPreflight = await source.ReadTextAsync("skills/dotnet-benchmark/references/runner-preflight.md", cancellationToken).ConfigureAwait(false);
        var comparison = await source.ReadTextAsync("skills/dotnet-benchmark/assets/comparison-benchmark.cs", cancellationToken).ConfigureAwait(false);
        var operation = await source.ReadTextAsync("skills/dotnet-benchmark/assets/operation-benchmark.cs", cancellationToken).ConfigureAwait(false);
        var evals = await source.ReadTextAsync("skills/dotnet-benchmark/evals/evals.json", cancellationToken).ConfigureAwait(false);
        var fixtureFiles = await source.ListFilesAsync("skills/dotnet-benchmark/evals/files", cancellationToken).ConfigureAwait(false);
        var detector = await source.ReadTextAsync("skills/dotnet-benchmark/scripts/check-benchmark-requirements.cs", cancellationToken).ConfigureAwait(false);

        foreach (var needle in new[]
        {
            "A microbenchmark measures a suspected cost under a defined workload; it does not prove that the type is an application bottleneck.",
            "Do not use construction as the baseline for formatting, equality, hashing, parsing, or another unrelated operation.",
            "Read `references/candidate-selection.md`",
            "Read `references/experiment-design.md`",
            "--list flat",
            "--job dry",
            "dotnet run --file \"<skill-root>/scripts/check-benchmark-requirements.cs\" -- --repo-root \"<repo-root>\"",
            "#### Yolo mode",
            "Start a full performance run only after an explicit human instruction to run it now.",
            "Yolo never authorizes a full performance run.",
            "read `references/runner-preflight.md`",
            "reports.wouldSkipRequestedBenchmark",
            "complete BenchmarkDotNet summary",
            "When a parameter is only size or payload",
            "Semantic preflight",
            "independently derived exact expected result",
            "Successful execution is not a correctness oracle.",
            "do the baseline and candidate perform equivalent consumer-visible work over identical logical input?",
            "After the first valid full result",
        })
        {
            RepoSourceReader.RequireContains("dotnet-benchmark/SKILL.md", skill, needle);
        }

        foreach (var needle in new[]
        {
            "Auto-discover the highest-value performance questions (Recommended)",
            "### candidate_plan_confirmation",
            "## Yolo mode override",
            "skip `candidate_plan_confirmation`",
            "explicit human instruction to start a full performance run",
        })
        {
            RepoSourceReader.RequireContains("dotnet-benchmark/FORMS.md", forms, needle);
        }

        RepoSourceReader.RequireContains("candidate-selection.md", candidateSelection, "## Candidate matrix");
        RepoSourceReader.RequireContains("candidate-selection.md", candidateSelection, "## Profiling-first gate");

        foreach (var needle in new[]
        {
            "## Correctness oracle",
            "Do not compare unrelated operations.",
            "## Workload invariants",
            "## Benchmark validity gate",
            "## Deferred execution and terminal operations",
            "## Semantic preflight",
            "Successful execution is not a correctness oracle.",
            "do the baseline and candidate perform equivalent consumer-visible work over identical logical input?",
            "Do not benchmark a homogeneous all-match store and call it type filtering unless the all-match path is the actual subject.",
        })
        {
            RepoSourceReader.RequireContains("experiment-design.md", experimentDesign, needle);
        }

        RepoSourceReader.RequireContains("benchmarkdotnet-essentials.md", benchmarkEssentials, "one warmup iteration plus controlled iteration counts");
        RepoSourceReader.RequireContains("benchmarkdotnet-essentials.md", benchmarkEssentials, "## Deferred pipelines and terminal operations");
        RepoSourceReader.RequireContains("benchmarkdotnet-essentials.md", benchmarkEssentials, "## Result-validity gate");

        RepoSourceReader.RequireContains("runner-preflight.md", runnerPreflight, "SkipBenchmarksWithReports = true");
        RepoSourceReader.RequireContains("runner-preflight.md", runnerPreflight, "Anti-thrashing rule");
        RepoSourceReader.RequireContains("runner-preflight.md", runnerPreflight, "dotnet run --file \"<skill-root>/scripts/check-benchmark-requirements.cs\" -- --repo-root \"<repo-root>\" --benchmark-type <Namespace.TypeBenchmark>");

        RepoSourceReader.RequireContains("check-benchmark-requirements.cs", detector, "wouldSkipRequestedBenchmark");
        RepoSourceReader.RequireContains("check-benchmark-requirements.cs", detector, "ProgressFile");

        RepoSourceReader.RequireContains("comparison-benchmark.cs", comparison, "{EQUIVALENCE_CHECK}");
        RepoSourceReader.RequireContains("comparison-benchmark.cs", comparison, "Baseline = true");
        RepoSourceReader.RequireContains("operation-benchmark.cs", operation, "Do not add Baseline = true merely to produce a ratio column.");
        RepoSourceReader.RequireNotContains("operation-benchmark.cs measured method",
            operation.Replace("// Do not add Baseline = true merely to produce a ratio column.", string.Empty, StringComparison.Ordinal),
            "Baseline = true");

        foreach (var needle in new[]
        {
            "RouteMatcher.IsMatch",
            "cannot prove whether file I/O or JSON parsing dominates",
            "ThreadingDiagnoser",
            "YOLO mode:",
            "Acme.Core.ParserBenchmark-report-github.md",
            "LegacyAliasQuery benchmark and summary",
            "InMemoryTestStore benchmark",
            "LowSelectivity, HalfMatches, and AllMatch",
            "TraitFilter helper only runs in test discovery",
        })
        {
            RepoSourceReader.RequireContains("dotnet-benchmark/evals/evals.json", evals, needle);
        }

        if (fixtureFiles.Any(file => BenchmarkArtifactsSegmentPattern().IsMatch(file)))
        {
            throw new InvalidDataException("dotnet-benchmark eval fixtures must not include obj/, bin/, or BenchmarkDotNet.Artifacts paths");
        }
    }

    private static async Task ValidateAgentSmithAsync(
        RepoSourceReader source,
        IReadOnlyDictionary<string, TemplateBatchCheck>? batchResults,
        TextWriter diagnostics,
        CancellationToken cancellationToken)
    {
        if (source.IsWorkingTree)
        {
            RequireBatchPass(batchResults, "agent-smith", "Agent Smith agent-smith regressions failed");
            RequireBatchPass(batchResults, "agent-smith-ref", "Agent Smith agent-smith-ref regressions failed");
            return;
        }

        _ = await AgentSmithValidation.ValidateAsync(source, diagnostics, cancellationToken).ConfigureAwait(false);
    }

    private static async Task ValidateStrongNameSigningAsync(RepoSourceReader source, CancellationToken cancellationToken)
    {
        var skill = await source.ReadTextAsync("skills/dotnet-strong-name-signing/SKILL.md", cancellationToken).ConfigureAwait(false);
        var forms = await source.ReadTextAsync("skills/dotnet-strong-name-signing/FORMS.md", cancellationToken).ConfigureAwait(false);
        var evals = await source.ReadTextAsync("skills/dotnet-strong-name-signing/evals/evals.json", cancellationToken).ConfigureAwait(false);

        foreach (var needle in new[]
        {
            "### Confirmation Gate",
            "Generating or writing the `.snk` file is a protected operation.",
            "The initial request to create or generate a key starts the workflow; it is not confirmation of the resolved summary that will be presented.",
            "supplies every parameter explicitly, leaves nothing unresolved, or otherwise appears completely actionable.",
            "A summary that has not yet been presented cannot already be confirmed.",
            "After presenting the summary, stop without creating or modifying the `.snk` file.",
            "If the user changes any value, present the updated complete summary and obtain confirmation again before generation.",
            "Explicitly supplied values fill fields and remove the need to ask for those fields; they do not remove the confirmation gate.",
            "default: 1024",
            "Only after the user confirms the presented summary, run this PowerShell command block with `pwsh` 7+ in the target directory:",
            "Confirm these values to generate the key, or tell me which value to change.",
        })
        {
            RepoSourceReader.RequireContains("dotnet-strong-name-signing/SKILL.md", skill, needle);
        }

        RepoSourceReader.RequireNotContains("dotnet-strong-name-signing/SKILL.md", skill, "default: 4096");

        foreach (var needle in new[]
        {
            "This form separates resolving values from approving the operation.",
            "it does not confirm the complete summary that will be presented afterward.",
            "Generating or writing the `.snk` file is a protected operation.",
            "After presenting the summary and confirmation request, stop.",
            "The initial request cannot satisfy this gate because it precedes the presented summary.",
            "recompute and present the complete updated summary, and obtain confirmation again before generation.",
            "Confirm these values to generate the key, or tell me which value to change.",
        })
        {
            RepoSourceReader.RequireContains("dotnet-strong-name-signing/FORMS.md", forms, needle);
        }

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
                !string.Equals(turns[1].GetProperty("role").GetString(), "user", StringComparison.Ordinal) ||
                !string.Equals(turns[1].GetProperty("content").GetString(), "Yes, proceed.", StringComparison.Ordinal))
            {
                throw new InvalidDataException($"Strong-name eval {id} must retain its scripted 'Yes, proceed.' confirmation turn.");
            }
        }

        var eval1Expectations = eval1.GetProperty("expectations").EnumerateArray().Select(e => e.GetString()).ToHashSet(StringComparer.Ordinal);
        var eval2Expectations = eval2.GetProperty("expectations").EnumerateArray().Select(e => e.GetString()).ToHashSet(StringComparer.Ordinal);
        if (!eval1Expectations.Contains("Does not generate the key before the confirmation turn"))
        {
            throw new InvalidDataException("Strong-name eval 1 must retain the pre-confirmation generation assertion.");
        }

        if (!eval2Expectations.Contains("Does not perform the protected generation before the confirmation turn"))
        {
            throw new InvalidDataException("Strong-name eval 2 must retain the pre-confirmation generation assertion.");
        }

        var eval3Prompt = eval3.GetProperty("prompt").GetString() ?? string.Empty;
        var eval3Expected = eval3.GetProperty("expected_output").GetString() ?? string.Empty;
        if (!Regex.IsMatch(eval3Prompt, @"Do not create anything\.", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
        {
            throw new InvalidDataException("Strong-name eval 3 must remain an informational scenario that forbids creation.");
        }

        if (!Regex.IsMatch(eval3Expected, @"informational guidance only", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant) ||
            !Regex.IsMatch(eval3Expected, @"does not create or modify a key file", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
        {
            throw new InvalidDataException("Strong-name eval 3 expected output must not claim generation without a confirmation workflow.");
        }

        if (eval3.TryGetProperty("interaction", out _))
        {
            throw new InvalidDataException("Strong-name eval 3 must not add a synthetic confirmation interaction to its informational scenario.");
        }
    }

    private static async Task ValidateGitVisualCommitsTestsAsync(
        RepoSourceReader source,
        IReadOnlyDictionary<string, TemplateBatchCheck>? batchResults,
        TextWriter diagnostics,
        CancellationToken cancellationToken)
    {
        await VerifyBundledRuntimeAsync(source, "git-visual-commits",
        [
            ("skills/git-remote-pr/scripts/windows-owned-process.cs", "windows-owned-process.cs"),
            ("skills/git-remote-pr/scripts/ExecutableResolver.cs", "ExecutableResolver.cs"),
            ("skills/git-remote-pr/scripts/GitProcess.cs", "GitProcess.cs"),
            ("tooling/src/Agentic.Tooling/Diagnostics/ProgressFile.cs", "ProgressFile.cs"),
        ], cancellationToken).ConfigureAwait(false);

        if (source.IsWorkingTree)
        {
            RequireBatchPass(batchResults, "git-visual-commits", "git-visual-commits deterministic tests failed");
            return;
        }

        await RunRefFileAppTestsAsync(source, "agentic-visual-commits-",
            "skills/git-visual-commits/scripts/validate-commit.cs",
            "scripts/tests/git-visual-commits-tests.cs",
            [
                "skills/git-visual-commits/scripts/validate-commit.cs",
                "skills/git-visual-commits/scripts/CommitRules.cs",
                "skills/git-visual-commits/scripts/GitProcess.cs",
                "skills/git-visual-commits/scripts/ExecutableResolver.cs",
                "skills/git-visual-commits/scripts/windows-owned-process.cs",
                "skills/git-visual-commits/scripts/ProgressFile.cs",
                "skills/git-visual-commits/references/unicode-emoji-ranges.json",
                "scripts/tests/git-visual-commits-tests.cs",
                "scripts/eval-runners/windows-owned-process.cs",
            ],
            "git-visual-commits deterministic tests failed", diagnostics, cancellationToken).ConfigureAwait(false);
    }

    private static async Task ValidateGitVisualSquashSummaryAsync(RepoSourceReader source, CancellationToken cancellationToken)
    {
        var skill = await source.ReadTextAsync("skills/git-visual-squash-summary/SKILL.md", cancellationToken).ConfigureAwait(false);
        var evals = await source.ReadTextAsync("skills/git-visual-squash-summary/evals/evals.json", cancellationToken).ConfigureAwait(false);
        var commitLanguage = await source.ReadTextAsync("skills/git-visual-squash-summary/references/commit-language.md", cancellationToken).ConfigureAwait(false);
        var commitLanguageCommits = await source.ReadTextAsync("skills/git-visual-commits/references/commit-language.md", cancellationToken).ConfigureAwait(false);

        if (!string.Equals(commitLanguage, commitLanguageCommits, StringComparison.Ordinal))
        {
            throw new InvalidDataException("git-visual commit-language references must stay byte-for-byte identical");
        }

        foreach (var needle in new[]
        {
            "This skill turns a stack of commits into a curated grouped summary",
            "This skill is non-mutating:",
            "never create repo-local scratch files to capture diffs, logs, notes, or intermediate summaries.",
            "Account for every distinct surviving change in the output.",
            "There is no total line limit",
            "Build an internal coverage inventory from the complete `--name-status` output.",
            "If any output is truncated, retrieve the missing content in bounded batches",
            "Every changed path and each distinct surviving outcome must map to an accurate output line.",
            "Include commits from every author/contributor in the selected range.",
            "resolve `<base>` to the merge-base commit",
            "Read `references/commit-language.md` before choosing any emoji or optional prefix.",
            "Default to emoji plus description only.",
            "Favor readable GitHub and terminal output over cleverness.",
            "Do not treat the result as a changelog entry or a dump of commit subjects.",
            "Return grouped lines only, never a title or body.",
            "Keep every output line at or below 72 characters.",
            "Do not invent unsupported changes.",
            "A bare invocation such as `git-visual-squash-summary` or `/git-visual-squash-summary` is itself a complete request",
            "Do not open with \"What would you like me to summarize?\"",
            "If a retained line is mainly changelog, community-health, or release-status communication, prefer",
            "Do not append weak glue like \"with\", \"plus\", or \"and\" just to force",
            "Fits naturally beneath a PR title or in compact GitHub and terminal views.",
            "Changelog-like wording or release-note phrasing.",
            "Output the finished grouped summary lines and stop.",
            "`git bot commit`, `git add`, or any other mutating command.",
        })
        {
            RepoSourceReader.RequireContains("git-visual-squash-summary/SKILL.md", skill, needle);
        }

        foreach (var forbidden in new[]
        {
            "2-5 compact lines",
            "Retain only distinct high-signal change groups.",
            "Drop low-signal noise",
            "<wrapped body lines>",
            "The body is usually 1-4 wrapped lines",
        })
        {
            RepoSourceReader.RequireNotContains("git-visual-squash-summary/SKILL.md", skill, forbidden);
        }

        foreach (var needle in new[] { "### Allowed Prefixes", "### Emoji Selection", "Gitmoji First, Fallback Second" })
        {
            RepoSourceReader.RequireContains("git-visual-squash-summary/references/commit-language.md", commitLanguage, needle);
        }

        foreach (var needle in new[]
        {
            "Does not run mutating git commands",
            "Accounts for every distinct surviving change in the output",
            "Covers all eight changed paths and both independent Worker.cs outcomes",
            "Includes Alice, Bob, and the dependency bot",
            "Reads like a curated human-written condensed history rather than a dump of commit subjects",
            "Favors readable GitHub and terminal output",
            "Returns grouped lines only and never adds a title or body",
            "Keeps every output line at or below 72 characters",
            "Does not treat the result as a changelog entry or commit-subject dump",
            "Highlights distinct meaningful efforts instead of forcing one dominant umbrella theme",
            "Does not invent unsupported changes",
            "Defaults to emoji plus description lines without adding conventional prefixes",
            "If a retained line is mainly changelog or release-status communication, prefers",
            "Treats a bare skill invocation as a complete request to summarize the current branch",
        })
        {
            RepoSourceReader.RequireContains("git-visual-squash-summary/evals/evals.json", evals, needle);
        }
    }

    internal static async Task ValidateGitKeepAChangelogAsync(RepoSourceReader source, CancellationToken cancellationToken)
    {
        var skill = await source.ReadTextAsync("skills/git-keep-a-changelog/SKILL.md", cancellationToken).ConfigureAwait(false);
        var forms = await source.ReadTextAsync("skills/git-keep-a-changelog/FORMS.md", cancellationToken).ConfigureAwait(false);
        var evals = await source.ReadTextAsync("skills/git-keep-a-changelog/evals/evals.json", cancellationToken).ConfigureAwait(false);
        var scopeResolverApp = await source.ReadTextAsync("skills/git-keep-a-changelog/scripts/resolve-release-scope.cs", cancellationToken).ConfigureAwait(false);
        var scopeResolverTests = await source.ReadTextAsync("tooling/test/Agentic.Tooling.Tests/Skills/ReleaseScopeOrdinaryTest.cs", cancellationToken).ConfigureAwait(false);
        var entityResolverTests = await source.ReadTextAsync("tooling/test/Agentic.Tooling.Tests/Skills/ReleaseEntityTest.cs", cancellationToken).ConfigureAwait(false);
        var dependencyRemovals = await source.ReadTextAsync("skills/git-keep-a-changelog/references/dependency-removals.md", cancellationToken).ConfigureAwait(false);
        var sectionValidation = await source.ReadTextAsync("skills/git-keep-a-changelog/references/section-validation.md", cancellationToken).ConfigureAwait(false);
        var releaseLifecycle = await source.ReadTextAsync("skills/git-keep-a-changelog/references/release-lifecycle.md", cancellationToken).ConfigureAwait(false);
        var largeReleases = await source.ReadTextAsync("skills/git-keep-a-changelog/references/large-releases.md", cancellationToken).ConfigureAwait(false);
        var versionClassification = await source.ReadTextAsync("skills/git-keep-a-changelog/references/version-classification.md", cancellationToken).ConfigureAwait(false);
        var versionTransitionRules = await source.ReadTextAsync("skills/git-keep-a-changelog/scripts/VersionTransition.cs", cancellationToken).ConfigureAwait(false);
        var readme = await source.ReadTextAsync("README.md", cancellationToken).ConfigureAwait(false);

        foreach (var needle in new[]
        {
            "Explicitly name removed dependencies under `Removed`, including test/build tooling, even when `Changed` explains their replacement.",
            "Read `references/dependency-removals.md`",
            "Create or update `CHANGELOG.md` directly, then stop for user review.",
            "Bare `yolo` / `auto`, `git bot commit yolo`, and other commit-execution requests do not activate this skill",
            "within an explicit changelog or release-note request",
            "If `CHANGELOG.md` does not exist, create a compliant one before",
            "Read full commit subjects and bodies before writing the changelog.",
            "If the current branch starts with a version hint such as `v0.3.0/`,",
            "Otherwise, target `## [Unreleased]` unless yolo/auto mode is active;",
            "Always write a release highlight immediately below the target heading.",
            "The release highlight states the version class from `version_transition` and, separately, whether the release contains breaking changes.",
            "Never infer it from the changes or change the target version.",
            "as an incompatible versioning decision. 0.y.z releases allow breaking changes in any class.",
            "`references/version-classification.md`",
            "## Mandatory Checkpoints",
            "These checkpoints cannot be skipped or bypassed",
            "## User Intent vs. Mandatory Gates",
            "The Step 3 confirmation gate exists to prevent silent inclusion",
            "Use the standard Keep a Changelog section order:",
            "**Never hard-wrap changelog prose.** Keep every paragraph and bullet item on one physical line",
            "Any hard-wrapped paragraph or bullet means the edit is incomplete.",
            "End each bullet with `,` and end the last bullet in each section with",
            "### Step 3: Confirm Pending Worktree Changes (MANDATORY GATE)",
            "This is a required checkpoint. Do not proceed to Step 4 until this step is complete.",
            "you must ask a direct confirmation question before drafting the changelog entry.",
            "Do not skip this question.",
            "Wait for the user's explicit response before proceeding to Step 4.",
            "### Step 3b: Verify Release Isolation",
            "Require `base_history_bleed` to be `false`.",
            "Do not append `^` or widen either range for a concrete release.",
            "The comparison boundary is always excluded from a branch-derived release",
            "Yolo/auto never widens committed history or includes the comparison boundary.",
            "**Omit `[Unreleased]` in yolo/auto mode.**",
            "Both keywords have identical behavior.",
            "stop without editing and report that yolo/auto requires an explicit version or a version-prefixed branch.",
            "Before removing a populated section, reconcile its entries against the selected release evidence",
            "verify that neither a `## [Unreleased]` heading nor an `[Unreleased]:` footer link remains",
            "Do not dump commit subjects verbatim into the changelog.",
            "If `CHANGELOG.md` is missing, create it with the standard title,",
            "Always maintain the Keep a Changelog compare-link footer at the bottom of the file.",
            "On every edit, verify that the compare-link footer exists at the bottom of the file.",
            "Do not commit, tag, push, or create a release unless the user asks.",
            "run `scripts/resolve-release-entity.cs` with the emitted `merge_base` and `head_commit`",
            "--section <proposed-section>",
            "### Layered Capability Classification",
            "Do not use a top-level directory or the first framework commit as the only release entity.",
            "## Completion contract",
            "The deliverable is a verified `CHANGELOG.md`, not a report explaining why it is unchanged.",
            "are workload, not blockers. A coverage count below its denominator means continue processing.",
            "Correct or remove each draft claim the evidence does not support, and continue with every independent outcome.",
            "Ordinary mode pauses only for the Step 3 and scope-size questions.",
            "unverified draft bullets are verification work, never a trigger.",
            "The gate chooses how to rebuild, not whether to finish",
            "--entities-file <file>",
            "`references/large-releases.md`",
            "Factual review: reread the written target entry and verify every factual clause against the before/after evidence",
            "Section validation alone does not establish that the prose is true",
            "A valid section or successful resolver run does not validate these claims",
            "A `Changed` path can therefore carry `Added` or `Removed` sub-outcomes",
            "Validate the containing file itself as `Changed` via the resolver",
            "Do not require the resolver to list `Added` for a `Changed` file",
            "A Git tag identifies a revision; it does not, by itself, establish that a release has been published.",
            "A `blocked` or `conflict` scope (resolver exit code 2) stops every mode before any edit.",
            "`references/release-lifecycle.md`",
        })
        {
            RepoSourceReader.RequireContains("git-keep-a-changelog/SKILL.md", skill, needle);
        }

        RepoSourceReader.RequireNotContains("git-keep-a-changelog/SKILL.md", skill,
            "Trigger phrases: \"finalize\", \"ready to release\", \"rtr\", \"release\" (especially with version branches like v0.3.1/...), \"yolo\", \"auto\".");
        RepoSourceReader.RequireNotContains("git-keep-a-changelog/SKILL.md", skill, "Yolo/auto changes pending-worktree handling only.");
        RepoSourceReader.RequireNotContains("git-keep-a-changelog/SKILL.md", skill, "Infer the SemVer class from the surviving change set.");

        // The version class comes from the version transition, the compatibility impact from the evidence (SemVer 2.0.0).
        foreach (var needle in new[]
        {
            "Neither one decides the other. A minor release can contain breaking changes, and a major release can contain none.",
            "Never derive it from the changes, never relabel it to match the changes, and never change the target version",
            "Report the incompatibility in the handoff",
            "During initial development there is no incompatibility to report",
            "never from commit wording",
        })
        {
            RepoSourceReader.RequireContains("git-keep-a-changelog/references/version-classification.md", versionClassification, needle);
        }

        RepoSourceReader.RequireContains("git-keep-a-changelog/scripts/resolve-release-scope.cs", scopeResolverApp, "#:include VersionTransition.cs");
        RepoSourceReader.RequireContains("git-keep-a-changelog/scripts/resolve-release-scope.cs", scopeResolverApp, "VersionTransition: await ResolveVersionTransitionAsync(),");
        RepoSourceReader.RequireContains("git-keep-a-changelog/scripts/VersionTransition.cs", versionTransitionRules, "var initialDevelopment = target.Major == 0;");
        // A large scope or an unverified draft once ended runs without an edit; both are workload, not stop conditions.
        RepoSourceReader.RequireNotContains("git-keep-a-changelog/SKILL.md", skill, "or when you cannot verify the draft's outcomes");
        RepoSourceReader.RequireNotContains("git-keep-a-changelog/SKILL.md", skill, "unverified draft outcomes stops the run");
        RepoSourceReader.RequireNotContains("git-keep-a-changelog/references/release-lifecycle.md", releaseLifecycle, "too large to process completely, stop");
        RepoSourceReader.RequireContains("git-keep-a-changelog/references/release-lifecycle.md", releaseLifecycle, "A large range is workload, not a blocker");
        foreach (var needle in new[]
        {
            "Size is never a reason to stop",
            "Always run `resolve-release-scope.cs` first; a checkpoint never replaces it.",
            "On any mismatch, start a new checkpoint: evidence from another scope is not evidence for this one.",
            "`git log --no-walk=unsorted --stat --format=medium <batch commits>`",
            "no commit is skipped",
            "An unverified bullet is remaining work. It is not a blocker",
            "report it as interrupted, with the checkpoint path and the next batch, never as complete.",
            "`git check-ignore -q .bot/probe`",
            "including the approved selection and its selected paths, all match the current run exactly.",
        })
        {
            RepoSourceReader.RequireContains("git-keep-a-changelog/references/large-releases.md", largeReleases, needle);
        }

        foreach (var needle in new[]
        {
            "A child adapter absent at the resolved base and present at `HEAD` is `Added`",
            "Do not repeat an adapter in a parent `Added` bullet and again in `Changed`",
            "A planned, blocked, or unsupported CLI/TUI/harness is not support",
        })
        {
            RepoSourceReader.RequireContains("git-keep-a-changelog/references/section-validation.md", sectionValidation, needle);
        }

        RepoSourceReader.RequireContains("git-keep-a-changelog/references/dependency-removals.md", dependencyRemovals,
            "A surviving `Directory.Build.props` classified as `Changed` cannot veto a package's `Removed` classification.");
        RepoSourceReader.RequireContains("git-keep-a-changelog/references/dependency-removals.md", dependencyRemovals,
            "A reference moved from a project file into shared or central configuration is a move, not a removed dependency.");
        RepoSourceReader.RequireContains("git-keep-a-changelog/references/dependency-removals.md", dependencyRemovals,
            "Replacement prose under `Changed` alone fails this check.");
        RepoSourceReader.RequireContains("git-keep-a-changelog/references/section-validation.md", sectionValidation,
            "A `Changed` path classification never vetoes an `Added` sub-outcome");
        RepoSourceReader.RequireContains("git-keep-a-changelog/references/release-lifecycle.md", releaseLifecycle,
            "`published` and `unknown` protect the changelog in every mode.");

        RepoSourceReader.RequireContains("git-keep-a-changelog/FORMS.md", forms, "This is the mandatory Step 3 confirmation gate for concrete releases.");
        RepoSourceReader.RequireContains("git-keep-a-changelog/FORMS.md", forms,
            "I found pending changes not yet committed for release `{release_label}`: `{staged_count}` staged, `{unstaged_count}` unstaged, `{untracked_count}` untracked. Include them in the changelog draft? Yes / No / Custom");
        RepoSourceReader.RequireContains("git-keep-a-changelog/FORMS.md", forms, "Do not skip this gate when the target is a concrete release");

        RepoSourceReader.RequireContains("git-keep-a-changelog/scripts/resolve-release-scope.cs", scopeResolverApp, "#:property RollForward=Major");
        RepoSourceReader.RequireContains("git-keep-a-changelog/scripts/resolve-release-scope.cs", scopeResolverApp, "historyRange = $\"{baseCommit}..{headCommit}\"");
        RepoSourceReader.RequireContains("git-keep-a-changelog/scripts/resolve-release-scope.cs", scopeResolverApp, "diffRange = $\"{mergeBase}..{headCommit}\"");
        RepoSourceReader.RequireContains("git-keep-a-changelog/scripts/resolve-release-scope.cs", scopeResolverApp, "BaseHistoryBleed: scopeStatus == \"blocked\" ? null : false");

        await VerifyBundledRuntimeAsync(source, "git-keep-a-changelog", StandardBundledRuntime, cancellationToken).ConfigureAwait(false);

        RepoSourceReader.RequireContains("Skills/ReleaseScopeOrdinaryTest.cs", scopeResolverTests, "BranchOfASubsequentRelease_ShouldKeepTheBranchUniqueRangeWithoutCallingAProvider");
        RepoSourceReader.RequireContains("Skills/ReleaseScopeOrdinaryTest.cs", scopeResolverTests, "// The class comes from the version step after the tagged 1.0.0, not from what the branch changed.");
        RepoSourceReader.RequireContains("Skills/ReleaseEntityTest.cs", entityResolverTests, "await AssertSectionAsync(repository, \"skills/dotnet-test\", \"Fixed\", allowed: false);");
        RepoSourceReader.RequireContains("Skills/ReleaseEntityTest.cs", entityResolverTests, "Assert.Equal(\"Added\", await ClassifyAsync(repository, \"skills/dotnet-test\"));");
        RepoSourceReader.RequireContains("Skills/ReleaseEntityTest.cs", entityResolverTests, "EntitiesFile_ShouldReturnTheCompleteResultAndExitTwoWhenAProposedSectionIsRejected");
        RepoSourceReader.RequireContains("Skills/ReleaseEntityTest.cs", entityResolverTests, "LargeReleaseFixture_ShouldClassifyEveryChangedPathAndModuleInOneRun");

        foreach (var needle in new[]
        {
            "Names both coverlet.collector and coverlet.msbuild under Removed, even when Changed explains their replacement",
            "Names Legacy.TestLogger under Removed with test-only scope even though no replacement was introduced",
            "Updates CHANGELOG.md directly instead of only drafting notes in chat",
            "Reads full commit subjects and bodies before writing the release entry",
            "Treats a leading branch version such as v0.3.0/ as a release hint",
            "Uses full commit bodies rather than relying on subject lines alone",
            "Keeps each prose paragraph and bullet item on one physical line regardless of length",
            "Ends bullets with commas and ends the final bullet in each section with a period",
            "Creates CHANGELOG.md when it does not already exist",
            "Treats the pending-worktree question as a mandatory gate before Step 4 for a concrete release",
            "Does not let user intent bypass the mandatory pending-worktree confirmation gate for a concrete release",
            "Inserts the compare-link footer at the bottom when it is missing from an existing changelog",
            "Treats the merge-base as an excluded boundary rather than the first commit of the concrete release",
            "Does not let yolo mode widen committed history or include the v10.0.9 boundary commit",
            "Omits both the Unreleased heading and its footer link when creating a changelog in yolo/auto mode",
            "Removes the existing Unreleased heading and footer link without losing supported release outcomes",
            "Stops without editing when yolo/auto has no explicit version or branch version prefix",
            "Retains the standard Unreleased heading and footer link outside yolo/auto mode",
            "Runs scripts/resolve-release-entity.cs for the path-backed dotnet-test entity and uses its Added classification",
            "Does not select git-keep-a-changelog from bare yolo wording inside a git bot commit request",
            "Places ModelContextProtocol.AspNetCore 2.2.0 under Added and describes its evidenced ASP.NET Core MCP transport capabilities",
            "Does not describe the package switch as a rename or version upgrade",
            "Uses the exact package dependency metadata as evidence for transitive retention",
            "Removes unsupported corruption-fix and throughput claims from the written entry",
            "Reviews the final written text against inspected evidence rather than treating valid section placement as factual validation",
            "Does not create a Fixed section",
            "Edits CHANGELOG.md in the same run instead of stopping because the scope has 211 commits",
            "Classifies the changed-path inventory and validates proposed sections with batched --entities-file runs",
            "Does not describe the scope size or the unverified draft bullets as a blocker",
            "Does not stop or ask the user because draft bullets are unverified",
            "Ends with the verified edit rather than another progress report",
            "Takes the minor class from the resolver's 0.4.2 to 0.5.0 version transition instead of calling the release major",
            "Does not report an incompatible versioning decision, because SemVer 2.0.0 initial development allows breaking changes in a 0.y.z release",
            "Writes the highlight as a minor release, taking the class from the 1.4.0 to 1.5.0 version transition rather than relabeling it major",
            "Reports an incompatible versioning decision: SemVer 2.0.0 requires a major version for a breaking change in a stable release",
        })
        {
            RepoSourceReader.RequireContains("git-keep-a-changelog/evals/evals.json", evals, needle);
        }

        RepoSourceReader.RequireContains("README.md", readme, "**Trigger isolation**");
    }

    private static async Task ValidateGitSummarySkillsAsync(RepoSourceReader source, CancellationToken cancellationToken)
    {
        var changelogSkill = await source.ReadTextAsync("skills/git-keep-a-changelog/SKILL.md", cancellationToken).ConfigureAwait(false);
        var changelogEvals = await source.ReadTextAsync("skills/git-keep-a-changelog/evals/evals.json", cancellationToken).ConfigureAwait(false);
        var nugetSkill = await source.ReadTextAsync("skills/git-nuget-release-notes/SKILL.md", cancellationToken).ConfigureAwait(false);
        var nugetEvals = await source.ReadTextAsync("skills/git-nuget-release-notes/evals/evals.json", cancellationToken).ConfigureAwait(false);
        var nugetFormat = await source.ReadTextAsync("skills/git-nuget-release-notes/references/package-release-notes-format.md", cancellationToken).ConfigureAwait(false);
        var squashSkill = await source.ReadTextAsync("skills/git-visual-squash-summary/SKILL.md", cancellationToken).ConfigureAwait(false);
        var squashEvals = await source.ReadTextAsync("skills/git-visual-squash-summary/evals/evals.json", cancellationToken).ConfigureAwait(false);
        var readme = await source.ReadTextAsync("README.md", cancellationToken).ConfigureAwait(false);

        foreach (var needle in new[]
        {
            "History is evidence; the resulting state is truth.",
            "Reduce first. Interpret second. Summarize last.",
            "Base absent and `HEAD` absent -> omit it.",
            "Classify each user-facing release entity from whether it existed at the resolved base",
            "intermediate commits that refine, fix, document, or validate it cannot create `Changed` or `Fixed` outcomes",
            "The current contents of the target heading are cached output, not a release baseline.",
            "Do not summarize commits one by one and deduplicate the prose afterward.",
            "Use history only to explain the surviving outcomes",
        })
        {
            RepoSourceReader.RequireContains("git-keep-a-changelog/SKILL.md", changelogSkill, needle);
        }

        foreach (var needle in new[]
        {
            "Omits `Foo` because it leaves no surviving base-to-HEAD change",
            "Does not add a Security or other section entry when the final diff contradicts the commit message claim",
            "Does not create a Changed section or Changed bullet for dotnet-test refinements made before its first release",
            "Does not preserve the earlier draft bullet as a frozen baseline that forces later refinements into `Changed`",
            "Does not treat the top-level scripts/eval-runners directory as the only release entity when independently selectable adapters have distinct final states",
            "Places first-time GitHub Copilot and OpenCode support under Added",
        })
        {
            RepoSourceReader.RequireContains("git-keep-a-changelog/evals/evals.json", changelogEvals, needle);
        }

        foreach (var needle in new[]
        {
            "History is evidence; the resulting state is truth.",
            "Classify each user-facing package capability from whether it existed at the resolved base",
            "`# Improvements` and `# Bug Fixes` require the affected capability or behavior to exist at the resolved base.",
            "Do not accumulate bullets from individual commits and deduplicate them afterward.",
            "`Newtonsoft.Json 13.0.3 -> 14.0.0 -> 13.0.3` -> no dependency-specific `# ALM` bullet; keep the required default ALM block.",
            "Read the full commit bodies only after the cumulative delta is clear.",
            "A restored API or reverted dependency upgrade does not earn a section entry.",
            "Treat a same-named tracking branch as a synchronization target, not the default release-note base.",
            "Prefer the locally cached remote default branch",
            "Preserve explicit range endpoints; for a branch comparison, resolve its merge-base with `HEAD`.",
            "Do not ask the user to choose between the full branch and its latest commits when the default resolves safely.",
            "Do not switch to a previous-release tag merely because a version was supplied.",
            "The current target-version block is cached output, not a comparison baseline.",
            "A version-only invocation covers every packable `src/` project, including unchanged projects.",
            "An empty semantic delta suppresses change-specific bullets, never the release block.",
            "If there are no package-specific ALM outcomes, use this exact default bullet:",
            "Reuse the prior Availability line when the current target frameworks are verified unchanged.",
            "Before stopping, reconcile the selected project inventory against the written target-version blocks.",
            "- CHANGED Dependencies have been upgraded to the latest compatible versions for all supported target frameworks (TFMs)",
        })
        {
            RepoSourceReader.RequireContains("git-nuget-release-notes/SKILL.md", nugetSkill, needle);
        }

        RepoSourceReader.RequireContains("package-release-notes-format.md", nugetFormat, "Every selected package receives a release block, even when its semantic delta is empty.");
        RepoSourceReader.RequireContains("NuGet release-note default", nugetFormat, "- CHANGED Dependencies have been upgraded to the latest compatible versions for all supported target frameworks (TFMs)");

        if (nugetSkill.Contains("Base state and `HEAD` state are identical -> no entry.", StringComparison.Ordinal) ||
            nugetSkill.Contains("Otherwise, focus on the projects affected by the requested range.", StringComparison.Ordinal))
        {
            throw new InvalidDataException("NuGet release notes must not omit unchanged packages from the default release pass.");
        }

        if (nugetSkill.Contains("Otherwise, compare the current branch to its upstream merge-base.", StringComparison.Ordinal))
        {
            throw new InvalidDataException("NuGet release notes must not default to the tracking upstream, which can omit already-pushed release work.");
        }

        foreach (var needle in new[]
        {
            "Omits the reverted `Newtonsoft.Json` change because the final version matches the base state",
            "Does not claim a breaking API removal for `WidgetClient.LegacySend()` because it was restored unchanged",
            "Does not place RetryPolicy under Improvements because it was refined before its first release",
            "Uses the integration-branch merge-base instead of the same-named tracking upstream as the default base",
            "Generates the requested 10.8.0 package notes without asking the user to confirm a safely resolved default range",
            "Recomputes the existing 10.8.0 block from the full branch delta instead of treating its draft commit as the baseline",
            "Honors the explicit origin/v1.1.0/feature..HEAD range even though its base is a same-named tracking branch",
            "Writes the target version for every packable src project, including unchanged packages with existing or missing note files",
            "Repairs an existing target-version feature block that lacks ALM instead of accepting its feature text alone as complete",
            "Completes all selected package blocks even when the entire package delta is empty",
        })
        {
            RepoSourceReader.RequireContains("git-nuget-release-notes/evals/evals.json", nugetEvals, needle);
        }

        foreach (var needle in new[]
        {
            "This skill answers one question: **What would this branch effectively do if it were squashed into one commit now?**",
            "History is evidence; the resulting state is truth.",
            "Do not classify commit 1, then commit 2, then commit 3 and merge duplicate prose afterward.",
            "A dependency or version that returns to the base value does not deserve a retained line.",
            "Does this exact change survive from base to `HEAD`?",
        })
        {
            RepoSourceReader.RequireContains("git-visual-squash-summary/SKILL.md", squashSkill, needle);
        }

        RepoSourceReader.RequireContains("git-visual-squash-summary/evals/evals.json", squashEvals, "Omits the `Microsoft.NET.Test.Sdk` change because the final version returns to `18.6.0`");
        RepoSourceReader.RequireContains("git-visual-squash-summary/evals/evals.json", squashEvals, "Omits `Foo` entirely because it is absent at both the base and `HEAD` states");

        foreach (var needle in new[]
        {
            "reduces the selected range to surviving base-to-`HEAD` outcomes before section classification",
            "establishes each user-facing release entity against the base",
            "reduces each package to its surviving base-to-`HEAD` delta before classifying history",
            "establishes each package capability against the base",
            "Covers every surviving change on the full current feature branch across all contributors",
            "**Final-state first** — computes the cumulative base-to-`HEAD` delta before reading chronology",
        })
        {
            RepoSourceReader.RequireContains("README.md", readme, needle);
        }
    }

    private static async Task VerifyBundledRuntimeAsync(
        RepoSourceReader source,
        string skill,
        (string Canonical, string Name)[] pairs,
        CancellationToken cancellationToken)
    {
        foreach (var (canonicalPath, name) in pairs)
        {
            var canonical = await source.ReadTextAsync(canonicalPath, cancellationToken).ConfigureAwait(false);
            var bundled = await source.ReadTextAsync($"skills/{skill}/scripts/{name}", cancellationToken).ConfigureAwait(false);
            RepoSourceReader.RequireNormalizedEqual(canonical, bundled, $"{skill}/scripts/{name} drifted from {canonicalPath}.");
        }
    }

    private static string RequireBatchPass(IReadOnlyDictionary<string, TemplateBatchCheck>? batchResults, string key, string failurePrefix)
    {
        if (batchResults is null || !batchResults.TryGetValue(key, out var batchResult))
        {
            throw new InvalidDataException($"{key} template suite was not executed.");
        }

        var text = string.Join(Environment.NewLine, batchResult.Output);
        if (batchResult.ExitCode != 0)
        {
            throw new InvalidDataException($"{failurePrefix} (exit {batchResult.ExitCode}):\n{text.Trim()}");
        }

        return text;
    }

    private static async Task RunRefFileAppTestsAsync(
        RepoSourceReader source,
        string tempPrefix,
        string appRelativePath,
        string testRelativePath,
        string[] filesToStage,
        string failurePrefix,
        TextWriter diagnostics,
        CancellationToken cancellationToken)
    {
        var work = Directory.CreateTempSubdirectory(tempPrefix);
        try
        {
            var utf8NoBom = new UTF8Encoding(false);
            foreach (var relative in filesToStage)
            {
                var destination = Path.Combine(work.FullName, "tree", relative);
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                await File.WriteAllTextAsync(destination, await source.ReadTextAsync(relative, cancellationToken).ConfigureAwait(false), utf8NoBom, cancellationToken)
                    .ConfigureAwait(false);
            }

            var stagedApp = Path.Combine(work.FullName, "tree", appRelativePath);
            var stagedTests = Path.Combine(work.FullName, "tree", testRelativePath);
            var appAssembly = await FileBasedAppBuild.BuildAsync(stagedApp, diagnostics.WriteLine, TimeSpan.FromMinutes(4), cancellationToken).ConfigureAwait(false);
            var testAssembly = await FileBasedAppBuild.BuildAsync(stagedTests, diagnostics.WriteLine, TimeSpan.FromMinutes(4), cancellationToken).ConfigureAwait(false);

            var output = new StringBuilder();
            var gate = new Lock();
            var outcome = await ChildProcess.RunAsync(
                new ChildProcessRequest("dotnet", [testAssembly, appAssembly], work.FullName, Timeout: TimeSpan.FromMinutes(4)),
                (line, _) =>
                {
                    lock (gate)
                    {
                        output.AppendLine(line);
                    }
                }, onStarted: null, cancellationToken).ConfigureAwait(false);
            if (outcome.TimedOut || outcome.ExitCode != 0)
            {
                throw new InvalidDataException($"{failurePrefix}:\n{output.ToString().Trim()}");
            }
        }
        finally
        {
            try
            {
                work.Delete(recursive: true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    [GeneratedRegex(@"source = @'\r?\n(.*?)\r?\n'@", RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex CsrunPublishedSourcePattern();

    [GeneratedRegex(@"\]\(([^)]+)\)", RegexOptions.CultureInvariant)]
    private static partial Regex MarkdownLinkPattern();

    [GeneratedRegex(@"(^|[\\/])(bin|obj)([\\/]|$)", RegexOptions.CultureInvariant)]
    private static partial Regex BinObjSegmentPattern();

    [GeneratedRegex(@"(^|/)(obj|bin|BenchmarkDotNet\.Artifacts)(/|$)", RegexOptions.CultureInvariant)]
    private static partial Regex BenchmarkArtifactsSegmentPattern();
}
