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
        Directory.CreateDirectory(repo.File("skills/agent-smith/evals"));
        File.WriteAllText(repo.File("skills/agent-smith/SKILL.md"), "# Agent Smith\n\nSee `references/guide.md`.\n");
        File.WriteAllText(repo.File("skills/agent-smith/references/guide.md"), "# Guide\n\nEvidence-driven engineering.\n");
        File.WriteAllText(repo.File("skills/agent-smith/evals/evals.json"), """
            { "skill_name": "agent-smith", "evals": [{ "id": 1, "prompt": "Prompt", "expected_output": "Output", "expectations": ["one", "two", "three"] }] }
            """);

        static async Task GitAsync(string root, string[] args, CancellationToken token)
        {
            var outcome = await ChildProcess.RunAsync(new ChildProcessRequest("git", args, root, Timeout: TimeSpan.FromSeconds(30)), (_, _) => { }, null, token);
            Assert.Equal(0, outcome.ExitCode);
        }

        await GitAsync(repo.Path, ["init", "--quiet"], ct);
        await GitAsync(repo.Path, ["add", "."], ct);
        await GitAsync(repo.Path, ["-c", "user.name=Fixture", "-c", "user.email=fixture@example.invalid", "-c", "commit.gpgsign=false", "-c", "core.hooksPath=/dev/null", "commit", "--quiet", "-m", "passing baseline"], ct);

        // Break the working-tree skill while HEAD remains valid.
        File.WriteAllText(repo.File("skills/agent-smith/SKILL.md"), "# Agent Smith\n\nBroken link `references/missing.md`.\n");

        // Historical ref validation ignores the broken working tree.
        await SkillContractsValidation.ValidateAgentSmithAsync(new RepoSourceReader(repo.Path, "HEAD"), ct);

        // Working-tree validation catches the broken skill.
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            SkillContractsValidation.ValidateAgentSmithAsync(new RepoSourceReader(repo.Path, null), ct));

        // Invalid ref fails with an actionable diagnostic naming the ref and missing file.
        var missingRef = await Assert.ThrowsAsync<InvalidDataException>(() =>
            SkillContractsValidation.ValidateAgentSmithAsync(new RepoSourceReader(repo.Path, "refs/heads/missing-ref"), ct));
        Assert.Contains("Missing file at ref 'refs/heads/missing-ref': skills/agent-smith/SKILL.md", missingRef.Message, StringComparison.Ordinal);
    }
}
