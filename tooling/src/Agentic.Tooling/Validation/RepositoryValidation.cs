using System.Text.Json;
using System.Xml.Linq;
using Agentic.Tooling.Diagnostics;
using Agentic.Tooling.Execution;

namespace Agentic.Tooling.Validation;

internal static class RepositoryValidation
{
    private const string WorktreesSkill = "skills/git-worktree-merge";
    private static readonly TimeSpan BuildTimeout = TimeSpan.FromMinutes(5);

    /// <summary>
    /// The external tools the Docfx suite drives, each with how to provide it, missing from <paramref name="searchPath"/>
    /// (this process's <c>PATH</c> when <see langword="null"/>).
    /// </summary>
    internal static IReadOnlyList<string> MissingDocfxPrerequisites(string? searchPath) =>
        new[]
        {
            ("docfx", "the DocFX CLI (dotnet tool install --global docfx --version <the version .github/workflows/validate-skill-templates.yml pins>), with the .NET global tools directory ~/.dotnet/tools on PATH"),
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

    public static async Task<int> RunAsync(string root, string suite, string? gitRef, TextWriter output, TextWriter diagnostics, CancellationToken cancellationToken, ProgressWriter? progress = null)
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
                await ScaffoldTemplatesValidation.RegisterAsync(source, batchResults, CheckAsync, diagnostics, cancellationToken).ConfigureAwait(false);
                await CheckAsync("Repository automation cannot launch AI or LLM evaluation sessions",
                    () => RepositoryPoliciesValidation.ValidateAiAutomationProhibitionAsync(source, cancellationToken)).ConfigureAwait(false);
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
                await CheckAsync("The package runner progress helpers match their canonical sources", () =>
                {
                    foreach (var name in new[] { "ProgressFile.cs", "ProgressWriter.cs" })
                    {
                        CheckCopy(root, $"tooling/src/Agentic.Tooling/Diagnostics/{name}", $"scripts/eval-runners/{name}");
                    }

                    return Task.CompletedTask;
                }).ConfigureAwait(false);
                await CheckAsync(".NET tooling and skill characterization tests pass",
                    () => RunTestsAsync(root, "Agentic.Tooling.Tests", diagnostics, BuildTimeout, cancellationToken)).ConfigureAwait(false);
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
                        () => RunTestsAsync(root, "Agentic.Tooling.Docfx.Tests", diagnostics, TimeSpan.FromMinutes(15), cancellationToken)).ConfigureAwait(false);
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
            var failed = results.Count(result => result.Status == "FAIL");
            if (failed > 0)
            {
                progress.Failed($"{failed} of {results.Count} checks failed");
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
        var scripts = $"{WorktreesSkill}/scripts";
        var fixture = $"{WorktreesSkill}/evals/files/coordination/runtime";
        CheckCopy(root, "scripts/eval-runners/windows-owned-process.cs", scripts + "/windows-owned-process.cs");
        CheckCopy(root, "tooling/src/Agentic.Tooling/Execution/ExecutableResolver.cs", scripts + "/ExecutableResolver.cs");
        CheckCopy(root, "tooling/src/Agentic.Tooling/Diagnostics/ProgressFile.cs", scripts + "/ProgressFile.cs");
        foreach (var name in new[] { "GitProcess.cs", "ExecutableResolver.cs", "windows-owned-process.cs" })
        {
            CheckCopy(root, $"{scripts}/{name}", $"{fixture}/{name}");
        }

        foreach (var name in new[] { "WorktreeStateFixture", "WorktreeStateDeliveryTest", "WorktreeStateSafetyTest" })
        {
            var path = AtRoot($"tooling/test/Agentic.Tooling.Tests/Skills/{name}.cs");
            if (!File.Exists(path))
            {
                throw new FileNotFoundException($"Required worktree regression '{name}' is missing.", path);
            }
        }

        var host = await BuildAsync(fixture + "/workspace-host.cs").ConfigureAwait(false);
        var state = await BuildAsync(scripts + "/worktree-state.cs").ConfigureAwait(false);
        var tests = await BuildAsync("scripts/tests/worktree-coordination.cs").ConfigureAwait(false);
        await RunVerifiedAsync(new ChildProcessRequest("dotnet", [tests, host, state], root, Timeout: BuildTimeout),
            line => line.StartsWith("[COMPLETE]", StringComparison.Ordinal) && line.EndsWith("simulated coordination scenarios passed", StringComparison.Ordinal),
            diagnostics, cancellationToken).ConfigureAwait(false);

        Task<string> BuildAsync(string path) => FileBasedAppBuild.BuildAsync(AtRoot(path), diagnostics.WriteLine, BuildTimeout, cancellationToken);

    }

