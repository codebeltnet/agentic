using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Agentic.Tooling.CommandLine;
using Agentic.Tooling.Diagnostics;
using Agentic.Tooling.Execution;

namespace Codebelt.Agentic.Cli.DotnetTest;

/// <summary>The <c>dotnet-test</c> capability of dotnet-test.</summary>
internal static class DotnetTestCommand
{
    public static async Task<int> RunAsync(string[] args)
    {
        // Inspects .NET xUnit projects, resolves anchored compatible Codebelt/xUnit package sets, and verifies
        // completed entrypoint-owned host migrations. stdout carries the established output; stderr carries progress.
        const string usage = """
            dotnet-test inspect [--repo-root <dir>] [--project-path <path>]
                                [--expected-web-pattern Focused|Shared] [--expected-application-pattern Focused|Shared]
                                [--max-parallel <1-8>] [--timeout-seconds <1-300>]
            dotnet-test resolve-packages --target-framework <tfm> [--target-framework <tfm> ...] --role Unit|WebFunctional|ApplicationFunctional
                                         [--package-id <id> ...] [--xunit-anchor-package-id <id>] [--xunit-anchor-version <ver>]
                                         [--maximum-candidates <1-100>] [--cache-directory <dir>] [--trace-file <path>]
                                         [--service-index-url <url>] [--max-parallel <1-16>] [--timeout-seconds <1-300>]
            dotnet-test verify [--repo-root <dir>] --project-path <path>
                               (--expected-web-pattern Focused|Shared | --expected-application-pattern Focused|Shared) [--json]
                               [--timeout-seconds <1-300>]

            output options: --quiet  --no-heartbeat  --heartbeat-seconds <n>  --progress-file <path>
            PowerShell-style option names such as -RepoRoot, -ProjectPath, -TargetFramework and -ExpectedWebPattern are accepted too.
            Exit codes: 0 passed, 1 failed (or migration violations), 2 usage error (or inspect postcondition failed).
            """;

        string[] commands = ["inspect", "resolve-packages", "verify"];
        string[] repeatableOptions = ["targetframework", "packageid"];
        string[] valueOptions =
        [
            "reporoot", "projectpath", "expectedwebpattern", "expectedapplicationpattern",
            "targetframework", "role", "packageid", "xunitanchorpackageid", "xunitanchorversion",
            "maximumcandidates", "cachedirectory", "tracefile", "serviceindexurl", "restoreexecutable",
            "maxparallel", "timeoutseconds", .. CommandArguments.ObservabilityValues
        ];
        string[] switchOptions = ["json", .. CommandArguments.ObservabilitySwitches];

        var jsonOptions = new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        };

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
            options = CommandArguments.Parse(args[1..], valueOptions, switchOptions, repeatable: repeatableOptions);
        }
        catch (ArgumentException exception)
        {
            await Console.Error.WriteLineAsync($"{exception.Message}\n{usage}");
            return 2;
        }

        using var stop = new CancellationTokenSource();
        Console.CancelKeyPress += (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            stop.Cancel();
        };

        ProgressWriter? reporter = null;
        try
        {
            var timeout = TimeSpan.FromSeconds(Number("timeoutseconds", 60, 1, 300));
            // The snapshot must not replace the project or trace file, nor an existing file in the repository or cache.
            var inputRoot = Single("reporoot") ?? Directory.GetCurrentDirectory();
            var progressPath = options.ProgressTarget(
                new ProgressGuardPath("--project-path", Single("projectpath") is { } project ? Path.Combine(inputRoot, project) : null),
                new ProgressGuardPath("--trace-file", Single("tracefile") is { } trace ? Path.Combine(inputRoot, trace) : null),
                new ProgressGuardPath("--repo-root", Single("reporoot"), ProgressGuard.ExistingFiles),
                new ProgressGuardPath("--cache-directory", Single("cachedirectory"), ProgressGuard.ExistingFiles));

            var scope = command == "resolve-packages"
                ? $"{Single("role") ?? "?"} ({string.Join(';', ListValues("targetframework"))})"
                : Single("projectpath") ?? Single("reporoot") ?? Directory.GetCurrentDirectory();
            reporter = ProgressWriter.Begin($"dotnet-test {command}", scope, progressPath, $"dotnet-test:{command}", options.HeartbeatInterval, options.Quiet, options.NoHeartbeat);

            // Each command evaluates or restores projects in dotnet processes of its own.
            BackgroundThrottling.OptOutProcessTree();
            switch (command)
            {
                case "inspect":
                {
                    var repoRoot = Single("reporoot") ?? Directory.GetCurrentDirectory();
                    var projectPath = Single("projectpath");
                    var expectedWeb = ValidatePattern("expected-web-pattern", Single("expectedwebpattern"));
                    var expectedApp = ValidatePattern("expected-application-pattern", Single("expectedapplicationpattern"));
                    var maxParallel = Number("maxparallel", 4, 1, 8);
                    var output = await TestInspection.InspectAsync(
                        repoRoot, projectPath, expectedWeb, expectedApp, maxParallel, timeout, Items, stop.Token);
                    await Console.Out.WriteLineAsync(output.Report.ToJsonString(jsonOptions));
                    if (output.PostconditionFailed)
                    {
                        reporter.Finish(false, $"inspected {output.Report["projectCount"]} project(s); postcondition blockers found");
                        return 2;
                    }
                    reporter.Finish(true, $"inspected {output.Report["projectCount"]} project(s)");
                    return 0;
                }
                case "resolve-packages":
                {
                    var frameworks = ListValues("targetframework").SelectMany(f => f.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)).ToList();
                    if (frameworks.Count == 0) throw new UsageException("--target-framework is required.");
                    var role = Single("role");
                    if (role is not ("Unit" or "WebFunctional" or "ApplicationFunctional"))
                        throw new UsageException("--role must be Unit, WebFunctional, or ApplicationFunctional.");
                    var packageIds = ListValues("packageid").SelectMany(p => p.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)).ToList();
                    var maxCandidates = ResolveMaximumCandidates();
                    var cacheDir = Single("cachedirectory") ?? Environment.GetEnvironmentVariable("DOTNET_TEST_RESOLVER_CACHE_DIR");
                    var traceFile = Single("tracefile") ?? Environment.GetEnvironmentVariable("DOTNET_TEST_RESOLVER_TRACE_FILE");
                    var serviceIndexUrl = Single("serviceindexurl") ?? PackageResolution.DefaultServiceIndexUrl;
                    var maxParallel = Number("maxparallel", 8, 1, 16);
                    var restoreExe = Single("restoreexecutable");
                    var result = await PackageResolution.ResolveAsync(
                        frameworks,
                        role,
                        packageIds.Count > 0 ? packageIds : null,
                        Single("xunitanchorpackageid"),
                        Single("xunitanchorversion"),
                        maxCandidates,
                        cacheDir,
                        traceFile,
                        serviceIndexUrl,
                        maxParallel,
                        timeout,
                        restoreExe,
                        reporter.Progress,
                        Items,
                        stop.Token);
                    await Console.Out.WriteLineAsync(result.ToJsonString(jsonOptions));
                    reporter.Finish(true, $"resolved {result["packages"]!.AsArray().Count} package(s) (cacheHit={result["cache"]!["hit"]})");
                    return 0;
                }
                default: // verify
                {
                    var repoRoot = Single("reporoot") ?? Directory.GetCurrentDirectory();
                    var projectPath = Single("projectpath");
                    if (string.IsNullOrWhiteSpace(projectPath)) throw new UsageException("--project-path is required.");
                    var expectedWeb = ValidatePattern("expected-web-pattern", Single("expectedwebpattern"));
                    var expectedApp = ValidatePattern("expected-application-pattern", Single("expectedapplicationpattern"));
                    if (expectedWeb is null && expectedApp is null)
                        throw new UsageException("Specify --expected-web-pattern or --expected-application-pattern. The gate verifies a named target pattern; without one there is nothing to verify.");
                    if (expectedWeb is not null && expectedApp is not null)
                        throw new UsageException("ExpectedWebPattern and ExpectedApplicationPattern are mutually exclusive.");

                    var verified = await MigrationVerification.VerifyAsync(
                        repoRoot, projectPath, expectedWeb, expectedApp, timeout, reporter.Progress, stop.Token);
                    await Console.Out.WriteLineAsync(verified.VerdictText);
                    if (options.Has("json"))
                    {
                        await Console.Out.WriteLineAsync(verified.Payload.ToJsonString(jsonOptions));
                    }
                    reporter.Finish(!verified.Failed, $"result={verified.Payload["result"]}");
                    return verified.Failed ? 1 : 0;
                }
            }
        }
        catch (UsageException exception)
        {
            reporter?.Finish(false, exception.Message);
            await Console.Error.WriteLineAsync($"{exception.Message}\n{usage}");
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
            await Console.Error.WriteLineAsync(exception.Message);
            return 1;
        }
        finally
        {
            reporter?.Dispose();
        }

        static string? ValidatePattern(string optionName, string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) return null;
            if (value is "Focused" or "Shared") return value;
            throw new UsageException($"--{optionName} must be Focused or Shared. Found '{value}'.");
        }

        int ResolveMaximumCandidates()
        {
            var explicitText = Single("maximumcandidates");
            if (explicitText is not null)
            {
                return int.TryParse(explicitText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed is >= 1 and <= 100
                    ? parsed
                    : throw new UsageException($"MaximumCandidates must be between 1 and 100. Found '{explicitText}'.");
            }
            var envText = Environment.GetEnvironmentVariable("DOTNET_TEST_MAXIMUM_CANDIDATES");
            if (!string.IsNullOrWhiteSpace(envText))
            {
                if (!int.TryParse(envText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
                    throw new ArgumentException($"DOTNET_TEST_MAXIMUM_CANDIDATES must be an integer. Found '{envText}'.");
                if (parsed is < 1 or > 100)
                    throw new ArgumentException($"MaximumCandidates must be between 1 and 100. Found '{parsed}'.");
                return parsed;
            }
            return 30;
        }

        IReadOnlyList<string> ListValues(string name) => options.All(name);

        string? Single(string name) => options.Single(name);

        int Number(string name, int fallback, int minimum, int maximum) => options.Number(name, fallback, minimum, maximum);

        // Inspection reads projects and resolution reads feeds; either reports done, failed and active work items.
        void Items(int total, int completed, int failed, int active) => reporter?.Count(
            command == "inspect" ? "inspecting projects" : "reading NuGet feeds", new ProgressCounts(total, completed, failed, active, Math.Max(total - completed - failed - active, 0)));
    }
}
