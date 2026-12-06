#!/usr/bin/env dotnet
#:property TargetFramework=net10.0
#:property RollForward=Major
#:property Nullable=enable
#:property LangVersion=latest
#:property PublishAot=false
#:include SampleArtifacts.cs
#:include EngineCache.cs
#:include PrivateCacheDirectory.cs
#:include ProgressFile.cs
#:include GitProcess.cs
#:include ExecutableResolver.cs
#:include windows-owned-process.cs

using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Agentic.Tooling.Diagnostics;

// Command line for the dotnet-csrun artifact helpers in SampleArtifacts.cs (canonical identity, execution-pair generation,
// literal manifest extraction, encoding-preserving source region replacement) and EngineCache.cs (verified engine resolution).
// stdout carries only the machine-readable result; progress, heartbeats, warnings and errors go to stderr.
const string usage = """
    sample-tools identity (--manifest-json <json> | --manifest-file <path>)
    sample-tools pair (--manifest-json <json> | --manifest-file <path>) --image <image> [--engine-path <path>]
    sample-tools extract-manifest (--block <text> | --block-file <path>)
    sample-tools replace-region --path <file> --start <int> (--expected-source <text> | --expected-file <path>) (--replacement-source <text> | --replacement-file <path>)
    sample-tools resolve-engine [--cache-directory <dir>] [--max-age-minutes <0-10080>] [--force-refresh] [--release-api-url <url>] [--timeout-seconds <1-300>]

    output options: --quiet  --no-heartbeat  --heartbeat-seconds <n>  --progress-file <path>
    PowerShell-style option names such as -ManifestJson, -EnginePath and -CacheDirectory are accepted too.
    Exit codes: 0 done, 1 failed, 2 usage error.
    """;

string[] commands = ["identity", "pair", "extract-manifest", "replace-region", "resolve-engine"];
string[] valueOptions =
[
    "manifestjson", "manifestfile", "image", "enginepath",
    "block", "blockfile",
    "path", "start", "expectedsource", "expectedfile", "replacementsource", "replacementfile",
    "cachedirectory", "maxageminutes", "releaseapiurl", "timeoutseconds",
    "heartbeatseconds", "progressfile"
];
string[] switchOptions = ["forcerefresh", "quiet", "noheartbeat"];

var jsonPrettyOptions = SampleArtifacts.PrettyJson;

Console.OutputEncoding = new UTF8Encoding(false);
if (args is [] or ["help" or "--help" or "-h"])
{
    Console.Error.WriteLine(usage);
    return args.Length == 0 ? 2 : 0;
}

