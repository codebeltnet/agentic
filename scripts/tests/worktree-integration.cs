#!/usr/bin/env dotnet
#:property TargetFramework=net10.0
#:property RollForward=Major
#:property PublishAot=false
#:include ../../skills/git-worktree-merge/scripts/GitProcess.cs
#:include ../../tooling/src/Agentic.Tooling/Execution/ExecutableResolver.cs
#:include ../eval-runners/windows-owned-process.cs

using System.Diagnostics;
using System.Text.Json;

if (args is ["--linger", var marker])
{
    File.WriteAllText(marker, Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
    await Task.Delay(TimeSpan.FromMinutes(5));
    return 0;
}

if (args.Length != 1) throw new ArgumentException("Pass the built worktree-state.dll.");
var app = Path.GetFullPath(args[0]);
if (!File.Exists(app) || Path.GetExtension(app) != ".dll") throw new ArgumentException("The verifier assembly was not found.");
var watch = Stopwatch.StartNew();
using var stop = new CancellationTokenSource(TimeSpan.FromMinutes(2));
Console.CancelKeyPress += (_, eventArgs) => { eventArgs.Cancel = true; stop.Cancel(); };

(string Name, Func<Fixture, Task> Run)[] cases =
[
    ("native incremental delivery and cleanup", NativeDelivery),
    ("dependency, divergence and textual reconciliation", Divergence),
    ("semantic regression after clean merges", SemanticRegression),
    ("integrated dirt, operation state and private history", DirtyAndPrivateHistory),
    ("squash and partial reachability", NonAncestry),
    ("ambiguity, protected refs and cleanup refusal", AmbiguityAndCleanupFailure),
    ("lossless NUL-delimited paths, branch-only delivery and exit codes", MachineOutput),
    ("bounded child lifetime on timeout and cancellation", ExecutionBounds),
];
var results = new string?[cases.Length];
Log("START", $"Git worktree functional tests ({cases.Length} cases)");
using var heartbeat = new Timer(_ => Log("HEARTBEAT", "Git worktree functional tests are running"), null,
    TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10));

await Parallel.ForEachAsync(Enumerable.Range(0, cases.Length),
    new ParallelOptions { MaxDegreeOfParallelism = 3, CancellationToken = stop.Token }, async (index, token) =>
    {
        using var fixture = new Fixture(app, token);
        try
        {
            await fixture.Initialize();
            await cases[index].Run(fixture);
            results[index] = $"PASS {cases[index].Name}";
            Log("PROGRESS", results[index]!);
        }
        catch (Exception exception)
        {
            results[index] = $"FAIL {cases[index].Name}: {exception.Message} (fixture {fixture.Root})";
            fixture.Preserve = true;
            Log("PROGRESS", results[index]!);
        }
    });

var passed = results.Count(result => result?.StartsWith("PASS ", StringComparison.Ordinal) == true);
Log(passed == cases.Length ? "COMPLETE" : "FAILED", $"{passed}/{cases.Length} functional cases passed");
return passed == cases.Length ? 0 : 1;

void Log(string kind, string message) => Console.Error.WriteLine(FormattableString.Invariant($"[{kind}] +{watch.Elapsed.TotalSeconds:F2}s {message}"));

static async Task NativeDelivery(Fixture f)
{
    var unrelated = await f.Add("unrelated", "unrelated worktree", "trunk");
    var one = await f.Add("agent/one", "one");
    var two = await f.Add("agent/two", "two");
    var defaultTip = await f.Ref("trunk");
    var unrelatedTip = await f.Ref("unrelated");
    await f.Change(one, "one.txt", "one");
    await f.Change(two, "two.txt", "two");
    var before = await f.Inspect("agent/one", "agent/two");
    Check(Source(before, 0).GetProperty("state").GetProperty("clean").GetBoolean(), "first source is clean");
    Check(!InTarget(Source(before, 1)), "second source initially unintegrated");
    await f.Merge("agent/one", "--ff-only");
    await f.Merge("agent/two", "--no-ff");
    Check(File.ReadAllText(Path.Combine(f.Target, "one.txt")) == "one" && File.ReadAllText(Path.Combine(f.Target, "two.txt")) == "two", "both independent contributions are usable");
    foreach (var (branch, path) in new[] { ("agent/one", one), ("agent/two", two) })
    {
        var source = await f.Ref(branch);
        Check(InTarget(Source(await f.Inspect(branch))), "reinvocation sees the existing integration");
        await f.Gate(branch, path, source);
        await f.Git(f.Target, "worktree", "remove", "--", path);
        await f.Gate(branch, "-", source);
        await f.Git(f.Target, "branch", "-d", "--", branch);
        Check(Source(await f.Inspect(branch)).GetProperty("resolution").GetString() == "unresolved", "removed source is no longer resolvable");
    }
    Check(await f.Ref("trunk") == defaultTip && await f.Ref("unrelated") == unrelatedTip && Directory.Exists(unrelated), "default and unrelated resources preserved");
}

