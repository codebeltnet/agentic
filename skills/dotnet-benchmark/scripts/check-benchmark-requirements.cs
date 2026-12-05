#!/usr/bin/env dotnet
#:property TargetFramework=net10.0
#:property RollForward=Major
#:property Nullable=enable
#:property LangVersion=latest
#:property PublishAot=false
#:include ExecutableResolver.cs
#:include GitProcess.cs
#:include ProgressFile.cs
#:include windows-owned-process.cs

using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Agentic.Tooling.Diagnostics;
using Agentic.Tooling.Execution;

// Detects the current state of a repository's BenchmarkDotNet harness for the dotnet-benchmark skill.
// Read-only: emits one JSON object on stdout; progress, heartbeats and errors go to stderr.
const string usage = """
    check-benchmark-requirements [--repo-root <dir>] [--benchmark-type <Namespace.TypeBenchmark>] [--skip-sdk-check]
                                 [--timeout-seconds <1-120>] [--quiet] [--no-heartbeat]
                                 [--heartbeat-seconds <n>] [--progress-file <path>]
    PowerShell-style names such as -RepoRoot, -BenchmarkType and -SkipSdkCheck are accepted too.
    Exit codes: 0 inspected, 1 failed, 2 usage error.
    """;

string[] valueOptions = ["reporoot", "benchmarktype", "timeoutseconds", "heartbeatseconds", "progressfile"];
string[] switchOptions = ["skipsdkcheck", "quiet", "noheartbeat"];

Console.OutputEncoding = new UTF8Encoding(false);
if (args is ["help" or "--help" or "-h"])
{
    Console.Error.WriteLine(usage);
    return 0;
}

Dictionary<string, string> values;
HashSet<string> switches;
try
{
    (values, switches) = Parse(args);
}
catch (ArgumentException exception)
{
    Console.Error.WriteLine($"{exception.Message}\n{usage}");
    return 2;
}

using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, eventArgs) =>
{
    eventArgs.Cancel = true;
    stop.Cancel();
};

