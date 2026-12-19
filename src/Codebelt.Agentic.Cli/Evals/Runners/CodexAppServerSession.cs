using System.Collections;
using System.Text.Json.Nodes;

namespace Agentic.Evals;

/// <summary>The Codex app-server session that executes one eval arm, or the readiness probes, over JSON-RPC.</summary>
internal sealed partial class CodexEvalRunner
{
    internal sealed class AppServerResult
    {
        public string Stdout { get; set; } = string.Empty;
        public string RawStdout { get; set; } = string.Empty;
        public string Stderr { get; set; } = string.Empty;
        public int? ExitCode { get; set; }
        public bool TimedOut { get; set; }
        public string? ProcessCleanupError { get; set; }
        public DateTime StartedUtc { get; set; }
        public DateTime FinishedUtc { get; set; }
        public double DurationSeconds { get; set; }
        public string? FinalText { get; set; }
        public string? ThreadId { get; set; }
        public string? ThreadSessionId { get; set; }
        public string? TurnId { get; set; }
        public bool TurnCompleted { get; set; }
        public bool LastTurnCompleted { get; set; }
        public JsonNode? TerminalTurn { get; set; }
        public JsonObject? ThreadStartRequest { get; set; }
        public JsonNode? ThreadStartResponse { get; set; }
        public JsonObject? TurnStartRequest { get; set; }
        public JsonNode? TurnStartResponse { get; set; }
        public List<JsonObject> TurnStartRequests { get; } = [];
        public List<JsonNode> TurnStartResponses { get; } = [];
        public List<JsonObject> TurnRecords { get; } = [];
        public int RequestedTurnCount { get; set; }
        public bool AllTurnsCompleted { get; set; }
        public JsonNode? ThreadReadResponse { get; set; }
        public string? ThreadReadFailure { get; set; }
        public JsonObject? SkillsListRequest { get; set; }
        public JsonNode? SkillsListResponse { get; set; }
        public SkillIsolationObservation? NativeSkillIsolation { get; set; }
        public JsonArray InstructionSources { get; set; } = [];
        public bool InstructionSourcesObserved { get; set; }
        public List<JsonNode> ModelReroutes { get; } = [];
        public string? PromptInputSha256 { get; set; }
        public string ObservedModel { get; set; } = string.Empty;
        public string ObservedWorkingDirectory { get; set; } = string.Empty;
        public bool ObservedEphemeral { get; set; }
        public List<JsonObject> Readiness { get; set; } = [];
        public bool AuthOnlyHome { get; set; }
        public bool AuthOnlyHomeRemoved { get; set; }
        public string WorkerHome { get; set; } = string.Empty;
        public string? TransportFailure { get; set; }
    }

    private sealed record AuthHome(string Path, bool AuthOnly);

    private static string NormalizeItemType(string itemType) => itemType switch
    {
        "agentMessage" => "agent_message",
        "commandExecution" => "command_execution",
        "fileChange" => "file_change",
        "mcpToolCall" => "mcp_tool_call",
        _ => itemType,
    };

