using System.Text.Json.Nodes;
using Agentic.Evals;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests.Evals;

public sealed class PreflightSummaryTest(ITestOutputHelper output) : Test(output)
{
    [Theory]
    [InlineData("", null, 1, "runner preflight returned no JSON result.", "runner preflight exited with status 1.")]
    [InlineData("", null, 42, "runner preflight returned no JSON result.", "runner preflight exited with status 42.")]
    [InlineData("", null, null, "runner preflight returned no JSON result.", "runner preflight exited with status unknown.")]
    [InlineData("unparseable-stdout-marker", "unexpected token", 0, "runner preflight returned invalid JSON.", null)]
    [InlineData("partial JSON", "private-parse-error-marker", 0, "runner preflight returned invalid JSON.", null)]
    public void CreateWorkerSummary_ShouldReportStructuralFailuresWithoutRawOutput(
        string stdout, string? parseError, int? exitCode, string expectedReason, string? expectedExitReason)
    {
        var summary = PreflightSummary.CreateWorkerSummary(CreateRecord(1), new(null, exitCode, false, true, stdout, parseError), Descriptor());

        Assert.Equal("incompatible", summary["status"]!.GetValue<string>());
        Assert.Equal(exitCode, summary["runner_exit_code"]?.GetValue<int>());
        var reasons = summary["reasons"]!.AsArray().Select(reason => reason!.GetValue<string>());
        Assert.Contains(expectedReason, reasons);
        if (expectedExitReason is not null)
        {
            Assert.Contains(expectedExitReason, reasons);
        }

        var json = summary.ToJsonString();
        if (!string.IsNullOrEmpty(stdout))
        {
            Assert.DoesNotContain(stdout, json, StringComparison.Ordinal);
        }

        if (parseError is not null)
        {
            Assert.DoesNotContain(parseError, json, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void CreateWorkerSummary_ShouldAcceptCompatiblePreflight()
    {
        var summary = PreflightSummary.CreateWorkerSummary(CreateRecord(1),
            new(CompatiblePreflight(), 0, false, true, null, null), Descriptor());

        Assert.Equal("compatible", summary["status"]!.GetValue<string>());
        Assert.Equal(0, summary["runner_exit_code"]!.GetValue<int>());
        Assert.Empty(summary["reasons"]!.AsArray());
    }

    [Fact]
    public void CreateGateSummary_ShouldKeepStructuredRejectionsAndIdentifyInfrastructureBlockedEvals()
    {
        var descriptor = Descriptor();
        var incompatible = new JsonObject
        {
            ["status"] = "incompatible",
            ["reasons"] = new JsonArray("runner rejected the run"),
        };
        var blocked = incompatible.DeepClone().AsObject();
        blocked["readiness"] = new JsonArray(new JsonObject
        {
            ["id"] = "required-command",
            ["status"] = "infrastructure_blocked",
            ["exit_code"] = 127,
        });
        var compatibleArm = PreflightSummary.CreateWorkerSummary(CreateRecord(1), new(CompatiblePreflight(), 0, false, true, null, null), descriptor);
        var incompatibleArm = PreflightSummary.CreateWorkerSummary(CreateRecord(2), new(incompatible, 0, false, true, null, null), descriptor);
        var blockedArm = PreflightSummary.CreateWorkerSummary(CreateRecord(12), new(blocked, 0, false, true, null, null), descriptor);

        var gate = PreflightSummary.CreateGateSummary(new JsonObject { ["runner"] = "test-runner", ["model"] = "test" },
            [blockedArm, compatibleArm, incompatibleArm]);

        Assert.Contains("runner rejected the run", incompatibleArm["reasons"]!.AsArray().Select(reason => reason!.GetValue<string>()));
        Assert.Equal("preflight_incompatible", gate["status"]!.GetValue<string>());
        Assert.Equal(2, gate["incompatible_count"]!.GetValue<int>());
        Assert.Equal(12, Assert.Single(gate["infrastructure_blocked_eval_ids"]!.AsArray())!.GetValue<int>());
        Assert.Equal(127, gate["preflights"]![0]!["readiness"]![0]!["exit_code"]!.GetValue<int>());
        Assert.False(gate["execution_started"]!.GetValue<bool>());
    }

    private static ManifestRunRecord CreateRecord(int id) => new(
        id, $"test-eval-{id}", "with_skill", "", "", new JsonObject(), "with_skill/run.json",
        "results/with_skill.execution-result.json", "", "", "", "");

    private static JsonObject Descriptor() => new()
    {
        ["name"] = "test-runner",
        ["delegation"] = new JsonObject
        {
            ["dispatch_owner"] = "runner",
            ["mode"] = "native_worker",
            ["nested_model_execution"] = false,
        },
    };

    private static JsonObject CompatiblePreflight() => new()
    {
        ["status"] = "compatible",
        ["delegation"] = new JsonObject { ["status"] = "supported" },
        ["resolved_capabilities"] = new JsonObject(RunnerContracts.RequiredDelegationCapabilities.Select(
            name => KeyValuePair.Create<string, JsonNode?>(name, JsonValue.Create("supported")))),
        ["reasons"] = new JsonArray(),
    };
}
