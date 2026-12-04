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
#:include TestInspection.cs
#:include PackageResolution.cs
#:include MigrationVerification.cs

using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Agentic.Tooling.Diagnostics;

// Inspects .NET xUnit projects, resolves anchored compatible Codebelt/xUnit package sets, and verifies
// completed entrypoint-owned host migrations. stdout carries the established output; stderr carries progress.
const string usage = """
    dotnet-test inspect [--repo-root <dir>] [--project-path <path>]
                        [--expected-web-pattern Focused|Shared] [--expected-application-pattern Focused|Shared]
                        [--max-parallel <1-8>] [--timeout-seconds <1-300>]
    dotnet-test resolve-packages --target-framework <tfm> [--target-framework <tfm> ...] --role Unit|WebFunctional|ApplicationFunctional
                                 [--package-id <id> ...] [--xunit-anchor-package-id <id>] [--xunit-anchor-version <ver>]
                                 [--maximum-candidates <1-100>] [--cache-directory <dir>] [--trace-file <path>]
                                 [--service-index-url <url>] [--max-parallel <1-16>] [--timeout-seconds <1-300>]
    dotnet-test verify [--repo-root <dir>] --project-path <path>
                       (--expected-web-pattern Focused|Shared | --expected-application-pattern Focused|Shared) [--json]
                       [--timeout-seconds <1-300>]

    output options: --quiet  --no-heartbeat  --heartbeat-seconds <n>  --progress-file <path>
    PowerShell-style option names such as -RepoRoot, -ProjectPath, -TargetFramework and -ExpectedWebPattern are accepted too.
    Exit codes: 0 passed, 1 failed (or migration violations), 2 usage error (or inspect postcondition failed).
    """;

string[] commands = ["inspect", "resolve-packages", "verify"];
string[] repeatableOptions = ["targetframework", "packageid"];
string[] valueOptions =
[
    "reporoot", "projectpath", "expectedwebpattern", "expectedapplicationpattern",
    "targetframework", "role", "packageid", "xunitanchorpackageid", "xunitanchorversion",
    "maximumcandidates", "cachedirectory", "tracefile", "serviceindexurl", "restoreexecutable",
    "maxparallel", "timeoutseconds", "heartbeatseconds", "progressfile"
];
string[] switchOptions = ["json", "quiet", "noheartbeat"];

var jsonOptions = new JsonSerializerOptions
{
    WriteIndented = true,
    Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
};

Console.OutputEncoding = new UTF8Encoding(false);
if (args is [] or ["help" or "--help" or "-h"])
{
    Console.Error.WriteLine(usage);
    return args.Length == 0 ? 2 : 0;
}

