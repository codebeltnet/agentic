using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Agentic.Evals;
using Agentic.Tooling.Execution;
using static PsValue;

internal sealed record RunActionProcessResult(
    int ExitCode,
    string StdOut,
    string StdErr,
    bool TimedOut,
    bool Cancelled = false,
    bool LingeringProcesses = false,
    bool IncompleteDrain = false);

/// <summary>
/// Child processes of the run-action generator: each one owns its process tree (suspended-start Job Object via
/// <see cref="WindowsOwnedProcess"/> on Windows, isolated <c>setsid</c> process group on Unix), drains both pipes on
/// dedicated threads within a bounded window, terminates surviving descendants, and reports teardown or drain failures.
/// </summary>
internal static class RunActionProcesses
{
    private const int SigKill = 9;
    private static readonly Lazy<string?> SetsidExecutable = new(ResolveSetsid);
    private static readonly TimeSpan DefaultDrainTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan TeardownGrace = TimeSpan.FromSeconds(2);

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
        var resolvedExecutable = ExecutableResolver.Resolve(fileName);
        var startInfo = new ProcessStartInfo(resolvedExecutable)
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

        var effectiveDrain = drainTimeout ?? DefaultDrainTimeout;
        using var stopCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (timeout is { } limit && limit > TimeSpan.Zero)
        {
            stopCts.CancelAfter(limit);
        }

        return OperatingSystem.IsWindows()
            ? RunOwnedWindows(startInfo, stopCts.Token, cancellationToken, onLine, effectiveDrain)
            : RunOwnedUnix(startInfo, stopCts.Token, cancellationToken, onLine, effectiveDrain);
    }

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
        CancellationToken stopToken,
        CancellationToken cancellationToken,
        Action<string, bool>? onLine,
        TimeSpan drainTimeout)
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

        var rawExitCode = killed ? (timedOut ? 124 : 130) : process.ExitCode;
        return FinalizeResult(rawExitCode, stdoutPump, stderrPump, timedOut, cancelled, lingering, incompleteDrain, onLine, drainState);
    }

    private static RunActionProcessResult RunOwnedUnix(
        ProcessStartInfo startInfo,
        CancellationToken stopToken,
        CancellationToken cancellationToken,
        Action<string, bool>? onLine,
        TimeSpan drainTimeout)
    {
        var setsid = SetsidExecutable.Value;
        var launchInfo = setsid is null ? startInfo : WrapWithSetsid(startInfo, setsid);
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
            }
            catch (Win32Exception)
            {
            }

            if (isolatedProcessGroup)
            {
                _ = PosixKill(-pgid, SigKill);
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
            }
        }

        var timedOut = killed && !cancellationToken.IsCancellationRequested;
        var cancelled = killed && cancellationToken.IsCancellationRequested;

        var incompleteDrain = !DrainPumps(stdoutPump, stderrPump, drainTimeout);
        string? drainState = null;
        if (incompleteDrain)
        {
            drainState = DescribeDrain(stdoutPump, stderrPump, isolatedProcessGroup ? PosixKill(-pgid, 0) == 0 : null);
            StopUnix();
            _ = DrainPumps(stdoutPump, stderrPump, TimeSpan.FromSeconds(1));
        }

        var lingering = false;
        if (isolatedProcessGroup)
        {
            var teardown = Stopwatch.StartNew();
            while (PosixKill(-pgid, 0) == 0)
            {
                if (teardown.Elapsed >= TeardownGrace)
                {
                    lingering = true;
                    _ = PosixKill(-pgid, SigKill);
                    Thread.Sleep(50);
                    break;
                }

                Thread.Sleep(20);
            }
        }

        var rawExitCode = killed ? (timedOut ? 124 : 130) : root.ExitCode;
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
            var diagnostic = readFailure is not null
                ? $"Reading child process output failed ({readFailure.GetType().Name}: {readFailure.Message}); output is incomplete."
                : incompleteDrain && lingering
                    ? "Child process left unclosed stdio pipes and surviving descendants after exit; owned process tree terminated."
                    : incompleteDrain
                        ? $"Child process left unclosed stdio pipes after exit (pipe drain timed out{(drainState is null ? string.Empty : "; " + drainState)}); owned process tree terminated."
                        : "Child process left surviving descendants after exit; owned process tree terminated.";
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
    private static string DescribeDrain(Task stdoutPump, Task stderrPump, bool? ownedProcessesRunning) =>
        $"stdout {(stdoutPump.IsCompleted ? "closed" : "open")}, stderr {(stderrPump.IsCompleted ? "closed" : "open")}"
        + (ownedProcessesRunning is { } running ? (running ? ", owned processes still running" : ", no owned process running") : string.Empty);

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

    private static ProcessStartInfo WrapWithSetsid(ProcessStartInfo original, string setsid)
    {
        var wrapped = new ProcessStartInfo
        {
            FileName = setsid,
            WorkingDirectory = original.WorkingDirectory,
            RedirectStandardInput = original.RedirectStandardInput,
            RedirectStandardOutput = original.RedirectStandardOutput,
            RedirectStandardError = original.RedirectStandardError,
            StandardOutputEncoding = original.StandardOutputEncoding,
            StandardErrorEncoding = original.StandardErrorEncoding,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        wrapped.ArgumentList.Add(original.FileName);
        foreach (var argument in original.ArgumentList)
        {
            wrapped.ArgumentList.Add(argument);
        }

        wrapped.Environment.Clear();
        foreach (var pair in original.Environment)
        {
            if (pair.Value is not null)
            {
                wrapped.Environment[pair.Key] = pair.Value;
            }
        }

        return wrapped;
    }

    [DllImport("libc", EntryPoint = "kill", SetLastError = true)]
    private static extern int PosixKill(int pid, int sig);
}

