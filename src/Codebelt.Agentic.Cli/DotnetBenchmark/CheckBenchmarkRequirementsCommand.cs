using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Agentic.Tooling.CommandLine;
using Agentic.Tooling.Diagnostics;
using Agentic.Tooling.Execution;

namespace Codebelt.Agentic.Cli.DotnetBenchmark;

/// <summary>The <c>check-benchmark-requirements</c> capability of dotnet-benchmark.</summary>
internal static class CheckBenchmarkRequirementsCommand
{
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(2);

    public static async Task<int> RunAsync(string[] args)
    {
        // Detects the current state of a repository's BenchmarkDotNet harness for the dotnet-benchmark skill.
        // Read-only: emits one JSON object on stdout; progress, heartbeats and errors go to stderr.
        const string usage = """
            check-benchmark-requirements [--repo-root <dir>] [--benchmark-type <Namespace.TypeBenchmark>] [--skip-sdk-check]
                                         [--timeout-seconds <1-120>] [--quiet] [--no-heartbeat]
                                         [--heartbeat-seconds <n>] [--progress-file <path>]
            PowerShell-style names such as -RepoRoot, -BenchmarkType and -SkipSdkCheck are accepted too.
            Exit codes: 0 inspected, 1 failed, 2 usage error.
            """;

        string[] valueOptions = ["reporoot", "benchmarktype", "timeoutseconds", .. CommandArguments.ObservabilityValues];
        string[] switchOptions = ["skipsdkcheck", .. CommandArguments.ObservabilitySwitches];

        Console.OutputEncoding = new UTF8Encoding(false);
        if (args is ["help" or "--help" or "-h"])
        {
            await Console.Error.WriteLineAsync(usage);
            return 0;
        }

        CommandArguments options;
        try
        {
            options = CommandArguments.Parse(args, valueOptions, switchOptions);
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
            var repoRootArg = Single("reporoot") ?? Directory.GetCurrentDirectory();
            var repoRoot = Path.GetFullPath(repoRootArg);
            if (!Directory.Exists(repoRoot))
            {
                throw new DirectoryNotFoundException($"Repository root not found: {repoRoot}");
            }

            var benchmarkType = Single("benchmarktype");
            var skipSdkCheck = options.Has("skipsdkcheck");
            var timeout = TimeSpan.FromSeconds(options.Number("timeoutseconds", 10, 1, 120));
            var progressPath = options.ProgressTarget(new ProgressGuardPath("--repo-root", repoRoot, ProgressGuard.ExistingFiles));
            reporter = ProgressWriter.Begin("check-benchmark-requirements", $"repoRoot={repoRoot}", progressPath, "dotnet-benchmark:check-requirements",
                options.HeartbeatInterval, options.Quiet, options.NoHeartbeat);

            // --- .NET SDK ---
            var sdkAvailable = false;
            string? sdkVersion = null;
            var sdkStatus = skipSdkCheck ? "skipped" : "not-found";
            if (!skipSdkCheck)
            {
                reporter.Progress("probing dotnet SDK");
                (sdkStatus, sdkVersion) = await ProbeDotNetSdkAsync(repoRoot, timeout, stop.Token);
                sdkAvailable = !string.IsNullOrWhiteSpace(sdkVersion);
            }

            // --- Solution files ---
            reporter.Progress("scanning repository layout");
            var rootFiles = Directory.EnumerateFiles(repoRoot).Select(f => new FileInfo(f)).ToList();
            var slnx = rootFiles.Where(f => string.Equals(f.Extension, ".slnx", StringComparison.OrdinalIgnoreCase)).Select(f => f.Name).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
            var sln = rootFiles.Where(f => string.Equals(f.Extension, ".sln", StringComparison.OrdinalIgnoreCase)).Select(f => f.Name).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
            string solutionFormat;
            if (slnx.Count > 0)
            {
                solutionFormat = "slnx";
            }
            else if (sln.Count > 0)
            {
                solutionFormat = "sln";
            }
            else
            {
                solutionFormat = "none";
            }
            var solutionFiles = slnx.Concat(sln).ToList();

            // --- Central Package Management ---
            var packagesProps = Path.Combine(repoRoot, "Directory.Packages.props");
            var cpm = File.Exists(packagesProps);
            var declaredPackages = new List<string>();
            if (cpm)
            {
                var packagesText = await File.ReadAllTextAsync(packagesProps, stop.Token);
                foreach (var id in new[] { "BenchmarkDotNet", "BenchmarkDotNet.Diagnostics.Windows", "Codebelt.Extensions.BenchmarkDotNet.Console" })
                {
                    if (Regex.IsMatch(packagesText, Regex.Escape($"Include=\"{id}\""), RegexOptions.IgnoreCase, RegexTimeout))
                    {
                        declaredPackages.Add(id);
                    }
                }
            }

            // --- Root Directory.Build.props conventions ---
            var buildProps = Path.Combine(repoRoot, "Directory.Build.props");
            var centralizesBenchmarkConventions = false;
            if (File.Exists(buildProps))
            {
                var buildText = await File.ReadAllTextAsync(buildProps, stop.Token);
                centralizesBenchmarkConventions = Regex.IsMatch(buildText, "IsBenchmarkProject") && Regex.IsMatch(buildText, "IsToolingProject");
            }

            // --- Existing tuning benchmark projects ---
            var tuningDir = Path.Combine(repoRoot, "tuning");
            var benchmarkProjects = new List<string>();
            if (Directory.Exists(tuningDir))
            {
                benchmarkProjects.AddRange(
                    Directory.EnumerateFiles(tuningDir, "*.Benchmarks.csproj", SearchOption.AllDirectories)
                        .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                        .Select(p => ToRelative(repoRoot, p)));
            }

            // --- Existing tooling runner host ---
            var toolingDir = Path.Combine(repoRoot, "tooling");
            JsonObject? runner = null;
            var skipBenchmarksWithReports = false;
            if (Directory.Exists(toolingDir))
            {
                var runnerCsproj = Directory.EnumerateFiles(toolingDir, "*.csproj", SearchOption.AllDirectories)
                    .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                    .FirstOrDefault(p => Regex.IsMatch(File.ReadAllText(p), @"Codebelt\.Extensions\.BenchmarkDotNet\.Console"));
                if (runnerCsproj is not null)
                {
                    var runnerDir = Path.GetDirectoryName(runnerCsproj)!;
                    var programFile = Directory.EnumerateFiles(runnerDir, "Program.cs", SearchOption.TopDirectoryOnly).FirstOrDefault();
                    var programText = programFile is not null ? await File.ReadAllTextAsync(programFile, stop.Token) : string.Empty;
                    var configuredRuntimes = Regex.Matches(programText, @"(?:ClrRuntime|CoreRuntime)\.[A-Za-z0-9_]+", RegexOptions.None, RegexTimeout)
                        .Select(m => m.Value)
                        .Distinct(StringComparer.Ordinal)
                        .ToList();
                    skipBenchmarksWithReports = Regex.IsMatch(programText, @"SkipBenchmarksWithReports\s*=\s*true", RegexOptions.None, RegexTimeout);
                    var usesSlimJob = Regex.IsMatch(programText, @"BenchmarkWorkspaceOptions\.Slim");
                    var runtimesArray = new JsonArray();
                    foreach (var rt in configuredRuntimes) runtimesArray.Add(rt);
                    runner = new JsonObject
                    {
                        ["name"] = Path.GetFileName(runnerDir),
                        ["path"] = ToRelative(repoRoot, runnerCsproj),
                        ["programPath"] = programFile is not null ? ToRelative(repoRoot, programFile) : null,
                        ["referencesConsole"] = true,
                        ["skipBenchmarksWithReports"] = skipBenchmarksWithReports,
                        ["usesSlimJob"] = usesSlimJob,
                        ["configuredRuntimes"] = runtimesArray,
                    };
                }
            }

            // --- reports/ ---
            var reportsPath = Path.Combine(repoRoot, "reports");
            var reportsTuningPath = Path.Combine(reportsPath, "tuning");
            var reportsExists = Directory.Exists(reportsPath);
            var reportFiles = new List<string>();
            if (Directory.Exists(reportsTuningPath))
            {
                reportFiles.AddRange(
                    Directory.EnumerateFiles(reportsTuningPath, "*", SearchOption.TopDirectoryOnly)
                        .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                        .Select(p => ToRelative(repoRoot, p)));
            }

            var matchingReportFiles = new List<string>();
            if (!string.IsNullOrWhiteSpace(benchmarkType))
            {
                var benchmarkTypeName = benchmarkType.Split('.')[^1];
                foreach (var file in reportFiles)
                {
                    var filename = Path.GetFileNameWithoutExtension(file);
                    var potentialTypeFullName = filename.Split('-', 2)[0];
                    var potentialTypeName = potentialTypeFullName.Split('.')[^1];
                    if (potentialTypeName.Equals(benchmarkTypeName, StringComparison.OrdinalIgnoreCase))
                    {
                        matchingReportFiles.Add(file);
                    }
                }
            }

            var wouldSkipRequestedBenchmark = runner is not null
                && skipBenchmarksWithReports
                && !string.IsNullOrWhiteSpace(benchmarkType)
                && matchingReportFiles.Count > 0;

            var harnessReady = runner is not null && benchmarkProjects.Count > 0;

            var result = new JsonObject
            {
                ["repoRoot"] = repoRoot,
                ["sdk"] = new JsonObject
                {
                    ["available"] = sdkAvailable,
                    ["version"] = sdkVersion,
                    ["status"] = sdkStatus,
                },
                ["solutionFormat"] = solutionFormat,
                ["solutionFiles"] = ToJsonArray(solutionFiles),
                ["centralPackageManagement"] = cpm,
                ["declaredBenchmarkPackages"] = ToJsonArray(declaredPackages),
                ["centralizesBenchmarkConventions"] = centralizesBenchmarkConventions,
                ["benchmarkProjects"] = ToJsonArray(benchmarkProjects),
                ["runner"] = runner,
                ["reportsFolderExists"] = reportsExists,
                ["reports"] = new JsonObject
                {
                    ["path"] = ToRelative(repoRoot, reportsPath),
                    ["tuningPath"] = ToRelative(repoRoot, reportsTuningPath),
                    ["files"] = ToJsonArray(reportFiles),
                    ["requestedBenchmarkType"] = benchmarkType,
                    ["matchingReportFiles"] = ToJsonArray(matchingReportFiles),
                    ["wouldSkipRequestedBenchmark"] = wouldSkipRequestedBenchmark,
                },
                ["harnessReady"] = harnessReady,
            };

            await Console.Out.WriteLineAsync(result.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
            reporter.Finish(true, $"solution={solutionFormat}, benchmarkProjects={benchmarkProjects.Count}, harnessReady={harnessReady}");
            return 0;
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

        static async Task<(string Status, string? Version)> ProbeDotNetSdkAsync(string workingDirectory, TimeSpan timeout, CancellationToken token)
        {
            var dotnetExe = FindExecutable(OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
            if (dotnetExe is null) return ("not-found", null);

            using var linked = CancellationTokenSource.CreateLinkedTokenSource(token);
            linked.CancelAfter(timeout);
            try
            {
                var startInfo = Git.CreateStartInfo(dotnetExe, workingDirectory, ["--version"]);
                var result = await Git.RunProcessAsync(startInfo, linked.Token);
                if (result.Code != 0) return ("failed", null);
                var version = result.Output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim();
                return string.IsNullOrWhiteSpace(version) ? ("failed", null) : ("available", version);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                return ("timed-out", null);
            }
            catch (TimeoutException)
            {
                return ("timed-out", null);
            }
            catch (Exception) when (!token.IsCancellationRequested)
            {
                return ("failed", null);
            }
        }

        static string? FindExecutable(string name)
        {
            if (Path.IsPathRooted(name)) return File.Exists(name) ? name : null;
            var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
            foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                var candidate = Path.Combine(dir.Trim(), name);
                if (File.Exists(candidate)) return candidate;
            }
            return null;
        }

        static string ToRelative(string root, string fullPath) =>
            Path.GetRelativePath(root, fullPath).Replace('\\', '/');

        static JsonArray ToJsonArray(IEnumerable<string> items)
        {
            var array = new JsonArray();
            foreach (var item in items) array.Add(item);
            return array;
        }

        string? Single(string name) => options.Single(name);
    }
}
