using System.Text.RegularExpressions;
using Agentic.Tooling.Execution;

namespace Agentic.Tooling.Evals;

/// <summary>A resolved external CLI command, including any wrapper prefix for script shims.</summary>
internal sealed record ExternalCommandInfo(string FileName, IReadOnlyList<string> Prefix, string Source);

/// <summary>
/// Model-free harness probe environment, temp-root resolution, external command lookup, and version parsing.
/// Distinct from model-backed eval isolation environments: carries an explicit writable scratch <c>TEMP</c>/<c>TMP</c>
/// (never falling back to <c>%WINDIR%</c>) and no ambient <c>HOME</c>/<c>USERPROFILE</c>/skill config.
/// </summary>
internal static partial class EvalProbeEnvironment
{
    private static readonly string[] ProbeBaseVariables =
        ["PATH", "SystemRoot", "WINDIR", "ComSpec", "PATHEXT", "LANG", "LC_ALL", "TZ", "SSL_CERT_FILE", "NODE_PATH"];

    private static readonly string[] ModelDiscoveryUserVariables =
        ["HOME", "USERPROFILE", "APPDATA", "LOCALAPPDATA", "XDG_CONFIG_HOME", "XDG_DATA_HOME", "XDG_CACHE_HOME", "CODEX_HOME", "GH_CONFIG_DIR", "OPENCODE_CONFIG_DIR", "OPENCODE_CONFIG"];

    public static HashSet<string> GetSystemDirectorySet()
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string?[] folders =
        [
            Environment.GetEnvironmentVariable("WINDIR"),
            Environment.GetEnvironmentVariable("SystemRoot"),
            Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            Environment.GetFolderPath(Environment.SpecialFolder.System),
            Environment.GetFolderPath(Environment.SpecialFolder.SystemX86),
        ];

        foreach (var folder in folders)
        {
            if (string.IsNullOrWhiteSpace(folder)) continue;
            try
            {
                set.Add(TrimPath(Path.GetFullPath(folder)));
            }
            catch
            {
            }
        }

