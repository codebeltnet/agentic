using Codebelt.Agentic.Cli.GitNugetTp;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests.Skills;

/// <summary>Static findings never depend on network access, package credentials or a hosted runner.</summary>
public sealed class PublishingAuditTest(ITestOutputHelper output) : Test(output)
{
    private const string Workflow = """
        on: push
        jobs:
          ship:
            environment: {name: Registry}
            permissions: {id-token: write}
            steps:
              - uses: actions/download-artifact@fixture
              - uses: NuGet/login@v1
                with: {user: '${{ secrets.REGISTRY_PROFILE }}'}
              - run: dotnet nuget push "*.nupkg"
        """;

    [Theory]
    [InlineData("Registry", "Production", "generic-environment")]
    [InlineData("id-token", "contents", "missing-job-oidc")]
    [InlineData("user:", "username:", "missing-user")]
    [InlineData("on: push", "on: [pull_request_target]", "review-trigger")]
    [InlineData("download-artifact", "checkout", "trace-artifact")]
    [InlineData("on: push", "permissions: {id-token: write}", "workflow-wide-oidc")]
    [InlineData("dotnet nuget", "echo wait\n      - run: dotnet nuget", "login-order")]
    public void FlagsDrift(string original, string replacement, string expected)
    {
        var result = Assert.Single(PublishingAudit.Inspect("ship.yaml", Workflow.Replace(original, replacement)));
        Assert.Contains(expected, result.Checks);
    }

    [Theory]
    [InlineData("run: echo 'NuGet push failed'", null)]
    [InlineData("run: dotnet pack", null)]
    [InlineData("run: dotnet nuget push *.nupkg", "legacy-candidate")]
    [InlineData("uses: codebeltnet/nuget-push@fixture, with: {trusted-publishing: true, user: example}", "trusted-candidate")]
    public void IdentifiesPublicationSteps(string step, string? expected)
    {
        var result = PublishingAudit.Inspect("ship.yml", $"jobs: {{ship: {{steps: [{{{step}}}]}}}}");
        Assert.Equal(expected, result.SingleOrDefault()?.Mode);
    }

    [Theory]
    [InlineData("actions/checkout@v4", false)]
    [InlineData("GitHub/codeql-action/init@v3", false)]
    [InlineData("Microsoft/example@v2", false)]
    [InlineData("azure/login@v2", false)]
    [InlineData("google-github-actions/auth@v3", false)]
    [InlineData("NuGet/login@v1", false)]
    [InlineData("codebeltnet/install-dotnet@v3", false)]
    [InlineData("./.github/actions/check", false)]
    [InlineData("actions-other/checkout@v4", true)]
    [InlineData("vendor/check@abc123", true)]
    [InlineData("vendor/check@0123456789abcdef0123456789abcdef01234567", false)]
    public void ChecksOwnerAndRefForActionsAndWorkflows(string reference, bool requiresPin)
    {
        var action = Workflow.Replace("actions/download-artifact@fixture", reference);
        var call = "jobs: {publish: {uses: " + reference.Replace("@", "/.github/workflows/check.yml@") + "}}";
        Assert.Equal(requiresPin, Assert.Single(PublishingAudit.Inspect("ship.yml", action)).Checks.Contains("pin-action"));
        Assert.Equal(requiresPin, Assert.Single(PublishingAudit.Inspect("ship.yml", call)).Checks.Contains("pin-workflow"));
    }

    [Fact]
    public void IdentifiesRemoteLegacyWorkflow()
    {
        var result = Assert.Single(PublishingAudit.Inspect("ship.yml",
            "jobs: {ship: {uses: codebeltnet/jobs-nuget-push/.github/workflows/default.yml@v3}}"));
        Assert.Contains("legacy-workflow", result.Checks);
        Assert.Contains("trace-external-call", result.Checks);
    }

    [Fact]
    public void PreservesIndependentConventions()
    {
        var first = Assert.Single(PublishingAudit.Inspect("ship.yaml", Workflow));
        Assert.Empty(first.Checks);
        Assert.Equal("ship.yaml", first.Workflow);
        Assert.Equal(first.Checks, Assert.Single(PublishingAudit.Inspect("ship.yaml", Workflow)).Checks);
    }

    [Fact]
    public void Run_ShouldReturnExit2WhenRepositoryDirectoryDoesNotExist()
    {
        var missing = Path.Combine(Path.GetTempPath(), "agentic-missing-repo-" + Guid.NewGuid().ToString("N"));
        Assert.Equal(2, PublishingAudit.Run([missing]));
    }

    [Fact]
    public void Run_ShouldReturnExit0WhenExistingRepositoryHasNoWorkflows()
    {
        var temp = Directory.CreateTempSubdirectory("agentic-empty-repo-");
        try
        {
            Assert.Equal(0, PublishingAudit.Run([temp.FullName]));
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }
}
