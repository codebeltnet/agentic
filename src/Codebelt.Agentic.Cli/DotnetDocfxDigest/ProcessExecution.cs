using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Agentic.Tooling.Execution;

namespace Codebelt.Agentic.Cli.DotnetDocfxDigest;

internal enum ProcessPermission
{
    NoBuild,
    Git,
    MsBuildEval,
    BuildApiModel,
    SampleCompile,
    DocfxBuild,
    GitHubSearch
}

internal sealed record ProcessResult(int ExitCode, string StdOut, string StdErr);

internal sealed record ProcessProgress(string Phase, string Detail);

internal sealed class ProcessProgressState
{
    private readonly Lock _lock = new();
    private long _lastOutputTimestamp = Stopwatch.GetTimestamp();
    private string? _lastOutputLine;

    public TimeSpan TimeSinceLastOutput => Stopwatch.GetElapsedTime(Volatile.Read(ref _lastOutputTimestamp));

    public void Record(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return;
        }

        lock (_lock)
        {
            _lastOutputLine = line;
            Volatile.Write(ref _lastOutputTimestamp, Stopwatch.GetTimestamp());
        }
    }

    public (TimeSpan TimeSinceLastOutput, string? LastOutputLine) Snapshot()
    {
        lock (_lock)
        {
            return (Stopwatch.GetElapsedTime(_lastOutputTimestamp), _lastOutputLine);
        }
    }
}

internal sealed record ExecutionSettings(
    string Profile,
    int LogicalProcessors,
    long AvailableMemoryBytes,
    int BuildParallelism,
    int SampleParallelism,
    int ProcessTimeoutMinutes,
    bool ConcurrentDocfxVerification);

internal static class DocfxExecutionSettings
{
    public const int DefaultSampleValidationParallelism = 2;
    public const int DefaultProcessTimeoutMinutes = 30;
    public const long HighCapacityMemoryThresholdBytes = 32L * 1024 * 1024 * 1024;

    public static ExecutionSettings ResolveExecutionSettings(Options options)
    {
        var logicalProcessors = Math.Max(1, Environment.ProcessorCount);
        var availableMemoryBytes = Math.Max(0, GC.GetGCMemoryInfo().TotalAvailableMemoryBytes);
        var detectedHighCapacity = logicalProcessors > 8 && availableMemoryBytes > HighCapacityMemoryThresholdBytes;

        var requestedProfile = options.ExecutionProfile ??
                               Environment.GetEnvironmentVariable("DOCFX_DIGEST_EXECUTION_PROFILE") ??
                               "auto";
        var highCapacity = requestedProfile.ToLowerInvariant() switch
        {
            "high-capacity" => true,
            "conservative" => false,
            _ => detectedHighCapacity
        };

        var adaptiveParallelism = highCapacity
            ? Math.Clamp(logicalProcessors / 2, 4, 16)
            : Math.Min(DefaultSampleValidationParallelism, logicalProcessors);
        var buildParallelism = ResolveParallelism(options.BuildParallelism,
            "DOCFX_DIGEST_BUILD_PARALLELISM", adaptiveParallelism, logicalProcessors, 16);
        var sampleParallelism = ResolveParallelism(options.SampleParallelism,
            "DOCFX_DIGEST_SAMPLE_PARALLELISM", adaptiveParallelism, logicalProcessors, 16);
        var timeoutMinutes = ResolvePositiveInteger(options.ProcessTimeoutMinutes,
            "DOCFX_DIGEST_PROCESS_TIMEOUT_MINUTES", DefaultProcessTimeoutMinutes, 1, 180);

        return new ExecutionSettings(
            highCapacity ? "high-capacity" : "conservative",
            logicalProcessors,
            availableMemoryBytes,
            buildParallelism,
            sampleParallelism,
            timeoutMinutes,
            highCapacity && options.VerifyDocfxBuild);
    }

