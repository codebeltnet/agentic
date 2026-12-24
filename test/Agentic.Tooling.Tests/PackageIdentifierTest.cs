using Agentic.Tooling.Versioning;
using Agentic.Tooling.Evals;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests;

/// <summary>The one package id grammar, as <c>PackageIdValidator</c> of NuGet defines it, and what an eval definition limits further.</summary>
public sealed class PackageIdentifierTest(ITestOutputHelper output) : Test(output)
{
    [Theory]
    [InlineData("A", true, true)]
    [InlineData("1", true, true)]
    [InlineData("Codebelt.Extensions.Xunit", true, true)]
    [InlineData("a-b_c.d", true, true)]
    [InlineData("_a", true, false)]
    [InlineData("Ünicode.é", true, false)]
    [InlineData("Unicode.é", true, false)]
    [InlineData("a..b", false, false)]
    [InlineData("a.-b", false, false)]
    [InlineData(".a", false, false)]
    [InlineData("a.", false, false)]
    [InlineData("a-", false, false)]
    [InlineData("--version", false, false)]
    [InlineData("a b", false, false)]
    [InlineData("a/b", false, false)]
    [InlineData(@"..\a", false, false)]
    [InlineData("a;b", false, false)]
    [InlineData("$(X)", false, false)]
    [InlineData("a'/><b", false, false)]
    [InlineData("a\n", false, false)]
    [InlineData("", false, false)]
    public void Id_ShouldFollowNuGetAndTheNarrowerRuleOfEvals(string id, bool isNuGetId, bool isEvalId)
    {
        Assert.Equal(isNuGetId, PackageIdentifier.IsValid(id));
        Assert.Equal(isEvalId, EvalPrerequisites.IsPackageId(id));
    }

    [Theory]
    [InlineData(100, true)]
    [InlineData(101, false)]
    public void Id_ShouldNotExceedTheLengthThatNuGetAccepts(int length, bool expected)
    {
        Assert.Equal(expected, PackageIdentifier.IsValid(new string('a', length)));
        Assert.Equal(expected, EvalPrerequisites.IsPackageId(new string('a', length)));
        Assert.False(PackageIdentifier.IsValid(null));
    }
}
