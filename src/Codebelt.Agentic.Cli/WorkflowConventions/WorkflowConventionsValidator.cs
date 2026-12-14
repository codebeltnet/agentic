using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Codebelt.Extensions.YamlDotNet.Formatters;
using YamlDotNet.RepresentationModel;

namespace Codebelt.Agentic.Cli.WorkflowConventions;

/// <summary>
/// Validates Codebelt caller workflow naming conventions using YAML AST inspection:
/// job identifiers (<c>snake_case</c>), step identifiers (<c>kebab-case</c>), inputs (<c>kebab-case</c>),
/// outputs (<c>kebab-case</c>), repository-owned named arguments (<c>kebab-case</c>; preserving only the
/// documented published legacy <c>camelCase</c> inputs on shared <c>codebeltnet/*</c> contracts until DLCGEAR,
/// while preserving third-party contracts untouched), CI environments (<c>kebab-case</c>), and environment
/// variables (<c>UPPER_SNAKE_CASE</c>).
/// </summary>
internal static partial class WorkflowConventionsValidator
{
    public const string ResultSchema = "codebeltnet/validate-workflows/result/1";

    // Closed allowlist of documented published legacy camelCase inputs on shared codebeltnet/* actions and
    // reusable workflows. Arbitrary camelCase arguments are rejected even when the target belongs to codebeltnet.
    private static readonly Dictionary<string, HashSet<string>> LegacyCodebeltCamelCaseInputs = new(StringComparer.OrdinalIgnoreCase)
    {
        ["codebeltnet/docker-compose"] = new(["composeFiles"], StringComparer.Ordinal),
        ["codebeltnet/dotnet-build"] = new(["buildSwitches", "uploadBuildArtifact"], StringComparer.Ordinal),
        ["codebeltnet/dotnet-pack"] = new(["uploadPackedArtifact"], StringComparer.Ordinal),
        ["codebeltnet/dotnet-test"] = new(["coverageReportFolderName", "testResultsFolderName", "buildSwitches"], StringComparer.Ordinal),
        ["codebeltnet/gcp-download-file"] = new(["serviceAccountKey", "bucketName", "objectName", "useObjectCache"], StringComparer.Ordinal),
        ["codebeltnet/git-checkout"] = new(["uploadCheckout"], StringComparer.Ordinal),
        ["codebeltnet/install-dotnet"] = new(["versionPrecision", "includePreview"], StringComparer.Ordinal),
        ["codebeltnet/jobs-sonarcloud/.github/workflows/default.yml"] = new(["projectKey"], StringComparer.Ordinal),
        ["codebeltnet/sonarcloud-scan"] = new(["projectKey"], StringComparer.Ordinal),
    };

    internal sealed record Violation(
        string File,
        int Line,
        string Rule,
        string Identifier,
        string Message);

    internal sealed record ValidationReport(
        IReadOnlyList<string> CheckedFiles,
        IReadOnlyList<Violation> Violations)
    {
        public bool Passed => Violations.Count == 0;

        public JsonObject ToJson() => new()
        {
            ["schema"] = ResultSchema,
            ["passed"] = Passed,
            ["file_count"] = CheckedFiles.Count,
            ["violation_count"] = Violations.Count,
            ["files"] = new JsonArray([.. CheckedFiles.Select(f => (JsonNode)JsonValue.Create(f)!)]),
            ["violations"] = new JsonArray([.. Violations.Select(v => (JsonNode)new JsonObject
            {
                ["file"] = v.File,
                ["line"] = v.Line,
                ["rule"] = v.Rule,
                ["identifier"] = v.Identifier,
                ["message"] = v.Message,
            })]),
        };
    }

    public static ValidationReport ValidateDirectory(string directory)
    {
        if (!Directory.Exists(directory))
        {
            return new ValidationReport([], []);
        }

        var files = Directory.EnumerateFiles(directory)
            .Where(path => Path.GetExtension(path) is ".yml" or ".yaml")
            .Order(StringComparer.Ordinal)
            .Select(path => (Path.GetFileName(path), File.ReadAllText(path, Encoding.UTF8)))
            .ToArray();

        return ValidateFiles(files);
    }

    public static ValidationReport ValidateFiles(IEnumerable<(string FileName, string Content)> files)
    {
        var checkedFiles = new List<string>();
        var violations = new List<Violation>();

        foreach (var (fileName, content) in files.OrderBy(f => f.FileName, StringComparer.Ordinal))
        {
            checkedFiles.Add(fileName);
            ValidateWorkflow(fileName, content, violations);
        }

        return new ValidationReport(checkedFiles, violations);
    }

