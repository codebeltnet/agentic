using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Agentic.Evals;

/// <summary>
/// The physical OpenCode projection: a per-execution copy of the prepared arm outside the prepared run and its
/// source-repository ancestry, so OpenCode's upward project discovery can never reach the source checkout.
/// </summary>
internal sealed partial class OpenCodeEvalRunner
{
    internal sealed record Projection(
        string Root,
        string Parent,
        string? SourceRepositoryRoot,
        Inputs Inputs,
        string LogicalWorkingDirectory,
        string PhysicalWorkingDirectory,
        string PhysicalHomeDirectory,
        string? PhysicalSkillDirectory,
        string? PhysicalSkillHash,
        IReadOnlyList<string> LogicalRepositoryFiles,
        IReadOnlyList<string> ExcludedRepositoryFiles,
        IReadOnlyList<string> RunnerInjectedRepositoryFiles,
        double SetupDurationSeconds);

    /// <summary>
    /// The checkout whose ancestry must not become an execution root: the one holding the prepared run, or, for a
    /// package relocated outside any checkout, the one holding this runner.
    /// </summary>
    internal static string? GetSourceRepositoryRoot(string runRoot)
    {
        foreach (var start in new[] { runRoot, AppContext.BaseDirectory })
        {
            if (string.IsNullOrWhiteSpace(start)) continue;
            for (var current = new DirectoryInfo(Path.GetFullPath(start)); current is not null; current = current.Parent)
            {
                var marker = Path.Combine(current.FullName, ".git");
                if (Directory.Exists(marker) || File.Exists(marker)) return current.FullName;
            }
        }

        return null;
    }

    internal static (string Path, string? SourceRepositoryRoot) GetProjectionBase(Inputs inputs)
    {
        var source = GetSourceRepositoryRoot(inputs.Run.RunRoot);
        var candidates = new List<string> { Path.GetFullPath(Path.GetTempPath()) };
        foreach (var folder in new[] { Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolder.CommonApplicationData })
        {
            var path = Environment.GetFolderPath(folder);
            if (!string.IsNullOrWhiteSpace(path)) candidates.Add(Path.GetFullPath(path));
        }

        foreach (var candidate in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (source is not null && EvalPaths.IsPathInside(source, candidate)) continue;
            if (EvalPaths.IsPathInside(inputs.Run.RunRoot, candidate)) continue;
            return (candidate, source);
        }

        throw new InvalidOperationException("OpenCode could not select a physical projection parent outside the prepared run and its source-repository ancestry.");
    }

    internal static (string Root, string Parent, string? SourceRepositoryRoot) GetProjectionPlan(Inputs inputs)
    {
        var (parent, source) = GetProjectionBase(inputs);
        var root = Path.GetFullPath(Path.Combine(parent, "agentic-opencode-projection-" + Guid.NewGuid().ToString("N")));
        if (source is not null && EvalPaths.IsPathInside(source, root)) throw new InvalidOperationException("OpenCode physical projection unexpectedly resolved under the source repository ancestry.");
        if (EvalPaths.IsPathInside(inputs.Run.RunRoot, root)) throw new InvalidOperationException("OpenCode physical projection unexpectedly resolved under the logical arm root.");
        return (root, parent, source);
    }

    private static readonly EnumerationOptions AllEntries = new() { RecurseSubdirectories = true, AttributesToSkip = 0 };

    private static void AssertProjectionSource(string path)
    {
        if (!Directory.Exists(path)) return;
        var root = new DirectoryInfo(path);
        var link = root.Attributes.HasFlag(FileAttributes.ReparsePoint)
            ? root
            : root.EnumerateFileSystemInfos("*", AllEntries).FirstOrDefault(entry => entry.Attributes.HasFlag(FileAttributes.ReparsePoint));
        if (link is not null) throw new InvalidOperationException($"OpenCode physical projection refuses reparse-point input '{link.FullName}'.");
    }

    private static void CopyProjectionDirectory(string source, string destination, IReadOnlyCollection<string>? excludeRelativePaths = null)
    {
        Directory.CreateDirectory(destination);
        if (!Directory.Exists(source)) return;
        AssertProjectionSource(source);
        var excluded = (excludeRelativePaths ?? []).Select(e => e.Replace('\\', '/').Trim('/')).Where(e => e.Length > 0).ToList();
        foreach (var entry in new DirectoryInfo(source).EnumerateFileSystemInfos("*", AllEntries))
        {
            var relative = Path.GetRelativePath(source, entry.FullName).Replace('\\', '/');
            if (excluded.Any(e => e.Equals(relative, StringComparison.OrdinalIgnoreCase) || relative.StartsWith(e + "/", StringComparison.OrdinalIgnoreCase))) continue;
            var target = Path.Combine(destination, relative.Replace('/', Path.DirectorySeparatorChar));
            if (entry is DirectoryInfo)
            {
                Directory.CreateDirectory(target);
            }
            else
            {
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(entry.FullName, target, overwrite: true);
            }
        }
    }

