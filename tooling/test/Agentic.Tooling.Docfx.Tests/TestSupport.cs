using System.Globalization;
using Xunit;

namespace Agentic.Tooling.Docfx.Tests;

/// <summary>Paths into the repository checkout that holds this test project.</summary>
internal static class RepositoryPaths
{
    public static string Root { get; } = Locate();

    public static string DocfxScripts => Path.Combine(Root, "skills", "dotnet-docfx-digest", "scripts");

    private static string Locate()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "skills", "dotnet-docfx-digest", "scripts", "docfx.cs")))
            {
                return directory.FullName;
            }
        }

        throw new DirectoryNotFoundException("The repository root that contains skills/dotnet-docfx-digest was not found above " + AppContext.BaseDirectory);
    }
}

/// <summary>A private directory per test, removed afterwards.</summary>
internal sealed class TempDirectory : IDisposable
{
    public TempDirectory()
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "agentic-docfx-tests-" + Guid.NewGuid().ToString("N")[..12]);
        Directory.CreateDirectory(Path);
    }

    public string Path { get; }

    public string Combine(params string[] parts) => System.IO.Path.Combine([Path, .. parts]);

    public string Write(string relativePath, string content)
    {
        var full = Combine(relativePath.Split('/'));
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content.ReplaceLineEndings("\n"));
        return full;
    }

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

/// <summary>
/// The DocFX validator writes its report to <see cref="Console.Out"/>. Tests that capture it run in this collection,
/// which xUnit runs on its own after the parallel tests, so no other test writes into a capture.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ConsoleCollection
{
    public const string Name = "Console";
}

internal static class ConsoleCapture
{
    /// <summary>Captures what <paramref name="action"/> writes to <see cref="Console.Out"/>, formatted with the invariant culture.</summary>
    public static string Run(Action action)
    {
        using var writer = new StringWriter(CultureInfo.InvariantCulture) { NewLine = "\n" };
        var original = Console.Out;
        var culture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
            Console.SetOut(writer);
            action();
            return writer.ToString();
        }
        finally
        {
            Console.SetOut(original);
            CultureInfo.CurrentCulture = culture;
        }
    }
}
