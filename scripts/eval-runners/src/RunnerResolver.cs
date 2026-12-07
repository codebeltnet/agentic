using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Agentic.Evals;

/// <summary>
/// Resolves the selected package-local Eval Runner script.
/// </summary>
internal static partial class RunnerResolver
{
    public static JsonObject Resolve(string runnerName, string runnerToolsRoot)
    {
        if (!RunnerNamePattern().IsMatch(runnerName))
        {
            throw new InvalidOperationException($"Runner name '{runnerName}' is not a safe package-local runner name.");
        }

        var relativePath = $"{runnerName}/runner.ps1";
        if (!File.Exists(Path.Combine(runnerToolsRoot, relativePath)))
        {
            throw new InvalidOperationException($"Selected Eval Runner '{runnerName}' is unavailable in this package.");
        }

        return new JsonObject
        {
            ["schema"] = EvalSchemas.RunnerResolution,
            ["protocol_version"] = EvalSchemas.Protocol,
            ["runner"] = runnerName,
            ["path"] = relativePath,
        };
    }

    [GeneratedRegex(@"\A[a-z0-9][a-z0-9-]*\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RunnerNamePattern();
}
