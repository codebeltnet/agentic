using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Agentic.Tooling.Diagnostics;
using Agentic.Tooling.Validation;

namespace Agentic.Tooling.Execution;

internal sealed class RunParallelOptions
{
    public required string ItemsPath { get; init; }

    public required string OutputDirectory { get; init; }

    public int MaxConcurrency { get; init; } = Environment.ProcessorCount;

    public int TimeoutSeconds { get; init; } = 600;

    public string Label { get; init; } = "run-parallel";

    public string? ProgressFile { get; init; }

    public bool Json { get; init; }

    public bool Quiet { get; init; }

    public bool NoHeartbeat { get; init; }

    public int HeartbeatSeconds { get; init; } = (int)ProgressWriter.DefaultHeartbeatInterval.TotalSeconds;

    internal string? BuildCacheRoot { get; init; }
}

/// <summary>One step of a work item: build a file-based app, or run a command. Exactly one is set.</summary>
internal sealed record ParallelStep(string? Build, IReadOnlyList<string>? Command);

/// <summary>An independent work item: its steps run in order and the first failing step ends it.</summary>
internal sealed record ParallelItem(string Name, string? WorkingDirectory, IReadOnlyDictionary<string, string>? Environment, IReadOnlyList<ParallelStep> Steps);

internal sealed record ParallelItemFile(string Schema, IReadOnlyList<ParallelItem> Items);

/// <summary>One row of <c>results.json</c> (schema <c>codebeltnet/agentic/parallel-results/1</c>).</summary>
internal sealed record ParallelItemResult(string Name, string Status, int? ExitCode, double Seconds, string Log, string Stdout, IReadOnlyList<string> Details);

/// <summary>
/// Runs independent work items with bounded concurrency, the established process ownership (<see cref="ChildProcess"/>),
/// a per-item timeout that kills the whole tree, per-item logs (<c>&lt;name&gt;.log</c> with both streams and
/// <c>&lt;name&gt;.stdout</c> with stdout alone) and an atomically written <c>results.json</c>. A step may build a
/// file-based app once (<see cref="FileBasedAppBuild"/>); later commands of the same item refer to its assembly as
/// <c>{build:N}</c>. Progress and heartbeats go to stderr and to a progress file; stdout receives only the results path,
/// or the results themselves with <c>--json</c>. Exit 0 only when every item passed.
/// </summary>
internal static partial class RunParallelCommand
{
    public const string ItemsSchema = "codebeltnet/agentic/parallel-items/1";
    public const string ResultsSchema = "codebeltnet/agentic/parallel-results/1";

