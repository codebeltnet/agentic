using System.Diagnostics;

namespace Agentic.Tooling.Measurement;

/// <summary>
/// Thread-safe record of when each stdout and stderr line arrived, measured from launch. Lines are written to a
/// per-run log with their arrival time so silent intervals can be inspected afterwards.
/// </summary>
internal sealed class OutputTimeline(Stopwatch clock, TextWriter log)
{
    private readonly Lock gate = new();
    private double lastAny;
    private double lastStderr;
    private double maxSilence;
    private double maxStderrSilence;
    private bool completed;

    public double? FirstOutput { get; private set; }

    public double? FirstStderr { get; private set; }

    public long StdoutLines { get; private set; }

    public long StderrLines { get; private set; }

    public void Record(string line, bool isStderr)
    {
        lock (gate)
        {
            // A descendant that outlives the run still feeds the pumps after the caller read the result and closed the log.
            if (completed) return;

            var now = clock.Elapsed.TotalSeconds;
            maxSilence = Math.Max(maxSilence, now - lastAny);
            lastAny = now;
            FirstOutput ??= now;
            if (isStderr)
            {
                maxStderrSilence = Math.Max(maxStderrSilence, now - lastStderr);
                lastStderr = now;
                FirstStderr ??= now;
                StderrLines++;
            }
            else
            {
                StdoutLines++;
            }

            log.Write(now.ToString("0000.000", System.Globalization.CultureInfo.InvariantCulture));
            log.Write(isStderr ? " E " : " O ");
            log.WriteLine(line);
        }
    }

    /// <summary>Seconds since the last line on either stream, for liveness heartbeats.</summary>
    public double SecondsSinceLastOutput()
    {
        lock (gate)
        {
            return clock.Elapsed.TotalSeconds - lastAny;
        }
    }

    public long TotalLines()
    {
        lock (gate)
        {
            return StdoutLines + StderrLines;
        }
    }

    /// <summary>
    /// Closes the timeline at <paramref name="end"/> seconds and returns the silence maxima including the tail. Lines that
    /// arrive later are ignored.
    /// </summary>
    public (double MaxSilence, double MaxStderrSilence) Complete(double end)
    {
        lock (gate)
        {
            completed = true;
            return (Math.Max(maxSilence, end - lastAny), Math.Max(maxStderrSilence, end - lastStderr));
        }
    }
}
