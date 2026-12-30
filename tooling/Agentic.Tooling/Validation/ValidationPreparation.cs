using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Agentic.Tooling.Diagnostics;
using Agentic.Tooling.Execution;
using Agentic.Tooling.Packaging;

namespace Agentic.Tooling.Validation;

/// <summary>Outcome of the single coordinated preparation phase of <c>validate-local</c>.</summary>
internal sealed record PreparationResult(
    string Status,
    double Seconds,
    string? Log,
    string? Version,
    IReadOnlyList<string> Targets,
    string? ManifestPath,
    string? Detail);

/// <summary>
/// Execution-scoped manifest of production and test build artifacts prepared and verified once by <c>validate-local</c>
/// before dispatching dependent validation suites. Suites check this manifest only for the current execution and fall back
/// to normal standalone builds whenever it is absent.
/// </summary>
internal sealed record PreparedValidationArtifacts(
    string Schema,
    string RepositoryRoot,
    string Configuration,
    string TargetFramework,
    string Version,
    string CliAssembly,
    string CliAssemblyHash,
    string SourceFingerprint,
    IReadOnlyList<string> PreparedTestProjects,
    IReadOnlyDictionary<string, string[]> RequiredProjectFiles)
{
    public const string ManifestSchema = "codebeltnet/agentic/prepared-artifacts/1";
    public const string EnvironmentVariable = "AGENTIC_PREPARED_ARTIFACTS";

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    private static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>
    /// Loads and verifies the execution-scoped manifest named by <see cref="EnvironmentVariable"/> when it applies to
    /// <paramref name="repositoryRoot"/>. Returns <see langword="null"/> for standalone suite runs or unrelated repositories.
    /// Throws <see cref="InvalidDataException"/> when a manifest for this repository is malformed or its artifacts are missing
    /// or incompatible.
    /// </summary>
    public static PreparedValidationArtifacts? TryLoadForCurrentRun(string repositoryRoot, string? expectedVersion = null, string? manifestPathOverride = null)
    {
        var manifestPath = manifestPathOverride ?? Environment.GetEnvironmentVariable(EnvironmentVariable);
        if (string.IsNullOrWhiteSpace(manifestPath))
        {
            return null;
        }

        if (!File.Exists(manifestPath))
        {
            throw new InvalidDataException($"Prepared validation artifacts manifest was not found at '{manifestPath}'.");
        }

        PreparedValidationArtifacts? manifest;
        try
        {
            manifest = JsonSerializer.Deserialize<PreparedValidationArtifacts>(File.ReadAllText(manifestPath, Encoding.UTF8), Json);
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException($"Prepared validation artifacts manifest '{manifestPath}' is invalid JSON: {exception.Message}", exception);
        }

        if (manifest is null || !string.Equals(manifest.Schema, ManifestSchema, StringComparison.Ordinal))
        {
            throw new InvalidDataException($"Prepared validation artifacts manifest '{manifestPath}' does not declare schema '{ManifestSchema}'.");
        }

        var normalizedRoot = NormalizePath(repositoryRoot);
        if (!string.Equals(NormalizePath(manifest.RepositoryRoot), normalizedRoot, PathComparison))
        {
            return null;
        }

        if (!string.Equals(manifest.Configuration, "Release", StringComparison.Ordinal) ||
            !string.Equals(manifest.TargetFramework, "net10.0", StringComparison.Ordinal))
        {
            throw new InvalidDataException($"Prepared validation artifacts require Release/net10.0 (got {manifest.Configuration}/{manifest.TargetFramework}).");
        }

        if (!string.IsNullOrWhiteSpace(expectedVersion) && !string.Equals(manifest.Version, expectedVersion, StringComparison.Ordinal))
        {
            throw new InvalidDataException($"Prepared validation artifacts were built for version '{manifest.Version}', not expected version '{expectedVersion}'.");
        }

        VerifyCliAssembly(manifest.CliAssembly, manifest.Version);

        // Development builds share version numbers, so only content ties the artifacts to this run and its sources.
        if (!string.Equals(HashFile(manifest.CliAssembly), manifest.CliAssemblyHash, StringComparison.Ordinal))
        {
            throw new InvalidDataException($"Prepared CLI assembly at '{manifest.CliAssembly}' was replaced after this run prepared it.");
        }

        if (!string.Equals(ContributorPackage.Fingerprint(repositoryRoot), manifest.SourceFingerprint, StringComparison.Ordinal))
        {
            throw new InvalidDataException("The CLI sources changed after this run prepared its artifacts; run the validation again.");
        }

        return manifest;
    }

    public bool CanReuseTestProject(string project)
    {
        if (!PreparedTestProjects.Contains(project, StringComparer.Ordinal))
        {
            return false;
        }

        if (!RequiredProjectFiles.TryGetValue(project, out var required) || required.Length == 0)
        {
            throw new InvalidDataException($"Prepared validation artifacts manifest lists '{project}' without verified output files.");
        }

        var missing = required.Where(path => !File.Exists(path)).ToArray();
        if (missing.Length > 0)
        {
            throw new InvalidDataException($"Prepared outputs for '{project}' are missing: {string.Join(", ", missing)}.");
        }

        return true;
    }

    internal static void VerifyCliAssembly(string cliAssembly, string expectedVersion)
    {
        if (!File.Exists(cliAssembly))
        {
            throw new InvalidDataException($"Prepared CLI assembly was not found at '{cliAssembly}'.");
        }

        var runtimeConfig = Path.Combine(Path.GetDirectoryName(cliAssembly)!, Path.GetFileNameWithoutExtension(cliAssembly) + ".runtimeconfig.json");
        if (!File.Exists(runtimeConfig))
        {
            throw new InvalidDataException($"Prepared CLI runtime config was not found at '{runtimeConfig}'.");
        }

        var actualVersion = FileVersionInfo.GetVersionInfo(cliAssembly).ProductVersion;
        if (!string.Equals(actualVersion, expectedVersion, StringComparison.Ordinal))
        {
            throw new InvalidDataException($"Prepared CLI assembly at '{cliAssembly}' reports version '{actualVersion ?? "<none>"}', expected '{expectedVersion}'.");
        }
    }

    internal static string HashFile(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

    internal static string NormalizePath(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    internal void WriteTo(string path) => AtomicFile.WriteAllText(path, JsonSerializer.Serialize(this, Json));
}

/// <summary>
/// Builds the repository artifacts required by a <c>validate-local</c> matrix once through MSBuild dependency resolution
/// so concurrent suites never race on shared build outputs (such as <c>Agentic.Tooling.FakeProcess</c>) and never
/// redundantly compile <c>Codebelt.Agentic.Cli</c> or rebuild the currently executing tooling host.
/// </summary>
internal static class ValidationPreparation
{
    private const string Configuration = "Release";
    private const string TargetFramework = "net10.0";
    internal const string ToolingInputsManifestFileName = "agentic-tooling.inputs.sha256";

    private static readonly string[] ToolingFakeExecutables =
    [
        "Agentic.Tooling.FakeProcess|agentic-fake-process",
        "Agentic.Tooling.FakeGitHub|gh",
        "Agentic.Tooling.FakeClaude|claude",
        "Agentic.Tooling.FakeCodex|codex",
        "Agentic.Tooling.FakeOpenCode|opencode",
    ];

    private static readonly string[] DocfxFakeExecutables =
    [
        "Agentic.Tooling.FakeProcess|agentic-fake-process",
    ];

    internal static IReadOnlyList<string> RequiredSolutionTargets(IReadOnlyList<SuiteEntry> matrix)
    {
        var needsTooling = matrix.Any(entry => entry.Suite == "Tooling");
        var needsDocfx = matrix.Any(entry => entry.Suite == "Docfx");
        if (!needsTooling && !needsDocfx)
        {
            return [];
        }

        var targets = new List<string>();
        if (needsTooling)
        {
            targets.Add(@"test\Agentic_Tooling_Tests");
        }

        if (needsDocfx)
        {
            targets.Add(@"test\Agentic_Tooling_Docfx_Tests");
        }

        return targets;
    }

    internal static bool IsRunningFromReleaseToolingHost(string repositoryRoot, string? executingAssemblyLocation = null)
    {
        var current = executingAssemblyLocation ?? typeof(ValidationPreparation).Assembly.Location;
        if (string.IsNullOrWhiteSpace(current))
        {
            return false;
        }

        var expected = Path.Combine(repositoryRoot, "tooling", "Agentic.Tooling", "bin", Configuration, TargetFramework, "agentic-tooling.dll");
        var comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return string.Equals(Path.GetFullPath(current), Path.GetFullPath(expected), comparison) && File.Exists(expected);
    }

    internal static (bool IsFresh, string? StaleReason) VerifyToolingHostFreshness(string repositoryRoot, string? executingAssemblyLocation = null)
    {
        var current = executingAssemblyLocation ?? typeof(ValidationPreparation).Assembly.Location;
        var outputDirectory = string.IsNullOrWhiteSpace(current) ? null : Path.GetDirectoryName(Path.GetFullPath(current));
        if (string.IsNullOrWhiteSpace(outputDirectory))
        {
            return (false, "unable to locate the running tooling host output directory");
        }

        var manifestPath = Path.Combine(outputDirectory, ToolingInputsManifestFileName);
        if (!File.Exists(manifestPath))
        {
            return (false, $"missing '{ToolingInputsManifestFileName}' beside the running tooling host");
        }

        var recorded = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string? configuration = null;
        string? targetFramework = null;
        foreach (var rawLine in File.ReadAllLines(manifestPath, Encoding.UTF8))
        {
            var line = rawLine.Trim();
            if (line.Length == 0)
            {
                continue;
            }

            if (line.StartsWith('#'))
            {
                if (line.StartsWith("# configuration=", StringComparison.OrdinalIgnoreCase))
                {
                    configuration = line["# configuration=".Length..].Trim();
                }
                else if (line.StartsWith("# target-framework=", StringComparison.OrdinalIgnoreCase))
                {
                    targetFramework = line["# target-framework=".Length..].Trim();
                }

                continue;
            }

            var separator = line.LastIndexOf('=');
            if (separator <= 0 || separator == line.Length - 1)
            {
                return (false, $"malformed entry in '{ToolingInputsManifestFileName}'");
            }

            var relativePath = line[..separator].Replace('\\', '/');
            var expectedHash = line[(separator + 1)..];
            recorded[relativePath] = expectedHash;

            var fullPath = Path.Combine(repositoryRoot, relativePath.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(fullPath))
            {
                return (false, $"recorded tooling input '{relativePath}' no longer exists");
            }

            var actualHash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(fullPath)));
            if (!string.Equals(actualHash, expectedHash, StringComparison.OrdinalIgnoreCase))
            {
                return (false, $"tooling input '{relativePath}' changed since the running host was built");
            }
        }

        if (!string.Equals(configuration, Configuration, StringComparison.Ordinal) ||
            !string.Equals(targetFramework, TargetFramework, StringComparison.Ordinal))
        {
            return (false, $"tooling inputs manifest declares {configuration ?? "<none>"}/{targetFramework ?? "<none>"}, expected {Configuration}/{TargetFramework}");
        }

        if (recorded.Count == 0)
        {
            return (false, $"'{ToolingInputsManifestFileName}' contains no recorded inputs");
        }

        // Check globbed source and content trees so newly added files invalidate the running host.
        (string RelativeDirectory, string Pattern, Func<string, bool> Exclude)[] globbedTrees =
        [
            (Path.Combine("tooling", "Agentic.Tooling"), "*.cs", rel => rel.Contains("/bin/", StringComparison.OrdinalIgnoreCase) || rel.Contains("/obj/", StringComparison.OrdinalIgnoreCase)),
            (Path.Combine("src", "Codebelt.Agentic.Cli"), "*.cs", rel => rel.Contains("/bin/", StringComparison.OrdinalIgnoreCase) || rel.Contains("/obj/", StringComparison.OrdinalIgnoreCase)),
            (Path.Combine("src", "Codebelt.Agentic.Cli", "Evals", "Resources"), "*", _ => false),
        ];
        foreach (var (relativeDirectory, pattern, exclude) in globbedTrees)
        {
            var directory = Path.Combine(repositoryRoot, relativeDirectory);
            if (!Directory.Exists(directory))
            {
                continue;
            }

            foreach (var file in Directory.EnumerateFiles(directory, pattern, SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(repositoryRoot, file).Replace('\\', '/');
                if (exclude(relative))
                {
                    continue;
                }

                if (!recorded.ContainsKey(relative))
                {
                    return (false, $"new tooling input '{relative}' was added since the running host was built");
                }
            }
        }

        return (true, null);
    }

    public static async Task<PreparationResult?> PrepareAsync(
        string repositoryRoot,
        IReadOnlyList<SuiteEntry> matrix,
        string logRoot,
        int timeoutSeconds,
        ProgressWriter progress,
        CancellationToken cancellationToken)
    {
        var targets = RequiredSolutionTargets(matrix);
        if (targets.Count == 0)
        {
            return null;
        }

        var clock = Stopwatch.StartNew();
        var logPath = Path.Combine(logRoot, "prepare.log");
        string? version = null;
        var cliHome = Directory.CreateTempSubdirectory("agentic-prepare-home-");
        try
        {
            // Resolved once here; every suite takes the version from the manifest of this run.
            var resolved = await AgenticCliDevelopmentVersion.ResolveAsync(repositoryRoot, cancellationToken: cancellationToken).ConfigureAwait(false);
            version = resolved.Version;
            var fingerprint = ContributorPackage.Fingerprint(repositoryRoot);
            var skipToolingHostBuild = IsRunningFromReleaseToolingHost(repositoryRoot);
            if (skipToolingHostBuild)
            {
                var (isFresh, staleReason) = VerifyToolingHostFreshness(repositoryRoot);
                if (!isFresh)
                {
                    return new PreparationResult("FAIL", Math.Round(clock.Elapsed.TotalSeconds, 2), null, version, targets, null,
                        $"running Release tooling host is stale ({staleReason}); run via 'dotnet run --project tooling/Agentic.Tooling -c Release -- validate-local' to rebuild it before validation");
                }
            }

            var solution = Path.Combine(repositoryRoot, "Agentic.slnx");
            if (!File.Exists(solution))
            {
                throw new InvalidDataException($"Repository solution was not found at '{solution}'.");
            }

            var arguments = new List<string>
            {
                "build",
                solution,
                "-c",
                Configuration,
                $"-p:MinVerVersionOverride={version}",
                "--nologo",
                "-v",
                "minimal",
            };
            if (skipToolingHostBuild)
            {
                arguments.Add("-p:SkipToolingHostBuild=true");
            }

            foreach (var target in targets)
            {
                arguments.Add($"-t:{target}");
            }

            var environment = new Dictionary<string, string>(RepositoryValidation.CreateIsolatedDotNetEnvironment(cliHome.FullName), StringComparer.Ordinal)
            {
                ["MSBUILDDISABLENODEREUSE"] = "1",
            };

            progress.Progress($"preparing shared Release artifacts (version {version} from {resolved.Detail}; targets: {string.Join(", ", targets)}; skip tooling host rebuild: {skipToolingHostBuild})");

            var tail = new Queue<string>();
            ChildProcessOutcome outcome;
            await using (var log = new StreamWriter(logPath, append: false, new UTF8Encoding(false)) { AutoFlush = true })
            {
                var logGate = new Lock();
                outcome = await ChildProcess.RunAsync(
                    new ChildProcessRequest("dotnet", arguments, repositoryRoot, environment, timeoutSeconds > 0 ? TimeSpan.FromSeconds(timeoutSeconds) : null),
                    (line, _) =>
                    {
                        lock (logGate)
                        {
                            log.WriteLine(line);
                            if (line.Trim().Length > 0)
                            {
                                tail.Enqueue(line.TrimEnd());
                                if (tail.Count > 15)
                                {
                                    tail.Dequeue();
                                }
                            }
                        }
                    },
                    onStarted: null,
                    cancellationToken).ConfigureAwait(false);
            }

            if (outcome.Cancelled)
            {
                return new PreparationResult("ABORTED", Math.Round(clock.Elapsed.TotalSeconds, 2), logPath, version, targets, null, "cancelled during preparation");
            }

            if (outcome.TimedOut || outcome.ExitCode != 0)
            {
                var reason = outcome.TimedOut ? "timed out" : $"exited with code {outcome.ExitCode}";
                var excerpt = tail.Count > 0 ? " | " + string.Join(" / ", tail.TakeLast(4)) : string.Empty;
                return new PreparationResult("FAIL", Math.Round(clock.Elapsed.TotalSeconds, 2), logPath, version, targets, null,
                    $"preparation build {reason} (see {logPath}){excerpt}");
            }

            var manifest = BuildAndVerifyManifest(repositoryRoot, matrix, version, fingerprint);
            var manifestPath = Path.Combine(logRoot, "prepared-artifacts.json");
            manifest.WriteTo(manifestPath);
            progress.Progress($"prepared shared Release artifacts in {clock.Elapsed.TotalSeconds:0.0}s (version {version})");
            return new PreparationResult("PASS", Math.Round(clock.Elapsed.TotalSeconds, 2), logPath, version, targets, manifestPath, null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new PreparationResult("ABORTED", Math.Round(clock.Elapsed.TotalSeconds, 2), File.Exists(logPath) ? logPath : null, version, targets, null, "cancelled during preparation");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return new PreparationResult("FAIL", Math.Round(clock.Elapsed.TotalSeconds, 2), File.Exists(logPath) ? logPath : null, version, targets, null, exception.Message);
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

    internal static PreparedValidationArtifacts BuildAndVerifyManifest(string repositoryRoot, IReadOnlyList<SuiteEntry> matrix, string version, string fingerprint)
    {
        var cliAssembly = Path.Combine(repositoryRoot, "src", "Codebelt.Agentic.Cli", "bin", Configuration, TargetFramework, "agentic.dll");
        PreparedValidationArtifacts.VerifyCliAssembly(cliAssembly, version);

        var preparedProjects = new List<string>();
        var requiredFiles = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (matrix.Any(entry => entry.Suite == "Tooling"))
        {
            var files = RequiredTestOutputs(repositoryRoot, "Agentic.Tooling.Tests", ToolingFakeExecutables);
            VerifyFilesExist("Agentic.Tooling.Tests", files);
            preparedProjects.Add("Agentic.Tooling.Tests");
            requiredFiles["Agentic.Tooling.Tests"] = files;
        }

        if (matrix.Any(entry => entry.Suite == "Docfx"))
        {
            var files = RequiredTestOutputs(repositoryRoot, "Agentic.Tooling.Docfx.Tests", DocfxFakeExecutables);
            VerifyFilesExist("Agentic.Tooling.Docfx.Tests", files);
            preparedProjects.Add("Agentic.Tooling.Docfx.Tests");
            requiredFiles["Agentic.Tooling.Docfx.Tests"] = files;
        }

        return new PreparedValidationArtifacts(
            PreparedValidationArtifacts.ManifestSchema,
            PreparedValidationArtifacts.NormalizePath(repositoryRoot),
            Configuration,
            TargetFramework,
            version,
            cliAssembly,
            PreparedValidationArtifacts.HashFile(cliAssembly),
            fingerprint,
            preparedProjects,
            requiredFiles);
    }

    private static string[] RequiredTestOutputs(string repositoryRoot, string testProject, string[] fakeSpecs)
    {
        var bin = Path.Combine(repositoryRoot, "test", testProject, "bin", Configuration, TargetFramework);
        var files = new List<string>
        {
            Path.Combine(bin, testProject + ".dll"),
            Path.Combine(bin, testProject + ".runtimeconfig.json"),
        };

        var extension = OperatingSystem.IsWindows() ? ".exe" : string.Empty;
        foreach (var spec in fakeSpecs)
        {
            var parts = spec.Split('|');
            var project = parts[0];
            var exe = parts[1] + extension;
            files.Add(Path.Combine(repositoryRoot, "test", project, "bin", Configuration, TargetFramework, exe));
        }

        return [.. files];
    }

    private static void VerifyFilesExist(string project, IReadOnlyList<string> files)
    {
        var missing = files.Where(path => !File.Exists(path)).ToArray();
        if (missing.Length > 0)
        {
            throw new InvalidDataException($"Prepared outputs for '{project}' were not found after build: {string.Join(", ", missing)}.");
        }
    }
}
