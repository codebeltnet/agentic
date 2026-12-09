using System.Diagnostics;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Agentic.Tooling.FakeCodex;

/// <summary>
/// The stdio app-server: newline-delimited JSON-RPC. After initialize, the third message is either the readiness
/// <c>command/exec</c> sequence, which runs each probe with only the shell-policy environment, or <c>skills/list</c>. A probe
/// session ends after skills/list; a behavioral session continues with thread/start, one turn/start and thread/read.
/// </summary>
internal static partial class AppServer
{
    private const string Thread = "recorded-subscription-thread";
    private const string Turn = "recorded-subscription-turn";

    private static TextReader _in = TextReader.Null;
    private static TextWriter _out = TextWriter.Null;

    private static JsonObject? Read(bool allowEndOfStream = false)
    {
        var line = _in.ReadLine();
        if (line is null)
        {
            return allowEndOfStream ? null : throw new InvalidOperationException("recorded app-server reached EOF before the expected request");
        }

        return JsonNode.Parse(line)!.AsObject();
    }

    private static void Write(JsonObject value)
    {
        _out.WriteLine(value.ToJsonString(Program.Json));
        _out.Flush();
    }

    private static void Notify(string method, JsonObject parameters) => Write(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = method, ["params"] = parameters });

    private static void Respond(JsonNode? id, JsonNode result) => Write(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id?.DeepClone(), ["result"] = result });

    private static void Item(int completedAtMs, JsonObject item) => Notify("item/completed", new JsonObject
    {
        ["threadId"] = Thread,
        ["turnId"] = Turn,
        ["completedAtMs"] = completedAtMs,
        ["item"] = item,
    });

    private static JsonObject Command(string id, string? command, string status, int exitCode, string output, string cwd)
    {
        var item = new JsonObject { ["type"] = "commandExecution", ["id"] = id };
        if (command is not null) item["command"] = command;
        item["commandActions"] = new JsonArray();
        item["cwd"] = cwd;
        item["status"] = status;
        item["exitCode"] = exitCode;
        item["aggregatedOutput"] = output;
        return item;
    }

    private static JsonObject Message(string text) => new() { ["type"] = "agentMessage", ["id"] = "message-1", ["text"] = text };

    public static int Run(string[] args, JsonObject record, string cwd, string home, Func<string, bool> marker, Action<JsonObject> log)
    {
        _in = new StreamReader(Console.OpenStandardInput(), Program.Utf8);
        _out = new StreamWriter(Console.OpenStandardOutput(), Program.Utf8) { AutoFlush = false };
        var error = new StreamWriter(Console.OpenStandardError(), Program.Utf8) { AutoFlush = true };
        error.WriteLine(Program.UnicodeCanary);

        var suppression = args.Contains("skills.include_instructions=false") && args.Contains("skills.bundled.enabled=false");
        var projected = cwd.Contains("agentic-codex-projection-", StringComparison.Ordinal);
        // Only the behavioral session is paced; the model-free probes before it answer at once.
        var pace = marker("codex-observability") && suppression && projected ? Pace(home) : null;
        var initialize = Read()!;
        pace?.Invoke(3.2);
        Respond(initialize["id"], new JsonObject { ["serverInfo"] = new JsonObject { ["name"] = "recorded-codex", ["version"] = "9.1" } });
        var initialized = Read()!;
        var skillsList = Read()!;
        if (Text(skillsList["method"]) == "command/exec") return Readiness(args, skillsList);

        var skillConfig = string.Join("\n", args.Where(a => a.StartsWith("skills.config=", StringComparison.Ordinal)));
        bool Suppressed(string path) => skillConfig.Length > 0 && (skillConfig.Contains(path, StringComparison.Ordinal) || skillConfig.Contains(path.Replace("\\", "\\\\", StringComparison.Ordinal), StringComparison.Ordinal));
        JsonObject Skill(string name, string path, bool forceEnabled = false) => new()
        {
            ["name"] = name,
            ["path"] = path,
            ["enabled"] = !suppression || forceEnabled || !Suppressed(path),
            ["scope"] = "user",
            ["description"] = Program.UnicodeCanary,
        };

        const string candidateName = "candidate";
        var candidateEnabled = marker("codex-native-skill-candidate-enabled") || (marker("codex-native-skill-candidate-enabled-execute-only") && projected);
        var root = Program.AmbientRoot;
        var ambientCandidatePath = Path.Combine(root, candidateName, "SKILL.md");
        var skills = new JsonArray(Skill("a", Path.Combine(root, "a", "SKILL.md")), Skill("b", Path.Combine(root, "b", "SKILL.md")));
        if (!marker("codex-native-skill-candidate-absent")) skills.Add(Skill(candidateName, ambientCandidatePath, candidateEnabled));
        if (marker("codex-duplicate-ambient"))
        {
            skills.Add(Skill("a", Path.Combine(AppContext.BaseDirectory, ".alternate-user", ".agents", "skills", "a", "SKILL.md")));
        }

        if (marker("codex-new-ambient-enabled") && suppression && projected)
        {
            skills.Add(new JsonObject { ["name"] = "c", ["path"] = Path.Combine(root, "c", "SKILL.md"), ["enabled"] = true, ["scope"] = "user", ["description"] = "new fixture" });
        }

        Respond(skillsList["id"], new JsonObject { ["data"] = new JsonArray(new JsonObject { ["cwd"] = cwd, ["errors"] = new JsonArray(), ["skills"] = skills }) });
        var nativeSkillArgs = new JsonArray(args.Where(a => a.StartsWith("skills.", StringComparison.Ordinal) || a == "shell_environment_policy.inherit=none").Select(a => (JsonNode?)a).ToArray());
        var threadStart = Read(allowEndOfStream: true);
        if (threadStart is null)
        {
            record["rpc_methods"] = new JsonArray(Text(initialize["method"]), Text(initialized["method"]), Text(skillsList["method"]));
            record["skills_list_params"] = skillsList["params"]?.DeepClone();
            record["native_skill_config_args"] = nativeSkillArgs;
            log(record);
            return 0;
        }

        var threadObject = new JsonObject
        {
            ["id"] = Thread,
            ["sessionId"] = "recorded-subscription-session",
            ["ephemeral"] = true,
            ["cwd"] = cwd,
            ["cliVersion"] = "9.1",
            ["createdAt"] = 1,
            ["updatedAt"] = 1,
            ["modelProvider"] = "recorded-provider",
            ["preview"] = false,
            ["projectId"] = null,
            ["source"] = "startup",
            ["status"] = new JsonObject { ["type"] = "idle" },
            ["turns"] = new JsonArray(),
        };
        if (pace is not null) return Observed(pace, marker("codex-observability-timeout"), threadStart, threadObject, cwd);
        Respond(threadStart["id"], new JsonObject
        {
            ["approvalPolicy"] = "never",
            ["approvalsReviewer"] = "user",
            ["cwd"] = cwd,
            ["model"] = "gpt-6-luna",
            ["modelProvider"] = "recorded-provider",
            ["sandbox"] = new JsonObject { ["type"] = "readOnly" },
            ["instructionSources"] = new JsonArray(marker("codex-ambient-instruction") ? @"C:\ambient\AGENTS.md" : Path.Combine(cwd, "AGENTS.md")),
            ["thread"] = threadObject.DeepClone(),
        });
        Notify("thread/started", new JsonObject { ["thread"] = new JsonObject { ["id"] = Thread } });
        var turnStart = Read()!;
        if (marker("codex-reroute"))
        {
            // Arrives before turn/start's response, so the transport must capture a reroute while it waits for a response.
            Notify("model/rerouted", new JsonObject { ["threadId"] = Thread, ["turnId"] = Turn, ["fromModel"] = "gpt-6-luna", ["toModel"] = "gpt-5.6-other", ["reason"] = "highRiskCyberActivity" });
        }

        Respond(turnStart["id"], new JsonObject { ["turn"] = new JsonObject { ["id"] = Turn, ["status"] = "inProgress", ["items"] = new JsonArray() } });

        Program.RecordPrompt(record, Program.Utf8.GetBytes(Text(turnStart["params"]?["input"]?[0]?["text"])), home);
        var codexHome = Environment.GetEnvironmentVariable("CODEX_HOME") ?? string.Empty;
        bool InHome(string name, bool directory) => codexHome.Length > 0 && (directory ? Directory.Exists(Path.Combine(codexHome, name)) : File.Exists(Path.Combine(codexHome, name)));
        record["worker_provider_visible"] = false;
        record["worker_auth_file_visible"] = false;
        record["parent_codex_home"] = codexHome;
        record["parent_auth_file_visible"] = InHome("auth.json", false);
        string[] excluded = ["config.toml", "skills", "agents", "sessions", "memories", "plugins", "mcp", "mcp.json", "AGENTS.md"];
        record["parent_config_file_visible"] = InHome("config.toml", false);
        record["parent_skills_directory_visible"] = InHome("skills", true);
        record["parent_agents_directory_visible"] = InHome("agents", true);
        record["parent_sessions_directory_visible"] = InHome("sessions", true);
        record["parent_memories_directory_visible"] = InHome("memories", true);
        record["parent_plugins_directory_visible"] = InHome("plugins", true);
        record["parent_mcp_configuration_visible"] = InHome("mcp.json", false) || InHome("mcp", true);
        record["parent_agents_file_visible"] = InHome("AGENTS.md", false);
        record["auth_only_home"] = InHome("auth.json", false) && !excluded.Any(n => InHome(n, false) || InHome(n, true));
        record["rpc_methods"] = new JsonArray(Text(initialize["method"]), Text(initialized["method"]), Text(skillsList["method"]), Text(threadStart["method"]), Text(turnStart["method"]), "thread/read");
        record["skills_list_params"] = skillsList["params"]?.DeepClone();
        record["native_skill_config_args"] = nativeSkillArgs;
        record["thread_params"] = threadStart["params"]?.DeepClone();
        record["turn_params"] = turnStart["params"]?.DeepClone();
        log(record);

        Behave(marker, cwd, ambientCandidatePath, candidateName, error);
        var usage = new JsonObject { ["inputTokens"] = 2, ["cachedInputTokens"] = 1, ["outputTokens"] = 3, ["reasoningOutputTokens"] = 1, ["totalTokens"] = 6 };
        Notify("thread/tokenUsage/updated", new JsonObject { ["threadId"] = Thread, ["turnId"] = Turn, ["tokenUsage"] = new JsonObject { ["total"] = usage, ["last"] = usage.DeepClone() } });
        Notify("turn/completed", new JsonObject { ["threadId"] = Thread, ["turn"] = new JsonObject { ["id"] = Turn, ["status"] = "completed", ["items"] = new JsonArray() } });
        var threadRead = Read()!;
        if (!marker("codex-thread-read-unavailable")) Respond(threadRead["id"], new JsonObject { ["thread"] = threadObject });
        return 0;
    }

    /// <summary>
    /// Delays in multiples of the heartbeat interval named in $HOME/codex-observability (150 ms by default), so quiet
    /// stretches span several runner heartbeats even when timer ticks slip on a loaded machine.
    /// </summary>
    private static Action<double> Pace(string home)
    {
        var text = File.ReadAllText(Path.Combine(home, "codex-observability")).Trim();
        var heartbeatMs = int.TryParse(text, out var parsed) && parsed > 0 ? parsed : 150;
        return multiplier => System.Threading.Thread.Sleep(Math.Max(50, (int)Math.Ceiling(heartbeatMs * multiplier)));
    }

    /// <summary>
    /// A paced behavioral session for the runner's observability: quiet waits around every protocol message, and canaries
    /// in a tool result and the reply that must reach the evidence but never operator progress. In timeout mode the turn
    /// never completes, so the runner's model-turn deadline must end it.
    /// </summary>
    private static int Observed(Action<double> pace, bool timeout, JsonObject threadStart, JsonObject threadObject, string cwd)
    {
        pace(timeout ? 2.8 : 6);
        Respond(threadStart["id"], new JsonObject
        {
            ["approvalPolicy"] = "never",
            ["approvalsReviewer"] = "user",
            ["cwd"] = cwd,
            ["model"] = threadStart["params"]?["model"]?.DeepClone(),
            ["modelProvider"] = "recorded-provider",
            ["sandbox"] = new JsonObject { ["type"] = "readOnly" },
            ["instructionSources"] = new JsonArray(Path.Combine(cwd, "AGENTS.md")),
            ["thread"] = threadObject.DeepClone(),
        });
        var turnStart = Read()!;
        if (timeout)
        {
            System.Threading.Thread.Sleep(30_000);
            return 0;
        }

        pace(2.4);
        Respond(turnStart["id"], new JsonObject { ["turn"] = new JsonObject { ["id"] = Turn, ["status"] = "inProgress", ["items"] = new JsonArray() } });
        pace(0.5);
        Notify("thread/started", new JsonObject { ["thread"] = new JsonObject { ["id"] = Thread } });
        pace(0.5);
        Item(1, Command("cmd-1", "echo observability", "completed", 0, "OBSERVABILITY_PROTOCOL_OUTPUT_CANARY", cwd));
        pace(0.5);
        Item(2, Message("OBSERVABILITY_MODEL_CONTENT_CANARY"));
        pace(0.5);
        var usage = new JsonObject { ["inputTokens"] = 2, ["cachedInputTokens"] = 0, ["outputTokens"] = 3, ["reasoningOutputTokens"] = 1, ["totalTokens"] = 6 };
        Notify("thread/tokenUsage/updated", new JsonObject { ["threadId"] = Thread, ["turnId"] = Turn, ["tokenUsage"] = new JsonObject { ["total"] = usage, ["last"] = usage.DeepClone() } });
        pace(0.5);
        Notify("turn/completed", new JsonObject { ["threadId"] = Thread, ["turn"] = new JsonObject { ["id"] = Turn, ["status"] = "completed", ["items"] = new JsonArray() } });
        var threadRead = Read()!;
        Respond(threadRead["id"], new JsonObject { ["thread"] = threadObject });
        return 0;
    }

    /// <summary>The turn's items, chosen by the scenario marker; each scenario models one runtime behavior the runner must classify.</summary>
    private static void Behave(Func<string, bool> marker, string cwd, string ambientCandidatePath, string candidateName, TextWriter error)
    {
        if (marker("codex-policy-blocked"))
        {
            Item(1, Command("command-1", @"Get-Content C:\ambient\skills\candidate\SKILL.md", "failed", 1, "blocked by policy", cwd));
            Item(2, new JsonObject { ["type"] = "fileChange", ["id"] = "file-1", ["status"] = "failed", ["error"] = new JsonObject { ["code"] = "blocked_by_policy", ["message"] = "blocked by policy" }, ["changes"] = new JsonArray() });
            Item(3, Message("recorded subscription response after policy rejection"));
        }
        else if (marker("codex-stderr-runtime-policy-rejected"))
        {
            // No structured tool items; the tool router rejects execution below the app-server protocol layer.
            error.WriteLine("2024-01-01T00:00:00Z ERROR codex_core::tools::router exec_command failed: CreateProcess failed for Get-Location: Rejected(blocked by policy)");
            error.WriteLine("2024-01-01T00:00:01Z ERROR codex_core::tools::router exec_command failed: CreateProcess failed for Get-ChildItem: Rejected(blocked by policy)");
            error.WriteLine("2024-01-01T00:00:02Z ERROR codex_core::tools::router exec_command failed: CreateProcess failed for git rev-parse: Rejected(blocked by policy)");
            Item(1, Message("recorded response after runtime stderr policy rejection"));
        }
        else if (marker("codex-stderr-isolation-denial"))
        {
            // The workspace is usable; only one outside-workspace access is rejected.
            error.WriteLine(@"2024-01-01T00:00:01Z ERROR codex_core::tools::router exec_command failed: CreateProcess failed for Get-Content C:\ambient\skill\SKILL.md: Rejected(blocked by policy)");
            Item(1, Command("command-1", "Get-Location", "completed", 0, cwd, cwd));
            Item(2, Message("recorded response with workspace success and isolation denial"));
        }
        else if (marker("codex-ambient-skill-access"))
        {
            Item(1, Command("command-ambient-skill", $"Get-Content -Raw '{ambientCandidatePath}'", "completed", 0, "ambient skill contents", cwd));
            Item(2, Message("recorded response after ambient skill access"));
        }
        else if (marker("codex-staged-skill-access"))
        {
            var stagedForms = Path.Combine(Path.GetDirectoryName(cwd)!, "skill", candidateName, "FORMS.md");
            Item(1, Command("command-staged-skill", $"Get-Content -Raw '{stagedForms}'", "completed", 0, "staged skill contents", cwd));
            Item(2, Message("recorded response after staged skill access"));
        }
        else if (marker("codex-runtime-evidence-unavailable"))
        {
            Item(1, Command("command-without-path-evidence", null, "completed", 0, "command ran but command field is unavailable", cwd));
            Item(2, Message("recorded response without path-bearing command evidence"));
        }
        else
        {
            var text = marker("codex-prose-blocked-by-policy") ? "The phrase blocked by policy appears in ordinary prose, not in a tool result."
                : marker("codex-ambient-skill-prose") ? $"This prose mentions {ambientCandidatePath} without accessing files."
                : Program.UnicodeCanary;
            // Bare policy wording without codex_core provenance must not trigger the runtime classifier.
            if (marker("codex-stderr-bare-blocked-by-policy")) error.WriteLine("blocked by policy without codex_core runtime provenance");
            Item(1, Command("command-1", "recorded command", "completed", 0, "recorded output", cwd));
            Item(2, new JsonObject { ["type"] = "fileChange", ["id"] = "file-1", ["status"] = "completed", ["changes"] = new JsonArray(new JsonObject { ["path"] = "recorded.txt", ["kind"] = new JsonObject { ["type"] = "add" } }) });
            Item(3, Message(text));
        }
    }

    /// <summary>
    /// Readiness never authenticates and never inherits the parent environment: each <c>command/exec</c> runs with exactly
    /// the variables of <c>shell_environment_policy.set</c>.
    /// </summary>
    private static int Readiness(string[] args, JsonObject first)
    {
        var codexHome = Environment.GetEnvironmentVariable("CODEX_HOME");
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("OPENAI_API_KEY")) || (codexHome is not null && File.Exists(Path.Combine(codexHome, "auth.json"))))
        {
            throw new InvalidOperationException("Readiness App Server was authenticated.");
        }

        if (!args.Contains("shell_environment_policy.inherit=none")) throw new InvalidOperationException("Readiness shell inherits ambient variables.");
        var policy = string.Join(" ", args.Where(a => a.StartsWith("shell_environment_policy.set=", StringComparison.Ordinal)));
        var environment = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (Match pair in PolicyPair().Matches(policy))
        {
            environment[JsonNode.Parse(pair.Groups[1].Value)!.GetValue<string>()] = JsonNode.Parse(pair.Groups[2].Value)!.GetValue<string>();
        }

        for (var request = first; request is not null; request = Read(allowEndOfStream: true))
        {
            if (Text(request["method"]) != "command/exec") throw new InvalidOperationException($"Readiness called {Text(request["method"])}.");
            var parameters = request["params"]!;
            var command = (parameters["command"] as JsonArray)!.Select(n => Text(n)).ToList();
            var start = new ProcessStartInfo(command[0])
            {
                WorkingDirectory = Text(parameters["cwd"]),
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            foreach (var argument in command.Skip(1)) start.ArgumentList.Add(argument);
            start.Environment.Clear();
            foreach (var (key, value) in environment) start.Environment[key] = value;
            using var child = Process.Start(start)!;
            var stdout = child.StandardOutput.ReadToEndAsync();
            var stderr = child.StandardError.ReadToEndAsync();
            if (!child.WaitForExit(parameters["timeoutMs"]!.GetValue<int>()))
            {
                child.Kill(entireProcessTree: true);
                throw new InvalidOperationException("Readiness fixture child timed out.");
            }

            Respond(request["id"], new JsonObject { ["exitCode"] = child.ExitCode, ["stdout"] = stdout.GetAwaiter().GetResult(), ["stderr"] = stderr.GetAwaiter().GetResult() });
        }

        return 0;
    }

    private static string Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : node?.ToJsonString() ?? string.Empty;

    /// <summary>One <c>"KEY"="VALUE"</c> pair of the shell policy's inline table, both JSON string literals.</summary>
    [GeneratedRegex(@"(""(?:[^""\\]|\\.)*"")=(""(?:[^""\\]|\\.)*"")")]
    private static partial Regex PolicyPair();
}