    private static readonly JsonSerializerOptions ReadJson = new(JsonSerializerDefaults.Web) { AllowTrailingCommas = true, ReadCommentHandling = JsonCommentHandling.Skip };
    private static readonly JsonSerializerOptions WriteJson = new(JsonSerializerDefaults.Web) { WriteIndented = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    public static async Task<int> RunAsync(RunParallelOptions options, TextWriter stdout, TextWriter stderr, CancellationToken cancellationToken)
    {
        IReadOnlyList<ParallelItem> items;
        try
        {
            items = Load(options.ItemsPath);
        }
        catch (Exception exception) when (exception is InvalidDataException or IOException or JsonException or UnauthorizedAccessException)
        {
            stderr.WriteLine($"[FAILED] {options.Label} | {exception.Message}");
            return 2;
        }

        var output = Path.GetFullPath(options.OutputDirectory);
        Directory.CreateDirectory(output);
        var activeLimit = Math.Max(1, Math.Min(options.MaxConcurrency, items.Count));
        var progress = new ProgressWriter(stderr, options.Label, options.Quiet, !options.NoHeartbeat, TimeSpan.FromSeconds(options.HeartbeatSeconds));
        var progressFile = new ProgressFile(options.ProgressFile ?? Path.Combine(output, "progress.json"), options.Label, progress.HeartbeatInterval, progress.Warning);
        var run = new Run(items.Count, progressFile);
        progress.Start($"{items.Count} item(s) | concurrency: {activeLimit} | per-item timeout: {(options.TimeoutSeconds > 0 ? options.TimeoutSeconds + "s" : "none")} | logs: {output}");
        run.Publish("started");

        using var heartbeatStop = new CancellationTokenSource();
        var heartbeat = progress.HeartbeatUntilCancelledAsync(run.DescribeLiveness, heartbeatStop.Token);
        var refresh = run.RefreshAsync(progress.HeartbeatInterval, heartbeatStop.Token);
        var pending = new Queue<ParallelItem>(items);
        var running = new List<Task<ParallelItemResult>>();
        try
        {
            while (pending.Count > 0 || running.Count > 0)
            {
                while (pending.Count > 0 && running.Count < activeLimit && !cancellationToken.IsCancellationRequested)
                {
                    running.Add(RunItemAsync(pending.Dequeue(), output, options, run, cancellationToken));
                }

                if (running.Count == 0)
                {
                    break;
                }

                var finished = await Task.WhenAny(running).ConfigureAwait(false);
                running.Remove(finished);
                var result = await finished.ConfigureAwait(false);
                var (completed, failed) = run.Record(result);
                var detail = result.Details.Count > 0 ? " | " + string.Join("; ", result.Details) : string.Empty;
                progress.Progress(string.Create(CultureInfo.InvariantCulture, $"{completed}/{items.Count} completed | {failed} failed | {result.Name} {result.Status} ({result.Seconds:0.0}s){detail}"));
            }
        }
        finally
        {
            await heartbeatStop.CancelAsync().ConfigureAwait(false);
            await Task.WhenAll(heartbeat, refresh).ConfigureAwait(false);
        }

        var results = run.Results;
        foreach (var item in pending)
        {
            results.Add(new ParallelItemResult(item.Name, "NOT RUN", null, 0, LogPath(output, item.Name), StdoutPath(output, item.Name), ["cancelled before it started"]));
        }

        var ordered = items.Select(item => results.Single(result => result.Name == item.Name)).ToArray();
        var passed = ordered.Count(result => result.Status == "PASS");
        var resultsPath = Path.Combine(output, "results.json");
        var text = JsonSerializer.Serialize(new { Schema = ResultsSchema, Label = options.Label, MaxConcurrency = activeLimit, Results = ordered }, WriteJson);
        AtomicFile.WriteAllText(resultsPath, text);

        var success = passed == items.Count;
        var outcome = $"{passed}/{items.Count} passed | results: {resultsPath}";
        var counts = new ProgressCounts(items.Count, ordered.Count(result => result.Status != "NOT RUN"), items.Count - passed, 0, ordered.Count(result => result.Status == "NOT RUN"));
        progressFile.Terminal(cancellationToken.IsCancellationRequested ? "cancelled" : success ? "succeeded" : "failed", counts, outcome, new { exitCode = success ? 0 : 1, results = resultsPath, passed });
        if (success)
        {
            progress.Complete(outcome);
        }
        else
        {
            progress.Failed(outcome);
        }

        stdout.WriteLine(options.Json ? text : resultsPath);
        return success ? 0 : 1;
    }

    internal static IReadOnlyList<ParallelItem> Load(string path)
    {
        var file = JsonSerializer.Deserialize<ParallelItemFile>(File.ReadAllText(path), ReadJson)
            ?? throw new InvalidDataException($"'{path}' holds no work items.");
        if (file.Schema != ItemsSchema)
        {
            throw new InvalidDataException($"'{path}' must declare schema '{ItemsSchema}'.");
        }

        if (file.Items is not { Count: > 0 })
        {
            throw new InvalidDataException($"'{path}' holds no work items.");
        }

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in file.Items)
        {
            if (string.IsNullOrWhiteSpace(item.Name) || !SafeName().IsMatch(item.Name) || !names.Add(item.Name))
            {
                throw new InvalidDataException($"Work item name '{item.Name}' must be unique and use only letters, digits, '.', '_' and '-'.");
            }

            if (item.Steps is not { Count: > 0 })
            {
                throw new InvalidDataException($"Work item '{item.Name}' has no steps.");
            }

            var builds = 0;
            foreach (var step in item.Steps)
            {
                if ((step.Build is null) == (step.Command is null) || step.Command is { Count: 0 } || step.Build is "")
                {
                    throw new InvalidDataException($"Each step of '{item.Name}' sets exactly one of 'build' or a non-empty 'command'.");
                }

                if (step.Build is not null)
                {
                    builds++;
                    continue;
                }

                foreach (Match reference in BuildReference().Matches(string.Join('\n', step.Command!)))
                {
                    if (int.Parse(reference.Groups[1].Value, CultureInfo.InvariantCulture) >= builds)
                    {
                        throw new InvalidDataException($"'{reference.Value}' in '{item.Name}' does not name an earlier build step.");
                    }
                }
            }
        }

        return file.Items;
    }

