using System.Diagnostics;
using System.Text;
using Agentic.Evals;

namespace Agentic.Tooling.Execution;

/// <summary>What to run. Arguments are passed verbatim through <see cref="ProcessStartInfo.ArgumentList"/>.</summary>
internal sealed record ChildProcessRequest(
    string FileName,
    IReadOnlyList<string> Arguments,
    string WorkingDirectory,
    IReadOnlyDictionary<string, string>? Environment = null,
    TimeSpan? Timeout = null,
    bool ClearEnvironment = false,
    string? StandardInput = null); // Written as UTF-8 and then closed; null closes standard input at once.

/// <summary>Resource accounting for the whole process tree, where the platform provides it.</summary>
internal sealed record ChildProcessAccounting(double PeakCommitMiB, long TotalProcesses, long ActiveProcesses, double CpuSeconds);

/// <summary>Terminal outcome of a child process tree. <see cref="ExitCode"/> is null when the tree was killed.</summary>
internal sealed record ChildProcessOutcome(
    int? ExitCode,
    bool TimedOut,
    bool Cancelled,
    bool LingeringProcesses,
    TimeSpan Elapsed,
    string Ownership,
    ChildProcessAccounting? Accounting);

/// <summary>
/// Runs one child process tree with concurrent stdout and stderr draining, a timeout and cancellation that both kill
/// the whole tree. On Windows the root is created suspended and assigned to a Job Object before its first instruction
/// (<see cref="WindowsOwnedProcess"/>, the established ownership code), so no descendant escapes termination or
/// accounting. Elsewhere no process group is established: a timeout or cancellation kills the root and the descendants
/// it still parents with <see cref="Process.Kill(bool)"/>, and a descendant that outlives the root is reported while
/// it holds the output pipes, but cannot be found and killed.
/// </summary>
internal static class ChildProcess
{
    public const string WindowsOwnership = "suspended-start-job";
    public const string PortableOwnership = "process-tree";

    private static readonly TimeSpan DrainGrace = TimeSpan.FromSeconds(10);

    // The root's own console host is in its job and ends up to about 20 ms after it; only what outlives this is a descendant.
    private static readonly TimeSpan ConsoleHostGrace = TimeSpan.FromMilliseconds(250);

