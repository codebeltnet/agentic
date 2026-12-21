using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Agentic.Tooling.Diagnostics;
using Agentic.Tooling.Execution;

namespace Agentic.Tooling.Validation;

internal sealed class ValidateLocalOptions
{
    public int MaxConcurrency { get; init; } = ResourceBudget.DefaultConcurrency(Environment.ProcessorCount);

    /// <summary>The host's processors and memory that <see cref="ResourceBudget"/> divides between suites.</summary>
    public int Processors { get; init; } = Environment.ProcessorCount;

    public long AvailableMemoryBytes { get; init; } = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;

    public int TimeoutSeconds { get; init; } = 900;

    public int DeadlineSeconds { get; init; }

    public string? OutputRoot { get; init; }

    public string? WorkflowPath { get; init; }

    public string? RepositoryRoot { get; init; }

    public string? ProgressFile { get; init; }

    public bool ListSuites { get; init; }

    public bool Json { get; init; }

    public bool Quiet { get; init; }

    public bool NoHeartbeat { get; init; }

    public int HeartbeatSeconds { get; init; } = (int)ProgressWriter.DefaultHeartbeatInterval.TotalSeconds;

    /// <summary>
    /// The command each suite runs under, given <c>validate-repository --repository-root &lt;root&gt; --suite &lt;name&gt;</c>;
    /// <see langword="null"/> runs this tool's own <c>validate-repository</c> and refuses suite names it does not define.
    /// </summary>
    public IReadOnlyList<string>? SuiteLauncher { get; init; }

    /// <summary>
    /// Optional preparation override for tests; when <see langword="null"/>, real repository runs (those using the default
    /// suite launcher) run <see cref="ValidationPreparation.PrepareAsync"/> once before dispatching suites.
    /// </summary>
    internal Func<string, IReadOnlyList<SuiteEntry>, string, int, ProgressWriter, CancellationToken, Task<PreparationResult?>>? PrepareAsync { get; init; }
}

/// <summary>One row of <c>summary.json</c> (schema <c>codebeltnet/agentic/local-validation/2</c>).</summary>
internal sealed record SuiteResult(
    string Name, string Command, string Suite, string Status, int? ExitCode, double Seconds, string? Log, bool Verified, IReadOnlyList<string> Details, string? TimeoutScope = null);

/// <summary>
/// Runs the complete deterministic CI validation matrix locally: one process per suite, bounded concurrency, per-suite
/// timeouts and a run deadline that kill whole process trees, terminal-marker verification, a per-suite log and an
/// atomically written <c>summary.json</c>. Progress and heartbeats go to stderr and to a progress file; stdout receives
/// only the summary path, or the summary itself with <c>--json</c>.
/// </summary>
internal static class ValidateLocalCommand
{
    public const string SummarySchema = "codebeltnet/agentic/local-validation/2";

    private static readonly JsonSerializerOptions SummaryJson = new() { WriteIndented = true };

