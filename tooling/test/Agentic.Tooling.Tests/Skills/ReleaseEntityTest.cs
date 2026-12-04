using System.Text.Json;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests.Skills;

/// <summary>
/// The release entity resolver classifies a path from its existence at the resolved base and in the final state.
/// These are the cases of the former PowerShell test-resolve-release-entity.ps1, run against the .NET tool.
/// </summary>
public class ReleaseEntityTest : Test
{
    private const string Resolver = "skills/git-keep-a-changelog/scripts/resolve-release-entity.cs";

    public ReleaseEntityTest(ITestOutputHelper output) : base(output)
    {
    }

    [Fact]
    public async Task Entities_ShouldBeClassifiedFromBaseAndFinalStateExistence()
    {
        using var repository = await ArrangeAsync();

        Assert.Equal("Added", await ClassifyAsync(repository, "skills/dotnet-test"));
        Assert.Equal("Changed", await ClassifyAsync(repository, "skills/existing"));
        Assert.Equal("Removed", await ClassifyAsync(repository, "skills/legacy"));
        Assert.Equal("Unchanged", await ClassifyAsync(repository, "README.md"));
    }

    [Fact]
    public async Task RepeatedDraftRuns_ShouldRejectChangedAndFixedForANewCapability()
    {
        using var repository = await ArrangeAsync();
        await AssertSectionAsync(repository, "skills/dotnet-test", "Added", allowed: true);

        // An earlier changelog run recorded a draft; more commits followed on the same branch.
        repository.Write("CHANGELOG.md", "## [2.0.0]\n\n### Added\n\n- New dotnet-test capability.");
        await repository.CommitAsync("record unreleased draft");
        repository.Write("skills/dotnet-test/references/testing.md", "scoped properties, XML decoding, conflict routing, encoding fixes");
        await repository.CommitAsync("fix and harden new capability after draft");

        await AssertSectionAsync(repository, "skills/dotnet-test", "Added", allowed: true);
        await AssertSectionAsync(repository, "skills/dotnet-test", "Changed", allowed: false);
        await AssertSectionAsync(repository, "skills/dotnet-test", "Fixed", allowed: false);
        await AssertSectionAsync(repository, "skills/existing", "Changed", allowed: true);
        await AssertSectionAsync(repository, "skills/existing", "Fixed", allowed: true);
        await AssertSectionAsync(repository, "skills/existing", "Added", allowed: false);
        await AssertSectionAsync(repository, "skills/legacy", "Removed", allowed: true);
        await AssertSectionAsync(repository, "README.md", "Changed", allowed: false);
    }

    [Fact]
    public async Task PendingWork_ShouldCountOnlyWithIncludeWorktree()
    {
        using var repository = await ArrangeAsync();
        repository.Write("skills/pending/SKILL.md", "pending");

        Assert.Equal("Unchanged", await ClassifyAsync(repository, "skills/pending"));
        Assert.Equal("Added", await ClassifyAsync(repository, "skills/pending", "--include-worktree"));
        await AssertSectionAsync(repository, "skills/pending", "Added", allowed: true, "--include-worktree");
        await AssertSectionAsync(repository, "skills/pending", "Fixed", allowed: false, "--include-worktree");
    }

