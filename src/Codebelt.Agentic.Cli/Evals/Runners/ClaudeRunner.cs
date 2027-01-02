using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Agentic.Evals;

/// <summary>
/// Claude Code Eval Runner (Codebelt Reference harness). This is the only place where Claude Code CLI flags, environment
/// isolation and stream-json event parsing are defined. The runner owns one fresh, headless Claude Code session per eval
/// arm (<c>claude -p --output-format stream-json</c>), the same native non-interactive surface Anthropic's skill-creator
/// uses for its own <c>claude -p</c> evaluation runs.
/// </summary>
/// <remarks>
/// Each session authenticates with the Claude Code login the Eval Orchestrator already uses (the host Claude
/// configuration directory), so no credential has to be exported. <c>--safe-mode</c> disables every customization that
/// configuration carries (CLAUDE.md, user and project skills, plugins, hooks, MCP servers, agents, output styles) while
/// auth and model selection keep working, and <c>--setting-sources project,local</c> excludes user settings. Each arm
/// runs from a fresh physical projection outside the source repository and the prepared run, so its per-project session
/// state starts empty; the runner deletes that state with <c>claude purge</c> afterwards. HOME and the tool environment
/// stay isolated per arm. The with_skill candidate reaches the session only through its inlined entry point and staged
/// <c>skill/&lt;name&gt;/</c> copy. The exact model, session id, working directory, and the absence of the candidate and of
/// any host user skill in the native catalogue are verified from Claude Code's own stream-json events, never from
/// assistant text. <c>describe</c> and <c>preflight</c> are model-free.
/// </remarks>
internal sealed partial class ClaudeEvalRunner : NativeEvalRunner
{
    private const string Mechanism = "Runner-owned Claude Code headless session (claude -p --output-format stream-json): the runner starts one fresh foreground process with a runner-assigned --session-id and verifies the session, model, and working directory from the structured init/assistant/result events";
    private const string ProjectionPrefix = "agentic-claude-projection-";
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(2);

    // Optional documented credentials are passed through only when the harness itself was started with them; the
    // default is the harness's own login.
    private static readonly string[] AuthenticationVariables = ["ANTHROPIC_API_KEY", "CLAUDE_CODE_OAUTH_TOKEN"];
    private static readonly string[] RequiredHelpTokens = ["--print", "--output-format", "stream-json", "--verbose", "--model", "--session-id", "--permission-mode", "bypassPermissions", "--setting-sources", "--strict-mcp-config", "--safe-mode"];
    private static readonly string[] ConfigurationProfiles = ["isolated-default"];
    private static readonly string[] ToolProfiles = ["default"];

    public override string Name => "claude";

