using System.Text.RegularExpressions;
using Agentic.Evals;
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
    private static readonly string[] ModelDiscoveryUserVariables =
        ["HOME", "USERPROFILE", "APPDATA", "LOCALAPPDATA", "XDG_CONFIG_HOME", "XDG_DATA_HOME", "XDG_CACHE_HOME", "CODEX_HOME", "GH_CONFIG_DIR", "OPENCODE_CONFIG_DIR", "OPENCODE_CONFIG"];

    public static Dictionary<string, string> CreateModelDiscoveryEnvironment()
    {
        var env = ProbeEnvironment.CreateProbeEnvironment();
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

    [GeneratedRegex(@"^(?:opencode\s+)?v?2\.\d+\.\d+(?:[-+][\w.-]+)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OpenCodeV2Pattern();
}
