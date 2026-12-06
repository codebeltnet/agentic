using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using Agentic.Tooling.Execution;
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
        File.WriteAllText(full, content.ReplaceLineEndings("\n"), new UTF8Encoding(false));
        return full;
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(Path))
            {
                foreach (var file in Directory.EnumerateFiles(Path, "*", SearchOption.AllDirectories))
                {
                    var attributes = File.GetAttributes(file);
                    if ((attributes & FileAttributes.ReadOnly) != 0)
                    {
                        File.SetAttributes(file, attributes & ~FileAttributes.ReadOnly);
                    }
                }

                Directory.Delete(Path, recursive: true);
            }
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
/// The DocFX validator writes its report to <see cref="Console.Out"/> and progress to <see cref="Console.Error"/>.
/// Tests that capture them run in this collection, which xUnit runs on its own after the parallel tests, so no other
/// test writes into a capture.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ConsoleCollection
{
    public const string Name = "Console";
}

internal static class ConsoleCapture
{
    /// <summary>Captures what <paramref name="action"/> writes to <see cref="Console.Out"/>.</summary>
    public static string Run(Action action)
    {
        using var writer = new StringWriter(CultureInfo.InvariantCulture) { NewLine = "\n" };
        var original = Console.Out;
        try
        {
            Console.SetOut(writer);
            action();
            return writer.ToString();
        }
        finally
        {
            Console.SetOut(original);
        }
    }

    /// <summary>Captures what <paramref name="action"/> writes to <see cref="Console.Error"/>.</summary>
    public static string RunError(Action action)
    {
        using var writer = new StringWriter(CultureInfo.InvariantCulture) { NewLine = "\n" };
        var original = Console.Error;
        try
        {
            Console.SetError(writer);
            action();
            return writer.ToString();
        }
        finally
        {
            Console.SetError(original);
        }
    }
}

/// <summary>Locates the built fake child process next to this test assembly's sibling project output.</summary>
internal static class FakeProcess
{
    public static string Executable { get; } = Locate();

    private static string Locate()
    {
        var output = new DirectoryInfo(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar));
        var tfm = output.Name;
        var configuration = output.Parent!.Name;
        var testRoot = output.Parent.Parent!.Parent!.Parent!.FullName;
        var name = OperatingSystem.IsWindows() ? "agentic-fake-process.exe" : "agentic-fake-process";
        var path = Path.Combine(testRoot, "Agentic.Tooling.FakeProcess", "bin", configuration, tfm, name);
        return File.Exists(path) ? path : throw new FileNotFoundException("Build the fake process project first.", path);
    }
}

/// <summary>Result of running a distributed skill tool or external command as a black box.</summary>
internal sealed record CliRunResult(int ExitCode, string StdOut, string StdErr);

/// <summary>
/// Builds distributed DocFX file-based apps once per test run through the shared incremental cache
/// (<see cref="FileBasedAppBuild"/>), so black-box CLI tests never pay for <c>dotnet run --file</c> per call.
/// </summary>
internal static class BuiltDocfxApp
{
    private static readonly SemaphoreSlim Builds = new(Math.Clamp(Environment.ProcessorCount / 2, 1, 4));
    private static readonly ConcurrentDictionary<string, Lazy<Task<string>>> Built = new(StringComparer.Ordinal);

    public static Task<string> DocfxAsync() => GetAsync("docfx.cs");

    public static Task<string> AgentsAsync() => GetAsync("agents.cs");

    public static Task<string> GetAsync(string scriptFileName) =>
        Built.GetOrAdd(scriptFileName, static key => new Lazy<Task<string>>(() => BuildAsync(key))).Value;

