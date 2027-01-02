using System.Text.Json;
using System.Text.Json.Nodes;
using Agentic.Tooling.Diagnostics;
using static Agentic.Evals.PackageIntegrity;

namespace Agentic.Evals;

/// <summary>Runs the package's foreground Phase 1 and freezes its runner-produced evidence.</summary>
internal static class RunnerOwnedFanout
{
    // Both phases start independent CLI processes. Respect smaller profiles and bound startup
    // bursts even when a large execution profile is mostly waiting for provider responses.
    internal static async Task<T[]> RunOrderedAsync<T>(int count, int concurrency,
        Func<int, CancellationToken, Task<T>> run, CancellationToken token)
    {
        var results = new T[count];
        var options = new ParallelOptions
        {
            MaxDegreeOfParallelism = Math.Min(concurrency, Math.Min(4, Environment.ProcessorCount)),
            CancellationToken = token,
        };
        await Parallel.ForEachAsync(Enumerable.Range(0, count), options, async (index, stop) =>
        {
            results[index] = await run(index, stop).ConfigureAwait(false);
        }).ConfigureAwait(false);
        return results;
    }

    private const string ProgressLog = "progress/phase1-progress.jsonl";
    private const int GraceSeconds = 30;

    public static async Task<(JsonObject Summary, int ExitCode)> RunAsync(string directory, CancellationToken cancellationToken)
    {
        var iteration = EvalPaths.ResolveRealPath(directory);
        var heartbeatSeconds = Math.Min(RunnerProgress.GetHeartbeatIntervalSeconds(), ProgressWriter.DefaultHeartbeatInterval.TotalSeconds);
        var interval = TimeSpan.FromSeconds(heartbeatSeconds);
        var progress = new ProgressWriter(Console.Error, "eval-runner fanout", quiet: false, heartbeats: true, interval);
        var snapshot = CreateSnapshot(iteration, "phase1", "eval-runner fanout", interval, progress.Warning);
        if (snapshot is not null)
        {
            progress.MirrorTo(snapshot);
        }

        progress.Start($"iteration {iteration} | snapshot {snapshot?.Path ?? "none"}");
        using var heartbeatStop = new CancellationTokenSource();
        var heartbeat = progress.HeartbeatUntilCancelledAsync(() => "foreground Phase 1", heartbeatStop.Token);
        try
        {
            var (summary, exitCode) = await RunCoreAsync(iteration, progress, cancellationToken).ConfigureAwait(false);
            summary["progress_snapshot"] = snapshot?.Path;
            var detail = $"{JsonText(summary["status"])} (exit {exitCode})";
            if (exitCode == 0)
            {
                progress.Complete(detail);
            }
            else if (cancellationToken.IsCancellationRequested)
            {
                progress.Cancelled(detail);
            }
            else
            {
                progress.Failed(detail);
            }

            return (summary, exitCode);
        }
        finally
        {
            await heartbeatStop.CancelAsync().ConfigureAwait(false);
            await heartbeat.ConfigureAwait(false);
            progress.EndIfUnfinished(cancellationToken);
        }
    }