static async Task Divergence(Fixture f)
{
    var api = await f.Add("agent/api", "api");
    await f.Change(api, "contract.txt", "base\napi=v2\n");
    var consumer = await f.Add("agent/consumer", "consumer", "agent/api");
    await f.Change(consumer, "consumer.txt", "requires api=v2\n");
    var baseTip = await f.Ref("trunk");
    Check((await f.Git(f.Target, "merge-base", "--is-ancestor", await f.Ref("agent/api"), await f.Ref("agent/consumer"))).Code == 0, "consumer contains API prerequisite");
    for (var index = 0; index < 5; index++) await f.Change(f.Target, $"target-{index}.txt", $"change {index}");
    await f.Change(f.Target, "contract.txt", "base\nroute=local\n");
    var apiState = Source(await f.Inspect("agent/api")).GetProperty("comparison");
    Check(apiState.GetProperty("targetOnly").GetInt32() >= 5 && apiState.GetProperty("mergeBases")[0].GetString() == baseTip, "divergence is measured against the actual common base");
    var conflict = await f.TryGit(f.Target, "merge", "--no-ff", "--no-edit", "agent/api");
    Check(conflict.Code == 1, "competing contract edits produce a textual conflict");
    var state = (await f.Inspect("agent/api")).GetProperty("targetState");
    Check(Has(state.GetProperty("operations"), "MERGE_HEAD") && state.GetProperty("status")[0].GetString()!.StartsWith("u ", StringComparison.Ordinal), "unmerged status and operation are visible");
    var ancestor = await f.Git(f.Target, "show", ":1:contract.txt");
    Check(ancestor.Line == "base", "true three-way base is available for reconciliation");
    await f.Change(f.Target, "contract.txt", "base\nroute=local\napi=v2\n");
    await f.Merge("agent/consumer", "--no-ff");
    var contract = File.ReadAllText(Path.Combine(f.Target, "contract.txt"));
    Check(contract.Contains("route=local\n", StringComparison.Ordinal) && contract.Contains("api=v2\n", StringComparison.Ordinal), "both sides of the contract survive and the consumer can use v2");
    await f.Gate("agent/api", api, await f.Ref("agent/api"));
    await f.Gate("agent/consumer", consumer, await f.Ref("agent/consumer"));
}

static async Task SemanticRegression(Fixture f)
{
    var server = await f.Add("agent/server", "server");
    var client = await f.Add("agent/client", "client");
    await f.Change(server, "ports.txt", "8443");
    await f.Change(client, "client.txt", "443");
    Check(RequestAccepted(server) && RequestAccepted(client), "both isolated changes pass the connection check");
    await f.Merge("agent/server", "--ff-only");
    await f.Merge("agent/client", "--no-ff");
    Check(InTarget(Source(await f.Inspect("agent/client"))) && !RequestAccepted(f.Target), "clean merged history still fails combined connection behavior");
    await f.Gate("agent/client", client, await f.Ref("agent/client"), "validated-target-changed", validated: await f.Ref("trunk"));
    Check(Directory.Exists(server) && Directory.Exists(client), "failed acceptance retains both sources");

    static bool RequestAccepted(string path)
    {
        var served = File.ReadAllText(Path.Combine(path, "ports.txt")).Split(',').Select(int.Parse).ToHashSet();
        var endpoint = File.ReadAllText(Path.Combine(path, "client.txt"));
        var route = endpoint == "auto" ? served.Max() : int.Parse(endpoint);
        return served.Contains(route);
    }
}