    private static void ValidateWorkflow(string fileName, string content, List<Violation> violations)
    {
        var stream = new YamlStream();
        try
        {
            using var input = new MemoryStream(Encoding.UTF8.GetBytes(content));
            YamlFormatter.DeserializeObject(input, (_, parser) => stream.Load(parser));
        }
        catch (Exception exception) when (exception is YamlDotNet.Core.YamlException or InvalidOperationException)
        {
            var line = exception is YamlDotNet.Core.YamlException yamlEx ? (int)yamlEx.Start.Line : 1;
            violations.Add(new Violation(fileName, Math.Max(1, line), "yaml_parse_error", fileName, $"Invalid YAML: {exception.Message}"));
            return;
        }

        if (stream.Documents.Count == 0 || stream.Documents[0].RootNode is not YamlMappingNode root)
        {
            return;
        }

        ValidateEnvMapping(fileName, Get(root, "env"), violations);

        var onNode = Get(root, "on") ?? Get(root, "true");
        if (onNode is YamlMappingNode onMap)
        {
            ValidateTriggerInputs(fileName, Get(onMap, "workflow_dispatch"), "workflow_dispatch", violations);
            var workflowCall = Get(onMap, "workflow_call");
            ValidateTriggerInputs(fileName, workflowCall, "workflow_call", violations);
            ValidateOutputsMapping(fileName, Get(workflowCall, "outputs"), "workflow_call", violations);
        }

        if (Get(root, "jobs") is YamlMappingNode jobs)
        {
            foreach (var (keyNode, jobNode) in jobs.Children)
            {
                var jobId = Scalar(keyNode);
                if (!IsSnakeCase(jobId))
                {
                    violations.Add(new Violation(
                        fileName,
                        LineOf(keyNode),
                        "job_id_naming",
                        jobId,
                        $"Job identifier '{jobId}' must use snake_case."));
                }

                if (jobNode is not YamlMappingNode jobMap)
                {
                    continue;
                }

                ValidateEnvMapping(fileName, Get(jobMap, "env"), violations);
                ValidateOutputsMapping(fileName, Get(jobMap, "outputs"), $"job '{jobId}'", violations);
                ValidateEnvironment(fileName, jobMap, violations);

                var jobUses = Scalar(Get(jobMap, "uses"));
                if (!string.IsNullOrWhiteSpace(jobUses))
                {
                    ValidateWithArguments(fileName, jobUses, Get(jobMap, "with"), violations);
                }

                if (Get(jobMap, "steps") is YamlSequenceNode steps)
                {
                    foreach (var stepMap in steps.Children.OfType<YamlMappingNode>())
                    {
                        ValidateStep(fileName, stepMap, violations);
                    }
                }
            }
        }
    }

    private static void ValidateTriggerInputs(string fileName, YamlNode? triggerNode, string triggerName, List<Violation> violations)
    {
        if (Get(triggerNode, "inputs") is not YamlMappingNode inputs)
        {
            return;
        }

        foreach (var (keyNode, _) in inputs.Children)
        {
            var name = Scalar(keyNode);
            if (!IsKebabCase(name))
            {
                violations.Add(new Violation(
                    fileName,
                    LineOf(keyNode),
                    "input_naming",
                    name,
                    $"Input '{name}' in {triggerName} must use kebab-case."));
            }
        }
    }

    private static void ValidateOutputsMapping(string fileName, YamlNode? outputsNode, string scope, List<Violation> violations)
    {
        if (outputsNode is not YamlMappingNode outputs)
        {
            return;
        }

        foreach (var (keyNode, _) in outputs.Children)
        {
            var name = Scalar(keyNode);
            if (!IsKebabCase(name))
            {
                violations.Add(new Violation(
                    fileName,
                    LineOf(keyNode),
                    "output_naming",
                    name,
                    $"Output '{name}' in {scope} must use kebab-case."));
            }
        }
    }

