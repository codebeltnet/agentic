using System.Diagnostics;
using System.Globalization;

namespace Agentic.Tooling.Diagnostics;

/// <summary>
/// Append-only, plain-text operation feedback on stderr. Stdout stays reserved for machine-readable results.
/// <c>[HEARTBEAT]</c> lines report liveness only; they never claim progress that was not verified.
/// </summary>
internal sealed class ProgressWriter(TextWriter writer, string operation, bool quiet, bool heartbeats, TimeSpan heartbeatInterval)
{
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private readonly Lock gate = new();
    private readonly Lock snapshotGate = new();
    private ProgressFile? mirror;
    private string lastEvent = "starting";
    private bool terminal;

    public static readonly TimeSpan DefaultHeartbeatInterval = TimeSpan.FromSeconds(10);

    public TimeSpan HeartbeatInterval { get; } = heartbeatInterval;

    public bool HeartbeatsEnabled => heartbeats && !quiet;

    public TimeSpan Elapsed => clock.Elapsed;

    /// <summary>The progress file this writer mirrors, if any.</summary>
    public string? ProgressFilePath => mirror?.Path;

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
        Write("PROGRESS", detail);
        Snapshot(detail);
    }

    public void Heartbeat(string detail)
    {
        if (HeartbeatsEnabled)
        {
            Write("HEARTBEAT", detail);
        }

        // Liveness only: the snapshot is refreshed, but its last event stays the last substantive one.
        Snapshot(null, detail);
    }

    public void Warning(string detail) => Write("WARN", detail, force: true);

    public void Complete(string detail) => Finish("COMPLETE", "succeeded", detail);

    public void Failed(string detail) => Finish("FAILED", "failed", detail);

    public void Cancelled(string detail) => Finish("CANCELLED", "cancelled", detail);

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
        }
    }

    public static string FormatElapsed(TimeSpan elapsed) => elapsed.TotalSeconds < 60
        ? elapsed.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture) + "s"
        : $"{(int)elapsed.TotalMinutes}m {elapsed.Seconds:00}s";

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
            var active = new ActiveWork(activeDetail ?? lastEvent, Math.Round(clock.Elapsed.TotalSeconds, 1), null);
            mirror.Running(new ProgressCounts(1, 0, 0, 1, 0), [active], lastEvent);
        }
    }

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

    /// <summary>
    /// Ends the operation once: the first terminal state wins, on stderr and in the progress file alike, so a later
    /// failure can never add a contradicting terminal line.
    /// </summary>
    private void Finish(string kind, string state, string detail)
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

            var counts = new ProgressCounts(1, state == "succeeded" ? 1 : 0, state == "failed" ? 1 : 0, 0, 0);
            // A snapshot that cannot be written reports itself through the file's writeFailed callback and turns stale.
            mirror.Terminal(state, counts, detail, new { detail, elapsedSeconds = Math.Round(clock.Elapsed.TotalSeconds, 1) });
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
            writer.WriteLine($"[{kind}] {operation} | {detail} | elapsed: {FormatElapsed(clock.Elapsed)}");
            writer.Flush();
        }
    }
}
