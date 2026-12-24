using System.Collections;
using System.Collections.Specialized;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Agentic.Tooling.Execution;

namespace Agentic.Evals;

internal sealed record ResolvedExternalCommand(string FileName, IReadOnlyList<string> Prefix, string Source);

internal sealed record RunnerProcessResult(
    int? ExitCode,
    bool TimedOut,
    string Stdout,
    string Stderr,
    DateTime StartedUtc,
    DateTime FinishedUtc,
    double DurationSeconds,
    bool KillAttempted,
    bool TerminationObserved,
    bool StdoutDrainCompleted,
    bool StderrDrainCompleted);

internal sealed class OwnedProcessHandle : IDisposable
{
    private readonly WindowsOwnedProcess? _windows;
    private readonly Process? _unix;

    public OwnedProcessHandle(ProcessStartInfo startInfo, bool ownWindowsProcessTree)
    {
        RunnerEnvironment.ProtectHostEnvironment(startInfo);
        if (ownWindowsProcessTree && OperatingSystem.IsWindows())
        {
            _windows = new WindowsOwnedProcess { StartInfo = startInfo };
        }
        else
        {
            _unix = new Process { StartInfo = startInfo };
        }
    }

    public bool Start() => _windows is not null ? _windows.Start() : _unix!.Start();
    public bool HasExited => _windows is not null ? _windows.HasExited : _unix!.HasExited;
    public int Id => _windows is not null ? _windows.Id : _unix!.Id;
    public int ExitCode => _windows is not null ? _windows.ExitCode : _unix!.ExitCode;
    public StreamWriter StandardInput => _windows is not null ? _windows.StandardInput : _unix!.StandardInput;
    public StreamReader StandardOutput => _windows is not null ? _windows.StandardOutput : _unix!.StandardOutput;
    public StreamReader StandardError => _windows is not null ? _windows.StandardError : _unix!.StandardError;
    public bool WaitForExit(int milliseconds) => _windows is not null ? _windows.WaitForExit(milliseconds) : _unix!.WaitForExit(milliseconds);
    public Task WaitForExitAsync(CancellationToken cancellationToken) => _windows is not null ? _windows.WaitForExitAsync(cancellationToken) : _unix!.WaitForExitAsync(cancellationToken);

    public void StopOwned(int graceMilliseconds = 5000)
    {
        if (_windows is not null)
        {
            _windows.StopOwnedProcesses(graceMilliseconds);
            return;
        }

        if (!_unix!.HasExited)
        {
            _unix.Kill(entireProcessTree: true);
            if (!_unix.WaitForExit(graceMilliseconds))
            {
                throw new InvalidOperationException("Process termination grace expired before the launcher exited.");
            }
        }
    }

    public void KillTreeBestEffort(int graceMilliseconds = 5000)
    {
        if (_windows is not null)
        {
            _windows.StopOwnedProcesses(graceMilliseconds);
            return;
        }

        try
        {
            _unix!.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException or AggregateException)
        {
            // Best-effort termination: the process or members of its tree may have already exited.
        }

        try
        {
            if (!_unix!.HasExited) _ = _unix.WaitForExit(graceMilliseconds);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // Best-effort wait: the process may already be gone or disposed after termination.
        }
    }

    public void Dispose()
    {
        _windows?.Dispose();
        _unix?.Dispose();
    }
}

/// <summary>
/// Isolated eval shell/runner environment construction, sandbox helpers, owned process execution,
/// external command discovery, and readiness probe orchestration
/// (ports environment/process/readiness helpers from <c>runner-common.ps1</c>, <c>process-ownership.ps1</c>, and <c>eval-readiness.ps1</c>).
/// </summary>
internal static partial class RunnerEnvironment
{
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(2);
    /// <summary>
    /// Host environment integrity (AGENTS.md): a .NET SDK first run adds its global tool directory to the persistent
    /// user <c>PATH</c> unless this variable is <c>false</c>, and every fresh <c>DOTNET_CLI_HOME</c> is a first run.
    /// </summary>
    public const string AddGlobalToolsToPathVariable = "DOTNET_ADD_GLOBAL_TOOLS_TO_PATH";

    /// <summary>
    /// Forces <see cref="AddGlobalToolsToPathVariable"/> to <c>false</c> in the child's environment. Call it after the
    /// environment is cleared, filtered and merged, immediately before the start, so neither an inherited nor a
    /// supplied value can re-enable the persistent <c>PATH</c> write.
    /// </summary>
    public static void ProtectHostEnvironment(ProcessStartInfo startInfo) => startInfo.Environment[AddGlobalToolsToPathVariable] = "false";

    private static readonly string[] LinuxSandboxRewriteEnvNames =
    [
        "PATH", "DOTNET_ROOT", "HOME", "USERPROFILE", "XDG_CONFIG_HOME", "XDG_DATA_HOME", "XDG_CACHE_HOME",
        "TEMP", "TMP", "TMPDIR", "APPDATA", "LOCALAPPDATA", "DOTNET_CLI_HOME", "NUGET_PACKAGES",
        "NUGET_HTTP_CACHE_PATH", "GIT_CONFIG_GLOBAL", "OPENCODE_CONFIG_DIR", "OPENCODE_CONFIG",
    ];

    public static string GetPlatformName()
    {
        if (OperatingSystem.IsWindows()) return "windows";
        if (OperatingSystem.IsMacOS()) return "macos";
        return "linux";
    }

