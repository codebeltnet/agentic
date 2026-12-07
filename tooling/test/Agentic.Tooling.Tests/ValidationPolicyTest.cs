using Agentic.Tooling.Tests.Skills;
using Agentic.Tooling.Validation;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests;

public sealed class ValidationPolicyTest(ITestOutputHelper output) : Test(output)
{
    [Theory]
    [InlineData("evals/files/document.md", true)]
    [InlineData("evals/files/missing.md", false)]
    [InlineData("evals/files/../other.md", false)]
    [InlineData("outside.md", false)]
    [InlineData("C:/evals/files/document.md", false)]
    public void Metadata_ShouldRequireExistingSkillRelativeFixtures(string fixture, bool expectedPass)
    {
        var content = $$"""
            { "skill_name": "example", "evals": [{ "id": 20.1, "prompt": "Prompt", "expected_output": "Output",
                "workspace": { "git": false }, "files": ["{{fixture}}"] }] }
            """;
        void Validate() => SkillMetadataValidation.CheckEvals("example", "evals/evals.json", content,
            path => path == "skills/example/evals/files/document.md");

        if (expectedPass)
        {
            Validate();
        }
        else
        {
            Assert.Throws<InvalidDataException>(Validate);
        }
    }

    [Fact]
    public void Metadata_ShouldCountFoldedDescriptionText()
    {
        var limit = new string('a', 1022);
        SkillMetadataValidation.CheckDescription("SKILL.md", $"---\nname: example\ndescription: >\n  {limit}\n  b\n---\n");
        Assert.Throws<InvalidDataException>(() => SkillMetadataValidation.CheckDescription("SKILL.md",
            $"---\nname: example\ndescription: >\n  {limit}\n  bb\n---\n"));
    }

    [Fact]
    public void ToolingLanguagePolicy_ShouldExemptFixturesThirdPartyAssetsAndRecordedLaunchers()
    {
        string[] paths =
        [
            "scripts/new.ps1", "tooling/tests/new.py", "skills/example/scripts/new.sh",
            "scripts/sync-skill-install.ps1", "tooling/test/fixtures/new.py", "scripts/eval-runners/tests/fixtures/case.ps1",
            "skills/example/evals/files/new.sh", "skills/example/assets/new.js", "skills/skill-creator/scripts/new.py",
            "tooling/vendor/new.py", "scripts/tool.cs",
        ];

        Assert.Equal(["scripts/new.ps1", "skills/example/scripts/new.sh", "tooling/tests/new.py"],
            ToolingLanguagePolicy.FindViolations(paths, path => !path.EndsWith(".cs", StringComparison.Ordinal)));
        Assert.DoesNotContain("scripts/validate-skill-templates.ps1", ToolingLanguagePolicy.AcceptedMinimalWrappers);
        Assert.Contains("scripts/validate-skill-templates.ps1", ToolingLanguagePolicy.TemporaryWave4Exemptions);
        Assert.Contains("scripts/test-validation-suites.ps1", ToolingLanguagePolicy.TemporaryWave4Exemptions);
        Assert.Contains("scripts/tests/test-validate-local.ps1", ToolingLanguagePolicy.TemporaryWave4Exemptions);
        Assert.Empty(ToolingLanguagePolicy.AcceptedMinimalWrappers.Intersect(ToolingLanguagePolicy.TemporaryWave4Exemptions, StringComparer.Ordinal));
    }

    [Fact]
    public void IsolatedDotNetEnvironment_ShouldDisableGlobalToolPathAndUseTrailingSeparatorForNuGetPackages()
    {
        using var temp = new TempDirectory();
        var env = RepositoryValidation.CreateIsolatedDotNetEnvironment(temp.Path);

        Assert.Equal(temp.Path, env["DOTNET_CLI_HOME"]);
        Assert.Equal("false", env["DOTNET_ADD_GLOBAL_TOOLS_TO_PATH"]);
        Assert.Equal(Path.Combine(temp.Path, "share"), env["XDG_DATA_HOME"]);
        Assert.True(Path.EndsInDirectorySeparator(env["NUGET_PACKAGES"]));
    }

