using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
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
    /// <summary>Captures what <paramref name="action"/> writes to <see cref="DocfxOutput.Out"/> (async-local, parallel-safe).</summary>
    public static string Run(Action action)
    {
        using var raw = new StringWriter(CultureInfo.InvariantCulture) { NewLine = "\n" };
        using var writer = TextWriter.Synchronized(raw);
        using (DocfxOutput.Capture(stdout: writer))
        {
            action();
        }

        return raw.ToString();
    }

    /// <summary>Captures what <paramref name="action"/> writes to <see cref="DocfxOutput.Error"/> (async-local, parallel-safe).</summary>
    public static string RunError(Action action)
    {
        using var raw = new StringWriter(CultureInfo.InvariantCulture) { NewLine = "\n" };
        using var writer = TextWriter.Synchronized(raw);
        using (DocfxOutput.Capture(stdout: null, stderr: writer))
        {
            action();
        }

        return raw.ToString();
    }
}

/// <summary>Result of invoking <see cref="DocfxValidator.Run"/> in-process with isolated stdout/stderr capture.</summary>
internal sealed record DocfxRunResult(int ExitCode, string StdOut, string StdErr, JsonObject? Json)
{
    public JsonObject Report => Json ?? throw new InvalidOperationException(
        $"DocFX validator returned no JSON document (exit={ExitCode}).{Environment.NewLine}StdOut:{Environment.NewLine}{StdOut}{Environment.NewLine}StdErr:{Environment.NewLine}{StdErr}");
}

/// <summary>
/// Runs <see cref="DocfxValidator.Run"/> directly in-process using async-local output capture (<see cref="DocfxOutput"/>),
/// eliminating repeated subprocess startup while staying safe under parallel xUnit test classes.
/// </summary>
internal static class DocfxInProcess
{
    internal static readonly SemaphoreSlim HeavyBuildGate = new(Math.Clamp(Environment.ProcessorCount / 4, 2, 4));

    public static DocfxRunResult Run(string repoRoot, params string[] extraArgs)
    {
        var args = new List<string>(extraArgs.Length + 8) { "--repo-root", repoRoot, "--json", "--quiet" };
        args.AddRange(extraArgs);
        return RunPossiblyHeavy(args);
    }

    public static DocfxRunResult RunJson(string repoRoot, params string[] extraArgs)
    {
        var args = new List<string>(extraArgs.Length + 7) { "--repo-root", repoRoot, "--json" };
        args.AddRange(extraArgs);
        return RunPossiblyHeavy(args);
    }

    public static DocfxRunResult RunInventory(string repoRoot, params string[] extraArgs)
    {
        var args = new List<string>(extraArgs.Length + 3) { "--repo-root", repoRoot, "--run-action-inventory" };
        args.AddRange(extraArgs);
        HeavyBuildGate.Wait();
        try
        {
            return RunRaw(args.ToArray());
        }
        finally
        {
            HeavyBuildGate.Release();
        }
    }

    private static DocfxRunResult RunPossiblyHeavy(List<string> args)
    {
        var isHeavy = args.Any(static a => a is "--build-api-model" or "--validate-samples" or "--verify-docfx-build");
        if (!isHeavy)
        {
            return RunRaw(args.ToArray());
        }

        // Prevent N parallel xUnit test classes from multiplying by high-capacity internal MSBuild workers.
        if (!args.Any(static a => a.StartsWith("--build-parallelism", StringComparison.Ordinal)))
        {
            args.Add("--build-parallelism");
            args.Add("1");
        }

        if (!args.Any(static a => a.StartsWith("--sample-parallelism", StringComparison.Ordinal)))
        {
            args.Add("--sample-parallelism");
            args.Add("1");
        }

        HeavyBuildGate.Wait();
        try
        {
            return RunRaw(args.ToArray());
        }
        finally
        {
            HeavyBuildGate.Release();
        }
    }

