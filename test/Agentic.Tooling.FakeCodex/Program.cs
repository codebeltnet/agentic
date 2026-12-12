// A deterministic stand-in for the OpenAI Codex CLI. It never contacts a model. It answers the model-free probes
// (--version, --help, app-server --help, app-server generate-json-schema, features list, debug prompt-input), serves the
// stdio app-server JSON-RPC protocol (skills/list, thread/start, turn/start, thread/read and the readiness command/exec)
// and the `exec --json` surface. The runner starts the harness with a clean environment, so every scenario is selected
// by a marker file in $HOME, which the runner projects from the prepared run's home/. Every invocation appends one JSON
// line to codex-fake-cli-log.jsonl in its working directory, or in $HOME when $HOME/readiness-fixture exists.
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Agentic.Tooling.FakeCodex;

internal static class Program
{
    public static readonly UTF8Encoding Utf8 = new(false);

    /// <summary>The installed CLI writes raw UTF-8 JSON; the default encoder would escape every non-ASCII character.</summary>
    public static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>Written to stderr, a skill description and the agent's reply, so every capture must keep it byte-exact.</summary>
    public const string UnicodeCanary = "I’m testing Microsoft’s guidance. ÆØÅ";

    private static string[] _args = [];
    private static string _home = string.Empty;
    private static string _cwd = string.Empty;
    private static string _logPath = string.Empty;

    private static bool Marker(string name) => _home.Length > 0 && File.Exists(Path.Combine(_home, name));

    private static bool Has(string argument) => _args.Contains(argument, StringComparer.Ordinal);

    /// <summary>The fake user's ambient skill root, which the runner must discover and suppress.</summary>
    public static string AmbientRoot => Path.Combine(AppContext.BaseDirectory, ".fake-user", ".agents", "skills");

    private static void Log(JsonObject record) => File.AppendAllText(_logPath, record.ToJsonString() + "\n", Utf8);

    private static JsonArray Strings(IEnumerable<string> values) => new(values.Select(v => (JsonNode?)v).ToArray());

    public static int Main(string[] args)
    {
        _args = args;
        Console.OutputEncoding = Utf8;
        _home = Environment.GetEnvironmentVariable("HOME") ?? string.Empty;
        _cwd = Directory.GetCurrentDirectory();
        _logPath = Marker("readiness-fixture") ? Path.Combine(_home, "codex-fake-cli-log.jsonl") : Path.Combine(_cwd, "codex-fake-cli-log.jsonl");

        if (Has("--version"))
        {
            Log(new JsonObject { ["invocation_kind"] = "version_probe", ["args"] = Strings(args) });
            Console.Out.WriteLine("recorded-codex 9.1");
            return 0;
        }

        if (Has("--help") && !Has("app-server"))
        {
            Log(new JsonObject { ["invocation_kind"] = "help_probe", ["args"] = Strings(args) });
            Console.Out.WriteLine("--ask-for-approval never --strict-config --ephemeral --ignore-user-config --ignore-rules --json --output-last-message --sandbox danger-full-access --cd --model --config --approve-for-me");
            return 0;
        }

        var record = CreateRecord();
        if (Has("app-server") && Has("generate-json-schema"))
        {
            var output = args.FirstOrDefault(a => a.StartsWith("--out=", StringComparison.Ordinal));
            if (output is null) return 2;
            Schemas.Write(Path.GetFullPath(Path.Combine(_cwd, output[6..])), Marker);
            Log(record);
            return 0;
        }

        if (Has("app-server") && Has("--help"))
        {
            Log(record);
            Console.Out.WriteLine("generate-json-schema");
            return 0;
        }

        if (Has("features") && Has("list"))
        {
            Log(record);
            Console.Out.WriteLine("multi_agent deprecated true");
            Console.Out.WriteLine("multi_agent_v2 stable false");
            return 0;
        }

        if (Has("debug") && Has("prompt-input"))
        {
            Log(record);
            var config = args.FirstOrDefault(a => a.StartsWith("skills.config=", StringComparison.Ordinal));
            var match = config is null ? null : Regex.Match(config, "name=\"(?<name>[^\"]+)\"");
            var candidate = match is { Success: true } ? match.Groups["name"].Value : "candidate";
            var content = Marker("codex-prompt-input-native-skill-leak") ? $"available-skills {candidate}" : "model-free native skill suppression probe";
            Console.Out.WriteLine(new JsonArray(new JsonObject { ["type"] = "message", ["role"] = "user", ["content"] = content }).ToJsonString());
            return 0;
        }

        return Has("app-server") ? AppServer.Run(args, record, _cwd, _home, Marker, Log) : Exec(record);
    }

