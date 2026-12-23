using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Agentic.Tooling.Diagnostics;
using Agentic.Tooling.Execution;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxMarkdownParser;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxCliReport;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxSampleValidation;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxApiNaming;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxConfigLayout;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxNamespaceAndXrefValidator;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxExampleQualityValidator;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxBehavioralEvidence;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxConsumerApiSymbols;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxConsumerApiClassifier;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxConsumerApiDiscovery;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxConsumerApiInvocationAnalyzer;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxProjectInputs;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxRunActionDependencies;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxGenericArityFamilies;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxProjectPackets;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxScopeReporting;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxScopeResolver;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxSymbolOwnership;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxUidSelectors;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxValidationWorkspaces;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxApiModelDiscovery;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxNoBuildApiDiscovery;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxReferenceAssemblyResolver;

namespace Codebelt.Agentic.Cli.DotnetDocfxDigest;

internal static class DocfxValidator
{
    private const string ScriptId = "validate-docfx-digest";
    private const string StartMarker = "<!-- dotnet-docfx-digest:start -->";
    private const string EndMarker = "<!-- dotnet-docfx-digest:end -->";
    internal static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public static int Run(string[] args)
    {
        Options options;
        try
        {
            if (!DocfxCliOptions.TryParse(args, out options, out var parseError, out var wantHelp))
            {
                if (wantHelp)
                {
                    DocfxCliOptions.PrintUsage(ScriptId);
                    return 0;
                }

                DocfxOutput.Error.WriteLine($"{ScriptId}: {parseError}");
                return (int)ExitCode.InvalidArguments;
            }

            if (options.Help)
            {
                DocfxCliOptions.PrintUsage(ScriptId);
                return 0;
            }
        }
        catch (Exception ex)
        {
            DocfxOutput.Error.WriteLine($"{ScriptId}: argument parsing failed: {ex.Message}");
            return (int)ExitCode.InvalidArguments;
        }

        if (DocfxExecutionSettings.IsProcessorBound(options))
        {
            BackgroundThrottling.OptOutProcessTree();
        }

        try
        {
            if (options.RunActionInventory)
            {
                var processRunner = DocfxProcessRunner.ForOptions(options,
                    TimeSpan.FromMinutes(DocfxExecutionSettings.DefaultProcessTimeoutMinutes));
                var root = Path.GetFullPath(string.IsNullOrWhiteSpace(options.RepoRoot) ? "." : options.RepoRoot);
                var config = ResolveDocfxPath(root, options.DocfxPath) ?? throw new IOException("DocFX configuration not found.");
                var report = new Report();
                var directory = Path.GetDirectoryName(config)!;
                var projects = DiscoverProjects(config, directory, report, out var groups);
                var files = DiscoverMarkdown(root, config, directory, report);
                var workspace = new ValidationWorkspace
                {
                    RepoRoot = root, DocfxPath = config, DocfxWorkspace = directory, Projects = projects,
                    LibraryProjects = projects.Where(p => !p.IsTest).ToList(), MarkdownFiles = files,
                    MarkdownTextByPath = new(StringComparer.OrdinalIgnoreCase), OverwriteSections = [], SkipAllowlistEntries = []
                };
                EnsureNamespaceProjectMap(workspace);
                var platformAssemblyPaths = DocfxRunActionInventory.PlatformAssemblyPaths();
                var platformReferences = DocfxRunActionInventory.CreatePlatformReferences(platformAssemblyPaths);
                var dependencyIndex = BuildRunActionDependencyIndex(root, projects, platformAssemblyPaths, options.Framework, processRunner.RunMsBuild);
                var associatedPages = files.Where(file => workspace.ReadMarkdown(file).Contains("<!-- docfx-run-actions:start -->", StringComparison.Ordinal));
                var allExamples = files.SelectMany(file =>
                {
                    var sections = ExtractOverwriteSections(file);
                    var rawLines = workspace.ReadMarkdown(file).Replace("\r\n", "\n").Replace("\r", "\n").Split('\n');
                    var fences = ExtractFences(file);
                    var resolvedOwners = fences.Select(sample => (Sample: sample, Owner: ResolveSampleOwner(sections, sample))).ToList();
                    var totalByUid = resolvedOwners
                        .GroupBy(x => x.Owner.Uid ?? Rel(root, x.Sample.File), StringComparer.Ordinal)
                        .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
                    var seenByUid = new Dictionary<string, int>(StringComparer.Ordinal);
                    return resolvedOwners.Select(item =>
                    {
                        var sample = item.Sample;
                        var owner = item.Owner;
                        var uidKey = owner.Uid ?? Rel(root, sample.File);
                        seenByUid.TryGetValue(uidKey, out var ordinal);
                        ordinal++;
                        seenByUid[uidKey] = ordinal;
                        var fenceCountOnUid = totalByUid[uidKey];
                        var exampleId = $"{uidKey}#{ordinal}";
                        var endLine = sample.StartLine;
                        while (endLine < rawLines.Length && !rawLines[endLine].TrimStart().StartsWith("```", StringComparison.Ordinal))
                        {
                            endLine++;
                        }
                        var closingLine = Math.Min(endLine + 1, rawLines.Length);
                        var error = ResolveSampleContext(sample, root, out var context);
                        var code = context is null ? sample.Code : string.Join("\n", sample.Code.Split('\n').Skip(2));
                        var analysis = DocfxRunActionInventory.AnalyzeExample(code, owner.Uid, platformReferences, dependencyIndex);
                        if (context is not null || error is not null)
                        {
                            var reason = error is null ? "project-bound" : "invalid-source-context";
                            analysis = analysis with
                            {
                                Standalone = false,
                                Eligible = false,
                                Classification = new RunActionClassification(reason, reason, false, string.Empty, null, null, null, null, null)
                            };
                        }
                        var ns = LongestNamespacePrefix(owner.Uid ?? Path.GetFileNameWithoutExtension(file), workspace);
                        return new
                        {
                            sample.File,
                            sample.StartLine,
                            EndLine = closingLine,
                            FileFenceOrdinal = sample.FenceIndex,
                            FenceOrdinal = ordinal,
                            FenceCountOnUid = fenceCountOnUid,
                            ExampleId = exampleId,
                            sample.Code,
                            owner.Uid,
                            context?.Source,
                            context?.Project,
                            ContextError = error,
                            analysis.Standalone,
                            analysis.Eligible,
                            analysis.IsTest,
                            analysis.SourceSha256,
                            analysis.WhitespaceSha256,
                            OwnerProjects = ns is null ? [] : workspace.NamespaceProjects[ns].Select(p => Rel(root, p.Path)).ToArray(),
                            analysis.Imports,
                            analysis.Classification,
                            analysis.Dependencies
                        };
                    });
                }).ToArray();

                var examples = allExamples;
                List<string>? selectedInventoryUids = null;
                if (options.UidSelectors.Count > 0)
                {
                    var knownUids = new HashSet<string>(
                        allExamples.Select(e => e.Uid).Where(u => !string.IsNullOrWhiteSpace(u)).Select(u => u!),
                        StringComparer.Ordinal);
                    var knownExampleIds = new HashSet<string>(allExamples.Select(e => e.ExampleId), StringComparer.Ordinal);
                    var matchedUids = new HashSet<string>(StringComparer.Ordinal);
                    var matchedExampleIds = new HashSet<string>(StringComparer.Ordinal);
                    var canonicalSelectors = new List<string>();
                    var selectorErrors = new List<Diagnostic>();

                    foreach (var rawSelector in options.UidSelectors)
                    {
                        var res = ResolveSingleUidSelector(rawSelector, knownUids, new HashSet<string>(StringComparer.Ordinal), knownExampleIds);
                        if (res.ErrorCode is not null)
                        {
                            selectorErrors.Add(new Diagnostic(res.ErrorCode, null, null, res.ErrorMessage!));
                            continue;
                        }

                        canonicalSelectors.Add(res.CanonicalSelector!);
                        if (res.IsExampleSelector)
                        {
                            matchedExampleIds.Add(res.CanonicalSelector!);
                        }
                        else
                        {
                            matchedUids.Add(res.CanonicalUid!);
                        }
                    }

                    if (selectorErrors.Count > 0)
                    {
                        DocfxOutput.Out.WriteLine(JsonSerializer.Serialize(new
                        {
                            config,
                            error = selectorErrors[0].Code,
                            errors = selectorErrors,
                            examples = Array.Empty<object>(),
                            associatedPages = Array.Empty<string>(),
                            projects = Array.Empty<object>(),
                            warnings = report.Warnings
                        }, JsonOptions));
                        return (int)ExitCode.InvalidArguments;
                    }

                    selectedInventoryUids = canonicalSelectors
                        .Distinct(StringComparer.Ordinal)
                        .OrderBy(s => s, StringComparer.Ordinal)
                        .ToList();
                    examples = allExamples
                        .Where(e => matchedExampleIds.Contains(e.ExampleId) ||
                                    (e.Uid is not null && (matchedUids.Contains(e.Uid) || matchedUids.Contains(DeclaringTypeUidFromMethodUid(e.Uid)))))
                        .ToArray();
                }

                var projectEvidence = projects.Select(p =>
                {
                    dependencyIndex.ProjectsByPath.TryGetValue(Path.GetFullPath(p.Path), out var meta);
                    return new
                    {
                        Path = Rel(root, p.Path),
                        PackageId = meta?.PackageId ?? p.PackageId,
                        AssemblyName = meta?.AssemblyName ?? p.AssemblyName,
                        TargetFrameworks = meta is { TargetFrameworks.Count: > 0 } ? meta.TargetFrameworks : p.TargetFrameworks,
                        IsPackable = meta?.IsPackable ?? !p.IsTest,
                        meta?.Version,
                        Sdk = meta?.Sdk ?? "Microsoft.NET.Sdk",
                        MetadataFrameworks = groups.Where(g => g.ProjectPaths.Any(path => PathsEqual(path, p.Path)))
                            .Select(g => g.Properties.GetValueOrDefault("TargetFramework")).Where(f => f is not null).Distinct(),
                        BuildInputs = RunActionProjectInputs(root, p.Path)
                    };
                });
                DocfxOutput.Out.WriteLine(JsonSerializer.Serialize(new { config, selectedUids = selectedInventoryUids, examples, associatedPages, projects = projectEvidence, warnings = report.Warnings }, JsonOptions));
                return 0;
            }
            if (options.WriteOverwriteRequestPath is not null)
            {
                var processRunner = DocfxProcessRunner.ForOptions(options,
                    TimeSpan.FromMinutes(DocfxExecutionSettings.DefaultProcessTimeoutMinutes));
                return WriteOverwriteCommand(options, processRunner);
            }

            return Validate(options);
        }
        catch (Exception ex)
        {
            if (options.Json)
            {
                var report = new Report { Script = ScriptId, Status = "failed" };
                report.Errors.Add(new Diagnostic("INTERNAL_ERROR", null, null, $"Unexpected internal error: {ex.Message}"));
                DocfxOutput.Out.WriteLine(JsonSerializer.Serialize(report, JsonOptions));
            }
            else
            {
                DocfxOutput.Error.WriteLine($"{ScriptId}: unexpected internal error: {ex}");
            }

            return (int)ExitCode.InternalError;
        }
    }

