#!/usr/bin/env dotnet
#:property TargetFramework=net10.0
#:property RollForward=Major
#:property Nullable=enable
#:property LangVersion=latest
#:property PublishAot=false
#:include windows-owned-process.cs
#:include ExecutableResolver.cs
#:include GitProcess.cs
#:include ProgressFile.cs
#:include ReleaseEvidence.cs

using System.Diagnostics;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Agentic.Tooling.Diagnostics;

// Read-only GitHub collection and deterministic release-note source verification.
const string usage = """
    collect-release-evidence collect <owner/repo> <previous-ref> <current-ref> --output <file> [--generated-notes <file>]
    collect-release-evidence collect <owner/repo> <current-ref> --initial-release --output <file> [--generated-notes <file>]
    collect-release-evidence verify <evidence-file> <draft-file>
    Collect options: [--max-parallel <1-8>] (default 4) [--call-timeout-seconds <n>] (default 120)
                     [--progress-file <path>] [--heartbeat-seconds <n>] (default 10) [--quiet] [--no-heartbeat]
    collect writes the evidence file and prints a one-line JSON summary; it exits 0 when the evidence is complete and 1 when it is not.
    verify prints each problem on its own line and exits 1, or prints "Release source verification passed" and exits 0.
    Progress goes to stderr. Usage errors exit 2.
    """;

Console.OutputEncoding = new UTF8Encoding(false);
var relaxed = new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
if (args is [] or ["help" or "--help" or "-h"])
{
    Console.Error.WriteLine(usage);
    return args.Length == 0 ? 2 : 0;
}

if (args[0] == "verify")
{
    if (args.Length != 3) return UsageError("verify needs exactly an evidence file and a draft file.");
    try
    {
        var evidence = JsonNode.Parse(File.ReadAllText(args[1], Encoding.UTF8)) ?? throw new EvidenceException("The evidence file is empty.");
        var errors = ReleaseEvidence.Verify(evidence, File.ReadAllText(args[2], Encoding.UTF8));
        Console.Out.WriteLine(errors.Count > 0 ? string.Join('\n', errors) : "Release source verification passed");
        return errors.Count > 0 ? 1 : 0;
    }
    catch (Exception error) when (ReleaseEvidence.IsDataError(error) || error is UnauthorizedAccessException)
    {
        Console.Error.WriteLine(error.Message);
        return 1;
    }
}

if (args[0] != "collect") return UsageError($"Unknown command '{args[0]}'.");

var positional = new List<string>();
var options = new Dictionary<string, string>(StringComparer.Ordinal);
var flags = new HashSet<string>(StringComparer.Ordinal);
string[] valueOptions = ["--output", "--generated-notes", "--max-parallel", "--call-timeout-seconds", "--progress-file", "--heartbeat-seconds"];
string[] flagOptions = ["--initial-release", "--quiet", "--no-heartbeat"];
for (var index = 1; index < args.Length; index++)
{
    var arg = args[index];
    var equals = arg.StartsWith("--", StringComparison.Ordinal) ? arg.IndexOf('=') : -1;
    var name = equals > 0 ? arg[..equals] : arg;
    if (flagOptions.Contains(name) && equals < 0)
    {
        flags.Add(name);
    }
    else if (valueOptions.Contains(name))
    {
        var value = equals > 0 ? arg[(equals + 1)..] : index + 1 < args.Length ? args[++index] : null;
        if (value is null) return UsageError($"{name} needs a value.");
        if (!options.TryAdd(name, value)) return UsageError($"{name} was given more than once.");
    }
    else if (arg.StartsWith("--", StringComparison.Ordinal) && arg.Length > 2)
    {
        return UsageError($"Unknown option '{arg}'.");
    }
    else
    {
        positional.Add(arg);
    }
}