/// <summary>
/// The private, user-owned evidence directory for verification receipts and logs. A cached result is trusted
/// only when the item is owned by the current user and is not a link, so another account cannot plant evidence.
/// </summary>
internal static class RunActionEvidenceCache
{
    public const string DirectoryName = ".docfx-run-verification";

    public static string? GetPrivateCacheDirectory(bool ensureCreated, out string? owner)
    {
        owner = PrivateCacheDirectory.GetCurrentOwnerIdAsync(CancellationToken.None).GetAwaiter().GetResult();
        var basePath = OperatingSystem.IsWindows()
            ? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
            : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrEmpty(basePath) || !Path.IsPathFullyQualified(basePath))
        {
            return null;
        }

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
        if (ensureCreated && !Path.Exists(path))
        {
            if (OperatingSystem.IsWindows())
            {
                Directory.CreateDirectory(path);
            }
            else
            {
                try
                {
                    Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                }
                catch (IOException)
                {
                }
            }
        }

        return IsPrivateItem(path, directory: true, owner) ? path : null;
    }

    public static bool IsPrivateItem(string path, bool directory, string? owner)
    {
        FileSystemInfo item = directory ? new DirectoryInfo(path) : new FileInfo(path);
        if (!item.Exists || item.LinkTarget is not null || (item.Attributes & FileAttributes.ReparsePoint) != 0)
        {
            return false;
        }

        if (OperatingSystem.IsWindows())
        {
            // A second hard link makes the log reachable from outside the private directory.
            if (!directory && PrivateCacheDirectory.WindowsLinkCount(path) != 1)
            {
                return false;
            }

            try
            {
                var security = directory
                    ? (FileSystemSecurity)((DirectoryInfo)item).GetAccessControl(AccessControlSections.Owner)
                    : ((FileInfo)item).GetAccessControl(AccessControlSections.Owner);
                return string.Equals(security.GetOwner(typeof(SecurityIdentifier))?.Value, owner, StringComparison.Ordinal);
            }
            catch (Exception)
            {
                return false;
            }
        }

        var metadata = UnixMetadata(path);
        return metadata is { } m && m.Owner == owner && (m.Mode & 63) == 0 &&
               (directory || ((m.Mode & 0xF000) == 0x8000 && m.Links == 1));
    }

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
        var match = Regex.Match(result.StdOut.Trim(), @"\A(\d+) (\d+) ([0-9a-f]+)\z");
        if (result.ExitCode != 0 || !match.Success)
        {
            return null;
        }

        return (match.Groups[1].Value, int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture),
            Convert.ToInt32(match.Groups[3].Value, OperatingSystem.IsMacOS() ? 8 : 16));
    }
}