    private static int Validate(Options options)
    {
        if (options.WorkQueueRequested && DocfxWorkProgress.FindProgressFileConflict(options) is { } conflict)
        {
            new ProgressWriter(DocfxOutput.Error, "work-packet", quiet: true, heartbeats: false, ProgressWriter.DefaultHeartbeatInterval).Failed(conflict);
            return (int)ExitCode.InvalidArguments;
        }

        var report = new Report { Script = ScriptId };
        var phaseTimer = new Stopwatch();
        var progressScope = options.UidSelectors.Count + options.ProjectHints.Count == 0
            ? "repository"
            : string.Join(',', options.UidSelectors.Concat(options.ProjectHints));
        using var workProgress = options.WorkQueueRequested
            ? new DocfxWorkProgress(options.Operation,
                progressScope,
                options.QuietProgress, DocfxOutput.Error, TimeSpan.FromSeconds(10), options.ProgressFilePath)
            : null;
        workProgress?.Report("discovering projects, pages, and API");

        var mode = options.BuildApiModel ? ValidationMode.BuildBackedApiModel : ValidationMode.FastMarkdown;
        report.Summary.ValidationMode = mode == ValidationMode.BuildBackedApiModel
            ? "build-backed-api-model"
            : "fast-markdown";
        var execution = DocfxExecutionSettings.ResolveExecutionSettings(options);
        report.Summary.Execution = new ExecutionSummary
        {
            Profile = execution.Profile,
            LogicalProcessors = execution.LogicalProcessors,
            AvailableMemoryBytes = execution.AvailableMemoryBytes,
            BuildParallelism = execution.BuildParallelism,
            SampleParallelism = execution.SampleParallelism,
            ProcessTimeoutMinutes = execution.ProcessTimeoutMinutes,
            ConcurrentDocfxVerification = execution.ConcurrentDocfxVerification
        };

        // Configure the process guard from options BEFORE anything can shell out. In the default
        // fast path this leaves dotnet/msbuild/docfx/gh entirely disallowed.
        var processRunner = DocfxProcessRunner.ForOptions(options,
            TimeSpan.FromMinutes(execution.ProcessTimeoutMinutes));

        // 1. Resolve repository root.
        string repoRoot;
        try
        {
            repoRoot = Path.GetFullPath(string.IsNullOrWhiteSpace(options.RepoRoot) ? "." : options.RepoRoot);
        }
        catch (Exception ex)
        {
            return Emit(options, report, processRunner, ExitCode.RepoRootMissing, $"Invalid repository root: {ex.Message}");
        }

        report.RepoRoot = repoRoot;
        if (!Directory.Exists(repoRoot))
        {
            return Emit(options, report, processRunner, ExitCode.RepoRootMissing, $"Repository root does not exist: {repoRoot}");
        }

        // 2. Locate the DocFX configuration file.
        var docfxPath = ResolveDocfxPath(repoRoot, options.DocfxPath);
        if (docfxPath is null)
        {
            report.Errors.Add(new Diagnostic("DOCFX_CONFIG_MISSING", null, null,
                "No DocFX configuration file (docfx.json) was found. Looked under .docfx/docfx.json and the repository root."));
            return Emit(options, report, processRunner, ExitCode.DocfxConfigMissing, "DocFX configuration file not found.");
        }

        report.DocfxPath = docfxPath;
        var docfxWorkspace = Path.GetDirectoryName(docfxPath)!;
        phaseTimer.Restart();
        if (options.Framework is null)
        {
            var defaultFramework = ResolveDefaultFramework(docfxPath, report);
            if (defaultFramework is not null)
            {
                options.Framework = defaultFramework;
                options.FrameworkFromDocfxDefault = true;
            }
        }

        if (options.FrameworkExplicitlySpecified)
        {
            report.Summary.FrameworkScope = "explicit-framework";
        }
        else if (options.FrameworkFromDocfxDefault)
        {
            report.Summary.FrameworkScope = "docfx-default-framework";
        }
        else
        {
            report.Summary.FrameworkScope = "all-target-frameworks";
        }
        report.Summary.RequestedFramework = options.Framework;
        DocfxCliReport.WritePhase(options.Json, report, "docfx config", phaseTimer.Elapsed);

        // No-build layout validation: confirm the overwrite directory split without compiling.
        ValidateApiOverwriteLayout(repoRoot, docfxPath, docfxWorkspace, report);

        // 3. Verify AGENTS.md contains the managed block.
        var agentsPath = Path.Combine(repoRoot, "AGENTS.md");
        if (!AgentsBlockPresent(agentsPath))
        {
            report.Errors.Add(new Diagnostic("AGENTS_BLOCK_MISSING", agentsPath, null,
                "AGENTS.md does not contain the dotnet-docfx-digest managed block. Run `dnx Codebelt.Agentic.Cli --yes -- docfx-agents` first."));
        }

        // Cache: compute once for the full validation run so callers do not repeatedly scan the repo root.
        var hasStrongNameKey = HasRootStrongNameKey(repoRoot);

        // 4. Discover DocFX metadata projects from the active docfx.json (no build required).
        phaseTimer.Restart();
        var projects = DiscoverProjects(docfxPath, docfxWorkspace, report, out var metadataGroups);
        DocfxCliReport.WritePhase(options.Json, report, "project discovery", phaseTimer.Elapsed);
        if (projects.Count == 0)
        {
            return Emit(options, report, processRunner, ExitCode.PublicApiDiscoveryFailed, "Project discovery failed.");
        }

        var libraryProjects = projects.Where(p => !p.IsTest).ToList();

        // Store package IDs for use in the assessment work queue GitHub search section.
        report.PackageIds.AddRange(
            libraryProjects
                .Select(p => p.PackageId ?? p.AssemblyName)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(id => id, StringComparer.OrdinalIgnoreCase));

        // Discover and cache DocFX Markdown inputs + overwrite sections once.
        phaseTimer.Restart();
        var markdownFiles = DiscoverMarkdown(repoRoot, docfxPath, docfxWorkspace, report);
        var workspace = new ValidationWorkspace
        {
            RepoRoot = repoRoot,
            DocfxPath = docfxPath,
            DocfxWorkspace = docfxWorkspace,
            Projects = projects,
            LibraryProjects = libraryProjects,
            MarkdownFiles = markdownFiles,
            MarkdownTextByPath = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
            OverwriteSections = new List<OverwriteSection>(),
            SkipAllowlistEntries = new List<ApprovedSkipEntry>()
        };
        foreach (var md in markdownFiles)
        {
            var text = workspace.ReadMarkdown(md);
            workspace.OverwriteSections.AddRange(ExtractOverwriteSections(md, text));
        }

        workspace.SkipAllowlistEntries.AddRange(LoadApprovedSkipEntries(repoRoot, docfxWorkspace, report));

        DocfxCliReport.WritePhase(options.Json, report, "markdown discovery", phaseTimer.Elapsed,
            $"{markdownFiles.Count} file(s)");

        CancellationTokenSource? concurrentDocfxCancellation = null;
        Task<DocfxVerificationResult>? concurrentDocfxTask = null;
        if (options.VerifyDocfxBuild && execution.ConcurrentDocfxVerification)
        {
            concurrentDocfxCancellation = new CancellationTokenSource();
            var cancellationToken = concurrentDocfxCancellation.Token;
            concurrentDocfxTask = Task.Run(
                () => VerifyDocfxBuild(repoRoot, docfxPath, hasStrongNameKey, processRunner, cancellationToken),
                cancellationToken);
        }

        try
        {
        // 5. Build the API model. The default fast path never builds: it reads existing DocFX
        //    YAML metadata when present, otherwise falls back to a conservative source scan.
        //    --build-api-model opts into reflection-backed discovery from compiled assemblies.
        phaseTimer.Restart();
        ApiModel api;
        ApiModelSource apiModelSource;
        if (mode == ValidationMode.BuildBackedApiModel)
        {
            var (buildOk, buildOutput) = BuildDocfxProjects(libraryProjects, repoRoot, options.Configuration,
                hasStrongNameKey, execution.BuildParallelism, processRunner);
            if (!buildOk)
            {
                CancelConcurrentDocfxVerification(concurrentDocfxTask, concurrentDocfxCancellation);
                report.Errors.Add(new Diagnostic("BUILD_FAILED", null, null,
                    $"dotnet build failed (configuration {options.Configuration}).\n{TrimDiagnostic(buildOutput)}"));
                return Emit(options, report, processRunner, ExitCode.BuildFailed, "Build failed.");
            }

            List<string> discoveredFrameworks;
            try
            {
                api = DiscoverApi(libraryProjects, repoRoot, options.Configuration, options.Framework, report, out discoveredFrameworks);
            }
            catch (Exception ex)
            {
                CancelConcurrentDocfxVerification(concurrentDocfxTask, concurrentDocfxCancellation);
                report.Errors.Add(new Diagnostic("PUBLIC_API_DISCOVERY_FAILED", null, null,
                    $"Public API discovery failed: {ex.Message}"));
                return Emit(options, report, processRunner, ExitCode.PublicApiDiscoveryFailed, "Public API discovery failed.");
            }

            report.Summary.DiscoveredFrameworks = discoveredFrameworks.Count > 0 ? discoveredFrameworks : null;
            var allEvaluatedFrameworks = CollectEvaluatedFrameworks(libraryProjects, repoRoot, options.Configuration);
            if (options.Framework is not null)
            {
                var omitted = allEvaluatedFrameworks
                    .Where(tfm => !string.Equals(tfm, options.Framework, StringComparison.OrdinalIgnoreCase))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(tfm => tfm, StringComparer.OrdinalIgnoreCase)
                    .ToList();
                if (omitted.Count > 0)
                {
                    report.Summary.OmittedFrameworks = omitted;
                }
            }

            report.Summary.ApiModelSource = "build-backed";
            apiModelSource = ApiModelSource.BuildBacked;
            DocfxCliReport.WritePhase(options.Json, report, "api model", phaseTimer.Elapsed, "build-backed");

            if (api.Namespaces.Count == 0)
            {
                CancelConcurrentDocfxVerification(concurrentDocfxTask, concurrentDocfxCancellation);
                report.Errors.Add(new Diagnostic("PUBLIC_API_DISCOVERY_FAILED", null, null,
                    "No public API could be discovered from the compiled library assemblies. Ensure the repository builds and exposes public types."));
                return Emit(options, report, processRunner, ExitCode.PublicApiDiscoveryFailed, "Public API discovery failed.");
            }
        }
        else
        {
            api = BuildNoBuildApiModel(workspace, report, out var apiSource);
            apiModelSource = apiSource;
            report.Summary.ApiModelSource = apiSource == ApiModelSource.DocfxYaml ? "docfx-yaml" : "source-scan";
            var noBuildEvaluatedFrameworks = CollectEvaluatedFrameworks(libraryProjects, repoRoot, options.Configuration);
            if (options.Framework is not null)
            {
                var omitted = noBuildEvaluatedFrameworks
                    .Where(tfm => !string.Equals(tfm, options.Framework, StringComparison.OrdinalIgnoreCase))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(tfm => tfm, StringComparer.OrdinalIgnoreCase)
                    .ToList();
                if (omitted.Count > 0)
                {
                    report.Summary.OmittedFrameworks = omitted;
                }
            }
            else if (noBuildEvaluatedFrameworks.Count > 0)
            {
                report.Summary.DiscoveredFrameworks = noBuildEvaluatedFrameworks;
            }
            DocfxCliReport.WritePhase(options.Json, report, "api model", phaseTimer.Elapsed, report.Summary.ApiModelSource);

            if (api.Namespaces.Count == 0)
            {
                // Conservative: do not fail the whole run just because no-build discovery found
                // nothing. Markdown/overwrite/encoding/layout checks above still apply.
                report.Warnings.Add(new Diagnostic("API_MODEL_EMPTY", null, null,
                    "No public API was discovered without building. Markdown, encoding, and overwrite-layout checks still ran. Use --build-api-model for reflection-backed namespace and required-example validation."));
            }
        }

        report.Summary.PublicNamespaces = api.Namespaces.Count;
        report.Summary.RequiredExampleTargets = api.RequiredExampleTargets.Count;
        report.Summary.ExtensionMethods = api.Namespaces.Sum(n => n.ExtensionMethods.Count);

        // Build a filename-keyed index to replace the O(N*M) FirstOrDefault scan per namespace.
        var namespacePageIndex = markdownFiles
            .GroupBy(f => Path.GetFileNameWithoutExtension(f), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        var allOverwriteSections = workspace.OverwriteSections;

        // 6b. Project/UID-scoped discovery: git state, packets, skipped generic-arity families, symbol ownership,
        //     and scope selection (full / explicit --project / explicit --uid / seeded dry-run) before validation
        //     so namespace, required-example, sample compilation, and behavioral checks stay strictly scoped.
        phaseTimer.Restart();
        EnsureNamespaceProjectMap(workspace);
        var gitState = GetGitState(repoRoot, processRunner, options.ChangedOnly);
        var changedFiles = gitState.ChangedFiles;
        if (options.ChangedOnly && changedFiles is null)
        {
            report.Warnings.Add(new Diagnostic("CHANGED_ONLY_FALLBACK", null, null,
                "git was unavailable or the repository has no HEAD; falling back to full validation."));
        }

        ValidateInterimArtifacts(repoRoot, docfxPath, docfxWorkspace, workspace, api, gitState, report);
        ValidateTrackedRunActionWrappers(repoRoot, docfxWorkspace, gitState, report, processRunner);
        var resumeScope = options.ResumeProjectManifestPath is null
            ? null
            : LoadResumeProjectManifest(options.ResumeProjectManifestPath, repoRoot, report);
        var packets = BuildProjectPackets(workspace, api, gitState, metadataGroups, repoRoot, docfxWorkspace,
            resumeScope?.InitialDirtyPaths);
        var scope = ResolveScope(options, packets, metadataGroups, api, workspace, apiModelSource, repoRoot, report, resumeScope);
        var consumerApiSession = new ConsumerApiDiscoverySession(
            workspace.RepoRoot,
            workspace.LibraryProjects,
            workspace.NamespaceProjects,
            options.Framework);
        var familyReport = new Report();
        var families = DetectGenericArityFamilies(repoRoot, docfxWorkspace, api, workspace, namespacePageIndex, scope, familyReport, consumerApiSession);
        ApplySkippedFamilies(api, families);
        report.Summary.RequiredExampleTargets = api.RequiredExampleTargets.Count;
        foreach (var famDiag in familyReport.Errors)
        {
            if (!scope.ScopeRestricted ||
                (famDiag.Namespace is not null && scope.IncludesNamespace(famDiag.Namespace)) ||
                (scope.HasUidScope && famDiag.Namespace is not null &&
                 families.Any(f => string.Equals(f.NamespaceUid, famDiag.Namespace, StringComparison.Ordinal) &&
                                   (scope.SelectedUids.Contains(f.AnchorUid) ||
                                    f.CoveredUids.Any(u => scope.SelectedUids.Contains(u))))))
            {
                report.Errors.Add(famDiag);
            }
        }

        // Scope package IDs in the assessment work queue to selected projects when scope is restricted.
        if (scope.ScopeRestricted)
        {
            report.PackageIds.Clear();
            report.PackageIds.AddRange(
                packets.Where(p => p.Selected)
                    .Select(p => p.Project.PackageId ?? p.Project.AssemblyName)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(id => id, StringComparer.OrdinalIgnoreCase));
        }

        ValidateSymbolOwnership(api, workspace, scope, report);
        report.Summary.RunMode = scope.Mode;
        report.Summary.Seed = scope.Seed;
        report.Summary.ScopeState = scope.ScopeState;
        if (scope.HasUidScope)
        {
            report.Summary.SelectedUids = scope.CanonicalSelectors.ToList();
        }

        DocfxCliReport.WritePhase(options.Json, report, "project scope", phaseTimer.Elapsed,
            $"{scope.Mode} ({scope.ScopeKind}); {packets.Count(p => p.Selected)}/{packets.Count} packet(s)" +
            (scope.HasUidScope ? $"; {scope.CanonicalSelectors.Count} selector(s)" : string.Empty));

        // 6. Validate documentation file encoding corruption (mojibake).
        phaseTimer.Restart();
        var encodingFiles = scope.HasUidScope
            ? markdownFiles.Where(f => scope.IncludesMarkdownFile(f)).ToList()
            : markdownFiles;
        ValidateDocumentationEncoding(repoRoot, encodingFiles, report);
        DocfxCliReport.WritePhase(options.Json, report, "encoding validation", phaseTimer.Elapsed);

        // Append-only packet selection status on stderr keeps the single-document JSON stdout clean
        // while still giving a live view of which project packet is active (Phase 11 heartbeats).
        var selectedPackets = packets.Where(p => p.Selected).ToList();
        if (!options.QuietProgress && !options.WorkQueueRequested)
        {
            for (var pi = 0; pi < selectedPackets.Count; pi++)
            {
                var pkt = selectedPackets[pi];
                DocfxOutput.Error.WriteLine($"[ ] project {pi + 1}/{selectedPackets.Count} | {pkt.Project.AssemblyName} | scope={scope.Mode} | {pkt.Targets.Count} target(s){(pkt.SharedNamespaces.Count > 0 ? $" | shared:{string.Join(",", pkt.SharedNamespaces)}" : string.Empty)}");
            }
        }

        // 7. Validate namespace overview pages, extension tables and availability.
        phaseTimer.Restart();
        var proseFingerprints = new List<(string Namespace, string Path, string Fingerprint)>();
        var globalExtensionMethodBaseNames = new HashSet<string>(
            api.Namespaces.SelectMany(n => n.ExtensionMethods).Select(method => method.MethodName),
            StringComparer.Ordinal);
        foreach (var ns in api.Namespaces.OrderBy(n => n.Name, StringComparer.Ordinal))
        {
            if (!scope.IncludesNamespace(ns.Name))
            {
                continue;
            }

            namespacePageIndex.TryGetValue(ns.Name, out var page);
            if (page is null)
            {
                report.Errors.Add(new Diagnostic("NAMESPACE_PAGE_MISSING", null, ns.Name,
                    $"Missing namespace overview page for namespace {ns.Name}. Expected a file named {ns.Name}.md under {Rel(repoRoot, docfxWorkspace)}."));
                continue;
            }

            if (!scope.HasUidScope && options.ChangedOnly && changedFiles is not null && !ShouldValidateNamespacePage(page, changedFiles))
            {
                continue;
            }

            ValidateNamespacePage(repoRoot, page, workspace.ReadMarkdown(page), ns, report, proseFingerprints, globalExtensionMethodBaseNames);
            report.Summary.NamespacePagesValidated++;
        }

        ValidateNamespaceProseRepetition(proseFingerprints, report);

        DocfxCliReport.WritePhase(options.Json, report, "namespace validation", phaseTimer.Elapsed);

        // 7b. Detect xref member/method links that render as broken links outside a DocFX build.
        //     Cross-reference validation runs across the shared documentation surface so links remain intact.
        phaseTimer.Restart();
        ValidateXrefMemberLinks(repoRoot, markdownFiles, workspace.ReadMarkdown,
            ReadDocfxSiteBaseUrl(docfxPath), api, apiModelSource, report);
        var includeCheckFiles = scope.HasUidScope
            ? markdownFiles.Where(f => scope.IncludesMarkdownFile(f)).ToList()
            : markdownFiles;
        ValidateApiIncludePlacement(repoRoot, docfxWorkspace, includeCheckFiles, workspace.ReadMarkdown, report);
        DocfxCliReport.WritePhase(options.Json, report, "xref link validation", phaseTimer.Elapsed);

        // 8. Verify mandatory examples exist before compiling the examples that were found.
        phaseTimer.Restart();
        ValidateRequiredExamples(repoRoot, docfxWorkspace, allOverwriteSections, api, options, changedFiles, scope, workspace.NamespaceProjects, consumerApiSession, report);
        DocfxCliReport.WritePhase(options.Json, report, "required example validation", phaseTimer.Elapsed);

        // 8b. Expose compact consumer API candidate inventory for in-scope type targets without expanding scope.
        //     A work packet discovers candidates only for the examples it hands out.
        var eagerCandidateInventory = !options.WorkQueueRequested &&
                                      (scope.HasUidScope || scope.ScopeRestricted || options.RequiresBehavioralReview ||
                                       !string.IsNullOrWhiteSpace(options.AssessmentQueuePath));
        phaseTimer.Restart();
        var discoveredTargetReports = new List<TargetConsumerApiReport>();
        if (eagerCandidateInventory)
        {
            var targetsToInspect = new List<ApiTargetInfo>();
            var seenTargetUids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var target in api.RequiredExampleTargets.Where(t => t.Kind == ApiTargetKind.Type))
            {
                if (!scope.IncludesTarget(target))
                {
                    continue;
                }

                if (!scope.HasUidScope && options.ChangedOnly && changedFiles is not null &&
                    !ShouldValidateRequiredExampleTarget(target, changedFiles))
                {
                    continue;
                }

                if (seenTargetUids.Add(target.Uid))
                {
                    targetsToInspect.Add(target);
                }
            }

            // When --uid explicitly selects a documented type UID that is absent from partial/stale
            // docfx-yaml metadata, still resolve it directly from authoritative C# source.
            if (scope.HasUidScope)
            {
                foreach (var selectedUid in scope.SelectedUids.Concat(scope.SelectedExampleOwnerUids))
                {
                    if (scope.SelectedNamespaceUids.Contains(selectedUid) || !seenTargetUids.Add(selectedUid))
                    {
                        continue;
                    }

                    var resolvedNs = LongestNamespacePrefix(selectedUid, workspace) ?? NamespaceFromUid(selectedUid);
                    if (!string.IsNullOrWhiteSpace(resolvedNs))
                    {
                        targetsToInspect.Add(new ApiTargetInfo(selectedUid, resolvedNs, ApiTargetKind.Type, SimpleNameFromUid(selectedUid)));
                    }
                }
            }

            foreach (var target in targetsToInspect)
            {
                var discovery = consumerApiSession.DiscoverForTarget(target);
                if (discovery.Candidates.Count > 0)
                {
                    discoveredTargetReports.Add(new TargetConsumerApiReport
                    {
                        Uid = discovery.Uid,
                        DisplayName = discovery.DisplayName,
                        OwningPackage = discovery.OwningPackage,
                        Candidates = discovery.Candidates.Select(c => c.ToReport()).ToList()
                    });
                }
            }
        }

        if (discoveredTargetReports.Count > 0)
        {
            report.ConsumerApiCandidates = discoveredTargetReports
                .OrderBy(r => r.Uid, StringComparer.Ordinal)
                .ToList();
        }
        if (consumerApiSession.TargetsAnalyzed > 0 || eagerCandidateInventory)
        {
            DocfxCliReport.WritePhase(options.Json, report, "consumer api discovery", phaseTimer.Elapsed,
                $"{consumerApiSession.TargetsAnalyzed} target(s), {consumerApiSession.ProjectsInspected.Count} project(s), {consumerApiSession.FilesParsed.Count} file(s) parsed, {discoveredTargetReports.Sum(r => r.Candidates.Count)} candidate(s)");
        }

        // Explicit source bindings are checked without MSBuild on the fast path. They are not waivers.
        var selectedOverwritePathSet = new HashSet<string>(
            packets.Where(p => p.Selected).SelectMany(p => p.OverwritePaths).Select(NormalizeDocfxPath),
            StringComparer.OrdinalIgnoreCase);
        foreach (var fenceInfo in EnumerateWorkspaceFences(workspace))
        {
            if (!scope.HasUidScope && options.ChangedOnly && changedFiles is not null &&
                !ShouldValidateSamplePage(workspace, fenceInfo.Sample.File, changedFiles))
            {
                continue;
            }

            if (!IsFenceInScope(fenceInfo, workspace, scope, selectedOverwritePathSet))
            {
                continue;
            }

            var error = ResolveSampleContext(fenceInfo.Sample, repoRoot, out _);
            if (error is not null)
            {
                report.Errors.Add(new Diagnostic("SAMPLE_CONTEXT_INVALID", Rel(repoRoot, fenceInfo.Sample.File), null,
                    $"C# fence #{fenceInfo.Sample.FenceIndex} (line {fenceInfo.Sample.StartLine}): {error}"));
            }
        }

        // 9. Extract and compile C# documentation samples (opt-in: the only path that compiles).
        if (options.ValidateSamples)
        {
            ValidateSamples(workspace, options, changedFiles, scope, selectedOverwritePathSet, hasStrongNameKey,
                execution.SampleParallelism, consumerApiSession, processRunner, report);
        }
        else
        {
            DocfxCliReport.WriteSkippedPhase(options.Json, report, "sample validation", "pass --validate-samples to compile");
        }

        // Optional DocFX build verification happens in a temp copy so generated output never lands in the working tree.
        if (options.VerifyDocfxBuild)
        {
            var result = concurrentDocfxTask is null
                ? VerifyDocfxBuild(repoRoot, docfxPath, hasStrongNameKey, processRunner, CancellationToken.None)
                : concurrentDocfxTask.GetAwaiter().GetResult();
            MergeDocfxVerification(result, docfxPath, report);
            DocfxCliReport.WritePhase(options.Json, report, "docfx build verification", result.Elapsed,
                concurrentDocfxTask is null ? "sequential" : "concurrent lane");
            concurrentDocfxCancellation?.Dispose();
        }

        // Optional GitHub example search to embed real usage snippets in the assessment work queue.
        if (options.SearchExamples && report.PackageIds.Count > 0)
        {
            phaseTimer.Restart();
            SearchGitHubForExamples(report.PackageIds, processRunner, report);
            DocfxCliReport.WritePhase(options.Json, report, "github example search", phaseTimer.Elapsed);
        }

        // 10. Optional generated-metadata cleanup. Opt-in only, and only after the API model has
        //     been built so we never delete YAML the fast path may have relied on.
        if (options.CleanGeneratedMetadata)
        {
            phaseTimer.Restart();
            CleanupGeneratedMetadata(repoRoot, docfxPath, docfxWorkspace, options, report);
            DocfxCliReport.WritePhase(options.Json, report, "generated metadata cleanup", phaseTimer.Elapsed);
        }

        // 11. Produce report and return a deterministic exit code.
        if (options.ResumeProjectManifestPath is not null)
        {
            ValidateChangedPageReview(options.ReviewReportPath, repoRoot, packets, gitState, scope, report);
        }

        if (options.RequiresBehavioralReview)
        {
            phaseTimer.Restart();
            workProgress?.Report("building the example inventory");
            var inventoryInputs = CreateBehavioralInventoryInputs(
                workspace, docfxWorkspace, repoRoot, scope, packets, gitState,
                options.ChangedOnly ? changedFiles : null, api, consumerApiSession, options.WorkQueueRequested);
            var behavioralInventory = DocfxBehavioralInventory.Build(inventoryInputs);
            DocfxRunActionDeliverables.Validate(repoRoot, docfxPath, docfxWorkspace, workspace,
                scope, options.CsrunRequested, behavioralInventory, report);
            var ledgerScope = ToBehavioralLedgerScope(scope);
            ResolveAutoLedgerPaths(options, repoRoot, docfxPath, ledgerScope, processRunner);
            var hasScopeSelectorErrors = report.Errors.Any(e => e.Code is "UID_SELECTOR_NOT_FOUND" or "UID_SELECTOR_AMBIGUOUS" or
                "PROJECT_HINT_NOT_FOUND" or "PROJECT_HINT_AMBIGUOUS" or "PROJECT_MANIFEST_INVALID");
            if (options.WorkQueueRequested && !hasScopeSelectorErrors)
            {
                var typeTargets = DocfxBehavioralInventory.BuildTypeTargets(inventoryInputs);
                var workContext = new WorkPacketContext
                {
                    Options = options,
                    RepoRoot = repoRoot,
                    DocfxPath = docfxPath,
                    Scope = ledgerScope,
                    Inventory = behavioralInventory,
                    EvaluateCandidates = item => DocfxBehavioralInventory.EvaluateConsumerApiCandidates(item, consumerApiSession, typeTargets),
                    Diagnostics = report.Errors,
                    LedgerJsonOptions = JsonOptions,
                    ReportProgress = workProgress!.Report
                };
                var result = options.ConsumerApisExampleId is { } exampleId
                    ? DocfxWorkPackets.DescribeConsumerApis(workContext, exampleId)
                    : DocfxWorkPackets.Advance(workContext, options.BehavioralLedgerPath!);
                DocfxOutput.Out.WriteLine(DocfxWorkPackets.Serialize(result.Response));
                if (result.ExitCode == (int)ExitCode.Success)
                {
                    workProgress.Complete(result.Summary);
                }
                else
                {
                    workProgress.Fail(result.Summary, result.ExitCode);
                }

                return result.ExitCode;
            }

            if (!string.IsNullOrWhiteSpace(options.InitBehavioralLedgerPath) && !hasScopeSelectorErrors)
            {
                DocfxBehavioralLedger.Initialize(
                    options.InitBehavioralLedgerPath, options, repoRoot, docfxPath, ledgerScope, behavioralInventory, report, JsonOptions);
            }

            var ledgerPath = options.BehavioralLedgerPath ?? options.InitBehavioralLedgerPath;
            if (!hasScopeSelectorErrors)
            {
                DocfxBehavioralLedger.Reconcile(
                    ledgerPath, options, repoRoot, docfxPath, ledgerScope, behavioralInventory, report);
            }
            else
            {
                report.Summary.Operation = options.Operation;
                report.Summary.BehaviorReviewRequired = true;
                report.Summary.ExamplesInScope = behavioralInventory.Count;
            }
            DocfxCliReport.WritePhase(options.Json, report, "behavioral review accounting", phaseTimer.Elapsed,
                $"{behavioralInventory.Count} example(s) in scope");
        }
        else
        {
            report.Summary.Operation = options.Operation;
            report.Summary.BehaviorReviewRequired = false;
            DocfxRunActionDeliverables.Validate(repoRoot, docfxPath, docfxWorkspace, workspace,
                scope, csrunRequested: false, inventory: [], report);
        }

        report.Scope = BuildScopeReport(scope, options, packets, metadataGroups, gitState, families, repoRoot, report);
        if (options.ProjectManifestPath is not null)
        {
            try
            {
                WriteProjectManifest(options.ProjectManifestPath, repoRoot, docfxPath, report.Scope,
                    report.Summary.ApiModelSource ?? "unknown", report, JsonOptions);
            }
            catch (Exception ex)
            {
                report.Warnings.Add(new Diagnostic("PROJECT_MANIFEST_WRITE_FAILED", options.ProjectManifestPath, null,
                    $"Unable to write the project manifest: {ex.Message}"));
            }
        }

        bool hasSampleError = report.Errors.Any(e => e.Code is "SAMPLE_COMPILE_FAILED" or "SAMPLE_STRUCTURE_INVALID" or "SAMPLE_CONTEXT_INVALID");
        bool hasOtherError = report.Errors.Any(e => e.Code is not "SAMPLE_COMPILE_FAILED" and not "SAMPLE_STRUCTURE_INVALID" and not "SAMPLE_CONTEXT_INVALID");

        report.Status = report.Errors.Count == 0 ? "passed" : "failed";
        report.Summary.Errors = report.Errors.Count;
        report.Summary.Warnings = report.Warnings.Count;

        if (hasOtherError)
        {
            return Emit(options, report, processRunner, ExitCode.ValidationFailed, "Validation failed.");
        }

        if (hasSampleError)
        {
            return Emit(options, report, processRunner, ExitCode.SampleCompilationFailed, "Sample compilation failed.");
        }

        return Emit(options, report, processRunner, ExitCode.Success, "Validation passed.");
        }
        catch
        {
            CancelConcurrentDocfxVerification(concurrentDocfxTask, concurrentDocfxCancellation);
            throw;
        }
    }