Reporter? reporter = null;
try
{
    var repoRootArg = Single("reporoot") ?? Directory.GetCurrentDirectory();
    var repoRoot = Path.GetFullPath(repoRootArg);
    if (!Directory.Exists(repoRoot))
    {
        throw new DirectoryNotFoundException($"Repository root not found: {repoRoot}");
    }

    var benchmarkType = Single("benchmarktype");
    var skipSdkCheck = switches.Contains("skipsdkcheck");
    var timeout = TimeSpan.FromSeconds(Number("timeoutseconds", 10, 1, 120));
    var heartbeat = TimeSpan.FromSeconds(Number("heartbeatseconds", 10, 1, 3600));
    var quiet = switches.Contains("quiet");
    var noHeartbeat = switches.Contains("noheartbeat");

    var requestedProgressPath = Single("progressfile");
    if (requestedProgressPath is not null) ValidateProgressPath(requestedProgressPath, repoRoot);
    var progressPath = requestedProgressPath ?? Path.Combine(Path.GetTempPath(), "dotnet-benchmark", "progress", $"check-requirements-{Guid.NewGuid():N}.json");

    reporter = new Reporter(repoRoot, progressPath, heartbeat, quiet, noHeartbeat);

    // --- .NET SDK ---
    var sdkAvailable = false;
    string? sdkVersion = null;
    var sdkStatus = skipSdkCheck ? "skipped" : "not-found";
    if (!skipSdkCheck)
    {
        reporter.Phase("probing dotnet SDK");
        (sdkStatus, sdkVersion) = await ProbeDotNetSdkAsync(repoRoot, timeout, stop.Token);
        sdkAvailable = !string.IsNullOrWhiteSpace(sdkVersion);
    }

    // --- Solution files ---
    reporter.Phase("scanning repository layout");
    var rootFiles = Directory.EnumerateFiles(repoRoot).Select(f => new FileInfo(f)).ToList();
    var slnx = rootFiles.Where(f => string.Equals(f.Extension, ".slnx", StringComparison.OrdinalIgnoreCase)).Select(f => f.Name).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
    var sln = rootFiles.Where(f => string.Equals(f.Extension, ".sln", StringComparison.OrdinalIgnoreCase)).Select(f => f.Name).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
    var solutionFormat = slnx.Count > 0 ? "slnx" : sln.Count > 0 ? "sln" : "none";
    var solutionFiles = slnx.Concat(sln).ToList();

    // --- Central Package Management ---
    var packagesProps = Path.Combine(repoRoot, "Directory.Packages.props");
    var cpm = File.Exists(packagesProps);
    var declaredPackages = new List<string>();
    if (cpm)
    {
        var packagesText = File.ReadAllText(packagesProps);
        foreach (var id in new[] { "BenchmarkDotNet", "BenchmarkDotNet.Diagnostics.Windows", "Codebelt.Extensions.BenchmarkDotNet.Console" })
        {
            if (Regex.IsMatch(packagesText, Regex.Escape($"Include=\"{id}\""), RegexOptions.IgnoreCase))
            {
                declaredPackages.Add(id);
            }
        }
    }

    // --- Root Directory.Build.props conventions ---
    var buildProps = Path.Combine(repoRoot, "Directory.Build.props");
    var centralizesBenchmarkConventions = false;
    if (File.Exists(buildProps))
    {
        var buildText = File.ReadAllText(buildProps);
        centralizesBenchmarkConventions = Regex.IsMatch(buildText, "IsBenchmarkProject") && Regex.IsMatch(buildText, "IsToolingProject");
    }

    // --- Existing tuning benchmark projects ---
    var tuningDir = Path.Combine(repoRoot, "tuning");
    var benchmarkProjects = new List<string>();
    if (Directory.Exists(tuningDir))
    {
        benchmarkProjects.AddRange(
            Directory.EnumerateFiles(tuningDir, "*.Benchmarks.csproj", SearchOption.AllDirectories)
                .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                .Select(p => ToRelative(repoRoot, p)));
    }

    // --- Existing tooling runner host ---
    var toolingDir = Path.Combine(repoRoot, "tooling");
    JsonObject? runner = null;
    var skipBenchmarksWithReports = false;
    if (Directory.Exists(toolingDir))
    {
        var runnerCsproj = Directory.EnumerateFiles(toolingDir, "*.csproj", SearchOption.AllDirectories)
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault(p => Regex.IsMatch(File.ReadAllText(p), @"Codebelt\.Extensions\.BenchmarkDotNet\.Console"));
        if (runnerCsproj is not null)
        {
            var runnerDir = Path.GetDirectoryName(runnerCsproj)!;
            var programFile = Directory.EnumerateFiles(runnerDir, "Program.cs", SearchOption.TopDirectoryOnly).FirstOrDefault();
            var programText = programFile is not null ? File.ReadAllText(programFile) : string.Empty;
            var configuredRuntimes = Regex.Matches(programText, @"(?:ClrRuntime|CoreRuntime)\.[A-Za-z0-9_]+")
                .Select(m => m.Value)
                .Distinct(StringComparer.Ordinal)
                .ToList();
            skipBenchmarksWithReports = Regex.IsMatch(programText, @"SkipBenchmarksWithReports\s*=\s*true");
            var usesSlimJob = Regex.IsMatch(programText, @"BenchmarkWorkspaceOptions\.Slim");
            var runtimesArray = new JsonArray();
            foreach (var rt in configuredRuntimes) runtimesArray.Add(rt);
            runner = new JsonObject
            {
                ["name"] = Path.GetFileName(runnerDir),
                ["path"] = ToRelative(repoRoot, runnerCsproj),
                ["programPath"] = programFile is not null ? ToRelative(repoRoot, programFile) : null,
                ["referencesConsole"] = true,
                ["skipBenchmarksWithReports"] = skipBenchmarksWithReports,
                ["usesSlimJob"] = usesSlimJob,
                ["configuredRuntimes"] = runtimesArray,
            };
        }
    }

    // --- reports/ ---
    var reportsPath = Path.Combine(repoRoot, "reports");
    var reportsTuningPath = Path.Combine(reportsPath, "tuning");
    var reportsExists = Directory.Exists(reportsPath);
    var reportFiles = new List<string>();
    if (Directory.Exists(reportsTuningPath))
    {
        reportFiles.AddRange(
            Directory.EnumerateFiles(reportsTuningPath, "*", SearchOption.TopDirectoryOnly)
                .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                .Select(p => ToRelative(repoRoot, p)));
    }

    var matchingReportFiles = new List<string>();
    if (!string.IsNullOrWhiteSpace(benchmarkType))
    {
        var benchmarkTypeName = benchmarkType.Split('.')[^1];
        foreach (var file in reportFiles)
        {
            var filename = Path.GetFileNameWithoutExtension(file);
            var potentialTypeFullName = filename.Split('-', 2)[0];
            var potentialTypeName = potentialTypeFullName.Split('.')[^1];
            if (potentialTypeName.Equals(benchmarkTypeName, StringComparison.OrdinalIgnoreCase))
            {
                matchingReportFiles.Add(file);
            }
        }
    }

    var wouldSkipRequestedBenchmark = runner is not null
        && skipBenchmarksWithReports
        && !string.IsNullOrWhiteSpace(benchmarkType)
        && matchingReportFiles.Count > 0;

    var harnessReady = runner is not null && benchmarkProjects.Count > 0;

    var result = new JsonObject
    {
        ["repoRoot"] = repoRoot,
        ["sdk"] = new JsonObject
        {
            ["available"] = sdkAvailable,
            ["version"] = sdkVersion,
            ["status"] = sdkStatus,
        },
        ["solutionFormat"] = solutionFormat,
        ["solutionFiles"] = ToJsonArray(solutionFiles),
        ["centralPackageManagement"] = cpm,
        ["declaredBenchmarkPackages"] = ToJsonArray(declaredPackages),
        ["centralizesBenchmarkConventions"] = centralizesBenchmarkConventions,
        ["benchmarkProjects"] = ToJsonArray(benchmarkProjects),
        ["runner"] = runner,
        ["reportsFolderExists"] = reportsExists,
        ["reports"] = new JsonObject
        {
            ["path"] = ToRelative(repoRoot, reportsPath),
            ["tuningPath"] = ToRelative(repoRoot, reportsTuningPath),
            ["files"] = ToJsonArray(reportFiles),
            ["requestedBenchmarkType"] = benchmarkType,
            ["matchingReportFiles"] = ToJsonArray(matchingReportFiles),
            ["wouldSkipRequestedBenchmark"] = wouldSkipRequestedBenchmark,
        },
        ["harnessReady"] = harnessReady,
    };

    Console.Out.WriteLine(result.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
    reporter.Finish(true, $"solution={solutionFormat}, benchmarkProjects={benchmarkProjects.Count}, harnessReady={harnessReady}");
    return 0;
}
catch (UsageException exception)
{
    reporter?.Finish(false, exception.Message);
    Console.Error.WriteLine($"{exception.Message}\n{usage}");
    return 2;
}
catch (OperationCanceledException) when (stop.IsCancellationRequested)
{
    reporter?.Finish(false, "cancelled before it finished");
    return 1;
}
catch (Exception exception)
{
    reporter?.Finish(false, exception.Message);
    Console.Error.WriteLine(exception.Message);
    return 1;
}
finally
{
    reporter?.Dispose();
}

static async Task<(string Status, string? Version)> ProbeDotNetSdkAsync(string workingDirectory, TimeSpan timeout, CancellationToken token)
{
    var dotnetExe = FindExecutable(OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
    if (dotnetExe is null) return ("not-found", null);

    using var linked = CancellationTokenSource.CreateLinkedTokenSource(token);
    linked.CancelAfter(timeout);
    try
    {
        var startInfo = Git.CreateStartInfo(dotnetExe, workingDirectory, ["--version"]);
        var result = await Git.RunProcessAsync(startInfo, linked.Token);
        if (result.Code != 0) return ("failed", null);
        var version = result.Output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim();
        return string.IsNullOrWhiteSpace(version) ? ("failed", null) : ("available", version);
    }
    catch (OperationCanceledException) when (!token.IsCancellationRequested)
    {
        return ("timed-out", null);
    }
    catch (TimeoutException)
    {
        return ("timed-out", null);
    }
    catch (Exception) when (!token.IsCancellationRequested)
    {
        return ("failed", null);
    }
}

static string? FindExecutable(string name)
{
    if (Path.IsPathRooted(name)) return File.Exists(name) ? name : null;
    var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
    foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
    {
        var candidate = Path.Combine(dir.Trim(), name);
        if (File.Exists(candidate)) return candidate;
    }
    return null;
}

static string ToRelative(string root, string fullPath) =>
    Path.GetRelativePath(root, fullPath).Replace('\\', '/');

static JsonArray ToJsonArray(IEnumerable<string> items)
{
    var array = new JsonArray();
    foreach (var item in items) array.Add(item);
    return array;
}

string? Single(string name) => values.TryGetValue(name, out var value) ? value : null;

int Number(string name, int fallback, int minimum, int maximum)
{
    var text = Single(name);
    if (text is null) return fallback;
    return int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) && number >= minimum && number <= maximum
        ? number
        : throw new UsageException($"--{name} must be a whole number from {minimum} to {maximum}.");
}

static void ValidateProgressPath(string requested, string repoRoot)
{
    if (string.IsNullOrWhiteSpace(requested)) throw new UsageException("--progress-file cannot be empty.");
    var comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    var full = NormalizePath(requested);
    if (Directory.Exists(full))
    {
        throw new UsageException($"--progress-file '{full}' points to a directory. Choose a separate --progress-file path; nothing was written.");
    }
    if (SameOrUnder(full, repoRoot) && File.Exists(full) && !IsReplaceableProgressFile(full))
    {
        throw new UsageException($"--progress-file '{full}' overlaps an existing repository file under '{NormalizePath(repoRoot)}'. Choose a separate --progress-file path; nothing was written.");
    }
    if (!IsReplaceableProgressFile(full))
    {
        throw new UsageException($"--progress-file '{full}' exists and is not a progress snapshot. Choose a separate --progress-file path; nothing was written.");
    }

    string NormalizePath(string path)
    {
        var expanded = Path.GetFullPath(path);
        var trimmed = expanded.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return trimmed.Length == 0 || trimmed.EndsWith(':') ? expanded : trimmed;
    }

    bool SameOrUnder(string candidate, string directory)
    {
        var fullCandidate = NormalizePath(candidate);
        var fullDirectory = NormalizePath(directory);
        var prefix = fullDirectory.EndsWith(Path.DirectorySeparatorChar) ? fullDirectory : fullDirectory + Path.DirectorySeparatorChar;
        return fullCandidate.Equals(fullDirectory, comparison) || fullCandidate.StartsWith(prefix, comparison);
    }

    static bool IsReplaceableProgressFile(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length == 0) return true;
            using var document = JsonDocument.Parse(stream);
            return document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("schema", out var schema)
                && schema.ValueKind == JsonValueKind.String
                && schema.GetString() == ProgressFile.Schema;
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return false;
        }
    }
}

