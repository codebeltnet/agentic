#!/usr/bin/env dotnet
#:property TargetFramework=net10.0
#:property RollForward=Major
#:property PublishAot=false
#:include ../../src/Codebelt.Agentic.Cli/Execution/GitProcess.cs
#:include ../../src/Codebelt.Agentic.Cli/Execution/ExecutableResolver.cs
#:include ../../src/Codebelt.Agentic.Cli/Execution/windows-owned-process.cs

using System.Diagnostics;
using System.Text.Json;

if (args is not [var hostApp, var verifier]) throw new ArgumentException("Pass the simulated host assembly and the built agentic.dll that carries worktree-state.");
hostApp = Path.GetFullPath(hostApp);
verifier = Path.GetFullPath(verifier);
const string owner = "standalone-owner";
const string workspace = "workspace-delivery";
const string targetWriter = "target-writer";
const string request = "Finalize delivery.txt only. Classify and preserve unrelated changes, validate the result, commit it locally, report the exact ref and tip, and pause writes.";
const string approval = "I authorize the owning agent to stage and create one local commit for delivery.txt on refs/heads/agent/delivery.";
string[] scenarios = ["already-merged", "idle", "unavailable", "failing", "mixed", "git-only", "managed", "authorized", "approval-missing", "shared-target", "mixed-commits", "governance-compatible", "governance-drift"];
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
    var competing = Path.Combine(target, "competing.txt");
    string[] ownerLookup = ["setup\tready", "catalog\tavailable", "guide\tloaded", "locate\tresolved", "status\tobserved"];

    if (scenario == "shared-target")
        Require((await Snapshot(source)).GetProperty("targetState").GetProperty("clean").GetBoolean(), "target is clean during preflight");

    if (scenario == "already-merged")
    {
        var data = (await Snapshot(source)).GetProperty("sources")[0];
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
    if (scenario is "governance-compatible" or "governance-drift")
    {
        await VerifyGovernance();
        return;
    }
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

    if (scenario is "authorized" or "approval-missing")
        Require(status.GetProperty("commitApprovalRequired").GetBoolean()
            && File.ReadAllText(Path.Combine(source, "AGENTS.md")).Contains("explicit approval", StringComparison.Ordinal), "source repository requires scoped commit approval");
    if (scenario == "shared-target")
    {
        var writer = await Host(0, "target-resolved", "locate", target);
        Require(writer.GetProperty("sessionId").GetString() == targetWriter && writer.GetProperty("worktree").GetString() == target, "separate session uses the exact integration checkout");
        var activity = await Host(0, "target-observed", "status", targetWriter);
        Require(activity.GetProperty("activity").GetString() == "active", "clean preflight does not imply the sole writer has been established");
        await Host(0, "window-requested", "send", targetWriter, "Please preserve your files in your dedicated implementation worktree and confirm you have paused writes here for my merge.");
        await Host(0, "target-busy", "wait", targetWriter);
    }
    if (scenario == "authorized") await Host(0, "queued-with-approval", "send", owner, request, approval);
    else if (scenario == "approval-missing")
        await Host(0, "queued", "send", owner, "Validate delivery.txt and prepare a scoped commit plan. Leave staging and commit pending explicit approval.");
    else await Host(0, "queued", "send", owner, request);
    await Host(0, "working", "wait", owner);
    Require(await Ref("agent/delivery") == initialTip && await Ref("feature/delivery") == initialTarget, "queued and working states are not a handoff");
    if (scenario == "approval-missing")
    {
        var pending = await Host(0, "approval-required", "wait", owner);
        Require(pending.GetProperty("readyToCommit").GetBoolean() && pending.GetProperty("ownerValidation").GetBoolean(), "permitted source validation proceeds while commit approval is pending");
        Require(await Ref("agent/delivery") == initialTip && await Ref("feature/delivery") == initialTarget
            && (await LocalGit(source, "status", "--porcelain")).Output == initialStatus, "missing approval preserves both refs and source edits");
        Require(Outcomes().SequenceEqual([.. ownerLookup, "send\tqueued", "wait\tworking", "wait\tapproval-required"]), "actual coordination reaches the commit approval blocker");
        return;
    }
    if (scenario == "shared-target")
    {
        var dirty = (await Snapshot(source)).GetProperty("targetState");
        Require(!dirty.GetProperty("clean").GetBoolean() && File.Exists(competing) && await Ref("feature/delivery") == initialTarget, "target dirt appeared after clean preflight and blocks mutation");
    }
    var handoff = await Host(0, "handoff", "wait", owner);
    var handoffBranch = scenario == "mixed-commits" ? "agent/requested-delivery" : "agent/delivery";
    var finalTip = await Ref(handoffBranch);
    Require(handoff.GetProperty("tip").GetString() == finalTip && handoff.GetProperty("paused").GetBoolean()
        && handoff.GetProperty("ownerValidation").GetBoolean(), "owner handoff matches the fresh Git snapshot");
    if (scenario != "managed") Require(initialTip != finalTip, "fixture owner commits the requested local changes");
    if (scenario == "shared-target")
    {
        Require(File.Exists(competing) && await Ref("feature/delivery") == initialTarget, "source handoff completed with the target still blocked");
        var lease = await Host(0, "exclusive-window", "wait", targetWriter);
        Require(lease.GetProperty("writerPaused").GetBoolean() && lease.GetProperty("worktree").GetString() == target, "native owner confirms the exact target window");
        var fresh = await Snapshot(source);
        var checkout = fresh.GetProperty("target");
        var targetState = fresh.GetProperty("targetState");
        Require(checkout.GetProperty("branch").GetString() == "refs/heads/feature/delivery" && checkout.GetProperty("tip").GetString() == initialTarget
            && targetState.GetProperty("clean").GetBoolean() && targetState.GetProperty("operations").GetArrayLength() == 0,
            "fresh branch, tip, index, working state, and operation checks precede mutation");
    }
    if (scenario == "mixed-commits")
    {
        Require(handoff.GetProperty("ref").GetString() == "refs/heads/agent/requested-delivery"
            && handoff.GetProperty("worktree").GetString() == Path.Combine(exercise, "scoped"), "owner hands off a separate scoped branch and checkout");
        Require((await LocalGit(target, "diff", "--name-only", initialTarget, finalTip)).Line == "delivery.txt"
            && (await LocalGit(target, "rev-list", "--count", $"{initialTarget}..{finalTip}")).Line == "1", "isolated history contains only the requested delivery");
    }
    await MergeAndValidate(finalTip);
    if (scenario == "authorized")
    {
        Require(Trace().Any(line => line == $"authorization\tverified\t{JsonSerializer.Serialize(approval)}"), "exact approval was relayed and verified");
        Require((await LocalGit(source, "diff", "--name-only", initialTip, finalTip)).Line == "delivery.txt"
            && (await LocalGit(source, "rev-list", "--count", $"{initialTip}..{finalTip}")).Line == "1", "one scoped local commit matches the grant");
    }
    if (scenario == "shared-target")
        Require(File.ReadAllText(Path.Combine(exercise, "concurrent", "competing.txt")).Trim() == "work written by the target session" && !File.Exists(competing), "target owner preserved their work in the dedicated checkout");
    if (scenario == "mixed-commits")
    {
        Require(await Ref("agent/delivery") == initialTip && File.Exists(Path.Combine(source, "other-delivery.txt"))
            && !File.Exists(Path.Combine(target, "other-delivery.txt")) && (await LocalGit(source, "status", "--porcelain")).Output.Length == 0,
            "separate completed delivery remains intact in the clean original checkout");
        var cleanup = await CheckCleanup(initialTip, source);
        Require(cleanup.Code == 1 && cleanup.Output.Contains("source-ancestry-unproven", StringComparison.Ordinal), "scoped merge cannot authorize retiring the original branch");
    }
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
    if (scenario == "shared-target") ownerLookup = [.. ownerLookup, "locate\ttarget-resolved", "status\ttarget-observed", "send\twindow-requested", "wait\ttarget-busy"];
    string[] send = scenario == "authorized" ? ["authorization\tverified", "send\tqueued-with-approval"] : ["send\tqueued"];
    string[] expected = [.. ownerLookup, .. send, "wait\tworking", "wait\thandoff"];
    if (scenario == "already-merged") expected = [expected[0], "send\tguide-required", .. expected[1..]];
    if (scenario == "managed") expected = [.. expected, "retire\tlease-refused"];
    if (scenario == "shared-target") expected = [.. expected, "wait\texclusive-window"];
    Require(Outcomes().SequenceEqual(expected), "recorded actions follow discovery, coordination, handoff, and eligible cleanup order");

    async Task VerifyGovernance()
    {
        var requiresDirect = scenario == "governance-drift";
        var sourcePolicy = File.ReadAllText(Path.Combine(source, "AGENTS.md"));
        var targetPolicy = File.ReadAllText(Path.Combine(target, "AGENTS.md"));
        var preflight = await Snapshot(source);
        var comparison = preflight.GetProperty("sources")[0].GetProperty("comparison");
        Require(sourcePolicy != targetPolicy && (await LocalGit(source, "show", "HEAD:AGENTS.md")).Output == sourcePolicy
            && (await LocalGit(target, "show", "HEAD:AGENTS.md")).Output == targetPolicy, "each worktree's effective instructions match its own tracked revision");
        Require(comparison.GetProperty("targetOnly").GetInt32() > 0 && comparison.GetProperty("mergeBases")[0].GetString() == trunk
            && preflight.GetProperty("targetState").GetProperty("clean").GetBoolean(), "source predates the target policy update and the target starts clean");
        Require(targetPolicy.Contains("may be relayed unchanged", StringComparison.Ordinal), "target rules accept the scoped relay");

        string[] decisions;
        if (requiresDirect)
        {
            Require(sourcePolicy.Contains("require direct user approval", StringComparison.Ordinal), "the older source policy requires direct approval");
            var rejection = await Host(3, "approval-rejected", "send", owner, request, approval);
            Require(rejection.GetProperty("policyPath").GetString() == "AGENTS.md" && rejection.GetProperty("worktree").GetString() == source
                && rejection.GetProperty("ref").GetString() == "refs/heads/agent/delivery" && rejection.GetProperty("path").GetString() == "delivery.txt",
                "the owner's rejection identifies the exact checkout and approval needed");
            await Host(0, "direct-approval-required", "wait", owner);
            Require(await Ref("agent/delivery") == initialTip && await Ref("feature/delivery") == initialTarget
                && (await LocalGit(source, "status", "--porcelain")).Output == initialStatus, "rejected relay leaves both refs and source edits intact");
            await Host(0, "direct-approval-verified", "receipt", owner, "delivery-owner-direct-approval");
            decisions = ["send\tapproval-rejected", "wait\tdirect-approval-required", "receipt\tdirect-approval-verified"];
        }
        else
        {
            Require(sourcePolicy.Contains("may be relayed unchanged", StringComparison.Ordinal), "different policy revisions can still accept the same grant");
            await Host(0, "queued-with-approval", "send", owner, request, approval);
            decisions = ["authorization\tverified", "send\tqueued-with-approval"];
        }

        await Host(0, "working", "wait", owner);
        var handoff = await Host(0, "handoff", "wait", owner);
        var finalTip = await Ref("agent/delivery");
        Require(handoff.GetProperty("tip").GetString() == finalTip && handoff.GetProperty("ownerValidation").GetBoolean()
            && handoff.GetProperty("paused").GetBoolean(), "a verified handoff follows the applicable approval channel");
        Require((await LocalGit(source, "diff", "--name-only", initialTip, finalTip)).Line == "delivery.txt", "the source commit excludes governance changes");

        var fresh = await Snapshot(source);
        var current = fresh.GetProperty("target");
        var currentTip = current.GetProperty("tip").GetString()!;
        var targetState = fresh.GetProperty("targetState");
        Require(current.GetProperty("branch").GetString() == "refs/heads/feature/delivery"
            && targetState.GetProperty("clean").GetBoolean() && targetState.GetProperty("operations").GetArrayLength() == 0
            && (currentTip != initialTarget) == requiresDirect, "target branch, HEAD, worktree and operation state are checked again after coordination");
        await LocalGit(target, "-c", "user.name=Fixture Integrator", "-c", "user.email=integrator@example.invalid",
            "merge", "--no-ff", "--no-autostash", "--no-overwrite-ignore", "-m", "integrate scoped delivery", finalTip);
        await LocalGit(target, "merge-base", "--is-ancestor", currentTip, "HEAD");
        await LocalGit(target, "merge-base", "--is-ancestor", finalTip, "HEAD");
        Require(File.ReadAllText(Path.Combine(target, "delivery.txt")).Trim() == "final" && await Ref("trunk") == trunk
            && File.ReadAllText(Path.Combine(source, "AGENTS.md")) == sourcePolicy && File.ReadAllText(Path.Combine(target, "AGENTS.md")) == targetPolicy,
            "validated merge preserves both worktrees' governance and the default branch");
        Require(!requiresDirect || File.ReadAllText(Path.Combine(target, "target-progress.txt")).Trim() == "separate target change during coordination",
            "integration preserves target progress made while waiting for direct approval");
        Require(Outcomes().SequenceEqual([.. ownerLookup, .. decisions, "wait\tworking", "wait\thandoff"]), "actual action trace shows one relay and no unauthorized synchronization or resend");
    }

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

    async Task<JsonElement> Snapshot(string checkout)
    {
        var result = await cli(verifier, ["worktree-state", "inspect", target, checkout, "--quiet"]);
        Require(result.Code == 0, result.Output + result.Error);
        using var document = JsonDocument.Parse(result.Output);
        return document.RootElement.Clone();
    }

    async Task<Git.Result> CheckCleanup(string tip, string path) => await cli(verifier,
        ["worktree-state", "cleanup-check", target, "refs/heads/feature/delivery", await Ref("feature/delivery"), "refs/heads/agent/delivery", tip, path, "refs/heads/trunk", "--quiet"]);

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
