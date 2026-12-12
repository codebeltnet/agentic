using System.Runtime.InteropServices;
using System.Text;
using Agentic.Tooling.Execution;

namespace Agentic.Tooling.Measurement;

/// <summary>Toolchain and machine facts recorded beside every measurement session, so results stay interpretable.</summary>
internal static class EnvironmentSnapshot
{
    public static async Task<Dictionary<string, object?>> CaptureAsync(MeasureOptions options, string sessionTemp, CancellationToken cancellationToken)
    {
        async Task<string?> Capture(string file, params string[] arguments)
        {
            try
            {
                return await RunCommandAsync(file, arguments, options.RepositoryRoot, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is FileNotFoundException or System.ComponentModel.Win32Exception or TimeoutException)
            {
                return null;
            }
        }

        var harnessDirectory = AppContext.BaseDirectory;
        return new Dictionary<string, object?>
        {
            ["schema"] = "codebeltnet/agentic/measurement-environment/1",
            ["capturedUtc"] = DateTime.UtcNow.ToString("o"),
            ["os"] = RuntimeInformation.OSDescription.Trim(),
            ["architecture"] = RuntimeInformation.OSArchitecture.ToString(),
            ["logicalProcessors"] = Environment.ProcessorCount,
            ["harnessRuntime"] = RuntimeInformation.FrameworkDescription,
            ["measuredRepository"] = Path.GetFullPath(options.RepositoryRoot),
            ["measuredSha"] = await Capture("git", "-C", options.RepositoryRoot, "rev-parse", "HEAD").ConfigureAwait(false),
            ["measuredWorkingTreeStatus"] = await Capture("git", "-C", options.RepositoryRoot, "status", "--porcelain", "--untracked-files=all").ConfigureAwait(false),
            ["harnessSha"] = await Capture("git", "-C", harnessDirectory, "rev-parse", "HEAD").ConfigureAwait(false),
            // ":/" anchors pathspecs at the repository root; a bare path would resolve against the bin directory.
            ["harnessWorkingTreeDirty"] = !string.IsNullOrEmpty(await Capture("git", "-C", harnessDirectory, "status", "--porcelain", "--untracked-files=all", "--", ":/tooling", ":/src/Codebelt.Agentic.Cli/Execution/windows-owned-process.cs", ":/tooling/eval-runners/eval-readiness.cs").ConfigureAwait(false)),
            ["workloads"] = Path.GetFullPath(options.WorkloadsPath),
            ["runsPerWorkload"] = options.Runs,
            ["isolatedTemp"] = sessionTemp,
            ["dotnetVersion"] = await Capture("dotnet", "--version").ConfigureAwait(false),
            ["dotnetSdks"] = await Capture("dotnet", "--list-sdks").ConfigureAwait(false),
            ["pwshVersion"] = await Capture("pwsh", "-NoProfile", "-NonInteractive", "-Command", "$PSVersionTable.PSVersion.ToString()").ConfigureAwait(false),
            ["pythonVersion"] = await Capture(OperatingSystem.IsWindows() ? "python" : "python3", "--version").ConfigureAwait(false),
            ["gitVersion"] = await Capture("git", "--version").ConfigureAwait(false),
        };
    }

    internal static async Task<string> RunCommandAsync(string file, string[] arguments, string workingDirectory, CancellationToken cancellationToken, TimeSpan? timeout = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var limit = timeout ?? TimeSpan.FromSeconds(30);
        var stdout = new StringBuilder();
        var gate = new Lock();
        var outcome = await ChildProcess.RunAsync(
            new ChildProcessRequest(file, arguments, workingDirectory, Timeout: limit),
            (line, isStderr) =>
            {
                if (!isStderr)
                {
                    lock (gate)
                    {
                        stdout.AppendLine(line);
                    }
                }
            },
            onStarted: null,
            cancellationToken).ConfigureAwait(false);

        if (outcome.Cancelled)
        {
            throw new OperationCanceledException(cancellationToken);
        }

        if (outcome.TimedOut)
        {
            throw new TimeoutException($"'{file}' did not finish within {(int)limit.TotalSeconds} seconds.");
        }

        return stdout.ToString().Trim();
    }
}
