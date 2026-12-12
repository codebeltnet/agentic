using System.Text.Json.Nodes;

namespace Agentic.Evals;

/// <summary>
/// Deterministic parent-side planning of native worker arms and the completion gates over the orchestration state
/// (ports the plan, plan-contract and concurrency functions of <c>tooling/eval-runners/orchestration.ps1</c>). Never
/// starts a harness, calls a model, reads grading material, or exposes a paired arm to a worker.
/// </summary>
internal static class EvalOrchestration
{
    public const string StateSchema = "codebeltnet/agentic/eval-orchestration-state/1";

    public static readonly string[] TerminalStatuses = ["completed", "failed", "timed_out", "cancelled", "incompatible"];

    private static readonly string[] RequiredWorkerFields =
        ["one_arm_only", "paired_arm_visible", "grading_material_visible", "parent_executes_arm", "dispatch_owner", "runner_execute_invocation", "nested_model_execution", "model_execution_count"];

    private static readonly string[] ForbiddenWorkerFields =
        ["paired_arm", "grading", "expected_output", "assertions", "eval_metadata", "execution_result", "result"];

    public static string WorkerId(ManifestRunRecord record) => $"arm-{record.EvalId}-{record.Configuration}";

    public static JsonObject CreatePlan(string iterationDirectory, JsonObject manifest, JsonObject profile, JsonObject? descriptor)
    {
        var records = EvalManifestPaths.GetRunRecords(iterationDirectory, manifest);
        var requestedConcurrency = EvalPaths.ReadInt(profile["concurrency"]);
        if (requestedConcurrency < 1)
        {
            throw new InvalidOperationException("execution-profile.json concurrency must be at least 1 for native worker orchestration.");
        }

        var runner = PackageIntegrity.JsonText(profile["runner"]);
        var model = PackageIntegrity.JsonText(profile["model"]);
        if (string.IsNullOrWhiteSpace(runner) || string.IsNullOrWhiteSpace(model))
        {
            throw new InvalidOperationException("Native worker orchestration requires a selected runner and model.");
        }

        // Older deterministic callers can omit the descriptor and keep the original orchestrator-owned contract.
        // Package handoffs always provide the selected descriptor so the native dispatch owner is explicit.
        var dispatchOwner = "orchestrator";
        var dispatchMechanism = string.Empty;
        if (descriptor is not null)
        {
            var delegation = descriptor["delegation"] as JsonObject;
            dispatchOwner = PackageIntegrity.JsonText(delegation?["dispatch_owner"]);
            dispatchMechanism = PackageIntegrity.JsonText(delegation?["mechanism"]);
        }

        if (dispatchOwner is not ("orchestrator" or "runner"))
        {
            throw new InvalidOperationException($"Native worker orchestration dispatch_owner '{dispatchOwner}' is unsupported.");
        }

        var arms = new JsonArray();
        var seenWorkers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var record in records)
        {
            var workerId = WorkerId(record);
            if (!seenWorkers.Add(workerId))
            {
                throw new InvalidOperationException($"Manifest produced duplicate native worker id '{workerId}'.");
            }

            // The parent keeps the exact manifest-declared destinations, deliberately outside the worker envelope.
            arms.Add(new JsonObject
            {
                ["worker_id"] = workerId,
                ["eval_id"] = record.EvalId,
                ["eval_name"] = record.EvalName,
                ["configuration"] = record.Configuration,
                ["dispatch_owner"] = dispatchOwner,
                ["depends_on"] = new JsonArray(),
                ["parent_paths"] = new JsonObject
                {
                    ["run_manifest"] = record.RunManifestRelative,
                    ["execution_result"] = record.ExecutionResultRelative,
                    ["result"] = record.ResultRelative,
                },
                ["worker"] = new JsonObject
                {
                    ["worker_id"] = workerId,
                    ["eval_id"] = record.EvalId,
                    ["eval_name"] = record.EvalName,
                    ["configuration"] = record.Configuration,
                    ["run_manifest"] = record.RunManifestRelative,
                    ["run_manifest_path"] = record.RunManifestPath,
                    ["model"] = model,
                    ["reasoning_effort"] = profile["reasoning_effort"]?.DeepClone(),
                    ["configuration_profile"] = profile["configuration_profile"]?.DeepClone(),
                    ["tool_profile"] = profile["tool_profile"]?.DeepClone(),
                    ["timeout_seconds"] = EvalPaths.ReadInt(profile["timeout_seconds"]),
                    ["one_arm_only"] = true,
                    ["paired_arm_visible"] = false,
                    ["grading_material_visible"] = false,
                    ["parent_executes_arm"] = false,
                    ["dispatch_owner"] = dispatchOwner,
                    ["dispatch_mechanism"] = dispatchMechanism,
                    ["runner_execute_invocation"] = dispatchOwner == "runner" ? "required" : "forbidden",
                    ["nested_model_execution"] = false,
                    ["model_execution_count"] = 1,
                },
            });
        }

