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
        // .../tooling/test/Agentic.Tooling.Tests/bin/<Configuration>/<tfm>/
        var output = new DirectoryInfo(AppContext.BaseDirectory.TrimEnd(System.IO.Path.DirectorySeparatorChar));
        var tfm = output.Name;
        var configuration = output.Parent!.Name;
        var testRoot = output.Parent.Parent!.Parent!.Parent!.FullName;
        var name = OperatingSystem.IsWindows() ? "agentic-fake-process.exe" : "agentic-fake-process";
        var path = System.IO.Path.Combine(testRoot, "Agentic.Tooling.FakeProcess", "bin", configuration, tfm, name);
        return System.IO.File.Exists(path) ? path : throw new FileNotFoundException("Build the fake process project first.", path);
    }
}