string command;
Dictionary<string, List<string>> values;
HashSet<string> switches;
try
{
    command = args[0].ToLowerInvariant();
    if (!commands.Contains(command)) throw new ArgumentException($"Unknown command '{args[0]}'.");
    (values, switches) = Parse(args[1..]);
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
    var quiet = switches.Contains("quiet");
    var noHeartbeat = switches.Contains("noheartbeat");
    var heartbeat = TimeSpan.FromSeconds(Number("heartbeatseconds", 10, 1, 3600));
    var timeout = TimeSpan.FromSeconds(Number("timeoutseconds", 60, 1, 300));
    var requestedProgressPath = Single("progressfile");
    if (requestedProgressPath is not null) ValidateProgressPath(requestedProgressPath);
    var progressPath = requestedProgressPath ?? Path.Combine(Path.GetTempPath(), "dotnet-test", "progress", $"{command}-{Guid.NewGuid():N}.json");

    var scope = command == "resolve-packages"
        ? $"{Single("role") ?? "?"} ({string.Join(';', ListValues("targetframework"))})"
        : Single("projectpath") ?? Single("reporoot") ?? Directory.GetCurrentDirectory();
    reporter = new Reporter(command, scope, progressPath, heartbeat, quiet, noHeartbeat);

    switch (command)
    {
        case "inspect":
        {
            var repoRoot = Single("reporoot") ?? Directory.GetCurrentDirectory();
            var projectPath = Single("projectpath");
            var expectedWeb = ValidatePattern("expected-web-pattern", Single("expectedwebpattern"));
            var expectedApp = ValidatePattern("expected-application-pattern", Single("expectedapplicationpattern"));
            var maxParallel = Number("maxparallel", 4, 1, 8);
            var output = await TestInspection.InspectAsync(
                repoRoot, projectPath, expectedWeb, expectedApp, maxParallel, timeout, reporter.Items, stop.Token);
            Console.Out.WriteLine(output.Report.ToJsonString(jsonOptions));
            if (output.PostconditionFailed)
            {
                reporter.Finish(false, $"inspected {output.Report["projectCount"]} project(s); postcondition blockers found");
                return 2;
            }
            reporter.Finish(true, $"inspected {output.Report["projectCount"]} project(s)");
            return 0;
        }
        case "resolve-packages":
        {
            var frameworks = ListValues("targetframework").SelectMany(f => f.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)).ToList();
            if (frameworks.Count == 0) throw new UsageException("--target-framework is required.");
            var role = Single("role");
            if (role is not ("Unit" or "WebFunctional" or "ApplicationFunctional"))
                throw new UsageException("--role must be Unit, WebFunctional, or ApplicationFunctional.");
            var packageIds = ListValues("packageid").SelectMany(p => p.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)).ToList();
            var maxCandidates = ResolveMaximumCandidates();
            var cacheDir = Single("cachedirectory") ?? Environment.GetEnvironmentVariable("DOTNET_TEST_RESOLVER_CACHE_DIR");
            var traceFile = Single("tracefile") ?? Environment.GetEnvironmentVariable("DOTNET_TEST_RESOLVER_TRACE_FILE");
            var serviceIndexUrl = Single("serviceindexurl") ?? PackageResolution.DefaultServiceIndexUrl;
            var maxParallel = Number("maxparallel", 8, 1, 16);
            var restoreExe = Single("restoreexecutable");
            var result = await PackageResolution.ResolveAsync(
                frameworks,
                role,
                packageIds.Count > 0 ? packageIds : null,
                Single("xunitanchorpackageid"),
                Single("xunitanchorversion"),
                maxCandidates,
                cacheDir,
                traceFile,
                serviceIndexUrl,
                maxParallel,
                timeout,
                restoreExe,
                reporter.Phase,
                reporter.Items,
                stop.Token);
            Console.Out.WriteLine(result.ToJsonString(jsonOptions));
            reporter.Finish(true, $"resolved {result["packages"]!.AsArray().Count} package(s) (cacheHit={result["cache"]!["hit"]})");
            return 0;
        }
        default: // verify
        {
            var repoRoot = Single("reporoot") ?? Directory.GetCurrentDirectory();
            var projectPath = Single("projectpath");
            if (string.IsNullOrWhiteSpace(projectPath)) throw new UsageException("--project-path is required.");
            var expectedWeb = ValidatePattern("expected-web-pattern", Single("expectedwebpattern"));
            var expectedApp = ValidatePattern("expected-application-pattern", Single("expectedapplicationpattern"));
            if (expectedWeb is null && expectedApp is null)
                throw new UsageException("Specify --expected-web-pattern or --expected-application-pattern. The gate verifies a named target pattern; without one there is nothing to verify.");
            if (expectedWeb is not null && expectedApp is not null)
                throw new UsageException("ExpectedWebPattern and ExpectedApplicationPattern are mutually exclusive.");

            var verified = await MigrationVerification.VerifyAsync(
                repoRoot, projectPath, expectedWeb, expectedApp, timeout, reporter.Phase, stop.Token);
            Console.Out.WriteLine(verified.VerdictText);
            if (switches.Contains("json"))
            {
                Console.Out.WriteLine(verified.Payload.ToJsonString(jsonOptions));
            }
            reporter.Finish(!verified.Failed, $"result={verified.Payload["result"]}");
            return verified.Failed ? 1 : 0;
        }
    }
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

static string? ValidatePattern(string optionName, string? value)
{
    if (string.IsNullOrWhiteSpace(value)) return null;
    if (value is "Focused" or "Shared") return value;
    throw new UsageException($"--{optionName} must be Focused or Shared. Found '{value}'.");
}