    private static async Task<(JsonObject Summary, int ExitCode)> RunCoreAsync(
        string iteration, ProgressWriter progress, CancellationToken cancellationToken)
    {
        PackageRunnerIdentity? identity = null;
        JsonObject? plan = null;
        JsonObject? state = null;
        var preflights = new List<JsonObject>();
        var running = new List<RunnerChildProcess>();
        RunnerChildProcess? terminal = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var manifest = EvalPaths.ReadJsonNode(Path.Combine(iteration, "manifest.json")).AsObject();
            var freezeRelative = JsonText(manifest["execution_freeze"]);
            if (string.IsNullOrWhiteSpace(freezeRelative))
            {
                throw new InvalidOperationException("manifest.json must declare execution_freeze.");
            }

            var freezePath = ExecutionFreeze.GetPath(iteration, freezeRelative);
            if (Path.Exists(freezePath))
            {
                throw new InvalidOperationException(
                    $"Execution integrity failure: Phase 1 is already frozen at '{freezePath}'; refusing a second runner-owned execution. Requires fresh Phase 1 execution.");
            }

            AssertRunnerToolsIntegrity(iteration, manifest);
            AgenticCliEvidence.AssertStaged(iteration, manifest);
            identity = await AssertRunnerIdentityAsync(iteration, manifest, cancellationToken: cancellationToken).ConfigureAwait(false);
            if (JsonText(identity.Descriptor["delegation"]?["dispatch_owner"]) != "runner")
            {
                throw new InvalidOperationException($"Selected runner '{identity.Runner}' does not declare delegation.dispatch_owner=runner.");
            }

            plan = EvalOrchestration.CreatePlan(iteration, manifest, identity.Profile.Profile, identity.Descriptor);
            EvalOrchestration.AssertPlanContract(plan);
            var statePath = Path.Combine(iteration, ExecutionFreeze.OrchestrationStateFileName);
            if (Path.Exists(statePath))
            {
                throw new InvalidOperationException($"Runner-owned fan-out refuses to replace an existing orchestration state at '{statePath}'.");
            }

            var progressPath = Path.Combine(ResolveProgressDirectory(iteration), "phase1-progress.jsonl");
            Directory.CreateDirectory(Path.GetDirectoryName(progressPath)!);
            var records = EvalManifestPaths.GetRunRecords(iteration, manifest);
            progress.Progress($"preflight started for {records.Count} arms");
            var incompatibleCount = 0;
            var checks = await RunOrderedAsync(records.Count, identity.Profile.Concurrency,
                (index, stop) => InvokePreflightAsync(identity, records[index], progressPath, stop),
                cancellationToken).ConfigureAwait(false);
            for (var index = 0; index < records.Count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var preflightSummary = PreflightSummary.CreateWorkerSummary(records[index], checks[index], identity.Descriptor);
                preflights.Add(preflightSummary);
                if (JsonText(preflightSummary["status"]) != "compatible")
                {
                    incompatibleCount++;
                }

                progress.Progress($"preflight {preflights.Count}/{records.Count} assessed, {incompatibleCount} incompatible");
            }

            if (incompatibleCount > 0)
            {
                return (PreflightSummary.CreateGateSummary(identity.Profile.Profile, preflights), 2);
            }

            state = EvalOrchestration.CreateRunnerState(plan, preflights);
            // Reserve the iteration before launching any execute process. The state survives a failed invocation.
            using (var file = new FileStream(statePath, FileMode.CreateNew, FileAccess.Write, FileShare.Read))
            using (var writer = new StreamWriter(file, EvalPaths.Utf8NoBom))
            {
                await writer.WriteAsync(state.ToJsonString(EvalPaths.PrettyJson) + "\n").ConfigureAwait(false);
            }

            var pending = new Queue<ManifestRunRecord>(records);
            var recordsByWorker = records.ToDictionary(EvalOrchestration.WorkerId, StringComparer.Ordinal);
            var completedCount = 0;
            var failedCount = 0;
            while (pending.Count > 0 || running.Count > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                while (pending.Count > 0 && running.Count < identity.Profile.Concurrency)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var record = pending.Dequeue();
                    var workerId = EvalOrchestration.WorkerId(record);
                    var resultPath = EvalManifestPaths.ResolveDeclaredPath(
                        iteration, record.ExecutionResultRelative, $"{workerId}.execution_result", "File");
                    if (Path.Exists(resultPath))
                    {
                        throw new InvalidOperationException($"{workerId} has an existing manifest-declared execution result; refusing to overwrite a prior attempt.");
                    }

                    var budget = GetChildBudget(record.RunManifestPath, identity.Profile.TimeoutSeconds, identity.Runner);
                    var stderrPath = Path.Combine(Path.GetDirectoryName(progressPath)!, $"{workerId}.stderr");
                    var child = StartChild(identity, record, "execute", resultPath, stderrPath,
                        progressPath, budget.TimeoutSeconds, budget.TurnCount);
                    running.Add(child);
                    EvalOrchestration.RegisterRunnerAccepted(state, workerId);
                    EvalPaths.WriteJsonFile(statePath, state);
                }

                progress.Progress($"execute {completedCount}/{records.Count} terminal, {failedCount} unsuccessful, {running.Count} active");
                var index = await RunnerChildProcess.WaitAnyAsync(running, cancellationToken).ConfigureAwait(false);
                terminal = running[index];
                running.RemoveAt(index);
                var exitCode = terminal.Complete();
                if (terminal.TimedOut)
                {
                    throw new InvalidOperationException(
                        $"{terminal.WorkerId} {terminal.TerminationReason} (budget={terminal.TimeoutSeconds}s, turns={terminal.Turn}); no retry or redispatch was performed.");
                }

                if (terminal.CleanupFailures.Count > 0)
                {
                    throw new InvalidOperationException($"{terminal.WorkerId} process isolation or evidence capture failed: {string.Join(' ', terminal.CleanupFailures)}");
                }

                if (!File.Exists(terminal.StdoutPath) || new FileInfo(terminal.StdoutPath).Length == 0)
                {
                    var stderr = File.Exists(terminal.StderrPath) ? (await File.ReadAllTextAsync(terminal.StderrPath, EvalPaths.Utf8NoBom, cancellationToken).ConfigureAwait(false)).Trim() : string.Empty;
                    throw new InvalidOperationException($"{terminal.WorkerId} runner exited with status {exitCode} without writing its manifest-declared execution result. {stderr}");
                }

                var result = EvalPaths.ReadJsonNode(terminal.StdoutPath).AsObject();
                RunnerContracts.AssertExecutionResult(result);
                EvalOrchestration.RegisterRunnerTerminal(state, recordsByWorker[terminal.WorkerId], result,
                    identity.Profile.Model, JsonText(identity.Descriptor["delegation"]?["mechanism"]), identity.Runner);
                completedCount++;
                var validated = state["completed"]?[terminal.WorkerId]?["evidence_validation"];
                if (JsonText(result["status"]) != "completed" || JsonText(validated?["status"]) != "passed")
                {
                    failedCount++;
                }

                EvalPaths.WriteJsonFile(statePath, state);
                DeleteScratchFile(terminal.StderrPath);
                terminal = null;
            }

