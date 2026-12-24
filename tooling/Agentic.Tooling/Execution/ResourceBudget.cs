using System.Globalization;

namespace Agentic.Tooling.Execution;

/// <summary>
/// The one source of concurrency defaults for repository tooling and test hosts, whichever way they are started. Derived
/// from the host's effective processor capacity (<see cref="Environment.ProcessorCount"/>) and total available memory
/// (<see cref="GCMemoryInfo.TotalAvailableMemoryBytes"/>, not instantaneous free RAM), which respect container and runtime
/// limits, without altering native .NET processor visibility.
/// </summary>
internal static class ResourceBudget
{
    /// <summary>Overrides the test threads of every entry point; an explicit <c>--max-threads</c> still wins over it.</summary>
    public const string MaxTestThreadsEnvironmentVariable = "AGENTIC_MAX_TEST_THREADS";

    /// <summary>Minimum logical-processor capacity reserved per concurrent suite, matching a 4-vCPU CI runner.</summary>
    public const int ProcessorsPerSuiteFloor = 4;

    /// <summary>
    /// Processor capacity budgeted per concurrent suite before scaling beyond two concurrent suites, keeping the two
    /// long xUnit hosts well-fed while reserving headroom for nested child processes.
    /// </summary>
    public const int DefaultProcessorsPerSuite = 3 * ProcessorsPerSuiteFloor;

    /// <summary>
    /// Effective logical-processor capacity budgeted per worker that runs its own child processes (SDK, Git, PowerShell,
    /// DocFX, MSBuild), leaving headroom for them and for competing workloads without a fixed ceiling. Heavyweight xUnit
    /// suites run one at a time, so the active test suite owns the whole worker budget.
    /// </summary>
    public const int ProcessorsPerWorker = 3;

    /// <summary>Minimum total available memory capacity budgeted per concurrent suite host (~2.1-2.6 GiB observed peak per heavy test suite).</summary>
    public const long MemoryPerSuiteBytes = 2L * 1024 * 1024 * 1024;

    /// <summary>Minimum total available memory capacity budgeted per worker (~420 MiB observed per active xUnit test thread).</summary>
    public const long MemoryPerWorkerBytes = 512L * 1024 * 1024;

    /// <summary>The <see cref="Workers"/> budget of the current host.</summary>
    public static int HostWorkers => Workers(Environment.ProcessorCount, GC.GetGCMemoryInfo().TotalAvailableMemoryBytes);

    /// <summary>The test threads of a test host on this machine: the caller's override, or else <see cref="HostWorkers"/>.</summary>
    public static int HostTestThreads => RequestedTestThreads() ?? HostWorkers;

    /// <summary>
    /// Default concurrent suite limit for a host: 1 suite on hosts below two CI floors (&lt;8 LPs), 2 suites on
    /// capable hosts (8-35 LPs) so lightweight suites overlap with the active heavyweight suite, scaling linearly above that.
    /// </summary>
    public static int DefaultConcurrency(int processors)
    {
        var effectiveProcessors = Math.Max(1, processors);
        var byFloor = Math.Max(1, effectiveProcessors / ProcessorsPerSuiteFloor);
        return Math.Min(byFloor, Math.Max(2, effectiveProcessors / DefaultProcessorsPerSuite));
    }

    /// <summary>
    /// How many workers that start child processes, such as xUnit test threads, may run at once on a host. A host too small
    /// for that share keeps one processor free instead: a single worker leaves most of a 4-processor host idle, because
    /// workers mostly wait for their children, and the Tooling suite then outlasts its timeout.
    /// </summary>
    public static int Workers(int processors, long availableMemoryBytes)
    {
        var smallHost = Math.Min(processors, ProcessorsPerSuiteFloor) - 1;
        var byProcessors = Math.Max(1, Math.Max(smallHost, processors / ProcessorsPerWorker));
        var byMemory = (int)Math.Clamp(availableMemoryBytes / MemoryPerWorkerBytes, 1, int.MaxValue);
        return Math.Min(byProcessors, byMemory);
    }

    /// <summary>How many suites may run at once: the requested limit within what processors and memory support.</summary>
    public static int Suites(int processors, long availableMemoryBytes, int maxConcurrency, int suites)
    {
        var byProcessors = Math.Max(1, processors / ProcessorsPerSuiteFloor);
        var byMemory = (int)Math.Clamp(availableMemoryBytes / MemoryPerSuiteBytes, 1, int.MaxValue);
        return Math.Max(1, Math.Min(Math.Min(maxConcurrency, suites), Math.Min(byProcessors, byMemory)));
    }

    /// <summary>The caller's <see cref="MaxTestThreadsEnvironmentVariable"/>, if it is a positive integer.</summary>
    public static int? RequestedTestThreads() => RequestedTestThreads(Environment.GetEnvironmentVariable(MaxTestThreadsEnvironmentVariable));

    /// <summary>The caller's test thread override, or <see langword="null"/> when it is not a positive integer.</summary>
    public static int? RequestedTestThreads(string? value) =>
        int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var threads) && threads > 0 ? threads : null;

    /// <summary>
    /// Test host arguments that carry an xUnit thread limit: unchanged when the caller set <c>--max-threads</c>, otherwise
    /// with <paramref name="threads"/>. Without one, xUnit runs a test collection on every logical processor.
    /// </summary>
    public static string[] WithTestThreads(string[] arguments, int threads) =>
        arguments.Any(argument =>
        {
            var option = argument.Split('=', ':')[0];
            return option.Equals("--max-threads", StringComparison.OrdinalIgnoreCase) || option.Equals("-max-threads", StringComparison.OrdinalIgnoreCase);
        })
            ? arguments
            : [.. arguments, "--max-threads", threads.ToString(CultureInfo.InvariantCulture)];
}