int ResolveMaximumCandidates()
{
    var explicitText = Single("maximumcandidates");
    if (explicitText is not null)
    {
        return int.TryParse(explicitText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed is >= 1 and <= 100
            ? parsed
            : throw new UsageException($"MaximumCandidates must be between 1 and 100. Found '{explicitText}'.");
    }
    var envText = Environment.GetEnvironmentVariable("DOTNET_TEST_MAXIMUM_CANDIDATES");
    if (!string.IsNullOrWhiteSpace(envText))
    {
        if (!int.TryParse(envText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
            throw new ArgumentException($"DOTNET_TEST_MAXIMUM_CANDIDATES must be an integer. Found '{envText}'.");
        if (parsed is < 1 or > 100)
            throw new ArgumentException($"MaximumCandidates must be between 1 and 100. Found '{parsed}'.");
        return parsed;
    }
    return 30;
}

List<string> ListValues(string name) => values.TryGetValue(name, out var list) ? list : [];

string? Single(string name) => values.TryGetValue(name, out var list)
    ? list.Count == 1 ? list[0] : throw new UsageException($"--{name} was given more than once.")
    : null;

int Number(string name, int fallback, int minimum, int maximum)
{
    var text = Single(name);
    if (text is null) return fallback;
    return int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) && number >= minimum && number <= maximum
        ? number
        : throw new UsageException($"--{name} must be a whole number from {minimum} to {maximum}.");
}

void ValidateProgressPath(string requested)
{
    if (string.IsNullOrWhiteSpace(requested)) throw new UsageException("--progress-file cannot be empty.");
    var comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    var full = NormalizePath(requested);
    if (Directory.Exists(full))
    {
        throw new UsageException($"--progress-file '{full}' points to a directory. Choose a separate --progress-file path; nothing was written.");
    }
    foreach (var opt in new[] { "projectpath", "tracefile" })
    {
        if (Single(opt) is { } target && !string.IsNullOrWhiteSpace(target))
        {
            var resolved = Path.IsPathRooted(target) ? target : Path.Combine(Single("reporoot") ?? Directory.GetCurrentDirectory(), target);
            if (string.Equals(full, NormalizePath(resolved), comparison))
                throw new UsageException($"--progress-file '{full}' overlaps --{opt} '{NormalizePath(resolved)}'. Choose a separate --progress-file path; nothing was written.");
        }
    }
    foreach (var dirOpt in new[] { "reporoot", "cachedirectory" })
    {
        if (Single(dirOpt) is { } dir && !string.IsNullOrWhiteSpace(dir))
        {
            var fullDir = NormalizePath(dir);
            var prefix = fullDir.EndsWith(Path.DirectorySeparatorChar) ? fullDir : fullDir + Path.DirectorySeparatorChar;
            if (full.Equals(fullDir, comparison) || (full.StartsWith(prefix, comparison) && File.Exists(full) && !IsReplaceableProgressFile(full)))
            {
                throw new UsageException($"--progress-file '{full}' overlaps --{dirOpt} '{fullDir}'. Choose a separate --progress-file path; nothing was written.");
            }
        }
    }
    if (!IsReplaceableProgressFile(full))
    {
        throw new UsageException($"--progress-file '{full}' exists and is not a progress snapshot. Choose a separate --progress-file path; nothing was written.");
    }

    static string NormalizePath(string path)
    {
        var expanded = Path.GetFullPath(path);
        var trimmed = expanded.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return trimmed.Length == 0 || trimmed.EndsWith(':') ? expanded : trimmed;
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

(Dictionary<string, List<string>>, HashSet<string>) Parse(string[] arguments)
{
    var found = new Dictionary<string, List<string>>(StringComparer.Ordinal);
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
            if (!found.TryGetValue(name, out var list)) found[name] = list = [];
            if (!repeatableOptions.Contains(name) && list.Count > 0) throw new ArgumentException($"--{name} was given more than once.");
            list.Add(arguments[++index]);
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
    private readonly string command;
    private readonly bool quiet;
    private readonly bool noHeartbeat;
    private readonly Stopwatch watch = Stopwatch.StartNew();
    private readonly Lock gate = new();
    private readonly ProgressFile? file;
    private readonly Timer timer;
    private string current = "starting";
    private int total, completed, failed, active;
    private double lastLine, lastItemLine = double.MinValue;
    private bool finished;

    public Reporter(string command, string scope, string? progressPath, TimeSpan heartbeat, bool quiet, bool noHeartbeat)
    {
        this.command = command;
        this.quiet = quiet;
        this.noHeartbeat = noHeartbeat;
        if (progressPath is not null) file = new ProgressFile(progressPath, $"dotnet-test:{command}", heartbeat, warning => Write("WARNING", warning));
        if (!quiet) Write("START", $"{command} {scope}{(file is null ? string.Empty : $" | progressFile={file.Path}")}");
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

    public void Items(int total, int completed, int failed, int active)
    {
        lock (gate)
        {
            var changed = completed != this.completed || total != this.total || failed != this.failed;
            (this.total, this.completed, this.failed, this.active) = (total, completed, failed, active);
            current = command == "inspect" ? "inspecting projects" : "reading NuGet feeds";
            if (!changed) return;
            Publish($"completed {completed} of {total}");
            var now = watch.Elapsed.TotalSeconds;
            if (!quiet && (completed + failed == total || now - lastItemLine >= 1))
            {
                lastItemLine = now;
                Write("PROGRESS", $"{current}: {completed}/{total} done, {failed} failed, {active} active");
            }
        }
    }

    public void Finish(bool succeeded, string summary)
    {
        lock (gate)
        {
            if (finished) return;
            finished = true;
            file?.Terminal(succeeded ? "succeeded" : "failed", Counts(), summary, new { succeeded, summary });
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
                var detail = total > 0 ? $" ({completed}/{total} done, {active} active)" : string.Empty;
                Write("HEARTBEAT", $"still {current}{detail}");
            }
        }
    }

    private ProgressCounts Counts() => new(total, completed, failed, active, Math.Max(total - completed - failed - active, 0));

    private void Publish(string lastEvent) =>
        file?.Running(Counts(), active > 0 || total == 0 ? [new ActiveWork(current, Math.Round(watch.Elapsed.TotalSeconds, 1), null)] : [], lastEvent);

    private void Write(string kind, string message)
    {
        lastLine = watch.Elapsed.TotalSeconds;
        Console.Error.WriteLine(FormattableString.Invariant($"[{kind}] {watch.Elapsed.TotalSeconds:0.0}s dotnet-test {command} | {message}"));
    }
}