        return set;
    }

    public static bool IsSystemDirectory(string? path, HashSet<string>? systemDirectories = null)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        try
        {
            var full = TrimPath(Path.GetFullPath(path));
            return (systemDirectories ?? GetSystemDirectorySet()).Contains(full);
        }
        catch
        {
            return false;
        }
    }

    public static bool IsDirectoryWritable(string path)
    {
        try
        {
            if (!Directory.Exists(path))
            {
                Directory.CreateDirectory(path);
            }

            var probe = Path.Combine(path, ".agentic-writable-probe-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(probe);
            try
            {
                Directory.Delete(probe, recursive: true);
            }
            catch
            {
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    public static string ResolveProbeTempRoot()
    {
        var systemDirectories = GetSystemDirectorySet();
        var candidates = new List<string>();
        foreach (var name in new[] { "TEMP", "TMP" })
        {
            var value = Environment.GetEnvironmentVariable(name);
            if (!string.IsNullOrWhiteSpace(value)) candidates.Add(value);
        }

        var localAppData = Environment.GetEnvironmentVariable("LOCALAPPDATA");
        if (!string.IsNullOrWhiteSpace(localAppData))
        {
            candidates.Add(Path.Combine(localAppData, "Temp"));
        }

        try
        {
            var frameworkTemp = Path.GetTempPath();
            if (!string.IsNullOrWhiteSpace(frameworkTemp)) candidates.Add(frameworkTemp);
        }
        catch
        {
        }

        foreach (var candidate in candidates)
        {
            if (string.IsNullOrWhiteSpace(candidate)) continue;
            string full;
            try
            {
                full = Path.GetFullPath(candidate);
            }
            catch
            {
                continue;
            }

            if (systemDirectories.Contains(TrimPath(full))) continue;
            if (IsDirectoryWritable(full)) return full;
        }

        throw new InvalidOperationException(
            "Unable to resolve a writable model-free probe temporary directory from TEMP, TMP, or LOCALAPPDATA. A model-free harness probe must not require write access to the Windows system directory.");
    }

    public static Dictionary<string, string> CreateProbeEnvironment()
    {
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in ProbeBaseVariables)
        {
            var value = Environment.GetEnvironmentVariable(name);
            if (!string.IsNullOrWhiteSpace(value))
            {
                env[name] = value;
            }
        }

        var probeTemp = ResolveProbeTempRoot();
        env["TEMP"] = probeTemp;
        env["TMP"] = probeTemp;
        env["CI"] = "1";
        env["NO_COLOR"] = "1";
        return env;
    }

    public static Dictionary<string, string> CreateModelDiscoveryEnvironment()
    {
        var env = CreateProbeEnvironment();
        foreach (var name in ModelDiscoveryUserVariables)
        {
            var value = Environment.GetEnvironmentVariable(name);
            if (!string.IsNullOrWhiteSpace(value))
            {
                env[name] = value;
            }
        }

        return env;
    }

    public static ExternalCommandInfo? ResolveExternalCommand(string name, string? pathOverride = null, string? pwshPathOverride = null)
    {
        if (string.Equals(name, "pwsh", StringComparison.OrdinalIgnoreCase))
        {
            var shell = ResolvePwshPath(pathOverride, pwshPathOverride);
            return shell is null ? null : new ExternalCommandInfo(shell, [], shell);
        }

        var source = FindOnPath(name, pathOverride);
        if (source is null)
        {
            return null;
        }

        var ext = Path.GetExtension(source).ToLowerInvariant();
        if (ext == ".ps1")
        {
            var shell = ResolvePwshPath(pathOverride, pwshPathOverride)
                ?? throw new InvalidOperationException($"Cannot invoke PowerShell shim '{source}' because pwsh is unavailable.");
            return new ExternalCommandInfo(shell, ["-NoProfile", "-NonInteractive", "-File", source], source);
        }

        if (OperatingSystem.IsWindows() && ext is ".cmd" or ".bat")
        {
            var comspec = Environment.GetEnvironmentVariable("ComSpec");
            var cmd = !string.IsNullOrWhiteSpace(comspec) && File.Exists(comspec) ? comspec : ExecutableResolver.Resolve("cmd.exe");
            return new ExternalCommandInfo(cmd, ["/d", "/c", source], source);
        }

        return new ExternalCommandInfo(source, [], source);
    }

    public static bool IsOpenCodeV2Version(string? version) =>
        !string.IsNullOrWhiteSpace(version) && OpenCodeV2Pattern().IsMatch(version.Trim());

    private static string? ResolvePwshPath(string? pathOverride, string? pwshPathOverride)
    {
        if (!string.IsNullOrWhiteSpace(pwshPathOverride) && File.Exists(pwshPathOverride))
        {
            return Path.GetFullPath(pwshPathOverride);
        }

        var fromPath = FindOnPath("pwsh", pathOverride);
        if (fromPath is not null)
        {
            return fromPath;
        }

        try
        {
            return ExecutableResolver.Resolve("pwsh");
        }
        catch (FileNotFoundException)
        {
            return null;
        }
    }

    private static string? FindOnPath(string name, string? pathOverride)
    {
        if (Path.IsPathRooted(name) || name.Contains(Path.DirectorySeparatorChar) || name.Contains(Path.AltDirectorySeparatorChar))
        {
            var full = Path.GetFullPath(name);
            return File.Exists(full) ? full : null;
        }

        var pathEnv = pathOverride ?? Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        string[] candidateNames;
        if (Path.HasExtension(name))
        {
            candidateNames = [name];
        }
        else if (OperatingSystem.IsWindows())
        {
            var pathext = (Environment.GetEnvironmentVariable("PATHEXT") ?? ".COM;.EXE;.BAT;.CMD")
                .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var list = new List<string> { name };
            foreach (var ext in pathext)
            {
                list.Add(name + ext);
            }

            foreach (var extra in new[] { ".ps1", ".cmd", ".exe" })
            {
                if (!list.Contains(name + extra, StringComparer.OrdinalIgnoreCase))
                {
                    list.Add(name + extra);
                }
            }

            candidateNames = [.. list];
        }
        else
        {
            candidateNames = [name, name + ".ps1", name + ".sh"];
        }

        foreach (var rawDir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var dir = rawDir.Trim().Trim('"');
            if (string.IsNullOrEmpty(dir)) continue;
            foreach (var candidateName in candidateNames)
            {
                var candidate = Path.Combine(dir, candidateName);
                if (File.Exists(candidate))
                {
                    return Path.GetFullPath(candidate);
                }
            }
        }

        return null;
    }

    private static string TrimPath(string path) => path.TrimEnd('\\', '/');

    [GeneratedRegex(@"^(?:opencode\s+)?v?2\.\d+\.\d+(?:[-+][\w.-]+)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OpenCodeV2Pattern();
}