    private static void ValidateStep(string fileName, YamlMappingNode stepMap, List<Violation> violations)
    {
        if (Get(stepMap, "id") is YamlScalarNode idNode && !string.IsNullOrWhiteSpace(idNode.Value))
        {
            var stepId = idNode.Value.Trim();
            if (!IsKebabCase(stepId))
            {
                violations.Add(new Violation(
                    fileName,
                    LineOf(idNode),
                    "step_id_naming",
                    stepId,
                    $"Step identifier '{stepId}' must use kebab-case."));
            }
        }

        ValidateEnvMapping(fileName, Get(stepMap, "env"), violations);

        var uses = Scalar(Get(stepMap, "uses"));
        if (!string.IsNullOrWhiteSpace(uses))
        {
            ValidateWithArguments(fileName, uses, Get(stepMap, "with"), violations);
        }

        if (Get(stepMap, "run") is YamlScalarNode runNode && !string.IsNullOrWhiteSpace(runNode.Value))
        {
            ValidateRunStepOutputs(fileName, runNode, violations);
        }
    }

    private static void ValidateRunStepOutputs(string fileName, YamlScalarNode runNode, List<Violation> violations)
    {
        var run = runNode.Value ?? string.Empty;
        if (!run.Contains("GITHUB_OUTPUT", StringComparison.Ordinal))
        {
            return;
        }

        var baseLine = LineOf(runNode);
        var lines = run.ReplaceLineEndings("\n").Split('\n');
        var inOutputBlock = false;
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].Trim();
            if (line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }

            if (line == "{")
            {
                inOutputBlock = HasMatchingOutputClosingBrace(lines, i);
                continue;
            }

            if (inOutputBlock && line.StartsWith('}'))
            {
                inOutputBlock = false;
                continue;
            }

