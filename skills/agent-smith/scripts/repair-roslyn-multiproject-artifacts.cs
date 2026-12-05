#!/usr/bin/env dotnet
#:property TargetFramework=net10.0
#:property RollForward=Major
#:property Nullable=enable
#:property LangVersion=latest
#:property PublishAot=false
#:include ProgressFile.cs

using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Agentic.Tooling.Diagnostics;

// Detects and safely repairs proven whole-document namespace-conversion Roslyn multi-project merge artifacts.
// stdout carries only the JSON array; progress, heartbeats and errors go to stderr.
const string usage = """
    repair-roslyn-multiproject-artifacts --path <file-or-dir> [--path <file-or-dir> ...] [--apply]
                                         [--quiet] [--no-heartbeat] [--heartbeat-seconds <n>] [--progress-file <path>]
    PowerShell-style names such as -Path and -Apply are accepted too.
    Exit codes: 0 clean/recoverable/repaired, 2 unsafe artifact detected (fail-closed), 1 error/usage.
    """;

string[] valueOptions = ["path", "heartbeatseconds", "progressfile"];
string[] switchOptions = ["apply", "quiet", "noheartbeat"];

Console.OutputEncoding = new UTF8Encoding(false);
if (args is ["help" or "--help" or "-h"])
{
    Console.Error.WriteLine(usage);
    return 0;
}

