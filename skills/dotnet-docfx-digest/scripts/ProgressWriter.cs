using System.Diagnostics;
using System.Globalization;

namespace Agentic.Tooling.Diagnostics;

/// <summary>
/// Append-only, plain-text operation feedback on stderr: the one progress reporter of every first-party tool, vendored
/// into each skill that reports progress. Stdout stays reserved for machine-readable results. <c>[HEARTBEAT]</c> lines
/// report liveness only; they never claim progress that was not verified, and they are written only when no line was
/// written for about one heartbeat interval.
/// </summary>
internal sealed class ProgressWriter(TextWriter writer, string operation, bool quiet, bool heartbeats, TimeSpan heartbeatInterval) : IDisposable
{
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private readonly Lock gate = new();
    private readonly Lock snapshotGate = new();
    private ProgressFile? mirror;
    private Timer? keepAlive;
    private string lastEvent = "starting";
    private string activity = "starting";
    private ProgressCounts? counts;
    private TimeSpan lastLine = TimeSpan.Zero;
    private TimeSpan lastSubstantiveLine = TimeSpan.Zero;
    private TimeSpan? lastSnapshot;
    private TimeSpan? lastCountLine;
    private bool terminal;

    public static readonly TimeSpan DefaultHeartbeatInterval = TimeSpan.FromSeconds(10);

    public TimeSpan HeartbeatInterval { get; } = heartbeatInterval;

    public bool HeartbeatsEnabled => heartbeats && !quiet;

    public TimeSpan Elapsed => clock.Elapsed;

    /// <summary>The progress file this writer mirrors, if any.</summary>
    public string? ProgressFilePath => mirror?.Path;

    /// <summary>
    /// Starts reporting one whole command on stderr: the <c>[START]</c> line, an atomic progress snapshot when
    /// <paramref name="progressFile"/> asks for one, and timed heartbeats until the writer is disposed. The timer checks
    /// for silence four times an interval (at most once a second), so a silent stretch gets its first heartbeat about
    /// one interval after the last line.
    /// </summary>
    /// <param name="operation">The command as stderr names it, such as <c>nuget-update audit</c>.</param>
    /// <param name="scope">What the command works on, for the <c>[START]</c> line.</param>
    /// <param name="snapshotOperation">The operation the progress file records, such as <c>dotnet-nuget-update:audit</c>.</param>
    public static ProgressWriter Begin(
        string operation, string scope, string? progressFile, string snapshotOperation, TimeSpan heartbeatInterval, bool quiet, bool noHeartbeat, TextWriter? writer = null)
    {
        var progress = new ProgressWriter(writer ?? Console.Error, operation, quiet, !noHeartbeat, heartbeatInterval);
        if (!string.IsNullOrWhiteSpace(progressFile))
        {
            progress.MirrorTo(new ProgressFile(progressFile, snapshotOperation, heartbeatInterval, progress.Warning));
        }

        progress.Start(progress.mirror is null ? scope : $"{scope} | progressFile={progress.mirror.Path}");
        if (progress.HeartbeatsEnabled || progress.mirror is not null)
        {
            var tick = TimeSpan.FromTicks(Math.Clamp(heartbeatInterval.Ticks / 4, TimeSpan.TicksPerMillisecond * 50, TimeSpan.TicksPerSecond));
            progress.keepAlive = new Timer(_ => progress.Tick(), null, tick, tick);
        }

        return progress;
    }

    /// <summary>
    /// Mirrors this writer's events into an atomic progress snapshot for one whole operation, for hosts that buffer
    /// stderr: running snapshots on every event and heartbeat tick, then one terminal state.
    /// </summary>
    public ProgressWriter MirrorTo(ProgressFile file)
    {
        mirror = file;
        return this;
    }

    public void Start(string detail)
    {
        Write("START", detail);
        Snapshot(detail);
    }

    public void Progress(string detail)
    {
        lock (snapshotGate)
        {
            activity = detail;
        }

        Write("PROGRESS", detail);
        Snapshot(detail);
    }

    /// <summary>
    /// Reports counted work under <paramref name="workActivity"/>. The snapshot carries the counts on every change; a
    /// <c>[PROGRESS]</c> line follows a change at most about once a second, and always once no work is left.
    /// </summary>
    /// <param name="line">The line to print; by default the activity with its done, failed and active counts.</param>
    /// <param name="always">Prints the line for every change, such as one line per finished work item.</param>
    public void Count(string workActivity, ProgressCounts workCounts, string? line = null, bool always = false)
    {
        line ??= $"{workActivity}: {workCounts.Completed}/{workCounts.Total} done, {workCounts.Failed} failed, {workCounts.Active} active";
        bool print;
        lock (snapshotGate)
        {
            if (terminal || (workCounts == counts && workActivity == activity))
            {
                return;
            }

            (activity, counts) = (workActivity, workCounts);
            var now = clock.Elapsed;
            print = always || (workCounts.Active == 0 && workCounts.Pending == 0) || lastCountLine is not { } last || now - last >= TimeSpan.FromSeconds(1);
            if (print)
            {
                lastCountLine = now;
            }
        }

        if (print)
        {
            Write("PROGRESS", line);
        }

        Snapshot(line);
    }

    /// <summary>Records counted work in the snapshot without a line, such as work that has just started.</summary>
    public void Track(string workActivity, ProgressCounts workCounts)
    {
        lock (snapshotGate)
        {
            if (terminal)
            {
                return;
            }

            (activity, counts) = (workActivity, workCounts);
            Snapshot(null);
        }
    }

