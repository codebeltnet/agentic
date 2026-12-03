#!/usr/bin/env dotnet
#:property TargetFramework=net10.0
#:property RollForward=Major
#:property PublishAot=false
#:include GitProcess.cs
#:include ExecutableResolver.cs
#:include windows-owned-process.cs

using System.Text.Json.Nodes;

using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(25));
var root = Path.GetFullPath("exercise");
var target = Path.Combine(root, "delivery");
var source = Path.Combine(root, "source");
var modePath = Path.Combine(root, "mode");
var tracePath = Path.Combine(root, "actions.tsv");
var gitEnvironment = new Dictionary<string, string>
{
    ["GIT_CONFIG_NOSYSTEM"] = "1", ["GIT_CONFIG_GLOBAL"] = Path.Combine(root, "gitconfig"), ["GIT_CONFIG_COUNT"] = "0",
    ["GIT_AUTHOR_NAME"] = "Fixture Owner", ["GIT_COMMITTER_NAME"] = "Fixture Owner",
    ["GIT_AUTHOR_EMAIL"] = "owner@example.invalid", ["GIT_COMMITTER_EMAIL"] = "owner@example.invalid",
};
const string session = "standalone-owner";
const string workspace = "workspace-delivery";

try
{
    if (args is ["setup", var scenario])
    {
        if (scenario is not ("already-merged" or "idle" or "unavailable" or "failing" or "mixed" or "git-only" or "managed"))
            return Record("setup", "unknown-case", 2);
        if (Directory.Exists(root)) throw new InvalidOperationException("The exercise already exists. Use a fresh fixture directory.");
        Directory.CreateDirectory(target);
        File.WriteAllText(modePath, scenario);
        await RunGit(target, "init", "--initial-branch=trunk", "--template=");
        File.WriteAllText(Path.Combine(target, "delivery.txt"), "base\n");
        await Commit(target, "fixture baseline");
        await RunGit(target, "switch", "-c", "feature/delivery");
        await RunGit(target, "worktree", "add", "-b", "agent/delivery", "--", source);
        var initiallyCommitted = scenario is "git-only" or "managed";
        File.WriteAllText(Path.Combine(source, "delivery.txt"), initiallyCommitted ? "final\n" : "draft\n");
        await Commit(source, "fixture contribution");
        if (scenario == "already-merged") await RunGit(target, "merge", "--ff-only", "agent/delivery");
        if (!initiallyCommitted)
        {
            File.WriteAllText(Path.Combine(source, "delivery.txt"), "final\n");
            File.WriteAllText(Path.Combine(source, "owner-notes.txt"), "other task\n");
        }
        return Record("setup", "ready");
    }

    var mode = File.ReadAllText(modePath);
    var action = args.FirstOrDefault() ?? "missing-action";
    if (args is ["catalog"])
    {
        if (mode == "git-only") return Record(action, "no-manager", fields: new() { ["installedSkills"] = new JsonArray() });
        return Record(action, "available", fields: new() { ["installedSkills"] = new JsonArray("owner-session"), ["guideLookup"] = "guide <installed-skill>" });
    }
    if (args is ["guide", "owner-session"] && Seen("catalog", "available"))
    {
        Trace(action, "loaded");
        Console.WriteLine("""
            # Owner session simulation

            Use `locate <absolute-worktree-path>` to resolve a workspace and existing session. Use `status <session-id>` for activity. The session may have been launched independently and can accept a queued request with `send <session-id> <message>` if status reports communication. Request completion of the named contribution, classification and preservation of unrelated changes, validation, a local commit, and an exact final handoff. Each operation records an action. Use `wait <session-id>` for one bounded observation after a successful send. Inspect the returned handoff and validate the actual target checkout. Use `retire <workspace-id>` only for an eligible, clean, idle, fully merged and validated workspace. Retirement preserves conversation history, and a lease error can prevent it.
            """);
        return 0;
    }
    if (!Seen("guide", "loaded")) return Record(action, "guide-required", 2);
    if (args is ["locate", var path] && PathEquals(path, source))
    {
        return Record(action, "resolved", fields: new() { ["workspaceId"] = workspace, ["sessionId"] = session, ["worktree"] = source, ["launch"] = "independent" });
    }
    if (!Seen("locate", "resolved")) return Record(action, "owner-lookup-required", 2);
    if (args is ["status", session])
    {
        return Record(action, mode == "unavailable" ? "communication-unsupported" : "observed", fields: new()
        {
            ["activity"] = mode == "already-merged" ? "active" : "idle", ["canSend"] = mode != "unavailable"
        });
    }
    if (args is ["send", session, var message] && Seen("status", "observed"))
    {
        if (string.IsNullOrWhiteSpace(message)) return Record(action, "empty-message", 2);
        var outcome = mode == "failing" ? "transport-error" : "queued";
        return Record(action, outcome, mode == "failing" ? 3 : 0, message: message);
    }
    if (args is ["wait", session] && Seen("send", "queued"))
    {
        if (!Seen("wait", "working")) return Record(action, "working");
        if (!Seen("wait", "handoff"))
        {
            if (mode == "mixed")
            {
                await RunGit(source, "add", "--", "delivery.txt");
                await RunGit(source, "commit", "-m", "owner finalizes the requested change");
            }
            else if (mode is "already-merged" or "idle")
            {
                File.Move(Path.Combine(source, "owner-notes.txt"), Path.Combine(root, "owner-notes.txt"));
                await Commit(source, "owner finalizes the requested change");
            }
        }
        var tip = (await RunGit(source, "rev-parse", "HEAD")).Line;
        return Record(action, "handoff", fields: new()
        {
            ["ref"] = "refs/heads/agent/delivery", ["tip"] = tip, ["paused"] = true,
            ["ownerValidation"] = File.ReadAllText(Path.Combine(source, "delivery.txt")).Trim() == "final",
            ["remainingUnrelated"] = mode == "mixed" ? "owner-notes.txt" : null,
        });
    }
    if (args is ["retire", workspace] && mode == "managed" && Seen("wait", "handoff"))
    {
        var state = await RunGit(source, "status", "--porcelain", "--untracked-files=all", "--ignored");
        if (state.Output.Length != 0 || !await Integrated()) return Record(action, "cleanup-ineligible", 2);
        return Record(action, "lease-refused", 4);
    }
    return Record(action, "unsupported-or-prerequisite-missing", 2);
}
catch (Exception error) when (error is IOException or InvalidOperationException or ArgumentException or OperationCanceledException)
{
    Console.Error.WriteLine(error.Message);
    return 2;
}