    public static DocfxRunResult RunRaw(params string[] args)
    {
        using var rawOut = new StringWriter(CultureInfo.InvariantCulture) { NewLine = "\n" };
        using var rawErr = new StringWriter(CultureInfo.InvariantCulture) { NewLine = "\n" };
        using var syncOut = TextWriter.Synchronized(rawOut);
        using var syncErr = TextWriter.Synchronized(rawErr);

        int exitCode;
        using (DocfxOutput.Capture(syncOut, syncErr))
        {
            exitCode = DocfxValidator.Run(args);
        }

        var stdout = rawOut.ToString();
        var stderr = rawErr.ToString();
        JsonObject? json = null;
        var start = stdout.IndexOf('{');
        if (start >= 0)
        {
            try
            {
                json = JsonNode.Parse(stdout[start..]) as JsonObject;
            }
            catch (JsonException)
            {
                json = null;
            }
        }

        return new DocfxRunResult(exitCode, stdout, stderr, json);
    }
}

/// <summary>Concise diagnostic assertions over parsed validator JSON reports.</summary>
internal static class DocfxReportAssert
{
    public static JsonArray Errors(JsonObject report) => report["errors"]?.AsArray() ?? [];

    public static JsonArray Warnings(JsonObject report) => report["warnings"]?.AsArray() ?? [];

    public static JsonObject Summary(JsonObject report) => report["summary"]!.AsObject();

    public static IEnumerable<JsonObject> ErrorObjects(JsonObject report) =>
        Errors(report).Select(static node => node!.AsObject());

    public static IEnumerable<JsonObject> WarningObjects(JsonObject report) =>
        Warnings(report).Select(static node => node!.AsObject());

    public static void HasError(JsonObject report, string code, string? context = null)
    {
        if (!ErrorObjects(report).Any(e => string.Equals(e["code"]?.GetValue<string>(), code, StringComparison.Ordinal)))
        {
            var actual = string.Join(", ", ErrorObjects(report).Select(e => e["code"]?.GetValue<string>()).Distinct().Order());
            Assert.Fail($"Expected diagnostic '{code}'{(context is null ? string.Empty : $" ({context})")}. Actual error codes: [{actual}]");
        }
    }

    public static void NoError(JsonObject report, string code, string? context = null)
    {
        var matches = ErrorObjects(report)
            .Where(e => string.Equals(e["code"]?.GetValue<string>(), code, StringComparison.Ordinal))
            .ToList();
        if (matches.Count > 0)
        {
            Assert.Fail($"Unexpected diagnostic '{code}'{(context is null ? string.Empty : $" ({context})")}: {string.Join("; ", matches.Select(m => m.ToJsonString()))}");
        }
    }

    public static void HasWarning(JsonObject report, string code, string? context = null)
    {
        if (!WarningObjects(report).Any(w => string.Equals(w["code"]?.GetValue<string>(), code, StringComparison.Ordinal)))
        {
            var actual = string.Join(", ", WarningObjects(report).Select(w => w["code"]?.GetValue<string>()).Distinct().Order());
            Assert.Fail($"Expected warning '{code}'{(context is null ? string.Empty : $" ({context})")}. Actual warnings: [{actual}]");
        }
    }

    public static void HasErrorForPath(JsonObject report, string code, string pathFragment)
    {
        var found = ErrorObjects(report).Any(e =>
            string.Equals(e["code"]?.GetValue<string>(), code, StringComparison.Ordinal) &&
            (e["path"]?.GetValue<string>()?.Replace('\\', '/').Contains(pathFragment, StringComparison.Ordinal) ?? false));
        Assert.True(found, $"Expected diagnostic '{code}' for path containing '{pathFragment}'.");
    }

    public static void NoErrorForPath(JsonObject report, string code, string pathFragment)
    {
        var matches = ErrorObjects(report)
            .Where(e =>
                string.Equals(e["code"]?.GetValue<string>(), code, StringComparison.Ordinal) &&
                (e["path"]?.GetValue<string>()?.Replace('\\', '/').Contains(pathFragment, StringComparison.Ordinal) ?? false))
            .ToList();
        Assert.True(matches.Count == 0, $"Unexpected diagnostic '{code}' for path containing '{pathFragment}': {string.Join("; ", matches.Select(m => m.ToJsonString()))}");
    }

