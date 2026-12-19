using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxBehavioralEvidence;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxConfigLayout;

namespace Codebelt.Agentic.Cli.DotnetDocfxDigest;

internal static class DocfxScopeReporting
{
    public static ScopeReport BuildScopeReport(ScopePlan scope, Options options, List<ProjectPacket> packets,
        List<MetadataGroupInfo> groups, GitState gitState, List<SkippedFamily> families, string repoRoot, Report report)
    {
        string RelPath(string abs) => Rel(repoRoot, abs);

        var diagnosticsByNamespace = report.Errors
            .Where(e => e.Namespace is not null)
            .GroupBy(e => e.Namespace!, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);

        string repairScopeLabel;
        if (scope.HasUidScope)
        {
            repairScopeLabel = "uid-scoped";
        }
        else if (scope.Mode == "dry-run")
        {
            repairScopeLabel = "dry-run";
        }
        else if (scope.ScopeRestricted)
        {
            repairScopeLabel = "project-scoped";
        }
        else
        {
            repairScopeLabel = "repository";
        }

        var scopeReport = new ScopeReport
        {
            Mode = scope.Mode,
            ScopeKind = scope.ScopeKind,
            Seed = scope.Seed,
            ScopeState = scope.ScopeState,
            SelectedProjects = packets.Where(p => p.Selected).Select(p => RelPath(p.NormalizedPath)).OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList(),
            SelectedUids = scope.HasUidScope ? scope.CanonicalSelectors.ToList() : null,
            SelectedExamples = scope.SelectedExampleIds.Count > 0
                ? scope.SelectedExampleIds.OrderBy(id => id, StringComparer.Ordinal).ToList()
                : null,
            SharedValidation = new SharedValidationScopeReport
            {
                ApiDiscovery = "repository",
                DependencyBuild = options.BuildApiModel ? "repository" : "none",
                DocfxCrossReferenceValidation = options.VerifyDocfxBuild ? "repository" : "markdown-xref-only",
                SampleCompilation = options.ValidateSamples ? repairScopeLabel : "none",
                BehavioralReview = options.RequiresBehavioralReview ? repairScopeLabel : "none"
            }
        };

        foreach (var group in groups)
        {
            var selected = packets.FirstOrDefault(p => p.Selected && p.MetadataGroupIds.Contains(group.Id, StringComparer.Ordinal));
            scopeReport.MetadataGroups.Add(new MetadataGroupReport
            {
                Id = group.Id,
                MetadataIndex = group.MetadataIndex,
                Dest = group.Dest,
                Projects = group.ProjectPaths.Select(RelPath).OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList(),
                SelectedProject = selected is null ? null : RelPath(selected.NormalizedPath)
            });
        }

        foreach (var packet in packets)
        {
            var counts = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var ns in packet.Namespaces)
            {
                if (diagnosticsByNamespace.TryGetValue(ns, out var diags))
                {
                    foreach (var d in diags)
                    {
                        counts[d.Code] = counts.GetValueOrDefault(d.Code) + 1;
                    }
                }
            }

            scopeReport.Packets.Add(new PacketReport
            {
                Project = RelPath(packet.NormalizedPath),
                AssemblyName = packet.Project.AssemblyName,
                PackageId = packet.Project.PackageId,
                MetadataGroups = packet.MetadataGroupIds.OrderBy(g => g, StringComparer.Ordinal).ToList(),
                Namespaces = packet.Namespaces.OrderBy(n => n, StringComparer.Ordinal).ToList(),
                SharedNamespaces = packet.SharedNamespaces.OrderBy(n => n, StringComparer.Ordinal).ToList(),
                TypeTargets = packet.Targets.Count(t => t.Kind == ApiTargetKind.Type),
                ExtensionTargets = packet.Targets.Count(t => t.Kind == ApiTargetKind.ExtensionMethod),
                OverwritePaths = packet.OverwritePaths,
                ReviewPaths = packet.Namespaces
                    .Select(ns => RelPath(Path.Combine(Path.GetDirectoryName(report.DocfxPath!)!, "api", "namespaces", ns + ".md")))
                    .Concat(packet.Targets.Where(t => t.Kind == ApiTargetKind.Type)
                        .Select(t => RelPath(Path.Combine(Path.GetDirectoryName(report.DocfxPath!)!, "api", "types", t.Uid + ".md"))))
                    .Concat(packet.OverwritePaths)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                    .ToList(),
                DirtyRelatedPaths = packet.DirtyRelatedPaths,
                Dirty = packet.Dirty,
                Selected = packet.Selected,
                DiagnosticCounts = counts
            });
        }

