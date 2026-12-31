using Agentic.Tooling.Execution;
using Agentic.Tooling.Packaging;
using Agentic.Tooling.Tests.Skills;
using Agentic.Tooling.Versioning;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests;

[Trait("Category", "Integration")]
public sealed class AgenticCliVersionTest(ITestOutputHelper output) : Test(output)
{
    [Theory]
    [InlineData("0.15.0", true, "0.15.0")]
    [InlineData("v0.15.0", true, "0.15.0")]
    [InlineData("1.2.3-rc.1", true, "1.2.3-rc.1")]
    [InlineData("01.2.3", false, "")]
    [InlineData("0.15", false, "")]
    [InlineData("main", false, "")]
    public void TryParseVersion_ShouldValidateSemanticVersions(string input, bool expectedValid, string expectedVersion)
    {
        var actual = ReleaseVersionConvention.TryParseVersion(input, out var version);
        Assert.Equal(expectedValid, actual);
        Assert.Equal(expectedVersion, version);
    }

    [Theory]
    [InlineData("refs/heads/v0.15.0/dnx", true, true, "0.15.0")]
    [InlineData("refs/heads/v0.15.1/bugfix", true, true, "0.15.1")]
    [InlineData("refs/heads/v0.16.0/new-capability", true, true, "0.16.0")]
    [InlineData("refs/heads/v1.0.0-rc.1/preview", true, true, "1.0.0-rc.1")]
    [InlineData("v0.15.0/dnx", true, true, "0.15.0")]
    [InlineData("refs/remotes/origin/v0.15.0/dnx", true, true, "0.15.0")]
    [InlineData("refs/heads/0.15.0/no-v", true, false, "")]
    [InlineData("refs/heads/0.15.0/no-v", false, true, "0.15.0")]
    [InlineData("refs/heads/main", true, false, "")]
    [InlineData("refs/pull/42/merge", true, false, "")]
    [InlineData("refs/tags/v0.15.0", true, false, "")]
    public void TryParseBranchVersion_ShouldFollowCodebeltConvention(string input, bool requireVPrefix, bool expectedValid, string expectedVersion)
    {
        var actual = ReleaseVersionConvention.TryParseBranchVersion(input, out var version, requireVPrefix);
        Assert.Equal(expectedValid, actual);
        Assert.Equal(expectedVersion, version);
    }

