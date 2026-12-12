using System.Text.Json.Nodes;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Docfx.Tests;

/// <summary>
/// Run-action recipes and host harnesses are hand-written JSON that consumers commit, and the generator has always read
/// them with PowerShell semantics: member names in any case, numbers written as text, and an unset member (absent,
/// null, empty, false or 0) meaning the default. These cases pin that input contract, which is why the generator reads
/// recipes through <see cref="PsValue"/> rather than a typed model that would reject or reinterpret them.
/// </summary>
public sealed class PsValueTest(ITestOutputHelper output) : Test(output)
{
    [Theory]
    [InlineData("{}", 30)]
    [InlineData("""{ "timeoutSeconds": null }""", 30)]
    [InlineData("""{ "timeoutSeconds": 0 }""", 30)]
    [InlineData("""{ "timeoutSeconds": "" }""", 30)]
    [InlineData("""{ "timeoutSeconds": false }""", 30)]
    [InlineData("""{ "timeoutSeconds": 45 }""", 45)]
    [InlineData("""{ "TimeoutSeconds": "45" }""", 45)]
    [InlineData("""{ "timeoutSeconds": 44.5 }""", 44)]
    [InlineData("""{ "timeoutSeconds": [ 45 ] }""", 45)]
    public void Or_ShouldReadANumberOrFallBackWhenTheMemberIsUnset(string recipe, int expected)
    {
        Assert.Equal(expected, PsValue.Or(PsJson.Parse(recipe), "timeoutSeconds", 30));
    }

    [Theory]
    [InlineData("{}", "GET")]
    [InlineData("""{ "probeMethod": "" }""", "GET")]
    [InlineData("""{ "probeMethod": "POST" }""", "POST")]
    [InlineData("""{ "PROBEMETHOD": "HEAD" }""", "HEAD")]
    public void Or_ShouldReadTextOrFallBackWhenTheMemberIsUnset(string recipe, string expected)
    {
        Assert.Equal(expected, PsValue.Or(PsJson.Parse(recipe), "probeMethod", "GET"));
    }

    [Fact]
    public void Or_ShouldMatchMembersOfBuiltObjectsInAnyCase()
    {
        var harness = new JsonObject { ["Framework"] = "net9.0" };

        Assert.Equal("net9.0", PsValue.Or(harness, "framework", "net10.0"));
        Assert.Null(PsValue.Or(null, "framework", null));
    }
}
