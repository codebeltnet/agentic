using System.Text.Json.Nodes;
using Agentic.Tooling.Diagnostics;

namespace Agentic.Evals;

internal static class EvalRunnerCli
{
    private const string Usage = """
        Usage:
          eval-runner resolve <runner> --root <eval-runner-tools-directory>
          eval-runner freeze --iteration <directory> [--state <relative-path>]
          eval-runner write-freeze --iteration <directory> [--path <relative-path>]
          eval-runner verify-freeze --iteration <directory> [--path <relative-path>] [--require-orchestration-state]
          eval-runner record-native-result --runner <name> --run <path> --profile <path> --native-result <path> --output <path> --tools-root <directory>
          eval-runner fanout --iteration <directory>
          eval-runner runner <name> <describe|preflight|execute> [--run <path>] [--profile <path>] [--scenario <name>]
          eval-runner bridge --iteration <directory> [--require-complete] [--require-native-delegation] [--require-parallel-dispatch] [--state <relative-path>]
          eval-runner bridge-arm --run <path> --execution-result <path> --result <path> [--require-native-delegation]
          eval-runner grade --iteration <directory>
          eval-runner grading skeleton
          eval-runner grading validate --iteration <directory> [--grading <relative-path>]
          eval-runner grading apply --iteration <directory> [--grading <relative-path>]
          eval-runner finalize --iteration <directory> [--grading <relative-path>]
          eval-runner report --iteration <directory> [--output <path>] [--benchmark <path>] [--benchmark-markdown <path>] [--skill-creator <directory>] [--require-complete]

        grade keeps every validated decision in grading-decisions/ and retries a response that breaks the grading contract
        once. Run it again on an incomplete iteration to grade only the operations that it named as open.
        """;

    public static async Task<int> RunAsync(string[] args)
    {
        // Every document is UTF-8, which is what its consumers decode. Console.Out would otherwise encode with the
        // Windows OEM code page and turn non-ASCII evidence into '?'; replacing the writer leaves a shared console's code
        // page untouched, which setting Console.OutputEncoding would not.
        Console.SetOut(new StreamWriter(Console.OpenStandardOutput(), EvalPaths.Utf8NoBom) { AutoFlush = true });
        try
        {
            if (args.Length == 0 || args[0] is "--help" or "-h")
            {
                await Console.Out.WriteLineAsync(Usage).ConfigureAwait(false);
                return 0;
            }

            return args[0] switch
            {
                "resolve" => Resolve(args[1..]),
                "freeze" => await FreezeAsync(ReadOptions(args[1..], ["--iteration", "--state"], [])).ConfigureAwait(false),
                "write-freeze" => WriteFreeze(ReadOptions(args[1..], ["--iteration", "--path"], [])),
                "verify-freeze" => VerifyFreeze(ReadOptions(args[1..], ["--iteration", "--path"], ["--require-orchestration-state"])),
                "record-native-result" => await RecordNativeResultAsync(ReadOptions(args[1..],
                    ["--runner", "--run", "--profile", "--native-result", "--output", "--tools-root"], [])).ConfigureAwait(false),
                "fanout" => await FanoutAsync(ReadOptions(args[1..], ["--iteration"], [])).ConfigureAwait(false),
                "runner" => await RunRunnerAsync(args[1..]).ConfigureAwait(false),
                "bridge" => await BridgeAsync(ReadOptions(args[1..], ["--iteration", "--state"],
                    ["--require-complete", "--require-native-delegation", "--require-parallel-dispatch"])).ConfigureAwait(false),
                "bridge-arm" => await BridgeArmAsync(ReadOptions(args[1..], ["--run", "--execution-result", "--result"], ["--require-native-delegation"])).ConfigureAwait(false),
                "grade" => await GradeAsync(ReadOptions(args[1..], ["--iteration"], [])).ConfigureAwait(false),
                "grading" => await GradingAsync(args[1..]).ConfigureAwait(false),
                "finalize" => await FinalizeAsync(ReadOptions(args[1..], ["--iteration", "--grading"], [])).ConfigureAwait(false),
                "report" => await ReportAsync(ReadOptions(args[1..], ["--iteration", "--output", "--benchmark", "--benchmark-markdown", "--skill-creator"], ["--require-complete"])).ConfigureAwait(false),
                _ => FailProtocol($"Unsupported eval-runner subcommand '{args[0]}'."),
            };
        }
        catch (Exception ex)
        {
            return FailProtocol(ex.Message);
        }
    }