            if (inOutputBlock || line.Contains("GITHUB_OUTPUT", StringComparison.Ordinal))
            {
                var match = EchoOutputAssignment().Match(line);
                if (match.Success)
                {
                    var key = match.Groups[1].Value;
                    if (!IsKebabCase(key))
                    {
                        violations.Add(new Violation(
                            fileName,
                            baseLine + i,
                            "output_naming",
                            key,
                            $"Step output '{key}' written to GITHUB_OUTPUT must use kebab-case."));
                    }
                }
            }
        }
    }

    private static bool HasMatchingOutputClosingBrace(string[] lines, int openIndex)
    {
        for (var j = openIndex + 1; j < lines.Length; j++)
        {
            var closing = lines[j].Trim();
            if (closing.StartsWith('}'))
            {
                return closing.Contains("GITHUB_OUTPUT", StringComparison.Ordinal);
            }
        }

        return false;
    }

    private static void ValidateWithArguments(string fileName, string usesTarget, YamlNode? withNode, List<Violation> violations)
    {
        if (withNode is not YamlMappingNode withMap)
        {
            return;
        }

        var kind = ClassifyUsesTarget(usesTarget);
        if (kind == UsesOwnership.External)
        {
            return;
        }

        foreach (var (keyNode, _) in withMap.Children)
        {
            var argName = Scalar(keyNode);
            var valid = kind == UsesOwnership.SharedCodebelt
                ? IsKebabCase(argName) || IsAllowedLegacyCodebeltInput(usesTarget, argName)
                : IsKebabCase(argName);

            if (!valid)
            {
                var expectation = kind == UsesOwnership.SharedCodebelt
                    ? "must use kebab-case (only documented legacy camelCase inputs on published codebeltnet contracts are accepted until DLCGEAR)"
                    : "must use kebab-case";
                violations.Add(new Violation(
                    fileName,
                    LineOf(keyNode),
                    "named_argument_naming",
                    argName,
                    $"Named argument '{argName}' for '{usesTarget.Trim()}' {expectation}."));
            }
        }
    }

    private static void ValidateEnvironment(string fileName, YamlMappingNode jobMap, List<Violation> violations)
    {
        var envNode = Get(jobMap, "environment");
        if (envNode is YamlScalarNode scalar)
        {
            ValidateEnvironmentName(fileName, scalar, scalar.Value, violations);
        }
        else if (envNode is YamlMappingNode map && Get(map, "name") is YamlScalarNode nameNode)
        {
            ValidateEnvironmentName(fileName, nameNode, nameNode.Value, violations);
        }

        var jobUses = Scalar(Get(jobMap, "uses"));
        if (!string.IsNullOrWhiteSpace(jobUses)
            && ClassifyUsesTarget(jobUses) != UsesOwnership.External
            && Get(Get(jobMap, "with"), "environment") is YamlScalarNode withEnvNode)
        {
            ValidateEnvironmentName(fileName, withEnvNode, withEnvNode.Value, violations);
        }
    }

    private static void ValidateEnvironmentName(string fileName, YamlNode node, string? rawValue, List<Violation> violations)
    {
        if (string.IsNullOrWhiteSpace(rawValue))
        {
            return;
        }

        var trimmed = rawValue.Trim();
        if (trimmed.Contains("${{", StringComparison.Ordinal))
        {
            return;
        }

        if (!IsKebabCase(trimmed))
        {
            violations.Add(new Violation(
                fileName,
                LineOf(node),
                "environment_naming",
                trimmed,
                $"CI environment '{trimmed}' must use kebab-case."));
        }
    }

    private static void ValidateEnvMapping(string fileName, YamlNode? envNode, List<Violation> violations)
    {
        if (envNode is not YamlMappingNode envMap)
        {
            return;
        }

        foreach (var (keyNode, _) in envMap.Children)
        {
            var varName = Scalar(keyNode);
            if (!IsUpperSnakeCase(varName))
            {
                violations.Add(new Violation(
                    fileName,
                    LineOf(keyNode),
                    "env_var_naming",
                    varName,
                    $"Environment variable '{varName}' must use UPPER_SNAKE_CASE."));
            }
        }
    }

    private static UsesOwnership ClassifyUsesTarget(string usesTarget)
    {
        var trimmed = usesTarget.Trim();
        if (trimmed.StartsWith("./", StringComparison.Ordinal) || trimmed.StartsWith(".\\", StringComparison.Ordinal))
        {
            return UsesOwnership.RepositoryLocal;
        }

        if (trimmed.StartsWith("codebeltnet/", StringComparison.OrdinalIgnoreCase))
        {
            return UsesOwnership.SharedCodebelt;
        }

        return UsesOwnership.External;
    }

    private static bool IsAllowedLegacyCodebeltInput(string usesTarget, string argName)
    {
        var normalizedTarget = NormalizeUsesTarget(usesTarget);
        return LegacyCodebeltCamelCaseInputs.TryGetValue(normalizedTarget, out var allowed)
            && allowed.Contains(argName);
    }

    private static string NormalizeUsesTarget(string usesTarget)
    {
        var trimmed = usesTarget.Trim().Replace('\\', '/');
        var atIndex = trimmed.IndexOf('@');
        return atIndex >= 0 ? trimmed[..atIndex] : trimmed;
    }

    public static bool IsSnakeCase(string value) =>
        !string.IsNullOrEmpty(value) && SnakeCasePattern().IsMatch(value);

    public static bool IsKebabCase(string value) =>
        !string.IsNullOrEmpty(value) && KebabCasePattern().IsMatch(value);

    public static bool IsUpperSnakeCase(string value) =>
        !string.IsNullOrEmpty(value) && UpperSnakeCasePattern().IsMatch(value);

    private static YamlNode? Get(YamlNode? node, string key) =>
        node is YamlMappingNode map && map.Children.TryGetValue(new YamlScalarNode(key), out var value) ? value : null;

    private static string Scalar(YamlNode? node) => (node as YamlScalarNode)?.Value?.Trim() ?? string.Empty;

    private static int LineOf(YamlNode node) => Math.Max(1, (int)node.Start.Line);

    [GeneratedRegex(@"^[a-z][a-z0-9]*(?:_[a-z0-9]+)*$", RegexOptions.CultureInvariant)]
    private static partial Regex SnakeCasePattern();

    [GeneratedRegex(@"^[a-z][a-z0-9]*(?:-[a-z0-9]+)*$", RegexOptions.CultureInvariant)]
    private static partial Regex KebabCasePattern();

    // Permits double underscores (`__`) for .NET hierarchical configuration keys such as CONNECTIONSTRINGS__ADVENTUREWORKS.
    [GeneratedRegex(@"^[A-Z][A-Z0-9]*(?:_{1,2}[A-Z0-9]+)*$", RegexOptions.CultureInvariant)]
    private static partial Regex UpperSnakeCasePattern();

    // Matches static shell writes such as `echo "source-run-id=$val" >> "$GITHUB_OUTPUT"` or `echo 'foo_bar=1'`.
    [GeneratedRegex(@"^(?:echo|printf\s+[^'""\s]*)\s+['""]([A-Za-z][A-Za-z0-9_-]*)(?:=|<<)", RegexOptions.CultureInvariant)]
    private static partial Regex EchoOutputAssignment();

    private enum UsesOwnership
    {
        RepositoryLocal,
        SharedCodebelt,
        External,
    }
}