if (!options.TryGetValue("--output", out var output)) return UsageError("--output is required.");
string repository;
string? previous;
string current;
if (flags.Contains("--initial-release"))
{
    if (positional.Count != 2) return UsageError("--initial-release accepts only repository and current ref, without a previous ref.");
    (repository, previous, current) = (positional[0], null, positional[1]);
}
else
{
    if (positional.Count != 3) return UsageError("Supply previous and current refs, or use --initial-release.");
    (repository, previous, current) = (positional[0], positional[1], positional[2]);
}
if (!TryNumber("--max-parallel", 4, 1, 8, out var maxParallel)
    || !TryNumber("--call-timeout-seconds", 120, 1, 3600, out var callTimeout)
    || !TryNumber("--heartbeat-seconds", 10, 1, 3600, out var heartbeatSeconds))
{
    return 2;
}

if (options.TryGetValue("--progress-file", out var requestedProgress) && ValidateProgressPath(requestedProgress) is { } progressError)
{
    return UsageError(progressError);
}

var quiet = flags.Contains("--quiet");
using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, eventArgs) =>
{
    eventArgs.Cancel = true;
    stop.Cancel();
};
var range = previous is null ? $"{repository} {current} (initial release)" : $"{repository} {previous}...{current}";
using var progress = new Progress(range, options.GetValueOrDefault("--progress-file"), TimeSpan.FromSeconds(heartbeatSeconds), quiet, flags.Contains("--no-heartbeat") || quiet);
ReleaseEvidence.Step = progress.Step;
var gitHub = new GitHubCli(stop.Token, TimeSpan.FromSeconds(callTimeout));
await using var reads = new ReadAhead(gitHub.PagesAsync, maxParallel, stop.Token);
try
{
    JsonNode? generatedNotes = null;
    if (options.TryGetValue("--generated-notes", out var notesPath)) generatedNotes = JsonNode.Parse(File.ReadAllText(notesPath, Encoding.UTF8));
    var evidence = await ReleaseEvidence.CollectAsync(repository, previous, current, reads.ReadAsync, gitHub.AuthorsAsync, generatedNotes,
        prefetch: maxParallel > 1 ? reads.Prefetch : null);
    WriteAtomically(output, evidence.ToJson().ToJsonString(relaxed));
    var summary = new JsonObject
    {
        ["complete"] = evidence.Complete,
        ["issues"] = new JsonArray([.. evidence.Issues.Select(issue => (JsonNode)issue)]),
        ["sources"] = new JsonArray([.. evidence.Sources.Select(source => (JsonNode)source)]),
    };
    Console.Out.WriteLine(summary.ToJsonString(new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
    progress.Finish(evidence.Complete,
        evidence.Complete
            ? $"{evidence.Sources.Count} sources from {evidence.Commits.Count} commits | evidence={Path.GetFullPath(output)}"
            : $"evidence is incomplete ({evidence.Issues.Count} issues): {string.Join("; ", evidence.Issues.Take(3))} | evidence={Path.GetFullPath(output)}");
    return evidence.Complete ? 0 : 1;
}
catch (OperationCanceledException) when (stop.IsCancellationRequested)
{
    progress.Finish(false, "cancelled before the evidence was complete; nothing was written");
    return 1;
}
catch (Exception error) when (ReleaseEvidence.IsDataError(error) || error is UnauthorizedAccessException)
{
    progress.Finish(false, error.Message);
    return 1;
}

int UsageError(string message)
{
    Console.Error.WriteLine(message);
    Console.Error.WriteLine(usage);
    return 2;
}

bool TryNumber(string name, int fallback, int minimum, int maximum, out int value)
{
    value = fallback;
    if (!options.TryGetValue(name, out var text)) return true;
    if (int.TryParse(text, out value) && value >= minimum && value <= maximum) return true;
    UsageError($"{name} must be a whole number from {minimum} to {maximum}.");
    return false;
}

string? ValidateProgressPath(string requested)
{
    if (string.IsNullOrWhiteSpace(requested)) return "--progress-file cannot be empty.";
    var comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    var full = NormalizePath(requested);
    if (Directory.Exists(full))
    {
        return $"--progress-file '{full}' points to a directory. Choose a separate --progress-file path; nothing was written.";
    }

    var fullOutput = NormalizePath(output);
    if (string.Equals(full, fullOutput, comparison))
    {
        return $"--progress-file '{full}' overlaps --output '{fullOutput}'. Choose a separate --progress-file path; nothing was written.";
    }

    if (options.TryGetValue("--generated-notes", out var notesInput) && !string.IsNullOrWhiteSpace(notesInput))
    {
        var fullNotes = NormalizePath(notesInput);
        if (string.Equals(full, fullNotes, comparison))
        {
            return $"--progress-file '{full}' overlaps --generated-notes '{fullNotes}'. Choose a separate --progress-file path; nothing was written.";
        }
    }

    if (!IsReplaceableProgressFile(full))
    {
        return $"--progress-file '{full}' exists and is not a progress snapshot. Choose a separate --progress-file path; nothing was written.";
    }

    return null;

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

static void WriteAtomically(string path, string content)
{
    var full = Path.GetFullPath(path);
    Directory.CreateDirectory(Path.GetDirectoryName(full)!);
    var temporary = full + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
    File.WriteAllText(temporary, content, new UTF8Encoding(false));
    File.Move(temporary, full, overwrite: true);
}

/// <summary>Runs <c>gh api</c> read-only. Each call has its own time limit and is stopped as a process tree when it runs out.</summary>
internal sealed class GitHubCli(CancellationToken token, TimeSpan callTimeout)
{
    private const string AuthorsQuery = """
        query($owner:String!, $name:String!, $sha:String!, $endCursor:String) {
              repository(owner:$owner, name:$name) { object(expression:$sha) { ... on Commit {
                authors(first:100, after:$endCursor) {
                  totalCount nodes { name user { login } }
                  pageInfo { hasNextPage endCursor }
                }
              } } }
            }
        """;

    public async Task<JsonArray> PagesAsync(string endpoint, CancellationToken cancel)
    {
        var result = await RunAsync(["api", "--method", "GET", "--paginate", "--slurp", endpoint], endpoint, cancel);
        if (result.Code != 0) throw new GitHubReadException($"{endpoint}: {result.Error.Trim()}");
        return JsonNode.Parse(result.Output) is JsonArray { Count: > 0 } pages ? pages : throw new EvidenceException($"Invalid page envelope: {endpoint}");
    }

    /// <summary>Resolves Co-authored-by identities through GitHub, never through name or email guesses.</summary>
    public async Task<JsonArray> AuthorsAsync(string repository, string sha)
    {
        var parts = repository.Split('/');
        var result = await RunAsync(["api", "graphql", "--paginate", "--slurp", "-f", "query=" + AuthorsQuery,
            "-f", "owner=" + parts[0], "-f", "name=" + parts[1], "-f", "sha=" + sha], $"commit {sha} authors", token);
        if (result.Code != 0) throw new GitHubReadException($"Commit {sha} authors: {result.Error.Trim()}");
        if (JsonNode.Parse(result.Output) is not JsonArray pages) throw new EvidenceException($"Commit {sha} authors: the response is not a list of pages");
        var authors = new List<JsonObject>();
        JsonNode? connection = null;
        foreach (var page in pages)
        {
            if (page?["errors"] is JsonArray { Count: > 0 } errors) throw new EvidenceException($"Commit {sha} authors: {errors.ToJsonString()}");
            connection = page?["data"]?["repository"]?["object"]?["authors"] ?? throw new EvidenceException($"Commit {sha} authors: the response has no author list");
            authors.AddRange((connection["nodes"] as JsonArray ?? []).Select(node => node?.DeepClone() as JsonObject ?? throw new EvidenceException($"Commit {sha} authors: an author is not an object")));
        }
        if (pages.Count == 0 || connection?["pageInfo"]?["hasNextPage"]?.GetValue<bool>() != false || authors.Count != connection["totalCount"]?.GetValue<int>())
        {
            throw new EvidenceException($"Commit {sha}: incomplete author inventory");
        }
        var accounts = new Dictionary<string, JsonNode?>(StringComparer.OrdinalIgnoreCase);
        foreach (var actor in authors)
        {
            if (actor["user"] is not JsonObject { Count: > 0 } user) continue;
            var login = user["login"]?.GetValue<string>() ?? throw new EvidenceException($"Commit {sha} authors: a user has no login");
            if (!accounts.ContainsKey(login)) accounts[login] = await UserAsync(login);
            actor["user"] = accounts[login]?.DeepClone();
        }
        return new JsonArray([.. authors]);
    }

    /// <summary>The REST user, or null when GitHub has no account for the login (HTTP 404).</summary>
    private async Task<JsonNode?> UserAsync(string login)
    {
        try
        {
            return (await PagesAsync("users/" + Uri.EscapeDataString(login), token))[0];
        }
        catch (GitHubReadException error) when (error.Message.Contains("HTTP 404", StringComparison.Ordinal))
        {
            return null;
        }
    }

    private async Task<Git.Result> RunAsync(string[] arguments, string what, CancellationToken cancel)
    {
        ProcessStartInfo startInfo;
        try
        {
            startInfo = Git.CreateStartInfo(OperatingSystem.IsWindows() ? "gh.exe" : "gh", Directory.GetCurrentDirectory(), arguments);
        }
        catch (FileNotFoundException)
        {
            throw new GitHubReadException($"{what}: the GitHub CLI (gh) was not found on PATH");
        }
        startInfo.Environment["GH_PROMPT_DISABLED"] = "1";
        startInfo.Environment["GH_NO_UPDATE_NOTIFIER"] = "1";
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        limit.CancelAfter(callTimeout);
        try
        {
            return await Git.RunProcessAsync(startInfo, limit.Token);
        }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
        {
            throw new TimeoutException($"{what}: gh did not finish within {callTimeout.TotalSeconds:0} s and was stopped");
        }
    }
}

/// <summary>
/// Starts reads that the collector will make anyway before it asks for them, with at most <c>limit</c> gh calls at once.
/// Each endpoint is read ahead at most once and only if the collector has not read it yet, and each early answer is handed
/// over once, in the collector's own order, so the result and every failure land where a sequential read would put them.
/// </summary>
internal sealed class ReadAhead(Func<string, CancellationToken, Task<JsonArray>> read, int limit, CancellationToken token) : IAsyncDisposable
{
    private readonly SemaphoreSlim slots = new(limit, limit);
    private readonly CancellationTokenSource unused = CancellationTokenSource.CreateLinkedTokenSource(token);
    private readonly Dictionary<string, Task<JsonArray>> pending = new(StringComparer.Ordinal);
    private readonly HashSet<string> seen = new(StringComparer.Ordinal);
    private readonly List<Task> started = [];
    private readonly Lock gate = new();

    public Task<JsonArray> ReadAsync(string endpoint)
    {
        lock (gate)
        {
            seen.Add(endpoint);
            if (pending.Remove(endpoint, out var early)) return early;
        }
        return LimitedAsync(endpoint, null, token);
    }

    public void Prefetch(IEnumerable<Ahead> reads)
    {
        lock (gate)
        {
            foreach (var ahead in reads)
            {
                if (!seen.Add(ahead.Endpoint)) continue;
                var task = LimitedAsync(ahead.Endpoint, ahead.Then, unused.Token);
                pending[ahead.Endpoint] = task;
                started.Add(task);
            }
        }
    }

    private async Task<JsonArray> LimitedAsync(string endpoint, Func<JsonArray, IEnumerable<Ahead>>? then, CancellationToken cancel)
    {
        JsonArray pages;
        await slots.WaitAsync(cancel);
        try
        {
            pages = await read(endpoint, cancel);
        }
        finally
        {
            slots.Release();
        }

        // Decide the follow-up reads before the answer is handed over, so only one thread ever touches it.
        if (then is not null)
        {
            List<Ahead> next;
            try
            {
                next = [.. then(pages)];
            }
            catch (Exception)
            {
                // An answer the collector cannot use starts nothing; the collector reports it when it gets there.
                next = [];
            }
            Prefetch(next);
        }
        return pages;
    }

    /// <summary>Stops reads that were started but never handed over, and waits for them, so no gh process outlives the tool.</summary>
    public async ValueTask DisposeAsync()
    {
        await unused.CancelAsync();
        while (true)
        {
            Task[] snapshot;
            lock (gate) snapshot = [.. started];
            try
            {
                await Task.WhenAll(snapshot);
            }
            catch (Exception)
            {
                // Reads that were never handed over are not part of the result.
            }
            lock (gate)
            {
                if (started.Count == snapshot.Length) break;
            }
        }
        unused.Dispose();
    }
}

/// <summary>stderr progress lines, a heartbeat while nothing else is printed, and a JSON progress file for hosts that buffer output.</summary>
internal sealed class Progress : IDisposable
{
    private readonly bool quiet;
    private readonly bool noHeartbeat;
    private readonly Stopwatch watch = Stopwatch.StartNew();
    private readonly Lock gate = new();
    private readonly ProgressFile file;
    private readonly Timer timer;
    private string current = "starting";
    private double stepStarted;
    private double lastLine;
    private int steps;
    private bool finished;

    public Progress(string range, string? path, TimeSpan heartbeat, bool quiet, bool noHeartbeat)
    {
        this.quiet = quiet;
        this.noHeartbeat = noHeartbeat;
        file = new ProgressFile(
            string.IsNullOrWhiteSpace(path) ? Path.Combine(Path.GetTempPath(), "git-remote-release", "progress", $"collect-{Guid.NewGuid():N}.json") : path,
            "git-remote-release:collect", heartbeat, warning => Write("WARNING", warning));
        if (!quiet) Write("START", $"collect {range} | progressFile={file.Path}");
        Publish("started");
        timer = new Timer(_ => Beat(heartbeat), null, heartbeat, heartbeat);
    }

    public void Step(string name)
    {
        lock (gate)
        {
            current = name;
            steps++;
            stepStarted = watch.Elapsed.TotalSeconds;
            Publish(name);
            if (!quiet) Write("PROGRESS", name);
        }
    }

    public void Finish(bool succeeded, string summary)
    {
        lock (gate)
        {
            finished = true;
            file.Terminal(succeeded ? "succeeded" : "failed", new ProgressCounts(steps, succeeded ? steps : Math.Max(steps - 1, 0), succeeded ? 0 : 1, 0, 0), summary, new { succeeded, summary });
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
            if (!noHeartbeat && watch.Elapsed.TotalSeconds - lastLine >= interval.TotalSeconds * 0.9)
            {
                Write("HEARTBEAT", FormattableString.Invariant($"still on: {current} ({watch.Elapsed.TotalSeconds - stepStarted:0.0}s)"));
            }
        }
    }

    // The number of steps is not known in advance, so the counts show only the current one as active.
    private void Publish(string lastEvent) => file.Running(
        new ProgressCounts(steps, Math.Max(steps - 1, 0), 0, 1, 0), [new ActiveWork(current, Math.Round(watch.Elapsed.TotalSeconds - stepStarted, 1), null)], lastEvent);

    private void Write(string kind, string message)
    {
        lastLine = watch.Elapsed.TotalSeconds;
        Console.Error.WriteLine(FormattableString.Invariant($"[{kind}] {watch.Elapsed.TotalSeconds:0.0}s git-remote-release | {message}"));
    }
}
