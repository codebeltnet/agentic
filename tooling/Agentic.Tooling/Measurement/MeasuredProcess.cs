using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using Agentic.Tooling.Execution;

namespace Agentic.Tooling.Measurement;

/// <summary>Live state of a running measurement, exposed for liveness heartbeats.</summary>
internal sealed record RunLiveness(double ElapsedSeconds, long OutputLines, double SecondsSinceLastOutput);

/// <summary>
/// Executes one workload run through <see cref="ChildProcess"/> and measures it. On Windows the Job Object accounting
/// supplies peak memory, process count and CPU; on Linux the enclosing cgroup supplies memory and CPU, and process
/// counts are reported as unavailable rather than estimated.
/// </summary>
internal static class MeasuredProcess
{
    public static async Task<MeasuredRun> RunAsync(
        Workload workload,
        int run,
        string repositoryRoot,
        IReadOnlyDictionary<string, string> environment,
        string logPath,
        Func<Func<RunLiveness>, CancellationToken, Task>? onStarted,
        CancellationToken cancellationToken)
    {
        var request = new ChildProcessRequest(
            workload.Command[0],
            workload.Command.Skip(1).ToArray(),
            Path.GetFullPath(Path.Combine(repositoryRoot, workload.WorkingDirectory)),
            environment,
            TimeSpan.FromSeconds(workload.TimeoutSeconds));

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(logPath))!);
        await using var log = new StreamWriter(logPath, append: false);
        var clock = new Stopwatch();
        var timeline = new OutputTimeline(clock, log);
        var startedUtc = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);
        using var liveness = new CancellationTokenSource();
        var observer = Task.CompletedTask;
        var cpuBefore = OperatingSystem.IsWindows() ? null : CgroupCpuSeconds();
        using var memoryPeak = OperatingSystem.IsWindows() ? null : CgroupMemoryPeak.Start();

        clock.Start();
        ChildProcessOutcome outcome;
        try
        {
            outcome = await ChildProcess.RunAsync(
                request,
                timeline.Record,
                () => observer = onStarted?.Invoke(() => Liveness(clock, timeline), liveness.Token) ?? Task.CompletedTask,
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            await liveness.CancelAsync().ConfigureAwait(false);
            await observer.ConfigureAwait(false);
        }
        if (outcome.Cancelled)
        {
            throw new OperationCanceledException(cancellationToken);
        }

        var wall = outcome.Elapsed.TotalSeconds;
        var (maxSilence, maxStderrSilence) = timeline.Complete(wall);
        var accounting = outcome.Accounting;
        var cpuAfter = OperatingSystem.IsWindows() ? null : CgroupCpuSeconds();
        var cgroupPeak = memoryPeak?.ReadBytes();
        return new MeasuredRun
        {
            Workload = workload.Name,
            Audience = workload.Audience,
            Run = run,
            StartedUtc = startedUtc,
            Platform = PlatformLabel(),
            ExitCode = outcome.ExitCode,
            TimedOut = outcome.TimedOut,
            WallSeconds = Round(wall),
            FirstOutputSeconds = Round(timeline.FirstOutput),
            FirstStderrSeconds = Round(timeline.FirstStderr),
            MaxSilenceSeconds = Round(maxSilence),
            MaxStderrSilenceSeconds = Round(maxStderrSilence),
            StdoutLines = timeline.StdoutLines,
            StderrLines = timeline.StderrLines,
            PeakMemoryMiB = accounting?.PeakCommitMiB ?? (cgroupPeak is { } bytes ? Math.Round(bytes / 1048576.0, 1) : null),
            PeakMemorySemantics = accounting is not null ? "windows-job-peak-commit" : cgroupPeak is null ? null : "cgroup-memory-peak",
            ProcessesCreated = accounting?.TotalProcesses,
            CpuSeconds = accounting is not null
                ? Round(accounting.CpuSeconds)
                : cpuBefore is { } before && cpuAfter is { } after ? Round(after - before) : null,
            Ownership = outcome.Ownership,
            LingeringProcesses = outcome.LingeringProcesses,
            Command = string.Join(' ', workload.Command),
        };
    }

    private static RunLiveness Liveness(Stopwatch clock, OutputTimeline timeline) =>
        new(clock.Elapsed.TotalSeconds, timeline.TotalLines(), timeline.SecondsSinceLastOutput());

    private static double? CgroupCpuSeconds()
    {
        const string path = "/sys/fs/cgroup/cpu.stat";
        if (!File.Exists(path))
        {
            return null;
        }

        foreach (var line in File.ReadLines(path))
        {
            if (line.StartsWith("usage_usec ", StringComparison.Ordinal))
            {
                return long.Parse(line.AsSpan(11), CultureInfo.InvariantCulture) / 1_000_000.0;
            }
        }

        return null;
    }

    /// <summary>
    /// The enclosing cgroup's peak memory since this run started. <c>memory.peak</c> is a high-water mark since the
    /// cgroup was created, which would include earlier workloads and whatever ran before the harness; Linux 6.12 and
    /// later reset it for one file descriptor. Where that reset is unavailable no peak is reported at all.
    /// </summary>
    private sealed class CgroupMemoryPeak(Microsoft.Win32.SafeHandles.SafeFileHandle handle) : IDisposable
    {
        private const string Path = "/sys/fs/cgroup/memory.peak";

        public static CgroupMemoryPeak? Start()
        {
            try
            {
                var handle = File.OpenHandle(Path, FileMode.Open, FileAccess.ReadWrite);
                try
                {
                    RandomAccess.Write(handle, "reset\n"u8, 0);
                    return new CgroupMemoryPeak(handle);
                }
                catch (IOException)
                {
                    handle.Dispose();
                    return null;
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }

        public long? ReadBytes()
        {
            try
            {
                Span<byte> buffer = stackalloc byte[64];
                var read = RandomAccess.Read(handle, buffer, 0);
                return long.TryParse(System.Text.Encoding.ASCII.GetString(buffer[..read]).Trim(), CultureInfo.InvariantCulture, out var value) ? value : null;
            }
            catch (IOException)
            {
                return null;
            }
        }

        public void Dispose() => handle.Dispose();
    }

    private static string PlatformLabel() =>
        $"{RuntimeInformation.OSDescription.Trim()} {RuntimeInformation.OSArchitecture}".ToLowerInvariant();

    private static double Round(double value) => Math.Round(value, 3);

    private static double? Round(double? value) => value is { } v ? Math.Round(v, 3) : null;
}