(Dictionary<string, string>, HashSet<string>) Parse(string[] arguments)
{
    var found = new Dictionary<string, string>(StringComparer.Ordinal);
    var flags = new HashSet<string>(StringComparer.Ordinal);
    for (var index = 0; index < arguments.Length; index++)
    {
        var argument = arguments[index];
        if (!argument.StartsWith('-') || argument.Length == 1)
        {
            throw new ArgumentException($"Unexpected positional argument '{argument}'.");
        }
        var name = argument.TrimStart('-').Replace("-", string.Empty).ToLowerInvariant();
        if (switchOptions.Contains(name))
        {
            flags.Add(name);
        }
        else if (valueOptions.Contains(name))
        {
            if (index + 1 >= arguments.Length) throw new ArgumentException($"{argument} needs a value.");
            if (found.ContainsKey(name)) throw new ArgumentException($"--{name} was given more than once.");
            found[name] = arguments[++index];
        }
        else
        {
            throw new ArgumentException($"Unknown option '{argument}'.");
        }
    }
    return (found, flags);
}

internal sealed class UsageException(string message) : ArgumentException(message);

internal sealed class Reporter : IDisposable
{
    private readonly bool quiet;
    private readonly bool noHeartbeat;
    private readonly Stopwatch watch = Stopwatch.StartNew();
    private readonly Lock gate = new();
    private readonly ProgressFile? file;
    private readonly Timer timer;
    private string current = "starting";
    private double lastLine;
    private bool finished;