    [Theory]
    [InlineData("../outside", "without parent traversal")]
    [InlineData("", "Missing --entitypath")]
    public async Task InvalidEntityPaths_ShouldFailWithoutAResult(string path, string message)
    {
        using var repository = await ArrangeAsync();

        var result = await RunAsync(repository, "--base-commit", repository.BaseCommit, "--entity-path", path);

        Assert.Equal(1, result.ExitCode);
        Assert.Empty(result.Stdout);
        Assert.Contains(message, result.Stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task UnknownBase_ShouldFailWithoutAResult()
    {
        using var repository = await ArrangeAsync();

        var result = await RunAsync(repository, "--base-commit", "no-such-ref", "--entity-path", "README.md");

        Assert.Equal(1, result.ExitCode);
        Assert.Empty(result.Stdout);
        Assert.Contains("Git ref does not resolve to a commit: no-such-ref", result.Stderr, StringComparison.Ordinal);
    }

    private static async Task<EntityRepository> ArrangeAsync()
    {
        var repository = new EntityRepository();
        await repository.GitAsync("init", "-q", "--initial-branch=main");
        repository.Write("skills/existing/SKILL.md", "existing v1");
        repository.Write("skills/legacy/SKILL.md", "legacy");
        repository.Write("README.md", "catalog");
        await repository.CommitAsync("base release");
        repository.BaseCommit = (await repository.GitAsync("rev-parse", "HEAD")).Trim();

        await repository.GitAsync("switch", "-q", "-c", "v2.0.0/entity-classification");
        repository.Write("skills/dotnet-test/SKILL.md", "initial");
        await repository.CommitAsync("introduce dotnet-test");
        repository.Write("skills/dotnet-test/references/testing.md", "refined");
        await repository.CommitAsync("refine dotnet-test");
        repository.Write("skills/existing/SKILL.md", "existing v2");
        File.Delete(repository.File("skills/legacy/SKILL.md"));
        await repository.CommitAsync("change existing and remove legacy");
        return repository;
    }

    private static async Task<string?> ClassifyAsync(EntityRepository repository, string path, params string[] extra)
    {
        var result = await RunAsync(repository, ["--base-commit", repository.BaseCommit, "--entity-path", path, .. extra]);
        Assert.True(result.ExitCode == 0, result.Stderr);
        return JsonDocument.Parse(result.Stdout).RootElement.GetProperty("classification").GetString();
    }

    private static async Task AssertSectionAsync(EntityRepository repository, string path, string section, bool allowed, params string[] extra)
    {
        var result = await RunAsync(repository, ["--base-commit", repository.BaseCommit, "--entity-path", path, "--section", section, .. extra]);
        if (allowed)
        {
            Assert.True(result.ExitCode == 0, $"{path} / {section}: {result.Stderr}");
            Assert.Contains(section, JsonDocument.Parse(result.Stdout).RootElement.GetProperty("allowed_sections").EnumerateArray().Select(item => item.GetString()));
        }
        else
        {
            Assert.True(result.ExitCode == 1, $"{path} / {section} should be rejected: {result.Stdout}");
            Assert.Matches("section .+ is invalid", result.Stderr);
        }
    }

    private static async Task<SkillScriptResult> RunAsync(EntityRepository repository, params string[] arguments) =>
        await SkillScript.RunAsync("dotnet", [await BuiltSkillApp.GetAsync(Resolver), "--repository", repository.Path, .. arguments], repository.Path, null, TestContext.Current.CancellationToken);

    private sealed class EntityRepository : IDisposable
    {
        private readonly TempDirectory workspace = new();

        public string Path => workspace.Path;

        public string BaseCommit { get; set; } = string.Empty;

        public string File(string relative) => System.IO.Path.Combine(Path, relative);

        public void Write(string relative, string content)
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(File(relative))!);
            System.IO.File.WriteAllText(File(relative), content);
        }

        public Task CommitAsync(string message) => CommitAllAsync(message);

        public async Task<string> GitAsync(params string[] arguments)
        {
            var result = await SkillScript.RunAsync("git", arguments, Path, null, TestContext.Current.CancellationToken);
            Assert.True(result.ExitCode == 0, $"git {string.Join(' ', arguments)} failed: {result.Stderr}");
            return result.Stdout;
        }

        public void Dispose()
        {
            foreach (var file in Directory.EnumerateFiles(Path, "*", SearchOption.AllDirectories))
            {
                System.IO.File.SetAttributes(file, FileAttributes.Normal);
            }

            workspace.Dispose();
        }

        private async Task CommitAllAsync(string message)
        {
            await GitAsync("add", "--all");
            await GitAsync("-c", "user.name=Test Author", "-c", "user.email=test-author@example.invalid", "-c", "maintenance.auto=false", "-c", "gc.auto=0", "commit", "-q", "-m", message);
        }
    }
}
