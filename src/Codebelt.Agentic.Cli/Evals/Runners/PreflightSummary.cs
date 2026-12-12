using System.Globalization;
using System.Text.Json.Nodes;

namespace Agentic.Evals;

/// <summary>
/// Pure structural summary constructors for runner preflight invocations
/// (ports <c>tooling/eval-runners/preflight-summary.ps1</c>).
/// Strict output boundary: raw child STDOUT/STDERR and JSON parse exception text are NEVER surfaced.
/// </summary>
internal static class PreflightSummary
{
    public const string FanoutSummarySchema = "codebeltnet/agentic/runner-owned-fanout-summary/1";

    internal sealed record PreflightInvocation(
        JsonObject? Result,
        int? ExitCode,
        bool TimedOut,
        bool TerminationObserved,
        string? Stdout,
        string? ParseError);

    public static JsonObject CreateWorkerSummary(
        ManifestRunRecord record,
        PreflightInvocation invocation,
        JsonObject descriptor)
    {
        var preflight = invocation.Result;
        var validJsonReturned = preflight is not null;
        var reasons = new List<string>();

        if (validJsonReturned)
        {
            if (preflight!["reasons"] is JsonArray reasonArr)
            {
                foreach (var item in reasonArr)
                {
                    var text = item?.GetValue<string>();
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        reasons.Add(text);
                    }
                }
            }
        }
        else
        {
            // Structural diagnosis only; never leak raw child output or parse exception details.
            if (!string.IsNullOrWhiteSpace(invocation.ParseError))
            {
                reasons.Add("runner preflight returned invalid JSON.");
            }
            else if (string.IsNullOrWhiteSpace(invocation.Stdout))
            {
                reasons.Add("runner preflight returned no JSON result.");
            }
        }

        if (invocation.ExitCode is null || invocation.ExitCode != 0)
        {
            var reported = invocation.ExitCode?.ToString(CultureInfo.InvariantCulture) ?? "unknown";
            reasons.Add($"runner preflight exited with status {reported}.");
        }

        if (invocation.TimedOut)
        {
            reasons.Add("runner preflight watchdog timed out; no execution was started.");
        }

        if (!invocation.TerminationObserved)
        {
            reasons.Add("runner preflight process termination was not observed; no execution was started.");
        }

        var effectivePreflight = preflight ?? new JsonObject
        {
            ["status"] = "incompatible",
            ["delegation"] = new JsonObject(),
            ["resolved_capabilities"] = new JsonObject(),
        };

        var status = effectivePreflight["status"]?.GetValue<string>() ?? "incompatible";
        if (status != "compatible" && reasons.Count == 0)
        {
            reasons.Add($"runner preflight returned status '{status}'.");
        }

        var delegationAssertion = "passed";
        var delegationError = string.Empty;
        try
        {
            RunnerContracts.AssertNativeWorkerDelegation(descriptor, effectivePreflight);
        }
        catch (Exception ex)
        {
            delegationAssertion = "failed";
            delegationError = ex.Message;
            reasons.Add(delegationError);
        }

        var readiness = new JsonArray();
        if (effectivePreflight["readiness"] is JsonArray readyArr)
        {
            foreach (var item in readyArr)
            {
                if (item is not null)
                {
                    readiness.Add(item.DeepClone());
                }
            }
        }

        var reasonNodes = new JsonArray();
        foreach (var r in reasons)
        {
            reasonNodes.Add(r);
        }

        var finalStatus = status == "compatible"
            && delegationAssertion == "passed"
            && invocation.ExitCode == 0
            && !invocation.TimedOut
            && invocation.TerminationObserved
            ? "compatible"
            : "incompatible";

        return new JsonObject
        {
            ["worker_id"] = $"arm-{record.EvalId}-{record.Configuration}",
            ["eval_id"] = record.EvalId,
            ["eval_name"] = record.EvalName,
            ["configuration"] = record.Configuration,
            ["run_manifest"] = record.RunManifestRelative,
            ["execution_result"] = record.ExecutionResultRelative,
            ["status"] = finalStatus,
            ["readiness"] = readiness,
            ["reasons"] = reasonNodes,
            ["native_delegation_assertion"] = new JsonObject
            {
                ["status"] = delegationAssertion,
                ["error"] = delegationError,
            },
            ["runner_exit_code"] = invocation.ExitCode is { } code ? JsonValue.Create(code) : null,
        };
    }

    public static JsonObject CreateGateSummary(
        JsonObject profile,
        IReadOnlyList<JsonObject> preflights,
        string status = "preflight_incompatible",
        bool executionStarted = false,
        int executionCount = 0,
        string? error = null)
    {
        var incompatibleCount = preflights.Count(p => !string.Equals(p["status"]?.GetValue<string>(), "compatible", StringComparison.Ordinal));
        var blockedIds = preflights
            .Where(p => (p["readiness"] as JsonArray ?? []).OfType<JsonObject>()
                .Any(r => string.Equals(r["status"]?.GetValue<string>(), "infrastructure_blocked", StringComparison.Ordinal)))
            .Select(p => EvalPaths.ReadInt(p["eval_id"]))
            .Distinct()
            .Order()
            .ToArray();

        var blockedArray = new JsonArray();
        foreach (var id in blockedIds)
        {
            blockedArray.Add(id);
        }

        var preflightNodes = new JsonArray();
        foreach (var p in preflights)
        {
            preflightNodes.Add(p.DeepClone());
        }

        var summary = new JsonObject
        {
            ["schema"] = FanoutSummarySchema,
            ["phase"] = "preflight",
            ["status"] = status,
            ["runner"] = profile["runner"]?.GetValue<string>() ?? string.Empty,
            ["model"] = profile["model"]?.GetValue<string>() ?? string.Empty,
            ["dispatch_owner"] = "runner",
            ["requested_concurrency"] = EvalPaths.ReadInt(profile["concurrency"]),
            ["preflight_count"] = preflights.Count,
            ["incompatible_count"] = incompatibleCount,
            ["infrastructure_blocked_eval_ids"] = blockedArray,
            ["execution_started"] = executionStarted,
            ["execution_count"] = executionCount,
            ["progress_log"] = "progress/phase1-progress.jsonl",
            ["preflights"] = preflightNodes,
        };

        if (!string.IsNullOrWhiteSpace(error))
        {
            summary["error"] = error;
        }

        return summary;
    }
}
