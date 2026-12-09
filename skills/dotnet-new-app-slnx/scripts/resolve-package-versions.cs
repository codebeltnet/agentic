#!/usr/bin/env dotnet
#:property TargetFramework=net10.0
#:property RollForward=Major
#:property Nullable=enable
#:property LangVersion=latest
#:property PublishAot=false
#:include ProgressFile.cs

using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using Agentic.Tooling.Diagnostics;

// Resolves stable listed NuGet candidate versions for placeholders in Directory.Packages.props.
// stdout carries only the JSON map; progress, heartbeats, warnings and errors go to stderr.
const string defaultServiceIndex = "https://api.nuget.org/v3/index.json";
const string usage = """
    resolve-package-versions --target-framework <tfm> [--template-path <path>] [--service-index-url <url>]
                             [--max-parallel <1-16>] [--timeout-seconds <1-300>]
                             [--quiet] [--no-heartbeat] [--heartbeat-seconds <n>] [--progress-file <path>]
    PowerShell-style names such as -TargetFramework and -TemplatePath are accepted too.
    Exit codes: 0 done, 1 failed, 2 usage error.
    """;

string[] valueOptions = ["targetframework", "templatepath", "serviceindexurl", "maxparallel", "timeoutseconds", "heartbeatseconds", "progressfile"];
string[] switchOptions = ["quiet", "noheartbeat"];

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
    var targetFramework = Single("targetframework");
    if (string.IsNullOrWhiteSpace(targetFramework))
    {
        throw new UsageException("--target-framework is required.");
    }

    var templatePath = ResolveTemplatePath(Single("templatepath"));
    if (!File.Exists(templatePath))
    {
        throw new FileNotFoundException($"Template file not found: {templatePath}", templatePath);
    }

    var serviceIndexUrl = Single("serviceindexurl") ?? defaultServiceIndex;
    var maxParallel = Number("maxparallel", 8, 1, 16);
    var timeout = TimeSpan.FromSeconds(Number("timeoutseconds", 15, 1, 300));
    var heartbeat = TimeSpan.FromSeconds(Number("heartbeatseconds", 10, 1, 3600));
    var quiet = switches.Contains("quiet");
    var noHeartbeat = switches.Contains("noheartbeat");

    var requestedProgressPath = Single("progressfile");
    if (requestedProgressPath is not null) ValidateProgressPath(requestedProgressPath, templatePath);
    var progressPath = requestedProgressPath;

    reporter = new Reporter(targetFramework, progressPath, heartbeat, quiet, noHeartbeat);

    var entries = ReadTemplateEntries(templatePath);
    if (entries.Count == 0)
    {
        throw new InvalidOperationException($"No PackageVersion entries found in {templatePath}");
    }

    // The output is keyed by placeholder, so a shared one would silently keep only the last package's versions.
    if (entries.GroupBy(entry => entry.Placeholder, StringComparer.Ordinal).FirstOrDefault(group => group.Count() > 1) is { } duplicate)
    {
        throw new InvalidOperationException($"Version placeholder '{duplicate.Key}' is used by more than one PackageVersion in {templatePath}: {string.Join(", ", duplicate.Select(entry => entry.PackageId))}.");
    }

    using var handler = new SocketsHttpHandler { AutomaticDecompression = DecompressionMethods.All };
    using var http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
    http.DefaultRequestHeaders.UserAgent.ParseAdd("codebeltnet-agentic-scaffold-resolver/1.0");

    reporter.Phase("reading NuGet service index");
    var registrationBase = await GetRegistrationBaseAsync(http, serviceIndexUrl, timeout, stop.Token);

    var resolved = new (string Placeholder, string PackageId, List<string> Versions)[entries.Count];
    var total = entries.Count;
    var completed = 0;
    var failed = 0;
    var active = 0;
    reporter.Reads(total, 0, 0, 0);

    using var gate = new SemaphoreSlim(maxParallel, maxParallel);
    var tasks = entries.Select(async (entry, index) =>
    {
        await gate.WaitAsync(stop.Token);
        var nowActive = Interlocked.Increment(ref active);
        reporter.Reads(total, Volatile.Read(ref completed), Volatile.Read(ref failed), nowActive);
        try
        {
            var versions = await ResolvePackageVersionsAsync(http, registrationBase, entry.PackageId, timeout, stop.Token);
            resolved[index] = (entry.Placeholder, entry.PackageId, versions);
            var nowCompleted = Interlocked.Increment(ref completed);
            nowActive = Interlocked.Decrement(ref active);
            reporter.Reads(total, nowCompleted, Volatile.Read(ref failed), nowActive);
        }
        catch
        {
            var nowFailed = Interlocked.Increment(ref failed);
            nowActive = Interlocked.Decrement(ref active);
            reporter.Reads(total, Volatile.Read(ref completed), nowFailed, nowActive);
            throw;
        }
        finally
        {
            gate.Release();
        }
    }).ToArray();

    await Task.WhenAll(tasks);

    var output = new JsonObject();
    foreach (var item in resolved)
    {
        var candidates = new JsonArray();
        foreach (var version in item.Versions) candidates.Add(version);
        output[item.Placeholder] = new JsonObject
        {
            ["package_id"] = item.PackageId,
            ["version"] = item.Versions[0],
            ["candidate_versions"] = candidates,
            ["target_framework"] = targetFramework,
            ["compatibility_status"] = "provisional",
        };
    }

    reporter.Warning("Inspect package assets and dependency ranges, then restore and build the combined scaffold for the selected framework before accepting a candidate.");
    Console.Out.WriteLine(output.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
    reporter.Finish(true, $"resolved {resolved.Length} package placeholder(s) for {targetFramework}");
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
    return 1;
}
finally
{
    reporter?.Dispose();
}

