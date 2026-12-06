using System.Text.RegularExpressions;
using Agentic.Tooling.Execution;

namespace Agentic.Tooling.Validation;

/// <summary>One CI matrix entry: <c>{ name: ..., script: ..., suite: ... }</c>.</summary>
internal sealed record SuiteEntry(string Name, string Script, string Suite)
{
    public ChildProcessRequest CreateRequest(string repoRoot, string pwsh, TimeSpan? timeout)
    {
        var arguments = new List<string> { "-NoProfile", "-NonInteractive", "-File", Path.Combine(repoRoot, Script) };
        if (Suite.Length > 0)
        {
            arguments.AddRange(["-Suite", Suite]);
        }

        if (Suite == "Docfx")
        {
            arguments.Add("-Full");
        }

        return new ChildProcessRequest(pwsh, arguments, repoRoot, Timeout: timeout);
    }
}

/// <summary>
/// The CI workflow is the coverage source of truth: every literal <c>{ name, script, suite }</c> entry is one
/// independently scheduled suite, so local runs and CI cover the same checks.
/// </summary>
internal static partial class SuiteMatrix
{
    public static IReadOnlyList<SuiteEntry> Load(string workflowPath)
    {
        if (!File.Exists(workflowPath))
        {
            throw new ValidationSetupException($"Validation workflow was not found at '{workflowPath}'.");
        }

        var entries = EntryPattern().Matches(File.ReadAllText(workflowPath))
            .Select(match => new SuiteEntry(match.Groups["name"].Value, match.Groups["script"].Value, match.Groups["suite"].Value))
            .ToArray();
        if (entries.Length == 0)
        {
            throw new ValidationSetupException("The validation workflow defines no suite entries.");
        }

        if (entries.Select(entry => entry.Name).Distinct(StringComparer.Ordinal).Count() != entries.Length)
        {
            throw new ValidationSetupException("Validation suite names must be unique.");
        }

        return entries;
    }

    [GeneratedRegex(@"\{ name: (?<name>[\w-]+), script: (?<script>[\w/.-]+), suite: (?<suite>\w+) \}")]
    private static partial Regex EntryPattern();
}

/// <summary>
/// Terminal markers prove a suite executed its checks instead of exiting early. They are the public summary lines each
/// scheduled script already prints, asserted on top of the exit code, so a no-op or partially skipped suite is never a pass.
/// </summary>
internal static partial class SuiteLogVerifier
{
    private static readonly Dictionary<string, (Regex Pattern, string Description)[]> Expectations = new(StringComparer.Ordinal)
    {
        ["scripts/validate-skill-templates.ps1"] =
        [
            (new Regex(@"(?m)^Failed: 0\s*$", RegexOptions.CultureInvariant), "reports 'Failed: 0'"),
            (new Regex(@"(?m)^Passed: [1-9][0-9]*\s*$", RegexOptions.CultureInvariant), "reports at least one passing check"),
        ],
        ["scripts/eval-runners/tests/test-runner-conformance.ps1"] =
        [
            (new Regex(@"(?m)conformance( \([A-Za-z]+\))?: PASS\s*$", RegexOptions.CultureInvariant), "reports conformance PASS"),
        ],
        ["scripts/eval-runners/tests/test-integrity-finalization.ps1"] =
        [
            (new Regex(@"(?m)Eval package integrity and finalization: PASS \([A-Za-z]+\)\s*$", RegexOptions.CultureInvariant), "reports integrity PASS"),
        ],
        ["scripts/eval-runners/tests/test-windows-process-ownership.ps1"] =
        [
            (new Regex(@"(?m)^Windows process ownership:\s+PASS\s*$", RegexOptions.CultureInvariant), "reports Windows process ownership PASS"),
        ],
    };

    public static (bool Verified, IReadOnlyList<string> Details) Verify(string script, string content)
    {
        var details = new List<string>();
        if (Expectations.TryGetValue(script, out var expectations))
        {
            details.AddRange(expectations.Where(expectation => !expectation.Pattern.IsMatch(content))
                .Select(expectation => $"missing terminal marker: {expectation.Description}"));
        }

        if (FailureMarker().IsMatch(content))
        {
            details.Add("log reports a failing check");
        }

        return (details.Count == 0, details);
    }

    [GeneratedRegex(@"(?m)^\[FAIL\]|:\s*FAIL\s*$|^Failed: [1-9][0-9]*\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex FailureMarker();
}

/// <summary>A problem with the matrix or the requested output location, detected before any suite starts.</summary>
internal sealed class ValidationSetupException(string message) : Exception(message);
