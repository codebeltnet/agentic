using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Agentic.Tooling.Diagnostics;

/// <summary>Work counts at one instant. Only verified facts; nothing is estimated.</summary>
internal sealed record ProgressCounts(int Total, int Completed, int Failed, int Active, int Pending);

/// <summary>One unit of work that is currently executing.</summary>
internal sealed record ActiveWork(string Name, double ElapsedSeconds, double? SecondsSinceLastOutput);

/// <summary>
/// A small JSON snapshot of a running operation, rewritten atomically on every event and heartbeat, for hosts that
/// buffer a command's output until it exits. A reader correlates it by <c>operationId</c> and <c>pid</c>, and treats a
/// <c>running</c> snapshot whose <c>staleAfterUtc</c> has passed as stale: the writer stopped updating it without
/// recording a terminal state. A terminal state (<c>succeeded</c>, <c>failed</c>, <c>cancelled</c>) is written only once
/// the outcome is known.
/// </summary>
/// <remarks>
/// On Windows a reader that opens the file without delete sharing (the .NET default) makes the atomic replace fail. The
/// writer retries within a short budget, then keeps the previous snapshot and reports the failure through
/// <c>writeFailed</c>; the file is auxiliary to stderr, so contention never fails the operation itself. A read that
/// meets the replace itself can be refused, or find no file, for an instant, so a reader retries.
/// </remarks>
internal sealed class ProgressFile(string path, string operation, TimeSpan heartbeatInterval, Action<string>? writeFailed = null)
{
    public const string Schema = "codebeltnet/agentic/progress/1";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly Lock gate = new();
    private readonly DateTime startedUtc = DateTime.UtcNow;

    public string Path { get; } = System.IO.Path.GetFullPath(path);

    public string OperationId { get; } = Guid.NewGuid().ToString("N");

    /// <summary>A running snapshot gives up quickly: the next event or heartbeat replaces it anyway.</summary>
    internal static TimeSpan RunningWriteBudget { get; } = TimeSpan.FromMilliseconds(500);

    /// <summary>The terminal snapshot is written once, so it waits longer for a reader to let go.</summary>
    internal static TimeSpan TerminalWriteBudget { get; } = TimeSpan.FromSeconds(5);

    /// <summary>Publishes a running snapshot. Returns <see langword="false"/> when the previous snapshot stayed in place.</summary>
    public bool Running(ProgressCounts counts, IReadOnlyList<ActiveWork> active, string lastEvent) =>
        Write("running", counts, active, lastEvent, outcome: null, RunningWriteBudget);

    /// <summary>Publishes the terminal snapshot. Returns <see langword="false"/> when the previous snapshot stayed in place.</summary>
    public bool Terminal(string state, ProgressCounts counts, string lastEvent, object outcome) =>
        Write(state, counts, [], lastEvent, outcome, TerminalWriteBudget);

    private bool Write(string state, ProgressCounts counts, IReadOnlyList<ActiveWork> active, string lastEvent, object? outcome, TimeSpan budget)
    {
        var now = DateTime.UtcNow;
        var snapshot = new
        {
            schema = Schema,
            operation,
            operationId = OperationId,
            pid = Environment.ProcessId,
            state,
            startedUtc = Format(startedUtc),
            updatedUtc = Format(now),
            // Three missed heartbeats. A terminal snapshot never goes stale.
            staleAfterUtc = state == "running" ? Format(now + (heartbeatInterval * 3)) : null,
            heartbeatSeconds = heartbeatInterval.TotalSeconds,
            elapsedSeconds = Math.Round((now - startedUtc).TotalSeconds, 1),
            counts,
            active,
            lastEvent,
            outcome,
        };

        var text = JsonSerializer.Serialize(snapshot, Json);
        var temporary = Path + "." + OperationId + ".tmp";
        lock (gate)
        {
            var clock = Stopwatch.StartNew();
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
                    File.WriteAllText(temporary, text);
                    File.Move(temporary, Path, overwrite: true);
                    return true;
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    if (clock.Elapsed >= budget)
                    {
                        TryDelete(temporary);
                        writeFailed?.Invoke($"progress file {Path} kept its previous snapshot; writing the {state} snapshot failed for {clock.Elapsed.TotalSeconds:0.0} s: {exception.Message}");
                        return false;
                    }

                    Thread.Sleep(Math.Min(50, 5 << Math.Min(attempt, 4)));
                }
            }
        }
    }

    private static void TryDelete(string file)
    {
        try
        {
            File.Delete(file);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static string Format(DateTime value) => value.ToString("o", CultureInfo.InvariantCulture);
}