    private static async Task<ParallelItemResult> RunItemAsync(ParallelItem item, string output, RunParallelOptions options, Run run, CancellationToken cancellationToken)
    {
        var logPath = LogPath(output, item.Name);
        var stdoutPath = StdoutPath(output, item.Name);
        var clock = Stopwatch.StartNew();
        run.Started(item.Name);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (options.TimeoutSeconds > 0)
        {
            budget.CancelAfter(TimeSpan.FromSeconds(options.TimeoutSeconds));
        }

        var details = new List<string>();
        int? exitCode = null;
        string status;
        try
        {
            await using var log = new StreamWriter(logPath, append: false, new UTF8Encoding(false)) { AutoFlush = true };
            await using var stdoutLog = new StreamWriter(stdoutPath, append: false, new UTF8Encoding(false)) { AutoFlush = true };
            var gate = new Lock();
            void Write(string line, bool isStderr)
            {
                lock (gate)
                {
                    log.WriteLine(line);
                    if (!isStderr)
                    {
                        stdoutLog.WriteLine(line);
                    }
                }

                run.Touch(item.Name);
            }

            var assemblies = new List<string>();
            status = "PASS";
            foreach (var step in item.Steps)
            {
                if (step.Build is { } source)
                {
                    var full = Path.GetFullPath(source, item.WorkingDirectory ?? Directory.GetCurrentDirectory());
                    assemblies.Add(await FileBasedAppBuild.BuildAsync(full, line => Write(line, true), Remaining(clock, options), budget.Token, options.BuildCacheRoot).ConfigureAwait(false));
                    continue;
                }

                var command = step.Command!.Select(argument => BuildReference().Replace(argument, match => assemblies[int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture)])).ToArray();
                var outcome = await ChildProcess.RunAsync(
                    new ChildProcessRequest(command[0], command[1..], item.WorkingDirectory ?? Directory.GetCurrentDirectory(), item.Environment, Remaining(clock, options)),
                    Write,
                    onStarted: null,
                    budget.Token).ConfigureAwait(false);
                exitCode = outcome.ExitCode;
                if (outcome.LingeringProcesses)
                {
                    details.Add(outcome.Ownership == ChildProcess.WindowsOwnership
                        ? "descendant processes outlived the step and were terminated with its job"
                        : "descendant processes outlived the step and still held its output pipes");
                }

                if (outcome.Cancelled || outcome.TimedOut || outcome.ExitCode != 0)
                {
                    status = outcome.Cancelled ? (cancellationToken.IsCancellationRequested ? "CANCELLED" : "TIMEOUT") : outcome.TimedOut ? "TIMEOUT" : "FAIL";
                    break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            status = cancellationToken.IsCancellationRequested ? "CANCELLED" : "TIMEOUT";
        }
        catch (FileBasedAppBuildException exception)
        {
            status = "FAIL";
            details.Add(exception.Message);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            status = "FAIL";
            details.Add($"item execution error: {exception.Message}");
        }
        finally
        {
            run.Stopped(item.Name);
        }

        if (status == "TIMEOUT")
        {
            details.Add($"exceeded the {options.TimeoutSeconds}s item timeout; its process tree was terminated");
        }

        return new ParallelItemResult(item.Name, status, exitCode, Math.Round(clock.Elapsed.TotalSeconds, 2), logPath, stdoutPath, details);
    }

    private static TimeSpan? Remaining(Stopwatch clock, RunParallelOptions options) =>
        options.TimeoutSeconds > 0 ? TimeSpan.FromSeconds(Math.Max(0.001, options.TimeoutSeconds - clock.Elapsed.TotalSeconds)) : null;

    private static string LogPath(string output, string name) => Path.Combine(output, name + ".log");

    private static string StdoutPath(string output, string name) => Path.Combine(output, name + ".stdout");

    [GeneratedRegex(@"^[A-Za-z0-9._-]+$")]
    private static partial Regex SafeName();

    [GeneratedRegex(@"\{build:(\d+)\}")]
    private static partial Regex BuildReference();

    /// <summary>Shared state of one run: completed results and live items, for progress, heartbeats and the progress file.</summary>
    private sealed class Run(int total, ProgressFile progressFile)
    {
        private readonly Lock gate = new();
        private readonly List<ParallelItemResult> results = [];
        private readonly Dictionary<string, (Stopwatch Clock, long LastOutputTicks)> live = new(StringComparer.Ordinal);

        public List<ParallelItemResult> Results
        {
            get
            {
                lock (gate)
                {
                    return [.. results];
                }
            }
        }

        public void Started(string name)
        {
            lock (gate)
            {
                live[name] = (Stopwatch.StartNew(), 0);
            }

            Publish($"started {name}");
        }

        public void Touch(string name)
        {
            lock (gate)
            {
                if (live.TryGetValue(name, out var entry))
                {
                    live[name] = (entry.Clock, entry.Clock.Elapsed.Ticks);
                }
            }
        }

        public void Stopped(string name)
        {
            lock (gate)
            {
                live.Remove(name);
            }
        }

        public (int Completed, int Failed) Record(ParallelItemResult result)
        {
            int completed, failed;
            lock (gate)
            {
                results.Add(result);
                completed = results.Count;
                failed = results.Count(r => r.Status != "PASS");
            }

            Publish($"{result.Name} {result.Status}");
            return (completed, failed);
        }

        public string DescribeLiveness()
        {
            var active = Active();
            var names = string.Join(", ", active.Select(work => $"{work.Name} {ProgressWriter.FormatElapsed(TimeSpan.FromSeconds(work.ElapsedSeconds))}"));
            return $"{Results.Count}/{total} completed | {active.Count} running: {names} | liveness only, not progress";
        }

        public void Publish(string lastEvent)
        {
            var active = Active();
            int completed, failed;
            lock (gate)
            {
                completed = results.Count;
                failed = results.Count(r => r.Status != "PASS");
            }

            progressFile.Running(new ProgressCounts(total, completed, failed, active.Count, total - completed - active.Count), active, lastEvent);
        }

        public async Task RefreshAsync(TimeSpan interval, CancellationToken cancellationToken)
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

        private List<ActiveWork> Active()
        {
            lock (gate)
            {
                return live.OrderBy(pair => pair.Key, StringComparer.Ordinal)
                    .Select(pair => new ActiveWork(
                        pair.Key,
                        Math.Round(pair.Value.Clock.Elapsed.TotalSeconds, 1),
                        Math.Round((pair.Value.Clock.Elapsed - TimeSpan.FromTicks(pair.Value.LastOutputTicks)).TotalSeconds, 1)))
                    .ToList();
            }
        }
    }
}