static async Task DirtyAndPrivateHistory(Fixture f)
{
    var source = await f.Add("agent/dirty", "dirty");
    await f.Change(source, "proposal.txt", "published part");
    await f.Merge("agent/dirty", "--ff-only");
    var tip = await f.Ref("agent/dirty");
    File.WriteAllText(Path.Combine(source, "proposal.txt"), "index change");
    await f.Git(source, "add", "--", "proposal.txt");
    File.WriteAllText(Path.Combine(source, "proposal.txt"), "worktree change");
    File.WriteAllText(Path.Combine(source, "draft.txt"), "untracked");
    File.WriteAllText(Path.Combine(source, "ignored.local"), "ignored valuable data");
    var delivery = Source(await f.Inspect("agent/dirty"));
    var status = delivery.GetProperty("state").GetProperty("status");
    Check(InTarget(delivery) && !delivery.GetProperty("state").GetProperty("clean").GetBoolean(), "reachability does not imply clean or complete");
    Check(status[0].GetString()!.StartsWith("1 MM ", StringComparison.Ordinal) && Has(status, "? draft.txt"), "staged, unstaged and untracked states are reported");
    await f.Gate("agent/dirty", source, tip, "source-state-unverified-or-dirty");
    await f.Git(source, "restore", "--source=HEAD", "--staged", "--worktree", "proposal.txt");
    File.Delete(Path.Combine(source, "draft.txt"));
    await f.Gate("agent/dirty", source, tip, "source-state-unverified-or-dirty");
    File.Delete(Path.Combine(source, "ignored.local"));
    await f.Git(source, "update-index", "--assume-unchanged", "proposal.txt");
    Check(Source(await f.Inspect("agent/dirty")).GetProperty("state").GetProperty("hasHiddenIndexEntries").GetBoolean(), "hidden index flags are detected");
    await f.Gate("agent/dirty", source, tip, "source-state-unverified-or-dirty");
    await f.Git(source, "update-index", "--no-assume-unchanged", "proposal.txt");
    await f.Git(source, "switch", "--detach");
    await f.Change(source, "orphan.txt", "only in the worktree HEAD reflog");
    var orphan = (await f.Git(source, "rev-parse", "HEAD")).Line;
    await f.Git(source, "switch", "agent/dirty");
    await f.Gate("agent/dirty", source, tip, "unreferenced-worktree-history");
    await f.Git(f.Target, "update-ref", "--create-reflog", "refs/heads/branch-only", orphan);
    await f.Git(f.Target, "update-ref", "refs/heads/branch-only", tip, orphan);
    await f.Gate("branch-only", "-", tip, "unreferenced-source-branch-history");
    var privateHead = await f.Add("agent/private-head", "private-head");
    await f.Git(privateHead, "update-ref", "ORIG_HEAD", orphan);
    await f.Gate("agent/private-head", privateHead, tip, "unreferenced-worktree-history");
    await f.Git(source, "bisect", "start");
    Check(Has(Source(await f.Inspect("agent/dirty")).GetProperty("state").GetProperty("operations"), "BISECT_START"), "non-merge Git operation is distinguished");
    await f.Gate("agent/dirty", source, tip, "source-state-unverified-or-dirty");
}

static async Task NonAncestry(Fixture f)
{
    var source = await f.Add("agent/squash", "squash");
    await f.Change(source, "first.txt", "first");
    await f.Merge("agent/squash", "--ff-only");
    var integrated = await f.Ref("agent/squash");
    await f.Change(source, "second.txt", "second");
    var final = await f.Ref("agent/squash");
    await f.Gate("agent/squash", source, integrated, "integrated-source-changed-or-missing");
    var state = Source(await f.Inspect("agent/squash"));
    Check(!InTarget(state) && state.GetProperty("comparison").GetProperty("sourceOnly").GetInt32() == 1, "partial integration reported at the new tip");
    await f.Git(f.Target, "merge", "--squash", final);
    await f.Git(f.Target, "commit", "-m", "squash outstanding contribution");
    Check((await f.Git(f.Target, "diff", "--name-only", final, "HEAD")).Output.Length == 0, "squashed result has same tree");
    await f.Gate("agent/squash", source, final, "source-ancestry-unproven");
    Check((await f.TryGit(f.Target, "branch", "-d", "--", "agent/squash")).Code != 0 && Directory.Exists(source), "ordinary branch deletion cannot bypass safety");
}

