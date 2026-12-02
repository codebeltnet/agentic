using System.Diagnostics;
using System.Runtime.InteropServices;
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
                return await RunAsync(file, arguments, options.RepositoryRoot, cancellationToken).ConfigureAwait(false);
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
            ["harnessWorkingTreeDirty"] = !string.IsNullOrEmpty(await Capture("git", "-C", harnessDirectory, "status", "--porcelain", "--untracked-files=all", "--", ":/tooling", ":/scripts/eval-runners/windows-owned-process.cs").ConfigureAwait(false)),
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

    private static async Task<string> RunAsync(string file, string[] arguments, string workingDirectory, CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo(ExecutableResolver.Resolve(file))
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException($"Could not start '{file}'.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        var stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
        var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
        try
        {
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException($"'{file}' did not finish within 30 seconds.");
        }

        await stderr.ConfigureAwait(false);
        return (await stdout.ConfigureAwait(false)).Trim();
    }
}
