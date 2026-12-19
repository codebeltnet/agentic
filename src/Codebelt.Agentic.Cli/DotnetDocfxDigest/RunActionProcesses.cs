using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Agentic.Evals;
using Agentic.Tooling.Execution;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.PsValue;

namespace Codebelt.Agentic.Cli.DotnetDocfxDigest;

internal sealed record RunActionProcessResult(
    int ExitCode,
    string StdOut,
    string StdErr,
    bool TimedOut,
    bool Cancelled = false,
    bool LingeringProcesses = false,
    bool IncompleteDrain = false);

/// <summary>
/// Child processes of the run-action generator. On Windows each one owns its process tree (suspended-start Job Object
/// via <see cref="WindowsOwnedProcess"/>). On Unix the root and the descendants it parents are killed as a tree, and
/// when <c>setsid</c> is available the root also leads its own session whose process group is signalled and awaited;
/// a descendant that leaves that group, or any descendant where <c>setsid</c> is absent, is not owned. Both pipes are
/// drained on dedicated threads within a bounded window, and teardown or drain failures are reported.
/// </summary>
internal static class RunActionProcesses
{
    private static readonly TimeSpan DefaultDrainTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan TeardownGrace = TimeSpan.FromSeconds(2);

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1068:CancellationToken parameters must come last", Justification = "Preserves existing signature with trailing optional callback and drainTimeout arguments used across callers and tests.")]
    public static RunActionProcessResult Run(
        string fileName,
        IEnumerable<string> arguments,
        string? workingDirectory,
        TimeSpan? timeout,
        IReadOnlyDictionary<string, string>? environment = null,
        CancellationToken cancellationToken = default,
        Action<string, bool>? onLine = null,
        TimeSpan? drainTimeout = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var startInfo = new ProcessStartInfo
        {
            WorkingDirectory = string.IsNullOrWhiteSpace(workingDirectory) ? Environment.CurrentDirectory : Path.GetFullPath(workingDirectory),
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        if (environment is not null)
        {
            foreach (var (key, value) in environment)
            {
                startInfo.Environment[key] = value;
            }
        }

        // An SDK first run (a dnx acquisition included) must never add its tool directory to the persistent user PATH.
        startInfo.Environment["DOTNET_ADD_GLOBAL_TOOLS_TO_PATH"] = "false";
        startInfo.FileName = ExecutableResolver.ResolveFor(startInfo, fileName);

        var effectiveDrain = drainTimeout ?? DefaultDrainTimeout;
        using var stopCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (timeout is { } limit && limit > TimeSpan.Zero)
        {
            stopCts.CancelAfter(limit);
        }

        return OperatingSystem.IsWindows()
            ? RunOwnedWindows(startInfo, onLine, effectiveDrain, stopCts.Token, cancellationToken)
            : RunOwnedUnix(startInfo, onLine, effectiveDrain, stopCts.Token, cancellationToken);
    }

    private static readonly HashSet<string> MandatoryBuildServerSuppressionKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "MSBUILDDISABLENODEREUSE",
        "DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER",
        "DOTNET_CLI_USE_MSBUILD_SERVER",
        "UseSharedCompilation",
        "UseRazorBuildServer",
    };

    /// <summary>
    /// Builds a child environment that keeps .NET build servers (MSBuild node reuse, MSBuild server, Roslyn
    /// VBCSCompiler, and Razor build server) from detaching into the owned process tree and outliving the child.
    /// Compatible caller <paramref name="overrides"/> are preserved, while mandatory build-server suppression keys
    /// remain enforced for process-ownership integrity.
    /// </summary>
    internal static IReadOnlyDictionary<string, string> CreateDotnetBuildEnvironment(
        IReadOnlyDictionary<string, string>? overrides,
        bool suppressCliNoise = false)
    {
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var environment = new Dictionary<string, string>(comparer);
        if (suppressCliNoise)
        {
            environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
            environment["DOTNET_NOLOGO"] = "1";
        }

        if (overrides is not null)
        {
            foreach (var (key, value) in overrides)
            {
                if (!MandatoryBuildServerSuppressionKeys.Contains(key))
                {
                    environment[key] = value;
                }
            }
        }

        environment["MSBUILDDISABLENODEREUSE"] = "1";
        environment["DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER"] = "1";
        environment["DOTNET_CLI_USE_MSBUILD_SERVER"] = "0";
        environment["UseSharedCompilation"] = "false";
        environment["UseRazorBuildServer"] = "false";

        return environment;
    }

