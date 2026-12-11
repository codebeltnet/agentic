using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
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
    public TempDirectory([CallerFilePath] string sourceFile = "")
    {
        var fixture = System.IO.Path.GetFileNameWithoutExtension(sourceFile);
        var id = Guid.NewGuid().ToString("N")[..12];
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"docfx-{fixture}-{id}");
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
    private static readonly string? DocfxCli = FindOnPath("docfx");

    /// <summary>The DocFX CLI. A test that needs it fails at once with how to install it, rather than dropping the build gate.</summary>
    public static string DocfxCliPath => DocfxCli ?? throw new InvalidOperationException(
        "The DocFX CLI was not found on PATH. Install the version that .github/workflows/validate-skill-templates.yml pins " +
        "(dotnet tool install --global docfx --version <version>) and put the .NET global tools directory (~/.dotnet/tools) on PATH.");

    /// <summary>Call first in a test that needs the DocFX CLI, so a missing CLI fails before any other work.</summary>
    public static void RequireDocfxCli() => _ = DocfxCliPath;

    public static string PwshPath { get; } = FindOnPath("pwsh") ?? throw new InvalidOperationException("pwsh 7+ must be on PATH.");

    public static string DotnetPath { get; } = FindOnPath("dotnet") ?? "dotnet";

    [ModuleInitializer]
    internal static void PreferNativeGitOnWindows()
    {
        if (!OperatingSystem.IsWindows() || FindOnPath("git") is not { } git)
        {
            return;
        }

        var directory = new FileInfo(git).Directory;
        if (directory?.Parent is not { } installation || !directory.Name.Equals("cmd", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        // Only the test host changes PATH. Child tests and validator CLI invocations inherit it.
        var nativeGit = new[] { "ucrt64", "mingw64" }.Select(flavor => Path.Combine(installation.FullName, flavor, "bin"))
            .FirstOrDefault(bin => File.Exists(Path.Combine(bin, "git.exe")));
        if (nativeGit is not null)
        {
            Environment.SetEnvironmentVariable("PATH", nativeGit + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH"));
        }
    }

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
        // Same persisted settings as two `git config` calls, without two more git process trees.
        File.AppendAllText(Path.Combine(repoRoot, ".git", "config"), "[core]\n\tautocrlf = false\n\tsafecrlf = false\n");
        Assert.Equal(0, (await RunGitAsync(repoRoot, ["-c", "user.email=t@e.com", "-c", "user.name=t", "add", "-A"], ct).ConfigureAwait(false)).ExitCode);
        var commit = await RunGitAsync(repoRoot, ["-c", "user.email=t@e.com", "-c", "user.name=t", "-c", "maintenance.auto=false", "commit", "-q", "-m", message], ct).ConfigureAwait(false);
        Assert.True(commit.ExitCode == 0, $"git commit failed: {commit.StdOut}{commit.StdErr}");
    }

    public static async Task CommitAllGitChangesAsync(string repoRoot, string message, CancellationToken ct)
    {
        Assert.Equal(0, (await RunGitAsync(repoRoot, ["-c", "user.email=t@e.com", "-c", "user.name=t", "add", "-A"], ct).ConfigureAwait(false)).ExitCode);
        var commit = await RunGitAsync(repoRoot, ["-c", "user.email=t@e.com", "-c", "user.name=t", "-c", "maintenance.auto=false", "commit", "-q", "-m", message], ct).ConfigureAwait(false);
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

    private static readonly ConcurrentDictionary<string, DocfxRunResult> RunActionInventoryCache = new(StringComparer.Ordinal);
    private static readonly SemaphoreSlim LightweightGeneratorGate = new(Math.Clamp(Environment.ProcessorCount / 2, 2, 8));

    // Fingerprints every input the in-process inventory can read: all repository files except VCS data,
    // build output and generated run scripts, plus the restore assets the dependency index consumes.
    private static string ComputeRunActionInventoryFingerprint(string repoRoot, string? docfxArg)
    {
        var fullRoot = Path.GetFullPath(repoRoot);
        var files = new List<string>();
        var stack = new Stack<string>();
        stack.Push(fullRoot);
        while (stack.Count > 0)
        {
            var current = stack.Pop();
            foreach (var subDir in Directory.EnumerateDirectories(current))
            {
                var name = Path.GetFileName(subDir);
                if (name is ".git" or "bin" or "_site" or "run-actions" or ".bot" or "node_modules")
                {
                    continue;
                }

                if (name is "obj")
                {
                    var assets = Path.Combine(subDir, "project.assets.json");
                    if (File.Exists(assets))
                    {
                        files.Add(assets);
                    }

                    continue;
                }

                stack.Push(subDir);
            }

            files.AddRange(Directory.EnumerateFiles(current));
        }

        if (!string.IsNullOrWhiteSpace(docfxArg))
        {
            var explicitDocfx = Path.IsPathRooted(docfxArg) ? docfxArg : Path.GetFullPath(Path.Combine(fullRoot, docfxArg));
            if (File.Exists(explicitDocfx) && !files.Contains(explicitDocfx, StringComparer.OrdinalIgnoreCase))
            {
                files.Add(explicitDocfx);
            }
        }

        files.Sort(StringComparer.OrdinalIgnoreCase);
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var file in files)
        {
            var rel = Path.GetRelativePath(fullRoot, file).Replace('\\', '/');
            hasher.AppendData(Encoding.UTF8.GetBytes(rel));
            hasher.AppendData([0]);
            var linkTarget = new FileInfo(file).LinkTarget;
            if (!string.IsNullOrEmpty(linkTarget))
            {
                hasher.AppendData(Encoding.UTF8.GetBytes(linkTarget));
                hasher.AppendData([0]);
            }

            hasher.AppendData(File.ReadAllBytes(file));
            hasher.AppendData([0]);
        }

        return Convert.ToHexString(hasher.GetHashAndReset());
    }

    private static string? ExtractDocfxArg(IReadOnlyList<string> generatorArgs)
    {
        for (var i = 0; i < generatorArgs.Count - 1; i++)
        {
            if (generatorArgs[i].Equals("--docfx", StringComparison.Ordinal))
            {
                return generatorArgs[i + 1];
            }
        }

        return null;
    }

    /// <summary>
    /// Runs <c>docfx.cs --generate-run-actions</c> in-process. The inventory is computed once per repository state
    /// (or replaced by <paramref name="inventoryOverrideJson"/>), and <paramref name="scriptRunner"/> and
    /// <paramref name="isWindowsHost"/> substitute the verification process and the platform check.
    /// </summary>
    public static async Task<CliRunResult> RunGenerateRunActionsAsync(
        string repoRoot,
        IReadOnlyList<string> generatorArgs,
        CancellationToken ct,
        IReadOnlyDictionary<string, string>? environment = null,
        string? inventoryOverrideJson = null,
        bool? isWindowsHost = null,
        Func<RunActionScriptExecution, CancellationToken, int>? scriptRunner = null)
    {
        ProcessResult inventory;
        if (inventoryOverrideJson is not null)
        {
            inventory = new ProcessResult(0, inventoryOverrideJson, string.Empty);
        }
        else
        {
            var docfxArg = ExtractDocfxArg(generatorArgs);
            var fullRoot = Path.GetFullPath(repoRoot);
            var fingerprint = ComputeRunActionInventoryFingerprint(fullRoot, docfxArg);
            var cacheKey = $"{fullRoot}|{docfxArg ?? string.Empty}|{fingerprint}";
            if (!RunActionInventoryCache.TryGetValue(cacheKey, out var inventoryResult))
            {
                var invArgs = string.IsNullOrWhiteSpace(docfxArg) ? Array.Empty<string>() : ["--docfx", docfxArg];
                inventoryResult = await Task.Run(() => DocfxInProcess.RunInventory(fullRoot, invArgs), ct).ConfigureAwait(false);
                RunActionInventoryCache[cacheKey] = inventoryResult;
            }

            inventory = new ProcessResult(inventoryResult.ExitCode, inventoryResult.StdOut, inventoryResult.StdErr);
        }

        var host = new RunActionGeneratorHost
        {
            ScriptsDirectory = RepositoryPaths.DocfxScripts,
            Inventory = (_, _) => inventory,
            ScriptRunner = scriptRunner,
            IsWindowsHost = isWindowsHost,
            Environment = environment,
            SampleToolsAssembly = await BuiltDocfxApp.SampleToolsAsync().ConfigureAwait(false)
        };
        var isHeavyValidation = generatorArgs.Any(static a => a.Equals("--validate-run-action", StringComparison.OrdinalIgnoreCase));
        var gate = isHeavyValidation ? DocfxInProcess.HeavyBuildGate : LightweightGeneratorGate;
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await Task.Run(() =>
            {
                using var stdout = new StringWriter(CultureInfo.InvariantCulture) { NewLine = "\n" };
                using var stderr = new StringWriter(CultureInfo.InvariantCulture) { NewLine = "\n" };
                int exitCode;
                using (DocfxOutput.Capture(TextWriter.Synchronized(stdout), TextWriter.Synchronized(stderr)))
                {
                    exitCode = DocfxRunActionGenerator.Run(["--repo-root", repoRoot, .. generatorArgs], host);
                }

                return new CliRunResult(exitCode, stdout.ToString(), stderr.ToString());
            }, ct).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    public static string[] ToStringArray(JsonNode? node) => node switch
    {
        null => [],
        JsonArray arr => arr.Select(static n => n!.GetValue<string>()).ToArray(),
        JsonValue val => [val.GetValue<string>()],
        _ => throw new InvalidOperationException($"Unexpected JSON node kind for string array: {node.GetType().Name}"),
    };

    public static async Task<string> ExtractCsrunWrapperManifestAsync(string block, CancellationToken ct, [CallerFilePath] string sourceFile = "")
    {
        var sampleToolsDll = await BuiltDocfxApp.SampleToolsAsync().ConfigureAwait(false);
        using var dir = new TempDirectory(sourceFile);
        var tmp = dir.Write("csrun-block.ps1", block);
        var result = await BuiltDocfxApp.RunAsync(
            DotnetPath,
            [sampleToolsDll, "sample-tools", "extract-manifest", "--block-file", tmp, "--quiet", "--no-heartbeat"],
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

    /// <summary>The <c>agentic.dll</c> this test project's build of the skills' .NET tool produced; it carries <c>sample-tools</c>.</summary>
    public static Task<string> SampleToolsAsync()
    {
        var output = new DirectoryInfo(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar));
        var path = Path.Combine(output.Parent!.Parent!.Parent!.Parent!.Parent!.FullName, "src", "Codebelt.Agentic.Cli", "bin", output.Parent.Name, output.Name, "agentic.dll");
        return File.Exists(path) ? Task.FromResult(path) : throw new FileNotFoundException("Build the Codebelt.Agentic.Cli project first.", path);
    }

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
