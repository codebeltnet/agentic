using System.Diagnostics;

namespace Agentic.Evals;

/// <summary>
/// Headless owned child-process lifecycle, bounded draining, live relay, console-coalescing heartbeat,
/// and wait-any fan-out primitives used by the package's C# eval runner.
/// </summary>
internal sealed class RunnerChildProcess : IDisposable
{
    public required OwnedProcessHandle Process { get; init; }
    public int? ProcessId { get; init; }
    public required string StdoutPath { get; init; }
    public required string StderrPath { get; init; }
    public required FileStream StdoutStream { get; init; }
    public required FileStream StderrStream { get; init; }
    public required RunnerActivityStream StdoutActivity { get; init; }
    public required RunnerActivityStream StderrActivity { get; init; }
    public required Task StdoutTask { get; init; }
    public required Task StderrTask { get; init; }
    public required DateTime StartedUtc { get; init; }
    public required int TimeoutSeconds { get; init; }
    public required DateTime DeadlineUtc { get; init; }
    public bool WatchdogExpired { get; set; }
    public bool TimedOut { get; set; }
    public string TerminationReason { get; set; } = string.Empty;
    public List<string> CleanupFailures { get; } = [];
    public string? AuthScope { get; init; }
    public int? ExitCode { get; set; }
    public bool TerminationObserved { get; set; }
    public bool OutputDrainCompleted { get; set; }
    public DateTime? FinishedUtc { get; set; }
    public string Runner { get; init; } = string.Empty;
    public string WorkerId { get; init; } = string.Empty;
    public int? EvalId { get; init; }
    public string Configuration { get; init; } = string.Empty;
    public string Phase { get; init; } = string.Empty;
    public int? Turn { get; init; }
    public string ProgressLogPath { get; init; } = string.Empty;
    public double HeartbeatSeconds { get; init; }
    public bool ProgressEnabled { get; init; }
    public DateTime LastHeartbeatUtc { get; set; }
    public DateTime? LastRelayActivityUtc { get; set; }
    public bool FirstStdoutSeen { get; set; }
    public bool FirstStderrSeen { get; set; }
    public string LifecycleState { get; set; } = "running";
    public TextWriter? StderrWriter { get; init; }