    /// <summary>The package-local <c>claude/reference.json</c> beside the shipped <c>cli/</c> directory.</summary>
    internal static string ReferencePath => Path.GetFileName(typeof(ClaudeEvalRunner).Assembly.Location) == "eval-runner.dll"
        ? Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "claude", "reference.json"))
        : Path.Combine(AppContext.BaseDirectory, "Evals", "Resources", "eval-runners", "claude", "reference.json");

    public override async Task<JsonObject> DescribeAsync(CancellationToken cancellationToken)
    {
        var descriptor = CreateDescriptor();
        RunnerContracts.AssertRunnerDescriptor(descriptor);
        descriptor["harness"] = new JsonObject { ["name"] = "Claude Code", ["version"] = await GetHarnessVersionAsync(cancellationToken).ConfigureAwait(false) };
        return descriptor;
    }

    public override async Task<JsonObject> PreflightAsync(RunnerInvocation invocation, CancellationToken cancellationToken)
    {
        var inputs = ResolveInputs(invocation);
        return await PreflightAsync(inputs.Run, inputs.Profile, execution: false, cancellationToken).ConfigureAwait(false);
    }

    protected override async Task<JsonObject> ExecuteArmAsync(RunnerInvocation invocation, CancellationToken cancellationToken)
    {
        var (run, profile) = ResolveInputs(invocation);
        RunnerContracts.AssertPhaseOneEvidenceWritable(run);
        var result = await ExecuteAsync(run, profile, cancellationToken).ConfigureAwait(false);
        RunnerContracts.AssertExecutionResult(result);
        return result;
    }

    internal static JsonObject CreateDescriptor()
    {
        var capabilities = new JsonObject
        {
            ["single_turn"] = "supported",
            // Later scripted turns continue the exact runner-assigned session with --resume <session-id>; every
            // turn's events must report that id.
            ["scripted_multi_turn_same_session"] = "conditional",
            ["fresh_context"] = "supported",
            ["isolated_home_config"] = "supported",
            ["isolated_working_directory"] = "supported",
            ["filesystem_confinement"] = "unsupported",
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
            ["native_skill_activation_evidence"] = "conditional",
            // Runner-owned transport: one fresh `claude -p` process per arm with a runner-assigned --session-id.
            // Terminal stream-json evidence proves the concrete session, model, cwd, and skill catalogue, so these
            // remain conditional until that evidence arrives.
            ["native_worker_delegation"] = "conditional",
            ["delegated_worker_full_capability"] = "conditional",
            ["delegated_worker_model_lock"] = "conditional",
            ["delegated_worker_working_directory"] = "conditional",
            ["delegated_worker_result_capture"] = "conditional",
            ["delegated_worker_capacity_signal"] = "conditional",
        };
        return new JsonObject
        {
            ["schema"] = EvalSchemas.Descriptor,
            ["protocol_version"] = EvalSchemas.Protocol,
            ["name"] = "claude",
            ["version"] = "0.13.3",
            ["platforms"] = new JsonArray("windows", "linux", "macos"),
            ["harness"] = new JsonObject { ["name"] = "Claude Code", ["version"] = "unavailable" },
            ["capabilities"] = capabilities,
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
            ["supported_telemetry"] = new JsonArray("transcript_event_capture", "token_telemetry", "cache_token_telemetry", "tool_call_telemetry", "command_evidence", "cost_telemetry", "native_skill_activation_evidence"),
            ["configuration_profiles"] = RunnerContracts.ToStringArray(ConfigurationProfiles),
            ["tool_profiles"] = RunnerContracts.ToStringArray(ToolProfiles),
        };
    }

    private static (ResolvedRunContract Run, ResolvedExecutionProfile Profile) ResolveInputs(RunnerInvocation invocation)
    {
        if (string.IsNullOrWhiteSpace(invocation.RunPath) || string.IsNullOrWhiteSpace(invocation.ProfilePath))
        {
            throw new InvalidOperationException("preflight and execute require --run and --profile.");
        }

        return (RunnerContracts.ResolveRunContract(invocation.RunPath, deferStagedDependencyValidation: true), RunnerContracts.ResolveExecutionProfile(invocation.ProfilePath));
    }

    private static async Task<string> GetHarnessVersionAsync(CancellationToken cancellationToken)
    {
        var command = RunnerEnvironment.ResolveExternalCommand("claude");
        return command is null ? "unavailable" : await RunnerEnvironment.GetExternalCommandVersionAsync(command, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    private static JsonObject ReadReference()
    {
        var path = ReferencePath;
        if (!File.Exists(path))
        {
            throw new InvalidOperationException($"Claude Code reference '{path}' is missing from the package-local Eval Runner tools.");
        }

        return EvalPaths.ReadJsonNode(path).AsObject();
    }

    private static string? GetCandidateSkillName(ResolvedRunContract run)
    {
        if (!run.CandidateSkillExposed || string.IsNullOrWhiteSpace(run.SkillDirectoryPath))
        {
            return null;
        }

        var skillName = Path.GetFileName(Path.GetFullPath(run.SkillDirectoryPath).TrimEnd('\\', '/'));
        if (!SkillNamePattern().IsMatch(skillName))
        {
            throw new InvalidOperationException($"Claude Code prepared candidate skill directory has an unsupported native skill name: '{skillName}'.");
        }

        return skillName;
    }

    private static async Task<string?> GetHelpTextAsync(ResolvedExternalCommand command, CancellationToken cancellationToken)
    {
        var environment = ProbeEnvironment.CreateProbeEnvironment();
        var work = Path.Combine(environment["TEMP"], "agentic-claude-help-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        try
        {
            var process = await RunnerEnvironment.InvokeProcessAsync(command.FileName, [.. command.Prefix, "--help"], work, environment,
                timeoutSeconds: 30, ownWindowsProcessTree: true, utf8Output: true, cancellationToken: cancellationToken).ConfigureAwait(false);
            return process.TimedOut || process.ExitCode != 0 ? null : process.Stdout + "\n" + process.Stderr;
        }
        finally
        {
            TryDeleteDirectory(work);
        }
    }

    /// <summary>The Claude Code configuration the harness itself runs with: an explicit CLAUDE_CONFIG_DIR, otherwise ~/.claude.</summary>
    private static string GetHostConfigDirectory()
    {
        var configured = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR");
        return !string.IsNullOrWhiteSpace(configured)
            ? Path.GetFullPath(configured)
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude");
    }

    private static IReadOnlyList<string> GetHostUserSkillNames(string configDirectory)
    {
        var skillsRoot = Path.Combine(configDirectory, "skills");
        return Directory.Exists(skillsRoot)
            ? Directory.EnumerateDirectories(skillsRoot).Select(d => Path.GetFileName(d)).ToList()
            : [];
    }

    private static string? GetSourceRepositoryRoot(string runRoot)
    {
        foreach (var start in new[] { runRoot, AppContext.BaseDirectory })
        {
            var current = Path.GetFullPath(start);
            while (!string.IsNullOrWhiteSpace(current))
            {
                if (Directory.Exists(Path.Combine(current, ".git")) || File.Exists(Path.Combine(current, ".git")))
                {
                    return current;
                }

                var parent = Path.GetDirectoryName(current);
                if (string.IsNullOrWhiteSpace(parent) || string.Equals(parent, current, StringComparison.OrdinalIgnoreCase))
                {
                    break;
                }

                current = parent;
            }
        }

        return null;
    }

    /// <summary>
    /// Chooses a writable projection parent outside the prepared run and the source repository, so the session never
    /// starts inside this checkout. Ancestor CLAUDE.md discovery is disabled by --safe-mode.
    /// </summary>
    private static (string? Path, List<string> Rejections) GetProjectionParent(ResolvedRunContract run)
    {
        var sourceRoot = GetSourceRepositoryRoot(run.RunRoot);
        var candidates = new List<string> { Path.GetFullPath(Path.GetTempPath()) };
        foreach (var folder in new[] { Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolder.CommonApplicationData })
        {
            var path = Environment.GetFolderPath(folder);
            if (!string.IsNullOrWhiteSpace(path)) candidates.Add(Path.GetFullPath(path));
        }

        var rejections = new List<string>();
        foreach (var candidate in candidates.Distinct(StringComparer.Ordinal))
        {
            if (sourceRoot is not null && EvalPaths.IsPathInside(sourceRoot, candidate)) { rejections.Add($"{candidate} is inside the source repository"); continue; }
            if (EvalPaths.IsPathInside(run.RunRoot, candidate)) { rejections.Add($"{candidate} is inside the prepared run"); continue; }
            if (!ProbeEnvironment.IsDirectoryWritable(candidate)) { rejections.Add($"{candidate} is not writable"); continue; }
            return (candidate, rejections);
        }

        return (null, rejections);
    }

    private static JsonObject GetCapabilityMap(ResolvedRunContract run)
    {
        var capabilities = (JsonObject)CreateDescriptor()["capabilities"]!.DeepClone();
        capabilities["candidate_skill_exposure"] = run.CandidateSkillExposed ? "supported" : "excluded";
        if (run.Interaction is not null) capabilities["scripted_multi_turn_same_session"] = "supported";
        return capabilities;
    }

    private static async Task<JsonObject> PreflightAsync(ResolvedRunContract run, ResolvedExecutionProfile profile, bool execution, CancellationToken cancellationToken)
    {
        var checks = new List<JsonObject>();
        var reasons = new List<string>();
        var warnings = new List<string>();
        var reference = ReadReference();
        var descriptor = CreateDescriptor();
        var version = await GetHarnessVersionAsync(cancellationToken).ConfigureAwait(false);
        descriptor["harness"] = new JsonObject { ["name"] = "Claude Code", ["version"] = version };

        if (!string.Equals(profile.Runner, "claude", StringComparison.Ordinal))
        {
            reasons.Add($"execution-profile.json selects '{profile.Runner}' rather than claude.");
        }
        else
        {
            checks.Add(RunnerContracts.CreatePreflightCheck("runner_selection", "passed", "The selected runner is claude."));
        }

        if (!ConfigurationProfiles.Contains(profile.ConfigurationProfile, StringComparer.Ordinal)) reasons.Add($"configuration_profile '{profile.ConfigurationProfile}' is not supported by claude.");
        if (!ToolProfiles.Contains(profile.ToolProfile, StringComparer.Ordinal)) reasons.Add($"tool_profile '{profile.ToolProfile}' is not supported by claude.");

        var selectorPattern = PackageIntegrity.JsonText(reference["model_selector_pattern"]);
        if (!Regex.IsMatch(profile.Model, selectorPattern, RegexOptions.CultureInvariant, RegexTimeout))
        {
            reasons.Add($"Claude Code model '{profile.Model}' is not a full Claude model id. Aliases such as 'opus' resolve to a moving target and cannot satisfy the exact model lock; pass a full id such as '{PackageIntegrity.JsonText(reference["model"])}'.");
        }
        else
        {
            checks.Add(RunnerContracts.CreatePreflightCheck("model_selector", "passed", profile.Model));
        }

        var effort = profile.ReasoningEffort;
        var efforts = (reference["reasoning_efforts"] as JsonArray ?? []).Select(n => PackageIntegrity.JsonText(n)).ToList();
        if (!string.IsNullOrWhiteSpace(effort) && !efforts.Contains(effort, StringComparer.Ordinal))
        {
            reasons.Add($"Claude Code effort '{effort}' is not one of: {string.Join(", ", efforts)}.");
        }

        if (run.Interaction?["turns"] is JsonArray turns)
        {
            foreach (var turn in turns.OfType<JsonObject>())
            {
                var source = PackageIntegrity.JsonText(turn["source"]);
                if (string.IsNullOrWhiteSpace(source)) continue;
                var sourcePath = EvalPaths.ResolveContainedPath(run.RunRoot, source, "interaction turn source", "File");
                if (EvalPaths.IsPathInside(run.WorkingDirectoryPath, sourcePath) || EvalPaths.IsPathInside(run.HomeDirectoryPath, sourcePath))
                {
                    reasons.Add($"Scripted turn source '{source}' lies inside the worker-visible repo/ or home/ and would expose a future turn early.");
                }
            }
        }

        var command = RunnerEnvironment.ResolveExternalCommand("claude");
        if (command is null)
        {
            reasons.Add("Claude Code CLI (claude) is not available on PATH.");
        }
        else
        {
            if (version == "unavailable") reasons.Add("Claude Code CLI did not report a version.");
            else checks.Add(RunnerContracts.CreatePreflightCheck("harness_version", "passed", version));

            var help = await GetHelpTextAsync(command, cancellationToken).ConfigureAwait(false);
            var required = RequiredHelpTokens.ToList();
            if (!string.IsNullOrWhiteSpace(effort)) required.Add("--effort");
            if (run.Interaction is not null) required.Add("--resume");
            var missing = help is null ? required : required.Where(t => !help.Contains(t, StringComparison.Ordinal)).ToList();
            if (missing.Count > 0) reasons.Add($"The installed Claude Code CLI does not advertise required headless options: {string.Join(", ", missing)}.");
            else checks.Add(RunnerContracts.CreatePreflightCheck("headless_surface", "passed", "claude --help advertises every required headless option."));
        }

        // Authentication is the harness's own Claude Code login. Whether that login is valid can only be proven by a
        // model call, so preflight checks the configuration exists and execution reports an auth failure as failed.
        var hostConfig = GetHostConfigDirectory();
        var environmentCredential = RunnerEnvironment.IsAnyEnvironmentVariablePresent(AuthenticationVariables);
        if (!Directory.Exists(hostConfig) && !environmentCredential)
        {
            reasons.Add($"Claude Code has no configuration for this user at '{hostConfig}'. Run the eval from a signed-in Claude Code harness (or sign in with `claude auth login`).");
        }
        else
        {
            checks.Add(RunnerContracts.CreatePreflightCheck("harness_login", "passed",
                $"Sessions use the harness's Claude Code login from '{hostConfig}'" + (environmentCredential ? "; a documented environment credential set on the harness is passed through." : ".")));
        }

        var parent = GetProjectionParent(run);
        if (parent.Path is null) reasons.Add($"No writable projection parent outside the source repository and prepared run is available: {string.Join("; ", parent.Rejections)}.");
        else checks.Add(RunnerContracts.CreatePreflightCheck("projection_parent", "passed", parent.Path));

        checks.Add(RunnerContracts.CreatePreflightCheck("candidate_skill_boundary", "passed",
            $"candidate_skill_exposed={(run.CandidateSkillExposed ? "True" : "False")}; --safe-mode disables every native skill, so the candidate reaches only the with_skill prompt and staged skill/ copy."));
        warnings.Add("Filesystem isolation is pragmatic: Claude Code runs with bypassPermissions inside the projection without an outer hard sandbox.");

        var readiness = new List<JsonObject>();
        if (RunnerEnvironment.FindStagedReadinessFailure(run, verifyFixture: true) is { } staged) readiness.Add(staged);
        if (readiness.Count == 0 && reasons.Count == 0 && !execution && run.Contract["prerequisites"] is not null)
        {
            var projection = CreateProjection(run);
            try
            {
                readiness = RunnerEnvironment.InvokeProjectedReadiness(projection.Run) ?? [];
            }
            finally
            {
                RemoveProjection(projection);
            }
        }

        RunnerEnvironment.AddReadinessFailureReasons(readiness, reasons);
        var document = RunnerContracts.CreatePreflightDocument(descriptor, profile, run, reasons.Count == 0, checks,
            ["claude -p --output-format stream-json", "runner-assigned --session-id", "harness Claude Code login", "--safe-mode", "--setting-sources project,local", "--strict-mcp-config", "fresh projection outside the source repository", "claude purge of per-arm session state", "prompt on stdin"],
            GetCapabilityMap(run), warnings, reasons);
        if (readiness.Count > 0) document["readiness"] = RunnerContracts.ToNodeArray(readiness.Select(r => (JsonObject)r.DeepClone()));
        return document;
    }

    private sealed record Projection(
        string Root,
        string Parent,
        string PhysicalWorkingDirectory,
        string PhysicalHomeDirectory,
        string ConfigDirectory,
        string? CandidateSkillName,
        IReadOnlyList<string> InitialLogicalFiles,
        ResolvedRunContract Run);

    private static void CopyTree(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        if (!Directory.Exists(source)) return;
        foreach (var entry in new DirectoryInfo(source).EnumerateFileSystemInfos("*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 }))
        {
            if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                throw new InvalidOperationException($"Claude Code projection refuses reparse-point input '{entry.FullName}'.");
            }

            var target = Path.Combine(destination, Path.GetRelativePath(source, entry.FullName));
            if (entry is DirectoryInfo)
            {
                Directory.CreateDirectory(target);
            }
            else
            {
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(entry.FullName, target, overwrite: true);
            }
        }
    }

    private static List<string> GetFileSet(string root) =>
        Directory.Exists(root)
            ? Directory.EnumerateFiles(root, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 })
                .Select(f => Path.GetRelativePath(root, f).Replace('\\', '/')).Order(StringComparer.Ordinal).ToList()
            : [];

    private static Projection CreateProjection(ResolvedRunContract run)
    {
        var parent = GetProjectionParent(run);
        if (parent.Path is null) throw new InvalidOperationException($"Claude Code could not select a clean projection parent: {string.Join("; ", parent.Rejections)}.");
        var root = Path.Combine(parent.Path, ProjectionPrefix + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var repo = Path.Combine(root, "repo");
            var home = Path.Combine(root, "home");
            CopyTree(run.WorkingDirectoryPath, repo);
            CopyTree(run.HomeDirectoryPath, home);
            var dependencies = Path.Combine(run.RunRoot, "dependencies");
            if (Directory.Exists(dependencies)) CopyTree(dependencies, Path.Combine(root, "dependencies"));
            var skillName = GetCandidateSkillName(run);
            if (skillName is not null && !EvalPaths.IsPathInside(dependencies, run.SkillDirectoryPath!))
            {
                CopyTree(run.SkillDirectoryPath!, Path.Combine(root, Path.GetRelativePath(run.RunRoot, run.SkillDirectoryPath!)));
            }

            return new Projection(root, parent.Path, repo, home, GetHostConfigDirectory(), skillName, GetFileSet(run.WorkingDirectoryPath),
                run with { RunRoot = root, WorkingDirectoryPath = repo, HomeDirectoryPath = home });
        }
        catch
        {
            TryDeleteDirectory(root);
            throw;
        }
    }

    /// <summary>Copies task output (changed, created, and deleted files) back to the logical repo.</summary>
    private static void SyncProjection(Projection projection, string logicalRepository)
    {
        // Git marks its object files read-only, and Windows neither overwrites nor deletes such files.
        EvalPaths.ClearReadOnlyAttributes(logicalRepository);
        foreach (var relative in projection.InitialLogicalFiles)
        {
            if (!File.Exists(Path.Combine(projection.PhysicalWorkingDirectory, relative)))
            {
                var logical = Path.Combine(logicalRepository, relative);
                if (File.Exists(logical)) File.Delete(logical);
            }
        }

        foreach (var relative in GetFileSet(projection.PhysicalWorkingDirectory))
        {
            var logical = Path.Combine(logicalRepository, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(logical)!);
            File.Copy(Path.Combine(projection.PhysicalWorkingDirectory, relative), logical, overwrite: true);
        }
    }

    private static void RemoveProjection(Projection projection)
    {
        var root = Path.GetFullPath(projection.Root);
        if (!EvalPaths.IsPathInside(projection.Parent, root) || !ProjectionNamePattern().IsMatch(Path.GetFileName(root)))
        {
            throw new InvalidOperationException($"Refusing to remove a Claude Code projection outside its validated parent: '{root}'.");
        }

        if (Directory.Exists(root))
        {
            EvalPaths.ClearReadOnlyAttributes(root);
            Directory.Delete(root, recursive: true);
        }
    }

    private static Dictionary<string, string> CreateEnvironment(Projection projection, ResolvedExecutionProfile profile)
    {
        var additional = new Dictionary<string, string>
        {
            ["CLAUDE_CONFIG_DIR"] = projection.ConfigDirectory,
            // Pins subagents spawned inside the arm to the same model, so the model lock covers the whole session rather
            // than only the primary loop.
            ["CLAUDE_CODE_SUBAGENT_MODEL"] = profile.Model,
            ["CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC"] = "1",
            ["DISABLE_AUTOUPDATER"] = "1",
        };
        var gitBash = Environment.GetEnvironmentVariable("CLAUDE_CODE_GIT_BASH_PATH");
        if (!string.IsNullOrWhiteSpace(gitBash)) additional["CLAUDE_CODE_GIT_BASH_PATH"] = gitBash;
        return RunnerEnvironment.CreateRunnerEnvironment(projection.Run, AuthenticationVariables, additional);
    }

    /// <summary>
    /// Deletes the per-arm project data (transcripts, tasks, file history, and the ~/.claude.json project entry) that the
    /// sessions wrote into the harness's Claude Code configuration. Model-free; failures are reported, not hidden.
    /// </summary>
    private static async Task<string> PurgeSessionAsync(Projection projection, Dictionary<string, string> environment)
    {
        try
        {
            var command = RunnerEnvironment.ResolveExternalCommand("claude") ?? throw new InvalidOperationException("Claude Code CLI (claude) is not available on PATH.");
            var process = await RunnerEnvironment.InvokeProcessAsync(command.FileName, [.. command.Prefix, "purge", projection.PhysicalWorkingDirectory, "--yes"], projection.Root, environment,
                timeoutSeconds: EvalSchemas.ClaudeSessionPurgeTimeoutSeconds, ownWindowsProcessTree: true, utf8Output: true).ConfigureAwait(false);
            if (process.TimedOut || process.ExitCode != 0) return $"failed: claude purge exited with {(process.TimedOut ? "timeout" : process.ExitCode?.ToString(System.Globalization.CultureInfo.InvariantCulture))}";
            return "purged";
        }
        catch (Exception ex)
        {
            return $"failed: {ex.Message}";
        }
    }

    internal static List<string> CreateCliArguments(ResolvedExecutionProfile profile, string sessionId, bool resume)
    {
        var arguments = new List<string> { "-p", "--output-format", "stream-json", "--verbose", "--model", profile.Model };
        arguments.AddRange(resume ? ["--resume", sessionId] : ["--session-id", sessionId]);
        arguments.AddRange(["--permission-mode", "bypassPermissions", "--safe-mode", "--setting-sources", "project,local", "--strict-mcp-config"]);
        if (!string.IsNullOrWhiteSpace(profile.ReasoningEffort)) arguments.AddRange(["--effort", profile.ReasoningEffort]);
        return arguments;
    }

    private static List<string> GetNameList(JsonNode? value) =>
        (value as JsonArray ?? [])
            .OfType<JsonNode>()
            .Select(ExtractName)
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .ToList();

    private static string ExtractName(JsonNode node)
    {
        if (node is JsonValue) return PackageIntegrity.JsonText(node);
        var name = PackageIntegrity.JsonText(node["name"]);
        return name.Length > 0 ? name : PackageIntegrity.JsonText(node["path"]);
    }

    internal sealed class EventStream
    {
        public List<string> ParseErrors { get; } = [];
        public List<JsonObject> Inits { get; } = [];
        public List<JsonObject> Results { get; } = [];
        public List<string> SessionIds { get; } = [];
        public List<string> AssistantModels { get; } = [];
        public int ToolCalls { get; set; }
        public int CliInvocations { get; set; }
        public List<JsonObject> Tools { get; } = [];
        public List<string> SkillActivations { get; } = [];
        public JsonObject EventCounts { get; } = [];
        public List<string> UnknownTypes { get; } = [];
    }

    internal static EventStream ReadEventStream(string text)
    {
        var parsed = RunnerContracts.ParseJsonLines(text);
        var state = new EventStream();
        state.ParseErrors.AddRange(parsed.Errors);
        foreach (var node in parsed.Events)
        {
            if (node is not JsonObject @event) continue;
            var type = PackageIntegrity.JsonText(@event["type"]);
            var subtype = PackageIntegrity.JsonText(@event["subtype"]);
            var key = string.IsNullOrWhiteSpace(subtype) ? type : $"{type}/{subtype}";
            state.EventCounts[key] = EvalPaths.ReadInt(state.EventCounts[key]) + 1;
            var eventSession = PackageIntegrity.JsonText(@event["session_id"]);
            if (!string.IsNullOrWhiteSpace(eventSession) && !state.SessionIds.Contains(eventSession, StringComparer.Ordinal)) state.SessionIds.Add(eventSession);
            switch (type)
            {
                case "system":
                    if (subtype == "init") state.Inits.Add(@event);
                    break;
                case "result":
                    state.Results.Add(@event);
                    break;
                case "assistant":
                    var message = @event["message"] as JsonObject;
                    var model = PackageIntegrity.JsonText(message?["model"]);
                    if (!string.IsNullOrWhiteSpace(model) && model != "<synthetic>" && !state.AssistantModels.Contains(model, StringComparer.Ordinal)) state.AssistantModels.Add(model);
                    foreach (var block in (message?["content"] as JsonArray ?? []).OfType<JsonObject>())
                    {
                        if (PackageIntegrity.JsonText(block["type"]) != "tool_use") continue;
                        state.ToolCalls++;
                        var toolName = PackageIntegrity.JsonText(block["name"]);
                        state.Tools.Add(new JsonObject { ["tool"] = toolName, ["subagent"] = !string.IsNullOrWhiteSpace(PackageIntegrity.JsonText(@event["parent_tool_use_id"])) });
                        if (AgenticCliEvidence.IsInvocation(PackageIntegrity.JsonText((block["input"] as JsonObject)?["command"]))) state.CliInvocations++;
                        if (toolName == "Skill")
                        {
                            var input = block["input"] as JsonObject;
                            var skill = PackageIntegrity.JsonText(input?["skill"]);
                            if (string.IsNullOrWhiteSpace(skill)) skill = PackageIntegrity.JsonText(input?["command"]);
                            if (!string.IsNullOrWhiteSpace(skill)) state.SkillActivations.Add(skill);
                        }
                    }

                    break;
                case "user" or "stream_event" or "rate_limit_event":
                    break;
                default:
                    if (!state.UnknownTypes.Contains(key, StringComparer.Ordinal)) state.UnknownTypes.Add(key);
                    break;
            }
        }

        return state;
    }

    /// <summary>Claude reports uncached input separately from cache reads and writes, so the total counts every billed input bucket plus output.</summary>
    internal static JsonObject? CreateTokenTelemetry(JsonObject? resultEvent)
    {
        if (resultEvent?["usage"] is not JsonObject usage) return null;
        if (usage["input_tokens"] is null || usage["output_tokens"] is null) return null;
        var input = ReadLong(usage["input_tokens"]);
        var output = ReadLong(usage["output_tokens"]);
        var cacheCreation = ReadLong(usage["cache_creation_input_tokens"]);
        var cacheRead = ReadLong(usage["cache_read_input_tokens"]);
        return new JsonObject
        {
            ["input_tokens"] = input,
            ["cache_creation_input_tokens"] = cacheCreation,
            ["cached_input_tokens"] = cacheRead,
            ["output_tokens"] = output,
            ["total_tokens"] = input + cacheCreation + cacheRead + output,
        };
    }

    private static long ReadLong(JsonNode? node)
    {
        if (node is JsonValue value && value.TryGetValue<long>(out var number)) return number;
        if (node is JsonValue d && d.TryGetValue<double>(out var real)) return (long)real;
        return long.TryParse(PackageIntegrity.JsonText(node), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var parsed) ? parsed : 0;
    }

    internal static async Task SaveTranscriptAsync(string evidenceDirectory, string stdout, string stderr, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(evidenceDirectory);
        // Session cleanup removes the other copy, so persist both streams before observing cancellation.
        await File.WriteAllTextAsync(Path.Combine(evidenceDirectory, "claude-events.jsonl"), stdout, EvalPaths.Utf8NoBom, CancellationToken.None).ConfigureAwait(false);
        await File.WriteAllTextAsync(Path.Combine(evidenceDirectory, "claude-stderr.txt"), stderr, EvalPaths.Utf8NoBom, CancellationToken.None).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
    }

    private static async Task<JsonObject> ExecuteAsync(ResolvedRunContract run, ResolvedExecutionProfile profile, CancellationToken cancellationToken)
    {
        var preflight = await PreflightAsync(run, profile, execution: true, cancellationToken).ConfigureAwait(false);
        var started = DateTime.UtcNow;
        var sessionId = Guid.NewGuid().ToString("D");
        var executionDescriptor = CreateDescriptor();
        executionDescriptor["harness"] = preflight["harness"]?.DeepClone();
        if (PackageIntegrity.JsonText(preflight["status"]) != "compatible")
        {
            var finished = DateTime.UtcNow;
            var reasons = (preflight["reasons"] as JsonArray ?? []).Select(n => PackageIntegrity.JsonText(n));
            return RunnerContracts.CreateExecutionResult(executionDescriptor, profile, run, "incompatible", finalResponseReason: "preflight_incompatible",
                startedUtc: started, finishedUtc: finished, durationSeconds: (finished - started).TotalSeconds,
                failure: RunnerContracts.CreateExecutionFailure("incompatible", string.Join("; ", reasons)), sessionId: sessionId,
                isolationCapabilities: [], isolationMechanisms: ["preflight-only"],
                evidence: new JsonObject { ["preflight"] = preflight, ["resume"] = false }, attemptCount: 1);
        }

        Projection? projection = null;
        Dictionary<string, string>? environment = null;
        JsonObject? result = null;
        try
        {
            projection = CreateProjection(run);
            var readiness = RunnerEnvironment.InvokeProjectedReadiness(projection.Run) ?? [];
            if (readiness.Any(r => PackageIntegrity.JsonText(r["status"]) != "ready"))
            {
                return RunnerEnvironment.CreateReadinessFailureResult(executionDescriptor, run, profile, readiness, sessionId, started);
            }

            environment = CreateEnvironment(projection, profile);
            var command = RunnerEnvironment.ResolveExternalCommand("claude") ?? throw new InvalidOperationException("Claude Code CLI (claude) is not available on PATH.");

            // Single-turn runs send prompt.md; scripted runs send each package turn in order, continuing the exact
            // runner-assigned session after turn 1.
            var turnTexts = run.Interaction?["turns"] is JsonArray scriptedTurns
                ? scriptedTurns.OfType<JsonObject>().Select(t => (string?)RunnerContracts.GetInteractionTurnText(t, run)).ToList()
                : [null];

            // timeout_seconds is a per-turn model deadline, matching the shared runner-child budget (turns x
            // timeout_seconds) and the other runners.
            var turnTimeoutSeconds = Math.Max(1, profile.TimeoutSeconds);
            var stdoutParts = new List<string>();
            var stderrParts = new List<string>();
            var turnRecords = new List<JsonObject>();
            RunnerProcessResult? firstProcess = null;
            RunnerProcessResult process = null!;
            for (var turnIndex = 0; turnIndex < turnTexts.Count; turnIndex++)
            {
                var inputBytes = turnTexts[turnIndex] is { } text ? EvalPaths.Utf8NoBom.GetBytes(text) : run.PromptBytes;
                var arguments = CreateCliArguments(profile, sessionId, resume: turnIndex > 0);
                process = await RunnerEnvironment.InvokeProcessAsync(command.FileName, [.. command.Prefix, .. arguments], projection.PhysicalWorkingDirectory, environment,
                    inputBytes, timeoutSeconds: turnTimeoutSeconds, progressContext: RunnerProgress.GetModelProgressContext("claude", "claude-cli"),
                    ownWindowsProcessTree: true, utf8Output: true, cancellationToken: cancellationToken).ConfigureAwait(false);
                firstProcess ??= process;
                stdoutParts.Add(process.Stdout.TrimEnd('\r', '\n'));
                stderrParts.Add(process.Stderr);
                var turnStream = ReadEventStream(process.Stdout);
                var turnResult = turnStream.Results.LastOrDefault();
                turnRecords.Add(new JsonObject
                {
                    ["sequence"] = (turnIndex * 2) + 1,
                    ["role"] = "user",
                    ["content_sha256"] = EvalPaths.Sha256Hex(inputBytes),
                    ["session_id"] = sessionId,
                    ["timestamp_utc"] = RunnerContracts.FormatUtcTimestamp(process.StartedUtc),
                });
                turnRecords.Add(new JsonObject
                {
                    ["sequence"] = (turnIndex * 2) + 2,
                    ["role"] = "assistant",
                    ["text"] = PackageIntegrity.JsonText(turnResult?["result"]),
                    ["session_id"] = PackageIntegrity.JsonText(turnResult?["session_id"]),
                    ["timestamp_utc"] = RunnerContracts.FormatUtcTimestamp(process.FinishedUtc),
                });
                var turnSucceeded = !process.TimedOut && process.ExitCode == 0 && turnResult is not null && !RunnerContracts.GetBool(turnResult, "is_error", false);
                if (!turnSucceeded) break;
            }

            var turnsCompleted = turnRecords.Count == turnTexts.Count * 2 && !process.TimedOut && process.ExitCode == 0;

            var allStdout = string.Join("\n", stdoutParts.Where(p => !string.IsNullOrEmpty(p))) + "\n";
            await SaveTranscriptAsync(Path.Combine(run.RunRoot, "evidence"), allStdout, string.Join("\n", stderrParts), cancellationToken).ConfigureAwait(false);
            const string transcriptPath = "evidence/claude-events.jsonl";
            var transcriptArtifact = RunnerContracts.CreateArtifactReference(run, transcriptPath, "run", "application/x-ndjson");
            var artifacts = new List<JsonObject> { transcriptArtifact, RunnerContracts.CreateArtifactReference(run, "evidence/claude-stderr.txt", "run", "text/plain; charset=utf-8") };

            var stream = ReadEventStream(allStdout);
            var warnings = new List<string>();
            warnings.AddRange(stream.ParseErrors.Select(e => $"Claude Code event parse error: {e}"));
            warnings.AddRange(stream.UnknownTypes.Select(u => $"Unknown Claude Code event '{u}' was preserved as a warning."));

            var model = profile.Model;
            var init = stream.Inits.FirstOrDefault();
            var resultEvent = stream.Results.LastOrDefault();
            var initModel = PackageIntegrity.JsonText(init?["model"]);
            var initCwd = PackageIntegrity.JsonText(init?["cwd"]);
            var skills = GetNameList(init?["skills"]);
            var plugins = GetNameList(init?["plugins"]);
            var mcpServers = GetNameList(init?["mcp_servers"]);
            var candidate = run.CandidateSkillName;
            var nativeNames = skills.Concat(plugins).ToList();
            var candidateListed = !string.IsNullOrWhiteSpace(candidate) && nativeNames.Any(n => n == candidate || n.EndsWith(":" + candidate, StringComparison.Ordinal));
            // Host user skills (this repository syncs its skills into ~/.claude/skills) must be suppressed by
            // --safe-mode in both arms.
            var ambientSkills = GetHostUserSkillNames(projection.ConfigDirectory).Where(n => nativeNames.Contains(n, StringComparer.Ordinal)).ToList();
            if (plugins.Count > 0) warnings.Add($"Claude Code reported plugins despite --safe-mode (managed policy): {string.Join(", ", plugins)}.");
            if (mcpServers.Count > 0) warnings.Add($"Claude Code reported MCP servers despite --safe-mode and --strict-mcp-config (managed policy): {string.Join(", ", mcpServers)}.");

            var incompatible = new List<string>();
            if (stream.ParseErrors.Count > 0) incompatible.Add("Claude Code did not produce a complete structured stream-json event stream.");
            if (init is null)
            {
                incompatible.Add("Claude Code did not emit a system/init event.");
            }
            else
            {
                if (initModel != model) incompatible.Add($"Claude Code init reported model '{initModel}' instead of the requested '{model}'.");
                if (!RunnerContracts.IsExactObservedPath(projection.PhysicalWorkingDirectory, initCwd)) incompatible.Add($"Claude Code init reported cwd '{initCwd}' instead of the projected working directory.");
                if (candidateListed) incompatible.Add($"The {run.Mode} Claude Code session listed the candidate skill '{candidate}' natively; only the staged package copy may expose it.");
                if (ambientSkills.Count > 0) incompatible.Add($"The Claude Code session listed host user skills despite --safe-mode: {string.Join(", ", ambientSkills)}.");
                if (init["safe_mode"] is JsonValue safeMode && safeMode.TryGetValue<bool>(out var active) && !active) incompatible.Add("The Claude Code init event reported that safe mode was not active.");
            }

            if (stream.SessionIds.Any(s => s != sessionId)) incompatible.Add($"Claude Code events reported a session other than the runner-assigned '{sessionId}'.");
            var foreignModels = stream.AssistantModels.Where(m => m != model).ToList();
            if (foreignModels.Count > 0) incompatible.Add($"Claude Code assistant messages used models other than '{model}': {string.Join(", ", foreignModels)}.");

            var resultSubtype = PackageIntegrity.JsonText(resultEvent?["subtype"]);
            var resultIsError = RunnerContracts.GetBool(resultEvent, "is_error", false);
            string? finalText = PackageIntegrity.JsonText(resultEvent?["result"]);
            var status = "completed";
            string? reason = null;
            JsonObject? failure = null;
            int? exitStatus = process.TimedOut ? null : process.ExitCode;
            var exitText = process.ExitCode?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty;
            if (process.TimedOut)
            {
                status = "timed_out"; reason = "claude_timeout"; failure = RunnerContracts.CreateExecutionFailure("timed_out", "Claude Code did not finish before timeout_seconds.");
            }
            else if (incompatible.Count > 0)
            {
                status = "incompatible"; reason = "native_interaction_incompatible"; failure = RunnerContracts.CreateExecutionFailure("native_interaction_incompatible", string.Join(' ', incompatible));
            }
            else if (resultEvent is null)
            {
                status = "failed"; reason = "claude_failure"; failure = RunnerContracts.CreateExecutionFailure("claude_failure", $"Claude Code exited with code {exitText} without a terminal result event.");
            }
            else if (process.ExitCode != 0 || resultIsError || resultSubtype != "success")
            {
                status = "failed"; reason = "claude_failure";
                failure = RunnerContracts.CreateExecutionFailure("claude_failure", $"Claude Code result subtype '{resultSubtype}' (is_error={(resultIsError ? "True" : "False")}, exit={exitText}). {finalText}".Trim());
            }
            else if (!turnsCompleted)
            {
                status = "failed"; reason = "claude_failure"; failure = RunnerContracts.CreateExecutionFailure("claude_failure", $"Claude Code completed {turnRecords.Count / 2} of {turnTexts.Count} scripted turns.");
            }
            else if (string.IsNullOrWhiteSpace(finalText))
            {
                reason = "claude_did_not_return_final_response"; warnings.Add("Claude Code completed without a text result.");
            }

            if (status != "completed") finalText = null;

            var tokens = CreateTokenTelemetry(resultEvent);
            var cost = resultEvent?["total_cost_usd"];
            var telemetry = new JsonObject
            {
                ["transcript"] = RunnerContracts.CreateAvailableMetric(new JsonObject { ["artifact"] = transcriptPath, ["complete"] = resultEvent is not null }),
                ["tokens"] = tokens is null ? RunnerContracts.CreateUnavailableMetric("claude_did_not_expose_usage") : RunnerContracts.CreateAvailableMetric(tokens),
                ["tool_calls"] = RunnerContracts.CreateAvailableMetric(stream.ToolCalls),
                ["cost"] = cost is null ? RunnerContracts.CreateUnavailableMetric("claude_did_not_expose_cost") : RunnerContracts.CreateAvailableMetric(cost.DeepClone()),
            };
            var terminalCapture = status == "completed" && resultEvent is not null && !process.TimedOut;
            var evidence = new JsonObject
            {
                ["execution_paths"] = new JsonObject
                {
                    ["logical_working_directory"] = run.WorkingDirectoryPath,
                    ["logical_home_directory"] = run.HomeDirectoryPath,
                    ["physical_working_directory"] = projection.PhysicalWorkingDirectory,
                    ["physical_home_directory"] = projection.PhysicalHomeDirectory,
                    ["claude_config_directory"] = projection.ConfigDirectory,
                    ["projection_parent"] = projection.Parent,
                    ["projection_cleanup"] = "pending",
                },
                ["event_counts"] = stream.EventCounts,
                ["commands"] = RunnerContracts.ToNodeArray(stream.Tools),
                [AgenticCliEvidence.Key] = AgenticCliEvidence.Observe(projection.PhysicalHomeDirectory, stream.CliInvocations),
                ["observed_session_ids"] = RunnerContracts.ToStringArray(stream.SessionIds),
                ["prompt_first_input"] = true,
                ["resume"] = false,
                ["model_argument"] = model,
                ["observed_model"] = initModel,
                ["observed_models"] = RunnerContracts.ToStringArray(stream.AssistantModels),
                ["claude_code_version"] = init?["claude_code_version"] is { } cv ? PackageIntegrity.JsonText(cv) : PackageIntegrity.JsonText(preflight["harness"]?["version"]),
                ["permission_mode"] = PackageIntegrity.JsonText(init?["permissionMode"]),
                ["api_key_source"] = PackageIntegrity.JsonText(init?["apiKeySource"]),
                ["native_skills"] = RunnerContracts.ToStringArray(skills),
                ["native_plugins"] = RunnerContracts.ToStringArray(plugins),
                ["native_mcp_servers"] = RunnerContracts.ToStringArray(mcpServers),
                ["native_skill_activations"] = RunnerContracts.ToStringArray(stream.SkillActivations),
                ["claude_configuration"] = new JsonObject
                {
                    ["source"] = "harness_login",
                    ["config_directory"] = projection.ConfigDirectory,
                    ["customizations"] = "disabled_by_safe_mode",
                    ["setting_sources"] = "project,local",
                    ["session_data_cleanup"] = "pending",
                },
                ["candidate_skill_exposure"] = new JsonObject
                {
                    ["exposed"] = run.CandidateSkillExposed,
                    ["mechanism"] = run.CandidateSkillExposed ? "inlined entry point plus staged skill/<name>/ copy" : "excluded",
                    ["listed_in_native_catalogue"] = candidateListed,
                    ["ambient_host_skills_listed"] = RunnerContracts.ToStringArray(ambientSkills),
                },
                ["result"] = new JsonObject
                {
                    ["subtype"] = resultSubtype,
                    ["is_error"] = resultIsError,
                    ["num_turns"] = resultEvent?["num_turns"]?.DeepClone(),
                    ["duration_ms"] = resultEvent?["duration_ms"]?.DeepClone(),
                    ["duration_api_ms"] = resultEvent?["duration_api_ms"]?.DeepClone(),
                },
                ["preflight"] = preflight,
                ["capture"] = new JsonObject
                {
                    ["source"] = "harness_native_transport",
                    ["terminal"] = terminalCapture,
                    ["worker_authored"] = false,
                    ["artifact"] = transcriptPath,
                    ["sha256"] = PackageIntegrity.JsonText(transcriptArtifact["sha256"]),
                },
                ["delegation"] = new JsonObject
                {
                    ["dispatch_owner"] = "runner",
                    ["mechanism"] = Mechanism,
                    ["worker_session_id"] = sessionId,
                    ["observed_model"] = string.IsNullOrWhiteSpace(initModel) ? model : initModel,
                    ["observed_working_directory"] = string.IsNullOrWhiteSpace(initCwd) ? projection.PhysicalWorkingDirectory : initCwd,
                    ["observed_home"] = projection.PhysicalHomeDirectory,
                    ["effective_claude_config_dir"] = projection.ConfigDirectory,
                    ["fresh_worker"] = true,
                    ["home_config_isolated"] = true,
                    ["prompt_fidelity"] = true,
                    ["prompt_sha256"] = run.PromptHash,
                    ["terminal_result_capture"] = terminalCapture,
                    ["paired_arm_visible"] = false,
                    ["grading_material_visible"] = false,
                    ["nested_model_execution"] = false,
                    ["model_execution_count"] = 1,
                },
            };
            if (status == "incompatible") evidence["native_worker_evidence_failures"] = new JsonArray("native_interaction_incompatible");
            if (run.Interaction is not null)
            {
                evidence["interaction"] = new JsonObject
                {
                    ["schema"] = EvalSchemas.Interaction,
                    ["mode"] = "scripted",
                    ["same_session"] = terminalCapture,
                    ["session_id"] = sessionId,
                    ["turns"] = RunnerContracts.ToNodeArray(turnRecords),
                    ["final_response_sequence"] = turnRecords.Count,
                    ["transport"] = "claude-print-exact-session-resume",
                };
            }

            if (readiness.Count > 0) evidence["readiness"] = RunnerContracts.ToNodeArray(readiness);
            var startedUtc = firstProcess!.StartedUtc;
            var finishedUtc = process.FinishedUtc;
            var resolvedConfiguration = string.IsNullOrWhiteSpace(initModel)
                ? new JsonObject { ["status"] = "unavailable", ["reason"] = "Claude Code did not emit an init event reporting the executed model." }
                : new JsonObject { ["status"] = "resolved", ["reason"] = "Claude Code reported the executed model in its stream-json init event.", ["model"] = initModel, ["reasoning_effort"] = profile.ReasoningEffort };
            result = RunnerContracts.CreateExecutionResult(executionDescriptor, profile, run, status, finalText, reason, startedUtc, finishedUtc, (finishedUtc - startedUtc).TotalSeconds,
                exitStatus, failure, sessionId, GetCapabilityMap(run),
                ["claude -p --output-format stream-json", "runner-assigned --session-id", "harness Claude Code login", "--safe-mode (no CLAUDE.md, skills, plugins, hooks, MCP, agents)", "--setting-sources project,local", "--strict-mcp-config", "fresh projection outside the source repository", "isolated HOME and tool environment", "claude purge of per-arm session state", "CLAUDE_CODE_SUBAGENT_MODEL pinned to the requested model", "prompt on stdin", "pragmatic process/environment isolation without hard filesystem confinement"],
                resolvedConfiguration, telemetry, artifacts, warnings, evidence: evidence, attemptCount: 1);
            return result;
        }
        finally
        {
            if (projection is not null)
            {
                try
                {
                    if (environment is not null && !RunnerContracts.IsGraderRun(run)) SyncProjection(projection, run.WorkingDirectoryPath);
                }
                finally
                {
                    if (environment is not null)
                    {
                        var purge = await PurgeSessionAsync(projection, environment).ConfigureAwait(false);
                        if (result?["evidence"]?["claude_configuration"] is JsonObject configuration)
                        {
                            configuration["session_data_cleanup"] = purge;
                            if (purge != "purged")
                            {
                                var warning = $"Per-arm Claude Code session data was not removed from the harness configuration ({purge}).";
                                if (result["warnings"] is JsonArray warnings) warnings.Add(warning);
                                else result["warnings"] = new JsonArray(warning);
                            }
                        }
                    }

                    RemoveProjection(projection);
                    if (result?["evidence"]?["execution_paths"] is JsonObject paths) paths["projection_cleanup"] = "removed";
                }
            }
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best-effort cleanup of temporary Claude projection or scratch directories.
        }
    }

    [GeneratedRegex("^[a-z0-9][a-z0-9-]*$", RegexOptions.CultureInvariant)]
    private static partial Regex SkillNamePattern();

    [GeneratedRegex("^agentic-claude-projection-[0-9a-f]+$", RegexOptions.CultureInvariant)]
    private static partial Regex ProjectionNamePattern();
}
