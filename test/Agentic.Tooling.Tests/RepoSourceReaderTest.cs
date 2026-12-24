using Agentic.Tooling.Execution;
using Agentic.Tooling.Validation;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests;

/// <summary>
/// Revision-aware source reading: compiling file-based app includes at a ref, isolating historical ref skill content
/// from working-tree mutations, and reporting actionable diagnostics for missing refs.
/// </summary>
public sealed class RepoSourceReaderTest(ITestOutputHelper output) : Test(output)
{
    [Fact]
    public async Task CompiledFilesAsync_ShouldReadTheIncludesOfTheAppAtTheRef()
    {
        var files = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["tooling/eval-runners/tool.cs"] = "#!/usr/bin/env dotnet\n#:property TargetFramework=net10.0\n#:include ../../skills/demo/scripts/Shared.cs\r\n#:include ../../src/Codebelt.Agentic.Cli/Execution/owned.cs\n\nConsole.WriteLine();\n",
        };
        var source = new RepoSourceReader(Path.GetTempPath(), "v1", (path, _) =>
            files.TryGetValue(path, out var text) ? Task.FromResult(text) : throw new InvalidDataException($"Missing file at ref 'v1': {path}"));

        var compiled = await source.CompiledFilesAsync("tooling/eval-runners/tool.cs", TestContext.Current.CancellationToken);

        Assert.Equal(["tooling/eval-runners/tool.cs", "skills/demo/scripts/Shared.cs", "src/Codebelt.Agentic.Cli/Execution/owned.cs"], compiled);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task HistoricalRefValidation_ShouldIsolateCommittedSkillFromBrokenWorktreeAndDiagnoseMissingRef()
    {
        var ct = TestContext.Current.CancellationToken;
        using var repo = new TempDirectory();
        Directory.CreateDirectory(repo.File("skills/agent-smith/references"));
        File.WriteAllText(repo.File("skills/agent-smith/SKILL.md"), """
            # Agent Smith

            See `references/guide.md`, [the guide](./references/guide.md#evidence) and the `references/` folder.
            Not files of this skill: `assets/{type}.csproj`, `references/*.md`, `assets/<name>.json`, `src/App/assets/logo.png`,
            `skills/other/references/other.md`, ![hero](https://example.invalid/assets/hero.jpg).

            """);
        File.WriteAllText(repo.File("skills/agent-smith/references/guide.md"),
            "# Guide\n\nSee [terms](terms.md#evidence), [the skill](../SKILL.md) and [the web](https://example.invalid/a.md).\n\n```markdown\n[consumer page](../../docs/page.md)\n```\n");
        File.WriteAllText(repo.File("skills/agent-smith/references/terms.md"), "# Terms\n");

        static async Task GitAsync(string root, string[] args, CancellationToken token)
        {
            var outcome = await ChildProcess.RunAsync(new ChildProcessRequest("git", args, root, Timeout: TimeSpan.FromSeconds(30)), (_, _) => { }, null, token);
            Assert.Equal(0, outcome.ExitCode);
        }

        await GitAsync(repo.Path, ["init", "--quiet"], ct);
        await GitAsync(repo.Path, ["add", "."], ct);
        await GitAsync(repo.Path, ["-c", "user.name=Fixture", "-c", "user.email=fixture@example.invalid", "-c", "commit.gpgsign=false", "-c", "core.hooksPath=/dev/null", "commit", "--quiet", "-m", "passing baseline"], ct);

        // Break the working-tree skill while HEAD remains valid.
        File.WriteAllText(repo.File("skills/agent-smith/SKILL.md"), "# Agent Smith\n\nBroken links `references/missing.md`, [asset](./assets/missing.json) and `references/../../outside.md`.\n");

        File.WriteAllText(repo.File("skills/agent-smith/references/terms.md"), "# Terms\n\n[gone](gone.md) and [outside](../../other/references/guide.md)\n");

        // Historical ref validation ignores the broken working tree.
        await SkillContractsValidation.ValidateSkillResourcesAsync(new RepoSourceReader(repo.Path, "HEAD"), ct);

        // Working-tree validation catches the broken skill.
        var broken = await Assert.ThrowsAsync<InvalidDataException>(() =>
            SkillContractsValidation.ValidateSkillResourcesAsync(new RepoSourceReader(repo.Path, null), ct));
        foreach (var resource in new[] { "references/missing.md", "assets/missing.json", "references/../../outside.md" })
        {
            Assert.Contains($"skills/agent-smith/SKILL.md: {resource}", broken.Message, StringComparison.Ordinal);
        }

        foreach (var link in new[] { "gone.md", "../../other/references/guide.md" })
        {
            Assert.Contains($"skills/agent-smith/references/terms.md: {link}", broken.Message, StringComparison.Ordinal);
        }

        // Invalid ref fails with an actionable diagnostic naming the ref and missing file.
        var missingRef = await Assert.ThrowsAsync<InvalidDataException>(() =>
            new RepoSourceReader(repo.Path, "refs/heads/missing-ref").ReadTextAsync("skills/agent-smith/SKILL.md", ct));
        Assert.Contains("Missing file at ref 'refs/heads/missing-ref': skills/agent-smith/SKILL.md", missingRef.Message, StringComparison.Ordinal);
    }
}
