using System.Text.Json;
using Agentic.Tooling.Diagnostics;
using Agentic.Tooling.Execution;

namespace Agentic.Tooling.Validation;

internal static class RepositoryValidation
{
    private const string WorktreesSkill = "skills/git-worktree-merge";
    private static readonly TimeSpan BuildTimeout = TimeSpan.FromMinutes(5);

    internal const string MaxTestThreadsEnvironmentVariable = "AGENTIC_MAX_TEST_THREADS";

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

    public static async Task<int> RunAsync(string root, string suite, string? gitRef, TextWriter output, TextWriter diagnostics, CancellationToken cancellationToken, ProgressWriter? progress = null, string? explicitVersion = null)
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
                IReadOnlyDictionary<string, TemplateBatchCheck>? batchResults = null;
                if (source.IsWorkingTree)
                {
                    var (_, batch) = await TemplateRegressionBatch.RunInProcessAsync(root, diagnostics, cancellationToken).ConfigureAwait(false);
                    batchResults = batch;
                }

                await SkillContractsValidation.RegisterPreScaffoldAsync(source, batchResults, CheckAsync, diagnostics, cancellationToken).ConfigureAwait(false);
                await CheckAsync("Active local shell guidance rejects only legacy PowerShell executable use",
                    () => RepositoryPoliciesValidation.ValidateLocalShellGuidanceAsync(source, cancellationToken)).ConfigureAwait(false);
                await CheckAsync("Local shell policy scanner rejects legacy executable invocations and allows valid terminology", () =>
                {
                    RepositoryPoliciesValidation.ValidateLocalShellScannerSelfTests();
                    return Task.CompletedTask;
                }).ConfigureAwait(false);
                await CheckAsync("Repository docs define the local shell execution policy",
                    () => RepositoryPoliciesValidation.ValidateLocalShellDocsAsync(source, cancellationToken)).ConfigureAwait(false);
                await CheckAsync("Maintained documentation names only scripts that exist",
                    () => RepositoryPoliciesValidation.ValidateScriptReferencesAsync(source, cancellationToken)).ConfigureAwait(false);
                await CheckAsync("Skills run the .NET tool through versionless dnx without hardcoded version pins",
                    () => RepositoryPoliciesValidation.ValidateAgenticCliReferencesAsync(source, cancellationToken)).ConfigureAwait(false);
                await ScaffoldTemplatesValidation.RegisterAsync(source, batchResults, CheckAsync, diagnostics, cancellationToken).ConfigureAwait(false);
                await CheckAsync("CI and deterministic checks stay model-free",
                    () => RepositoryPoliciesValidation.ValidateModelFreeAutomationAsync(source, cancellationToken)).ConfigureAwait(false);
                await SkillContractsValidation.RegisterPostPolicyAsync(source, batchResults, CheckAsync, diagnostics, cancellationToken).ConfigureAwait(false);
                await ScaffoldTemplatesValidation.RegisterRenderedTemplateChecksAsync(source, CheckAsync, diagnostics, cancellationToken).ConfigureAwait(false);
            }
            else if (suite == "Worktrees")
            {
                await CheckAsync("Git worktree gates and simulated host coordination pass against real Git repositories",
                    () => ValidateWorktreesAsync(root, diagnostics, cancellationToken)).ConfigureAwait(false);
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
                    () => RunTestsAsync(root, "Agentic.Tooling.Tests", explicitVersion, diagnostics, TimeSpan.FromMinutes(12), cancellationToken)).ConfigureAwait(false);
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
                        () => RunTestsAsync(root, "Agentic.Tooling.Docfx.Tests", explicitVersion, diagnostics, TimeSpan.FromMinutes(15), cancellationToken)).ConfigureAwait(false);
                }
            }
            else if (suite == "Pr")
            {
                await CheckAsync("Git remote PR routing and deterministic workflow stay integrated", () =>
                {
                    ValidatePullRequest(root);
                    return Task.CompletedTask;
                }).ConfigureAwait(false);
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

    private static async Task ValidateWorktreesAsync(string root, TextWriter diagnostics, CancellationToken cancellationToken)
    {
        string AtRoot(string relative) => Path.Combine(root, relative);
        var fixture = $"{WorktreesSkill}/evals/files/coordination/runtime";
        var work = Directory.CreateTempSubdirectory("agentic-worktrees-");
        try
        {
            // worktree-state is a capability of the skills' .NET tool; reuse the prepared CLI when verified for this run.
            var prepared = PreparedValidationArtifacts.TryLoadForCurrentRun(root);
            var cliTask = prepared is not null
                ? Task.FromResult(prepared.CliAssembly)
                : AgenticCliBuild.BuildAsync(root, Path.Combine(work.FullName, "cli"), diagnostics.WriteLine, cancellationToken);
            if (prepared is not null)
            {
                diagnostics.WriteLine($"Reusing prepared CLI assembly: {prepared.CliAssembly} (version {prepared.Version}).");
            }

            var builds = await Task.WhenAll(
                BuildAsync(fixture + "/workspace-host.cs"),
                BuildAsync("test/regression-drivers/worktree-coordination.cs"),
                cliTask).ConfigureAwait(false);
            var (host, tests, cli) = (builds[0], builds[1], builds[2]);
            await RunVerifiedAsync(new ChildProcessRequest("dotnet", [tests, host, cli], root, Timeout: BuildTimeout),
                line => line.StartsWith("[COMPLETE]", StringComparison.Ordinal) && line.EndsWith("simulated coordination scenarios passed", StringComparison.Ordinal),
                diagnostics, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            work.Delete(recursive: true);
        }

        Task<string> BuildAsync(string path) => FileBasedAppBuild.BuildAsync(AtRoot(path), diagnostics.WriteLine, BuildTimeout, cancellationToken);

    }

    private static void ValidatePullRequest(string root)
    {
        const string skill = "skills/git-remote-pr";
        RequireText("AGENTS.md", "### PR Skill Routing");
        RequireText(skill + "/SKILL.md", "**Body ownership policy:**");
        foreach (var verb in new[] { "prepare", "themes", "plan", "execute" })
        {
            RequireText(skill + "/SKILL.md", $"-- git-remote-pr {verb} ");
        }

        void RequireText(string path, string value)
        {
            if (!File.ReadAllText(Path.Combine(root, path)).Contains(value, StringComparison.Ordinal))
            {
                throw new InvalidDataException($"'{path}' is missing required text '{value}'.");
            }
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

    internal static int? ResolveMaxTestThreads(string? rawValue) =>
        int.TryParse(rawValue, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var threads) && threads > 0
            ? threads
            : null;

    /// <summary>The <c>dotnet test</c> arguments that write an OpenCover report under <paramref name="resultsDirectory"/>; none when it is not set.</summary>
    internal static IReadOnlyList<string> CoverageArguments(string? resultsDirectory) =>
        TestPlatformArguments(resultsDirectory, maxTestThreads: null);

    /// <summary>
    /// Builds the Microsoft.Testing.Platform arguments for <c>dotnet test</c>, combining optional OpenCover reporting
    /// and an optional xUnit <c>--max-threads</c> bound behind a single <c>--</c> separator.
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

    private static async Task RunTestsAsync(string root, string project, string? explicitVersion, TextWriter diagnostics, TimeSpan timeout, CancellationToken cancellationToken)
    {
        // Validation builds the tool at the authoritative intended version, as a pack before its tag does, so tests
        // that run the packed tool exercise the intended stable version.
        var version = (await Packaging.AgenticCliVersion.ResolveAsync(root, explicitVersion, cancellationToken: cancellationToken).ConfigureAwait(false)).Version;
        var prepared = PreparedValidationArtifacts.TryLoadForCurrentRun(root, version);
        var reusePreparedBuild = prepared is not null && prepared.CanReuseTestProject(project);
        var maxTestThreads = ResolveMaxTestThreads(Environment.GetEnvironmentVariable(MaxTestThreadsEnvironmentVariable));
        var cliHome = Directory.CreateTempSubdirectory("agentic-dotnet-home-");
        var environment = new Dictionary<string, string>(CreateIsolatedDotNetEnvironment(cliHome.FullName), StringComparer.Ordinal)
        {
            // Do not leak the outer validate-local manifest or thread budget into nested tests that invoke validate-repository on fixtures.
            [PreparedValidationArtifacts.EnvironmentVariable] = string.Empty,
            [MaxTestThreadsEnvironmentVariable] = string.Empty,
            ["MSBUILDDISABLENODEREUSE"] = "1",
            ["DOTNET_CLI_USE_MSBUILD_SERVER"] = "0",
        };
        if (!string.IsNullOrWhiteSpace(explicitVersion))
        {
            environment["AGENTIC_CLI_VERSION"] = version;
        }

        var platformArguments = TestPlatformArguments(Environment.GetEnvironmentVariable("AGENTIC_TEST_RESULTS"), maxTestThreads);
        string[] arguments = reusePreparedBuild
            ? ["test", "--project", project, "--configuration", "Release", "--no-build", .. platformArguments]
            : ["test", "--project", project, "--configuration", "Release", $"-p:MinVerVersionOverride={version}", .. platformArguments];
        if (reusePreparedBuild)
        {
            diagnostics.WriteLine($"Reusing prepared Release build for {project} (version {version}, --no-build).");
        }

        if (maxTestThreads is { } threads)
        {
            diagnostics.WriteLine($"Delegating xUnit collection parallelism for {project} via --max-threads {threads} (native ProcessorCount: {Environment.ProcessorCount}).");
        }

        try
        {
            await RunVerifiedAsync(
                new ChildProcessRequest("dotnet", arguments,
                    Path.Combine(root, "test"), Environment: environment, Timeout: timeout),
                line => line.Contains("Test run summary: Passed!", StringComparison.Ordinal),
                diagnostics, cancellationToken).ConfigureAwait(false);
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
