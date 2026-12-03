using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Agentic.Tooling.Diagnostics;

namespace Agentic.Tooling.Measurement;

internal sealed record MeasureOptions
{
    public required string WorkloadsPath { get; init; }

    public required string RepositoryRoot { get; init; }

    public required string OutputDirectory { get; init; }

    public string? ProgressFile { get; init; }

    public int Runs { get; init; } = 3;

    public string[] Only { get; init; } = [];

    public bool Quiet { get; init; }

    public bool NoHeartbeat { get; init; }

    public int HeartbeatSeconds { get; init; } = (int)ProgressWriter.DefaultHeartbeatInterval.TotalSeconds;
}

/// <summary>
/// Runs every selected workload <see cref="MeasureOptions.Runs"/> times, run-major (all workloads for run 1, then
/// run 2, ...), sequentially so runs never contend with each other. Appends one JSON line per run to
/// <c>runs.jsonl</c> and writes each run's timestamped output to <c>logs/</c>.
/// </summary>
internal static class MeasureCommand
{
    public static async Task<int> RunAsync(MeasureOptions options, TextWriter stdout, TextWriter stderr, CancellationToken cancellationToken)
    {
        var set = WorkloadSet.Load(options.WorkloadsPath);
        var unknown = options.Only.Except(set.Workloads.Select(w => w.Name), StringComparer.Ordinal).ToArray();
        if (unknown.Length > 0)
        {
            stderr.WriteLine($"Unknown workload(s): {string.Join(", ", unknown)}");
            return 2;
        }

        var workloads = Select(set, options.Only);
        if (workloads.Length == 0)
        {
            stderr.WriteLine("No workload applies to this platform and selection.");
            return 2;
        }

        var runsPath = Path.Combine(options.OutputDirectory, "runs.jsonl");
        var environmentPath = Path.Combine(options.OutputDirectory, "environment.json");
        var logsDirectory = Path.Combine(options.OutputDirectory, "logs");
        var progressPath = Path.GetFullPath(options.ProgressFile ?? Path.Combine(options.OutputDirectory, "progress.json"));
        if (FindProgressPathConflict(progressPath, options.WorkloadsPath, options.OutputDirectory, runsPath, environmentPath, logsDirectory) is { } conflict)
        {
            stderr.WriteLine($"[FAILED] measure | Progress file '{progressPath}' overlaps {conflict}. Choose a separate --progress-file path.");
            return 2;
        }

        if (HasExistingSession(runsPath, environmentPath, logsDirectory))
        {
            stderr.WriteLine($"[FAILED] measure | Output directory '{options.OutputDirectory}' already contains a measurement session. Choose a new --out directory so sessions are not mixed.");
            return 2;
        }

        Directory.CreateDirectory(options.OutputDirectory);

        var total = workloads.Length * options.Runs;
        var progress = new ProgressWriter(stderr, "measure", options.Quiet, !options.NoHeartbeat, TimeSpan.FromSeconds(options.HeartbeatSeconds));
        var progressFile = new ProgressFile(progressPath, "measure", progress.HeartbeatInterval, progress.Warning);
        progress.Start($"{workloads.Length} workload(s) x {options.Runs} run(s) | sequential | output: {options.OutputDirectory} | progress file: {progressFile.Path}");

        var completed = 0;
        var failed = 0;
        try
        {
            // A fresh temp directory per session, so run 1 starts with empty temp-based build caches.
            var sessionTemp = Path.Combine(Path.GetTempPath(), "agentic-measure-" + Guid.NewGuid().ToString("N")[..12]);
            Directory.CreateDirectory(sessionTemp);
            var environment = new Dictionary<string, string>(set.Environment, StringComparer.Ordinal)
            {
                ["TEMP"] = sessionTemp,
                ["TMP"] = sessionTemp,
                ["TMPDIR"] = sessionTemp,
            };

            var environmentClock = Stopwatch.StartNew();
            progressFile.Running(new ProgressCounts(total, 0, 0, 0, total), [new ActiveWork("environment-snapshot", 0, null)], "capturing environment");
            Dictionary<string, object?> snapshot;
            using (var envHeartbeatStop = new CancellationTokenSource())
            {
                var envHeartbeat = HeartbeatAsync(
                    progress,
                    progressFile,
                    () => $"0/{total} completed | capturing environment (liveness only)",
                    () => (new ProgressCounts(total, 0, 0, 0, total), [new ActiveWork("environment-snapshot", Math.Round(environmentClock.Elapsed.TotalSeconds, 1), null)]),
                    envHeartbeatStop.Token);
                try
                {
                    snapshot = await EnvironmentSnapshot.CaptureAsync(options, sessionTemp, cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    await envHeartbeatStop.CancelAsync().ConfigureAwait(false);
                    await envHeartbeat.ConfigureAwait(false);
                }
            }

            await File.WriteAllTextAsync(
                environmentPath,
                JsonSerializer.Serialize(snapshot, MeasurementJson.Indented),
                cancellationToken).ConfigureAwait(false);

            foreach (var run in Enumerable.Range(1, options.Runs))
            {
                foreach (var workload in workloads)
                {
                    var label = $"{workload.Name} run {run}/{options.Runs}";
                    var logPath = Path.Combine(logsDirectory, $"{workload.Name}.{run}.log");
                    progressFile.Running(new ProgressCounts(total, completed, failed, 1, total - completed - 1), [new ActiveWork(label, 0, 0)], $"started {label}");
                    var result = await MeasuredProcess.RunAsync(
                        workload, run, options.RepositoryRoot, environment, logPath,
                        (liveness, token) => HeartbeatAsync(
                            progress,
                            progressFile,
                            () =>
                            {
                                var state = liveness();
                                return $"{completed}/{total} completed | running {label} | child output lines: {state.OutputLines}, last {state.SecondsSinceLastOutput.ToString("0", CultureInfo.InvariantCulture)}s ago (liveness only)";
                            },
                            () =>
                            {
                                var state = liveness();
                                return (
                                    new ProgressCounts(total, completed, failed, 1, total - completed - 1),
                                    [new ActiveWork(label, Math.Round(state.ElapsedSeconds, 1), Math.Round(state.SecondsSinceLastOutput, 1))]);
                            },
                            token),
                        cancellationToken).ConfigureAwait(false);

                    await AppendLineAsync(runsPath, JsonSerializer.Serialize(result, MeasurementJson.Options), cancellationToken).ConfigureAwait(false);
                    completed++;
                    var outcome = result.TimedOut ? "TIMEOUT" : $"exit {result.ExitCode}";
                    if (result.TimedOut || result.ExitCode != 0)
                    {
                        failed++;
                    }

                    progress.Progress($"{completed}/{total} completed | {failed} non-zero | {label}: {outcome}, {result.WallSeconds.ToString("0.00", CultureInfo.InvariantCulture)}s");
                    progressFile.Running(new ProgressCounts(total, completed, failed, 0, total - completed), [], $"{label}: {outcome}");
                }
            }

            var summary = $"{completed}/{total} runs measured | {failed} non-zero or timed out | {runsPath}";
            progressFile.Terminal("succeeded", new ProgressCounts(total, completed, failed, 0, 0), summary, new { exitCode = 0, runsPath, completed, failed });
            progress.Complete(summary);
            stdout.WriteLine(runsPath);
            return 0;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            progressFile.Terminal("cancelled", new ProgressCounts(total, completed, failed, 0, total - completed), "cancelled by user", new { exitCode = 130, runsPath, completed, failed });
            throw;
        }
        catch (Exception exception)
        {
            progressFile.Terminal("failed", new ProgressCounts(total, completed, failed, 0, total - completed), exception.Message, new { exitCode = 1, runsPath, completed, failed, error = exception.Message });
            progress.Failed(exception.Message);
            return 1;
        }
    }

    /// <summary>
    /// Without <paramref name="only"/>, every workload except those that require explicit selection; with it, exactly the
    /// named workloads. Either way, only workloads that apply to the current platform.
    /// </summary>
    internal static Workload[] Select(WorkloadSet set, string[] only) =>
        (only.Length == 0
            ? set.Workloads.Where(w => !w.RequiresExplicitSelection)
            : set.Workloads.Where(w => only.Contains(w.Name, StringComparer.Ordinal)))
        .Where(w => w.AppliesToCurrentPlatform())
        .ToArray();

    private static string? FindProgressPathConflict(
        string progressPath,
        string workloadsPath,
        string outputDirectory,
        string runsPath,
        string environmentPath,
        string logsDirectory)
    {
        var comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        if (IsSamePath(progressPath, workloadsPath, comparison))
        {
            return $"the workload file '{Path.GetFullPath(workloadsPath)}'";
        }

        if (IsSamePath(progressPath, runsPath, comparison))
        {
            return $"the results file '{Path.GetFullPath(runsPath)}'";
        }

        if (IsSamePath(progressPath, environmentPath, comparison))
        {
            return $"the environment snapshot '{Path.GetFullPath(environmentPath)}'";
        }

        if (IsSamePath(progressPath, outputDirectory, comparison))
        {
            return $"the output directory '{Path.GetFullPath(outputDirectory)}'";
        }

        if (IsSameOrUnderDirectory(progressPath, logsDirectory, comparison))
        {
            return $"the per-run logs directory '{Path.GetFullPath(logsDirectory)}'";
        }

        return null;
    }

    private static bool IsSamePath(string left, string right, StringComparison comparison) =>
        string.Equals(
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(left)),
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(right)),
            comparison);

    private static bool IsSameOrUnderDirectory(string candidate, string directory, StringComparison comparison)
    {
        var fullCandidate = Path.TrimEndingDirectorySeparator(Path.GetFullPath(candidate));
        var fullDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        return fullCandidate.Equals(fullDirectory, comparison) ||
               fullCandidate.StartsWith(fullDirectory + Path.DirectorySeparatorChar, comparison);
    }

    private static bool HasExistingSession(string runsPath, string environmentPath, string logsDirectory) =>
        File.Exists(runsPath) ||
        File.Exists(environmentPath) ||
        (Directory.Exists(logsDirectory) && Directory.EnumerateFileSystemEntries(logsDirectory).Any());

    private static async Task HeartbeatAsync(
        ProgressWriter progress,
        ProgressFile progressFile,
        Func<string> describeStderr,
        Func<(ProgressCounts Counts, IReadOnlyList<ActiveWork> Active)> describeFile,
        CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(progress.HeartbeatInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                progress.Heartbeat(describeStderr());
                var (counts, active) = describeFile();
                progressFile.Running(counts, active, "heartbeat");
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private static async Task AppendLineAsync(string path, string line, CancellationToken cancellationToken)
    {
        // One complete line per write keeps the JSONL file valid even if the session is interrupted.
        await using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read);
        var bytes = Encoding.UTF8.GetBytes(line + "\n");
        await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
    }
}