string command;
Dictionary<string, string> values;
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
    var requestedProgressPath = Single("progressfile");
    if (requestedProgressPath is not null) ValidateProgressPath(requestedProgressPath);
    var progressPath = requestedProgressPath ?? (command == "resolve-engine"
        ? Path.Combine(Path.GetTempPath(), "dotnet-csrun", "progress", $"resolve-engine-{Guid.NewGuid():N}.json")
        : null);

    reporter = new Reporter(command, progressPath, heartbeat, quiet, noHeartbeat);

    switch (command)
    {
        case "identity":
        {
            var manifestJson = ReadTextOption("manifestjson", "manifestfile", "manifest");
            var identity = SampleArtifacts.ComputeIdentity(manifestJson);
            Console.Out.WriteLine(JsonSerializer.Serialize(identity, jsonPrettyOptions));
            reporter.Finish(true, $"manifestSha256={identity.ManifestSha256[..12]}");
            return 0;
        }
        case "pair":
        {
            var manifestJson = ReadTextOption("manifestjson", "manifestfile", "manifest");
            var image = Single("image");
            if (string.IsNullOrWhiteSpace(image)) throw new UsageException("--image is required.");
            var pair = SampleArtifacts.BuildExecutionPair(manifestJson, image, Single("enginepath"));
            Console.Out.WriteLine(JsonSerializer.Serialize(pair, jsonPrettyOptions));
            reporter.Finish(true, $"generated native and docker wrappers for {image}");
            return 0;
        }
        case "extract-manifest":
        {
            var block = ReadTextOption("block", "blockfile", "block");
            var extracted = SampleArtifacts.ExtractWrapperManifest(block);
            Console.Out.Write(extracted);
            reporter.Finish(true, $"extracted manifest ({extracted.Length} chars)");
            return 0;
        }
        case "replace-region":
        {
            var path = Single("path");
            if (string.IsNullOrWhiteSpace(path)) throw new UsageException("--path is required.");
            var startText = Single("start");
            if (string.IsNullOrWhiteSpace(startText) || !int.TryParse(startText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var start))
                throw new UsageException("--start must be an integer.");
            var expected = ReadAllowEmptyOption("expectedsource", "expectedfile", "expected source");
            var replacement = ReadAllowEmptyOption("replacementsource", "replacementfile", "replacement source");
            SampleArtifacts.ReplaceSourceRegion(path, start, expected, replacement);
            reporter.Finish(true, $"updated {Path.GetFullPath(path)}");
            return 0;
        }
        default: // resolve-engine
        {
            var cacheDir = Single("cachedirectory");
            var maxAge = Number("maxageminutes", 60, 0, 10080);
            var forceRefresh = switches.Contains("forcerefresh");
            var releaseApiUrl = Single("releaseapiurl") ?? EngineCache.OfficialReleaseApiUrl;
            var timeout = TimeSpan.FromSeconds(Number("timeoutseconds", 30, 1, 300));
            var resolved = await EngineCache.ResolveAsync(cacheDir, maxAge, forceRefresh, releaseApiUrl, timeout, reporter.Phase, reporter.Warning, stop.Token);
            Console.Out.WriteLine(JsonSerializer.Serialize(resolved, jsonPrettyOptions));
            reporter.Finish(true, $"source={resolved.Source} tag={resolved.Tag}");
            return 0;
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

string ReadTextOption(string inlineName, string fileName, string label)
{
    var inline = Single(inlineName);
    var file = Single(fileName);
    if (inline is not null && file is not null) throw new UsageException($"Specify either --{inlineName} or --{fileName}, not both.");
    if (file is not null) return File.ReadAllText(file);
    if (string.IsNullOrWhiteSpace(inline)) throw new UsageException($"One of --{inlineName} or --{fileName} is required for {label}.");
    return inline;
}

string ReadAllowEmptyOption(string inlineName, string fileName, string label)
{
    var inline = Single(inlineName);
    var file = Single(fileName);
    if (inline is not null && file is not null) throw new UsageException($"Specify either --{inlineName} or --{fileName}, not both.");
    if (file is not null) return File.ReadAllText(file);
    if (inline is null) throw new UsageException($"One of --{inlineName} or --{fileName} is required for {label}.");
    return inline;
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

void ValidateProgressPath(string requested)
{
    if (string.IsNullOrWhiteSpace(requested)) throw new UsageException("--progress-file cannot be empty.");
    var comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    var full = NormalizePath(requested);
    if (Directory.Exists(full))
    {
        throw new UsageException($"--progress-file '{full}' points to a directory. Choose a separate --progress-file path; nothing was written.");
    }
    foreach (var opt in new[] { "path", "manifestfile", "blockfile", "expectedfile", "replacementfile", "enginepath" })
    {
        if (Single(opt) is { } target && !string.IsNullOrWhiteSpace(target) && string.Equals(full, NormalizePath(target), comparison))
        {
            throw new UsageException($"--progress-file '{full}' overlaps --{opt} '{NormalizePath(target)}'. Choose a separate --progress-file path; nothing was written.");
        }
    }
    if (Single("cachedirectory") is { } cacheDir && !string.IsNullOrWhiteSpace(cacheDir))
    {
        var fullCache = NormalizePath(cacheDir);
        var prefix = fullCache.EndsWith(Path.DirectorySeparatorChar) ? fullCache : fullCache + Path.DirectorySeparatorChar;
        if (full.Equals(fullCache, comparison) || full.StartsWith(prefix, comparison))
        {
            throw new UsageException($"--progress-file '{full}' overlaps --cache-directory '{fullCache}'. Choose a separate --progress-file path; nothing was written.");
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
    private readonly string command;
    private readonly bool quiet;
    private readonly bool noHeartbeat;
    private readonly Stopwatch watch = Stopwatch.StartNew();
    private readonly Lock gate = new();
    private readonly ProgressFile? file;
    private readonly Timer timer;
    private string current = "starting";
    private double lastLine;
    private bool finished;

    public Reporter(string command, string? progressPath, TimeSpan heartbeat, bool quiet, bool noHeartbeat)
    {
        this.command = command;
        this.quiet = quiet;
        this.noHeartbeat = noHeartbeat;
        if (progressPath is not null) file = new ProgressFile(progressPath, $"dotnet-csrun:sample-tools:{command}", heartbeat, warning => Write("WARNING", warning));
        if (!quiet) Write("START", $"{command}{(file is null ? string.Empty : $" | progressFile={file.Path}")}");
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

    public void Warning(string message)
    {
        lock (gate) Write("WARNING", message);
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
        Console.Error.WriteLine(FormattableString.Invariant($"[{kind}] {watch.Elapsed.TotalSeconds:0.0}s sample-tools {command} | {message}"));
    }
}