static List<(string PackageId, string Placeholder)> ReadTemplateEntries(string templatePath)
{
    var document = XDocument.Load(templatePath);
    var list = new List<(string, string)>();
    var root = document.Root;
    if (root is null || root.Name.LocalName != "Project") return list;
    foreach (var group in root.Elements().Where(e => e.Name.LocalName == "ItemGroup"))
    {
        foreach (var node in group.Elements().Where(e => e.Name.LocalName == "PackageVersion"))
        {
            var include = node.Attribute("Include")?.Value;
            var version = node.Attribute("Version")?.Value;
            if (!string.IsNullOrWhiteSpace(include) && !string.IsNullOrWhiteSpace(version))
            {
                list.Add((include, version));
            }
        }
    }
    return list;
}

static async Task<string> GetRegistrationBaseAsync(HttpClient http, string serviceIndexUrl, TimeSpan timeout, CancellationToken token)
{
    using var document = await GetJsonAsync(http, serviceIndexUrl, timeout, token);
    if (document.RootElement.TryGetProperty("resources", out var resources) && resources.ValueKind == JsonValueKind.Array)
    {
        foreach (var resource in resources.EnumerateArray())
        {
            // JSON-LD allows @type to be one type or an array of them.
            if (resource.TryGetProperty("@type", out var typeProp)
                && (typeProp.ValueKind == JsonValueKind.Array ? typeProp.EnumerateArray().ToArray() : [typeProp])
                    .Any(type => type.ValueKind == JsonValueKind.String && type.GetString() == "RegistrationsBaseUrl/3.6.0")
                && resource.TryGetProperty("@id", out var idProp)
                && !string.IsNullOrWhiteSpace(idProp.GetString()))
            {
                return idProp.GetString()!;
            }
        }
    }
    throw new InvalidOperationException("Could not locate RegistrationsBaseUrl/3.6.0 in the NuGet service index.");
}

static async Task<List<string>> ResolvePackageVersionsAsync(HttpClient http, string registrationBase, string packageId, TimeSpan timeout, CancellationToken token)
{
    var indexUrl = $"{registrationBase.TrimEnd('/')}/{packageId.ToLowerInvariant()}/index.json";
    using var index = await GetJsonAsync(http, indexUrl, timeout, token);
    var versions = new List<string>();
    if (index.RootElement.TryGetProperty("items", out var pages) && pages.ValueKind == JsonValueKind.Array)
    {
        foreach (var page in pages.EnumerateArray())
        {
            if (page.TryGetProperty("items", out var inlineLeaves) && inlineLeaves.ValueKind == JsonValueKind.Array)
            {
                CollectLeaves(inlineLeaves, versions);
            }
            else if (page.TryGetProperty("@id", out var pageUrlProp) && !string.IsNullOrWhiteSpace(pageUrlProp.GetString()))
            {
                using var remotePage = await GetJsonAsync(http, pageUrlProp.GetString()!, timeout, token);
                if (remotePage.RootElement.TryGetProperty("items", out var remoteLeaves) && remoteLeaves.ValueKind == JsonValueKind.Array)
                {
                    CollectLeaves(remoteLeaves, versions);
                }
            }
        }
    }

    var sorted = versions
        .Select(v => (Raw: v, Parsed: ParseVersionKey(v)))
        .OrderByDescending(item => item.Parsed)
        .Select(item => item.Raw)
        .ToList();

    if (sorted.Count == 0)
    {
        throw new InvalidOperationException($"No stable listed versions returned for {packageId} from {indexUrl}");
    }
    return sorted;

    static void CollectLeaves(JsonElement leaves, List<string> target)
    {
        foreach (var leaf in leaves.EnumerateArray())
        {
            if (!leaf.TryGetProperty("catalogEntry", out var entry) || entry.ValueKind != JsonValueKind.Object) continue;
            var listed = entry.TryGetProperty("listed", out var listedProp) && listedProp.ValueKind == JsonValueKind.True;
            var version = entry.TryGetProperty("version", out var versionProp) ? versionProp.GetString() : null;
            if (listed && !string.IsNullOrWhiteSpace(version) && !version.Split('+', 2)[0].Contains('-'))
            {
                target.Add(version);
            }
        }
    }
}