    public static string GetSandboxVisiblePath(string path, string runRoot, bool linuxSandbox)
    {
        if (!linuxSandbox)
        {
            return path;
        }

        var fullRoot = Path.GetFullPath(runRoot).TrimEnd('\\', '/');
        var fullPath = Path.GetFullPath(path);
        if (string.Equals(fullPath.TrimEnd('\\', '/'), fullRoot, StringComparison.Ordinal))
        {
            return "/run";
        }

        var relative = Path.GetRelativePath(fullRoot, fullPath).Replace('\\', '/');
        if (relative.StartsWith("../", StringComparison.Ordinal) || relative == "..")
        {
            throw new InvalidOperationException($"Sandbox path '{path}' escapes run root '{runRoot}'.");
        }

        return "/run/" + relative;
    }

    /// <summary>The first non-empty line a harness prints for <c>--version</c>, recorded verbatim as the observed version.</summary>
    public static string? GetObservableVersionFromText(string? text) =>
        string.IsNullOrWhiteSpace(text)
            ? null
            : text.Split('\n').Select(line => line.Trim()).FirstOrDefault(line => line.Length > 0);

    /// <summary>
    /// Runs the model-free <c>--version</c> probe with the probe environment from a throwaway directory under its explicit
    /// writable temp, and returns the observed version or <c>unavailable</c>.
    /// </summary>
    /// <remarks>A caller that supplies <paramref name="workingDirectory"/> and <paramref name="environment"/> runs the probe there instead.</remarks>
    public static async Task<string> GetExternalCommandVersionAsync(ResolvedExternalCommand command,
        string? workingDirectory = null, IReadOnlyDictionary<string, string>? environment = null, CancellationToken cancellationToken = default)
    {
        environment ??= ProbeEnvironment.CreateProbeEnvironment();
        string? probeDirectory = null;
        if (string.IsNullOrWhiteSpace(workingDirectory))
        {
            var tempRoot = environment.TryGetValue("TEMP", out var temp) && !string.IsNullOrWhiteSpace(temp) ? temp : ProbeEnvironment.ResolveProbeTempRoot();
            probeDirectory = Path.Combine(tempRoot, "agentic-version-probe-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(probeDirectory);
            workingDirectory = probeDirectory;
        }

        try
        {
            var process = await InvokeProcessAsync(command.FileName, [.. command.Prefix, "--version"], workingDirectory, environment,
                timeoutSeconds: 30, ownWindowsProcessTree: true, utf8Output: true, cancellationToken: cancellationToken).ConfigureAwait(false);
            var version = GetObservableVersionFromText(process.Stdout + "\n" + process.Stderr);
            return process.TimedOut || process.ExitCode != 0 || string.IsNullOrWhiteSpace(version) ? "unavailable" : version;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or IOException)
        {
            return "unavailable";
        }
        finally
        {
            try
            {
                if (probeDirectory is not null) Directory.Delete(probeDirectory, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Best-effort cleanup of the temporary version-probe directory.
            }
        }
    }

    private static string? TryResolveExecutable(string name)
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

    public static string ResolvePowerShellPath() => TryResolvePowerShellPath() ?? (OperatingSystem.IsWindows() ? "pwsh.exe" : "pwsh");

    /// <summary>
    /// PowerShell 7 from PATH, or from its default installation when a headless host starts the runner without it on PATH,
    /// so a package manager's PowerShell launcher still runs.
    /// </summary>
    private static string? TryResolvePowerShellPath()
    {
        var resolved = TryResolveExecutable("pwsh");
        if (!string.IsNullOrWhiteSpace(resolved))
        {
            return resolved;
        }

        var installed = OperatingSystem.IsWindows()
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PowerShell", "7", "pwsh.exe")
            : "/opt/microsoft/powershell/7/pwsh";
        return File.Exists(installed) ? installed : null;
    }

    public static ResolvedExternalCommand? ResolveExternalCommand(string name)
    {
        if (string.Equals(name, "pwsh", StringComparison.OrdinalIgnoreCase))
        {
            var shell = ResolvePowerShellPath();
            return new ResolvedExternalCommand(shell, [], shell);
        }

        var direct = TryResolveExecutable(name);
        if (direct is null && OperatingSystem.IsWindows())
        {
            direct = TryResolveOnPath(name + ".ps1");
        }
        else if (direct is not null && OperatingSystem.IsWindows() && Path.GetExtension(direct).ToLowerInvariant() is ".cmd" or ".bat")
        {
            // A package manager launcher (npm writes name, name.cmd and name.ps1 side by side) runs through its PowerShell
            // sibling, as PowerShell's own command precedence chooses it: cmd.exe cannot carry quoted arguments safely.
            // Without PowerShell the batch launcher is the only one that can start.
            var sibling = Path.ChangeExtension(direct, ".ps1");
            if (File.Exists(sibling) && TryResolvePowerShellPath() is not null) direct = sibling;
        }

        if (string.IsNullOrWhiteSpace(direct))
        {
            return null;
        }

        var ext = Path.GetExtension(direct).ToLowerInvariant();
        if (ext == ".ps1")
        {
            return new ResolvedExternalCommand(ResolvePowerShellPath(), ["-NoProfile", "-NonInteractive", "-File", direct], direct);
        }

        return new ResolvedExternalCommand(direct, [], direct);
    }

    public static Dictionary<string, string> CreateShellEnvironment(ResolvedRunContract run)
    {
        var env = new Dictionary<string, string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var name in new[] { "LANG", "LC_ALL", "TZ" })
        {
            var value = Environment.GetEnvironmentVariable(name);
            if (!string.IsNullOrWhiteSpace(value))
            {
                env[name] = value;
            }
        }

        var tempPath = Path.Combine(run.HomeDirectoryPath, "tmp");
        var toolPath = Path.Combine(run.HomeDirectoryPath, "tools");
        var pathDirectories = new List<string>
        {
            toolPath,
            Path.Combine(run.HomeDirectoryPath, ".dotnet", "tools"),
        };

        var requirements = run.Contract["prerequisites"] as JsonObject;
        var commands = new List<string> { "pwsh", "git", "rg", "dotnet", "node" };
        if (requirements?["executables"] is JsonArray reqExes)
        {
            foreach (var item in reqExes)
            {
                var exe = item?.GetValue<string>();
                if (!string.IsNullOrWhiteSpace(exe))
                {
                    commands.Add(exe);
                }
            }
        }

        var commandDirectories = new List<string>();
        foreach (var command in commands.Distinct(StringComparer.Ordinal))
        {
            if (!ExecutableNamePattern().IsMatch(command))
            {
                throw new InvalidOperationException($"Invalid evaluation executable name '{command}'.");
            }

            var resolved = TryResolveExecutable(command);
            if (!string.IsNullOrWhiteSpace(resolved))
            {
                var dir = Path.GetDirectoryName(resolved);
                if (!string.IsNullOrWhiteSpace(dir))
                {
                    commandDirectories.Add(dir);
                }

                if (command == "dotnet")
                {
                    var fileInfo = new FileInfo(resolved);
                    var target = fileInfo.ResolveLinkTarget(returnFinalTarget: true);
                    env["DOTNET_ROOT"] = target is FileInfo targetFile && !string.IsNullOrWhiteSpace(targetFile.DirectoryName)
                        ? targetFile.DirectoryName
                        : fileInfo.DirectoryName!;
                }
            }
            else if (command == "pwsh")
            {
                var dir = Path.GetDirectoryName(ResolvePowerShellPath());
                if (!string.IsNullOrWhiteSpace(dir))
                {
                    commandDirectories.Add(dir);
                }
            }
        }

        // Preserve host PATH order so an earlier dotnet is never shadowed by a directory found for another command.
        var hostPath = (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Select(p => Path.TrimEndingDirectorySeparator(p))
            .ToArray();

        var orderedCommandDirs = commandDirectories
            .Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)
            .OrderBy(dir =>
            {
                var trimmed = Path.TrimEndingDirectorySeparator(dir);
                var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                for (var i = 0; i < hostPath.Length; i++)
                {
                    if (string.Equals(hostPath[i], trimmed, cmp))
                    {
                        return i;
                    }
                }

                return hostPath.Length;
            })
            .ToList();
        pathDirectories.AddRange(orderedCommandDirs);

        if (OperatingSystem.IsWindows())
        {
            var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            var system = Environment.SystemDirectory;
            env["SystemRoot"] = windows;
            env["WINDIR"] = windows;
            env["ComSpec"] = Path.Combine(system, "cmd.exe");
            env["PATHEXT"] = ".COM;.EXE;.BAT;.CMD";
            foreach (var name in new[]
                     {
                         "ProgramFiles", "ProgramFiles(x86)", "ProgramW6432", "ProgramData",
                         "CommonProgramFiles", "CommonProgramFiles(x86)", "CommonProgramW6432",
                         "SystemDrive", "PROCESSOR_ARCHITECTURE", "NUMBER_OF_PROCESSORS",
                     })
            {
                var value = Environment.GetEnvironmentVariable(name);
                if (!string.IsNullOrWhiteSpace(value))
                {
                    env[name] = value;
                }
            }

            env["APPDATA"] = Path.Combine(run.HomeDirectoryPath, "AppData", "Roaming");
            env["LOCALAPPDATA"] = Path.Combine(run.HomeDirectoryPath, "AppData", "Local");
            var drive = Path.GetPathRoot(run.HomeDirectoryPath) ?? string.Empty;
            env["HOMEDRIVE"] = drive.TrimEnd('\\');
            env["HOMEPATH"] = "\\" + run.HomeDirectoryPath[drive.Length..];
            pathDirectories.AddRange([system, windows, Path.Combine(system, "Wbem")]);
        }
        else
        {
            pathDirectories.AddRange(["/usr/local/bin", "/usr/bin", "/bin", "/usr/sbin", "/sbin"]);
        }

        var pathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        env["PATH"] = string.Join(Path.PathSeparator, pathDirectories.Where(Path.IsPathFullyQualified).Distinct(pathComparer));

        var dirsToCreate = new List<string>
        {
            run.HomeDirectoryPath,
            tempPath,
            toolPath,
            Path.Combine(run.HomeDirectoryPath, ".config"),
            Path.Combine(run.HomeDirectoryPath, ".local", "share"),
            Path.Combine(run.HomeDirectoryPath, ".cache"),
        };
        if (env.TryGetValue("APPDATA", out var appData)) dirsToCreate.Add(appData);
        if (env.TryGetValue("LOCALAPPDATA", out var localAppData)) dirsToCreate.Add(localAppData);
        foreach (var dir in dirsToCreate.Where(d => !string.IsNullOrWhiteSpace(d)))
        {
            Directory.CreateDirectory(dir);
        }

        env["HOME"] = run.HomeDirectoryPath;
        env["USERPROFILE"] = run.HomeDirectoryPath;
        env["XDG_CONFIG_HOME"] = Path.Combine(run.HomeDirectoryPath, ".config");
        env["XDG_DATA_HOME"] = Path.Combine(run.HomeDirectoryPath, ".local", "share");
        env["XDG_CACHE_HOME"] = Path.Combine(run.HomeDirectoryPath, ".cache");
        env["TEMP"] = tempPath;
        env["TMP"] = tempPath;
        env["TMPDIR"] = tempPath;
        env["DOTNET_CLI_HOME"] = run.HomeDirectoryPath;
        env["DOTNET_ADD_GLOBAL_TOOLS_TO_PATH"] = "false";
        env["MSBUILDDISABLENODEREUSE"] = "1";
        env["DOTNET_CLI_USE_MSBUILD_SERVER"] = "0";
        env["UseSharedCompilation"] = "false";
        env["NUGET_PACKAGES"] = Path.Combine(run.HomeDirectoryPath, ".nuget", "packages").TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
        env["NUGET_HTTP_CACHE_PATH"] = Path.Combine(run.HomeDirectoryPath, ".cache", "nuget-http");
        env["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        env["GIT_CONFIG_NOSYSTEM"] = "1";
        env["GIT_CONFIG_GLOBAL"] = Path.Combine(run.HomeDirectoryPath, ".gitconfig");
        env["GIT_TERMINAL_PROMPT"] = "0";
        env["CI"] = "1";
        env["NO_COLOR"] = "1";

        return env;
    }

    public static Dictionary<string, string> CreateRunnerEnvironment(
        ResolvedRunContract run,
        IEnumerable<string>? authenticationVariables = null,
        IReadOnlyDictionary<string, string>? additional = null)
    {
        var env = CreateShellEnvironment(run);
        if (authenticationVariables is not null)
        {
            foreach (var name in authenticationVariables.Distinct(StringComparer.Ordinal).OrderBy(n => n, StringComparer.Ordinal))
            {
                var value = Environment.GetEnvironmentVariable(name);
                if (!string.IsNullOrWhiteSpace(value))
                {
                    env[name] = value;
                }
            }
        }

        if (additional is not null)
        {
            foreach (var kv in additional)
            {
                env[kv.Key] = kv.Value;
            }
        }

        return env;
    }

    public static List<string> GetLinuxSandboxArguments(
        ResolvedRunContract run,
        ResolvedExternalCommand commandInfo,
        IReadOnlyDictionary<string, string> insideEnvironment,
        IReadOnlyList<string>? readOnlyRoots = null,
        IReadOnlyList<string>? commandOverride = null)
    {
        var args = new List<string> { "--die-with-parent", "--new-session", "--unshare-pid" };
        var roots = readOnlyRoots ?? ["/usr", "/usr/local", "/bin", "/sbin", "/lib", "/lib64", "/libexec", "/etc", "/opt"];
        foreach (var path in roots)
        {
            if (Directory.Exists(path))
            {
                args.AddRange(["--ro-bind", path, path]);
            }
        }

#pragma warning disable S5443 // Bubblewrap --tmpfs /tmp mounts an isolated per-sandbox tmpfs, not the host /tmp directory.
        args.AddRange(["--proc", "/proc", "--dev", "/dev", "--tmpfs", "/tmp", "--bind", run.RunRoot, "/run"]);
#pragma warning restore S5443
        var commandDirectory = Path.GetDirectoryName(commandInfo.Source);
        if (!string.IsNullOrWhiteSpace(commandDirectory)
            && !commandInfo.Source.StartsWith("/usr/", StringComparison.Ordinal)
            && !commandInfo.Source.StartsWith("/bin/", StringComparison.Ordinal)
            && !commandInfo.Source.StartsWith("/opt/", StringComparison.Ordinal)
            && Directory.Exists(commandDirectory))
        {
            args.AddRange(["--ro-bind", commandDirectory, commandDirectory]);
        }

        args.AddRange(["--chdir", "/run/repo"]);
        foreach (var kv in insideEnvironment)
        {
            // A provider credential never becomes an argument: /proc/<pid>/cmdline is readable by every local user. bwrap
            // passes its own environment through, and the runner starts it with the same credential values.
            if (kv.Key.EndsWith("_API_KEY", StringComparison.Ordinal))
            {
                continue;
            }

            args.AddRange(["--setenv", kv.Key, kv.Value]);
        }

        args.Add("--");
        if (commandOverride is { Count: > 0 })
        {
            args.AddRange(commandOverride);
        }
        else
        {
            args.Add(commandInfo.FileName);
            args.AddRange(commandInfo.Prefix);
        }

        return args;
    }

    public static Dictionary<string, string> ConvertToLinuxSandboxEnvironment(IReadOnlyDictionary<string, string> environment, string runRoot)
    {
        var inside = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var kv in environment)
        {
            inside[kv.Key] = LinuxSandboxRewriteEnvNames.Contains(kv.Key, StringComparer.Ordinal)
                ? kv.Value.Replace(runRoot, "/run", StringComparison.Ordinal)
                : kv.Value;
        }

        return inside;
    }

    public static string WriteMacosSandboxProfile(
        ResolvedRunContract run,
        ResolvedExternalCommand commandInfo,
        IReadOnlyList<string>? readOnlyRoots = null)
    {
        var profilePath = Path.Combine(run.HomeDirectoryPath, "eval-sandbox.sb");
        var runRoot = run.RunRoot.Replace('\\', '/');
        var commandDir = (Path.GetDirectoryName(commandInfo.Source) ?? string.Empty).Replace('\\', '/');
        var roots = (readOnlyRoots ?? ["/usr", "/usr/local", "/bin", "/sbin", "/lib", "/libexec", "/System", "/Library", "/opt", "/private/var/db"])
            .Concat([commandDir])
            .Where(r => !string.IsNullOrWhiteSpace(r))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(r => r, StringComparer.Ordinal);

        var lines = new List<string>
        {
            "(version 1)",
            "(deny default)",
            "(allow process*)",
            "(allow network*)",
        };
        foreach (var root in roots)
        {
            if (Directory.Exists(root))
            {
                var escaped = root.Replace('\\', '/').Replace("\"", "\\\"", StringComparison.Ordinal);
                lines.Add($"(allow file-read* (subpath \"{escaped}\"))");
            }
        }

        var escapedRun = runRoot.Replace("\"", "\\\"", StringComparison.Ordinal);
        lines.Add($"(allow file-read* (subpath \"{escapedRun}\"))");
        lines.Add($"(allow file-write* (subpath \"{escapedRun}\"))");
        lines.Add("(allow file-read* (subpath \"/dev\"))");
        lines.Add("(allow file-write* (subpath \"/dev/null\"))");
        EvalPaths.WriteUtf8Lf(profilePath, string.Join("\n", lines) + "\n");
        return profilePath;
    }

    public static async Task<RunnerProcessResult> InvokeProcessAsync(
        string fileName,
        IReadOnlyList<string> arguments,
        string workingDirectory,
        IReadOnlyDictionary<string, string>? environment = null,
        byte[]? inputBytes = null,
        int timeoutSeconds = 900,
        int timeoutMilliseconds = 0,
        RunnerModelProgressContext? progressContext = null,
        bool ownWindowsProcessTree = false,
        bool utf8Output = false,
        CancellationToken cancellationToken = default)
    {
        var start = DateTime.UtcNow;
        var startInfo = new ProcessStartInfo
        {
            FileName = fileName,
            WorkingDirectory = string.IsNullOrWhiteSpace(workingDirectory) ? Environment.CurrentDirectory : workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        if (utf8Output)
        {
            startInfo.StandardOutputEncoding = EvalPaths.Utf8NoBom;
            startInfo.StandardErrorEncoding = EvalPaths.Utf8NoBom;
        }

        foreach (var arg in arguments)
        {
            startInfo.ArgumentList.Add(arg);
        }

        startInfo.Environment.Clear();
        if (environment is not null)
        {
            foreach (var kv in environment)
            {
                startInfo.Environment[kv.Key] = kv.Value;
            }
        }

        using var process = new OwnedProcessHandle(startInfo, ownWindowsProcessTree);

        var timeoutValue = timeoutMilliseconds > 0 ? timeoutMilliseconds / 1000.0 : Math.Max(1, timeoutSeconds);
        var deadline = start.AddSeconds(timeoutValue);
        var progressEnabled = progressContext?.Enabled == true;
        var heartbeatSeconds = progressContext?.HeartbeatSeconds is > 0 ? progressContext.HeartbeatSeconds.Value : RunnerProgress.GetHeartbeatIntervalSeconds();
        var waitCapMs = progressEnabled ? (int)Math.Clamp(heartbeatSeconds * 1000.0, 50, 5000) : 5000;

        var started = false;
        var timedOut = false;
        var killAttempted = false;
        var terminationObserved = false;
        var stdoutDrainCompleted = false;
        var stderrDrainCompleted = false;
        int? processPid = null;
        DateTime lastHeartbeatUtc;

        using var stdoutMemory = new MemoryStream();
        using var stderrMemory = new MemoryStream();
        await using var stdoutActivity = new RunnerActivityStream(stdoutMemory, classifyProgress: false);
        await using var stderrActivity = new RunnerActivityStream(stderrMemory, classifyProgress: false);

        void EmitProgress(string state, string? detail)
        {
            if (!progressEnabled || progressContext is null) return;
            var now = DateTime.UtcNow;
            var elapsed = Math.Max(0, (now - start).TotalSeconds);
            var remaining = Math.Max(0, (deadline - now).TotalSeconds);
            var fields = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["runner"] = progressContext.Runner,
                ["state"] = state,
                ["origin"] = "child",
                ["phase"] = progressContext.Phase,
                ["elapsed"] = RunnerProgress.FormatElapsed(elapsed),
                ["elapsedSeconds"] = Math.Round(elapsed, 3),
                ["timeoutRemaining"] = RunnerProgress.FormatElapsed(remaining),
                ["timeoutRemainingSeconds"] = Math.Round(remaining, 3),
                ["stdoutEvents"] = stdoutActivity.RealEvents,
                ["stdoutBytes"] = stdoutActivity.RealBytes,
                ["stderrEvents"] = stderrActivity.RealEvents,
                ["stderrBytes"] = stderrActivity.RealBytes,
            };
            if (!string.IsNullOrWhiteSpace(progressContext.Worker)) fields["worker"] = progressContext.Worker;
            if (processPid is { } pid) fields["pid"] = pid;
            var stdoutAge = RunnerProgress.GetActivityAgeSeconds(stdoutActivity);
            var stderrAge = RunnerProgress.GetActivityAgeSeconds(stderrActivity);
            double? lastAge = (stdoutAge, stderrAge) switch
            {
                (double a, double b) => Math.Min(a, b),
                (double a, null) => a,
                (null, double b) => b,
                _ => null,
            };
            if (lastAge is { } age)
            {
                fields["lastActivity"] = RunnerProgress.FormatElapsed(age);
                fields["lastActivitySeconds"] = Math.Round(age, 3);
            }

            if (!string.IsNullOrWhiteSpace(detail)) fields["detail"] = detail;
            RunnerProgress.Write(fields, progressContext.LogPath, progressContext.Channel);
        }

        try
        {
            if (!process.Start())
            {
                throw new InvalidOperationException($"Could not start '{fileName}'.");
            }

            started = true;
            try
            {
                processPid = process.Id;
            }
            catch (InvalidOperationException)
            {
                // Process may have exited before its PID could be observed.
            }
            EmitProgress("running", "model process launched");
            lastHeartbeatUtc = DateTime.UtcNow;

            var stdoutTask = process.StandardOutput.BaseStream.CopyToAsync(stdoutActivity, CancellationToken.None);
            var stderrTask = process.StandardError.BaseStream.CopyToAsync(stderrActivity, CancellationToken.None);

            if (inputBytes is { Length: > 0 })
            {
                var inputTask = process.StandardInput.BaseStream.WriteAsync(inputBytes, 0, inputBytes.Length, CancellationToken.None);
                while (!inputTask.IsCompleted)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var remainingMs = (deadline - DateTime.UtcNow).TotalMilliseconds;
                    if (remainingMs <= 0)
                    {
                        timedOut = true;
                        break;
                    }

                    var slice = (int)Math.Clamp(remainingMs, 1, 5000);
                    if (await WaitBoundedAsync(inputTask, slice).ConfigureAwait(false))
                    {
                        break;
                    }
                }

                if (!timedOut)
                {
                    await inputTask.ConfigureAwait(false);
                }
            }

            try
            {
                process.StandardInput.Close();
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
            {
                // Stdin pipe may already be closed or broken if the child process exited early.
            }

            if (!timedOut)
            {
                while (!process.HasExited)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var remainingMs = (deadline - DateTime.UtcNow).TotalMilliseconds;
                    if (remainingMs <= 0)
                    {
                        timedOut = true;
                        break;
                    }

                    var slice = (int)Math.Clamp(remainingMs, 1, waitCapMs);
                    if (process.WaitForExit(slice))
                    {
                        break;
                    }

                    if (progressEnabled && (DateTime.UtcNow - lastHeartbeatUtc).TotalSeconds >= heartbeatSeconds)
                    {
                        EmitProgress("running", null);
                        lastHeartbeatUtc = DateTime.UtcNow;
                    }
                }

                if (!timedOut)
                {
                    terminationObserved = process.HasExited;
                }
            }

            if (timedOut)
            {
                EmitProgress("terminating", "model process watchdog deadline reached");
                killAttempted = true;
            }

            if (ownWindowsProcessTree && OperatingSystem.IsWindows())
            {
                process.StopOwned(5000);
                terminationObserved = true;
            }
            else if (timedOut)
            {
                process.KillTreeBestEffort(5000);
                try { terminationObserved = process.HasExited; } catch { terminationObserved = false; }
            }

            var drainDeadline = DateTime.UtcNow.AddSeconds(5);
            stdoutDrainCompleted = await WaitBoundedAsync(stdoutTask, (int)Math.Clamp((drainDeadline - DateTime.UtcNow).TotalMilliseconds, 1, 5000)).ConfigureAwait(false);
            stderrDrainCompleted = await WaitBoundedAsync(stderrTask, (int)Math.Clamp((drainDeadline - DateTime.UtcNow).TotalMilliseconds, 1, 5000)).ConfigureAwait(false);

            try
            {
                stdoutActivity.FinalizeActivity();
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
                // Activity finalization is best-effort after output streams have drained.
            }

            try
            {
                stderrActivity.FinalizeActivity();
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
                // Activity finalization is best-effort after output streams have drained.
            }

            var stdout = EvalPaths.Utf8NoBom.GetString(stdoutMemory.ToArray());
            var stderr = EvalPaths.Utf8NoBom.GetString(stderrMemory.ToArray());
            var finish = DateTime.UtcNow;
            int? exitCode = timedOut || !terminationObserved ? null : TryGetExitCode(process);

            if (progressEnabled)
            {
                if (timedOut) EmitProgress("timed-out", "model process terminated at watchdog deadline");
                else if (exitCode is not null and not 0) EmitProgress("failed", $"model process exited with {exitCode}");
                else EmitProgress("completed", "model process exited");
            }

            return new RunnerProcessResult(
                exitCode,
                timedOut,
                stdout,
                stderr,
                start,
                finish,
                Math.Round((finish - start).TotalSeconds, 3),
                killAttempted,
                terminationObserved,
                stdoutDrainCompleted,
                stderrDrainCompleted);
        }
        catch
        {
            if (started)
            {
                try
                {
                    process.StopOwned(5000);
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or IOException or NotSupportedException or AggregateException)
                {
                    // Best-effort process cleanup before rethrowing the original execution failure.
                }
            }

            throw;
        }
    }

