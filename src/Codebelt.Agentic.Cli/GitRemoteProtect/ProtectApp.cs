using System.Globalization;
using System.Text.Json.Nodes;
using Agentic.Tooling.CommandLine;
using Agentic.Tooling.Diagnostics;

namespace Codebelt.Agentic.Cli.GitRemoteProtect;

/// <summary>
/// CLI entry point for <c>dnx Codebelt.Agentic.Cli --yes -- git-remote-protect &lt;command&gt;</c>.
/// Preserves machine-readable stdout, append-only stderr progress and heartbeats, reserved-path guards,
/// timeout/cancellation process teardown, and explicit approval enforcement.
/// </summary>
internal static class ProtectApp
{
    private const string Usage = """
        git-remote-protect discover [--repository <owner/repo>] [--output-directory <path>]
        git-remote-protect assess   [--repository <owner/repo>] [--snapshot-file <path>] [--policy-file <path>] [--output-directory <path>] [--allow-weaken]
        git-remote-protect plan     [--repository <owner/repo>] [--snapshot-file <path>] [--policy-file <path>] [--assessment-file <path>] [--output-directory <path>] [--allow-weaken]
        git-remote-protect apply    --plan-file <path> --approval-id <APR-...>
        git-remote-protect verify   [--repository <owner/repo>] [--policy-file <path>] [--plan-file <path>] [--output-directory <path>] [--allow-weaken]
        git-remote-protect export   [--repository <owner/repo>] [--snapshot-file <path>] [--output-directory <path>] [--output-file <path>]
        Common: [--timeout-seconds <n>] [--progress-file <path>] [--heartbeat-seconds <n>] [--quiet] [--no-heartbeat]
        Only apply changes the repository, and it needs the approval ID that plan printed.
        Exit codes: 0 finished, 1 failed or usage error.
        """;

    private static readonly Dictionary<string, string[]> KnownValues = new(StringComparer.Ordinal)
    {
        ["discover"] = ["repository", "outputdirectory"],
        ["assess"] = ["repository", "snapshotfile", "policyfile", "outputdirectory"],
        ["plan"] = ["repository", "snapshotfile", "policyfile", "assessmentfile", "outputdirectory"],
        ["apply"] = ["planfile", "approvalid"],
        ["verify"] = ["repository", "policyfile", "planfile", "outputdirectory"],
        ["export"] = ["repository", "snapshotfile", "outputdirectory", "outputfile"],
    };

    private static readonly Dictionary<string, string[]> KnownSwitches = new(StringComparer.Ordinal)
    {
        ["discover"] = [],
        ["assess"] = ["allowweaken"],
        ["plan"] = ["allowweaken"],
        ["apply"] = ["approved"],
        ["verify"] = ["allowweaken"],
        ["export"] = [],
    };

    public static async Task<int> RunAsync(string[] args)
    {
        Console.OutputEncoding = ProtectRules.Utf8;
        var command = args.Length == 0 ? "help" : args[0];
        if (command is "help" or "--help" or "-h")
        {
            await Console.Error.WriteLineAsync(Usage);
            return 0;
        }

        CommandArguments options;
        TimeSpan timeout;
        string? progressPath;
        try
        {
            if (!KnownValues.TryGetValue(command, out var values))
            {
                throw new UsageException($"Unknown command '{command}'.\n{Usage}");
            }

            var switches = KnownSwitches[command];
            options = CommandArguments.Parse(
                args[1..],
                [.. values, "timeoutseconds", .. CommandArguments.ObservabilityValues],
                [.. switches, .. CommandArguments.ObservabilitySwitches]);
            timeout = TimeSpan.FromSeconds(options.Number("timeoutseconds", 900, 1, 86400));

            if (command == "apply" && options.Single("planfile") is null)
            {
                throw new UsageException($"apply requires --plan-file.\n{Usage}");
            }

            progressPath = options.ProgressTarget(ReservedPaths(command, options).Select(r => new ProgressGuardPath(r.Label, r.Path)));
        }
        catch (ArgumentException exception)
        {
            WriteFailure(exception.Message);
            await Console.Error.WriteLineAsync("For the options, run: git-remote-protect --help");
            return 1;
        }

        using var stop = new CancellationTokenSource(timeout);
        var interrupted = false;
        ConsoleCancelEventHandler cancel = (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            Volatile.Write(ref interrupted, true);
            stop.Cancel();
        };
        Console.CancelKeyPress += cancel;
        using var progress = ProgressWriter.Begin(
            "git-remote-protect",
            $"{command} in {Directory.GetCurrentDirectory()}",
            progressPath,
            $"git-remote-protect:{command}",
            options.HeartbeatInterval,
            options.Quiet,
            options.NoHeartbeat);

        var commands = new ProtectCommands(new ProtectGitHubClient(Directory.GetCurrentDirectory(), stop.Token), progress.Progress);
        try
        {
            var result = command switch
            {
                "discover" => await commands.DiscoverAsync(options.Single("repository"), options.Single("outputdirectory")),
                "assess" => await commands.AssessAsync(options.Single("repository"), options.Single("snapshotfile"), options.Single("policyfile"), options.Single("outputdirectory"), options.Has("allowweaken")),
                "plan" => await commands.PlanAsync(options.Single("repository"), options.Single("snapshotfile"), options.Single("policyfile"), options.Single("assessmentfile"), options.Single("outputdirectory"), options.Has("allowweaken")),
                "apply" => await commands.ApplyAsync(options.Required("planfile"), options.Single("approvalid"), Describe),
                "verify" => await commands.VerifyAsync(options.Single("repository"), options.Single("policyfile"), options.Single("planfile"), options.Single("outputdirectory"), options.Has("allowweaken")),
                "export" => await commands.ExportAsync(options.Single("repository"), options.Single("snapshotfile"), options.Single("outputdirectory"), options.Single("outputfile")),
                _ => throw new UsageException($"Unknown command '{command}'."),
            };

            await Console.Out.WriteLineAsync(result);
            progress.Complete($"{command} finished", new { exitCode = 0, summary = $"{command} finished" });
            return 0;
        }
        catch (Exception exception)
        {
            var message = Describe(exception);
            WriteFailure(message);
            var summary = message.Split('\n')[0];
            if (exception is OperationCanceledException && Volatile.Read(ref interrupted))
            {
                progress.Cancelled(summary, new { exitCode = 1, summary });
            }
            else
            {
                progress.Failed(summary, new { exitCode = 1, summary });
            }

            return 1;
        }
        finally
        {
            Console.CancelKeyPress -= cancel;
        }

        string Describe(Exception exception)
        {
            if (exception is not OperationCanceledException) return exception.Message;
            if (Volatile.Read(ref interrupted)) return "The operation was cancelled.";
            return string.Create(CultureInfo.InvariantCulture, $"The operation timed out after {timeout.TotalSeconds:0} seconds.");
        }
    }