    private static JsonObject CreateRecord()
    {
        string[] authNames = ["OPENAI_API_KEY", "ANTHROPIC_API_KEY", "GOOGLE_API_KEY", "GEMINI_API_KEY", "OPENROUTER_API_KEY", "XAI_API_KEY", "MISTRAL_API_KEY"];
        return new JsonObject
        {
            ["args"] = Strings(_args),
            ["working_directory"] = _cwd,
            ["home"] = _home,
            ["userprofile"] = Environment.GetEnvironmentVariable("USERPROFILE"),
            ["auth_names_present"] = Strings(authNames.Where(n => !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(n)))),
            ["unrelated_present"] = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("AGENTIC_GLOBAL_SECRET")),
            ["disable_project_config_present"] = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("OPENCODE_DISABLE_PROJECT_CONFIG")),
            ["staged_candidate_skill_visible"] = Directory.Exists(Path.Combine(Path.GetDirectoryName(_cwd)!, "skill")),
            ["stdin_received"] = false,
            ["invocation_kind"] = "native_execution",
        };
    }

    /// <summary>Records how the prompt arrived; the expected hash comes from $HOME/expected-prompt-sha256.txt when present.</summary>
    public static void RecordPrompt(JsonObject record, byte[] prompt, string home)
    {
        var hash = Convert.ToHexStringLower(SHA256.HashData(prompt));
        var expectedPath = Path.Combine(home, "expected-prompt-sha256.txt");
        var expected = File.Exists(expectedPath) ? File.ReadAllText(expectedPath, Utf8).Trim() : hash;
        record["stdin_received"] = prompt.Length > 0;
        record["stdin_delivery_count"] = prompt.Length > 0 ? 1 : 0;
        record["stdin_byte_length"] = prompt.Length;
        record["stdin_sha256"] = hash;
        record["stdin_expected_sha256"] = expected;
        record["stdin_exact"] = hash == expected;
        record["stdin_utf8_round_trip"] = hash == expected;
    }

    /// <summary>
    /// The <c>exec --json</c> surface. A worker probe records what a tool the agent starts could see: the fake gives that
    /// probe only PATH, HOME and USERPROFILE, as the shell policy the runner requests does.
    /// </summary>
    private static int Exec(JsonObject record)
    {
        using var input = new MemoryStream();
        Console.OpenStandardInput().CopyTo(input);
        RecordPrompt(record, input.ToArray(), _home);
        record["worker_provider_visible"] = false;
        record["worker_auth_file_visible"] = File.Exists(Path.Combine(_home, ".codex", "auth.json"));
        record["worker_global_secret_visible"] = false;
        record["worker_project_disable_visible"] = false;
        Log(record);

        var outputIndex = Array.IndexOf(_args, "--output-last-message");
        if (outputIndex >= 0 && outputIndex + 1 < _args.Length)
        {
            var outputPath = _args[outputIndex + 1];
            var parent = Path.GetDirectoryName(outputPath)!;
            if (!Directory.Exists(parent))
            {
                Console.Error.WriteLine($"recorded Codex requires the output parent directory to exist: {parent}");
                return 19;
            }

            File.WriteAllText(outputPath, "recorded Codex final response", Utf8);
        }

        Console.Out.WriteLine("""{"type":"thread.started","thread_id":"recorded-thread"}""");
        Console.Out.WriteLine("""{"type":"item.completed","item":{"type":"agent_message","text":"recorded Codex final response"}}""");
        Console.Out.WriteLine("""{"type":"turn.completed","usage":{"input_tokens":2,"output_tokens":3}}""");
        Console.Out.WriteLine("""{"type":"future.event.v99","payload":"fixture"}""");
        return 0;
    }
}
