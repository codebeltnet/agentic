using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Agentic.Tooling.CommandLine;
using Agentic.Tooling.Diagnostics;
using Agentic.Tooling.Execution;

namespace Codebelt.Agentic.Cli.BranchInspection;

/// <summary>The <c>inspect-branch</c> capability: the one authority for what a branch contributes, shared by every skill that describes a branch.</summary>
internal static class InspectBranchCommand
{
    private const string Usage = """
        inspect-branch scope [--base <branch>] [--head <revision>]
        inspect-branch scope --range <ancestor>..<revision>
        inspect-branch scope --from <revision> --to <revision>
        inspect-branch diff  --range <sha>..<sha> | --from <sha> --to <sha>
                             [--path <path-or-directory>]... [--start-line <n>] [--line-count <n>]
        Common: [--timeout-seconds <n>] (default 120) [--progress-file <path>] [--heartbeat-seconds <n>] (default 10) [--quiet] [--no-heartbeat]
        scope resolves a comparison to commit IDs and prints its endpoints, statistics and changed files as JSON. By default it compares the
        current branch with its merge base with the integration branch: the default branch of the canonical remote, or a local main or master.
        --range needs a start that is an ancestor of its end. --from and --to compare two states literally, also diverged ones.
        diff prints the raw diff of that comparison. Pass the diffArguments from scope, and --path as scope lists it.
        Both only read the local repository. Exit codes: 0 done, also for an empty comparison, 1 no comparison or a failure, 2 usage error.
        """;

    private static readonly string[] CommonValues = ["range", "from", "to", "timeoutseconds", .. CommandArguments.ObservabilityValues];
    private static readonly JsonSerializerOptions Compact = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static async Task<int> RunAsync(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        var command = args.Length == 0 ? "help" : args[0];
        if (command is "help" or "--help" or "-h")
        {
            await Console.Error.WriteLineAsync(Usage);
            return 0;
        }

        ProgressWriter? progress = null;
        CancellationTokenSource? stop = null;
        ConsoleCancelEventHandler? cancel = null;
        try
        {
            var options = command switch
            {
                "scope" => CommandArguments.Parse(args[1..], ["base", "head", .. CommonValues], CommandArguments.ObservabilitySwitches),
                "diff" => CommandArguments.Parse(args[1..], ["path", "startline", "linecount", .. CommonValues], CommandArguments.ObservabilitySwitches, repeatable: ["path"]),
                _ => throw new UsageException($"Unknown command '{command}'."),
            };
            var timeout = TimeSpan.FromSeconds(options.Number("timeoutseconds", 120, 1, 3600));
            var directory = Directory.GetCurrentDirectory();
            var progressPath = options.ProgressTarget();

            stop = new CancellationTokenSource(timeout);
            cancel = (_, eventArgs) =>
            {
                eventArgs.Cancel = true;
                stop.Cancel();
            };
            Console.CancelKeyPress += cancel;
            progress = ProgressWriter.Begin($"inspect-branch {command}", "committed changes", progressPath, $"inspect-branch:{command}", options.HeartbeatInterval, options.Quiet, options.NoHeartbeat);

            var reader = new BranchComparisonReader(directory, stop.Token);
            var summary = command == "scope" ? await ScopeAsync(reader, options) : await DiffAsync(reader, options);
            progress.Complete(summary, new { exitCode = 0, summary });
            return 0;
        }
        catch (UsageException exception)
        {
            progress?.Failed(exception.Message, new { exitCode = 2, summary = exception.Message });
            await Console.Error.WriteLineAsync($"{exception.Message}\n{Usage}");
            return 2;
        }
        catch (Exception exception) when (exception is InvalidOperationException or IOException or OperationCanceledException or TimeoutException or System.ComponentModel.Win32Exception)
        {
            var message = exception is OperationCanceledException ? "The inspection timed out or was cancelled." : exception.Message;
            var reason = (exception as ComparisonException)?.Reason ?? "inspection-failed";
            // diff prints nothing but the diff on stdout.
            if (command == "scope") await Console.Out.WriteLineAsync(Render(new JsonObject { ["error"] = reason, ["message"] = message }));
            if (progress is null) await Console.Error.WriteLineAsync(message);
            else progress.Failed(message, new { exitCode = 1, reason, summary = message });
            return 1;
        }
        finally
        {
            if (cancel is not null) Console.CancelKeyPress -= cancel;
            progress?.Dispose();
            stop?.Dispose();
        }
    }