    /// <summary>
    /// Builds <c>dotnet build</c> arguments with <c>--disable-build-servers</c> enforced at the MSBuild global-property
    /// level so project files or <c>Directory.Build.props</c> cannot re-enable shared build servers.
    /// </summary>
    internal static IReadOnlyList<string> CreateDotnetBuildArguments(string targetPath, string artifactsPath) =>
        ["build", targetPath, "--disable-build-servers", "--artifacts-path", artifactsPath, "--nologo", "-v", "quiet"];

    public static string? FindExecutable(string name)
    {
        try
        {
            return ExecutableResolver.Resolve(name);
        }
        catch (FileNotFoundException)
        {
            return null;
        }
    }

    private static RunActionProcessResult RunOwnedWindows(
        ProcessStartInfo startInfo,
        Action<string, bool>? onLine,
        TimeSpan drainTimeout,
        CancellationToken stopToken,
        CancellationToken cancellationToken)
    {
        using var process = new WindowsOwnedProcess { StartInfo = startInfo };
        process.Start();
        process.StandardInput.Close();

        var stdoutPump = PumpStream(process.StandardOutput, isStderr: false, onLine);
        var stderrPump = PumpStream(process.StandardError, isStderr: true, onLine);

        var killed = false;
        try
        {
            process.WaitForExitAsync(stopToken).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException)
        {
            killed = true;
            process.StopOwnedProcesses(5000);
        }

        var timedOut = killed && !cancellationToken.IsCancellationRequested;
        var cancelled = killed && cancellationToken.IsCancellationRequested;

        var incompleteDrain = !DrainPumps(stdoutPump, stderrPump, drainTimeout);
        string? drainState = null;
        if (incompleteDrain)
        {
            drainState = DescribeDrain(stdoutPump, stderrPump, process.QueryAccounting().ActiveProcesses > 0);
            process.StopOwnedProcesses(5000);
            _ = DrainPumps(stdoutPump, stderrPump, TimeSpan.FromSeconds(1));
        }

        var lingering = false;
        var teardown = Stopwatch.StartNew();
        while (process.QueryAccounting().ActiveProcesses > 0)
        {
            if (teardown.Elapsed >= TeardownGrace)
            {
                lingering = true;
                process.StopOwnedProcesses(5000);
                break;
            }

            Thread.Sleep(20);
        }

        if (lingering || incompleteDrain)
        {
            process.StopOwnedProcesses(5000);
        }

        int rawExitCode;
        if (!killed)
        {
            rawExitCode = process.ExitCode;
        }
        else
        {
            rawExitCode = timedOut ? 124 : 130;
        }

        return FinalizeResult(rawExitCode, stdoutPump, stderrPump, timedOut, cancelled, lingering, incompleteDrain, onLine, drainState);
    }

    private static RunActionProcessResult RunOwnedUnix(
        ProcessStartInfo startInfo,
        Action<string, bool>? onLine,
        TimeSpan drainTimeout,
        CancellationToken stopToken,
        CancellationToken cancellationToken)
    {
        var setsid = Git.SetsidExecutable.Value;
        var launchInfo = setsid is null ? startInfo : Git.WrapWithSetsid(startInfo, setsid);
        using var root = Process.Start(launchInfo) ?? throw new InvalidOperationException($"Could not start {startInfo.FileName}.");
        var pgid = root.Id;
        var isolatedProcessGroup = setsid is not null;

        void StopUnix()
        {
            try
            {
                root.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
                // Process already exited before kill was issued; best-effort teardown continues.
            }
            catch (Win32Exception)
            {
                // Process could not be killed (e.g. already terminating); process-group signal follows if isolated.
            }

            if (isolatedProcessGroup)
            {
                _ = Git.PosixKill(-pgid, Git.SigKill);
            }
        }

        root.StandardInput.Close();
        var stdoutPump = PumpStream(root.StandardOutput, isStderr: false, onLine);
        var stderrPump = PumpStream(root.StandardError, isStderr: true, onLine);

        var killed = false;
        try
        {
            root.WaitForExitAsync(stopToken).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException)
        {
            killed = true;
            StopUnix();
            try
            {
                root.WaitForExit(5000);
            }
            catch (InvalidOperationException)
            {
                // Process already exited before WaitForExit; ignore during cancellation teardown.
            }
        }

        var timedOut = killed && !cancellationToken.IsCancellationRequested;
        var cancelled = killed && cancellationToken.IsCancellationRequested;

        var incompleteDrain = !DrainPumps(stdoutPump, stderrPump, drainTimeout);
        string? drainState = null;
        if (incompleteDrain)
        {
            drainState = DescribeDrain(stdoutPump, stderrPump, isolatedProcessGroup ? Git.PosixKill(-pgid, 0) == 0 : null);
            StopUnix();
            _ = DrainPumps(stdoutPump, stderrPump, TimeSpan.FromSeconds(1));
        }

        var lingering = false;
        if (isolatedProcessGroup)
        {
            var teardown = Stopwatch.StartNew();
            while (Git.PosixKill(-pgid, 0) == 0)
            {
                if (teardown.Elapsed >= TeardownGrace)
                {
                    lingering = true;
                    _ = Git.PosixKill(-pgid, Git.SigKill);
                    Thread.Sleep(50);
                    break;
                }

                Thread.Sleep(20);
            }
        }

        int rawExitCode;
        if (!killed)
        {
            rawExitCode = root.ExitCode;
        }
        else
        {
            rawExitCode = timedOut ? 124 : 130;
        }

        return FinalizeResult(rawExitCode, stdoutPump, stderrPump, timedOut, cancelled, lingering, incompleteDrain, onLine, drainState);
    }