    public Reporter(string repoRoot, string? progressPath, TimeSpan heartbeat, bool quiet, bool noHeartbeat)
    {
        this.quiet = quiet;
        this.noHeartbeat = noHeartbeat;
        if (progressPath is not null) file = new ProgressFile(progressPath, "dotnet-benchmark:check-requirements", heartbeat, warning => Write("WARNING", warning));
        if (!quiet) Write("START", $"repoRoot={repoRoot}{(file is null ? string.Empty : $" | progressFile={file.Path}")}");
        Publish("started");
        timer = new Timer(_ => Beat(heartbeat), null, heartbeat, heartbeat);
    }

    public void Phase(string name)
    {
        lock (gate)
        {
            current = name;
            Publish(name);
            if (!quiet) Write("PROGRESS", name);
        }
    }

    public void Finish(bool succeeded, string summary)
    {
        lock (gate)
        {
            if (finished) return;
            finished = true;
            file?.Terminal(succeeded ? "succeeded" : "failed", new ProgressCounts(1, succeeded ? 1 : 0, succeeded ? 0 : 1, 0, 0), summary, new { succeeded, summary });
            Write(succeeded ? "COMPLETE" : "FAILED", summary);
        }
    }

    public void Dispose() => timer.Dispose();

    private void Beat(TimeSpan interval)
    {
        lock (gate)
        {
            if (finished) return;
            Publish("heartbeat");
            if (!quiet && !noHeartbeat && watch.Elapsed.TotalSeconds - lastLine >= interval.TotalSeconds * 0.9)
            {
                Write("HEARTBEAT", $"still {current}");
            }
        }
    }

    private void Publish(string lastEvent) =>
        file?.Running(new ProgressCounts(1, 0, 0, 1, 0), [new ActiveWork(current, Math.Round(watch.Elapsed.TotalSeconds, 1), null)], lastEvent);

    private void Write(string kind, string message)
    {
        lastLine = watch.Elapsed.TotalSeconds;
        Console.Error.WriteLine(FormattableString.Invariant($"[{kind}] {watch.Elapsed.TotalSeconds:0.0}s check-benchmark-requirements | {message}"));
    }
}
