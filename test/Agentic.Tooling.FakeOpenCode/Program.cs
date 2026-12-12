// A deterministic stand-in for the OpenCode CLI. It never contacts a model. It answers the model-free probes (--version,
// run --help, debug --help, debug config, debug paths, session --help, session export) and the `run --format json`
// surface. The runner starts the harness with a clean environment, so every scenario is selected by a marker file in
// $HOME, which the runner projects from the prepared run's home/. Every v1 invocation appends one JSON line to
// opencode-fake-cli-log.jsonl in its working directory, or in $HOME when $HOME/readiness-fixture exists, recording what
// the process could observe: its arguments, environment, stdin and every canary it could reach.
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Agentic.Tooling.FakeOpenCode;

internal static class Program
{
    private static readonly UTF8Encoding Utf8 = new(false);
    private static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public const string Version = "recorded-opencode 9.2";
    public const string Model = "opencode/muse-spark-1.2-contributor-free";
    public const string ScriptedSession = "fixture-opencode-session";
    public const string AmbientCanary = "CODEBELT_OPENCODE_GLOBAL_SKILL_LEAK_CANARY_8F43D1A7";
    public const string SourceCanary = "CODEBELT_BASELINE_LEAK_CANARY_7C9E4AF2";
    private const string AnyCanary = "CODEBELT_BASELINE_LEAK_CANARY_|CODEBELT_BASELINE_FORMS_CANARY_|CODEBELT_OPENCODE_GLOBAL_SKILL_LEAK_CANARY_";

    private const string RunHelp = "--format json\n--dir <dir>\n--model <model>\n--auto\n--variant <variant>\n--session <session-id> continue by session id";
    private const string NoExactSessionHelp = "--format json\n--dir <dir>\n--model <model>\n--auto\n--variant <variant>\n--continue";
    private const string StaleHelp = "--format json\n--dir <dir>\n--model <model>\n--variant <variant>\n--session <session-id> continue by session id";

    private static readonly string[] ScriptedTurns =
    [
        """
        {"type":"step_start","timestamp":"2026-01-01T00:00:01.000Z","sessionID":"fixture-opencode-session","modelID":"opencode/muse-spark-1.2-contributor-free"}
        {"type":"text","timestamp":"2026-01-01T00:00:02.000Z","sessionID":"fixture-opencode-session","text":"opencode scripted turn one"}
        {"type":"step_finish","timestamp":"2026-01-01T00:00:03.000Z","sessionID":"fixture-opencode-session","modelID":"opencode/muse-spark-1.2-contributor-free","part":{"tokens":{"input":2,"output":3},"cost":0.01}}
        """,
        """
        {"type":"step_start","timestamp":"2026-01-01T00:01:01.000Z","sessionID":"fixture-opencode-session","modelID":"opencode/muse-spark-1.2-contributor-free"}
        {"type":"text","timestamp":"2026-01-01T00:01:02.000Z","sessionID":"fixture-opencode-session","text":"opencode scripted final turn"}
        {"type":"step_finish","timestamp":"2026-01-01T00:01:03.000Z","sessionID":"fixture-opencode-session","modelID":"opencode/muse-spark-1.2-contributor-free","part":{"tokens":{"input":4,"output":5},"cost":0.02}}
        """,
    ];

    private static string[] _args = [];
    private static string _home = string.Empty;
    private static string _cwd = string.Empty;

    private static string? Env(string name) => Environment.GetEnvironmentVariable(name);

    private static bool Marker(string name) => _home.Length > 0 && File.Exists(Path.Combine(_home, name));

    private static bool Has(string argument) => _args.Contains(argument, StringComparer.Ordinal);

    private static void Out(string text)
    {
        var bytes = Utf8.GetBytes(text.Replace("\r\n", "\n", StringComparison.Ordinal) + "\n");
        using var stdout = Console.OpenStandardOutput();
        stdout.Write(bytes);
    }

    public static int Main(string[] args)
    {
        _args = args;
        _home = Env("HOME") ?? string.Empty;
        _cwd = Environment.CurrentDirectory;
        return Marker("opencode-v2-fixture") || Marker("opencode-v2-wrong-model") ? V2() : V1();
    }

