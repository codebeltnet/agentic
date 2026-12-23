using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Agentic.Tooling.Execution;

namespace Agentic.Evals;

/// <summary>
/// Codex Eval Runner. This is the only place where Codex CLI flags, CODEX_HOME handling, JSONL and app-server event
/// parsing, and Codex isolation limitations are defined.
/// </summary>
internal sealed partial class CodexEvalRunner : NativeEvalRunner
{
    private const string Mechanism = "Codex app-server native child session via thread/start and turn/start with per-worker cwd, model, and ephemeral context";
    private static readonly string[] ConfigurationProfiles = ["isolated-default"];
    private static readonly string[] ToolProfiles = ["default"];

    public override string Name => "codex";

    public override async Task<JsonObject> DescribeAsync(CancellationToken cancellationToken)
    {
        var descriptor = CreateDescriptor();
        RunnerContracts.AssertRunnerDescriptor(descriptor);
        descriptor["harness"] = new JsonObject { ["name"] = "OpenAI Codex CLI", ["version"] = await GetHarnessVersionAsync(cancellationToken).ConfigureAwait(false) };
        return descriptor;
    }

    public override async Task<JsonObject> PreflightAsync(RunnerInvocation invocation, CancellationToken cancellationToken)
    {
        RunnerContracts.AssertRunnerDescriptor(CreateDescriptor());
        var inputs = ResolveInputs(invocation);
        return (await GetPreflightAsync(inputs, execution: false, cancellationToken).ConfigureAwait(false)).Document;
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
        ["name"] = "codex",
        ["version"] = "0.9.1",
        ["platforms"] = new JsonArray("windows", "linux", "macos"),
        ["harness"] = new JsonObject { ["name"] = "OpenAI Codex CLI", ["version"] = "unavailable" },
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
            ["credential_child_filtering"] = "supported",
            ["native_skill_activation_evidence"] = "unsupported",
            // The app-server schema proves that a native child surface exists, not what the child actually resolved
            // or inherited. Terminal evidence is required for every delegated-worker control.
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
            ["worker_role"] = "native-codex-child-session",
            ["full_capability"] = "conditional",
            ["model_lock"] = "conditional",
            ["working_directory"] = "conditional",
            ["result_capture"] = "conditional",
            ["capacity"] = "harness_authoritative",
            ["nested_model_execution"] = false,
        },
        ["supported_telemetry"] = new JsonArray("transcript_event_capture", "token_telemetry", "cache_token_telemetry", "tool_call_telemetry", "command_evidence", "file_evidence", "cost_telemetry"),
        ["configuration_profiles"] = RunnerContracts.ToStringArray(ConfigurationProfiles),
        ["tool_profiles"] = RunnerContracts.ToStringArray(ToolProfiles),
    };

    internal sealed record Inputs(ResolvedRunContract Run, ResolvedExecutionProfile Profile);

    private static Inputs ResolveInputs(RunnerInvocation invocation)
    {
        if (string.IsNullOrWhiteSpace(invocation.RunPath) || string.IsNullOrWhiteSpace(invocation.ProfilePath))
        {
            throw new InvalidOperationException("preflight and execute require --run and --profile.");
        }

        return new Inputs(RunnerContracts.ResolveRunContract(invocation.RunPath, deferStagedDependencyValidation: true), RunnerContracts.ResolveExecutionProfile(invocation.ProfilePath));
    }

    internal sealed record AuthSource(string Kind, string? Name, string? Path);

    internal static AuthSource GetAuthSource()
    {
        foreach (var name in RunnerEnvironment.GetProviderAuthenticationVariables("openai"))
        {
            if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(name)))
            {
                return new AuthSource("environment", name, null);
            }
        }

        var configuredHome = Environment.GetEnvironmentVariable("CODEX_HOME");
        var codexHome = string.IsNullOrWhiteSpace(configuredHome)
            ? System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex")
            : configuredHome;
        var authPath = System.IO.Path.Combine(codexHome, "auth.json");
        return File.Exists(authPath)
            ? new AuthSource("subscription_file", "auth.json", System.IO.Path.GetFullPath(authPath))
            : new AuthSource("missing", null, null);
    }

    private static Task<RunnerProcessResult> InvokeCliAsync(ResolvedExternalCommand command, IReadOnlyList<string> arguments, Inputs inputs, IReadOnlyDictionary<string, string>? environment,
        byte[]? inputBytes = null, int timeoutSeconds = 60, CancellationToken cancellationToken = default) =>
        RunnerEnvironment.InvokeProcessAsync(command.FileName, [.. command.Prefix, .. arguments], inputs.Run.WorkingDirectoryPath, environment, inputBytes,
            timeoutSeconds: timeoutSeconds, progressContext: RunnerProgress.GetModelProgressContext("codex", "codex-cli"), ownWindowsProcessTree: true, utf8Output: true,
            cancellationToken: cancellationToken);

    internal sealed record AuthOnlyHome(string Path, string AuthPath);

    /// <summary>
    /// A temporary CODEX_HOME outside the prepared package that holds exactly one copied file, auth.json. The caller
    /// removes it in its finally block, including start and timeout failures.
    /// </summary>
    internal static AuthOnlyHome CreateAuthOnlyHome(AuthSource auth)
    {
        if (auth.Kind != "subscription_file" || string.IsNullOrWhiteSpace(auth.Path))
        {
            throw new InvalidOperationException("Codex auth-only home requires a resolved subscription auth.json source.");
        }

        var tempRoot = System.IO.Path.GetFullPath(System.IO.Path.GetTempPath());
        var configuredScope = Environment.GetEnvironmentVariable("AGENTIC_CODEX_AUTH_SCOPE");
        if (!string.IsNullOrEmpty(configuredScope))
        {
            var scope = System.IO.Path.GetFullPath(configuredScope);
            var scopeName = System.IO.Path.GetFileName(scope);
            if (!AuthScopePattern().IsMatch(scopeName) || ToComparablePath(scope) != ToComparablePath(System.IO.Path.Combine(tempRoot, scopeName)))
            {
                throw new InvalidOperationException("Invalid Codex auth scratch scope.");
            }

            if ((Directory.Exists(scope) || File.Exists(scope)) && new DirectoryInfo(scope).Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                throw new InvalidOperationException("Codex auth scratch scope is a reparse point.");
            }

            tempRoot = scope;
        }

        var homePath = System.IO.Path.Combine(tempRoot, "agentic-codex-auth-" + Guid.NewGuid().ToString("N"));
        var authDestination = System.IO.Path.Combine(homePath, "auth.json");
        try
        {
            // The copy is the user's subscription credential: the home is created owner-only and verified before the
            // copy lands in it, and the copy itself is owner-only, so no other local account can traverse to or read it.
            PrivateCacheDirectory.EnsurePrivateDirectoryAsync(homePath, "Codex auth-only home", CancellationToken.None).GetAwaiter().GetResult();
            File.Copy(auth.Path, authDestination, overwrite: true);
            PrivateCacheDirectory.SetPrivateFilePermissions(authDestination);
            var entries = Directory.EnumerateFileSystemEntries(homePath).ToList();
            if (entries.Count != 1 || System.IO.Path.GetFileName(entries[0]) != "auth.json" || !File.Exists(authDestination))
            {
                throw new InvalidOperationException("Codex temporary subscription home was not auth-only.");
            }

            return new AuthOnlyHome(homePath, authDestination);
        }
        catch
        {
            TryDeleteDirectory(homePath);
            throw;
        }
    }

    internal static string AssertCandidateSkillName(string? candidateSkillName)
    {
        if (string.IsNullOrWhiteSpace(candidateSkillName))
        {
            throw new InvalidOperationException("Codex native skill isolation requires run.json candidateSkillName.");
        }

        if (!CandidateSkillNamePattern().IsMatch(candidateSkillName))
        {
            throw new InvalidOperationException($"Codex native skill selector '{candidateSkillName}' is not supported by this runner.");
        }

        return candidateSkillName;
    }

    internal static string ToConfigStringLiteral(string value) => "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

    internal static string[] BaseSkillSessionConfigValues => ["skills.include_instructions=false", "skills.bundled.enabled=false"];

    internal static JsonObject CreateSkillSuppressionSelector(JsonObject skillEntry, int index = 0)
    {
        var path = J.Str(skillEntry["path"]);
        var name = J.Str(skillEntry["name"]);
        if (!string.IsNullOrWhiteSpace(path))
        {
            return new JsonObject
            {
                ["selector_kind"] = "path",
                ["path"] = path,
                ["name"] = string.IsNullOrWhiteSpace(name) ? null : name,
                ["enabled"] = false,
                ["discovery_index"] = index,
                ["source"] = "discovery skills/list ambient entry",
            };
        }

        if (!string.IsNullOrWhiteSpace(name))
        {
            return new JsonObject
            {
                ["selector_kind"] = "name",
                ["name"] = name,
                ["path"] = null,
                ["enabled"] = false,
                ["discovery_index"] = index,
                ["source"] = "discovery skills/list ambient entry without path",
            };
        }

        return new JsonObject
        {
            ["selector_kind"] = "unusable",
            ["name"] = null,
            ["path"] = null,
            ["enabled"] = false,
            ["discovery_index"] = index,
            ["source"] = "discovery skills/list malformed ambient entry",
        };
    }

    internal static string? ToSkillConfigEntryLiteral(JsonObject selector) => J.Str(selector["selector_kind"]) switch
    {
        "path" => "{path=" + ToConfigStringLiteral(J.Str(selector["path"])) + ",enabled=false}",
        "name" => "{name=" + ToConfigStringLiteral(J.Str(selector["name"])) + ",enabled=false}",
        _ => null,
    };

    internal static List<string> GetSkillSessionConfigValues(string candidateSkillName, IReadOnlyList<JsonObject>? ambientSkillEntries = null)
    {
        AssertCandidateSkillName(candidateSkillName);
        var values = new List<string>(BaseSkillSessionConfigValues);
        var selectors = new List<string>();
        var entries = ambientSkillEntries ?? [];
        for (var i = 0; i < entries.Count; i++)
        {
            var literal = ToSkillConfigEntryLiteral(CreateSkillSuppressionSelector(entries[i], i));
            if (!string.IsNullOrWhiteSpace(literal)) selectors.Add(literal);
        }

        if (selectors.Count > 0) values.Add($"skills.config=[{string.Join(",", selectors)}]");
        return values;
    }

    internal static void AddSessionConfigArguments(List<string> arguments, string candidateSkillName, IReadOnlyList<JsonObject>? ambientSkillEntries = null,
        string switchName = "-c", bool includeShellEnvironmentPolicy = false, bool includeNativeSkillSuppression = true)
    {
        if (includeShellEnvironmentPolicy)
        {
            arguments.Add(switchName);
            arguments.Add("shell_environment_policy.inherit=none");
        }

        if (!includeNativeSkillSuppression) return;
        foreach (var value in GetSkillSessionConfigValues(candidateSkillName, ambientSkillEntries))
        {
            arguments.Add(switchName);
            arguments.Add(value);
        }
    }

    internal static void AddShellEnvironmentArguments(List<string> arguments, ResolvedRunContract run, string switchName = "-c", bool linuxSandbox = false)
    {
        var environment = RunnerEnvironment.CreateShellEnvironment(run);
        arguments.Add(switchName);
        arguments.Add("allow_login_shell=false");
        var entries = environment.Select(pair =>
        {
            var value = linuxSandbox ? pair.Value.Replace(run.RunRoot, "/run", StringComparison.Ordinal) : pair.Value;
            return $"{ToConfigStringLiteral(pair.Key)}={ToConfigStringLiteral(value)}";
        });
        arguments.Add(switchName);
        arguments.Add("shell_environment_policy.set={" + string.Join(",", entries) + "}");
    }

    internal static string? ToComparablePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        var value = path;
        try
        {
            value = System.IO.Path.GetFullPath(value);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            // Non-path or malformed strings fall back to lexical normalization of the original text.
        }

        value = value.Replace('\\', '/');
        if (OperatingSystem.IsWindows()) value = value.ToLowerInvariant();
        return value.TrimEnd('/');
    }

    internal static string ToComparableText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        var value = text.Replace('\\', '/');
        return OperatingSystem.IsWindows() ? value.ToLowerInvariant() : value;
    }

    internal static string? GetAmbientSkillRoot(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        var normalized = ToComparablePath(path);
        if (string.IsNullOrWhiteSpace(normalized)) return null;
        if (!string.IsNullOrWhiteSpace(System.IO.Path.GetExtension(normalized)))
        {
            var parent = System.IO.Path.GetDirectoryName(normalized);
            return string.IsNullOrEmpty(parent) ? normalized : ToComparablePath(parent);
        }

        return normalized;
    }

    internal static bool TextReferencesRoot(string? text, string? root)
    {
        if (string.IsNullOrWhiteSpace(text) || string.IsNullOrWhiteSpace(root)) return false;
        var normalizedRoot = ToComparablePath(root);
        return !string.IsNullOrWhiteSpace(normalizedRoot) && ToComparableText(text).Contains(normalizedRoot, StringComparison.Ordinal);
    }

    internal static bool IsPathInsideComparableRoot(string root, string candidate)
    {
        var rootComparable = ToComparablePath(root);
        var candidateComparable = ToComparablePath(candidate);
        if (string.IsNullOrWhiteSpace(rootComparable) || string.IsNullOrWhiteSpace(candidateComparable)) return false;
        return candidateComparable == rootComparable || candidateComparable.StartsWith(rootComparable + "/", StringComparison.Ordinal);
    }

    internal static bool PromptInputSuppressesNativeSkills(string promptInputJson, IReadOnlyList<JsonObject>? ambientSkillEntries = null)
    {
        if (AvailableSkillsPattern().IsMatch(promptInputJson)) return false;
        foreach (var entry in ambientSkillEntries ?? [])
        {
            var path = J.Str(entry["path"]);
            if (!string.IsNullOrWhiteSpace(path) && TextReferencesRoot(promptInputJson, path)) return false;
        }

        return true;
    }

    internal static bool SkillsListRequestForcesReload(JsonNode? request) => J.Bool(request?["params"]?["forceReload"], false);

    internal sealed record SkillsList(List<JsonObject> Entries, List<string> Failures);

    internal static SkillsList ParseSkillsListResponse(JsonNode? response, string projectionRoot, string role)
    {
        var failures = new List<string>();
        var entries = new List<JsonObject>();
        var dataValue = response?["result"]?["data"];
        if (dataValue is null)
        {
            failures.Add($"native_skills_list_{role}_missing_data");
            return new SkillsList([], failures);
        }

        var data = J.Items(dataValue);
        if (data.Count == 0) failures.Add($"native_skills_list_{role}_empty_data");
        var index = 0;
        foreach (var cwdEntry in data)
        {
            var cwd = J.Str(cwdEntry?["cwd"]);
            foreach (var skill in J.Items(cwdEntry?["skills"]))
            {
                var name = J.Str(skill?["name"]);
                var path = J.Str(skill?["path"]);
                var enabledValue = skill?["enabled"];
                if (string.IsNullOrWhiteSpace(name)) failures.Add($"native_skills_list_{role}_missing_name");
                if (string.IsNullOrWhiteSpace(path)) failures.Add($"native_skills_list_{role}_missing_path");
                if (enabledValue is null) failures.Add($"native_skills_list_{role}_missing_enabled");
                var pathKey = string.IsNullOrWhiteSpace(path) ? string.Empty : ToComparablePath(path);
                var insideProjection = !string.IsNullOrWhiteSpace(path) && IsPathInsideComparableRoot(projectionRoot, path);
                entries.Add(new JsonObject
                {
                    ["index"] = index,
                    ["name"] = string.IsNullOrWhiteSpace(name) ? null : name,
                    ["path"] = string.IsNullOrWhiteSpace(path) ? null : path,
                    ["path_key"] = pathKey,
                    ["enabled"] = enabledValue is null ? null : J.Bool(enabledValue, false),
                    ["scope"] = skill?["scope"]?.DeepClone(),
                    ["cwd"] = string.IsNullOrWhiteSpace(cwd) ? null : cwd,
                    ["classification"] = insideProjection ? "projection" : "ambient",
                });
                index++;
            }
        }

        return new SkillsList(entries, failures.Distinct(StringComparer.Ordinal).ToList());
    }

    internal static List<JsonObject> GetAmbientSkillEntries(IEnumerable<JsonObject> entries) =>
        entries.Where(e => J.Str(e["classification"]) == "ambient").ToList();

    internal static JsonObject GetAmbientSkillDuplicateSummary(IReadOnlyList<JsonObject> ambientSkillEntries)
    {
        var duplicateNames = new List<string>();
        var multipleRootNames = new List<string>();
        foreach (var group in ambientSkillEntries.GroupBy(e => J.Str(e["name"]), StringComparer.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(group.Key)) continue;
            if (group.Count() > 1) duplicateNames.Add(group.Key);
            var roots = group.Select(e => GetAmbientSkillRoot(J.Str(e["path"]))).Where(r => !string.IsNullOrWhiteSpace(r)).Distinct(StringComparer.OrdinalIgnoreCase).Count();
            if (roots > 1) multipleRootNames.Add(group.Key);
        }

        return new JsonObject
        {
            ["duplicate_names_present"] = duplicateNames.Count > 0,
            ["duplicate_names"] = RunnerContracts.ToStringArray(duplicateNames),
            ["duplicate_names_multiple_roots_present"] = multipleRootNames.Count > 0,
            ["duplicate_names_multiple_roots"] = RunnerContracts.ToStringArray(multipleRootNames),
            ["root_count"] = ambientSkillEntries.Select(e => GetAmbientSkillRoot(J.Str(e["path"]))).Where(r => !string.IsNullOrWhiteSpace(r)).Distinct(StringComparer.OrdinalIgnoreCase).Count(),
        };
    }

    internal sealed record SkillIsolationObservation(JsonObject Evidence, List<string> Failures)
    {
        public bool Verified => Failures.Count == 0;
    }

    internal static SkillIsolationObservation CreateNativeSkillIsolationObservation(
        string candidateSkillName,
        string transport,
        string projectionRoot,
        JsonNode? discoveryRequest = null,
        JsonNode? discoveryResponse = null,
        JsonNode? discoveryContext = null,
        JsonNode? verificationRequest = null,
        JsonNode? verificationResponse = null,
        JsonNode? verificationContext = null,
        IReadOnlyList<JsonObject>? suppressionSelectors = null,
        string? promptInputJson = null,
        string? promptInputMethod = null)
    {
        var candidate = AssertCandidateSkillName(candidateSkillName);
        var failures = new List<string>();
        if (!SkillsListRequestForcesReload(discoveryRequest)) failures.Add("native_skills_list_discovery_force_reload_missing");
        if (!SkillsListRequestForcesReload(verificationRequest)) failures.Add("native_skills_list_verification_force_reload_missing");

        var discovery = ParseSkillsListResponse(discoveryResponse, projectionRoot, "discovery");
        var verification = ParseSkillsListResponse(verificationResponse, projectionRoot, "verification");
        failures.AddRange(discovery.Failures);
        failures.AddRange(verification.Failures);

        var discoveredAmbient = GetAmbientSkillEntries(discovery.Entries);
        var verificationAmbient = GetAmbientSkillEntries(verification.Entries);
        var discoveredPathSet = discoveredAmbient.Select(e => J.Str(e["path_key"])).Where(k => !string.IsNullOrWhiteSpace(k)).ToHashSet(StringComparer.Ordinal);
        var selectors = suppressionSelectors ?? [];
        if (selectors.Count != discoveredAmbient.Count) failures.Add("ambient_skill_suppression_selector_mismatch");

        static bool Enabled(JsonObject e) => J.Bool(e["enabled"], true);
        var ambientState = new JsonArray();
        foreach (var ambient in discoveredAmbient)
        {
            var pathKey = J.Str(ambient["path_key"]);
            var matches = verificationAmbient.Where(e => J.Str(e["path_key"]) == pathKey).ToList();
            string state;
            if (matches.Count == 0) state = "absent";
            else state = matches.Any(Enabled) ? "enabled" : "disabled";
            ambientState.Add(new JsonObject
            {
                ["name"] = ambient["name"]?.DeepClone(),
                ["path"] = ambient["path"]?.DeepClone(),
                ["discovered_enabled"] = ambient["enabled"]?.DeepClone(),
                ["verification_state"] = state,
                ["verification_matches"] = RunnerContracts.ToNodeArray(matches),
            });
            if (state == "enabled")
            {
                if (J.Str(ambient["name"]) == candidate) failures.Add("native_candidate_skill_still_enabled");
                failures.Add("ambient_native_skill_enabled");
            }
        }

        var newEnabledAmbient = verificationAmbient.Where(e => Enabled(e) && !discoveredPathSet.Contains(J.Str(e["path_key"]))).ToList();
        if (newEnabledAmbient.Count > 0)
        {
            failures.Add("new_enabled_ambient_native_skill");
            failures.Add("ambient_native_skill_enabled");
        }

        if (verificationAmbient.Any(e => J.Str(e["name"]) == candidate && Enabled(e))) failures.Add("native_candidate_skill_still_enabled");

        var candidateMatches = verificationAmbient.Where(e => J.Str(e["name"]) == candidate).ToList();
        string candidateState;
        if (candidateMatches.Count == 0) candidateState = "absent";
        else candidateState = candidateMatches.Any(Enabled) ? "enabled" : "disabled";

        bool? promptSuppressed = string.IsNullOrWhiteSpace(promptInputJson) ? null : PromptInputSuppressesNativeSkills(promptInputJson, discoveredAmbient);
        if (promptSuppressed == false) failures.Add("native_skill_catalog_prompt_input_unverified");
        var duplicateSummary = GetAmbientSkillDuplicateSummary(discoveredAmbient);
        var distinctFailures = failures.Distinct(StringComparer.Ordinal).ToList();

        var evidence = new JsonObject
        {
            ["candidate_skill_name"] = candidate,
            ["transport"] = transport,
            ["projection_root"] = System.IO.Path.GetFullPath(projectionRoot),
            ["include_instructions_requested"] = false,
            ["include_instructions_effective"] = null,
            ["include_instructions_verification_method"] = "defense_in_depth_session_config",
            ["bundled_skills_disabled_requested"] = true,
            ["skills_list_method"] = "skills/list",
            ["discovery_force_reload"] = SkillsListRequestForcesReload(discoveryRequest),
            ["verification_force_reload"] = SkillsListRequestForcesReload(verificationRequest),
            ["discovered_ambient_skill_count"] = discoveredAmbient.Count,
            ["suppression_selector_count"] = selectors.Count,
            ["suppression_selectors"] = RunnerContracts.ToNodeArray(selectors),
            ["duplicate_names_present"] = duplicateSummary["duplicate_names_present"]!.DeepClone(),
            ["duplicate_names"] = duplicateSummary["duplicate_names"]!.DeepClone(),
            ["duplicate_names_multiple_roots_present"] = duplicateSummary["duplicate_names_multiple_roots_present"]!.DeepClone(),
            ["duplicate_names_multiple_roots"] = duplicateSummary["duplicate_names_multiple_roots"]!.DeepClone(),
            ["ambient_root_count"] = duplicateSummary["root_count"]!.DeepClone(),
            ["candidate_matches_count"] = candidateMatches.Count,
            ["candidate_state"] = candidateState,
            ["candidate_matches"] = RunnerContracts.ToNodeArray(candidateMatches),
            ["all_candidate_matches_disabled"] = candidateMatches.Count == 0 ? null : candidateState == "disabled",
            ["ambient_skill_paths_observed"] = RunnerContracts.ToStringArray(discoveredAmbient.Select(e => J.Str(e["path"])).Where(p => !string.IsNullOrWhiteSpace(p))),
            ["ambient_skills_discovered"] = RunnerContracts.ToNodeArray(discoveredAmbient),
            ["ambient_skills_verification"] = RunnerContracts.ToNodeArray(verificationAmbient),
            ["ambient_skill_effective_state"] = ambientState,
            ["newly_enabled_ambient_skills"] = RunnerContracts.ToNodeArray(newEnabledAmbient),
            ["runtime_access_observation"] = "unavailable",
            ["ambient_skill_accesses_detected"] = new JsonArray(),
            ["discovery_context"] = discoveryContext?.DeepClone(),
            ["behavioral_context"] = verificationContext?.DeepClone(),
            ["discovery_skills_list_request"] = discoveryRequest?.DeepClone(),
            ["discovery_skills_list_response"] = discoveryResponse?.DeepClone(),
            ["skills_list_request"] = verificationRequest?.DeepClone(),
            ["skills_list_response"] = verificationResponse?.DeepClone(),
            ["prompt_input_verification_method"] = promptInputMethod,
            ["prompt_input_catalog_suppressed"] = promptSuppressed,
            ["failures"] = RunnerContracts.ToStringArray(distinctFailures),
        };
        return new SkillIsolationObservation(evidence, distinctFailures);
    }

    internal static JsonObject CreateNativeSkillProbeContext(ResolvedExternalCommand command, Inputs inputs, IReadOnlyDictionary<string, string> environment,
        IReadOnlyList<string>? arguments, IReadOnlyList<JsonObject>? ambientSkillEntries, string purpose)
    {
        string? Value(string key) => environment.TryGetValue(key, out var value) ? value : null;
        var args = arguments ?? [];
        return new JsonObject
        {
            ["purpose"] = purpose,
            ["codex_executable"] = command.Source,
            ["process_file_name"] = command.FileName,
            ["process_prefix"] = RunnerContracts.ToStringArray(command.Prefix),
            ["working_directory"] = inputs.Run.WorkingDirectoryPath,
            ["physical_run_root"] = inputs.Run.RunRoot,
            ["physical_working_directory"] = inputs.Run.WorkingDirectoryPath,
            ["home"] = Value("HOME"),
            ["userprofile"] = Value("USERPROFILE"),
            ["codex_home"] = Value("CODEX_HOME"),
            ["temp"] = Value("TEMP"),
            ["tmp"] = Value("TMP"),
            ["filtered_environment_keys"] = RunnerContracts.ToStringArray(environment.Keys.Order(StringComparer.OrdinalIgnoreCase)),
            ["shell_environment_policy"] = "inherit=none",
            ["app_server_arguments"] = RunnerContracts.ToStringArray(args),
            ["per_skill_suppression_selector_count"] = (ambientSkillEntries ?? []).Count,
            ["native_skill_suppression_enabled"] = args.Any(a => a.StartsWith("skills.", StringComparison.Ordinal)),
        };
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best-effort cleanup of temporary Codex auth-scope or projection directories.
        }
    }

    [GeneratedRegex("^agentic-codex-auth-scope-[0-9a-f]{32}$", RegexOptions.CultureInvariant)]
    private static partial Regex AuthScopePattern();

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9._-]*$", RegexOptions.CultureInvariant)]
    private static partial Regex CandidateSkillNamePattern();

    [GeneratedRegex("(?i)available[- ]skills|<available_skills>|skills/list", RegexOptions.CultureInvariant)]
    private static partial Regex AvailableSkillsPattern();
}