    private static async Task<AppServerResult> InvokeAppServerAsync(
        ResolvedExternalCommand command,
        Inputs inputs,
        AuthSource auth,
        NativeSkillDiscovery? nativeSkillDiscovery,
        AuthOnlyHome? authOnlyHome,
        IReadOnlyDictionary<string, string>? parentEnvironment,
        bool supportsProviderModelFallback,
        int timeoutSeconds,
        RunnerModelProgressContext? progress,
        bool readinessOnly,
        CancellationToken cancellationToken)
    {
        if (auth.Kind != "subscription_file")
        {
            throw new InvalidOperationException("Codex app-server subscription transport requires auth.json authentication.");
        }

        var run = inputs.Run;
        var ambientSkillEntries = nativeSkillDiscovery?.AmbientSkills ?? [];
        var suppressionSelectors = CreateNativeSkillSuppressionSelectors(ambientSkillEntries);
        var appServerArguments = CreateAppServerArguments(command, run, ambientSkillEntries, includeNativeSkillSuppression: true);
        AddShellEnvironmentArguments(appServerArguments, run);

        var result = new AppServerResult();
        var normalized = new List<string>();
        void Normalize(JsonObject value) => normalized.Add(value.ToJsonString(EvalPaths.CompactJson));

        var requestedTurns = new List<JsonObject>();
        if (run.Interaction is null)
        {
            requestedTurns.Add(new JsonObject { ["role"] = "user", ["source"] = "prompt.md", ["content"] = null });
        }
        else
        {
            requestedTurns.AddRange(J.Items(run.Interaction["turns"]).OfType<JsonObject>());
        }

        result.RequestedTurnCount = requestedTurns.Count;
        var allTurnsCompleted = true;
        var turnCompleted = false;
        AuthHome? authHome = null;
        IReadOnlyDictionary<string, string>? environment = parentEnvironment;
        AppServerChannel? channel = null;
        var startedUtc = DateTime.UtcNow;
        try
        {
            if (authOnlyHome is null)
            {
                if (readinessOnly)
                {
                    var probeHome = System.IO.Path.Combine(run.HomeDirectoryPath, "readiness-server");
                    Directory.CreateDirectory(probeHome);
                    authHome = new AuthHome(probeHome, AuthOnly: false);
                }
                else
                {
                    var created = CreateAuthOnlyHome(auth);
                    authHome = new AuthHome(created.Path, AuthOnly: true);
                }
            }
            else
            {
                authHome = new AuthHome(authOnlyHome.Path, AuthOnly: true);
            }

            environment ??= RunnerEnvironment.CreateRunnerEnvironment(run, additional: new Dictionary<string, string> { ["CODEX_HOME"] = authHome.Path });
            RunnerModelProgressContext? appProgress = null;
            if (progress is not null)
            {
                var phase = string.IsNullOrWhiteSpace(progress.Phase) ? "codex-app-server" : progress.Phase;
                appProgress = progress with { Phase = phase };
            }
            channel = new AppServerChannel(command, appServerArguments, run.WorkingDirectoryPath, environment, probe: false, appProgress, cancellationToken);
            startedUtc = channel.Started;
            channel.Deadline = readinessOnly ? channel.Started.AddSeconds(timeoutSeconds) : channel.Started.AddSeconds(85);
            channel.DeadlineKind = readinessOnly ? "preflight readiness" : "execution startup/readiness";
            channel.OnModelRerouted = message =>
            {
                var reroute = message["params"]?.DeepClone() ?? new JsonObject();
                result.ModelReroutes.Add(reroute);
                Normalize(new JsonObject
                {
                    ["type"] = "model.rerouted",
                    ["from_model"] = reroute["fromModel"]?.DeepClone(),
                    ["to_model"] = reroute["toModel"]?.DeepClone(),
                    ["reason"] = reroute["reason"]?.DeepClone(),
                });
            };

            channel.Start("Could not start Codex app-server.");
            channel.EmitProgress("running", "codex app-server launched");
            channel.Write(CreateInitializeRequest());
            await channel.WaitForResponseAsync(1, "initialize").ConfigureAwait(false);
            channel.Write(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = "initialized" });

            if (readinessOnly)
            {
                result.Readiness = await RunReadinessProbesAsync(channel, run).ConfigureAwait(false);
                return result;
            }

            var skillsListRequest = CreateSkillsListRequest(2, run);
            result.SkillsListRequest = skillsListRequest;
            channel.Write(skillsListRequest);
            result.SkillsListResponse = await channel.WaitForResponseAsync(2, "skills/list").ConfigureAwait(false);
            var isolation = CreateNativeSkillIsolationObservation(
                run.CandidateSkillName,
                "app-server",
                run.RunRoot,
                nativeSkillDiscovery?.Probe.SkillsListRequest,
                nativeSkillDiscovery?.Probe.SkillsListResponse,
                nativeSkillDiscovery?.Probe.Context,
                skillsListRequest,
                result.SkillsListResponse,
                CreateNativeSkillProbeContext(command, inputs, environment, appServerArguments, ambientSkillEntries, "behavioral"),
                suppressionSelectors);
            result.NativeSkillIsolation = isolation;
            if (!isolation.Verified)
            {
                throw new InvalidOperationException($"Codex native skill isolation failed before model turn: {string.Join(", ", isolation.Failures)}.");
            }

            var threadStartParams = new JsonObject
            {
                ["model"] = inputs.Profile.Model,
                ["cwd"] = run.WorkingDirectoryPath,
                ["approvalPolicy"] = "never",
                // thread/start can persist project trust when it begins with elevated permission. Keep the ephemeral
                // thread read-only and apply full operational permission to the turn only.
                ["sandbox"] = "read-only",
                ["ephemeral"] = true,
            };
            if (supportsProviderModelFallback) threadStartParams["allowProviderModelFallback"] = false;
            result.ThreadStartRequest = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = 3, ["method"] = "thread/start", ["params"] = threadStartParams };
            channel.Write(result.ThreadStartRequest);
            result.ThreadStartResponse = await channel.WaitForResponseAsync(3, "thread/start").ConfigureAwait(false);
            var threadStartResult = result.ThreadStartResponse["result"];
            var threadMetadata = threadStartResult?["thread"];
            var threadId = J.Str(threadMetadata?["id"]);
            result.ThreadId = threadId;
            result.ThreadSessionId = J.Str(threadMetadata?["sessionId"]);
            if (string.IsNullOrWhiteSpace(threadId)) throw new InvalidOperationException("Codex app-server thread/start returned no thread id.");
            if (threadStartResult is JsonObject resultObject && resultObject.ContainsKey("instructionSources"))
            {
                result.InstructionSourcesObserved = true;
                result.InstructionSources = J.Array(J.Items(resultObject["instructionSources"]));
            }

