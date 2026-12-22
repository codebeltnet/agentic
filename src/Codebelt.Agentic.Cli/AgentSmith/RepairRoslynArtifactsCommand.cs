using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Agentic.Tooling.CommandLine;
using Agentic.Tooling.Diagnostics;

namespace Codebelt.Agentic.Cli.AgentSmith;

/// <summary>The <c>repair-roslyn-multiproject-artifacts</c> capability of agent-smith.</summary>
internal static partial class RepairRoslynArtifactsCommand
{
    private const int RegexTimeoutMilliseconds = 2000;

    public static int Run(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        return Run(args, Console.Out, Console.Error);
    }

    internal static int Run(string[] args, TextWriter stdout, TextWriter stderr)
    {
        // Detects and safely repairs proven whole-document namespace-conversion Roslyn multi-project merge artifacts.
        // stdout carries only the JSON array; progress, heartbeats and errors go to stderr.
        const string usage = """
            repair-roslyn-multiproject-artifacts --path <file-or-dir> [--path <file-or-dir> ...] [--apply]
                                                 [--quiet] [--no-heartbeat] [--heartbeat-seconds <n>] [--progress-file <path>]
            PowerShell-style names such as -Path and -Apply are accepted too.
            Exit codes: 0 clean/recoverable/repaired, 2 unsafe artifact detected (fail-closed), 1 error/usage.
            """;

        string[] valueOptions = ["path", .. CommandArguments.ObservabilityValues];
        string[] switchOptions = ["apply", .. CommandArguments.ObservabilitySwitches];

        if (args is ["help" or "--help" or "-h"])
        {
            stderr.WriteLine(usage);
            return 0;
        }

        CommandArguments options;
        try
        {
            options = CommandArguments.Parse(args, valueOptions, switchOptions, positional: true, repeatable: ["path"]);
        }
        catch (ArgumentException exception)
        {
            stderr.WriteLine($"{exception.Message}\n{usage}");
            return 1;
        }

        using var stop = new CancellationTokenSource();
        ConsoleCancelEventHandler cancel = (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            stop.Cancel();
        };
        Console.CancelKeyPress += cancel;

        ProgressWriter? reporter = null;
        try
        {
            List<string> inputPaths = [.. options.All("path"), .. options.Positional];
            if (inputPaths.Count == 0) throw new UsageException("--path is required.");

            var apply = options.Has("apply");

            var sourceFiles = GetSourceFiles(inputPaths);
            if (sourceFiles.Count == 0) throw new InvalidOperationException("No C# source files were found under the supplied path.");

            // The snapshot must not replace a file this run scans or repairs.
            var progressPath = options.ProgressTarget([
                .. sourceFiles.Select(file => new ProgressGuardPath("source file", file)),
                .. inputPaths.Select(input => new ProgressGuardPath("--path", input))]);

            var mode = apply ? "apply" : "check";
            reporter = ProgressWriter.Begin("repair-roslyn-multiproject-artifacts", $"mode={mode} files={sourceFiles.Count}", progressPath,
                $"agent-smith:repair-roslyn:{mode}", options.HeartbeatInterval, options.Quiet, options.NoHeartbeat, stderr);

            var (results, pendingRepairs, hasUnsafeArtifact) = ScanFiles(sourceFiles, reporter, stop.Token);
            if (apply && !hasUnsafeArtifact) ApplyRepairs(pendingRepairs, stop.Token);

            stdout.WriteLine(results.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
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
            stderr.WriteLine($"{exception.Message}\n{usage}");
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
            stderr.WriteLine(exception.Message);
            return 1;
        }
        finally
        {
            Console.CancelKeyPress -= cancel;
            reporter?.Dispose();
        }
    }

    private static (JsonArray Results, List<PendingRepair> Repairs, bool HasUnsafeArtifact) ScanFiles(
        List<string> files, ProgressWriter reporter, CancellationToken cancellationToken)
    {
        var results = new JsonArray();
        var repairs = new List<PendingRepair>();
        var unsafeCount = 0;
        for (var completed = 1; completed <= files.Count; completed++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var scan = ScanFile(files[completed - 1]);
            results.Add(scan.Result);
            if (scan.Repair is not null) repairs.Add(scan.Repair);
            if (scan.IsUnsafe) unsafeCount = 1;
            reporter.Count("scanning", new ProgressCounts(files.Count, completed, unsafeCount, completed < files.Count ? 1 : 0, files.Count - completed),
                $"files: {completed}/{files.Count} scanned, {unsafeCount} unsafe");
        }

        return (results, repairs, unsafeCount > 0);
    }

    private static FileScan ScanFile(string file)
    {
        var (hasBom, text) = ReadUtf8File(file);
        var markerCount = MarkerStart().Count(text);
        var endCount = MarkerEnd().Count(text);
        var legacyCommentCount = AnyUnmergedChange().Count(text) - markerCount;
        if (markerCount == 0 && endCount == 0 && legacyCommentCount == 0)
        {
            return new FileScan(CreateResult(file, "clean", null, "No Roslyn multi-project merge artifact found."));
        }

        var matches = Artifact().Matches(text);
        if (matches.Count != 1 || markerCount != 1 || endCount != 1 || legacyCommentCount != 0)
        {
            return UnsafeScan(file, "Expected exactly one complete current-format Roslyn artifact and no legacy comment artifacts.");
        }

        var match = matches[0];
        var headerText = text[..match.Index];
        var tailText = text[(match.Index + match.Length)..];
        var beforeLines = GetNormalizedLines(match.Groups["before"].Value);
        var afterLines = GetNormalizedLines(match.Groups["after"].Value);
        var tailLines = GetNormalizedLines(tailText);

        var beforeNamespace = GetNamespace(BlockNamespace(), beforeLines);
        var afterNamespace = GetNamespace(FileScopedNamespace(), afterLines);
        var tailNamespace = GetNamespace(FileScopedNamespace(), tailLines);
        if (beforeNamespace is null || afterNamespace is null || tailNamespace is null)
        {
            return UnsafeScan(file, "No supported repair pattern matched this Roslyn multi-project artifact.");
        }

        if (beforeNamespace != afterNamespace || afterNamespace != tailNamespace)
        {
            return UnsafeScan(file, "The before, partial-after, and complete-after namespace names differ.");
        }

        if (!IsLinePrefix(afterLines, tailLines))
        {
            return UnsafeScan(file, "The partial After branch is not an exact line-for-line prefix of the retained complete After document.");
        }

        var result = new JsonObject
        {
            ["path"] = file,
            ["status"] = "recoverable",
            ["pattern"] = "whole-document-namespace-conversion",
            ["project"] = match.Groups["project"].Value,
            ["namespace"] = afterNamespace,
            ["beforeLines"] = beforeLines.Length,
            ["partialAfterLines"] = afterLines.Length,
            ["retainedAfterLines"] = tailLines.Length,
            ["reason"] = "The partial After branch is an exact prefix of the retained complete namespace-conversion document.",
        };
        return new FileScan(result, Repair: new PendingRepair(file, BuildRepairedText(headerText, tailText), hasBom, result));
    }

    private static FileScan UnsafeScan(string file, string reason) => new(CreateResult(file, "unsafe", "unrecognized", reason), IsUnsafe: true);

    private static JsonObject CreateResult(string file, string status, string? pattern, string reason) => new()
    {
        ["path"] = file,
        ["status"] = status,
        ["pattern"] = pattern,
        ["reason"] = reason,
    };

    private static string? GetNamespace(Regex declaration, string[] lines)
    {
        if (lines.Length == 0) return null;
        var match = declaration.Match(lines[0]);
        return match.Success ? match.Groups["name"].Value.Trim() : null;
    }

    // The repaired document keeps the line ending of the retained After document.
    private static string BuildRepairedText(string headerText, string tailText)
    {
        var tailLineEnding = LineEnding().Match(tailText);
        var lineEnding = tailLineEnding.Success ? tailLineEnding.Value : Environment.NewLine;
        var header = LineEnding().Replace(headerText.TrimEnd('\r', '\n'), lineEnding);
        var tail = LineEnding().Replace(tailText.TrimStart('\r', '\n'), lineEnding);
        return string.IsNullOrEmpty(header) ? tail : header + lineEnding + lineEnding + tail;
    }

    private static void ApplyRepairs(List<PendingRepair> repairs, CancellationToken cancellationToken)
    {
        foreach (var repair in repairs)
        {
            cancellationToken.ThrowIfCancellationRequested();
            WriteUtf8File(repair.Path, repair.Text, repair.HasBom);
            repair.Result["status"] = "repaired";
        }
    }

    private static string[] GetNormalizedLines(string text)
    {
        var lines = LineEnding().Split(text).ToList();
        while (lines.Count > 0 && string.IsNullOrWhiteSpace(lines[0])) lines.RemoveAt(0);
        while (lines.Count > 0 && string.IsNullOrWhiteSpace(lines[^1])) lines.RemoveAt(lines.Count - 1);
        return [.. lines];
    }

    private static bool IsLinePrefix(string[] candidate, string[] complete)
    {
        if (candidate.Length == 0 || candidate.Length > complete.Length) return false;
        for (var i = 0; i < candidate.Length; i++)
        {
            if (!string.Equals(candidate[i], complete[i], StringComparison.Ordinal)) return false;
        }
        return true;
    }

    private static (bool HasBom, string Text) ReadUtf8File(string literalPath)
    {
        var bytes = File.ReadAllBytes(literalPath);
        var hasBom = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;
        var offset = hasBom ? 3 : 0;
        var encoding = new UTF8Encoding(false, true);
        try
        {
            var text = encoding.GetString(bytes, offset, bytes.Length - offset);
            return (hasBom, text);
        }
        catch (DecoderFallbackException)
        {
            throw new InvalidDataException($"File is not valid UTF-8: {literalPath}");
        }
    }

    private static void WriteUtf8File(string literalPath, string text, bool hasBom)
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
            try { if (File.Exists(tempPath)) File.Delete(tempPath); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                System.Diagnostics.Debug.WriteLine(ex.Message);
            }
            throw;
        }
    }

    private static List<string> GetSourceFiles(List<string> inputPaths)
    {
        var files = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var inputPath in inputPaths)
        {
            files.UnionWith(FindSourceFiles(inputPath));
        }

        return [.. files];
    }

    private static IEnumerable<string> FindSourceFiles(string inputPath)
    {
        var full = Path.GetFullPath(inputPath);
        if (File.Exists(full))
        {
            return string.Equals(Path.GetExtension(full), ".cs", StringComparison.OrdinalIgnoreCase) ? [full] : [];
        }

        if (!Directory.Exists(full))
        {
            throw new FileNotFoundException($"Path not found: {inputPath}", inputPath);
        }

        return Directory.EnumerateFiles(full, "*.cs", SearchOption.AllDirectories)
            .Where(file => !BuildOutputDirectory().IsMatch(file))
            .Select(Path.GetFullPath);
    }

    [GeneratedRegex(@"^<<<<<<< TODO: Unmerged change from project '(?<project>[^']+)', Before:\r?\n(?<before>.*?)^=======\r?\n(?<after>.*?)^>>>>>>> After(?:\r?\n|$)",
        RegexOptions.Multiline | RegexOptions.Singleline | RegexOptions.CultureInvariant, RegexTimeoutMilliseconds)]
    private static partial Regex Artifact();

    [GeneratedRegex(@"^<<<<<<< TODO: Unmerged change from project ", RegexOptions.Multiline | RegexOptions.CultureInvariant, RegexTimeoutMilliseconds)]
    private static partial Regex MarkerStart();

    [GeneratedRegex(@"^>>>>>>> After\r?$", RegexOptions.Multiline | RegexOptions.CultureInvariant, RegexTimeoutMilliseconds)]
    private static partial Regex MarkerEnd();

    [GeneratedRegex(@"Unmerged change from project", RegexOptions.CultureInvariant, RegexTimeoutMilliseconds)]
    private static partial Regex AnyUnmergedChange();

    [GeneratedRegex(@"^namespace\s+(?<name>[^;{]+)\s*$", RegexOptions.None, RegexTimeoutMilliseconds)]
    private static partial Regex BlockNamespace();

    [GeneratedRegex(@"^namespace\s+(?<name>[^;{]+)\s*;\s*$", RegexOptions.None, RegexTimeoutMilliseconds)]
    private static partial Regex FileScopedNamespace();

    [GeneratedRegex(@"\r\n|\n|\r", RegexOptions.None, RegexTimeoutMilliseconds)]
    private static partial Regex LineEnding();

    [GeneratedRegex(@"[\\/](?:bin|obj)[\\/]", RegexOptions.None, RegexTimeoutMilliseconds)]
    private static partial Regex BuildOutputDirectory();

    private sealed record PendingRepair(string Path, string Text, bool HasBom, JsonObject Result);

    private sealed record FileScan(JsonObject Result, bool IsUnsafe = false, PendingRepair? Repair = null);
}
