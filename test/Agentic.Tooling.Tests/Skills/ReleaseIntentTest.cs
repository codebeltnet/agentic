using Codebelt.Agentic.Cli.GitKeepAChangelog;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests.Skills;

/// <summary>Only a version prefix in the position of the branch and pull request conventions is release intent.</summary>
public class ReleaseIntentTest : Test
{
    public ReleaseIntentTest(ITestOutputHelper output) : base(output)
    {
    }

    [Theory]
    [InlineData("V0.19.0/development version authority (#67)", "0.19.0")]
    [InlineData("v0.19.0/deliver", "0.19.0")]
    [InlineData("0.19.0/deliver (#66)", "0.19.0")]
    [InlineData("v0.17.2 proportionate validation, CLI recovery (#61)", "0.17.2")]
    [InlineData("v1.10.0: parquet export (#7)", "1.10.0")]
    [InlineData("V2.0.0-rc.1/preview (#8)", "2.0.0-rc.1")]
    [InlineData("Merge pull request #66 from codebeltnet/v0.19.0/deliver", "0.19.0")]
    [InlineData("Merge pull request #66 from codebeltnet/V0.19.0/deliver", "0.19.0")]
    [InlineData("Merge branch 'v0.19.0/deliver' into main", "0.19.0")]
    [InlineData("Merge remote-tracking branch 'origin/v0.19.0/deliver'", "0.19.0")]
    public void VersionPrefix_ShouldBeReleaseIntent(string subject, string expected)
    {
        Assert.True(ReleaseIntent.TryParse(subject, out var version));
        Assert.Equal(expected, version);
    }

    [Theory]
    [InlineData("Bump Example.Client from 1.0.0 to 9.0.0 (#5)")]
    [InlineData("v9.0.0 compatibility shim")]
    [InlineData("9.0.0 is the new minimum (#5)")]
    [InlineData("9.0.0/net10 path handling")]
    [InlineData("docs: describe v9.0.0/feature branches (#5)")]
    [InlineData("v9.0.0.1/four parts (#5)")]
    [InlineData("v09.0.0/leading zero (#5)")]
    [InlineData("Revert \"V9.0.0/rewrite (#4)\" (#5)")]
    [InlineData("Merge branch 'main' into v9.0.0/feature")]
    [InlineData("Merge tag 'v9.0.0' into main")]
    [InlineData("Merge pull request #5 from dependabot/nuget/Example-9.0.0")]
    public void OtherVersionString_ShouldNotBeReleaseIntent(string subject)
    {
        Assert.False(ReleaseIntent.TryParse(subject, out var version));
        Assert.Empty(version);
    }
}
