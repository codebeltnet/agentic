using Agentic.Tooling.Evals;
using Agentic.Tooling.Execution;
using Agentic.Tooling.Diagnostics;
using Agentic.Tooling.Measurement;
using Agentic.Tooling.Packaging;
using Agentic.Tooling.Validation;

namespace Agentic.Tooling;

internal static class Program
{
    private const string Usage = """
        Usage:
          agentic-tooling measure --workloads <file> --repo-root <dir> --out <dir> [--runs <n>] [--only <name>]...
                                  [--progress-file <file>] [--quiet] [--no-heartbeat] [--heartbeat-seconds <n>]
          agentic-tooling summarize --runs-file <runs.jsonl> [--json]
          agentic-tooling validate-local [--max-concurrency <n>] [--max-threads <n>] [--timeout-seconds <n>] [--deadline-seconds <n>] [--output-root <dir>]
                                         [--workflow-path <file>] [--repository-root <dir>] [--suite-launcher <token>]... [--progress-file <file>] [--list-suites] [--json]
                                         [--quiet] [--no-heartbeat] [--heartbeat-seconds <n>]
          agentic-tooling run-parallel --items <file> --out <dir> [--max-concurrency <n>] [--timeout-seconds <n>] [--label <text>]
                                       [--progress-file <file>] [--json] [--quiet] [--no-heartbeat] [--heartbeat-seconds <n>]
          agentic-tooling sync-skill-install [--repository-root <dir>] [--skill <name>]... [--verify-only] [--prune] [--feed <dir>] [--official-source <source>] [--version <version>] [observability]
          agentic-tooling cli-version [--repository-root <dir>] [--version <version>]
          agentic-tooling cli-development-version [--repository-root <dir>] [--version <version>] [--official-source <source>]
          agentic-tooling build-file-app --source <file>
          agentic-tooling validate-metadata [--repository-root <dir>] [--ref <ref>]
          agentic-tooling stamp-launcher-guidance [--repository-root <dir>]
          agentic-tooling check-report --path <file.md>
          agentic-tooling verify-test-execution --results <dir> --artifact <name prefix>...
          agentic-tooling verify-tooling-language [--repository-root <dir>]
          agentic-tooling run-ci-suite [--repository-root <dir>] --name <matrix-entry> [observability]
          agentic-tooling validate-repository [--repository-root <dir>] --suite <Templates|Tooling|Docfx> [--max-threads <n>] [--ref <ref>] [--version <version>] [observability]
          agentic-tooling eval-models [--repository-root <dir>] [--runner <claude|codex|opencode>] [--catalog-path <file>] [--require-model <id>] [--refresh] [observability]
          agentic-tooling prepare-evals [--repository-root <dir>] [--working-directory <dir>] (--skill <name> | --changed | --collect-results <dir>) [options] [observability]
          agentic-tooling eval-stage-prerequisites [--repository-root <dir>] --run-root <dir> --candidate-name <name> --requirements-json <json> [observability]
          agentic-tooling csrun-integration [--repository-root <dir>] (--engine-path <csrun.ps1> | --docker) [observability]

        [observability] is [--progress-file <file>] [--quiet] [--no-heartbeat]. These commands report [START], heartbeats and a
                    terminal line on stderr; --progress-file also keeps an atomic progress snapshot for hosts that buffer stderr.
                    stdout keeps only the command's own result.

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
                    Each suite runs `validate-repository --suite <name>` of this tool; --suite-launcher, repeated once per
                    token, names another command to run it under.
        run-parallel
                    Runs independent work items with bounded concurrency, per-item timeouts that kill whole process trees,
                    per-item logs (<name>.log, <name>.stdout) and an atomic results.json. A step either builds a file-based
                    app once ({ "build": "app.cs" }; later commands of the item use its assembly as {build:N}) or runs a
                    command ({ "command": ["exe", "arg"] }). Progress and heartbeats go to stderr and to a progress file
                    (default <out>/progress.json); stdout receives the results.json path, or the results with --json.
                    Item file: { "schema": "codebeltnet/agentic/parallel-items/1",
                                 "items": [ { "name": "x", "workingDirectory": "dir", "environment": { }, "steps": [ ] } ] }
                    Exit 0 only when every item passed; 1 when one failed or timed out; 2 for an invalid item file.
        cli-version Prints the authoritative version for a release: --version, a v<version>/<topic> branch (or pull request head
                    branch), or a v<version> tag on HEAD. Exit 1 when there is none; it is never derived.
        cli-development-version
                    Prints the version that validation and evaluation build a checkout with: the authoritative one, or, when the
                    checkout names none, the latest official version plus one patch. That temporary version has no release
                    authority. validate-local, validate-repository, run-ci-suite, prepare-evals and sync-skill-install apply the
                    same rule and need no --version. Exit 1 when the official version is needed and cannot be read.
        stamp-launcher-guidance
                    Writes AgenticCliVersion.LauncherReference to references/sdk-launcher.md in every skill that runs
                    Codebelt.Agentic.Cli, and prints each file it changed. SKILL.md points to that reference;
                    the Templates suite rejects a stale or missing reference.
        check-report
                    Checks that a generated Markdown report is complete on its own: internal links have a target, nothing links to
                    a neighboring file, code blocks are closed and no path of one machine remains. Prints one finding per line on
                    stdout; exit 1 when there are any. Whether the report explains its subject needs a reader.
        verify-test-execution
                    Checks, in the CI quality gate, that every test a CI job skipped ran in another one. Reads the TRX reports in
                    the artifacts downloaded to --results, one directory each; an --artifact without a usable report is a finding.
                    Prints one finding per line on stdout; exit 1 when there are any.
        csrun-integration
                    Optional maintainer integration for dotnet-csrun: runs the focused fixtures through a trusted local csrun.ps1
                    engine (--engine-path) or the codebeltnet/csrun:10 and :11 images (--docker), one case at a time, and keeps
                    manifests, generated blocks, stdout, stderr and identities under a new OS temp directory, whose path is the
                    only stdout. Positive cases run the generated copy/paste block in a fresh pwsh process. Nothing is downloaded.
                    The deterministic checks are the Csrun* tests of test/Agentic.Tooling.Tests.
        """;

