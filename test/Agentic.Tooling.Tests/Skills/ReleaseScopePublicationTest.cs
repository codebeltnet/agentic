using System.Text.Json;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests.Skills;

/// <summary>Publication evidence decides whether a tagged or documented version is released history. Providers are always fakes.</summary>
[Trait("Category", "Integration")]
public class ReleaseScopePublicationTest : Test
{
    private static readonly string[] GitHubOnly = ["github-release"];
    private static readonly string[] GitHubAndPackage = ["github-release", "nuget:demo"];
    private static readonly string[] GitHubAndImage = ["github-release", "docker.io/example/demo"];

    public ReleaseScopePublicationTest(ITestOutputHelper output) : base(output)
    {
    }

    [Fact]
    public async Task PublishedGitHubRelease_ShouldProtectTheSection()
    {
        using var fixture = await ArrangeAsync();
        fixture.GitHub(releases: ("v0.1.0", false));

        var scope = await fixture.ResolveAsync("--check-publication");

        ReleaseScopeContinuationTest.AssertBlocked(scope);
        Assert.Equal("published", scope.Text("release_state"));
        Assert.Equal("0.1.0", scope.Text("target_version"));
        Assert.Contains("released history", scope.Text("required_input"), StringComparison.Ordinal);
        Assert.Empty(scope.SupersededTags);
    }

    [Theory]
    [InlineData("v0.1.0", 2)]
    [InlineData("v9.9.9", 1)]
    public async Task FailedResolution_ShouldRecordATerminalProgressState(string release, int exitCode)
    {
        using var fixture = await ArrangeAsync();
        fixture.GitHub(releases: (release, false));
        string[] head = exitCode == 1 ? ["--head-ref", "refs/heads/missing"] : [];

        var scope = await fixture.ResolveAsync(["--check-publication", "--progress-file", fixture.ProgressFile, .. head]);

        Assert.Equal(exitCode, scope.ExitCode);
        Assert.StartsWith("[START]", scope.Stderr, StringComparison.Ordinal);
        Assert.Contains("[FAILED]", scope.Stderr, StringComparison.Ordinal);
        Assert.DoesNotContain("[COMPLETE]", scope.Stderr, StringComparison.Ordinal);
        AssertProgress(fixture, "failed", exitCode);
    }

