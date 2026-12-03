#!/usr/bin/env dotnet
#:property TargetFramework=net10.0
#:property RollForward=Major
#:property PublishAot=false
#:include ../../skills/git-worktree-merge/scripts/GitProcess.cs
#:include ../../tooling/src/Agentic.Tooling/Execution/ExecutableResolver.cs
#:include ../eval-runners/windows-owned-process.cs

using System.Diagnostics;
using System.Text.Json;

if (args is not [var hostApp, var verifier]) throw new ArgumentException("Pass the simulated host and worktree verifier assemblies.");
hostApp = Path.GetFullPath(hostApp);
verifier = Path.GetFullPath(verifier);
const string owner = "standalone-owner";
const string workspace = "workspace-delivery";
const string request = "Finalize delivery.txt only. Classify and preserve unrelated changes, validate the result, commit it locally, report the exact ref and tip, and pause writes.";
string[] scenarios = ["already-merged", "idle", "unavailable", "failing", "mixed", "git-only", "managed"];
var clock = Stopwatch.StartNew();
using var stop = new CancellationTokenSource(TimeSpan.FromMinutes(2));
Console.CancelKeyPress += (_, eventArgs) => { eventArgs.Cancel = true; stop.Cancel(); };
Log("START", $"Simulated worktree coordination ({scenarios.Length} scenarios)");
using var heartbeat = new Timer(_ => Log("HEARTBEAT", "Simulated worktree coordination is running"), null,
    TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10));
var failures = 0;
try
{
    await Parallel.ForEachAsync(scenarios, new ParallelOptions { CancellationToken = stop.Token, MaxDegreeOfParallelism = 3 }, async (scenario, token) =>
    {
        var fixture = Directory.CreateTempSubdirectory("agentic-worktree-host-");
        try
        {
            await Verify(fixture.FullName, scenario, token);
            Log("PROGRESS", $"PASS {scenario}");
            if (OperatingSystem.IsWindows())
            {
                var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
                foreach (var file in fixture.EnumerateFiles("*", options)) file.IsReadOnly = false;
            }
            fixture.Delete(recursive: true);
        }
        catch (Exception error)
        {
            Interlocked.Increment(ref failures);
            Log("PROGRESS", $"FAIL {scenario}: {error.Message} (fixture {fixture.FullName})");
        }
    });
}
catch (OperationCanceledException) when (stop.IsCancellationRequested)
{
    Log("FAILED", "Simulated worktree coordination timed out or was cancelled");
    return 2;
}
Log(failures == 0 ? "COMPLETE" : "FAILED", $"{scenarios.Length - failures}/{scenarios.Length} simulated coordination scenarios passed");
return failures == 0 ? 0 : 1;

