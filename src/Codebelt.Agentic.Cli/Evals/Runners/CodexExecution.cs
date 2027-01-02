using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Agentic.Evals;

/// <summary>Codex preflight, the CLI compatibility transport, readiness and the terminal execution result.</summary>
internal sealed partial class CodexEvalRunner
{
    private const string LastResponsePath = "evidence/codex-final.txt";

    private static readonly string[] RequiredCliFlags = ["--ask-for-approval", "--strict-config", "--ephemeral", "--ignore-user-config", "--ignore-rules", "--json", "--output-last-message", "--sandbox", "--cd", "--model", "--config"];

    private static readonly string[] SubscriptionPreflightMechanisms =
    [
        "native app-server initialize + skills/list + thread/start + turn/start", "session skills.include_instructions=false", "session skills.bundled.enabled=false",
        "session skills.config ambient path disables", "pre-turn skills/list ambient-state verification", "temporary auth-only subscription CODEX_HOME", "ephemeral thread",
        "thread/read after turn completion", "instructionSources validation", "model/rerouted fail-closed", "approvalPolicy=never", "sandboxPolicy=dangerFullAccess",
        "shell_environment_policy.inherit=none", "filtered parent process environment", "prompt in turn/start input",
    ];

    private static readonly string[] CliPreflightMechanisms =
    [
        "--ask-for-approval never", "codex exec --ephemeral compatibility transport", "--strict-config", "--ignore-user-config", "--ignore-rules", "--sandbox danger-full-access",
        "shell_environment_policy.inherit=none", "session skills.include_instructions=false", "session skills.bundled.enabled=false", "session skills.config ambient path disables",
        "pre-turn debug prompt-input native-skill suppression proof", "pre-turn skills/list ambient-state verification", "isolated CODEX_HOME", "prompt on stdin", "no session continuation",
    ];

    private static readonly string[] SubscriptionExecutionMechanisms =
    [
        "native app-server initialize + skills/list + thread/start + turn/start", "session skills.include_instructions=false", "session skills.bundled.enabled=false",
        "session skills.config ambient path disables", "pre-turn skills/list ambient-state verification", "runtime ambient skill access validation",
        "temporary auth-only subscription CODEX_HOME", "ephemeral thread", "thread/read after turn completion", "instructionSources validation", "model/rerouted fail-closed",
        "approvalPolicy=never", "sandboxPolicy=dangerFullAccess", "shell_environment_policy.inherit=none", "filtered parent process environment", "prompt in turn/start input",
    ];

    private static readonly string[] CliExecutionMechanisms =
    [
        "--ask-for-approval never", "codex exec --ephemeral", "--strict-config", "--ignore-user-config", "--ignore-rules", "--sandbox danger-full-access",
        "shell_environment_policy.inherit=none", "session skills.include_instructions=false", "session skills.bundled.enabled=false", "session skills.config ambient path disables",
        "pre-turn debug prompt-input native-skill suppression proof", "pre-turn skills/list ambient-state verification", "runtime ambient skill access validation", "isolated CODEX_HOME",
        "prompt on stdin", "no session continuation",
    ];

