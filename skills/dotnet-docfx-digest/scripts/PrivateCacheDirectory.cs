using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;

namespace Agentic.Tooling.Execution;

/// <summary>
/// Ownership, ACL/mode, symlink, hard-link, and containment checks for private per-user cache directories and files.
/// Shared across repository tooling and vendored into skills that cache downloaded or compiled executables.
/// </summary>
internal static class PrivateCacheDirectory
{
    private static readonly Lazy<string> CachedUserTag = new(ResolveUserTag);
    private static readonly UTF8Encoding Utf8NoBom = new(false);
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(2);

    /// <summary>A stable, path-safe identifier for the current OS user so temp caches are never shared across accounts.</summary>
    public static string CurrentUserTag() => CachedUserTag.Value;

    /// <summary>Computes a user-scoped directory under the current temporary directory.</summary>
    public static string GetUserScopedTempDirectory(string prefix)
    {
        if (string.IsNullOrWhiteSpace(prefix))
        {
            throw new ArgumentException("Cache directory prefix is required.", nameof(prefix));
        }

        return Path.Combine(Path.GetTempPath(), $"{prefix}-{CurrentUserTag()}");
    }

    /// <summary>
    /// Creates <paramref name="directory"/> with private permissions if absent and verifies ownership, ACL/mode, and
    /// non-link status before returning. Throws <see cref="InvalidOperationException"/> when any check fails.
    /// </summary>
    public static async Task<string> EnsurePrivateDirectoryAsync(string directory, string description, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(directory) || !Path.IsPathFullyQualified(directory))
        {
            throw new InvalidOperationException($"{description} must be an absolute path: {directory}");
        }

        var normalized = NormalizeDirectoryPath(directory);
        if (!Directory.Exists(normalized) && !File.Exists(normalized))
        {
            if (OperatingSystem.IsWindows())
            {
                CreatePrivateWindowsDirectory(normalized);
            }
            else
            {
                CreatePrivateUnixDirectory(normalized);
            }
        }

        if (!await IsPrivatePathAsync(normalized, isDirectory: true, requirePrivateRead: true, token).ConfigureAwait(false))
        {
            throw new InvalidOperationException($"{description} failed ownership, ACL, or symlink checks: {normalized}");
        }

