using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Agentic.Evals;

/// <summary>Inputs for <see cref="EvalReport.GenerateAsync"/>. Unset paths take the package defaults.</summary>
internal sealed record EvalReportOptions(
    string? OutputPath = null,
    string? BenchmarkPath = null,
    string? BenchmarkMarkdownPath = null,
    string? SkillCreatorPath = null,
    string? TemplatePath = null,
    string? PythonPath = null,
    int PythonTimeoutSeconds = 600,
    bool RequireComplete = false);

/// <summary>
/// Adapts the canonical results of a finalized package to Anthropic skill-creator's benchmark and viewer tools and writes
/// the first-party side-by-side <c>report.html</c>. The upstream aggregator and viewer are the packaged, unmodified
/// third-party Python tools (exception X1); they run in CPython UTF-8 Mode so non-ASCII evidence survives on Windows.
/// No model or grader is started here: grading must already be present in the canonical results.
/// </summary>
internal static partial class EvalReport
{
    private static readonly string[] Configurations = ["with_skill", "without_skill"];

    private static readonly HashSet<string> TextExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".txt", ".md", ".json", ".csv", ".py", ".js", ".ts", ".tsx", ".jsx", ".yaml", ".yml", ".xml", ".html", ".css", ".sh",
        ".rb", ".go", ".rs", ".java", ".c", ".cpp", ".h", ".hpp", ".sql", ".r", ".toml",
    };

    private static readonly Dictionary<string, string> ImageTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        [".png"] = "image/png",
        [".jpg"] = "image/jpeg",
        [".jpeg"] = "image/jpeg",
        [".gif"] = "image/gif",
        [".svg"] = "image/svg+xml",
        [".webp"] = "image/webp",
    };

    // The report data is embedded in a <script> element: the default encoder escapes '<', '>', '&' and quotes, so the
    // payload cannot close the element whatever the evidence contains.
    private static readonly JsonSerializerOptions EmbeddedJson = new() { WriteIndented = false };

    public static async Task<JsonObject> GenerateAsync(string iterationDirectory, EvalReportOptions? options = null, TextWriter? log = null, CancellationToken cancellationToken = default)
    {
        options ??= new EvalReportOptions();
        log ??= TextWriter.Null;
        var iteration = EvalResultBridge.RequireIteration(iterationDirectory);
        var manifest = EvalResultBridge.ReadManifest(iteration);
        var freeze = ExecutionFreeze.Verify(iteration, requireOrchestrationState: true);
        EvalResultBridge.AssertPhaseOneSuccess(freeze.Aggregate, "Report generation Phase 1");
        var records = EvalManifestPaths.GetRunRecords(iteration, manifest);
        var validation = EvalManifestPaths.ValidateManifestResults(iteration, manifest, records, requireComplete: true);
        if (!validation.Success)
        {
            throw new InvalidOperationException(string.Join(Environment.NewLine, validation.Errors));
        }

        foreach (var warning in validation.Warnings)
        {
            await log.WriteLineAsync($"[WARN] {warning}").ConfigureAwait(false);
        }

        if (!validation.Complete)
        {
            throw new InvalidOperationException($"Evaluation completion gate failed: expected {validation.ExpectedArmCount} bridged terminal arms, found {validation.BridgedResults}.");
        }

        var skillCreator = ResolveSkillCreator(iteration, options.SkillCreatorPath);
        var template = ResolveTemplate(iteration, manifest, options.TemplatePath);
        var python = options.PythonPath ?? ResolvePython();
        var workspace = Path.Combine(iteration, ".skill-creator-report");
        var skillName = Text(manifest["skill_name"]);
        var evalEntries = WriteUpstreamWorkspace(manifest, records, iteration, workspace);

        await RunPythonAsync(python, Path.Combine(skillCreator, "scripts", "aggregate_benchmark.py"), [workspace, "--skill-name", skillName], options.PythonTimeoutSeconds, log, cancellationToken).ConfigureAwait(false);

        var workspaceBenchmark = Path.Combine(workspace, "benchmark.json");
        if (!File.Exists(workspaceBenchmark))
        {
            throw new InvalidOperationException($"Missing JSON file '{workspaceBenchmark}'.");
        }

        var benchmark = EvalPaths.ReadJsonNode(workspaceBenchmark).AsObject();
        var runs = (benchmark["runs"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        // Collecting results before grading writes a partial report; only finalization asserts that every arm was graded
        // into the benchmark and that every report artifact exists.
        if (options.RequireComplete && runs.Count == 0)
        {
            throw new InvalidOperationException("Evaluation completion gate failed: benchmark output contains zero completed runs.");
        }

        if (options.RequireComplete && (runs.Count != validation.ExpectedArmCount || runs.Count != validation.BridgedResults))
        {
            throw new InvalidOperationException($"Evaluation completion gate failed: benchmark completed-run count {runs.Count} does not match expected bridged count {validation.BridgedResults} of {validation.ExpectedArmCount}.");
        }

        var models = new List<string>();
        foreach (var record in OrderedArms(manifest, records))
        {
            if (!File.Exists(record.ResultPath)) continue;
            var model = Text(EvalPaths.ReadJsonNode(record.ResultPath)["model"]);
            if (!string.IsNullOrWhiteSpace(model) && !models.Contains(model, StringComparer.Ordinal)) models.Add(model);
        }

        var metadata = benchmark["metadata"] as JsonObject ?? [];
        benchmark["metadata"] = metadata;
        metadata["runs_per_configuration"] = 1;
        metadata["executor_model"] = models.Count == 0 ? "model not recorded" : string.Join(", ", models);
        metadata["analyzer_model"] = "external skill-creator evaluator";
        metadata["evals_run"] = new JsonArray(evalEntries.Select(e => (JsonNode?)JsonValue.Create(e.EvalId)).ToArray());
        metadata["skill_exposure"] = PropertyOrDefault(manifest["skill_instructions"] as JsonObject, "exposure_mode", "legacy");
        foreach (var run in runs)
        {
            var match = evalEntries.FirstOrDefault(e => e.EvalId == EvalPaths.ReadInt(run["eval_id"]));
            if (match.EvalName is not null) run["eval_name"] = match.EvalName;
        }

        var benchmarkOutput = options.BenchmarkPath ?? Path.Combine(iteration, "benchmark.json");
        var tokenRow = ApplyTokenMetrics(benchmark, runs, records);
        var markdownOutput = options.BenchmarkMarkdownPath ?? Path.Combine(iteration, "benchmark.md");
        EvalPaths.WriteJsonFile(benchmarkOutput, benchmark);
        EvalPaths.WriteJsonFile(workspaceBenchmark, benchmark);

        var workspaceMarkdown = Path.Combine(workspace, "benchmark.md");
        var markdown = (await File.ReadAllTextAsync(workspaceMarkdown, EvalPaths.Utf8NoBom, cancellationToken).ConfigureAwait(false))
            .Replace("3 runs each per configuration", "1 run each per configuration", StringComparison.Ordinal)
            .Replace("<model-name>", Text(metadata["executor_model"]), StringComparison.Ordinal);
        markdown = TokensRow().Replace(markdown, tokenRow.Replace("$", "$$", StringComparison.Ordinal));
        WriteText(markdownOutput, markdown);
        WriteText(workspaceMarkdown, markdown);

        var htmlOutput = options.OutputPath ?? Path.Combine(iteration, "report.html");
        var upstreamHtml = Path.Combine(iteration, "skill-creator-report.html");
        await RunPythonAsync(
            python, Path.Combine(skillCreator, "eval-viewer", "generate_review.py"),
            [workspace, "--skill-name", skillName, "--benchmark", benchmarkOutput, "--static", upstreamHtml],
            options.PythonTimeoutSeconds, log, cancellationToken).ConfigureAwait(false);

        WriteFirstPartyReport(manifest, records, validation, iteration, htmlOutput, template, benchmark);

        foreach (var output in options.RequireComplete ? new[] { benchmarkOutput, markdownOutput, upstreamHtml, htmlOutput } : Array.Empty<string>())
        {
            if (!File.Exists(output) || new FileInfo(output).Length == 0)
            {
                throw new InvalidOperationException($"Evaluation completion gate failed: report artifact '{output}' is missing or empty.");
            }
        }

        return new JsonObject
        {
            ["schema"] = "codebeltnet/agentic/eval-report/1",
            ["iteration"] = iteration,
            ["skill_creator"] = skillCreator,
            ["benchmark"] = benchmarkOutput,
            ["benchmark_markdown"] = markdownOutput,
            ["upstream_html"] = upstreamHtml,
            ["html"] = htmlOutput,
            ["bridged_arms"] = validation.BridgedResults,
            ["expected_arms"] = validation.ExpectedArmCount,
        };
    }

    internal static string ResolveSkillCreator(string iteration, string? requested)
    {
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(requested)) candidates.Add(requested);
        // Preparation always packages the tools at this fixed path. The manifest value is not trusted: it would let a
        // package name any directory, inside or outside it, whose Python scripts then run.
        candidates.Add(EvalPaths.ResolveContainedPath(iteration, "tools/skill-creator", "report.skill_creator", "Directory", requireExists: false));
        var environmentPath = Environment.GetEnvironmentVariable("SKILL_CREATOR_PATH");
        if (!string.IsNullOrWhiteSpace(environmentPath)) candidates.Add(environmentPath);
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(profile))
        {
            candidates.Add(Path.Combine(profile, ".agents", "skills", "skill-creator"));
            candidates.Add(Path.Combine(profile, ".claude", "skills", "skill-creator"));
            candidates.Add(Path.Combine(profile, ".gemini", "antigravity-cli", "skills", "skill-creator"));
        }

        foreach (var candidate in candidates)
        {
            if (File.Exists(Path.Combine(candidate, "scripts", "aggregate_benchmark.py"))
                && File.Exists(Path.Combine(candidate, "eval-viewer", "generate_review.py"))
                && File.Exists(Path.Combine(candidate, "eval-viewer", "viewer.html")))
            {
                return Path.GetFullPath(candidate);
            }
        }

        throw new InvalidOperationException("Anthropic skill-creator eval tools were not found. Prepare the package with skill-creator available, or pass --skill-creator / set SKILL_CREATOR_PATH. Expected scripts/aggregate_benchmark.py and eval-viewer/generate_review.py.");
    }

    internal static string ResolvePython()
    {
        foreach (var name in new[] { "python", "python3", "py" })
        {
            var command = RunnerEnvironment.ResolveExternalCommand(name);
            if (command is not null && command.Prefix.Count == 0) return command.FileName;
        }

        throw new InvalidOperationException("Python is required to run Anthropic skill-creator aggregation and the eval viewer.");
    }

    private static string ResolveTemplate(string iteration, JsonObject manifest, string? requested)
    {
        var path = requested;
        if (string.IsNullOrWhiteSpace(path))
        {
            // A package-declared template stays a safe relative path inside the iteration, also through links.
            var declared = Text((manifest["report"] as JsonObject)?["template"]);
            path = EvalPaths.ResolveContainedPath(iteration, string.IsNullOrWhiteSpace(declared) ? "tools/eval-report-template.html" : declared, "report.template", "File", requireExists: false);
        }

        if (!File.Exists(path))
        {
            throw new InvalidOperationException($"Missing first-party eval report template '{path}'.");
        }

        return path;
    }

    private static async Task RunPythonAsync(string python, string script, IReadOnlyList<string> arguments, int timeoutSeconds, TextWriter log, CancellationToken cancellationToken)
    {
        // CPython UTF-8 Mode for the packaged upstream tools, without modifying them: equivalent to `python -X utf8`,
        // and honored by the `py` launcher, which does not reliably forward -X options.
        var environment = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (System.Collections.DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            environment[(string)entry.Key] = (string?)entry.Value ?? string.Empty;
        }

        environment["PYTHONUTF8"] = "1";
        environment["PYTHONIOENCODING"] = "utf-8";
        var result = await RunnerEnvironment.InvokeProcessAsync(
            python, [script, .. arguments], Path.GetDirectoryName(script)!, environment,
            timeoutSeconds: timeoutSeconds, ownWindowsProcessTree: true, utf8Output: true, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (result.TimedOut)
        {
            throw new InvalidOperationException($"Python script '{script}' exceeded its {timeoutSeconds}-second deadline.");
        }

        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException($"Python script '{script}' failed with exit code {result.ExitCode}:\n{result.Stdout}{result.Stderr}");
        }

        foreach (var line in (result.Stdout + result.Stderr).Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            await log.WriteLineAsync(line.TrimEnd('\r')).ConfigureAwait(false);
        }
    }

    private static List<(int EvalId, string EvalName)> WriteUpstreamWorkspace(JsonObject manifest, IReadOnlyList<ManifestRunRecord> records, string iteration, string workspace)
    {
        Directory.CreateDirectory(workspace);
        var entries = new List<(int, string)>();
        foreach (var entry in (manifest["evals"] as JsonArray ?? []).OfType<JsonObject>())
        {
            var evalId = EvalPaths.ReadInt(entry["eval_id"]);
            var evalName = Text(entry["eval_name"]);
            var first = records.FirstOrDefault(r => r.EvalId == evalId)
                ?? throw new InvalidOperationException($"{evalName} does not have manifest-declared arm paths.");
            var metadata = EvalPaths.ReadJsonNode(first.MetadataPath).AsObject();
            var evalFolder = Path.Combine(workspace, $"eval-{evalId}-{SafeSegment(evalName)}");
            Directory.CreateDirectory(evalFolder);
            var upstreamMetadata = new JsonObject
            {
                ["eval_id"] = EvalPaths.ReadInt(metadata["eval_id"]),
                ["eval_name"] = Text(metadata["eval_name"]),
                ["prompt"] = Text(metadata["prompt"]),
                ["expected_output"] = Text(metadata["expected_output"]),
                ["expectations"] = metadata["assertions"]?.DeepClone() ?? new JsonArray(),
            };
            EvalPaths.WriteJsonFile(Path.Combine(evalFolder, "eval_metadata.json"), upstreamMetadata);
            entries.Add((evalId, evalName));
            var assertions = Assertions(metadata);

            foreach (var configuration in Configurations)
            {
                var configurationDirectory = Path.Combine(evalFolder, configuration);
                var runDirectory = Path.Combine(configurationDirectory, "run-1");
                var outputs = Path.Combine(runDirectory, "outputs");
                Directory.CreateDirectory(outputs);
                EvalPaths.WriteJsonFile(Path.Combine(configurationDirectory, "eval_metadata.json"), upstreamMetadata.DeepClone());
                var record = SingleArm(records, evalId, configuration, evalName);
                if (!File.Exists(record.ResultPath)) continue;

                var result = EvalPaths.ReadJsonNode(record.ResultPath).AsObject();
                var output = Text(result["output"]);
                if (!string.IsNullOrWhiteSpace(output)) WriteText(Path.Combine(outputs, "response.txt"), output);
                var transcript = Text(result["transcript"]);
                if (!string.IsNullOrWhiteSpace(transcript)) WriteText(Path.Combine(outputs, "transcript.md"), transcript);
                if (result["isolation"] is JsonNode isolation) EvalPaths.WriteJsonFile(Path.Combine(outputs, "isolation.json"), isolation.DeepClone());

                var index = 0;
                foreach (var source in OutputFileSources(result, Path.GetDirectoryName(record.RunManifestPath)!, record.EvalDirectory, iteration))
                {
                    File.Copy(source, Path.Combine(outputs, $"{index:D2}-{Path.GetFileName(source)}"), overwrite: true);
                    index++;
                }

                WriteUpstreamGrading(result, runDirectory, assertions);
            }
        }

        return entries;
    }

    private static void WriteUpstreamGrading(JsonObject result, string runDirectory, IReadOnlyList<string> assertions)
    {
        var grades = Grades(result, assertions);
        if (grades.Count == 0 || grades.All(g => g["passed"] is null)) return;

        var passed = grades.Count(g => g["passed"] is JsonValue v && v.GetValueKind() == JsonValueKind.True);
        var failed = grades.Count(g => g["passed"] is JsonValue v && v.GetValueKind() == JsonValueKind.False);
        var timing = new JsonObject();
        if (Present(result["duration_seconds"]) && double.TryParse(Text(result["duration_seconds"]), NumberStyles.Float, CultureInfo.InvariantCulture, out var duration))
        {
            timing["duration_ms"] = Math.Round(duration * 1000, 0);
            timing["total_duration_seconds"] = duration;
        }

        if (Present(result["total_tokens"]) && double.TryParse(Text(result["total_tokens"]), NumberStyles.Float, CultureInfo.InvariantCulture, out var tokens))
        {
            timing["total_tokens"] = (long)Math.Round(tokens);
        }

        EvalPaths.WriteJsonFile(Path.Combine(runDirectory, "timing.json"), timing);
        JsonNode? errorsEncountered = null;
        if (Present(result["exit_status"]))
        {
            errorsEncountered = long.TryParse(Text(result["exit_status"]), NumberStyles.Integer, CultureInfo.InvariantCulture, out var exit) && exit == 0 ? 0 : 1;
        }

        EvalPaths.WriteJsonFile(Path.Combine(runDirectory, "grading.json"), new JsonObject
        {
            ["expectations"] = new JsonArray(grades.Select(g => (JsonNode?)new JsonObject
            {
                ["text"] = Text(g["text"]),
                ["passed"] = g["passed"]?.DeepClone(),
                ["evidence"] = g["evidence"] is null ? "No evidence recorded." : Text(g["evidence"]),
            }).ToArray()),
            ["summary"] = new JsonObject
            {
                ["passed"] = passed,
                ["failed"] = failed,
                ["total"] = grades.Count,
                ["pass_rate"] = Math.Round((double)passed / grades.Count, 4),
            },
            ["execution_metrics"] = new JsonObject
            {
                ["total_tool_calls"] = result["tool_calls"]?.DeepClone(),
                ["errors_encountered"] = errorsEncountered,
            },
            // The upstream aggregator reads timing.json when grading.json claims no duration; keeping the portable timing
            // in that sibling file preserves both elapsed time and token usage through aggregation.
            ["claims"] = new JsonArray(),
            ["user_notes_summary"] = new JsonObject
            {
                ["uncertainties"] = new JsonArray(),
                ["needs_review"] = new JsonArray(),
                ["workarounds"] = new JsonArray(),
            },
        });
    }

    /// <summary>
    /// Upstream substitutes zero (or output characters) for missing usage. Restores the canonical token metric without
    /// modifying the packaged third-party tools and returns the matching benchmark.md table row.
    /// </summary>
    internal static string ApplyTokenMetrics(JsonObject benchmark, IReadOnlyList<JsonObject> runs, IReadOnlyList<ManifestRunRecord> records)
    {
        foreach (var run in runs)
        {
            var matches = records.Where(r => r.EvalId == EvalPaths.ReadInt(run["eval_id"]) && r.Configuration == Text(run["configuration"])).ToList();
            if (matches.Count != 1) throw new InvalidOperationException("Benchmark token metric requires exactly one canonical result per arm.");
            var canonical = EvalPaths.ReadJsonNode(matches[0].ResultPath).AsObject();
            var result = run["result"] as JsonObject ?? [];
            run["result"] = result;
            result["tokens"] = canonical["total_tokens"]?.DeepClone();
        }

        var summary = benchmark["run_summary"] as JsonObject ?? [];
        benchmark["run_summary"] = summary;
        var stats = new Dictionary<string, (double Mean, double StdDev)?>();
        foreach (var configuration in Configurations)
        {
            var configurationRuns = runs.Where(r => Text(r["configuration"]) == configuration).ToList();
            var values = configurationRuns
                .Select(r => (r["result"] as JsonObject)?["tokens"])
                .Where(v => v is JsonValue value && value.GetValueKind() == JsonValueKind.Number)
                .Select(v => v!.GetValue<double>())
                .ToList();
            var target = summary[configuration] as JsonObject ?? [];
            summary[configuration] = target;

            // A whole-configuration comparison is unavailable if any arm lacks usage.
            if (values.Count == 0 || values.Count != configurationRuns.Count)
            {
                target["tokens"] = null;
                stats[configuration] = null;
                continue;
            }

            var mean = values.Average();
            var stddev = values.Count > 1 ? Math.Round(Math.Sqrt(values.Sum(v => Math.Pow(v - mean, 2)) / (values.Count - 1)), 4) : 0.0;
            target["tokens"] = new JsonObject
            {
                ["mean"] = Math.Round(mean, 4),
                ["stddev"] = stddev,
                ["min"] = values.Min(),
                ["max"] = values.Max(),
            };
            stats[configuration] = (Math.Round(mean, 4), stddev);
        }

        var with = stats["with_skill"];
        var without = stats["without_skill"];
        var delta = with is null || without is null ? null : (with.Value.Mean - without.Value.Mean).ToString("+0;-0;+0", CultureInfo.InvariantCulture);
        var deltaObject = summary["delta"] as JsonObject ?? [];
        summary["delta"] = deltaObject;
        deltaObject["tokens"] = delta;
        static string Describe((double Mean, double StdDev)? value) =>
            value is null ? "unavailable" : string.Format(CultureInfo.InvariantCulture, "{0:F0} ± {1:F0}", value.Value.Mean, value.Value.StdDev);
        return $"| Tokens | {Describe(with)} | {Describe(without)} | {delta ?? "unavailable"} |";
    }

    private static void WriteFirstPartyReport(
        JsonObject manifest, IReadOnlyList<ManifestRunRecord> records, ManifestResultsValidation validation,
        string iteration, string outputPath, string templatePath, JsonObject benchmark)
    {
        var evals = new JsonArray();
        var models = new List<string>();
        foreach (var entry in (manifest["evals"] as JsonArray ?? []).OfType<JsonObject>())
        {
            var evalId = EvalPaths.ReadInt(entry["eval_id"]);
            var evalName = Text(entry["eval_name"]);
            var first = records.FirstOrDefault(r => r.EvalId == evalId)
                ?? throw new InvalidOperationException($"{evalName} does not have manifest-declared arm paths.");
            var metadata = EvalPaths.ReadJsonNode(first.MetadataPath).AsObject();
            var assertions = Assertions(metadata);
            var runMap = new JsonObject();
            foreach (var configuration in Configurations)
            {
                var record = SingleArm(records, evalId, configuration, evalName);
                if (!File.Exists(record.ResultPath))
                {
                    runMap[configuration] = null;
                    continue;
                }

                var result = EvalPaths.ReadJsonNode(record.ResultPath).AsObject();
                var run = ReportRun(result, configuration, EvalPaths.ReadInt(metadata["eval_id"]), assertions, Path.GetDirectoryName(record.RunManifestPath)!, record.EvalDirectory, iteration);
                var model = Text(run["model"]);
                if (!string.IsNullOrWhiteSpace(model) && !models.Contains(model, StringComparer.Ordinal)) models.Add(model);
                runMap[configuration] = run;
            }

            evals.Add(new JsonObject
            {
                ["id"] = EvalPaths.ReadInt(metadata["eval_id"]),
                ["name"] = Text(metadata["eval_name"]),
                ["prompt"] = Text(metadata["prompt"]),
                ["expected_output"] = Text(metadata["expected_output"]),
                ["assertions"] = RunnerContracts.ToStringArray(assertions),
                ["runs"] = runMap,
            });
        }

        var reportData = new JsonObject
        {
            ["skill_name"] = Text(manifest["skill_name"]),
            ["iteration"] = EvalPaths.ReadInt(manifest["iteration"]),
            ["metadata"] = new JsonObject
            {
                ["model"] = models.Count > 0 ? string.Join(", ", models) : null,
                ["completed_runs"] = validation.BridgedResults,
                ["expected_runs"] = (manifest["evals"] as JsonArray ?? []).Count * 2,
                ["generated_utc"] = Text(manifest["generated_utc"]),
            },
            ["skill"] = SkillStats(manifest, records),
            ["evals"] = evals,
            ["benchmark"] = benchmark.DeepClone(),
        };

        var template = File.ReadAllText(templatePath, EvalPaths.Utf8NoBom);
        WriteText(outputPath, template.Replace("__EVAL_DATA__", reportData.ToJsonString(EmbeddedJson), StringComparison.Ordinal));
    }

    private static JsonObject ReportRun(JsonObject result, string configuration, int evalId, IReadOnlyList<string> assertions, string runPackageDirectory, string evalDirectory, string iteration)
    {
        var files = new JsonArray();
        foreach (var source in OutputFileSources(result, runPackageDirectory, evalDirectory, iteration))
        {
            var extension = Path.GetExtension(source);
            var name = Path.GetFileName(source);
            if (TextExtensions.Contains(extension))
            {
                files.Add(new JsonObject { ["name"] = name, ["type"] = "text", ["content"] = File.ReadAllText(source, EvalPaths.Utf8NoBom) });
            }
            else
            {
                var image = ImageTypes.TryGetValue(extension, out var mime);
                files.Add(new JsonObject
                {
                    ["name"] = name,
                    ["type"] = image ? "image" : "binary",
                    ["data_uri"] = $"data:{(image ? mime : "application/octet-stream")};base64,{Convert.ToBase64String(File.ReadAllBytes(source))}",
                });
            }
        }

        return new JsonObject
        {
            ["configuration"] = configuration,
            ["feedback_key"] = $"eval-{evalId}-{configuration}",
            ["model"] = Text(result["model"]),
            ["requested_model"] = Text(result["requested_model"]),
            ["resolved_model"] = Text(result["resolved_model"]),
            ["configuration_resolution_status"] = Text(result["configuration_resolution_status"]),
            ["configuration_resolution_reason"] = Text(result["configuration_resolution_reason"]),
            ["harness"] = Text(result["harness"]),
            ["executed_utc"] = Text(result["executed_utc"]),
            ["output"] = Text(result["output"]),
            ["output_files"] = files,
            ["transcript"] = Text(result["transcript"]),
            ["shell_commands"] = result["shell_commands"] is JsonArray commands ? commands.DeepClone() : new JsonArray(),
            ["files_read"] = result["files_read"] is JsonArray read ? read.DeepClone() : new JsonArray(),
            ["files_written"] = result["files_written"] is JsonArray written ? written.DeepClone() : new JsonArray(),
            ["stdout"] = Text(result["stdout"]),
            ["stderr"] = Text(result["stderr"]),
            ["exit_status"] = result["exit_status"]?.DeepClone(),
            ["execution_status"] = result["execution_status"]?.DeepClone(),
            ["execution_run_id"] = result["execution_run_id"]?.DeepClone(),
            ["execution_result_file"] = result["execution_result_file"]?.DeepClone(),
            ["metrics"] = new JsonObject
            {
                ["turns"] = Metric(result, "turns", "turn_count", "total_turns"),
                ["duration_seconds"] = Metric(result, "duration_seconds"),
                ["base_input_tokens"] = Metric(result, "base_input_tokens", "input_tokens"),
                ["output_tokens"] = Metric(result, "output_tokens", "total_output_tokens"),
                ["cache_read_tokens"] = Metric(result, "cache_read_tokens"),
                ["cache_write_tokens"] = Metric(result, "cache_write_tokens"),
                ["cache_write_1h_tokens"] = Metric(result, "cache_write_1h_tokens"),
                ["estimated_cost_usd"] = Metric(result, "estimated_cost_usd", "cost_usd"),
                ["total_tokens"] = Metric(result, "total_tokens"),
                ["tool_calls"] = Metric(result, "tool_calls"),
            },
            ["isolation"] = result["isolation"]?.DeepClone(),
            ["grades"] = new JsonArray(Grades(result, assertions).Select(g => (JsonNode?)g).ToArray()),
            ["notes"] = result["notes"] is null ? string.Empty : result["notes"]!.DeepClone(),
        };
    }

    private static List<JsonObject> Grades(JsonObject result, IReadOnlyList<string> assertions)
    {
        var grading = (result["grading"] as JsonArray ?? []).ToList();
        var grades = new List<JsonObject>();
        for (var index = 0; index < Math.Max(grading.Count, assertions.Count); index++)
        {
            var grade = index < grading.Count ? grading[index] as JsonObject : null;
            var text = Text(grade?["text"]);
            if ((string.IsNullOrWhiteSpace(text) || GenericGrade().IsMatch(text)) && index < assertions.Count) text = assertions[index];
            if (string.IsNullOrWhiteSpace(text)) text = "Assertion";
            grades.Add(new JsonObject
            {
                ["text"] = text,
                ["passed"] = grade?["passed"]?.DeepClone(),
                ["evidence"] = grade is null ? "Not graded." : Text(grade["evidence"]),
            });
        }

        return grades;
    }

    internal static JsonObject SkillStats(JsonObject manifest, IReadOnlyList<ManifestRunRecord> records)
    {
        string? skillRoot = null;
        foreach (var record in records.Where(r => r.Configuration == "with_skill"))
        {
            var runPackage = Path.GetDirectoryName(record.RunManifestPath)!;
            var candidates = new List<string>();
            if (File.Exists(record.RunManifestPath))
            {
                var declared = Text(EvalPaths.ReadJsonNode(record.RunManifestPath)["skillDirectory"]);
                if (!string.IsNullOrWhiteSpace(declared))
                {
                    var resolved = Path.GetFullPath(Path.Combine(runPackage, declared.Replace('/', Path.DirectorySeparatorChar)));
                    if (EvalPaths.IsPathInside(runPackage, resolved)) candidates.Add(resolved);
                }
            }

            candidates.Add(Path.Combine(runPackage, "skill", Text(manifest["skill_name"])));
            skillRoot = candidates.FirstOrDefault(Directory.Exists);
            if (skillRoot is not null) break;
        }

        var files = skillRoot is null ? [] : new DirectoryInfo(skillRoot).GetFiles("*", SearchOption.AllDirectories);
        var instructions = manifest["skill_instructions"] as JsonObject;
        return new JsonObject
        {
            ["file_count"] = files.Length,
            ["total_bytes"] = files.Sum(f => f.Length),
            ["inlined_bytes"] = instructions?["inlined_resource_bytes"]?.DeepClone(),
            ["exposure_mode"] = PropertyOrDefault(instructions, "exposure_mode", "legacy"),
            ["token_count"] = manifest["skill_token_count"]?.DeepClone(),
            ["hash"] = Text(manifest["skill_hash"]),
        };
    }

    /// <summary>Recorded output files that exist inside the iteration, looked up beside the run, the eval, then the iteration.</summary>
    private static IEnumerable<string> OutputFileSources(JsonObject result, string runPackageDirectory, string evalDirectory, string iteration)
    {
        foreach (var node in result["output_files"] as JsonArray ?? [])
        {
            var relative = Text(node);
            if (string.IsNullOrWhiteSpace(relative) || Path.IsPathRooted(relative)) continue;
            var source = new[] { runPackageDirectory, evalDirectory, iteration }
                .Select(root => Path.GetFullPath(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar))))
                .FirstOrDefault(candidate => EvalPaths.IsPathInside(iteration, candidate) && File.Exists(candidate));
            if (source is not null) yield return source;
        }
    }

    private static IEnumerable<ManifestRunRecord> OrderedArms(JsonObject manifest, IReadOnlyList<ManifestRunRecord> records)
    {
        foreach (var entry in (manifest["evals"] as JsonArray ?? []).OfType<JsonObject>())
        {
            foreach (var configuration in Configurations)
            {
                yield return SingleArm(records, EvalPaths.ReadInt(entry["eval_id"]), configuration, Text(entry["eval_name"]));
            }
        }
    }

    private static ManifestRunRecord SingleArm(IReadOnlyList<ManifestRunRecord> records, int evalId, string configuration, string evalName)
    {
        var matches = records.Where(r => r.EvalId == evalId && r.Configuration == configuration).ToList();
        return matches.Count == 1
            ? matches[0]
            : throw new InvalidOperationException($"{evalName}/{configuration} does not have exactly one manifest-declared result path.");
    }

    private static IReadOnlyList<string> Assertions(JsonObject metadata) => (metadata["assertions"] as JsonArray ?? []).Select(Text).ToList();

    private static JsonNode? Metric(JsonObject result, params string[] names) =>
        names.Select(n => result[n]).FirstOrDefault(Present)?.DeepClone();

    private static bool Present(JsonNode? node) => node is not null && !string.IsNullOrWhiteSpace(Text(node));

    private static JsonNode PropertyOrDefault(JsonObject? source, string name, string fallback) =>
        source?[name] is JsonNode value ? value.DeepClone() : JsonValue.Create(fallback);

    private static string SafeSegment(string value)
    {
        var safe = UnsafeSegment().Replace(value, "-").Trim('-');
        return string.IsNullOrWhiteSpace(safe) ? "eval" : safe;
    }

    private static void WriteText(string path, string content)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(directory)) Directory.CreateDirectory(directory);
        File.WriteAllText(path, content.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n') + "\n", EvalPaths.Utf8NoBom);
    }

    private static string Text(JsonNode? node) => PackageIntegrity.JsonText(node);

    [GeneratedRegex(@"^(Passed|Failed|Assertion\s+\d+)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex GenericGrade();

    [GeneratedRegex(@"(?m)^\| Tokens \|.*$", RegexOptions.CultureInvariant)]
    private static partial Regex TokensRow();

    [GeneratedRegex(@"[^A-Za-z0-9._-]+", RegexOptions.CultureInvariant)]
    private static partial Regex UnsafeSegment();
}