    private static void ValidatePullRequest(string root)
    {
        const string skill = "skills/git-remote-pr";
        const string tests = "tooling/test/Agentic.Tooling.Tests";
        RequireText("AGENTS.md", "### PR Skill Routing");
        RequireText("README.md", "| [git-remote-pr](skills/git-remote-pr/SKILL.md) |");
        RequireText(skill + "/SKILL.md", "**Body ownership policy:**");
        foreach (var verb in new[] { "prepare", "themes", "plan", "execute" })
        {
            RequireText(skill + "/SKILL.md", $"scripts/git-remote-pr.cs -- {verb} ");
        }

        CheckCopy(root, "scripts/eval-runners/windows-owned-process.cs", skill + "/scripts/windows-owned-process.cs");
        CheckCopy(root, "tooling/src/Agentic.Tooling/Execution/ExecutableResolver.cs", skill + "/scripts/ExecutableResolver.cs");
        CheckCopy(root, "tooling/src/Agentic.Tooling/Diagnostics/ProgressFile.cs", skill + "/scripts/ProgressFile.cs");
        CheckCopy(root, WorktreesSkill + "/scripts/GitProcess.cs", skill + "/scripts/GitProcess.cs");
        var project = XDocument.Load(Path.Combine(root, tests, "Agentic.Tooling.Tests.csproj"));
        if (!References("Compile", "/skills/git-remote-pr/scripts/PullRequestRules.cs") ||
            !References("ProjectReference", "/Agentic.Tooling.FakeGitHub.csproj"))
        {
            throw new InvalidDataException("Agentic.Tooling.Tests.csproj must include the PR rules and reference the fake GitHub executable.");
        }

        foreach (var suffix in new[] { "Fixture", "RulesTest", "PreparationTest", "EvidenceTest", "ApprovalTest", "ExecutionTest", "VerificationTest" })
        {
            var path = Path.Combine(root, tests, "Skills", $"GitRemotePr{suffix}.cs");
            if (!File.Exists(path))
            {
                throw new FileNotFoundException("Required PR regression source is missing.", path);
            }
        }

        bool References(string element, string suffix) => project.Descendants(element).Any(node =>
            node.Attribute("Include")?.Value.Replace('\\', '/').EndsWith(suffix, StringComparison.Ordinal) == true);

        void RequireText(string path, string value)
        {
            if (!File.ReadAllText(Path.Combine(root, path)).Contains(value, StringComparison.Ordinal))
            {
                throw new InvalidDataException($"'{path}' is missing required text '{value}'.");
            }
        }
    }

    private static void CheckCopy(string root, string source, string destination)
    {
        var original = File.ReadAllText(Path.Combine(root, source)).ReplaceLineEndings("\n");
        var copy = File.ReadAllText(Path.Combine(root, destination)).ReplaceLineEndings("\n");
        if (original != copy)
        {
            throw new InvalidDataException($"'{destination}' drifted from '{source}'.");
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

    private static async Task RunTestsAsync(string root, string project, TextWriter diagnostics, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var cliHome = Directory.CreateTempSubdirectory("agentic-dotnet-home-");
        try
        {
            await RunVerifiedAsync(
                new ChildProcessRequest("dotnet", ["test", "--project", $"test/{project}", "--configuration", "Release"],
                    Path.Combine(root, "tooling"), Environment: CreateIsolatedDotNetEnvironment(cliHome.FullName), Timeout: timeout),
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

        if (outcome.TimedOut || outcome.ExitCode != 0 || !marker)
        {
            var reason = outcome.TimedOut ? "timed out" : outcome.ExitCode != 0 ? $"exited with code {outcome.ExitCode}" : "did not report success";
            throw new InvalidDataException($"{request.FileName} {string.Join(' ', request.Arguments)} {reason}.");
        }
    }

    private sealed record RepositoryCheck(string Name, string Status, string Details);
}
