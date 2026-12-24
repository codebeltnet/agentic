using System.Runtime.CompilerServices;

namespace Agentic.Tooling.Tests;

/// <summary>
/// Git for Windows puts <c>cmd\git.exe</c> on <c>PATH</c>, a wrapper that starts the real Git as a second process on every
/// call. The Git-heavy test hosts put the real one first, for themselves and the processes they start. Compiled into each host.
/// </summary>
internal static class NativeGit
{
    [ModuleInitializer]
    internal static void PreferNativeGitOnWindows()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var searchPath = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        var wrapper = searchPath.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault(directory => File.Exists(Path.Combine(directory, "git.exe")));
        if (wrapper is null || new DirectoryInfo(wrapper) is not { Name: var name, Parent: { } installation } || !name.Equals("cmd", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var native = new[] { "ucrt64", "mingw64", "clangarm64" }.Select(flavor => Path.Combine(installation.FullName, flavor, "bin"))
            .FirstOrDefault(bin => File.Exists(Path.Combine(bin, "git.exe")));
        if (native is not null)
        {
            Environment.SetEnvironmentVariable("PATH", native + Path.PathSeparator + searchPath);
        }
    }
}
