using System.Text.Json.Nodes;

namespace Agentic.Evals;

/// <summary>The selected runner of a prepared package, proven against its manifest, profile, resolver and descriptor.</summary>
internal sealed record PackageRunnerIdentity(
    string Runner,
    ResolvedExecutionProfile Profile,
    string ManifestRunner,
    string RunnerToolsDirectory,
    string RunnerPath,
    JsonObject Resolution,
    JsonObject Descriptor);

/// <summary>
/// Proves that a prepared package still carries the runner tools it was prepared with and that its selected runner is
/// the one the manifest and execution profile name (ports <c>tooling/eval-runners/package-integrity.ps1</c>).
/// </summary>
internal static class PackageIntegrity
{
    public static PackageTreeIntegrity AssertRunnerToolsIntegrity(string iterationDirectory, JsonObject manifest)
    {
        var declared = manifest["runner_tools_integrity"] as JsonObject;
        if (declared is null || !string.Equals(JsonText(declared["schema"]), EvalSchemas.PackageTreeIntegrity, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("manifest.json does not declare the versioned package-local Eval Runner tool integrity record.");
        }

        var runnerToolsRelative = JsonText(manifest["runner_tools"]);
        if (string.IsNullOrWhiteSpace(runnerToolsRelative) || !string.Equals(JsonText(declared["path"]), runnerToolsRelative, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("manifest.runner_tools_integrity.path does not match manifest.runner_tools.");
        }

        var runnerTools = EvalPaths.ResolveContainedPath(iterationDirectory, runnerToolsRelative, "runner_tools", "Directory");
        var actual = EvalPaths.GetPackageTreeIntegrity(runnerTools);
        var declaredHash = JsonText(declared["sha256"]);
        var declaredCount = EvalPaths.ReadInt(declared["file_count"], -1);
        if (!string.Equals(declaredHash, actual.Sha256, StringComparison.Ordinal) || declaredCount != actual.FileCount)
        {
            throw new InvalidOperationException(
                $"Package-local Eval Runner tools changed after preparation (expected hash {declaredHash}/{declaredCount} files, found {actual.Sha256}/{actual.FileCount} files). Requires a fresh package.");
        }

        return actual;
    }

    public static string ResolveRunnerToolsDirectory(string iterationDirectory, JsonObject manifest)
    {
        var runnerToolsRelative = JsonText(manifest["runner_tools"]);
        if (string.IsNullOrWhiteSpace(runnerToolsRelative))
        {
            throw new InvalidOperationException("manifest.json does not declare runner_tools.");
        }

        return EvalPaths.ResolveContainedPath(iterationDirectory, runnerToolsRelative, "runner_tools", "Directory");
    }

    public static async Task<PackageRunnerIdentity> AssertRunnerIdentityAsync(
        string iterationDirectory,
        JsonObject manifest,
        string? expectedRunner = null,
        bool readsEvidence = false,
        CancellationToken cancellationToken = default)
    {
        var manifestRunner = JsonText((manifest["execution_selection"] as JsonObject)?["runner"]);
        if (string.IsNullOrWhiteSpace(manifestRunner))
        {
            throw new InvalidOperationException("manifest.execution_selection.runner must identify the selected Eval Runner.");
        }

        if (!string.IsNullOrWhiteSpace(expectedRunner) && !string.Equals(manifestRunner, expectedRunner, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"manifest.execution_selection.runner '{manifestRunner}' does not match the requested runner '{expectedRunner}'.");
        }

        var profileRelative = JsonText(manifest["execution_profile"]);
        if (string.IsNullOrWhiteSpace(profileRelative))
        {
            throw new InvalidOperationException("manifest.json must declare execution_profile.");
        }

        var profilePath = EvalPaths.ResolveContainedPath(iterationDirectory, profileRelative, "execution_profile", "File");
        var profile = RunnerContracts.ResolveExecutionProfile(profilePath);
        if (!string.Equals(profile.Runner, manifestRunner, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"execution-profile.json runner '{profile.Runner}' does not match manifest.execution_selection.runner '{manifestRunner}'.");
        }

        if (!string.IsNullOrWhiteSpace(expectedRunner) && !string.Equals(profile.Runner, expectedRunner, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"execution-profile.json runner '{profile.Runner}' does not match the requested runner '{expectedRunner}'.");
        }

        EvalProfilePolicy.AssertPackage(manifest, profile, readsEvidence);
        var runnerTools = ResolveRunnerToolsDirectory(iterationDirectory, manifest);
        var resolution = RunnerResolver.Resolve(profile.Runner, runnerTools);
        var runnerPath = EvalPaths.ResolveContainedPath(runnerTools, JsonText(resolution["path"]), "resolved runner path", "File");
        var descriptor = await DescribeAsync(profile.Runner, cancellationToken).ConfigureAwait(false);
        return new PackageRunnerIdentity(profile.Runner, profile, manifestRunner, runnerTools, runnerPath, resolution, descriptor);
    }

    /// <summary>
    /// Runs the runner's model-free <c>describe</c> command and proves the descriptor names that runner. Every runner is
    /// native and answers in process: the package-local eval runner that performs this check is the code that hosts it.
    /// </summary>
    public static async Task<JsonObject> DescribeAsync(string runnerName, CancellationToken cancellationToken = default)
    {
        var native = NativeEvalRunners.Find(runnerName)
            ?? throw new InvalidOperationException($"Selected Eval Runner '{runnerName}' is unavailable in this package.");
        JsonObject described;
        try
        {
            described = await native.DescribeAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new InvalidOperationException($"Package-local runner '{runnerName}' descriptor failed: {ex.Message}", ex);
        }

        return ValidateDescriptor(runnerName, described);
    }

    private static JsonObject ValidateDescriptor(string runnerName, JsonObject descriptor)
    {
        try
        {
            RunnerContracts.AssertRunnerDescriptor(descriptor);
        }
        catch (InvalidOperationException ex)
        {
            throw new InvalidOperationException($"Package-local runner '{runnerName}' returned an invalid descriptor: {ex.Message}", ex);
        }

        var name = JsonText(descriptor["name"]);
        if (!string.Equals(name, runnerName, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"Package-local runner descriptor name '{name}' does not match selected runner '{runnerName}'.");
        }

        return descriptor;
    }

    /// <summary>The text of a JSON value the way the PowerShell protocol reads it: strings as-is, other values as JSON, null as empty.</summary>
    internal static string JsonText(JsonNode? node) => node switch
    {
        null => string.Empty,
        JsonValue value when value.TryGetValue<string>(out var text) => text,
        _ => node.ToJsonString(),
    };
}