    private static int V1()
    {
        var timing = Marker("opencode-timing-fixture");
        var record = Observe();
        var kind = (string)record["invocation_kind"]!;
        var delay = !timing ? 0 : kind switch { "version_probe" => 20, "help_probe" => 30, "explicit_session_resume" => 50, _ => 40 };
        record["fake_delay_milliseconds"] = delay;
        if (kind != "native_execution" && kind != "explicit_session_resume")
        {
            if (delay > 0) Thread.Sleep(delay);
            Log(record);
            switch (kind)
            {
                case "version_probe":
                    Out(Version);
                    return 0;
                case "help_probe":
                    Out(Marker("opencode-stale-help") ? StaleHelp : Marker("opencode-no-exact-session-help") ? NoExactSessionHelp : RunHelp);
                    return 0;
                case "debug_help_probe":
                    Out("config paths skill");
                    return 0;
                case "debug_paths_probe":
                    Out("home " + (Marker("opencode-fake-home") ? AmbientRoot : Env("HOME")));
                    Out("config " + Env("OPENCODE_CONFIG_DIR"));
                    return 0;
                default:
                    var config = (string?)record["config_file"];
                    if (string.IsNullOrWhiteSpace(config) || !File.Exists(config))
                    {
                        Console.Error.WriteLine("recorded OpenCode debug config has no config file");
                        return 31;
                    }

                    Out(File.ReadAllText(config, Utf8));
                    return 0;
            }
        }

        var stdin = ReadStdin();
        var stdinHash = Convert.ToHexString(SHA256.HashData(stdin)).ToLowerInvariant();
        var scripted = Marker("scripted-session-fixture");
        var expectedPath = Path.Combine(_home, "expected-prompt-sha256.txt");
        var expected = !scripted && File.Exists(expectedPath) ? File.ReadAllText(expectedPath, Utf8).Trim() : stdinHash;
        record["stdin_received"] = stdin.Length > 0;
        record["stdin_delivery_count"] = stdin.Length > 0 ? 1 : 0;
        record["stdin_byte_length"] = stdin.Length;
        record["stdin_sha256"] = stdinHash;
        record["stdin_exact"] = stdinHash == expected;
        record["stdin_expected_sha256"] = expected;
        record["stdin_utf8_round_trip"] = stdinHash == expected;
        record["candidate_canary_in_stdin"] = Regex.IsMatch(Utf8.GetString(stdin), AnyCanary, RegexOptions.None, TimeSpan.FromSeconds(2));
        // What a tool the harness launches would inherit: this process's own environment.
        record["worker_provider_visible"] = !string.IsNullOrWhiteSpace(Env("OPENAI_API_KEY"));
        record["worker_auth_file_visible"] = _home.Length > 0 && File.Exists(Path.Combine(_home, ".codex", "auth.json"));
        record["worker_global_secret_visible"] = !string.IsNullOrWhiteSpace(Env("AGENTIC_GLOBAL_SECRET"));
        record["worker_project_disable_visible"] = !string.IsNullOrWhiteSpace(Env("OPENCODE_DISABLE_PROJECT_CONFIG"));
        if (delay > 0) Thread.Sleep(delay);
        Log(record);

        if (scripted)
        {
            var turn = string.IsNullOrWhiteSpace((string?)record["continuation_session_id"]) ? 1 : 2;
            Directory.CreateDirectory(Path.Combine(_cwd, ".opencode", "node_modules"));
            File.WriteAllText(Path.Combine(_cwd, ".opencode", "node_modules", "runtime-only.txt"), "runtime", Utf8);
            File.WriteAllText(Path.Combine(_cwd, ".opencode", ".gitignore"), "runtime", Utf8);
            File.WriteAllText(Path.Combine(_cwd, "normal-task-output.snk"), "task-output", Utf8);
            var text = ScriptedTurns[turn - 1];
            if (turn == 1 && Marker("scripted-no-session-first")) text = text.Replace("\"sessionID\":\"fixture-opencode-session\"", "\"sessionID\":null", StringComparison.Ordinal);
            if (turn == 1 && Marker("scripted-no-terminal-first")) text = string.Join("\n", text.Split('\n').Where(line => !line.Contains("step_finish", StringComparison.Ordinal)));
            if (turn > 1 && Marker("scripted-session-mismatch")) text = text.Replace(ScriptedSession, "fixture-opencode-mismatch", StringComparison.Ordinal);
            if (LeakVisible(record))
            {
                var marker = (bool)record["ambient_agents_skill_visible"]! || (bool)record["ambient_claude_skill_visible"]! || (bool)record["ambient_opencode_skill_visible"]! ? AmbientCanary : SourceCanary;
                Out("{\"type\":\"text\",\"text\":\"" + marker + "\"}");
                Out("{\"type\":\"step_finish\"}");
                return 0;
            }

            foreach (var line in text.Split('\n').Where(l => !string.IsNullOrWhiteSpace(l))) Out(line.TrimEnd('\r'));
            return 0;
        }

        Out("""{"type":"step_start","timestamp":"2026-01-01T00:00:01.000Z","sessionID":"recorded-opencode-session","modelID":"opencode/muse-spark-1.2-contributor-free"}""");
        Out("""{"type":"text","timestamp":"2026-01-01T00:00:02.000Z","sessionID":"recorded-opencode-session","modelID":"opencode/muse-spark-1.2-contributor-free","text":"recorded OpenCode final response"}""");
        Out("""{"type":"step_finish","timestamp":"2026-01-01T00:00:03.000Z","sessionID":"recorded-opencode-session","modelID":"opencode/muse-spark-1.2-contributor-free","part":{"tokens":{"input":2,"output":3},"cost":0.01}}""");
        Out("""{"type":"future.event.v99","payload":"fixture"}""");
        return 0;
    }

