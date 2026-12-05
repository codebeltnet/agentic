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

    public static readonly TimeSpan DefaultHeartbeatInterval = TimeSpan.FromSeconds(10);

    public TimeSpan HeartbeatInterval { get; } = heartbeatInterval;

    public bool HeartbeatsEnabled => heartbeats && !quiet;

    public TimeSpan Elapsed => clock.Elapsed;

    public void Start(string detail) => Write("START", detail);

    public void Progress(string detail) => Write("PROGRESS", detail);

    public void Heartbeat(string detail)
    {
        if (HeartbeatsEnabled)
        {
            Write("HEARTBEAT", detail);
        }
    }

    public void Warning(string detail) => Write("WARN", detail, force: true);

    public void Complete(string detail) => Write("COMPLETE", detail, force: true);

    public void Failed(string detail) => Write("FAILED", detail, force: true);

    /// <summary>Emits liveness heartbeats until cancelled, independent of whether the observed work produces output.</summary>
    public async Task HeartbeatUntilCancelledAsync(Func<string> describe, CancellationToken cancellationToken)
    {
        if (!HeartbeatsEnabled)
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
