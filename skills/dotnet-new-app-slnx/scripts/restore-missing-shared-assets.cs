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
using System.Text.Json;
using Agentic.Tooling.Diagnostics;

// Detects missing shared scaffold assets (including dotfiles) and restores them from upstream.
// Reports status lines on stdout; progress, heartbeats and errors go to stderr.
const string usage = """
    restore-missing-shared-assets [--skill-root <path>] [--dry-run] [--max-parallel <1-16>]
                                  [--timeout-seconds <1-300>] [--quiet] [--no-heartbeat]
                                  [--heartbeat-seconds <n>] [--progress-file <path>]
    PowerShell-style names such as -SkillRoot and -DryRun are accepted too.
    Exit codes: 0 restored or nothing missing, 1 missing manifest or upstream failure, 2 usage error.
    """;

string[] valueOptions = ["skillroot", "maxparallel", "timeoutseconds", "heartbeatseconds", "progressfile"];
string[] switchOptions = ["dryrun", "quiet", "noheartbeat"];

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
    var skillRoot = ResolveSkillRoot(Single("skillroot"));
    var manifestPath = Path.Combine(skillRoot, "assets", "shared.manifest.json");
    var dryRun = switches.Contains("dryrun");
    var maxParallel = Number("maxparallel", 4, 1, 16);
    var timeout = TimeSpan.FromSeconds(Number("timeoutseconds", 30, 1, 300));
    var heartbeat = TimeSpan.FromSeconds(Number("heartbeatseconds", 10, 1, 3600));
    var quiet = switches.Contains("quiet");
    var noHeartbeat = switches.Contains("noheartbeat");

    var requestedProgressPath = Single("progressfile");
    if (requestedProgressPath is not null) ValidateProgressPath(requestedProgressPath, skillRoot, manifestPath);
    var progressPath = requestedProgressPath ?? Path.Combine(Path.GetTempPath(), "dotnet-scaffold-assets", "progress", $"restore-{Guid.NewGuid():N}.json");

    reporter = new Reporter(skillRoot, progressPath, heartbeat, quiet, noHeartbeat);

    if (!File.Exists(manifestPath))
    {
        var message = $"Manifest not found at: {manifestPath}";
        Console.Error.WriteLine(message);
        reporter.Finish(false, message);
        return 1;
    }

    using var manifestDoc = JsonDocument.Parse(await File.ReadAllTextAsync(manifestPath, stop.Token));
    var root = manifestDoc.RootElement;
    var upstream = root.GetProperty("upstream");
    var repoUrl = upstream.GetProperty("repo").GetString() ?? throw new InvalidOperationException("Manifest upstream.repo is missing.");
    var branch = upstream.GetProperty("branch").GetString() ?? throw new InvalidOperationException("Manifest upstream.branch is missing.");
    var remoteRoot = upstream.GetProperty("root").GetString() ?? throw new InvalidOperationException("Manifest upstream.root is missing.");
    var files = root.GetProperty("files").EnumerateArray().Select(item => item.GetString()!).Where(item => !string.IsNullOrWhiteSpace(item)).ToList();

    var localRoot = Path.Combine(skillRoot, "assets", "shared");
    var rawBase = repoUrl.Replace("https://github.com", "https://raw.githubusercontent.com", StringComparison.Ordinal).TrimEnd('/');
    rawBase = $"{rawBase}/{branch}/{remoteRoot.Trim('/')}";

    var missing = new List<string>();
    foreach (var file in files)
    {
        var localPath = Path.Combine(localRoot, file.Replace('/', Path.DirectorySeparatorChar));
        if (!File.Exists(localPath))
        {
            missing.Add(file);
        }
    }

    if (missing.Count == 0)
    {
        Console.Out.WriteLine("✅ All shared assets present — nothing to restore.");
        reporter.Finish(true, "all shared assets present");
        return 0;
    }

    Console.Out.WriteLine($"⚠️  Missing shared assets ({missing.Count}):");
    foreach (var file in missing)
    {
        Console.Out.WriteLine($"   - {file}");
    }

    if (dryRun)
    {
        Console.Out.WriteLine();
        Console.Out.WriteLine("[DryRun] No files downloaded.");
        reporter.Finish(true, $"dry run listed {missing.Count} missing asset(s)");
        return 0;
    }

    Console.Out.WriteLine();
    Console.Out.WriteLine($"Restoring from upstream: {repoUrl} (branch: {branch})");

    using var handler = new SocketsHttpHandler { AutomaticDecompression = DecompressionMethods.All };
    using var http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
    http.DefaultRequestHeaders.UserAgent.ParseAdd("codebeltnet-agentic-shared-assets/1.0");

    var outcomes = new (string File, bool Ok, string? Error)[missing.Count];
    var total = missing.Count;
    var completed = 0;
    var failedCount = 0;
    var active = 0;
    reporter.Downloads(total, 0, 0, 0);

    using var gate = new SemaphoreSlim(maxParallel, maxParallel);
    var tasks = missing.Select(async (file, index) =>
    {
        await gate.WaitAsync(stop.Token);
        var nowActive = Interlocked.Increment(ref active);
        reporter.Downloads(total, Volatile.Read(ref completed), Volatile.Read(ref failedCount), nowActive);
        try
        {
            var url = $"{rawBase}/{file.TrimStart('/')}";
            var dest = Path.Combine(localRoot, file.Replace('/', Path.DirectorySeparatorChar));
            var destDir = Path.GetDirectoryName(dest)!;
            Directory.CreateDirectory(destDir);

            var bytes = await DownloadBytesAsync(http, url, timeout, stop.Token);
            var tempFile = Path.Combine(destDir, $".{Path.GetFileName(dest)}.{Guid.NewGuid():N}.tmp");
            try
            {
                await File.WriteAllBytesAsync(tempFile, bytes, stop.Token);
                File.Move(tempFile, dest, overwrite: true);
            }
            catch
            {
                try { if (File.Exists(tempFile)) File.Delete(tempFile); } catch { }
                throw;
            }

            outcomes[index] = (file, true, null);
            var nowCompleted = Interlocked.Increment(ref completed);
            nowActive = Interlocked.Decrement(ref active);
            reporter.Downloads(total, nowCompleted, Volatile.Read(ref failedCount), nowActive);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !stop.IsCancellationRequested)
        {
            outcomes[index] = (file, false, exception.Message);
            var nowFailed = Interlocked.Increment(ref failedCount);
            nowActive = Interlocked.Decrement(ref active);
            reporter.Downloads(total, Volatile.Read(ref completed), nowFailed, nowActive);
        }
        finally
        {
            gate.Release();
        }
    }).ToArray();

    await Task.WhenAll(tasks);

    var restored = new List<string>();
    var failed = new List<string>();
    foreach (var outcome in outcomes)
    {
        if (outcome.Ok)
        {
            Console.Out.WriteLine($"  ↓ {outcome.File} ✓");
            restored.Add(outcome.File);
        }
        else
        {
            Console.Out.WriteLine($"  ↓ {outcome.File} ✗ ({outcome.Error})");
            failed.Add(outcome.File);
        }
    }

    if (restored.Count > 0)
    {
        Console.Out.WriteLine();
        Console.Out.WriteLine($"✅ Restored {restored.Count} file(s).");
    }

    if (failed.Count > 0)
    {
        Console.Out.WriteLine($"❌ Failed to restore {failed.Count} file(s):");
        foreach (var file in failed)
        {
            Console.Out.WriteLine($"   - {file}");
        }
        reporter.Finish(false, $"restored {restored.Count}, failed {failed.Count}");
        return 1;
    }

    reporter.Finish(true, $"restored {restored.Count} file(s)");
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