/// <summary>Terse JSON readers for the native runners, matching the PowerShell <c>Get-JsonProperty</c> defaults.</summary>
internal static class J
{
    public static string Str(JsonNode? node) => PackageIntegrity.JsonText(node);

    public static bool Bool(JsonNode? node, bool fallback)
    {
        if (node is not JsonValue value) return fallback;
        if (value.TryGetValue<bool>(out var b)) return b;
        if (value.TryGetValue<string>(out var s) && bool.TryParse(s, out var parsed)) return parsed;
        if (value.TryGetValue<long>(out var n)) return n != 0;
        return fallback;
    }

    /// <summary>The elements of an array, or the node itself as a one-element list, as PowerShell's <c>@(...)</c> would.</summary>
    /// <summary>Deep-cloned elements as a new array.</summary>
    public static JsonArray Array(IEnumerable<JsonNode?> nodes) => new(nodes.Select(n => n?.DeepClone()).ToArray());

    public static List<JsonNode?> Items(JsonNode? node) => node switch
    {
        null => [],
        JsonArray array => [.. array],
        _ => [node],
    };

    public static long? Long(JsonNode? node)
    {
        if (node is not JsonValue value) return null;
        if (value.TryGetValue<long>(out var n)) return n;
        if (value.TryGetValue<double>(out var d)) return (long)d;
        if (value.TryGetValue<string>(out var s) && long.TryParse(s, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var parsed)) return parsed;
        return null;
    }
}
