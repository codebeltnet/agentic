// A deterministic stand-in for the Claude Code CLI. It never contacts a model. It answers the model-free --version and
// --help probes and the headless `-p --output-format stream-json` surface. The scenario is read from
// $HOME/claude-fake-scenario.txt because the runner launches the session with a clean environment; an optional
// `:<milliseconds>` suffix sets the delay of the timeout and slow-turns scenarios. Every session invocation appends one
// JSON line to claude-fake-cli-log.jsonl in its working directory, and `purge` records its path in purge-log.txt under
// CLAUDE_CONFIG_DIR (the fake host configuration). Each session also leaves one file under CLAUDE_CONFIG_DIR/fake-sessions,
// which outlives the disposable working directory of a grader. CLAUDE_CONFIG_DIR/fake-grader holds scripted grader answers, each
// used once by a session whose task contains its `task`, and CLAUDE_CONFIG_DIR/fake-worker-tool.txt makes a worker with a staged
// tool package acquire it the way `dnx` does.
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

var utf8 = new UTF8Encoding(false);
Console.OutputEncoding = utf8;

if (args.Contains("--version"))
{
    Console.Out.WriteLine("9.9.9-fixture (Claude Code)");
    return 0;
}

if (args.Length > 1 && args[0] == "purge")
{
    File.AppendAllText(Path.Combine(Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR")!, "purge-log.txt"), args[1] + "\n", utf8);
    return 0;
}

if (args.Contains("--help"))
{
    Console.Out.WriteLine("Usage: claude [options]");
    Console.Out.WriteLine("  -p, --print  --output-format <format> (choices: \"text\", \"json\", \"stream-json\")  --verbose");
    Console.Out.WriteLine("  --model <model>  --session-id <uuid>  -r, --resume [value]  --effort <level>");
    Console.Out.WriteLine("  --permission-mode <mode> (choices: \"acceptEdits\", \"bypassPermissions\", \"plan\")");
    Console.Out.WriteLine("  --setting-sources <sources>  --strict-mcp-config  --safe-mode");
    return 0;
}

string? Value(string name)
{
    var index = Array.IndexOf(args, name);
    return index < 0 || index + 1 >= args.Length ? null : args[index + 1];
}

using var input = new MemoryStream();
Console.OpenStandardInput().CopyTo(input);
var promptSha = Convert.ToHexStringLower(SHA256.HashData(input.ToArray()));

var home = Environment.GetEnvironmentVariable("HOME") ?? string.Empty;
var scenarioPath = Path.Combine(home, "claude-fake-scenario.txt");
var scenarioText = File.Exists(scenarioPath) ? File.ReadAllText(scenarioPath).Trim() : "normal";
var separator = scenarioText.IndexOf(':');
var scenario = separator < 0 ? scenarioText : scenarioText[..separator];
var delay = separator < 0 ? (int?)null : int.Parse(scenarioText[(separator + 1)..], System.Globalization.CultureInfo.InvariantCulture);
var model = Value("--model");
var sessionId = Value("--resume") ?? Value("--session-id");
var cwd = Directory.GetCurrentDirectory();
var parent = Path.GetDirectoryName(cwd)!;

var logPath = Path.Combine(cwd, "claude-fake-cli-log.jsonl");
var log = new JsonObject
{
    ["arguments"] = new JsonArray(args.Select(a => (JsonNode?)a).ToArray()),
    ["scenario"] = scenario,
    ["prompt_sha256"] = promptSha,
    ["cwd"] = cwd,
    ["home"] = home,
    ["claude_config_dir"] = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR"),
    ["subagent_model"] = Environment.GetEnvironmentVariable("CLAUDE_CODE_SUBAGENT_MODEL"),
    ["credential_present"] = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("CLAUDE_CODE_OAUTH_TOKEN")) || !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY")),
    ["staged_skill_visible"] = Directory.Exists(Path.Combine(parent, "skill")),
    ["interaction_visible"] = File.Exists(Path.Combine(parent, "interaction.json")),
};
File.AppendAllText(logPath, log.ToJsonString() + "\n", utf8);
var isGrader = utf8.GetString(input.ToArray()).StartsWith("Grade this one response independently.", StringComparison.Ordinal);
if (Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR") is { Length: > 0 } hostConfig && Directory.Exists(hostConfig))
{
    var sessions = Directory.CreateDirectory(Path.Combine(hostConfig, "fake-sessions")).FullName;
    File.WriteAllText(Path.Combine(sessions, $"{Guid.NewGuid():N}.json"),
        new JsonObject { ["role"] = isGrader ? "grader" : "worker", ["model"] = model, ["effort"] = Value("--effort") }.ToJsonString(), utf8);
}

var graderAnswer = """[{"passed":true,"evidence":"Fixture confirmed"}]""";
if (isGrader && Path.Combine(Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR")!, "fake-grader") is var scripted && Directory.Exists(scripted))
{
    var prompt = utf8.GetString(input.ToArray());
    foreach (var file in Directory.GetFiles(scripted, "*.json").Order(StringComparer.Ordinal))
    {
        JsonNode entry;
        try
        {
            entry = JsonNode.Parse(File.ReadAllText(file))!;
            if (!prompt.Contains($"Task: {entry["task"]}", StringComparison.Ordinal)) continue;
            File.Move(file, file + ".used");
        }
        catch (IOException)
        {
            // Another grader took this answer first.
            continue;
        }

        graderAnswer = entry["answer"]!.GetValue<string>();
        break;
    }
}

var ranTool = false;
if (!isGrader && Path.Combine(Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR")!, "fake-worker-tool.txt") is var tool && File.Exists(tool)
    && Path.Combine(home, "agentic-cli") is var offered && Directory.Exists(offered))
{
    var package = Directory.GetFiles(offered, "*.nupkg").Single();
    var version = Path.GetFileNameWithoutExtension(package)["Codebelt.Agentic.Cli.".Length..];
    var target = Directory.CreateDirectory(Path.Combine(Environment.GetEnvironmentVariable("NUGET_PACKAGES")!, "codebelt.agentic.cli", version)).FullName;
    var acquired = Path.Combine(target, $"codebelt.agentic.cli.{version}.nupkg");
    if (File.ReadAllText(tool).Trim() == "staged") File.Copy(package, acquired);
    else File.WriteAllText(acquired, "another build");
    ranTool = true;
}

if (scenario == "timeout")
{
    Thread.Sleep(delay ?? 30_000);
    return 0;
}

if (scenario == "slow-turns") Thread.Sleep(delay ?? 5_000);

// Safe mode suppresses every user and project skill; only a broken suppression lists them.
string[] skills = scenario switch
{
    "candidate-leak" => ["candidate"],
    "ambient-leak" => ["ambient-skill"],
    _ => [],
};
var initModel = scenario == "model-mismatch" ? "claude-other-model" : model;
var reportedSession = scenario == "session-mismatch" ? Guid.NewGuid().ToString() : sessionId;
var turn = File.ReadAllLines(logPath).Count(l => l.Length > 0);
var isError = scenario == "error";

void Write(JsonObject value) => Console.Out.WriteLine(value.ToJsonString());

Write(new JsonObject
{
    ["type"] = "system",
    ["subtype"] = "init",
    ["session_id"] = reportedSession,
    ["cwd"] = cwd,
    ["model"] = initModel,
    ["permissionMode"] = "bypassPermissions",
    ["apiKeySource"] = "none",
    ["claude_code_version"] = "9.9.9-fixture",
    ["skills"] = new JsonArray(skills.Select(s => (JsonNode?)s).ToArray()),
    ["plugins"] = new JsonArray(),
    ["mcp_servers"] = new JsonArray(),
    ["tools"] = new JsonArray("Bash", "Read", "Skill"),
});
Write(new JsonObject
{
    ["type"] = "assistant",
    ["session_id"] = reportedSession,
    ["parent_tool_use_id"] = null,
    ["message"] = new JsonObject
    {
        ["model"] = initModel,
        ["content"] = new JsonArray(
            new JsonObject { ["type"] = "text", ["text"] = $"fake turn {turn}" },
            ranTool
                ? new JsonObject { ["type"] = "tool_use", ["id"] = "toolu_fixture", ["name"] = "Bash", ["input"] = new JsonObject { ["command"] = "dnx Codebelt.Agentic.Cli --yes -- --version" } }
                : new JsonObject { ["type"] = "tool_use", ["id"] = "toolu_fixture", ["name"] = "Read", ["input"] = new JsonObject { ["file_path"] = "README.md" } }),
    },
});
Write(new JsonObject
{
    ["type"] = "result",
    ["subtype"] = isError ? "error_during_execution" : "success",
    ["is_error"] = isError,
    ["session_id"] = reportedSession,
    ["result"] = isGrader
        ? graderAnswer
        : $"Claude fixture final response turn {turn}",
    ["num_turns"] = 1,
    ["duration_ms"] = 10,
    ["duration_api_ms"] = 8,
    ["total_cost_usd"] = 0.0125,
    ["usage"] = new JsonObject { ["input_tokens"] = 100, ["cache_creation_input_tokens"] = 20, ["cache_read_input_tokens"] = 300, ["output_tokens"] = 50 },
});
return isError ? 1 : 0;
