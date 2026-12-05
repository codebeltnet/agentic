using Agentic.Tooling.Execution;
using Agentic.Tooling.Measurement;
using Agentic.Tooling.Validation;

namespace Agentic.Tooling;

internal static class Program
{
    private const string Usage = """
        Usage:
          agentic-tooling measure --workloads <file> --repo-root <dir> --out <dir> [--runs <n>] [--only <name>]...
                                  [--progress-file <file>] [--quiet] [--no-heartbeat] [--heartbeat-seconds <n>]
          agentic-tooling summarize --runs-file <runs.jsonl> [--json]
          agentic-tooling validate-local [--max-concurrency <n>] [--timeout-seconds <n>] [--deadline-seconds <n>] [--output-root <dir>]
                                         [--workflow-path <file>] [--repository-root <dir>] [--progress-file <file>] [--list-suites] [--json]
                                         [--quiet] [--no-heartbeat] [--heartbeat-seconds <n>]
          agentic-tooling run-parallel --items <file> --out <dir> [--max-concurrency <n>] [--timeout-seconds <n>] [--label <text>]
                                       [--progress-file <file>] [--json] [--quiet] [--no-heartbeat] [--heartbeat-seconds <n>]

        measure     Runs workloads sequentially and records one JSON line per run (runs.jsonl), per-run logs and environment.json.
                    Progress and heartbeats go to stderr and to a progress file (default <out>/progress.json); stdout receives only the runs.jsonl path.
                    Every session gives its workloads a fresh temp directory, so run 1 starts with empty temp-based caches.
                    Workload file:
                      { "schema": "codebeltnet/agentic/workloads/1", "environment": { "NAME": "value" },
                        "workloads": [ { "name": "x", "audience": "consumer|maintainer", "command": ["exe", "arg"] } ] }
                    Optional per workload: workingDirectory, timeoutSeconds, description, platforms, requiresExplicitSelection.
                    The definitions and results of one investigation are working files; keep them under .bot/.
        summarize   Prints per-workload median, range and sample count as Markdown (or JSON with --json) on stdout.
        validate-local
                    Runs every suite of the CI validation matrix locally, one process per suite, with bounded concurrency,
                    per-suite timeouts that kill whole process trees, and terminal-marker verification. Progress and
                    heartbeats go to stderr and to a progress file (default <output-root>/progress.json); stdout receives
                    the summary.json path, or the summary itself with --json. Exit 0 only when every suite passed verified.
        run-parallel
                    Runs independent work items with bounded concurrency, per-item timeouts that kill whole process trees,
                    per-item logs (<name>.log, <name>.stdout) and an atomic results.json. A step either builds a file-based
                    app once ({ "build": "app.cs" }; later commands of the item use its assembly as {build:N}) or runs a
                    command ({ "command": ["exe", "arg"] }). Progress and heartbeats go to stderr and to a progress file
                    (default <out>/progress.json); stdout receives the results.json path, or the results with --json.
                    Item file: { "schema": "codebeltnet/agentic/parallel-items/1",
                                 "items": [ { "name": "x", "workingDirectory": "dir", "environment": { }, "steps": [ ] } ] }
                    Exit 0 only when every item passed; 1 when one failed or timed out; 2 for an invalid item file.
        """;

    public static async Task<int> Main(string[] args)
    {
        using var cancellation = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cancellation.Cancel();
        };