    // ----------------------------------------------------------------------
    // DocFX discovery
    // ----------------------------------------------------------------------

    private static void CleanupGeneratedMetadata(string repoRoot, string docfxPath, string docfxWorkspace, Options options, Report report)
    {
        if (!options.CleanGeneratedMetadata)
        {
            return;
        }

        foreach (var metadataPath in ResolveMetadataDestinations(docfxPath, docfxWorkspace, report)
                     .Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!Directory.Exists(metadataPath))
            {
                continue;
            }

            if (!IsInsideDirectory(metadataPath, repoRoot) ||
                string.Equals(Path.GetFullPath(metadataPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                    Path.GetFullPath(repoRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                    StringComparison.OrdinalIgnoreCase))
            {
                report.Warnings.Add(new Diagnostic("GENERATED_METADATA_CLEANUP_SKIPPED", metadataPath, null,
                    "Generated metadata cleanup was skipped because the resolved metadata destination is outside the repository root or is the repository root."));
                continue;
            }

            foreach (var file in EnumerateGeneratedMetadataFiles(metadataPath))
            {
                try
                {
                    File.Delete(file);
                    report.Summary.GeneratedMetadataFilesRemoved++;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    report.Warnings.Add(new Diagnostic("GENERATED_METADATA_CLEANUP_FAILED", file, null,
                        $"Unable to remove generated DocFX metadata file: {ex.Message}"));
                }
            }
        }

        foreach (var buildOutputPath in ResolveBuildOutputDestinations(docfxPath, docfxWorkspace, report)
                     .Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!Directory.Exists(buildOutputPath))
            {
                continue;
            }

            if (!IsSafeGeneratedOutputDirectory(buildOutputPath, repoRoot))
            {
                report.Warnings.Add(new Diagnostic("GENERATED_OUTPUT_CLEANUP_SKIPPED", buildOutputPath, null,
                    "Generated output cleanup was skipped because the resolved DocFX build destination is outside the repository root or is the repository root."));
                continue;
            }

            if (ContainsAuthoredOrSourceFiles(buildOutputPath))
            {
                report.Warnings.Add(new Diagnostic("GENERATED_OUTPUT_CLEANUP_SKIPPED", buildOutputPath, null,
                    "Generated output cleanup was skipped because the resolved DocFX build destination contains Markdown, source, project, solution, or DocFX configuration files. These may be authored documentation or repository source files."));
                continue;
            }

            try
            {
                Directory.Delete(buildOutputPath, recursive: true);
                report.Summary.GeneratedOutputDirectoriesRemoved++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                report.Warnings.Add(new Diagnostic("GENERATED_OUTPUT_CLEANUP_FAILED", buildOutputPath, null,
                    $"Unable to remove generated DocFX build output directory: {ex.Message}"));
            }
        }
    }

