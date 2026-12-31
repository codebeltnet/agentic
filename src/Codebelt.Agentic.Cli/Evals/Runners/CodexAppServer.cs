using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Agentic.Evals;

/// <summary>Codex app-server JSON-RPC transport, native skill probes and the physical execution projection.</summary>
internal sealed partial class CodexEvalRunner
{
    private static readonly UTF8Encoding Utf8NoBom = new(false);

    private static JsonObject CreateInitializeRequest() => new()
    {
        ["jsonrpc"] = "2.0",
        ["id"] = 1,
        ["method"] = "initialize",
        ["params"] = new JsonObject
        {
            ["clientInfo"] = new JsonObject { ["name"] = "codebelt-agentic-eval-runner", ["title"] = "Codebelt Eval Runner", ["version"] = "0.9.1" },
            ["capabilities"] = new JsonObject { ["experimentalApi"] = true },
        },
    };

    private static JsonObject CreateSkillsListRequest(int id, ResolvedRunContract run) => new()
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id,
        ["method"] = "skills/list",
        ["params"] = new JsonObject { ["cwds"] = new JsonArray(run.WorkingDirectoryPath), ["forceReload"] = true },
    };

    private static List<string> CreateAppServerArguments(ResolvedExternalCommand command, ResolvedRunContract run, IReadOnlyList<JsonObject> ambientSkillEntries, bool includeNativeSkillSuppression)
    {
        var arguments = new List<string>(command.Prefix) { "app-server", "--strict-config", "--stdio" };
        AddSessionConfigArguments(arguments, run.CandidateSkillName, ambientSkillEntries, includeShellEnvironmentPolicy: true, includeNativeSkillSuppression: includeNativeSkillSuppression);
        return arguments;
    }

    /// <summary>
    /// One owned app-server process speaking newline-delimited JSON-RPC over stdio. Reads honour a mutable deadline and,
    /// when progress is enabled, emit heartbeats carrying only safe protocol activity metadata (event and byte counts,
    /// elapsed and remaining time), never JSON-RPC content or model text.
    /// </summary>
    private sealed class AppServerChannel : IDisposable
    {
        private readonly OwnedProcessHandle _process;
        private readonly bool _probe;
        private readonly RunnerModelProgressContext? _progress;
        private readonly double _heartbeatSeconds;
        private readonly CancellationToken _cancellationToken;
        private StreamWriter? _writer;
        private StreamReader? _reader;
        private Task<string>? _stderrTask;
        private int? _pid;
        private int _protocolEvents;
        private long _protocolBytes;
        private DateTime? _lastProtocolActivityUtc;
        private DateTime _lastHeartbeatUtc;

        public AppServerChannel(ResolvedExternalCommand command, IReadOnlyList<string> arguments, string workingDirectory, IReadOnlyDictionary<string, string> environment,
            bool probe, RunnerModelProgressContext? progress, CancellationToken cancellationToken)
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = command.FileName,
                WorkingDirectory = workingDirectory,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardInputEncoding = Utf8NoBom,
                StandardOutputEncoding = Utf8NoBom,
                StandardErrorEncoding = Utf8NoBom,
            };
            foreach (var argument in arguments) startInfo.ArgumentList.Add(argument);
            startInfo.Environment.Clear();
            foreach (var pair in environment) startInfo.Environment[pair.Key] = pair.Value;
            _process = new OwnedProcessHandle(startInfo, ownWindowsProcessTree: true);
            _probe = probe;
            _progress = progress is { Enabled: true } ? progress : null;
            _heartbeatSeconds = progress?.HeartbeatSeconds is > 0 ? progress.HeartbeatSeconds.Value : RunnerProgress.GetHeartbeatIntervalSeconds();
            _cancellationToken = cancellationToken;
            Started = DateTime.UtcNow;
            _lastHeartbeatUtc = Started;
            Deadline = Started;
        }

        public DateTime Started { get; }
        public DateTime Deadline { get; set; }
        public string DeadlineKind { get; set; } = string.Empty;
        public bool ProcessStarted { get; private set; }
        public List<string> Events { get; } = [];
        public List<string> SentMethods { get; } = [];
        public List<string> ReceivedMethods { get; } = [];
        public Action<JsonNode>? OnModelRerouted { get; set; }

        public void Start(string failureMessage)
        {
            if (!_process.Start()) throw new InvalidOperationException(failureMessage);
            ProcessStarted = true;
            try
            {
                _pid = _process.Id;
            }
            catch (InvalidOperationException)
            {
                // Process may have exited before its PID could be observed.
            }

            _writer = _process.StandardInput;
            _reader = _process.StandardOutput;
            _stderrTask = _process.StandardError.ReadToEndAsync(CancellationToken.None);
        }

        public void EmitProgress(string state, string? detail)
        {
            if (_progress is null) return;
            var now = DateTime.UtcNow;
            var elapsed = Math.Max(0.0, (now - Started).TotalSeconds);
            var remaining = Math.Max(0.0, (Deadline - now).TotalSeconds);
            var fields = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["runner"] = _progress.Runner,
                ["state"] = state,
                ["origin"] = "child",
                ["phase"] = string.IsNullOrWhiteSpace(_progress.Phase) ? "codex-app-server" : _progress.Phase,
                ["elapsed"] = RunnerProgress.FormatElapsed(elapsed),
                ["elapsedSeconds"] = Math.Round(elapsed, 3),
                ["timeoutRemaining"] = RunnerProgress.FormatElapsed(remaining),
                ["timeoutRemainingSeconds"] = Math.Round(remaining, 3),
                ["stdoutEvents"] = _protocolEvents,
                ["stdoutBytes"] = _protocolBytes,
            };
            if (!string.IsNullOrWhiteSpace(_progress.Worker)) fields["worker"] = _progress.Worker;
            if (_pid is not null) fields["pid"] = _pid;
            if (_lastProtocolActivityUtc is { } last)
            {
                var age = Math.Max(0.0, (now - last).TotalSeconds);
                fields["lastActivity"] = RunnerProgress.FormatElapsed(age);
                fields["lastActivitySeconds"] = Math.Round(age, 3);
            }

            if (!string.IsNullOrWhiteSpace(detail)) fields["detail"] = detail;
            RunnerProgress.Write(fields, _progress.LogPath, _progress.Channel);
            _lastHeartbeatUtc = now;
        }

        public void Write(JsonObject message)
        {
            var method = J.Str(message["method"]);
            if (!string.IsNullOrWhiteSpace(method)) SentMethods.Add(method);
            _writer!.WriteLine(message.ToJsonString(EvalPaths.CompactJson));
            _writer.Flush();
        }

        private TimeoutException CreateTimeout() => _probe
            ? new TimeoutException("Codex app-server skills/list probe timed out.")
            : new TimeoutException($"Codex app-server {DeadlineKind} deadline expired at {Deadline:o}.");

        public async Task<JsonNode> ReadAsync()
        {
            var readTask = _reader!.ReadLineAsync(CancellationToken.None).AsTask();
            var slice = TimeSpan.FromMilliseconds(Math.Max(50, Math.Min(5000, Math.Ceiling(_heartbeatSeconds * 1000))));
            while (!readTask.IsCompleted)
            {
                var remaining = Deadline - DateTime.UtcNow;
                if (remaining <= TimeSpan.Zero) throw CreateTimeout();
                var wait = _progress is null || remaining < slice ? remaining : slice;
                if (wait < TimeSpan.FromMilliseconds(1)) wait = TimeSpan.FromMilliseconds(1);
                if (await Task.WhenAny(readTask, Task.Delay(wait, _cancellationToken)).ConfigureAwait(false) == readTask) break;
                _cancellationToken.ThrowIfCancellationRequested();
                if (_progress is not null && (DateTime.UtcNow - _lastHeartbeatUtc).TotalSeconds >= _heartbeatSeconds) EmitProgress("running", null);
            }

            var line = await readTask.ConfigureAwait(false)
                ?? throw new EndOfStreamException(_probe
                    ? "Codex app-server closed stdout before the expected skills/list response."
                    : "Codex app-server closed stdout before the expected response.");
            Events.Add(line);
            _protocolEvents++;
            _protocolBytes += Utf8NoBom.GetByteCount(line);
            _lastProtocolActivityUtc = DateTime.UtcNow;
            JsonNode? message;
            try
            {
                message = JsonNode.Parse(line);
            }
            catch (System.Text.Json.JsonException ex)
            {
                throw new FormatException(_probe
                    ? $"Codex app-server emitted malformed JSON during skills/list probe: {ex.Message}"
                    : $"Codex app-server emitted malformed JSON: {ex.Message}");
            }

            if (message is null) throw new FormatException("Codex app-server emitted malformed JSON: null message.");
            if (_probe)
            {
                var method = J.Str(message["method"]);
                if (!string.IsNullOrWhiteSpace(method)) ReceivedMethods.Add(method);
            }

            return message;
        }

        public async Task<JsonNode> WaitForResponseAsync(int expectedId, string operation, bool allowError = false)
        {
            while (true)
            {
                var message = await ReadAsync().ConfigureAwait(false);
                var messageId = message["id"];
                var method = J.Str(message["method"]);
                if (!string.IsNullOrWhiteSpace(method) && messageId is not null)
                {
                    throw new InvalidOperationException(_probe
                        ? $"Codex app-server requested unsupported interactive method '{method}' during {operation}."
                        : $"Codex app-server requested unsupported interactive method '{method}'.");
                }

                if (!_probe && method == "model/rerouted")
                {
                    OnModelRerouted?.Invoke(message);
                    continue;
                }

                if (messageId is null || J.Long(messageId) != expectedId) continue;
                if (message["error"] is { } error && !allowError)
                {
                    var errorMessage = error["message"] is { } text ? J.Str(text) : error.ToJsonString(EvalPaths.CompactJson);
                    throw new InvalidOperationException($"Codex app-server {operation} failed: {errorMessage}");
                }

                return message;
            }
        }

        /// <summary>Closes stdin, stops the owned tree and drains stderr within a bounded grace.</summary>
        public (int? ExitCode, string Stderr, string? CleanupError) Close(string stderrGraceMessage)
        {
            int? exitCode = null;
            string? cleanupError = null;
            try
            {
                _writer?.Close();
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
                // Stdin pipe may already be closed or broken when the app-server exits early.
            }

            if (ProcessStarted)
            {
                try
                {
                    if (!_process.HasExited) _ = _process.WaitForExit(2000);
                    _process.StopOwned(5000);
                    if (_process.HasExited) exitCode = _process.ExitCode;
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or IOException)
                {
                    cleanupError = ex.Message;
                }
            }

            var stderr = string.Empty;
            if (_stderrTask is not null)
            {
                // A descendant that inherits stderr can keep this task open after the app-server has been terminated.
                // Drain only within the shared finite cleanup grace.
                try
                {
                    stderr = _stderrTask.Wait(5000, CancellationToken.None) ? _stderrTask.Result : stderrGraceMessage;
                }
                catch (AggregateException ex)
                {
                    stderr = ex.GetBaseException().Message;
                }
            }

            return (exitCode, stderr, cleanupError);
        }

        public void Dispose() => _process.Dispose();
    }

    internal sealed record SkillsListProbe(
        bool Available,
        string Detail,
        bool TimedOut,
        int? ExitCode,
        string Stderr,
        string RawStdout,
        IReadOnlyList<string> Arguments,
        JsonObject Context,
        IReadOnlyList<string> SentMethods,
        IReadOnlyList<string> ReceivedMethods,
        JsonObject? InitializeRequest,
        JsonNode? InitializeResponse,
        JsonObject? SkillsListRequest,
        JsonNode? SkillsListResponse);

    private static async Task<SkillsListProbe> InvokeSkillsListProbeAsync(ResolvedExternalCommand command, Inputs inputs, IReadOnlyDictionary<string, string> environment,
        IReadOnlyList<JsonObject> ambientSkillEntries, bool includeNativeSkillSuppression, string purpose, int timeoutSeconds, CancellationToken cancellationToken)
    {
        var arguments = CreateAppServerArguments(command, inputs.Run, ambientSkillEntries, includeNativeSkillSuppression);
        using var channel = new AppServerChannel(command, arguments, inputs.Run.WorkingDirectoryPath, environment, probe: true, progress: null, cancellationToken);
        channel.Deadline = channel.Started.AddSeconds(Math.Max(1, timeoutSeconds));
        var timedOut = false;
        string? failure = null;
        JsonObject? initializeRequest = null;
        JsonNode? initializeResponse = null;
        JsonObject? skillsListRequest = null;
        JsonNode? skillsListResponse = null;
        int? exitCode;
        string stderr;
        try
        {
            channel.Start("Could not start Codex app-server skills/list probe.");
            initializeRequest = CreateInitializeRequest();
            channel.Write(initializeRequest);
            initializeResponse = await channel.WaitForResponseAsync(1, "initialize").ConfigureAwait(false);
            channel.Write(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = "initialized" });
            skillsListRequest = CreateSkillsListRequest(2, inputs.Run);
            channel.Write(skillsListRequest);
            skillsListResponse = await channel.WaitForResponseAsync(2, "skills/list").ConfigureAwait(false);
        }
        catch (TimeoutException ex)
        {
            timedOut = true;
            failure = ex.Message;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            failure = ex.Message;
        }
        finally
        {
            var closed = channel.Close("Codex app-server skills/list probe stderr drain exceeded bounded cleanup grace.");
            exitCode = closed.ExitCode;
            stderr = closed.Stderr;
            if (closed.CleanupError is not null)
            {
                failure = string.Join(' ', new[] { failure, $"Codex {purpose} probe process cleanup failed: {closed.CleanupError}" }.Where(s => !string.IsNullOrEmpty(s)));
            }
        }

        var available = !timedOut && string.IsNullOrWhiteSpace(failure) && initializeResponse is not null && skillsListResponse is not null;
        return new SkillsListProbe(
            available,
            available ? $"Codex app-server {purpose} skills/list probe completed." : $"Codex app-server {purpose} skills/list probe failed: {failure}",
            timedOut,
            exitCode,
            stderr,
            string.Join("\n", channel.Events),
            arguments,
            CreateNativeSkillProbeContext(command, inputs, environment, arguments, ambientSkillEntries, purpose),
            channel.SentMethods,
            channel.ReceivedMethods,
            initializeRequest,
            initializeResponse,
            skillsListRequest,
            skillsListResponse);
    }

    internal static List<JsonObject> CreateNativeSkillSuppressionSelectors(IReadOnlyList<JsonObject> ambientSkillEntries) =>
        ambientSkillEntries.Select((entry, index) => CreateSkillSuppressionSelector(entry, index)).ToList();

    internal sealed record NativeSkillDiscovery(bool Available, string Detail, SkillsListProbe Probe, List<JsonObject> Entries, List<JsonObject> AmbientSkills, List<string> Failures);

    private static async Task<NativeSkillDiscovery> InvokeNativeSkillDiscoveryProbeAsync(ResolvedExternalCommand command, Inputs inputs, IReadOnlyDictionary<string, string> environment,
        int timeoutSeconds, CancellationToken cancellationToken)
    {
        var probe = await InvokeSkillsListProbeAsync(command, inputs, environment, [], includeNativeSkillSuppression: false, "discovery", timeoutSeconds, cancellationToken).ConfigureAwait(false);
        if (!probe.Available)
        {
            return new NativeSkillDiscovery(false, probe.Detail, probe, [], [], ["native_skill_discovery_probe_failed"]);
        }

        var parsed = ParseSkillsListResponse(probe.SkillsListResponse, inputs.Run.RunRoot, "discovery");
        var ambient = GetAmbientSkillEntries(parsed.Entries);
        var failures = parsed.Failures;
        return new NativeSkillDiscovery(
            failures.Count == 0,
            failures.Count == 0 ? $"Codex app-server discovery returned {ambient.Count} ambient native skill entries." : $"Codex app-server discovery failed: {string.Join(", ", failures)}.",
            probe,
            parsed.Entries,
            ambient,
            failures);
    }

    /// <summary>Adds runtime ambient-skill access evidence from the observed commands and file changes.</summary>
    internal static SkillIsolationObservation UpdateNativeSkillRuntimeAccessEvidence(JsonObject evidence, IEnumerable<JsonObject> commands, IEnumerable<JsonObject> files, string? allowedStagedSkillRoot = null)
    {
        var failures = J.Items(evidence["failures"]).Select(J.Str).ToList();
        var accesses = new JsonArray();
        var ambientRoots = new List<string>();
        foreach (var path in J.Items(evidence["ambient_skill_paths_observed"]))
        {
            var root = GetAmbientSkillRoot(J.Str(path));
            if (string.IsNullOrWhiteSpace(root)) continue;
            if (!string.IsNullOrWhiteSpace(allowedStagedSkillRoot) && IsPathInsideComparableRoot(allowedStagedSkillRoot, root)) continue;
            if (!ambientRoots.Contains(root, StringComparer.OrdinalIgnoreCase)) ambientRoots.Add(root);
        }

        var pathEvidenceUnavailable = false;
        foreach (var command in commands)
        {
            var commandText = J.Str(command["command"]);
            if (string.IsNullOrWhiteSpace(commandText))
            {
                pathEvidenceUnavailable = true;
                continue;
            }

            foreach (var root in ambientRoots.Where(root => TextReferencesRoot(commandText, root)))
            {
                accesses.Add(new JsonObject
                {
                    ["evidence_type"] = "command",
                    ["root"] = root,
                    ["command"] = commandText,
                    ["status"] = command["status"]?.DeepClone(),
                    ["exit_code"] = command["exit_code"]?.DeepClone(),
                });
            }
        }

        foreach (var file in files)
        {
            if (J.Str(file["type"]) == "mcp_tool_call")
            {
                pathEvidenceUnavailable = true;
                continue;
            }

            foreach (var change in J.Items((file["item"] ?? file)["changes"]))
            {
                var changePath = J.Str(change?["path"]);
                if (string.IsNullOrWhiteSpace(changePath))
                {
                    pathEvidenceUnavailable = true;
                    continue;
                }

                foreach (var root in ambientRoots.Where(root => TextReferencesRoot(changePath, root)))
                {
                    accesses.Add(new JsonObject
                    {
                        ["evidence_type"] = "file_change",
                        ["root"] = root,
                        ["path"] = changePath,
                        ["status"] = file["status"]?.DeepClone(),
                    });
                }
            }
        }

        if (pathEvidenceUnavailable) failures.Add("runtime_ambient_skill_access_observation_unavailable");
        if (accesses.Count > 0) failures.Add("ambient_skill_access_detected");
        var distinct = failures.Distinct(StringComparer.Ordinal).ToList();
        evidence["runtime_access_observation"] = pathEvidenceUnavailable ? "unavailable" : "supported";
        evidence["ambient_skill_accesses_detected"] = accesses;
        evidence["ambient_skill_roots_observed"] = RunnerContracts.ToStringArray(ambientRoots);
        evidence["failures"] = RunnerContracts.ToStringArray(distinct);
        return new SkillIsolationObservation(evidence, distinct);
    }

    internal static void AddNativeSkillIsolationFailure(JsonObject evidence, string failure)
    {
        var failures = J.Items(evidence["failures"]).Select(J.Str).Append(failure).Distinct(StringComparer.Ordinal);
        evidence["failures"] = RunnerContracts.ToStringArray(failures);
    }

    internal sealed record ExecutionProjection(
        string Root,
        ResolvedRunContract Run,
        ResolvedRunContract LogicalRun,
        string PhysicalWorkingDirectory,
        string PhysicalHomeDirectory,
        string? PhysicalSkillDirectory,
        IReadOnlyList<string> InitialRepositoryFiles);

    private static void AssertProjectionSource(string path)
    {
        if (!Directory.Exists(path)) return;
        var link = new DirectoryInfo(path).EnumerateFileSystemInfos("*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 })
            .FirstOrDefault(entry => entry.Attributes.HasFlag(FileAttributes.ReparsePoint));
        if (link is not null) throw new InvalidOperationException($"Codex physical projection refuses reparse-point input '{link.FullName}'.");
    }

    private static void CopyProjectionDirectory(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        if (!Directory.Exists(source)) return;
        AssertProjectionSource(source);
        CopyTreeContents(source, destination);
    }

    private static void CopyTreeContents(string source, string destination)
    {
        foreach (var entry in new DirectoryInfo(source).EnumerateFileSystemInfos("*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 }))
        {
            var target = System.IO.Path.Combine(destination, System.IO.Path.GetRelativePath(source, entry.FullName));
            if (entry is DirectoryInfo)
            {
                Directory.CreateDirectory(target);
            }
            else
            {
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(target)!);
                File.Copy(entry.FullName, target, overwrite: true);
            }
        }
    }

    private static List<string> GetProjectionFileSet(string root) =>
        Directory.Exists(root)
            ? Directory.EnumerateFiles(root, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 })
                .Select(f => System.IO.Path.GetRelativePath(root, f).Replace('\\', '/')).Order(StringComparer.Ordinal).ToList()
            : [];

    private static ExecutionProjection CreateExecutionProjection(Inputs inputs)
    {
        var run = inputs.Run;
        var physicalRunRoot = System.IO.Path.GetFullPath(System.IO.Path.Combine(System.IO.Path.GetTempPath(), ProjectionPrefix + Guid.NewGuid().ToString("N")));
        if (EvalPaths.IsPathInside(System.IO.Path.GetFullPath(run.RunRoot), physicalRunRoot))
        {
            throw new InvalidOperationException("Codex physical projection unexpectedly resolved under the logical arm root.");
        }

        Directory.CreateDirectory(physicalRunRoot);
        var physicalPrompt = System.IO.Path.Combine(physicalRunRoot, "prompt.md");
        File.WriteAllBytes(physicalPrompt, run.PromptBytes);
        var physicalRepo = System.IO.Path.Combine(physicalRunRoot, "repo");
        var physicalHome = System.IO.Path.Combine(physicalRunRoot, "home");
        CopyProjectionDirectory(run.WorkingDirectoryPath, physicalRepo);
        CopyProjectionDirectory(run.HomeDirectoryPath, physicalHome);
        var sharedDependencies = System.IO.Path.Combine(run.RunRoot, "dependencies");
        if (Directory.Exists(sharedDependencies)) CopyProjectionDirectory(sharedDependencies, System.IO.Path.Combine(physicalRunRoot, "dependencies"));

        string? physicalSkill = null;
        if (run.CandidateSkillExposed && run.SkillDirectoryPath is not null)
        {
            physicalSkill = System.IO.Path.Combine(physicalRunRoot, System.IO.Path.GetRelativePath(run.RunRoot, run.SkillDirectoryPath));
            if (!Directory.Exists(physicalSkill)) CopyProjectionDirectory(run.SkillDirectoryPath, physicalSkill);
        }

        string? physicalInteraction = null;
        if (run.InteractionPath is not null)
        {
            physicalInteraction = System.IO.Path.Combine(physicalRunRoot, System.IO.Path.GetRelativePath(run.RunRoot, run.InteractionPath));
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(physicalInteraction)!);
            File.Copy(run.InteractionPath, physicalInteraction, overwrite: true);
            foreach (var turn in J.Items(run.Interaction?["turns"]))
            {
                var source = J.Str(turn?["source"]);
                if (string.IsNullOrWhiteSpace(source)) continue;
                var logicalSource = EvalPaths.ResolveContainedPath(run.RunRoot, source, "interaction turn source", "File");
                var physicalSource = System.IO.Path.Combine(physicalRunRoot, System.IO.Path.GetRelativePath(run.RunRoot, logicalSource));
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(physicalSource)!);
                File.Copy(logicalSource, physicalSource, overwrite: true);
            }
        }

        var physicalRun = run with
        {
            RunRoot = physicalRunRoot,
            PromptPath = physicalPrompt,
            WorkingDirectoryPath = physicalRepo,
            HomeDirectoryPath = physicalHome,
            SkillDirectoryPath = physicalSkill,
            InteractionPath = physicalInteraction,
        };
        return new ExecutionProjection(physicalRunRoot, physicalRun, run, physicalRepo, physicalHome, physicalSkill, GetProjectionFileSet(physicalRepo));
    }

    private static void SyncProjectedRepository(ExecutionProjection projection)
    {
        var logicalRepo = projection.LogicalRun.WorkingDirectoryPath;
        // Git marks its object files read-only, and Windows neither overwrites nor deletes such files.
        EvalPaths.ClearReadOnlyAttributes(logicalRepo);
        foreach (var relative in projection.InitialRepositoryFiles)
        {
            if (!File.Exists(System.IO.Path.Combine(projection.PhysicalWorkingDirectory, relative)))
            {
                var logicalPath = System.IO.Path.Combine(logicalRepo, relative);
                if (File.Exists(logicalPath)) File.Delete(logicalPath);
            }
        }

        CopyTreeContents(projection.PhysicalWorkingDirectory, logicalRepo);
    }

    /// <summary>
    /// Removes the projection with bounded retries; returns a diagnostic when it had to be retained.
    /// <paramref name="delete"/> replaces the recursive delete so tests can prove the retry without racing a lock.
    /// </summary>
    internal static string? RemoveExecutionProjection(ExecutionProjection projection, Action<string>? delete = null)
    {
        delete ??= static path =>
        {
            EvalPaths.ClearReadOnlyAttributes(path);
            Directory.Delete(path, recursive: true);
        };
        var root = System.IO.Path.GetFullPath(projection.Root);
        var tempRoot = System.IO.Path.GetFullPath(System.IO.Path.GetTempPath());
        var name = System.IO.Path.GetFileName(root);
        if (!ProjectionNamePattern().IsMatch(name) || ToComparablePath(root) != ToComparablePath(System.IO.Path.Combine(tempRoot, name)))
        {
            throw new InvalidOperationException($"Refusing to remove Codex projection outside the temporary directory: '{root}'.");
        }

        for (var attempt = 0; attempt < 4; attempt++)
        {
            try
            {
                if (!Directory.Exists(root)) return null;
                if (new DirectoryInfo(root).Attributes.HasFlag(FileAttributes.ReparsePoint))
                {
                    throw new InvalidOperationException($"Projection root '{root}' became a reparse point.");
                }

                delete(root);
                return null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt < 3)
                {
                    Thread.Sleep(100 * (1 << attempt));
                    continue;
                }

                return $"Codex projection cleanup failed after four attempts. Retained '{root}'. Check for open handles or access restrictions before removing it. {ex.Message}";
            }
        }

        return null;
    }

    private const string ProjectionPrefix = "agentic-codex-projection-";

    [GeneratedRegex("^agentic-codex-projection-[0-9a-f]{32}$", RegexOptions.CultureInvariant)]
    private static partial Regex ProjectionNamePattern();
}
