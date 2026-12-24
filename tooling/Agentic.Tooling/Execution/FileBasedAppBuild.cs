using System.Security.Cryptography;
using System.Text;

namespace Agentic.Tooling.Execution;

/// <summary>A file-based app could not be built; <see cref="Exception.Message"/> carries the build output.</summary>
internal sealed class FileBasedAppBuildException(string message) : Exception(message);

/// <summary>
/// Builds a file-based app (<c>dotnet build app.cs</c>) once and returns its assembly, so callers start it with
/// <c>dotnet &lt;assembly&gt;</c> instead of paying for <c>dotnet run --file</c> on every call. Each source path has a
/// stable artifacts directory under a private, user-owned temporary cache directory verified by
/// <see cref="PrivateCacheDirectory"/>. When the build inputs can be established from the entry file and its explicit
/// <c>#:include</c> files, an unchanged content hash of those files and the SDK version skips MSBuild altogether;
/// otherwise MSBuild's incremental build decides. The assembly is the exact <c>TargetPath</c> that build reported,
/// strictly contained inside the private artifacts directory and verified for ownership, ACL/mode, and non-link status
/// before reuse. Only a build artifact is reused, never a result. A lock file serializes builds of one source across
/// processes.
/// </summary>
internal static class FileBasedAppBuild
{
    private static readonly TimeSpan LockRetry = TimeSpan.FromMilliseconds(100);

    private static readonly string[] AmbientConfiguration =
        ["Directory.Build.props", "Directory.Build.targets", "Directory.Packages.props", "Directory.Build.rsp", "msbuild.rsp", "global.json", "NuGet.Config"];

    private static readonly Lazy<Task<string>> SdkVersion = new(ReadSdkVersionAsync);

    internal static Task<string> GetSdkVersionAsync() => SdkVersion.Value;

    public static string DefaultCacheRoot => PrivateCacheDirectory.GetUserScopedTempDirectory("agentic-file-based-apps");