    public static void HasErrorMessage(JsonObject report, string code, string text)
    {
        var found = ErrorObjects(report).Any(e =>
            string.Equals(e["code"]?.GetValue<string>(), code, StringComparison.Ordinal) &&
            (e["message"]?.GetValue<string>()?.Contains(text, StringComparison.Ordinal) ?? false));
        if (!found)
        {
            var matches = ErrorObjects(report)
                .Where(e => string.Equals(e["code"]?.GetValue<string>(), code, StringComparison.Ordinal))
                .Select(e => e.ToJsonString());
            Assert.Fail($"Expected diagnostic '{code}' message to contain '{text}'. Actual matching diagnostics: {string.Join("; ", matches)}");
        }
    }
}

/// <summary>Environment probe and subprocess helpers for real external tool boundaries.</summary>
internal static class DocfxEnvironment
{
    public static string? DocfxCliPath { get; } = FindOnPath("docfx");

    public static bool HasDocfxCli => DocfxCliPath is not null;

    public static string PwshPath { get; } = FindOnPath("pwsh") ?? throw new InvalidOperationException("pwsh 7+ must be on PATH.");

    public static string DotnetPath { get; } = FindOnPath("dotnet") ?? "dotnet";

    public static string? FindOnPath(string command)
    {
        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        string[] extensions = OperatingSystem.IsWindows() ? [".exe", ".cmd", ".bat", ""] : [""];
        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            foreach (var ext in extensions)
            {
                var candidate = Path.Combine(dir, command + ext);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }

        return null;
    }

    public static async Task<CliRunResult> RunGitAsync(string repoRoot, IReadOnlyList<string> args, CancellationToken ct) =>
        await BuiltDocfxApp.RunAsync("git", args, repoRoot, ct, TimeSpan.FromSeconds(30)).ConfigureAwait(false);

    public static async Task InitGitRepoAsync(string repoRoot, CancellationToken ct, string message = "base")
    {
        Assert.Equal(0, (await RunGitAsync(repoRoot, ["init", "-q"], ct).ConfigureAwait(false)).ExitCode);
        Assert.Equal(0, (await RunGitAsync(repoRoot, ["config", "core.autocrlf", "false"], ct).ConfigureAwait(false)).ExitCode);
        Assert.Equal(0, (await RunGitAsync(repoRoot, ["config", "core.safecrlf", "false"], ct).ConfigureAwait(false)).ExitCode);
        Assert.Equal(0, (await RunGitAsync(repoRoot, ["-c", "user.email=t@e.com", "-c", "user.name=t", "add", "-A"], ct).ConfigureAwait(false)).ExitCode);
        var commit = await RunGitAsync(repoRoot, ["-c", "user.email=t@e.com", "-c", "user.name=t", "commit", "-q", "-m", message], ct).ConfigureAwait(false);
        Assert.True(commit.ExitCode == 0, $"git commit failed: {commit.StdOut}{commit.StdErr}");
    }

    public static async Task CommitAllGitChangesAsync(string repoRoot, string message, CancellationToken ct)
    {
        Assert.Equal(0, (await RunGitAsync(repoRoot, ["-c", "user.email=t@e.com", "-c", "user.name=t", "add", "-A"], ct).ConfigureAwait(false)).ExitCode);
        var commit = await RunGitAsync(repoRoot, ["-c", "user.email=t@e.com", "-c", "user.name=t", "commit", "-q", "-m", message], ct).ConfigureAwait(false);
        Assert.True(commit.ExitCode == 0, $"git commit failed: {commit.StdOut}{commit.StdErr}");
    }