    [Fact]
    public async Task DraftGitHubRelease_ShouldContinueWhenItIsTheOnlyChannel()
    {
        using var fixture = await ArrangeAsync();
        fixture.GitHub(releases: ("v0.1.0", true));

        var scope = await fixture.ResolveAsync(["--check-publication", .. fixture.Evidence(GitHubOnly)]);

        Assert.Equal(0, scope.ExitCode);
        Assert.Equal("prepared", scope.Text("release_state"));
        Assert.Equal("corrective-continuation", scope.Text("scope_mode"));
        Assert.Equal(2, scope.Commits.Length);
        Assert.Equal("prepared", scope.Json.GetProperty("publication_evidence")[0].GetProperty("status").GetString());
        Assert.Contains("[COMPLETE]", scope.Stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MissingGitHubRelease_ShouldContinueOnlyWhenTheChannelsAreDeclared()
    {
        using var fixture = await ArrangeAsync();
        fixture.GitHub();

        var undeclared = await fixture.ResolveAsync("--check-publication");
        var declared = await fixture.ResolveAsync(["--check-publication", .. fixture.Evidence(GitHubOnly)]);

        ReleaseScopeContinuationTest.AssertBlocked(undeclared);
        Assert.Equal("unknown", undeclared.Text("release_state"));
        Assert.Equal(0, declared.ExitCode);
    }

    [Theory]
    [InlineData("nuget:demo")]
    [InlineData("docker.io/example/demo")]
    public async Task MissingGitHubReleaseWithAnotherPublishedChannel_ShouldProtectTheSection(string channel)
    {
        using var fixture = await ArrangeAsync();
        fixture.GitHub();

        var scope = await fixture.ResolveAsync(["--check-publication", .. fixture.Evidence(["github-release", channel], ("0.1.0", channel, "published", "observed"))]);

        ReleaseScopeContinuationTest.AssertBlocked(scope);
        Assert.Equal("published", scope.Text("release_state"));
    }

    [Fact]
    public async Task PartialDistributionWithAnUncheckedChannel_ShouldNotBeAssumedUnpublished()
    {
        using var fixture = await ArrangeAsync();
        fixture.GitHub();

        var silent = await fixture.ResolveAsync(["--check-publication", .. fixture.Evidence(GitHubAndImage)]);
        var doubtful = await fixture.ResolveAsync(["--check-publication", .. fixture.Evidence(GitHubAndImage, ("0.1.0", "docker.io/example/demo", "unknown", "observed"), ("0.1.0", "docker.io/example/demo", "unpublished", "observed"))]);

        foreach (var scope in new[] { silent, doubtful })
        {
            ReleaseScopeContinuationTest.AssertBlocked(scope);
            Assert.Equal("unknown", scope.Text("release_state"));
            Assert.Contains("docker.io/example/demo", scope.Text("decision_reason"), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task NoEvidence_ShouldFailClosedWithoutCallingAProvider()
    {
        using var fixture = await ArrangeAsync();

        var scope = await fixture.ResolveAsync();

        ReleaseScopeContinuationTest.AssertBlocked(scope);
        Assert.Equal("unknown", scope.Text("release_state"));
        Assert.False(fixture.ProviderWasCalled);
    }

    [Theory]
    [InlineData(4, "To get started with GitHub CLI, please run:  gh auth login", "authentication failed")]
    [InlineData(1, "gh: Bad credentials (HTTP 401)", "authentication failed")]
    [InlineData(1, "gh: Resource not accessible (HTTP 403)", "authorization failed")]
    [InlineData(1, "gh: API rate limit exceeded (HTTP 403)", "rate limit")]
    [InlineData(1, "gh: Not Found (HTTP 404)", "ambiguous not-found")]
    [InlineData(1, "error connecting to api.github.com", "network or provider error")]
    public async Task FailedLookup_ShouldNotCountAsNonPublication(int exitCode, string stderr, string category)
    {
        using var fixture = await ArrangeAsync();
        fixture.GitHub(exitCode, stderr);

        var scope = await fixture.ResolveAsync(["--check-publication", .. fixture.Evidence(GitHubOnly)]);

        ReleaseScopeContinuationTest.AssertBlocked(scope);
        Assert.Equal("unknown", scope.Text("release_state"));
        var record = scope.Json.GetProperty("publication_evidence")[0];
        Assert.Equal("unknown", record.GetProperty("status").GetString());
        Assert.StartsWith(category, record.GetProperty("source").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task UnsupportedProvider_ShouldNotCountAsNonPublication()
    {
        using var fixture = await ArrangeAsync("https://git.example.invalid/example/demo.git");
        fixture.GitHub();

        var scope = await fixture.ResolveAsync(["--check-publication", .. fixture.Evidence(GitHubOnly)]);

        ReleaseScopeContinuationTest.AssertBlocked(scope);
        Assert.False(fixture.ProviderWasCalled);
        Assert.StartsWith("unsupported provider", scope.Json.GetProperty("publication_evidence")[0].GetProperty("source").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task OperatorAssertion_ShouldSettleAnUnavailableProvider()
    {
        using var fixture = await ArrangeAsync();

        var scope = await fixture.ResolveAsync(["--check-publication", .. fixture.OperatorSaysUnpublished("0.1.0")]);

        Assert.Equal(0, scope.ExitCode);
        Assert.Equal("corrective-continuation", scope.Text("scope_mode"));
        Assert.Equal(2, scope.Json.GetProperty("publication_evidence").GetArrayLength());
    }

    [Fact]
    public async Task OperatorAssertion_ShouldNotOverridePositiveEvidence()
    {
        using var fixture = await ArrangeAsync();
        fixture.GitHub(releases: ("v0.1.0", false));

        var scope = await fixture.ResolveAsync(["--check-publication", .. fixture.OperatorSaysUnpublished("0.1.0")]);

        ReleaseScopeContinuationTest.AssertBlocked(scope);
        Assert.Equal("unknown", scope.Text("release_state"));
        Assert.Contains("contradictory", scope.Text("decision_reason"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ConflictingEvidenceInOneChannel_ShouldFailClosed()
    {
        using var fixture = await ArrangeAsync();

        var scope = await fixture.ResolveAsync(fixture.Evidence(GitHubAndPackage, ("0.1.0", "nuget:demo", "published", "observed"), ("0.1.0", "nuget:demo", "unpublished", "observed")));

        ReleaseScopeContinuationTest.AssertBlocked(scope);
        Assert.Contains("contradictory", scope.Text("decision_reason"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task TagPolicy_ShouldMakeTheTagAPublication()
    {
        using var fixture = await ArrangeAsync();

        var scope = await fixture.ResolveAsync(fixture.Evidence(["git-tag"]));

        ReleaseScopeContinuationTest.AssertBlocked(scope);
        Assert.Equal("published", scope.Text("release_state"));
    }

    [Fact]
    public async Task PublishedReleaseWithoutALocalTag_ShouldNotBleedIntoTheScope()
    {
        using var fixture = await ArrangeAsync();
        fixture.GitHub(releases: [("v0.1.0", true), ("v0.0.9", false)]);

        var scope = await fixture.ResolveAsync(["--check-publication", .. fixture.Evidence(GitHubOnly)]);

        ReleaseScopeContinuationTest.AssertBlocked(scope);
        Assert.Contains("published releases have no local tag: 0.0.9", scope.Text("decision_reason"), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("observed", "*", "operator")]
    [InlineData("documentation", "github-release", "authority")]
    public async Task InvalidEvidence_ShouldBeRejected(string authority, string channel, string message)
    {
        using var fixture = await ArrangeAsync();

        var scope = await fixture.ResolveAsync(fixture.Evidence(GitHubOnly, ("0.1.0", channel, "unpublished", authority)));

        Assert.Equal(1, scope.ExitCode);
        Assert.True(scope.Stderr.Contains(message, StringComparison.Ordinal), scope.Stderr);
    }

    internal static void AssertProgress(ReleaseScopeFixture fixture, string state, int exitCode)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(fixture.ProgressFile));
        Assert.Equal(state, document.RootElement.GetProperty("state").GetString());
        Assert.Equal(exitCode, document.RootElement.GetProperty("outcome").GetProperty("exitCode").GetInt32());
    }

    private static async Task<ReleaseScopeFixture> ArrangeAsync(string remote = "https://github.com/example/demo.git")
    {
        var fixture = new ReleaseScopeFixture();
        await ReleaseScopeContinuationTest.ImportSimpleContinuationAsync(fixture);
        await fixture.GitAsync("remote", "add", "origin", remote);
        return fixture;
    }
}