    private static RunActionProcessResult FinalizeResult(
        int rawExitCode,
        Task<string> stdoutPump,
        Task<string> stderrPump,
        bool timedOut,
        bool cancelled,
        bool lingering,
        bool incompleteDrain,
        Action<string, bool>? onLine,
        string? drainState = null)
    {
        var stdout = stdoutPump.IsCompletedSuccessfully ? stdoutPump.Result : string.Empty;
        var stderr = stderrPump.IsCompletedSuccessfully ? stderrPump.Result : string.Empty;
        var exitCode = rawExitCode;

        // A faulted reader is completed but lost output: it fails the run like an unfinished drain does.
        var readFailure = (stdoutPump.Exception ?? stderrPump.Exception)?.GetBaseException();
        if (readFailure is not null)
        {
            incompleteDrain = true;
        }

        if (!timedOut && !cancelled && (incompleteDrain || lingering))
        {
            string diagnostic;
            if (readFailure is not null)
            {
                diagnostic = $"Reading child process output failed ({readFailure.GetType().Name}: {readFailure.Message}); output is incomplete.";
            }
            else if (incompleteDrain && lingering)
            {
                diagnostic = "Child process left unclosed stdio pipes and surviving descendants after exit; owned process tree terminated.";
            }
            else if (incompleteDrain)
            {
                var drainDetail = drainState is null ? string.Empty : "; " + drainState;
                diagnostic = $"Child process left unclosed stdio pipes after exit (pipe drain timed out{drainDetail}); owned process tree terminated.";
            }
            else
            {
                diagnostic = "Child process left surviving descendants after exit; owned process tree terminated.";
            }
            if (readFailure is null)
            {
                onLine?.Invoke(diagnostic, true);
            }

            stderr = string.IsNullOrEmpty(stderr) ? diagnostic : stderr.TrimEnd('\r', '\n') + Environment.NewLine + diagnostic;
            if (exitCode == 0)
            {
                exitCode = 1;
            }
        }

        return new RunActionProcessResult(exitCode, stdout, stderr, timedOut, cancelled, lingering, incompleteDrain);
    }

    private static Task<string> PumpStream(StreamReader reader, bool isStderr, Action<string, bool>? onLine)
    {
        var completion = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(
            () =>
            {
                try
                {
                    if (onLine is null)
                    {
                        completion.TrySetResult(reader.ReadToEnd());
                        return;
                    }

                    var buffer = new StringBuilder();
                    while (reader.ReadLine() is { } line)
                    {
                        onLine(line, isStderr);
                        buffer.AppendLine(line);
                    }

                    completion.TrySetResult(buffer.ToString());
                }
                catch (Exception exception)
                {
                    completion.TrySetException(exception);
                }
            },
            maxStackSize: 256 * 1024)
        {
            IsBackground = true,
            Name = isStderr ? "docfx-run-action stderr" : "docfx-run-action stdout",
        };
        thread.Start();
        return completion.Task;
    }