static async Task<byte[]> DownloadBytesAsync(HttpClient http, string url, TimeSpan timeout, CancellationToken token)
{
    using var linked = CancellationTokenSource.CreateLinkedTokenSource(token);
    linked.CancelAfter(timeout);
    try
    {
        using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, linked.Token);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsByteArrayAsync(linked.Token);
    }
    catch (OperationCanceledException) when (!token.IsCancellationRequested)
    {
        throw new TimeoutException($"Timed out after {timeout.TotalSeconds:0.#}s downloading {url}.");
    }
}

static string ResolveSkillRoot(string? supplied)
{
    if (!string.IsNullOrWhiteSpace(supplied)) return Path.GetFullPath(supplied);
    var entryDir = AppContext.GetData("EntryPointFileDirectoryPath") as string;
    if (!string.IsNullOrWhiteSpace(entryDir))
    {
        var parent = Directory.GetParent(entryDir);
        if (parent is not null) return parent.FullName;
    }
    foreach (var start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
    {
        if (string.IsNullOrWhiteSpace(start)) continue;
        for (var directory = new DirectoryInfo(start); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "assets", "shared.manifest.json"))) return directory.FullName;
        }
    }
    return Directory.GetCurrentDirectory();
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

static void ValidateProgressPath(string requested, string skillRoot, string manifestPath)
{
    if (string.IsNullOrWhiteSpace(requested)) throw new UsageException("--progress-file cannot be empty.");
    var comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    var full = NormalizePath(requested);
    if (Directory.Exists(full))
    {
        throw new UsageException($"--progress-file '{full}' points to a directory. Choose a separate --progress-file path; nothing was written.");
    }
    if (SameOrUnder(full, Path.Combine(skillRoot, "assets")) || string.Equals(full, NormalizePath(manifestPath), comparison))
    {
        throw new UsageException($"--progress-file '{full}' overlaps skill assets under '{NormalizePath(Path.Combine(skillRoot, "assets"))}'. Choose a separate --progress-file path; nothing was written.");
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
    private string current = "checking shared assets";
    private int total, completed, failed, active;
    private double lastLine, lastDownloadLine = double.MinValue;
    private bool finished;

    public Reporter(string skillRoot, string? progressPath, TimeSpan heartbeat, bool quiet, bool noHeartbeat)
    {
        this.quiet = quiet;
        this.noHeartbeat = noHeartbeat;
        if (progressPath is not null) file = new ProgressFile(progressPath, "dotnet-scaffold:restore-missing-shared-assets", heartbeat, warning => Write("WARNING", warning));
        if (!quiet) Write("START", $"skillRoot={skillRoot}{(file is null ? string.Empty : $" | progressFile={file.Path}")}");
        Publish("started");
        timer = new Timer(_ => Beat(heartbeat), null, heartbeat, heartbeat);
    }

    public void Downloads(int total, int completed, int failed, int active)
    {
        lock (gate)
        {
            var changed = completed != this.completed || total != this.total || failed != this.failed;
            (this.total, this.completed, this.failed, this.active) = (total, completed, failed, active);
            current = "restoring shared assets";
            if (!changed) return;
            Publish($"restored {completed} of {total} ({failed} failed)");
            var now = watch.Elapsed.TotalSeconds;
            if (!quiet && (completed + failed == total || now - lastDownloadLine >= 1))
            {
                lastDownloadLine = now;
                Write("PROGRESS", $"assets: {completed}/{total} restored, {failed} failed, {active} active");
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
                var detail = total > 0 ? $" ({completed}/{total} restored, {failed} failed, {active} active)" : string.Empty;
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
        Console.Error.WriteLine(FormattableString.Invariant($"[{kind}] {watch.Elapsed.TotalSeconds:0.0}s restore-missing-shared-assets | {message}"));
    }
}
