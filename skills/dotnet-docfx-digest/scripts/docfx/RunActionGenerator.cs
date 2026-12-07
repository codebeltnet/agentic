using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Agentic.Tooling.Diagnostics;
using static PsValue;

internal enum RunActionVerify
{
    None,
    Native,
    Docker,
    Both
}

/// <summary>Options of <c>docfx.cs --generate-run-actions</c>; the flags match the retired generate-run-actions.ps1.</summary>
internal sealed class RunActionGeneratorOptions
{
    public string? RepoRoot { get; set; }
    public string? Docfx { get; set; }
    public string? Settings { get; set; }
    public string Framework { get; set; } = "net10.0";
    public bool FrameworkExplicit { get; set; }
    public string CsrunImage { get; set; } = "codebeltnet/csrun:10";
    public RunActionVerify Verify { get; set; } = RunActionVerify.None;
    public string? EnginePath { get; set; }
    public bool RunActionPlan { get; set; }
    public bool CheckRecipes { get; set; }
    public string? ResolveDependencies { get; set; }
    public string? ValidateRunAction { get; set; }
    public string? ApplyRunAction { get; set; }
    public string? Explain { get; set; }
    public bool Json { get; set; }
    public bool SummaryJson { get; set; }
    public bool VerifyChanged { get; set; }
    public List<string> Ids { get; } = [];
    public List<string> Uids { get; } = [];
    public int TimeoutSeconds { get; set; } = 60;
    public bool TimeoutSecondsExplicit { get; set; }
    public int MaxParallel { get; set; }
    public bool MaxParallelExplicit { get; set; }
    public int MaxDockerParallel { get; set; }
    public bool MaxDockerParallelExplicit { get; set; }
    public bool Quiet { get; set; }
    public bool NoHeartbeat { get; set; }
    public int HeartbeatSeconds { get; set; } = 10;
    public string? ProgressFile { get; set; }
}

/// <summary>A verification script to execute; the runner writes its combined output to <see cref="LogPath"/>.</summary>
internal sealed record RunActionScriptExecution(string ScriptPath, string LogPath, string ExampleId, string Transport);

/// <summary>
/// The boundaries the generator crosses. Production uses the defaults; tests substitute the inventory, the
/// script runner, the platform and the child environment so deterministic logic runs in-process.
/// </summary>
internal sealed class RunActionGeneratorHost
{
    /// <summary>The skill's scripts directory (docfx.cs, docfx/, ../assets, ../../dotnet-csrun).</summary>
    public string? ScriptsDirectory { get; init; }

    /// <summary>Produces <c>--run-action-inventory</c> output for (repoRoot, docfx); defaults to running it in-process.</summary>
    public Func<string, string?, ProcessResult>? Inventory { get; init; }

    /// <summary>Executes one verification script and returns its exit code; defaults to <c>pwsh -File</c>.</summary>
    public Func<RunActionScriptExecution, CancellationToken, int>? ScriptRunner { get; init; }

    /// <summary>Overrides the platform check that gates .NET Framework execution.</summary>
    public bool? IsWindowsHost { get; init; }

    /// <summary>Extra environment for child processes (sample-tools, validation builds).</summary>
    public IReadOnlyDictionary<string, string>? Environment { get; init; }

    /// <summary>A prebuilt sample-tools assembly, so callers that build it once can reuse it.</summary>
    public string? SampleToolsAssembly { get; init; }
}

/// <summary>Signals a deliberate exit with a code after the payload was already written.</summary>
internal sealed class RunActionExit(int code) : Exception
{
    public int Code { get; } = code;
}

internal sealed class NormalizedRunActionExample
{
    public required JsonNode? Raw { get; init; }
    public required string Id { get; init; }
    public required string ExampleId { get; init; }
    public required string? Uid { get; init; }
    public required int FenceOrdinal { get; init; }
    public required int FenceCountOnUid { get; init; }
    public required string? File { get; init; }
    public required int StartLine { get; init; }
    public required int EndLine { get; init; }
    public required string DisplayedSource { get; init; }
    public required string Source { get; init; }
    public required string SourceSha256 { get; init; }
    public required string WhitespaceSha256 { get; init; }
    public required bool IsTest { get; init; }
    public required bool Standalone { get; init; }
    public required bool Eligible { get; init; }
    public required JsonNode? ContextError { get; init; }
    public required JsonNode? Classification { get; init; }
    public required JsonObject Dependencies { get; init; }

    public string UidText => Uid ?? string.Empty;
}

internal sealed class RunActionUidScope
{
    public required List<NormalizedRunActionExample> SelectedExamples { get; init; }
    public required HashSet<string> SelectedExampleIdSet { get; init; }
    public required HashSet<string> SelectedUidSet { get; init; }
    public required List<string> CanonicalSelectors { get; init; }
    public required List<string> SelectedPages { get; init; }
}

internal sealed class RunActionCandidate
{
    public required string Mode { get; init; }
    public required string Framework { get; init; }
    public required bool IsHost { get; init; }
    public required bool Converted { get; init; }
    public required string CandidateSource { get; init; }
    public required string CandidateSourceSha256 { get; init; }
    public required string CandidateWhitespaceSha256 { get; init; }
    public required List<string> DependsOn { get; init; }
    public required string Sdk { get; init; }
    public required List<string> FrameworkReferences { get; init; }
    public required JsonObject Recipe { get; init; }
    public required string RecipeSha256 { get; init; }
}

/// <summary>
/// Generates, verifies and applies DocFX run actions (formerly generate-run-actions.ps1). Output shapes, exit
/// codes and on-disk artifacts are unchanged: JSON is written exactly as <c>ConvertTo-Json</c> wrote it.
/// </summary>
internal sealed partial class DocfxRunActionGenerator
{
    public const string ModeFlag = "--generate-run-actions";
    internal const string KnownIntegrationSourceSha256 = "47B0C1FBA94E7B43C8753D0A8242801B328E6B463B6EEDAEB640D4F8A262633E";
    private const string NetFrameworkDockerUnsupportedReason = ".NET Framework targets require Windows and cannot execute in the Linux csrun container.";

    private static readonly Regex NetFrameworkTfm = new(@"^net4\d+$", RegexOptions.IgnoreCase);
    private static readonly Regex ShebangDirective = new(@"(?m)^#:", RegexOptions.IgnoreCase);
    private static readonly Regex OrdinalSuffix = new(@"#(\d+)$", RegexOptions.IgnoreCase);

    private readonly RunActionGeneratorOptions _o;
    private readonly RunActionGeneratorHost _host;
    private readonly CancellationToken _cancellationToken;
    private readonly string _scriptsDirectory;
    private readonly bool _isWindowsHost;
    private readonly int _effectiveNativeParallel;
    private readonly int _effectiveDockerParallel;
    private RunActionProgressReporter? _progress;

    private string _root = string.Empty;
    private string _rootPrefix = string.Empty;
    private JsonNode? _inventory;
    private string _configPath = string.Empty;
    private string _workspace = string.Empty;
    private string _manifestPath = string.Empty;
    private string _settingsPath = string.Empty;
    private string? _cacheOwner;
    private string? _evidenceDirectory;
    private string _configHash = string.Empty;
    private JsonNode? _oldManifestDoc;
    // PowerShell @{} tables: case-insensitive keys.
    private readonly Dictionary<string, string> _oldManifestById = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, JsonNode?> _oldManifestByUidAndHash = new(StringComparer.OrdinalIgnoreCase);
    private List<JsonNode?> _recipes = [];
    private readonly Dictionary<string, string> _knownPackageVersions = new(StringComparer.OrdinalIgnoreCase);
    private string? _gitSemVerTag;
    private bool _gitTagChecked;
    private readonly List<NormalizedRunActionExample> _normalizedExamples = [];
    private readonly Dictionary<string, JsonNode?> _recipeByExactOrdinal = new(StringComparer.Ordinal);
    private readonly Dictionary<string, JsonNode?> _recipeByUidHash = new(StringComparer.Ordinal);
    private readonly List<string> _duplicateRecipeKeys = [];
    private RunActionUidScope? _uidScope;

    private DocfxRunActionGenerator(RunActionGeneratorOptions options, RunActionGeneratorHost host, CancellationToken cancellationToken)
    {
        _o = options;
        _host = host;
        _cancellationToken = cancellationToken;
        _scriptsDirectory = host.ScriptsDirectory ?? DefaultScriptsDirectory();
        _isWindowsHost = host.IsWindowsHost ?? OperatingSystem.IsWindows();
        var cpuCount = Math.Max(1, Environment.ProcessorCount);
        _effectiveNativeParallel = options.MaxParallelExplicit ? options.MaxParallel : Math.Max(1, Math.Min(cpuCount, 8));
        _effectiveDockerParallel = options.MaxDockerParallelExplicit
            ? options.MaxDockerParallel
            : options.MaxParallelExplicit && options.Verify == RunActionVerify.Docker
                ? options.MaxParallel
                : Math.Max(1, Math.Min(_effectiveNativeParallel, 2));
    }

    private static TextWriter Out => DocfxOutput.Out;
    private static TextWriter Err => DocfxOutput.Error;

    public static int Run(string[] args, RunActionGeneratorHost? host = null, CancellationToken cancellationToken = default)
    {
        int? parseExit;
        RunActionGeneratorOptions options;
        try
        {
            (options, parseExit) = ParseOptions(args);
        }
        catch (Exception ex)
        {
            Err.WriteLine(ex.Message);
            return 3;
        }

        if (parseExit is { } code)
        {
            return code;
        }

        using var stopCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        ConsoleCancelEventHandler cancelHandler = (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            stopCts.Cancel();
        };
        Console.CancelKeyPress += cancelHandler;
        try
        {
            return new DocfxRunActionGenerator(options, host ?? new RunActionGeneratorHost(), stopCts.Token).Execute();
        }
        catch (RunActionExit exit)
        {
            return exit.Code;
        }
        catch (OperationCanceledException) when (stopCts.IsCancellationRequested)
        {
            return 130;
        }
        catch (Exception ex)
        {
            Err.WriteLine(ex.Message);
            return 1;
        }
        finally
        {
            Console.CancelKeyPress -= cancelHandler;
        }
    }

