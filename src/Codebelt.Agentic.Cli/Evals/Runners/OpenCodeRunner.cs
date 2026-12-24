using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Agentic.Evals;

/// <summary>
/// OpenCode Eval Runner. This is the only place where OpenCode CLI flags, project and global configuration handling,
/// sandbox process setup, and JSON event parsing are defined. Behavioral execution is runner-owned: one fresh foreground
/// <c>opencode run --format json</c> process per arm, with scripted turns continued only through an explicit,
/// help-proven <c>--session &lt;id&gt;</c>.
/// </summary>
internal sealed partial class OpenCodeEvalRunner : NativeEvalRunner
{
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(2);
    private static readonly string[] ForbiddenCliFlags = ["--pure", "--continue", "--session"];
    private const string Mechanism = "Runner-owned OpenCode CLI session (opencode run --format json): the runner starts one fresh foreground process, captures its exact non-empty session identity from structured JSON events, and uses only installed-help-proven explicit --session <session-id> continuation for scripted turns";
    private const string HarnessName = "OpenCode CLI";
    private const string ProgressPhase = "opencode-cli";

    public override string Name => "opencode";

    public override async Task<JsonObject> DescribeAsync(CancellationToken cancellationToken)
    {
        var descriptor = CreateDescriptor();
        RunnerContracts.AssertRunnerDescriptor(descriptor);
        var command = ResolveCommand();
        var version = command is null ? "unavailable" : await RunnerEnvironment.GetExternalCommandVersionAsync(command, cancellationToken: cancellationToken).ConfigureAwait(false);
        descriptor["harness"] = new JsonObject { ["name"] = HarnessName, ["version"] = version };
        return descriptor;
    }

    public override async Task<JsonObject> PreflightAsync(RunnerInvocation invocation, CancellationToken cancellationToken)
    {
        RunnerContracts.AssertRunnerDescriptor(CreateDescriptor());
        var inputs = ResolveInputs(invocation);
        var preflight = await GetPreflightAsync(inputs, cancellationToken).ConfigureAwait(false);
        try
        {
            SavePreflightObservation(inputs, preflight);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            // The cache only saves a repeated model-free probe; execute re-runs preflight when it is absent.
        }

        return preflight;
    }

    protected override async Task<JsonObject> ExecuteArmAsync(RunnerInvocation invocation, CancellationToken cancellationToken)
    {
        RunnerContracts.AssertRunnerDescriptor(CreateDescriptor());
        var inputs = ResolveInputs(invocation);
        RunnerContracts.AssertPhaseOneEvidenceWritable(inputs.Run);
        var result = await ExecuteAsync(inputs, cancellationToken).ConfigureAwait(false);
        RunnerContracts.AssertExecutionResult(result);
        return result;
    }

    internal static JsonObject CreateDescriptor() => new()
    {
        ["schema"] = EvalSchemas.Descriptor,
        ["protocol_version"] = EvalSchemas.Protocol,
        ["name"] = "opencode",
        ["version"] = "0.9.1",
        ["platforms"] = new JsonArray("windows", "linux", "macos"),
        ["harness"] = new JsonObject { ["name"] = HarnessName, ["version"] = "unavailable" },
        ["capabilities"] = new JsonObject
        {
            ["single_turn"] = "supported",
            ["scripted_multi_turn_same_session"] = "conditional",
            ["fresh_context"] = "supported",
            ["isolated_home_config"] = "supported",
            ["isolated_working_directory"] = "supported",
            ["filesystem_confinement"] = "conditional",
            ["ambient_candidate_skill_exclusion"] = "supported",
            ["candidate_skill_exposure"] = "supported",
            ["prompt_fidelity"] = "supported",
            ["model_configuration_lock"] = "supported",
            ["response_capture"] = "supported",
            ["transcript_event_capture"] = "supported",
            ["token_telemetry"] = "conditional",
            ["cache_token_telemetry"] = "conditional",
            ["tool_call_telemetry"] = "supported",
            ["command_evidence"] = "conditional",
            ["file_evidence"] = "conditional",
            ["cost_telemetry"] = "conditional",
            ["credential_child_filtering"] = "conditional",
            ["native_skill_activation_evidence"] = "unsupported",
            // The behavioral transport is the runner-owned direct session, not OpenCode's native Task/General subagent.
            // These controls stay conditional because terminal evidence proves the concrete session, model, prompt, cwd
            // and isolated home/config.
            ["native_worker_delegation"] = "conditional",
            ["delegated_worker_full_capability"] = "conditional",
            ["delegated_worker_model_lock"] = "conditional",
            ["delegated_worker_working_directory"] = "conditional",
            ["delegated_worker_result_capture"] = "conditional",
            ["delegated_worker_capacity_signal"] = "conditional",
        },
        ["delegation"] = new JsonObject
        {
            ["dispatch_owner"] = "runner",
            ["mode"] = "native_worker",
            ["mechanism"] = Mechanism,
            ["worker_role"] = "primary-session",
            ["full_capability"] = "conditional",
            ["model_lock"] = "conditional",
            ["working_directory"] = "conditional",
            ["result_capture"] = "conditional",
            ["capacity"] = "harness_authoritative",
            ["nested_model_execution"] = false,
        },
        ["supported_telemetry"] = new JsonArray("transcript_event_capture", "token_telemetry", "cache_token_telemetry", "tool_call_telemetry", "command_evidence", "file_evidence", "cost_telemetry"),
        ["configuration_profiles"] = new JsonArray("isolated-default"),
        ["tool_profiles"] = new JsonArray("default"),
    };

    internal sealed record Inputs(ResolvedRunContract Run, ResolvedExecutionProfile Profile);

    private static Inputs ResolveInputs(RunnerInvocation invocation)
    {
        if (string.IsNullOrWhiteSpace(invocation.RunPath) || string.IsNullOrWhiteSpace(invocation.ProfilePath))
        {
            throw new InvalidOperationException("preflight and execute require --run and --profile.");
        }

        var inputs = new Inputs(RunnerContracts.ResolveRunContract(invocation.RunPath, deferStagedDependencyValidation: true), RunnerContracts.ResolveExecutionProfile(invocation.ProfilePath));
        var provider = GetModelProvider(inputs.Profile.Model);
        if (!string.IsNullOrWhiteSpace(provider)) RunnerEnvironment.ImportPersistedAuthenticationVariables(RunnerEnvironment.GetProviderAuthenticationVariables(provider));
        return inputs;
    }

    /// <summary>
    /// Resolves <c>opencode</c> on PATH. npm's PowerShell shim pipes text to the executable and re-encodes stdin, so the
    /// official v2 shim is resolved to its native target and prompt bytes reach OpenCode intact.
    /// </summary>
    internal static ResolvedExternalCommand? ResolveCommand()
    {
        var command = RunnerEnvironment.ResolveExternalCommand("opencode");
        if (command is null || !OperatingSystem.IsWindows()) return command;
        if (Path.GetExtension(command.Source).ToLowerInvariant() is not (".ps1" or ".cmd")) return command;
        var native = Path.Combine(Path.GetDirectoryName(command.Source)!, "node_modules", "@opencode", "cli", "bin", "opencode.exe");
        try
        {
            if (File.Exists(native) && V2ShimPattern().IsMatch(File.ReadAllText(command.Source)))
            {
                return new ResolvedExternalCommand(native, [], native);
            }
        }
        catch (IOException)
        {
            // Fall back to the originally resolved command if the Windows shim cannot be read.
        }

        return command;
    }

    private static ResolvedExternalCommand? ResolveSandbox()
    {
        if (OperatingSystem.IsLinux()) return RunnerEnvironment.ResolveExternalCommand("bwrap");
        if (OperatingSystem.IsMacOS()) return RunnerEnvironment.ResolveExternalCommand("sandbox-exec");
        return null;
    }

    private static Task<RunnerProcessResult> InvokeCliAsync(
        ResolvedExternalCommand command, IReadOnlyList<string> arguments, ResolvedRunContract run, IReadOnlyDictionary<string, string> environment,
        byte[]? input, int timeoutSeconds, CancellationToken cancellationToken) =>
        RunnerEnvironment.InvokeProcessAsync(command.FileName, [.. command.Prefix, .. arguments], run.WorkingDirectoryPath, environment, input ?? [], timeoutSeconds,
            progressContext: RunnerProgress.GetModelProgressContext("opencode", ProgressPhase), ownWindowsProcessTree: true, utf8Output: true, cancellationToken: cancellationToken);

    internal static string? GetModelProvider(string? model)
    {
        if (string.IsNullOrWhiteSpace(model) || !model.Contains('/', StringComparison.Ordinal)) return null;
        var parts = model.Split('/', 2);
        return string.IsNullOrWhiteSpace(parts[0]) || string.IsNullOrWhiteSpace(parts[1]) ? null : parts[0];
    }