    public static ProcessStartInfo CreateStartInfo(string filePath, IReadOnlyList<string> arguments, string workingDirectory)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = filePath,
            WorkingDirectory = string.IsNullOrWhiteSpace(workingDirectory) ? Environment.CurrentDirectory : workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = EvalPaths.Utf8NoBom,
            StandardErrorEncoding = EvalPaths.Utf8NoBom,
        };
        foreach (var arg in arguments)
        {
            startInfo.ArgumentList.Add(arg);
        }

        return startInfo;
    }

    public static RunnerChildProcess Start(
        string filePath,
        IReadOnlyList<string> arguments,
        string workingDirectory,
        string stdoutPath,
        string stderrPath,
        int timeoutSeconds = 900,
        string runner = "",
        string workerId = "",
        int? evalId = null,
        string configuration = "",
        string phase = "",
        int? turn = null,
        string progressLogPath = "",
        double heartbeatSeconds = 0,
        TextWriter? stderrWriter = null,
        bool enableModelProgress = false,
        bool createNewStdout = false)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(stdoutPath)!);
        Directory.CreateDirectory(Path.GetDirectoryName(stderrPath)!);
        var startInfo = CreateStartInfo(filePath, arguments, workingDirectory);
        if (enableModelProgress)
        {
            startInfo.Environment["AGENTIC_RUNNER_PROGRESS"] = "1";
        }

        string? authScope = null;
        if (string.Equals(runner, "codex", StringComparison.OrdinalIgnoreCase))
        {
            authScope = Path.Combine(Path.GetTempPath(), $"agentic-codex-auth-scope-{Guid.NewGuid():N}");
            startInfo.Environment["AGENTIC_CODEX_AUTH_SCOPE"] = authScope;
        }

        var process = new OwnedProcessHandle(startInfo, ownWindowsProcessTree: true);
        FileStream? stdoutStream = null;
        FileStream? stderrStream = null;
        try
        {
            stdoutStream = File.Open(stdoutPath, createNewStdout ? FileMode.CreateNew : FileMode.Create, FileAccess.Write, FileShare.Read);
            stderrStream = File.Open(stderrPath, FileMode.Create, FileAccess.Write, FileShare.Read);
            if (!process.Start())
            {
                throw new InvalidOperationException($"Failed to start runner child process '{filePath}'.");
            }
        }
        catch
        {
            stdoutStream?.Dispose();
            stderrStream?.Dispose();
            process.Dispose();
            throw;
        }

        var startedUtc = DateTime.UtcNow;
        var stdoutActivity = new RunnerActivityStream(stdoutStream, classifyProgress: false);
        var stderrActivity = new RunnerActivityStream(stderrStream, classifyProgress: true);
        var stdoutTask = process.StandardOutput.BaseStream.CopyToAsync(stdoutActivity);
        var stderrTask = process.StandardError.BaseStream.CopyToAsync(stderrActivity);
        var progressEnabled = !string.IsNullOrWhiteSpace(runner) || !string.IsNullOrWhiteSpace(workerId);
        var effectiveHeartbeat = heartbeatSeconds > 0 ? heartbeatSeconds : RunnerProgress.GetHeartbeatIntervalSeconds();
        int? pid = null;
        try
        {
            pid = process.Id;
        }
        catch (InvalidOperationException)
        {
            // Process may have exited before its PID could be observed.
        }
        var effectiveTimeout = Math.Max(1, timeoutSeconds);

        var child = new RunnerChildProcess
        {
            Process = process,
            ProcessId = pid,
            StdoutPath = stdoutPath,
            StderrPath = stderrPath,
            StdoutStream = stdoutStream,
            StderrStream = stderrStream,
            StdoutActivity = stdoutActivity,
            StderrActivity = stderrActivity,
            StdoutTask = stdoutTask,
            StderrTask = stderrTask,
            StartedUtc = startedUtc,
            TimeoutSeconds = effectiveTimeout,
            DeadlineUtc = startedUtc.AddSeconds(effectiveTimeout),
            AuthScope = authScope,
            Runner = runner,
            WorkerId = workerId,
            EvalId = evalId,
            Configuration = configuration,
            Phase = phase,
            Turn = turn,
            ProgressLogPath = progressLogPath,
            HeartbeatSeconds = effectiveHeartbeat,
            ProgressEnabled = progressEnabled,
            LastHeartbeatUtc = startedUtc,
            StderrWriter = stderrWriter,
        };

        if (progressEnabled)
        {
            child.WriteProgress("running", "process launched");
        }

        return child;
    }

    public Dictionary<string, object?> BuildProgressFields(string state, string detail = "")
    {
        var now = DateTime.UtcNow;
        var elapsed = Math.Max(0, (now - StartedUtc).TotalSeconds);
        var remaining = Math.Max(0, (DeadlineUtc - now).TotalSeconds);
        var stdoutAge = RunnerProgress.GetActivityAgeSeconds(StdoutActivity);
        var stderrAge = RunnerProgress.GetActivityAgeSeconds(StderrActivity);
        double? lastAge = (stdoutAge, stderrAge) switch
        {
            (double a, double b) => Math.Min(a, b),
            (double a, null) => a,
            (null, double b) => b,
            _ => null,
        };

        var fields = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["runner"] = Runner,
            ["worker"] = WorkerId,
            ["state"] = state,
            ["origin"] = "parent",
            ["elapsed"] = RunnerProgress.FormatElapsed(elapsed),
            ["elapsedSeconds"] = Math.Round(elapsed, 3),
            ["timeoutRemaining"] = RunnerProgress.FormatElapsed(remaining),
            ["timeoutRemainingSeconds"] = Math.Round(remaining, 3),
            ["stdoutEvents"] = StdoutActivity.RealEvents,
            ["stderrEvents"] = StderrActivity.RealEvents,
            ["stdoutBytes"] = StdoutActivity.RealBytes,
            ["stderrBytes"] = StderrActivity.RealBytes,
        };
        if (EvalId is { } eid) fields["eval"] = eid;
        if (!string.IsNullOrWhiteSpace(Configuration)) fields["configuration"] = Configuration;
        if (ProcessId is { } pid) fields["pid"] = pid;
        if (!string.IsNullOrWhiteSpace(Phase)) fields["phase"] = Phase;
        if (Turn is { } t) fields["turn"] = t;
        if (lastAge is { } age)
        {
            fields["lastActivity"] = RunnerProgress.FormatElapsed(age);
            fields["lastActivitySeconds"] = Math.Round(age, 3);
        }

        if (!string.IsNullOrWhiteSpace(detail)) fields["detail"] = detail;
        return fields;
    }

    public void WriteProgress(string state, string detail = "", bool logOnly = false)
    {
        if (!ProgressEnabled) return;
        var fields = BuildProgressFields(state, detail);
        RunnerProgress.Write(fields, ProgressLogPath, RunnerProgressChannel.Operator, logOnly, StderrWriter);
        LastHeartbeatUtc = DateTime.UtcNow;
        LifecycleState = state;
    }

    public int DrainRelay()
    {
        if (!ProgressEnabled) return 0;
        var emitted = 0;
        foreach (var stream in new[] { StderrActivity, StdoutActivity })
        {
            var guard = 0;
            while (stream.TryDequeueRelay(out var payload))
            {
                if (++guard > 10000) break;
                var fields = RunnerProgress.ParseRelayPayload(payload);
                if (fields is null) continue;
                fields["origin"] = "relay";
                fields["runner"] = Runner;
                fields["worker"] = WorkerId;
                if (EvalId is { } eid && !fields.ContainsKey("eval")) fields["eval"] = eid;
                if (!string.IsNullOrWhiteSpace(Configuration) && !fields.ContainsKey("configuration")) fields["configuration"] = Configuration;
                RunnerProgress.Write(fields, ProgressLogPath, RunnerProgressChannel.Operator, logOnly: false, StderrWriter);
                emitted++;
            }
        }

        return emitted;
    }

    public void HeartbeatTick()
    {
        if (!ProgressEnabled) return;
        var relayed = DrainRelay();
        if (relayed > 0)
        {
            LastRelayActivityUtc = DateTime.UtcNow;
        }

        if (!FirstStderrSeen && StderrActivity.RealEvents > 0)
        {
            FirstStderrSeen = true;
            WriteProgress("active", "first stderr activity");
            return;
        }

        if (!FirstStdoutSeen && StdoutActivity.RealEvents > 0)
        {
            FirstStdoutSeen = true;
            WriteProgress("active", "first stdout activity");
            return;
        }

        var interval = HeartbeatSeconds > 0 ? HeartbeatSeconds : RunnerProgress.GetHeartbeatIntervalSeconds();
        if ((DateTime.UtcNow - LastHeartbeatUtc).TotalSeconds >= interval)
        {
            var lastRelay = LastRelayActivityUtc ?? DateTime.MinValue;
            var suppressConsole = (DateTime.UtcNow - lastRelay).TotalSeconds < interval;
            WriteProgress("running", logOnly: suppressConsole);
        }
    }

    public void WriteDiagnostic(string state, int? exitCode = null)
    {
        if (!ProgressEnabled) return;
        var fields = BuildProgressFields(state);
        if (exitCode is { } code) fields["exitCode"] = code;
        fields["terminationRequested"] = !string.IsNullOrEmpty(TerminationReason);
        if (!string.IsNullOrEmpty(TerminationReason)) fields["terminationReason"] = TerminationReason;
        fields["terminationObserved"] = TerminationObserved;
        fields["outputDrainCompleted"] = OutputDrainCompleted;
        fields["detail"] = state switch
        {
            "timed-out" or "cancelled" => TerminationReason,
            "failed" => "process exited with non-zero status",
            _ => fields.TryGetValue("detail", out var existing) ? existing : string.Empty,
        };
        RunnerProgress.Write(fields, ProgressLogPath, RunnerProgressChannel.Operator, logOnly: false, StderrWriter);
        LifecycleState = state;
    }

    public int? Complete(string cancellationReason = "")
    {
        if (FinishedUtc is not null)
        {
            return ExitCode;
        }

        var timedOut = WatchdogExpired && string.IsNullOrEmpty(cancellationReason);
        try
        {
            if (!Process.HasExited && !timedOut && string.IsNullOrEmpty(cancellationReason))
            {
                var heartbeatMs = HeartbeatSeconds > 0 ? (int)Math.Clamp(HeartbeatSeconds * 1000.0, 50, 2000) : 2000;
                while (!Process.HasExited)
                {
                    var remainingTotal = (DeadlineUtc - DateTime.UtcNow).TotalMilliseconds;
                    if (remainingTotal <= 0)
                    {
                        timedOut = true;
                        break;
                    }

                    var remaining = (int)Math.Clamp(remainingTotal, 1, heartbeatMs);
                    if (Process.WaitForExit(remaining))
                    {
                        break;
                    }

                    try
                    {
                        HeartbeatTick();
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException or InvalidOperationException)
                    {
                        // Heartbeat logging is best-effort and must not abort waiting for the child process.
                    }
                }
            }
        }
        catch (Exception ex)
        {
            CleanupFailures.Add($"Process wait failed: {ex.Message}");
            cancellationReason = "process wait failed";
        }

        TimedOut = timedOut;
        if (timedOut)
        {
            TerminationReason = $"{Phase} watchdog deadline reached at {DeadlineUtc:o}";
        }
        else if (!string.IsNullOrEmpty(cancellationReason))
        {
            try
            {
                if (!Process.HasExited) TerminationReason = cancellationReason;
            }
            catch (Exception ex)
            {
                TerminationReason = cancellationReason;
                CleanupFailures.Add($"Process exit inspection failed: {ex.Message}");
            }
        }

        if (!string.IsNullOrEmpty(TerminationReason))
        {
            try { WriteProgress("terminating", TerminationReason); }
            catch (Exception ex) { CleanupFailures.Add($"Termination diagnostic failed: {ex.Message}"); }
        }

        try
        {
            Process.StopOwned(5000);
            TerminationObserved = Process.HasExited;
        }
        catch (Exception ex)
        {
            CleanupFailures.Add(ex.Message);
        }

        if (!string.IsNullOrWhiteSpace(AuthScope) && Directory.Exists(AuthScope))
        {
            try
            {
                if (!TerminationObserved) throw new InvalidOperationException("Owned process exit could not be confirmed.");
                var info = new DirectoryInfo(AuthScope);
                if (info.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new InvalidOperationException("The auth scope became a reparse point.");
                Directory.Delete(AuthScope, recursive: true);
            }
            catch (Exception ex)
            {
                CleanupFailures.Add($"Codex credential scratch at '{AuthScope}' requires cleanup. {ex.Message}");
            }
        }

        var drainDeadline = DateTime.UtcNow.AddSeconds(5);
        var stdoutDone = WaitTaskBounded(StdoutTask, (int)Math.Clamp((drainDeadline - DateTime.UtcNow).TotalMilliseconds, 1, 5000)) && StdoutTask.IsCompletedSuccessfully;
        var stderrDone = WaitTaskBounded(StderrTask, (int)Math.Clamp((drainDeadline - DateTime.UtcNow).TotalMilliseconds, 1, 5000)) && StderrTask.IsCompletedSuccessfully;
        OutputDrainCompleted = stdoutDone && stderrDone;
        if (!OutputDrainCompleted)
        {
            CleanupFailures.Add("Runner child output drain failed or exceeded its 5-second grace period.");
        }

        try
        {
            StdoutActivity.FinalizeActivity();
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // Activity finalization is best-effort during shutdown after output streams have drained.
        }

        try
        {
            StderrActivity.FinalizeActivity();
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // Activity finalization is best-effort during shutdown after output streams have drained.
        }
        try { _ = DrainRelay(); } catch (Exception ex) { CleanupFailures.Add($"Output relay failed: {ex.Message}"); }

        foreach (var stream in new Stream[] { StdoutStream, StderrStream })
        {
            try { stream.Flush(); } catch (Exception ex) { CleanupFailures.Add(ex.Message); }
            try { stream.Dispose(); } catch (Exception ex) { CleanupFailures.Add(ex.Message); }
        }

        int? exitCode = null;
        if (string.IsNullOrEmpty(TerminationReason) && TerminationObserved)
        {
            try { exitCode = Process.ExitCode; } catch { exitCode = null; }
        }

        try { Process.Dispose(); } catch (Exception ex) { CleanupFailures.Add(ex.Message); }

        ExitCode = exitCode;
        FinishedUtc = DateTime.UtcNow;

        if (timedOut) WriteDiagnostic("timed-out", exitCode);
        else if (!string.IsNullOrEmpty(TerminationReason)) WriteDiagnostic("cancelled");
        else if (exitCode is not null and not 0) WriteDiagnostic("failed", exitCode);
        else WriteProgress("completed", "process exited");

        return exitCode;
    }

    public static async Task<int> WaitAnyAsync(
        IReadOnlyList<RunnerChildProcess> running, CancellationToken cancellationToken = default)
    {
        if (running.Count == 0)
        {
            return -1;
        }

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var child in running)
            {
                try
                {
                    child.HeartbeatTick();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException or InvalidOperationException)
                {
                    // Heartbeat logging is best-effort and must not interrupt the fan-out wait loop.
                }
            }

            var now = DateTime.UtcNow;
            DateTime? nextWakeup = null;
            for (var i = 0; i < running.Count; i++)
            {
                var child = running[i];
                if (child.Process.HasExited)
                {
                    return i;
                }

                if (now >= child.DeadlineUtc)
                {
                    child.WatchdogExpired = true;
                    return i;
                }

                if (nextWakeup is null || child.DeadlineUtc < nextWakeup)
                {
                    nextWakeup = child.DeadlineUtc;
                }

                if (child.ProgressEnabled && child.HeartbeatSeconds > 0)
                {
                    var nextHeartbeat = child.LastHeartbeatUtc.AddSeconds(child.HeartbeatSeconds);
                    if (nextHeartbeat < nextWakeup)
                    {
                        nextWakeup = nextHeartbeat;
                    }
                }
            }

            var delay = nextWakeup is { } target
                ? TimeSpan.FromMilliseconds(Math.Clamp((target - DateTime.UtcNow).TotalMilliseconds, 1, 5000))
                : TimeSpan.FromMilliseconds(250);

            using var cycle = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var waiters = new Task[running.Count + 1];
            for (var i = 0; i < running.Count; i++)
            {
                waiters[i] = WaitForExitSafeAsync(running[i].Process, cycle.Token);
            }

            waiters[running.Count] = DelaySafeAsync(delay, cycle.Token);
            try
            {
                await Task.WhenAny(waiters).ConfigureAwait(false);
            }
            finally
            {
                await cycle.CancelAsync().ConfigureAwait(false);
                try
                {
                    await Task.WhenAll(waiters).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // Expected when the wait cycle cancels sibling waiters after one child exits or a timer fires.
                }
            }
        }
    }

    private static async Task WaitForExitSafeAsync(OwnedProcessHandle process, CancellationToken cancellationToken)
    {
        try
        {
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Expected when the wait cycle ends because another waiter completed first.
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
        {
            // The process already exited or was disposed; the outer loop re-checks HasExited.
        }
    }

    private static async Task DelaySafeAsync(TimeSpan delay, CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Expected when a child exits before the next heartbeat or deadline wakeup.
        }
    }

    public static int WaitAny(
        IReadOnlyList<RunnerChildProcess> running, int pollMilliseconds = 25, CancellationToken cancellationToken = default)
    {
        if (running.Count == 0)
        {
            return -1;
        }

        var clampedPoll = Math.Clamp(pollMilliseconds, 1, 250);
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var child in running)
            {
                try
                {
                    child.HeartbeatTick();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException or InvalidOperationException)
                {
                    // Heartbeat logging is best-effort and must not interrupt the fan-out wait loop.
                }
            }

            DateTime? earliestDeadline = null;
            for (var i = 0; i < running.Count; i++)
            {
                var child = running[i];
                if (child.Process.HasExited)
                {
                    return i;
                }

                if (DateTime.UtcNow >= child.DeadlineUtc)
                {
                    child.WatchdogExpired = true;
                    return i;
                }

                if (earliestDeadline is null || child.DeadlineUtc < earliestDeadline)
                {
                    earliestDeadline = child.DeadlineUtc;
                }
            }

            var sleepMs = earliestDeadline is { } d
                ? (int)Math.Clamp((d - DateTime.UtcNow).TotalMilliseconds, 1, clampedPoll)
                : clampedPoll;
            Thread.Sleep(sleepMs);
        }
    }

    private static bool WaitTaskBounded(Task task, int timeoutMilliseconds)
    {
        if (task.IsCompleted) return true;
        var bounded = Math.Clamp(timeoutMilliseconds, 1, 5000);
        try { return task.Wait(bounded); } catch { return task.IsCompleted; }
    }

    public void Dispose()
    {
        try
        {
            Complete("disposed");
        }
        catch (Exception)
        {
            // Dispose must not throw if best-effort child process completion fails.
        }
    }
}