    /// <summary>
    /// Starts the process, invokes <paramref name="onLine"/> for every output line (second argument true for stderr,
    /// possibly from two threads at once), and returns when the tree has ended and both pipes are drained or the drain
    /// grace has passed. Cancellation is reported in the outcome rather than thrown, so callers can still record it.
    /// </summary>
    public static async Task<ChildProcessOutcome> RunAsync(
        ChildProcessRequest request,
        Action<string, bool> onLine,
        Action? onStarted,
        CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo
        {
            WorkingDirectory = request.WorkingDirectory,
            RedirectStandardInput = true,
            StandardInputEncoding = request.StandardInput is null ? null : new UTF8Encoding(false),
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var argument in request.Arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        if (request.ClearEnvironment)
        {
            startInfo.Environment.Clear();
        }

        foreach (var (key, value) in request.Environment ?? new Dictionary<string, string>())
        {
            startInfo.Environment[key] = value;
        }

        RunnerEnvironment.ProtectHostEnvironment(startInfo);
        startInfo.FileName = ExecutableResolver.ResolveFor(startInfo, request.FileName);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (request.Timeout is { } limit && limit > TimeSpan.Zero)
        {
            timeout.CancelAfter(limit);
        }

        return OperatingSystem.IsWindows()
            ? await RunOwnedAsync(startInfo, request.StandardInput, onLine, onStarted, timeout.Token, cancellationToken).ConfigureAwait(false)
            : await RunPortableAsync(startInfo, request.StandardInput, onLine, onStarted, timeout.Token, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<ChildProcessOutcome> RunOwnedAsync(
        ProcessStartInfo startInfo, string? input, Action<string, bool> onLine, Action? onStarted, CancellationToken stop, CancellationToken cancellation)
    {
        var clock = Stopwatch.StartNew();
        using var process = new WindowsOwnedProcess { StartInfo = startInfo };
        process.Start();
        var stdoutPump = PumpAsync(process.StandardOutput, onLine, false);
        var stderrPump = PumpAsync(process.StandardError, onLine, true);
        await WriteInputAsync(process.StandardInput, input).ConfigureAwait(false);
        onStarted?.Invoke();

        var killed = false;
        try
        {
            await process.WaitForExitAsync(stop).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            killed = true;
            process.StopOwnedProcesses(5000);
        }

        var elapsed = clock.Elapsed;
        var lingering = !await DrainAsync(stdoutPump, stderrPump).ConfigureAwait(false);
        if (!process.HasDrainedPromptly())
        {
            var teardown = Stopwatch.StartNew();
            while (process.QueryAccounting().ActiveProcesses > 0 && teardown.Elapsed < ConsoleHostGrace)
            {
                await Task.Delay(20, CancellationToken.None).ConfigureAwait(false);
            }
        }

        var accounting = process.QueryAccounting();
        lingering |= accounting.ActiveProcesses > 0;
        return new ChildProcessOutcome(
            killed ? null : process.ExitCode,
            TimedOut: killed && !cancellation.IsCancellationRequested,
            Cancelled: killed && cancellation.IsCancellationRequested,
            lingering,
            elapsed,
            WindowsOwnership,
            new ChildProcessAccounting(
                Math.Round(accounting.PeakJobCommitBytes / 1048576.0, 1),
                accounting.TotalProcesses,
                accounting.ActiveProcesses,
                accounting.TotalCpuTime.TotalSeconds));
    }

    private static async Task<ChildProcessOutcome> RunPortableAsync(
        ProcessStartInfo startInfo, string? input, Action<string, bool> onLine, Action? onStarted, CancellationToken stop, CancellationToken cancellation)
    {
        var clock = Stopwatch.StartNew();
        using var process = new Process { StartInfo = startInfo };
        process.Start();
        var stdoutPump = PumpAsync(process.StandardOutput, onLine, false);
        var stderrPump = PumpAsync(process.StandardError, onLine, true);
        await WriteInputAsync(process.StandardInput, input).ConfigureAwait(false);
        onStarted?.Invoke();

        var killed = false;
        try
        {
            await process.WaitForExitAsync(stop).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            killed = true;
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
        }

        var elapsed = clock.Elapsed;
        var lingering = !await DrainAsync(stdoutPump, stderrPump).ConfigureAwait(false);
        return new ChildProcessOutcome(
            killed ? null : process.ExitCode,
            TimedOut: killed && !cancellation.IsCancellationRequested,
            Cancelled: killed && cancellation.IsCancellationRequested,
            lingering,
            elapsed,
            PortableOwnership,
            Accounting: null);
    }

    /// <summary>
    /// Writes the request's standard input, if any, after both output pumps run, then closes the pipe so the child sees
    /// end of input. A child that exits without reading everything closes its end; that is its outcome, not ours.
    /// </summary>
    private static async Task WriteInputAsync(StreamWriter stdin, string? input)
    {
        try
        {
            if (input is not null)
            {
                await stdin.WriteAsync(input).ConfigureAwait(false);
                await stdin.FlushAsync().ConfigureAwait(false);
            }
        }
        catch (IOException)
        {
            // Child exited or closed stdin before consuming all input; its exit status carries the outcome.
        }
        finally
        {
            try
            {
                stdin.Close();
            }
            catch (IOException)
            {
                // Ignore broken-pipe errors when closing stdin after the child has already closed its end.
            }
        }
    }

    /// <summary>
    /// Reads one pipe to its end on a dedicated background thread. The redirected pipes are synchronous handles on
    /// Windows, so <c>ReadLineAsync</c> would block a thread-pool thread for the child's whole lifetime; with a suite
    /// matrix that pins two pool threads per child, and when the CPU is saturated the pool stops adding threads, which
    /// starves timer-driven heartbeats and progress updates exactly while the work is heaviest.
    /// </summary>
    private static Task PumpAsync(StreamReader reader, Action<string, bool> onLine, bool isStderr)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(
            () =>
            {
                try
                {
                    while (reader.ReadLine() is { } line)
                    {
                        onLine(line, isStderr);
                    }

                    completion.TrySetResult();
                }
                catch (Exception exception)
                {
                    completion.TrySetException(exception);
                }
            },
            maxStackSize: 256 * 1024)
        {
            IsBackground = true,
            Name = isStderr ? "child stderr" : "child stdout",
        };
        thread.Start();
        return completion.Task;
    }

    /// <summary>Waits for both pipes to close. False means a surviving descendant still holds them open.</summary>
    private static async Task<bool> DrainAsync(Task stdoutPump, Task stderrPump)
    {
        var pumps = Task.WhenAll(stdoutPump, stderrPump);
        using var delayCts = new CancellationTokenSource();
        var finished = await Task.WhenAny(pumps, Task.Delay(DrainGrace, delayCts.Token)).ConfigureAwait(false);
        if (finished == pumps)
        {
            await delayCts.CancelAsync().ConfigureAwait(false);
            await pumps.ConfigureAwait(false);
            return true;
        }

        if (stdoutPump.IsFaulted)
        {
            await stdoutPump.ConfigureAwait(false);
        }

        if (stderrPump.IsFaulted)
        {
            await stderrPump.ConfigureAwait(false);
        }

        return false;
    }
}