    public static async Task<int> RunAsync(ValidateLocalOptions options, TextWriter stdout, TextWriter stderr, CancellationToken cancellationToken)
    {
        var repositoryRoot = ResolveRepositoryRoot(options.RepositoryRoot);
        var workflow = Path.GetFullPath(options.WorkflowPath ?? Path.Combine(repositoryRoot, ".github", "workflows", "verify.yml"));
        IReadOnlyList<SuiteEntry> matrix;
        string outputRoot;
        try
        {
            matrix = SuiteMatrix.Load(workflow);
            if (options.ListSuites)
            {
                foreach (var entry in matrix)
                {
                    stdout.WriteLine($"{entry.Name} -> {entry.Command}");
                }

                return 0;
            }

            var unknown = matrix.Where(entry => options.SuiteLauncher is null && !SuiteMatrix.RepositorySuites.Contains(entry.Suite, StringComparer.Ordinal)).Select(entry => entry.Suite).ToArray();
            if (unknown.Length > 0)
            {
                throw new ValidationSetupException($"Validation workflow references unknown suite(s): {string.Join(", ", unknown)}.");
            }

            outputRoot = Path.GetFullPath(options.OutputRoot ?? Path.Combine(repositoryRoot, ".bot", "validation-workspace"));
            switch (await ScratchLocation.CheckAsync(repositoryRoot, outputRoot, cancellationToken).ConfigureAwait(false))
            {
                case ScratchVerdict.OutsideBot:
                    throw new ValidationSetupException($"Validation output inside the repository must stay under '{Path.Combine(Path.GetFullPath(repositoryRoot), ".bot")}' (got '{outputRoot}').");
                case ScratchVerdict.NotIgnored:
                    throw new ValidationSetupException($"Refusing to write validation output to '{outputRoot}' because git does not ignore it. Restore the '.bot/*' ignore rule before writing validation logs there.");
            }
        }
        catch (ValidationSetupException exception)
        {
            stderr.WriteLine($"[FAILED] validate-local | {exception.Message}");
            return 1;
        }

        var logRoot = Path.Combine(outputRoot, DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(logRoot);
        var (activeLimit, testThreadsPerSuite) = ResourceBudget.For(options.Processors, options.AvailableMemoryBytes, options.MaxConcurrency, matrix.Count);
        var progress = new ProgressWriter(stderr, "validate-local", options.Quiet, !options.NoHeartbeat, TimeSpan.FromSeconds(options.HeartbeatSeconds));
        var progressFile = new ProgressFile(options.ProgressFile ?? Path.Combine(outputRoot, "progress.json"), "validate-local", progress.HeartbeatInterval, progress.Warning);
        var run = new MatrixRun(matrix, repositoryRoot, logRoot, options.TimeoutSeconds, options.SuiteLauncher ?? SuiteEntry.DefaultLauncher, testThreadsPerSuite, progress, progressFile);

        progress.Start($"{matrix.Count} CI-matrix suites | concurrency: {activeLimit} | test threads per suite: {testThreadsPerSuite} | per-suite timeout: {Describe(options.TimeoutSeconds)} | logs: {logRoot} | progress file: {progressFile.Path}");
        run.Publish("started");

        var startedUtc = DateTime.UtcNow;
        var clock = Stopwatch.StartNew();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (options.DeadlineSeconds > 0)
        {
            stop.CancelAfter(TimeSpan.FromSeconds(options.DeadlineSeconds));
        }

        using var heartbeatStop = new CancellationTokenSource();
        var heartbeat = progress.HeartbeatUntilCancelledAsync(run.DescribeLiveness, heartbeatStop.Token);
        var heartbeatFile = run.RefreshProgressFileAsync(progress.HeartbeatInterval, heartbeatStop.Token);

        // Run heavyweight suites (Tooling, Docfx, Templates) one at a time so each owns its internal parallelism without
        // competing against peer heavy test or build hosts, while lightweight suites (Worktrees, Pr) overlap in spare slots.
        var pending = matrix
            .OrderBy(entry => entry.Suite switch
            {
                "Tooling" => 0,
                "Docfx" => 1,
                "Templates" => 2,
                "Worktrees" => 3,
                "Pr" => 4,
                _ => 5,
            })
            .ToList();
        var running = new List<(SuiteEntry Entry, Task<SuiteResult> Task)>();
        PreparationResult? preparation = null;
        try
        {
            var prepare = options.PrepareAsync ?? (options.SuiteLauncher is null ? ValidationPreparation.PrepareAsync : null);
            if (prepare is not null)
            {
                run.StartPhase("prepare");
                try
                {
                    preparation = await prepare(repositoryRoot, matrix, logRoot, options.TimeoutSeconds, progress, stop.Token).ConfigureAwait(false);
                }
                finally
                {
                    run.EndPhase("prepare");
                }

                if (preparation is not null && preparation.Status != "PASS")
                {
                    progress.Warning($"mandatory preparation failed ({preparation.Status}): {preparation.Detail ?? "unknown error"}");
                }
            }

            if (preparation is null || preparation.Status == "PASS")
            {
                run.PreparedArtifactsPath = preparation?.ManifestPath;
                while (pending.Count > 0 || running.Count > 0)
                {
                    while (pending.Count > 0 && running.Count < activeLimit && !stop.IsCancellationRequested)
                    {
                        var heavyweightActive = running.Any(item => SuiteMatrix.IsHeavyweightSuite(item.Entry.Suite));
                        var nextIndex = pending.FindIndex(entry => !heavyweightActive || !SuiteMatrix.IsHeavyweightSuite(entry.Suite));
                        if (nextIndex < 0)
                        {
                            break;
                        }

                        var next = pending[nextIndex];
                        pending.RemoveAt(nextIndex);
                        running.Add((next, run.RunSuiteAsync(next, stop.Token)));
                    }

                    if (running.Count == 0)
                    {
                        break;
                    }

                    var finished = await Task.WhenAny(running.Select(item => item.Task)).ConfigureAwait(false);
                    var completedIndex = running.FindIndex(item => ReferenceEquals(item.Task, finished));
                    running.RemoveAt(completedIndex);
                    run.Record(await finished.ConfigureAwait(false));
                }
            }
        }
        finally
        {
            if (running.Count > 0)
            {
                await stop.CancelAsync().ConfigureAwait(false);
                try
                {
                    await Task.WhenAll(running.Select(item => item.Task)).ConfigureAwait(false);
                }
                catch
                {
                    // Every started suite has now terminated and drained; let the original failure propagate.
                }
            }

            await heartbeatStop.CancelAsync().ConfigureAwait(false);
            await Task.WhenAll(heartbeat, heartbeatFile).ConfigureAwait(false);
        }

        var interrupted = stop.IsCancellationRequested;
        if (interrupted)
        {
            progress.Warning(cancellationToken.IsCancellationRequested
                ? "cancelled; running suites were stopped and their process trees terminated"
                : $"run deadline of {options.DeadlineSeconds}s reached; running suites were stopped and their process trees terminated");
        }

        var preparationFailed = preparation is not null && preparation.Status != "PASS";
        var notRunDetail = preparationFailed
            ? $"mandatory preparation failed: {preparation!.Detail ?? preparation.Status}"
            : "suite did not start";
        foreach (var entry in pending)
        {
            run.Record(new SuiteResult(entry.Name, entry.Command, entry.Suite, "NOT RUN", null, 0, null, false, [notRunDetail]));
        }

        var results = run.Results.OrderBy(result => result.Name, StringComparer.Ordinal).ToArray();
        var passed = results.Count(result => result.Status == "PASS");
        var failed = results.Count(result => result.Status == "FAIL");
        var timedOut = results.Count(result => result.Status == "TIMEOUT");
        var innerCheckTimedOut = results.Count(result => result.TimeoutScope == "inner-check");
        var notRun = results.Count(result => result.Status == "NOT RUN");
        var other = results.Count(result => result.Status is not ("PASS" or "FAIL" or "TIMEOUT"));
        var summary = new
        {
            Schema = SummarySchema,
            StartedUtc = startedUtc.ToString("o", CultureInfo.InvariantCulture),
            ElapsedSeconds = Math.Round(clock.Elapsed.TotalSeconds, 2),
            RepositoryRoot = repositoryRoot,
            Workflow = workflow,
            MaxConcurrency = activeLimit,
            TestThreadsPerSuite = testThreadsPerSuite,
            PerSuiteTimeoutSeconds = options.TimeoutSeconds,
            options.DeadlineSeconds,
            Interrupted = interrupted,
            Preparation = preparation,
            Coverage = new
            {
                Expected = matrix.Count,
                Executed = results.Length - notRun,
                Passed = passed,
                Failed = failed,
                TimedOut = timedOut,
                InnerCheckTimedOut = innerCheckTimedOut,
                NotRun = notRun,
                Verified = !preparationFailed && results.Count(result => result.Status == "PASS" && result.Verified) == matrix.Count,
            },
            Results = results,
        };

        var summaryPath = Path.Combine(logRoot, "summary.json");
        var summaryText = JsonSerializer.Serialize(summary, SummaryJson);
        AtomicFile.WriteAllText(summaryPath, summaryText);

        var unsuccessful = preparationFailed || passed != matrix.Count || failed > 0 || timedOut > 0 || other > 0;
        var innerTimeoutNote = innerCheckTimedOut > 0 ? $" (inner check timed out: {innerCheckTimedOut})" : string.Empty;
        var outcome = $"Passed: {passed}  Failed: {failed}{innerTimeoutNote}  Timed out: {timedOut}  Not run: {notRun} | summary: {summaryPath}";
        var counts = new ProgressCounts(matrix.Count, results.Length - notRun, failed + timedOut + (other - notRun), 0, notRun);
        var terminalState = interrupted && cancellationToken.IsCancellationRequested ? "cancelled" : interrupted || unsuccessful ? "failed" : "succeeded";
        progressFile.Terminal(terminalState, counts, outcome, new { exitCode = interrupted || unsuccessful ? 1 : 0, summary = summaryPath, passed, failed, timedOut, innerCheckTimedOut, notRun });
        if (interrupted || unsuccessful)
        {
            progress.Failed(outcome);
        }
        else
        {
            progress.Complete(outcome);
        }

        stdout.WriteLine(options.Json ? summaryText : summaryPath);
        return interrupted || unsuccessful ? 1 : 0;
    }

    private static string Describe(int seconds) => seconds > 0 ? seconds.ToString(CultureInfo.InvariantCulture) + "s" : "none";

    private static string ResolveRepositoryRoot(string? explicitRoot)
    {
        if (!string.IsNullOrWhiteSpace(explicitRoot))
        {
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(explicitRoot));
        }

        for (var directory = new DirectoryInfo(Directory.GetCurrentDirectory()); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, ".github", "workflows", "verify.yml")))
            {
                return directory.FullName;
            }
        }

        throw new ValidationSetupException("Run from inside the repository or pass --repository-root.");
    }

    /// <summary>Shared state of one matrix run: completed results, live suites, and progress reporting.</summary>
    private sealed class MatrixRun(
        IReadOnlyList<SuiteEntry> matrix, string repositoryRoot, string logRoot, int timeoutSeconds, IReadOnlyList<string> suiteLauncher, int testThreadsPerSuite, ProgressWriter progress, ProgressFile progressFile)
    {
        private readonly Lock gate = new();
        private readonly List<SuiteResult> results = [];
        private readonly Dictionary<string, LiveSuite> live = new(StringComparer.Ordinal);

        public IReadOnlyList<SuiteResult> Results
        {
            get
            {
                lock (gate)
                {
                    return results.ToArray();
                }
            }
        }

        public string? PreparedArtifactsPath { get; set; }

        public void StartPhase(string name)
        {
            lock (gate)
            {
                live[name] = new LiveSuite();
            }

            Publish($"started {name}");
        }

        public void EndPhase(string name)
        {
            lock (gate)
            {
                live.Remove(name);
            }
        }

        public async Task<SuiteResult> RunSuiteAsync(SuiteEntry entry, CancellationToken stop)
        {
            var logPath = Path.Combine(logRoot, entry.Name + ".log");
            var suite = new LiveSuite();
            lock (gate)
            {
                live[entry.Name] = suite;
            }

            try
            {
                progress.Progress($"{Completed()}/{matrix.Count} completed | started {entry.Name} ({entry.Command})");
                Publish($"started {entry.Name}");

                ChildProcessOutcome outcome;
                await using (var log = new StreamWriter(logPath, append: false, new UTF8Encoding(false)) { AutoFlush = true })
                {
                    var logGate = new Lock();
                    outcome = await ChildProcess.RunAsync(
                        entry.CreateRequest(repositoryRoot, suiteLauncher, timeoutSeconds > 0 ? TimeSpan.FromSeconds(timeoutSeconds) : null, testThreadsPerSuite, PreparedArtifactsPath),
                        (line, _) =>
                        {
                            lock (logGate)
                            {
                                log.WriteLine(line);
                            }

                            suite.Touch();
                        },
                        onStarted: null,
                        stop).ConfigureAwait(false);
                }

                var status = outcome.Cancelled ? "ABORTED" : outcome.TimedOut ? "TIMEOUT" : outcome.ExitCode != 0 ? "FAIL" : "PASS";
                var logContent = File.ReadAllText(logPath, Encoding.UTF8);
                var (verified, verificationDetails) = SuiteLogVerifier.Verify(logContent);
                var innerCheckTimedOut = !outcome.TimedOut && SuiteLogVerifier.HasInnerCheckTimeout(logContent);
                var timeoutScope = outcome.TimedOut ? "outer-suite" : innerCheckTimedOut ? "inner-check" : null;
                var details = verificationDetails.ToList();
                if (outcome.TimedOut)
                {
                    details.Add($"outer suite timeout reached ({Describe(timeoutSeconds)})");
                }
                else if (innerCheckTimedOut)
                {
                    details.Add("inner check timed out");
                }

                if (outcome.LingeringProcesses)
                {
                    details.Add(outcome.Ownership == ChildProcess.WindowsOwnership
                        ? "descendant processes outlived the suite and were terminated with its job"
                        : "descendant processes outlived the suite and still held its output pipes");
                }

                if (status == "PASS" && !verified)
                {
                    status = "FAIL";
                }

                return new SuiteResult(entry.Name, entry.Command, entry.Suite, status, outcome.ExitCode, Math.Round(outcome.Elapsed.TotalSeconds, 2), logPath, verified, details, timeoutScope);
            }
            catch (Exception exception)
            {
                return new SuiteResult(
                    entry.Name,
                    entry.Command,
                    entry.Suite,
                    "FAIL",
                    null,
                    Math.Round(suite.Elapsed.TotalSeconds, 2),
                    File.Exists(logPath) ? logPath : null,
                    false,
                    [$"suite execution error: {exception.Message}"]);
            }
            finally
            {
                lock (gate)
                {
                    live.Remove(entry.Name);
                }
            }
        }

        public void Record(SuiteResult result)
        {
            int completed, failed;
            lock (gate)
            {
                results.Add(result);
                completed = results.Count(r => r.Status != "NOT RUN");
                failed = results.Count(r => r.Status is not ("PASS" or "NOT RUN"));
            }

            if (result.Status == "NOT RUN")
            {
                return;
            }

            var exit = result.ExitCode?.ToString(CultureInfo.InvariantCulture) ?? "none";
            var detail = result.Details.Count > 0 ? " | " + string.Join("; ", result.Details) : string.Empty;
            progress.Progress($"{completed}/{matrix.Count} completed | {failed} failed | {result.Name} {result.Status} ({result.Seconds:0.0}s, exit {exit}){detail}");
            Publish($"{result.Name} {result.Status}");
        }

        public string DescribeLiveness()
        {
            var active = Active();
            var names = string.Join(", ", active.Select(work => $"{work.Name} {ProgressWriter.FormatElapsed(TimeSpan.FromSeconds(work.ElapsedSeconds))}"));
            return $"{Completed()}/{matrix.Count} completed | {active.Count} running: {names} | liveness only, not progress";
        }

        public void Publish(string lastEvent)
        {
            var active = Active();
            int completed, failed;
            lock (gate)
            {
                completed = results.Count(r => r.Status != "NOT RUN");
                failed = results.Count(r => r.Status is not ("PASS" or "NOT RUN"));
            }

            progressFile.Running(new ProgressCounts(matrix.Count, completed, failed, active.Count, matrix.Count - completed - active.Count), active, lastEvent);
        }

        public async Task RefreshProgressFileAsync(TimeSpan interval, CancellationToken cancellationToken)
        {
            using var timer = new PeriodicTimer(interval);
            try
            {
                while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
                {
                    Publish("heartbeat");
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
            }
        }

        private int Completed()
        {
            lock (gate)
            {
                return results.Count(r => r.Status != "NOT RUN");
            }
        }

        private List<ActiveWork> Active()
        {
            lock (gate)
            {
                return live.OrderBy(pair => pair.Key, StringComparer.Ordinal)
                    .Select(pair => new ActiveWork(pair.Key, Math.Round(pair.Value.Elapsed.TotalSeconds, 1), Math.Round(pair.Value.SinceLastOutput.TotalSeconds, 1)))
                    .ToList();
            }
        }
    }

    private sealed class LiveSuite
    {
        private readonly Stopwatch clock = Stopwatch.StartNew();
        private long lastOutputTicks;

        public TimeSpan Elapsed => clock.Elapsed;

        public TimeSpan SinceLastOutput => clock.Elapsed - TimeSpan.FromTicks(Interlocked.Read(ref lastOutputTicks));

        public void Touch() => Interlocked.Exchange(ref lastOutputTicks, clock.Elapsed.Ticks);
    }
}

