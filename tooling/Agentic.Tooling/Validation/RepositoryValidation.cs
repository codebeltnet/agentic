using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using Agentic.Tooling.Diagnostics;
using Agentic.Tooling.Execution;

namespace Agentic.Tooling.Validation;

internal static class RepositoryValidation
{
    /// <summary>
    /// The external tools the Docfx suite drives, each with how to provide it, missing from <paramref name="searchPath"/>
    /// (this process's <c>PATH</c> when <see langword="null"/>).
    /// </summary>
    internal static IReadOnlyList<string> MissingDocfxPrerequisites(string? searchPath) =>
        new[]
        {
            ("docfx", "the DocFX CLI (dotnet tool install --global docfx --version <the version .github/workflows/verify.yml pins>), with the .NET global tools directory ~/.dotnet/tools on PATH"),
            ("pwsh", "PowerShell 7+ (pwsh)"),
        }.Where(prerequisite => !IsOnPath(prerequisite.Item1, searchPath)).Select(prerequisite => prerequisite.Item2).ToArray();

    private static bool IsOnPath(string command, string? searchPath)
    {
        try
        {
            ExecutableResolver.Resolve(command, searchPath);
            return true;
        }
        catch (FileNotFoundException)
        {
            return false;
        }
    }

    /// <summary>
    /// Runs <c>validate-metadata</c> for the same tree as the suite. Its machine-readable result stays out of the suite's
    /// stdout; its own progress lines go to the diagnostics stream, where only the suite's terminal line decides the outcome.
    /// </summary>
    internal static async Task ValidateSkillMetadataAsync(string root, string? gitRef, TextWriter diagnostics, CancellationToken cancellationToken)
    {
        using var result = new StringWriter();
        if (await SkillMetadataValidation.RunAsync(root, gitRef, result, diagnostics, cancellationToken).ConfigureAwait(false) != 0)
        {
            throw new InvalidDataException($"validate-metadata failed: {result.ToString().Trim()}");
        }
    }

