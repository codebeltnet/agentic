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

    public int Runs { get; init; } = 3;

    public string[] Only { get; init; } = [];

    public bool Quiet { get; init; }

    public bool NoHeartbeat { get; init; }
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

        Directory.CreateDirectory(options.OutputDirectory);
        var runsPath = Path.Combine(options.OutputDirectory, "runs.jsonl");

        // A fresh temp directory per session, so run 1 starts with empty temp-based build caches.
        var sessionTemp = Path.Combine(Path.GetTempPath(), "agentic-measure-" + Guid.NewGuid().ToString("N")[..12]);
        Directory.CreateDirectory(sessionTemp);
        var environment = new Dictionary<string, string>(set.Environment, StringComparer.Ordinal)
        {
            ["TEMP"] = sessionTemp,
            ["TMP"] = sessionTemp,
            ["TMPDIR"] = sessionTemp,
        };

        await File.WriteAllTextAsync(
            Path.Combine(options.OutputDirectory, "environment.json"),
            JsonSerializer.Serialize(await EnvironmentSnapshot.CaptureAsync(options, sessionTemp, cancellationToken).ConfigureAwait(false), MeasurementJson.Indented),
            cancellationToken).ConfigureAwait(false);

        var total = workloads.Length * options.Runs;
        var progress = new ProgressWriter(stderr, "measure", options.Quiet, !options.NoHeartbeat, ProgressWriter.DefaultHeartbeatInterval);
        progress.Start($"{workloads.Length} workload(s) x {options.Runs} run(s) | sequential | output: {options.OutputDirectory}");
        var completed = 0;
        var failed = 0;
        foreach (var run in Enumerable.Range(1, options.Runs))
        {
            foreach (var workload in workloads)
            {
                var label = $"{workload.Name} run {run}/{options.Runs}";
                var logPath = Path.Combine(options.OutputDirectory, "logs", $"{workload.Name}.{run}.log");
                var result = await MeasuredProcess.RunAsync(
                    workload, run, options.RepositoryRoot, environment, logPath,
                    (liveness, token) => progress.HeartbeatUntilCancelledAsync(() =>
                    {
                        var state = liveness();
                        return $"{completed}/{total} completed | running {label} | child output lines: {state.OutputLines}, last {state.SecondsSinceLastOutput.ToString("0", CultureInfo.InvariantCulture)}s ago (liveness only)";
                    }, token),
                    cancellationToken).ConfigureAwait(false);

                await AppendLineAsync(runsPath, JsonSerializer.Serialize(result, MeasurementJson.Options), cancellationToken).ConfigureAwait(false);
                completed++;
                var outcome = result.TimedOut ? "TIMEOUT" : $"exit {result.ExitCode}";
                if (result.TimedOut || result.ExitCode != 0)
                {
                    failed++;
                }

                progress.Progress($"{completed}/{total} completed | {failed} non-zero | {label}: {outcome}, {result.WallSeconds.ToString("0.00", CultureInfo.InvariantCulture)}s");
            }
        }

        progress.Complete($"{completed}/{total} runs measured | {failed} non-zero or timed out | {runsPath}");
        stdout.WriteLine(runsPath);
        return 0;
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

    private static async Task AppendLineAsync(string path, string line, CancellationToken cancellationToken)
    {
        // One complete line per write keeps the JSONL file valid even if the session is interrupted.
        await using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read);
        var bytes = Encoding.UTF8.GetBytes(line + "\n");
        await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
    }
}