    [Theory]
    [InlineData("current", false)]
    [InlineData("historical-inline", false)]
    [InlineData("historical-linked", false)]
    [InlineData("broken-historical-link", true)]
    [InlineData("missing-current-reference", true)]
    [InlineData("missing-historical-content", true)]
    public async Task GitVisualCommitsLocks_ShouldHandleCurrentAndHistoricalGroupingLayoutsAsync(string layoutCase, bool shouldFail)
    {
        var repoRoot = SkillScript.RepositoryRoot;
        const string skillPath = "skills/git-visual-commits/SKILL.md";
        const string examplesPath = "skills/git-visual-commits/references/grouping-examples.md";
        var currentSkill = await File.ReadAllTextAsync(Path.Combine(repoRoot, skillPath), TestContext.Current.CancellationToken);
        var examples = await File.ReadAllTextAsync(Path.Combine(repoRoot, examplesPath), TestContext.Current.CancellationToken);

        var gitRef = layoutCase is "current" or "missing-current-reference" ? null : "fixture-ref";
        var missingExamples = layoutCase is "historical-inline" or "broken-historical-link" or "missing-current-reference" or "missing-historical-content";
        var fixtureSkill = currentSkill;
        if (layoutCase is "historical-inline" or "missing-historical-content")
        {
            fixtureSkill = currentSkill.Replace("[grouping-examples.md](references/grouping-examples.md)", string.Empty, StringComparison.Ordinal);
            if (layoutCase == "historical-inline")
            {
                fixtureSkill += "\n" + examples;
            }
        }

        var reader = new RepoSourceReader(repoRoot, gitRef, (relativePath, ct) =>
        {
            if (relativePath == skillPath)
            {
                return Task.FromResult(fixtureSkill);
            }

            if (relativePath == examplesPath && missingExamples)
            {
                throw new InvalidDataException("Missing grouping examples fixture");
            }

            return File.ReadAllTextAsync(Path.Combine(repoRoot, relativePath), ct);
        });

        if (shouldFail)
        {
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                SkillContractsValidation.ValidateGitVisualCommitsLocksAsync(reader, TestContext.Current.CancellationToken));
        }
        else
        {
            await SkillContractsValidation.ValidateGitVisualCommitsLocksAsync(reader, TestContext.Current.CancellationToken);
        }
    }

    [Theory]
    [InlineData(null, null, false)]
    [InlineData("skills/git-keep-a-changelog/SKILL.md", "Never infer it from the changes or change the target version.", true)]
    [InlineData("skills/git-keep-a-changelog/references/version-classification.md", "During initial development there is no incompatibility to report", true)]
    public async Task GitKeepAChangelogContract_ShouldRequireTheVersionClassToComeFromTheTransition(string? path, string? removedRule, bool shouldFail)
    {
        var repoRoot = SkillScript.RepositoryRoot;
        var reader = new RepoSourceReader(repoRoot, string.Empty, async (relativePath, ct) =>
        {
            var text = await File.ReadAllTextAsync(Path.Combine(repoRoot, relativePath), ct);
            return relativePath == path ? text.Replace(removedRule!, string.Empty, StringComparison.Ordinal) : text;
        });

        if (shouldFail)
        {
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                SkillContractsValidation.ValidateGitKeepAChangelogAsync(reader, TestContext.Current.CancellationToken));
        }
        else
        {
            await SkillContractsValidation.ValidateGitKeepAChangelogAsync(reader, TestContext.Current.CancellationToken);
        }
    }

    [Theory]
    [InlineData("", true)]
    [InlineData(" ", true)]
    [InlineData("HEAD", false)]
    [InlineData("fixture-ref", false)]
    public void ScaffoldMtpScope_ShouldOnlyRunAgainstWorkingTree(string gitRef, bool expected)
    {
        var reader = new RepoSourceReader(SkillScript.RepositoryRoot, gitRef);
        Assert.Equal(expected, ScaffoldTemplatesValidation.ShouldRunWorkingTreeScaffoldMtp(reader));
    }

    [Fact]
    public void LocalShellAndAiAutomationScanners_ShouldPassSelfTests()
    {
        RepositoryPoliciesValidation.ValidateLocalShellScannerSelfTests();
        Assert.True(RepositoryPoliciesValidation.MatchesAiCliLaunch("copilot -p \"grade this\""));
        Assert.True(RepositoryPoliciesValidation.MatchesAiCliLaunch("& claude -p \"run eval\""));
        Assert.True(RepositoryPoliciesValidation.MatchesAiCliLaunch("codex exec \"run eval\""));
        Assert.True(RepositoryPoliciesValidation.MatchesAiCliLaunch("Start-Process gemini -ArgumentList \"-p\", \"grade\""));
        Assert.False(RepositoryPoliciesValidation.MatchesAiCliLaunch("Supports Copilot, Claude, Codex, and Gemini skill formats."));
    }
}