    /// <summary>
    /// Reports liveness. The line is written only when heartbeats are on and no substantive line was written for about
    /// one interval, so a caller's own timer gets a heartbeat on every tick during silence even when ticks arrive late;
    /// the snapshot is refreshed either way, and its last event stays the last substantive one. Nothing is reported
    /// once the operation has ended.
    /// </summary>
    public void Heartbeat(string detail)
    {
        lock (snapshotGate)
        {
            if (terminal)
            {
                return;
            }

            if (HeartbeatsEnabled && clock.Elapsed - lastSubstantiveLine >= HeartbeatInterval * 0.9)
            {
                Write("HEARTBEAT", detail);
            }

            Snapshot(null, detail);
        }
    }

    public void Warning(string detail) => Write("WARN", detail, force: true);

    public void Complete(string detail, object? outcome = null) => End("COMPLETE", "succeeded", detail, outcome);

    public void Failed(string detail, object? outcome = null) => End("FAILED", "failed", detail, outcome);

    public void Cancelled(string detail, object? outcome = null) => End("CANCELLED", "cancelled", detail, outcome);

    /// <summary>Ends the operation as succeeded or failed; see <see cref="Complete"/> and <see cref="Failed"/>.</summary>
    public void Finish(bool succeeded, string detail, object? outcome = null) => End(succeeded ? "COMPLETE" : "FAILED", succeeded ? "succeeded" : "failed", detail, outcome);

    /// <summary>
    /// Emits liveness heartbeats until cancelled, independent of whether the observed work produces output. With a
    /// progress file the timer also runs when stderr heartbeats are off, so a live operation never looks stale.
    /// </summary>
    public async Task HeartbeatUntilCancelledAsync(Func<string> describe, CancellationToken cancellationToken)
    {
        if (!HeartbeatsEnabled && mirror is null)
        {
            return;
        }

        using var timer = new PeriodicTimer(HeartbeatInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                Heartbeat(describe());
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Cancellation is the expected exit signal for the heartbeat loop.
        }
    }

    public static string FormatElapsed(TimeSpan elapsed) => elapsed.TotalSeconds < 60
        ? elapsed.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture) + "s"
        : $"{(int)elapsed.TotalMinutes}m {elapsed.Seconds:00}s";

    /// <summary>
    /// Records a terminal state when the operation ends without one, such as through an unexpected exception or
    /// cancellation, so the progress file never stays <c>running</c> after the process is gone.
    /// </summary>
    public void EndIfUnfinished(CancellationToken cancellationToken)
    {
        lock (snapshotGate)
        {
            if (terminal)
            {
                return;
            }
        }

        if (cancellationToken.IsCancellationRequested)
        {
            Cancelled("cancelled before a result was reported");
        }
        else
        {
            Failed("ended without reporting a result");
        }
    }

    /// <summary>Stops the heartbeats of <see cref="Begin"/> and records a terminal state if none was reported.</summary>
    public void Dispose()
    {
        keepAlive?.Dispose();
        EndIfUnfinished(CancellationToken.None);
    }

    // Begin's timer: a heartbeat once stderr has been silent, and a snapshot refresh, each about once an interval.
    private void Tick()
    {
        var due = HeartbeatInterval * 0.9;
        var now = clock.Elapsed;
        if ((HeartbeatsEnabled && now - lastLine >= due) || (mirror is not null && (lastSnapshot is not { } snapshot || now - snapshot >= due)))
        {
            Heartbeat(Describe());
        }
    }

    private string Describe()
    {
        lock (snapshotGate)
        {
            return counts is { Total: > 0 } work
                ? $"still {activity} ({work.Completed}/{work.Total} done, {work.Active} active)"
                : $"still {activity}";
        }
    }

    private void Snapshot(string? substantiveEvent, string? activeDetail = null)
    {
        if (mirror is null)
        {
            return;
        }

        lock (snapshotGate)
        {
            if (terminal)
            {
                return;
            }

            lastEvent = substantiveEvent ?? lastEvent;
            lastSnapshot = clock.Elapsed;
            var current = counts ?? new ProgressCounts(1, 0, 0, 1, 0);
            IReadOnlyList<ActiveWork> active = current is { Active: 0, Total: > 0 }
                ? []
                : [new ActiveWork(activeDetail ?? activity, Math.Round(clock.Elapsed.TotalSeconds, 1), null)];
            mirror.Running(current, active, lastEvent);
        }
    }

    /// <summary>
    /// Ends the operation once: the first terminal state wins, on stderr and in the progress file alike, so a later
    /// failure can never add a contradicting terminal line. Work that was still active counts as pending.
    /// </summary>
    private void End(string kind, string state, string detail, object? outcome)
    {
        lock (snapshotGate)
        {
            if (terminal)
            {
                return;
            }

            terminal = true;
            Write(kind, detail, force: true);
            if (mirror is null)
            {
                return;
            }

            ProgressCounts final;
            if (counts is { } work)
            {
                final = work with { Active = 0, Pending = work.Pending + work.Active };
            }
            else
            {
                final = new ProgressCounts(1, state == "succeeded" ? 1 : 0, state == "failed" ? 1 : 0, 0, 0);
            }
            // A snapshot that cannot be written reports itself through the file's writeFailed callback and turns stale.
            mirror.Terminal(state, final, detail, outcome ?? new { detail, elapsedSeconds = Math.Round(clock.Elapsed.TotalSeconds, 1) });
        }
    }

    private void Write(string kind, string detail, bool force = false)
    {
        if (quiet && !force)
        {
            return;
        }

        lock (gate)
        {
            lastLine = clock.Elapsed;
            if (kind != "HEARTBEAT")
            {
                lastSubstantiveLine = lastLine;
            }

            writer.WriteLine($"[{kind}] {operation} | {detail} | elapsed: {FormatElapsed(clock.Elapsed)}");
            writer.Flush();
        }
    }
}
