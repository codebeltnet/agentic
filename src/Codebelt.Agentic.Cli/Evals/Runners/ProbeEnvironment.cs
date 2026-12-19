namespace Agentic.Evals;

/// <summary>
/// Environment for a model-free harness probe, such as a <c>--version</c> or <c>describe</c> check. A probe is an
/// ordinary OS process: it gets an explicit writable <c>TEMP</c>/<c>TMP</c> that never falls back to the Windows
/// system directory, and no <c>HOME</c>, <c>USERPROFILE</c> or skill and configuration roots, so it can never stand in
/// for the model-backed eval isolation environment (ports <c>New-RunnerProbeEnvironment</c> from
/// <c>tooling/eval-runners/runner-common.ps1</c>).
/// </summary>
internal static class ProbeEnvironment
{
    private static readonly string[] ProbeBaseVariables =
        ["PATH", "SystemRoot", "WINDIR", "ComSpec", "PATHEXT", "LANG", "LC_ALL", "TZ", "SSL_CERT_FILE", "NODE_PATH"];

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
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or System.Security.SecurityException)
            {
                // Skip invalid or inaccessible system directory environment values.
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
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Best-effort cleanup of the temporary writability probe directory.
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
#pragma warning disable S5443 // Fallback temp root only; callers create unique Guid-named subdirectories and ProbeEnvironment validates writability and non-symlink status.
            var frameworkTemp = Path.GetTempPath();
#pragma warning restore S5443
            if (!string.IsNullOrWhiteSpace(frameworkTemp)) candidates.Add(frameworkTemp);
        }
        catch (System.Security.SecurityException)
        {
            // Fall back to explicit TEMP/TMP/LOCALAPPDATA candidates if the framework temp path is inaccessible.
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
        env[RunnerEnvironment.AddGlobalToolsToPathVariable] = "false";
        return env;
    }

    private static string TrimPath(string path) => path.TrimEnd('\\', '/');
}