    public static async Task<int> RunAsync(string root, string suite, string? gitRef, TextWriter output, TextWriter diagnostics, CancellationToken cancellationToken, ProgressWriter? progress = null, string? explicitVersion = null, int? testThreads = null)
    {
        progress ??= new ProgressWriter(diagnostics, "validate-repository", quiet: false, heartbeats: true, ProgressWriter.DefaultHeartbeatInterval);
        progress.Start(string.IsNullOrWhiteSpace(gitRef) ? suite : $"{suite} ({gitRef})");
        using var heartbeatStop = new CancellationTokenSource();
        var heartbeat = progress.HeartbeatUntilCancelledAsync(() => $"running {suite}", heartbeatStop.Token);
        var results = new List<RepositoryCheck>();
        try
        {
            if (suite == "Templates")
            {
                await CheckAsync("All repo-managed skills keep valid metadata, evals and eval fixtures",
                    () => ValidateSkillMetadataAsync(root, gitRef, diagnostics, cancellationToken)).ConfigureAwait(false);
                var source = new RepoSourceReader(root, gitRef);

                await CheckAsync("Active local shell guidance rejects only legacy PowerShell executable use",
                    () => RepositoryPoliciesValidation.ValidateLocalShellGuidanceAsync(source, cancellationToken)).ConfigureAwait(false);
                await CheckAsync("Local shell policy scanner rejects legacy executable invocations and allows valid terminology", () =>
                {
                    RepositoryPoliciesValidation.ValidateLocalShellScannerSelfTests();
                    return Task.CompletedTask;
                }).ConfigureAwait(false);
                await CheckAsync("Maintained documentation names only scripts that exist",
                    () => RepositoryPoliciesValidation.ValidateScriptReferencesAsync(source, cancellationToken)).ConfigureAwait(false);
                await CheckAsync("Skills run the .NET tool through versionless dnx without hardcoded version pins",
                    () => RepositoryPoliciesValidation.ValidateAgenticCliReferencesAsync(source, cancellationToken)).ConfigureAwait(false);
                await ScaffoldTemplatesValidation.RegisterAsync(source, CheckAsync, cancellationToken).ConfigureAwait(false);
                await CheckAsync("CI and deterministic checks stay model-free",
                    () => RepositoryPoliciesValidation.ValidateModelFreeAutomationAsync(source, cancellationToken)).ConfigureAwait(false);
                await SkillContractsValidation.RegisterAsync(source, CheckAsync, cancellationToken).ConfigureAwait(false);
                await ScaffoldTemplatesValidation.RegisterRenderedTemplateChecksAsync(source, CheckAsync, diagnostics, cancellationToken).ConfigureAwait(false);
            }
            else if (suite == "Tooling")
            {
                await CheckAsync("First-party executable tooling uses C# or an approved exception", async () =>
                {
                    var violations = await ToolingLanguagePolicy.InspectAsync(root, cancellationToken).ConfigureAwait(false);
                    if (violations.Count > 0)
                    {
                        throw new InvalidDataException($"First-party tooling must use C#: {string.Join(", ", violations)}");
                    }
                }).ConfigureAwait(false);
                await CheckAsync(".NET tooling and skill characterization tests pass",
                    () => RunTestsAsync(root, "Agentic.Tooling.Tests", explicitVersion, testThreads, diagnostics, TimeSpan.FromMinutes(12), cancellationToken)).ConfigureAwait(false);
            }
            else if (suite == "Docfx")
            {
                // A missing prerequisite fails here at once, not as misleading test failures after minutes of work.
                var missing = MissingDocfxPrerequisites(searchPath: null);
                await CheckAsync("The DocFX CLI and PowerShell 7 are on PATH", () => missing.Count == 0
                    ? Task.CompletedTask
                    : throw new FileNotFoundException("Install and put on PATH: " + string.Join("; ", missing))).ConfigureAwait(false);
                if (missing.Count == 0)
                {
                    await CheckAsync("DocFX xUnit unit, reporting, integration, quality, and run-action tests pass",
                        () => RunTestsAsync(root, "Agentic.Tooling.Docfx.Tests", explicitVersion, testThreads, diagnostics, TimeSpan.FromMinutes(15), cancellationToken)).ConfigureAwait(false);
                }
            }
            else
            {
                progress.Failed($"Unsupported repository validation suite '{suite}'.");
                return 1;
            }

            output.WriteLine(JsonSerializer.Serialize(results));
            var failed = results.Count(result => result.Status is "FAIL" or "TIMEOUT");
            var timedOut = results.Count(result => result.Status == "TIMEOUT");
            if (failed > 0)
            {
                var summary = timedOut > 0
                    ? $"{failed} of {results.Count} checks failed ({timedOut} inner check timed out)"
                    : $"{failed} of {results.Count} checks failed";
                progress.Failed(summary);
                return 1;
            }

            progress.Complete($"{results.Count} checks passed");
            return 0;

            async Task CheckAsync(string name, Func<Task> check)
            {
                progress.Progress(name);
                try
                {
                    await check().ConfigureAwait(false);
                    results.Add(new RepositoryCheck(name, "PASS", string.Empty));
                }
                catch (ValidationCheckTimeoutException exception)
                {
                    results.Add(new RepositoryCheck(name, "TIMEOUT", exception.Message));
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or System.Xml.XmlException or
                    JsonException or FileBasedAppBuildException or System.ComponentModel.Win32Exception)
                {
                    results.Add(new RepositoryCheck(name, "FAIL", exception.Message));
                }
            }
        }
        finally
        {
            await heartbeatStop.CancelAsync().ConfigureAwait(false);
            await heartbeat.ConfigureAwait(false);
            progress.EndIfUnfinished(cancellationToken);
        }
    }

    internal static IReadOnlyDictionary<string, string> CreateIsolatedDotNetEnvironment(string cliHome)
    {
        var nugetPackages = Environment.GetEnvironmentVariable("NUGET_PACKAGES");
        if (string.IsNullOrWhiteSpace(nugetPackages))
        {
            nugetPackages = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages");
        }

        if (!Path.EndsInDirectorySeparator(nugetPackages))
        {
            nugetPackages += Path.DirectorySeparatorChar;
        }

        return new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["DOTNET_CLI_HOME"] = cliHome,
            ["DOTNET_ADD_GLOBAL_TOOLS_TO_PATH"] = "false",
            ["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1",
            ["DOTNET_NOLOGO"] = "1",
            ["XDG_DATA_HOME"] = Path.Combine(cliHome, "share"),
            ["NUGET_PACKAGES"] = nugetPackages,
        };
    }

    /// <summary>The <c>dotnet test</c> arguments that write an OpenCover report under <paramref name="resultsDirectory"/>; none when it is not set.</summary>
    internal static IReadOnlyList<string> CoverageArguments(string? resultsDirectory) =>
        TestPlatformArguments(resultsDirectory, maxTestThreads: null);