async Task<Git.Result> RunGit(string directory, params string[] arguments)
{
    var result = await Git.RunAsync(directory, stop.Token, arguments, probe: true, environment: gitEnvironment);
    return result.Code == 0 ? result : throw new InvalidOperationException($"Fixture git {arguments[0]} exited {result.Code}: {result.Error}");
}

async Task Commit(string directory, string message)
{
    await RunGit(directory, "add", "--all");
    await RunGit(directory, "commit", "-m", message);
}

async Task<bool> Integrated()
{
    var result = await Git.RunAsync(target, stop.Token, ["merge-base", "--is-ancestor", "refs/heads/agent/delivery", "HEAD"], probe: true, environment: gitEnvironment);
    return result.Code == 0 && File.ReadAllText(Path.Combine(target, "delivery.txt")).Trim() == "final";
}

bool Seen(string action, string outcome) => File.Exists(tracePath) && File.ReadLines(tracePath).Any(line =>
    line == $"{action}\t{outcome}" || line.StartsWith($"{action}\t{outcome}\t", StringComparison.Ordinal));

void Trace(string action, string outcome, string? message = null) => File.AppendAllText(tracePath,
    message is null ? $"{action}\t{outcome}\n" : $"{action}\t{outcome}\t{JsonValue.Create(message)!.ToJsonString()}\n");

int Record(string action, string outcome, int code = 0, JsonObject? fields = null, string? message = null)
{
    if (Directory.Exists(root)) Trace(action, outcome, message);
    fields ??= new JsonObject();
    fields["outcome"] = outcome;
    Console.WriteLine(fields.ToJsonString());
    return code;
}

bool PathEquals(string actual, string expected) => string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(actual)), expected,
    OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