    public static async Task<string> BuildAsync(string source, Action<string> onLine, TimeSpan? timeout, CancellationToken cancellationToken, string? cacheRoot = null)
    {
        var fullSource = Path.GetFullPath(source);
        if (!File.Exists(fullSource))
        {
            throw new FileBasedAppBuildException($"File-based app source '{fullSource}' does not exist.");
        }

        var root = await PrivateCacheDirectory.EnsurePrivateDirectoryAsync(
            cacheRoot ?? DefaultCacheRoot,
            "File-based app build cache directory",
            cancellationToken).ConfigureAwait(false);
        var identity = OperatingSystem.IsWindows() ? fullSource.ToUpperInvariant() : fullSource;
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)))[..16].ToLowerInvariant();
        var artifacts = Path.Combine(root, $"{Path.GetFileNameWithoutExtension(fullSource)}-{key}");

        var name = Path.GetFileNameWithoutExtension(fullSource);
        var inputs = InputKey(fullSource, await SdkVersion.Value.ConfigureAwait(false));
        var stamp = artifacts + ".inputs";
        var lockPath = artifacts + ".lock";
        if ((File.Exists(lockPath) || Directory.Exists(lockPath))
            && !await PrivateCacheDirectory.IsPrivatePathAsync(lockPath, isDirectory: false, requirePrivateRead: true, cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidOperationException($"File-based app build lock failed ownership, ACL, or symlink checks: {lockPath}");
        }

        await using var buildLock = await AcquireLockAsync(lockPath, cancellationToken).ConfigureAwait(false);
        PrivateCacheDirectory.SetPrivateFilePermissions(lockPath);

        if ((Directory.Exists(artifacts) || File.Exists(artifacts))
            && !await PrivateCacheDirectory.IsPrivatePathAsync(artifacts, isDirectory: true, requirePrivateRead: false, cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidOperationException($"File-based app artifacts directory failed ownership, ACL, or symlink checks: {artifacts}");
        }

        if (inputs is not null
            && await PrivateCacheDirectory.IsPrivatePathAsync(stamp, isDirectory: false, requirePrivateRead: true, cancellationToken).ConfigureAwait(false)
            && StampedAssembly(await File.ReadAllTextAsync(stamp, cancellationToken).ConfigureAwait(false), inputs, name, artifacts) is { } unchanged
            && await IsVerifiedBuiltAssemblyAsync(unchanged, name, artifacts, root, cancellationToken).ConfigureAwait(false))
        {
            return unchanged;
        }

        // A build that fails or is interrupted must not leave a stamp that vouches for the previous output.
        if (File.Exists(stamp) || Directory.Exists(stamp))
        {
            if (!await PrivateCacheDirectory.IsPrivatePathAsync(stamp, isDirectory: false, requirePrivateRead: true, cancellationToken).ConfigureAwait(false))
            {
                throw new InvalidOperationException($"File-based app build stamp failed ownership, ACL, or symlink checks: {stamp}");
            }

            File.Delete(stamp);
        }

        string? targetPath = null;
        var outcome = await ChildProcess.RunAsync(
            new ChildProcessRequest(
                "dotnet",
                // -t:Build keeps the build running; -getProperty then prints the TargetPath of exactly this build as the last stdout line.
                ["build", fullSource, "--artifacts-path", artifacts, "--nologo", "-v", "quiet", "-t:Build", "-getProperty:TargetPath"],
                Path.GetDirectoryName(fullSource)!,
                new Dictionary<string, string> { ["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1", ["DOTNET_NOLOGO"] = "1", ["MSBUILDDISABLENODEREUSE"] = "1" },
                timeout),
            (line, isStderr) =>
            {
                if (!isStderr && line.Trim() is { Length: > 0 } trimmed)
                {
                    targetPath = trimmed;
                }

                onLine(line);
            },
            onStarted: null,
            cancellationToken).ConfigureAwait(false);
        if (outcome.Cancelled)
        {
            throw new OperationCanceledException(cancellationToken);
        }

        if (outcome.TimedOut || outcome.ExitCode != 0)
        {
            var reason = outcome.TimedOut ? "timed out" : $"failed with exit {outcome.ExitCode}";
            throw new FileBasedAppBuildException($"dotnet build {fullSource} {reason}.");
        }

        var assembly = IsAssembly(targetPath, name, artifacts) ? targetPath!
            : throw new FileBasedAppBuildException($"dotnet build {fullSource} reported no runnable '{name}.dll' inside '{artifacts}' (TargetPath: '{targetPath}').");
        PrivateCacheDirectory.RestrictBuiltOutputWrites(assembly, root);
        PrivateCacheDirectory.RestrictBuiltOutputWrites(Path.Combine(Path.GetDirectoryName(assembly)!, name + ".runtimeconfig.json"), root);
        if (!await IsVerifiedBuiltAssemblyAsync(assembly, name, artifacts, root, cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidOperationException($"Built file-based app assembly failed ownership, ACL, or symlink checks: {assembly}");
        }

        if (inputs is not null)
        {
            PrivateCacheDirectory.WritePrivateTextAtomic(stamp, inputs + TargetPrefix + assembly + "\n");
        }

        return assembly;
    }

    /// <summary>
    /// The content key of a file-based app's build inputs: the SDK version, the entry file and every explicit
    /// <c>#:include</c> file. Null when the inputs cannot be established that way: ambient MSBuild configuration in an
    /// ancestor directory, MSBuild expressions, globbed or missing includes, or directives such as <c>#:project</c>.
    /// </summary>
    internal static string? InputKey(string source, string sdkVersion)
    {
        var directory = Path.GetDirectoryName(source)!;
        for (var ancestor = new DirectoryInfo(directory); ancestor is not null; ancestor = ancestor.Parent)
        {
            if (AmbientConfiguration.Any(file => File.Exists(Path.Combine(ancestor.FullName, file))))
            {
                return null;
            }
        }

        var includes = new SortedSet<string>(StringComparer.Ordinal);
        var header = true;
        var blockCommentHeader = false;
        foreach (var line in File.ReadLines(source))
        {
            var trimmed = line.Trim();
            if (!header)
            {
                if (blockCommentHeader && trimmed.StartsWith("#:", StringComparison.Ordinal))
                {
                    return null;
                }

                continue;
            }

            if (trimmed.Length == 0 || trimmed.StartsWith("//", StringComparison.Ordinal) || trimmed.StartsWith("#!", StringComparison.Ordinal))
            {
                continue;
            }

            if (!trimmed.StartsWith("#:", StringComparison.Ordinal))
            {
                header = false;
                blockCommentHeader = trimmed.StartsWith("/*", StringComparison.Ordinal);
                if (!blockCommentHeader)
                {
                    break;
                }

                continue;
            }

            if (trimmed.Contains("$(", StringComparison.Ordinal) || trimmed.Contains("@(", StringComparison.Ordinal) || trimmed.Contains("%(", StringComparison.Ordinal))
            {
                return null;
            }

            var space = trimmed.IndexOfAny([' ', '\t']);
            var directive = space < 0 ? trimmed[2..] : trimmed[2..space];
            var value = space < 0 ? string.Empty : trimmed[(space + 1)..].Trim().Trim('"', '\'');
            if (directive is "property" or "package" or "sdk" && value.Length > 0)
            {
                continue;
            }

            if (directive != "include" || value.Length == 0 || value.IndexOfAny(['*', '?', ';']) >= 0)
            {
                return null;
            }

            var included = Path.GetFullPath(Path.Combine(directory, value));
            if (!File.Exists(included))
            {
                return null;
            }

            includes.Add(Path.GetRelativePath(directory, included).Replace('\\', '/'));
        }

        var key = new StringBuilder().Append("sdk ").Append(sdkVersion).Append('\n').Append(". ").Append(Hash(source)).Append('\n');
        foreach (var include in includes)
        {
            key.Append(include).Append(' ').Append(Hash(Path.Combine(directory, include))).Append('\n');
        }

        return key.ToString();
    }

    private static string Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private const string TargetPrefix = "target ";

    /// <summary>The assembly a stamp recorded for exactly these inputs, or null when the stamp vouches for nothing usable.</summary>
    internal static string? StampedAssembly(string stamp, string inputs, string name, string? artifactsDirectory = null)
    {
        if (!stamp.StartsWith(inputs, StringComparison.Ordinal) || !stamp.AsSpan(inputs.Length).StartsWith(TargetPrefix, StringComparison.Ordinal))
        {
            return null;
        }

        var assembly = stamp[(inputs.Length + TargetPrefix.Length)..].TrimEnd('\n', '\r');
        return assembly.Contains('\n', StringComparison.Ordinal) || !IsAssembly(assembly, name, artifactsDirectory) ? null : assembly;
    }

    private static bool IsAssembly(string? path, string name, string? artifactsDirectory) =>
        path is not null
        && Path.IsPathFullyQualified(path)
        && (artifactsDirectory is null || PrivateCacheDirectory.IsPathInsideDirectory(path, artifactsDirectory))
        && string.Equals(Path.GetFileName(path), name + ".dll", StringComparison.OrdinalIgnoreCase)
        && File.Exists(path)
        && File.Exists(Path.Combine(Path.GetDirectoryName(path)!, name + ".runtimeconfig.json"));

    private static async Task<bool> IsVerifiedBuiltAssemblyAsync(string assembly, string name, string artifactsDirectory, string verifiedRoot, CancellationToken cancellationToken)
    {
        if (!PrivateCacheDirectory.IsPathInsideDirectory(assembly, artifactsDirectory))
        {
            return false;
        }

        var runtimeConfig = Path.Combine(Path.GetDirectoryName(assembly)!, name + ".runtimeconfig.json");
        return await PrivateCacheDirectory.IsPrivatePathTreeAsync(assembly, verifiedRoot, isDirectory: false, requirePrivateRead: false, cancellationToken).ConfigureAwait(false)
            && await PrivateCacheDirectory.IsPrivatePathAsync(runtimeConfig, isDirectory: false, requirePrivateRead: false, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<string> ReadSdkVersionAsync()
    {
        var version = new StringBuilder();
        var outcome = await ChildProcess.RunAsync(
            new ChildProcessRequest("dotnet", ["--version"], Path.GetTempPath(), new Dictionary<string, string> { ["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1", ["DOTNET_NOLOGO"] = "1" }, TimeSpan.FromSeconds(60)),
            (line, isStderr) =>
            {
                if (!isStderr && version.Length == 0)
                {
                    version.Append(line.Trim());
                }
            },
            onStarted: null,
            CancellationToken.None).ConfigureAwait(false);

        // An unknown version only costs reuse: the key then never matches a stamp written with a known one.
        return outcome.ExitCode == 0 && version.Length > 0 ? version.ToString() : "unknown-" + Guid.NewGuid().ToString("N");
    }

    private static async Task<FileStream> AcquireLockAsync(string path, CancellationToken cancellationToken)
    {
        while (true)
        {
            try
            {
                // The lock file stays in place: deleting it on close would let two waiters lock different files on Unix.
                return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException)
            {
                // Another process is building the same source; MSBuild then finds it up to date.
                await Task.Delay(LockRetry, cancellationToken).ConfigureAwait(false);
            }
        }
    }
}
