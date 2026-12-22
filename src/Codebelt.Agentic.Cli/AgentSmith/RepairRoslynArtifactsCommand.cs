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
internal static class RepairRoslynArtifactsCommand
{
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(2);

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
            void Scanned(int completed, int unsafeCount) => reporter.Count("scanning", new ProgressCounts(sourceFiles.Count, completed, unsafeCount,
                completed < sourceFiles.Count ? 1 : 0, sourceFiles.Count - completed), $"files: {completed}/{sourceFiles.Count} scanned, {unsafeCount} unsafe");

            var artifactPattern = new Regex(
                @"^<<<<<<< TODO: Unmerged change from project '(?<project>[^']+)', Before:\r?\n(?<before>.*?)^=======\r?\n(?<after>.*?)^>>>>>>> After(?:\r?\n|$)",
                RegexOptions.Multiline | RegexOptions.Singleline | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));
            var markerRegex = new Regex(@"^<<<<<<< TODO: Unmerged change from project ", RegexOptions.Multiline | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));
            var endRegex = new Regex(@"^>>>>>>> After\r?$", RegexOptions.Multiline | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));
            var anyUnmergedRegex = new Regex(@"Unmerged change from project", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));

            var results = new JsonArray();
            var pendingRepairs = new List<(string Path, string Text, bool HasBom, JsonObject Result)>();
            var hasUnsafeArtifact = false;

            for (var i = 0; i < sourceFiles.Count; i++)
            {
                stop.Token.ThrowIfCancellationRequested();
                var file = sourceFiles[i];
                var source = ReadUtf8File(file);
                var matches = artifactPattern.Matches(source.Text);
                var markerCount = markerRegex.Count(source.Text);
                var endCount = endRegex.Count(source.Text);
                var legacyCommentCount = anyUnmergedRegex.Count(source.Text) - markerCount;

                if (markerCount == 0 && endCount == 0 && legacyCommentCount == 0)
                {
                    results.Add(new JsonObject
                    {
                        ["path"] = file,
                        ["status"] = "clean",
                        ["pattern"] = null,
                        ["reason"] = "No Roslyn multi-project merge artifact found.",
                    });
                    Scanned(i + 1, hasUnsafeArtifact ? 1 : 0);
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

                var beforeNamespace = beforeLines.Length > 0 ? Regex.Match(beforeLines[0], @"^namespace\s+(?<name>[^;{]+)\s*$", RegexOptions.None, TimeSpan.FromSeconds(2)) : Match.Empty;
                var afterNamespace = afterLines.Length > 0 ? Regex.Match(afterLines[0], @"^namespace\s+(?<name>[^;{]+)\s*;\s*$", RegexOptions.None, TimeSpan.FromSeconds(2)) : Match.Empty;
                var tailNamespace = tailLines.Length > 0 ? Regex.Match(tailLines[0], @"^namespace\s+(?<name>[^;{]+)\s*;\s*$", RegexOptions.None, TimeSpan.FromSeconds(2)) : Match.Empty;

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
                    Scanned(i + 1, 1);
                    continue;
                }

                var tailLineEndingMatch = Regex.Match(tailText, @"\r\n|\n|\r", RegexOptions.None, TimeSpan.FromSeconds(2));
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
                Scanned(i + 1, hasUnsafeArtifact ? 1 : 0);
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

        static string[] GetNormalizedLines(string text)
        {
            var lines = Regex.Split(text, @"\r\n|\n|\r", RegexOptions.None, TimeSpan.FromSeconds(2)).ToList();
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
                try { if (File.Exists(tempPath)) File.Delete(tempPath); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    System.Diagnostics.Debug.WriteLine(ex.Message);
                }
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
                    if (!Regex.IsMatch(file, @"[\\/](?:bin|obj)[\\/]", RegexOptions.None, RegexTimeout))
                    {
                        files.Add(Path.GetFullPath(file));
                    }
                }
            }
            return [.. files];
        }
    }
}