    private static string[] GetAuthenticationVariables(string? model)
    {
        var provider = GetModelProvider(model);
        return string.IsNullOrWhiteSpace(provider) ? [] : RunnerEnvironment.GetProviderAuthenticationVariables(provider);
    }

    internal static string? GetCandidateSkillName(ResolvedRunContract run)
    {
        if (!run.CandidateSkillExposed) return null;
        var skillName = Path.GetFileName(Path.GetFullPath(run.SkillDirectoryPath!).TrimEnd('\\', '/'));
        if (string.IsNullOrWhiteSpace(skillName) || !SkillNamePattern().IsMatch(skillName))
        {
            throw new InvalidOperationException($"OpenCode prepared candidate skill directory has an unsupported native skill name: '{skillName}'.");
        }

        var declared = J.Str(run.Contract["skillName"]);
        if (!string.IsNullOrWhiteSpace(declared) && declared != skillName)
        {
            throw new InvalidOperationException($"OpenCode prepared candidate skill name '{skillName}' does not match run.json skillName '{declared}'.");
        }

        return skillName;
    }

    /// <summary>The arm's <c>permission.skill</c>: deny everything, or deny everything but the candidate.</summary>
    internal static JsonNode GetSkillPermissionPolicy(ResolvedRunContract run)
    {
        if (!run.CandidateSkillExposed) return JsonValue.Create("deny");
        return new JsonObject { ["*"] = "deny", [GetCandidateSkillName(run)!] = "allow" };
    }

    /// <summary>Folds OpenCode v2 permission rules into the v1 <c>permission.skill</c> shape; the last wildcard resets.</summary>
    internal static JsonNode ConvertV2SkillRules(IEnumerable<JsonNode?> rules)
    {
        var skillRules = new JsonObject();
        foreach (var entry in rules)
        {
            var action = J.Str(entry?["action"]);
            var resource = J.Str(entry?["resource"]);
            if (action == "skill" || (action == "*" && resource == "*"))
            {
                if (resource == "*") skillRules.Clear();
                skillRules[resource] = J.Str(entry?["effect"]);
            }
        }

        return skillRules.Count == 1 && J.Str(skillRules["*"]) == "deny" ? JsonValue.Create("deny") : skillRules;
    }