    private static async Task<string> ScopeAsync(BranchComparisonReader reader, CommandArguments options)
    {
        var scope = await reader.ResolveAsync(options);
        var files = await reader.ReadInventoryAsync(scope);
        var (ahead, behind) = await reader.CountCommitsAsync(scope);
        var result = new JsonObject
        {
            ["mode"] = scope.Mode,
            ["head"] = new JsonObject { ["ref"] = scope.HeadRef, ["sha"] = scope.To },
            ["base"] = new JsonObject { ["ref"] = scope.BaseRef, ["tipSha"] = scope.BaseTip },
            ["mergeBaseSha"] = scope.MergeBase,
            ["from"] = scope.From,
            ["to"] = scope.To,
            ["diffArguments"] = scope.DiffArguments,
            ["onBaseBranch"] = scope.OnBaseBranch,
            ["ahead"] = ahead,
            ["behind"] = behind,
            ["shallow"] = await reader.IsShallowAsync(),
        };
        if (scope.Warning is not null) result["warning"] = scope.Warning;
        var (additions, deletions) = (files.Sum(file => file.Additions ?? 0), files.Sum(file => file.Deletions ?? 0));
        result["statistics"] = new JsonObject { ["files"] = files.Count, ["additions"] = additions, ["deletions"] = deletions, ["binaryFiles"] = files.Count(file => file.Binary) };
        result["files"] = new JsonArray([.. files.Select(Describe)]);
        await Console.Out.WriteLineAsync(Render(result));
        return $"{scope.Mode} {scope.HeadRef} against {scope.BaseRef}: {files.Count} file(s), +{additions}/-{deletions}";
    }

    private static async Task<string> DiffAsync(BranchComparisonReader reader, CommandArguments options)
    {
        var start = options.Number("startline", 1, 1, int.MaxValue);
        var count = options.Number("linecount", int.MaxValue, 1, int.MaxValue);
        var scope = await reader.ResolveAsync(options, pinned: true);
        var (patch, files, total) = await reader.ReadPatchAsync(scope, options.All("path"));
        string[] lines = patch.EndsWith('\n') ? patch[..^1].Split('\n') : [];
        if (start > Math.Max(lines.Length, 1)) throw new UsageException($"--start-line {start} is behind the last of {lines.Length} line(s).");
        var last = (int)Math.Min(start - 1L + count, lines.Length);
        await Console.Out.WriteAsync(string.Concat(lines[(start - 1)..last].Select(line => line + "\n")));
        await Console.Out.FlushAsync();
        var scopeText = $"{files} of {total} changed file(s)";
        if (lines.Length == 0) return $"no diff lines, {scopeText}";
        return $"lines {start}-{last} of {lines.Length}, {scopeText}{(last < lines.Length ? $"; continue with --start-line {last + 1}" : string.Empty)}";
    }

    private static JsonObject Describe(ChangedFile file)
    {
        var row = new JsonObject { ["status"] = file.Status };
        if (file.OldPath is not null) row["oldPath"] = file.OldPath;
        row["path"] = file.Path;
        if (file.Binary) row["binary"] = true;
        if (file.Additions is not null) (row["additions"], row["deletions"]) = (file.Additions, file.Deletions);
        return row;
    }

    /// <summary>One line for each property and each changed file, so that a host which shortens output leaves whole rows and line ranges stay useful.</summary>
    private static string Render(JsonObject result) =>
        "{\n" + string.Join(",\n", result.Select(property => $"  {JsonSerializer.Serialize(property.Key, Compact)}: {(property.Value is JsonArray { Count: > 0 } rows
            ? $"[\n{string.Join(",\n", rows.Select(row => "    " + row!.ToJsonString(Compact)))}\n  ]"
            : property.Value?.ToJsonString(Compact) ?? "null")}")) + "\n}";
}
