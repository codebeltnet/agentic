using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Agentic.Tooling.CommandLine;
using Agentic.Tooling.Diagnostics;

namespace Codebelt.Agentic.Cli.WorkflowConventions;

/// <summary>
/// CLI entry point for <c>dnx Codebelt.Agentic.Cli --yes -- validate-workflows</c>.
/// Checks Codebelt caller workflow naming conventions across repository workflow files.
/// </summary>
internal static class ValidateWorkflowsCommand
{
    private const string Usage = """
        validate-workflows [--repo-root <path>] [--path <file-or-dir>]... [--json]
        Common: [--progress-file <path>] [--heartbeat-seconds <n>] [--quiet] [--no-heartbeat]
        Checks .github/workflows below --repo-root (default: the current directory), or only the files and directories in --path.
        Exit codes: 0 all conventions met, 1 violations found, 2 usage error or no workflow found.
        """;

    private static readonly JsonSerializerOptions CompactJson = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static Task<int> RunAsync(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        if (args is ["help" or "--help" or "-h"])
        {
            Console.Error.WriteLine(Usage);
            return Task.FromResult(0);
        }

        CommandArguments options;
        string? progressPath;
        try
        {
            options = CommandArguments.Parse(
                args,
                ["reporoot", "path", .. CommandArguments.ObservabilityValues],
                ["json", .. CommandArguments.ObservabilitySwitches],
                repeatable: ["path"]);
            progressPath = options.ProgressTarget();
        }
        catch (ArgumentException exception)
        {
            Console.Error.WriteLine(exception.Message);
            Console.Error.WriteLine(Usage);
            return Task.FromResult(2);
        }

        var repoRoot = Path.GetFullPath(options.Single("reporoot") ?? Directory.GetCurrentDirectory());
        var explicitPaths = options.All("path");
        var emitJson = options.Has("json");

        using var progress = ProgressWriter.Begin(
            "validate-workflows",
            $"validating workflow conventions in {repoRoot}",
            progressPath,
            "validate-workflows",
            options.HeartbeatInterval,
            options.Quiet,
            options.NoHeartbeat);

        try
        {
            var inputs = CollectWorkflowFiles(repoRoot, explicitPaths);
            var report = WorkflowConventionsValidator.ValidateFiles(inputs);

            if (emitJson)
            {
                Console.Out.WriteLine(report.ToJson().ToJsonString(CompactJson));
            }
            else if (report.Passed)
            {
                Console.Out.WriteLine($"PASS: {report.CheckedFiles.Count} workflow file(s) satisfy Codebelt caller naming conventions.");
            }
            else
            {
                foreach (var violation in report.Violations)
                {
                    Console.Out.WriteLine($"{violation.File}:{violation.Line}: [{violation.Rule}] {violation.Message}");
                }
            }

            if (report.Passed)
            {
                progress.Complete($"validated {report.CheckedFiles.Count} workflow file(s)", new { exitCode = 0, files = report.CheckedFiles.Count, violations = 0 });
                return Task.FromResult(0);
            }

            var summary = $"{report.Violations.Count} workflow naming violation(s) across {report.CheckedFiles.Count} file(s)";
            progress.Failed(summary, new { exitCode = 1, files = report.CheckedFiles.Count, violations = report.Violations.Count });
            return Task.FromResult(1);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            Console.Error.WriteLine(exception.Message);
            progress.Failed(exception.Message, new { exitCode = 2 });
            return Task.FromResult(2);
        }
    }

    private static List<(string FileName, string Content)> CollectWorkflowFiles(string repoRoot, IReadOnlyList<string> explicitPaths)
    {
        var files = new List<(string FileName, string Content)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddFile(string fullPath, string displayRoot)
        {
            if (!seen.Add(fullPath))
            {
                return;
            }

            var display = Path.GetRelativePath(displayRoot, fullPath).Replace('\\', '/');
            if (display.StartsWith("..", StringComparison.Ordinal))
            {
                display = Path.GetFileName(fullPath);
            }

            files.Add((display, File.ReadAllText(fullPath, Encoding.UTF8)));
        }

        if (explicitPaths.Count == 0)
        {
            var workflowsDir = Path.Combine(repoRoot, ".github", "workflows");
            if (!Directory.Exists(workflowsDir))
            {
                throw new InvalidOperationException($"Workflow directory '{workflowsDir}' does not exist.");
            }

            foreach (var file in Directory.EnumerateFiles(workflowsDir).Order(StringComparer.Ordinal))
            {
                if (Path.GetExtension(file) is ".yml" or ".yaml")
                {
                    AddFile(file, repoRoot);
                }
            }

            return files;
        }

        foreach (var rawPath in explicitPaths)
        {
            var fullPath = Path.GetFullPath(rawPath, repoRoot);
            if (File.Exists(fullPath))
            {
                AddFile(fullPath, repoRoot);
            }
            else if (Directory.Exists(fullPath))
            {
                foreach (var file in Directory.EnumerateFiles(fullPath, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
                {
                    if (Path.GetExtension(file) is ".yml" or ".yaml")
                    {
                        AddFile(file, repoRoot);
                    }
                }
            }
            else
            {
                throw new InvalidOperationException($"Workflow path '{rawPath}' does not exist.");
            }
        }

        return files;
    }
}