    // Which pipe was still open, and whether anything the child started was still running, when the drain window ended.
    private static string DescribeDrain(Task stdoutPump, Task stderrPump, bool? ownedProcessesRunning)
    {
        var ownedSuffix = string.Empty;
        if (ownedProcessesRunning is { } running)
        {
            ownedSuffix = running ? ", owned processes still running" : ", no owned process running";
        }

        return $"stdout {(stdoutPump.IsCompleted ? "closed" : "open")}, stderr {(stderrPump.IsCompleted ? "closed" : "open")}{ownedSuffix}";
    }

    // Task.WaitAll wakes as soon as the pump threads finish. A Task.WhenAll promise over these asynchronously completing
    // sources needs a thread-pool thread to complete, so a starved pool would report closed pipes as a drain timeout.
    internal static bool DrainPumps(Task<string> stdoutPump, Task<string> stderrPump, TimeSpan timeout)
    {
        try
        {
            return Task.WaitAll([stdoutPump, stderrPump], timeout);
        }
        catch (AggregateException)
        {
            return stdoutPump.IsCompleted && stderrPump.IsCompleted;
        }
    }
}

/// <summary>
/// The private, user-owned evidence directory for verification receipts and logs. A cached result is trusted only
/// when <see cref="PrivateCacheDirectory"/> verifies the directory and the item: owned by a trusted account, not a
/// link, a single hard link, and neither writable nor readable by another account (the full ACL on Windows, the mode
/// on Unix), so another account cannot plant or alter evidence.
/// </summary>
internal static class RunActionEvidenceCache
{
    public const string DirectoryName = ".docfx-run-verification";

    public static string? GetPrivateCacheDirectory(bool ensureCreated)
    {
        var basePath = OperatingSystem.IsWindows()
            ? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
            : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrEmpty(basePath) || !Path.IsPathFullyQualified(basePath))
        {
            return null;
        }

