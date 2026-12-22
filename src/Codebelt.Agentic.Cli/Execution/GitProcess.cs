using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Agentic.Evals;
using Agentic.Tooling.Execution;

#pragma warning disable S3903 // Vendored helper shared with file-based skill scripts (e.g. dotnet-docfx-digest) that reference Git from the global namespace.
internal static class Git
#pragma warning restore S3903
{
    private static readonly Lazy<string> Executable = new(() => ExecutableResolver.Resolve(OperatingSystem.IsWindows() ? "git.exe" : "git"));
    /// <summary>The <c>setsid</c> that starts a Unix root in its own session, or null where it is absent, such as macOS.</summary>
    internal static readonly Lazy<string?> SetsidExecutable = new(ResolveSetsid);
    private static readonly UTF8Encoding Utf8 = new(false, true);
    internal const int SigKill = 9;

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1068:CancellationToken parameters must come last", Justification = "Shared vendored signature keeps CancellationToken ahead of trailing optional arguments.")]
    public static async Task<Result> RunAsync(string directory, CancellationToken token, string[] arguments,
        bool allowOne = false, string? input = null, bool probe = false, IReadOnlyDictionary<string, string>? environment = null)
    {
        var startInfo = CreateStartInfo(Executable.Value, directory,
            ["--no-pager", "--no-optional-locks", "--no-replace-objects", "-c", "core.fsmonitor=false", .. arguments]);
        ClearRepositoryContext(startInfo);
        startInfo.Environment["GIT_NO_LAZY_FETCH"] = "1";
        startInfo.Environment["GIT_TERMINAL_PROMPT"] = "0";
        startInfo.Environment["LC_ALL"] = "C";
        foreach (var (key, value) in environment ?? new Dictionary<string, string>()) startInfo.Environment[key] = value;

        var result = await RunProcessAsync(startInfo, token, input);
        if (result.Code != 0 && !probe && !(allowOne && result.Code == 1))
        {
            throw new InvalidOperationException($"git {arguments[0]} exited {result.Code}. Check the Git command in the selected checkout.");
        }
        return result;
    }

    /// <summary>
    /// Removes the variables that select a repository, so Git, and tools such as gh that run Git, inspect the checkout
    /// named by the working directory, also when this process runs inside a Git hook.
    /// </summary>
    internal static void ClearRepositoryContext(ProcessStartInfo startInfo)
    {
        foreach (var variable in new[] { "GIT_DIR", "GIT_COMMON_DIR", "GIT_WORK_TREE", "GIT_INDEX_FILE", "GIT_PREFIX", "GIT_IMPLICIT_WORK_TREE",
            "GIT_NAMESPACE", "GIT_OBJECT_DIRECTORY", "GIT_ALTERNATE_OBJECT_DIRECTORIES", "GIT_GRAFT_FILE", "GIT_SHALLOW_FILE", "GIT_QUARANTINE_PATH" })
        {
            startInfo.Environment.Remove(variable);
        }
    }

    internal static ProcessStartInfo CreateStartInfo(string executable, string directory, string[] arguments)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = ExecutableResolver.Resolve(executable),
            WorkingDirectory = Path.GetFullPath(directory),
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = Utf8,
            StandardOutputEncoding = Utf8,
            StandardErrorEncoding = Encoding.UTF8,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var argument in arguments) startInfo.ArgumentList.Add(argument);
        return startInfo;
    }

    internal static async Task<Result> RunProcessAsync(ProcessStartInfo startInfo, CancellationToken token, string? input = null,
        TimeSpan? drainTimeout = null)
    {
        token.ThrowIfCancellationRequested();
        var effectiveDrainTimeout = drainTimeout ?? TimeSpan.FromSeconds(5);
        var lingering = $"{Path.GetFileNameWithoutExtension(startInfo.FileName)} left a running descendant.";
        if (OperatingSystem.IsWindows())
        {
            using var process = new WindowsOwnedProcess { StartInfo = startInfo };
            process.Start();
            var result = await CaptureAsync(process.StandardInput, process.StandardOutput, process.StandardError,
                process.WaitForExitAsync, () => process.ExitCode, () => process.StopOwnedProcesses(5000), input, effectiveDrainTimeout, token);
            if (process.HasDrainedPromptly()) return result;
            var teardown = Stopwatch.StartNew();
            while (process.QueryAccounting().ActiveProcesses > 0)
            {
                if (teardown.Elapsed >= TimeSpan.FromSeconds(2)) throw new InvalidOperationException(lingering);
                await Task.Delay(20, token);
            }
            return result;
        }

        var setsid = SetsidExecutable.Value;
        var launchInfo = setsid is null ? startInfo : WrapWithSetsid(startInfo, setsid);
        using var root = Process.Start(launchInfo) ?? throw new InvalidOperationException("Process could not be started.");
        var pgid = root.Id;
        var isolatedProcessGroup = setsid is not null;
        void StopUnix()
        {
            // Kill the tree even when the root has already exited, and signal the isolated process group
            // so descendants reparented to PID 1 while holding inherited pipes are still terminated.
            try
            {
                root.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
                // Root process already exited before Kill; process group signal below still reaps descendants.
            }
            catch (Win32Exception)
            {
                // Root process already exited or permission denied on exited PID; process group signal below still runs.
            }

            if (isolatedProcessGroup)
            {
                _ = PosixKill(-pgid, SigKill);
            }
        }

        var unixResult = await CaptureAsync(root.StandardInput, root.StandardOutput, root.StandardError,
            root.WaitForExitAsync, () => root.ExitCode, StopUnix, input, effectiveDrainTimeout, token);
        if (isolatedProcessGroup)
        {
            try
            {
                var teardown = Stopwatch.StartNew();
                while (PosixKill(-pgid, 0) == 0)
                {
                    if (teardown.Elapsed >= TimeSpan.FromSeconds(2))
                    {
                        _ = PosixKill(-pgid, SigKill);
                        throw new InvalidOperationException(lingering);
                    }
                    await Task.Delay(20, token);
                }
            }
            catch
            {
                _ = PosixKill(-pgid, SigKill);
                throw;
            }
        }
        return unixResult;
    }

    private static string? ResolveSetsid()
    {
        if (OperatingSystem.IsWindows()) return null;
        foreach (var candidate in new[] { "/usr/bin/setsid", "/bin/setsid" })
        {
            if (File.Exists(candidate)) return candidate;
        }
        var path = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var directory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(directory.Trim(), "setsid");
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }

    /// <summary>Starts <paramref name="original"/> through <paramref name="setsid"/>, so its root leads a process group that can be signalled.</summary>
    internal static ProcessStartInfo WrapWithSetsid(ProcessStartInfo original, string setsid)
    {
        var wrapped = new ProcessStartInfo
        {
            FileName = setsid,
            WorkingDirectory = original.WorkingDirectory,
            RedirectStandardInput = original.RedirectStandardInput,
            RedirectStandardOutput = original.RedirectStandardOutput,
            RedirectStandardError = original.RedirectStandardError,
            StandardInputEncoding = original.StandardInputEncoding,
            StandardOutputEncoding = original.StandardOutputEncoding,
            StandardErrorEncoding = original.StandardErrorEncoding,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        wrapped.ArgumentList.Add(original.FileName);
        foreach (var argument in original.ArgumentList) wrapped.ArgumentList.Add(argument);
        wrapped.Environment.Clear();
        foreach (var pair in original.Environment)
        {
            if (pair.Value is not null) wrapped.Environment[pair.Key] = pair.Value;
        }
        return wrapped;
    }

    [DllImport("libc", EntryPoint = "kill", SetLastError = true)]
    internal static extern int PosixKill(int pid, int sig);

    private static async Task<Result> CaptureAsync(StreamWriter stdin, StreamReader stdout, StreamReader stderr,
        Func<CancellationToken, Task> wait, Func<int> exitCode, Action stop, string? input,
        TimeSpan drainTimeout, CancellationToken token)
    {
        // Job Object pipes use synchronous handles. Dedicated pumps keep Git output and the heartbeat independent.
        var readOutput = Pump(stdout.ReadToEnd);
        var readError = Pump(stderr.ReadToEnd);
        var writeInput = input is null ? Task.FromResult(string.Empty) : Pump(() =>
        {
            using (stdin) stdin.Write(input);
            return string.Empty;
        });
        try
        {
            if (input is null) stdin.Close();
            await wait(token);
            await Task.WhenAll(readOutput, readError, writeInput).WaitAsync(drainTimeout, token);
            return new(exitCode(), await readOutput, await readError);
        }
        catch
        {
            stop();
            throw;
        }

        static Task<string> Pump(Func<string> read) => Task.Factory.StartNew(read, CancellationToken.None,
            TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    internal sealed record Result(int Code, string Output, string Error)
    {
        public string Line => Output.EndsWith('\n') ? Output[..^1] : Output;
    }
}
