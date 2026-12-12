using System.Text.Json.Nodes;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Docfx.Tests;

/// <summary>
/// Run-action manifests, receipts and fingerprint inputs were first written by PowerShell's <c>ConvertTo-Json</c>, and
/// consumers commit them, so the serializer must keep producing the same bytes. The expected text was captured from
/// PowerShell 7 for the same object.
/// </summary>
public sealed class PsJsonTest(ITestOutputHelper output) : Test(output)
{
    private static JsonNode Sample() => new JsonObject
    {
        ["name"] = "a\"b\\c\u2028\t",
        ["count"] = 3,
        ["ratio"] = 2.0,
        ["half"] = 0.5,
        ["flag"] = true,
        ["none"] = null,
        ["list"] = new JsonArray(1, "x"),
        ["empty"] = new JsonArray(),
        ["nested"] = new JsonObject { ["inner"] = "v" },
    };

    [Fact]
    public void Serialize_ShouldMatchConvertToJsonByteForByte()
    {
        var expected = string.Join(Environment.NewLine,
            "{",
            "  \"name\": \"a\\\"b\\\\c\\u2028\\t\",",
            "  \"count\": 3,",
            "  \"ratio\": 2.0,",
            "  \"half\": 0.5,",
            "  \"flag\": true,",
            "  \"none\": null,",
            "  \"list\": [",
            "    1,",
            "    \"x\"",
            "  ],",
            "  \"empty\": [],",
            "  \"nested\": {",
            "    \"inner\": \"v\"",
            "  }",
            "}");

        Assert.Equal(expected, PsJson.Serialize(Sample()));
        Assert.Equal("{\"name\":\"a\\\"b\\\\c\\u2028\\t\",\"count\":3,\"ratio\":2.0,\"half\":0.5,\"flag\":true,\"none\":null,\"list\":[1,\"x\"],\"empty\":[],\"nested\":{\"inner\":\"v\"}}",
            PsJson.Serialize(Sample(), compress: true));
    }
}