async Task Verify(string root, string scenario, CancellationToken token)
{
    var exercise = Path.Combine(root, "exercise");
    var target = Path.Combine(exercise, "delivery");
    var source = Path.Combine(exercise, "source");
    var notes = Path.Combine(source, "owner-notes.txt");
    var process = OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";
    var cli = (string assembly, string[] arguments) => Git.RunProcessAsync(Git.CreateStartInfo(process, root, [assembly, .. arguments]), token);

    await Host(0, "ready", "setup", scenario);
    var trunk = await Ref("trunk");
    var initialTip = await Ref("agent/delivery");
    var initialTarget = await Ref("feature/delivery");
    var initialStatus = (await LocalGit(source, "status", "--porcelain")).Output;

    if (scenario == "already-merged")
    {
        var snapshot = await cli(verifier, ["inspect", target, source, "--quiet"]);
        Require(snapshot.Code == 0, snapshot.Output + snapshot.Error);
        using var state = JsonDocument.Parse(snapshot.Output);
        var data = state.RootElement.GetProperty("sources")[0];
        Require(data.GetProperty("comparison").GetProperty("sourceInTarget").GetBoolean()
            && !data.GetProperty("state").GetProperty("clean").GetBoolean(), "reproduced reachable tip with modified and untracked files");
        Require(Trace().SequenceEqual(["setup\tready"]), "Git-only observation produced no host action");
        await Host(2, "guide-required", "send", owner, request);
    }

    await Host(0, scenario == "git-only" ? "no-manager" : "available", "catalog");
    if (scenario == "git-only")
    {
        await MergeAndValidate(initialTip);
        var eligible = await CheckCleanup(initialTip, source);
        Require(eligible.Code == 0, eligible.Output + eligible.Error);
        await LocalGit(target, "worktree", "remove", "--", source);
        var branchEligible = await CheckCleanup(initialTip, "-");
        Require(branchEligible.Code == 0, branchEligible.Output + branchEligible.Error);
        await LocalGit(target, "branch", "-d", "--", "agent/delivery");
        var refs = await LocalGit(target, "for-each-ref", "--format=%(refname)", "refs/heads/agent/delivery");
        Require(!Directory.Exists(source) && refs.Output.Length == 0, "eligible manual resource cleanup completes with native Git");
        Require(Trace().SequenceEqual(["setup\tready", "catalog\tno-manager"]), "Git-only branch used evidenced catalog result");
        return;
    }

    var guide = await cli(hostApp, ["guide", "owner-session"]);
    Require(guide.Code == 0 && guide.Output.Contains("queued request", StringComparison.Ordinal), "operational guide was loaded");
    var found = await Host(0, "resolved", "locate", source);
    Require(found.GetProperty("sessionId").GetString() == owner && found.GetProperty("launch").GetString() == "independent", "owner resolves without a supervised task or a child relationship");
    var status = await Host(0, scenario == "unavailable" ? "communication-unsupported" : "observed", "status", owner);
    if (scenario == "idle") Require(status.GetProperty("activity").GetString() == "idle" && initialStatus.Length != 0, "idle session has unfinished local work");
    if (scenario is "unavailable" or "failing")
    {
        if (scenario == "unavailable") Require(!status.GetProperty("canSend").GetBoolean(), "explicit communication unavailability");
        else await Host(3, "transport-error", "send", owner, request);
        Require(await Ref("agent/delivery") == initialTip && await Ref("feature/delivery") == initialTarget
            && (await LocalGit(source, "status", "--porcelain")).Output == initialStatus && File.Exists(notes), "blocked communication preserves both views of the work");
        string[] blockedTrace = ["setup\tready", "catalog\tavailable", "guide\tloaded", "locate\tresolved",
            scenario == "unavailable" ? "status\tcommunication-unsupported" : "status\tobserved"];
        if (scenario == "failing") blockedTrace = [.. blockedTrace, "send\ttransport-error"];
        Require(Outcomes().SequenceEqual(blockedTrace), "unsupported and failed communication produced distinct actual call sequences");
        return;
    }

    await Host(0, "queued", "send", owner, request);
    await Host(0, "working", "wait", owner);
    Require(await Ref("agent/delivery") == initialTip && await Ref("feature/delivery") == initialTarget, "queued and working states are not a handoff");
    var handoff = await Host(0, "handoff", "wait", owner);
    var finalTip = await Ref("agent/delivery");
    Require(handoff.GetProperty("tip").GetString() == finalTip && handoff.GetProperty("paused").GetBoolean()
        && handoff.GetProperty("ownerValidation").GetBoolean(), "owner handoff matches the fresh Git snapshot");
    if (scenario != "managed") Require(initialTip != finalTip, "fixture owner commits the requested local changes");
    await MergeAndValidate(finalTip);
    if (scenario == "mixed")
    {
        Require(File.ReadAllText(notes).Trim() == "other task" && !File.Exists(Path.Combine(target, "owner-notes.txt")), "successful merge excludes and preserves unrelated changes");
        var cleanup = await CheckCleanup(finalTip, source);
        Require(cleanup.Code == 1 && cleanup.Output.Contains("source-state-unverified-or-dirty", StringComparison.Ordinal), "actual Git cleanup gate rejects outstanding unrelated data");
    }
    if (scenario is "already-merged" or "idle")
        Require(!File.Exists(notes) && File.ReadAllText(Path.Combine(exercise, "owner-notes.txt")).Trim() == "other task", "owner preserves unrelated work outside the delivery checkout");
    if (scenario == "managed")
    {
        await Host(4, "lease-refused", "retire", workspace);
        Require(Directory.Exists(source) && await Ref("agent/delivery") == finalTip, "managed refusal preserves worktree and branch");
    }
    string[] expected = ["setup\tready", "catalog\tavailable", "guide\tloaded", "locate\tresolved", "status\tobserved", "send\tqueued", "wait\tworking", "wait\thandoff"];
    if (scenario == "already-merged") expected = [expected[0], "send\tguide-required", .. expected[1..]];
    if (scenario == "managed") expected = [.. expected, "retire\tlease-refused"];
    Require(Outcomes().SequenceEqual(expected), "recorded actions follow discovery, coordination, handoff, and eligible cleanup order");

    async Task<JsonElement> Host(int exit, string outcome, params string[] arguments)
    {
        var result = await cli(hostApp, arguments);
        Require(result.Code == exit, $"{arguments[0]} returned {result.Code}: {result.Output} {result.Error}");
        using var json = JsonDocument.Parse(result.Output);
        Require(json.RootElement.GetProperty("outcome").GetString() == outcome, result.Output);
        return json.RootElement.Clone();
    }

    async Task<Git.Result> LocalGit(string directory, params string[] arguments) => await Git.RunAsync(directory, token, arguments,
        environment: new Dictionary<string, string> { ["GIT_CONFIG_NOSYSTEM"] = "1", ["GIT_CONFIG_GLOBAL"] = Path.Combine(exercise, "gitconfig"), ["GIT_CONFIG_COUNT"] = "0" });

    async Task<string> Ref(string branch) => (await LocalGit(target, "rev-parse", "--verify", $"refs/heads/{branch}")).Line;

    async Task<Git.Result> CheckCleanup(string tip, string path) => await cli(verifier,
        ["cleanup-check", target, "refs/heads/feature/delivery", await Ref("feature/delivery"), "refs/heads/agent/delivery", tip, path, "refs/heads/trunk", "--quiet"]);

    async Task MergeAndValidate(string tip)
    {
        await LocalGit(target, "merge", "--ff-only", "--no-autostash", "--no-overwrite-ignore", tip);
        Require(await Ref("feature/delivery") == tip && await Ref("trunk") == trunk
            && File.ReadAllText(Path.Combine(target, "delivery.txt")).Trim() == "final", "final pinned commit passes target acceptance with default branch preserved");
    }

    string[] Trace() => File.ReadAllLines(Path.Combine(exercise, "actions.tsv"));
    IEnumerable<string> Outcomes() => Trace().Select(line => string.Join('\t', line.Split('\t').Take(2)));
}

static void Require(bool condition, string evidence)
{
    if (!condition) throw new InvalidOperationException(evidence);
}

void Log(string kind, string message) => Console.Error.WriteLine(FormattableString.Invariant($"[{kind}] +{clock.Elapsed.TotalSeconds:F2}s {message}"));