            for (var turnIndex = 0; turnIndex < requestedTurns.Count; turnIndex++)
            {
                turnCompleted = false;
                string? finalText = null;
                JsonNode? latestUsage = null;
                JsonNode? terminalTurn = null;
                result.FinalText = null;
                result.TerminalTurn = null;
                var turnStartedUtc = DateTime.UtcNow;
                channel.DeadlineKind = "model turn";
                channel.Deadline = turnStartedUtc.AddSeconds(timeoutSeconds);
                var turnRequestId = 4 + turnIndex;
                var promptText = RunnerContracts.GetInteractionTurnText(requestedTurns[turnIndex], run);
                var turnStartRequest = new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = turnRequestId,
                    ["method"] = "turn/start",
                    ["params"] = new JsonObject
                    {
                        ["threadId"] = threadId,
                        ["input"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = promptText }),
                        ["cwd"] = run.WorkingDirectoryPath,
                        ["model"] = inputs.Profile.Model,
                        ["effort"] = inputs.Profile.ReasoningEffort,
                        ["approvalPolicy"] = "never",
                        ["sandboxPolicy"] = new JsonObject { ["type"] = "dangerFullAccess" },
                    },
                };
                result.TurnStartRequest = turnStartRequest;
                result.TurnStartRequests.Add(turnStartRequest);
                channel.Write(turnStartRequest);
                var turnStartResponse = await channel.WaitForResponseAsync(turnRequestId, "turn/start").ConfigureAwait(false);
                result.TurnStartResponse = turnStartResponse;
                result.TurnStartResponses.Add(turnStartResponse);
                var turnId = J.Str(turnStartResponse["result"]?["turn"]?["id"]);
                result.TurnId = turnId;
                if (string.IsNullOrWhiteSpace(turnId)) throw new InvalidOperationException("Codex app-server turn/start returned no turn id.");

                while (!turnCompleted)
                {
                    var message = await channel.ReadAsync().ConfigureAwait(false);
                    var method = J.Str(message["method"]);
                    if (!string.IsNullOrWhiteSpace(method) && message["id"] is not null)
                    {
                        throw new InvalidOperationException($"Codex app-server requested unsupported interactive method '{method}'.");
                    }

                    var parameters = message["params"];
                    switch (method)
                    {
                        case "thread/started":
                            Normalize(new JsonObject { ["type"] = "thread.started", ["thread_id"] = parameters?["thread"]?["id"]?.DeepClone() });
                            break;
                        case "model/rerouted":
                            channel.OnModelRerouted(message);
                            break;
                        case "item/completed":
                        {
                            var item = parameters?["item"];
                            var itemType = J.Str(item?["type"]);
                            var normalizedItem = new JsonObject { ["type"] = NormalizeItemType(itemType), ["id"] = item?["id"]?.DeepClone() };
                            if (item?["status"] is { } itemStatus) normalizedItem["status"] = itemStatus.DeepClone();
                            if (item?["error"] is { } itemError) normalizedItem["error"] = itemError.DeepClone();
                            switch (itemType)
                            {
                                case "agentMessage":
                                    normalizedItem["text"] = J.Str(item?["text"]);
                                    finalText = J.Str(item?["text"]);
                                    break;
                                case "commandExecution":
                                    normalizedItem["command"] = item?["command"]?.DeepClone();
                                    normalizedItem["exit_code"] = item?["exitCode"]?.DeepClone();
                                    normalizedItem["aggregated_output"] = item?["aggregatedOutput"]?.DeepClone();
                                    break;
                                case "fileChange":
                                    normalizedItem["changes"] = item?["changes"]?.DeepClone() ?? new JsonArray();
                                    break;
                                default:
                                    normalizedItem["raw"] = item?.DeepClone();
                                    break;
                            }

                            Normalize(new JsonObject { ["type"] = "item.completed", ["item"] = normalizedItem });
                            break;
                        }

                        case "thread/tokenUsage/updated":
                            latestUsage = parameters?["tokenUsage"]?["last"];
                            break;
                        case "turn/completed":
                        {
                            terminalTurn = parameters?["turn"];
                            if (J.Str(parameters?["threadId"]) != threadId || J.Str(terminalTurn?["id"]) != turnId)
                            {
                                throw new InvalidOperationException("Codex app-server turn/completed identified an unexpected thread or turn.");
                            }

                            if (string.IsNullOrWhiteSpace(finalText))
                            {
                                var turnItems = J.Items(terminalTurn?["items"]);
                                for (var i = turnItems.Count - 1; i >= 0; i--)
                                {
                                    if (J.Str(turnItems[i]?["type"]) == "agentMessage" && !string.IsNullOrWhiteSpace(J.Str(turnItems[i]?["text"])))
                                    {
                                        finalText = J.Str(turnItems[i]?["text"]);
                                        break;
                                    }
                                }
                            }

                            var status = J.Str(terminalTurn?["status"]);
                            if (status == "failed")
                            {
                                var errorMessage = terminalTurn?["error"]?["message"] is { } m ? J.Str(m) : "Codex turn failed.";
                                Normalize(new JsonObject { ["type"] = "turn.failed", ["error"] = errorMessage });
                            }
                            else if (status == "interrupted")
                            {
                                Normalize(new JsonObject { ["type"] = "turn.failed", ["error"] = "Codex turn was interrupted." });
                            }
                            else
                            {
                                JsonObject? usage = latestUsage is null ? null : new JsonObject
                                {
                                    ["input_tokens"] = latestUsage["inputTokens"]?.DeepClone(),
                                    ["cached_input_tokens"] = latestUsage["cachedInputTokens"]?.DeepClone(),
                                    ["output_tokens"] = latestUsage["outputTokens"]?.DeepClone(),
                                    ["reasoning_output_tokens"] = latestUsage["reasoningOutputTokens"]?.DeepClone(),
                                };
                                Normalize(new JsonObject { ["type"] = "turn.completed", ["usage"] = usage });
                            }

                            turnCompleted = true;
                            break;
                        }

                        case "error":
                            throw new InvalidOperationException(parameters?["message"] is { } em ? J.Str(em) : "Codex app-server emitted an error.");
                    }

                    result.FinalText = finalText;
                    result.TerminalTurn = terminalTurn;
                }

                result.TurnRecords.Add(new JsonObject
                {
                    ["sequence"] = (turnIndex * 2) + 1,
                    ["role"] = "user",
                    ["content_sha256"] = EvalPaths.Sha256Hex(Utf8NoBom.GetBytes(promptText)),
                    ["session_id"] = threadId,
                    ["timestamp_utc"] = RunnerContracts.FormatUtcTimestamp(turnStartedUtc),
                });
                result.TurnRecords.Add(new JsonObject
                {
                    ["sequence"] = (turnIndex * 2) + 2,
                    ["role"] = "assistant",
                    ["text"] = finalText ?? string.Empty,
                    ["session_id"] = threadId,
                    ["timestamp_utc"] = RunnerContracts.FormatUtcTimestamp(DateTime.UtcNow),
                });
                if (!turnCompleted || J.Str(terminalTurn?["status"]) != "completed")
                {
                    allTurnsCompleted = false;
                    break;
                }
            }

            // The installed schema exposes thread/read after completion. Use it as a second observation of ephemeral
            // identity, cwd, and session metadata when the server provides the response; never reconstruct it locally.
            var threadReadId = 4 + requestedTurns.Count;
            channel.DeadlineKind = "thread/read evidence collection";
            channel.Deadline = DateTime.UtcNow.AddSeconds(5);
            channel.Write(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = threadReadId, ["method"] = "thread/read", ["params"] = new JsonObject { ["threadId"] = threadId, ["includeTurns"] = true } });
            try
            {
                result.ThreadReadResponse = await channel.WaitForResponseAsync(threadReadId, "thread/read").ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                result.ThreadReadFailure = ex.Message;
                Normalize(new JsonObject { ["type"] = "thread.read.unavailable", ["message"] = ex.Message });
            }
        }
        catch (TimeoutException ex)
        {
            result.TimedOut = channel?.DeadlineKind == "model turn";
            result.TransportFailure = ex.Message;
            Normalize(new JsonObject { ["type"] = "error", ["message"] = ex.Message });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            result.TransportFailure = ex.Message;
            Normalize(new JsonObject { ["type"] = "error", ["message"] = ex.Message });
        }
        finally
        {
            int? actualExitCode = null;
            if (channel is not null)
            {
                var closed = channel.Close("Codex app-server stderr drain exceeded bounded cleanup grace.");
                actualExitCode = closed.ExitCode;
                result.Stderr = closed.Stderr;
                if (closed.CleanupError is not null)
                {
                    result.ProcessCleanupError = $"Codex app-server process cleanup failed: {closed.CleanupError}";
                    await Console.Error.WriteLineAsync(result.ProcessCleanupError).ConfigureAwait(false);
                }

                channel.Dispose();
            }

            if (authHome is not null) TryDeleteDirectory(authHome.Path);
            result.AuthOnlyHomeRemoved = authHome is null || !Directory.Exists(authHome.Path);
            result.AuthOnlyHome = authHome?.AuthOnly == true;
            result.WorkerHome = environment is not null && environment.TryGetValue("HOME", out var home) ? home : string.Empty;
            result.RawStdout = string.Join("\n", channel?.Events ?? []);
            result.Stdout = string.Join("\n", normalized);
            result.LastTurnCompleted = turnCompleted;
            result.TurnCompleted = allTurnsCompleted;
            result.AllTurnsCompleted = allTurnsCompleted;
            result.StartedUtc = startedUtc;
            result.FinishedUtc = DateTime.UtcNow;
            result.DurationSeconds = Math.Round((result.FinishedUtc - startedUtc).TotalSeconds, 3);
            if (result.TimedOut)
            {
                result.ExitCode = null;
            }
            else if (turnCompleted && result.TransportFailure is null)
            {
                result.ExitCode = 0;
            }
            else if (actualExitCode is { } code && code != 0)
            {
                result.ExitCode = code;
            }
            else
            {
                result.ExitCode = 1;
            }
            if (result.TurnStartRequests.Count > 0)
            {
                result.PromptInputSha256 = EvalPaths.Sha256Hex(Utf8NoBom.GetBytes(J.Str(result.TurnStartRequests[0]["params"]?["input"]?[0]?["text"])));
            }

            var startResult = result.ThreadStartResponse?["result"];
            result.ObservedModel = J.Str(startResult?["model"]);
            result.ObservedWorkingDirectory = J.Str(startResult?["cwd"]);
            result.ObservedEphemeral = J.Bool(startResult?["thread"]?["ephemeral"], false);
        }

        return result;
    }

    private static async Task<List<JsonObject>> RunReadinessProbesAsync(AppServerChannel channel, ResolvedRunContract run)
    {
        var shell = RunnerEnvironment.ResolvePowerShellPath();
        var readiness = new List<JsonObject>();
        var probes = EvalReadiness.CreateProbes(run.Contract.ToJsonString(EvalPaths.CompactJson), RunnerEnvironment.CreateShellEnvironment(run), run.RunRoot);
        foreach (IDictionary probe in probes)
        {
            channel.Write(new JsonObject
            {
                ["id"] = 900,
                ["method"] = "command/exec",
                ["params"] = new JsonObject
                {
                    ["command"] = new JsonArray(shell, "-NoProfile", "-NonInteractive", "-Command", (string)probe["script"]!),
                    ["cwd"] = run.WorkingDirectoryPath,
                    ["sandboxPolicy"] = new JsonObject { ["type"] = "dangerFullAccess" },
                    ["timeoutMs"] = Convert.ToInt32(probe["timeoutMs"], System.Globalization.CultureInfo.InvariantCulture),
                },
            });
            System.Collections.Specialized.OrderedDictionary observation;
            try
            {
                var reply = await channel.WaitForResponseAsync(900, $"readiness probe {probe["id"]}", allowError: true).ConfigureAwait(false);
                var replyResult = reply["result"];
                observation = EvalReadiness.Observe(probe, (object?)J.Long(replyResult?["exitCode"])!,
                    J.Str(replyResult?["stdout"]), J.Str(replyResult?["stderr"]), J.Str(reply["error"]?["message"]), "codex-command-exec");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                observation = EvalReadiness.Observe(probe, null!, string.Empty, ex.Message, string.Empty, "codex-command-exec");
            }

            var json = RunnerEnvironment.OrderedDictionaryToJsonObject(observation);
            readiness.Add(json);
            if (J.Str(json["status"]) != "ready") break;
        }

        return readiness;
    }
}
