using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Build.Framework;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using BuildLog = Microsoft.Build.Logging.StructuredLogger;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxCliReport;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxConfigLayout;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxConsumerApiDiscovery;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxConsumerApiSymbols;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxExampleQualityValidator;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxMarkdownParser;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxScopeResolver;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxSymbolOwnership;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxValidationWorkspaces;

namespace Codebelt.Agentic.Cli.DotnetDocfxDigest;

internal sealed record SampleContext(string Project, string Source);

internal static class DocfxSampleValidation
{
    public const string SkipAllowlistFileName = "skip-compile-allowlist.json";

    public static bool ShouldValidateSamplePage(ValidationWorkspace ws, string page, HashSet<string> changedFiles)
    {
        if (changedFiles.Contains(Path.GetFullPath(page)) || changedFiles.Any(IsChangedDocfxConfig)) { return true; }
        // Read the binding before validating its files: deleted/moved sources and projects must
        // still select their pages so ResolveSampleContext can report the stale documentation.
        foreach (var fence in ExtractFences(page, ws.ReadMarkdown(page)))
        {
            foreach (var line in fence.Code.Replace("\r\n", "\n").Split('\n'))
            {
                string? prefix = null;
                if (line.StartsWith("// docfx-context: ", StringComparison.Ordinal))
                {
                    prefix = "// docfx-context: ";
                }
                else if (line.StartsWith("// docfx-source: ", StringComparison.Ordinal))
                {
                    prefix = "// docfx-source: ";
                }

                if (prefix is null) { continue; }
                try
                {
                    var path = Path.GetFullPath(Path.Combine(ws.RepoRoot, line[prefix.Length..].Trim()));
                    if (changedFiles.Contains(path)) { return true; }
                }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException)
                {
                    // Malformed paths are ignored here and reported later by ResolveSampleContext.
                }
            }
        }
        return false;
    }

    public static string? ResolveSampleContext(SampleFence sample, string repoRoot, out SampleContext? context)
    {
        context = null;
        var lines = sample.Code.Replace("\r\n", "\n").Split('\n');
        if (!lines.Any(l => l.StartsWith("// docfx-context:", StringComparison.Ordinal) ||
                            l.StartsWith("// docfx-source:", StringComparison.Ordinal))) { return null; }
        if (lines.Length < 3 || !lines[0].StartsWith("// docfx-context: ", StringComparison.Ordinal) ||
            !lines[1].StartsWith("// docfx-source: ", StringComparison.Ordinal))
        {
            return "Use exactly two leading lines: // docfx-context: <repo-relative.csproj> and // docfx-source: <repo-relative.cs>. Both files must exist; this is source-backed compilation, not a skip marker.";
        }
        try
        {
            var project = ResolveContextPath(repoRoot, lines[0][18..].Trim(), ".csproj");
            var source = ResolveContextPath(repoRoot, lines[1][17..].Trim(), ".cs");
            if (!MatchesSource(sample, source, null))
            {
                return "Show valid C# from the maintained file. Keep enclosing declarations and braces, directives and implementations intact. Omit only unrelated members, or bind a contiguous whole-line excerpt of a complete declaration or statement.";
            }
            context = new SampleContext(project, source);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return $"Invalid maintained project/source context: {ex.Message}";
        }
    }

    private static string ResolveContextPath(string root, string relative, string extension)
    {
        if (Path.IsPathRooted(relative) || !relative.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException($"Expected a repository-relative {extension} path: '{relative}'.");
        }
        var full = Path.GetFullPath(Path.Combine(root, relative));
        if (!IsPathUnderDirectory(full, root) || !File.Exists(full))
        {
            throw new IOException($"The context file must exist inside the repository: '{relative}'.");
        }
        // Copying a linked source outside the repository would give a misleading identity.
        for (var current = full; IsPathUnderDirectory(current, root); current = Path.GetDirectoryName(current)!)
        {
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
            {
                throw new IOException($"Linked context paths are unsupported: '{relative}'. Use a maintained file inside the repository.");
            }
        }
        return full;
    }

    public static void ValidateSamples(ValidationWorkspace ws, Options options, HashSet<string>? changedFiles,
        ScopePlan scope, HashSet<string> selectedOverwritePaths, bool hasStrongNameKey, int defaultParallelism,
        ConsumerApiDiscoverySession consumerApiSession, DocfxProcessRunner processRunner, Report report)
    {
        var repoRoot = ws.RepoRoot;

        // 1. Extract in-scope C# samples from cached Markdown text using the same stable fence identities
        //    as the example inventory and behavioral ledger.
        var phaseTimer = Stopwatch.StartNew();
        var samples = new List<SampleFence>();
        foreach (var fenceInfo in EnumerateWorkspaceFences(ws))
        {
            if (!scope.HasUidScope && options.ChangedOnly && changedFiles is not null &&
                !ShouldValidateSamplePage(ws, fenceInfo.Sample.File, changedFiles))
            {
                continue;
            }

            if (!IsFenceInScope(fenceInfo, ws, scope, selectedOverwritePaths))
            {
                continue;
            }

            samples.Add(fenceInfo.Sample);
        }

        DocfxCliReport.WritePhase(options.Json, report, "sample extraction", phaseTimer.Elapsed, $"{samples.Count} fence(s)");
        if (samples.Count == 0)
        {
            DocfxCliReport.WriteSkippedPhase(options.Json, report, "sample validation", "no C# samples found");
            return;
        }

        // 2. Pre-validate structure (skip/structure checks) — no compilation.
        //    Record which samples need compilation and their original index for deterministic ordering.
        var toCompile = new List<(SampleFence Sample, int OriginalIndex)>(samples.Count);
        var contexts = new Dictionary<int, SampleContext>();
        for (int i = 0; i < samples.Count; i++)
        {
            var sample = samples[i];
            var skip = FindSkip(sample.Code);
            if (skip.Found)
            {
                var owner = ResolveSampleOwner(ws, sample);
                var existedBeforeRun = SkipMarkerExistedBeforeRun(ws, sample, processRunner);
                var approvedEntry = FindApprovedSkipEntry(ws, sample, owner, skip);
                report.SkipMarkers.Add(new SkipMarkerReport
                {
                    DiagnosticCode = approvedEntry is not null ? approvedEntry.DiagnosticCode : "SAMPLE_COMPILE_FAILED",
                    FilePath = Rel(repoRoot, sample.File),
                    Uid = owner.Uid,
                    Symbol = owner.Symbol,
                    MarkerText = skip.Text,
                    Reason = skip.Reason,
                    Approved = approvedEntry is not null,
                    ExistedBeforeRun = existedBeforeRun,
                    Approval = approvedEntry?.Approval,
                    Lifetime = approvedEntry?.Lifetime
                });

                if (!existedBeforeRun)
                {
                    report.Summary.NewlyIntroducedSkipMarkers++;
                    report.Errors.Add(new Diagnostic("FAIL_NEW_SKIP_MARKER_INTRODUCED", Rel(repoRoot, sample.File), null,
                        $"C# sample at fence #{sample.FenceIndex} (line {sample.StartLine}) introduced a new skip marker during the current run. UID/symbol: '{owner.DisplayName}'. Marker: '{skip.Text}'. Reason: '{skip.Reason}'. existedBeforeRun=false. New skip markers are fail-level diagnostics and do not permit a completion claim.",
                        owner.Uid, owner.Symbol));
                }

                if (string.IsNullOrWhiteSpace(skip.Reason))
                {
                    report.Errors.Add(new Diagnostic("SAMPLE_SKIP_REASON_MISSING", Rel(repoRoot, sample.File), null,
                        $"A C# sample at fence #{sample.FenceIndex} (line {sample.StartLine}) uses the skip-compile marker without a mandatory reason. UID/symbol: '{owner.DisplayName}'. Marker: '{skip.Text}'. existedBeforeRun={existedBeforeRun.ToString().ToLowerInvariant()}.",
                        owner.Uid, owner.Symbol));
                }
                else if (IsInsufficientSkipReason(skip.Reason))
                {
                    report.Errors.Add(new Diagnostic("SAMPLE_SKIP_REASON_INSUFFICIENT", Rel(repoRoot, sample.File), null,
                        $"A C# sample at fence #{sample.FenceIndex} (line {sample.StartLine}) uses a weak skip-compile reason: '{skip.Reason}'. UID/symbol: '{owner.DisplayName}'. Marker: '{skip.Text}'. existedBeforeRun={existedBeforeRun.ToString().ToLowerInvariant()}. Package requirements, framework-pattern explanations, or full-example notes are documentation work, not a compile opt-out. Make the sample compile, document the package requirement outside the code fence, or use a deterministic blocker such as an external service or host environment that the sample compiler cannot provide.",
                        owner.Uid, owner.Symbol));
                }
                else if (approvedEntry is null)
                {
                    report.Summary.UnapprovedSkipMarkers++;
                    report.Errors.Add(new Diagnostic("SAMPLE_SKIP_NOT_ALLOWLISTED", Rel(repoRoot, sample.File), null,
                        $"A C# sample at fence #{sample.FenceIndex} (line {sample.StartLine}) uses the skip-compile marker without a matching pre-approved allowlist entry in '{SkipAllowlistFileName}'. UID/symbol: '{owner.DisplayName}'. Marker: '{skip.Text}'. Reason: '{skip.Reason}'. existedBeforeRun={existedBeforeRun.ToString().ToLowerInvariant()}. Unapproved or newly introduced skip markers do not suppress compilation; the sample must still compile or fail deterministically.",
                        owner.Uid, owner.Symbol));
                }
                else if (existedBeforeRun)
                {
                    report.Summary.PreExistingApprovedSkipMarkers++;
                    report.Summary.SamplesSkipped++;
                    continue;
                }
            }

            if (ResolveSampleContext(sample, repoRoot, out var context) is not null) { continue; } // reported by fast checks
            if (context is not null)
            {
                contexts[i] = context;
                toCompile.Add((sample, i));
                continue; // Excerpts compile in their maintained source/project, not in an invented library.
            }
            var structureError = ValidateSampleStructure(sample.Code);
            if (structureError is not null)
            {
                report.Errors.Add(new Diagnostic("SAMPLE_STRUCTURE_INVALID", Rel(repoRoot, sample.File), null,
                    $"C# sample at fence #{sample.FenceIndex} (line {sample.StartLine}) failed structure validation: {structureError}"));
                continue;
            }

            toCompile.Add((sample, i));
        }

        if (toCompile.Count == 0)
        {
            DocfxCliReport.WriteSkippedPhase(options.Json, report, "sample validation", "no compilable samples");
            return;
        }

        // 3. Resolve a scoped project/package reference set per sample, then group samples that
        //    share a reference set. Each group compiles against ONLY the documented project(s)
        //    that own the sample's namespace (and their transitive references resolved by MSBuild),
        //    never every documented library project. Samples whose owner cannot be resolved fall
        //    back to the full documented project set, which forms a single shared group.
        EnsureNamespaceProjectMap(ws);
        var framework = options.Framework ?? "net10.0";
        var packageMode = string.Equals(options.SampleReferenceMode, "package", StringComparison.OrdinalIgnoreCase);

        var groups = new Dictionary<string, List<(SampleFence Sample, int OriginalIndex)>>(StringComparer.Ordinal);
        var sampleRefs = new Dictionary<int, SampleReferenceSet>();
        foreach (var entry in toCompile)
        {
            if (contexts.ContainsKey(entry.OriginalIndex)) { continue; }
            var kind = IsProgramCsExample(entry.Sample.Code) ? "app" : "lib";
            var refSet = ResolveSampleReferenceSet(entry.Sample, ws, kind, packageMode, consumerApiSession);
            var key = $"{kind}::{(refSet.IsPackageMode ? "pkg" : "proj")}::{string.Join(";", refSet.Items)}";
            if (!groups.TryGetValue(key, out var list))
            {
                list = new List<(SampleFence, int)>();
                groups[key] = list;
            }

            list.Add(entry);
            sampleRefs[entry.OriginalIndex] = refSet;
        }

        var tempRoot = Path.Combine(Path.GetTempPath(), "docfx-digest-samples-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            var parallelism = GetSampleValidationParallelism(options, defaultParallelism);
            var workerCount = Math.Min(parallelism, toCompile.Count);
            DocfxCliReport.WritePhaseStart(options.Json, "sample validation", workerCount, toCompile.Count);
            phaseTimer.Restart();

            // Results are stored in a pre-sized indexed array to guarantee deterministic
            // diagnostic ordering regardless of MSBuild project completion order.
            var results = new SampleCompileResult?[samples.Count];
            var workers = new List<SampleWorker>(toCompile.Count);
            var contextRoot = Path.Combine(tempRoot, "context-repo");
            if (contexts.Count > 0)
            {
                CopyDirectory(repoRoot, contextRoot, CancellationToken.None);
            }
            var compileItems = new Dictionary<string, HashSet<string>?>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < toCompile.Count; i++)
            {
                var (sample, originalIndex) = toCompile[i];
                if (contexts.TryGetValue(originalIndex, out var context))
                {
                    var project = Path.Combine(contextRoot, Path.GetRelativePath(repoRoot, context.Project));
                    var source = Path.Combine(contextRoot, Path.GetRelativePath(repoRoot, context.Source));
                    if (!compileItems.TryGetValue(project, out var items))
                    {
                        var evaluation = processRunner.Run("dotnet", $"msbuild \"{project}\" -nologo -p:Configuration={options.Configuration} -getProperty:TargetFramework,TargetFrameworks -getItem:Compile",
                            contextRoot, permission: ProcessPermission.SampleCompile);
                        items = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        try
                        {
                            if (evaluation.ExitCode != 0) { throw new InvalidOperationException(TrimDiagnostic(evaluation.StdOut + evaluation.StdErr)); }
                            using var declared = JsonDocument.Parse(evaluation.StdOut);
                            var properties = declared.RootElement.GetProperty("Properties");
                            var singleFramework = properties.GetProperty("TargetFramework").GetString() ?? "";
                            var declaredFrameworks = singleFramework + ";" + properties.GetProperty("TargetFrameworks").GetString();
                            if (!declaredFrameworks.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                                    .Contains(framework, StringComparer.OrdinalIgnoreCase))
                            {
                                throw new InvalidOperationException($"{framework} is not a declared framework of this project ({declaredFrameworks.Trim(';')}). Select its actual runnable framework with --framework; do not silently retarget the project.");
                            }
                            if (!string.Equals(singleFramework, framework, StringComparison.OrdinalIgnoreCase))
                            {
                                evaluation = processRunner.Run("dotnet", $"msbuild \"{project}\" -nologo -p:TargetFramework={framework} -p:Configuration={options.Configuration} -getItem:Compile",
                                    contextRoot, permission: ProcessPermission.SampleCompile);
                                if (evaluation.ExitCode != 0) { throw new InvalidOperationException(TrimDiagnostic(evaluation.StdOut + evaluation.StdErr)); }
                            }
                            using var json = JsonDocument.Parse(evaluation.StdOut);
                            foreach (var item in json.RootElement.GetProperty("Items").GetProperty("Compile").EnumerateArray())
                            {
                                items.Add(Path.GetFullPath(item.GetProperty("FullPath").GetString()!));
                            }
                        }
                        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException)
                        {
                            items = null;
                            report.Errors.Add(new Diagnostic("SAMPLE_CONTEXT_INVALID", Rel(repoRoot, sample.File), null,
                                $"Cannot establish evaluated Compile membership for '{Rel(repoRoot, context.Project)}': {ex.Message}. Use a supported maintained project; no compilation success is inferred."));
                        }
                        compileItems[project] = items;
                    }
                    if (items is null) { continue; } // The project's evaluation failure was reported once.
                    if (!items.Contains(source))
                    {
                        report.Errors.Add(new Diagnostic("SAMPLE_CONTEXT_INVALID", Rel(repoRoot, sample.File), null,
                            $"Fence #{sample.FenceIndex}: '{Rel(repoRoot, context.Source)}' is not an evaluated Compile item of '{Rel(repoRoot, context.Project)}' for {framework}/{options.Configuration}. Correct the project/source binding or conditional framework; an unrelated project build does not validate this fence."));
                        continue;
                    }
                    workers.Add(new SampleWorker(originalIndex, Path.GetDirectoryName(project)!, project, source, "", true));
                    continue;
                }
                workers.Add(CreateSampleWorker(tempRoot, i + 1, originalIndex, sample,
                    sampleRefs[originalIndex], framework));
            }

            if (workers.Count == 0) { return; }
            var batchResult = CompileSampleBatch(tempRoot, workers, options.Configuration,
                parallelism, hasStrongNameKey, processRunner, contexts.Count > 0 ? framework : null);
            string? evidenceError = null;
            var buildEvidence = contexts.Count > 0 ? ReadSampleBuildEvidence(Path.Combine(tempRoot, "samples.binlog"), out evidenceError) : null;
            foreach (var worker in workers)
            {
                if (worker.ProjectContext)
                {
                    var projectEvidence = buildEvidence!.Where(p => PathsEqual(p.Project, worker.ProjectPath)).ToList();
                    var compilations = projectEvidence.Where(p => p.Succeeded == true && evidenceError is null &&
                            string.Equals(p.Framework, framework, StringComparison.OrdinalIgnoreCase) &&
                            string.Equals(p.Configuration, options.Configuration, StringComparison.OrdinalIgnoreCase)).SelectMany(p => p.Compilations)
                        .Where(c => c.SourceFiles.Any(f => PathsEqual(f.Path, worker.SourcePath))).ToList();
                    if (compilations.Count > 0)
                    {
                        var inactive = ValidateActiveSampleRegion(samples[worker.OriginalIndex], worker.SourcePath, compilations);
                        if (inactive is not null)
                        {
                            report.Errors.Add(new Diagnostic("SAMPLE_CONTEXT_INVALID", Rel(repoRoot, samples[worker.OriginalIndex].File), null,
                                $"Fence #{samples[worker.OriginalIndex].FenceIndex}: {inactive}"));
                            continue;
                        }
                        results[worker.OriginalIndex] = new SampleCompileResult(true, "", 0);
                    }
                    else
                    {
                        // Native errors scoped to this project (including its dependency subtree)
                        // establish a failure. An unrelated batch error never supplies that evidence.
                        var errors = projectEvidence.SelectMany(p => p.Errors).Distinct(StringComparer.Ordinal).ToList();
                        if (errors.Count == 0 && projectEvidence.Any(p => p.Succeeded == false))
                        {
                            errors.Add($"Native MSBuild recorded a failed project invocation for '{Rel(contextRoot, worker.ProjectPath)}'. A referenced dependency or build target failed without a compiler diagnostic in this project.");
                        }
                        if (errors.Count > 0)
                        {
                            results[worker.OriginalIndex] = new SampleCompileResult(false, AddSampleCompileHints(string.Join(Environment.NewLine, errors)), batchResult.ExitCode);
                        }
                        else
                        {
                            report.Errors.Add(new Diagnostic("SAMPLE_CONTEXT_INVALID", Rel(repoRoot, samples[worker.OriginalIndex].File), null,
                                $"Fence #{samples[worker.OriginalIndex].FenceIndex}: No successful native C# compilation of '{Rel(contextRoot, worker.SourcePath)}' was recorded for '{Rel(contextRoot, worker.ProjectPath)}'. {evidenceError ?? "The shared build may have stopped before this project ran."} Resolve the reported build blocker and rerun; this sample is unverified, not a project-specific compilation failure."));
                        }
                    }
                    continue;
                }
                var outputAssembly = Path.Combine(worker.Directory, "bin", options.Configuration,
                    framework, worker.AssemblyName + ".dll");
                var ok = batchResult.ExitCode == 0 || File.Exists(outputAssembly);
                var diagnostics = ok ? string.Empty : ExtractSampleDiagnostics(batchResult, worker);
                results[worker.OriginalIndex] = new SampleCompileResult(ok, diagnostics, batchResult.ExitCode);
            }

            DocfxCliReport.WritePhase(options.Json, report, "sample validation", phaseTimer.Elapsed,
                $"1 batch, {groups.Count} reference set(s), {toCompile.Count} sample(s), max {parallelism} worker(s)");

            // 4. Merge results in original sample order for deterministic diagnostics.
            for (int i = 0; i < samples.Count; i++)
            {
                var result = results[i];
                if (result is null)
                {
                    continue; // was skipped or had a structure error
                }

                if (result.Ok)
                {
                    report.Summary.SamplesCompiled++;
                }
                else
                {
                    var sample = samples[i];
                    report.Errors.Add(new Diagnostic("SAMPLE_COMPILE_FAILED", Rel(repoRoot, sample.File), null,
                        $"C# sample at fence #{sample.FenceIndex} (line {sample.StartLine}) failed to compile (exit {result.ExitCode}).\n{TrimDiagnostic(result.Diagnostics)}"));
                }
            }
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }
    }

    /// <summary>
    /// Resolves the minimal set of documented project (or package) references a sample needs by
    /// mapping the sample's owning namespace to the project(s) that declare it. Falls back to the
    /// full documented project set only when the owner cannot be determined.
    /// </summary>
    internal static SampleReferenceSet ResolveSampleReferenceSet(SampleFence sample, ValidationWorkspace ws, string kind,
        bool packageMode, ConsumerApiDiscoverySession consumerApiSession)
    {
        var owners = ResolveOwningProjects(sample, ws, consumerApiSession);
        if (owners.Count == 0)
        {
            owners = ws.LibraryProjects;
        }

        owners = owners
            .GroupBy(p => Path.GetFullPath(p.Path), StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .OrderBy(p => Path.GetFullPath(p.Path), StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (packageMode)
        {
            var packageRefs = new List<(string Id, string Version)>();
            var projectRefs = new List<ProjectInfo>();
            foreach (var owner in owners)
            {
                if (!string.IsNullOrWhiteSpace(owner.PackageId))
                {
                    packageRefs.Add((owner.PackageId, "*"));
                }
                else
                {
                    projectRefs.Add(owner);
                }
            }

            var items = packageRefs.Select(p => $"pkg:{p.Id}@{p.Version}")
                .Concat(projectRefs.Select(p => $"proj:{Path.GetFullPath(p.Path)}"))
                .OrderBy(s => s, StringComparer.OrdinalIgnoreCase)
                .ToList();
            return new SampleReferenceSet(kind, true, items, projectRefs, packageRefs);
        }

        var projectItems = owners.Select(p => Path.GetFullPath(p.Path))
            .OrderBy(s => s, StringComparer.OrdinalIgnoreCase)
            .ToList();
        return new SampleReferenceSet(kind, false, projectItems, owners, new List<(string, string)>());
    }

    private static List<ProjectInfo> ResolveOwningProjects(SampleFence sample, ValidationWorkspace ws,
        ConsumerApiDiscoverySession consumerApiSession)
    {
        var result = new List<ProjectInfo>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void AddProject(ProjectInfo p)
        {
            if (seen.Add(Path.GetFullPath(p.Path)))
            {
                result.Add(p);
            }
        }

        var ns = ResolveSampleNamespace(sample, ws);
        if (ns is not null && ws.NamespaceProjects.TryGetValue(ns, out var projects) && projects.Count > 0)
        {
            foreach (var p in projects)
            {
                AddProject(p);
            }
        }

        if (result.Count > 0)
        {
            foreach (var importedNs in ExtractImportedNamespacesFromCode(sample.Code))
            {
                if (ws.NamespaceProjects.TryGetValue(importedNs, out var importedProjects))
                {
                    foreach (var p in importedProjects)
                    {
                        AddProject(p);
                    }
                }
                else
                {
                    foreach (var p in consumerApiSession.FindCompanionProjects(importedNs))
                    {
                        AddProject(p);
                    }
                }
            }
        }

        return result;
    }

    private static string? ResolveSampleNamespace(SampleFence sample, ValidationWorkspace ws)
    {
        // Prefer the overwrite uid(s) authored in the sample's file.
        foreach (var section in ws.OverwriteSections.Where(s => PathsEqual(s.File, sample.File)))
        {
            if (ws.NamespaceProjects.ContainsKey(section.Uid))
            {
                return section.Uid;
            }

            var prefix = LongestNamespacePrefix(section.Uid, ws);
            if (prefix is not null)
            {
                return prefix;
            }
        }

        // Fall back to the file stem (namespace pages are named after the namespace).
        var stem = Path.GetFileNameWithoutExtension(sample.File);
        if (ws.NamespaceProjects.ContainsKey(stem))
        {
            return stem;
        }

        return LongestNamespacePrefix(stem, ws);
    }

    internal static int GetSampleValidationParallelism(Options options, int defaultParallelism)
    {
        var processorCount = Math.Max(1, Environment.ProcessorCount);
        const int MaxSupportedParallelism = 16;

        // CLI argument takes precedence over the environment variable.
        if (options.SampleParallelism.HasValue)
        {
            return Math.Max(1, Math.Min(options.SampleParallelism.Value, Math.Min(processorCount, MaxSupportedParallelism)));
        }

        var rawValue = Environment.GetEnvironmentVariable("DOCFX_DIGEST_SAMPLE_PARALLELISM");
        if (int.TryParse(rawValue, System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture, out var configured) && configured > 0)
        {
            return Math.Min(configured, Math.Min(processorCount, MaxSupportedParallelism));
        }

        return defaultParallelism;
    }

    /// <summary>
    /// Creates an isolated sample project under <paramref name="tempRoot"/> that references only
    /// the resolved scoped project/package set. All sample projects are later restored and built
    /// together through one temporary solution graph.
    /// </summary>
    private static SampleWorker CreateSampleWorker(
        string tempRoot, int sampleNumber, int originalIndex, SampleFence sample,
        SampleReferenceSet refSet, string framework)
    {
        var isApp = string.Equals(refSet.Kind, "app", StringComparison.Ordinal);
        var assemblyName = $"DocfxSample{sampleNumber:D4}";
        var workerDir = Path.Combine(tempRoot, "docfx-sample-workers", assemblyName);
        Directory.CreateDirectory(workerDir);

        var projPath = Path.Combine(workerDir, assemblyName + ".csproj");
        File.WriteAllText(projPath, GenerateSampleProject(refSet, framework, isApp), new UTF8Encoding(false));

        var sourceName = isApp ? "Program.cs" : "Sample.cs";
        var sourcePath = Path.Combine(workerDir, sourceName);
        File.WriteAllText(sourcePath, sample.Code, new UTF8Encoding(false));

        return new SampleWorker(originalIndex, workerDir, projPath, sourcePath, assemblyName);
    }

    internal static string GenerateSampleProject(SampleReferenceSet refSet, string framework, bool isApp)
    {
        var sb = new StringBuilder();
        sb.AppendLine("""<Project Sdk="Microsoft.NET.Sdk">""");
        sb.AppendLine("  <PropertyGroup>");
        sb.AppendLine(CultureInfo.InvariantCulture, $"    <TargetFramework>{framework}</TargetFramework>");
        sb.AppendLine(isApp ? "    <OutputType>Exe</OutputType>" : "    <OutputType>Library</OutputType>");
        sb.AppendLine("    <Nullable>enable</Nullable>");
        sb.AppendLine("    <LangVersion>latest</LangVersion>");
        sb.AppendLine(isApp ? "    <PublishAot>false</PublishAot>" : "    <ImplicitUsings>disable</ImplicitUsings>");
        sb.AppendLine("  </PropertyGroup>");

        if (refSet.ProjectReferences.Count > 0 || refSet.PackageReferences.Count > 0)
        {
            sb.AppendLine("  <ItemGroup>");
            foreach (var proj in refSet.ProjectReferences)
            {
                sb.AppendLine(CultureInfo.InvariantCulture, $"    <ProjectReference Include=\"{proj.Path}\" />");
            }

            foreach (var (id, version) in refSet.PackageReferences)
            {
                sb.AppendLine(CultureInfo.InvariantCulture, $"    <PackageReference Include=\"{id}\" Version=\"{version}\" />");
            }

            sb.AppendLine("  </ItemGroup>");
        }

        sb.AppendLine("</Project>");
        return sb.ToString();
    }

    private static ProcessResult CompileSampleBatch(
        string tempRoot, List<SampleWorker> workers, string configuration, int parallelism,
        bool hasStrongNameKey, DocfxProcessRunner processRunner, string? framework = null)
    {
        var solutionPath = Path.Combine(tempRoot, "DocfxSamples.slnx");
        var solution = new StringBuilder();
        solution.AppendLine("<Solution>");
        foreach (var project in workers.Select(w => w.ProjectPath).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            solution.AppendLine(CultureInfo.InvariantCulture, $"  <Project Path=\"{System.Security.SecurityElement.Escape(project)}\" />");
        }

        solution.AppendLine("</Solution>");
        File.WriteAllText(solutionPath, solution.ToString(), new UTF8Encoding(false));

        var signingProperty = hasStrongNameKey ? string.Empty : " -p:SkipSignAssembly=true";
        var frameworkProperty = framework is null ? string.Empty : $" -p:TargetFramework={framework}";
        // The solution is temporary. Its MSBuild workers must exit before the sample workspace
        // is removed. Context graphs also isolate the other build servers from the package root.
        var buildIsolation = framework is null ? " -nodeReuse:false" : " --disable-build-servers";
        // Actual Csc arguments and native project terminal events establish context evidence.
        // ProjectImports=None keeps source/import archives out of the disposable binary log.
        var binaryLog = framework is null ? string.Empty : $" \"-bl:{Path.Combine(tempRoot, "samples.binlog")};ProjectImports=None\"";
        // Passing -p:TargetFramework on a solution build causes MSBuild to evaluate direct solution
        // projects with TargetFramework in global properties while ProjectReference edges strip it
        // via GlobalPropertiesToRemove. With -m:>1, MSBuild schedules both instances concurrently
        // against the same bin/obj paths (e.g. GenerateDepsFile IOException on *.deps.json).
        var batchParallelism = framework is null ? parallelism : 1;
        return processRunner.Run("dotnet",
            $"build \"{solutionPath}\" -c {configuration} --nologo -m:{batchParallelism}{signingProperty}{frameworkProperty}{buildIsolation}{binaryLog}",
            tempRoot, permission: ProcessPermission.SampleCompile,
            progress: new ProcessProgress("sample compilation",
                $"{workers.Count} sample project(s), {batchParallelism} runner(s)"));
    }

    internal static List<SampleProjectBuildEvidence> ReadSampleBuildEvidence(string path, out string? error)
    {
        error = null;
        var projects = new Dictionary<(int, int), SampleProjectBuildEvidence>();
        var parents = new Dictionary<(int, int), (int, int)>();
        var invocations = new Dictionary<(int, int), BuildLog.CompilerInvocation>();
        var reader = new BuildLog.CompilerInvocationsReader();
        var finished = false;
        try
        {
            // ReadRecords(string) opens a stream that the record enumerator does not close, so this
            // method owns the file stream and releases it deterministically before returning.
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            foreach (var record in BuildLog.BinaryLog.ReadRecords(stream))
            {
                var ev = record.Args;
                if (ev is BuildFinishedEventArgs) { finished = true; }
                var context = ev?.BuildEventContext;
                if (context is null) { continue; }
                var key = (context.NodeId, context.ProjectContextId);
                if (ev is ProjectStartedEventArgs start && !string.IsNullOrEmpty(start.ProjectFile))
                {
                    projects[key] = new SampleProjectBuildEvidence(Path.GetFullPath(start.ProjectFile),
                        start.GlobalProperties is { } globals && globals.TryGetValue("TargetFramework", out var tfm) ? tfm : "",
                        start.GlobalProperties is { } config && config.TryGetValue("Configuration", out var configuration) ? configuration : "");
                    if (start.ParentProjectBuildEventContext is { } parent)
                    {
                        parents[key] = (parent.NodeId, parent.ProjectContextId);
                    }
                }
                if (ev is ProjectFinishedEventArgs end && projects.TryGetValue(key, out var project))
                {
                    project.Succeeded = end.Succeeded;
                }
                if (ev is BuildErrorEventArgs failure)
                {
                    var diagnostic = $"{failure.File}({failure.LineNumber},{failure.ColumnNumber}): {failure.Code}: {failure.Message}";
                    if (projects.TryGetValue(key, out project)) { project.Errors.Add(diagnostic); }
                    // Restore can report through the solution's task context while identifying
                    // the affected project explicitly. Do not assign that error to other roots.
                    if (!string.IsNullOrEmpty(failure.ProjectFile) || !string.IsNullOrEmpty(failure.File))
                    {
                        foreach (var affected in projects.Values.Where(p =>
                                     (!string.IsNullOrEmpty(failure.ProjectFile) && PathsEqual(p.Project, failure.ProjectFile)) ||
                                     (!string.IsNullOrEmpty(failure.File) && PathsEqual(p.Project, failure.File))))
                        {
                            affected.Errors.Add(diagnostic);
                        }
                    }
                }
                var invocation = reader.TryGetInvocationFromRecord(ev, invocations);
                if (invocation?.Language == "C#" && projects.TryGetValue(key, out project))
                {
                    var arguments = CommandLineParser.SplitCommandLineIntoArguments(invocation.CommandLineArguments, removeHashComments: false);
                    project.Compilations.Add(CSharpCommandLineParser.Default.Parse(arguments, invocation.ProjectDirectory, sdkDirectory: null));
                }
            }
            if (!finished) { error = "The native build log was not finalized; incomplete evidence cannot validate a sample."; }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException or InvalidOperationException or NotSupportedException)
        {
            error = $"Cannot read native build evidence: {ex.Message}";
        }
        // Dependency errors belong to the requesting project's graph, including shared child
        // projects that may have run on a different MSBuild node. Preserve deterministic ordering.
        foreach (var (key, project) in projects.ToList())
        {
            var ancestor = key;
            var visited = new HashSet<(int, int)> { key };
            while (parents.TryGetValue(ancestor, out ancestor) && visited.Add(ancestor))
            {
                if (projects.TryGetValue(ancestor, out var parent)) { parent.Errors.AddRange(project.Errors.ToArray()); }
            }
        }
        return projects.Values.ToList();
    }

    // A parsed member list is the only place where a gap is permitted. Repeating the
    // projection with Csc's options ties every retained token to the same active tree.
    internal static bool MatchesSource(SampleFence sample, string sourcePath, CSharpParseOptions? options)
    {
        var source = File.ReadAllText(sourcePath).Replace("\r\n", "\n").Trim('\n');
        var code = string.Join("\n", sample.Code.Replace("\r\n", "\n").Split('\n').Skip(2)).Trim('\n');
        var display = CSharpSyntaxTree.ParseText(code, options).GetCompilationUnitRoot();
        var original = CSharpSyntaxTree.ParseText(source, options).GetCompilationUnitRoot();
        if (options is not null && display.DescendantTrivia().Any(IsDisabled)) { return false; }

        if (display.Members.Count > 0 && !HasErrors(display) && !HasErrors(original))
        {
            if (source == code) { return true; }
            var references = display.DescendantNodes().OfType<SimpleNameSyntax>()
                .Select(n => n.Identifier.ValueText).ToHashSet(StringComparer.Ordinal);
            if (MatchesDeclaration(original, display, references)) { return true; }
        }

        // The two binding lines identify a literal excerpt. Require syntax boundaries
        // in the original context (e.g. a constructor or assertion inside a test).
        // A prefix ending before a closing brace is never such a node.
        if (string.IsNullOrWhiteSpace(code)) { return false; }
        if (ContainsExcerpt(original, code)) { return true; }

        // Symbols are unknown during discovery. Recheck these provisional matches
        // against active nodes only once the real compiler invocation is available.
        return options is null && original.DescendantTrivia().Where(IsDisabled).Any(region =>
            ContainsExcerpt(CSharpSyntaxTree.ParseText("class Container {\n" + region.ToFullString() + "\n}").GetRoot(), code));
    }

    private static bool IsDisabled(SyntaxTrivia trivia) =>
        trivia.IsKind(SyntaxKind.DisabledTextTrivia) && !string.IsNullOrWhiteSpace(trivia.ToFullString());

    private static bool HasErrors(SyntaxNode node) =>
        node.GetDiagnostics().Any(d => d.Severity == DiagnosticSeverity.Error);

    private static bool ContainsExcerpt(SyntaxNode root, string code)
    {
        var text = root.SyntaxTree.GetText();
        var offset = -1;
        var lines = "\n" + text + "\n";
        var pattern = "\n" + code + "\n";
        while ((offset = lines.IndexOf(pattern, offset + 1, StringComparison.Ordinal)) >= 0)
        {
            var start = offset + code.Length - code.TrimStart().Length;
            var end = offset + code.TrimEnd().Length;
            foreach (var first in root.FindToken(start).Parent!.AncestorsAndSelf())
            {
                if (first.SpanStart != start || first is not (MemberDeclarationSyntax or StatementSyntax)) { continue; }
                foreach (var sibling in first.Parent!.ChildNodes().SkipWhile(n => n != first))
                {
                    if (sibling is not (MemberDeclarationSyntax or StatementSyntax) || sibling.Span.End > end || HasErrors(sibling)) { break; }
                    if (sibling.Span.End == end) { return true; }
                }
            }
        }
        return false;
    }

    private static bool MatchesDeclaration(SyntaxNode source, SyntaxNode display, HashSet<string> references)
    {
        if (source.RawKind != display.RawKind) { return false; }
        if (source is not (CompilationUnitSyntax or BaseNamespaceDeclarationSyntax or TypeDeclarationSyntax))
        {
            return source.ToString() == display.ToString() && Guards(source).SequenceEqual(Guards(display));
        }

        var expected = display.ChildNodesAndTokens();
        var index = 0;
        var retained = 0;
        var omitted = false;
        foreach (var child in source.ChildNodesAndTokens())
        {
            if (index < expected.Count && child.RawKind == expected[index].RawKind &&
                (child.IsToken
                    ? child.AsToken().Text == expected[index].AsToken().Text &&
                      Guards(child).SequenceEqual(Guards(expected[index]))
                    : MatchesDeclaration(child.AsNode()!, expected[index].AsNode()!, references)))
            {
                if (child.AsNode() is MemberDeclarationSyntax) { retained++; }
                index++;
                continue;
            }

            if (child.AsNode() is not MemberDeclarationSyntax member || !CanOmit(member, references)) { return false; }
            omitted = true;
        }
        return index == expected.Count && (!omitted || retained > 0);
    }

    private static IEnumerable<string> Guards(SyntaxNodeOrToken item) =>
        item.GetLeadingTrivia().Concat(item.GetTrailingTrivia())
            .Where(t => t.IsDirective || IsDisabled(t)).Select(t => t.ToFullString());

    private static bool CanOmit(MemberDeclarationSyntax member, HashSet<string> references)
    {
        if (member.ContainsDirectives || member.DescendantTrivia().Any(IsDisabled)) { return false; }
        return member switch
        {
            MethodDeclarationSyntax method => method.Identifier.ValueText != "Main" && !references.Contains(method.Identifier.ValueText),
            BaseNamespaceDeclarationSyntax ns => ns.Members.All(m => CanOmit(m, references)),
            DelegateDeclarationSyntax declaration => !references.Contains(declaration.Identifier.ValueText),
            BaseTypeDeclarationSyntax type => !references.Contains(type.Identifier.ValueText) &&
                !type.DescendantNodes().OfType<MethodDeclarationSyntax>().Any(m => m.Identifier.ValueText == "Main"),
            PropertyDeclarationSyntax property => property.Initializer is null &&
                (!references.Contains(property.Identifier.ValueText) || property.AccessorList is { } list &&
                    list.Accessors.All(a => a.Body is null && a.ExpressionBody is null)),
            FieldDeclarationSyntax field => field.Declaration.Variables.All(v =>
                (v.Initializer is null || field.Modifiers.Any(SyntaxKind.ConstKeyword)) && !references.Contains(v.Identifier.ValueText)),
            _ => false
        };
    }

    private static string? ValidateActiveSampleRegion(SampleFence sample, string sourcePath, List<CSharpCommandLineArguments> compilations)
    {
        foreach (var compilation in compilations)
        {
            if (MatchesSource(sample, sourcePath, compilation.ParseOptions)) { return null; }
        }
        return "The displayed source region contains code excluded by conditional compilation for the selected framework/configuration. Select an active excerpt or validate the matching framework/configuration; a successful containing-project build does not compile this region.";
    }

    internal static string ExtractSampleDiagnostics(ProcessResult result, SampleWorker worker)
    {
        var output = result.StdOut + result.StdErr;
        var relevant = output
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Where(line => line.Contains(worker.ProjectPath, StringComparison.OrdinalIgnoreCase) ||
                           line.Contains(worker.SourcePath, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        var diagnostics = relevant.Count > 0 ? string.Join(Environment.NewLine, relevant) : output;
        return AddSampleCompileHints(diagnostics);
    }

    internal static string AddSampleCompileHints(string diagnostics)
    {
        var hints = new List<string>();
        foreach (Match match in Regex.Matches(diagnostics,
                     @"CS1061: .*?definition for '([^']+)' and no accessible extension method",
                     RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(5)))
        {
            var method = match.Groups[1].Value;
            if (IsLinqExtensionMethod(method))
            {
                hints.Add($"Hint: CS1061 for LINQ method `{method}` usually means the sample is missing `using System.Linq;`.");
            }
            else if (string.Equals(method, "AddJob", StringComparison.Ordinal))
            {
                hints.Add("Hint: CS1061 for BenchmarkDotNet `AddJob` usually means the sample is missing `using BenchmarkDotNet.Configs;`, which brings the extension method into scope.");
            }
            else
            {
                hints.Add($"Hint: CS1061 can mean the sample is missing the namespace that defines extension method `{method}`. Add the source-backed `using` directive for that extension method, then rerun `dnx Codebelt.Agentic.Cli --yes -- docfx --validate-samples`.");
            }
        }

        if (hints.Count == 0)
        {
            return diagnostics;
        }

        return diagnostics + Environment.NewLine + string.Join(Environment.NewLine, hints.Distinct(StringComparer.Ordinal));
    }

    private static bool IsLinqExtensionMethod(string method)
    {
        return method is "Aggregate" or "All" or "Any" or "Append" or "Average" or "Cast" or "Concat" or
            "Contains" or "Count" or "DefaultIfEmpty" or "Distinct" or "ElementAt" or "Except" or
            "First" or "FirstOrDefault" or "GroupBy" or "GroupJoin" or "Intersect" or "Join" or
            "Last" or "LastOrDefault" or "LongCount" or "Max" or "Min" or "OfType" or "OrderBy" or
            "OrderByDescending" or "Prepend" or "Reverse" or "Select" or "SelectMany" or "SequenceEqual" or
            "Single" or "SingleOrDefault" or "Skip" or "SkipLast" or "SkipWhile" or "Sum" or "Take" or
            "TakeLast" or "TakeWhile" or "ThenBy" or "ThenByDescending" or "ToArray" or "ToDictionary" or
            "ToHashSet" or "ToList" or "ToLookup" or "Union" or "Where" or "Zip";
    }

    internal static ApprovedSkipEntry? FindApprovedSkipEntry(ValidationWorkspace ws, SampleFence sample, SampleOwnerInfo owner,
        SkipMarkerInfo skip)
    {
        return ws.SkipAllowlistEntries.FirstOrDefault(entry =>
            string.Equals(entry.DiagnosticCode, "SAMPLE_COMPILE_FAILED", StringComparison.OrdinalIgnoreCase) &&
            PathsEqual(entry.FullFilePath, sample.File) &&
            (entry.Uid is null || string.Equals(entry.Uid, owner.Uid, StringComparison.Ordinal)) &&
            (entry.Symbol is null || string.Equals(entry.Symbol, owner.Symbol, StringComparison.Ordinal)) &&
            string.Equals(NormalizeSkipReason(entry.Reason), NormalizeSkipReason(skip.Reason), StringComparison.Ordinal));
    }

    internal static bool SkipMarkerExistedBeforeRun(ValidationWorkspace ws, SampleFence sample, DocfxProcessRunner processRunner)
    {
        var fullPath = Path.GetFullPath(sample.File);
        if (!ws.PreExistingSkipFencesByFile.TryGetValue(fullPath, out var preExisting))
        {
            // Reconcile the whole file once, so the outcome never depends on validation scope or visiting order.
            var current = ExtractFences(fullPath, ws.ReadMarkdown(fullPath))
                .Select(fence => (Fence: fence, Marker: FindSkip(fence.Code)))
                .Where(item => item.Marker.Found)
                .Select(item => new BaselineSkipMarker(item.Fence.FenceIndex, item.Marker.Text, NormalizeSkipReason(item.Marker.Reason),
                    ResolveSampleOwner(ws, item.Fence).Uid, string.Empty))
                .ToList();
            preExisting = ReconcileSkipMarkers(GetBaselineSkipMarkers(ws, fullPath, processRunner), current);
            ws.PreExistingSkipFencesByFile[fullPath] = preExisting;
        }

        return preExisting.Contains(sample.FenceIndex);
    }

    // Pairs current markers with historical markers one-to-one. Augmenting paths maximize the markers that
    // survive, so a moved fence can still claim its marker, but no historical marker approves two fences.
    // Exact-position matches are seeded before any moved marker is placed, so a newly introduced identical
    // fence cannot take an unchanged fence's approval. Candidates prefer the same fence index, then the
    // same owner, then the earliest historical position.
    internal static HashSet<int> ReconcileSkipMarkers(List<BaselineSkipMarker> baseline, List<BaselineSkipMarker> current)
    {
        var candidates = current.Select(marker => Enumerable.Range(0, baseline.Count)
                .Where(i => string.Equals(baseline[i].MarkerText, marker.MarkerText, StringComparison.Ordinal) &&
                            string.Equals(baseline[i].Reason, marker.Reason, StringComparison.Ordinal) &&
                            (marker.Uid is null || baseline[i].Uid is null || string.Equals(baseline[i].Uid, marker.Uid, StringComparison.Ordinal)))
                .OrderBy(i =>
                {
                    if (baseline[i].FenceIndex == marker.FenceIndex)
                    {
                        return 0;
                    }

                    return string.Equals(baseline[i].Uid, marker.Uid, StringComparison.Ordinal) ? 1 : 2;
                })
                .ThenBy(i => baseline[i].FenceIndex)
                .ToList())
            .ToList();
        var claimedBy = Enumerable.Repeat(-1, baseline.Count).ToArray();

        bool Claim(int marker, bool[] visited)
        {
            foreach (var candidate in candidates[marker])
            {
                if (visited[candidate]) { continue; }
                visited[candidate] = true;
                if (claimedBy[candidate] < 0 || Claim(claimedBy[candidate], visited))
                {
                    claimedBy[candidate] = marker;
                    return true;
                }
            }
            return false;
        }

        // Seed every compatible exact-position match first. Augmenting paths only ever re-route matched markers,
        // never unmatch them, so an unchanged fence keeps its approval regardless of the order markers appear in.
        for (var marker = 0; marker < current.Count; marker++)
        {
            if (candidates[marker].Count > 0 && baseline[candidates[marker][0]].FenceIndex == current[marker].FenceIndex)
            {
                claimedBy[candidates[marker][0]] = marker;
            }
        }

        for (var marker = 0; marker < current.Count; marker++)
        {
            if (Array.IndexOf(claimedBy, marker) < 0)
            {
                Claim(marker, new bool[baseline.Count]);
            }
        }

        return claimedBy.Where(marker => marker >= 0).Select(marker => current[marker].FenceIndex).ToHashSet();
    }

    private static List<BaselineSkipMarker> GetBaselineSkipMarkers(ValidationWorkspace ws, string file,
        DocfxProcessRunner processRunner)
    {
        var fullPath = Path.GetFullPath(file);
        if (ws.BaselineSkipMarkersByFile.TryGetValue(fullPath, out var cached))
        {
            return cached;
        }

        var relativePath = Path.GetRelativePath(ws.RepoRoot, fullPath).Replace('\\', '/');
        var baseline = processRunner.Run("git", $"show \"HEAD:{relativePath}\"", ws.RepoRoot, permission: ProcessPermission.Git);
        if (baseline.ExitCode != 0 || string.IsNullOrWhiteSpace(baseline.StdOut))
        {
            cached = new List<BaselineSkipMarker>();
            ws.BaselineSkipMarkersByFile[fullPath] = cached;
            return cached;
        }

        var sections = ExtractOverwriteSections(fullPath, baseline.StdOut);
        cached = ExtractFences(fullPath, baseline.StdOut)
            .Select(fence =>
            {
                var marker = FindSkip(fence.Code);
                if (!marker.Found)
                {
                    return null;
                }

                var owner = ResolveSampleOwner(sections, fence);
                return new BaselineSkipMarker(fence.FenceIndex, marker.Text, NormalizeSkipReason(marker.Reason), owner.Uid, owner.Symbol);
            })
            .Where(marker => marker is not null)
            .Cast<BaselineSkipMarker>()
            .ToList();

        ws.BaselineSkipMarkersByFile[fullPath] = cached;
        return cached;
    }

    public static List<ApprovedSkipEntry> LoadApprovedSkipEntries(string repoRoot, string docfxWorkspace, Report report)
    {
        var path = Path.Combine(docfxWorkspace, SkipAllowlistFileName);
        report.SkipAllowlistPath = File.Exists(path) ? Rel(repoRoot, path) : null;
        if (!File.Exists(path))
        {
            return new List<ApprovedSkipEntry>();
        }

        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path), new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip
            });

            if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                !doc.RootElement.TryGetProperty("entries", out var entriesElement) ||
                entriesElement.ValueKind != JsonValueKind.Array)
            {
                report.Errors.Add(new Diagnostic("SKIP_ALLOWLIST_INVALID", Rel(repoRoot, path), null,
                    $"'{SkipAllowlistFileName}' must be a JSON object with an 'entries' array."));
                return new List<ApprovedSkipEntry>();
            }

            var entries = new List<ApprovedSkipEntry>();
            foreach (var entryElement in entriesElement.EnumerateArray())
            {
                if (!TryReadAllowlistEntry(repoRoot, entryElement, out var entry, out var error))
                {
                    report.Errors.Add(new Diagnostic("SKIP_ALLOWLIST_INVALID", Rel(repoRoot, path), null, error ?? "Invalid allowlist entry."));
                    continue;
                }

                entries.Add(entry!);
            }

            return entries;
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            report.Errors.Add(new Diagnostic("SKIP_ALLOWLIST_INVALID", Rel(repoRoot, path), null,
                $"Unable to parse '{SkipAllowlistFileName}': {ex.Message}"));
            return new List<ApprovedSkipEntry>();
        }
    }

    private static bool TryReadAllowlistEntry(string repoRoot, JsonElement entryElement,
        out ApprovedSkipEntry? entry, out string? error)
    {
        entry = null;
        error = null;
        if (entryElement.ValueKind != JsonValueKind.Object)
        {
            error = $"Entries in '{SkipAllowlistFileName}' must be JSON objects.";
            return false;
        }

        var diagnosticCode = ReadRequiredJsonString(entryElement, "diagnosticCode");
        var filePath = ReadRequiredJsonString(entryElement, "filePath");
        var uid = ReadOptionalJsonString(entryElement, "uid");
        var symbol = ReadOptionalJsonString(entryElement, "symbol");
        var reason = ReadRequiredJsonString(entryElement, "reason");
        var approval = ReadRequiredJsonString(entryElement, "approval");
        var lifetime = ReadRequiredJsonString(entryElement, "lifetime");

        if (string.IsNullOrWhiteSpace(diagnosticCode) ||
            string.IsNullOrWhiteSpace(filePath) ||
            string.IsNullOrWhiteSpace(reason) ||
            string.IsNullOrWhiteSpace(approval) ||
            string.IsNullOrWhiteSpace(lifetime))
        {
            error = $"Each '{SkipAllowlistFileName}' entry must include diagnosticCode, filePath, reason, approval, and lifetime.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(uid) && string.IsNullOrWhiteSpace(symbol))
        {
            error = $"Each '{SkipAllowlistFileName}' entry must include either uid or symbol.";
            return false;
        }

        if (!string.Equals(lifetime, "temporary", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(lifetime, "permanent", StringComparison.OrdinalIgnoreCase))
        {
            error = $"'{SkipAllowlistFileName}' entry lifetime must be 'temporary' or 'permanent'.";
            return false;
        }

        var fullFilePath = Path.GetFullPath(Path.Combine(repoRoot, filePath));
        entry = new ApprovedSkipEntry(
            diagnosticCode,
            filePath,
            fullFilePath,
            string.IsNullOrWhiteSpace(uid) ? null : uid,
            string.IsNullOrWhiteSpace(symbol) ? null : symbol,
            reason,
            approval,
            lifetime.ToLowerInvariant());
        return true;
    }

    private static string? ReadOptionalJsonString(JsonElement element, string propertyName)
    {
        return element.TryGetProperty(propertyName, out var property) && property.ValueKind == JsonValueKind.String
            ? property.GetString()
            : null;
    }

    private static string ReadRequiredJsonString(JsonElement element, string propertyName)
    {
        return element.TryGetProperty(propertyName, out var property) && property.ValueKind == JsonValueKind.String
            ? property.GetString() ?? string.Empty
            : string.Empty;
    }

    internal sealed record SampleWorker(
        int OriginalIndex,
        string Directory,
        string ProjectPath,
        string SourcePath,
        string AssemblyName,
        bool ProjectContext = false);

    internal sealed record SampleReferenceSet(
        string Kind,
        bool IsPackageMode,
        List<string> Items,
        List<ProjectInfo> ProjectReferences,
        List<(string Id, string Version)> PackageReferences);

    private sealed record SampleCompileResult(bool Ok, string Diagnostics, int ExitCode);

    internal sealed class SampleProjectBuildEvidence(string project, string framework, string configuration)
    {
        public string Project { get; } = project;
        public string Framework { get; } = framework;
        public string Configuration { get; } = configuration;
        public bool? Succeeded { get; set; }
        public List<CSharpCommandLineArguments> Compilations { get; } = new();
        public List<string> Errors { get; } = new();
    }
}