    private static async Task<int> BridgeAsync(Dictionary<string, string?> options)
    {
        var summary = await EvalResultBridge.BridgeManifestAsync(Required(options, "--iteration"), new ManifestBridgeOptions(
            RequireComplete: options.ContainsKey("--require-complete"),
            RequireNativeDelegation: options.ContainsKey("--require-native-delegation"),
            RequireParallelDispatch: options.ContainsKey("--require-parallel-dispatch"),
            OrchestrationStatePath: options.GetValueOrDefault("--state") ?? "orchestration-state.json")).ConfigureAwait(false);
        WriteJson(summary);
        return 0;
    }

    private static async Task<int> BridgeArmAsync(Dictionary<string, string?> options)
    {
        WriteJson(await EvalResultBridge.BridgeArmAsync(
            Path.GetFullPath(Required(options, "--run")),
            Path.GetFullPath(Required(options, "--execution-result")),
            Path.GetFullPath(Required(options, "--result")),
            options.ContainsKey("--require-native-delegation")).ConfigureAwait(false));
        return 0;
    }

    /// <summary>Grades the bridged package with its own profile and writes <c>grading.json</c> once; an existing file is kept.</summary>
    private static Task<int> GradeAsync(Dictionary<string, string?> options)
    {
        var iteration = EvalPaths.ResolveRealPath(Required(options, "--iteration"));
        return ObserveAsync("eval-runner grade", iteration, "grading frozen evidence", async (_, token) =>
        {
            var path = Path.Combine(iteration, "grading.json");
            using var reservation = EvalGrader.Reserve(iteration);
            var manifest = EvalResultBridge.ReadManifest(iteration);
            PackageIntegrity.AssertRunnerToolsIntegrity(iteration, manifest);
            var identity = await PackageIntegrity.AssertRunnerIdentityAsync(iteration, manifest, cancellationToken: token).ConfigureAwait(false);
            await EvalResultBridge.BridgeManifestAsync(iteration, new ManifestBridgeOptions(RequireComplete: true, RequireParallelDispatch: true), token).ConfigureAwait(false);
            var grading = await EvalGrader.GradeAsync(iteration, manifest, EvalGrader.CaptureDefinitions(iteration, manifest), token).ConfigureAwait(false);
            SaveNewGrading(path, grading);
            return new JsonObject { ["schema"] = "codebeltnet/agentic/eval-grade-summary/1", ["status"] = "graded", ["grading"] = path, ["runner"] = identity.Runner, ["model"] = identity.Profile.Model };
        });
    }

