using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Agentic.Tooling.Diagnostics;

/// <summary>Work counts at one instant. Only verified facts; nothing is estimated.</summary>
internal sealed record ProgressCounts(int Total, int Completed, int Failed, int Active, int Pending);

/// <summary>One unit of work that is currently executing.</summary>
internal sealed record ActiveWork(string Name, double ElapsedSeconds, double? SecondsSinceLastOutput);

/// <summary>How much of a guarded path a progress snapshot must leave alone.</summary>
internal enum ProgressGuard
{
    /// <summary>The path itself: one of the command's input or output files.</summary>
    File,

    /// <summary>The directory and everything inside it, such as a cache or an output tree the command owns.</summary>
    Tree,

    /// <summary>The directory and every existing file inside it, such as a repository the command reads.</summary>
    ExistingFiles,
}

/// <summary>A path <c>--progress-file</c> must not replace, named the way the command's options name it.</summary>
internal sealed record ProgressGuardPath(string Option, string? Path, ProgressGuard Scope = ProgressGuard.File);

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

    /// <summary>
    /// Whether <c>--progress-file</c> may write <paramref name="path"/>: nothing is there, the file is empty, or it holds
    /// an earlier snapshot of this schema. Anything else, including a directory or a file that cannot be read, is
    /// someone's data and is never replaced.
    /// </summary>
    public static bool IsReplaceable(string path)
    {
        if (Directory.Exists(path))
        {
            return false;
        }

        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length == 0)
            {
                return true;
            }

            using var document = JsonDocument.Parse(stream);
            return document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("schema", out var schema)
                && schema.ValueKind == JsonValueKind.String
                && schema.GetString() == Schema;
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

    /// <summary>
    /// Checks a requested <c>--progress-file</c> before the command writes anything, and returns its full path. The path
    /// must not be a directory or overlap any of <paramref name="guards"/>, and an existing file there must be
    /// <see cref="IsReplaceable"/>. Inside a guarded directory an existing file must be an earlier snapshot; an empty
    /// file there is someone's placeholder.
    /// </summary>
    /// <exception cref="ArgumentException">The path is unusable; the message names the conflict.</exception>
    public static string CheckTarget(string requested, IEnumerable<ProgressGuardPath> guards)
    {
        if (string.IsNullOrWhiteSpace(requested))
        {
            throw new ArgumentException("--progress-file cannot be empty.");
        }

        var full = Normalize(requested);
        if (Directory.Exists(full))
        {
            throw Conflict($"--progress-file '{full}' points to a directory.");
        }

        foreach (var guard in guards.Where(guard => !string.IsNullOrWhiteSpace(guard.Path)))
        {
            var other = Normalize(guard.Path!);
            var inside = full.StartsWith(other.EndsWith(System.IO.Path.DirectorySeparatorChar) ? other : other + System.IO.Path.DirectorySeparatorChar, PathComparison);
            var overlaps = string.Equals(full, other, PathComparison) || guard.Scope switch
            {
                ProgressGuard.Tree => inside,
                ProgressGuard.ExistingFiles => inside && File.Exists(full) && (new FileInfo(full).Length == 0 || !IsReplaceable(full)),
                _ => false,
            };
            if (overlaps)
            {
                throw Conflict($"--progress-file '{full}' overlaps {guard.Option} '{other}'.");
            }
        }

        return IsReplaceable(full) ? full : throw Conflict($"--progress-file '{full}' exists and is not a progress snapshot.");

        static ArgumentException Conflict(string problem) => new($"{problem} Choose a separate --progress-file path; nothing was written.");
    }

    private static StringComparison PathComparison =>
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>The full path without trailing separators, except for a root, which keeps its own.</summary>
    private static string Normalize(string path)
    {
        var expanded = System.IO.Path.GetFullPath(path);
        var trimmed = expanded.TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar);
        return trimmed.Length == 0 || trimmed.EndsWith(':') ? expanded : trimmed;
    }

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
            var attempt = 0;
            while (true)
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
                    attempt++;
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
            // Best-effort cleanup of the temporary snapshot file; leaving an orphan behind does not affect the retained snapshot.
        }
    }

    private static string Format(DateTime value) => value.ToString("o", CultureInfo.InvariantCulture);
}