        var parallelDispatchRequired = arms.Count > 1 && requestedConcurrency > 1;
        return new JsonObject
        {
            ["schema"] = EvalSchemas.OrchestrationPlan,
            ["protocol_version"] = EvalSchemas.Protocol,
            ["runner"] = runner,
            ["model"] = model,
            ["dispatch_owner"] = dispatchOwner,
            ["requested_concurrency"] = requestedConcurrency,
            ["parallel_dispatch_required"] = parallelDispatchRequired,
            ["minimum_parallel_workers"] = parallelDispatchRequired ? 2 : 1,
            ["native_worker_required"] = true,
            ["parent_executes_arms"] = false,
            ["nested_model_execution"] = false,
            ["dispatch_policy"] = dispatchOwner == "runner"
                ? "one fresh runner-owned native worker transport per arm; independent transports must run concurrently up to requested_concurrency when capacity permits"
                : "one fresh orchestrator-owned harness-native worker per arm; independent workers must run concurrently up to requested_concurrency when capacity permits",
            ["capacity_policy"] = "harness_authoritative; a rejected delegation that did not start remains queued and is not an eval attempt",
            ["arms"] = arms,
        };
    }

    public static void AssertPlanContract(JsonObject plan)
    {
        if (!string.Equals(PackageIntegrity.JsonText(plan["schema"]), EvalSchemas.OrchestrationPlan, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Orchestration plan has an unsupported schema.");
        }

        var planDispatchOwner = PackageIntegrity.JsonText(plan["dispatch_owner"]);
        if (planDispatchOwner is not ("orchestrator" or "runner"))
        {
            throw new InvalidOperationException($"Orchestration plan dispatch_owner '{planDispatchOwner}' is unsupported.");
        }

        if (!Bool(plan["native_worker_required"]) || Bool(plan["parent_executes_arms"]) || Bool(plan["nested_model_execution"]))
        {
            throw new InvalidOperationException("Orchestration plan must require native workers and forbid parent or nested model execution.");
        }

        var arms = plan["arms"] as JsonArray ?? [];
        var expectedParallel = arms.Count > 1 && EvalPaths.ReadInt(plan["requested_concurrency"]) > 1;
        if (Bool(plan["parallel_dispatch_required"]) != expectedParallel)
        {
            throw new InvalidOperationException("Orchestration plan parallel_dispatch_required does not match its independent arm count and requested concurrency.");
        }

        if (EvalPaths.ReadInt(plan["minimum_parallel_workers"], 1) != (expectedParallel ? 2 : 1))
        {
            throw new InvalidOperationException("Orchestration plan minimum_parallel_workers must require two workers whenever independent concurrent dispatch is requested.");
        }

        var workerIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var arm in arms.OfType<JsonObject>())
        {
            var armId = PackageIntegrity.JsonText(arm["worker_id"]);
            if (!workerIds.Add(armId))
            {
                throw new InvalidOperationException($"Orchestration plan duplicates worker '{armId}'.");
            }

            if ((arm["depends_on"] as JsonArray)?.Count is > 0)
            {
                throw new InvalidOperationException($"Worker '{armId}' has an unrelated dependency.");
            }

            var worker = arm["worker"] as JsonObject ?? [];
            foreach (var field in RequiredWorkerFields)
            {
                if (!worker.ContainsKey(field))
                {
                    throw new InvalidOperationException($"Worker '{armId}' is missing '{field}'.");
                }
            }

            if (!Bool(worker["one_arm_only"]) || Bool(worker["paired_arm_visible"]) || Bool(worker["grading_material_visible"])
                || Bool(worker["parent_executes_arm"]) || Bool(worker["nested_model_execution"]) || EvalPaths.ReadInt(worker["model_execution_count"]) != 1)
            {
                throw new InvalidOperationException($"Worker '{armId}' violates the one-arm/one-model contract.");
            }

            if (!string.Equals(PackageIntegrity.JsonText(worker["worker_id"]), armId, StringComparison.Ordinal)
                || EvalPaths.ReadInt(worker["eval_id"]) != EvalPaths.ReadInt(arm["eval_id"])
                || !string.Equals(PackageIntegrity.JsonText(worker["configuration"]), PackageIntegrity.JsonText(arm["configuration"]), StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"Worker '{armId}' does not identify exactly its manifest arm.");
            }

            if (!string.Equals(PackageIntegrity.JsonText(arm["dispatch_owner"]), planDispatchOwner, StringComparison.Ordinal)
                || !string.Equals(PackageIntegrity.JsonText(worker["dispatch_owner"]), planDispatchOwner, StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"Worker '{armId}' dispatch ownership does not match the plan.");
            }

            var expectedRunnerExecute = planDispatchOwner == "runner" ? "required" : "forbidden";
            var runnerExecute = PackageIntegrity.JsonText(worker["runner_execute_invocation"]);
            if (!string.Equals(runnerExecute, expectedRunnerExecute, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"Worker '{armId}' has runner_execute_invocation '{runnerExecute}'; expected '{expectedRunnerExecute}' for dispatch owner '{planDispatchOwner}'.");
            }

            foreach (var field in ForbiddenWorkerFields)
            {
                if (worker.ContainsKey(field))
                {
                    throw new InvalidOperationException($"Worker '{armId}' exposes forbidden parent or grading field '{field}'.");
                }
            }
        }
    }

    /// <summary>
    /// The queue exposes concurrent slots; this completion gate proves that the external orchestrator used them. A
    /// serial run is valid only when the harness explicitly rejected additional workers for its own capacity.
    /// </summary>
    public static JsonObject AssertConcurrency(JsonObject plan, JsonObject state)
    {
        var requestedConcurrency = EvalPaths.ReadInt(plan["requested_concurrency"]);
        var armCount = (plan["arms"] as JsonArray)?.Count ?? 0;
        var defaultRequired = armCount > 1 && requestedConcurrency > 1 ? 2 : 1;
        var required = plan.ContainsKey("minimum_parallel_workers") ? EvalPaths.ReadInt(plan["minimum_parallel_workers"]) : defaultRequired;
        var maxObserved = EvalPaths.ReadInt(state["max_observed_active"]);
        var capacityReported = Bool(state["capacity_limit_reported"]);
        if (required > 1 && maxObserved < required && !capacityReported)
        {
            throw new InvalidOperationException(
                $"Native worker orchestration was serial: max_observed_active={maxObserved}, required_parallel_workers={required}, requested_concurrency={requestedConcurrency}. A serial dispatch is incompatible unless the harness records an explicit capacity rejection.");
        }

        return new JsonObject
        {
            ["status"] = maxObserved >= required ? "verified" : "capacity_limited",
            ["requested_concurrency"] = requestedConcurrency,
            ["required_parallel_workers"] = required,
            ["max_observed_active"] = maxObserved,
            ["capacity_limit_reported"] = capacityReported,
        };
    }

    public static JsonObject CreateRunnerState(JsonObject plan, IReadOnlyList<JsonObject> preflights) => new()
    {
        ["schema"] = StateSchema,
        ["plan_schema"] = plan["schema"]?.DeepClone(),
        ["dispatch_owner"] = plan["dispatch_owner"]?.DeepClone(),
        ["requested_concurrency"] = plan["requested_concurrency"]?.DeepClone(),
        ["parallel_dispatch_required"] = plan["parallel_dispatch_required"]?.DeepClone(),
        ["minimum_parallel_workers"] = plan["minimum_parallel_workers"]?.DeepClone(),
        ["pending_worker_ids"] = new JsonArray(plan["arms"]!.AsArray().Select(arm => arm!["worker_id"]!.DeepClone()).ToArray()),
        ["active"] = new JsonObject(),
        ["completed"] = new JsonObject(),
        ["delegation_rejections"] = new JsonObject(),
        ["capacity_limit_reported"] = false,
        ["eval_attempts"] = new JsonObject(),
        ["max_observed_active"] = 0,
        ["execution_freeze"] = null,
        ["preflight"] = new JsonObject
        {
            ["status"] = "passed",
            ["count"] = preflights.Count,
            ["workers"] = new JsonArray(preflights.Select(record => record.DeepClone()).ToArray()),
            ["execution_started"] = false,
        },
    };

    public static void RegisterRunnerAccepted(JsonObject state, string workerId)
    {
        var active = state["active"]!.AsObject();
        var completed = state["completed"]!.AsObject();
        if (active.ContainsKey(workerId) || completed.ContainsKey(workerId))
        {
            throw new InvalidOperationException($"Worker '{workerId}' was already accepted or completed; delegation acceptance is exactly-once and must not be retried.");
        }

        var pending = state["pending_worker_ids"]!.AsArray();
        if (pending.Count == 0 || PackageIntegrity.JsonText(pending[0]) != workerId)
        {
            throw new InvalidOperationException($"Worker '{workerId}' cannot be accepted because it is not next in the pending queue.");
        }

        pending.RemoveAt(0);
        state["preflight"]!["execution_started"] = true;
        state["eval_attempts"]![workerId] = 1;
        active.Add(workerId, new JsonObject
        {
            ["worker_id"] = workerId,
            ["worker_session_id"] = null,
            ["accepted_utc"] = DateTime.UtcNow.ToString("o"),
            ["attempt_count"] = 1,
        });
        state["max_observed_active"] = Math.Max(active.Count, EvalPaths.ReadInt(state["max_observed_active"]));
    }

    public static void RegisterRunnerTerminal(
        JsonObject state, ManifestRunRecord record, JsonObject result, string requestedModel, string mechanism, string expectedRunner)
    {
        var workerId = WorkerId(record);
        var active = state["active"]!.AsObject();
        if (!active.ContainsKey(workerId))
        {
            throw new InvalidOperationException($"Worker '{workerId}' cannot become terminal because it is not active; terminal registration is exactly-once and must not be retried.");
        }

        var status = PackageIntegrity.JsonText(result["status"]);
        if (!TerminalStatuses.Contains(status, StringComparer.Ordinal))
        {
            throw new InvalidOperationException($"Worker '{workerId}' returned non-terminal status '{status}'.");
        }

        var sessionId = PackageIntegrity.JsonText(result["session"]?["id"]);
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            throw new InvalidOperationException($"Runner-produced session id for '{workerId}' is empty.");
        }

        active[workerId]!["worker_session_id"] = sessionId;
        var completed = state["completed"]!.AsObject();
        var failures = RunnerContracts.GetNativeWorkerReportedFailures(result);
        try
        {
            var run = RunnerContracts.ResolveRunContract(record.RunManifestPath);
            // The selected runner too: a result that names another runner is not evidence of this run.
            var validation = RunnerContracts.ValidateNativeWorkerTerminalEvidence(result, run, requestedModel, sessionId,
                expectedRunner: expectedRunner, expectedMechanism: mechanism);
            failures.AddRange(validation.Failures.Except(failures, StringComparer.OrdinalIgnoreCase));
            var evidenceSessionId = PackageIntegrity.JsonText(validation.Delegation?["worker_session_id"]);
            if (failures.Count == 0 && !string.IsNullOrWhiteSpace(evidenceSessionId)
                && completed.Any(entry => string.Equals(PackageIntegrity.JsonText(entry.Value?["worker_session_id"]),
                    evidenceSessionId, StringComparison.OrdinalIgnoreCase)))
            {
                failures.Add("fresh_worker");
            }
        }
        catch (Exception ex)
        {
            failures.Add("terminal_evidence_unresolvable");
            failures.Add(ex.Message);
        }

        if (status == "incompatible" && failures.Count == 0)
        {
            failures.Add("runner_reported_incompatible");
        }

        // Keep the result file and its status authoritative. Record evidence validation in the ledger.
        var verified = failures.Count == 0;
        active.Remove(workerId);
        completed.Add(workerId, new JsonObject
        {
            ["worker_id"] = workerId,
            ["eval_id"] = record.EvalId,
            ["eval_name"] = record.EvalName,
            ["configuration"] = record.Configuration,
            ["status"] = status,
            ["terminal_utc"] = DateTime.UtcNow.ToString("o"),
            ["worker_session_id"] = sessionId,
            ["native_worker_evidence"] = verified ? "verified" : "incompatible",
            ["native_worker_evidence_failures"] = RunnerContracts.ToStringArray(failures),
            ["evidence_validation"] = new JsonObject
            {
                ["status"] = verified ? "passed" : "failed",
                ["reasons"] = RunnerContracts.ToStringArray(failures),
            },
        });
    }

    /// <summary>A JSON value as the PowerShell protocol casts it to <c>[bool]</c>: only a true boolean counts.</summary>
    internal static bool Bool(JsonNode? node) => node is JsonValue value && value.TryGetValue<bool>(out var flag) && flag;
}