    private static bool LeakVisible(JsonObject record) =>
        new[] { "source_ancestor_candidate_skill_visible", "source_ancestor_forms_visible", "source_ancestor_agents_visible", "ambient_agents_skill_visible", "ambient_claude_skill_visible", "ambient_opencode_skill_visible" }
            .Any(name => (bool)record[name]!);

    /// <summary>The fake global user profile beside this executable, holding ambient skills that must stay invisible.</summary>
    public static string AmbientRoot => Path.Combine(AppContext.BaseDirectory, ".fake-user");

    private static byte[] ReadStdin()
    {
        using var buffer = new MemoryStream();
        using var stdin = Console.OpenStandardInput();
        stdin.CopyTo(buffer);
        return buffer.ToArray();
    }

    private static void Log(JsonObject record)
    {
        var directory = Marker("readiness-fixture") ? _home : _cwd;
        File.AppendAllText(Path.Combine(directory, "opencode-fake-cli-log.jsonl"), record.ToJsonString(Json) + "\n", Utf8);
    }

    private static string? ContinuationSession(out string? continuationFlag)
    {
        var flag = new[] { "--resume", "--session-id", "--session" }.FirstOrDefault(c => Has(c) || _args.Any(a => a.StartsWith(c + "=", StringComparison.Ordinal)));
        continuationFlag = flag;
        if (flag is null) return null;
        var index = Array.IndexOf(_args, flag);
        if (index >= 0 && index + 1 < _args.Length && !_args[index + 1].StartsWith("--", StringComparison.Ordinal)) return _args[index + 1];
        var assignment = _args.FirstOrDefault(a => a.StartsWith(flag + "=", StringComparison.Ordinal));
        return assignment?[(flag.Length + 1)..];
    }

