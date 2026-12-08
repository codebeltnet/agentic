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
/// the one the manifest and execution profile name (ports <c>scripts/eval-runners/package-integrity.ps1</c>).
/// </summary>
internal static class PackageIntegrity
{
    /// <summary>The PowerShell host that launched the CLI, so a descriptor probe uses the same PowerShell 7.</summary>
    public const string PowerShellPathVariable = "AGENTIC_EVAL_RUNNER_PWSH";

    private const int DescriptorTimeoutSeconds = 30;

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

        var runnerTools = ResolveRunnerToolsDirectory(iterationDirectory, manifest);
        var resolution = RunnerResolver.Resolve(profile.Runner, runnerTools);
        var runnerPath = EvalPaths.ResolveContainedPath(runnerTools, JsonText(resolution["path"]), "resolved runner path", "File");
        var descriptor = await DescribeAsync(profile.Runner, runnerPath, runnerTools, cancellationToken).ConfigureAwait(false);
        return new PackageRunnerIdentity(profile.Runner, profile, manifestRunner, runnerTools, runnerPath, resolution, descriptor);
    }

    /// <summary>Runs the runner's model-free <c>describe</c> command and proves the descriptor names that runner.</summary>
    public static async Task<JsonObject> DescribeAsync(string runnerName, string runnerPath, string runnerToolsDirectory, CancellationToken cancellationToken = default)
    {
        var result = await RunnerEnvironment.InvokeProcessAsync(
            ResolvePowerShell(),
            ["-NoProfile", "-NonInteractive", "-File", runnerPath, "describe"],
            runnerToolsDirectory,
            ProbeEnvironment.CreateProbeEnvironment(),
            timeoutSeconds: DescriptorTimeoutSeconds,
            ownWindowsProcessTree: true,
            utf8Output: true,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        if (result.TimedOut)
        {
            throw new InvalidOperationException($"Package-local runner '{runnerName}' descriptor exceeded the {DescriptorTimeoutSeconds}-second model-free probe timeout.");
        }

        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException($"Package-local runner '{runnerName}' descriptor failed: {result.Stdout} {result.Stderr}");
        }

        JsonObject descriptor;
        try
        {
            descriptor = JsonNode.Parse(result.Stdout) as JsonObject
                ?? throw new InvalidOperationException("The descriptor is not a JSON object.");
            RunnerContracts.AssertRunnerDescriptor(descriptor);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.Text.Json.JsonException)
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

    internal static string ResolvePowerShell()
    {
        var host = Environment.GetEnvironmentVariable(PowerShellPathVariable);
        return !string.IsNullOrWhiteSpace(host) && File.Exists(host) ? host : RunnerEnvironment.ResolvePowerShellPath();
    }

    /// <summary>The text of a JSON value the way the PowerShell protocol reads it: strings as-is, other values as JSON, null as empty.</summary>
    internal static string JsonText(JsonNode? node) => node switch
    {
        null => string.Empty,
        JsonValue value when value.TryGetValue<string>(out var text) => text,
        _ => node.ToJsonString(),
    };
}