        try
        {
            return args.FirstOrDefault() switch
            {
                "measure" => await MeasureCommand.RunAsync(ParseMeasure(args[1..]), Console.Out, Console.Error, cancellation.Token).ConfigureAwait(false),
                "summarize" => Summarize(args[1..]),
                "validate-local" => await ValidateLocalCommand.RunAsync(ParseValidateLocal(args[1..]), Console.Out, Console.Error, cancellation.Token).ConfigureAwait(false),
                "run-parallel" => await RunParallelCommand.RunAsync(ParseRunParallel(args[1..]), Console.Out, Console.Error, cancellation.Token).ConfigureAwait(false),
                "--help" or "-h" or null => Help(0),
                _ => Help(2),
            };
        }
        catch (ArgumentException exception)
        {
            Console.Error.WriteLine(exception.Message);
            return Help(2);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            Console.Error.WriteLine("[CANCELLED] agentic-tooling | cancelled by user; owned process trees were terminated.");
            return 130;
        }
    }

    private static int Help(int exitCode)
    {
        (exitCode == 0 ? Console.Out : Console.Error).WriteLine(Usage);
        return exitCode;
    }

    private static MeasureOptions ParseMeasure(string[] args)
    {
        var arguments = new ArgumentReader(args);
        return new MeasureOptions
        {
            WorkloadsPath = arguments.Required("--workloads"),
            RepositoryRoot = Path.GetFullPath(arguments.Required("--repo-root")),
            OutputDirectory = Path.GetFullPath(arguments.Required("--out")),
            ProgressFile = arguments.Optional("--progress-file"),
            Runs = int.Parse(arguments.Optional("--runs") ?? "3", System.Globalization.CultureInfo.InvariantCulture),
            Only = arguments.Many("--only"),
            Quiet = arguments.Flag("--quiet"),
            NoHeartbeat = arguments.Flag("--no-heartbeat"),
            HeartbeatSeconds = Integer(arguments, "--heartbeat-seconds", 10, 1, 300),
        }.Validate(arguments);
    }

    private static MeasureOptions Validate(this MeasureOptions options, ArgumentReader arguments)
    {
        arguments.EnsureConsumed();
        if (options.Runs < 1)
        {
            throw new ArgumentException("--runs must be at least 1.");
        }

        return options;
    }

    private static ValidateLocalOptions ParseValidateLocal(string[] args)
    {
        var arguments = new ArgumentReader(args);
        var options = new ValidateLocalOptions
        {
            MaxConcurrency = Integer(arguments, "--max-concurrency", Environment.ProcessorCount, 1, 128),
            TimeoutSeconds = Integer(arguments, "--timeout-seconds", 900, 0, 86400),
            DeadlineSeconds = Integer(arguments, "--deadline-seconds", 0, 0, 86400),
            OutputRoot = arguments.Optional("--output-root"),
            WorkflowPath = arguments.Optional("--workflow-path"),
            RepositoryRoot = arguments.Optional("--repository-root"),
            ProgressFile = arguments.Optional("--progress-file"),
            ListSuites = arguments.Flag("--list-suites"),
            Json = arguments.Flag("--json"),
            Quiet = arguments.Flag("--quiet"),
            NoHeartbeat = arguments.Flag("--no-heartbeat"),
            HeartbeatSeconds = Integer(arguments, "--heartbeat-seconds", 10, 1, 300),
        };
        arguments.EnsureConsumed();
        return options;
    }

    private static RunParallelOptions ParseRunParallel(string[] args)
    {
        var arguments = new ArgumentReader(args);
        var options = new RunParallelOptions
        {
            ItemsPath = Path.GetFullPath(arguments.Required("--items")),
            OutputDirectory = Path.GetFullPath(arguments.Required("--out")),
            MaxConcurrency = Integer(arguments, "--max-concurrency", Environment.ProcessorCount, 1, 128),
            TimeoutSeconds = Integer(arguments, "--timeout-seconds", 600, 0, 86400),
            Label = arguments.Optional("--label") ?? "run-parallel",
            ProgressFile = arguments.Optional("--progress-file"),
            Json = arguments.Flag("--json"),
            Quiet = arguments.Flag("--quiet"),
            NoHeartbeat = arguments.Flag("--no-heartbeat"),
            HeartbeatSeconds = Integer(arguments, "--heartbeat-seconds", 10, 1, 300),
        };
        arguments.EnsureConsumed();
        return options;
    }

    private static int Integer(ArgumentReader arguments, string name, int fallback, int minimum, int maximum)
    {
        var text = arguments.Optional(name);
        if (text is null)
        {
            return fallback;
        }

        if (!int.TryParse(text, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var value) || value < minimum || value > maximum)
        {
            throw new ArgumentException($"{name} must be an integer from {minimum} to {maximum}.");
        }

        return value;
    }

    private static int Summarize(string[] args)
    {
        var arguments = new ArgumentReader(args);
        var path = arguments.Required("--runs-file");
        var json = arguments.Flag("--json");
        arguments.EnsureConsumed();
        var summaries = SummarizeCommand.Summarize(SummarizeCommand.Read(path));
        Console.Out.Write(json
            ? System.Text.Json.JsonSerializer.Serialize(summaries, MeasurementJson.Indented) + Environment.NewLine
            : SummarizeCommand.ToMarkdown(summaries));
        return 0;
    }
}

/// <summary>Minimal option reader: <c>--name value</c>, repeated values and flags; rejects anything unrecognized.</summary>
internal sealed class ArgumentReader(string[] args)
{
    private readonly bool[] consumed = new bool[args.Length];

    public string Required(string name) => Optional(name) ?? throw new ArgumentException($"Missing required option {name}.");

    public string? Optional(string name) => Many(name) is [var single] ? single : Many(name) is [] ? null : throw new ArgumentException($"Option {name} may be given only once.");

    public string[] Many(string name)
    {
        var values = new List<string>();
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] != name)
            {
                continue;
            }

            if (i + 1 >= args.Length || args[i + 1].StartsWith("--", StringComparison.Ordinal))
            {
                throw new ArgumentException($"Option {name} requires a value.");
            }

            consumed[i] = consumed[i + 1] = true;
            values.Add(args[i + 1]);
        }

        return [.. values];
    }

    public bool Flag(string name)
    {
        var index = Array.IndexOf(args, name);
        if (index >= 0)
        {
            consumed[index] = true;
        }

        return index >= 0;
    }

    public void EnsureConsumed()
    {
        var unknown = args.Where((_, i) => !consumed[i]).ToArray();
        if (unknown.Length > 0)
        {
            throw new ArgumentException($"Unrecognized argument(s): {string.Join(' ', unknown)}");
        }
    }
}