    public static async Task<int> Main(string[] args)
    {
        BackgroundThrottling.Initialize("agentic-tooling", reportPolicy: true);
        if (Path.GetFileName(typeof(Agentic.Evals.EvalRunnerCli).Assembly.Location) == "eval-runner.dll") return await Agentic.Evals.EvalRunnerCli.RunAsync(args);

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
                "sync-skill-install" => await SyncSkillInstallAsync(args[1..], cancellation.Token).ConfigureAwait(false),
                "cli-version" => await CliVersionAsync(args[1..], cancellation.Token).ConfigureAwait(false),
                "cli-development-version" => await CliDevelopmentVersionAsync(args[1..], cancellation.Token).ConfigureAwait(false),
                "build-file-app" => await BuildFileAppAsync(args[1..], cancellation.Token).ConfigureAwait(false),
                "validate-metadata" => await ValidateMetadataAsync(args[1..], cancellation.Token).ConfigureAwait(false),
                "stamp-launcher-guidance" => StampLauncherGuidance(args[1..]),
                "check-report" => await CheckReportAsync(args[1..], cancellation.Token).ConfigureAwait(false),
                "verify-test-execution" => await VerifyTestExecutionAsync(args[1..], cancellation.Token).ConfigureAwait(false),
                "verify-tooling-language" => await VerifyToolingLanguageAsync(args[1..], cancellation.Token).ConfigureAwait(false),
                "run-ci-suite" => await RunCiSuiteAsync(args[1..], cancellation.Token).ConfigureAwait(false),
                "validate-repository" => await ValidateRepositoryAsync(args[1..], cancellation.Token).ConfigureAwait(false),
                "eval-models" => await EvalModelsAsync(args[1..], cancellation.Token).ConfigureAwait(false),
                "prepare-evals" => await PrepareEvalsAsync(args[1..], cancellation.Token).ConfigureAwait(false),
                "eval-stage-prerequisites" => await EvalStagePrerequisitesAsync(args[1..], cancellation.Token).ConfigureAwait(false),
                "csrun-integration" => await CsrunIntegrationAsync(args[1..], cancellation.Token).ConfigureAwait(false),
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
            Console.Error.WriteLine(OperatingSystem.IsWindows()
                ? "[CANCELLED] agentic-tooling | cancelled by user; child processes were terminated with their Job Objects."
                : "[CANCELLED] agentic-tooling | cancelled by user; child process trees were killed; descendants that left them are not tracked.");
            return 130;
        }
    }

    private static int Help(int exitCode)
    {
        (exitCode == 0 ? Console.Out : Console.Error).WriteLine(Usage);
        return exitCode;
    }

    private static Task<int> SyncSkillInstallAsync(string[] args, CancellationToken cancellationToken)
    {
        var arguments = new ArgumentReader(args);
        var repositoryRoot = arguments.RepositoryRoot();
        var skills = arguments.Many("--skill");
        var verifyOnly = arguments.Flag("--verify-only");
        var prune = arguments.Flag("--prune");
        var package = new ContributorPackageOptions(repositoryRoot,
            Path.GetFullPath(arguments.Optional("--feed") ?? ContributorPackageOptions.DefaultFeed),
            arguments.Optional("--official-source") ?? ContributorPackageOptions.NuGetOrg,
            Version: arguments.Optional("--version"));
        var profileRoot = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var progress = CommandProgress(arguments, "sync-skill-install",
            Path.Combine(repositoryRoot, "skills"),
            Path.Combine(profileRoot, ".claude", "skills"),
            Path.Combine(profileRoot, ".agents", "skills"),
            Path.Combine(profileRoot, ".gemini", "antigravity-cli", "skills"));
        arguments.EnsureConsumed();
        return SkillInstallSync.RunAsync(repositoryRoot, profileRoot,
            skills, verifyOnly, prune, Console.Error, cancellationToken, progress, package);
    }

    /// <summary>Prints the authoritative intended version of Codebelt.Agentic.Cli from explicit input, branch, PR head or release tag.</summary>
    private static async Task<int> CliVersionAsync(string[] args, CancellationToken cancellationToken)
    {
        var arguments = new ArgumentReader(args);
        var repositoryRoot = arguments.RepositoryRoot();
        var explicitVersion = arguments.Optional("--version");
        arguments.EnsureConsumed();
        try
        {
            var resolved = await AgenticCliVersion.ResolveAsync(repositoryRoot, explicitVersion, cancellationToken: cancellationToken).ConfigureAwait(false);
            Console.Out.WriteLine(resolved.Version);
            return 0;
        }
        catch (InvalidDataException exception)
        {
            Console.Error.WriteLine(exception.Message);
            return 1;
        }
    }

    /// <summary>Prints the version that development builds of this checkout carry; what established it goes to stderr.</summary>
    private static async Task<int> CliDevelopmentVersionAsync(string[] args, CancellationToken cancellationToken)
    {
        var arguments = new ArgumentReader(args);
        var repositoryRoot = arguments.RepositoryRoot();
        var explicitVersion = arguments.Optional("--version");
        var officialSource = arguments.Optional("--official-source") ?? ContributorPackageOptions.NuGetOrg;
        arguments.EnsureConsumed();
        try
        {
            var resolved = await AgenticCliDevelopmentVersion.ResolveAsync(repositoryRoot, explicitVersion, officialSource, cancellationToken: cancellationToken).ConfigureAwait(false);
            Console.Error.WriteLine($"{AgenticCliVersion.PackageId} {resolved.Version}: {resolved.Detail}");
            Console.Out.WriteLine(resolved.Version);
            return 0;
        }
        catch (InvalidDataException exception)
        {
            Console.Error.WriteLine(exception.Message);
            return 1;
        }
    }

    private static async Task<int> BuildFileAppAsync(string[] args, CancellationToken cancellationToken)
    {
        var arguments = new ArgumentReader(args);
        var source = Path.GetFullPath(arguments.Required("--source"));
        arguments.EnsureConsumed();
        var progress = new ProgressWriter(Console.Error, "build-file-app", quiet: false, heartbeats: true,
            ProgressWriter.DefaultHeartbeatInterval);
        progress.Start(source);
        using var heartbeatStop = new CancellationTokenSource();
        var heartbeat = progress.HeartbeatUntilCancelledAsync(() => "waiting for the build artifact", heartbeatStop.Token);
        try
        {
            var assembly = await FileBasedAppBuild.BuildAsync(source, Console.Error.WriteLine, TimeSpan.FromMinutes(5),
                cancellationToken).ConfigureAwait(false);
            Console.Out.WriteLine(assembly);
            progress.Complete("build artifact ready");
            return 0;
        }
        catch (FileBasedAppBuildException exception)
        {
            progress.Failed(exception.Message);
            return 1;
        }
        finally
        {
            await heartbeatStop.CancelAsync().ConfigureAwait(false);
            await heartbeat.ConfigureAwait(false);
        }
    }

    private static int StampLauncherGuidance(string[] args)
    {
        var arguments = new ArgumentReader(args);
        var root = arguments.RepositoryRoot();
        arguments.EnsureConsumed();
        foreach (var file in RepositoryPoliciesValidation.StampLauncherGuidance(root)) Console.WriteLine(file);
        return 0;
    }

    private static Task<int> ValidateMetadataAsync(string[] args, CancellationToken cancellationToken)
    {
        var arguments = new ArgumentReader(args);
        var root = arguments.RepositoryRoot();
        var reference = arguments.Optional("--ref");
        arguments.EnsureConsumed();
        return SkillMetadataValidation.RunAsync(root, reference, Console.Out, Console.Error, cancellationToken);
    }

    private static Task<int> CheckReportAsync(string[] args, CancellationToken cancellationToken)
    {
        var arguments = new ArgumentReader(args);
        var path = Path.GetFullPath(arguments.Required("--path"));
        arguments.EnsureConsumed();
        return MarkdownReportCheck.RunAsync(path, Console.Out, Console.Error, cancellationToken);
    }

    private static Task<int> VerifyTestExecutionAsync(string[] args, CancellationToken cancellationToken)
    {
        var arguments = new ArgumentReader(args);
        var results = Path.GetFullPath(arguments.Required("--results"));
        var artifacts = arguments.Many("--artifact");
        arguments.EnsureConsumed();
        if (artifacts.Length == 0)
        {
            throw new ArgumentException("Name every expected artifact with --artifact: a missing report would go unnoticed otherwise.");
        }

        return TestExecutionCheck.RunAsync(results, artifacts, Console.Out, Console.Error, cancellationToken);
    }

    private static async Task<int> VerifyToolingLanguageAsync(string[] args, CancellationToken cancellationToken)
    {
        var arguments = new ArgumentReader(args);
        var root = arguments.RepositoryRoot();
        arguments.EnsureConsumed();
        var progress = new ProgressWriter(Console.Error, "verify-tooling-language", quiet: false, heartbeats: false,
            ProgressWriter.DefaultHeartbeatInterval);
        progress.Start(root);
        try
        {
            var violations = await ToolingLanguagePolicy.InspectAsync(root, cancellationToken).ConfigureAwait(false);
            foreach (var path in violations)
            {
                progress.Warning($"{path} is a first-party executable outside the language exceptions");
            }

            if (violations.Count > 0)
            {
                progress.Failed($"{violations.Count} path(s) violate the C# tooling requirement");
                return 1;
            }

            progress.Complete("all first-party executables satisfy the language policy");
            return 0;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            progress.Failed(exception.Message);
            return 1;
        }
    }

    private static Task<int> RunCiSuiteAsync(string[] args, CancellationToken cancellationToken)
    {
        var arguments = new ArgumentReader(args);
        var root = arguments.RepositoryRoot();
        var name = arguments.Required("--name");
        var progress = CommandProgress(arguments, "run-ci-suite");
        arguments.EnsureConsumed();
        return CiSuiteCommand.RunAsync(root, name, Console.Error, Environment.GetEnvironmentVariable("GITHUB_STEP_SUMMARY"), cancellationToken, progress);
    }

    private static Task<int> ValidateRepositoryAsync(string[] args, CancellationToken cancellationToken)
    {
        var arguments = new ArgumentReader(args);
        var root = arguments.RepositoryRoot();
        var suite = arguments.Required("--suite");
        var reference = arguments.Optional("--ref");
        var explicitVersion = arguments.Optional("--version");
        var testThreads = TestThreads(arguments);
        var progress = CommandProgress(arguments, "validate-repository");
        arguments.EnsureConsumed();
        return RepositoryValidation.RunAsync(root, suite, reference, Console.Out, Console.Error, cancellationToken, progress, explicitVersion, testThreads);
    }

    private static async Task<int> CsrunIntegrationAsync(string[] args, CancellationToken cancellationToken)
    {
        var arguments = new ArgumentReader(args);
        var root = arguments.RepositoryRoot();
        var enginePath = arguments.Optional("--engine-path");
        var docker = arguments.Flag("--docker");
        var progress = CommandProgress(arguments, "csrun-integration");
        arguments.EnsureConsumed();
        try
        {
            return await CsrunIntegrationCommand.RunAsync(root, enginePath, docker, Console.Out, Console.Error, progress, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            progress.EndIfUnfinished(cancellationToken);
        }
    }

    private static Task<int> EvalModelsAsync(string[] args, CancellationToken cancellationToken)
    {
        var arguments = new ArgumentReader(args);
        var root = arguments.RepositoryRoot();
        var runner = arguments.Optional("--runner");
        var catalogPath = arguments.Optional("--catalog-path");
        var requireModel = arguments.Optional("--require-model");
        var refresh = arguments.Flag("--refresh");
        var progress = CommandProgress(arguments, "eval-models");
        arguments.EnsureConsumed();
        var options = new HarnessModelsOptions(runner, catalogPath, requireModel, refresh, root);
        return ObserveAsync(progress, runner ?? "all runners", "discovering harness models",
            () => HarnessModelsCommand.RunAsync(options, Console.Out, Console.Error, cancellationToken), cancellationToken);
    }

    private static Task<int> PrepareEvalsAsync(string[] args, CancellationToken cancellationToken)
    {
        var arguments = new ArgumentReader(args);
        var root = arguments.RepositoryRoot();
        var workingDirectory = arguments.Optional("--working-directory");
        var skill = arguments.Optional("--skill");
        var evalValues = arguments.Many("--eval")
            .Select(text => int.TryParse(text, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var id)
                ? id
                : throw new ArgumentException($"--eval must be an integer (got '{text}')."))
            .ToArray();
        int? iteration = arguments.Optional("--iteration") is { } iterText
            ? int.TryParse(iterText, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var iterVal)
                ? iterVal
                : throw new ArgumentException($"--iteration must be an integer (got '{iterText}').")
            : null;
        var changed = arguments.Flag("--changed");
        var baseRef = arguments.Optional("--base");
        var outputRoot = arguments.Optional("--output-root");
        var maxInlineBytes = Integer(arguments, "--max-inline-bytes", 120000, 0, int.MaxValue);
        var skillExposure = arguments.Optional("--skill-exposure") ?? "entrypoint";
        if (skillExposure is not ("entrypoint" or "full-inline"))
        {
            throw new ArgumentException("--skill-exposure must be 'entrypoint' or 'full-inline'.");
        }

        var force = arguments.Flag("--force");
        var runner = arguments.Optional("--runner");
        var model = arguments.Optional("--model");
        var codebeltReference = arguments.Flag("--codebelt-reference");
        var modelCatalogPath = arguments.Optional("--model-catalog-path");
        var reasoningEffort = arguments.Optional("--reasoning-effort");
        var authorizedProfile = arguments.Optional("--authorized-profile");
        var humanRequest = arguments.Optional("--human-request");
        var configurationProfile = arguments.Optional("--configuration-profile") ?? "isolated-default";
        var toolProfile = arguments.Optional("--tool-profile") ?? "default";
        var timeoutSeconds = Integer(arguments, "--timeout-seconds", 900, 1, 86400);
        var concurrency = Integer(arguments, "--concurrency", 16, 1, 128);
        var concurrencyExplicit = arguments.Optional("--concurrency") is not null;
        var collectResults = arguments.Optional("--collect-results");
        var explicitVersion = arguments.Optional("--version");
        // Package outputs: the explicit output root, otherwise every skill's default .bot workspace, and a collected package.
        var outputDirectory = string.IsNullOrWhiteSpace(workingDirectory) ? Environment.CurrentDirectory : workingDirectory;
        var skillsRoot = Path.Combine(root, "skills");
        string[] packageRoots = [
            .. outputRoot is not null ? [Path.GetFullPath(outputRoot, outputDirectory)]
                : (skill is not null ? [skill] : Directory.Exists(skillsRoot) ? Directory.GetDirectories(skillsRoot).Select(Path.GetFileName) : [])
                    .Select(name => Path.Combine(root, ".bot", $"{name}-workspace")),
            .. collectResults is not null ? [Path.GetFullPath(collectResults)] : Array.Empty<string>(),
        ];
        var progress = CommandProgress(arguments, "prepare-evals", packageRoots);
        arguments.EnsureConsumed();

        var options = new EvalPreparationOptions
        {
            PackageFactory = (checkout, _, version, token) => RepositoryEvalPackage.PackAgenticCliAsync(checkout, version, token),
            RepositoryRoot = root,
            WorkingDirectory = workingDirectory,
            Skill = skill,
            Evals = evalValues,
            Iteration = iteration,
            Changed = changed,
            BaseRef = baseRef,
            OutputRoot = outputRoot,
            MaxInlineBytes = maxInlineBytes,
            SkillExposure = skillExposure,
            Force = force,
            Runner = runner,
            Model = model,
            CodebeltReference = codebeltReference,
            ModelCatalogPath = modelCatalogPath,
            ReasoningEffort = reasoningEffort,
            AuthorizedProfile = authorizedProfile,
            HumanRequest = humanRequest,
            ConfigurationProfile = configurationProfile,
            ToolProfile = toolProfile,
            TimeoutSeconds = timeoutSeconds,
            Concurrency = concurrency,
            ConcurrencyExplicit = concurrencyExplicit,
            CollectResults = collectResults,
            Version = explicitVersion,
        };
        var scope = collectResults is not null ? $"collect {collectResults}" : changed ? "changed skills" : skill ?? "unspecified";
        return ObserveAsync(progress, scope, "preparing evaluation packages",
            () => EvalPreparationCommand.RunAsync(options, Console.Out, Console.Error, cancellationToken), cancellationToken);
    }

    private static async Task<int> EvalStagePrerequisitesAsync(string[] args, CancellationToken cancellationToken)
    {
        var arguments = new ArgumentReader(args);
        var root = arguments.RepositoryRoot();
        var runRoot = Path.GetFullPath(arguments.Required("--run-root"));
        var candidateName = arguments.Required("--candidate-name");
        var requirementsJson = arguments.Required("--requirements-json");
        var progress = CommandProgress(arguments, "eval-stage-prerequisites", runRoot);
        arguments.EnsureConsumed();

        var node = System.Text.Json.Nodes.JsonNode.Parse(requirementsJson) as System.Text.Json.Nodes.JsonObject
            ?? throw new ArgumentException("--requirements-json must be a JSON object.");
        return await ObserveAsync(progress, candidateName, "staging prerequisites", async () =>
        {
            var staged = await EvalPrerequisites.InitializeAsync(node, runRoot, candidateName, root, cancellationToken).ConfigureAwait(false);
            Console.Out.WriteLine((staged ?? new System.Text.Json.Nodes.JsonObject()).ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = false }));
            return 0;
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The stderr writer of one whole command, mirrored into an atomic progress snapshot only when <c>--progress-file</c>
    /// asks for one.
    /// </summary>
    private static ProgressWriter CommandProgress(ArgumentReader arguments, string operation, params string[] outputRoots)
    {
        var requested = arguments.Optional("--progress-file");
        var quiet = arguments.Flag("--quiet");
        var noHeartbeat = arguments.Flag("--no-heartbeat");
        var progress = new ProgressWriter(Console.Error, operation, quiet, !noHeartbeat, ProgressWriter.DefaultHeartbeatInterval);
        if (requested is null)
        {
            return progress;
        }

        // A snapshot inside a tree the command writes would replace or pollute its output, and creating its directory
        // early would change how the command sees that tree.
        var path = ProgressFile.CheckTarget(requested, outputRoots.Select(root => new ProgressGuardPath($"the {operation} output", root, ProgressGuard.Tree)));
        return progress.MirrorTo(new ProgressFile(path, operation, progress.HeartbeatInterval, progress.Warning));
    }

    /// <summary>Reports one whole command that has no reporting of its own: start, timed heartbeats and a terminal state.</summary>
    private static async Task<int> ObserveAsync(ProgressWriter progress, string scope, string activity, Func<Task<int>> body, CancellationToken cancellationToken)
    {
        progress.Start(scope);
        using var heartbeatStop = new CancellationTokenSource();
        var heartbeat = progress.HeartbeatUntilCancelledAsync(() => activity, heartbeatStop.Token);
        try
        {
            var exitCode = await body().ConfigureAwait(false);
            if (exitCode == 0)
            {
                progress.Complete($"{activity} finished");
            }
            else
            {
                progress.Failed($"{activity} failed (exit {exitCode})");
            }

            return exitCode;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            progress.Failed($"{activity} failed: {exception.Message}");
            throw;
        }
        finally
        {
            await heartbeatStop.CancelAsync().ConfigureAwait(false);
            await heartbeat.ConfigureAwait(false);
            progress.EndIfUnfinished(cancellationToken);
        }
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

    internal static ValidateLocalOptions ParseValidateLocal(string[] args)
    {
        var arguments = new ArgumentReader(args);
        var options = new ValidateLocalOptions
        {
            MaxConcurrency = Integer(arguments, "--max-concurrency", ResourceBudget.DefaultConcurrency(Environment.ProcessorCount), 1, 128),
            TestThreads = TestThreads(arguments),
            TimeoutSeconds = Integer(arguments, "--timeout-seconds", (int)RepositoryValidation.SuiteTimeout.TotalSeconds, 0, 86400),
            DeadlineSeconds = Integer(arguments, "--deadline-seconds", 0, 0, 86400),
            OutputRoot = arguments.Optional("--output-root"),
            WorkflowPath = arguments.Optional("--workflow-path"),
            RepositoryRoot = arguments.Optional("--repository-root"),
            ProgressFile = arguments.Optional("--progress-file"),
            SuiteLauncher = arguments.Many("--suite-launcher") is { Length: > 0 } launcher ? launcher : null,
            ListSuites = arguments.Flag("--list-suites"),
            Json = arguments.Flag("--json"),
            Quiet = arguments.Flag("--quiet"),
            NoHeartbeat = arguments.Flag("--no-heartbeat"),
            HeartbeatSeconds = Integer(arguments, "--heartbeat-seconds", 10, 1, 300),
        };
        arguments.EnsureConsumed();
        return options;
    }

    /// <summary>The caller's test thread limit: <c>--max-threads</c>, or else the environment variable.</summary>
    private static int? TestThreads(ArgumentReader arguments) =>
        arguments.Optional("--max-threads") is null ? ResourceBudget.RequestedTestThreads() : Integer(arguments, "--max-threads", 1, 1, 1024);

    private static RunParallelOptions ParseRunParallel(string[] args)
    {
        var arguments = new ArgumentReader(args);
        var options = new RunParallelOptions
        {
            ItemsPath = Path.GetFullPath(arguments.Required("--items")),
            OutputDirectory = Path.GetFullPath(arguments.Required("--out")),
            MaxConcurrency = Integer(arguments, "--max-concurrency", ResourceBudget.HostWorkers, 1, 128),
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

    /// <summary><c>--repository-root</c>, or else the repository that contains the current directory.</summary>
    public string RepositoryRoot() => RepositoryLocator.Resolve(Optional("--repository-root"));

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