    private static IEnumerable<(string Label, string Path)> ReservedPaths(string command, CommandArguments values)
    {
        if (values.Single("snapshotfile") is { Length: > 0 } snap) yield return ("--snapshot-file", NormalizePath(snap));
        if (values.Single("policyfile") is { Length: > 0 } pol) yield return ("--policy-file", NormalizePath(pol));
        if (values.Single("assessmentfile") is { Length: > 0 } assess) yield return ("--assessment-file", NormalizePath(assess));
        if (values.Single("outputfile") is { Length: > 0 } outFile)
        {
            var fullOut = NormalizePath(outFile);
            yield return ("--output-file", fullOut);
            yield return ("export recovery.md", Path.Combine(Path.GetDirectoryName(fullOut)!, "recovery.md"));
        }

        if (values.Single("outputdirectory") is { Length: > 0 } outDir)
        {
            var fullDir = NormalizePath(outDir);
            yield return ("--output-directory", fullDir);
            foreach (var name in new[] { "snapshot.json", "policy.json", "assessment.json", "plan.json", "preview.md", "recovery.md", "export.json", "verify-result.json", "apply-result.json", "pre-apply-export.json", "approval-invalidated.json" })
            {
                yield return ($"{command} output {name}", Path.Combine(fullDir, name));
            }
        }

        if (command == "apply" && values.Single("planfile") is { Length: > 0 } planFile)
        {
            var fullPlan = NormalizePath(planFile);
            var dir = Path.GetDirectoryName(fullPlan)!;
            yield return ("--plan-file", fullPlan);
            yield return ("apply output apply-result.json", Path.Combine(dir, "apply-result.json"));
            yield return ("apply output pre-apply-export.json", Path.Combine(dir, "pre-apply-export.json"));
            yield return ("invalidation marker approval-invalidated.json", Path.Combine(dir, "approval-invalidated.json"));
            foreach (var referenced in ReferencedPlanInputs(fullPlan))
            {
                yield return referenced;
            }
        }
    }

    private static IEnumerable<(string Label, string Path)> ReferencedPlanInputs(string planPath)
    {
        if (!File.Exists(planPath)) return [];
        try
        {
            if (JsonNode.Parse(File.ReadAllText(planPath)) is not JsonObject plan) return [];
            var paths = new List<(string Label, string Path)>();
            foreach (var (key, label) in new[]
            {
                ("snapshot_file", "plan snapshot_file"),
                ("assessment_file", "plan assessment_file"),
                ("policy_file", "plan policy_file"),
                ("preview_file", "plan preview_file"),
                ("recovery_file", "plan recovery_file"),
            })
            {
                if (ProtectRules.Text(plan[key]) is { Length: > 0 } path)
                {
                    paths.Add((label, path));
                }
            }

            return paths;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            return [];
        }
    }

    private static string NormalizePath(string path)
    {
        var expanded = Path.GetFullPath(path);
        var trimmed = expanded.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return trimmed.Length == 0 || trimmed.EndsWith(':') ? expanded : trimmed;
    }

    /// <summary>Some noninteractive hosts show stdout only, so failures are emitted on both streams.</summary>
    private static void WriteFailure(string message)
    {
        Console.Out.WriteLine($"ERROR: {message}");
        Console.Error.WriteLine(message);
    }
}