/// <summary>
/// The sibling dotnet-csrun skill's sample-tools app, kept as a process boundary because it ships with that
/// skill. It is built once per source revision into a private, user-owned temp cache verified by
/// <see cref="PrivateCacheDirectory"/> and then executed as an assembly.
/// </summary>
internal sealed class RunActionSampleTools(
    string sourcePath,
    string? prebuiltAssembly,
    IReadOnlyDictionary<string, string>? environment,
    CancellationToken cancellationToken = default,
    string? cacheBaseDirectory = null,
    Action<string>? onPhase = null)
{
    private string? _assembly = prebuiltAssembly;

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

    internal string ResolveAssemblyPath() => Assembly();

    private string Invoke(IReadOnlyList<string> arguments)
    {
        var result = RunActionProcesses.Run("dotnet", [Assembly(), .. arguments], null, TimeSpan.FromMinutes(2), environment, cancellationToken);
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

    private string Assembly()
    {
        if (_assembly is not null && File.Exists(_assembly))
        {
            return _assembly;
        }

        // Key the cache on every source file of the app, so an edited include rebuilds it.
        var sourceDirectory = Path.GetDirectoryName(sourcePath)!;
        var hashInput = new StringBuilder();
        foreach (var file in Directory.EnumerateFiles(sourceDirectory, "*.cs").Order(StringComparer.Ordinal))
        {
            hashInput.Append(Path.GetFileName(file)).Append('\n').Append(File.ReadAllText(file)).Append('\n');
        }

        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(hashInput.ToString())))[..16].ToLowerInvariant();
        var baseDir = PrivateCacheDirectory.EnsurePrivateDirectoryAsync(
            cacheBaseDirectory ?? PrivateCacheDirectory.GetUserScopedTempDirectory("docfx-digest-sample-tools"),
            "docfx-digest sample-tools cache directory",
            cancellationToken).GetAwaiter().GetResult();

        var cacheRoot = Path.Combine(baseDir, key);
        if (Directory.Exists(cacheRoot) || File.Exists(cacheRoot))
        {
            if (!PrivateCacheDirectory.IsPrivatePathAsync(cacheRoot, isDirectory: true, requirePrivateRead: false, cancellationToken).GetAwaiter().GetResult())
            {
                throw new InvalidOperationException($"docfx-digest sample-tools cache entry failed ownership, ACL, or symlink checks: {cacheRoot}");
            }

            var cached = FindVerifiedAssembly(cacheRoot, baseDir, failOnUnverifiedCandidate: true);
            if (cached is not null)
            {
                return _assembly = cached;
            }
        }

        var staging = Path.Combine(baseDir, $"{key}.staging-{Guid.NewGuid():N}");
        var buildEnvironment = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1",
            ["DOTNET_NOLOGO"] = "1",
            ["MSBUILDDISABLENODEREUSE"] = "1",
            ["DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER"] = "1",
        };
        if (environment is not null)
        {
            foreach (var (envKey, envValue) in environment)
            {
                buildEnvironment[envKey] = envValue;
            }
        }

        try
        {
            onPhase?.Invoke("building sample-tools");
            var build = RunActionProcesses.Run(
                "dotnet",
                ["build", sourcePath, "--artifacts-path", staging, "--nologo", "-v", "quiet"],
                null,
                TimeSpan.FromMinutes(10),
                buildEnvironment,
                cancellationToken);
            if (build.Cancelled)
            {
                throw new OperationCanceledException(cancellationToken);
            }

            if (build.ExitCode != 0)
            {
                throw new InvalidOperationException($"sample-tools.cs build exited {build.ExitCode}.");
            }

            // Output built just now under the verified private base directory carries the umask's group bits.
            foreach (var built in Directory.EnumerateFiles(staging, "sample-tools.*", SearchOption.AllDirectories)
                .Where(path => Regex.IsMatch(path, @"[\\/]bin[\\/]")))
            {
                PrivateCacheDirectory.RestrictBuiltOutputWrites(built, baseDir);
            }

            try
            {
                Directory.Move(staging, cacheRoot);
            }
            catch (IOException)
            {
                // Another generator for the same user published the same revision first; verify before reuse.
            }

            return _assembly = FindVerifiedAssembly(cacheRoot, baseDir, failOnUnverifiedCandidate: true)
                ?? FindVerifiedAssembly(staging, baseDir, failOnUnverifiedCandidate: true)
                ?? throw new InvalidOperationException("sample-tools.cs build did not produce sample-tools.dll.");
        }
        finally
        {
            if (Directory.Exists(staging) && _assembly is not null && !_assembly.StartsWith(staging, StringComparison.Ordinal))
            {
                try
                {
                    Directory.Delete(staging, recursive: true);
                }
                catch (IOException)
                {
                }
            }
        }
    }

    private string? FindVerifiedAssembly(string root, string verifiedBaseDir, bool failOnUnverifiedCandidate)
    {
        if (!Directory.Exists(root))
        {
            return null;
        }

        if (!PrivateCacheDirectory.IsPrivatePathAsync(root, isDirectory: true, requirePrivateRead: false, cancellationToken).GetAwaiter().GetResult())
        {
            if (failOnUnverifiedCandidate)
            {
                throw new InvalidOperationException($"docfx-digest sample-tools cache directory failed ownership, ACL, or symlink checks: {root}");
            }

            return null;
        }

        var candidate = Directory.EnumerateFiles(root, "sample-tools.dll", SearchOption.AllDirectories)
            .Where(path => Regex.IsMatch(path, @"[\\/]bin[\\/]"))
            .Order(StringComparer.Ordinal)
            .FirstOrDefault();
        if (candidate is null)
        {
            return null;
        }

        var runtimeConfig = Path.Combine(Path.GetDirectoryName(candidate)!, "sample-tools.runtimeconfig.json");
        var verified = PrivateCacheDirectory.IsPathInsideDirectory(candidate, root)
            && PrivateCacheDirectory.IsPrivatePathTreeAsync(candidate, verifiedBaseDir, isDirectory: false, requirePrivateRead: false, cancellationToken).GetAwaiter().GetResult()
            && PrivateCacheDirectory.IsPrivatePathAsync(runtimeConfig, isDirectory: false, requirePrivateRead: false, cancellationToken).GetAwaiter().GetResult();
        if (!verified)
        {
            if (failOnUnverifiedCandidate)
            {
                throw new InvalidOperationException($"Cached sample-tools assembly failed ownership, ACL, or symlink checks: {candidate}");
            }

            return null;
        }

        return candidate;
    }
}