        return normalized;
    }

    /// <summary>Restricts an existing file to the current user (plus SYSTEM/Administrators on Windows).</summary>
    public static void SetPrivateFilePermissions(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            SetPrivateWindowsFileAcl(path);
        }
        else
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    /// <summary>Restricts an existing directory to the current user (0700 on Unix, protected ACL on Windows).</summary>
    public static void SetPrivateDirectoryPermissions(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            var ds = CreatePrivateWindowsDirectorySecurity();
            new DirectoryInfo(path).SetAccessControl(ds);
        }
        else
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    /// <summary>Writes text atomically with private file permissions applied before the target is replaced.</summary>
    public static void WritePrivateTextAtomic(string path, string content, Encoding? encoding = null)
    {
        var fullPath = Path.GetFullPath(path);
        var directory = Path.GetDirectoryName(fullPath)!;
        var tempPath = Path.Combine(directory, $".{Path.GetFileName(fullPath)}.{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(tempPath, content, encoding ?? Utf8NoBom);
            SetPrivateFilePermissions(tempPath);
            File.Move(tempPath, fullPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try { File.Delete(tempPath); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    System.Diagnostics.Debug.WriteLine(ex.Message);
                }
            }
        }
    }

    /// <summary>Returns true when <paramref name="path"/> is strictly contained within <paramref name="rootDirectory"/>.</summary>
    public static bool IsPathInsideDirectory(string path, string rootDirectory)
    {
        if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(rootDirectory)
            || !Path.IsPathFullyQualified(path) || !Path.IsPathFullyQualified(rootDirectory))
        {
            return false;
        }

        var fullRoot = NormalizeDirectoryPath(rootDirectory);
        var fullPath = NormalizeDirectoryPath(path);
        var comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        if (string.Equals(fullPath, fullRoot, comparison))
        {
            return false;
        }

        var prefix = fullRoot.EndsWith(Path.DirectorySeparatorChar) ? fullRoot : fullRoot + Path.DirectorySeparatorChar;
        return fullPath.StartsWith(prefix, comparison);
    }

    /// <summary>
    /// Verifies that <paramref name="path"/> exists, matches <paramref name="isDirectory"/>, is not a symlink or
    /// reparse point, is owned by the current user, has link count 1 (for files), and cannot be written (and when
    /// <paramref name="requirePrivateRead"/> is true, cannot be read) by other accounts: the ACL on Windows, the mode on Unix.
    /// </summary>
    public static async Task<bool> IsPrivatePathAsync(string path, bool isDirectory, bool requirePrivateRead, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        FileSystemInfo info = isDirectory ? new DirectoryInfo(path) : new FileInfo(path);
        if (!info.Exists) return false;
        if (((info.Attributes & FileAttributes.Directory) != 0) != isDirectory) return false;
        if ((info.Attributes & FileAttributes.ReparsePoint) != 0 || info.LinkTarget is not null) return false;

        if (OperatingSystem.IsWindows())
        {
            if (!isDirectory && WindowsLinkCount(path) != 1) return false;
            try { return TestPrivateWindowsAcl(path, isDirectory, requirePrivateRead); }
            catch { return false; }
        }

        return await TestPrivateUnixPathAsync(path, isDirectory, requirePrivateRead, token).ConfigureAwait(false);
    }

    /// <summary>
    /// Verifies containment under an already-verified <paramref name="verifiedRoot"/> and checks every intermediate
    /// directory segment plus <paramref name="path"/> itself for ownership, ACL/mode, non-link status, and link count 1.
    /// </summary>
    public static async Task<bool> IsPrivatePathTreeAsync(string path, string verifiedRoot, bool isDirectory, bool requirePrivateRead, CancellationToken token)
    {
        if (!IsPathInsideDirectory(path, verifiedRoot))
        {
            return false;
        }

        var normalizedRoot = NormalizeDirectoryPath(verifiedRoot);
        var normalizedPath = NormalizeDirectoryPath(path);
        var relative = Path.GetRelativePath(normalizedRoot, normalizedPath);
        var segments = relative.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0)
        {
            return false;
        }

        var current = normalizedRoot;
        for (var i = 0; i < segments.Length; i++)
        {
            current = Path.Combine(current, segments[i]);
            var segmentIsDirectory = i < segments.Length - 1 || isDirectory;
            if (!await IsPrivatePathAsync(current, segmentIsDirectory, requirePrivateRead, token).ConfigureAwait(false))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Returns the current Windows user SID or Unix UID string.</summary>
    public static async Task<string?> GetCurrentOwnerIdAsync(CancellationToken token)
    {
        if (OperatingSystem.IsWindows())
        {
            return WindowsIdentity.GetCurrent().User?.Value;
        }

        return await GetCurrentUnixUidAsync(token).ConfigureAwait(false);
    }

    internal static uint WindowsLinkCount(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            return 1;
        }

        // Attribute access only: unlike read access it does not conflict with a holder that opened the file with
        // FileShare.None, such as a build lock another process is holding while this one waits.
        using var handle = CreateFileW(path, FileReadAttributes, FileShareAll, IntPtr.Zero, OpenExisting, FileFlagOpenReparsePoint, IntPtr.Zero);
        return !handle.IsInvalid && GetFileInformationByHandle(handle, out var information) ? information.NumberOfLinks : 0;
    }

    /// <summary>
    /// Removes group and other write permission from <paramref name="path"/> and every directory between it and
    /// <paramref name="verifiedRoot"/>, for output the current user has just built under that private root, so the
    /// private-tree checks do not depend on the umask MSBuild ran with. It only removes permissions, never follows a
    /// link and changes nothing on Windows; callers still verify the tree afterwards.
    /// </summary>
    public static void RestrictBuiltOutputWrites(string path, string verifiedRoot)
    {
        if (OperatingSystem.IsWindows() || !IsPathInsideDirectory(path, verifiedRoot))
        {
            return;
        }

        var current = NormalizeDirectoryPath(verifiedRoot);
        var relative = Path.GetRelativePath(current, NormalizeDirectoryPath(path));
        foreach (var segment in relative.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, segment);
            if (!Path.Exists(current) || new FileInfo(current).LinkTarget is not null)
            {
                return;
            }

            var mode = File.GetUnixFileMode(current);
            var restricted = mode & ~(UnixFileMode.GroupWrite | UnixFileMode.OtherWrite);
            if (restricted != mode)
            {
                File.SetUnixFileMode(current, restricted);
            }
        }
    }

    private static string NormalizeDirectoryPath(string path)
    {
        var full = Path.GetFullPath(path);
        var trimmed = Path.TrimEndingDirectorySeparator(full);
        return trimmed.Length == 0 || trimmed.EndsWith(':') ? full : trimmed;
    }

    private static string ResolveUserTag()
    {
        if (OperatingSystem.IsWindows())
        {
            var sid = WindowsIdentity.GetCurrent().User?.Value
                ?? throw new InvalidOperationException("Current Windows user SID is unavailable.");
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sid)))[..12].ToLowerInvariant();
        }

        var uid = GetCurrentUnixUidAsync(CancellationToken.None).GetAwaiter().GetResult();
        if (!string.IsNullOrWhiteSpace(uid))
        {
            return $"u{uid}";
        }

        var user = Environment.UserName;
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(user)))[..12].ToLowerInvariant();
    }

    [SupportedOSPlatform("windows")]
    private static HashSet<string> GetWindowsTrustedSids(out string currentOwner)
    {
        currentOwner = WindowsIdentity.GetCurrent().User?.Value
            ?? throw new InvalidOperationException("Current Windows user SID is unavailable.");
        return new HashSet<string>(
        [
            currentOwner,
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null).Value,
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null).Value,
        ], StringComparer.OrdinalIgnoreCase);
    }

    [SupportedOSPlatform("windows")]
    private static DirectorySecurity CreatePrivateWindowsDirectorySecurity()
    {
        var trusted = GetWindowsTrustedSids(out _);
        var ds = new DirectorySecurity();
        ds.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        const InheritanceFlags inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        foreach (var sidValue in trusted)
        {
            ds.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(sidValue), FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
        }

        return ds;
    }

    [SupportedOSPlatform("windows")]
    private static void CreatePrivateWindowsDirectory(string directory)
    {
        var parent = Path.GetDirectoryName(directory);
        if (!string.IsNullOrWhiteSpace(parent) && !Directory.Exists(parent))
        {
            Directory.CreateDirectory(parent);
        }

        var ds = CreatePrivateWindowsDirectorySecurity();
        try
        {
            FileSystemAclExtensions.CreateDirectory(ds, directory);
        }
        catch (IOException) when (Directory.Exists(directory))
        {
            // A concurrent creator won the race; the caller validates ownership and ACLs right after.
        }
    }

    [UnsupportedOSPlatform("windows")]
    private static void CreatePrivateUnixDirectory(string directory)
    {
        const UnixFileMode mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        try
        {
            Directory.CreateDirectory(directory, mode);
            File.SetUnixFileMode(directory, mode);
        }
        catch (IOException) when (Directory.Exists(directory))
        {
            // A concurrent creator won the race; the caller validates ownership and mode right after.
        }
    }

    [SupportedOSPlatform("windows")]
    private static void SetPrivateWindowsFileAcl(string path)
    {
        var trusted = GetWindowsTrustedSids(out _);
        var fs = new FileSecurity();
        fs.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        foreach (var sidValue in trusted)
        {
            fs.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(sidValue), FileSystemRights.FullControl, AccessControlType.Allow));
        }

        new FileInfo(path).SetAccessControl(fs);
    }

    [SupportedOSPlatform("windows")]
    private static bool TestPrivateWindowsAcl(string path, bool isDirectory, bool requirePrivateRead)
    {
        var trusted = GetWindowsTrustedSids(out _);
        const long writeMask =
            (long)(FileSystemRights.WriteData |
                   FileSystemRights.AppendData |
                   FileSystemRights.WriteExtendedAttributes |
                   FileSystemRights.DeleteSubdirectoriesAndFiles |
                   FileSystemRights.WriteAttributes |
                   FileSystemRights.Delete |
                   FileSystemRights.ChangePermissions |
                   FileSystemRights.TakeOwnership)
            | 0x10000000L | 0x40000000L;

        // ReadData is also ListDirectory; GENERIC_READ is 0x80000000. Attribute and permission reads reveal no content.
        const long readMask = (long)(FileSystemRights.ReadData | FileSystemRights.ReadExtendedAttributes) | 0x80000000L;
        var forbidden = requirePrivateRead ? writeMask | readMask : writeMask;

        FileSystemSecurity acl = isDirectory
            ? new DirectoryInfo(path).GetAccessControl()
            : new FileInfo(path).GetAccessControl();
        var owner = acl.GetOwner(typeof(SecurityIdentifier))?.Value;
        // An elevated administrator token gives new objects BUILTIN\Administrators as their owner, not the user. Only an
        // account that holds that group (or SYSTEM) can create such an object, and both are already trusted below, so
        // another unprivileged account still cannot plant or own the path.
        if (owner is null || !trusted.Contains(owner)) return false;

        foreach (FileSystemAccessRule rule in acl.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier)))
        {
            if (rule.AccessControlType != AccessControlType.Allow) continue;
            var sid = rule.IdentityReference.Value;
            if (trusted.Contains(sid)) continue;
            if (string.Equals(sid, "S-1-3-0", StringComparison.OrdinalIgnoreCase) && (rule.PropagationFlags & PropagationFlags.InheritOnly) != 0) continue;
            if (((long)rule.FileSystemRights & forbidden) != 0) return false;
        }

        return true;
    }

    private static async Task<bool> TestPrivateUnixPathAsync(string path, bool isDirectory, bool requirePrivateRead, CancellationToken token)
    {
        var uid = await GetCurrentUnixUidAsync(token).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(uid)) return false;
        string[] statArgs = OperatingSystem.IsMacOS() ? ["-f", "%u %l %p", path] : ["-c", "%u %h %f", "--", path];
        var meta = await RunUnixProbeAsync("stat", statArgs, token).ConfigureAwait(false);
        if (meta is null) return false;
        var match = Regex.Match(meta, @"\A(\d+) (\d+) ([0-9a-fA-F]+)\z", RegexOptions.None, RegexTimeout);
        if (!match.Success) return false;
        var owner = match.Groups[1].Value;
        var links = int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
        var mode = Convert.ToInt32(match.Groups[3].Value, OperatingSystem.IsMacOS() ? 8 : 16);
        var forbiddenBits = requirePrivateRead ? 63 : 18; // 0o077 vs 0o022 (group/other write)
        return string.Equals(owner, uid, StringComparison.Ordinal)
            && (mode & forbiddenBits) == 0
            && (isDirectory || ((mode & 0xF000) == 0x8000 && links == 1));
    }

    private static async Task<string?> GetCurrentUnixUidAsync(CancellationToken token)
    {
        try
        {
            return PosixGetEuid().ToString(CultureInfo.InvariantCulture);
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException)
        {
            return await RunUnixProbeAsync("id", ["-u"], token).ConfigureAwait(false);
        }
    }

    private static async Task<string?> RunUnixProbeAsync(string exe, string[] args, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(token);
        probeCts.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = ExecutableResolver.Resolve(exe),
#pragma warning disable S5443 // Read-only Unix stat/id probe writes no files; uses an existing neutral working directory to avoid holding caller directories open.
                WorkingDirectory = Path.GetTempPath(),
#pragma warning restore S5443
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            foreach (var arg in args)
            {
                startInfo.ArgumentList.Add(arg);
            }

            using var process = Process.Start(startInfo);
            if (process is null) return null;
            process.StandardInput.Close();
            var outputTask = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
            var errorTask = process.StandardError.ReadToEndAsync(CancellationToken.None);
            try
            {
                await process.WaitForExitAsync(probeCts.Token).ConfigureAwait(false);
                await Task.WhenAll(outputTask, errorTask).WaitAsync(TimeSpan.FromSeconds(5), probeCts.Token).ConfigureAwait(false);
                return process.ExitCode == 0 ? (await outputTask.ConfigureAwait(false)).Trim() : null;
            }
            catch
            {
                try { process.Kill(entireProcessTree: true); }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or AggregateException or NotSupportedException)
                {
                    System.Diagnostics.Debug.WriteLine(ex.Message);
                }
                throw;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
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

    private const uint FileReadAttributes = 0x80;
    private const uint FileShareAll = 0x7;
    private const uint OpenExisting = 3;
    private const uint FileFlagOpenReparsePoint = 0x00200000;

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFileW(string fileName, uint desiredAccess, uint shareMode, IntPtr securityAttributes, uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

    [DllImport("libc", EntryPoint = "geteuid")]
    private static extern uint PosixGetEuid();
}