    internal static (RunActionGeneratorOptions Options, int? Exit) ParseOptions(IReadOnlyList<string> args)
    {
        var o = new RunActionGeneratorOptions();
        int? Fail(string message)
        {
            Err.WriteLine(message);
            return 3;
        }

        for (var i = 0; i < args.Count; i++)
        {
            var arg = args[i];
            bool TryValue(out string value)
            {
                if (i + 1 >= args.Count)
                {
                    value = string.Empty;
                    return false;
                }

                value = args[++i];
                return true;
            }

            string value;
            switch (arg)
            {
                case ModeFlag:
                    break;
                case "--repo-root":
                    if (!TryValue(out value)) return (o, Fail("Missing value for --repo-root"));
                    o.RepoRoot = value;
                    break;
                case "--docfx":
                    if (!TryValue(out value)) return (o, Fail("Missing value for --docfx"));
                    o.Docfx = value;
                    break;
                case "--settings":
                    if (!TryValue(out value)) return (o, Fail("Missing value for --settings"));
                    o.Settings = value;
                    break;
                case "--framework":
                    if (!TryValue(out value)) return (o, Fail("Missing value for --framework"));
                    o.Framework = value;
                    o.FrameworkExplicit = true;
                    break;
                case "--csrun-image":
                    if (!TryValue(out value)) return (o, Fail("Missing value for --csrun-image"));
                    o.CsrunImage = value;
                    break;
                case "--engine-path":
                    if (!TryValue(out value)) return (o, Fail("Missing value for --engine-path"));
                    o.EnginePath = value;
                    break;
                case "--verify":
                    if (i + 1 < args.Count && Enum.TryParse<RunActionVerify>(args[i + 1], ignoreCase: true, out var verify) &&
                        args[i + 1].All(char.IsAsciiLetter))
                    {
                        o.Verify = verify;
                        i++;
                    }
                    else
                    {
                        o.Verify = RunActionVerify.Native;
                    }

                    break;
                case "--verify-changed":
                    o.VerifyChanged = true;
                    break;
                case "--id":
                    if (!TryValue(out value)) return (o, Fail("Missing value for --id"));
                    o.Ids.Add(value);
                    break;
                case "--uid":
                    if (!TryValue(out value)) return (o, Fail("Missing value for --uid"));
                    o.Uids.Add(value);
                    break;
                case "--run-action-plan":
                    o.RunActionPlan = true;
                    break;
                case "--check-recipes":
                    o.CheckRecipes = true;
                    break;
                case "--resolve-dependencies":
                    if (!TryValue(out value)) return (o, Fail("Missing value for --resolve-dependencies"));
                    o.ResolveDependencies = value;
                    break;
                case "--validate-run-action":
                    if (!TryValue(out value)) return (o, Fail("Missing value for --validate-run-action"));
                    o.ValidateRunAction = value;
                    break;
                case "--apply-run-action":
                    if (!TryValue(out value)) return (o, Fail("Missing value for --apply-run-action"));
                    o.ApplyRunAction = value;
                    break;
                case "--explain":
                    if (!TryValue(out value)) return (o, Fail("Missing value for --explain"));
                    o.Explain = value;
                    break;
                case "--json":
                    o.Json = true;
                    break;
                case "--summary-json":
                    o.SummaryJson = true;
                    break;
                case "--timeout-seconds":
                    if (!TryValue(out value)) return (o, Fail("Missing value for --timeout-seconds"));
                    if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var timeout))
                    {
                        return (o, Fail("--timeout-seconds must be between 3 and 600."));
                    }

                    o.TimeoutSeconds = timeout;
                    o.TimeoutSecondsExplicit = true;
                    break;
                case "--max-parallel":
                    if (!TryValue(out value)) return (o, Fail("Missing value for --max-parallel"));
                    if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var maxParallel))
                    {
                        return (o, Fail("--max-parallel must be an integer between 1 and 64."));
                    }

                    o.MaxParallel = maxParallel;
                    o.MaxParallelExplicit = true;
                    break;
                case "--max-docker-parallel":
                    if (!TryValue(out value)) return (o, Fail("Missing value for --max-docker-parallel"));
                    if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var maxDocker))
                    {
                        return (o, Fail("--max-docker-parallel must be an integer between 1 and 16."));
                    }

                    o.MaxDockerParallel = maxDocker;
                    o.MaxDockerParallelExplicit = true;
                    break;
                case "--quiet":
                    o.Quiet = true;
                    break;
                case "--no-heartbeat":
                    o.NoHeartbeat = true;
                    break;
                case "--heartbeat-seconds":
                    if (!TryValue(out value)) return (o, Fail("Missing value for --heartbeat-seconds"));
                    if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var heartbeat))
                    {
                        return (o, Fail("--heartbeat-seconds must be an integer between 1 and 300."));
                    }

                    o.HeartbeatSeconds = heartbeat;
                    break;
                case "--progress-file":
                    if (!TryValue(out value)) return (o, Fail("Missing value for --progress-file"));
                    o.ProgressFile = value;
                    break;
                default:
                    if (arg.StartsWith("--uid=", StringComparison.Ordinal))
                    {
                        var uid = arg[6..];
                        if (string.IsNullOrWhiteSpace(uid)) return (o, Fail("Missing value for --uid"));
                        o.Uids.Add(uid);
                        break;
                    }

                    return (o, Fail($"Unknown argument: {arg}"));
            }
        }

        if (o.VerifyChanged && o.Verify == RunActionVerify.None) o.Verify = RunActionVerify.Native;
        if (string.IsNullOrEmpty(o.RepoRoot)) return (o, Fail("Missing required parameter: --repo-root"));
        if (o.TimeoutSeconds is < 3 or > 600) return (o, Fail("--timeout-seconds must be between 3 and 600."));
        if (o.MaxParallelExplicit && o.MaxParallel is < 1 or > 64) return (o, Fail("--max-parallel must be between 1 and 64."));
        if (o.MaxDockerParallelExplicit && o.MaxDockerParallel is < 1 or > 16) return (o, Fail("--max-docker-parallel must be between 1 and 16."));
        if (o.HeartbeatSeconds is < 1 or > 300) return (o, Fail("--heartbeat-seconds must be between 1 and 300."));
        if (o.ProgressFile is not null && ValidateProgressPath(o) is { } progressError) return (o, Fail(progressError));
        return (o, null);
    }

    private static string? ValidateProgressPath(RunActionGeneratorOptions o)
    {
        if (string.IsNullOrWhiteSpace(o.ProgressFile))
        {
            return "--progress-file cannot be empty.";
        }

        var comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var full = NormalizeOptionPath(o.ProgressFile);
        if (Directory.Exists(full))
        {
            return $"--progress-file '{full}' points to a directory. Choose a separate --progress-file path; nothing was written.";
        }

        // The generator creates these files when they are missing, so the existing-file check below cannot protect them.
        var fileName = Path.GetFileName(full);
        foreach (var output in new[] { DocfxRunActionDeliverables.ManifestFileName, DocfxRunActionDeliverables.MaterializerFileName, "run-actions.js", "main.js" })
        {
            if (string.Equals(fileName, output, comparison))
            {
                return $"--progress-file '{full}' uses the name of the run-action output '{output}'. Choose a separate --progress-file path; nothing was written.";
            }
        }

        foreach (var (flag, target) in new[] { ("--docfx", o.Docfx), ("--settings", o.Settings), ("--engine-path", o.EnginePath) })
        {
            if (!string.IsNullOrWhiteSpace(target) && string.Equals(full, NormalizeOptionPath(target), comparison))
            {
                return $"--progress-file '{full}' overlaps {flag} '{NormalizeOptionPath(target)}'. Choose a separate --progress-file path; nothing was written.";
            }
        }

        if (!IsReplaceableProgressFile(full))
        {
            return $"--progress-file '{full}' exists and is not a progress snapshot. Choose a separate --progress-file path; nothing was written.";
        }

        return null;

        static string NormalizeOptionPath(string path)
        {
            var expanded = Path.GetFullPath(path);
            var trimmed = expanded.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return trimmed.Length == 0 || trimmed.EndsWith(':') ? expanded : trimmed;
        }

        static bool IsReplaceableProgressFile(string path)
        {
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if (stream.Length == 0) return true;
                using var document = JsonDocument.Parse(stream);
                return document.RootElement.ValueKind == JsonValueKind.Object
                    && document.RootElement.TryGetProperty("schema", out var schema)
                    && schema.ValueKind == JsonValueKind.String
                    && schema.GetString() == ProgressFile.Schema;
            }
            catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
            {
                return true;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
            {
                return false;
            }
        }
    }

    private string CurrentModeName()
    {
        if (_o.RunActionPlan) return "plan";
        if (!string.IsNullOrEmpty(_o.Explain)) return "explain";
        if (_o.CheckRecipes) return "check-recipes";
        if (!string.IsNullOrEmpty(_o.ResolveDependencies)) return "resolve-dependencies";
        if (!string.IsNullOrEmpty(_o.ValidateRunAction)) return "validate";
        if (!string.IsNullOrEmpty(_o.ApplyRunAction)) return "apply";
        return _o.Verify == RunActionVerify.None ? "generate" : $"generate-verify-{_o.Verify.ToString().ToLowerInvariant()}";
    }

    private static string DefaultScriptsDirectory() =>
        AppContext.GetData("EntryPointFilePath") is string entryPoint && System.IO.File.Exists(entryPoint)
            ? Path.GetDirectoryName(Path.GetFullPath(entryPoint))!
            : throw new InvalidOperationException("Cannot locate the dotnet-docfx-digest scripts directory; run docfx.cs as a file-based app.");

    private int Execute()
    {
        var mode = CurrentModeName();
        var progressPath = _o.ProgressFile
            ?? Path.Combine(Path.GetTempPath(), "dotnet-docfx-digest", "progress", $"run-actions-{Guid.NewGuid():N}.json");
        using var progress = new RunActionProgressReporter(mode, progressPath, TimeSpan.FromSeconds(_o.HeartbeatSeconds), _o.Quiet, _o.NoHeartbeat, Err);
        _progress = progress;
        try
        {
            _cancellationToken.ThrowIfCancellationRequested();
            var csrunTools = SampleToolsSourcePath();
            if (!System.IO.File.Exists(csrunTools))
            {
                throw new InvalidOperationException($"Install dotnet-csrun beside this skill: {csrunTools}");
            }

            progress.Phase("loading inventory and cache");
            LoadContext();
            _cancellationToken.ThrowIfCancellationRequested();

            int exitCode;
            if (_o.RunActionPlan)
            {
                progress.Phase("computing run-action plan");
                exitCode = RunPlan();
            }
            else if (!string.IsNullOrEmpty(_o.Explain))
            {
                progress.Phase("explaining example classification");
                exitCode = RunExplain();
            }
            else if (_o.CheckRecipes)
            {
                progress.Phase("checking saved recipes");
                exitCode = RunCheckRecipes();
            }
            else if (!string.IsNullOrEmpty(_o.ResolveDependencies))
            {
                progress.Phase("resolving example dependencies");
                exitCode = RunResolveDependencies();
            }
            else if (!string.IsNullOrEmpty(_o.ValidateRunAction))
            {
                progress.Phase("validating run-action candidate");
                exitCode = RunValidate();
            }
            else if (!string.IsNullOrEmpty(_o.ApplyRunAction))
            {
                progress.Phase("applying run-action recipe");
                exitCode = RunApply();
            }
            else
            {
                progress.Phase("generating run actions");
                exitCode = RunGenerate();
            }

            progress.Finish(exitCode == 0 ? "succeeded" : "failed", exitCode, exitCode == 0 ? $"{mode} completed" : $"{mode} exited with code {exitCode}");
            return exitCode;
        }
        catch (RunActionExit exit)
        {
            progress.Finish(exit.Code == 0 ? "succeeded" : "failed", exit.Code, exit.Code == 0 ? $"{mode} completed" : $"{mode} exited with code {exit.Code}");
            throw;
        }
        catch (OperationCanceledException) when (_cancellationToken.IsCancellationRequested)
        {
            progress.Finish("cancelled", 130, $"{mode} cancelled before completion");
            throw;
        }
        catch (Exception ex)
        {
            progress.Finish("failed", 1, ex.Message);
            throw;
        }
        finally
        {
            _progress = null;
        }
    }

    private sealed class RunActionProgressReporter : IDisposable
    {
        private readonly string _mode;
        private readonly TimeSpan _heartbeatInterval;
        private readonly bool _quiet;
        private readonly bool _noHeartbeat;
        private readonly TextWriter _err;
        private readonly Stopwatch _watch = Stopwatch.StartNew();
        private readonly Lock _gate = new();
        private readonly ProgressFile _file;
        private readonly Timer _timer;
        private string _phase = "initializing";
        private double _lastStderrSeconds;
        private double _lastSnapshotSeconds;
        private bool _finished;
        private bool _verifying;
        private Stopwatch? _verifyWatch;
        private int _verTotal;
        private int _verCompleted;
        private int _verInFlight;
        private int _verVerified;
        private int _verFailed;

        public RunActionProgressReporter(string mode, string progressPath, TimeSpan heartbeatInterval, bool quiet, bool noHeartbeat, TextWriter err)
        {
            _mode = mode;
            _heartbeatInterval = heartbeatInterval;
            _quiet = quiet;
            _noHeartbeat = noHeartbeat;
            _err = err;
            _file = new ProgressFile(progressPath, $"dotnet-docfx-digest:run-actions:{mode}", heartbeatInterval, warning =>
            {
                if (!_quiet)
                {
                    WriteStderrLine($"[WARNING] {_watch.Elapsed.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture)}s run-actions {_mode} | {warning}");
                }
            });

            if (!_quiet)
            {
                WriteStderrLine($"[START] 0.0s run-actions {_mode} | progressFile={_file.Path}");
            }

            PublishRunningLocked("started");
            var pollMs = Math.Clamp((int)Math.Min(250, heartbeatInterval.TotalMilliseconds), 50, 250);
            _timer = new Timer(_ => Tick(), null, pollMs, pollMs);
        }

        public void Phase(string name)
        {
            lock (_gate)
            {
                if (_finished) return;
                _phase = name;
                if (!_quiet)
                {
                    WriteStderrLine($"[PROGRESS] {_watch.Elapsed.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture)}s run-actions {_mode} | {name}");
                }

                PublishRunningLocked(name);
            }
        }

        public void BeginVerification(int total)
        {
            lock (_gate)
            {
                if (_finished) return;
                _phase = "verifying run actions";
                _verifying = true;
                _verifyWatch = Stopwatch.StartNew();
                _verTotal = total;
                _verCompleted = 0;
                _verInFlight = 0;
                _verVerified = 0;
                _verFailed = 0;
                _lastStderrSeconds = _watch.Elapsed.TotalSeconds;
                PublishRunningLocked("verification started");
            }
        }

        public void VerificationStarted()
        {
            lock (_gate)
            {
                if (_finished) return;
                _verInFlight++;
                PublishRunningLocked("verification running");
            }
        }

        public void VerificationCompleted(string exampleId, string transportLabel, string state, double itemSeconds)
        {
            lock (_gate)
            {
                if (_finished) return;
                _verInFlight = Math.Max(0, _verInFlight - 1);
                _verCompleted++;
                if (state == "Verified") _verVerified++;
                else _verFailed++;
                if (!_quiet)
                {
                    WriteStderrLine($"[{_verCompleted}/{_verTotal}] Verifying {exampleId} ({transportLabel}) -> {state} ({itemSeconds.ToString("F1", CultureInfo.InvariantCulture)}s)");
                }

                PublishRunningLocked($"verified {_verCompleted}/{_verTotal}: {exampleId} ({transportLabel}) -> {state}");
            }
        }

        public void EndVerification()
        {
            lock (_gate)
            {
                if (_finished) return;
                _verifying = false;
                PublishRunningLocked("verification finished");
            }
        }

        public void Finish(string state, int exitCode, string summary)
        {
            lock (_gate)
            {
                if (_finished) return;
                _finished = true;
                var counts = _verTotal > 0
                    ? new ProgressCounts(_verTotal, _verCompleted, _verFailed, 0, Math.Max(0, _verTotal - _verCompleted))
                    : new ProgressCounts(1, state == "succeeded" ? 1 : 0, state == "succeeded" ? 0 : 1, 0, 0);
                _file.Terminal(state, counts, summary, new { mode = _mode, state, exitCode, summary });
                if (!_quiet)
                {
                    var label = state switch
                    {
                        "succeeded" => "COMPLETE",
                        "cancelled" => "CANCELLED",
                        _ => "FAILED"
                    };
                    WriteStderrLine($"[{label}] {_watch.Elapsed.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture)}s run-actions {_mode} | {summary}");
                }
            }
        }

        public void Dispose()
        {
            using var done = new ManualResetEvent(false);
            if (_timer.Dispose(done))
            {
                done.WaitOne(TimeSpan.FromSeconds(2));
            }
        }

        private void Tick()
        {
            lock (_gate)
            {
                if (_finished) return;
                var elapsed = _watch.Elapsed.TotalSeconds;
                var interval = _heartbeatInterval.TotalSeconds;
                if (elapsed - _lastSnapshotSeconds >= interval)
                {
                    PublishRunningLocked("heartbeat");
                }

                if (!_quiet && !_noHeartbeat && elapsed - _lastStderrSeconds >= interval)
                {
                    if (_verifying)
                    {
                        var verElapsed = _verifyWatch?.Elapsed.TotalSeconds ?? elapsed;
                        WriteStderrLine($"[heartbeat] Verification progress: {_verCompleted}/{_verTotal} completed ({_verInFlight} running, {_verVerified} verified, {_verFailed} failed, {verElapsed.ToString("F1", CultureInfo.InvariantCulture)}s elapsed)");
                    }
                    else
                    {
                        WriteStderrLine($"[heartbeat] run-actions {_mode}: {_phase} ({elapsed.ToString("F1", CultureInfo.InvariantCulture)}s elapsed)");
                    }
                }
            }
        }

        private void PublishRunningLocked(string lastEvent)
        {
            var elapsed = _watch.Elapsed.TotalSeconds;
            _lastSnapshotSeconds = elapsed;
            var counts = _verifying
                ? new ProgressCounts(_verTotal, _verCompleted, _verFailed, _verInFlight, Math.Max(0, _verTotal - _verCompleted - _verInFlight))
                : new ProgressCounts(1, 0, 0, 1, 0);
            var sinceOutput = Math.Round(Math.Max(0, elapsed - _lastStderrSeconds), 1);
            _file.Running(counts, [new ActiveWork(_phase, Math.Round(elapsed, 1), sinceOutput)], lastEvent);
        }

        private void WriteStderrLine(string line)
        {
            _lastStderrSeconds = _watch.Elapsed.TotalSeconds;
            _err.WriteLine(line);
        }
    }

    private string SampleToolsSourcePath() =>
        Path.GetFullPath(Path.Combine(_scriptsDirectory, "..", "..", "dotnet-csrun", "scripts", "sample-tools.cs"));

    // ---------------------------------------------------------------------------------------------
    // Shared helpers
    // ---------------------------------------------------------------------------------------------

    internal static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    internal static string Normalize(string text) => text.Replace("\r\n", "\n", StringComparison.Ordinal).TrimEnd('\n', '\r');

    internal static string CanonicalizeWhitespace(string text)
    {
        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n')
            .Select(line => line.TrimEnd(' ', '\t'));
        return string.Join("\n", lines).TrimEnd('\n');
    }

    private static bool IsNetFrameworkTfm(string? tfm) => !string.IsNullOrWhiteSpace(tfm) && NetFrameworkTfm.IsMatch(tfm);

    private static string Rel(string root, string? path) => Path.GetRelativePath(root, path ?? string.Empty).Replace('\\', '/');

    private static string Json(JsonNode? node) => PsJson.Serialize(node);

    private static string JsonCompress(JsonNode? node) => PsJson.Serialize(node, compress: true);

    private static void WriteJson(JsonNode? node) => Out.WriteLine(Json(node));

    private static int? RecipeOrdinal(JsonNode? recipe)
    {
        if (Has(recipe, "fenceOrdinal") && P(recipe, "fenceOrdinal") is not null)
        {
            return I(P(recipe, "fenceOrdinal"));
        }

        if (Has(recipe, "exampleId"))
        {
            var match = OrdinalSuffix.Match(S(P(recipe, "exampleId")));
            if (match.Success)
            {
                return int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
            }
        }

        return null;
    }

    private static string RecipeHash(JsonNode? recipe) => T(P(recipe, "sourceSha256")) ? S(P(recipe, "sourceSha256")).ToUpperInvariant() : string.Empty;

    private void AssertRepositoryPath(string path)
    {
        var full = Path.GetFullPath(path);
        // Require exact casing even on filesystems that accept aliases for the same path.
        if (!full.StartsWith(_rootPrefix, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"Path outside requested repository: {path}");
        }

        for (var current = full; current.Length > _root.Length; current = Path.GetDirectoryName(current) ?? string.Empty)
        {
            if (Path.Exists(current) && (System.IO.File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
            {
                throw new InvalidOperationException($"Linked output path: {current}");
            }
        }
    }

    private bool WriteChanged(string path, string text)
    {
        AssertRepositoryPath(path);
        if (System.IO.File.Exists(path) && string.Equals(System.IO.File.ReadAllText(path), text, StringComparison.Ordinal))
        {
            return false;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        System.IO.File.WriteAllText(path, text, new UTF8Encoding(false));
        return true;
    }

    private bool WriteAtomicChanged(string path, string text)
    {
        AssertRepositoryPath(path);
        if (System.IO.File.Exists(path) && string.Equals(System.IO.File.ReadAllText(path), text, StringComparison.Ordinal))
        {
            return false;
        }

        var directory = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(directory);
        var temp = Path.Combine(directory, "." + Path.GetFileName(path) + ".tmp." + Guid.NewGuid().ToString("N"));
        try
        {
            System.IO.File.WriteAllText(temp, text, new UTF8Encoding(false));
            System.IO.File.Move(temp, path, overwrite: true);
        }
        finally
        {
            if (System.IO.File.Exists(temp))
            {
                System.IO.File.Delete(temp);
            }
        }

        return true;
    }

    // Preserve the original encoding/BOM and line endings when adding/removing owned HTML or updating a fence.
    internal static void WritePage(string path, string original, string updated)
    {
        if (string.Equals(original, updated, StringComparison.Ordinal))
        {
            return;
        }

        var bytes = System.IO.File.ReadAllBytes(path);
        Encoding encoding;
        using (var reader = new StreamReader(path, new UTF8Encoding(false, true), detectEncodingFromByteOrderMarks: true))
        {
            reader.ReadToEnd();
            encoding = reader.CurrentEncoding;
        }

        var output = encoding.GetBytes(updated);
        var preamble = encoding.GetPreamble();
        if (preamble.Length > 0 && bytes.Length >= preamble.Length && bytes.AsSpan(0, preamble.Length).SequenceEqual(preamble))
        {
            output = [.. preamble, .. output];
        }

        System.IO.File.WriteAllBytes(path, output);
    }

    // ---------------------------------------------------------------------------------------------
    // Context: inventory, manifest, settings, normalized examples and recipe maps
    // ---------------------------------------------------------------------------------------------

    private void LoadContext()
    {
        _root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(_o.RepoRoot!));
        _rootPrefix = Path.EndsInDirectorySeparator(_root) ? _root : _root + Path.DirectorySeparatorChar;

        // One inventory per repository, computed in-process, never one model/process per document.
        var inventory = (_host.Inventory ?? DefaultInventory)(_root, _o.Docfx);
        if (!string.IsNullOrEmpty(inventory.StdErr))
        {
            Err.Write(inventory.StdErr);
        }

        if (inventory.ExitCode != 0)
        {
            throw new InvalidOperationException("DocFX example inventory failed.");
        }

        _inventory = PsJson.Parse(inventory.StdOut);
        _configPath = S(P(_inventory, "config"));
        _workspace = Path.GetDirectoryName(_configPath) ?? string.Empty;
        AssertRepositoryPath(_configPath);
        _manifestPath = Path.Combine(_workspace, DocfxRunActionDeliverables.ManifestFileName);
        var needsCacheDir = _o.Verify != RunActionVerify.None || !string.IsNullOrEmpty(_o.ValidateRunAction) || !string.IsNullOrEmpty(_o.ApplyRunAction);
        _evidenceDirectory = RunActionEvidenceCache.GetPrivateCacheDirectory(needsCacheDir, out _cacheOwner);
        _configHash = Hash(_configPath);

        if (System.IO.File.Exists(_manifestPath))
        {
            _oldManifestDoc = PsJson.Parse(System.IO.File.ReadAllText(_manifestPath));
            foreach (var entry in Arr(P(_oldManifestDoc, "examples")))
            {
                if (T(P(entry, "id")))
                {
                    _oldManifestById[S(P(entry, "id"))] = JsonCompress(entry);
                }

                string? entrySource = null;
                if (Has(entry, "manifest") && T(P(entry, "manifest")) && Has(P(entry, "manifest"), "source"))
                {
                    entrySource = Normalize(S(P(P(entry, "manifest"), "source")));
                }
                else if (Has(entry, "source") && T(P(entry, "source")))
                {
                    entrySource = Normalize(S(P(entry, "source")));
                }

                if (!string.IsNullOrEmpty(entrySource))
                {
                    var entryHash = Hash(entrySource);
                    var entryUid = Has(entry, "uid") && T(P(entry, "uid")) ? S(P(entry, "uid")) : string.Empty;
                    _oldManifestByUidAndHash[$"{entryUid}|{entryHash}"] = entry;
                    _oldManifestByUidAndHash[$"|{entryHash}"] = entry;
                }
            }
        }

        _settingsPath = string.IsNullOrEmpty(_o.Settings) ? Path.Combine(_workspace, DocfxRunActionDeliverables.SettingsFileName) : _o.Settings;
        if (System.IO.File.Exists(_settingsPath))
        {
            _recipes = [.. Each(P(PsJson.Parse(System.IO.File.ReadAllText(_settingsPath)), "examples"))];
        }

        // Collect known package version pins from existing recipes so unversioned MinVer packages can inherit pinned versions.
        foreach (var recipe in _recipes)
        {
            var pins = new List<JsonNode?>();
            if (T(P(recipe, "manifest")) && T(P(P(recipe, "manifest"), "dependsOn"))) pins.AddRange(Arr(P(P(recipe, "manifest"), "dependsOn")));
            if (T(P(recipe, "hostHarness")) && T(P(P(recipe, "hostHarness"), "dependsOn"))) pins.AddRange(Arr(P(P(recipe, "hostHarness"), "dependsOn")));
            foreach (var pin in pins)
            {
                var match = Regex.Match(S(pin), "^([^@]+)@(.+)$", RegexOptions.IgnoreCase);
                if (match.Success)
                {
                    _knownPackageVersions[match.Groups[1].Value] = match.Groups[2].Value;
                }
            }
        }

        NormalizeExamples();
        BuildRecipeMaps();
        _uidScope = ResolveUidScopeSelectors(_o.Uids);
    }

    private ProcessResult DefaultInventory(string root, string? docfx)
    {
        var args = new List<string> { "--repo-root", root, "--run-action-inventory" };
        if (!string.IsNullOrEmpty(docfx))
        {
            args.AddRange(["--docfx", docfx]);
        }

        using var stdout = new StringWriter(CultureInfo.InvariantCulture);
        int exitCode;
        using (DocfxOutput.Capture(stdout))
        {
            exitCode = DocfxValidator.Run([.. args]);
        }

        return new ProcessResult(exitCode, stdout.ToString(), string.Empty);
    }

    private string UidKey(JsonNode? example) =>
        T(P(example, "uid")) ? S(P(example, "uid")) : Rel(_root, S(P(example, "file")));

    private void NormalizeExamples()
    {
        var examples = Arr(P(_inventory, "examples"));
        var totalOrdinalByUid = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var ex in examples)
        {
            var key = UidKey(ex);
            totalOrdinalByUid[key] = totalOrdinalByUid.GetValueOrDefault(key) + 1;
        }

        var seenOrdinalByUid = new Dictionary<string, int>(StringComparer.Ordinal);
        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var ex in examples)
        {
            var key = UidKey(ex);
            seenOrdinalByUid[key] = seenOrdinalByUid.GetValueOrDefault(key) + 1;
            var ordinal = Has(ex, "fenceOrdinal") && T(P(ex, "fenceOrdinal")) ? I(P(ex, "fenceOrdinal")) : seenOrdinalByUid[key];
            var fenceCount = Has(ex, "fenceCountOnUid") && T(P(ex, "fenceCountOnUid")) ? I(P(ex, "fenceCountOnUid")) : totalOrdinalByUid[key];
            var exampleId = Has(ex, "exampleId") && T(P(ex, "exampleId")) ? S(P(ex, "exampleId")) : $"{key}#{ordinal}";

            var displayedSource = Normalize(S(P(ex, "code")));
            var source = displayedSource;
            if (T(P(ex, "source")))
            {
                source = Normalize(string.Join("\n", source.Split('\n').Skip(2)));
            }

            var sourceHash = Hash(source);
            var wsHash = Has(ex, "whitespaceSha256") && T(P(ex, "whitespaceSha256")) ? S(P(ex, "whitespaceSha256")) : Hash(CanonicalizeWhitespace(source));
            var identity = T(P(ex, "source")) ? Rel(_root, S(P(ex, "source"))) + "|" + sourceHash : sourceHash;
            var fileRel = Rel(_root, S(P(ex, "file")));
            var uidText = S(P(ex, "uid"));
            var id = Hash($"{uidText}|{fileRel}|{identity}")[..24].ToLowerInvariant();
            if (!seenIds.Add(id))
            {
                id = Hash($"{uidText}|{fileRel}|{identity}|#{ordinal}")[..24].ToLowerInvariant();
                seenIds.Add(id);
            }

            // Classification fallback for mocked inventories that omit Roslyn metadata.
            JsonNode? classification;
            if (Has(ex, "classification") && T(P(ex, "classification")))
            {
                classification = P(ex, "classification");
            }
            else
            {
                var runnable = T(P(ex, "standalone")) || T(P(ex, "isTest"));
                classification = new JsonObject
                {
                    ["category"] = runnable ? "already-standalone" : "no-entry",
                    ["reasonCode"] = T(P(ex, "isTest")) ? "xunit-test" : T(P(ex, "standalone")) ? "top-level-program" : "no-entry-point",
                    ["convertible"] = runnable,
                    ["suggestedMode"] = T(P(ex, "isTest")) ? "test" : "console",
                    ["entryPoint"] = null,
                    ["blockingConstruct"] = null,
                    ["blockingLine"] = null,
                    ["manualHarness"] = null,
                    ["candidateSource"] = runnable ? source : null
                };
            }

            _normalizedExamples.Add(new NormalizedRunActionExample
            {
                Raw = ex,
                Id = id,
                ExampleId = exampleId,
                Uid = P(ex, "uid") is null ? null : uidText,
                FenceOrdinal = ordinal,
                FenceCountOnUid = fenceCount,
                File = P(ex, "file") is null ? null : S(P(ex, "file")),
                StartLine = I(P(ex, "startLine")),
                EndLine = Has(ex, "endLine") && T(P(ex, "endLine")) ? I(P(ex, "endLine")) : 0,
                DisplayedSource = displayedSource,
                Source = source,
                SourceSha256 = sourceHash,
                WhitespaceSha256 = wsHash,
                IsTest = T(P(ex, "isTest")),
                Standalone = T(P(ex, "standalone")),
                Eligible = T(P(ex, "eligible")),
                ContextError = P(ex, "contextError"),
                Classification = classification,
                Dependencies = EnrichDependencies(ex)
            });
        }
    }

    // Dependency enrichment (fill unversioned repo packages from settings/NuGet cache/git tags).
    private JsonObject EnrichDependencies(JsonNode? ex)
    {
        var rawDeps = Has(ex, "dependencies") && T(P(ex, "dependencies")) ? P(ex, "dependencies") : null;
        var resolvedDependsOn = new List<string>();
        var depErrors = new List<string>();
        var missingPackages = new List<JsonNode?>();
        var ambiguousTypes = new List<JsonNode?>();
        var unresolvedUsings = new List<string>();
        var typeOwnership = new List<JsonNode?>();
        var frameworkReferences = new List<string>();
        var sdk = rawDeps is not null && T(P(rawDeps, "sdk")) ? S(P(rawDeps, "sdk")) : "Microsoft.NET.Sdk";

        if (rawDeps is not null)
        {
            typeOwnership.AddRange(Arr(P(rawDeps, "typeOwnership")));
            missingPackages.AddRange(Arr(P(rawDeps, "missingPackages")));
            ambiguousTypes.AddRange(Arr(P(rawDeps, "ambiguousTypes")));
            unresolvedUsings.AddRange(Arr(P(rawDeps, "unresolvedUsings")).Select(S));
            frameworkReferences.AddRange(Arr(P(rawDeps, "frameworkReferences")).Select(S));
            depErrors.AddRange(Arr(P(rawDeps, "errors")).Select(S));
            foreach (var dep in Arr(P(rawDeps, "dependsOn")))
            {
                var depText = S(dep);
                if (Regex.IsMatch(depText, "^[^@]+@.+$", RegexOptions.IgnoreCase))
                {
                    resolvedDependsOn.Add(depText);
                    continue;
                }

                string? version = null;
                if (_knownPackageVersions.TryGetValue(depText, out var known))
                {
                    version = known;
                }
                else
                {
                    // Check sibling package with same root prefix in known versions.
                    var prefix = depText.Split('.')[0] + ".";
                    foreach (var (name, pinned) in _knownPackageVersions)
                    {
                        if (name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                        {
                            version = pinned;
                            break;
                        }
                    }
                }

                if (string.IsNullOrEmpty(version)) version = ResolveLocalNuGetPackageVersion(depText);
                if (string.IsNullOrEmpty(version))
                {
                    if (!_gitTagChecked)
                    {
                        _gitSemVerTag = GetGitLatestSemVerTag(_root);
                        _gitTagChecked = true;
                    }

                    version = _gitSemVerTag;
                }

                if (!string.IsNullOrEmpty(version))
                {
                    resolvedDependsOn.Add($"{depText}@{version}");
                }
                else
                {
                    resolvedDependsOn.Add(depText);
                    var diagnostic = $"missing-package: {depText} -> {depText}@<unknown-version>";
                    missingPackages.Add(new JsonObject
                    {
                        ["type"] = depText,
                        ["package"] = depText,
                        ["project"] = null,
                        ["reason"] = "unversioned-package",
                        ["diagnostic"] = diagnostic
                    });
                    depErrors.Add(diagnostic);
                }
            }
        }

        return new JsonObject
        {
            ["dependsOn"] = StrArray(Unique(resolvedDependsOn)),
            ["sdk"] = sdk,
            ["frameworkReferences"] = StrArray(Unique(frameworkReferences)),
            ["typeOwnership"] = NodeArray(typeOwnership),
            ["missingPackages"] = NodeArray(missingPackages),
            ["ambiguousTypes"] = NodeArray(ambiguousTypes),
            ["unresolvedUsings"] = StrArray(unresolvedUsings),
            ["preflightPassed"] = depErrors.Count == 0,
            ["errors"] = StrArray(depErrors)
        };
    }

    private static string? ResolveLocalNuGetPackageVersion(string packageId)
    {
        if (string.IsNullOrEmpty(packageId))
        {
            return null;
        }

        var nugetRoot = Environment.GetEnvironmentVariable("NUGET_PACKAGES") is { Length: > 0 } configured
            ? configured
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages");
        var packageDirectory = Path.Combine(nugetRoot, packageId.ToLowerInvariant());
        if (!Directory.Exists(packageDirectory))
        {
            return null;
        }

        return Directory.EnumerateDirectories(packageDirectory)
            .Select(Path.GetFileName)
            .Where(name => name is not null && Regex.IsMatch(name, @"^\d+\.\d+\.\d+$"))
            .OrderByDescending(name => Version.Parse(name!))
            .FirstOrDefault();
    }

    private string? GetGitLatestSemVerTag(string repositoryRoot)
    {
        var result = RunGit(repositoryRoot, ["tag", "--sort=-v:refname"]);
        if (result is not { ExitCode: 0 })
        {
            return null;
        }

        foreach (var tag in result.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var match = Regex.Match(tag, @"^v?(\d+\.\d+\.\d+)$", RegexOptions.IgnoreCase);
            if (match.Success)
            {
                return match.Groups[1].Value;
            }
        }

        return null;
    }

    // HEAD cannot move during one run, so each committed page is read from Git at most once.
    private readonly Dictionary<string, string?> _gitHeadFileText = new(StringComparer.Ordinal);

    private string? GetGitHeadFileText(string repositoryRoot, string fullPath)
    {
        if (!_gitHeadFileText.TryGetValue(fullPath, out var text))
        {
            _gitHeadFileText[fullPath] = text = ReadGitHeadFileText(repositoryRoot, fullPath);
        }

        return text;
    }

    private string? ReadGitHeadFileText(string repositoryRoot, string fullPath)
    {
        var result = RunGit(repositoryRoot, ["show", "HEAD:" + Path.GetRelativePath(repositoryRoot, fullPath).Replace('\\', '/')]);
        if (result is not { ExitCode: 0 } || result.StdOut.Length == 0)
        {
            return null;
        }

        // Native output arrives as lines: the final newline ends the last line rather than adding an empty one.
        var text = result.StdOut.EndsWith('\n') ? result.StdOut[..^1] : result.StdOut;
        return string.Join("\n", text.Split('\n').Select(line => line.TrimEnd('\r')));
    }

    private void BuildRecipeMaps()
    {
        // Multi-fence safety: exact exampleId/ordinal first, legacy uid+hash fallback.
        foreach (var recipe in _recipes)
        {
            var hash = RecipeHash(recipe);
            var uid = S(P(recipe, "uid"));
            if (RecipeOrdinal(recipe) is { } ordinal)
            {
                var exactKey = $"{uid}#{ordinal}|{hash}";
                if (!_recipeByExactOrdinal.TryAdd(exactKey, recipe)) _duplicateRecipeKeys.Add(exactKey);
            }
            else
            {
                var legacyKey = $"{uid}|{hash}";
                if (!_recipeByUidHash.TryAdd(legacyKey, recipe)) _duplicateRecipeKeys.Add(legacyKey);
            }
        }
    }

    private JsonNode? FindMatchingRecipe(NormalizedRunActionExample example)
    {
        if (_recipeByExactOrdinal.TryGetValue($"{example.UidText}#{example.FenceOrdinal}|{example.SourceSha256}", out var exact)) return exact;
        return _recipeByUidHash.TryGetValue($"{example.UidText}|{example.SourceSha256}", out var legacy) ? legacy : null;
    }

    private List<NormalizedRunActionExample> SelectTargetExamples(params string[] selectors)
    {
        var matched = new List<NormalizedRunActionExample>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var selector in selectors)
        {
            foreach (var ex in _normalizedExamples)
            {
                if ((ex.ExampleId == selector || ex.Uid == selector || ex.Id == selector) && seen.Add(ex.ExampleId))
                {
                    matched.Add(ex);
                }
            }
        }

        return matched;
    }

    private RunActionUidScope? ResolveUidScopeSelectors(List<string> selectors)
    {
        if (selectors.Count == 0)
        {
            return null;
        }

        var knownUids = new HashSet<string>(StringComparer.Ordinal);
        var knownExampleIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var ex in _normalizedExamples)
        {
            if (!string.IsNullOrEmpty(ex.Uid)) knownUids.Add(ex.Uid);
            if (!string.IsNullOrEmpty(ex.ExampleId)) knownExampleIds.Add(ex.ExampleId);
        }

        List<string> FindNearUidMatches(string candidate)
        {
            var near = new HashSet<string>(StringComparer.Ordinal);
            foreach (var uid in knownUids)
            {
                var tick = uid.LastIndexOf('`');
                if (tick > 0 && Regex.IsMatch(uid[(tick + 1)..], @"^\d+$") && string.Equals(uid[..tick], candidate, StringComparison.OrdinalIgnoreCase))
                {
                    near.Add(uid);
                    continue;
                }

                if (uid.EndsWith("." + candidate, StringComparison.OrdinalIgnoreCase))
                {
                    near.Add(uid);
                    continue;
                }

                var lastDot = uid.LastIndexOf('.');
                var simple = lastDot >= 0 ? uid[(lastDot + 1)..] : uid;
                var simpleNoArity = simple.Contains('`') ? simple[..simple.IndexOf('`')] : simple;
                if (string.Equals(simple, candidate, StringComparison.OrdinalIgnoreCase) || string.Equals(simpleNoArity, candidate, StringComparison.OrdinalIgnoreCase))
                {
                    near.Add(uid);
                }
            }

            return [.. near.Order(StringComparer.OrdinalIgnoreCase)];
        }

        var matchedExamples = new List<NormalizedRunActionExample>();
        var matchedExampleIds = new HashSet<string>(StringComparer.Ordinal);
        var matchedUids = new HashSet<string>(StringComparer.Ordinal);
        var canonicalSelectors = new HashSet<string>(StringComparer.Ordinal);
        var errors = new List<JsonObject>();
        JsonObject Error(string code, string selector, string message) => new() { ["code"] = code, ["selector"] = selector, ["message"] = message };

        void AddUid(string uid)
        {
            canonicalSelectors.Add(uid);
            matchedUids.Add(uid);
            foreach (var ex in _normalizedExamples)
            {
                if (ex.Uid == uid && matchedExampleIds.Add(ex.ExampleId)) matchedExamples.Add(ex);
            }
        }

        void AddExample(NormalizedRunActionExample ex)
        {
            canonicalSelectors.Add(ex.ExampleId);
            if (matchedExampleIds.Add(ex.ExampleId)) matchedExamples.Add(ex);
        }

        foreach (var rawSelector in selectors)
        {
            var selector = rawSelector.Trim();
            if (string.IsNullOrWhiteSpace(selector))
            {
                errors.Add(Error("example-not-found", rawSelector, "Empty --uid selector."));
                continue;
            }

            var hashIndex = selector.LastIndexOf('#');
            if (hashIndex >= 0)
            {
                var basePart = selector[..hashIndex].Trim();
                var ordinalPart = selector[(hashIndex + 1)..].Trim();
                if (string.IsNullOrWhiteSpace(basePart) || !int.TryParse(ordinalPart, NumberStyles.Integer, CultureInfo.InvariantCulture, out var ordinal) || ordinal < 1)
                {
                    errors.Add(Error("example-not-found", selector, $"Invalid example selector '{selector}'. Expected '<uid>#<positive-ordinal>'."));
                    continue;
                }

                var normalized = $"{basePart}#{ordinal}";
                var exact = _normalizedExamples.Where(ex => ex.ExampleId == normalized).ToList();
                if (exact.Count == 1)
                {
                    AddExample(exact[0]);
                    continue;
                }

                var caseInsensitive = _normalizedExamples.Where(ex => string.Equals(ex.ExampleId, normalized, StringComparison.OrdinalIgnoreCase)).ToList();
                if (caseInsensitive.Count == 1)
                {
                    AddExample(caseInsensitive[0]);
                    continue;
                }

                if (caseInsensitive.Count > 1)
                {
                    errors.Add(Error("ambiguous-selector", selector,
                        $"Example selector '{selector}' matched multiple examples: {string.Join(", ", caseInsensitive.Select(ex => ex.ExampleId).Order(StringComparer.OrdinalIgnoreCase))}."));
                    continue;
                }

                var nearBase = FindNearUidMatches(basePart).Where(uid => knownExampleIds.Contains($"{uid}#{ordinal}")).ToList();
                if (nearBase.Count > 1)
                {
                    errors.Add(Error("ambiguous-selector", selector,
                        $"Example selector '{selector}' is ambiguous: {string.Join(", ", nearBase.Select(uid => $"{uid}#{ordinal}"))}."));
                    continue;
                }

                errors.Add(Error("example-not-found", selector, $"Example selector '{selector}' did not match any example."));
                continue;
            }

            if (knownUids.Contains(selector))
            {
                AddUid(selector);
                continue;
            }

            var caseInsensitiveUids = knownUids.Where(uid => string.Equals(uid, selector, StringComparison.OrdinalIgnoreCase)).Order(StringComparer.OrdinalIgnoreCase).ToList();
            if (caseInsensitiveUids.Count == 1)
            {
                AddUid(caseInsensitiveUids[0]);
                continue;
            }

            if (caseInsensitiveUids.Count > 1)
            {
                errors.Add(Error("ambiguous-selector", selector,
                    $"UID selector '{selector}' matched multiple UIDs differing only by case: {string.Join(", ", caseInsensitiveUids)}."));
                continue;
            }

            var nearUids = FindNearUidMatches(selector);
            if (nearUids.Count > 1)
            {
                errors.Add(Error("ambiguous-selector", selector,
                    $"UID selector '{selector}' is ambiguous and matched multiple UIDs: {string.Join(", ", nearUids)}. Pass an exact fully qualified UID."));
                continue;
            }

            var hint = nearUids.Count == 1 ? $" Did you mean exact UID '{nearUids[0]}'?" : string.Empty;
            errors.Add(Error("example-not-found", selector, $"UID selector '{selector}' did not match any example UID.{hint}"));
        }

        if (errors.Count > 0)
        {
            var primary = errors[0];
            if (_o.SummaryJson || _o.Json)
            {
                WriteJson(new JsonObject
                {
                    ["schemaVersion"] = 2,
                    ["exitCode"] = 3,
                    ["failureReason"] = Copy(primary["code"]),
                    ["error"] = Copy(primary["message"]),
                    ["errors"] = NodeArray(errors)
                });
            }
            else
            {
                foreach (var error in errors) Err.WriteLine(S(error["message"]));
            }

            throw new RunActionExit(3);
        }

        return new RunActionUidScope
        {
            SelectedExamples = matchedExamples,
            SelectedExampleIdSet = matchedExampleIds,
            SelectedUidSet = matchedUids,
            CanonicalSelectors = [.. canonicalSelectors.Order(StringComparer.OrdinalIgnoreCase)],
            SelectedPages = [.. matchedExamples.Select(ex => ex.File).Where(file => !string.IsNullOrEmpty(file)).Select(file => file!).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)]
        };
    }

    private JsonObject GetEffectivePlanEntry(NormalizedRunActionExample example)
    {
        var recipe = FindMatchingRecipe(example);
        var classification = example.Classification;
        var category = S(P(classification, "category"));
        var reasonCode = S(P(classification, "reasonCode"));
        var convertible = T(P(classification, "convertible"));
        var suggestedMode = S(P(classification, "suggestedMode"));
        var blockingConstruct = Copy(P(classification, "blockingConstruct"));
        var blockingLine = Copy(P(classification, "blockingLine"));
        var manualHarness = Copy(P(classification, "manualHarness"));
        var recipeStatus = "unresolved";

        if (recipe is not null && T(P(recipe, "intrinsicLimitation")))
        {
            category = "intrinsic";
            reasonCode = "intrinsic-limitation";
            convertible = false;
            blockingConstruct = S(P(recipe, "intrinsicLimitation"));
            recipeStatus = "intrinsic";
        }
        else if (recipe is not null)
        {
            recipeStatus = "paired";
            if (Eq(P(recipe, "mode"), "host") || Has(recipe, "hostHarness")) suggestedMode = "host";
        }
        else if (example.SourceSha256 == KnownIntegrationSourceSha256)
        {
            recipeStatus = "paired";
        }
        else if (!T(P(example.Raw, "source")) && example.Eligible && example.Standalone != example.IsTest && !ShebangDirective.IsMatch(example.Source))
        {
            recipeStatus = "paired";
        }

        return new JsonObject
        {
            ["exampleId"] = example.ExampleId,
            ["uid"] = Str(example.Uid),
            ["fenceOrdinal"] = example.FenceOrdinal,
            ["fenceCountOnUid"] = example.FenceCountOnUid,
            ["id"] = example.Id,
            ["file"] = Str(example.File),
            ["startLine"] = example.StartLine,
            ["endLine"] = example.EndLine,
            ["sourceSha256"] = example.SourceSha256,
            ["category"] = category,
            ["reasonCode"] = reasonCode,
            ["convertible"] = convertible,
            ["suggestedMode"] = suggestedMode,
            ["entryPoint"] = Copy(P(classification, "entryPoint")),
            ["blockingConstruct"] = blockingConstruct,
            ["blockingLine"] = blockingLine,
            ["manualHarness"] = manualHarness,
            ["recipeStatus"] = recipeStatus,
            ["dependencies"] = Copy(example.Dependencies)
        };
    }

    // ---------------------------------------------------------------------------------------------
    // MODE 1: --run-action-plan [--json]
    // ---------------------------------------------------------------------------------------------
    private int RunPlan()
    {
        var source = _uidScope?.SelectedExamples ?? _normalizedExamples;
        var items = new List<JsonObject>();
        var byCategory = new JsonObject();
        int convertible = 0, nonConvertible = 0, paired = 0, unresolved = 0, intrinsic = 0;
        foreach (var ex in source)
        {
            var item = GetEffectivePlanEntry(ex);
            items.Add(item);
            var category = S(item["category"]);
            byCategory[category] = (int?)byCategory[category] + 1 ?? 1;
            if (T(item["convertible"])) convertible++;
            else nonConvertible++;
            switch (S(item["recipeStatus"]))
            {
                case "paired": paired++; break;
                case "intrinsic": intrinsic++; break;
                default: unresolved++; break;
            }
        }

        if (_o.Json || _o.SummaryJson)
        {
            WriteJson(new JsonObject
            {
                ["schemaVersion"] = 2,
                ["config"] = _configPath,
                ["scopeMode"] = _uidScope is null ? "repository" : "uid",
                ["selectedUids"] = StrArray(_uidScope?.CanonicalSelectors ?? []),
                ["summary"] = new JsonObject
                {
                    ["total"] = items.Count,
                    ["convertible"] = convertible,
                    ["nonConvertible"] = nonConvertible,
                    ["paired"] = paired,
                    ["unresolved"] = unresolved,
                    ["intrinsic"] = intrinsic,
                    ["byCategory"] = byCategory
                },
                ["examples"] = NodeArray(items)
            });
        }
        else
        {
            Out.WriteLine($"Run-action plan for {_configPath} ({items.Count} examples: {paired} paired, {unresolved} unresolved, {intrinsic} intrinsic)");
            foreach (var (category, count) in byCategory) Out.WriteLine($"  {category} : {S(count)}");
            foreach (var item in items)
            {
                var blocker = T(item["blockingConstruct"]) ? $" | blocker line {S(item["blockingLine"])}: {S(item["blockingConstruct"])}" : string.Empty;
                Out.WriteLine($"- {S(item["exampleId"])} [{S(item["category"])}/{S(item["reasonCode"])}] convertible={S(item["convertible"])} status={S(item["recipeStatus"])}{blocker}");
            }
        }

        return 0;
    }

    // ---------------------------------------------------------------------------------------------
    // MODE 2: --explain <uid>
    // ---------------------------------------------------------------------------------------------
    private int RunExplain()
    {
        var targets = SelectTargetExamples(_o.Explain!);
        if (targets.Count == 0)
        {
            if (_o.Json) WriteJson(new JsonObject { ["schemaVersion"] = 2, ["error"] = "example-not-found", ["selector"] = _o.Explain });
            else Err.WriteLine($"Example not found: {_o.Explain}");
            return 3;
        }

        var entries = targets.Select(GetEffectivePlanEntry).ToList();
        if (_o.Json)
        {
            WriteJson(new JsonObject { ["schemaVersion"] = 2, ["selector"] = _o.Explain, ["examples"] = NodeArray(entries) });
            return 0;
        }

        foreach (var e in entries)
        {
            Out.WriteLine($"Example: {S(e["exampleId"])} (id: {S(e["id"])})");
            Out.WriteLine($"  File: {S(e["file"])}:{S(e["startLine"])}");
            Out.WriteLine($"  Category: {S(e["category"])} (reason: {S(e["reasonCode"])})");
            Out.WriteLine($"  Convertible: {S(e["convertible"])} | Suggested mode: {S(e["suggestedMode"])} | Recipe status: {S(e["recipeStatus"])}");
            if (T(e["blockingConstruct"]))
            {
                var lineNote = T(e["blockingLine"]) ? $" (fence line {S(e["blockingLine"])})" : string.Empty;
                Out.WriteLine($"  Blocking construct: {S(e["blockingConstruct"])}{lineNote}");
            }

            var entryPoint = e["entryPoint"];
            if (T(entryPoint))
            {
                Out.WriteLine($"  Entry point: {S(P(entryPoint, "type"))}.{S(P(entryPoint, "method"))} (static={S(P(entryPoint, "isStatic"))}, async={S(P(entryPoint, "isAsync"))}, return={S(P(entryPoint, "returnType"))})");
            }

            var dependencies = e["dependencies"];
            var dependsOn = Arr(P(dependencies, "dependsOn"));
            var depsText = dependsOn.Count > 0 ? string.Join(", ", dependsOn.Select(S)) : "(none)";
            Out.WriteLine($"  Dependencies: {depsText} (preflightPassed={S(P(dependencies, "preflightPassed"))})");
            foreach (var error in Arr(P(dependencies, "errors"))) Out.WriteLine($"  Dependency issue: {S(error)}");
            if (T(e["manualHarness"])) Out.WriteLine($"  Manual harness / guidance: {S(e["manualHarness"])}");
        }

        return 0;
    }

    // ---------------------------------------------------------------------------------------------
    // MODE 3: --check-recipes [--json]
    // ---------------------------------------------------------------------------------------------
    private int RunCheckRecipes()
    {
        var issues = new List<JsonObject>();
        var recipeStatuses = new List<JsonObject>();
        int matchedCount = 0, movedCount = 0, duplicateCount = 0, orphanCount = 0, whitespaceOrphans = 0, semanticOrphans = 0;

        var scopedExamples = _uidScope?.SelectedExamples ?? _normalizedExamples;
        var scopedRecipes = _uidScope is null
            ? _recipes
            : _recipes.Where(recipe =>
            {
                var uid = S(P(recipe, "uid"));
                var exampleId = Has(recipe, "exampleId") && T(P(recipe, "exampleId"))
                    ? S(P(recipe, "exampleId"))
                    : Has(recipe, "fenceOrdinal") && P(recipe, "fenceOrdinal") is not null ? $"{uid}#{S(P(recipe, "fenceOrdinal"))}" : null;
                return exampleId is not null
                    ? _uidScope.SelectedUidSet.Contains(uid) || _uidScope.SelectedExampleIdSet.Contains(exampleId)
                    : _uidScope.SelectedUidSet.Contains(uid) || _uidScope.SelectedExamples.Any(ex => ex.Uid == uid);
            }).ToList();

        var byUid = new Dictionary<string, List<NormalizedRunActionExample>>(StringComparer.Ordinal);
        foreach (var ex in scopedExamples)
        {
            if (!byUid.TryGetValue(ex.UidText, out var list)) byUid[ex.UidText] = list = [];
            list.Add(ex);
        }

        // Check duplicate recipes (same exampleId, same uid+hash, or multiple un-indexed recipes targeting same uid).
        var seenExact = new HashSet<string>(StringComparer.Ordinal);
        var seenUidHash = new HashSet<string>(StringComparer.Ordinal);
        var unindexedCountByUid = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var idx = 0; idx < scopedRecipes.Count; idx++)
        {
            var recipe = scopedRecipes[idx];
            var uid = S(P(recipe, "uid"));
            var hash = RecipeHash(recipe);
            var ordinal = RecipeOrdinal(recipe);
            if (ordinal is not null)
            {
                var exactKey = $"{uid}#{ordinal}";
                if (!seenExact.Add(exactKey))
                {
                    duplicateCount++;
                    issues.Add(new JsonObject
                    {
                        ["kind"] = "duplicate-uid",
                        ["uid"] = uid,
                        ["exampleId"] = exactKey,
                        ["recipeIndex"] = idx,
                        ["sourceSha256"] = hash,
                        ["reason"] = $"Multiple recipes target the same stable exampleId '{exactKey}'."
                    });
                }
            }
            else
            {
                unindexedCountByUid[uid] = unindexedCountByUid.GetValueOrDefault(uid) + 1;
            }

            var uidHashKey = $"{uid}|{hash}";
            if (!seenUidHash.Add(uidHashKey))
            {
                duplicateCount++;
                issues.Add(new JsonObject
                {
                    ["kind"] = "duplicate-uid",
                    ["uid"] = uid,
                    ["exampleId"] = ordinal is not null ? $"{uid}#{ordinal}" : uid,
                    ["recipeIndex"] = idx,
                    ["sourceSha256"] = hash,
                    ["reason"] = $"Duplicate recipe for '{uidHashKey}'."
                });
            }
        }

        foreach (var (uid, count) in unindexedCountByUid)
        {
            if (count > 1)
            {
                duplicateCount++;
                issues.Add(new JsonObject
                {
                    ["kind"] = "duplicate-uid",
                    ["uid"] = uid,
                    ["exampleId"] = uid,
                    ["reason"] = $"Multiple recipes target UID '{uid}' without distinguishing fenceOrdinal/exampleId."
                });
            }
        }

        // Check every recipe for matched / moved / orphaned (whitespace-only vs semantic).
        for (var idx = 0; idx < scopedRecipes.Count; idx++)
        {
            var recipe = scopedRecipes[idx];
            var uid = S(P(recipe, "uid"));
            var hash = RecipeHash(recipe);
            var wsHash = Has(recipe, "whitespaceSha256") && T(P(recipe, "whitespaceSha256")) ? S(P(recipe, "whitespaceSha256")).ToUpperInvariant() : null;
            var ordinal = RecipeOrdinal(recipe);
            var uidFences = byUid.TryGetValue(uid, out var fences) ? fences : [];
            var hashMatch = uidFences.Where(ex => ex.SourceSha256 == hash).ToList();

            if (hashMatch.Count > 0)
            {
                var matchedFence = hashMatch[0];
                _oldManifestByUidAndHash.TryGetValue($"{uid}|{hash}", out var previousEntry);
                int? previousOrdinal = previousEntry is not null && Has(previousEntry, "fenceOrdinal") && T(P(previousEntry, "fenceOrdinal")) ? I(P(previousEntry, "fenceOrdinal")) : null;
                if ((ordinal is not null && matchedFence.FenceOrdinal != ordinal) ||
                    (ordinal is null && previousOrdinal is not null && matchedFence.FenceOrdinal != previousOrdinal))
                {
                    var expected = ordinal ?? previousOrdinal!.Value;
                    movedCount++;
                    issues.Add(new JsonObject
                    {
                        ["kind"] = "moved",
                        ["uid"] = uid,
                        ["expectedExampleId"] = $"{uid}#{expected}",
                        ["matchedExampleId"] = matchedFence.ExampleId,
                        ["expectedFenceOrdinal"] = expected,
                        ["matchedFenceOrdinal"] = matchedFence.FenceOrdinal,
                        ["sourceSha256"] = hash,
                        ["file"] = Str(matchedFence.File),
                        ["suggestedUpdate"] = new JsonObject
                        {
                            ["action"] = "confirm-or-update-ordinal",
                            ["exampleId"] = matchedFence.ExampleId,
                            ["fenceOrdinal"] = matchedFence.FenceOrdinal,
                            ["sourceSha256"] = hash
                        }
                    });
                    recipeStatuses.Add(new JsonObject { ["uid"] = uid, ["exampleId"] = matchedFence.ExampleId, ["status"] = "moved", ["sourceSha256"] = hash });
                }
                else
                {
                    matchedCount++;
                    recipeStatuses.Add(new JsonObject { ["uid"] = uid, ["exampleId"] = matchedFence.ExampleId, ["status"] = "matched", ["sourceSha256"] = hash });
                }

                continue;
            }

            // Recipe did not match any current fence hash -> orphaned!
            orphanCount++;
            NormalizedRunActionExample? candidateFence = null;
            if (ordinal is not null) candidateFence = uidFences.FirstOrDefault(ex => ex.FenceOrdinal == ordinal);
            if (candidateFence is null && uidFences.Count == 1)
            {
                candidateFence = uidFences[0];
            }
            else if (candidateFence is null && uidFences.Count > 1)
            {
                // Prefer a fence whose whitespace hash matches!
                if (wsHash is not null) candidateFence = uidFences.FirstOrDefault(ex => ex.WhitespaceSha256 == wsHash);
                candidateFence ??= uidFences[0];
            }

            string? oldSourceText = null;
            string? SourceOf(JsonNode? entry) =>
                Has(entry, "manifest") && T(P(entry, "manifest")) && Has(P(entry, "manifest"), "source") ? Normalize(S(P(P(entry, "manifest"), "source")))
                : Has(entry, "source") && T(P(entry, "source")) ? Normalize(S(P(entry, "source")))
                : null;
            if (T(P(recipe, "manifest")) && Has(P(recipe, "manifest"), "source") && T(P(P(recipe, "manifest"), "source")))
            {
                oldSourceText = Normalize(S(P(P(recipe, "manifest"), "source")));
            }
            else if (_oldManifestByUidAndHash.TryGetValue($"{uid}|{hash}", out var byUidHash))
            {
                oldSourceText = SourceOf(byUidHash);
            }
            else if (_oldManifestByUidAndHash.TryGetValue($"|{hash}", out var byHash))
            {
                oldSourceText = SourceOf(byHash);
            }

            string diffKind;
            if (candidateFence is null)
            {
                diffKind = "uid-removed";
                semanticOrphans++;
            }
            else
            {
                if (string.IsNullOrEmpty(oldSourceText) && !string.IsNullOrEmpty(candidateFence.File))
                {
                    var headText = GetGitHeadFileText(_root, candidateFence.File);
                    if (!string.IsNullOrEmpty(headText))
                    {
                        foreach (Match fenceMatch in Regex.Matches(headText, @"(?ms)^[ \t]*```(?:csharp|cs)[ \t]*\r?\n(.*?)\r?\n[ \t]*```"))
                        {
                            var candidateOld = Normalize(fenceMatch.Groups[1].Value);
                            if (Hash(candidateOld) == hash)
                            {
                                oldSourceText = candidateOld;
                                break;
                            }
                        }
                    }
                }

                if (wsHash is not null && wsHash == candidateFence.WhitespaceSha256)
                {
                    diffKind = "whitespace-only";
                    whitespaceOrphans++;
                }
                else if (!string.IsNullOrEmpty(oldSourceText))
                {
                    if (CanonicalizeWhitespace(oldSourceText) == CanonicalizeWhitespace(candidateFence.Source))
                    {
                        diffKind = "whitespace-only";
                        whitespaceOrphans++;
                    }
                    else
                    {
                        diffKind = "semantic";
                        semanticOrphans++;
                    }
                }
                else
                {
                    diffKind = "unknown";
                    semanticOrphans++;
                }
            }

            var suggestedAction = diffKind switch
            {
                "whitespace-only" => "update-source-sha256",
                "uid-removed" => "remove-recipe",
                _ => "re-validate-and-apply"
            };
            var suggestedUpdate = candidateFence is not null
                ? new JsonObject
                {
                    ["action"] = suggestedAction,
                    ["uid"] = uid,
                    ["exampleId"] = candidateFence.ExampleId,
                    ["fenceOrdinal"] = candidateFence.FenceOrdinal,
                    ["oldSourceSha256"] = hash,
                    ["newSourceSha256"] = candidateFence.SourceSha256,
                    ["newWhitespaceSha256"] = candidateFence.WhitespaceSha256
                }
                : new JsonObject { ["action"] = "remove-recipe", ["uid"] = uid, ["oldSourceSha256"] = hash };

            issues.Add(new JsonObject
            {
                ["kind"] = "orphaned",
                ["diffKind"] = diffKind,
                ["uid"] = uid,
                ["exampleId"] = candidateFence?.ExampleId ?? (ordinal is not null ? $"{uid}#{ordinal}" : uid),
                ["file"] = Str(candidateFence?.File),
                ["recipeSha256"] = hash,
                ["currentSourceSha256"] = Str(candidateFence?.SourceSha256),
                ["suggestedUpdate"] = suggestedUpdate
            });
            recipeStatuses.Add(new JsonObject
            {
                ["uid"] = uid,
                ["exampleId"] = candidateFence?.ExampleId ?? uid,
                ["status"] = "orphaned",
                ["diffKind"] = diffKind,
                ["recipeSha256"] = hash,
                ["currentSourceSha256"] = Str(candidateFence?.SourceSha256)
            });
        }

        if (_o.Json || _o.SummaryJson)
        {
            WriteJson(new JsonObject
            {
                ["schemaVersion"] = 2,
                ["settingsPath"] = _settingsPath,
                ["normalization"] = new JsonObject
                {
                    ["lineEndings"] = "LF",
                    ["trimTrailingNewlines"] = true,
                    ["preservesLineTrailingWhitespace"] = true,
                    ["whitespaceDiffCanonicalization"] = "LF + trim trailing spaces/tabs per line + trim trailing newlines"
                },
                ["summary"] = new JsonObject
                {
                    ["total"] = _recipes.Count,
                    ["matched"] = matchedCount,
                    ["moved"] = movedCount,
                    ["duplicateUid"] = duplicateCount,
                    ["orphaned"] = orphanCount,
                    ["whitespaceOnlyOrphans"] = whitespaceOrphans,
                    ["semanticOrphans"] = semanticOrphans
                },
                ["issues"] = NodeArray(issues),
                ["recipes"] = NodeArray(recipeStatuses)
            });
        }
        else
        {
            Out.WriteLine($"Recipe check ({_recipes.Count} total): matched={matchedCount} moved={movedCount} duplicate-uid={duplicateCount} orphaned={orphanCount} (whitespace-only={whitespaceOrphans}, semantic={semanticOrphans})");
            foreach (var issue in issues)
            {
                Out.WriteLine($"- [{S(issue["kind"])}] {S(issue["exampleId"])} diff={S(issue["diffKind"])} current={S(issue["currentSourceSha256"])}");
            }
        }

        return issues.Count > 0 ? 1 : 0;
    }

    // ---------------------------------------------------------------------------------------------
    // MODE 4: --resolve-dependencies <uid>
    // ---------------------------------------------------------------------------------------------
    private int RunResolveDependencies()
    {
        var targets = SelectTargetExamples(_o.ResolveDependencies!);
        if (targets.Count == 0)
        {
            WriteJson(new JsonObject { ["schemaVersion"] = 2, ["error"] = "example-not-found", ["selector"] = _o.ResolveDependencies });
            return 3;
        }

        var resolved = targets.Select(ex =>
        {
            var plan = GetEffectivePlanEntry(ex);
            var deps = ex.Dependencies;
            return new JsonObject
            {
                ["exampleId"] = ex.ExampleId,
                ["uid"] = Str(ex.Uid),
                ["fenceOrdinal"] = ex.FenceOrdinal,
                ["id"] = ex.Id,
                ["file"] = Str(ex.File),
                ["category"] = Copy(plan["category"]),
                ["reasonCode"] = Copy(plan["reasonCode"]),
                ["dependsOn"] = Copy(deps["dependsOn"]),
                ["sdk"] = Copy(deps["sdk"]),
                ["frameworkReferences"] = Copy(deps["frameworkReferences"]),
                ["typeOwnership"] = Copy(deps["typeOwnership"]),
                ["missingPackages"] = Copy(deps["missingPackages"]),
                ["ambiguousTypes"] = Copy(deps["ambiguousTypes"]),
                ["unresolvedUsings"] = Copy(deps["unresolvedUsings"]),
                ["preflightPassed"] = T(deps["preflightPassed"]),
                ["errors"] = Copy(deps["errors"])
            };
        }).ToList();
        var allPassed = resolved.All(entry => T(entry["preflightPassed"]));
        JsonObject payload;
        if (resolved.Count == 1)
        {
            var single = resolved[0];
            payload = new JsonObject { ["schemaVersion"] = 2 };
            foreach (var (key, value) in single) payload[key] = Copy(value);
            payload["examples"] = NodeArray(resolved);
        }
        else
        {
            payload = new JsonObject
            {
                ["schemaVersion"] = 2,
                ["selector"] = _o.ResolveDependencies,
                ["preflightPassed"] = allPassed,
                ["examples"] = NodeArray(resolved)
            };
        }

        WriteJson(payload);
        return allPassed ? 0 : 1;
    }
}