static Version ParseVersionKey(string versionText)
{
    var core = versionText.Split('+', 2)[0];
    return Version.TryParse(core, out var parsed)
        ? new Version(parsed.Major, Math.Max(parsed.Minor, 0), Math.Max(parsed.Build, 0), Math.Max(parsed.Revision, 0))
        : throw new FormatException($"Could not parse version '{versionText}'.");
}

static async Task<JsonDocument> GetJsonAsync(HttpClient http, string url, TimeSpan timeout, CancellationToken token)
{
    using var linked = CancellationTokenSource.CreateLinkedTokenSource(token);
    linked.CancelAfter(timeout);
    try
    {
        using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, linked.Token);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(linked.Token);
        return await JsonDocument.ParseAsync(stream, cancellationToken: linked.Token);
    }
    catch (OperationCanceledException) when (!token.IsCancellationRequested)
    {
        throw new TimeoutException($"Timed out after {timeout.TotalSeconds:0.#}s requesting {url}.");
    }
}

static string ResolveTemplatePath(string? supplied)
{
    if (!string.IsNullOrWhiteSpace(supplied)) return Path.GetFullPath(supplied);
    foreach (var start in new[] { AppContext.GetData("EntryPointFileDirectoryPath") as string, AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
    {
        if (string.IsNullOrWhiteSpace(start)) continue;
        for (var directory = new DirectoryInfo(start); directory is not null; directory = directory.Parent)
        {
            var candidate = Path.Combine(directory.FullName, "assets", "shared", "Directory.Packages.props");
            if (File.Exists(candidate)) return candidate;
            var skillCandidate = Path.Combine(directory.FullName, "skills", "dotnet-new-app-slnx", "assets", "shared", "Directory.Packages.props");
            if (File.Exists(skillCandidate)) return skillCandidate;
        }
    }
    throw new FileNotFoundException("Default template assets/shared/Directory.Packages.props was not found next to this tool.");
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

static void ValidateProgressPath(string requested, string templatePath)
{
    if (string.IsNullOrWhiteSpace(requested)) throw new UsageException("--progress-file cannot be empty.");
    var comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    var full = NormalizePath(requested);
    if (Directory.Exists(full))
    {
        throw new UsageException($"--progress-file '{full}' points to a directory. Choose a separate --progress-file path; nothing was written.");
    }
    if (string.Equals(full, NormalizePath(templatePath), comparison))
    {
        throw new UsageException($"--progress-file '{full}' overlaps --template-path '{NormalizePath(templatePath)}'. Choose a separate --progress-file path; nothing was written.");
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
    private readonly bool quiet;
    private readonly bool noHeartbeat;
    private readonly Stopwatch watch = Stopwatch.StartNew();
    private readonly Lock gate = new();
    private readonly ProgressFile? file;
    private readonly Timer timer;
    private string current = "starting";
    private int total, completed, failed, active;
    private double lastLine, lastReadLine = double.MinValue;
    private bool finished;

    public Reporter(string targetFramework, string? progressPath, TimeSpan heartbeat, bool quiet, bool noHeartbeat)
    {
        this.quiet = quiet;
        this.noHeartbeat = noHeartbeat;
        if (progressPath is not null) file = new ProgressFile(progressPath, "dotnet-new-app-slnx:resolve-package-versions", heartbeat, warning => Write("WARNING", warning));
        if (!quiet) Write("START", $"targetFramework={targetFramework}{(file is null ? string.Empty : $" | progressFile={file.Path}")}");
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

    public void Reads(int total, int completed, int failed, int active)
    {
        lock (gate)
        {
            var changed = completed != this.completed || total != this.total || failed != this.failed;
            (this.total, this.completed, this.failed, this.active) = (total, completed, failed, active);
            current = "resolving package registrations";
            if (!changed) return;
            Publish($"resolved {completed} of {total}");
            var now = watch.Elapsed.TotalSeconds;
            if (!quiet && (completed == total || now - lastReadLine >= 1))
            {
                lastReadLine = now;
                Write("PROGRESS", $"packages: {completed}/{total} done, {failed} failed, {active} active");
            }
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
                var reads = total > 0 ? $" ({completed}/{total} done, {active} active)" : string.Empty;
                Write("HEARTBEAT", $"still {current}{reads}");
            }
        }
    }

    private ProgressCounts Counts() => new(total, completed, failed, active, Math.Max(total - completed - active, 0));

    private void Publish(string lastEvent) =>
        file?.Running(Counts(), active > 0 || total == 0 ? [new ActiveWork(current, Math.Round(watch.Elapsed.TotalSeconds, 1), null)] : [], lastEvent);

    private void Write(string kind, string message)
    {
        lastLine = watch.Elapsed.TotalSeconds;
        Console.Error.WriteLine(FormattableString.Invariant($"[{kind}] {watch.Elapsed.TotalSeconds:0.0}s resolve-package-versions | {message}"));
    }
}