        // A link, or a Unix ancestor that another account owns or can write, could swap the directory underneath.
        var owner = OperatingSystem.IsWindows() ? null : PrivateCacheDirectory.GetCurrentOwnerIdAsync(CancellationToken.None).GetAwaiter().GetResult();
        for (var ancestor = new DirectoryInfo(basePath); ancestor is not null; ancestor = ancestor.Parent)
        {
            if (!ancestor.Exists || (ancestor.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                return null;
            }

            if (!OperatingSystem.IsWindows())
            {
                var metadata = UnixMetadata(ancestor.FullName);
                if (metadata is null || (metadata.Value.Owner != owner && metadata.Value.Owner != "0") || (metadata.Value.Mode & 18) != 0)
                {
                    return null;
                }
            }
        }

        var path = Path.Combine(basePath, DirectoryName);
        try
        {
            if (ensureCreated)
            {
                return PrivateCacheDirectory.EnsurePrivateDirectoryAsync(path, "run-action evidence cache", CancellationToken.None).GetAwaiter().GetResult();
            }

            var isPrivate = PrivateCacheDirectory.IsPrivatePathAsync(path, isDirectory: true, requirePrivateRead: true, CancellationToken.None).GetAwaiter().GetResult();
            return isPrivate ? path : null;
        }
        catch (Exception exception) when (exception is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Whether <paramref name="path"/> is a private file directly or indirectly inside the verified evidence directory.</summary>
    public static bool IsPrivateFile(string path, string evidenceDirectory) =>
        PrivateCacheDirectory.IsPrivatePathTreeAsync(path, evidenceDirectory, isDirectory: false, requirePrivateRead: true, CancellationToken.None).GetAwaiter().GetResult();

    public static void RestrictToOwner(params string[] files)
    {
        foreach (var file in files)
        {
            if (File.Exists(file))
            {
                PrivateCacheDirectory.SetPrivateFilePermissions(file);
            }
        }
    }

    private static (string Owner, int Links, int Mode)? UnixMetadata(string path)
    {
        string[] args = OperatingSystem.IsMacOS() ? ["-f", "%u %l %p", path] : ["-c", "%u %h %f", "--", path];
        var result = RunActionProcesses.Run("stat", args, null, TimeSpan.FromSeconds(10));
        var match = Regex.Match(result.StdOut.Trim(), @"\A(\d+) (\d+) ([0-9a-f]+)\z", RegexOptions.None, TimeSpan.FromSeconds(5));
        if (result.ExitCode != 0 || !match.Success)
        {
            return null;
        }

        return (match.Groups[1].Value, int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture),
            Convert.ToInt32(match.Groups[3].Value, OperatingSystem.IsMacOS() ? 8 : 16));
    }
}

/// <summary>
/// The dotnet-csrun <c>sample-tools</c> capability of the skills' .NET tool, run as a process through
/// <c>dotnet dnx</c>. It runs from a private user-owned directory outside both the repository and the shared temporary
/// directory, so neither a repository <c>global.json</c> nor a world-writable <c>/tmp/nuget.config</c> can interfere
/// with SDK selection or NuGet package acquisition; every argument it passes is an absolute path.
/// </summary>
internal sealed class RunActionSampleTools(
    string? prebuiltAssembly,
    IReadOnlyDictionary<string, string>? environment,
    CancellationToken cancellationToken = default)
{
    /// <summary>The package of the skills' .NET tool, run versionlessly through <c>dnx</c>.</summary>
    internal const string AgenticCliPackage = "Codebelt.Agentic.Cli";

    public JsonNode? ResolveEngine() => PsJson.Parse(Invoke(BuildResolveEngineArguments()));

    internal List<string> BuildResolveEngineArguments()
    {
        var args = new List<string> { "resolve-engine", "--max-age-minutes", "60", "--quiet", "--no-heartbeat" };
        // Only honor an explicit host-injected release API override (used by loopback tests), never ambient process env.
        if (environment is not null
            && environment.TryGetValue("CSRUN_RELEASE_API_URL", out var configured)
            && configured.Length > 0)
        {
            args.AddRange(["--release-api-url", configured]);
        }

        return args;
    }

    public JsonNode? Pair(string manifestJson, string image, string? enginePath = null)
    {
        var temp = Path.Combine(Path.GetTempPath(), "csrun-manifest-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            File.WriteAllText(temp, manifestJson, new UTF8Encoding(false));
            PrivateCacheDirectory.SetPrivateFilePermissions(temp);
            var args = new List<string> { "pair", "--manifest-file", temp, "--image", image, "--quiet", "--no-heartbeat" };
            if (!string.IsNullOrEmpty(enginePath))
            {
                args.AddRange(["--engine-path", enginePath]);
            }

            return PsJson.Parse(Invoke(args));
        }
        finally
        {
            if (File.Exists(temp))
            {
                File.Delete(temp);
            }
        }
    }

    /// <summary>The <c>dotnet</c> arguments that run <c>sample-tools</c> with <paramref name="arguments"/>.</summary>
    internal IReadOnlyList<string> BuildCommand(IReadOnlyList<string> arguments) => prebuiltAssembly is null
        ? ["dnx", AgenticCliPackage, "--yes", "--", "sample-tools", .. arguments]
        : [prebuiltAssembly, "sample-tools", .. arguments];

    /// <summary>
    /// Resolves a private, user-owned working directory outside the shared temporary directory for <c>dotnet dnx</c>,
    /// so neither a repository <c>global.json</c> nor a world-writable <c>/tmp/nuget.config</c> can affect package
    /// acquisition. Returns <see langword="null"/> when running a prebuilt assembly directly.
    /// </summary>
    internal string? ResolveWorkingDirectory()
    {
        if (prebuiltAssembly is not null)
        {
            return null;
        }

        var cacheRoot = RunActionEvidenceCache.GetPrivateCacheDirectory(ensureCreated: true)
            ?? throw new InvalidOperationException("Cannot establish a private working directory for dotnet dnx outside the shared temporary directory.");
        var dnxDirectory = Path.Combine(cacheRoot, "dnx");
        return PrivateCacheDirectory.EnsurePrivateDirectoryAsync(dnxDirectory, "sample-tools dnx working directory", cancellationToken).GetAwaiter().GetResult();
    }

    private string Invoke(IReadOnlyList<string> arguments)
    {
        var result = RunActionProcesses.Run("dotnet", BuildCommand(arguments), ResolveWorkingDirectory(), TimeSpan.FromMinutes(5), environment, cancellationToken);
        if (result.Cancelled)
        {
            throw new OperationCanceledException(cancellationToken);
        }

        if (result.ExitCode != 0)
        {
            var detail = result.StdErr.Trim();
            throw new InvalidOperationException(detail.Length > 0 ? detail : $"sample-tools {arguments[0]} failed with exit code {result.ExitCode}.");
        }

        return result.StdOut;
    }
}