    /// <summary>
    /// Builds the Microsoft.Testing.Platform arguments for <c>dotnet test</c>, combining optional OpenCover, TRX, and
    /// JUnit XML reporting and an optional xUnit <c>--max-threads</c> bound behind a single <c>--</c> separator.
    /// </summary>
    internal static IReadOnlyList<string> TestPlatformArguments(string? resultsDirectory, int? maxTestThreads = null)
    {
        var arguments = new List<string>();
        var platformArguments = new List<string>();
        if (!string.IsNullOrWhiteSpace(resultsDirectory))
        {
            arguments.Add("--results-directory");
            arguments.Add(resultsDirectory);
            platformArguments.Add("--coverlet");
            platformArguments.Add("--coverlet-output-format");
            platformArguments.Add("opencover");
            platformArguments.Add("--report-xunit-trx");
            platformArguments.Add("--report-xunit-junit");
        }

        if (maxTestThreads is { } threads and > 0)
        {
            platformArguments.Add("--max-threads");
            platformArguments.Add(threads.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        if (platformArguments.Count > 0)
        {
            arguments.Add("--");
            arguments.AddRange(platformArguments);
        }

        return arguments;
    }

    /// <summary>
    /// Requires at least one <c>*opencover*.xml</c> report under <paramref name="resultsDirectory"/> and measured code in
    /// each of them. CI uploads the files with that name as the coverage that SonarCloud and Codecov import.
    /// </summary>
    internal static void RequireOpenCoverReports(string resultsDirectory)
    {
        var reports = Directory.Exists(resultsDirectory)
            ? Directory.GetFiles(resultsDirectory, "*opencover*.xml", SearchOption.AllDirectories)
            : [];
        if (reports.Length == 0)
        {
            throw new InvalidDataException($"The test run wrote no OpenCover report (*opencover*.xml) under '{resultsDirectory}'. Check that the test project references Codebelt.Coverlet.MTP and look for coverlet errors in the test output.");
        }

        foreach (var report in reports)
        {
            try
            {
                using var reader = XmlReader.Create(report);
                var modules = XDocument.Load(reader).Element("CoverageSession")?.Element("Modules");
                RequireHits("agentic");
                RequireHits("agentic-tooling");

                void RequireHits(string assembly)
                {
                    var points = modules?.Elements("Module")
                        .Where(module => (string?)module.Element("ModuleName") == assembly)
                        .Elements("Classes").Elements("Class").Elements("Methods").Elements("Method")
                        .Elements("SequencePoints").Elements("SequencePoint");
                    if (points?.Any(point => long.TryParse((string?)point.Attribute("vc"), out var visits) && visits > 0) != true)
                    {
                        throw new InvalidDataException($"'{report}' has no visited OpenCover sequence points for '{assembly}'. Check Coverlet instrumentation in the test output.");
                    }
                }
            }
            catch (XmlException exception)
            {
                throw new InvalidDataException($"'{report}' is not well-formed OpenCover XML.", exception);
            }
        }
    }

    /// <summary>
    /// Requires every test that the run under <paramref name="resultsDirectory"/> skipped to belong to a class the Windows
    /// CI job runs, so that no test is skipped on every platform.
    /// </summary>
    internal static void RequireSkippedTestsOnWindows(string resultsDirectory, IReadOnlyCollection<string> windowsTestClasses)
    {
        var reports = Directory.GetFiles(resultsDirectory, "*.junit.xml", SearchOption.AllDirectories);
        if (reports.Length == 0)
        {
            throw new InvalidDataException($"The test run wrote no JUnit report (*.junit.xml) under '{resultsDirectory}', so its skipped tests are unknown.");
        }

        var uncovered = reports.SelectMany(report => XDocument.Load(report).Descendants("testcase"))
            .Where(test => test.Element("skipped") is not null && !windowsTestClasses.Contains((string?)test.Attribute("classname") ?? string.Empty))
            .Select(test => $"{(string?)test.Attribute("name")} ({test.Element("skipped")!.Value.Trim()})")
            .ToArray();
        if (uncovered.Length > 0)
        {
            throw new InvalidDataException($"No CI job runs these skipped tests: {string.Join("; ", uncovered)}. Add a Windows-only test's class to the validate-windows job in .github/workflows/verify.yml, or provide what the test needs here.");
        }
    }

    /// <summary>
    /// The build options of a suite that builds its test project itself. When the tooling host that runs it is current, the
    /// build leaves that host alone: it needs no rebuild, and Windows refuses to overwrite the files of a running program.
    /// </summary>
    internal static IReadOnlyList<string> TestBuildArguments(string root, string version, string? executingAssemblyLocation = null)
    {
        var versionOverride = $"-p:MinVerVersionOverride={version}";
        return ValidationPreparation.IsRunningFromReleaseToolingHost(root, executingAssemblyLocation) && ValidationPreparation.VerifyToolingHostFreshness(root, executingAssemblyLocation).IsFresh
            ? [versionOverride, "-p:SkipToolingHostBuild=true"]
            : [versionOverride];
    }

    // Keep the target framework parent for artifact discovery. A previous run's files must
    // neither satisfy the current run's coverage requirement nor invalidate its reports.
    internal static string? TestRunDirectory(string? resultsRoot, string project) =>
        string.IsNullOrWhiteSpace(resultsRoot) ? null : Path.Combine(resultsRoot, $"{project}-{Guid.NewGuid():N}");

    private static async Task RunTestsAsync(string root, string project, string? explicitVersion, int? testThreads, TextWriter diagnostics, TimeSpan timeout, CancellationToken cancellationToken)
    {
        // Validation builds the tool at the authoritative intended version, as a pack before its tag does, so tests
        // that run the packed tool exercise the intended stable version.
        var version = (await Packaging.AgenticCliVersion.ResolveAsync(root, explicitVersion, cancellationToken: cancellationToken).ConfigureAwait(false)).Version;
        var prepared = PreparedValidationArtifacts.TryLoadForCurrentRun(root, version);
        var reusePreparedBuild = prepared is not null && prepared.CanReuseTestProject(project);
        var maxTestThreads = testThreads ?? ResourceBudget.HostTestThreads;
        var cliHome = Directory.CreateTempSubdirectory("agentic-dotnet-home-");
        var environment = new Dictionary<string, string>(CreateIsolatedDotNetEnvironment(cliHome.FullName), StringComparer.Ordinal)
        {
            // Do not leak the outer validate-local manifest or thread budget into nested tests that invoke validate-repository on fixtures.
            [PreparedValidationArtifacts.EnvironmentVariable] = string.Empty,
            [ResourceBudget.MaxTestThreadsEnvironmentVariable] = string.Empty,
            ["MSBUILDDISABLENODEREUSE"] = "1",
            ["DOTNET_CLI_USE_MSBUILD_SERVER"] = "0",
        };
        if (!string.IsNullOrWhiteSpace(explicitVersion))
        {
            environment["AGENTIC_CLI_VERSION"] = version;
        }

        var testDirectory = Path.GetFullPath(Path.Combine(root, "test"));
        var resultsDirectory = TestRunDirectory(Environment.GetEnvironmentVariable("AGENTIC_TEST_RESULTS"), project);
        var platformArguments = TestPlatformArguments(resultsDirectory, maxTestThreads);
        string[] arguments = ["test", "--project", project, "--configuration", "Release", .. reusePreparedBuild ? ["--no-build"] : TestBuildArguments(root, version), .. platformArguments];

        if (reusePreparedBuild)
        {
            diagnostics.WriteLine($"Reusing prepared Release build for {project} (version {version}, --no-build).");
        }

        diagnostics.WriteLine($"Delegating xUnit collection parallelism for {project} via --max-threads {maxTestThreads} (native ProcessorCount: {Environment.ProcessorCount}).");

        try
        {
            await RunVerifiedAsync(
                new ChildProcessRequest("dotnet", arguments,
                    testDirectory, Environment: environment, Timeout: timeout),
                line => line.Contains("Test run summary: Passed!", StringComparison.Ordinal),
                diagnostics, cancellationToken).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(resultsDirectory))
            {
                var reports = Path.GetFullPath(resultsDirectory, testDirectory);
                RequireOpenCoverReports(reports);
                if (!OperatingSystem.IsWindows())
                {
                    RequireSkippedTestsOnWindows(reports, SuiteMatrix.WindowsTestClasses(Path.Combine(root, ".github", "workflows", "verify.yml"), project));
                }
            }
        }
        finally
        {
            try
            {
                cliHome.Delete(recursive: true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    private static async Task RunVerifiedAsync(ChildProcessRequest request, Func<string, bool> successMarker, TextWriter diagnostics, CancellationToken cancellationToken)
    {
        var marker = false;
        var lockOutput = new Lock();
        var outcome = await ChildProcess.RunAsync(request, (line, _) =>
        {
            lock (lockOutput)
            {
                diagnostics.WriteLine(line);
                marker |= successMarker(line);
            }
        }, onStarted: null, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (outcome.LingeringProcesses)
        {
            diagnostics.WriteLine($"[WARN] {request.FileName} descendants outlived their parent process.");
        }

        if (outcome.TimedOut)
        {
            var limit = ProgressWriter.FormatElapsed(request.Timeout ?? outcome.Elapsed);
            throw new ValidationCheckTimeoutException($"inner check timed out after {limit}: {request.FileName} {string.Join(' ', request.Arguments)}");
        }

        if (outcome.ExitCode != 0 || !marker)
        {
            var reason = outcome.ExitCode != 0 ? $"exited with code {outcome.ExitCode}" : "did not report success";
            throw new InvalidDataException($"{request.FileName} {string.Join(' ', request.Arguments)} {reason}.");
        }
    }

    private sealed record RepositoryCheck(string Name, string Status, string Details);

    private sealed class ValidationCheckTimeoutException(string message) : Exception(message);
}
