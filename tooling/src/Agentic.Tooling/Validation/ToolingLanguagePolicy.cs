using System.Text;
using Agentic.Tooling.Execution;

namespace Agentic.Tooling.Validation;

internal static class ToolingLanguagePolicy
{
    private static readonly HashSet<string> OtherLanguages = new(StringComparer.OrdinalIgnoreCase)
    {
        ".ps1", ".psm1", ".sh", ".bash", ".zsh", ".fish", ".cmd", ".bat", ".py", ".js", ".mjs", ".cjs",
        ".ts", ".go", ".rs", ".fs", ".fsx", ".vb", ".rb", ".pl", ".php", ".exe",
    };

    /// <summary>
    /// Minimal parameter-forwarding / consumer-compatibility PowerShell entry points that hold no substantive logic.
    /// </summary>
    internal static readonly HashSet<string> AcceptedMinimalWrappers = new(StringComparer.Ordinal)
    {
        "scripts/sync-skill-install.ps1",
        "scripts/validate-dotnet-csrun.ps1",
    };

    /// <summary>
    /// Temporary Wave 4 migration exemptions for evaluation infrastructure and evaluation-specific validation suites.
    /// These are NOT permanent exceptions: Wave 4 must migrate and retire them rather than carrying them forward.
    /// </summary>
    internal static readonly HashSet<string> TemporaryWave4Exemptions = new(StringComparer.Ordinal)
    {
        // Evaluation-specific validation drivers and transitional shim helpers retired once Wave 4 migrates eval suites
        "scripts/agentic-tooling.ps1",
        "scripts/test-validation-suites.ps1",
        "scripts/tests/test-validate-local.ps1",
        "scripts/validate-local.ps1",
        "scripts/validate-skill-templates.ps1",
        // Evaluation preparation, reporting, and runner infrastructure (Wave 4 rounds a-e)
        "scripts/Get-HarnessModels.ps1",
        "scripts/generate-eval-report.ps1",
        "scripts/prepare-eval-prerequisites.ps1",
        "scripts/prepare-skill-evals.ps1",
        "scripts/eval-runners/apply-eval-grading.ps1",
        "scripts/eval-runners/bridge-execution-result.ps1",
        "scripts/eval-runners/bridge-manifest-results.ps1",
        "scripts/eval-runners/claude/runner.ps1",
        "scripts/eval-runners/codex/runner.ps1",
        "scripts/eval-runners/eval-grading-contract.ps1",
        "scripts/eval-runners/eval-readiness.ps1",
        "scripts/eval-runners/execution-freeze.ps1",
        "scripts/eval-runners/fake/runner.ps1",
        "scripts/eval-runners/fanout-process.ps1",
        "scripts/eval-runners/finalize-eval-package.ps1",
        "scripts/eval-runners/freeze-execution-evidence.ps1",
        "scripts/eval-runners/invoke-runner-owned-arms.ps1",
        "scripts/eval-runners/manifest-paths.ps1",
        "scripts/eval-runners/opencode/runner.ps1",
        "scripts/eval-runners/orchestration.ps1",
        "scripts/eval-runners/package-integrity.ps1",
        "scripts/eval-runners/preflight-summary.ps1",
        "scripts/eval-runners/process-ownership.ps1",
        "scripts/eval-runners/record-native-result.ps1",
        "scripts/eval-runners/resolve-runner.ps1",
        "scripts/eval-runners/runner-common.ps1",
        "scripts/eval-runners/runner-progress.ps1",
        "scripts/eval-runners/tests/test-claude-runner.ps1",
        "scripts/eval-runners/tests/test-codex-paths.ps1",
        "scripts/eval-runners/tests/test-eval-readiness.ps1",
        "scripts/eval-runners/tests/test-integrity-finalization.ps1",
        "scripts/eval-runners/tests/test-mixed-terminal-regression.ps1",
        "scripts/eval-runners/tests/test-opencode-timedout-regression.ps1",
        "scripts/eval-runners/tests/test-orchestration.ps1",
        "scripts/eval-runners/tests/test-phase1-aggregate-regressions.ps1",
        "scripts/eval-runners/tests/test-phase1-controller-lifecycle.ps1",
        "scripts/eval-runners/tests/test-preflight-summary.ps1",
        "scripts/eval-runners/tests/test-probe-environment.ps1",
        "scripts/eval-runners/tests/test-progress-coalescing.ps1",
        "scripts/eval-runners/tests/test-report-utf8.ps1",
        "scripts/eval-runners/tests/test-runner-conformance.ps1",
        "scripts/eval-runners/tests/test-runner-observability.ps1",
        "scripts/eval-runners/tests/test-token-reporting.ps1",
        "scripts/eval-runners/tests/test-windows-process-ownership.ps1",
        "scripts/eval-runners/validate-eval-grading.ps1",
    };

    private static bool IsExempt(string path) =>
        AcceptedMinimalWrappers.Contains(path) || TemporaryWave4Exemptions.Contains(path);

    internal static async Task<IReadOnlyList<string>> InspectAsync(string root, CancellationToken cancellationToken)
    {
        var files = new StringBuilder();
        var errors = new StringBuilder();
        var git = await ChildProcess.RunAsync(new ChildProcessRequest("git", ["ls-files", "-z", "--cached", "--others", "--exclude-standard"], root,
                Timeout: TimeSpan.FromSeconds(30)),
            (line, isError) => (isError ? errors : files).Append(line).Append('\n'), onStarted: null, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (git.ExitCode != 0 || git.TimedOut)
        {
            throw new InvalidDataException($"Unable to inventory repository tooling with git ls-files: {errors.ToString().Trim()}");
        }

        return FindViolations(files.ToString().TrimEnd('\n').Split('\0', StringSplitOptions.RemoveEmptyEntries), path =>
        {
            var file = Path.Combine(root, path);
            if (!File.Exists(file))
            {
                return false;
            }

            if (Path.HasExtension(path))
            {
                return OtherLanguages.Contains(Path.GetExtension(path));
            }

            using var reader = File.OpenText(file);
            return reader.Read() == '#' && reader.Read() == '!';
        });
    }

    internal static string[] FindViolations(IEnumerable<string> paths, Func<string, bool> isForeignExecutable) => paths
        .Where(IsFirstPartyToolPath)
        .Where(path => !IsExempt(path) && isForeignExecutable(path))
        .Distinct(StringComparer.Ordinal)
        .Order(StringComparer.Ordinal)
        .ToArray();

    private static bool IsFirstPartyToolPath(string path)
    {
        var parts = path.Split('/');
        var owned = parts[0] is "scripts" or "tooling" ||
            (parts.Length >= 4 && parts[0] == "skills" && parts[1] != "skill-creator" && parts[2] == "scripts");
        return owned && !parts.SkipLast(1).Any(part => part is "fixtures" or "TestFixtures" or "vendor" or "third-party" or "bin" or "obj");
    }
}