        foreach (var skipped in packets.Where(p => !p.Selected))
        {
            string reason;
            if (skipped.Dirty)
            {
                reason = "dirty-related-paths";
            }
            else
            {
                reason = scope.Mode == "full" ? "n/a" : "not-selected";
            }

            scopeReport.SkippedProjects.Add(new SkippedProjectReport
            {
                Project = RelPath(skipped.NormalizedPath),
                Reason = reason,
                ConflictingPaths = skipped.DirtyRelatedPaths
            });
        }

        foreach (var family in families)
        {
            scopeReport.SkippedFamilies.Add(new SkippedFamilyReport
            {
                FamilyId = family.FamilyId,
                NamespaceUid = family.NamespaceUid,
                AnchorUid = family.AnchorUid,
                CoveredUids = family.CoveredUids,
                Rationale = family.Rationale,
                Valid = family.Valid
            });
        }

        scopeReport.Dirty = new GitStateReport
        {
            Available = gitState.Available,
            Staged = gitState.Staged.Select(RelPath).OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList(),
            Unstaged = gitState.Unstaged.Select(RelPath).OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList(),
            Renamed = gitState.Renamed.Select(RelPath).OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList(),
            Deleted = gitState.Deleted.Select(RelPath).OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList(),
            Untracked = gitState.Untracked.Select(RelPath).OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList()
        };

        if (scope.Mode == "dry-run")
        {
            var projectArgs = string.Join(" ", scopeReport.SelectedProjects.Select(p => $"--project {p}"));
            scopeReport.ReproduceCommand = scope.Seed is not null
                ? $"dnx Codebelt.Agentic.Cli --yes -- docfx --repo-root <root> --dry-run --seed {scope.Seed}"
                : $"dnx Codebelt.Agentic.Cli --yes -- docfx --repo-root <root> --dry-run {projectArgs}".TrimEnd();
        }

