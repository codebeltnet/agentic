using System.Diagnostics;
using Agentic.Tooling.Execution;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests;

/// <summary>
/// The resolver returns only a file the owned-process launcher can start, searches the PATH the child will run with,
/// and never returns a path relative to the child's working directory.
/// </summary>
public sealed class ExecutableResolverTest(ITestOutputHelper output) : Test(output)
{
    private static string Name(string stem) => OperatingSystem.IsWindows() ? stem + ".exe" : stem;

    [Fact]
    public void Resolve_ShouldSkipAShadowingFileTheLauncherCannotStart()
    {
        using var temp = new TempDirectory();
        var shadow = Directory.CreateDirectory(temp.File("shadow")).FullName;
        var real = Directory.CreateDirectory(temp.File("real")).FullName;
        if (OperatingSystem.IsWindows())
        {
            // On PATHEXT, but neither CreateProcessW nor cmd.exe starts a .js file.
            File.WriteAllText(Path.Combine(shadow, "tool.js"), "x");
            File.WriteAllText(Path.Combine(real, "tool.cmd"), "@exit /b 0");
        }
        else
        {
            File.WriteAllText(Path.Combine(shadow, "tool"), "#!/bin/sh\n");
            File.SetUnixFileMode(Path.Combine(shadow, "tool"), UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.WriteAllText(Path.Combine(real, "tool"), "#!/bin/sh\n");
            File.SetUnixFileMode(Path.Combine(real, "tool"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        var resolved = ExecutableResolver.Resolve("tool", shadow + Path.PathSeparator + real);

        Assert.Equal(real, Path.GetDirectoryName(resolved), ignoreCase: OperatingSystem.IsWindows());
    }

    [Fact]
    public void Resolve_ShouldReturnAFullPathForARelativePathEntryAndExpandAnExplicitPath()
    {
        using var temp = new TempDirectory();
        var bin = Directory.CreateDirectory(temp.File("bin")).FullName;
        var tool = Path.Combine(bin, Name("tool"));
        File.WriteAllText(tool, "x");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(tool, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        var relativeEntry = Path.GetRelativePath(Directory.GetCurrentDirectory(), bin);
        var resolved = ExecutableResolver.Resolve("tool", relativeEntry);

        Assert.True(Path.IsPathFullyQualified(resolved), resolved);
        Assert.Equal(tool, resolved, ignoreCase: OperatingSystem.IsWindows());
        // A path without its extension still resolves to the file PATHEXT names, as a PATH search would.
        Assert.Equal(tool, ExecutableResolver.Resolve(Path.Combine(bin, "tool")), ignoreCase: OperatingSystem.IsWindows());
    }

    [Fact]
    public void ResolveFor_ShouldSearchThePathOfTheLaunchEnvironment()
    {
        using var temp = new TempDirectory();
        var bin = Directory.CreateDirectory(temp.File("isolated-bin")).FullName;
        var tool = Path.Combine(bin, Name("agentic-resolver-probe"));
        File.WriteAllText(tool, "x");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(tool, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        var startInfo = new ProcessStartInfo();
        startInfo.Environment["PATH"] = bin;

        Assert.Equal(tool, ExecutableResolver.ResolveFor(startInfo, "agentic-resolver-probe"), ignoreCase: OperatingSystem.IsWindows());
        Assert.Throws<FileNotFoundException>(() => ExecutableResolver.Resolve("agentic-resolver-probe"));
    }
}