static async Task AmbiguityAndCleanupFailure(Fixture f)
{
    var source = await f.Add("agent/work", "one/same");
    var other = await f.Add("agent/other", "two/same");
    var candidates = await f.Inspect("same", "agent/work", other);
    Check(Source(candidates).GetProperty("resolution").GetString() == "ambiguous", "same basename on different paths is ambiguous");
    var secondId = Source(candidates, 2).GetProperty("worktree").GetProperty("id").GetString();
    Check(secondId is not null && secondId != "same" && Source(await f.Inspect(secondId)).GetProperty("resolution").GetString() == "resolved", "Git-assigned worktree ID resolves independently");
    await f.Change(source, "delivered.txt", "delivered");
    await f.Merge("agent/work", "--ff-only");
    var tip = await f.Ref("agent/work");
    await f.Gate("trunk", "-", await f.Ref("trunk"), "protected-source");
    await f.Gate("delivery", f.Target, tip, "protected-worktree");
    await f.Gate("agent/work", source, tip);
    await f.Git(f.Target, "worktree", "lock", "--reason", "simulated external lock", "--", source);
    var removal = await f.TryGit(f.Target, "worktree", "remove", "--", source);
    Check(removal.Code != 0 && InTarget(Source(await f.Inspect("agent/work"))), "Git integration survives a removal failure");
    await f.Gate("agent/work", source, tip, "locked-or-prunable-worktree");
    Check(Directory.Exists(source) && Directory.Exists(other), "no forced or cascading removal");
}

static async Task MachineOutput(Fixture f)
{
    var name = OperatingSystem.IsWindows() ? "contribution space æ" : "contribution\nspace æ";
    var path = await f.Add("agent/path", name);
    var source = Source(await f.Inspect(path));
    Check(source.GetProperty("worktree").GetProperty("path").GetString() == path, "path survives NUL parsing and JSON encoding");
    await f.Change(path, "unicode æ.txt", "finished");
    await f.Git(f.Target, "worktree", "remove", "--", path);
    var branchOnly = Source(await f.Inspect("refs/heads/agent/path"));
    Check(branchOnly.GetProperty("state").ValueKind == JsonValueKind.Null && !InTarget(branchOnly), "branch-only delivery is distinct from an inaccessible registered worktree");
    var detached = Path.Combine(f.Root, "detached");
    await f.Git(f.Target, "worktree", "add", "--detach", "--", detached, await f.Ref("agent/path"));
    var detachedSource = Source(await f.Inspect(detached + Path.DirectorySeparatorChar));
    Check(detachedSource.GetProperty("branch").ValueKind == JsonValueKind.Null && detachedSource.GetProperty("state").GetProperty("clean").GetBoolean(), "explicit detached paths resolve without inventing a source branch");
    var progressPath = Path.Combine(f.Root, "inspect-progress.json");
    var command = await f.Tool("inspect", f.Target, "--no-heartbeat", "--progress-file", progressPath);
    using var document = JsonDocument.Parse(command.Output);
    Check(command.Error.Contains("[START]", StringComparison.Ordinal) && command.Error.Contains("[COMPLETE]", StringComparison.Ordinal), "progress is append-only on stderr and stdout is JSON");
    Check(command.Error.Contains($"progressFile={progressPath}", StringComparison.Ordinal), "start line advertises the progress file path");
    using (var progress = JsonDocument.Parse(File.ReadAllText(progressPath)))
    {
        var root = progress.RootElement;
        Check(root.GetProperty("schema").GetString() == "codebeltnet/agentic/progress/1", "progress file uses repository progress schema");
        Check(root.GetProperty("operation").GetString() == "worktree-state:inspect", "progress file records operation name");
        Check(!string.IsNullOrWhiteSpace(root.GetProperty("operationId").GetString()), "progress file records operation id");
        Check(root.GetProperty("pid").GetInt32() > 0, "progress file records process id");
        Check(root.GetProperty("state").GetString() == "succeeded", "progress file records terminal succeeded state");
        Check(!root.TryGetProperty("staleAfterUtc", out _), "terminal snapshot clears staleAfterUtc");
        Check(root.GetProperty("outcome").GetProperty("exitCode").GetInt32() == 0, "terminal snapshot records outcome exit code");
    }
    var failProgressPath = Path.Combine(f.Root, "fail-progress.json");
    var invalid = await f.Tool("cleanup-check", f.Target, "--quiet", "--progress-file", failProgressPath);
    using var error = JsonDocument.Parse(invalid.Output);
    Check(invalid.Code == 2 && error.RootElement.TryGetProperty("error", out _) && invalid.Error.Contains("[FAILED]", StringComparison.Ordinal), "verification errors have a distinct exit and JSON outcome");
    using (var failProgress = JsonDocument.Parse(File.ReadAllText(failProgressPath)))
    {
        var root = failProgress.RootElement;
        Check(root.GetProperty("state").GetString() == "failed" && root.GetProperty("outcome").GetProperty("exitCode").GetInt32() == 2, "failed verification writes terminal failed snapshot");
    }
    var foreignFile = Path.Combine(f.Root, "do-not-overwrite.txt");
    File.WriteAllText(foreignFile, "keep-me");
    var conflict = await f.Tool("inspect", f.Target, "--quiet", "--progress-file", foreignFile);
    Check(conflict.Code == 2 && File.ReadAllText(foreignFile) == "keep-me", "progress file refuses to overwrite an existing non-progress file");
    var defaultRun = await f.Tool("inspect", f.Target, "--no-heartbeat");
    var marker = "progressFile=";
    var markerIndex = defaultRun.Error.IndexOf(marker, StringComparison.Ordinal);
    Check(markerIndex >= 0, "default run advertises generated temp progress file");
    var defaultProgressPath = defaultRun.Error[(markerIndex + marker.Length)..].Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)[0].Trim();
    Check(File.Exists(defaultProgressPath), "default temp progress file exists");
    File.Delete(defaultProgressPath);
}