Dictionary<string, List<string>> values;
HashSet<string> switches;
List<string> positional;
try
{
    (values, switches, positional) = Parse(args);
}
catch (ArgumentException exception)
{
    Console.Error.WriteLine($"{exception.Message}\n{usage}");
    return 1;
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
    var inputPaths = new List<string>();
    if (values.TryGetValue("path", out var explicitPaths)) inputPaths.AddRange(explicitPaths);
    inputPaths.AddRange(positional);
    if (inputPaths.Count == 0) throw new UsageException("--path is required.");

    var apply = switches.Contains("apply");
    var quiet = switches.Contains("quiet");
    var noHeartbeat = switches.Contains("noheartbeat");
    var heartbeat = TimeSpan.FromSeconds(Number("heartbeatseconds", 10, 1, 3600));

    var sourceFiles = GetSourceFiles(inputPaths);
    if (sourceFiles.Count == 0) throw new InvalidOperationException("No C# source files were found under the supplied path.");

    var requestedProgressPath = Single("progressfile");
    if (requestedProgressPath is not null) ValidateProgressPath(requestedProgressPath, inputPaths, sourceFiles);
    var progressPath = requestedProgressPath ?? Path.Combine(Path.GetTempPath(), "agent-smith", "progress", $"repair-roslyn-{Guid.NewGuid():N}.json");

    reporter = new Reporter(apply ? "apply" : "check", sourceFiles.Count, progressPath, heartbeat, quiet, noHeartbeat);

    var artifactPattern = new Regex(
        @"^<<<<<<< TODO: Unmerged change from project '(?<project>[^']+)', Before:\r?\n(?<before>.*?)^=======\r?\n(?<after>.*?)^>>>>>>> After(?:\r?\n|$)",
        RegexOptions.Multiline | RegexOptions.Singleline | RegexOptions.CultureInvariant);
    var markerRegex = new Regex(@"^<<<<<<< TODO: Unmerged change from project ", RegexOptions.Multiline | RegexOptions.CultureInvariant);
    var endRegex = new Regex(@"^>>>>>>> After\r?$", RegexOptions.Multiline | RegexOptions.CultureInvariant);
    var anyUnmergedRegex = new Regex(@"Unmerged change from project", RegexOptions.CultureInvariant);

    var results = new JsonArray();
    var pendingRepairs = new List<(string Path, string Text, bool HasBom, JsonObject Result)>();
    var hasUnsafeArtifact = false;

    for (var i = 0; i < sourceFiles.Count; i++)
    {
        stop.Token.ThrowIfCancellationRequested();
        var file = sourceFiles[i];
        var source = ReadUtf8File(file);
        var matches = artifactPattern.Matches(source.Text);
        var markerCount = markerRegex.Matches(source.Text).Count;
        var endCount = endRegex.Matches(source.Text).Count;
        var legacyCommentCount = anyUnmergedRegex.Matches(source.Text).Count - markerCount;

        if (markerCount == 0 && endCount == 0 && legacyCommentCount == 0)
        {
            results.Add(new JsonObject
            {
                ["path"] = file,
                ["status"] = "clean",
                ["pattern"] = null,
                ["reason"] = "No Roslyn multi-project merge artifact found.",
            });
            reporter.Scanned(i + 1, hasUnsafeArtifact ? 1 : 0);
            continue;
        }

        string? reason = null;
        if (matches.Count != 1 || markerCount != 1 || endCount != 1 || legacyCommentCount != 0)
        {
            reason = "Expected exactly one complete current-format Roslyn artifact and no legacy comment artifacts.";
        }

        var match = matches.Count == 1 ? matches[0] : null;
        var headerText = match is not null ? source.Text[..match.Index] : string.Empty;
        var tailText = match is not null ? source.Text[(match.Index + match.Length)..] : string.Empty;
        var beforeLines = match is not null ? GetNormalizedLines(match.Groups["before"].Value) : [];
        var afterLines = match is not null ? GetNormalizedLines(match.Groups["after"].Value) : [];
        var tailLines = match is not null ? GetNormalizedLines(tailText) : [];

        var beforeNamespace = beforeLines.Length > 0 ? Regex.Match(beforeLines[0], @"^namespace\s+(?<name>[^;{]+)\s*$") : Match.Empty;
        var afterNamespace = afterLines.Length > 0 ? Regex.Match(afterLines[0], @"^namespace\s+(?<name>[^;{]+)\s*;\s*$") : Match.Empty;
        var tailNamespace = tailLines.Length > 0 ? Regex.Match(tailLines[0], @"^namespace\s+(?<name>[^;{]+)\s*;\s*$") : Match.Empty;

        if (reason is null && (!beforeNamespace.Success || !afterNamespace.Success || !tailNamespace.Success))
        {
            reason = "No supported repair pattern matched this Roslyn multi-project artifact.";
        }
        if (reason is null && (
            !string.Equals(beforeNamespace.Groups["name"].Value.Trim(), afterNamespace.Groups["name"].Value.Trim(), StringComparison.Ordinal) ||
            !string.Equals(afterNamespace.Groups["name"].Value.Trim(), tailNamespace.Groups["name"].Value.Trim(), StringComparison.Ordinal)))
        {
            reason = "The before, partial-after, and complete-after namespace names differ.";
        }
        if (reason is null && !TestLinePrefix(afterLines, tailLines))
        {
            reason = "The partial After branch is not an exact line-for-line prefix of the retained complete After document.";
        }

        if (reason is not null)
        {
            hasUnsafeArtifact = true;
            results.Add(new JsonObject
            {
                ["path"] = file,
                ["status"] = "unsafe",
                ["pattern"] = "unrecognized",
                ["reason"] = reason,
            });
            reporter.Scanned(i + 1, 1);
            continue;
        }

        var tailLineEndingMatch = Regex.Match(tailText, @"\r\n|\n|\r");
        var lineEnding = tailLineEndingMatch.Success ? tailLineEndingMatch.Value : Environment.NewLine;
        var header = Regex.Replace(headerText.TrimEnd('\r', '\n'), @"\r\n|\n|\r", lineEnding);
        var tail = Regex.Replace(tailText.TrimStart('\r', '\n'), @"\r\n|\n|\r", lineEnding);
        var repairedText = string.IsNullOrEmpty(header) ? tail : header + lineEnding + lineEnding + tail;

        var result = new JsonObject
        {
            ["path"] = file,
            ["status"] = "recoverable",
            ["pattern"] = "whole-document-namespace-conversion",
            ["project"] = match!.Groups["project"].Value,
            ["namespace"] = afterNamespace.Groups["name"].Value.Trim(),
            ["beforeLines"] = beforeLines.Length,
            ["partialAfterLines"] = afterLines.Length,
            ["retainedAfterLines"] = tailLines.Length,
            ["reason"] = "The partial After branch is an exact prefix of the retained complete namespace-conversion document.",
        };
        results.Add(result);
        pendingRepairs.Add((file, repairedText, source.HasBom, result));
        reporter.Scanned(i + 1, hasUnsafeArtifact ? 1 : 0);
    }

    if (apply && !hasUnsafeArtifact)
    {
        foreach (var repair in pendingRepairs)
        {
            stop.Token.ThrowIfCancellationRequested();
            WriteUtf8File(repair.Path, repair.Text, repair.HasBom);
            repair.Result["status"] = "repaired";
        }
    }

    Console.Out.WriteLine(results.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
    if (hasUnsafeArtifact)
    {
        reporter.Finish(false, $"scanned {sourceFiles.Count} file(s); unsafe artifact(s) found (fail-closed)");
        return 2;
    }

    reporter.Finish(true, apply ? $"repaired {pendingRepairs.Count} of {sourceFiles.Count} file(s)" : $"checked {sourceFiles.Count} file(s); {pendingRepairs.Count} recoverable");
    return 0;
}
catch (UsageException exception)
{
    reporter?.Finish(false, exception.Message);
    Console.Error.WriteLine($"{exception.Message}\n{usage}");
    return 1;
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

static string[] GetNormalizedLines(string text)
{
    var lines = Regex.Split(text, @"\r\n|\n|\r").ToList();
    while (lines.Count > 0 && string.IsNullOrWhiteSpace(lines[0])) lines.RemoveAt(0);
    while (lines.Count > 0 && string.IsNullOrWhiteSpace(lines[^1])) lines.RemoveAt(lines.Count - 1);
    return [.. lines];
}

static bool TestLinePrefix(string[] candidate, string[] complete)
{
    if (candidate.Length == 0 || candidate.Length > complete.Length) return false;
    for (var i = 0; i < candidate.Length; i++)
    {
        if (!string.Equals(candidate[i], complete[i], StringComparison.Ordinal)) return false;
    }
    return true;
}

static (byte[] Bytes, bool HasBom, string Text) ReadUtf8File(string literalPath)
{
    var bytes = File.ReadAllBytes(literalPath);
    var hasBom = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;
    var offset = hasBom ? 3 : 0;
    var encoding = new UTF8Encoding(false, true);
    try
    {
        var text = encoding.GetString(bytes, offset, bytes.Length - offset);
        return (bytes, hasBom, text);
    }
    catch (DecoderFallbackException)
    {
        throw new InvalidDataException($"File is not valid UTF-8: {literalPath}");
    }
}

static void WriteUtf8File(string literalPath, string text, bool hasBom)
{
    var encoding = new UTF8Encoding(false);
    var contentBytes = encoding.GetBytes(text);
    byte[] output;
    if (!hasBom)
    {
        output = contentBytes;
    }
    else
    {
        output = new byte[3 + contentBytes.Length];
        output[0] = 0xEF;
        output[1] = 0xBB;
        output[2] = 0xBF;
        Array.Copy(contentBytes, 0, output, 3, contentBytes.Length);
    }
    var directory = Path.GetDirectoryName(literalPath)!;
    var tempPath = Path.Combine(directory, $".{Path.GetFileName(literalPath)}.{Guid.NewGuid():N}.tmp");
    try
    {
        File.WriteAllBytes(tempPath, output);
        File.Move(tempPath, literalPath, overwrite: true);
    }
    catch
    {
        try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
        throw;
    }
}

static List<string> GetSourceFiles(List<string> inputPaths)
{
    var files = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
    foreach (var inputPath in inputPaths)
    {
        var full = Path.GetFullPath(inputPath);
        if (File.Exists(full))
        {
            if (string.Equals(Path.GetExtension(full), ".cs", StringComparison.OrdinalIgnoreCase))
            {
                files.Add(full);
            }
            continue;
        }
        if (!Directory.Exists(full))
        {
            throw new FileNotFoundException($"Path not found: {inputPath}", inputPath);
        }
        foreach (var file in Directory.EnumerateFiles(full, "*.cs", SearchOption.AllDirectories))
        {
            if (!Regex.IsMatch(file, @"[\\/](?:bin|obj)[\\/]"))
            {
                files.Add(Path.GetFullPath(file));
            }
        }
    }
    return [.. files];
}

string? Single(string name) => values.TryGetValue(name, out var list) ? list.Count == 1 ? list[0] : throw new UsageException($"--{name} was given more than once.") : null;

int Number(string name, int fallback, int minimum, int maximum)
{
    var text = Single(name);
    if (text is null) return fallback;
    return int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) && number >= minimum && number <= maximum
        ? number
        : throw new UsageException($"--{name} must be a whole number from {minimum} to {maximum}.");
}

static void ValidateProgressPath(string requested, List<string> inputPaths, List<string> sourceFiles)
{
    if (string.IsNullOrWhiteSpace(requested)) throw new UsageException("--progress-file cannot be empty.");
    var comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    var full = NormalizePath(requested);
    if (Directory.Exists(full))
    {
        throw new UsageException($"--progress-file '{full}' points to a directory. Choose a separate --progress-file path; nothing was written.");
    }
    foreach (var source in sourceFiles)
    {
        if (string.Equals(full, NormalizePath(source), comparison))
        {
            throw new UsageException($"--progress-file '{full}' overlaps source file '{NormalizePath(source)}'. Choose a separate --progress-file path; nothing was written.");
        }
    }
    foreach (var input in inputPaths)
    {
        if (string.Equals(full, NormalizePath(input), comparison))
        {
            throw new UsageException($"--progress-file '{full}' overlaps --path '{NormalizePath(input)}'. Choose a separate --progress-file path; nothing was written.");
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

(Dictionary<string, List<string>>, HashSet<string>, List<string>) Parse(string[] arguments)
{
    var found = new Dictionary<string, List<string>>(StringComparer.Ordinal);
    var flags = new HashSet<string>(StringComparer.Ordinal);
    var loose = new List<string>();
    for (var index = 0; index < arguments.Length; index++)
    {
        var argument = arguments[index];
        if (!argument.StartsWith('-') || argument.Length == 1)
        {
            loose.Add(argument);
            continue;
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
            list.Add(arguments[++index]);
        }
        else
        {
            throw new ArgumentException($"Unknown option '{argument}'.");
        }
    }
    return (found, flags, loose);
}

internal sealed class UsageException(string message) : ArgumentException(message);

internal sealed class Reporter : IDisposable
{
    private readonly string mode;
    private readonly int total;
    private readonly bool quiet;
    private readonly bool noHeartbeat;
    private readonly Stopwatch watch = Stopwatch.StartNew();
    private readonly Lock gate = new();
    private readonly ProgressFile? file;
    private readonly Timer timer;
    private int completed;
    private int failed;
    private double lastLine, lastProgressLine = double.MinValue;
    private bool finished;

    public Reporter(string mode, int total, string? progressPath, TimeSpan heartbeat, bool quiet, bool noHeartbeat)
    {
        this.mode = mode;
        this.total = total;
        this.quiet = quiet;
        this.noHeartbeat = noHeartbeat;
        if (progressPath is not null) file = new ProgressFile(progressPath, $"agent-smith:repair-roslyn:{mode}", heartbeat, warning => Write("WARNING", warning));
        if (!quiet) Write("START", $"mode={mode} files={total}{(file is null ? string.Empty : $" | progressFile={file.Path}")}");
        Publish("started");
        timer = new Timer(_ => Beat(heartbeat), null, heartbeat, heartbeat);
    }

    public void Scanned(int count, int unsafeCount)
    {
        lock (gate)
        {
            completed = count;
            failed = unsafeCount;
            Publish($"scanned {completed} of {total}");
            var now = watch.Elapsed.TotalSeconds;
            if (!quiet && (completed == total || now - lastProgressLine >= 1))
            {
                lastProgressLine = now;
                Write("PROGRESS", $"files: {completed}/{total} scanned, {failed} unsafe");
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
                Write("HEARTBEAT", $"still scanning ({completed}/{total} files)");
            }
        }
    }

    private ProgressCounts Counts() => new(total, completed, failed, completed < total ? 1 : 0, Math.Max(total - completed, 0));

    private void Publish(string lastEvent) =>
        file?.Running(Counts(), completed < total ? [new ActiveWork($"scanning ({mode})", Math.Round(watch.Elapsed.TotalSeconds, 1), null)] : [], lastEvent);

    private void Write(string kind, string message)
    {
        lastLine = watch.Elapsed.TotalSeconds;
        Console.Error.WriteLine(FormattableString.Invariant($"[{kind}] {watch.Elapsed.TotalSeconds:0.0}s repair-roslyn-multiproject-artifacts | {message}"));
    }
}