    private static int ResolveParallelism(
        int? optionValue, string environmentVariable, int fallback, int processorCount, int maximum)
    {
        var requested = optionValue ?? ParsePositiveInteger(Environment.GetEnvironmentVariable(environmentVariable));
        return Math.Clamp(requested ?? fallback, 1, Math.Min(processorCount, maximum));
    }

    private static int ResolvePositiveInteger(
        int? optionValue, string environmentVariable, int fallback, int minimum, int maximum)
    {
        var requested = optionValue ?? ParsePositiveInteger(Environment.GetEnvironmentVariable(environmentVariable));
        return Math.Clamp(requested ?? fallback, minimum, maximum);
    }

    private static int? ParsePositiveInteger(string? value)
    {
        return int.TryParse(value, NumberStyles.Integer,
                   CultureInfo.InvariantCulture, out var parsed) && parsed > 0
            ? parsed
            : null;
    }
}

internal sealed class DocfxProcessRunner
{
    private static readonly TimeSpan ProcessStreamDrainTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ProcessHeartbeatInterval = TimeSpan.FromSeconds(10);

    // Per-run process guard state. The fast (default) path forbids dotnet/msbuild/docfx/gh
    // entirely; each external process is tagged with the permission that authorizes it, and
    // the set of allowed permissions is configured from the parsed options before any process runs.
    private readonly Lock _lock = new();
    private readonly Dictionary<string, int> _counts =
        new(StringComparer.OrdinalIgnoreCase) { ["dotnet"] = 0, ["msbuild"] = 0, ["docfx"] = 0, ["gh"] = 0, ["git"] = 0 };
    private readonly HashSet<ProcessPermission> _allowedPermissions;
    private readonly TimeSpan _processTimeout;
    private readonly bool _quietProgress;

    public DocfxProcessRunner(IEnumerable<ProcessPermission> allowedPermissions, TimeSpan processTimeout, bool quietProgress)
    {
        _allowedPermissions = new HashSet<ProcessPermission>(allowedPermissions);
        _processTimeout = processTimeout;
        _quietProgress = quietProgress;
    }

    public static DocfxProcessRunner ForOptions(Options options, TimeSpan timeout)
    {
        var allowed = new HashSet<ProcessPermission> { ProcessPermission.Git };
        if (options.BuildApiModel)
        {
            allowed.Add(ProcessPermission.BuildApiModel);
        }

        if (options.ValidateSamples)
        {
            allowed.Add(ProcessPermission.SampleCompile);
        }

        if (options.VerifyDocfxBuild)
        {
            allowed.Add(ProcessPermission.DocfxBuild);
        }

        if (options.RunActionInventory || options.BuildApiModel || options.ValidateSamples)
        {
            allowed.Add(ProcessPermission.MsBuildEval);
        }

        if (options.SearchExamples)
        {
            allowed.Add(ProcessPermission.GitHubSearch);
        }

        return new DocfxProcessRunner(allowed, timeout, options.QuietProgress);
    }

    public Dictionary<string, int> SnapshotCounts()
    {
        lock (_lock)
        {
            return new Dictionary<string, int>(_counts, StringComparer.OrdinalIgnoreCase);
        }
    }