    private static DocfxVerificationResult VerifyDocfxBuild(
        string repoRoot, string docfxPath, bool hasStrongNameKey, DocfxProcessRunner processRunner,
        CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        var docfxExecutable = ResolveDocfxExecutable();
        if (docfxExecutable is null)
        {
            return new DocfxVerificationResult(false,
                "Unable to find the DocFX CLI on PATH. Install the docfx .NET tool or make docfx.exe available on PATH.",
                stopwatch.Elapsed);
        }

        var tempRoot = Path.Combine(Path.GetTempPath(), "docfx-digest-build-" + Guid.NewGuid().ToString("N"));
        try
        {
            CopyDirectory(repoRoot, tempRoot, cancellationToken);
            var relativeDocfxPath = Path.GetRelativePath(repoRoot, docfxPath);
            var tempDocfxPath = Path.Combine(tempRoot, relativeDocfxPath);
            var tempDocfxDir = Path.GetDirectoryName(tempDocfxPath) ?? tempRoot;
            var buildRunActionsScript = Path.Combine(tempDocfxDir, "BuildRunActions.ps1");
            var runActionsManifest = Path.Combine(tempDocfxDir, "run-actions.manifest.json");
            if (File.Exists(buildRunActionsScript) && File.Exists(runActionsManifest))
            {
                var materialize = processRunner.Run("pwsh", $"-NoProfile -NonInteractive -File \"{buildRunActionsScript}\"",
                    tempDocfxDir, null, ProcessPermission.DocfxBuild, cancellationToken,
                    new ProcessProgress("Materialize run-actions", "isolated temp workspace"));
                if (materialize.ExitCode != 0)
                {
                    return new DocfxVerificationResult(false,
                        $"BuildRunActions.ps1 failed in a temp workspace (exit {materialize.ExitCode}).\n{TrimDiagnostic(materialize.StdOut + materialize.StdErr)}",
                        stopwatch.Elapsed, materialize.ExitCode == -2);
                }
            }
            var environment = hasStrongNameKey
                ? null
                : new Dictionary<string, string> { ["SkipSignAssembly"] = "true" };
            var result = processRunner.Run(docfxExecutable, $"\"{tempDocfxPath}\"", tempRoot, environment,
                ProcessPermission.DocfxBuild, cancellationToken,
                new ProcessProgress("DocFX build", "isolated temp workspace"));
            if (result.ExitCode != 0)
            {
                return new DocfxVerificationResult(false,
                    $"DocFX build failed in a temp workspace (exit {result.ExitCode}).\n{TrimDiagnostic(result.StdOut + result.StdErr)}",
                    stopwatch.Elapsed, result.ExitCode == -2);
            }

            return new DocfxVerificationResult(true, null, stopwatch.Elapsed);
        }
        catch (OperationCanceledException)
        {
            return new DocfxVerificationResult(false, "DocFX build verification was cancelled.", stopwatch.Elapsed, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new DocfxVerificationResult(false,
                $"Unable to verify DocFX build in a temp workspace: {ex.Message}", stopwatch.Elapsed);
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }
    }

    private static void MergeDocfxVerification(DocfxVerificationResult result, string docfxPath, Report report)
    {
        if (result.Success)
        {
            report.Summary.DocfxBuildsVerified++;
            return;
        }

        if (!result.Cancelled)
        {
            report.Errors.Add(new Diagnostic("DOCFX_BUILD_FAILED", docfxPath, null,
                result.Error ?? "DocFX build verification failed."));
        }
    }

    private static void CancelConcurrentDocfxVerification(
        Task<DocfxVerificationResult>? task, CancellationTokenSource? cancellation)
    {
        if (task is null || cancellation is null)
        {
            return;
        }

        try
        {
            cancellation.Cancel();
        }
        catch (ObjectDisposedException)
        {
            return;
        }
        try
        {
            task.GetAwaiter().GetResult();
        }
        catch (OperationCanceledException)
        {
            // Expected when the primary validation lane fails before final verification can complete.
        }
        finally
        {
            cancellation.Dispose();
        }
    }

    private static string? ResolveDocfxExecutable()
    {
        var currentProcess = Environment.ProcessPath;
        var path = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        var extensions = OperatingSystem.IsWindows()
            ? (Environment.GetEnvironmentVariable("PATHEXT") ?? ".COM;.EXE;.BAT;.CMD")
                .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            : [string.Empty];

        foreach (var directory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            foreach (var extension in extensions)
            {
                var candidate = Path.Combine(directory, OperatingSystem.IsWindows() ? "docfx" + extension.ToLowerInvariant() : "docfx");
                if (!File.Exists(candidate))
                {
                    continue;
                }

                var full = Path.GetFullPath(candidate);
                if (currentProcess is not null && string.Equals(full, currentProcess, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                return full;
            }
        }

        return null;
    }

    private static bool AgentsBlockPresent(string agentsPath)
    {
        if (!File.Exists(agentsPath))
        {
            return false;
        }

        var text = File.ReadAllText(agentsPath);
        return text.Contains(StartMarker, StringComparison.Ordinal) && text.Contains(EndMarker, StringComparison.Ordinal);
    }

    // ----------------------------------------------------------------------
    // File encoding validation
    // ----------------------------------------------------------------------

    private static void ValidateDocumentationEncoding(string repoRoot, List<string> markdownFiles, Report report)
    {
        foreach (var file in markdownFiles)
        {
            byte[] bytes;
            try
            {
                bytes = File.ReadAllBytes(file);
            }
            catch
            {
                continue;
            }

            if (bytes.Length == 0)
            {
                continue;
            }

            var rel = Rel(repoRoot, file);

            // Check for double-encoded UTF-8 sequences (mojibake).
            // The most reliable indicator for Codebelt documentation files is C3 A2 C2 AC:
            // the UTF-8 re-encoding of 'â' (U+00E2) followed by '¬' (U+00AC), which is what
            // U+2B07 ⬇ (UTF-8: E2 AC 87) looks like after a Windows-1252 round-trip.
            if (HasMojibakePattern(bytes))
            {
                report.Errors.Add(new Diagnostic("ENCODING_CORRUPTION", rel, null,
                    $"File contains double-encoded UTF-8 sequences (mojibake). Multi-byte characters such as ⬇️ " +
                    $"were likely written through a PowerShell Get-Content/Set-Content round-trip, which re-encodes " +
                    $"UTF-8 bytes through Windows-1252. Restore: `git checkout HEAD -- {rel}` if the committed " +
                    $"version was correct. To add or rewrite content safely, use the edit tool or byte-level operations: " +
                    $"[System.IO.File]::WriteAllBytes($path, ...). Never use Get-Content + [System.Text.Encoding]::UTF8.GetBytes()."));
            }

        }
    }

    private static bool HasMojibakePattern(byte[] bytes)
    {
        // C3 A2 C2 AC is the UTF-8 encoding of â (U+00E2) followed by ¬ (U+00AC).
        // This sequence is the mojibake fingerprint of U+2B07 (⬇, UTF-8: E2 AC 87) after a
        // Windows-1252 round-trip: E2→â→C3A2, AC→¬→C2AC. Highly specific to the Extension
        // Members table arrow emoji and unlikely to appear legitimately in .NET API documentation.
        for (int i = 0; i + 3 < bytes.Length; i++)
        {
            if (bytes[i] == 0xC3 && bytes[i + 1] == 0xA2 && bytes[i + 2] == 0xC2 && bytes[i + 3] == 0xAC)
            {
                return true;
            }
        }

        return false;
    }

    // ----------------------------------------------------------------------
    // Required example validation
    // ----------------------------------------------------------------------

    private static void ValidateRequiredExamples(string repoRoot, string docfxWorkspace, IReadOnlyList<OverwriteSection> sections, ApiModel api,
        Options options, HashSet<string>? changedFiles, ScopePlan scope, Dictionary<string, List<ProjectInfo>> namespaceOwners,
        ConsumerApiDiscoverySession? consumerApiSession, Report report)
    {
        foreach (var duplicate in sections
                     .Where(section => section.MappedToExample)
                     .Where(section => !scope.ScopeRestricted || scope.IncludesUid(section.Uid))
                     .Where(section => scope.HasUidScope || !options.ChangedOnly || changedFiles is null ||
                                       changedFiles.Contains(Path.GetFullPath(section.File)) ||
                                       changedFiles.Any(IsChangedDocfxConfig))
                     .GroupBy(section => section.Uid, StringComparer.Ordinal)
                     .Where(group => group.Count() > 1))
        {
            var paths = duplicate.Select(section => Rel(repoRoot, section.File))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                .ToList();
            report.Errors.Add(new Diagnostic("EXAMPLE_UID_DUPLICATE", string.Join(", ", paths), NamespaceFromUid(duplicate.Key),
                $"UID `{duplicate.Key}` is mapped to {duplicate.Count()} example sections. Keep one coherent, scenario-led example for a UID; merge or remove the duplicate `example: *content` sections."));
        }

        foreach (var section in sections
                     .Where(section => section.MappedToExample)
                     .Where(section => scope.HasUidScope || !options.ChangedOnly || changedFiles is null ||
                                       changedFiles.Contains(Path.GetFullPath(section.File)) ||
                                       changedFiles.Any(IsChangedDocfxConfig)))
        {
            var sectionNs = NamespaceFromUid(section.Uid);
            var declaringNs = NamespaceFromUid(DeclaringTypeUidFromMethodUid(section.Uid));
            if (scope.ScopeRestricted &&
                !(scope.HasUidScope
                    ? scope.IncludesUid(section.Uid)
                    : scope.IncludesNamespace(sectionNs) || scope.IncludesNamespace(declaringNs)))
            {
                continue;
            }

            if (TryFindRedundantExampleHeading(section.Body, out var lineOffset, out var headingLine))
            {
                report.Errors.Add(new Diagnostic(
                    "EXAMPLE_REDUNDANT_HEADING",
                    Rel(repoRoot, section.File),
                    sectionNs,
                    $"Line {section.BodyStartLine + lineOffset} in UID `{section.Uid}` includes a redundant `{headingLine}` heading inside an `example:`-mapped overwrite section (`example: *content`, `example: [*content]`, or `example:\\n- *content`). " +
                    "DocFX renders the `Examples` section heading automatically from the front matter, so adding a manual `Example`/`Examples` heading produces duplicate headings on the rendered page. Remove the heading and keep the complementary explanatory prose directly before the C# fence.",
                    uid: section.Uid));
            }
        }

        var exampleFingerprints = new List<(string SectionUid, string Path, string Fingerprint)>();

        foreach (var target in api.RequiredExampleTargets)
        {
            if (!scope.IncludesTarget(target))
            {
                continue;
            }

            if (!scope.HasUidScope && options.ChangedOnly && changedFiles is not null &&
                !ShouldValidateRequiredExampleTarget(target, changedFiles))
            {
                continue;
            }

            var candidates = sections.Where(s => IsExampleCandidate(s, target)).ToList();
            var relatedExtensionMethods = target.Kind == ApiTargetKind.Type
                ? api.RequiredExampleTargets
                    .Where(candidate => candidate.Kind == ApiTargetKind.ExtensionMethod &&
                                        string.Equals(candidate.DeclaringTypeUid, target.Uid, StringComparison.Ordinal))
                    .Select(candidate => candidate.DisplayName)
                    .Distinct(StringComparer.Ordinal)
                    .ToList()
                : new List<string>();
            var indirectMatcher = CreateIndirectConsumerApiMatcher(consumerApiSession);
            var qualityResults = candidates
                .Select(section => ValidateExampleQuality(section, target, relatedExtensionMethods, indirectMatcher))
                .ToList();
            var validIndex = qualityResults.FindIndex(result => result.Valid);
            if (validIndex >= 0)
            {
                report.Summary.RequiredExamples++;
                var validSection = candidates[validIndex];
                var fingerprint = NormalizeExampleStructure(validSection.MappedToExample
                    ? validSection.Body
                    : ExtractExampleSection(validSection.Body));
                if (fingerprint.Length >= 40)
                {
                    var path = Rel(repoRoot, validSection.File);
                    if (!exampleFingerprints.Any(entry =>
                            string.Equals(entry.SectionUid, validSection.Uid, StringComparison.Ordinal) &&
                            string.Equals(entry.Path, path, StringComparison.OrdinalIgnoreCase) &&
                            string.Equals(entry.Fingerprint, fingerprint, StringComparison.Ordinal)))
                    {
                        exampleFingerprints.Add((validSection.Uid, path, fingerprint));
                    }
                }

                continue;
            }

            var expectedUid = target.Kind == ApiTargetKind.Type
                ? target.Uid
                : target.DeclaringTypeUid ?? target.Uid;
            string? expectedPath;
            if (target.Kind == ApiTargetKind.Type)
            {
                expectedPath = Rel(repoRoot, Path.Combine(docfxWorkspace, "api", "types", $"{target.Uid}.md"));
            }
            else if (target.DeclaringTypeUid is not null)
            {
                expectedPath = Rel(repoRoot, Path.Combine(docfxWorkspace, "api", "types", $"{target.DeclaringTypeUid}.md"));
            }
            else
            {
                expectedPath = null;
            }
            var expectedPathText = expectedPath is null ? "a readable overwrite file under `api/types/`" : $"`{expectedPath}`";

            if (qualityResults.Count > 0)
            {
                var qualityFailure = qualityResults
                    .Where(result => !result.Valid && result.Code is not null)
                    .OrderBy(result => result.Priority)
                    .FirstOrDefault();
                if (qualityFailure is not null)
                {
                    report.Errors.Add(new Diagnostic(qualityFailure.Code!, expectedPath, target.Namespace,
                        qualityFailure.Message ?? "The example does not demonstrate the documented API."));
                    continue;
                }
            }

            var receiverHint = namespaceOwners.TryGetValue(target.Namespace, out var owns) && owns.Count(o => !o.IsTest) > 1
                ? " — prefer receiver extension syntax because the container name is shared across assemblies"
                : string.Empty;
            var message = target.Kind == ApiTargetKind.Type
                ? $"Public non-abstraction type `{target.DisplayName}` requires a type-page DocFX overwrite example. Add an Examples section with a C# code fence to uid `{target.Uid}` in `{expectedPath}` or another overwrite file under `api/types/` that targets this exact type UID. Namespace overview examples do not satisfy this diagnostic. Keep `api/types/**/*.md` under `build.overwrite`, exclude `api/types/**` from `build.content`, and do not use `api/**/*.md` under either section."
                : $"Public extension method `{target.DisplayName}` (declaring type `{target.DeclaringTypeUid ?? "(unknown)"}`, owner {DescribeOwner(target.Namespace, namespaceOwners)}) requires a DocFX overwrite example. Add an Examples section with a C# code fence to the declaring extension class uid `{expectedUid}` in {expectedPathText} or another readable overwrite file under `api/types/` that targets that class UID. The example must explicitly call `{target.DisplayName}`{receiverHint}. Candidate overwrite sections inspected: {DescribeExtensionCandidates(candidates, qualityResults, repoRoot)}. Do not create URL-encoded or hash-like method UID filenames; use a method UID section only when the exact generated UID is verified and can live in a readable overwrite file.";

            report.Errors.Add(new Diagnostic("EXAMPLE_MISSING", expectedPath, target.Namespace, message));
        }

        // Cross-file template repetition: examples that normalize to the same structural skeleton
        // across several unrelated targets are mechanical fills, not authored scenarios. A
        // conservative threshold (three or more distinct UIDs) avoids rejecting a coherent family
        // or conventional one-line setup that legitimately recurs.
        foreach (var group in exampleFingerprints
                     .GroupBy(entry => entry.Fingerprint, StringComparer.Ordinal)
                     .Where(group => group
                         .Select(entry => (entry.SectionUid, entry.Path))
                         .Distinct()
                         .Count() >= 3))
        {
            var paths = group.Select(entry => entry.Path)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                .ToList();
            var uids = group.Select(entry => entry.SectionUid)
                .Distinct(StringComparer.Ordinal)
                .OrderBy(uid => uid, StringComparer.Ordinal)
                .ToList();
            report.Errors.Add(new Diagnostic("EXAMPLE_TEMPLATE_REPETITION", string.Join(", ", paths), NamespaceFromUid(uids[0]),
                $"{uids.Count} unrelated examples ({string.Join(", ", uids)}) share one normalized code template and differ only by identifiers or literals. Author distinct scenarios that reflect each type's real behavior instead of reusing a single skeleton."));
        }
    }

    private static string DescribeOwner(string ns, Dictionary<string, List<ProjectInfo>> namespaceOwners)
    {
        if (!namespaceOwners.TryGetValue(ns, out var owners) || owners.Count == 0)
        {
            return "(unresolved)";
        }

        return string.Join(", ", owners.Where(o => !o.IsTest).Select(o => o.AssemblyName)
            .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(n => n, StringComparer.OrdinalIgnoreCase));
    }

    private static bool ShouldValidateNamespacePage(string page, HashSet<string> changedFiles)
    {
        return changedFiles.Contains(Path.GetFullPath(page)) || changedFiles.Any(IsChangedDocfxConfig);
    }

    private static bool ShouldValidateRequiredExampleTarget(ApiTargetInfo target, HashSet<string> changedFiles)
    {
        foreach (var changedFile in changedFiles)
        {
            if (IsChangedExampleCandidateFile(changedFile, target) || ChangedSourceTouchesTarget(changedFile, target))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsChangedExampleCandidateFile(string path, ApiTargetInfo target)
    {
        if (IsChangedDocfxConfig(path))
        {
            return true;
        }

        if (!string.Equals(Path.GetExtension(path), ".md", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var stem = Path.GetFileNameWithoutExtension(path);
        if (string.Equals(stem, target.Namespace, StringComparison.Ordinal) ||
            string.Equals(stem, target.Uid, StringComparison.Ordinal))
        {
            return true;
        }

        return target.Kind == ApiTargetKind.ExtensionMethod &&
               string.Equals(stem, target.DeclaringTypeUid, StringComparison.Ordinal);
    }

    private static bool ChangedSourceTouchesTarget(string path, ApiTargetInfo target)
    {
        if (!string.Equals(Path.GetExtension(path), ".cs", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string sourceText;
        try
        {
            sourceText = File.ReadAllText(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }

        if (!Regex.IsMatch(sourceText, $@"(?m)^\s*namespace\s+{Regex.Escape(target.Namespace)}(?:\s*;|\s*\{{)", RegexOptions.None, TimeSpan.FromSeconds(5)))
        {
            return false;
        }

        if (target.Kind == ApiTargetKind.Type)
        {
            return Regex.IsMatch(sourceText,
                $@"(?m)\b(?:class|struct|interface|enum|delegate|record(?:\s+class|\s+struct)?)\s+{Regex.Escape(target.DisplayName)}\b",
                RegexOptions.None,
                TimeSpan.FromSeconds(5));
        }

        var methodName = MethodBaseName(target.DisplayName);
        return Regex.IsMatch(sourceText, $@"(?s)\b{Regex.Escape(methodName)}(?:\s*<[^>\r\n]+>)?\s*\([^)]*\bthis\b", RegexOptions.None, TimeSpan.FromSeconds(5)) ||
               Regex.IsMatch(sourceText,
                   $@"(?s)\bextension\s*\([^)]*\)\s*\{{.*?\b{Regex.Escape(methodName)}(?:\s*<[^>\r\n]+>)?\s*\(",
                   RegexOptions.None,
                   TimeSpan.FromSeconds(5));
    }

    // ----------------------------------------------------------------------
    // Project-scoped discovery: git state, packets, scope selection, families,
    // symbol ownership, manifest, and the safe overwrite writer.
    // ----------------------------------------------------------------------

    internal static GitState GetGitState(string repoRoot, DocfxProcessRunner processRunner, bool includeChangedFiles = false)
    {
        // Git emits the directory before it verifies HEAD. An unborn branch still has an index
        // and untracked files. Outside a repository Git emits no directory and there is nothing to list.
        var head = processRunner.Run("git", "rev-parse --git-dir --verify HEAD", repoRoot, permission: ProcessPermission.Git);
        var state = new GitState { RepositoryFound = !string.IsNullOrWhiteSpace(head.StdOut), Available = head.ExitCode == 0 };
        if (!state.RepositoryFound)
        {
            return state;
        }

        string Abs(string rel) => Path.GetFullPath(Path.Combine(repoRoot, rel.Trim()));

        bool AddLines(string args, HashSet<string> target)
        {
            var r = processRunner.Run("git", args, repoRoot, permission: ProcessPermission.Git);
            if (r.ExitCode != 0)
            {
                return false;
            }

            foreach (var line in r.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                target.Add(Abs(line));
            }

            return true;
        }

        // One --name-status listing per side replaces a --diff-filter call per status: git applies
        // the filter after rename/copy detection, so partitioning the letters yields the same sets.
        void AddStatuses(string args, HashSet<string> changed, bool collectRenames)
        {
            var r = processRunner.Run("git", args, repoRoot, permission: ProcessPermission.Git);
            if (r.ExitCode != 0)
            {
                return;
            }

            foreach (var line in r.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var parts = line.Split('\t', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (parts.Length < 2)
                {
                    continue;
                }

                switch (parts[0][0])
                {
                    case 'A' or 'M':
                        changed.Add(Abs(parts[1]));
                        break;
                    case 'C' when parts.Length > 2:
                        changed.Add(Abs(parts[2]));
                        break;
                    case 'D':
                        state.Deleted.Add(Abs(parts[1]));
                        break;
                    case 'R' when collectRenames:
                        for (var k = 1; k < parts.Length; k++)
                        {
                            state.Renamed.Add(Abs(parts[k]));
                        }

                        break;
                }
            }
        }

        if (state.Available)
        {
            AddLines("diff --name-only --diff-filter=A HEAD", state.Added);
            AddStatuses("diff --cached --name-status", state.Staged, collectRenames: true);
            AddStatuses("diff --name-status", state.Unstaged, collectRenames: false);
        }

        // Untracked files are visible even when there is no HEAD yet.
        AddLines("ls-files --others --exclude-standard", state.Untracked);
        if (includeChangedFiles && state.Available)
        {
            // Keep both sides of a rename. A binding can still name the old input path.
            var changed = new HashSet<string>(state.Untracked, StringComparer.OrdinalIgnoreCase);
            if (AddLines("diff --name-only --no-renames --diff-filter=ACDMRTUXB HEAD", changed))
            {
                state.ChangedFiles = changed;
            }
        }

        return state;
    }

    private static void ValidateInterimArtifacts(string repoRoot, string docfxPath, string docfxWorkspace,
        ValidationWorkspace ws, ApiModel api, GitState gitState, Report report)
    {
        var buildOutputDirectories = ResolveBuildOutputDestinations(docfxPath, docfxWorkspace, new Report())
            .Where(directory => IsPathUnderDirectory(directory, repoRoot) && !IsPathUnderDirectory(docfxWorkspace, directory) && !PathsEqual(docfxWorkspace, directory))
            .ToList();
        var candidates = gitState.Added
            .Concat(gitState.Untracked)
            .Where(candidate => !gitState.Deleted.Contains(candidate))
            .Where(candidate => IsInterimArtifactScopeCandidate(repoRoot, docfxWorkspace, buildOutputDirectories, candidate))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (candidates.Count == 0)
        {
            return;
        }

        var knownNamespaces = new HashSet<string>(
            api.Namespaces.Select(n => n.Name).Concat(ws.NamespaceProjects.Keys),
            StringComparer.Ordinal);
        var knownTypePageStems = new HashSet<string>(
            api.RequiredExampleTargets
                .Where(t => t.Kind == ApiTargetKind.Type)
                .Select(t => t.Uid)
                .Concat(api.RequiredExampleTargets
                    .Where(t => t.Kind == ApiTargetKind.ExtensionMethod && !string.IsNullOrWhiteSpace(t.DeclaringTypeUid))
                    .Select(t => t.DeclaringTypeUid!)),
            StringComparer.Ordinal);
        var knownTypeSectionUids = new HashSet<string>(knownTypePageStems, StringComparer.Ordinal);
        foreach (var uid in api.RequiredExampleTargets
                     .Where(t => t.Kind == ApiTargetKind.ExtensionMethod)
                     .Select(t => t.Uid))
        {
            knownTypeSectionUids.Add(uid);
        }

        foreach (var candidate in candidates)
        {
            if (IsKnownInterimArtifactDeliverable(repoRoot, docfxPath, docfxWorkspace, ws, knownNamespaces,
                    knownTypePageStems, knownTypeSectionUids, candidate))
            {
                continue;
            }

            report.Errors.Add(new Diagnostic("INTERIM_ARTIFACT_IN_WORKTREE", Rel(repoRoot, candidate), null,
                DocfxRunActionDeliverables.IsMaterializedOutput(docfxWorkspace, candidate)
                    ? $"Generated run script in the repository working tree. {DocfxRunActionDeliverables.MaterializerFileName} creates these at DocFX build time. Delete the file, and ignore `/{NormalizeDocfxPath(Rel(repoRoot, DocfxRunActionDeliverables.MaterializedDirectory(docfxWorkspace)))}/`."
                    : "Unexpected new file in the repository working tree. New files may only be documentation source: the managed AGENTS.md block, the active docfx.json, skip-compile-allowlist.json, namespace/type Markdown that maps to real public API, and run-action source (run-actions.settings.json, run-actions.manifest.json, BuildRunActions.ps1, the run-action template files, and ignore rules for run-actions/). Move every other file to temp/session storage or delete it before claiming completion, and continue independent work meanwhile."));
        }
    }

    private static void ValidateTrackedRunActionWrappers(string repoRoot, string docfxWorkspace, GitState gitState, Report report,
        DocfxProcessRunner processRunner)
    {
        if (!gitState.RepositoryFound)
        {
            return;
        }

        var directory = NormalizeDocfxPath(Rel(repoRoot, DocfxRunActionDeliverables.MaterializedDirectory(docfxWorkspace)));
        var tracked = processRunner.Run("git", $"ls-files -- \"{directory}\"", repoRoot, permission: ProcessPermission.Git);
        if (tracked.ExitCode != 0)
        {
            return;
        }

        // New and deleted files are already covered by the new-file check.
        var files = tracked.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(file => Path.GetFullPath(Path.Combine(repoRoot, file)))
            .Where(file => !gitState.Added.Contains(file) && !gitState.Deleted.Contains(file))
            .ToList();
        DocfxRunActionDeliverables.ValidateTrackedWrappers(repoRoot, docfxWorkspace, files, report);
    }

    private static bool IsInterimArtifactScopeCandidate(string repoRoot, string docfxWorkspace,
        IReadOnlyCollection<string> buildOutputDirectories, string candidate)
    {
        if (IsRepoRootTopLevelFile(repoRoot, candidate) ||
            DocfxRunActionDeliverables.IsMaterializedOutput(docfxWorkspace, candidate) ||
            buildOutputDirectories.Any(directory => IsPathUnderDirectory(candidate, directory)))
        {
            return true;
        }

        if (PathsEqual(repoRoot, docfxWorkspace))
        {
            return IsPathUnderDirectory(candidate, Path.Combine(docfxWorkspace, "api"));
        }

        return IsPathUnderDirectory(candidate, docfxWorkspace);
    }

    private static bool IsKnownInterimArtifactDeliverable(string repoRoot, string docfxPath, string docfxWorkspace,
        ValidationWorkspace ws, HashSet<string> knownNamespaces, HashSet<string> knownTypePageStems,
        HashSet<string> knownTypeSectionUids, string candidate)
    {
        if (PathsEqual(candidate, Path.Combine(repoRoot, "AGENTS.md")) ||
            PathsEqual(candidate, docfxPath) ||
            PathsEqual(candidate, Path.Combine(docfxWorkspace, SkipAllowlistFileName)) ||
            DocfxRunActionDeliverables.IsSource(repoRoot, docfxPath, docfxWorkspace, candidate))
        {
            return true;
        }

        return IsKnownNamespaceMarkdown(candidate, docfxWorkspace, ws, knownNamespaces) ||
               IsKnownTypeMarkdown(candidate, docfxWorkspace, ws, knownTypePageStems, knownTypeSectionUids);
    }

    private static bool IsKnownNamespaceMarkdown(string candidate, string docfxWorkspace, ValidationWorkspace ws,
        HashSet<string> knownNamespaces)
    {
        if (!candidate.EndsWith(".md", StringComparison.OrdinalIgnoreCase) ||
            !IsPathUnderDirectory(candidate, Path.Combine(docfxWorkspace, "api", "namespaces")))
        {
            return false;
        }

        var stem = Path.GetFileNameWithoutExtension(candidate);
        if (knownNamespaces.Contains(stem))
        {
            return true;
        }

        return GetOverwriteSectionsForCandidate(ws, candidate)
            .Any(section => knownNamespaces.Contains(section.Uid));
    }

    private static bool IsKnownTypeMarkdown(string candidate, string docfxWorkspace, ValidationWorkspace ws,
        HashSet<string> knownTypePageStems, HashSet<string> knownTypeSectionUids)
    {
        if (!candidate.EndsWith(".md", StringComparison.OrdinalIgnoreCase) ||
            !IsPathUnderDirectory(candidate, Path.Combine(docfxWorkspace, "api", "types")))
        {
            return false;
        }

        var stem = Path.GetFileNameWithoutExtension(candidate);
        if (knownTypePageStems.Contains(stem))
        {
            return true;
        }

        return GetOverwriteSectionsForCandidate(ws, candidate)
            .Any(section => knownTypeSectionUids.Contains(section.Uid));
    }

    private static List<OverwriteSection> GetOverwriteSectionsForCandidate(ValidationWorkspace ws, string candidate)
    {
        var sections = ws.OverwriteSections
            .Where(section => PathsEqual(section.File, candidate))
            .ToList();
        if (sections.Count > 0 || !File.Exists(candidate))
        {
            return sections;
        }

        try
        {
            return ExtractOverwriteSections(candidate);
        }
        catch
        {
            return [];
        }
    }

    private static bool IsRepoRootTopLevelFile(string repoRoot, string path)
    {
        var parent = Path.GetDirectoryName(path);
        return parent is not null && PathsEqual(parent, repoRoot);
    }


    // ----------------------------------------------------------------------
    // Operation-aware behavioral review accounting and evidence ledger
    // ----------------------------------------------------------------------

    private static void ResolveAutoLedgerPaths(Options options, string repoRoot, string docfxPath, BehavioralLedgerScope scope, DocfxProcessRunner processRunner)
    {
        var automatic = options.WorkQueueRequested && string.IsNullOrWhiteSpace(options.BehavioralLedgerPath);
        if (!automatic && options.BehavioralLedgerPath != DocfxWorkPackets.AutoLedger && options.InitBehavioralLedgerPath != DocfxWorkPackets.AutoLedger)
        {
            return;
        }

        // Session state may live in the repository only where git already ignores an existing .bot directory.
        var useBotDirectory = Directory.Exists(Path.Combine(repoRoot, ".bot")) &&
            processRunner.Run("git", "check-ignore -q .bot/dotnet-docfx-digest/ledger.json", repoRoot, permission: ProcessPermission.Git).ExitCode == 0;
        if (!useBotDirectory)
        {
            // Throws when the directory fails ownership, ACL or link checks, so a planted directory is refused, not used.
            PrivateCacheDirectory.EnsurePrivateDirectoryAsync(
                DocfxWorkPackets.PrivateLedgerRoot(), "dotnet-docfx-digest behavioral ledger directory", CancellationToken.None)
                .GetAwaiter().GetResult();
        }

        var path = DocfxWorkPackets.ResolveAutoLedgerPath(options, repoRoot, docfxPath, scope, useBotDirectory);
        if (automatic || options.BehavioralLedgerPath == DocfxWorkPackets.AutoLedger)
        {
            options.BehavioralLedgerPath = path;
        }

        if (options.InitBehavioralLedgerPath == DocfxWorkPackets.AutoLedger)
        {
            options.InitBehavioralLedgerPath = path;
        }
    }

    internal static BehavioralInventoryInputs CreateBehavioralInventoryInputs(
        ValidationWorkspace workspace,
        string docfxWorkspace,
        string repoRoot,
        ScopePlan scope,
        List<ProjectPacket> packets,
        GitState gitState,
        HashSet<string>? changedFiles,
        ApiModel? api,
        ConsumerApiDiscoverySession? consumerApiSession,
        bool deferConsumerApiCandidates)
    {
        var nsProjectPaths = workspace.NamespaceProjects.ToDictionary(
            kv => kv.Key,
            kv => (IReadOnlyList<string>)kv.Value.Select(p => p.Path).ToList(),
            StringComparer.Ordinal);

        var selectedOverwritePaths = new HashSet<string>(
            packets.Where(p => p.Selected).SelectMany(p => p.OverwritePaths).Select(NormalizeDocfxPath),
            StringComparer.OrdinalIgnoreCase);

        var dirtyFiles = new HashSet<string>(gitState.AllDirty, StringComparer.OrdinalIgnoreCase);

        return new BehavioralInventoryInputs
        {
            RepoRoot = repoRoot,
            DocfxWorkspace = docfxWorkspace,
            MarkdownFiles = workspace.MarkdownFiles,
            ReadMarkdown = workspace.ReadMarkdown,
            NamespaceProjectPaths = nsProjectPaths,
            LibraryProjectPaths = workspace.LibraryProjects.Select(p => p.Path).ToList(),
            SelectedOverwritePaths = selectedOverwritePaths,
            DirtyFiles = dirtyFiles,
            Scope = scope,
            ShouldIncludeFile = changedFiles is null ? null : file => ShouldValidateSamplePage(workspace, file, changedFiles),
            ResolveSampleContext = sample =>
            {
                var error = ResolveSampleContext(sample, repoRoot, out var context);
                return (context, error);
            },
            ApiModel = api,
            ConsumerApiSession = consumerApiSession,
            DeferConsumerApiCandidates = deferConsumerApiCandidates
        };
    }
    // Safe structured overwrite writer: accepts an authored UID, mapping kind, prose, and C# fence,
    // validates them, preserves BOM/line-endings, and refuses to clobber dirty paths it does not own.
    private static int WriteOverwriteCommand(Options options, DocfxProcessRunner processRunner)
    {
        var report = new Report { Script = ScriptId };
        string requestPath;
        try
        {
            requestPath = Path.GetFullPath(options.WriteOverwriteRequestPath!);
        }
        catch (Exception ex)
        {
            return EmitOverwrite(options, report, ExitCode.InvalidArguments, $"Invalid request path: {ex.Message}");
        }

        if (!File.Exists(requestPath))
        {
            report.Errors.Add(new Diagnostic("OVERWRITE_REQUEST_MISSING", requestPath, null, "The overwrite request JSON file does not exist."));
            return EmitOverwrite(options, report, ExitCode.InvalidArguments, "Request file missing.");
        }

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(File.ReadAllText(requestPath), new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
        }
        catch (Exception ex)
        {
            report.Errors.Add(new Diagnostic("OVERWRITE_REQUEST_INVALID", requestPath, null, $"Unable to parse the overwrite request: {ex.Message}"));
            return EmitOverwrite(options, report, ExitCode.InvalidArguments, "Request invalid.");
        }

        string? file, uid, mapping, prose, fence;
        using (doc)
        {
            file = ReadJsonString(doc.RootElement, "file");
            uid = ReadJsonString(doc.RootElement, "uid");
            mapping = ReadJsonString(doc.RootElement, "mapping") ?? "example";
            prose = ReadJsonString(doc.RootElement, "prose");
            fence = ReadJsonString(doc.RootElement, "fence");
        }

        if (string.IsNullOrWhiteSpace(file) || string.IsNullOrWhiteSpace(uid))
        {
            report.Errors.Add(new Diagnostic("OVERWRITE_REQUEST_INVALID", requestPath, null, "The request must specify 'file' and 'uid'."));
            return EmitOverwrite(options, report, ExitCode.InvalidArguments, "Request invalid.");
        }

        if (mapping is not ("example" or "summary" or "remarks"))
        {
            report.Errors.Add(new Diagnostic("OVERWRITE_REQUEST_INVALID", requestPath, uid, "mapping must be 'example', 'summary', or 'remarks'."));
            return EmitOverwrite(options, report, ExitCode.InvalidArguments, "Request invalid.");
        }

        if (!string.IsNullOrEmpty(fence) && CountOccurrences(fence, "```") % 2 != 0)
        {
            report.Errors.Add(new Diagnostic("OVERWRITE_FENCE_UNBALANCED", uid, uid, "The supplied C# fence content has unbalanced ``` fences."));
            return EmitOverwrite(options, report, ExitCode.ValidationFailed, "Unbalanced fence.");
        }

        var repoRoot = Path.GetFullPath(string.IsNullOrWhiteSpace(options.RepoRoot) ? "." : options.RepoRoot);
        var fullFile = Path.GetFullPath(file, repoRoot);
        var existedBefore = File.Exists(fullFile);

        // Dirty-path protection: refuse to *replace* a file that already had uncommitted changes.
        // Creating a brand-new overwrite file is always allowed.
        var gitState = GetGitState(repoRoot, processRunner);
        if (existedBefore && gitState.AllDirty.Any(p => PathsEqual(p, fullFile)))
        {
            report.Errors.Add(new Diagnostic("OVERWRITE_DIRTY_REFUSED", Rel(repoRoot, fullFile), uid,
                "Refusing to overwrite a file that has pre-existing uncommitted changes. Resolve or stage it deliberately first."));
            return EmitOverwrite(options, report, ExitCode.ValidationFailed, "Dirty path refused.");
        }

        // Duplicate UID guard within the same file.
        var existing = existedBefore ? File.ReadAllText(fullFile) : string.Empty;
        if (!string.IsNullOrEmpty(existing) && Regex.IsMatch(existing, $@"(?m)^\s*uid\s*:\s*{Regex.Escape(uid)}\s*$", RegexOptions.None, TimeSpan.FromSeconds(5)))
        {
            report.Errors.Add(new Diagnostic("OVERWRITE_UID_DUPLICATE", Rel(repoRoot, fullFile), uid,
                $"UID '{uid}' already has an overwrite section in this file. Edit it in place instead of appending a duplicate."));
            return EmitOverwrite(options, report, ExitCode.ValidationFailed, "Duplicate UID.");
        }

        var hasBom = existing.Length > 0 && File.ReadAllBytes(fullFile).Length >= 3 &&
                     File.ReadAllBytes(fullFile)[0] == 0xEF;
        var newline = existing.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";

        var sb = new StringBuilder();
        if (existing.Length > 0 && !existing.EndsWith('\n'))
        {
            sb.Append(newline);
        }

        sb.Append("---").Append(newline);
        sb.Append("uid: ").Append(uid).Append(newline);
        sb.Append(mapping).Append(": *content").Append(newline);
        sb.Append("---").Append(newline);
        if (!string.IsNullOrWhiteSpace(prose))
        {
            sb.Append(prose.Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\n", newline, StringComparison.Ordinal)).Append(newline).Append(newline);
        }

        if (!string.IsNullOrWhiteSpace(fence))
        {
            sb.Append(fence.Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\n", newline, StringComparison.Ordinal));
            if (!fence.EndsWith('\n'))
            {
                sb.Append(newline);
            }
        }

        var addition = sb.ToString();
        var finalText = existing + addition;

        var dir = Path.GetDirectoryName(fullFile);
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var encoding = new UTF8Encoding(hasBom);
        File.WriteAllText(fullFile, finalText, encoding);

        report.Status = "passed";
        report.Summary.CompletionState = "overwrite-written";
        report.Summary.CanClaimCompletion = false;
        if (options.Json)
        {
            var preview = new
            {
                script = ScriptId,
                status = "passed",
                file = Rel(repoRoot, fullFile),
                uid,
                mapping,
                bomPreserved = hasBom,
                lineEnding = newline == "\r\n" ? "crlf" : "lf",
                bytesWritten = encoding.GetByteCount(finalText),
                preview = addition
            };
            DocfxOutput.Out.WriteLine(JsonSerializer.Serialize(preview, JsonOptions));
        }
        else
        {
            DocfxOutput.Out.WriteLine($"{ScriptId}: wrote {mapping} overwrite for {uid} into {Rel(repoRoot, fullFile)} (bom={hasBom}, eol={(newline == "\r\n" ? "crlf" : "lf")}).");
        }

        return (int)ExitCode.Success;
    }

    private static int EmitOverwrite(Options options, Report report, ExitCode code, string message)
    {
        report.Status = code == ExitCode.Success ? "passed" : "failed";
        if (options.Json)
        {
            DocfxOutput.Out.WriteLine(JsonSerializer.Serialize(report, JsonOptions));
        }
        else
        {
            DocfxOutput.Error.WriteLine($"{ScriptId}: {message}");
            foreach (var error in report.Errors)
            {
                DocfxOutput.Error.WriteLine($"  ERROR  [{error.Code}] {error.Message}");
            }
        }

        return (int)code;
    }

    private static int CountOccurrences(string text, string token)
    {
        var count = 0;
        var index = 0;
        while ((index = text.IndexOf(token, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += token.Length;
        }

        return count;
    }

    private static void SearchGitHubForExamples(List<string> packageIds, DocfxProcessRunner processRunner, Report report)
    {
        if (packageIds.Count == 0)
        {
            return;
        }

        report.ExampleSearchSnippets.Add("## GitHub Search Results");
        report.ExampleSearchSnippets.Add(string.Empty);
        report.ExampleSearchSnippets.Add("Results from `gh search code` for documented packages. Prefer usage from repositories other than the target repository.");
        report.ExampleSearchSnippets.Add(string.Empty);

        foreach (var packageId in packageIds)
        {
            report.ExampleSearchSnippets.Add($"### Package: `{packageId}`");
            report.ExampleSearchSnippets.Add(string.Empty);

            var result = processRunner.Run(
                "gh",
                $"search code \"{packageId}\" --language C# --limit 5 --json path,repository",
                Directory.GetCurrentDirectory(),
                permission: ProcessPermission.GitHubSearch);

            if (result.ExitCode != 0 || string.IsNullOrWhiteSpace(result.StdOut))
            {
                report.ExampleSearchSnippets.Add($"Search unavailable (gh exit {result.ExitCode}). Use the URL below.");
                report.ExampleSearchSnippets.Add(string.Empty);
                continue;
            }

            try
            {
                using var doc = JsonDocument.Parse(result.StdOut);
                if (doc.RootElement.ValueKind != JsonValueKind.Array || doc.RootElement.GetArrayLength() == 0)
                {
                    report.ExampleSearchSnippets.Add("No results found.");
                    report.ExampleSearchSnippets.Add(string.Empty);
                    continue;
                }

                foreach (var hit in doc.RootElement.EnumerateArray())
                {
                    var path = hit.TryGetProperty("path", out var pathEl) ? pathEl.GetString() ?? string.Empty : string.Empty;
                    var repoName = string.Empty;
                    if (hit.TryGetProperty("repository", out var repoEl) && repoEl.ValueKind == JsonValueKind.Object)
                    {
                        repoName = repoEl.TryGetProperty("fullName", out var fn) ? fn.GetString() ?? string.Empty : string.Empty;
                        if (string.IsNullOrEmpty(repoName))
                        {
                            repoName = repoEl.TryGetProperty("nameWithOwner", out var nwo) ? nwo.GetString() ?? string.Empty : string.Empty;
                        }
                    }

                    if (!string.IsNullOrEmpty(repoName) || !string.IsNullOrEmpty(path))
                    {
                        report.ExampleSearchSnippets.Add($"- `{repoName}`: `{path}`");
                    }
                }

                report.ExampleSearchSnippets.Add(string.Empty);
            }
            catch
            {
                report.ExampleSearchSnippets.Add("Unable to parse search results.");
                report.ExampleSearchSnippets.Add(string.Empty);
            }
        }
    }

    // ----------------------------------------------------------------------
    // Output helpers
    // ----------------------------------------------------------------------

    internal static int Emit(Options options, Report report, DocfxProcessRunner processRunner, ExitCode code, string consoleMessage)
    {
        DocfxCompletionEvaluator.Evaluate(options, report, code);
        report.NextAction = DocfxNextAction.Describe(options, report, code);
        DocfxAssessmentQueueWriter.WriteIfRequested(options, report);

        // Capture the process tally on every exit path so the result always proves whether the
        // fast path actually shelled out to dotnet/msbuild/docfx/gh.
        var processCounts = processRunner.SnapshotCounts();
        report.Summary.Processes = new Dictionary<string, int>
        {
            ["dotnet"] = processCounts.GetValueOrDefault("dotnet"),
            ["msbuild"] = processCounts.GetValueOrDefault("msbuild"),
            ["docfx"] = processCounts.GetValueOrDefault("docfx"),
            ["gh"] = processCounts.GetValueOrDefault("gh"),
            ["git"] = processCounts.GetValueOrDefault("git")
        };

        DocfxCliReport.BoundOutput(options, report);
        DocfxCliReport.Write(report, options.Json, ScriptId, consoleMessage, JsonOptions);

        return (int)code;
    }

    private enum ValidationMode
    {
        FastMarkdown,
        BuildBackedApiModel
    }

    private sealed record DocfxVerificationResult(
        bool Success, string? Error, TimeSpan Elapsed, bool Cancelled = false);
}