    internal static List<string> GetFileSet(string root) =>
        !Directory.Exists(root) ? [] : [.. Directory.EnumerateFiles(root, "*", AllEntries).Select(f => Path.GetRelativePath(root, f).Replace('\\', '/')).Order(StringComparer.Ordinal)];

    private static string RelativeTo(string basePath, string path) => Path.GetRelativePath(basePath, path).Replace('\\', '/');

    /// <summary>The logical interaction sidecar and turn sources: parent-owned data that is never projected.</summary>
    private static List<string> GetLogicalInteractionFiles(ResolvedRunContract run)
    {
        var files = new List<string>();
        if (run.InteractionPath is not null) files.Add(run.InteractionPath);
        foreach (var turn in J.Items(run.Interaction?["turns"]))
        {
            var source = J.Str(turn?["source"]);
            if (!string.IsNullOrWhiteSpace(source)) files.Add(EvalPaths.ResolveContainedPath(run.RunRoot, source, "interaction turn source", "File"));
        }

        return [.. files.Distinct(StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>Where a logical repository or home file would land in the projection, or null for other files.</summary>
    private static string? MapToPhysical(ResolvedRunContract logical, Projection projection, string logicalPath)
    {
        if (EvalPaths.IsPathInside(logical.WorkingDirectoryPath, logicalPath)) return Path.Combine(projection.PhysicalWorkingDirectory, Path.GetRelativePath(logical.WorkingDirectoryPath, logicalPath));
        if (EvalPaths.IsPathInside(logical.HomeDirectoryPath, logicalPath)) return Path.Combine(projection.PhysicalHomeDirectory, Path.GetRelativePath(logical.HomeDirectoryPath, logicalPath));
        return null;
    }

    internal static Projection CreateProjection(Inputs inputs)
    {
        var started = DateTime.UtcNow;
        var run = inputs.Run;
        var plan = GetProjectionPlan(inputs);
        Directory.CreateDirectory(plan.Root);
        try
        {
            var physicalPrompt = Path.Combine(plan.Root, "prompt.md");
            File.WriteAllBytes(physicalPrompt, run.PromptBytes);
            var physicalRepo = Path.Combine(plan.Root, "repo");
            var physicalHome = Path.Combine(plan.Root, "home");

            // Scripted interaction inputs are read into memory by the runner immediately before each turn and are never part
            // of the physical projection, so a later turn (or its source file) cannot be discovered early.
            var excludedRepository = new List<string>();
            var excludedHome = new List<string>();
            foreach (var file in GetLogicalInteractionFiles(run))
            {
                if (EvalPaths.IsPathInside(run.WorkingDirectoryPath, file)) excludedRepository.Add(RelativeTo(run.WorkingDirectoryPath, file));
                else if (EvalPaths.IsPathInside(run.HomeDirectoryPath, file)) excludedHome.Add(RelativeTo(run.HomeDirectoryPath, file));
            }

            CopyProjectionDirectory(run.WorkingDirectoryPath, physicalRepo, excludedRepository);
            CopyProjectionDirectory(run.HomeDirectoryPath, physicalHome, excludedHome);
            var dependencies = Path.Combine(run.RunRoot, "dependencies");
            if (Directory.Exists(dependencies)) CopyProjectionDirectory(dependencies, Path.Combine(plan.Root, "dependencies"));

            string? physicalSkill = null;
            string? physicalSkillHash = null;
            var injected = new List<string>();
            if (run.CandidateSkillExposed)
            {
                // OpenCode's native discovery surface is the project-local .opencode/skills/<name>/SKILL.md root. The source is
                // still the prepared run's staged skill directory; only the target changes so OpenCode itself discovers it.
                var skillName = GetCandidateSkillName(run)!;
                physicalSkill = Path.Combine(physicalRepo, ".opencode", "skills", skillName);
                if (Directory.Exists(physicalSkill) || File.Exists(physicalSkill))
                {
                    throw new InvalidOperationException($"OpenCode physical repository already contains a native candidate skill at '{physicalSkill}'.");
                }

                CopyProjectionDirectory(run.SkillDirectoryPath!, physicalSkill);
                if (run.Contract["skillExposure"] is not null && !EvalPaths.IsPathInside(dependencies, run.SkillDirectoryPath!))
                {
                    CopyProjectionDirectory(run.SkillDirectoryPath!, Path.Combine(plan.Root, Path.GetRelativePath(run.RunRoot, run.SkillDirectoryPath!)));
                }

                physicalSkillHash = TreeHash(physicalSkill);
                if (physicalSkillHash != run.SkillHash) throw new InvalidOperationException("OpenCode physical candidate skill hash does not match the prepared run manifest.");
                injected.AddRange(GetFileSet(physicalSkill).Select(relative => $".opencode/skills/{skillName}/{relative}"));
            }

            var physicalRun = run with
            {
                RunRoot = plan.Root,
                PromptPath = physicalPrompt,
                WorkingDirectoryPath = physicalRepo,
                HomeDirectoryPath = physicalHome,
                SkillDirectoryPath = physicalSkill,
                InteractionPath = null,
            };
            return new Projection(plan.Root, plan.Parent, plan.SourceRepositoryRoot, new Inputs(physicalRun, inputs.Profile), run.WorkingDirectoryPath,
                physicalRepo, physicalHome, physicalSkill, physicalSkillHash, GetFileSet(run.WorkingDirectoryPath), excludedRepository, injected,
                Math.Round((DateTime.UtcNow - started).TotalSeconds, 3));
        }
        catch
        {
            try
            {
                if (Directory.Exists(plan.Root))
                {
                    EvalPaths.ClearReadOnlyAttributes(plan.Root);
                    Directory.Delete(plan.Root, recursive: true);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Best-effort rollback cleanup of the partially created projection directory before rethrowing.
            }

            throw;
        }
    }

    /// <summary>
    /// Copies task changes back to the logical repository. Deletes are limited to the original logical file set, and the
    /// runner-injected candidate skill and known OpenCode runtime-only files are never copied back.
    /// </summary>
    internal static void SyncProjectedRepository(Projection projection)
    {
        var logicalRepo = projection.LogicalWorkingDirectory;
        var physicalRepo = projection.PhysicalWorkingDirectory;
        AssertProjectionSource(physicalRepo);
        // Git marks its object files read-only, and Windows neither overwrites nor deletes such files.
        EvalPaths.ClearReadOnlyAttributes(logicalRepo);
        var initial = projection.LogicalRepositoryFiles.ToHashSet(StringComparer.Ordinal);
        var excluded = projection.ExcludedRepositoryFiles.ToHashSet(StringComparer.OrdinalIgnoreCase);
        bool Injected(string relative) => projection.RunnerInjectedRepositoryFiles.Any(i => i == relative || relative.StartsWith(i + "/", StringComparison.OrdinalIgnoreCase));
        bool RuntimeOnly(string relative) => !initial.Contains(relative)
            && (relative.StartsWith(".opencode/node_modules/", StringComparison.OrdinalIgnoreCase) || relative == ".opencode/.gitignore");
        string Physical(string relative) => Path.Combine(physicalRepo, relative.Replace('/', Path.DirectorySeparatorChar));
        string Logical(string relative) => Path.Combine(logicalRepo, relative.Replace('/', Path.DirectorySeparatorChar));

        foreach (var relative in projection.LogicalRepositoryFiles)
        {
            if (excluded.Contains(relative) || File.Exists(Physical(relative))) continue;
            if (File.Exists(Logical(relative))) File.Delete(Logical(relative));
        }

        foreach (var relative in GetFileSet(physicalRepo))
        {
            if (excluded.Contains(relative) || Injected(relative) || RuntimeOnly(relative)) continue;
            Directory.CreateDirectory(Path.GetDirectoryName(Logical(relative))!);
            File.Copy(Physical(relative), Logical(relative), overwrite: true);
        }
    }

    internal static void RemoveProjectedCandidateSkill(Projection projection)
    {
        if (string.IsNullOrWhiteSpace(projection.PhysicalSkillDirectory)) return;
        var physicalRepo = Path.GetFullPath(projection.PhysicalWorkingDirectory);
        var candidate = Path.GetFullPath(projection.PhysicalSkillDirectory);
        if (!EvalPaths.IsPathInside(physicalRepo, candidate))
        {
            throw new InvalidOperationException($"Refusing to remove an OpenCode projected candidate skill outside the physical repository: '{candidate}'.");
        }

        var relative = RelativeTo(physicalRepo, candidate);
        if (!NativeSkillRootPattern().IsMatch(relative))
        {
            throw new InvalidOperationException($"Refusing to remove an OpenCode projected candidate skill outside the native project skill root: '{relative}'.");
        }

        if (Directory.Exists(candidate)) Directory.Delete(candidate, recursive: true);
        var skillsRoot = Path.GetDirectoryName(candidate)!;
        foreach (var root in new[] { skillsRoot, Path.GetDirectoryName(skillsRoot)! })
        {
            if (Directory.Exists(root) && !Directory.EnumerateFileSystemEntries(root).Any()) Directory.Delete(root);
        }
    }

    internal static void RemoveProjection(Projection projection)
    {
        var root = Path.GetFullPath(projection.Root);
        if (!EvalPaths.IsPathInside(Path.GetFullPath(projection.Parent), root) || !ProjectionNamePattern().IsMatch(Path.GetFileName(root)))
        {
            throw new InvalidOperationException($"Refusing to remove an OpenCode projection outside its validated temporary parent: '{root}'.");
        }

        if (Directory.Exists(root))
        {
            EvalPaths.ClearReadOnlyAttributes(root);
            Directory.Delete(root, recursive: true);
        }
    }

    private static JsonObject CreateExecutionPaths(Inputs logical, Projection projection, IReadOnlyDictionary<string, string> environment, HomeIsolation? home)
    {
        var source = projection.SourceRepositoryRoot;
        return new JsonObject
        {
            ["logical_working_directory"] = logical.Run.WorkingDirectoryPath,
            ["logical_home_directory"] = logical.Run.HomeDirectoryPath,
            ["physical_working_directory"] = projection.PhysicalWorkingDirectory,
            ["physical_home_directory"] = projection.PhysicalHomeDirectory,
            ["physical_isolated_home"] = projection.PhysicalHomeDirectory,
            ["effective_runtime_home"] = home is null ? null : home.Runtime.Home ?? string.Empty,
            ["effective_runtime_home_source"] = home?.Runtime.Source ?? "unavailable",
            ["effective_opencode_config_root"] = environment.GetValueOrDefault("OPENCODE_CONFIG_DIR", string.Empty),
            ["physical_config_directory"] = environment.GetValueOrDefault("OPENCODE_CONFIG_DIR", string.Empty),
            ["physical_config_file"] = environment.GetValueOrDefault("OPENCODE_CONFIG", string.Empty),
            ["physical_run_root"] = projection.Root,
            ["physical_projection_root"] = projection.Root,
            ["physical_cwd_outside_source_repository"] = source is null || !EvalPaths.IsPathInside(source, projection.PhysicalWorkingDirectory),
            ["physical_home_outside_source_repository"] = source is null || !EvalPaths.IsPathInside(source, projection.PhysicalHomeDirectory),
            ["projection_cleanup"] = "pending",
        };
    }

    private static JsonObject CreateCandidateSkillExposure(Inputs logical, Projection projection, SkillRoots? skills)
    {
        var hidden = skills is null || skills.AmbientSkills.Count == 0;
        if (!logical.Run.CandidateSkillExposed)
        {
            return new JsonObject
            {
                ["status"] = "excluded", ["logical_staged"] = false, ["native_discovery_root"] = null, ["candidate_skill_name"] = null, ["physical_path"] = null,
                ["physical_tree_hash"] = null, ["prepared_tree_hash"] = null, ["hash_match"] = null, ["ambient_skill_roots_hidden"] = hidden,
            };
        }

        return new JsonObject
        {
            ["status"] = "supported",
            ["logical_staged"] = true,
            ["native_discovery_root"] = ".opencode/skills/<name>/SKILL.md",
            ["candidate_skill_name"] = GetCandidateSkillName(logical.Run),
            ["physical_path"] = projection.PhysicalSkillDirectory ?? string.Empty,
            ["physical_tree_hash"] = projection.PhysicalSkillHash ?? string.Empty,
            ["prepared_tree_hash"] = logical.Run.SkillHash ?? string.Empty,
            ["hash_match"] = (projection.PhysicalSkillHash ?? string.Empty) == (logical.Run.SkillHash ?? string.Empty),
            ["ambient_skill_roots_hidden"] = hidden,
        };
    }

    [GeneratedRegex(@"(?i)^\.opencode/skills/[^/]+$", RegexOptions.CultureInvariant)]
    private static partial Regex NativeSkillRootPattern();

    [GeneratedRegex("^agentic-opencode-projection-[0-9a-f-]+$", RegexOptions.CultureInvariant)]
    private static partial Regex ProjectionNamePattern();
}