    public static bool IsOpenCodeV2Version(string? version) =>
        !string.IsNullOrWhiteSpace(version) && OpenCodeV2Pattern().IsMatch(version.Trim());

    public static string[] GetProviderAuthenticationVariables(string? provider) =>
        (provider ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "openai" or "chatgpt" => ["OPENAI_API_KEY"],
            "anthropic" => ["ANTHROPIC_API_KEY"],
            "google" or "google-vertex" or "gemini" => ["GOOGLE_API_KEY", "GEMINI_API_KEY"],
            "openrouter" => ["OPENROUTER_API_KEY"],
            "xai" or "x-ai" => ["XAI_API_KEY"],
            "mistral" => ["MISTRAL_API_KEY"],
            _ => [],
        };

    public static void ImportPersistedAuthenticationVariables(IEnumerable<string> names, Func<string, EnvironmentVariableTarget, string?>? reader = null)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        reader ??= static (name, scope) => Environment.GetEnvironmentVariable(name, scope);
        foreach (var name in names.Where(n => !string.IsNullOrWhiteSpace(n)).Distinct(StringComparer.Ordinal).OrderBy(n => n, StringComparer.Ordinal))
        {
            if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(name)))
            {
                continue;
            }

            foreach (var scope in new[] { EnvironmentVariableTarget.User, EnvironmentVariableTarget.Machine })
            {
                var value = reader(name, scope);
                if (!string.IsNullOrWhiteSpace(value))
                {
                    Environment.SetEnvironmentVariable(name, value);
                    break;
                }
            }
        }
    }

    public static bool IsAnyEnvironmentVariablePresent(IEnumerable<string> names) =>
        names.Any(n => !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(n)));

    public static IReadOnlyList<string> GetObservedSkillReferenceReads(IEnumerable<JsonObject> commands, string? skillRoot)
    {
        if (string.IsNullOrWhiteSpace(skillRoot))
        {
            return [];
        }

        var refsDir = Path.Combine(skillRoot, "references");
        if (!Directory.Exists(refsDir))
        {
            return [];
        }

        var result = new List<string>();
        var commandList = commands.ToList();
        foreach (var file in Directory.EnumerateFiles(refsDir, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(skillRoot, file).Replace('\\', '/');
            var pathPattern = new Regex(@"(?i)(?:^|[/\s'""])" + Regex.Escape(relative) + @"(?=$|[\s'"";|)])", RegexOptions.CultureInvariant, RegexTimeout);
            foreach (var cmd in commandList)
            {
                var exitCode = cmd["exit_code"] is JsonValue ev && ev.TryGetValue<int>(out var ec) ? ec : -1;
                var outputBytes = cmd["output_bytes"] is JsonValue ov && ov.TryGetValue<long>(out var ob) ? ob : 0;
                if (exitCode != 0 || outputBytes <= 0)
                {
                    continue;
                }

                var text = (cmd["command"]?.GetValue<string>() ?? string.Empty).Replace('\\', '/');
                var readMatch = ReadCommandPattern().Match(text);
                if (readMatch.Success && pathPattern.IsMatch(readMatch.Value))
                {
                    result.Add(relative);
                    break;
                }
            }
        }

        return result;
    }

    public static List<JsonObject>? InvokeProjectedReadiness(
        ResolvedRunContract run,
        IDictionary? environment = null,
        ResolvedExternalCommand? sandbox = null,
        ResolvedExternalCommand? sandboxCommand = null,
        string? sandboxProfile = null)
    {
        if (run.Contract["prerequisites"] is null)
        {
            return null;
        }

        var envDict = environment ?? CreateShellEnvironment(run);
        var visibleRunRoot = run.RunRoot;
        var visibleEnv = envDict;
        var shell = ResolvePowerShellPath();
        var file = shell;
        string[] prefix = [];

        if (sandbox is not null && OperatingSystem.IsLinux())
        {
            visibleRunRoot = "/run";
            var strDict = ToStringDictionary(envDict);
            var inside = ConvertToLinuxSandboxEnvironment(strDict, run.RunRoot);
            visibleEnv = inside;
            file = sandbox.FileName;
            prefix = GetLinuxSandboxArguments(run, sandboxCommand ?? sandbox, inside, commandOverride: [shell]).ToArray();
        }
        else if (!string.IsNullOrWhiteSpace(sandboxProfile) && sandbox is not null)
        {
            file = sandbox.FileName;
            prefix = ["-f", sandboxProfile, "--", shell];
        }

        var raw = EvalReadiness.Run(
            run.Contract.ToJsonString(EvalPaths.CompactJson),
            run.RunRoot,
            run.WorkingDirectoryPath,
            visibleRunRoot,
            envDict,
            visibleEnv,
            file,
            prefix,
            EvalSchemas.ReadinessTimeoutSeconds * 1000);
        return raw?.Select(OrderedDictionaryToJsonObject).ToList();
    }

    public static void AddReadinessFailureReasons(IEnumerable<JsonObject> readiness, List<string> reasons)
    {
        foreach (var obs in readiness.Where(o => !string.Equals(o["status"]?.GetValue<string>(), "ready", StringComparison.Ordinal)))
        {
            var id = obs["id"]?.GetValue<string>() ?? string.Empty;
            var cmd = string.Join(' ', (obs["command"] as JsonArray ?? []).Select(n => n?.GetValue<string>() ?? string.Empty));
            var exit = obs["exit_code"]?.ToString() ?? string.Empty;
            var diag = obs["diagnostic"]?.GetValue<string>() ?? string.Empty;
            var rem = obs["remediation"]?.GetValue<string>() ?? string.Empty;
            reasons.Add($"Infrastructure blocked at '{id}' (command: {cmd}, exit: {exit}): {diag} {rem}");
        }
    }

    public static JsonObject? FindStagedReadinessFailure(ResolvedRunContract run, bool verifyFixture = false)
    {
        if (run.Contract["prerequisites"] is null)
        {
            return null;
        }

        var failure = EvalReadiness.FindStagedFailure(
            run.RunRoot,
            run.WorkingDirectoryPath,
            verifyFixture,
            verifyFixture ? run.FixtureHash : string.Empty,
            run.Contract.ToJsonString(EvalPaths.CompactJson));
        return failure is null ? null : OrderedDictionaryToJsonObject(failure);
    }

    public static JsonObject CreateReadinessFailureResult(
        JsonObject descriptor,
        ResolvedRunContract run,
        ResolvedExecutionProfile profile,
        IReadOnlyList<JsonObject> readiness,
        string sessionId,
        DateTime startedUtc)
    {
        var reasons = new List<string>();
        AddReadinessFailureReasons(readiness, reasons);
        var finished = DateTime.UtcNow;
        var readinessJson = new JsonArray();
        foreach (var obs in readiness)
        {
            readinessJson.Add(obs.DeepClone());
        }

        return RunnerContracts.CreateExecutionResult(
            descriptor,
            profile,
            run,
            status: "incompatible",
            finalResponseReason: "infrastructure_blocked",
            startedUtc: startedUtc,
            finishedUtc: finished,
            durationSeconds: (finished - startedUtc).TotalSeconds,
            failure: RunnerContracts.CreateExecutionFailure("infrastructure_blocked", string.Join(' ', reasons)),
            sessionId: sessionId,
            isolationCapabilities: new JsonObject(),
            isolationMechanisms: ["preflight-only"],
            evidence: new JsonObject
            {
                ["readiness"] = readinessJson,
                ["resume"] = false,
            },
            attemptCount: 1);
    }

    internal static JsonObject OrderedDictionaryToJsonObject(IDictionary dict)
    {
        var obj = new JsonObject();
        foreach (DictionaryEntry entry in dict)
        {
            var key = Convert.ToString(entry.Key, CultureInfo.InvariantCulture) ?? string.Empty;
            obj[key] = ConvertDynamicToJsonNode(entry.Value);
        }

        return obj;
    }

    private static JsonNode? ConvertDynamicToJsonNode(object? value) => value switch
    {
        null => null,
        JsonNode node => node.DeepClone(),
        string s => JsonValue.Create(s),
        bool b => JsonValue.Create(b),
        int i => JsonValue.Create(i),
        long l => JsonValue.Create(l),
        double d => JsonValue.Create(d),
        IDictionary d => OrderedDictionaryToJsonObject(d),
        IEnumerable seq => new JsonArray(seq.Cast<object?>().Select(ConvertDynamicToJsonNode).ToArray()),
        _ => JsonValue.Create(Convert.ToString(value, CultureInfo.InvariantCulture)),
    };

    private static Dictionary<string, string> ToStringDictionary(IDictionary dict)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (DictionaryEntry entry in dict)
        {
            if (entry.Key is string key)
            {
                result[key] = Convert.ToString(entry.Value, CultureInfo.InvariantCulture) ?? string.Empty;
            }
        }

        return result;
    }

    private static string? TryResolveOnPath(string fileName)
    {
        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var segment in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmed = segment.Trim().Trim('"');
            if (string.IsNullOrWhiteSpace(trimmed)) continue;
            var candidate = Path.Combine(trimmed, fileName);
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    private static async Task<bool> WaitBoundedAsync(Task task, int timeoutMilliseconds)
    {
        if (task.IsCompleted)
        {
            return true;
        }

        var bounded = Math.Clamp(timeoutMilliseconds, 1, 5000);
        try
        {
            using var delayCts = new CancellationTokenSource();
            var completed = await Task.WhenAny(task, Task.Delay(bounded, delayCts.Token)).ConfigureAwait(false);
            if (completed == task)
            {
                await delayCts.CancelAsync().ConfigureAwait(false);
                return true;
            }

            return false;
        }
        catch
        {
            return task.IsCompleted;
        }
    }

    private static int? TryGetExitCode(OwnedProcessHandle process)
    {
        try { return process.ExitCode; } catch { return null; }
    }

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._+-]*$", RegexOptions.CultureInvariant)]
    private static partial Regex ExecutableNamePattern();

    [GeneratedRegex(@"^(?:opencode\s+)?v?2\.\d+\.\d+(?:[-+][\w.-]+)?$", RegexOptions.CultureInvariant)]
    private static partial Regex OpenCodeV2Pattern();

    [GeneratedRegex(@"(?i)\b(Get-Content|cat|sed|head|tail|bat|gc|type)\b[^;|\r\n]*", RegexOptions.CultureInvariant)]
    private static partial Regex ReadCommandPattern();
}
