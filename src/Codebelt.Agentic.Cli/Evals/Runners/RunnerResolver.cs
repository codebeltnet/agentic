using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Agentic.Evals;

/// <summary>
/// Resolves the selected package-local Eval Runner. Every runner is native: the package's prebuilt
/// <c>cli/eval-runner.dll</c> hosts it.
/// </summary>
internal static partial class RunnerResolver
{
    public const string NativeEntrypoint = "native";

    public static JsonObject Resolve(string runnerName, string runnerToolsRoot)
    {
        if (!RunnerNamePattern().IsMatch(runnerName))
        {
            throw new InvalidOperationException($"Runner name '{runnerName}' is not a safe package-local runner name.");
        }

        if (NativeEvalRunners.Find(runnerName) is null || !File.Exists(Path.Combine(runnerToolsRoot, NativeEvalRunners.CliRelativePath)))
        {
            throw new InvalidOperationException($"Selected Eval Runner '{runnerName}' is unavailable in this package.");
        }

        return new JsonObject
        {
            ["schema"] = EvalSchemas.RunnerResolution,
            ["protocol_version"] = EvalSchemas.Protocol,
            ["runner"] = runnerName,
            ["path"] = NativeEvalRunners.CliRelativePath,
            ["entrypoint"] = NativeEntrypoint,
        };
    }

    [GeneratedRegex(@"\A[a-z0-9][a-z0-9-]*\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RunnerNamePattern();
}