    public static async Task<CliRunResult> RunAsync(
        string fileName,
        IReadOnlyList<string> arguments,
        string workingDirectory,
        CancellationToken cancellationToken,
        TimeSpan? timeout = null)
    {
        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        var gate = new Lock();
        var outcome = await ChildProcess.RunAsync(
            new ChildProcessRequest(fileName, arguments, workingDirectory, null, timeout ?? TimeSpan.FromMinutes(3)),
            (line, isStderr) =>
            {
                lock (gate)
                {
                    (isStderr ? stderr : stdout).AppendLine(line);
                }
            },
            onStarted: null,
            cancellationToken).ConfigureAwait(false);
        if (outcome.TimedOut)
        {
            throw new InvalidOperationException($"{fileName} did not finish within {(timeout ?? TimeSpan.FromMinutes(3)).TotalMinutes:0.#} minutes.");
        }

        return new CliRunResult(outcome.ExitCode ?? -1, stdout.ToString(), stderr.ToString());
    }

    private static async Task<string> BuildAsync(string scriptFileName)
    {
        await Builds.WaitAsync().ConfigureAwait(false);
        try
        {
            var output = new StringBuilder();
            try
            {
                return await FileBasedAppBuild.BuildAsync(
                    Path.Combine(RepositoryPaths.DocfxScripts, scriptFileName),
                    line =>
                    {
                        lock (output)
                        {
                            output.AppendLine(line);
                        }
                    },
                    TimeSpan.FromMinutes(5),
                    CancellationToken.None).ConfigureAwait(false);
            }
            catch (FileBasedAppBuildException exception)
            {
                throw new InvalidOperationException($"{exception.Message}{Environment.NewLine}{output}", exception);
            }
        }
        finally
        {
            Builds.Release();
        }
    }
}

internal static class CliFixtureRepositories
{
    public static void CreateAcmeRepository(string repo, int projects, int examplesPerProject)
    {
        void Write(string path, string content)
        {
            var full = Path.Combine(repo, path.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, content.Replace("\r\n", "\n"), new UTF8Encoding(false));
        }

        Write(".docfx/docfx.json", $$"""
            {
              "metadata": [ { "src": [ { "files": ["**/*.csproj"], "src": "../src" } ], "dest": "api" } ],
              "build": {
                "content": [ { "files": ["api/**/*.yml"], "exclude": ["api/namespaces/**", "api/types/**"] } ],
                "overwrite": [ { "files": ["api/namespaces/**/*.md", "api/types/**/*.md"] } ],
                "dest": "_site",
                "template": ["default", "modern"]
              }
            }
            """);
        Write(".docfx/includes/availability.md", "Available on .NET 10.0.\n");
        for (var p = 0; p < projects; p++)
        {
            var ns = $"Acme.P{p:00}";
            Write($"src/{ns}/{ns}.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <GenerateDocumentationFile>true</GenerateDocumentationFile>
                  </PropertyGroup>
                </Project>
                """);
            Write($".docfx/api/namespaces/{ns}.md", $"""
                ---
                uid: {ns}
                summary: *content
                ---
                The `{ns}` namespace stores small values for command-line reports and gives them back unchanged. Use it when a report needs a value without external dependencies. Start with `Box00`.

                [!INCLUDE [availability](../../includes/availability.md)]
                """);
            for (var e = 0; e < examplesPerProject; e++)
            {
                var type = $"Box{e:00}";
                Write($"src/{ns}/{type}.cs", $$"""
                    namespace {{ns}};

                    /// <summary>Stores a value for a report.</summary>
                    public sealed class {{type}}
                    {
                        /// <summary>Returns the value plus a fixed offset.</summary>
                        public int Read(int value) => value + {{e}};
                    }
                    """);
                Write($".docfx/api/types/{ns}.{type}.md", $$"""
                    ---
                    uid: {{ns}}.{{type}}
                    example:
                    - *content
                    ---
                    The following program creates a `{{type}}`, reads `3`, and prints the value to standard output.

                    ```csharp
                    // Program.cs
                    using System;
                    using {{ns}};

                    var box = new {{type}}();
                    Console.WriteLine($"Value={box.Read(3)}");
                    ```
                    """);
            }
        }
    }
}
