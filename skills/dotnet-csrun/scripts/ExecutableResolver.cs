namespace Agentic.Tooling.Execution;

/// <summary>
/// Resolves a command name against <c>PATH</c> (and <c>PATHEXT</c> on Windows). The Windows owned-process launcher
/// calls <c>CreateProcessW</c> with an explicit application name, which performs no search of its own.
/// </summary>
internal static class ExecutableResolver
{
    public static string Resolve(string command)
    {
        if (Path.IsPathRooted(command) || command.Contains(Path.DirectorySeparatorChar) || command.Contains(Path.AltDirectorySeparatorChar))
        {
            var full = Path.GetFullPath(command);
            return File.Exists(full) ? full : throw new FileNotFoundException($"Executable '{command}' was not found.", full);
        }

        var extensions = OperatingSystem.IsWindows()
            ? (Environment.GetEnvironmentVariable("PATHEXT") ?? ".EXE;.CMD;.BAT").Split(';', StringSplitOptions.RemoveEmptyEntries)
            : [];
        var candidates = Path.HasExtension(command) || extensions.Length == 0 ? [command] : extensions.Select(e => command + e).Prepend(command);
        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var candidate in candidates)
            {
                var path = Path.Combine(directory.Trim('"'), candidate);
                if (File.Exists(path) && (OperatingSystem.IsWindows() ? Path.HasExtension(path) : true))
                {
                    return path;
                }
            }
        }

        throw new FileNotFoundException($"Executable '{command}' was not found on PATH.");
    }
}