static async Task ExecutionBounds(Fixture f)
{
    await VerifyStop(deadline: true);
    await VerifyStop(deadline: false);

    async Task VerifyStop(bool deadline)
    {
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var marker = Path.Combine(f.Root, deadline ? "deadline.pid" : "cancel.pid");
        var executable = OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";
        var info = Git.CreateStartInfo(executable, f.Root, [typeof(Fixture).Assembly.Location, "--linger", marker]);
        var child = Git.RunProcessAsync(info, cancellation.Token);
        while (!File.Exists(marker) || new FileInfo(marker).Length == 0)
        {
            if (child.IsCompleted) throw new InvalidOperationException("Child exited before reporting its PID.");
            await Task.Delay(20, cancellation.Token);
        }
        var pid = int.Parse(File.ReadAllText(marker), System.Globalization.CultureInfo.InvariantCulture);
        using var process = Process.GetProcessById(pid);
        if (deadline) cancellation.CancelAfter(TimeSpan.FromMilliseconds(50));
        else cancellation.Cancel();
        try
        {
            await child;
            throw new InvalidOperationException("Timed-out or cancelled process returned a successful result.");
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
    }
}

static JsonElement Source(JsonElement inspection, int index = 0) => inspection.GetProperty("sources")[index];
static bool InTarget(JsonElement source) => source.GetProperty("comparison").GetProperty("sourceInTarget").GetBoolean();
static bool Has(JsonElement array, string value) => array.EnumerateArray().Any(element => element.GetString() == value);
static void Check(bool success, string reason) { if (!success) throw new InvalidOperationException(reason); }

internal sealed class Fixture(string app, CancellationToken token) : IDisposable
{
    public string Root { get; } = Directory.CreateTempSubdirectory("agentic-worktree-").FullName;
    public string Target => Path.Combine(Root, "delivery");
    public bool Preserve { get; set; }
    private Dictionary<string, string> Environment => new()
    {
        ["GIT_CONFIG_NOSYSTEM"] = "1", ["GIT_CONFIG_GLOBAL"] = Path.Combine(Root, "gitconfig"), ["GIT_CONFIG_COUNT"] = "0",
        ["GIT_AUTHOR_NAME"] = "Test Author", ["GIT_COMMITTER_NAME"] = "Test Author",
        ["GIT_AUTHOR_EMAIL"] = "test@example.invalid", ["GIT_COMMITTER_EMAIL"] = "test@example.invalid"
    };

    public async Task Initialize()
    {
        Directory.CreateDirectory(Target);
        await Git(Target, "init", "--initial-branch=trunk", "--template=");
        File.WriteAllText(Path.Combine(Target, "ports.txt"), "443,8443");
        File.WriteAllText(Path.Combine(Target, "client.txt"), "auto");
        File.WriteAllText(Path.Combine(Target, ".gitignore"), "*.local\n");
        await Change(Target, "contract.txt", "base\n");
        await Git(Target, "switch", "-c", "delivery");
        await Git(Target, "update-ref", "refs/remotes/local/trunk", await Ref("trunk"));
        await Git(Target, "symbolic-ref", "refs/remotes/local/HEAD", "refs/remotes/local/trunk");
    }

    public async Task<string> Add(string branch, string name, string start = "delivery")
    {
        var path = Path.Combine(Root, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await Git(Target, "worktree", "add", "-b", branch, "--", path, start);
        return path;
    }

    public async Task Change(string path, string name, string value)
    {
        File.WriteAllText(Path.Combine(path, name), value);
        await Git(path, "add", "--all");
        await Git(path, "commit", "-m", $"change {name}");
    }

    public async Task Merge(string branch, string mode) =>
        await Git(Target, "merge", mode, "--no-edit", "--no-autostash", "--no-overwrite-ignore", await Ref(branch));

    public async Task<string> Ref(string branch) => (await Git(Target, "rev-parse", "--verify", $"refs/heads/{branch}")).Line;

    public Task<Git.Result> TryGit(string path, params string[] arguments) => global::Git.RunAsync(path, token, arguments, probe: true, environment: Environment);

    public async Task<Git.Result> Git(string path, params string[] arguments)
    {
        var result = await TryGit(path, arguments);
        return result.Code == 0 ? result : throw new InvalidOperationException($"git {arguments[0]} exited {result.Code}: {result.Error}");
    }

    public async Task<Git.Result> Tool(params string[] arguments)
    {
        var info = global::Git.CreateStartInfo(OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet", Target, [app, .. arguments]);
        foreach (var (key, value) in Environment) info.Environment[key] = value;
        return await global::Git.RunProcessAsync(info, token);
    }

    public async Task<JsonElement> Inspect(params string[] selectors) => await VerifyTool(0, ["inspect", Target, .. selectors]);

    public async Task Gate(string branch, string path, string tip, string? blocker = null, string? validated = null)
    {
        var result = await VerifyTool(blocker is null ? 0 : 1, "cleanup-check", Target, "refs/heads/delivery", validated ?? await Ref("delivery"),
            $"refs/heads/{branch}", tip, path, "refs/heads/trunk");
        if (result.GetProperty("gitEligible").GetBoolean() != (blocker is null)
            || blocker is not null && !result.GetProperty("blockers").EnumerateArray().Any(entry => entry.GetString() == blocker))
        {
            throw new InvalidOperationException($"Expected {blocker ?? "eligible"} for {branch}: {result}");
        }
    }

    private async Task<JsonElement> VerifyTool(int code, params string[] arguments)
    {
        var result = await Tool([.. arguments, "--quiet"]);
        if (result.Code != code) throw new InvalidOperationException($"{arguments[0]}: expected exit {code}, got {result.Code}. {result.Output} {result.Error}");
        using var document = JsonDocument.Parse(result.Output);
        return document.RootElement.Clone();
    }

    public void Dispose()
    {
        if (Preserve) return;
        if (OperatingSystem.IsWindows())
        {
            // Git protects loose objects with the Windows ReadOnly attribute.
            var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
            foreach (var file in new DirectoryInfo(Root).EnumerateFiles("*", options)) file.IsReadOnly = false;
        }
        Directory.Delete(Root, recursive: true);
    }
}
