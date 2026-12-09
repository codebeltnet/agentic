namespace Agentic.Tooling.Measurement;

/// <summary>
/// One measured execution. Every field states its own semantics; fields that a platform cannot measure are
/// <see langword="null"/> rather than estimated.
/// </summary>
internal sealed record MeasuredRun
{
    public const string SchemaId = "codebeltnet/agentic/measurement/1";

    public string Schema { get; init; } = SchemaId;

    public required string Workload { get; init; }

    public required string Audience { get; init; }

    /// <summary>1-based run index within the session. Run 1 is the first execution in a fresh session temp directory.</summary>
    public required int Run { get; init; }

    public required string StartedUtc { get; init; }

    public required string Platform { get; init; }

    public int? ExitCode { get; init; }

    public bool TimedOut { get; init; }

    public required double WallSeconds { get; init; }

    /// <summary>Seconds from launch to the first line on either stream.</summary>
    public double? FirstOutputSeconds { get; init; }

    /// <summary>Seconds from launch to the first stderr line (diagnostic and progress channel).</summary>
    public double? FirstStderrSeconds { get; init; }

    /// <summary>Longest interval without a line on either stream, including launch to first line and last line to exit.</summary>
    public required double MaxSilenceSeconds { get; init; }

    /// <summary>Longest interval without a stderr line, including launch to first stderr line and last stderr line to exit.</summary>
    public required double MaxStderrSilenceSeconds { get; init; }

    public required long StdoutLines { get; init; }

    public required long StderrLines { get; init; }

    /// <summary>Peak memory in MiB and what it means; see <see cref="PeakMemorySemantics"/>.</summary>
    public double? PeakMemoryMiB { get; init; }

    /// <summary>
    /// <c>windows-job-peak-commit</c>: peak committed private memory of all live processes in the Job Object combined.
    /// <c>cgroup-memory-peak</c>: Linux cgroup v2 <c>memory.peak</c> of the enclosing cgroup since the run started (includes
    /// the harness); absent where the kernel cannot reset it per file descriptor (before Linux 6.12).
    /// </summary>
    public string? PeakMemorySemantics { get; init; }

    /// <summary>Processes created in the Job Object, including the root. Windows only.</summary>
    public long? ProcessesCreated { get; init; }

    /// <summary>User plus kernel CPU seconds of the measured tree (Windows job) or enclosing cgroup (Linux, includes harness).</summary>
    public double? CpuSeconds { get; init; }

    /// <summary>
    /// <c>suspended-start-job</c>: created suspended and assigned to the job before its first instruction, so no
    /// descendant escapes accounting. <c>process-tree</c>: portable start without a process group; a timeout kills the
    /// root and the descendants it still parents, and nothing is accounted.
    /// </summary>
    public required string Ownership { get; init; }

    /// <summary>True when processes were still alive in the job after the root exited and output drained.</summary>
    public bool LingeringProcesses { get; init; }

    public required string Command { get; init; }
}
