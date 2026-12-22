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

/// <summary>
/// Serializes <c>dotnet pack</c> of this repository's own CLI project. A private <c>-o</c> feed isolates only the package:
/// every pack still writes the project's shared <c>obj</c> folder.
/// </summary>
internal static class RepositoryCliPack
{
    private static readonly SemaphoreSlim Gate = new(1, 1);

    public static async Task<T> RunAsync<T>(Func<Task<T>> pack, CancellationToken cancellationToken)
    {
        await Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await pack().ConfigureAwait(false);
        }
        finally
        {
            Gate.Release();
        }
    }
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

/// <summary>Locates the built <c>Codebelt.Agentic.Cli</c> (<c>agentic.dll</c>), which this test project builds as a project reference.</summary>
internal static class AgenticCli
{
    public static string Assembly { get; } = Locate();

    /// <summary>The command line that runs one capability of the built tool, as <c>dnx</c> runs the packaged one.</summary>
    public static string[] Command(string capability) => [Assembly, capability];

    private static string Locate()
    {
        // .../test/Agentic.Tooling.Tests/bin/<Configuration>/<tfm>/ -> .../src/Codebelt.Agentic.Cli/bin/<Configuration>/<tfm>/
        var output = new DirectoryInfo(AppContext.BaseDirectory.TrimEnd(System.IO.Path.DirectorySeparatorChar));
        var tooling = output.Parent!.Parent!.Parent!.Parent!.Parent!.FullName;
        var path = System.IO.Path.Combine(tooling, "src", "Codebelt.Agentic.Cli", "bin", output.Parent.Name, output.Name, "agentic.dll");
        return System.IO.File.Exists(path) ? path : throw new FileNotFoundException("Build the Codebelt.Agentic.Cli project first.", path);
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
