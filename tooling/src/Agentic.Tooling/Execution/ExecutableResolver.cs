using System.Diagnostics;

namespace Agentic.Tooling.Execution;

/// <summary>
/// Resolves a command name to the executable file a child process will start. The Windows owned-process launcher
/// calls <c>CreateProcessW</c> with an explicit application name, which performs no search of its own, so the search
/// happens here: against <c>PATH</c>, and on Windows with the <c>PATHEXT</c> extensions that launcher can start.
/// </summary>
internal static class ExecutableResolver
{
    private const UnixFileMode ExecuteBits = UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;

    // CreateProcessW starts .exe and .com files; the owned-process launcher runs .cmd and .bat through cmd.exe. Other
    // PATHEXT entries, such as .vbs, .js or .ps1, need a script host that neither provides.
    private static readonly string[] WindowsLaunchable = [".COM", ".EXE", ".BAT", ".CMD"];

    /// <summary>
    /// Resolves <paramref name="command"/> against <paramref name="searchPath"/>, or against this process's <c>PATH</c>
    /// when it is <see langword="null"/>. A command that contains a directory is resolved as that path. Returns a full path.
    /// </summary>
    public static string Resolve(string command, string? searchPath = null)
    {
        if (Path.IsPathRooted(command) || command.Contains(Path.DirectorySeparatorChar) || command.Contains(Path.AltDirectorySeparatorChar))
        {
            var full = Path.GetFullPath(command);
            return Find(full) ?? throw new FileNotFoundException($"Executable '{command}' was not found.", full);
        }

        foreach (var entry in (searchPath ?? Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var directory = entry.Trim().Trim('"');
            // A relative PATH entry is relative to this process, not to the working directory the child will get.
            if (directory.Length > 0 && Find(Path.GetFullPath(Path.Combine(directory, command))) is { } found)
            {
                return found;
            }
        }

        throw new FileNotFoundException($"Executable '{command}' was not found on PATH.");
    }

    /// <summary>
    /// Resolves <paramref name="command"/> against the <c>PATH</c> that <paramref name="startInfo"/> gives the child, so a
    /// launch environment that overrides <c>PATH</c> starts the executable that environment selects. Apply the launch
    /// environment to <paramref name="startInfo"/> first.
    /// </summary>
    public static string ResolveFor(ProcessStartInfo startInfo, string command) =>
        Resolve(command, startInfo.Environment.TryGetValue("PATH", out var path) ? path : null);

    private static string? Find(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            // File.Exists is false for a directory; a file without an execute bit would only fail to start.
            return File.Exists(path) && (File.GetUnixFileMode(path) & ExecuteBits) != 0 ? path : null;
        }

        if (IsLaunchable(Path.GetExtension(path)) && File.Exists(path))
        {
            return path;
        }

        var extensions = (Environment.GetEnvironmentVariable("PATHEXT") ?? ".COM;.EXE;.BAT;.CMD")
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(IsLaunchable);
        return extensions.Select(extension => path + extension).FirstOrDefault(File.Exists);
    }

    private static bool IsLaunchable(string extension) =>
        WindowsLaunchable.Contains(extension, StringComparer.OrdinalIgnoreCase);
}
