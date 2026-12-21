using Agentic.Tooling.Tests.Skills;
using Agentic.Tooling.Validation;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests;

public sealed class ValidationPolicyTest(ITestOutputHelper output) : Test(output)
{
    [Fact]
    public void CopyBuildInputs_ShouldPreserveRootAnalyzerSettingsInHistoricalFixtures()
    {
        using var source = new TempDirectory();
        using var fixture = new TempDirectory();
        Directory.CreateDirectory(source.File("src"));
        File.WriteAllText(source.File(".editorconfig"), "root = true");
        File.WriteAllText(source.File("README.md"), "Unrelated");

        AgenticCliBuild.CopyBuildInputs(source.Path, fixture.Path);

        Assert.True(File.Exists(fixture.File(".editorconfig")));
        Assert.Equal("root = true", File.ReadAllText(fixture.File(".editorconfig")));
        Assert.False(File.Exists(fixture.File("README.md")));
    }

    [Theory]
    [InlineData("BuildRunActions.ps1")]
    [InlineData("run-actions.js")]
    public void EmbeddedOutputAssets_ShouldBeStagedAndInvalidateContributorPackage(string fileName)
    {
        using var source = new TempDirectory();
        using var fixture = new TempDirectory();
        Directory.CreateDirectory(source.File("src"));
        Directory.CreateDirectory(source.File("assets/dotnet-docfx-digest"));
        var relative = $"assets/dotnet-docfx-digest/{fileName}";
        File.WriteAllText(source.File(relative), "original");
        AgenticCliBuild.CopyBuildInputs(source.Path, fixture.Path);
        Assert.Equal("original", File.ReadAllText(fixture.File(relative)));
        var original = Packaging.ContributorPackage.Fingerprint(source.Path);
        File.WriteAllText(source.File(relative), "changed");
        Assert.NotEqual(original, Packaging.ContributorPackage.Fingerprint(source.Path));
    }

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
    public async Task TemplatesMetadataGate_ShouldRejectASkillWithoutEvalsAndKeepTheResultOffTheSuiteOutput()
    {
        var ct = TestContext.Current.CancellationToken;
        using var temp = new TempDirectory();
        var skill = Path.Combine(temp.Path, "skills", "example");
        Directory.CreateDirectory(Path.Combine(skill, "evals"));
        File.WriteAllText(Path.Combine(skill, "SKILL.md"), "---\nname: example\ndescription: >\n  Use when testing the metadata gate.\n---\n# Example\n");
        File.WriteAllText(Path.Combine(skill, "evals", "evals.json"), """
            { "skill_name": "example", "evals": [{ "id": 1, "prompt": "Prompt", "expected_output": "Output", "workspace": { "git": false } }] }
            """);
        using var diagnostics = new StringWriter();

        await RepositoryValidation.ValidateSkillMetadataAsync(temp.Path, null, diagnostics, ct);

        File.Delete(Path.Combine(skill, "evals", "evals.json"));
        var failure = await Assert.ThrowsAsync<InvalidDataException>(() => RepositoryValidation.ValidateSkillMetadataAsync(temp.Path, null, diagnostics, ct));
        Assert.Contains("validate-metadata failed", failure.Message, StringComparison.Ordinal);
        Assert.Contains("evals.json", failure.Message, StringComparison.Ordinal);
        Assert.Contains("[FAILED] validate-metadata", diagnostics.ToString(), StringComparison.Ordinal);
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
    public void ScriptReferences_ShouldResolveAgainstTheRepositoryOrTheOwningSkillAndSkipHistoryAndFixtures()
    {
        string[] existing = ["tooling/sync-skill-install.ps1", "skills/example/scripts/tool.ps1"];
        (string Path, string Content)[] documents =
        [
            ("README.md", "Run `pwsh -File ./tooling/sync-skill-install.ps1` and `scripts/retired.ps1`."),
            ("skills/example/SKILL.md", "Run `scripts/tool.ps1`, not `scripts/old-helper.py`; see <skill-root>/scripts/tool.ps1."),
            ("skills/other/FORMS.md", "`scripts/tool.ps1` belongs to another skill."),
            ("CHANGELOG.md", "Removed `scripts/retired.ps1`."),
            ("skills/example/evals/files/fixture/BUILDING.md", "Run scripts/consumer.ps1."),
            ("skills/example/references/notes.txt", "scripts/not-markdown.ps1"),
            ("CONTRIBUTING.md", "See `scripts/../../outside/secret.sh` and skills/example/scripts/../../../probe.py."),
        ];

        var missing = RepositoryPoliciesValidation.FindMissingScriptReferences(documents,
            reference => reference.Contains("..", StringComparison.Ordinal) ? throw new InvalidOperationException($"'{reference}' reached the file system.") : existing.Contains(reference));

        Assert.Equal(
            ["README.md: scripts/retired.ps1", "skills/example/SKILL.md: scripts/old-helper.py", "skills/other/FORMS.md: scripts/tool.ps1",
             "CONTRIBUTING.md: scripts/../../outside/secret.sh (parent segments are not allowed)", "CONTRIBUTING.md: skills/example/scripts/../../../probe.py (parent segments are not allowed)"],
            missing);
    }

    [Fact]
    public void ToolingLanguagePolicy_ShouldExemptFixturesThirdPartyAssetsAndRecordedLaunchers()
    {
        string[] paths =
        [
            "scripts/new.ps1", "tooling/tests/new.py", "skills/example/scripts/new.sh",
            "tooling/sync-skill-install.ps1", "test/fixtures/new.py", "tooling/eval-runners/tests/fixtures/case.ps1",
            "skills/example/evals/files/new.sh", "skills/example/assets/new.js", "skills/skill-creator/scripts/new.py",
            "tooling/vendor/new.py", "scripts/tool.cs",
        ];

        Assert.Equal(["scripts/new.ps1", "skills/example/scripts/new.sh", "tooling/tests/new.py"],
            ToolingLanguagePolicy.FindViolations(paths, path => !path.EndsWith(".cs", StringComparison.Ordinal)));
        Assert.Equal(["tooling/sync-skill-install.ps1"], ToolingLanguagePolicy.AcceptedMinimalWrappers.Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData("scripts/tool.java", true)]
    [InlineData("scripts/tool.cpp", true)]
    [InlineData("scripts/tool.kt", true)]
    [InlineData("scripts/native.dll", true)]
    [InlineData("scripts/tool.ps1", true)]
    [InlineData("scripts/tool.cs", false)]
    [InlineData("scripts/data.json", false)]
    public void HasForeignExtension_ShouldFlagExecutableSourcesInEveryLanguageButCSharp(string path, bool expected)
    {
        Assert.Equal(expected, ToolingLanguagePolicy.HasForeignExtension(path));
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
    public async Task ModelFreeAutomation_ShouldRejectLiveDispatchInVerificationWorkflow()
    {
        var root = SkillScript.RepositoryRoot;
        var ct = TestContext.Current.CancellationToken;
        await RepositoryPoliciesValidation.ValidateModelFreeAutomationAsync(new RepoSourceReader(root, string.Empty), ct);
        var injected = new RepoSourceReader(root, string.Empty, async (path, token) =>
        {
            var source = await File.ReadAllTextAsync(Path.Combine(root, path), token);
            return path == ".github/workflows/verify.yml" ? source + "\n  - run: opencode run task" : source;
        });
        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            RepositoryPoliciesValidation.ValidateModelFreeAutomationAsync(injected, ct));
        Assert.Contains(".github/workflows/verify.yml", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void LocalShellAndAiAutomationScanners_ShouldPassSelfTests()
    {
        RepositoryPoliciesValidation.ValidateLocalShellScannerSelfTests();
        Assert.True(RepositoryPoliciesValidation.MatchesAiCliLaunch("copilot -p \"grade this\""));
        Assert.True(RepositoryPoliciesValidation.MatchesAiCliLaunch("& claude -p \"run eval\""));
        Assert.True(RepositoryPoliciesValidation.MatchesAiCliLaunch("codex exec \"run eval\""));
        Assert.True(RepositoryPoliciesValidation.MatchesAiCliLaunch("Start-Process gemini -ArgumentList \"-p\", \"grade\""));
        Assert.True(RepositoryPoliciesValidation.MatchesAiCliLaunch("run: claude --print task"));
        Assert.True(RepositoryPoliciesValidation.MatchesAiCliLaunch("run: opencode run task"));
        Assert.True(RepositoryPoliciesValidation.MatchesAiCliLaunch("run: dotnet eval-runner.dll fanout --iteration package"));
        Assert.False(RepositoryPoliciesValidation.MatchesAiCliLaunch("run: agentic-tooling prepare-evals --codebelt-reference"));
        Assert.False(RepositoryPoliciesValidation.MatchesAiCliLaunch("Supports Copilot, Claude, Codex, and Gemini skill formats."));
    }

    [Fact]
    public void LauncherGuidance_ShouldCoverReferenceOnlyConsumersOnce()
    {
        const string pointer = Packaging.AgenticCliVersion.LauncherPointer;
        const string reference = Packaging.AgenticCliVersion.LauncherReference;
        const string referencePath = Packaging.AgenticCliVersion.LauncherReferencePath;
        const string command = Packaging.AgenticCliVersion.CommandPrefix + " digest";
        var violations = RepositoryPoliciesValidation.FindMissingLauncherGuidance([
            ("skills/a/references/run.md", command),
            ("skills/a/SKILL.md", pointer + "\r\n"),
            ($"skills/a/{referencePath}", reference.ReplaceLineEndings("\r\n")),
            ("skills/b/references/run.md", command),
            ("skills/b/SKILL.md", "See AGENTS.md"),
            ($"skills/b/{referencePath}", reference),
            ("skills/c/SKILL.md", $"{pointer}\n{command}\n{pointer}"),
            ($"skills/c/{referencePath}", reference),
            ("skills/d/SKILL.md", "No tool"),
            ($"skills/d/{referencePath}", "# SDK launcher\n\nmentions " + Packaging.AgenticCliVersion.CommandPrefix),
            ("skills/e/SKILL.md", $"{pointer}\n{command}"),
            ($"skills/e/{referencePath}", "# SDK launcher\n\nstale\n"),
            ("skills/f/SKILL.md", $"{pointer}\n{command}"),
            ("skills/g/SKILL.md", $"{pointer}\n{Packaging.AgenticCliVersion.LauncherGuidance}\n{command}"),
            ($"skills/g/{referencePath}", reference),
        ]);
        Assert.Equal(["skills/b/SKILL.md", "skills/c/SKILL.md", $"skills/e/{referencePath}", $"skills/f/{referencePath}", "skills/g/SKILL.md"], violations);
    }

    [Fact]
    public void StampLauncherGuidance_ShouldWriteTheReferenceOnlyIntoSkillsThatRunTheTool()
    {
        using var root = new TempDirectory();
        void Write(string path, string content)
        {
            var file = Path.Combine(root.Path, path);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, content);
        }

        const string referencePath = Packaging.AgenticCliVersion.LauncherReferencePath;
        Write("skills/a/SKILL.md", Packaging.AgenticCliVersion.CommandPrefix + " digest");
        Write("skills/b/SKILL.md", "No tool");
        Write("skills/c/SKILL.md", "See references");
        Write("skills/c/references/run.md", Packaging.AgenticCliVersion.CommandPrefix + " digest");
        Write($"skills/c/{referencePath}", "stale");

        Assert.Equal([$"skills/a/{referencePath}", $"skills/c/{referencePath}"], RepositoryPoliciesValidation.StampLauncherGuidance(root.Path));
        Assert.Equal(Packaging.AgenticCliVersion.LauncherReference, File.ReadAllText(Path.Combine(root.Path, "skills/a", referencePath)));
        Assert.False(File.Exists(Path.Combine(root.Path, "skills/b", referencePath)));
        Assert.Empty(RepositoryPoliciesValidation.StampLauncherGuidance(root.Path));
    }

    [Fact]
    public void FindMisalignedToolReferences_ShouldEnforceVersionlessDnxAndRejectHardcodedPins()
    {
        var misaligned = RepositoryPoliciesValidation.FindMisalignedToolReferences(
        [
            ("skills/a/SKILL.md", "Run `dnx Codebelt.Agentic.Cli --yes -- tool --x`.\ndnx Codebelt.Agentic.Cli --yes -- tool"),
            ("skills/b/SKILL.md", "one\nRun `dnx Codebelt.Agentic.Cli@1.2.2 --yes -- tool`."),
            ("skills/c/SKILL.md", "Run `dotnet dnx Codebelt.Agentic.Cli --yes -- tool`."),
            ("skills/d/SKILL.md", "Run `dnx Codebelt.Agentic.Cli tool`."),
            ("skills/e/scripts/App.cs", "const string Package = \"Codebelt.Agentic.Cli\";"),
            ("skills/f/scripts/App.cs", "const string Package = \"Codebelt.Agentic.Cli@1.2.30\";"),
            ("skills/g/SKILL.md", "Run `dnx Codebelt.Agentic.Cli@<version> --yes -- tool`."),
            ("README.md", "Skills run `dnx Codebelt.Agentic.Cli --yes -- <capability>`; internal CI may pin `Codebelt.Agentic.Cli@<version>`."),
        ]);

        Assert.Equal(["skills/b/SKILL.md:2", "skills/c/SKILL.md:1", "skills/d/SKILL.md:1", "skills/f/scripts/App.cs:1", "skills/g/SKILL.md:1"], misaligned);
    }

    [Fact]
    public void FindAppsWithoutMajorRollForward_ShouldNameOnlyAppsThatPinTheirMajorRuntime()
    {
        var missing = RepositoryPoliciesValidation.FindAppsWithoutMajorRollForward(
        [
            ("skills/a/scripts/pinned.cs", "#:property TargetFramework=net10.0\nConsole.WriteLine();"),
            ("skills/a/scripts/rolling.cs", "#:property TargetFramework=net10.0\n#:property RollForward=Major\n"),
            ("skills/a/scripts/Included.cs", "internal static class Included;"),
        ]);

        Assert.Equal(["skills/a/scripts/pinned.cs"], missing);
    }

    [Fact]
    public void MissingDocfxPrerequisites_ShouldNameEachAbsentToolWithHowToProvideIt()
    {
        using var temp = new TempDirectory();
        var bin = Directory.CreateDirectory(temp.File("bin")).FullName;

        var missing = RepositoryValidation.MissingDocfxPrerequisites(bin);
        Assert.Collection(missing,
            docfx => Assert.Contains("dotnet tool install --global docfx", docfx, StringComparison.Ordinal),
            pwsh => Assert.StartsWith("PowerShell 7+", pwsh, StringComparison.Ordinal));

        foreach (var tool in new[] { "docfx", "pwsh" })
        {
            var file = Path.Combine(bin, OperatingSystem.IsWindows() ? tool + ".exe" : tool);
            File.WriteAllText(file, "x");
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
        }

        Assert.Empty(RepositoryValidation.MissingDocfxPrerequisites(bin));
    }

    [Fact]
    public async Task PreparedCliArtifact_ShouldMatchOnlyWhenEffectiveInputsConfigAndDependenciesMatchAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        using var repo = new TempDirectory();
        Directory.CreateDirectory(repo.File("src/Codebelt.Agentic.Cli"));
        Directory.CreateDirectory(repo.File("assets/dotnet-docfx-digest"));
        File.WriteAllText(repo.File("src/Codebelt.Agentic.Cli/Program.cs"), "class Program { static void Main() {} }\r\n");
        File.WriteAllText(repo.File("assets/dotnet-docfx-digest/run-actions.js"), "console.log('v1');\r\n");
        File.WriteAllText(repo.File("Directory.Build.props"), "<Project />\r\n");
        File.WriteAllText(repo.File("Directory.Build.targets"), "<Project />\r\n");
        File.WriteAllText(repo.File("Directory.Packages.props"), "<Project><ItemGroup><PackageVersion Include=\"A\" Version=\"1.0.0\" /></ItemGroup></Project>\r\n");
        File.WriteAllText(repo.File(".editorconfig"), "root = true\r\n");

        static async Task RunGitAsync(string root, string[] arguments, CancellationToken token)
        {
            var outcome = await Execution.ChildProcess.RunAsync(new Execution.ChildProcessRequest("git", arguments, root, Timeout: TimeSpan.FromSeconds(30)),
                (_, _) => { }, onStarted: null, token);
            Assert.Equal(0, outcome.ExitCode);
        }

        await RunGitAsync(repo.Path, ["init", "--quiet"], ct);
        await RunGitAsync(repo.Path, ["add", "."], ct);
        await RunGitAsync(repo.Path, ["-c", "user.name=Test", "-c", "user.email=test@example.invalid", "-c", "commit.gpgsign=false", "-c", "core.hooksPath=/dev/null", "commit", "--quiet", "-m", "v1"], ct);

        using var cliDir = new TempDirectory();
        var cliDll = cliDir.File("agentic.dll");
        File.WriteAllText(cliDll, "placeholder");
        File.WriteAllText(cliDir.File("agentic.runtimeconfig.json"), "{}");

        var prepared = await PreparedCliArtifact.CaptureFromWorkingTreeAsync(repo.Path, cliDll, ct);

        // Matches identical working tree and identical Git HEAD (including CRLF working tree vs LF Git blob).
        Assert.True(await prepared.MatchesAsync(new RepoSourceReader(repo.Path, null), ct));
        Assert.True(await prepared.MatchesAsync(new RepoSourceReader(repo.Path, "HEAD"), ct));

        // Rejects configuration or target framework mismatch.
        Assert.False(await prepared.MatchesAsync(new RepoSourceReader(repo.Path, null), ct, configuration: "Debug"));
        Assert.False(await prepared.MatchesAsync(new RepoSourceReader(repo.Path, null), ct, targetFramework: "net11.0"));

        // Working-tree mutation to production source invalidates worktree match while HEAD still matches.
        File.AppendAllText(repo.File("src/Codebelt.Agentic.Cli/Program.cs"), "// mutated\n");
        Assert.False(await prepared.MatchesAsync(new RepoSourceReader(repo.Path, null), ct));
        Assert.True(await prepared.MatchesAsync(new RepoSourceReader(repo.Path, "HEAD"), ct));

        // Committing the mutated production source makes HEAD mismatch the earlier prepared working-tree artifact.
        await RunGitAsync(repo.Path, ["add", "."], ct);
        await RunGitAsync(repo.Path, ["-c", "user.name=Test", "-c", "user.email=test@example.invalid", "-c", "commit.gpgsign=false", "-c", "core.hooksPath=/dev/null", "commit", "--quiet", "-m", "v2"], ct);
        Assert.False(await prepared.MatchesAsync(new RepoSourceReader(repo.Path, "HEAD"), ct));
        Assert.True(await prepared.MatchesAsync(new RepoSourceReader(repo.Path, "HEAD~1"), ct));

        // Restore source and verify dependency mutation (Directory.Packages.props) and added file both invalidate match.
        File.WriteAllText(repo.File("src/Codebelt.Agentic.Cli/Program.cs"), "class Program { static void Main() {} }\r\n");
        Assert.True(await prepared.MatchesAsync(new RepoSourceReader(repo.Path, null), ct));

        File.WriteAllText(repo.File("Directory.Packages.props"), "<Project><ItemGroup><PackageVersion Include=\"A\" Version=\"2.0.0\" /></ItemGroup></Project>\r\n");
        Assert.False(await prepared.MatchesAsync(new RepoSourceReader(repo.Path, null), ct));
        File.WriteAllText(repo.File("Directory.Packages.props"), "<Project><ItemGroup><PackageVersion Include=\"A\" Version=\"1.0.0\" /></ItemGroup></Project>\r\n");
        Assert.True(await prepared.MatchesAsync(new RepoSourceReader(repo.Path, null), ct));

        File.WriteAllText(repo.File("src/Codebelt.Agentic.Cli/Extra.cs"), "class Extra {}\n");
        Assert.False(await prepared.MatchesAsync(new RepoSourceReader(repo.Path, null), ct));
        File.Delete(repo.File("src/Codebelt.Agentic.Cli/Extra.cs"));
        Assert.True(await prepared.MatchesAsync(new RepoSourceReader(repo.Path, null), ct));

        // Missing assembly file invalidates reuse.
        File.Delete(cliDll);
        Assert.False(await prepared.MatchesAsync(new RepoSourceReader(repo.Path, null), ct));
    }
}