    /// <summary>Publishes complete decisions, and never over ones that another run or a human saved while this run graded.</summary>
    internal static void SaveNewGrading(string path, JsonObject grading)
    {
        var draft = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            EvalPaths.WriteJsonFile(draft, grading);
            File.Move(draft, path, overwrite: false);
        }
        catch (IOException exception) when (File.Exists(path))
        {
            throw new InvalidOperationException($"'{path}' was saved while this run graded; it is kept and the decisions of this run are discarded.", exception);
        }
        finally
        {
            File.Delete(draft);
        }
    }

    private static async Task<int> GradingAsync(string[] args)
    {
        if (args.Length == 0) return FailProtocol(Usage);
        switch (args[0])
        {
            case "skeleton":
                ReadOptions(args[1..], [], []);
                WriteJson(EvalGrading.Skeleton());
                return 0;
            case "validate":
            {
                var options = ReadOptions(args[1..], ["--iteration", "--grading"], []);
                WriteJson(EvalGrading.DescribeValidation(EvalGrading.Validate(Required(options, "--iteration"), options.GetValueOrDefault("--grading") ?? "grading.json")));
                return 0;
            }
            case "apply":
            {
                var options = ReadOptions(args[1..], ["--iteration", "--grading"], []);
                WriteJson(await EvalGrading.ApplyAsync(Required(options, "--iteration"), options.GetValueOrDefault("--grading") ?? "grading.json").ConfigureAwait(false));
                return 0;
            }
            default:
                return FailProtocol($"Unsupported grading command '{args[0]}'.");
        }
    }

    private static Task<int> FinalizeAsync(Dictionary<string, string?> options)
    {
        var iteration = Required(options, "--iteration");
        return ObserveAsync("eval-runner finalize", iteration, "finalizing the package", (log, token) =>
            EvalFinalizer.FinalizeAsync(iteration, options.GetValueOrDefault("--grading") ?? "grading.json", log, cancellationToken: token));
    }

    private static Task<int> ReportAsync(Dictionary<string, string?> options)
    {
        var iteration = Required(options, "--iteration");
        return ObserveAsync("eval-runner report", iteration, "generating the reports", (log, token) => EvalReport.GenerateAsync(iteration, new EvalReportOptions(
            OutputPath: options.GetValueOrDefault("--output"),
            BenchmarkPath: options.GetValueOrDefault("--benchmark"),
            BenchmarkMarkdownPath: options.GetValueOrDefault("--benchmark-markdown"),
            SkillCreatorPath: options.GetValueOrDefault("--skill-creator"),
            RequireComplete: options.ContainsKey("--require-complete")), log, token));
    }

    /// <summary>
    /// Runs a long package step the way <c>fanout</c> runs Phase 1: a <c>[START]</c> line naming the progress snapshot,
    /// timed heartbeats while a step or a buffered Python helper is silent, an atomic progress file, and exactly one
    /// terminal line, also on failure or Ctrl+C. Stdout carries only the step's JSON result.
    /// </summary>
    private static async Task<int> ObserveAsync(string operation, string iteration, string activity, Func<TextWriter, CancellationToken, Task<JsonObject>> step)
    {
        var interval = TimeSpan.FromSeconds(Math.Min(RunnerProgress.GetHeartbeatIntervalSeconds(), ProgressWriter.DefaultHeartbeatInterval.TotalSeconds));
        var progress = new ProgressWriter(Console.Error, operation, quiet: false, heartbeats: true, interval);
        var snapshot = RunnerOwnedFanout.CreateSnapshot(Path.GetFullPath(iteration), operation.Split(' ')[^1], operation, interval, progress.Warning);
        if (snapshot is not null)
        {
            progress.MirrorTo(snapshot);
        }

        progress.Start($"iteration {iteration} | snapshot {snapshot?.Path ?? "none"}");
        using var cancellation = new CancellationTokenSource();
        ConsoleCancelEventHandler handler = (_, e) =>
        {
            e.Cancel = true;
            cancellation.Cancel();
        };
        Console.CancelKeyPress += handler;
        using var heartbeatStop = new CancellationTokenSource();
        var heartbeat = progress.HeartbeatUntilCancelledAsync(() => activity, heartbeatStop.Token);
        try
        {
            var result = await step(Console.Error, cancellation.Token).ConfigureAwait(false);
            // The result first: a write that fails ends the operation as failed, never after it was reported complete.
            WriteJson(result);
            progress.Complete(activity[..1].ToUpperInvariant() + activity[1..] + " succeeded");
            return 0;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            progress.Cancelled($"{activity} was cancelled");
            return 2;
        }
        catch (Exception ex)
        {
            // The top-level handler prints the complete message; the terminal line carries its first line.
            progress.Failed(ex.Message.Split('\n')[0].TrimEnd('\r'));
            throw;
        }
        finally
        {
            Console.CancelKeyPress -= handler;
            await heartbeatStop.CancelAsync().ConfigureAwait(false);
            await heartbeat.ConfigureAwait(false);
            progress.EndIfUnfinished(cancellation.Token);
        }
    }

    private static int Resolve(string[] args)
    {
        if (args.Length != 3 || args[1] is not ("--root" or "-Root"))
        {
            return FailProtocol(Usage);
        }

        WriteJson(RunnerResolver.Resolve(args[0], Path.GetFullPath(args[2])), indented: false);
        return 0;
    }

    /// <summary>
    /// Closes Phase 1 for an orchestrator-owned package by writing its execution freeze once: every worker must be
    /// terminal, the runner tools unchanged and the runner identity proven.
    /// </summary>
    private static async Task<int> FreezeAsync(Dictionary<string, string?> options)
    {
        var iteration = EvalPaths.ResolveRealPath(Required(options, "--iteration"));
        var stateRelative = options.GetValueOrDefault("--state") ?? ExecutionFreeze.OrchestrationStateFileName;
        EvalPaths.AssertSafeRelativePath(stateRelative, "orchestration state path");
        var statePath = EvalManifestPaths.ResolveDeclaredPath(iteration, stateRelative, "orchestration state", "File", requireExists: true);
        var manifest = EvalPaths.ReadJsonNode(Path.Combine(iteration, "manifest.json")).AsObject();
        var freezeRelative = PackageIntegrity.JsonText(manifest["execution_freeze"]);
        if (string.IsNullOrWhiteSpace(freezeRelative))
        {
            throw new InvalidOperationException("manifest.json must declare execution_freeze.");
        }

        var freezePath = ExecutionFreeze.GetPath(iteration, freezeRelative);
        if (File.Exists(freezePath) || Directory.Exists(freezePath))
        {
            throw new InvalidOperationException(
                $"Execution integrity failure: execution-freeze.json already exists at '{freezePath}'; refusing to re-freeze raw evidence. Requires fresh Phase 1 execution.");
        }

        PackageIntegrity.AssertRunnerToolsIntegrity(iteration, manifest);
        var identity = await PackageIntegrity.AssertRunnerIdentityAsync(iteration, manifest).ConfigureAwait(false);
        var plan = EvalOrchestration.CreatePlan(iteration, manifest, identity.Profile.Profile, identity.Descriptor);
        EvalOrchestration.AssertPlanContract(plan);
        var state = EvalPaths.ReadJsonNode(statePath).AsObject();
        if (!string.Equals(PackageIntegrity.JsonText(state["schema"]), EvalOrchestration.StateSchema, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Execution freeze requires a valid orchestration-state.json.");
        }

        if ((state["pending_worker_ids"] as JsonArray)?.Count is > 0 || (state["active"] as JsonObject)?.Count is > 0)
        {
            throw new InvalidOperationException("Execution freeze requires every orchestration worker to be terminal.");
        }

        var records = EvalManifestPaths.GetRunRecords(iteration, manifest);
        var completed = state["completed"] as JsonObject ?? [];
        if (completed.Count != records.Count)
        {
            throw new InvalidOperationException("Execution freeze requires one terminal orchestration record per manifest arm.");
        }

        foreach (var record in records)
        {
            var workerId = EvalOrchestration.WorkerId(record);
            if (!completed.ContainsKey(workerId))
            {
                throw new InvalidOperationException($"Execution freeze is missing terminal worker '{workerId}'.");
            }

            var status = PackageIntegrity.JsonText((completed[workerId] as JsonObject)?["status"]);
            if (!EvalOrchestration.TerminalStatuses.Contains(status, StringComparer.Ordinal))
            {
                throw new InvalidOperationException($"Execution freeze cannot close non-terminal worker '{workerId}'.");
            }
        }

        var concurrency = EvalOrchestration.AssertConcurrency(plan, state);
        var freeze = ExecutionFreeze.Create(iteration, manifest, identity.Profile);
        freezePath = ExecutionFreeze.Write(iteration, freeze, freezeRelative);
        var freezeHash = EvalPaths.FileSha256Hex(freezePath);
        state["execution_freeze"] = new JsonObject
        {
            ["schema"] = EvalSchemas.ExecutionFreeze,
            ["path"] = Path.GetRelativePath(iteration, freezePath).Replace('\\', '/'),
            ["sha256"] = freezeHash,
        };
        EvalPaths.WriteJsonFile(statePath, state);
        WriteJson(new JsonObject
        {
            ["schema"] = "codebeltnet/agentic/eval-execution-freeze-summary/1",
            ["status"] = "frozen",
            ["execution_freeze"] = freezePath,
            ["execution_freeze_sha256"] = freezeHash,
            ["executions"] = records.Count,
            ["concurrency"] = concurrency,
        });
        return 0;
    }

    /// <summary>
    /// Writes the freeze document only, for a caller that already proved every worker terminal and owns the
    /// orchestration state, such as the runner-owned fan-out. The caller records the returned reference in its state.
    /// </summary>
    private static int WriteFreeze(Dictionary<string, string?> options)
    {
        var iteration = EvalPaths.ResolveRealPath(Required(options, "--iteration"));
        var relativePath = options.GetValueOrDefault("--path") ?? ExecutionFreeze.DefaultRelativePath;
        var manifest = EvalPaths.ReadJsonNode(Path.Combine(iteration, "manifest.json")).AsObject();
        var profile = RunnerContracts.ResolveExecutionProfile(Path.Combine(iteration, "execution-profile.json"));
        var path = ExecutionFreeze.Write(iteration, ExecutionFreeze.Create(iteration, manifest, profile), relativePath);
        WriteJson(new JsonObject
        {
            ["schema"] = EvalSchemas.ExecutionFreeze,
            ["path"] = Path.GetRelativePath(iteration, path).Replace('\\', '/'),
            ["full_path"] = path,
            ["sha256"] = EvalPaths.FileSha256Hex(path),
        }, indented: false);
        return 0;
    }

    /// <summary>Verifies the freeze and every frozen raw result and artifact; prints the Phase 1 aggregate.</summary>
    private static int VerifyFreeze(Dictionary<string, string?> options)
    {
        var verification = ExecutionFreeze.Verify(
            Required(options, "--iteration"),
            options.GetValueOrDefault("--path") ?? ExecutionFreeze.DefaultRelativePath,
            options.ContainsKey("--require-orchestration-state"));
        WriteJson(new JsonObject
        {
            ["schema"] = "codebeltnet/agentic/eval-execution-freeze-verification/1",
            ["status"] = "verified",
            ["execution_freeze"] = verification.Path,
            ["aggregate"] = verification.Aggregate?.DeepClone(),
            ["phase_one_success"] = verification.PhaseOneSuccess,
        }, indented: false);
        return 0;
    }

    private static async Task<int> RecordNativeResultAsync(Dictionary<string, string?> options)
    {
        var summary = await NativeResultRecorder.RecordAsync(
            Required(options, "--runner"), Required(options, "--run"), Required(options, "--profile"),
            Required(options, "--native-result"), Required(options, "--output"), Required(options, "--tools-root")).ConfigureAwait(false);
        WriteJson(summary, indented: false);
        return 0;
    }

    private static async Task<int> FanoutAsync(Dictionary<string, string?> options)
    {
        using var cancellation = new CancellationTokenSource();
        ConsoleCancelEventHandler handler = (_, e) =>
        {
            e.Cancel = true;
            cancellation.Cancel();
        };
        Console.CancelKeyPress += handler;
        try
        {
            var (summary, exitCode) = await RunnerOwnedFanout.RunAsync(Required(options, "--iteration"), cancellation.Token).ConfigureAwait(false);
            WriteJson(summary, indented: false);
            return exitCode;
        }
        finally
        {
            Console.CancelKeyPress -= handler;
        }
    }

    private static Dictionary<string, string?> ReadOptions(string[] args, string[] valued, string[] flags)
    {
        var options = new Dictionary<string, string?>(StringComparer.Ordinal);
        var i = 0;
        while (i < args.Length)
        {
            if (valued.Contains(args[i], StringComparer.Ordinal) && i + 1 < args.Length)
            {
                options[args[i]] = args[i + 1];
                i += 2;
            }
            else if (flags.Contains(args[i], StringComparer.Ordinal))
            {
                options[args[i]] = null;
                i++;
            }
            else
            {
                throw new ArgumentException($"Unrecognized argument '{args[i]}'.{Environment.NewLine}{Usage}");
            }
        }

        return options;
    }

    private static string Required(Dictionary<string, string?> options, string name) =>
        options.TryGetValue(name, out var value) && !string.IsNullOrWhiteSpace(value)
            ? value
            : throw new ArgumentException($"{name} is required.{Environment.NewLine}{Usage}");

    private static async Task<int> RunRunnerAsync(string[] args)
    {
        if (args.Length < 2)
        {
            return FailProtocol(Usage);
        }

        var runner = args[0].Trim().ToLowerInvariant();
        var command = args[1].Trim().ToLowerInvariant();
        string? runPath = null;
        string? profilePath = null;
        string? scenario = null;
        var i = 2;
        while (i < args.Length)
        {
            switch (args[i])
            {
                case "--run" or "-Run" when i + 1 < args.Length:
                    runPath = args[i + 1];
                    i += 2;
                    break;
                case "--profile" or "-Profile" when i + 1 < args.Length:
                    profilePath = args[i + 1];
                    i += 2;
                    break;
                case "--scenario" or "-Scenario" when i + 1 < args.Length:
                    scenario = args[i + 1];
                    i += 2;
                    break;
                default:
                    return FailProtocol($"Unrecognized runner argument '{args[i]}'.");
            }
        }

        var native = NativeEvalRunners.Find(runner);
        if (native is null)
        {
            return FailProtocol($"Runner '{runner}' is not hosted by this eval runner.");
        }

        if (command is "preflight" or "execute" && (string.IsNullOrWhiteSpace(runPath) || string.IsNullOrWhiteSpace(profilePath)))
        {
            return FailProtocol("preflight and execute require --run and --profile.");
        }

        using var cancellation = new CancellationTokenSource();
        ConsoleCancelEventHandler handler = (_, e) =>
        {
            e.Cancel = true;
            cancellation.Cancel();
        };
        Console.CancelKeyPress += handler;
        try
        {
            var invocation = new RunnerInvocation(runPath ?? string.Empty, profilePath ?? string.Empty, scenario);
            var document = command switch
            {
                "describe" => await native.DescribeAsync(cancellation.Token).ConfigureAwait(false),
                "preflight" => await native.PreflightAsync(invocation, cancellation.Token).ConfigureAwait(false),
                "execute" => await native.ExecuteAsync(invocation, cancellation.Token).ConfigureAwait(false),
                _ => null,
            };
            if (document is null)
            {
                return FailProtocol($"Unsupported runner command '{command}'.");
            }

            WriteJson(document);
            return 0;
        }
        catch (RunnerExitException ex)
        {
            await Console.Error.WriteLineAsync(ex.Message).ConfigureAwait(false);
            return ex.ExitCode;
        }
        finally
        {
            Console.CancelKeyPress -= handler;
        }
    }

    private static void WriteJson(JsonObject value, bool indented = true) =>
        Console.Out.WriteLine(indented ? value.ToJsonString(EvalPaths.PrettyJson) : value.ToJsonString());

    private static int FailProtocol(string message)
    {
        Console.Error.WriteLine(message);
        return 2;
    }
}
