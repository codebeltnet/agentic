using System.Text.Json.Nodes;
using Agentic.Evals;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests.Evals;

/// <summary>Token normalization in the bridge and the canonical token metric restored into the upstream benchmark.</summary>
public sealed class EvalTokenReportingTest(ITestOutputHelper output) : Test(output)
{
    [Fact]
    public void NormalizedTotalTokens_ShouldPreferAValidExplicitTotalAndOtherwiseAddInputAndOutput()
    {
        var buckets = new JsonObject { ["input_tokens"] = 18245, ["cached_input_tokens"] = 17152, ["output_tokens"] = 200, ["reasoning_output_tokens"] = 43 };
        Assert.Equal(18445, EvalResultBridge.NormalizedTotalTokens(buckets)!.GetValue<long>());
        buckets["total_tokens"] = 99;
        Assert.Equal(99, EvalResultBridge.NormalizedTotalTokens(buckets)!.GetValue<int>());
        buckets["total_tokens"] = 0;
        Assert.Equal(0, EvalResultBridge.NormalizedTotalTokens(buckets)!.GetValue<int>());
        buckets["total_tokens"] = -1;
        Assert.Equal(18445, EvalResultBridge.NormalizedTotalTokens(buckets)!.GetValue<long>());
    }

    public static TheoryData<string?> InvalidBuckets => new(
        null,
        "{}",
        """{"input_tokens":18245}""",
        """{"output_tokens":200}""",
        """{"input_tokens":-1,"output_tokens":200}""",
        """{"input_tokens":"18245","output_tokens":200}""",
        """{"input_tokens":true,"output_tokens":200}""",
        """{"input_tokens":1e400,"output_tokens":200}""");

    [Theory]
    [MemberData(nameof(InvalidBuckets))]
    public void NormalizedTotalTokens_ShouldStayNullForUnavailableOrInvalidBuckets(string? json)
    {
        var buckets = json is null ? null : JsonNode.Parse(json)!.AsObject();

        Assert.Null(EvalResultBridge.NormalizedTotalTokens(buckets));
    }

    [Fact]
    public void ApplyTokenMetrics_ShouldRestoreCanonicalTotalsAndReportUnavailableUsageAsNull()
    {
        using var temp = new TempDirectory();
        var records = new[] { "with_skill", "without_skill" }.Select(configuration =>
        {
            var path = temp.File($"{configuration}.json");
            File.WriteAllText(path, """{"total_tokens":18445}""");
            return new ManifestRunRecord(1, "tokens", configuration, temp.Path, string.Empty, [], string.Empty, string.Empty, string.Empty, string.Empty, string.Empty, path);
        }).ToList();
        var benchmark = JsonNode.Parse("""
            {"runs":[{"eval_id":1,"configuration":"with_skill","result":{"tokens":0}},{"eval_id":1,"configuration":"without_skill","result":{"tokens":0}}],
             "run_summary":{"with_skill":{"tokens":{}},"without_skill":{"tokens":{}},"delta":{"tokens":"+0"}}}
            """)!.AsObject();
        var runs = benchmark["runs"]!.AsArray().Select(r => r!.AsObject()).ToList();

        var row = EvalReport.ApplyTokenMetrics(benchmark, runs, records);

        Assert.Equal("| Tokens | 18445 ± 0 | 18445 ± 0 | +0 |", row);
        var persisted = JsonNode.Parse(benchmark.ToJsonString(EvalPaths.PrettyJson))!;
        Assert.Equal(18445, persisted["runs"]![0]!["result"]!["tokens"]!.GetValue<int>());
        Assert.Equal(18445, persisted["run_summary"]!["with_skill"]!["tokens"]!["mean"]!.GetValue<double>());

        File.WriteAllText(records[1].ResultPath, """{"total_tokens":null}""");
        row = EvalReport.ApplyTokenMetrics(benchmark, runs, records);

        Assert.Equal("| Tokens | 18445 ± 0 | unavailable | unavailable |", row);
        persisted = JsonNode.Parse(benchmark.ToJsonString(EvalPaths.PrettyJson))!;
        Assert.Null(persisted["runs"]![1]!["result"]!["tokens"]);
        Assert.Null(persisted["run_summary"]!["without_skill"]!["tokens"]);
        Assert.Null(persisted["run_summary"]!["delta"]!["tokens"]);
    }
}