/// <summary>Writes a file through a temporary sibling and a rename, so readers never observe a partial file.</summary>
internal static class AtomicFile
{
    public static void WriteAllText(string path, string content)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllText(temporary, content, new UTF8Encoding(false));
        File.Move(temporary, path, overwrite: true);
    }
}

/// <summary>
/// Coordinates suite concurrency and per-suite xUnit collection parallelism from the host's effective processor
/// capacity (<see cref="Environment.ProcessorCount"/>), total available memory capacity
/// (<see cref="GCMemoryInfo.TotalAvailableMemoryBytes"/>, not instantaneous free RAM) and active suite count,
/// without altering native .NET processor visibility.
/// </summary>
internal static class ResourceBudget
{
    /// <summary>Minimum logical-processor capacity reserved per concurrent suite, matching a 4-vCPU CI runner.</summary>
    public const int ProcessorsPerSuiteFloor = 4;

    /// <summary>
    /// Processor capacity budgeted per concurrent suite before scaling beyond two concurrent suites, keeping the two
    /// long xUnit hosts well-fed while reserving headroom for nested child processes.
    /// </summary>
    public const int DefaultProcessorsPerSuite = 3 * ProcessorsPerSuiteFloor;

    /// <summary>
    /// Effective logical-processor capacity budgeted per active xUnit test worker thread, accounting for nested child
    /// processes (SDK, Git, PowerShell, DocFX, MSBuild) and headroom for competing workloads without fixed thread ceilings.
    /// Because heavyweight xUnit suites run one at a time, the active test suite owns this coordinated worker budget.
    /// </summary>
    public const int ProcessorsPerTestWorker = 3;

