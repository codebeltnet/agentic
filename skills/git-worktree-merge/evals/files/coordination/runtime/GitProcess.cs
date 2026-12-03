using System.Diagnostics;
using System.Text;
using Agentic.Evals;
using Agentic.Tooling.Execution;

internal static class Git
{
    private static readonly Lazy<string> Executable = new(() => ExecutableResolver.Resolve(OperatingSystem.IsWindows() ? "git.exe" : "git"));
    private static readonly UTF8Encoding Utf8 = new(false, true);

    public static async Task<Result> RunAsync(string directory, CancellationToken token, string[] arguments,
        bool allowOne = false, string? input = null, bool probe = false, IReadOnlyDictionary<string, string>? environment = null)
    {
        var startInfo = CreateStartInfo(Executable.Value, directory,
            ["--no-pager", "--no-optional-locks", "--no-replace-objects", "-c", "core.fsmonitor=false", .. arguments]);
        // Inspect the checkout named by WorkingDirectory, including when invoked from a Git hook.
        foreach (var variable in new[] { "GIT_DIR", "GIT_COMMON_DIR", "GIT_WORK_TREE", "GIT_INDEX_FILE", "GIT_PREFIX", "GIT_IMPLICIT_WORK_TREE",
            "GIT_NAMESPACE", "GIT_OBJECT_DIRECTORY", "GIT_ALTERNATE_OBJECT_DIRECTORIES", "GIT_GRAFT_FILE", "GIT_SHALLOW_FILE", "GIT_QUARANTINE_PATH" })
        {
            startInfo.Environment.Remove(variable);
        }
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

    internal static async Task<Result> RunProcessAsync(ProcessStartInfo startInfo, CancellationToken token, string? input = null)
    {
        token.ThrowIfCancellationRequested();
        if (OperatingSystem.IsWindows())
        {
            using var process = new WindowsOwnedProcess { StartInfo = startInfo };
            process.Start();
            var result = await CaptureAsync(process.StandardInput, process.StandardOutput, process.StandardError,
                process.WaitForExitAsync, () => process.ExitCode, () => process.StopOwnedProcesses(5000), input, token);
            var teardown = Stopwatch.StartNew();
            while (process.QueryAccounting().ActiveProcesses > 0)
            {
                if (teardown.Elapsed >= TimeSpan.FromSeconds(2)) throw new InvalidOperationException("Git left a running descendant.");
                await Task.Delay(20, token);
            }
            return result;
        }

        using var root = Process.Start(startInfo) ?? throw new InvalidOperationException("Process could not be started.");
        return await CaptureAsync(root.StandardInput, root.StandardOutput, root.StandardError,
            root.WaitForExitAsync, () => root.ExitCode, () =>
            {
                if (!root.HasExited) root.Kill(entireProcessTree: true);
            }, input, token);
    }

    private static async Task<Result> CaptureAsync(StreamWriter stdin, StreamReader stdout, StreamReader stderr,
        Func<CancellationToken, Task> wait, Func<int> exitCode, Action stop, string? input, CancellationToken token)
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
            await Task.WhenAll(readOutput, readError, writeInput).WaitAsync(TimeSpan.FromSeconds(5), token);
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
