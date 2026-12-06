using System.Text.Json;
using Agentic.Tooling.Execution;

namespace Agentic.Tooling.Validation;

internal sealed record TemplateBatchCheck(int ExitCode, string[] Output, double ElapsedSeconds);

internal static class TemplateRegressionBatch
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static async Task<int> RunAsync(string root, TextWriter output, TextWriter diagnostics, CancellationToken cancellationToken)
    {
        var (exitCode, report) = await RunInProcessAsync(root, diagnostics, cancellationToken).ConfigureAwait(false);
        if (report is not null)
        {
            output.WriteLine(JsonSerializer.Serialize(report));
        }

        return exitCode;
    }

    public static async Task<(int ExitCode, IReadOnlyDictionary<string, TemplateBatchCheck>? Results)> RunInProcessAsync(
        string root, TextWriter diagnostics, CancellationToken cancellationToken)
    {
        var work = Directory.CreateTempSubdirectory("agentic-template-suites-");
        var toolingAssembly = typeof(TemplateRegressionBatch).Assembly.Location;
        var preserve = true;
        try
        {
            var items = new ParallelItem[]
            {
                Tooling("scaffold-mtp-lib", "validate-scaffold-mtp", "--repository-root", root, "--scope", "Library"),
                Tooling("scaffold-mtp-app", "validate-scaffold-mtp", "--repository-root", root, "--scope", "App"),
                FileApp("git-remote-release", "collect-release-evidence.cs"),
                Tooling("agent-smith-ref", "validate-agent-smith-ref", "--repository-root", root),
                Tooling("agent-smith", "validate-agent-smith", "--repository-root", root),
                FileApp("dotnet-test", "dotnet-test.cs", "dotnet-test"),
                FileApp("git-visual-commits", "validate-commit.cs"),
                FileApp("dotnet-remote-testing", "remote-test.cs", "dotnet-remote-testing"),
                FileApp("dotnet-segregated-assets", "segregate-assets.cs", "dotnet-segregated-assets"),
                FileApp("dotnet-benchmark", "check-benchmark-requirements.cs", "dotnet-benchmark"),
            };
            var definition = Path.Combine(work.FullName, "items.json");
            await File.WriteAllTextAsync(definition, JsonSerializer.Serialize(new ParallelItemFile(RunParallelCommand.ItemsSchema, items), Json),
                cancellationToken).ConfigureAwait(false);
            using var resultPath = new StringWriter();
            var batchExit = await RunParallelCommand.RunAsync(new RunParallelOptions
            {
                ItemsPath = definition,
                OutputDirectory = Path.Combine(work.FullName, "out"),
                Label = "template regression suites",
                MaxConcurrency = Math.Min(3, Environment.ProcessorCount),
                TimeoutSeconds = 270,
            }, resultPath, diagnostics, cancellationToken).ConfigureAwait(false);

            var path = resultPath.ToString().Trim();
            if (!File.Exists(path))
            {
                diagnostics.WriteLine($"[FAILED] template regression suites | no results (exit {batchExit})");
                return (1, null);
            }

            var document = await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false);
            using var results = JsonDocument.Parse(document);
            var checks = results.RootElement.GetProperty("results").Deserialize<ParallelItemResult[]>(Json)!;
            var report = new Dictionary<string, TemplateBatchCheck>(checks.Length, StringComparer.Ordinal);
            foreach (var check in checks)
            {
                var lines = File.Exists(check.Log) ? await File.ReadAllLinesAsync(check.Log, cancellationToken).ConfigureAwait(false) : [];
                report.Add(check.Name, new TemplateBatchCheck(check.Status == "PASS" ? 0 : check.ExitCode ?? 1, [.. lines, .. check.Details], check.Seconds));
            }

            preserve = batchExit != 0;
            return (batchExit, report);
        }
        finally
        {
            if (preserve)
            {
                diagnostics.WriteLine($"Template regression logs: {work.FullName}");
            }
            else
            {
                work.Delete(recursive: true);
            }
        }

        ParallelItem Tooling(string key, params string[] arguments) => new(key, root, null,
            [new ParallelStep(null, ["dotnet", toolingAssembly, .. arguments])]);

        ParallelItem FileApp(string key, string file, string? skillArgument = null) => new(key, root, null,
            [new ParallelStep(Path.Combine(root, "skills", key, "scripts", file), null),
             new ParallelStep(Path.Combine(root, "scripts", "tests", key + "-tests.cs"), null),
             new ParallelStep(null, skillArgument is null
                 ? ["dotnet", "{build:1}", "{build:0}"]
                 : ["dotnet", "{build:1}", "{build:0}", Path.Combine(root, "skills", skillArgument)])]);
    }
}