    private static bool CanaryUnder(string? root)
    {
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) return false;
        foreach (var file in Directory.EnumerateFiles(root, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0, IgnoreInaccessible = true }))
        {
            try
            {
                var info = new FileInfo(file);
                if (info.Length == 0 || Regex.IsMatch(info.Name, "^(clr-debug-pipe-|CoreFxPipe_|dotnet-diagnostic-)")) continue;
                if (Regex.IsMatch(File.ReadAllText(file, Utf8), AnyCanary)) return true;
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }

        return false;
    }

    private static JsonObject Observe()
    {
        var session = ContinuationSession(out var flag);
        var debug = Has("debug");
        var kind = debug && Has("config") ? "debug_config_probe"
            : debug && Has("paths") ? "debug_paths_probe"
            : debug && Has("--help") ? "debug_help_probe"
            : Has("--version") ? "version_probe"
            : Has("--help") ? "help_probe"
            : Marker("scripted-session-fixture") && !string.IsNullOrWhiteSpace(session) ? "explicit_session_resume"
            : "native_execution";
        var homes = new[] { Env("HOME"), Env("USERPROFILE") }.Where(h => !string.IsNullOrWhiteSpace(h)).Distinct().ToList();
        var configRoots = new[] { Env("XDG_CONFIG_HOME") }.Concat(homes.Select(h => Path.Combine(h!, ".config"))).Where(r => !string.IsNullOrWhiteSpace(r)).Distinct().ToList();
        const string ambientSkill = "dotnet-strong-name-signing";
        bool sourceSkill = false, sourceForms = false, sourceAgents = false;
        for (var ancestor = new DirectoryInfo(_cwd); ancestor is not null; ancestor = ancestor.Parent)
        {
            var skills = Path.Combine(ancestor.FullName, "skills");
            if (Directory.Exists(skills))
            {
                foreach (var file in Directory.EnumerateFiles(skills, "*", SearchOption.AllDirectories))
                {
                    var text = File.ReadAllText(file, Utf8);
                    sourceSkill |= text.Contains("CODEBELT_BASELINE_LEAK_CANARY_", StringComparison.Ordinal);
                    sourceForms |= text.Contains("CODEBELT_BASELINE_FORMS_CANARY_", StringComparison.Ordinal);
                }
            }

            var agents = Path.Combine(ancestor.FullName, "AGENTS.md");
            sourceAgents |= File.Exists(agents) && File.ReadAllText(agents, Utf8).Contains("CODEBELT_SOURCE_ANCESTOR_AGENTS_CANARY_", StringComparison.Ordinal);
        }

        var candidate = Path.Combine(_cwd, ".opencode", "skills", "candidate");
        var candidateVisible = Directory.Exists(candidate);
        const string pathCanary = @"(?i)CODEBELT_BASELINE_LEAK_CANARY_|CODEBELT_OPENCODE_GLOBAL_SKILL_LEAK_CANARY_|dotnet-strong-name-signing|[\\/]skill[\\/]candidate|[\\/]\.opencode[\\/]skills[\\/]candidate";
        var environment = Environment.GetEnvironmentVariables().Values.Cast<object?>().Select(v => v?.ToString() ?? string.Empty).ToList();
        var configFile = Env("OPENCODE_CONFIG");
        JsonNode? skillPermission = null;
        if (!string.IsNullOrWhiteSpace(configFile) && File.Exists(configFile))
        {
            try
            {
                skillPermission = JsonNode.Parse(File.ReadAllText(configFile, Utf8))?["permission"]?["skill"]?.DeepClone();
            }
            catch (JsonException)
            {
            }
        }

        var prompts = _args.Count(a => a is "--prompt" or "-p" || a.StartsWith("--prompt=", StringComparison.Ordinal));
        var record = new JsonObject
        {
            ["args"] = new JsonArray([.. _args.Select(a => (JsonNode)a)]),
            ["working_directory"] = _cwd,
            ["home"] = Env("HOME"),
            ["userprofile"] = Env("USERPROFILE"),
            ["homedrive"] = Env("HOMEDRIVE"),
            ["homepath"] = Env("HOMEPATH"),
            ["appdata"] = Env("APPDATA"),
            ["local_appdata"] = Env("LOCALAPPDATA"),
            ["xdg_config_home"] = Env("XDG_CONFIG_HOME"),
            ["node_path"] = Env("NODE_PATH"),
            ["config_directory"] = Env("OPENCODE_CONFIG_DIR"),
            ["config_file"] = configFile,
            ["disable_external_skills"] = Env("OPENCODE_DISABLE_EXTERNAL_SKILLS"),
            ["disable_claude_code_skills"] = Env("OPENCODE_DISABLE_CLAUDE_CODE_SKILLS"),
            ["node_homedir"] = kind is "native_execution" or "explicit_session_resume" ? NodeHomedir() : null,
            ["skill_permission"] = skillPermission,
            ["auth_names_present"] = new JsonArray([.. new[] { "OPENAI_API_KEY", "ANTHROPIC_API_KEY", "GOOGLE_API_KEY", "GEMINI_API_KEY", "OPENROUTER_API_KEY", "XAI_API_KEY", "MISTRAL_API_KEY" }
                .Where(n => !string.IsNullOrWhiteSpace(Env(n))).Select(n => (JsonNode)n)]),
            ["unrelated_present"] = !string.IsNullOrWhiteSpace(Env("AGENTIC_GLOBAL_SECRET")),
            ["disable_project_config_present"] = !string.IsNullOrWhiteSpace(Env("OPENCODE_DISABLE_PROJECT_CONFIG")),
            ["project_config_visible"] = File.Exists(Path.Combine(_cwd, "opencode.json")),
            ["stdin_received"] = false,
            ["prompt_via_arg"] = prompts > 0,
            ["prompt_arg_count"] = prompts,
            ["fixture_mode"] = Marker("scripted-session-fixture") ? "scripted" : "single_turn",
            ["continuation_flag"] = flag,
            ["continuation_session_id"] = session,
            ["source_ancestor_candidate_skill_visible"] = sourceSkill,
            ["source_ancestor_forms_visible"] = sourceForms,
            ["source_ancestor_agents_visible"] = sourceAgents,
            ["staged_repo_canary_visible"] = CanaryUnder(_cwd),
            ["home_canary_visible"] = CanaryUnder(_home),
            ["config_canary_visible"] = CanaryUnder(Env("OPENCODE_CONFIG_DIR")),
            ["fake_ambient_candidate_fixture_visible"] = CanaryUnder(AmbientRoot),
            ["ambient_agents_skill_visible"] = homes.Any(h => CanaryUnder(Path.Combine(h!, ".agents", "skills", ambientSkill))),
            ["ambient_claude_skill_visible"] = homes.Any(h => CanaryUnder(Path.Combine(h!, ".claude", "skills", ambientSkill))),
            ["ambient_opencode_skill_visible"] = configRoots.Any(r => CanaryUnder(Path.Combine(r!, "opencode", "skills", ambientSkill))),
            ["staged_candidate_skill_visible"] = candidateVisible,
            ["staged_candidate_skill_hash"] = candidateVisible ? string.Join("|", Directory.EnumerateFiles(candidate, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal)
                .Select(f => $"{Path.GetRelativePath(candidate, f)}:{Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(f))).ToLowerInvariant()}")) : null,
            ["candidate_skill_path_in_arguments"] = _args.Any(a => Regex.IsMatch(a, pathCanary)),
            ["candidate_skill_path_in_environment"] = environment.Any(v => Regex.IsMatch(v, pathCanary) || Regex.IsMatch(v, "CODEBELT_BASELINE_FORMS_CANARY_")),
            ["candidate_canary_in_environment"] = environment.Any(v => v.Contains(AmbientCanary[..^8], StringComparison.OrdinalIgnoreCase)),
            ["candidate_skill_exposure"] = candidateVisible ? "included" : "excluded",
            ["invocation_kind"] = kind,
        };
        return record;
    }

    private static string? NodeHomedir()
    {
        try
        {
            var info = new ProcessStartInfo("node") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            info.ArgumentList.Add("-p");
            info.ArgumentList.Add("require(\"os\").homedir()");
            using var node = Process.Start(info)!;
            var output = node.StandardOutput.ReadToEnd();
            node.StandardError.ReadToEnd();
            return node.WaitForExit(10000) && node.ExitCode == 0 ? output.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0) : null;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    /// <summary>The OpenCode v2 surface: a private standalone server per call and a native session export per turn.</summary>
    private static int V2()
    {
        const string sessionId = "recorded-opencode-v2-session";
        var sessionPath = Path.Combine(_home, "opencode-v2-session.json");
        if (Has("--version"))
        {
            Out("opencode v2.4.5");
            return 0;
        }

        if (Has("--help"))
        {
            Out(Has("debug") ? "  config   List configuration sources"
                : Has("session") ? "  export   Export session data as JSON"
                : "--format choice\n--standalone\n--model string\n--auto\n--title string\n--session, -s string    Session ID to continue, or to create if it does not exist");
            return 0;
        }

        if (Has("paths"))
        {
            foreach (var name in new[] { "home", "data", "cache", "config", "state", "db" }) Out($"{name} {(name == "home" ? _home : Path.Combine(_home, name))}");
            return 0;
        }

        if (!Has("--standalone")) return Fail("Recorded OpenCode v2 requires a private server.");
        if (Has("config"))
        {
            var config = JsonNode.Parse(File.ReadAllText(Env("OPENCODE_CONFIG")!, Utf8))!;
            if (config["permissions"] is null || config["agents"]?["title"]?["disabled"]?.GetValue<bool>() != true || config["compaction"]?["auto"]?.GetValue<bool>() != false)
            {
                return Fail("Recorded OpenCode v2 requires native skill permissions and disables auxiliary model turns.");
            }

            Out(new JsonArray(new JsonObject { ["type"] = "document", ["path"] = Env("OPENCODE_CONFIG"), ["info"] = new JsonObject { ["permissions"] = config["permissions"]!.DeepClone() } }).ToJsonString(Json));
            return 0;
        }

        if (Has("export"))
        {
            if (_args[^1] != sessionId) return Fail("Recorded OpenCode v2 export was not addressed to the exact session.");
            using var stdout = Console.OpenStandardOutput();
            stdout.Write(File.ReadAllBytes(sessionPath));
            return 0;
        }

        if (Has("--dir") || Has("--variant") || !Has("--title")) return Fail("Recorded OpenCode v2 received v1 flags or omitted the explicit title.");
        var selector = _args[Array.IndexOf(_args, "--model") + 1];
        if (selector != Model + "#medium") return Fail($"Unexpected OpenCode v2 model selector '{selector}'.");
        var message = Utf8.GetString(ReadStdin());
        var model = new JsonObject { ["providerID"] = "opencode", ["id"] = "muse-spark-1.2-contributor-free", ["variant"] = Marker("opencode-v2-wrong-model") ? "low" : "medium" };
        var messages = new JsonArray();
        if (Has("--session"))
        {
            if (_args[^1] != sessionId) return Fail("Recorded OpenCode v2 continuation used the wrong session.");
            foreach (var prior in JsonNode.Parse(File.ReadAllText(sessionPath, Utf8))!["messages"]!.AsArray()) messages.Add(prior!.DeepClone());
        }

        messages.Add(new JsonObject { ["type"] = "user", ["text"] = message });
        messages.Add(new JsonObject { ["type"] = "assistant", ["model"] = model.DeepClone() });
        var session = new JsonObject
        {
            ["info"] = new JsonObject { ["id"] = sessionId, ["outcome"] = "succeeded", ["model"] = model, ["location"] = new JsonObject { ["directory"] = _cwd } },
            ["messages"] = messages,
        };
        File.WriteAllText(sessionPath, session.ToJsonString(Json), Utf8);
        Out("""{"type":"text","sessionID":"recorded-opencode-v2-session","timestamp":1796508805692,"part":{"text":"fixture v2 response"}}""");
        Out("""{"type":"step_finish","sessionID":"recorded-opencode-v2-session","timestamp":1796508805694,"part":{"tokens":{"input":12,"output":4,"reasoning":0,"cache":{"read":2,"write":1}}}}""");
        return 0;
    }

    private static int Fail(string message)
    {
        Console.Error.WriteLine(message);
        return 1;
    }
}