        return scopeReport;
    }

    public static void WriteProjectManifest(string path, string repoRoot, string docfxPath, ScopeReport scope,
        string apiModelSource, Report report, JsonSerializerOptions jsonOptions)
    {
        var manifest = new
        {
            schemaVersion = 2,
            repoRoot = ".",
            docfxPath = Rel(repoRoot, docfxPath),
            apiModelSource,
            runMode = scope.Mode,
            seed = scope.Seed,
            scopeState = scope.ScopeState,
            selectedUids = scope.SelectedUids is { Count: > 0 } ? scope.SelectedUids : null,
            metadataGroups = scope.MetadataGroups,
            packets = scope.Packets,
            dirty = scope.Dirty,
            skippedFamilies = scope.SkippedFamilies
        };

        var json = JsonSerializer.Serialize(manifest, jsonOptions);
        var full = Path.GetFullPath(path, repoRoot);
        var dir = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
        {
            Directory.CreateDirectory(dir);
        }

        File.WriteAllText(full, json, new UTF8Encoding(false));
        report.ProjectManifestPath = Rel(repoRoot, full);
        var reviewFull = Path.Combine(Path.GetDirectoryName(full) ?? repoRoot,
            Path.GetFileNameWithoutExtension(full) + ".review.json");
        if (!File.Exists(reviewFull))
        {
            var reviewTemplate = new
            {
                schemaVersion = 1,
                pages = scope.Packets
                    .Where(packet => packet.Selected)
                    .SelectMany(packet => packet.ReviewPaths)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(reviewPath => reviewPath, StringComparer.OrdinalIgnoreCase)
                    .Select(reviewPath => new
                    {
                        path = reviewPath,
                        evidence = string.Empty,
                        purpose = string.Empty,
                        observableOutcome = string.Empty,
                        patternComparison = string.Empty
                    })
            };
            File.WriteAllText(reviewFull, JsonSerializer.Serialize(reviewTemplate, jsonOptions), new UTF8Encoding(false));
        }

        report.ReviewReportPath = Rel(repoRoot, reviewFull);
        scope.ResumeCommand =
            $"dnx Codebelt.Agentic.Cli --yes -- docfx --repo-root <root> --resume-project-manifest \"{full}\" --review-report \"{reviewFull}\" --build-api-model --validate-samples --verify-docfx-build --json";
    }

    public static void ValidateChangedPageReview(string? path, string repoRoot, List<ProjectPacket> packets,
        GitState gitState, ScopePlan scope, Report report)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            report.Errors.Add(new Diagnostic("REVIEW_REPORT_MISSING", null, null,
                "Resumed project authoring requires --review-report <path>. Complete the template emitted beside the project manifest so every changed page is reviewed before scoped completion."));
            return;
        }

        var full = Path.GetFullPath(path, repoRoot);
        if (!File.Exists(full))
        {
            report.Errors.Add(new Diagnostic("REVIEW_REPORT_MISSING", Rel(repoRoot, full), null,
                "The changed-page review report does not exist."));
            return;
        }

        var expected = packets.Where(packet => packet.Selected)
            .SelectMany(packet => packet.Namespaces.Select(ns => Path.Combine(Path.GetDirectoryName(report.DocfxPath!)!, "api", "namespaces", ns + ".md"))
                .Concat(packet.Targets.Where(t => t.Kind == ApiTargetKind.Type)
                    .Select(t => Path.Combine(Path.GetDirectoryName(report.DocfxPath!)!, "api", "types", t.Uid + ".md")))
                .Concat(packet.OverwritePaths.Select(rel => Path.Combine(repoRoot, rel))))
            .Select(Path.GetFullPath)
            .Where(candidate => !scope.HasUidScope || scope.SelectedOverwriteFiles.Contains(candidate))
            .Where(candidate => File.Exists(candidate) && gitState.AllDirty.Contains(candidate))
            .Select(candidate => Rel(repoRoot, candidate))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(candidate => candidate, StringComparer.OrdinalIgnoreCase)
            .ToList();

        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(full), new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip
            });
            if (!doc.RootElement.TryGetProperty("schemaVersion", out var schema) || schema.GetInt32() != 1 ||
                !doc.RootElement.TryGetProperty("pages", out var pages) || pages.ValueKind != JsonValueKind.Array)
            {
                report.Errors.Add(new Diagnostic("REVIEW_REPORT_INVALID", Rel(repoRoot, full), null,
                    "The review report must use schemaVersion 1 and contain a pages array."));
                return;
            }

            var reviewed = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
            foreach (var page in pages.EnumerateArray())
            {
                var reviewPath = ReadJsonString(page, "path");
                if (!string.IsNullOrWhiteSpace(reviewPath))
                {
                    reviewed[NormalizeDocfxPath(reviewPath)] = page;
                }
            }

            foreach (var expectedPath in expected)
            {
                if (!reviewed.TryGetValue(NormalizeDocfxPath(expectedPath), out var page))
                {
                    report.Errors.Add(new Diagnostic("REVIEW_REPORT_INCOMPLETE", expectedPath, null,
                        "The changed page is missing from the review report."));
                    continue;
                }

                var fields = new[]
                {
                    (Name: "evidence", Minimum: 5),
                    (Name: "purpose", Minimum: 20),
                    (Name: "observableOutcome", Minimum: 10),
                    (Name: "patternComparison", Minimum: 20)
                };
                foreach (var field in fields)
                {
                    var value = ReadJsonString(page, field.Name);
                    if (string.IsNullOrWhiteSpace(value) || value.Trim().Length < field.Minimum ||
                        Regex.IsMatch(value, @"(?i)^(?:todo|tbd|n/?a|none|same as above|looks good)[.!]?$", RegexOptions.None, TimeSpan.FromSeconds(5)))
                    {
                        report.Errors.Add(new Diagnostic("REVIEW_REPORT_INCOMPLETE", expectedPath, null,
                            $"Review field '{field.Name}' must contain page-specific evidence or analysis (minimum {field.Minimum} characters)."));
                    }
                }
            }

            report.ReviewReportPath = Rel(repoRoot, full);
        }
        catch (Exception ex) when (ex is IOException or JsonException or InvalidOperationException)
        {
            report.Errors.Add(new Diagnostic("REVIEW_REPORT_INVALID", Rel(repoRoot, full), null,
                $"Unable to read the changed-page review report: {ex.Message}"));
        }
    }
}