    public static async Task RunAgentsAsync(string repoRoot, CancellationToken ct, params string[] extraArgs)
    {
        var agentsDll = await BuiltDocfxApp.AgentsAsync().ConfigureAwait(false);
        var args = new List<string>(extraArgs.Length + 3) { agentsDll, "--repo-root", repoRoot };
        args.AddRange(extraArgs);
        var result = await BuiltDocfxApp.RunAsync(DotnetPath, args, repoRoot, ct).ConfigureAwait(false);
        Assert.True(result.ExitCode == 0, $"agents.cs failed (exit={result.ExitCode}): {result.StdOut}{result.StdErr}");
    }

    /// <summary>
    /// Runs <c>generate-run-actions.ps1</c> while routing its internal <c>dotnet run --file docfx.cs</c>
    /// inventory call to the already-built <see cref="BuiltDocfxApp.DocfxAsync"/> assembly (and optional
    /// environment variables / inventory override) so parallel test classes stay fast and isolated.
    /// </summary>
    public static async Task<CliRunResult> RunGenerateRunActionsAsync(
        string repoRoot,
        IReadOnlyList<string> generatorArgs,
        CancellationToken ct,
        IReadOnlyDictionary<string, string>? environment = null,
        string? inventoryOverrideJson = null,
        string? generatorScriptPath = null,
        TimeSpan? timeout = null,
        string? extraPowerShellPrelude = null)
    {
        var docfxDll = await BuiltDocfxApp.DocfxAsync().ConfigureAwait(false);
        var scriptPath = generatorScriptPath ?? Path.Combine(RepositoryPaths.DocfxScripts, "generate-run-actions.ps1");
        using var shimDir = new TempDirectory();
        var shimPath = shimDir.Combine("invoke-generate-run-actions.ps1");

        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (environment is not null)
        {
            foreach (var (key, value) in environment)
            {
                env[key] = value;
            }
        }

        string? overridePath = null;
        if (inventoryOverrideJson is not null)
        {
            overridePath = shimDir.Write("inventory-override.json", inventoryOverrideJson);
        }

        static string EscapePsSingle(string value) => value.Replace("'", "''", StringComparison.Ordinal);

        var overrideBlock = overridePath is null
            ? string.Empty
            : $$"""
                $overridePath = '{{EscapePsSingle(overridePath)}}'
                if (Test-Path -LiteralPath $overridePath) {
                    $global:LASTEXITCODE = 0
                    return [IO.File]::ReadAllText($overridePath)
                }
                """;

        var renderedArgs = string.Join(" ", generatorArgs.Select(arg =>
            arg.Length >= 2 && arg[0] == '-' && arg[1] != '-'
                ? arg
                : $"'{EscapePsSingle(arg)}'"));

        var shim = $$"""
            $ErrorActionPreference = 'Stop'
            $realDotnet = '{{EscapePsSingle(DotnetPath)}}'
            $docfxDll = '{{EscapePsSingle(docfxDll)}}'
            function dotnet {
                if ($args.Count -ge 3 -and [string]$args[0] -eq 'run' -and [string]$args[1] -eq '--file' -and ([string]$args[2]).EndsWith('docfx.cs', [StringComparison]::OrdinalIgnoreCase)) {
                    {{overrideBlock}}
                    $start = [Array]::IndexOf($args, '--repo-root')
                    if ($start -lt 0) {
                        $sep = [Array]::IndexOf($args, '--')
                        $start = if ($sep -ge 0) { $sep + 1 } else { 3 }
                    }
                    $forward = if ($start -lt $args.Count) { @($args[$start..($args.Count - 1)]) } else { @() }
                    & $realDotnet $docfxDll @forward
                    $global:LASTEXITCODE = $LASTEXITCODE
                    return
                }
                & $realDotnet @args
                $global:LASTEXITCODE = $LASTEXITCODE
            }
            {{extraPowerShellPrelude ?? string.Empty}}
            try {
                & '{{EscapePsSingle(scriptPath)}}' -RepoRoot '{{EscapePsSingle(repoRoot)}}' {{renderedArgs}}
                exit $LASTEXITCODE
            } catch {
                [Console]::Error.WriteLine($_.Exception.Message)
                exit 1
            }
            """;

        File.WriteAllText(shimPath, shim, new UTF8Encoding(false));
        await DocfxInProcess.HeavyBuildGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await BuiltDocfxApp.RunAsync(PwshPath, ["-NoProfile", "-NonInteractive", "-File", shimPath], repoRoot, ct, timeout ?? TimeSpan.FromMinutes(3), env).ConfigureAwait(false);
        }
        finally
        {
            DocfxInProcess.HeavyBuildGate.Release();
        }
    }

    public static string[] ToStringArray(JsonNode? node) => node switch
    {
        null => [],
        JsonArray arr => arr.Select(static n => n!.GetValue<string>()).ToArray(),
        JsonValue val => [val.GetValue<string>()],
        _ => throw new InvalidOperationException($"Unexpected JSON node kind for string array: {node.GetType().Name}"),
    };

    public static async Task<string> ExtractCsrunWrapperManifestAsync(string block, CancellationToken ct)
    {
        var sampleToolsDll = await BuiltDocfxApp.SampleToolsAsync().ConfigureAwait(false);
        using var dir = new TempDirectory();
        var tmp = dir.Write("csrun-block.ps1", block);
        var result = await BuiltDocfxApp.RunAsync(
            DotnetPath,
            [sampleToolsDll, "extract-manifest", "--block-file", tmp, "--quiet", "--no-heartbeat"],
            dir.Path,
            ct,
            TimeSpan.FromMinutes(1)).ConfigureAwait(false);
        Assert.True(result.ExitCode == 0, $"sample-tools extract-manifest failed (exit={result.ExitCode}): {result.StdOut}{result.StdErr}");
        return result.StdOut.Trim();
    }

    public static JsonNode ParseJsonOutput(CliRunResult result, string label)
    {
        var text = result.StdOut.Trim();
        var startObj = text.IndexOf('{');
        var startArr = text.IndexOf('[');
        int start;
        if (startObj >= 0 && startArr >= 0)
        {
            start = Math.Min(startObj, startArr);
        }
        else
        {
            start = Math.Max(startObj, startArr);
        }

        if (start < 0)
        {
            throw new InvalidOperationException($"{label} produced no JSON (exit={result.ExitCode}).{Environment.NewLine}StdOut:{Environment.NewLine}{result.StdOut}{Environment.NewLine}StdErr:{Environment.NewLine}{result.StdErr}");
        }

        return JsonNode.Parse(text[start..]) ?? throw new InvalidOperationException($"{label} returned null JSON.");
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

    public static Task<string> SampleToolsAsync() =>
        Built.GetOrAdd("sample-tools.cs", static _ => new Lazy<Task<string>>(() =>
            BuildPathAsync(Path.Combine(RepositoryPaths.Root, "skills", "dotnet-csrun", "scripts", "sample-tools.cs")))).Value;

    public static Task<string> GetAsync(string scriptFileName) =>
        Built.GetOrAdd(scriptFileName, static key => new Lazy<Task<string>>(() =>
            BuildPathAsync(Path.Combine(RepositoryPaths.DocfxScripts, key)))).Value;

    public static async Task<CliRunResult> RunAsync(
        string fileName,
        IReadOnlyList<string> arguments,
        string workingDirectory,
        CancellationToken cancellationToken,
        TimeSpan? timeout = null,
        IReadOnlyDictionary<string, string>? environment = null)
    {
        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        var gate = new Lock();
        var outcome = await ChildProcess.RunAsync(
            new ChildProcessRequest(fileName, arguments, workingDirectory, environment, timeout ?? TimeSpan.FromMinutes(3)),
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

    private static async Task<string> BuildPathAsync(string sourcePath)
    {
        await Builds.WaitAsync().ConfigureAwait(false);
        try
        {
            var output = new StringBuilder();
            try
            {
                return await FileBasedAppBuild.BuildAsync(
                    sourcePath,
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
