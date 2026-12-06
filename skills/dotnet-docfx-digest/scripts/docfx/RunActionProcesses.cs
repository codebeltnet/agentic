using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;
using static PsValue;

internal sealed record RunActionProcessResult(int ExitCode, string StdOut, string StdErr, bool TimedOut);

/// <summary>Child processes of the run-action generator: each one owns its tree and drains both streams.</summary>
internal static class RunActionProcesses
{
    public static RunActionProcessResult Run(
        string fileName,
        IEnumerable<string> arguments,
        string? workingDirectory,
        TimeSpan? timeout,
        IReadOnlyDictionary<string, string>? environment = null)
    {
        var startInfo = new ProcessStartInfo(fileName)
        {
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

        if (workingDirectory is not null)
        {
            startInfo.WorkingDirectory = workingDirectory;
        }

        if (environment is not null)
        {
            foreach (var (key, value) in environment)
            {
                startInfo.Environment[key] = value;
            }
        }

        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException($"Could not start {fileName}.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        var timedOut = false;
        if (timeout is { } limit)
        {
            if (!process.WaitForExit(limit))
            {
                timedOut = true;
                DocfxProcessRunner.TryKillProcess(process);
                process.WaitForExit(5000);
            }
        }
        else
        {
            process.WaitForExit();
        }

        // Descendants can keep the pipes open after the owned process exits; bound the drain.
        Task.WhenAll(stdout, stderr).Wait(TimeSpan.FromSeconds(5));
        return new RunActionProcessResult(
            timedOut ? 124 : process.ExitCode,
            stdout.IsCompletedSuccessfully ? stdout.Result : string.Empty,
            stderr.IsCompletedSuccessfully ? stderr.Result : string.Empty,
            timedOut);
    }

    public static string? FindExecutable(string name)
    {
        var extensions = OperatingSystem.IsWindows()
            ? (Environment.GetEnvironmentVariable("PATHEXT") ?? ".EXE;.CMD;.BAT").Split(';', StringSplitOptions.RemoveEmptyEntries)
            : [string.Empty];
        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var extension in extensions)
            {
                var candidate = Path.Combine(directory.Trim('"'), name + extension);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }

        return null;
    }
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
        owner = CurrentOwner();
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
            if (!directory && WindowsLinkCount(path) != 1)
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
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        foreach (var file in files)
        {
            if (File.Exists(file))
            {
                File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
        }
    }

    private static uint WindowsLinkCount(string path)
    {
        try
        {
            using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return GetFileInformationByHandle(handle, out var information) ? information.NumberOfLinks : 0;
        }
        catch (Exception)
        {
            return 0;
        }
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)] // FILETIME is two DWORDs: no 8-byte alignment.
    private struct ByHandleFileInformation
    {
        public uint FileAttributes;
        public long CreationTime;
        public long LastAccessTime;
        public long LastWriteTime;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out ByHandleFileInformation information);

    private static string? CurrentOwner()
    {
        if (OperatingSystem.IsWindows())
        {
            return WindowsIdentity.GetCurrent().User?.Value;
        }

        var result = RunActionProcesses.Run("id", ["-u"], null, TimeSpan.FromSeconds(10));
        return result.ExitCode == 0 ? result.StdOut.Trim() : null;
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
/// skill. It is built once per source revision into a shared temp cache and then executed as an assembly.
/// </summary>
internal sealed class RunActionSampleTools(string sourcePath, string? prebuiltAssembly, IReadOnlyDictionary<string, string>? environment)
{
    private string? _assembly = prebuiltAssembly;

    public JsonNode? ResolveEngine()
    {
        var args = new List<string> { "resolve-engine", "--max-age-minutes", "60", "--quiet", "--no-heartbeat" };
        var url = environment is not null && environment.TryGetValue("CSRUN_RELEASE_API_URL", out var configured) && configured.Length > 0
            ? configured
            : Environment.GetEnvironmentVariable("CSRUN_RELEASE_API_URL");
        if (!string.IsNullOrEmpty(url))
        {
            args.AddRange(["--release-api-url", url]);
        }

        return PsJson.Parse(Invoke(args));
    }

    public JsonNode? Pair(string manifestJson, string image, string? enginePath = null)
    {
        var temp = Path.Combine(Path.GetTempPath(), "csrun-manifest-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            File.WriteAllText(temp, manifestJson, new UTF8Encoding(false));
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

    private string Invoke(IReadOnlyList<string> arguments)
    {
        var result = RunActionProcesses.Run("dotnet", [Assembly(), .. arguments], null, null, environment);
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
        var cacheRoot = Path.Combine(Path.GetTempPath(), "docfx-digest-sample-tools", key);
        var cached = FindAssembly(cacheRoot);
        if (cached is not null)
        {
            return _assembly = cached;
        }

        var staging = cacheRoot + ".staging-" + Guid.NewGuid().ToString("N");
        try
        {
            var build = RunActionProcesses.Run("dotnet", ["build", sourcePath, "--artifacts-path", staging, "--nologo", "-v", "quiet"], null, TimeSpan.FromMinutes(10), environment);
            if (build.ExitCode != 0)
            {
                throw new InvalidOperationException($"sample-tools.cs build exited {build.ExitCode}.");
            }

            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(cacheRoot)!);
                Directory.Move(staging, cacheRoot);
            }
            catch (IOException)
            {
                // Another generator published the same revision first; use theirs.
            }

            return _assembly = FindAssembly(cacheRoot) ?? FindAssembly(staging)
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

    private static string? FindAssembly(string root) =>
        Directory.Exists(root)
            ? Directory.EnumerateFiles(root, "sample-tools.dll", SearchOption.AllDirectories)
                .Where(path => Regex.IsMatch(path, @"[\\/]bin[\\/]"))
                .Order(StringComparer.Ordinal)
                .FirstOrDefault()
            : null;
}
