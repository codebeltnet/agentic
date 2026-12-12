using System.Globalization;
using Agentic.Changelog;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests.Skills;

/// <summary>
/// The SemVer 2.0.0 version-transition rules of git-keep-a-changelog: the class comes from the version numbers alone,
/// and the allowed change kinds are what the evidence is compared with.
/// </summary>
public class ReleaseVersionTransitionTest : Test
{
    public ReleaseVersionTransitionTest(ITestOutputHelper output) : base(output)
    {
    }

    [Theory]
    // Initial development (0.y.z): every class permits breaking changes (SemVer 2.0.0 item 4).
    [InlineData("0.13.3", "0.14.0", "minor", true, "breaking,additions,fixes")]
    [InlineData("0.13.2", "0.13.3", "patch", true, "breaking,additions,fixes")]
    [InlineData("0.9.0", "1.0.0", "major", false, "breaking,additions,fixes")]
    // Stable releases: breaking changes need a major increment, additions at least a minor one.
    [InlineData("1.4.2", "2.0.0", "major", false, "breaking,additions,fixes")]
    [InlineData("1.4.2", "1.5.0", "minor", false, "additions,fixes")]
    [InlineData("1.4.2", "1.4.3", "patch", false, "fixes")]
    [InlineData("1.4.2", "2.0.0-rc.1", "major", false, "breaking,additions,fixes")]
    public void Classify_ShouldReadTheClassFromTheVersionNumbersOnly(string previous, string target, string expectedClass, bool initialDevelopment, string allowed)
    {
        var transition = VersionTransitionRules.Classify(Core(previous), "release-tag", target, Core(target), Core(previous));

        Assert.Equal(expectedClass, transition.Class);
        Assert.Equal(initialDevelopment, transition.InitialDevelopment);
        Assert.Equal(allowed.Split(','), transition.AllowedChanges);
        Assert.Equal(previous, transition.PreviousVersion);
        Assert.Equal(target, transition.TargetVersion);
        Assert.Null(transition.Problem);
    }

    [Theory]
    [InlineData("0.1.0", true)]
    [InlineData("1.0.0", false)]
    public void Classify_ShouldCallAReleaseWithoutAPredecessorInitial(string target, bool initialDevelopment)
    {
        var transition = VersionTransitionRules.Classify(null, null, target, Core(target), null);

        Assert.Equal("initial", transition.Class);
        Assert.Equal(initialDevelopment, transition.InitialDevelopment);
        Assert.Contains(VersionTransitionRules.Breaking, transition.AllowedChanges);
        Assert.Null(transition.PreviousVersion);
        Assert.Null(transition.Problem);
    }

    [Theory]
    [InlineData("1.4.2", "2.1.0", "1.4.2", "resets minor and patch to 0")]
    [InlineData("1.4.2", "1.5.1", "1.4.2", "resets patch to 0")]
    [InlineData("1.4.2", "1.4.3", "1.6.0", "does not follow 1.6.0")]
    public void Classify_ShouldReportAStableVersionThatSemVerDoesNotAllow(string previous, string target, string latest, string problem)
    {
        var transition = VersionTransitionRules.Classify(Core(previous), "release-tag", target, Core(target), Core(latest));

        Assert.NotNull(transition.Problem);
        Assert.Contains(problem, transition.Problem, StringComparison.Ordinal);
    }

    [Fact]
    public void Classify_ShouldReportAnOlderTargetWhenThereIsNoPredecessor()
    {
        var transition = VersionTransitionRules.Classify(null, null, "1.0.0", Core("1.0.0"), Core("2.0.0"));

        Assert.Null(transition.PreviousVersion);
        Assert.Contains("1.0.0 does not follow 2.0.0", transition.Problem, StringComparison.Ordinal);
    }

    [Fact]
    public void Classify_ShouldNotApplyStableIncrementRulesDuringInitialDevelopment()
    {
        var transition = VersionTransitionRules.Classify(Core("0.13.3"), "release-tag", "0.14.1", Core("0.14.1"), Core("0.13.3"));

        Assert.Equal("minor", transition.Class);
        Assert.Null(transition.Problem);
    }

    private static ReleaseCore Core(string version)
    {
        var parts = version.Split('-')[0].Split('.');
        return new ReleaseCore(int.Parse(parts[0], CultureInfo.InvariantCulture), int.Parse(parts[1], CultureInfo.InvariantCulture), int.Parse(parts[2], CultureInfo.InvariantCulture));
    }
}
