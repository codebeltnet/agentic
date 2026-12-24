using Agentic.Tooling.Measurement;
using Xunit;

namespace Agentic.Tooling.Tests;

/// <summary>
/// Tests whose timeout deliberately covers starting a child process tree. They run alone, after the parallel tests, so
/// the timeout measures their own children rather than the scheduling of every other test in this process.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ProcessTimingCollection
{
    public const string Name = "Process timing";
}

internal sealed class TempDirectory : IDisposable
{
    public TempDirectory()
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "agentic-tooling-tests-" + Guid.NewGuid().ToString("N")[..12]);
        Directory.CreateDirectory(Path);
    }

    public string Path { get; }

    public string File(string name) => System.IO.Path.Combine(Path, name);

    public void Dispose()
    {
        try
        {
            Directory.Delete(Path, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}

/// <summary>The built <c>Codebelt.Agentic.Cli</c> (<c>agentic.dll</c>), which this test project builds as a project reference.</summary>
internal static class AgenticCli
{
    /// <summary>
    /// The copy beside the tests, which black-box tests run. Coverlet instruments only the assemblies in this directory, and
    /// the instrumented copy reports what a child process visited when it exits. The build output reports nothing.
    /// </summary>
    public static string Assembly { get; } = Existing(System.IO.Path.Combine(AppContext.BaseDirectory, "agentic.dll"));

    /// <summary>The build output of the project, for tests of what packing and prepared validation do with it.</summary>
    public static string BuildOutput { get; } = LocateBuildOutput();

    /// <summary>The command line that runs one capability of the built tool, as <c>dnx</c> runs the packaged one.</summary>
    public static string[] Command(string capability) => [Assembly, capability];

    private static string LocateBuildOutput()
    {
        // .../test/Agentic.Tooling.Tests/bin/<Configuration>/<tfm>/ -> .../src/Codebelt.Agentic.Cli/bin/<Configuration>/<tfm>/
        var output = new DirectoryInfo(AppContext.BaseDirectory.TrimEnd(System.IO.Path.DirectorySeparatorChar));
        var tooling = output.Parent!.Parent!.Parent!.Parent!.Parent!.FullName;
        return Existing(System.IO.Path.Combine(tooling, "src", "Codebelt.Agentic.Cli", "bin", output.Parent.Name, output.Name, "agentic.dll"));
    }

    private static string Existing(string path) =>
        System.IO.File.Exists(path) ? path : throw new FileNotFoundException("Build the Codebelt.Agentic.Cli project first.", path);
}

/// <summary>Locates the built fake child process next to this test assembly's sibling project output.</summary>
internal static class FakeProcess
{
    public static string Executable { get; } = Locate();

    public static Workload Workload(string name, params string[] script) => new()
    {
        Name = name,
        Audience = "maintainer",
        Command = [Executable, .. script],
        TimeoutSeconds = 60,
    };

    private static string Locate()
    {
        // .../test/Agentic.Tooling.Tests/bin/<Configuration>/<tfm>/
        var output = new DirectoryInfo(AppContext.BaseDirectory.TrimEnd(System.IO.Path.DirectorySeparatorChar));
        var tfm = output.Name;
        var configuration = output.Parent!.Name;
        var testRoot = output.Parent.Parent!.Parent!.Parent!.FullName;
        var name = OperatingSystem.IsWindows() ? "agentic-fake-process.exe" : "agentic-fake-process";
        var path = System.IO.Path.Combine(testRoot, "Agentic.Tooling.FakeProcess", "bin", configuration, tfm, name);
        return System.IO.File.Exists(path) ? path : throw new FileNotFoundException("Build the fake process project first.", path);
    }
}

/// <summary>
/// Creates a directory link for containment tests: a symbolic link on Unix, a junction on Windows, which needs no
/// symbolic-link privilege but has no .NET API that creates it.
/// </summary>
internal static class DirectoryLink
{
    public static async Task CreateAsync(string link, string target)
    {
        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateSymbolicLink(link, target);
            return;
        }

        var result = await Skills.SkillScript.RunAsync(
            "pwsh",
            ["-NoProfile", "-NonInteractive", "-Command", "New-Item -ItemType Junction -Path $env:AGENTIC_LINK_PATH -Target $env:AGENTIC_LINK_TARGET | Out-Null"],
            Path.GetDirectoryName(link)!,
            new Dictionary<string, string> { ["AGENTIC_LINK_PATH"] = link, ["AGENTIC_LINK_TARGET"] = target },
            TestContext.Current.CancellationToken);
        Assert.True(result.ExitCode == 0 && (File.GetAttributes(link) & FileAttributes.ReparsePoint) != 0, $"Junction creation failed: {result.Stdout} {result.Stderr}");
    }
}
