using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml;
using Agentic.Tooling.CommandLine;
using Agentic.Tooling.Diagnostics;

namespace Codebelt.Agentic.Cli.DotnetNugetUpdate;

/// <summary>The <c>nuget-update</c> capability of dotnet-nuget-update.</summary>
internal static class NuGetUpdateCommand
{
    public static async Task<int> RunAsync(string[] args)
    {
        // Audits and updates the NuGet package versions a .NET repository declares. stdout carries only the JSON result;
        // progress, heartbeats and errors go to stderr.
        const string usage = """
            nuget-update audit <repo-root> [--package <id>] [--include-prerelease] [--outdated-only] [feed options]
            nuget-update update <repo-root> (--yolo | --apply-auto) [--dry-run] [--include-prerelease] [feed options]
            nuget-update apply <repo-root> (--updates <json> | --updates-file <path>) [--dry-run]
            nuget-update graph <repo-root> [--package <id>]
            nuget-update target-frameworks <repo-root>
            nuget-update resolve <package-id> [--include-prerelease] [feed options]
            nuget-update compare <version-a> <version-b>
            nuget-update sources [<repo-root>]

            feed options:   --source <feed> (repeatable; flat container, service index or local folder; default nuget.org)
                            --max-parallel <1-32> (feed reads at once, default 8)  --timeout-seconds <1-300> (per read, default 15)
            output options: --quiet  --no-heartbeat  --heartbeat-seconds <n>  --progress-file <path>
            PowerShell-style names such as -RepoRoot, -MaxConcurrency and -TimeoutSec are accepted too.
            Exit codes: 0 done, 1 failed, 2 usage error.
            """;

        string[] valueOptions = ["reporoot", "package", "source", "maxparallel", "timeoutseconds", "updates", "updatesfile", "id", "a", "b", .. CommandArguments.ObservabilityValues];
        string[] switchOptions = ["includeprerelease", "outdatedonly", "yolo", "applyauto", "dryrun", "asjson", .. CommandArguments.ObservabilitySwitches];
        var aliases = new Dictionary<string, string> { ["maxconcurrency"] = "maxparallel", ["timeoutsec"] = "timeoutseconds" };
        string[] commands = ["audit", "update", "apply", "graph", "target-frameworks", "resolve", "compare", "sources"];

        Console.OutputEncoding = new UTF8Encoding(false);
        if (args is [] or ["help" or "--help" or "-h"])
        {
            await Console.Error.WriteLineAsync(usage);
            return args.Length == 0 ? 2 : 0;
        }

        string command;
        CommandArguments options;
        try
        {
            command = args[0].ToLowerInvariant();
            if (!commands.Contains(command)) throw new ArgumentException($"Unknown command '{args[0]}'.");
            options = CommandArguments.Parse(args[1..], valueOptions, switchOptions, positional: true, repeatable: ["source"], aliases: aliases);
        }
        catch (ArgumentException exception)
        {
            await Console.Error.WriteLineAsync($"{exception.Message}\n{usage}");
            return 2;
        }

        var positional = options.Positional;
        using var stop = new CancellationTokenSource();
        Console.CancelKeyPress += (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            stop.Cancel();
        };

        ProgressWriter? reporter = null;
        try
        {
            string scope;
            if (command is "resolve" or "compare")
            {
                scope = string.Join(' ', positional.Concat(options.All("id")).Concat(options.All("a")).Concat(options.All("b")));
            }
            else
            {
                var firstPositional = positional.Count > 0 ? positional[0] : null;
                scope = Single("reporoot") ?? firstPositional ?? ".";
            }
            var progressPath = ProgressTarget();
            reporter = ProgressWriter.Begin($"nuget-update {command}", scope, progressPath, $"dotnet-nuget-update:{command}", options.HeartbeatInterval, options.Quiet, options.NoHeartbeat);

            var result = await RunAsync(reporter, stop.Token);
            await Console.Out.WriteLineAsync(result.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
            reporter.Complete(Summary(result));
            return 0;
        }
        catch (ArgumentException exception) when (reporter is null || exception is UsageException)
        {
            reporter?.Failed(exception.Message);
            await Console.Error.WriteLineAsync($"{exception.Message}\n{usage}");
            return 2;
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            reporter?.Failed("cancelled before it finished");
            return 1;
        }
        catch (Exception exception) when (exception is ArgumentException or FormatException or IOException or XmlException or JsonException or UnauthorizedAccessException or InvalidOperationException)
        {
            reporter?.Failed(exception.Message);
            return 1;
        }
        finally
        {
            reporter?.Dispose();
        }

        async Task<JsonObject> RunAsync(ProgressWriter progress, CancellationToken token)
        {
            switch (command)
            {
                case "audit":
                {
                    var audit = await AuditAsync(progress, token);
                    progress.Progress($"classified {audit.Rows.Count} declarations");
                    return audit.ToJson();
                }
                case "update":
                {
                    var yolo = options.Has("yolo");
                    if (!yolo && !options.Has("applyauto")) throw new UsageException("Specify --yolo for a silent safe-update pass or --apply-auto for an attended safe-update pass.");
                    var audit = await AuditAsync(progress, token);
                    progress.Progress($"classified {audit.Rows.Count} declarations; applying safe updates{(options.Has("dryrun") ? " (dry run)" : string.Empty)}");
                    return Commands.Update(audit, yolo, options.Has("dryrun"));
                }
                case "apply":
                {
                    var inline = Single("updates");
                    var file = Single("updatesfile");
                    if (inline is not null && file is not null) throw new UsageException("Specify either --updates or --updates-file, not both.");
                    var json = file is not null ? await File.ReadAllTextAsync(file, token) : inline;
                    if (string.IsNullOrWhiteSpace(json)) throw new UsageException("One of --updates or --updates-file is required.");
                    var updates = Commands.ParseUpdates(json);
                    progress.Progress($"applying {updates.Count} update(s){(options.Has("dryrun") ? " (dry run)" : string.Empty)}");
                    return Commands.Apply(Root(), updates, options.Has("dryrun"));
                }
                case "graph":
                    return Commands.Graph(Root(), Single("package"));
                case "target-frameworks":
                    return Commands.TargetFrameworks(Root());
                case "resolve":
                {
                    var id = Single("id") ?? (positional.Count == 1 ? positional[0] : throw new UsageException("resolve needs one package id."));
                    return await Commands.ResolveAsync(id, options.Has("includeprerelease"), Feeds(progress), Sources(), token);
                }
                case "compare":
                {
                    var a = Single("a") ?? (positional.Count > 0 ? positional[0] : null);
                    var b = Single("b");
                    if (b is null)
                    {
                        if (positional.Count > 1) b = positional[1];
                        else if (positional.Count == 1 && Single("a") is not null) b = positional[0];
                    }
                    if (a is null || b is null) throw new UsageException("compare needs two versions.");
                    return Commands.Compare(a, b);
                }
                default:
                {
                    var root = Single("reporoot") ?? (positional.Count > 0 ? positional[0] : null);
                    return Commands.Sources(root is null ? null : Repository.ResolveRoot(root));
                }
            }
        }

        async Task<Audit> AuditAsync(ProgressWriter progress, CancellationToken token) =>
            await Commands.AuditAsync(Root(), Single("package"), options.Has("includeprerelease"), options.Has("outdatedonly"), Feeds(progress), Sources(), token);

        // The last feed read is always reported; until then a line follows at most about once a second.
        PackageFeeds Feeds(ProgressWriter progress) =>
            new(options.Number("maxparallel", 8, 1, 32), TimeSpan.FromSeconds(options.Number("timeoutseconds", 15, 1, 300)), (total, completed, failed, active) =>
                progress.Count("reading package feeds", new ProgressCounts(total, completed, failed, active, Math.Max(total - completed - active, 0)),
                    $"feed reads: {completed}/{total} done, {failed} failed, {active} active"));

        List<string> Sources() => options.All("source") is { Count: > 0 } sources ? [.. sources] : [PackageFeeds.DefaultSource];

        string Root()
        {
            var root = Single("reporoot") ?? (positional.Count == 1 ? positional[0] : throw new UsageException($"{command} needs one repository root."));
            return Repository.ResolveRoot(root);
        }

        string? Single(string name) => options.Single(name);

        // The snapshot must not replace the updates file, a local feed, or anything in the repository, and a file named like a
        // project or package file inside the repository would later be read as one.
        string? ProgressTarget()
        {
            string? rawRoot = null;
            if (command is not ("resolve" or "compare"))
            {
                var firstPositional = positional.Count > 0 ? positional[0] : null;
                rawRoot = Single("reporoot") ?? firstPositional;
            }
            var localFeeds = options.All("source")
                .SelectMany(source => source.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                .Where(part => !part.StartsWith("http://", StringComparison.OrdinalIgnoreCase) && !part.StartsWith("https://", StringComparison.OrdinalIgnoreCase));
            var userConfig = OperatingSystem.IsWindows()
                ? Path.Combine(Environment.GetEnvironmentVariable("APPDATA") ?? Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "NuGet", "NuGet.Config")
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "NuGet", "NuGet.Config");
            var full = options.ProgressTarget(
            [
                new("--updates-file", Single("updatesfile")),
                .. localFeeds.Select(feed => new ProgressGuardPath("local --source", feed, ProgressGuard.Tree)),
                new("the repository root", rawRoot, ProgressGuard.ExistingFiles),
                new("user NuGet.Config", command == "sources" ? userConfig : null),
            ]);
            if (full is not null && rawRoot is not null && Path.GetRelativePath(Path.GetFullPath(rawRoot), full) is var relative
                && relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) && !Path.IsPathRooted(relative)
                && (Path.GetFileName(full).Equals("Directory.Packages.props", StringComparison.OrdinalIgnoreCase)
                    || Path.GetFileName(full).Equals("NuGet.Config", StringComparison.OrdinalIgnoreCase)
                    || Path.GetExtension(full).ToLowerInvariant() is ".props" or ".targets" or ".csproj" or ".fsproj" or ".vbproj" or ".sln" or ".slnx" or ".config" or ".cs" or ".fs" or ".vb"))
            {
                throw new UsageException($"--progress-file '{full}' overlaps a repository source file under '{Path.GetFullPath(rawRoot)}'. Choose a separate --progress-file path; nothing was written.");
            }

            return full;
        }

        string Summary(JsonObject result) => command switch
        {
            "audit" => $"{result["summary"]!["declared"]} declared: {result["summary"]!["current"]} current, {result["summary"]!["auto"]} auto, {result["summary"]!["approval"]} approval, {result["summary"]!["unresolved"]} unresolved",
            "update" => $"{result["appliedCount"]} of {result["updates"]!.AsArray().Count} safe update(s) applied{(options.Has("dryrun") ? " (dry run)" : string.Empty)}; complete={result["applyComplete"]!.ToJsonString()}",
            "apply" => string.Join(", ", result["results"]!.AsArray().GroupBy(item => (string?)item!["outcome"]).Select(group => $"{group.Count()} {group.Key}")) is { Length: > 0 } outcomes ? outcomes : "nothing to apply",
            "graph" => result["found"]!.GetValue<bool>() ? $"{result["packageCount"]} package declaration(s) in {result["groupCount"]} group(s)" : "no Directory.Packages.props",
            "target-frameworks" => $"{result["targetFrameworks"]!.AsArray().Count} framework(s) across {result["projects"]!.AsArray().Count} project(s)",
            "resolve" => result["found"]!.GetValue<bool>() ? $"{result["count"]} version(s); latest {result["latest"]}" : $"not found: {result["error"]}",
            "compare" => $"{result["a"]} {result["relation"]} {result["b"]}",
            _ => $"{result["sources"]!.AsArray().Count} source(s)",
        };
    }
}
