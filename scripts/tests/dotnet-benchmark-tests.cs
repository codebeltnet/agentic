#!/usr/bin/env dotnet
#:property TargetFramework=net10.0
#:property RollForward=Major
#:property Nullable=enable
#:property PublishAot=false
#:include ../../skills/git-worktree-merge/scripts/GitProcess.cs
#:include ../../tooling/src/Agentic.Tooling/Execution/ExecutableResolver.cs
#:include ../eval-runners/windows-owned-process.cs

using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Agentic.Tooling.Execution;

// Deterministically validates the dotnet-benchmark skill package and its read-only .NET harness detector.
if (args.Length < 2 || !File.Exists(args[0]) || !Directory.Exists(args[1]))
{
    throw new ArgumentException("Pass <built check-benchmark-requirements.dll> <skills/dotnet-benchmark directory>.");
}

var app = Path.GetFullPath(args[0]);
var skillRoot = Path.GetFullPath(args[1]);
var dotnet = ExecutableResolver.Resolve(OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
var failures = new List<string>();
using var stop = new CancellationTokenSource(TimeSpan.FromMinutes(2));

void AddFailure(string message) => failures.Add(message);
void AssertContains(string name, string content, string needle)
{
    if (!content.Contains(needle, StringComparison.Ordinal))
        AddFailure($"{name} is missing required content: {needle}");
}
void AssertFile(string relativePath)
{
    if (!File.Exists(Path.Combine(skillRoot, relativePath.Replace('/', Path.DirectorySeparatorChar))))
        AddFailure($"Missing required file: {relativePath}");
}

string[] requiredFiles =
[
    "SKILL.md",
    "FORMS.md",
    "assets/benchmark.csproj",
    "assets/benchmark-program.cs",
    "assets/benchmark-runner.csproj",
    "assets/comparison-benchmark.cs",
    "assets/operation-benchmark.cs",
    "references/benchmarkdotnet-essentials.md",
    "references/candidate-selection.md",
    "references/codebelt-conventions.md",
    "references/experiment-design.md",
    "references/onboarding.md",
    "references/runner-preflight.md",
    "scripts/check-benchmark-requirements.cs",
    "scripts/ExecutableResolver.cs",
    "scripts/GitProcess.cs",
    "scripts/ProgressFile.cs",
    "scripts/windows-owned-process.cs",
    "evals/evals.json",
];

foreach (var file in requiredFiles) AssertFile(file);

if (failures.Count == 0)
{
    var skillPath = Path.Combine(skillRoot, "SKILL.md");
    var skill = File.ReadAllText(skillPath);
    var skillLines = File.ReadAllLines(skillPath);
    var benchmarkEssentials = File.ReadAllText(Path.Combine(skillRoot, "references", "benchmarkdotnet-essentials.md"));
    if (skillLines.Length > 500) AddFailure($"SKILL.md must stay at or below 500 lines; found {skillLines.Length}");

    var frontmatterEnd = Array.IndexOf(skillLines, "---", 1);
    var nameLine = frontmatterEnd > 0 ? skillLines[..frontmatterEnd].FirstOrDefault(l => Regex.IsMatch(l, @"^name:\s*")) : null;
    var descriptionStart = Array.IndexOf(skillLines, "description: >");
    if (skillLines.Length == 0 || skillLines[0] != "---" || frontmatterEnd < 1 || nameLine != "name: dotnet-benchmark" || descriptionStart < 1 || descriptionStart >= frontmatterEnd)
    {
        AddFailure("SKILL.md frontmatter is missing the expected name and folded description");
    }
    else
    {
        var description = string.Join(' ', skillLines[(descriptionStart + 1)..frontmatterEnd].Select(l => l.Trim()).Where(l => l.Length > 0));
        if (description.Length > 1024) AddFailure($"SKILL.md description exceeds 1024 characters; found {description.Length}");
    }

    foreach (var needle in new[]
    {
        "Read `references/candidate-selection.md`",
        "Read `references/experiment-design.md`",
        "Do not use construction as the baseline for formatting, equality, hashing, parsing, or another unrelated operation.",
        "--list flat",
        "--job dry",
        "Never report performance numbers from a build, discovery listing, dry run, or unexecuted benchmark.",
        "#### Yolo mode",
        "Start a full performance run only after an explicit human instruction to run it now.",
        "Yolo never authorizes a full performance run.",
        "read `references/runner-preflight.md`",
        "--benchmark-type <Namespace.TypeBenchmark>",
        "reports.wouldSkipRequestedBenchmark",
        "complete BenchmarkDotNet summary",
        "When a parameter is only size or payload",
        "Semantic preflight",
        "independently derived exact expected result",
        "Successful execution is not a correctness oracle.",
        "do the baseline and candidate perform equivalent consumer-visible work over identical logical input?",
        "After the first valid full result",
    })
    {
        AssertContains("SKILL.md", skill, needle);
    }

    var forms = File.ReadAllText(Path.Combine(skillRoot, "FORMS.md"));
    AssertContains("FORMS.md", forms, "## Yolo mode override");
    AssertContains("FORMS.md", forms, "skip `candidate_plan_confirmation`");
    AssertContains("FORMS.md", forms, "explicit human instruction to start a full performance run");

    var comparison = File.ReadAllText(Path.Combine(skillRoot, "assets", "comparison-benchmark.cs"));
    var operation = File.ReadAllText(Path.Combine(skillRoot, "assets", "operation-benchmark.cs"));
    foreach (var required in new[] { "[MemoryDiagnoser]", "[GlobalSetup]", "[Params(", "Baseline = true", "{EQUIVALENCE_CHECK}" })
        AssertContains("assets/comparison-benchmark.cs", comparison, required);
    if (comparison.Split("Baseline = true", StringSplitOptions.None).Length - 1 != 1)
        AddFailure("assets/comparison-benchmark.cs must contain exactly one Baseline = true marker");
    foreach (var required in new[] { "[MemoryDiagnoser]", "[GlobalSetup]", "[Params(", "{SUT_CALL}" })
        AssertContains("assets/operation-benchmark.cs", operation, required);
    if (Regex.IsMatch(operation, @"\[Benchmark\([^\]]*Baseline\s*=\s*true"))
        AddFailure("assets/operation-benchmark.cs must not fabricate a baseline");

    var runner = File.ReadAllText(Path.Combine(skillRoot, "assets", "benchmark-program.cs"));
    AssertContains("assets/benchmark-program.cs", runner, "return c{RUNTIME_JOBS};");
    AssertContains("assets/benchmark-program.cs", runner, "{RUNTIME_USINGS}");
    AssertContains("assets/benchmark-program.cs", runner, "{RUNTIME_SETUP}");
    AssertContains("assets/benchmark-program.cs", runner, "public class Program");

    var runnerPreflight = File.ReadAllText(Path.Combine(skillRoot, "references", "runner-preflight.md"));
    AssertContains("references/runner-preflight.md", runnerPreflight, "SkipBenchmarksWithReports = true");
    AssertContains("references/runner-preflight.md", runnerPreflight, "reports/tuning/");
    AssertContains("references/runner-preflight.md", runnerPreflight, "Anti-thrashing rule");

    var experimentDesign = File.ReadAllText(Path.Combine(skillRoot, "references", "experiment-design.md"));
    foreach (var needle in new[]
    {
        "## Workload invariants",
        "## Benchmark validity gate",
        "## Deferred execution and terminal operations",
        "## Semantic preflight",
        "Successful execution is not a correctness oracle.",
        "do the baseline and candidate perform equivalent consumer-visible work over identical logical input?",
        "Do not benchmark a homogeneous all-match store and call it type filtering unless the all-match path is the actual subject.",
    })
    {
        AssertContains("references/experiment-design.md", experimentDesign, needle);
    }

    AssertContains("references/benchmarkdotnet-essentials.md", benchmarkEssentials, "one warmup iteration plus controlled iteration counts");
    AssertContains("references/benchmarkdotnet-essentials.md", benchmarkEssentials, "## Deferred pipelines and terminal operations");
    AssertContains("references/benchmarkdotnet-essentials.md", benchmarkEssentials, "## Result-validity gate");

    try
    {
        using var evalDoc = JsonDocument.Parse(File.ReadAllText(Path.Combine(skillRoot, "evals", "evals.json")));
        var root = evalDoc.RootElement;
        if (root.GetProperty("skill_name").GetString() != "dotnet-benchmark") AddFailure("evals/evals.json skill_name must be dotnet-benchmark");
        var evals = root.GetProperty("evals").EnumerateArray().ToList();
        if (evals.Count < 12) AddFailure("evals/evals.json must include at least twelve diverse evals");
        if (!evals.Any(e => Regex.IsMatch(e.GetProperty("prompt").GetString() ?? "", "yolo", RegexOptions.IgnoreCase))) AddFailure("evals/evals.json must include a yolo-mode interaction eval");
        if (!evals.Any(e => (e.GetProperty("prompt").GetString() ?? "").Contains("LegacyAliasQuery", StringComparison.Ordinal))) AddFailure("evals/evals.json must include the invalid parameter-matrix and drifting-selectivity eval");
        if (!evals.Any(e => (e.GetProperty("prompt").GetString() ?? "").Contains("InMemoryTestStore benchmark", StringComparison.Ordinal))) AddFailure("evals/evals.json must include the semantic-preflight workload validation eval");
        if (!evals.Any(e => (e.GetProperty("prompt").GetString() ?? "").Contains("TraitFilter helper only runs in test discovery", StringComparison.Ordinal))) AddFailure("evals/evals.json must include the proportionate-stopping eval");

        var ids = evals.Select(e => e.GetProperty("id").GetInt32()).ToList();
        if (ids.Distinct().Count() != ids.Count) AddFailure("evals/evals.json contains duplicate eval IDs");
        foreach (var eval in evals)
        {
            var id = eval.GetProperty("id").GetInt32();
            if (string.IsNullOrWhiteSpace(eval.GetProperty("prompt").GetString())
                || string.IsNullOrWhiteSpace(eval.GetProperty("expected_output").GetString())
                || eval.GetProperty("expectations").GetArrayLength() < 1)
            {
                AddFailure($"Eval {id} must include a prompt, expected_output, and expectations");
            }
            if (eval.TryGetProperty("files", out var filesProp) && filesProp.ValueKind == JsonValueKind.Array)
            {
                foreach (var f in filesProp.EnumerateArray())
                {
                    var fixture = f.GetString();
                    if (!string.IsNullOrWhiteSpace(fixture) && !File.Exists(Path.Combine(skillRoot, fixture.Replace('/', Path.DirectorySeparatorChar))))
                        AddFailure($"Eval {id} references missing fixture: {fixture}");
                }
            }
        }
    }
    catch (Exception exception)
    {
        AddFailure($"evals/evals.json is invalid: {exception.Message}");
    }

    var evalFixtureRoot = Path.Combine(skillRoot, "evals", "files");
    if (Directory.Exists(evalFixtureRoot))
    {
        foreach (var dir in Directory.EnumerateDirectories(evalFixtureRoot, "*", SearchOption.AllDirectories))
        {
            var name = Path.GetFileName(dir);
            if (name is "obj" or "bin" or "BenchmarkDotNet.Artifacts")
                AddFailure($"Eval fixtures must not contain generated artifact directories: {Path.GetRelativePath(skillRoot, dir)}");
        }
    }
}

var tempRoot = Path.GetFullPath(Path.GetTempPath());
var fixtureRoot = Path.Combine(tempRoot, "dotnet-benchmark-validator-" + Guid.NewGuid().ToString("N"));
try
{
    Directory.CreateDirectory(Path.Combine(fixtureRoot, "tuning", "Acme.Core.Benchmarks"));
    Directory.CreateDirectory(Path.Combine(fixtureRoot, "tooling", "bdn-runner"));
    Directory.CreateDirectory(Path.Combine(fixtureRoot, "reports", "tuning"));
    File.WriteAllText(Path.Combine(fixtureRoot, "Acme.sln"), "");
    File.WriteAllText(Path.Combine(fixtureRoot, "Directory.Packages.props"), """<Project><ItemGroup><PackageVersion Include="BenchmarkDotNet" Version="1.0.0" /></ItemGroup></Project>""");
    File.WriteAllText(Path.Combine(fixtureRoot, "Directory.Build.props"), """<Project><PropertyGroup><IsBenchmarkProject>false</IsBenchmarkProject><IsToolingProject>false</IsToolingProject></PropertyGroup></Project>""");
    File.WriteAllText(Path.Combine(fixtureRoot, "tuning", "Acme.Core.Benchmarks", "Acme.Core.Benchmarks.csproj"), """<Project Sdk="Microsoft.NET.Sdk" />""");
    File.WriteAllText(Path.Combine(fixtureRoot, "tooling", "bdn-runner", "bdn-runner.csproj"), """<Project Sdk="Microsoft.NET.Sdk"><ItemGroup><PackageReference Include="Codebelt.Extensions.BenchmarkDotNet.Console" /></ItemGroup></Project>""");
    File.WriteAllText(Path.Combine(fixtureRoot, "tooling", "bdn-runner", "Program.cs"), "using Codebelt.Extensions.BenchmarkDotNet; using Codebelt.Extensions.BenchmarkDotNet.Console; using BenchmarkDotNet.Environments; public class Program { public static void Main(string[] args) { BenchmarkProgram.Run(args, o => { o.SkipBenchmarksWithReports = true; o.ConfigureBenchmarkDotNet(c => { var slimJob = BenchmarkWorkspaceOptions.Slim; return c.AddJob(slimJob.WithRuntime(CoreRuntime.Core90)); }); }); } }");
    File.WriteAllText(Path.Combine(fixtureRoot, "reports", "tuning", "Acme.Core.WidgetBenchmark-report-github.md"), "# existing report");

    var progressPath = Path.Combine(tempRoot, "dotnet-benchmark-progress-" + Guid.NewGuid().ToString("N") + ".json");
    try
    {
        var run = await Git.RunProcessAsync(
            Git.CreateStartInfo(dotnet, fixtureRoot, [app, "--repo-root", fixtureRoot, "--benchmark-type", "Acme.Core.WidgetBenchmark", "--skip-sdk-check", "--progress-file", progressPath]),
            stop.Token);
        if (run.Code != 0)
        {
            AddFailure($"Harness detector exited {run.Code}: {run.Error}");
        }
        else
        {
            using var doc = JsonDocument.Parse(run.Output);
            var detected = doc.RootElement;
            if (detected.GetProperty("solutionFormat").GetString() != "sln"
                || !detected.GetProperty("centralPackageManagement").GetBoolean()
                || !detected.GetProperty("centralizesBenchmarkConventions").GetBoolean())
            {
                AddFailure("Harness detector did not recognize the fixture solution, CPM, and centralized conventions");
            }
            if (detected.GetProperty("sdk").GetProperty("status").GetString() != "skipped")
            {
                AddFailure("Harness detector did not report the intentional skipped SDK probe distinctly");
            }
            if (detected.GetProperty("benchmarkProjects").GetArrayLength() != 1
                || detected.GetProperty("runner").GetProperty("name").GetString() != "bdn-runner"
                || !detected.GetProperty("harnessReady").GetBoolean())
            {
                AddFailure("Harness detector did not recognize the existing benchmark project and runner");
            }
            var runnerNode = detected.GetProperty("runner");
            var runtimes = runnerNode.GetProperty("configuredRuntimes").EnumerateArray().Select(e => e.GetString()).ToList();
            if (!runnerNode.GetProperty("skipBenchmarksWithReports").GetBoolean()
                || !runnerNode.GetProperty("usesSlimJob").GetBoolean()
                || !runtimes.Contains("CoreRuntime.Core90"))
            {
                AddFailure("Harness detector did not recognize report skipping, the Slim job, and configured runtime");
            }
            var reportsNode = detected.GetProperty("reports");
            if (!reportsNode.GetProperty("wouldSkipRequestedBenchmark").GetBoolean()
                || reportsNode.GetProperty("matchingReportFiles").GetArrayLength() != 1)
            {
                AddFailure("Harness detector did not identify the matching report that suppresses the requested benchmark type");
            }
            if (!run.Error.Contains("[START]", StringComparison.Ordinal) || !run.Error.Contains("[COMPLETE]", StringComparison.Ordinal))
            {
                AddFailure("Harness detector did not emit stderr [START] and [COMPLETE] lines");
            }
            using var progressDoc = JsonDocument.Parse(File.ReadAllText(progressPath));
            if (progressDoc.RootElement.GetProperty("state").GetString() != "succeeded")
            {
                AddFailure("Harness detector progress file did not record succeeded terminal state");
            }
        }

        // Real SDK probe check (without --skip-sdk-check) and PowerShell-style option compatibility.
        var liveRun = await Git.RunProcessAsync(
            Git.CreateStartInfo(dotnet, fixtureRoot, [app, "-RepoRoot", fixtureRoot, "--quiet", "--no-heartbeat"]),
            stop.Token);
        if (liveRun.Code != 0)
        {
            AddFailure($"Live SDK detector check exited {liveRun.Code}: {liveRun.Error}");
        }
        else
        {
            using var liveDoc = JsonDocument.Parse(liveRun.Output);
            if (!liveDoc.RootElement.GetProperty("sdk").GetProperty("available").GetBoolean()
                || liveDoc.RootElement.GetProperty("sdk").GetProperty("status").GetString() != "available")
            {
                AddFailure("Live SDK probe did not detect the installed .NET SDK");
            }
            if (liveRun.Error.Contains("[START]", StringComparison.Ordinal))
            {
                AddFailure("--quiet should suppress [START] on stderr");
            }
        }

        // Progress file overlap rejection.
        var overlap = await Git.RunProcessAsync(
            Git.CreateStartInfo(dotnet, fixtureRoot, [app, "--repo-root", fixtureRoot, "--skip-sdk-check", "--progress-file", Path.Combine(fixtureRoot, "Directory.Packages.props")]),
            stop.Token);
        if (overlap.Code != 2)
        {
            AddFailure($"Progress file overlapping Directory.Packages.props should exit 2, got {overlap.Code}");
        }
    }
    finally
    {
        if (File.Exists(progressPath)) File.Delete(progressPath);
    }
}
finally
{
    var resolvedFixture = Path.GetFullPath(fixtureRoot);
    if (resolvedFixture.StartsWith(tempRoot, StringComparison.OrdinalIgnoreCase) && Directory.Exists(resolvedFixture))
    {
        Directory.Delete(resolvedFixture, recursive: true);
    }
}

if (failures.Count > 0)
{
    foreach (var failure in failures) Console.Error.WriteLine($"[FAIL] {failure}");
    return 1;
}

Console.Out.WriteLine("[PASS] dotnet-benchmark skill structure, templates, eval fixtures, and harness detector are valid.");
return 0;