    private static bool PathEqual(string? expected, string? observed)
    {
        if (string.IsNullOrWhiteSpace(expected) || string.IsNullOrWhiteSpace(observed)) return false;
        try
        {
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            return string.Equals(Path.GetFullPath(expected).TrimEnd('\\', '/'), Path.GetFullPath(observed).TrimEnd('\\', '/'), comparison);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private static bool Inside(string basePath, string candidate)
    {
        try
        {
            return EvalPaths.IsPathInside(basePath, candidate);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private static List<string> GetHostHomeCandidates()
    {
        var candidates = new List<string>();
        foreach (var name in new[] { "USERPROFILE", "HOME" })
        {
            var value = Environment.GetEnvironmentVariable(name);
            if (!string.IsNullOrWhiteSpace(value) && !candidates.Contains(value)) candidates.Add(value);
        }

        if (OperatingSystem.IsWindows())
        {
            var drive = Environment.GetEnvironmentVariable("HOMEDRIVE");
            var path = Environment.GetEnvironmentVariable("HOMEPATH");
            if (!string.IsNullOrWhiteSpace(drive) && !string.IsNullOrWhiteSpace(path) && !candidates.Contains(drive + path)) candidates.Add(drive + path);
        }

        return candidates;
    }

    internal sealed record RuntimeHome(bool Available, string? Home, string Source, RunnerProcessResult? Process, string? Reason);

    /// <summary>
    /// The home OpenCode's runtime resolves inside the isolated environment: Node's <c>os.homedir()</c>, or for a
    /// distribution without a discoverable node (and for v2) the model-free <c>opencode debug paths</c>.
    /// </summary>
    private static async Task<RuntimeHome> GetRuntimeHomeAsync(ResolvedExternalCommand command, ResolvedRunContract run, Dictionary<string, string> environment, bool v2, CancellationToken cancellationToken)
    {
        string nodeReason;
        var node = v2 ? null : RunnerEnvironment.ResolveExternalCommand("node");
        if (node is not null)
        {
            try
            {
                var probe = await RunnerEnvironment.InvokeProcessAsync(node.FileName, [.. node.Prefix, "-p", "require(\"os\").homedir()"], run.WorkingDirectoryPath, environment,
                    timeoutSeconds: 30, ownWindowsProcessTree: true, utf8Output: true, cancellationToken: cancellationToken).ConfigureAwait(false);
                var line = probe.Stdout.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0);
                if (probe.ExitCode == 0 && !probe.TimedOut && line is not null) return new RuntimeHome(true, line, "node.os.homedir", probe, null);
                nodeReason = $"node homedir probe exited with status {probe.ExitCode} or returned no usable path.";
            }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or IOException or System.ComponentModel.Win32Exception)
            {
                nodeReason = $"node homedir probe failed: {ex.Message}";
            }
        }
        else
        {
            nodeReason = "node is unavailable on PATH.";
        }

        string debugReason;
        try
        {
            var paths = await InvokeCliAsync(command, ["debug", "paths"], run, environment, null, 30, cancellationToken).ConfigureAwait(false);
            var match = (paths.Stdout + "\n" + paths.Stderr).Split('\n').Select(l => HomeLinePattern().Match(l.TrimEnd('\r'))).FirstOrDefault(m => m.Success);
            if (paths.ExitCode == 0 && !paths.TimedOut && match is not null && !string.IsNullOrWhiteSpace(match.Groups["path"].Value))
            {
                if (v2)
                {
                    foreach (var name in new[] { "data", "cache", "config", "state", "db" })
                    {
                        var nativePath = Regex.Match(paths.Stdout, $@"(?im)^\s*{name}\s*:?[ \t]+(?<path>[^\r\n]+)", RegexOptions.None, RegexTimeout);
                        if (!nativePath.Success || !Inside(run.HomeDirectoryPath, nativePath.Groups["path"].Value.Trim()))
                        {
                            throw new InvalidOperationException($"OpenCode v2 did not report an isolated '{name}' path.");
                        }
                    }
                }

                return new RuntimeHome(true, match.Groups["path"].Value.Trim(), "opencode.debug.paths", paths, null);
            }

            debugReason = $"opencode debug paths did not return a parseable home path (exit={paths.ExitCode}).";
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or IOException or System.ComponentModel.Win32Exception)
        {
            debugReason = $"opencode debug paths failed: {ex.Message}";
        }

        return new RuntimeHome(false, null, "unavailable", null, $"{nodeReason} {debugReason}");
    }

    internal sealed record HomeIsolation(
        bool Valid, string ExpectedHome, RuntimeHome Runtime, bool MatchesExpected, bool MatchesHost, IReadOnlyList<string> HostHomes,
        bool WindowsProfilePartsCoherent, bool PathValuesInsideHome, bool NodePathAbsent, JsonObject Environment, string Reason)
    {
        public JsonObject ToEvidence() => new()
        {
            ["valid"] = Valid,
            ["expected_home"] = ExpectedHome,
            ["effective_runtime_home"] = Runtime.Home ?? string.Empty,
            ["effective_runtime_home_available"] = Runtime.Available,
            ["effective_runtime_home_source"] = Runtime.Source,
            ["effective_runtime_home_matches_expected"] = MatchesExpected,
            ["effective_runtime_home_matches_real_user_profile"] = MatchesHost,
            ["host_home_candidates"] = RunnerContracts.ToStringArray(HostHomes),
            ["windows_profile_parts_coherent"] = WindowsProfilePartsCoherent,
            ["path_values_inside_home"] = PathValuesInsideHome,
            ["node_path_absent"] = NodePathAbsent,
            ["environment"] = Environment.DeepClone(),
            ["reason"] = Reason,
        };
    }

    private static readonly string[] IsolatedPathVariables =
        ["HOME", "USERPROFILE", "APPDATA", "LOCALAPPDATA", "XDG_CONFIG_HOME", "XDG_DATA_HOME", "XDG_CACHE_HOME", "OPENCODE_CONFIG_DIR", "OPENCODE_CONFIG"];

    private static HomeIsolation ObserveHomeIsolation(ResolvedRunContract run, Dictionary<string, string> environment, RuntimeHome runtime)
    {
        string Env(string name) => environment.TryGetValue(name, out var value) ? value : string.Empty;
        var expected = Path.GetFullPath(run.HomeDirectoryPath);
        var hostHomes = GetHostHomeCandidates();
        var matchesExpected = runtime.Available && PathEqual(expected, runtime.Home);
        var matchesHost = hostHomes.Any(home => PathEqual(home, runtime.Home));
        var coherent = !OperatingSystem.IsWindows()
            || (!string.IsNullOrWhiteSpace(Env("HOMEDRIVE")) && !string.IsNullOrWhiteSpace(Env("HOMEPATH")) && PathEqual(expected, Env("HOMEDRIVE") + Env("HOMEPATH")));
        var insideHome = IsolatedPathVariables.All(name => !string.IsNullOrWhiteSpace(Env(name)) && (Inside(expected, Env(name)) || PathEqual(expected, Env(name))));
        var nodePathAbsent = !environment.ContainsKey("NODE_PATH");
        var reasons = new List<string>();
        if (!runtime.Available) reasons.Add(runtime.Reason ?? string.Empty);
        if (!matchesExpected) reasons.Add($"effective runtime home '{runtime.Home}' does not match isolated home '{expected}'.");
        if (matchesHost) reasons.Add($"effective runtime home '{runtime.Home}' matches a parent user profile/home.");
        if (!coherent) reasons.Add("HOMEDRIVE/HOMEPATH do not resolve to the isolated home.");
        if (!insideHome) reasons.Add("one or more OpenCode home/config environment paths escape the isolated home.");
        if (!nodePathAbsent) reasons.Add("NODE_PATH is present in the OpenCode child environment.");
        var snapshot = new JsonObject();
        foreach (var name in new[] { "HOME", "USERPROFILE", "HOMEDRIVE", "HOMEPATH", "APPDATA", "LOCALAPPDATA", "XDG_CONFIG_HOME", "OPENCODE_CONFIG_DIR", "OPENCODE_CONFIG" })
        {
            snapshot[name] = Env(name);
        }

        snapshot["NODE_PATH_present"] = !nodePathAbsent;
        return new HomeIsolation(runtime.Available && matchesExpected && !matchesHost && coherent && insideHome && nodePathAbsent,
            expected, runtime, matchesExpected, matchesHost, hostHomes, coherent, insideHome, nodePathAbsent, snapshot, string.Join(' ', reasons));
    }

    /// <summary>The arm policy written to <c>OPENCODE_CONFIG</c>, read back and compared with the requested policy.</summary>
    internal static JsonObject ObserveSkillPolicy(ResolvedRunContract run, Dictionary<string, string> environment)
    {
        var configPath = environment.TryGetValue("OPENCODE_CONFIG", out var path) ? path : string.Empty;
        var expected = GetSkillPermissionPolicy(run);
        var observation = new JsonObject
        {
            ["available"] = false,
            ["config_path"] = configPath,
            ["configured_permission_skill"] = null,
            ["expected_permission_skill"] = expected.DeepClone(),
            ["permission_match"] = false,
            ["external_skill_scans_disabled"] = environment.TryGetValue("OPENCODE_DISABLE_EXTERNAL_SKILLS", out var external) && external == "1",
            ["claude_code_skill_scans_disabled"] = environment.TryGetValue("OPENCODE_DISABLE_CLAUDE_CODE_SKILLS", out var claude) && claude == "1",
            ["candidate_skill_exposed"] = run.CandidateSkillExposed,
            ["candidate_skill_name"] = GetCandidateSkillName(run),
            ["mechanism"] = "isolated home/config plus OpenCode external-skill disable flags and permission.skill",
            ["reason"] = null,
        };
        if (string.IsNullOrWhiteSpace(configPath) || !File.Exists(configPath))
        {
            observation["reason"] = "OpenCode policy config file is missing.";
            return observation;
        }

        try
        {
            var config = JsonNode.Parse(File.ReadAllText(configPath, EvalPaths.Utf8NoBom)) as JsonObject;
            var actual = config?["permissions"] is { } rules ? ConvertV2SkillRules(J.Items(rules)) : config?["permission"]?["skill"]?.DeepClone();
            observation["available"] = true;
            observation["configured_permission_skill"] = actual;
            var match = JsonNode.DeepEquals(actual, expected);
            observation["permission_match"] = match;
            if (!match) observation["reason"] = "OpenCode policy config permission.skill does not match the requested arm policy.";
            else if (!J.Bool(observation["external_skill_scans_disabled"], false) || !J.Bool(observation["claude_code_skill_scans_disabled"], false)) observation["reason"] = "OpenCode external skill discovery disable flags are not both enabled.";
        }
        catch (System.Text.Json.JsonException ex)
        {
            observation["reason"] = $"OpenCode policy config could not be parsed: {ex.Message}";
        }

        return observation;
    }

    private static bool PolicyProven(JsonObject policy) =>
        J.Bool(policy["permission_match"], false) && J.Bool(policy["external_skill_scans_disabled"], false) && J.Bool(policy["claude_code_skill_scans_disabled"], false);

    /// <summary>The effective <c>permission.skill</c> the installed CLI reports through the model-free <c>debug config</c>.</summary>
    internal static JsonObject ObserveDebugConfig(RunnerProcessResult result, ResolvedRunContract run, bool v2)
    {
        var expected = GetSkillPermissionPolicy(run);
        var observation = new JsonObject { ["available"] = false, ["permission_skill"] = null, ["permission_match"] = false, ["output_sha256"] = null, ["reason"] = null };
        var text = (v2 ? result.Stdout : result.Stdout + "\n" + result.Stderr).Trim();
        if (result.TimedOut || result.ExitCode != 0 || string.IsNullOrWhiteSpace(text))
        {
            observation["reason"] = $"opencode debug config failed (exit={result.ExitCode}, timed_out={(result.TimedOut ? "True" : "False")}).";
            return observation;
        }

        try
        {
            var config = JsonNode.Parse(text);
            var actual = v2
                ? ConvertV2SkillRules(J.Items(config).SelectMany(source => J.Items(source?["info"]?["permissions"])))
                : config?["permission"]?["skill"]?.DeepClone();
            observation["available"] = true;
            observation["permission_skill"] = actual;
            var match = JsonNode.DeepEquals(actual, expected);
            observation["permission_match"] = match;
            observation["output_sha256"] = EvalPaths.Sha256Hex(EvalPaths.Utf8NoBom.GetBytes(text));
            if (!match) observation["reason"] = "opencode debug config did not report the exact requested permission.skill policy.";
        }
        catch (System.Text.Json.JsonException ex)
        {
            observation["reason"] = $"opencode debug config returned non-JSON output: {ex.Message}";
        }

        return observation;
    }

    internal sealed record SkillRoots(
        bool Valid, bool CandidateSkillExposed, string? CandidateSkillPath, int CandidateSkillCount, string? CandidateSkillHash, string? PreparedSkillHash,
        IReadOnlyList<JsonObject> AmbientSkills, IReadOnlyList<JsonObject> DiscoveredSkills, IReadOnlyList<string> ScanErrors, string? Reason)
    {
        public JsonObject ToEvidence() => new()
        {
            ["valid"] = Valid,
            ["candidate_skill_exposed"] = CandidateSkillExposed,
            ["candidate_skill_path"] = CandidateSkillPath ?? string.Empty,
            ["candidate_skill_count"] = CandidateSkillCount,
            ["candidate_skill_hash"] = CandidateSkillHash ?? string.Empty,
            ["prepared_skill_hash"] = PreparedSkillHash ?? string.Empty,
            ["ambient_skill_count"] = AmbientSkills.Count,
            ["ambient_skills"] = J.Array(AmbientSkills),
            ["discovered_skills"] = J.Array(DiscoveredSkills),
            ["scan_errors"] = RunnerContracts.ToStringArray(ScanErrors),
            ["reason"] = Reason ?? string.Empty,
        };
    }

    /// <summary>
    /// Every native skill root OpenCode reads in the physical projection: a with_skill arm holds exactly the prepared
    /// candidate, unchanged, and nothing else; a without_skill arm holds none.
    /// </summary>
    private static SkillRoots ObserveSkillRoots(ResolvedRunContract run)
    {
        var repo = run.WorkingDirectoryPath;
        var home = run.HomeDirectoryPath;
        (string Kind, string Path)[] roots =
        [
            ("project", Path.Combine(repo, ".opencode", "skills")),
            ("project", Path.Combine(repo, ".opencode", "skill")),
            ("global_opencode", Path.Combine(home, ".config", "opencode", "skills")),
            ("global_opencode", Path.Combine(home, ".config", "opencode", "skill")),
            ("external_agents", Path.Combine(home, ".agents", "skills")),
            ("external_claude", Path.Combine(home, ".claude", "skills")),
        ];
        var skills = new List<JsonObject>();
        var errors = new List<string>();
        foreach (var (kind, root) in roots)
        {
            try
            {
                if (!Directory.Exists(root)) continue;
                foreach (var directory in new DirectoryInfo(root).EnumerateDirectories("*", new EnumerationOptions { AttributesToSkip = 0 }))
                {
                    if (File.Exists(Path.Combine(directory.FullName, "SKILL.md")))
                    {
                        skills.Add(new JsonObject { ["kind"] = kind, ["name"] = directory.Name, ["path"] = directory.FullName });
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                errors.Add($"{kind} skill root '{root}' could not be inspected: {ex.Message}");
            }
        }

        var candidatePath = run.CandidateSkillExposed ? run.SkillDirectoryPath : null;
        var candidates = skills.Where(s => candidatePath is not null && PathEqual(candidatePath, J.Str(s["path"]))).ToList();
        var ambient = skills.Where(s => !candidates.Any(c => PathEqual(J.Str(c["path"]), J.Str(s["path"])))).ToList();
        var candidateHash = candidates.Count == 1 ? TreeHash(J.Str(candidates[0]["path"])) : null;
        var preparedHash = run.CandidateSkillExposed ? run.SkillHash : null;
        var valid = run.CandidateSkillExposed
            ? errors.Count == 0 && candidates.Count == 1 && ambient.Count == 0 && candidateHash == preparedHash
            : errors.Count == 0 && skills.Count == 0;
        string? reason;
        if (valid)
        {
            reason = null;
        }
        else if (errors.Count > 0)
        {
            reason = string.Join(' ', errors);
        }
        else if (run.CandidateSkillExposed)
        {
            reason = "physical OpenCode skill roots do not contain exactly the prepared candidate and no ambient skills.";
        }
        else
        {
            reason = "without_skill physical OpenCode skill roots are not empty.";
        }
        return new SkillRoots(valid, run.CandidateSkillExposed, candidatePath, candidates.Count, candidateHash, preparedHash, ambient, skills, errors, reason);
    }

    /// <summary>The candidate skill hash exactly as preparation computes it: <c>evals/</c>, <c>bin</c>, <c>obj</c> and <c>__pycache__</c> excluded.</summary>
    internal static string? TreeHash(string root)
    {
        if (!Directory.Exists(root)) return null;
        var full = Path.GetFullPath(root);
        var entries = Directory.EnumerateFiles(full, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 })
            .Select(file => (File: file, Relative: Path.GetRelativePath(full, file).Replace('\\', '/')))
            .Where(e => !e.Relative.StartsWith("evals/", StringComparison.OrdinalIgnoreCase)
                && !e.Relative.Split('/').Any(segment => segment.Equals("bin", StringComparison.OrdinalIgnoreCase) || segment.Equals("obj", StringComparison.OrdinalIgnoreCase) || segment.Equals("__pycache__", StringComparison.OrdinalIgnoreCase)))
            .Select(e => $"{e.Relative}:{EvalPaths.FileSha256Hex(e.File)}")
            .OrderBy(e => e, StringComparer.OrdinalIgnoreCase);
        return EvalPaths.Sha256Hex(EvalPaths.Utf8NoBom.GetBytes(string.Join("\n", entries)));
    }

    internal sealed record Continuation(bool Available, string? Flag, string? ArgumentStyle, string? Parameter, string? HelpEvidence, string? Reason)
    {
        public static Continuation NotProbed { get; } = new(false, null, null, null, null, "OpenCode exact-session continuation was not probed because no scripted interaction is present.");

        public static Continuation FromPreflight(JsonNode? observation) => new(
            J.Bool(observation?["available"], false),
            NullIfEmpty(J.Str(observation?["flag"])),
            NullIfEmpty(J.Str(observation?["argument_style"])),
            NullIfEmpty(J.Str(observation?["parameter"])),
            null,
            NullIfEmpty(J.Str(observation?["reason"])));

        public IReadOnlyList<string> Arguments(string sessionId)
        {
            if (!Available || string.IsNullOrWhiteSpace(Flag)) throw new InvalidOperationException("OpenCode exact-session continuation was requested without a proven continuation capability.");
            return ArgumentStyle == "equals" ? [$"{Flag}={sessionId}"] : [Flag, sessionId];
        }
    }

    private static string? NullIfEmpty(string value) => string.IsNullOrEmpty(value) ? null : value;

    /// <summary>
    /// Proves explicit exact-session continuation from the installed <c>run --help</c>. OpenCode's help renderer has used
    /// <c>--session &lt;session-id&gt;</c>, <c>--session SESSION_ID</c>, <c>--session=id</c> and the compact
    /// <c>-s, --session      session id to continue</c>; an implicit last-session option never qualifies.
    /// </summary>
    internal static Continuation GetContinuationCapability(string helpText, bool v2)
    {
        var clean = AnsiPattern().Replace(helpText, string.Empty);
        var lines = clean.Split('\n').Select(l => l.TrimEnd('\r')).ToArray();
        const string flag = "--session";
        if (v2)
        {
            var entry = V2SessionEntryPattern().Match(clean);
            if (entry.Success) return new Continuation(true, flag, "separate", "session-id", entry.Value.Trim(), null);
        }

        for (var index = 0; index < lines.Length; index++)
        {
            var line = lines[index];
            var match = SessionFlagPattern().Match(line);
            if (!match.Success || !SessionOptionLinePattern().IsMatch(line)) continue;
            var remainder = line[(match.Index + match.Length)..];
            var style = "separate";
            string? parameter = null;
            var equals = EqualsValuePattern().Match(remainder);
            if (equals.Success)
            {
                style = "equals";
                parameter = equals.Groups["value"].Value;
            }
            else
            {
                var separate = SeparateValuePattern().Match(remainder);
                if (separate.Success && !ProseWordPattern().IsMatch(separate.Groups["value"].Value)) parameter = separate.Groups["value"].Value;
            }

            // Only the current option entry and its wrapped description: a neighbouring --continue entry is a different
            // option and must not prove exact-session support for --session.
            var context = new List<string>();
            if (index > 0 && !OptionTokenPattern().IsMatch(lines[index - 1])) context.Add(lines[index - 1]);
            context.Add(line);
            for (var next = index + 1; next <= Math.Min(lines.Length - 1, index + 3); next++)
            {
                if (OptionTokenPattern().IsMatch(lines[next])) break;
                context.Add(lines[next]);
            }

            var contextText = string.Join(' ', context);
            var withoutFlag = SessionFlagTextPattern().Replace(contextText, string.Empty);
            if (ImplicitContinuationPattern().IsMatch(withoutFlag) || FreshSessionPattern().IsMatch(withoutFlag)) continue;
            var continuation = ContinuationWordPattern().IsMatch(withoutFlag);
            var identity = IdentityDescriptionPattern().IsMatch(withoutFlag);
            var normalized = parameter is null ? string.Empty : ParameterBracketPattern().Replace(parameter, string.Empty);
            var parameterIdentifies = ParameterIdentityPattern().IsMatch(normalized);
            if (!parameterIdentifies && identity && SessionIdWordPattern().IsMatch(withoutFlag))
            {
                // The installed-style entry has prose rather than a separate placeholder token: `session id to continue`.
                parameter = "session-id";
                parameterIdentifies = true;
            }

            if (!(continuation && (identity || parameterIdentifies))) continue;
            return new Continuation(true, flag, style, parameter, contextText.Trim(), null);
        }

        return new Continuation(false, null, null, null, null,
            "The installed OpenCode run help did not prove --session with an explicit session id; --continue or another implicit last-session mode is not permitted.");
    }

    internal sealed record ModelSelection(string Selector, string Provider, string Id, string Variant);

    /// <summary>OpenCode v2 selects one <c>provider/model#variant</c>; a separate reasoning effort names that variant.</summary>
    internal static ModelSelection GetV2ModelSelection(ResolvedExecutionProfile profile)
    {
        var selector = profile.Model;
        var match = V2SelectorPattern().Match(selector);
        if (!match.Success) throw new InvalidOperationException("OpenCode v2 requires a provider/model selector with an optional #variant.");
        var variant = match.Groups["variant"].Value;
        var effort = profile.ReasoningEffort ?? string.Empty;
        if (effort.Length > 0 && !VariantPattern().IsMatch(effort)) throw new InvalidOperationException("OpenCode v2 reasoning_effort must name one model variant.");
        if (variant.Length > 0 && effort.Length > 0 && variant != effort) throw new InvalidOperationException("OpenCode v2 model #variant conflicts with reasoning_effort.");
        if (effort.Length > 0 && variant.Length == 0)
        {
            variant = effort;
            selector += "#" + variant;
        }

        return new ModelSelection(selector, match.Groups["provider"].Value, match.Groups["id"].Value, variant);
    }

    internal static List<string> CreateCliArguments(Inputs inputs, bool linuxVisible, bool v2)
    {
        if (v2) return ["--standalone", "run", "--format", "json", "--model", GetV2ModelSelection(inputs.Profile).Selector, "--auto", "--title", "Skill evaluation"];
        var directory = RunnerEnvironment.GetSandboxVisiblePath(inputs.Run.WorkingDirectoryPath, inputs.Run.RunRoot, linuxVisible);
        List<string> arguments = ["run", "--format", "json", "--dir", directory, "--model", inputs.Profile.Model, "--auto"];
        if (!string.IsNullOrWhiteSpace(inputs.Profile.ReasoningEffort)) arguments.AddRange(["--variant", inputs.Profile.ReasoningEffort]);
        return arguments;
    }

    /// <summary>
    /// The isolated child environment. OpenCode resolves its native global config and skills below
    /// <c>XDG_CONFIG_HOME/opencode</c>, which stays inside the physical per-run home so HOME, USERPROFILE and the Windows
    /// profile parts all name the same boundary. Both arms get identical web tool access.
    /// </summary>
    internal static Dictionary<string, string> CreateEnvironment(Inputs inputs, bool withoutAuthentication = false, bool v2 = false)
    {
        var run = inputs.Run;
        var configDirectory = Path.Combine(run.HomeDirectoryPath, ".config", "opencode");
        var appData = Path.Combine(run.HomeDirectoryPath, "appdata");
        var localAppData = Path.Combine(run.HomeDirectoryPath, "localappdata");
        Directory.CreateDirectory(appData);
        Directory.CreateDirectory(localAppData);
        Directory.CreateDirectory(configDirectory);
        var configPath = Path.Combine(configDirectory, "opencode.json");
        var config = new JsonObject { ["$schema"] = "https://opencode.ai/config.json" };
        if (v2)
        {
            // A non-interactive run cancels any prompt, so web search and fetch are allowed outright, and v2 pre-selects the
            // web search provider ('random', the value OpenCode stores when a user answers its provider form with Allow).
            var permissions = new JsonArray(new JsonObject { ["action"] = "skill", ["resource"] = "*", ["effect"] = "deny" });
            if (run.CandidateSkillExposed) permissions.Add(new JsonObject { ["action"] = "skill", ["resource"] = GetCandidateSkillName(run), ["effect"] = "allow" });
            permissions.Add(new JsonObject { ["action"] = "subagent", ["resource"] = "*", ["effect"] = "deny" });
            permissions.Add(new JsonObject { ["action"] = "websearch", ["resource"] = "*", ["effect"] = "allow" });
            permissions.Add(new JsonObject { ["action"] = "webfetch", ["resource"] = "*", ["effect"] = "allow" });
            config["permissions"] = permissions;
            config["websearch"] = new JsonObject { ["provider"] = "random" };
            config["agents"] = new JsonObject { ["title"] = new JsonObject { ["disabled"] = true } };
            config["compaction"] = new JsonObject { ["auto"] = false };
        }
        else
        {
            config["permission"] = new JsonObject { ["skill"] = GetSkillPermissionPolicy(run), ["websearch"] = "allow", ["webfetch"] = "allow" };
        }

        EvalPaths.WriteJsonFile(configPath, config);
        var environment = RunnerEnvironment.CreateRunnerEnvironment(run, withoutAuthentication ? [] : GetAuthenticationVariables(inputs.Profile.Model), new Dictionary<string, string>
        {
            ["APPDATA"] = appData,
            ["LOCALAPPDATA"] = localAppData,
            ["OPENCODE_CONFIG_DIR"] = configDirectory,
            ["OPENCODE_CONFIG"] = configPath,
            ["OPENCODE_DISABLE_AUTOUPDATE"] = "1",
            ["OPENCODE_DISABLE_EXTERNAL_SKILLS"] = "1",
            ["OPENCODE_DISABLE_CLAUDE_CODE_SKILLS"] = "1",
        });

        // OpenCode must not inherit NODE_PATH: it can redirect the Node module graph into the user's ambient installation.
        environment.Remove("NODE_PATH");
        if (OperatingSystem.IsWindows())
        {
            var home = Path.GetFullPath(run.HomeDirectoryPath);
            var root = Path.GetPathRoot(home);
            if (string.IsNullOrWhiteSpace(root)) throw new InvalidOperationException($"OpenCode isolated home '{home}' has no Windows path root.");
            environment["HOMEDRIVE"] = root.TrimEnd('\\', '/');
            environment["HOMEPATH"] = "\\" + home[root.Length..].TrimStart('\\', '/');
        }

        return environment;
    }

    /// <summary>The declared prerequisites, probed in the projection through the arm's own environment and sandbox.</summary>
    private static List<JsonObject>? InvokeReadiness(Inputs inputs, ResolvedExternalCommand command)
    {
        if (inputs.Run.Contract["prerequisites"] is null) return null;
        var environment = CreateEnvironment(inputs, withoutAuthentication: true);
        var sandbox = ResolveSandbox();
        var profile = sandbox is not null && OperatingSystem.IsMacOS() ? RunnerEnvironment.WriteMacosSandboxProfile(inputs.Run, command) : null;
        return RunnerEnvironment.InvokeProjectedReadiness(inputs.Run, environment, sandbox, command, profile);
    }

    internal static JsonObject GetCapabilityMap(ResolvedRunContract run, bool hardFilesystem, Continuation? continuation = null)
    {
        var capabilities = (JsonObject)CreateDescriptor()["capabilities"]!.DeepClone();
        capabilities["filesystem_confinement"] = hardFilesystem ? "supported" : "unsupported";
        capabilities["candidate_skill_exposure"] = run.CandidateSkillExposed ? "supported" : "excluded";
        string multiTurnCapability;
        if (run.Interaction is null)
        {
            multiTurnCapability = "conditional";
        }
        else
        {
            multiTurnCapability = continuation is { Available: true } ? "supported" : "unsupported";
        }

        capabilities["scripted_multi_turn_same_session"] = multiTurnCapability;
        return capabilities;
    }

    internal sealed record PreflightOutcome(JsonObject Document, string Source, string? CachePath);

    private static async Task<JsonObject> GetPreflightAsync(Inputs inputs, CancellationToken cancellationToken)
    {
        var started = DateTime.UtcNow;
        var checks = new List<JsonObject>();
        var reasons = new List<string>();
        var warnings = new List<string>();
        var profile = inputs.Profile;
        var run = inputs.Run;
        var command = ResolveCommand();
        var sandbox = ResolveSandbox();
        var timing = new JsonObject();
        var probes = 0;
        void Probe(string name, double seconds)
        {
            timing[name] = seconds;
            probes++;
        }

        string? version = null;
        RuntimeHome? runtimeHome = null;
        HomeIsolation? homeIsolation = null;
        JsonObject? policy = null;
        JsonObject? debugConfig = null;
        var v2 = false;
        var continuation = Continuation.NotProbed;
        static JsonObject Check(string name, string status, string detail) => RunnerContracts.CreatePreflightCheck(name, status, detail);
        try
        {
            GetProjectionPlan(inputs);
            checks.Add(Check("physical_projection", "passed", "Behavioral OpenCode execution will use one physical projection outside the prepared run and its source-repository ancestry."));
        }
        catch (InvalidOperationException ex)
        {
            reasons.Add($"OpenCode physical projection is unavailable: {ex.Message}");
            checks.Add(Check("physical_projection", "failed", "The adapter could not prove a physical execution root outside the source-repository ancestry."));
        }

        if (profile.Runner != "opencode") reasons.Add($"execution-profile.json selects '{profile.Runner}' rather than opencode.");
        else checks.Add(Check("runner_selection", "passed", "The selected runner is opencode."));
        if (string.IsNullOrWhiteSpace(profile.Model)) reasons.Add("OpenCode requires a model in execution-profile.json.");
        else checks.Add(Check("model", "passed", profile.Model));
        if (profile.Concurrency < 2)
        {
            checks.Add(Check("parallel_dispatch", "failed", "OpenCode native-worker evaluations require at least two concurrent worker slots; a serial execution profile is not supported."));
            reasons.Add("OpenCode native-worker evaluations require execution-profile.json concurrency >= 2. Sequential dispatch is incompatible unless the external harness reports a capacity limit during orchestration.");
        }
        else
        {
            checks.Add(Check("parallel_dispatch", "passed", $"OpenCode native-worker evaluations require bounded concurrent dispatch; requested slots={profile.Concurrency}."));
        }

        if (profile.ConfigurationProfile != "isolated-default") reasons.Add($"configuration_profile '{profile.ConfigurationProfile}' is unsupported by opencode.");
        if (profile.ToolProfile != "default") reasons.Add($"tool_profile '{profile.ToolProfile}' is unsupported by opencode.");
        if (command is null)
        {
            reasons.Add("The OpenCode CLI executable is not available on PATH.");
            if (run.Interaction is not null)
            {
                checks.Add(Check("scripted_multi_turn_same_session", "failed", "The OpenCode executable is unavailable, so exact-session continuation cannot be proven before execution."));
                reasons.Add("scripted_multi_turn_same_session is incompatible: the OpenCode executable is unavailable and no model-free run --help probe can run.");
            }
        }
        else
        {
            checks.Add(Check("harness_executable", "passed", command.Source));
            try
            {
                var clock = Stopwatch.StartNew();
                version = await RunnerEnvironment.GetExternalCommandVersionAsync(command, run.WorkingDirectoryPath, RunnerEnvironment.CreateRunnerEnvironment(run), cancellationToken).ConfigureAwait(false);
                Probe("version_probe_duration_seconds", Math.Round(clock.Elapsed.TotalSeconds, 3));
                if (version == "unavailable")
                {
                    reasons.Add("The OpenCode CLI did not expose an exact observable version through --version.");
                    checks.Add(Check("harness_version", "unavailable", "opencode --version did not return a usable version string."));
                }
                else
                {
                    checks.Add(Check("harness_version", "passed", version));
                }

                v2 = RunnerEnvironment.IsOpenCodeV2Version(version);
                var environment = CreateEnvironment(inputs, withoutAuthentication: true, v2);
                runtimeHome = await GetRuntimeHomeAsync(command, run, environment, v2, cancellationToken).ConfigureAwait(false);
                if (runtimeHome.Process is not null) Probe("effective_home_probe_duration_seconds", runtimeHome.Process.DurationSeconds);
                homeIsolation = ObserveHomeIsolation(run, environment, runtimeHome);
                if (homeIsolation.Valid)
                {
                    checks.Add(Check("effective_home", "passed", $"Node/OpenCode resolved home '{runtimeHome.Home}' from the isolated child environment."));
                }
                else
                {
                    checks.Add(Check("effective_home", "failed", homeIsolation.Reason));
                    reasons.Add("OpenCode effective-home isolation is incompatible: " + homeIsolation.Reason);
                }

                policy = ObserveSkillPolicy(run, environment);
                if (PolicyProven(policy))
                {
                    checks.Add(Check("skill_isolation_policy", "passed", "OpenCode permission.skill and external-skill disable flags match the requested arm."));
                }
                else
                {
                    checks.Add(Check("skill_isolation_policy", "failed", J.Str(policy["reason"])));
                    reasons.Add("OpenCode skill-isolation policy is incompatible: " + J.Str(policy["reason"]));
                }

                var help = await InvokeCliAsync(command, ["run", "--help"], run, environment, null, 30, cancellationToken).ConfigureAwait(false);
                Probe("help_probe_duration_seconds", help.DurationSeconds);
                if (help.TimedOut || help.ExitCode != 0)
                {
                    var failure = $"OpenCode run --help failed with exit status {help.ExitCode}; single-turn CLI controls cannot be proven.";
                    reasons.Add(failure);
                    if (run.Interaction is not null)
                    {
                        checks.Add(Check("scripted_multi_turn_same_session", "failed", failure));
                        reasons.Add("scripted_multi_turn_same_session is incompatible: exact-session continuation cannot be proven without run --help.");
                    }
                }
                else
                {
                    var helpText = help.Stdout + "\n" + help.Stderr;
                    string[] required = v2 ? ["--format", "--standalone", "--model", "--auto", "--title"] : ["--format", "--dir", "--model", "--auto"];
                    foreach (var flag in required.Where(flag => !helpText.Contains(flag, StringComparison.OrdinalIgnoreCase)))
                    {
                        reasons.Add($"The installed OpenCode CLI does not advertise required flag '{flag}'.");
                    }

                    if (v2)
                    {
                        var sessionHelp = await InvokeCliAsync(command, ["session", "--help"], run, environment, null, 30, cancellationToken).ConfigureAwait(false);
                        Probe("session_help_probe_duration_seconds", sessionHelp.DurationSeconds);
                        if (sessionHelp.TimedOut || sessionHelp.ExitCode != 0 || !SessionExportPattern().IsMatch(sessionHelp.Stdout))
                        {
                            reasons.Add("OpenCode v2 must expose session export for terminal model and prompt verification.");
                        }
                    }

                    if (!v2 && !string.IsNullOrWhiteSpace(profile.ReasoningEffort) && !helpText.Contains("--variant", StringComparison.OrdinalIgnoreCase))
                    {
                        reasons.Add($"execution-profile.json requests reasoning_effort '{profile.ReasoningEffort}', but the installed OpenCode CLI does not advertise --variant.");
                    }

                    var constructed = CreateCliArguments(inputs, OperatingSystem.IsLinux() && sandbox is not null, v2);
                    foreach (var forbidden in ForbiddenCliFlags.Where(constructed.Contains))
                    {
                        reasons.Add($"The constructed OpenCode invocation must not use session or project-suppression option '{forbidden}'.");
                    }

                    var debugHelp = await InvokeCliAsync(command, ["debug", "--help"], run, environment, null, 30, cancellationToken).ConfigureAwait(false);
                    Probe("debug_help_probe_duration_seconds", debugHelp.DurationSeconds);
                    var debugConfigAdvertised = !debugHelp.TimedOut && debugHelp.ExitCode == 0 && DebugConfigPattern().IsMatch(debugHelp.Stdout + "\n" + debugHelp.Stderr);
                    if (debugConfigAdvertised)
                    {
                        var debugResult = await InvokeCliAsync(command, v2 ? ["--standalone", "debug", "config"] : ["debug", "config"], run, environment, null, 30, cancellationToken).ConfigureAwait(false);
                        Probe("debug_config_probe_duration_seconds", debugResult.DurationSeconds);
                        debugConfig = ObserveDebugConfig(debugResult, run, v2);
                        if (!J.Bool(debugConfig["available"], false) || !J.Bool(debugConfig["permission_match"], false))
                        {
                            checks.Add(Check("skill_permission_debug", "failed", J.Str(debugConfig["reason"])));
                            reasons.Add("Installed OpenCode advertises debug config, but its effective permission.skill policy was not proven: " + J.Str(debugConfig["reason"]));
                        }
                        else
                        {
                            checks.Add(Check("skill_permission_debug", "passed", "Installed OpenCode debug config reports the exact permission.skill policy for this arm."));
                        }
                    }
                    else if (v2)
                    {
                        reasons.Add("OpenCode v2 must expose the isolated configuration and permission rules through debug config.");
                    }
                    else
                    {
                        checks.Add(Check("skill_permission_debug", "not_applicable", "Installed OpenCode does not advertise a model-free debug config command; filesystem/home isolation remains authoritative."));
                    }

                    if (reasons.Count == 0)
                    {
                        checks.Add(Check("harness_contract", "passed", "OpenCode run advertises noninteractive, model, directory, and structured-output controls; the adapter intentionally does not use --pure."));
                    }

                    if (run.Interaction is not null)
                    {
                        continuation = GetContinuationCapability(helpText, v2);
                        if (continuation.Available)
                        {
                            checks.Add(Check("scripted_multi_turn_same_session", "passed", $"OpenCode run --help proves explicit continuation through {continuation.Flag} {continuation.Parameter}; resumed invocations retain the model, isolated location, and environment."));
                        }
                        else
                        {
                            checks.Add(Check("scripted_multi_turn_same_session", "failed", continuation.Reason!));
                            reasons.Add("scripted_multi_turn_same_session is incompatible: " + continuation.Reason);
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
            {
                reasons.Add($"Could not inspect OpenCode CLI capabilities: {ex.Message}");
                if (run.Interaction is not null && !checks.Any(c => J.Str(c["name"]) == "scripted_multi_turn_same_session"))
                {
                    continuation = continuation with { Reason = "OpenCode capability inspection failed before exact-session continuation could be proven." };
                    checks.Add(Check("scripted_multi_turn_same_session", "failed", continuation.Reason));
                }
            }
        }

        var provider = GetModelProvider(profile.Model);
        var knownAuth = GetAuthenticationVariables(profile.Model);
        var authVariable = knownAuth.FirstOrDefault(name => !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(name)));
        if (knownAuth.Length == 0) checks.Add(Check("authentication", "not_applicable", "No runner-known provider API-key environment variable is required for this OpenCode model selector."));
        else if (authVariable is null) reasons.Add($"No narrow provider authentication environment variable is available for model provider '{provider}'. OpenCode global auth profiles are not copied into an eval run.");
        else checks.Add(Check("authentication", "passed", $"Provider credential will be passed only as {authVariable}."));

        var platform = RunnerEnvironment.GetPlatformName();
        if (platform is not ("linux" or "macos"))
        {
            checks.Add(Check("filesystem_confinement", "not_applicable", $"Platform '{platform}' has no configured external hard-confinement mechanism; pragmatic isolation remains available."));
            warnings.Add($"Platform '{platform}' has no external hard filesystem confinement in this adapter; execution will report pragmatic isolation.");
        }
        else if (sandbox is null)
        {
            var name = platform == "linux" ? "bwrap" : "sandbox-exec";
            checks.Add(Check("filesystem_confinement", "unavailable", $"External '{name}' is unavailable; pragmatic isolation remains available."));
            warnings.Add($"External '{name}' was unavailable; execution will report pragmatic isolation.");
        }
        else
        {
            checks.Add(Check("filesystem_confinement", "passed", $"External {sandbox.Source} sandbox confines the process to the staged run and required system runtime paths."));
        }

        checks.Add(Check("fresh_session", "passed", run.Interaction is null
            ? "The adapter starts one new opencode run process and supplies no resume, continue, or session id."
            : "The adapter starts one new opencode run process for turn 1, captures its exact session id from structured events, and resumes scripted turns only with the explicit --session <session-id> flag proven by installed help."));
        checks.Add(Check("ambient_configuration", "passed", "The adapter isolates global/user configuration roots, disables external skill discovery, and deliberately preserves repository-owned project configuration; OPENCODE_DISABLE_PROJECT_CONFIG is not used."));
        checks.Add(Check("prompt_fidelity", "passed", run.Interaction is null
            ? "The exact prompt bytes are sent on stdin as the first and only task input."
            : "The parent runner reads scripted inputs outside the worker-visible projection, projects none of the interaction sidecar/source files, and sends only the current UTF-8 user turn through stdin for each opencode run invocation."));
        checks.Add(Check("native_worker_delegation", "unavailable", "Behavioral eval transport is the runner-owned direct OpenCode session; preflight cannot yet observe that session's resolved model, cwd, HOME/config, fresh identity, prompt, exclusions, or terminal capture, so those controls stay conditional until execute captures the session's terminal evidence. OpenCode's native Task/General subagent (and read-only Explore/Scout) remain separate advertised capabilities and are not the transport."));
        warnings.Add("OpenCode runner-owned session controls are conditional. Execution must capture the session's own terminal evidence (model, cwd, isolated OPENCODE_CONFIG_DIR/HOME, fresh session, prompt hash, transcript); the native Task/General subagent is a harness capability, not the benchmark transport.");
        warnings.Add("OpenCode does not expose a supported child-tool environment filter in this CLI contract; the runner removes unrelated inherited variables but cannot independently prove that the selected provider credential is hidden from every OpenCode-launched tool.");

        var hardConfinement = sandbox is not null && platform is "linux" or "macos";
        var capabilities = GetCapabilityMap(run, hardConfinement, continuation);
        if (platform == "macos") warnings.Add("macOS sandbox-exec is deprecated by Apple but is used only when present; a future runner revision may replace it with an equivalent supported mechanism.");
        var descriptor = CreateDescriptor();
        descriptor["harness"] = new JsonObject { ["name"] = HarnessName, ["version"] = version ?? "unavailable" };
        List<string> mechanisms =
        [
            "runner-owned fresh OpenCode CLI session per eval execution", "opencode run --format json terminal event capture",
            "native Task/General subagent available as a separate harness capability, not the transport", "deterministic runner-owned concurrent fan-out",
            "--auto", "isolated OPENCODE_CONFIG_DIR", "isolated OPENCODE_CONFIG", "isolated HOME/XDG roots", "coherent Windows HOME/USERPROFILE/HOMEDRIVE/HOMEPATH",
            "OPENCODE_DISABLE_EXTERNAL_SKILLS=1", "OPENCODE_DISABLE_CLAUDE_CODE_SKILLS=1", "permission.skill arm policy",
            "repository-owned project configuration preserved", "stdin scripted turn inputs",
        ];
        if (run.Interaction is not null && continuation.Available)
        {
            mechanisms.AddRange(["exact session id captured from turn 1 structured events", "explicit --session continuation selected from installed help",
                "exact requested provider/model supplied on every turn", "no --continue, implicit last-session, daemon, SSE idle, or session.status dependency"]);
        }
        else
        {
            mechanisms.Add("no scripted continuation");
        }

        mechanisms.Add(hardConfinement ? $"external {sandbox!.Source} filesystem sandbox" : "pragmatic process/environment isolation without hard filesystem confinement");
        var readiness = new List<JsonObject>();
        if (RunnerEnvironment.FindStagedReadinessFailure(run, verifyFixture: true) is { } staged) readiness.Add(staged);
        if (readiness.Count == 0 && reasons.Count == 0 && run.Contract["prerequisites"] is not null)
        {
            var projection = CreateProjection(inputs);
            try
            {
                readiness = InvokeReadiness(projection.Inputs, command!) ?? [];
            }
            finally
            {
                RemoveProjection(projection);
            }
        }

        RunnerEnvironment.AddReadinessFailureReasons(readiness, reasons);
        var document = RunnerContracts.CreatePreflightDocument(descriptor, profile, run, reasons.Count == 0, checks, mechanisms, capabilities, warnings, reasons);
        if (readiness.Count > 0) document["readiness"] = J.Array(readiness);
        var preflightTiming = new JsonObject { ["total_duration_seconds"] = Math.Round((DateTime.UtcNow - started).TotalSeconds, 3), ["probe_count"] = probes };
        foreach (var (name, value) in timing.ToList()) preflightTiming[name] = value?.DeepClone();
        document["timing"] = preflightTiming;
        string permissionLayer;
        if (debugConfig is null)
        {
            permissionLayer = "unavailable";
        }
        else
        {
            permissionLayer = J.Bool(debugConfig["available"], false) && J.Bool(debugConfig["permission_match"], false)
                ? "supported_and_verified"
                : "unavailable_or_unverified";
        }

        document["protocol_observations"] = new JsonObject
        {
            ["effective_home"] = new JsonObject
            {
                ["logical_home"] = run.HomeDirectoryPath,
                ["physical_isolated_home"] = run.HomeDirectoryPath,
                ["effective_runtime_home"] = homeIsolation?.Runtime.Home ?? (homeIsolation is null ? null : string.Empty),
                ["effective_runtime_home_source"] = homeIsolation?.Runtime.Source ?? "unavailable",
                ["expected_isolated_home"] = homeIsolation?.ExpectedHome ?? run.HomeDirectoryPath,
                ["matches_isolated_home"] = homeIsolation?.MatchesExpected ?? false,
                ["matches_real_user_profile"] = homeIsolation?.MatchesHost ?? false,
                ["windows_profile_parts_coherent"] = homeIsolation?.WindowsProfilePartsCoherent ?? false,
                ["host_home_candidates"] = RunnerContracts.ToStringArray(homeIsolation?.HostHomes ?? []),
                ["environment"] = homeIsolation?.Environment.DeepClone(),
                ["valid"] = homeIsolation?.Valid ?? false,
                ["reason"] = homeIsolation?.Reason ?? "OpenCode effective-home probe did not run.",
            },
            ["skill_isolation"] = new JsonObject
            {
                ["candidate_skill_exposed"] = run.CandidateSkillExposed,
                ["candidate_skill_name"] = run.CandidateSkillExposed ? GetCandidateSkillName(run) : null,
                ["candidate_skill_physical_path"] = null,
                ["ambient_skill_roots_hidden"] = true,
                ["permission_skill"] = policy?["configured_permission_skill"]?.DeepClone(),
                ["expected_permission_skill"] = policy?["expected_permission_skill"]?.DeepClone() ?? GetSkillPermissionPolicy(run),
                ["permission_match"] = policy is not null && J.Bool(policy["permission_match"], false),
                ["permission_layer"] = permissionLayer,
                ["external_skill_scans_disabled"] = policy is not null && J.Bool(policy["external_skill_scans_disabled"], false),
                ["claude_code_skill_scans_disabled"] = policy is not null && J.Bool(policy["claude_code_skill_scans_disabled"], false),
                ["mechanism"] = policy is null ? "isolated physical home/config boundary" : J.Str(policy["mechanism"]),
                ["debug_config"] = debugConfig?.DeepClone(),
            },
            ["scripted_multi_turn_same_session"] = new JsonObject
            {
                ["available"] = continuation.Available,
                ["transport"] = "opencode-run-explicit-session-continuation",
                ["flag"] = continuation.Flag ?? string.Empty,
                ["argument_style"] = continuation.ArgumentStyle ?? string.Empty,
                ["parameter"] = continuation.Parameter ?? string.Empty,
                ["help_evidence"] = continuation.HelpEvidence ?? string.Empty,
                ["reason"] = continuation.Reason,
                ["structured_output"] = "opencode run --format json",
                ["session_identity_source"] = "turn 1 structured JSON events",
                ["exact_session_required"] = true,
                ["implicit_continuation"] = false,
                ["sse_dependency"] = false,
                ["session_status_dependency"] = false,
            },
        };
        return document;
    }

    /// <summary>
    /// The identity a cached compatible preflight must match before execute may reuse it: run, profile, the resolved CLI
    /// binary, this runner build, and which provider credentials are present.
    /// </summary>
    private static (JsonObject Identity, string Path, string Root)? GetPreflightCacheIdentity(Inputs inputs, ResolvedExternalCommand command)
    {
        string? commandSource;
        try
        {
            commandSource = Path.GetFullPath(command.Source);
            if (!File.Exists(commandSource)) return null;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException)
        {
            return null;
        }

        var runner = typeof(OpenCodeEvalRunner).Assembly.Location;
        if (string.IsNullOrWhiteSpace(runner) || !File.Exists(runner)) return null;
        var authVariables = GetAuthenticationVariables(inputs.Profile.Model).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        var identity = new JsonObject
        {
            ["run_path"] = Path.GetFullPath(inputs.Run.RunPath),
            ["run_json_sha256"] = EvalPaths.FileSha256Hex(inputs.Run.RunPath),
            ["profile_path"] = Path.GetFullPath(inputs.Profile.Path),
            ["profile_sha256"] = inputs.Profile.Hash,
            ["command_source"] = commandSource,
            ["command_sha256"] = EvalPaths.FileSha256Hex(commandSource),
            ["adapter_sha256"] = EvalPaths.FileSha256Hex(runner),
            ["auth_variables"] = RunnerContracts.ToStringArray(authVariables),
            ["auth_present"] = RunnerContracts.ToStringArray(authVariables.Where(name => !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(name)))),
        };
        var key = EvalPaths.Sha256Hex(EvalPaths.Utf8NoBom.GetBytes(identity.ToJsonString(EvalPaths.CompactJson)));
        var root = Path.Combine(GetProjectionBase(inputs).Path, "agentic-opencode-preflight-cache");
        return (identity, Path.Combine(root, key + ".json"), root);
    }

    private static void SavePreflightObservation(Inputs inputs, JsonObject preflight)
    {
        if (J.Str(preflight["status"]) != "compatible" || ResolveCommand() is not { } command || GetPreflightCacheIdentity(inputs, command) is not { } cache) return;
        Directory.CreateDirectory(cache.Root);
        var record = new JsonObject
        {
            ["schema"] = "codebeltnet/agentic/opencode-preflight-observation/1",
            ["created_utc"] = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture),
            ["identity"] = cache.Identity,
            ["harness_version"] = J.Str(preflight["harness"]?["version"]) is { Length: > 0 } v ? v : "unavailable",
            ["preflight"] = preflight.DeepClone(),
        };
        var temporary = cache.Path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        EvalPaths.WriteJsonFile(temporary, record);
        File.Move(temporary, cache.Path, overwrite: true);
    }

    /// <summary>A compatible preflight saved by <c>preflight</c> for exactly this identity within the last 30 minutes.</summary>
    private static PreflightOutcome? FindCachedPreflight(Inputs inputs, out string? cachePath)
    {
        cachePath = null;
        if (ResolveCommand() is not { } command || GetPreflightCacheIdentity(inputs, command) is not { } cache) return null;
        cachePath = cache.Path;
        if (!File.Exists(cache.Path)) return null;
        try
        {
            var record = EvalPaths.ReadJsonNode(cache.Path).AsObject();
            var created = DateTime.Parse(J.Str(record["created_utc"]), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind).ToUniversalTime();
            if ((DateTime.UtcNow - created).TotalSeconds > 1800) return null;
            foreach (var (name, expected) in cache.Identity)
            {
                if (!JsonNode.DeepEquals(expected, record["identity"]?[name])) return null;
            }

            return record["preflight"] is JsonObject preflight && J.Str(preflight["status"]) == "compatible"
                ? new PreflightOutcome((JsonObject)preflight.DeepClone(), "authoritative_cached_preflight", cache.Path)
                : null;
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or FormatException or InvalidOperationException or IOException)
        {
            return null;
        }
    }

    [GeneratedRegex(@"@opencode[/\\]cli[/\\]bin[/\\]opencode", RegexOptions.CultureInvariant)]
    private static partial Regex V2ShimPattern();

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9._-]*$", RegexOptions.CultureInvariant)]
    private static partial Regex SkillNamePattern();

    [GeneratedRegex(@"(?i)^\s*home\s*:?[ \t]+(?<path>.+?)\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex HomeLinePattern();

    [GeneratedRegex(@"(?im)^\s*export\s+", RegexOptions.CultureInvariant)]
    private static partial Regex SessionExportPattern();

    [GeneratedRegex(@"(?i)(^|\s)config(\s|$)", RegexOptions.CultureInvariant)]
    private static partial Regex DebugConfigPattern();

    [GeneratedRegex("\u001b\\[[0-?]*[ -/]*[@-~]", RegexOptions.CultureInvariant)]
    private static partial Regex AnsiPattern();

    [GeneratedRegex(@"(?im)^\s*--session(?:,\s*-s)?\s+string\s+Session ID to continue[^\r\n]*", RegexOptions.CultureInvariant)]
    private static partial Regex V2SessionEntryPattern();

    [GeneratedRegex("(?<![A-Za-z0-9_-])--session(?![A-Za-z0-9_-])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SessionFlagPattern();

    [GeneratedRegex("--session", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SessionFlagTextPattern();

    [GeneratedRegex(@"(?i)^\s*(?:-[A-Za-z0-9][A-Za-z0-9-]*,\s*)?--session(?:\s|=|$)", RegexOptions.CultureInvariant)]
    private static partial Regex SessionOptionLinePattern();

    [GeneratedRegex(@"^\s*=\s*(?<value>[^\s,;]+)", RegexOptions.CultureInvariant)]
    private static partial Regex EqualsValuePattern();

    [GeneratedRegex(@"^\s+(?<value>[^\s,;]+)", RegexOptions.CultureInvariant)]
    private static partial Regex SeparateValuePattern();

    [GeneratedRegex("(?i)^(continue|resume|resumes|the|a|an|existing|previous|specific|target|session)$", RegexOptions.CultureInvariant)]
    private static partial Regex ProseWordPattern();

    [GeneratedRegex(@"(?<![A-Za-z0-9_-])-{1,2}[A-Za-z0-9][A-Za-z0-9-]*\b", RegexOptions.CultureInvariant)]
    private static partial Regex OptionTokenPattern();

    [GeneratedRegex(@"(?i)(?:(?:continue|resume|resuming|continuation).{0,80}(?:last|most\s+recent|latest|current)|(?:last|most\s+recent|latest|current).{0,80}(?:continue|resume|resuming|continuation))", RegexOptions.CultureInvariant)]
    private static partial Regex ImplicitContinuationPattern();

    [GeneratedRegex(@"(?i)(?:\b(?:new|fresh|create)\s+session\b|\bset\s+(?:the\s+)?session\s*(?:id|identifier)?\b|\b(?:start|create)\s+(?:a\s+)?new\s+session\b)", RegexOptions.CultureInvariant)]
    private static partial Regex FreshSessionPattern();

    [GeneratedRegex(@"(?i)\b(?:continue|continues|continued|continuation|resume|resumes|resumed|resuming)\b", RegexOptions.CultureInvariant)]
    private static partial Regex ContinuationWordPattern();

    [GeneratedRegex(@"(?i)(?:\bsession\s*(?:id|identifier)\b|\b(?:by|using|with|via)\s+(?:the\s+)?(?:exact\s+)?(?:session\s+)?(?:id|identifier)\b|\bidentified\s+by\s+(?:the\s+)?(?:session\s+)?(?:id|identifier)\b)", RegexOptions.CultureInvariant)]
    private static partial Regex IdentityDescriptionPattern();

    [GeneratedRegex(@"(?i)\bsession\s*(?:id|identifier)\b", RegexOptions.CultureInvariant)]
    private static partial Regex SessionIdWordPattern();

    [GeneratedRegex(@"^[<\[\{(]+|[>\]\})]+$", RegexOptions.CultureInvariant)]
    private static partial Regex ParameterBracketPattern();

    [GeneratedRegex("(?i)^(?:session[-_ ]?id|id|identifier)$", RegexOptions.CultureInvariant)]
    private static partial Regex ParameterIdentityPattern();

    [GeneratedRegex(@"^(?<provider>[^\s/#]+)/(?<id>[^\s#]+)(?:#(?<variant>[^\s/#]+))?$", RegexOptions.CultureInvariant)]
    private static partial Regex V2SelectorPattern();

    [GeneratedRegex(@"^[^\s/#]+$", RegexOptions.CultureInvariant)]
    private static partial Regex VariantPattern();
}