            cancellationToken.ThrowIfCancellationRequested();
            progress.Progress($"freezing evidence for {completedCount} terminal arms, {failedCount} unsuccessful");
            var concurrency = EvalOrchestration.AssertConcurrency(plan, state);
            var freeze = ExecutionFreeze.Create(iteration, manifest, identity.Profile);
            freezePath = ExecutionFreeze.Write(iteration, freeze, freezeRelative);
            var freezeReference = new JsonObject
            {
                ["schema"] = EvalSchemas.ExecutionFreeze,
                ["path"] = Path.GetRelativePath(iteration, freezePath).Replace('\\', '/'),
                ["sha256"] = EvalPaths.FileSha256Hex(freezePath),
            };
            state["execution_freeze"] = freezeReference;
            EvalPaths.WriteJsonFile(statePath, state);

            var aggregate = ExecutionFreeze.CreatePhaseOneAggregate(records.Count, state);
            var summary = CreateSummary(identity.Profile, plan, state, preflights, JsonText(aggregate["status"]));
            var summaryFreeze = freezeReference.DeepClone().AsObject();
            summaryFreeze["path"] = freezePath;
            summary["execution_freeze"] = summaryFreeze;
            summary["concurrency"] = concurrency;
            return (summary, ExecutionFreeze.IsPhaseOneSuccess(aggregate) ? 0 : 2);
        }
        catch (Exception ex)
        {
            var interrupted = new JsonArray();
            if (terminal is not null)
            {
                interrupted.Add(DescribeInterrupted(terminal, terminal.TimedOut ? "timed_out" : "failed"));
            }

            foreach (var child in running)
            {
                try
                {
                    child.Complete("Phase 1 cancelled after another runner or orchestration failure");
                }
                catch (Exception cleanup)
                {
                    child.CleanupFailures.Add(cleanup.Message);
                }

                interrupted.Add(DescribeInterrupted(child, string.IsNullOrEmpty(child.TerminationReason) ? "unregistered" : "cancelled"));
            }

            var summary = CreateSummary(identity?.Profile, plan, state, preflights, "failed");
            summary["error"] = ex.Message;
            summary["interrupted_arms"] = interrupted;
            return (summary, 2);
        }
        finally
        {
            terminal?.Dispose();
            foreach (var child in running)
            {
                child.Dispose();
            }
        }
    }

    private static async Task<PreflightSummary.PreflightInvocation> InvokePreflightAsync(
        PackageRunnerIdentity identity, ManifestRunRecord record, string progressPath, CancellationToken cancellationToken)
    {
        var prefix = Path.Combine(Path.GetTempPath(), $"agentic-runner-preflight-{Guid.NewGuid():N}");
        var stdout = prefix + ".stdout";
        var stderr = prefix + ".stderr";
        try
        {
            using var child = StartChild(identity, record, "preflight", stdout, stderr,
                progressPath, EvalSchemas.PreflightTimeoutSeconds);
            _ = await RunnerChildProcess.WaitAnyAsync([child], cancellationToken).ConfigureAwait(false);
            var exitCode = child.Complete();
            var output = await File.ReadAllTextAsync(stdout, EvalPaths.Utf8NoBom, cancellationToken).ConfigureAwait(false);
            JsonObject? result = null;
            string? parseError = null;
            if (!string.IsNullOrWhiteSpace(output) && child.CleanupFailures.Count == 0)
            {
                try
                {
                    result = JsonNode.Parse(output, documentOptions: new JsonDocumentOptions { MaxDepth = 100 }) as JsonObject;
                    if (result is null)
                    {
                        parseError = "Preflight output is not an object.";
                    }
                }
                catch (JsonException ex)
                {
                    parseError = ex.Message;
                }
            }

            return new(result, exitCode, child.TimedOut, child.TerminationObserved, output, parseError);
        }
        finally
        {
            DeleteScratchFile(stdout);
            DeleteScratchFile(stderr);
        }
    }

    private static RunnerChildProcess StartChild(
        PackageRunnerIdentity identity, ManifestRunRecord record, string command,
        string stdout, string stderr, string progressPath, int timeout, int? turns = null) =>
        RunnerChildProcess.Start(
            DotnetHost.Resolve(),
            [identity.RunnerPath, "runner", identity.Runner, command, "--run", record.RunManifestPath, "--profile", identity.Profile.Path],
            Path.GetDirectoryName(record.RunManifestPath)!, stdout, stderr, timeout,
            identity.Runner, EvalOrchestration.WorkerId(record), record.EvalId, record.Configuration,
            command == "execute" ? "runner-cli" : "preflight", turns, progressPath, enableModelProgress: true,
            createNewStdout: command == "execute");

    private static (int TurnCount, int TimeoutSeconds) GetChildBudget(string runPath, int turnTimeout, string runner)
    {
        var contract = EvalPaths.ReadJsonNode(runPath).AsObject();
        var interactionFile = JsonText(contract["interactionFile"]);
        var turnCount = 1;
        if (!string.IsNullOrWhiteSpace(interactionFile))
        {
            var path = EvalPaths.ResolveContainedPath(Path.GetDirectoryName(runPath)!, interactionFile, "interactionFile", "File");
            turnCount = Math.Max(1, (EvalPaths.ReadJsonNode(path)["turns"] as JsonArray)?.Count ?? 0);
        }

        var allowance = EvalSchemas.GetExecutionOverheadAllowanceSeconds(runner, contract.ContainsKey("prerequisites"));
        return (turnCount, checked(turnCount * Math.Max(1, turnTimeout) + allowance + GraceSeconds));
    }

    private static JsonObject CreateSummary(
        ResolvedExecutionProfile? profile, JsonObject? plan, JsonObject? state,
        List<JsonObject> preflights, string status)
    {
        var summary = ExecutionFreeze.CreatePhaseOneAggregate((plan?["arms"] as JsonArray)?.Count ?? 0, state);
        summary["schema"] = PreflightSummary.FanoutSummarySchema;
        summary["phase"] = "phase1";
        summary["status"] = status;
        summary["runner"] = profile?.Runner ?? string.Empty;
        summary["model"] = profile?.Model ?? string.Empty;
        summary["dispatch_owner"] = plan?["dispatch_owner"]?.DeepClone() ?? JsonValue.Create("runner");
        summary["requested_concurrency"] = EvalPaths.ReadInt(plan?["requested_concurrency"]);
        summary["max_observed_active"] = EvalPaths.ReadInt(state?["max_observed_active"]);
        summary["orchestration_state"] = ExecutionFreeze.OrchestrationStateFileName;
        summary["progress_log"] = ProgressLog;
        summary["preflight_count"] = preflights.Count;
        summary["execution_count"] = summary["terminal_count"]?.DeepClone();
        summary["execution_started"] = state?["preflight"]?["execution_started"]?.DeepClone()
            ?? JsonValue.Create(EvalPaths.ReadInt(summary["terminal_count"]) > 0);
        var arms = (state?["completed"] as JsonObject ?? []).OrderBy(entry => entry.Key, StringComparer.Ordinal);
        summary["arms"] = new JsonArray(arms.Select(entry => (JsonNode?)EvalPaths.WithoutProperty(entry.Value!.AsObject(), "terminal_utc")).ToArray());
        if (preflights.Count > 0)
        {
            summary["preflights"] = new JsonArray(preflights.Select(record => record.DeepClone()).ToArray());
        }

        return summary;
    }

    private static JsonObject DescribeInterrupted(RunnerChildProcess child, string status) => new()
    {
        ["worker_id"] = child.WorkerId,
        ["status"] = status,
        ["exit_code"] = child.ExitCode,
        ["stderr_path"] = child.StderrPath,
        ["termination_reason"] = child.TerminationReason,
        ["cleanup_failures"] = RunnerContracts.ToStringArray(child.CleanupFailures),
    };

    private static void DeleteScratchFile(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best-effort cleanup of a completed worker's scratch stderr file.
        }
    }

    /// <summary>
    /// A unique progress snapshot under the package's progress directory, or <see langword="null"/> when the directory
    /// has no package manifest or its progress path leaves the iteration: then stderr is the only progress channel.
    /// </summary>
    internal static ProgressFile? CreateSnapshot(string iteration, string prefix, string operation, TimeSpan interval, Action<string> warning)
    {
        if (!File.Exists(Path.Combine(iteration, "manifest.json")))
        {
            return null;
        }

        try
        {
            var path = Path.Combine(ResolveProgressDirectory(iteration), $"{prefix}-{Environment.ProcessId}-{Guid.NewGuid():N}.json");
            return new ProgressFile(path, operation, interval, warning);
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    private static string ResolveProgressDirectory(string iteration) =>
        EvalPaths.ResolveContainedPath(iteration, "progress", "progress directory", "Directory", requireExists: false);
}