    public MsBuildProcessResult RunMsBuild(string arguments, string workingDirectory)
    {
        var result = Run("dotnet", arguments, workingDirectory, permission: ProcessPermission.MsBuildEval);
        return new MsBuildProcessResult(result.ExitCode, result.StdOut);
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1068:CancellationToken parameters must come last", Justification = "Preserves existing signature with trailing optional progress argument used across callers and tests.")]
    public ProcessResult Run(string fileName, string arguments, string workingDirectory,
        IReadOnlyDictionary<string, string>? environment = null,
        ProcessPermission permission = ProcessPermission.NoBuild,
        CancellationToken cancellationToken = default,
        ProcessProgress? progress = null)
    {
        // Process guard: count every external process and refuse to launch build/doc/network
        // tooling unless the active options explicitly authorize the corresponding permission.
        // This keeps the default fast path honest — it can never silently shell out to a build.
        lock (_lock)
        {
            var key = NormalizeProcessKey(fileName);
            _counts[key] = _counts.TryGetValue(key, out var current) ? current + 1 : 1;

            if (!_allowedPermissions.Contains(permission))
            {
                throw new InvalidOperationException(
                    $"Process '{fileName}' was blocked by the no-build guard (permission '{permission}'). " +
                    $"The fast Markdown/API-overwrite validation path must not run dotnet, msbuild, docfx, or gh. " +
                    $"Enable the matching option ({DescribePermissionOption(permission)}) to allow it.");
            }
        }

        var psi = new ProcessStartInfo
        {
            Arguments = arguments,
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        if (environment is not null)
        {
            foreach (var (key, value) in environment)
            {
                psi.Environment[key] = value;
            }
        }

        try
        {
            // Resolved against the PATH the child runs with: Process.Start would also search the current directory first.
            psi.FileName = ExecutableResolver.ResolveFor(psi, fileName);
            using var process = Process.Start(psi);
            if (process is null)
            {
                return new ProcessResult(-1, string.Empty, $"Failed to start process '{fileName}'.");
            }

            var stopwatch = Stopwatch.StartNew();
            var progressState = new ProcessProgressState();
            var stdout = new StringBuilder();
            var stderr = new StringBuilder();
            using var stdoutReader = process.StandardOutput;
            using var stderrReader = process.StandardError;
            var stdoutTask = PumpProcessOutputAsync(stdoutReader, stdout, progressState);
            var stderrTask = PumpProcessOutputAsync(stderrReader, stderr, progressState);
            var outputDrain = Task.WhenAll(stdoutTask, stderrTask);
            using var heartbeatCancellation = new CancellationTokenSource();
            var heartbeatTask = progress is null
                ? Task.CompletedTask
                : ReportProcessProgressAsync(process, progress, stopwatch, progressState, heartbeatCancellation.Token);

            if (progress is not null)
            {
                WriteProcessProgress("pending", progress, process.Id, stopwatch.Elapsed, TimeSpan.Zero, null);
            }

            using var timeout = new CancellationTokenSource(_processTimeout);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
            try
            {
                process.WaitForExitAsync(linked.Token).GetAwaiter().GetResult();
                // Descendants can retain the redirected handles after the owned process exits.
                outputDrain.WaitAsync(linked.Token).GetAwaiter().GetResult();
            }
            catch (OperationCanceledException)
            {
                if (!process.HasExited)
                {
                    TryKillProcess(process);
                    process.WaitForExit(ProcessStreamDrainTimeout);
                    outputDrain.Wait((int)ProcessStreamDrainTimeout.TotalMilliseconds, CancellationToken.None);
                }
                var reason = cancellationToken.IsCancellationRequested
                    ? "was cancelled"
                    : string.Create(CultureInfo.InvariantCulture, $"timed out after {_processTimeout.TotalMinutes:0.##} minutes");

                if (progress is not null)
                {
                    WriteProcessProgress("failed", progress, process.Id, stopwatch.Elapsed,
                        progressState.TimeSinceLastOutput, reason);
                }

                string stdoutText;
                string stderrText;
                lock (stdout)
                {
                    stdoutText = stdout.ToString();
                }

                lock (stderr)
                {
                    stderrText = stderr.ToString();
                }

                return new ProcessResult(cancellationToken.IsCancellationRequested ? -2 : -1,
                    stdoutText, stderrText + $"\nProcess '{fileName}' {reason}.");
            }
            finally
            {
                heartbeatCancellation.Cancel();
                try
                {
                    heartbeatTask.GetAwaiter().GetResult();
                }
                catch (OperationCanceledException)
                {
                    // Expected when the process completes between heartbeat intervals.
                }
            }

            if (progress is not null)
            {
                WriteProcessProgress(process.ExitCode == 0 ? "completed" : "failed", progress, process.Id,
                    stopwatch.Elapsed, progressState.TimeSinceLastOutput,
                    process.ExitCode == 0 ? null : $"exit {process.ExitCode}");
            }

            return new ProcessResult(process.ExitCode, stdout.ToString(), stderr.ToString());
        }
        catch (Exception ex)
        {
            return new ProcessResult(-1, string.Empty, $"Failed to run '{fileName} {arguments}': {ex.Message}");
        }
    }

    private async Task ReportProcessProgressAsync(
        Process process,
        ProcessProgress progress,
        Stopwatch stopwatch,
        ProcessProgressState progressState,
        CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            await Task.Delay(ProcessHeartbeatInterval, cancellationToken);
            var snapshot = progressState.Snapshot();
            WriteProcessProgress("working", progress, process.Id, stopwatch.Elapsed,
                snapshot.TimeSinceLastOutput, snapshot.LastOutputLine);
        }
    }

    internal void WriteProcessProgress(
        string state,
        ProcessProgress progress,
        int processId,
        TimeSpan elapsed,
        TimeSpan timeSinceLastOutput,
        string? status)
    {
        var marker = state switch
        {
            "completed" => ColorizeProgressMarker("[\u2713]", "32"),
            "failed" => ColorizeProgressMarker("[x]", "31"),
            "working" => ColorizeProgressMarker("[ ]", "33"),
            _ => "[ ]"
        };
        if (_quietProgress && state is "pending" or "working")
        {
            return;
        }

        var idle = state == "pending"
            ? string.Empty
            : $" | last output {FormatElapsed(timeSinceLastOutput)} ago";
        var current = string.IsNullOrWhiteSpace(status)
            ? string.Empty
            : $" | current: {SanitizeProgressText(status)}";

        DocfxOutput.Error.WriteLine(
            $"  {marker} {progress.Phase} | {progress.Detail} | pid {processId} | elapsed {FormatElapsed(elapsed)}{idle}{current}");
    }

    private static string NormalizeProcessKey(string fileName)
    {
        var name = Path.GetFileNameWithoutExtension(fileName);
        return string.IsNullOrWhiteSpace(name) ? fileName : name.ToLowerInvariant();
    }

    private static string DescribePermissionOption(ProcessPermission permission) => permission switch
    {
        ProcessPermission.BuildApiModel => "--build-api-model",
        ProcessPermission.SampleCompile => "--validate-samples",
        ProcessPermission.DocfxBuild => "--verify-docfx-build",
        ProcessPermission.GitHubSearch => "--search-examples",
        ProcessPermission.MsBuildEval => "--run-action-inventory, --build-api-model, or --validate-samples",
        _ => "an explicit build option"
    };

    private static async Task PumpProcessOutputAsync(
        StreamReader reader, StringBuilder output, ProcessProgressState progressState)
    {
        while (await reader.ReadLineAsync() is { } line)
        {
            lock (output)
            {
                output.AppendLine(line);
            }
            progressState.Record(line);
        }
    }

    internal static string ColorizeProgressMarker(string marker, string ansiColor)
    {
        return DocfxOutput.IsErrorRedirected ? marker : $"\u001b[{ansiColor}m{marker}\u001b[0m";
    }

    internal static string FormatElapsed(TimeSpan elapsed)
    {
        return elapsed.TotalHours >= 1
            ? elapsed.ToString(@"hh\:mm\:ss", CultureInfo.InvariantCulture)
            : elapsed.ToString(@"mm\:ss", CultureInfo.InvariantCulture);
    }

    internal static string SanitizeProgressText(string text)
    {
        var withoutAnsi = Regex.Replace(text, @"\x1B\[[0-?]*[ -/]*[@-~]", string.Empty, RegexOptions.None, TimeSpan.FromSeconds(5));
        var sanitized = Regex.Replace(withoutAnsi.Trim(), @"\s+", " ", RegexOptions.None, TimeSpan.FromSeconds(5));
        const int maxLength = 180;
        return sanitized.Length <= maxLength ? sanitized : sanitized[..maxLength] + "...";
    }

    internal static void TryKillProcess(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch
        {
            // best effort
        }
    }
}