    [Fact]
    public void TryResolveFromContext_ShouldRespectPrecedenceAndRejectGuessing()
    {
        // Explicit version overrides everything.
        Assert.True(AgenticCliVersion.TryResolveFromContext("0.17.0", "refs/heads/v0.15.0/dnx", "v0.16.0/pr", ["v0.14.0"], null, null, out var explicitResolved, out _, out _));
        Assert.Equal("0.17.0", explicitResolved!.Version);
        Assert.Equal(VersionAuthoritySource.Explicit, explicitResolved.Source);

        // An invalid or blank explicit version fails loudly instead of falling back.
        Assert.All(["not-a-version", "", " "], invalid =>
            Assert.Throws<ArgumentException>(() => AgenticCliVersion.TryResolveFromContext(invalid, "refs/heads/v0.15.0/dnx", null, [], null, null, out _, out _, out _)));

        // Feature branch takes precedence over an exact release tag on the same commit (freshly branched from release).
        Assert.True(AgenticCliVersion.TryResolveFromContext(null, "refs/heads/v0.15.0/dnx", null, ["v0.14.0"], null, null, out var branchResolved, out _, out _));
        Assert.Equal("0.15.0", branchResolved!.Version);
        Assert.Equal(VersionAuthoritySource.FeatureBranch, branchResolved.Source);

        // PR head branch resolves when HEAD is detached (GitHub synthetic merge ref).
        Assert.True(AgenticCliVersion.TryResolveFromContext(null, null, "v0.15.1/bugfix", ["v0.15.0"], null, null, out var prResolved, out _, out _));
        Assert.Equal("0.15.1", prResolved!.Version);
        Assert.Equal(VersionAuthoritySource.PullRequestHeadBranch, prResolved.Source);

        // Non-versioned PR head branch fails cleanly instead of falling back to a tag.
        Assert.False(AgenticCliVersion.TryResolveFromContext(null, null, "fix/docs", ["v0.15.0"], null, null, out _, out var prReason, out _));
        Assert.Contains("fix/docs", prReason, StringComparison.Ordinal);

        // Exact release tag resolves on main and on detached HEAD.
        Assert.True(AgenticCliVersion.TryResolveFromContext(null, "refs/heads/main", null, ["v0.15.0"], null, null, out var mainTag, out _, out _));
        Assert.Equal("0.15.0", mainTag!.Version);
        Assert.Equal(VersionAuthoritySource.ReleaseTag, mainTag.Source);

        Assert.True(AgenticCliVersion.TryResolveFromContext(null, null, null, ["v0.15.0", "v0.15.1"], "tag", "v0.15.1", out var disambiguated, out _, out _));
        Assert.Equal("0.15.1", disambiguated!.Version);
        Assert.Equal(VersionAuthoritySource.ReleaseTag, disambiguated.Source);

        // Multiple release tags without GITHUB_REF_NAME fail cleanly.
        Assert.False(AgenticCliVersion.TryResolveFromContext(null, null, null, ["v0.15.0", "v0.15.1"], null, null, out _, out var multiReason, out _));
        Assert.Contains("multiple release tags", multiReason, StringComparison.Ordinal);

        // Untagged main and untagged detached HEAD never guess.
        Assert.False(AgenticCliVersion.TryResolveFromContext(null, "refs/heads/main", null, [], null, null, out _, out var mainReason, out _));
        Assert.Contains("main", mainReason, StringComparison.Ordinal);
        Assert.False(AgenticCliVersion.TryResolveFromContext(null, null, null, [], null, null, out _, out var detachedReason, out _));
        Assert.Contains("detached HEAD", detachedReason, StringComparison.Ordinal);

        // Prerelease versions are rejected everywhere because versionless dnx excludes prerelease packages.
        Assert.Throws<ArgumentException>(() => AgenticCliVersion.TryResolveFromContext("1.0.0-rc.1", "refs/heads/v0.15.0/dnx", null, [], null, null, out _, out _, out _));
        Assert.False(AgenticCliVersion.TryResolveFromContext(null, "refs/heads/v1.0.0-rc.1/preview", null, ["v0.15.0"], null, null, out _, out var preBranchReason, out _));
        Assert.Contains("prerelease", preBranchReason, StringComparison.OrdinalIgnoreCase);
        Assert.False(AgenticCliVersion.TryResolveFromContext(null, null, "v1.0.0-rc.1/preview", ["v0.15.0"], null, null, out _, out var prePrReason, out _));
        Assert.Contains("prerelease", prePrReason, StringComparison.OrdinalIgnoreCase);
        Assert.False(AgenticCliVersion.TryResolveFromContext(null, "refs/heads/main", null, ["v1.0.0-rc.1"], null, null, out _, out _, out _));
        Assert.False(AgenticCliVersion.TryResolveFromContext(null, null, null, ["v1.0.0-rc.1"], "tag", "v1.0.0-rc.1", out _, out var preTagReason, out _));
        Assert.Contains("stable", preTagReason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ResolveAsync_ShouldUseGitBranchPrHeadAndTagWithoutScanningSkillFilesAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        using var repo = new TempDirectory();
        await GitAsync(repo.Path, ["init", "-b", "main"], ct);
        await GitAsync(repo.Path, ["config", "user.name", "Test"], ct);
        await GitAsync(repo.Path, ["config", "user.email", "test@example.invalid"], ct);

        // Place a decoy hardcoded pin in skills/ to prove skill documentation never drives version resolution.
        var skill = Directory.CreateDirectory(repo.File("skills/decoy")).FullName;
        File.WriteAllText(Path.Combine(skill, "SKILL.md"), "Run `dnx Codebelt.Agentic.Cli@9.9.9 --yes -- validate-commit`.\n");
        await GitAsync(repo.Path, ["add", "."], ct);
        await GitAsync(repo.Path, ["commit", "-m", "initial"], ct);
        await GitAsync(repo.Path, ["tag", "v0.14.0"], ct);

        // On main at exact tag v0.14.0 -> 0.14.0 (never 9.9.9).
        var fromTag = await AgenticCliVersion.ResolveAsync(repo.Path, getEnvironmentVariable: _ => null, cancellationToken: ct);
        Assert.Equal("0.14.0", fromTag.Version);
        Assert.Equal(VersionAuthoritySource.ReleaseTag, fromTag.Source);

        // New feature branch freshly created from v0.14.0 -> 0.15.0 (branch wins over tag on same commit).
        await GitAsync(repo.Path, ["checkout", "-b", "v0.15.0/dnx"], ct);
        var fromBranch = await AgenticCliVersion.ResolveAsync(repo.Path, getEnvironmentVariable: _ => null, cancellationToken: ct);
        Assert.Equal("0.15.0", fromBranch.Version);
        Assert.Equal(VersionAuthoritySource.FeatureBranch, fromBranch.Source);

        // Detached HEAD with GITHUB_HEAD_REF (PR merge ref simulation) -> PR head branch wins.
        await GitAsync(repo.Path, ["checkout", "--detach", "HEAD"], ct);
        var fromPr = await AgenticCliVersion.ResolveAsync(repo.Path,
            getEnvironmentVariable: name => name == "GITHUB_HEAD_REF" ? "v0.16.0/new-capability" : null,
            cancellationToken: ct);
        Assert.Equal("0.16.0", fromPr.Version);
        Assert.Equal(VersionAuthoritySource.PullRequestHeadBranch, fromPr.Source);

        // Untagged main one commit past v0.14.0 -> fails cleanly without guessing 0.14.1 or 0.15.0.
        await GitAsync(repo.Path, ["checkout", "main"], ct);
        File.WriteAllText(repo.File("README.md"), "post-tag commit\n");
        await GitAsync(repo.Path, ["add", "."], ct);
        await GitAsync(repo.Path, ["commit", "-m", "after tag"], ct);

        var (missing, reason, isIntentAbsent) = await AgenticCliVersion.TryResolveAsync(repo.Path, getEnvironmentVariable: _ => null, cancellationToken: ct);
        Assert.Null(missing);
        Assert.True(isIntentAbsent);
        Assert.Contains("main", reason, StringComparison.Ordinal);

        // Explicit version works when no branch/tag authority exists.
        var fromExplicit = await AgenticCliVersion.ResolveAsync(repo.Path, explicitVersion: "0.15.0", getEnvironmentVariable: _ => null, cancellationToken: ct);
        Assert.Equal("0.15.0", fromExplicit.Version);
        Assert.Equal(VersionAuthoritySource.Explicit, fromExplicit.Source);
    }

    private static async Task GitAsync(string root, string[] args, CancellationToken ct)
    {
        var result = await ChildProcess.RunAsync(new ChildProcessRequest("git", args, root, Timeout: TimeSpan.FromSeconds(30)), (_, _) => { }, null, ct);
        Assert.Equal(0, result.ExitCode);
    }
}