    /// <summary>Minimum total available memory capacity budgeted per concurrent suite host (~2.1-2.6 GiB observed peak per heavy test suite).</summary>
    public const long MemoryPerSuiteBytes = 2L * 1024 * 1024 * 1024;

    /// <summary>Minimum total available memory capacity budgeted per concurrent xUnit test worker thread (~420 MiB observed per active worker).</summary>
    public const long MemoryPerTestWorkerBytes = 512L * 1024 * 1024;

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

    public static (int Concurrency, int TestThreadsPerSuite) For(int processors, long availableMemoryBytes, int maxConcurrency, int suites)
    {
        var effectiveProcessors = Math.Max(1, processors);
        var effectiveMemory = Math.Max(0, availableMemoryBytes);
        var requestedConcurrency = Math.Max(1, maxConcurrency);
        var activeSuites = Math.Max(1, suites);

        var byProcessorSuites = Math.Max(1, effectiveProcessors / ProcessorsPerSuiteFloor);
        var byMemorySuites = Math.Max(1, (int)Math.Min(int.MaxValue, effectiveMemory / MemoryPerSuiteBytes));
        var concurrency = Math.Max(1, Math.Min(Math.Min(requestedConcurrency, activeSuites), Math.Min(byProcessorSuites, byMemorySuites)));

        var byProcessorWorkers = Math.Max(1, effectiveProcessors / ProcessorsPerTestWorker);
        var byMemoryWorkers = Math.Max(1, (int)Math.Min(int.MaxValue, effectiveMemory / MemoryPerTestWorkerBytes));
        var testThreadsPerSuite = Math.Max(1, Math.Min(byProcessorWorkers, byMemoryWorkers));

        return (concurrency, testThreadsPerSuite);
    }
}