    private static async Task<string> GetHarnessVersionAsync(CancellationToken cancellationToken)
    {
        var command = RunnerEnvironment.ResolveExternalCommand("codex");
        return command is null ? "unavailable" : await RunnerEnvironment.GetExternalCommandVersionAsync(command, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    private static string? GetSandboxName(string platform) => platform switch
    {
        "linux" => "bwrap",
        "macos" => "sandbox-exec",
        _ => null,
    };

    internal sealed record SkillConfigProbe(bool Available, string Detail, JsonObject Evidence, List<string> Failures);

    private static async Task<SkillConfigProbe> InvokeNativeSkillConfigProbeAsync(ResolvedExternalCommand command, Inputs inputs, IReadOnlyDictionary<string, string>? environment,
        string transport, CancellationToken cancellationToken, int timeoutSeconds = 30)
    {
        var environmentToUse = environment ?? RunnerEnvironment.CreateRunnerEnvironment(inputs.Run);
        var discovery = await InvokeNativeSkillDiscoveryProbeAsync(command, inputs, environmentToUse, timeoutSeconds, cancellationToken).ConfigureAwait(false);
        if (!discovery.Available)
        {
            return new SkillConfigProbe(false, $"Codex app-server native-skill discovery probe failed: {discovery.Detail}",
                new JsonObject { ["failures"] = new JsonArray("native_skill_discovery_probe_failed") }, ["native_skill_discovery_probe_failed"]);
        }

        var ambient = discovery.AmbientSkills;
        var selectors = CreateNativeSkillSuppressionSelectors(ambient);
        var verification = await InvokeSkillsListProbeAsync(command, inputs, environmentToUse, ambient, includeNativeSkillSuppression: true, "verification", timeoutSeconds, cancellationToken).ConfigureAwait(false);
        if (!verification.Available)
        {
            return new SkillConfigProbe(false, $"Codex app-server native-skill verification probe failed: {verification.Detail}",
                new JsonObject { ["failures"] = new JsonArray("native_skill_verification_probe_failed") }, ["native_skill_verification_probe_failed"]);
        }

        var observation = CreateNativeSkillIsolationObservation(inputs.Run.CandidateSkillName, transport, inputs.Run.RunRoot, discovery.Probe.SkillsListRequest, discovery.Probe.SkillsListResponse,
            discovery.Probe.Context, verification.SkillsListRequest, verification.SkillsListResponse, verification.Context, selectors);
        return new SkillConfigProbe(
            observation.Verified,
            observation.Verified
                ? $"Installed Codex accepted session-level native skill controls; skills/list(forceReload=true) discovered {ambient.Count} ambient entries and verified them absent or disabled."
                : $"Installed Codex native skill config probe failed: {string.Join(", ", observation.Failures)}.",
            observation.Evidence,
            observation.Failures);
    }

    private static async Task<(bool Available, string Detail, string PromptInput)> InvokePromptInputNativeSkillProbeAsync(ResolvedExternalCommand command, Inputs inputs,
        IReadOnlyDictionary<string, string>? environment, IReadOnlyList<JsonObject> ambientSkillEntries, CancellationToken cancellationToken, int timeoutSeconds = 30)
    {
        var arguments = new List<string> { "debug", "prompt-input" };
        AddSessionConfigArguments(arguments, inputs.Run.CandidateSkillName, ambientSkillEntries);
        arguments.Add("model-free native skill suppression probe");
        var process = await InvokeCliAsync(command, arguments, inputs, environment, timeoutSeconds: timeoutSeconds, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (process.TimedOut || process.ExitCode != 0)
        {
            return (false, $"Codex debug prompt-input native-skill probe failed with exit status {process.ExitCode}: {process.Stdout} {process.Stderr}.", string.Empty);
        }

        var suppressed = PromptInputSuppressesNativeSkills(process.Stdout, ambientSkillEntries);
        return (suppressed,
            suppressed
                ? "Codex debug prompt-input showed no model-visible native skill catalog or discovered ambient skill instructions with the session controls applied."
                : "Codex debug prompt-input still exposed native skill catalog or discovered ambient skill instructions.",
            process.Stdout);
    }

    internal static List<string> CreateCliArguments(Inputs inputs, string lastResponsePath, IReadOnlyList<JsonObject>? ambientSkillEntries = null, string? visiblePlatform = null)
    {
        var platform = visiblePlatform ?? RunnerEnvironment.GetPlatformName();
        var linux = platform == "linux";
        var run = inputs.Run;
        var arguments = new List<string>
        {
            "--ask-for-approval", "never", "exec", "--strict-config", "--ephemeral", "--ignore-user-config", "--ignore-rules", "--skip-git-repo-check", "--json", "--color", "never",
            "--cd", RunnerEnvironment.GetSandboxVisiblePath(run.WorkingDirectoryPath, run.RunRoot, linux), "--model", inputs.Profile.Model, "--sandbox", "danger-full-access",
            "--config", "shell_environment_policy.inherit=none",
        };
        AddSessionConfigArguments(arguments, run.CandidateSkillName, ambientSkillEntries, switchName: "--config");
        AddShellEnvironmentArguments(arguments, run, switchName: "--config", linuxSandbox: linux);
        arguments.Add("--output-last-message");
        arguments.Add(RunnerEnvironment.GetSandboxVisiblePath(lastResponsePath, run.RunRoot, linux));
        if (!string.IsNullOrWhiteSpace(inputs.Profile.ReasoningEffort))
        {
            arguments.Add("-c");
            arguments.Add($"model_reasoning_effort={inputs.Profile.ReasoningEffort}");
        }

        arguments.Add("-");
        return arguments;
    }

    private static string ToToolSignalText(JsonNode? value) => value switch
    {
        null => string.Empty,
        JsonValue v when v.TryGetValue<string>(out var s) => s,
        _ => value.ToJsonString(EvalPaths.CompactJson),
    };

    internal static bool IsPolicyBlockedToolSignal(JsonNode item)
    {
        var status = J.Str(item["status"]).ToLowerInvariant();
        var error = item["error"];
        var errorCode = J.Str(error?["code"]).ToLowerInvariant();
        var signalText = string.Join("\n", new[] { ToToolSignalText(item["aggregated_output"]), ToToolSignalText(item["output"]), ToToolSignalText(error?["message"]), ToToolSignalText(item["reason"]) }
            .Where(s => !string.IsNullOrWhiteSpace(s)));
        if (status is "blocked" or "denied" or "rejected" or "policy_blocked" or "policyblocked") return true;
        if (PolicyErrorCodePattern().IsMatch(errorCode)) return true;
        return BlockedByPolicyPattern().IsMatch(signalText);
    }

    internal static JsonObject? GetBehavioralCapabilityFailure(JsonNode item)
    {
        var itemType = J.Str(item["type"]);
        if (itemType is not ("command_execution" or "file_change" or "mcp_tool_call")) return null;
        if (!IsPolicyBlockedToolSignal(item)) return null;
        return new JsonObject
        {
            ["code"] = "workspace_operation_blocked_by_policy",
            ["signal"] = "structured_tool_result",
            ["item_type"] = itemType,
            ["item_id"] = item["id"]?.DeepClone(),
            ["status"] = item["status"]?.DeepClone(),
            ["exit_code"] = item["exit_code"]?.DeepClone(),
            ["command"] = item["command"]?.DeepClone(),
        };
    }

    /// <summary>
    /// Detects Codex runtime/tool-router policy-rejection signals on stderr: the app-server turn can complete while the
    /// runtime rejects every execution below the protocol layer, producing no structured commandExecution items. A
    /// line needs codex_core provenance, an execution-failure pattern and a policy indicator.
    /// </summary>
    internal static List<JsonObject> GetStderrPolicyRejections(string? stderrText)
    {
        var result = new List<JsonObject>();
        if (string.IsNullOrWhiteSpace(stderrText)) return result;
        foreach (var line in stderrText.Split('\n').Select(l => l.TrimEnd('\r')))
        {
            if (string.IsNullOrWhiteSpace(line) || !line.Contains("codex_core", StringComparison.OrdinalIgnoreCase)) continue;
            if (!ExecFailurePattern().IsMatch(line) && !line.Contains("CreateProcess", StringComparison.OrdinalIgnoreCase)) continue;
            if (!PolicyIndicatorPattern().IsMatch(line)) continue;
            result.Add(new JsonObject { ["code"] = "workspace_operation_blocked_by_policy", ["signal"] = "runtime_stderr", ["source"] = "codex_core_tools_router" });
        }

        return result;
    }

    internal static JsonObject GetCapabilityMap(Inputs inputs, bool hardFilesystemConfinement = false, bool nativeWorkerAvailable = true, string authKind = "")
    {
        var capabilities = (JsonObject)CreateDescriptor()["capabilities"]!.DeepClone();
        capabilities["filesystem_confinement"] = hardFilesystemConfinement ? "supported" : "unsupported";
        capabilities["candidate_skill_exposure"] = inputs.Run.CandidateSkillExposed ? "supported" : "excluded";
        foreach (var name in new[] { "native_worker_delegation", "delegated_worker_full_capability", "delegated_worker_model_lock", "delegated_worker_working_directory", "delegated_worker_result_capture", "delegated_worker_capacity_signal" })
        {
            // The app-server probe proves that the native surface is available; only the child terminal evidence can
            // prove the selected controls.
            capabilities[name] = nativeWorkerAvailable ? "conditional" : "unsupported";
        }

        string multiTurnCapability;
        if (inputs.Run.Interaction is null)
        {
            multiTurnCapability = "conditional";
        }
        else if (authKind != "subscription_file" || !nativeWorkerAvailable)
        {
            multiTurnCapability = "unsupported";
        }
        else
        {
            multiTurnCapability = "supported";
        }

        capabilities["scripted_multi_turn_same_session"] = multiTurnCapability;
        return capabilities;
    }

    private static Dictionary<string, string> CreateCodexEnvironment(Inputs inputs)
    {
        var codexHome = System.IO.Path.Combine(inputs.Run.HomeDirectoryPath, ".codex");
        Directory.CreateDirectory(codexHome);
        return RunnerEnvironment.CreateRunnerEnvironment(inputs.Run, RunnerEnvironment.GetProviderAuthenticationVariables("openai"), new Dictionary<string, string> { ["CODEX_HOME"] = codexHome });
    }

    private static List<string> GetLinuxSandboxArguments(Inputs inputs, ResolvedExternalCommand command, IReadOnlyDictionary<string, string> environment)
    {
        var inside = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["HOME"] = "/run/home",
            ["USERPROFILE"] = "/run/home",
            ["XDG_CONFIG_HOME"] = "/run/home/.config",
            ["XDG_DATA_HOME"] = "/run/home/.local/share",
            ["XDG_CACHE_HOME"] = "/run/home/.cache",
            ["TEMP"] = "/run/home/tmp",
            ["TMP"] = "/run/home/tmp",
            ["CODEX_HOME"] = "/run/home/.codex",
            ["PATH"] = "/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin",
            ["CI"] = "1",
            ["NO_COLOR"] = "1",
        };
        foreach (var name in RunnerEnvironment.GetProviderAuthenticationVariables("openai"))
        {
            if (environment.TryGetValue(name, out var value) && !string.IsNullOrWhiteSpace(value)) inside[name] = value;
        }

        return RunnerEnvironment.GetLinuxSandboxArguments(inputs.Run, command, inside);
    }

    private static readonly string[] CommandExecProbeCommand = ["command/exec"];

    /// <summary>Runs the declared readiness probes; returns null when the run declares no prerequisites.</summary>
    private static async Task<List<JsonObject>?> InvokeReadinessAsync(Inputs inputs, ResolvedExternalCommand command, AuthSource auth, ResolvedExternalCommand? sandbox, CancellationToken cancellationToken)
    {
        if (inputs.Run.Contract["prerequisites"] is null) return null;
        if (auth.Kind == "subscription_file")
        {
            var stagedFailure = RunnerEnvironment.FindStagedReadinessFailure(inputs.Run);
            if (stagedFailure is not null) return [stagedFailure];

            // An empty CODEX_HOME keeps authentication out of the model-free App Server.
            var probe = await InvokeAppServerAsync(command, inputs, auth, null, null, null, false, EvalSchemas.ReadinessTimeoutSeconds, null, readinessOnly: true, cancellationToken).ConfigureAwait(false);
            if (probe.ProcessCleanupError is not null) throw new ProcessCleanupException(probe.ProcessCleanupError);
            if (probe.Readiness.Count > 0) return probe.Readiness;
            var observation = EvalReadiness.Observe(new System.Collections.Specialized.OrderedDictionary { { "id", "native-command-transport" }, { "command", CommandExecProbeCommand } },
                null!, string.Empty, probe.TransportFailure ?? string.Empty, string.Empty, "codex-command-exec");
            return [RunnerEnvironment.OrderedDictionaryToJsonObject(observation)];
        }

        var profilePath = sandbox is not null && OperatingSystem.IsMacOS() ? RunnerEnvironment.WriteMacosSandboxProfile(inputs.Run, command) : null;
        return RunnerEnvironment.InvokeProjectedReadiness(inputs.Run, sandbox: sandbox, sandboxCommand: command, sandboxProfile: profilePath);
    }

    private static bool AnyNotReady(IReadOnlyList<JsonObject>? readiness) => readiness is not null && readiness.Any(r => J.Str(r["status"]) != "ready");

    private sealed record PreflightResult(JsonObject Document);

    private static async Task<PreflightResult> GetPreflightAsync(Inputs inputs, bool execution, CancellationToken cancellationToken)
    {
        var checks = new List<JsonObject>();
        var reasons = new List<string>();
        var warnings = new List<string>();
        var profile = inputs.Profile;
        var run = inputs.Run;
        var command = RunnerEnvironment.ResolveExternalCommand("codex");
        var platform = RunnerEnvironment.GetPlatformName();
        var sandboxName = GetSandboxName(platform);
        var sandbox = sandboxName is null ? null : RunnerEnvironment.ResolveExternalCommand(sandboxName);
        string? version = null;
        NativeWorkerProbe? nativeWorker = null;
        SkillConfigProbe? nativeSkillConfig = null;
        var auth = GetAuthSource();

        if (profile.Runner != "codex") reasons.Add($"execution-profile.json selects '{profile.Runner}' rather than codex.");
        else checks.Add(RunnerContracts.CreatePreflightCheck("runner_selection", "passed", "The selected runner is codex."));
        if (string.IsNullOrWhiteSpace(profile.Model)) reasons.Add("Codex requires a model in execution-profile.json.");
        else checks.Add(RunnerContracts.CreatePreflightCheck("model", "passed", profile.Model));
        if (profile.ConfigurationProfile != "isolated-default") reasons.Add($"configuration_profile '{profile.ConfigurationProfile}' is unsupported by codex.");
        if (profile.ToolProfile != "default") reasons.Add($"tool_profile '{profile.ToolProfile}' is unsupported by codex.");

        if (command is null)
        {
            reasons.Add("The Codex CLI executable is not available on PATH.");
        }
        else
        {
            checks.Add(RunnerContracts.CreatePreflightCheck("harness_executable", "passed", command.Source));
            try
            {
                var runEnvironment = RunnerEnvironment.CreateRunnerEnvironment(run);
                version = await RunnerEnvironment.GetExternalCommandVersionAsync(command, run.WorkingDirectoryPath, runEnvironment, cancellationToken).ConfigureAwait(false);
                if (version == "unavailable")
                {
                    reasons.Add("The Codex CLI did not expose an exact observable version through --version.");
                    checks.Add(RunnerContracts.CreatePreflightCheck("harness_version", "unavailable", "codex --version did not return a usable version string."));
                }
                else
                {
                    checks.Add(RunnerContracts.CreatePreflightCheck("harness_version", "passed", version));
                }

                var globalHelp = await InvokeCliAsync(command, ["--help"], inputs, RunnerEnvironment.CreateRunnerEnvironment(run), timeoutSeconds: 30, cancellationToken: cancellationToken).ConfigureAwait(false);
                var help = await InvokeCliAsync(command, ["--ask-for-approval", "never", "exec", "--help"], inputs, RunnerEnvironment.CreateRunnerEnvironment(run), timeoutSeconds: 30, cancellationToken: cancellationToken).ConfigureAwait(false);
                if (globalHelp.TimedOut || globalHelp.ExitCode != 0) reasons.Add($"Codex --help failed with exit status {globalHelp.ExitCode}.");
                if (help.TimedOut || help.ExitCode != 0)
                {
                    reasons.Add($"Codex --ask-for-approval never exec --help failed with exit status {help.ExitCode}.");
                }
                else
                {
                    var helpText = string.Join("\n", globalHelp.Stdout, globalHelp.Stderr, help.Stdout, help.Stderr);
                    foreach (var flag in RequiredCliFlags.Where(flag => !helpText.Contains(flag, StringComparison.OrdinalIgnoreCase)))
                    {
                        reasons.Add($"The installed Codex CLI does not advertise required flag '{flag}'.");
                    }

                    if (!helpText.Contains("danger-full-access", StringComparison.OrdinalIgnoreCase))
                    {
                        reasons.Add("The installed Codex CLI does not advertise the required unrestricted sandbox mode 'danger-full-access'.");
                    }

                    var visiblePlatform = platform == "linux" && sandbox is not null ? "linux" : platform;
                    var constructed = CreateCliArguments(inputs, System.IO.Path.Combine(run.RunRoot, "evidence/codex-final.txt"), visiblePlatform: visiblePlatform);
                    if (constructed.Contains("--approve-for-me")) reasons.Add("The constructed Codex invocation must not combine --approve-for-me with explicit --sandbox selection.");
                    var sandboxIndex = constructed.IndexOf("--sandbox");
                    var approvalIndex = constructed.IndexOf("--ask-for-approval");
                    var execIndex = constructed.IndexOf("exec");
                    if (approvalIndex < 0 || execIndex < 0 || approvalIndex > execIndex || sandboxIndex < 0 || sandboxIndex + 1 >= constructed.Count || constructed[sandboxIndex + 1] != "danger-full-access")
                    {
                        reasons.Add("The constructed Codex invocation must set --ask-for-approval never before exec and retain --sandbox danger-full-access.");
                    }

                    foreach (var requiredConfig in GetSkillSessionConfigValues(run.CandidateSkillName))
                    {
                        if (constructed.Count(a => a == requiredConfig) != 1) reasons.Add($"The constructed Codex invocation must include session config '{requiredConfig}'.");
                    }

                    if (reasons.Count == 0)
                    {
                        checks.Add(RunnerContracts.CreatePreflightCheck("harness_contract", "passed",
                            "Codex accepts the constructed noninteractive invocation: --ask-for-approval never, exec, --strict-config, --sandbox danger-full-access, ephemeral JSON output, and session native-skill controls."));
                    }
                }

                nativeWorker = await GetNativeWorkerProbeAsync(command, inputs, cancellationToken).ConfigureAwait(false);
                if (nativeWorker.Available)
                {
                    checks.Add(RunnerContracts.CreatePreflightCheck("native_worker_delegation", "passed", nativeWorker.Detail + " This proves API readiness only; the actual child remains conditional until terminal evidence."));
                    warnings.Add("Codex app-server native-worker controls remain conditional until terminal evidence proves the actual child model, cwd, HOME/config, fresh identity, prompt, exclusions, and terminal capture.");
                }
                else
                {
                    checks.Add(RunnerContracts.CreatePreflightCheck("native_worker_delegation", "unavailable", nativeWorker.Detail));
                    reasons.Add(nativeWorker.Detail);
                }

                AuthOnlyHome? probeAuthHome = null;
                try
                {
                    IReadOnlyDictionary<string, string> probeEnvironment;
                    if (auth.Kind == "subscription_file")
                    {
                        probeAuthHome = CreateAuthOnlyHome(auth);
                        probeEnvironment = RunnerEnvironment.CreateRunnerEnvironment(run, additional: new Dictionary<string, string> { ["CODEX_HOME"] = probeAuthHome.Path });
                    }
                    else
                    {
                        probeEnvironment = auth.Kind == "environment" ? CreateCodexEnvironment(inputs) : RunnerEnvironment.CreateRunnerEnvironment(run);
                    }

                    nativeSkillConfig = await InvokeNativeSkillConfigProbeAsync(command, inputs, probeEnvironment, "preflight", cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    if (probeAuthHome is not null) TryDeleteDirectory(probeAuthHome.Path);
                }

                if (nativeSkillConfig.Available)
                {
                    checks.Add(RunnerContracts.CreatePreflightCheck("native_skill_isolation_controls", "passed", nativeSkillConfig.Detail));
                }
                else
                {
                    checks.Add(RunnerContracts.CreatePreflightCheck("native_skill_isolation_controls", "failed", nativeSkillConfig.Detail));
                    reasons.Add(nativeSkillConfig.Detail);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                reasons.Add($"Could not inspect Codex CLI capabilities: {ex.Message}");
            }
        }

        switch (auth.Kind)
        {
            case "missing":
                reasons.Add("Neither a narrow Codex provider API-key environment variable nor subscription auth.json is available.");
                break;
            case "subscription_file":
                checks.Add(RunnerContracts.CreatePreflightCheck("authentication", "passed",
                    "Codex app-server uses a fresh temporary auth-only CODEX_HOME containing only a copied auth.json; the source home and all ambient Codex configuration remain outside the worker."));
                break;
            default:
                checks.Add(RunnerContracts.CreatePreflightCheck("authentication", "passed", $"Authentication is available through the narrow {auth.Name} environment variable; the child shell policy is set to inherit=none."));
                break;
        }

        var nativeWorkerAvailable = nativeWorker?.Available == true;
        if (run.Interaction is not null)
        {
            if (auth.Kind != "subscription_file")
            {
                checks.Add(RunnerContracts.CreatePreflightCheck("scripted_multi_turn_same_session", "failed", "The Codex API-key compatibility transport is one-shot and cannot continue the same app-server thread."));
                reasons.Add("scripted_multi_turn_same_session is incompatible for the Codex API-key compatibility transport; same-session scripted turns require the native app-server thread/start + repeated turn/start surface.");
            }
            else if (!nativeWorkerAvailable)
            {
                checks.Add(RunnerContracts.CreatePreflightCheck("scripted_multi_turn_same_session", "failed", "The installed Codex app-server schema did not prove thread/start plus repeatable turn/start on one thread."));
                reasons.Add("scripted_multi_turn_same_session is incompatible: model-free Codex app-server schema probing did not prove same-thread continuation before execution.");
            }
            else
            {
                checks.Add(RunnerContracts.CreatePreflightCheck("scripted_multi_turn_same_session", "passed",
                    "Codex app-server reuses the fresh thread/start identity for every deterministic user turn and dispatches the next turn/start only after the prior turn reaches terminal state."));
            }
        }

        if (auth.Kind == "subscription_file")
        {
            checks.Add(RunnerContracts.CreatePreflightCheck("filesystem_confinement", "unavailable",
                "The subscription app-server transport uses a temporary auth-only home but is not wrapped by an external run-only sandbox. Codex receives full operational permission inside the eval boundary."));
            warnings.Add("Subscription execution uses pragmatic isolation. The adapter does not claim that an external filesystem sandbox protects the app-server transport.");
        }
        else if (sandboxName is null)
        {
            checks.Add(RunnerContracts.CreatePreflightCheck("filesystem_confinement", "not_applicable", $"Platform '{platform}' has no configured external hard-confinement mechanism; pragmatic isolation remains available."));
            warnings.Add($"Platform '{platform}' has no external hard filesystem confinement in this adapter; execution will report pragmatic isolation.");
        }
        else if (sandbox is null)
        {
            checks.Add(RunnerContracts.CreatePreflightCheck("filesystem_confinement", "unavailable", $"External '{sandboxName}' is unavailable; pragmatic isolation remains available."));
            warnings.Add($"External '{sandboxName}' was unavailable; execution will report pragmatic isolation.");
        }
        else
        {
            checks.Add(RunnerContracts.CreatePreflightCheck("filesystem_confinement", "passed",
                $"External {sandboxName} confines Codex to the staged run and required system runtime paths; Codex sandbox=danger-full-access remains enabled inside it."));
        }

        checks.Add(RunnerContracts.CreatePreflightCheck("fresh_session", "passed", "The selected transport starts an ephemeral thread and never supplies a resume, continue, or existing session identifier."));
        if (auth.Kind == "subscription_file")
        {
            checks.Add(RunnerContracts.CreatePreflightCheck("ambient_configuration", "passed",
                "The app-server parent receives a filtered environment plus a temporary auth-only CODEX_HOME. Child shell inheritance is disabled with shell_environment_policy.inherit=none. Native skill isolation is proven separately through skills/list discovery, ambient path suppression, behavioral skills/list verification, and runtime access evidence."));
            checks.Add(RunnerContracts.CreatePreflightCheck("run_paths", "passed", $"thread/start and turn/start set cwd to {run.WorkingDirectoryPath}; HOME and USERPROFILE remain staged under {run.HomeDirectoryPath}."));
            checks.Add(RunnerContracts.CreatePreflightCheck("credential_boundary", "passed",
                "Only auth.json is copied into a temporary auth-only CODEX_HOME and it is removed in finally; config.toml, skills, agents, sessions, memories, plugins, MCP configuration, and AGENTS.md are not copied. This does not claim hard filesystem confinement where none is available."));
        }
        else
        {
            checks.Add(RunnerContracts.CreatePreflightCheck("ambient_configuration", "passed",
                "The compatibility transport uses an isolated CODEX_HOME plus --ignore-user-config and --ignore-rules; unrelated inherited environment variables are removed."));
            checks.Add(RunnerContracts.CreatePreflightCheck("run_paths", "passed", $"--cd {run.WorkingDirectoryPath}; CODEX_HOME under {run.HomeDirectoryPath}"));
            checks.Add(RunnerContracts.CreatePreflightCheck("credential_boundary", "passed", "Only the selected provider API-key variable is passed to Codex; auth files are not copied into the worker HOME."));
        }

        var hardConfinement = auth.Kind == "environment" && sandbox is not null && platform is "linux" or "macos";
        var capabilities = GetCapabilityMap(inputs, hardConfinement, nativeWorkerAvailable, auth.Kind);
        var descriptor = CreateDescriptor();
        descriptor["harness"] = new JsonObject { ["name"] = "OpenAI Codex CLI", ["version"] = version ?? "unavailable" };
        var mechanisms = new List<string>();
        if (auth.Kind == "subscription_file")
        {
            mechanisms.AddRange(SubscriptionPreflightMechanisms);
            mechanisms.Add(run.Interaction is not null ? "same-thread repeated turn/start for scripted interaction" : "no session continuation");
        }
        else
        {
            mechanisms.AddRange(CliPreflightMechanisms);
        }

        mechanisms.Add(hardConfinement ? $"external {sandboxName} filesystem sandbox" : "pragmatic process/environment isolation without hard filesystem confinement");

        var stagedFailure = RunnerEnvironment.FindStagedReadinessFailure(run, verifyFixture: true);
        List<JsonObject> readiness = stagedFailure is null ? [] : [stagedFailure];
        if (readiness.Count == 0 && reasons.Count == 0 && !execution && run.Contract["prerequisites"] is not null)
        {
            var projection = CreateExecutionProjection(inputs);
            var cleanupError = false;
            try
            {
                readiness = await InvokeReadinessAsync(new Inputs(projection.Run, profile), command!, auth, hardConfinement ? sandbox : null, cancellationToken).ConfigureAwait(false) ?? [];
            }
            catch (ProcessCleanupException)
            {
                cleanupError = true;
                throw;
            }
            finally
            {
                if (!cleanupError)
                {
                    var cleanupWarning = RemoveExecutionProjection(projection);
                    if (cleanupWarning is not null) warnings.Add(cleanupWarning);
                }
                else
                {
                    await Console.Error.WriteLineAsync($"Retained projection '{projection.Root}' because process exit was not observed.").ConfigureAwait(false);
                }
            }
        }

        RunnerEnvironment.AddReadinessFailureReasons(readiness, reasons);
        var document = RunnerContracts.CreatePreflightDocument(descriptor, profile, run, reasons.Count == 0, checks, mechanisms, capabilities, warnings, reasons);
        if (readiness.Count > 0) document["readiness"] = RunnerContracts.ToNodeArray(readiness);
        if (nativeWorker is { Available: true })
        {
            document["protocol_observations"] = new JsonObject
            {
                ["schema_directory"] = nativeWorker.SchemaDirectory ?? string.Empty,
                ["schema_source"] = nativeWorker.SchemaSource ?? string.Empty,
                ["schema_source_kind"] = nativeWorker.SchemaSourceKind ?? string.Empty,
                ["sandbox_modes"] = RunnerContracts.ToStringArray(nativeWorker.SandboxModes ?? []),
                ["allow_provider_model_fallback"] = nativeWorker.SupportsProviderModelFallback,
                ["thread_read_schema_available"] = nativeWorker.ThreadReadSchemaAvailable,
            };
        }

        if (nativeSkillConfig is not null) document["native_skill_isolation"] = nativeSkillConfig.Evidence.DeepClone();
        return new PreflightResult(document);
    }

    private static JsonObject WriteCapture(ResolvedRunContract run, string relativePath, string text)
    {
        var path = System.IO.Path.Combine(run.RunRoot, relativePath);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text, Utf8NoBom);
        return RunnerContracts.CreateArtifactReference(run, relativePath, "run", RunnerContracts.GetMediaType(relativePath));
    }

    private static AppServerResult CreateBlockedProcessObservation(DateTime startedUtc, string failureMessage)
    {
        var finished = DateTime.UtcNow;
        return new AppServerResult
        {
            Stdout = new JsonObject { ["type"] = "error", ["message"] = failureMessage }.ToJsonString(EvalPaths.CompactJson),
            ExitCode = 1,
            StartedUtc = startedUtc,
            FinishedUtc = finished,
            DurationSeconds = Math.Round((finished - startedUtc).TotalSeconds, 3),
            TransportFailure = failureMessage,
        };
    }

    private static AppServerResult FromCliProcess(RunnerProcessResult process) => new()
    {
        Stdout = process.Stdout,
        Stderr = process.Stderr,
        ExitCode = process.ExitCode,
        TimedOut = process.TimedOut,
        StartedUtc = process.StartedUtc,
        FinishedUtc = process.FinishedUtc,
        DurationSeconds = process.DurationSeconds,
    };

    private sealed class ProjectedTransport
    {
        public AppServerResult? Process { get; set; }
        public List<JsonObject>? Readiness { get; set; }
        public string? ProjectedFinalResponse { get; set; }
        public JsonObject ExecutionPaths { get; set; } = [];
        public JsonObject? AgenticCli { get; set; }
        public bool PhysicalProjectionProven { get; set; }
        public JsonObject? NativeSkillIsolation { get; set; }
        public JsonObject ProjectionCleanup { get; } = new() { ["status"] = "pending", ["diagnostic"] = null };
        public List<JsonObject> CaptureArtifacts { get; } = [];
    }

    private static async Task<JsonObject?> ProbeCliNativeSkillIsolationAsync(ResolvedExternalCommand command, Inputs executionInputs, IReadOnlyDictionary<string, string>? environment,
        CancellationToken cancellationToken)
    {
        var evidence = (await InvokeNativeSkillConfigProbeAsync(command, executionInputs, environment, "cli-compatibility", cancellationToken).ConfigureAwait(false)).Evidence;
        var ambient = J.Items(evidence["ambient_skills_discovered"]).OfType<JsonObject>().ToList();
        var promptProbe = await InvokePromptInputNativeSkillProbeAsync(command, executionInputs, environment, ambient, cancellationToken).ConfigureAwait(false);
        evidence["prompt_input_verification_method"] = "debug prompt-input";
        evidence["prompt_input_catalog_suppressed"] = promptProbe.Available;
        if (!promptProbe.Available) AddNativeSkillIsolationFailure(evidence, "native_skill_catalog_prompt_input_unverified");
        return evidence;
    }

    private static async Task<ProjectedTransport> InvokeProjectedTransportAsync(ResolvedExternalCommand command, Inputs inputs, AuthSource auth, string platform, ResolvedExternalCommand? sandbox,
        bool hardFilesystem, string visiblePlatform, bool supportsProviderModelFallback, CancellationToken cancellationToken)
    {
        var projection = CreateExecutionProjection(inputs);
        var executionInputs = new Inputs(projection.Run, inputs.Profile);
        var transport = new ProjectedTransport();
        var evidenceSynced = false;
        var readinessBlocked = false;
        if (Environment.GetEnvironmentVariable("AGENTIC_RUNNER_PROGRESS") == "1") await Console.Error.WriteLineAsync($"Codex execution projection: '{projection.Root}'.").ConfigureAwait(false);
        try
        {
            var readiness = await InvokeReadinessAsync(executionInputs, command, auth, hardFilesystem ? sandbox : null, cancellationToken).ConfigureAwait(false);
            transport.Readiness = readiness;
            if (AnyNotReady(readiness))
            {
                readinessBlocked = true;
                return transport;
            }

            var physicalLastResponsePath = System.IO.Path.Combine(projection.Root, LastResponsePath.Replace('/', System.IO.Path.DirectorySeparatorChar));
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(physicalLastResponsePath)!);
            IReadOnlyDictionary<string, string>? environment = auth.Kind == "environment" ? CreateCodexEnvironment(executionInputs) : null;
            AppServerResult process;
            if (auth.Kind == "subscription_file")
            {
                AuthOnlyHome? authHome = CreateAuthOnlyHome(auth);
                try
                {
                    environment = RunnerEnvironment.CreateRunnerEnvironment(executionInputs.Run, additional: new Dictionary<string, string> { ["CODEX_HOME"] = authHome.Path });
                    var discovery = await InvokeNativeSkillDiscoveryProbeAsync(command, executionInputs, environment, 30, cancellationToken).ConfigureAwait(false);
                    if (!discovery.Available)
                    {
                        transport.NativeSkillIsolation = new JsonObject
                        {
                            ["candidate_skill_name"] = executionInputs.Run.CandidateSkillName,
                            ["transport"] = "app-server",
                            ["discovery_context"] = discovery.Probe.Context.DeepClone(),
                            ["failures"] = new JsonArray("native_skill_discovery_probe_failed"),
                        };
                        process = CreateBlockedProcessObservation(DateTime.UtcNow, "Codex app-server native skill discovery was not proven before model execution.");
                    }
                    else
                    {
                        var owned = authHome;
                        authHome = null;
                        process = await InvokeAppServerAsync(command, executionInputs, auth, discovery, owned, environment, supportsProviderModelFallback, inputs.Profile.TimeoutSeconds,
                            RunnerProgress.GetModelProgressContext("codex", "codex-app-server"), readinessOnly: false, cancellationToken).ConfigureAwait(false);
                        transport.NativeSkillIsolation = process.NativeSkillIsolation?.Evidence;
                    }
                }
                finally
                {
                    if (authHome is not null) TryDeleteDirectory(authHome.Path);
                }
            }
            else
            {
                transport.NativeSkillIsolation = await ProbeCliNativeSkillIsolationAsync(command, executionInputs, environment, cancellationToken).ConfigureAwait(false);
                var ambient = J.Items(transport.NativeSkillIsolation?["ambient_skills_discovered"]).OfType<JsonObject>().ToList();
                if (transport.NativeSkillIsolation is null || J.Items(transport.NativeSkillIsolation["failures"]).Count > 0)
                {
                    process = CreateBlockedProcessObservation(DateTime.UtcNow, "Codex CLI native skill suppression was not proven before model execution.");
                }
                else
                {
                    var arguments = CreateCliArguments(executionInputs, physicalLastResponsePath, ambient, visiblePlatform);
                    if (platform == "linux" && hardFilesystem)
                    {
                        var sandboxArguments = GetLinuxSandboxArguments(executionInputs, command, environment!);
                        process = FromCliProcess(await RunnerEnvironment.InvokeProcessAsync(sandbox!.FileName, [.. sandboxArguments, .. arguments], executionInputs.Run.WorkingDirectoryPath, environment,
                            inputs.Run.PromptBytes, inputs.Profile.TimeoutSeconds, progressContext: RunnerProgress.GetModelProgressContext("codex", "codex-cli"), cancellationToken: cancellationToken).ConfigureAwait(false));
                    }
                    else if (platform == "macos" && hardFilesystem)
                    {
                        var sandboxProfile = RunnerEnvironment.WriteMacosSandboxProfile(executionInputs.Run, command);
                        process = FromCliProcess(await RunnerEnvironment.InvokeProcessAsync(sandbox!.FileName, ["-f", sandboxProfile, "--", command.FileName, .. command.Prefix, .. arguments],
                            executionInputs.Run.WorkingDirectoryPath, environment, inputs.Run.PromptBytes, inputs.Profile.TimeoutSeconds,
                            progressContext: RunnerProgress.GetModelProgressContext("codex", "codex-cli"), cancellationToken: cancellationToken).ConfigureAwait(false));
                    }
                    else
                    {
                        process = FromCliProcess(await InvokeCliAsync(command, arguments, executionInputs, environment, inputs.Run.PromptBytes, inputs.Profile.TimeoutSeconds, cancellationToken).ConfigureAwait(false));
                    }
                }
            }

            if (File.Exists(physicalLastResponsePath))
            {
                transport.ProjectedFinalResponse = await File.ReadAllTextAsync(physicalLastResponsePath, Utf8NoBom, cancellationToken).ConfigureAwait(false);
                var logicalLastResponsePath = System.IO.Path.Combine(inputs.Run.RunRoot, LastResponsePath.Replace('/', System.IO.Path.DirectorySeparatorChar));
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(logicalLastResponsePath)!);
                await File.WriteAllTextAsync(logicalLastResponsePath, transport.ProjectedFinalResponse, Utf8NoBom, cancellationToken).ConfigureAwait(false);
            }

            transport.CaptureArtifacts.Add(WriteCapture(inputs.Run, "evidence/codex-events.jsonl", process.Stdout));
            transport.CaptureArtifacts.Add(WriteCapture(inputs.Run, "evidence/codex-stderr.txt", process.Stderr));
            if (auth.Kind == "subscription_file") transport.CaptureArtifacts.Add(WriteCapture(inputs.Run, "evidence/codex-app-server-events.jsonl", process.RawStdout));
            if (process.ProcessCleanupError is not null) throw new InvalidOperationException(process.ProcessCleanupError);
            if (!RunnerContracts.IsGraderRun(inputs.Run)) SyncProjectedRepository(projection);
            evidenceSynced = true;
            transport.Process = process;
            transport.AgenticCli = AgenticCliEvidence.Observe(projection.PhysicalHomeDirectory, null);
            transport.ExecutionPaths = new JsonObject
            {
                ["projection"] = "physical_temp_outside_logical_package",
                ["logical_run_root"] = inputs.Run.RunRoot,
                ["logical_working_directory"] = inputs.Run.WorkingDirectoryPath,
                ["logical_home_directory"] = inputs.Run.HomeDirectoryPath,
                ["physical_run_root"] = projection.Root,
                ["physical_working_directory"] = projection.PhysicalWorkingDirectory,
                ["physical_home_directory"] = projection.PhysicalHomeDirectory,
                ["physical_skill_directory"] = projection.PhysicalSkillDirectory ?? string.Empty,
            };
            transport.PhysicalProjectionProven = true;
            return transport;
        }
        finally
        {
            if (evidenceSynced || readinessBlocked)
            {
                var diagnostic = RemoveExecutionProjection(projection);
                transport.ProjectionCleanup["diagnostic"] = diagnostic;
                transport.ProjectionCleanup["status"] = diagnostic is null ? "removed" : "retained";
            }
            else
            {
                transport.ProjectionCleanup["status"] = "retained";
                transport.ProjectionCleanup["diagnostic"] = $"Retained Codex projection '{projection.Root}'. Inspect the runner error and recover evidence before removing it.";
            }

            if (J.Str(transport.ProjectionCleanup["diagnostic"]) is { Length: > 0 } message) await Console.Error.WriteLineAsync(message).ConfigureAwait(false);
        }
    }

    /// <summary>The owned app-server outlived its cleanup grace, so its projection must be retained for inspection.</summary>
    private sealed class ProcessCleanupException(string message) : InvalidOperationException(message);

    [GeneratedRegex("^(blocked[_-]?by[_-]?policy|policy[_-]?blocked|sandbox[_-]?blocked|read[_-]?only|readonly)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PolicyErrorCodePattern();

    [GeneratedRegex(@"(?im)\bblocked by policy\b", RegexOptions.CultureInvariant)]
    private static partial Regex BlockedByPolicyPattern();

    [GeneratedRegex("exec_command.{0,80}fail", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ExecFailurePattern();

    [GeneratedRegex(@"Rejected\s*\(|\bblocked\s+by\s+policy\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PolicyIndicatorPattern();
}
