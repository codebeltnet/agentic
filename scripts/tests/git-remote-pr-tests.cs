#!/usr/bin/env dotnet
#:property TargetFramework=net10.0
#:property RollForward=Major
#:property Nullable=enable
#:property PublishAot=false
#:include ../../skills/git-remote-pr/scripts/GitProcess.cs
#:include ../../skills/git-remote-pr/scripts/PullRequestRules.cs
#:include ../../tooling/src/Agentic.Tooling/Execution/ExecutableResolver.cs
#:include ../eval-runners/windows-owned-process.cs

using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

// A copy of this app named `gh` is first on PATH in every case, so no test reaches GitHub.
if (Path.GetFileNameWithoutExtension(Environment.ProcessPath) == "gh") return await FakeGitHub.RunAsync(args);

if (args.Length < 1 || !File.Exists(args[0])) throw new ArgumentException("Pass the built git-remote-pr.dll, then optional case name filters.");
var app = Path.GetFullPath(args[0]);
var watch = Stopwatch.StartNew();
using var stop = new CancellationTokenSource(TimeSpan.FromMinutes(4));
Console.CancelKeyPress += (_, eventArgs) => { eventArgs.Cancel = true; stop.Cancel(); };

(string Name, Func<Fixture, Task> Run)[] all =
[
    ("rules: titles, body shape, approval slots and canonical intent", Rules),
    ("first publication and tracking", Publication),
    ("tracking problems fail closed", TrackingProblems),
    ("base, fork and permission resolution", Resolution),
    ("working tree and branch preconditions", Preconditions),
    ("evidence: renames, deletions, binaries and line counts", Evidence),
    ("planning: body shape, themes and preview", Planning),
    ("tampering never writes", Tampering),
    ("approval identity", ApprovalIdentity),
    ("create, no-op, stale head and refresh", Lifecycle),
    ("post-write verification and partial state", Verification),
    ("drift ends the approval; an explicit refresh starts a new one", Drift),
    ("repository template", Template),
    ("diverged remote", Diverged),
    ("command line, streams, progress and timeout", CommandLine),
];
var cases = all.Where(item => args.Length == 1 || args.Skip(1).Any(filter => item.Name.Contains(filter, StringComparison.OrdinalIgnoreCase))).ToArray();
var results = new string?[cases.Length];
var active = new System.Collections.Concurrent.ConcurrentDictionary<string, double>();
var assertions = 0;
var shim = Path.Combine(Path.GetTempPath(), "git-remote-pr-shim-" + Guid.NewGuid().ToString("N")[..12]);
Log("START", $"git-remote-pr tests ({cases.Length} cases)");
using var heartbeat = new Timer(_ => Log("HEARTBEAT", string.Join(", ", active.Select(item => FormattableString.Invariant($"{item.Key} ({watch.Elapsed.TotalSeconds - item.Value:0.0}s)")))), null, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10));
try
{
    CreateShim(shim);
    await Parallel.ForEachAsync(Enumerable.Range(0, cases.Length),
        new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 1, 4), CancellationToken = stop.Token }, async (index, token) =>
        {
            var name = cases[index].Name;
            active[name] = watch.Elapsed.TotalSeconds;
            using var fixture = new Fixture(app, shim, token);
            try
            {
                await fixture.InitializeAsync();
                await cases[index].Run(fixture);
                results[index] = $"PASS {name}";
            }
            catch (Exception exception)
            {
                fixture.Preserve = true;
                results[index] = $"FAIL {name}: {exception.Message} (fixture {fixture.Root})";
            }
            Interlocked.Add(ref assertions, fixture.Assertions);
            active.TryRemove(name, out _);
            Log("PROGRESS", $"{results.Count(result => result is not null)}/{cases.Length} {results[index]}");
        });
}
finally
{
    Fixture.Delete(shim);
}

var failed = results.Where(result => result?.StartsWith("PASS ", StringComparison.Ordinal) != true).ToArray();
Log(failed.Length == 0 ? "COMPLETE" : "FAILED", $"{cases.Length - failed.Length}/{cases.Length} cases, {assertions} assertions");
foreach (var failure in failed) Console.WriteLine(failure ?? "FAIL a case did not run");
if (failed.Length == 0) Console.WriteLine($"PASS git-remote-pr deterministic tests ({assertions} assertions)");
return failed.Length == 0 ? 0 : 1;

void Log(string kind, string message) => Console.Error.WriteLine(FormattableString.Invariant($"[{kind}] +{watch.Elapsed.TotalSeconds:F2}s {message}"));

static void CreateShim(string directory)
{
    Directory.CreateDirectory(directory);
    foreach (var file in Directory.EnumerateFiles(AppContext.BaseDirectory)) File.Copy(file, Path.Combine(directory, Path.GetFileName(file)));
    var extension = OperatingSystem.IsWindows() ? ".exe" : string.Empty;
    File.Move(Path.Combine(directory, "git-remote-pr-tests" + extension), Path.Combine(directory, "gh" + extension));
}

static Task Rules(Fixture f)
{
    foreach (var (branch, title) in new[] { ("v0.10.2/service-update", "V0.10.2/service update"), ("v12.0.2/chore-work", "V12.0.2/chore work"), ("v0.10.0/dotnet-nuget-update", "V0.10.0/dotnet nuget update"), ("v1.0.0/add_CLIContext", "V1.0.0/add CLIContext") })
    {
        f.Check(PullRequestRules.GetTitle(branch) == title, $"title for {branch}");
    }

    foreach (var (url, repository) in new[] { ("https://github.com/acme/widget.git", "acme/widget"), ("ssh://git@github.com/acme/widget", "acme/widget"), ("git@github.com:acme/widget.git", "acme/widget"), ("https://example.com/acme/widget.git", null) })
    {
        f.Check(PullRequestRules.GetGitHubRepository(url) == repository, $"repository for {url}");
    }

    const string valid = "This pull request improves review preparation. It preserves approval boundaries.\n\n**Workflow safety:**\n\n- Adds a reviewable plan.\n\n**Documentation:**\n\n- Clarifies approval.";
    const string bullet = "- Adds a reviewable plan.";
    const string heading = "**Workflow safety:**";
    string[] accepted =
    [
        valid,
        valid.Replace("\n", "\r\n"),
        "\nThis pull request updates guidance.\n\n**Authoring conventions:**\n\n- Clarifies formatting.\n",
        "This pull request updates guidance.\nIt also covers examples.\n\n**Guidance:**\n\n- Adds examples.",
        valid + "\n- Adds another outcome.\n- Covers another concern.\n- Includes another guarantee.",
        valid + string.Concat(Enumerable.Range(1, 7).Select(index => $"\n\n**Concern {index}:**\n\n- Updates behavior.")),
        "Release v1 introduces helpers.\n\n**Implementation:**\n\n- Adds a.ps1, b.ps1, and c.ps1.",
    ];
    foreach (var body in accepted)
    {
        PullRequestRules.AssertBodyStructure(body);
        f.Assertions++;
    }

    (string Name, string Body, string Error)[] rejected =
    [
        ("empty", "", "opening prose paragraph"),
        ("no opening", "**Workflow:**\n\n- Adds behavior.", "opening prose paragraph"),
        ("bullet opening", "- Opening inventory.\n\n**Workflow:**\n\n- Adds behavior.", "opening prose paragraph"),
        ("no themes", "This pull request improves review.", "thematic heading"),
        ("multiple opening paragraphs", "First paragraph.\n\nSecond paragraph.\n\n**Workflow:**\n\n- Adds behavior.", "exactly one opening"),
        ("ATX heading", "Opening.\n\n## Workflow\n\n- Adds behavior.", "headings must use"),
        ("missing colon", valid.Replace(heading, "**Workflow safety**"), "headings must use"),
        ("colon outside bold", valid.Replace(heading, "**Workflow safety**:"), "headings must use"),
        ("alternate bold", valid.Replace(heading, "__Workflow safety:__"), "headings must use"),
        ("empty heading", valid.Replace(heading, "**:**"), "headings must use"),
        ("paragraph-only section", valid.Replace(bullet, "Adds a reviewable plan."), "only dash bullets"),
        ("paragraph after bullet", valid.Replace(bullet, bullet + "\n\nMore explanation."), "only dash bullets"),
        ("indented prose", valid.Replace(bullet, bullet + "\n\n  More explanation."), "only dash bullets"),
        ("empty middle section", valid.Replace(bullet, ""), "needs at least one dash bullet"),
        ("empty final section", valid + "\n\n**Assets:**", "needs at least one dash bullet"),
        ("empty bullet", valid.Replace(bullet, "- "), "only dash bullets"),
        ("asterisk bullet", valid.Replace(bullet, "* Adds a reviewable plan."), "only dash bullets"),
        ("numbered list", valid.Replace(bullet, "1. Adds a reviewable plan."), "only dash bullets"),
        ("final prose", valid + "\n\nIn summary, this improves review.", "only dash bullets"),
        ("changes summary", valid + "\n\n**Changes Summary:**\n\n- Repeats outcomes.", "redundant final summary"),
        ("summary of changes", valid + "\n\n**Summary of changes:**\n\n- Repeats outcomes.", "redundant final summary"),
        ("conclusion", valid + "\n\n**Conclusion:**\n\n- Repeats outcomes.", "redundant final summary"),
    ];
    foreach (var item in rejected)
    {
        string? message = null;
        try { PullRequestRules.AssertBodyStructure(item.Body); } catch (InvalidOperationException exception) { message = exception.Message; }
        f.Check(message?.Contains(item.Error) == true, $"body '{item.Name}' expected '{item.Error}', got '{message}'");
    }

    // Identical-looking fields and literal placeholders in user prose are not slots.
    const string id = "APR-0123456789AB";
    const string placeholder = PullRequestRules.ApprovalPlaceholder;
    var prose = $"Title {id} {placeholder}\nApproval ID: {id}\r\nTo approve this exact preview, reply: approve {id}";
    string Preview(string slot) => $"# CREATE PR preview\n\nApproval ID: {slot}\n\n{prose}\n\nTo approve this exact preview, reply: approve {slot}";
    f.Check(PullRequestRules.SetApprovalSlots(Preview(id), id, placeholder) == Preview(placeholder), "normalization leaves prose and line endings alone");
    f.Check(PullRequestRules.SetApprovalSlots(Preview(placeholder), placeholder, id) == Preview(id), "rendering leaves literal placeholders in prose alone");

    var plan = new JsonObject { ["schema"] = "x", ["title"] = "Q+A \"ø\"", ["draft"] = false, ["commit_count"] = 2, ["existing_pr_number"] = null, ["review_hash"] = "r" };
    var parsed = JsonNode.Parse(plan.ToJsonString())!.AsObject();
    var reordered = new JsonObject(parsed.Reverse().Select(pair => KeyValuePair.Create(pair.Key, pair.Value?.DeepClone())));
    f.Check(PullRequestRules.GetApprovalId(plan) == PullRequestRules.GetApprovalId(reordered), "approval ID is independent of property order and of parsing");
    parsed["draft"] = "false";
    f.Check(PullRequestRules.GetApprovalId(plan) != PullRequestRules.GetApprovalId(parsed), "approval ID depends on JSON types");
    return Task.CompletedTask;
}

static async Task Publication(Fixture f)
{
    var prepared = await f.PrepareAsync("first");
    f.Check(prepared.Evidence.Flag("set_upstream_required") && prepared.Evidence.Flag("push_required"), "first publication plans a push and tracking");
    f.Check(prepared.Evidence.Text("head_remote") == "origin" && prepared.Evidence.Text("remote_branch") == Fixture.Branch, "first publication uses origin and the same name");
    f.Check(await f.RemoteShaAsync() == "", "preparation does not push");
    f.Check((await f.TryGitAsync("config", "--get", $"branch.{Fixture.Branch}.remote")).Code != 0, "preparation does not change tracking");
    f.Check(f.Writes.Length == 0, "preparation writes nothing to GitHub");
    await f.GitAsync("remote", "rename", "origin", "publish");
    f.Check((await f.PrepareAsync("single")).Evidence.Text("head_remote") == "publish", "a sole GitHub remote is used");
    await f.GitAsync("remote", "add", "second", Fixture.Url);
    await f.RejectPrepareAsync("ambiguous", "unambiguous GitHub publication remote");
    await f.GitAsync("remote", "remove", "second");
    await f.GitAsync("remote", "rename", "publish", "origin");

    prepared = await f.PrepareAsync("publish");
    var created = await f.PlanAndExecuteAsync(prepared);
    f.Check(created.Json.Text("result") == "created", "first publication creates the pull request");
    f.Check(File.ReadAllText(prepared.File("preview.md")).Contains("set upstream tracking to the same branch"), "preview shows the tracking write");
    f.Check(await f.GitAsync("rev-parse", "--abbrev-ref", "@{u}") == $"origin/{Fixture.Branch}", "execution sets tracking");
    f.Check(await f.RemoteShaAsync() == prepared.Evidence.Text("head_sha"), "the approved HEAD is on the remote");

    await f.GitAsync("branch", "--unset-upstream");
    var again = await f.PrepareAsync("untracked-published");
    f.Check(again.Evidence.Flag("set_upstream_required") && again.Evidence.Flag("push_required") && again.Evidence.Text("action") == "UPDATE", "an untracked published branch plans tracking and reuses the pull request");
    await f.PlanAndExecuteAsync(again);
    f.Check(await f.GitAsync("rev-parse", "--abbrev-ref", "@{u}") == $"origin/{Fixture.Branch}", "tracking of an existing branch is set");
    f.Check(f.Writes.Length == 2, "tracking alone does not rewrite the pull request");
}

static async Task TrackingProblems(Fixture f)
{
    var key = $"branch.{Fixture.Branch}";
    await f.GitAsync("config", $"{key}.remote", "origin");
    await f.RejectPrepareAsync("partial", "incomplete upstream tracking");
    await f.GitAsync("config", $"{key}.merge", $"refs/heads/{Fixture.Branch}");
    f.Check(!(await f.PrepareAsync("unpublished")).Evidence.Flag("set_upstream_required"), "tracking of an unpublished branch is accepted");
    await f.GitAsync("config", $"{key}.merge", "refs/tags/v1");
    await f.RejectPrepareAsync("merge-ref", "is not a GitHub branch under refs/heads/");
    await f.GitAsync("config", $"{key}.merge", $"refs/heads/{Fixture.Branch}");
    await f.GitAsync("config", $"{key}.remote", "elsewhere");
    await f.RejectPrepareAsync("remote", "is not a GitHub remote the skill can use", $"git branch --set-upstream-to=origin/{Fixture.Branch}");
    await f.GitAsync("switch", "-c", "v0.11.0/chore-and-git-remote-pr");
    await f.GitAsync("config", "branch.v0.11.0/chore-and-git-remote-pr.remote", "origin");
    await f.GitAsync("config", "branch.v0.11.0/chore-and-git-remote-pr.merge", "refs/heads/v0.11.0/chore_and_git_remote_pr");
    await f.RejectPrepareAsync("mismatch", "Local branch 'v0.11.0/chore-and-git-remote-pr'", "origin/v0.11.0/chore_and_git_remote_pr", "git branch --set-upstream-to=origin/v0.11.0/chore-and-git-remote-pr");
}

static async Task Resolution(Fixture f)
{
    await f.GitAsync("branch", "develop", "main");
    await f.GitAsync("push", "-q", "origin", "develop");
    f.Mark("default-develop");
    f.Check((await f.PrepareAsync("develop")).Evidence.Text("base") == "develop", "the repository default branch is used");
    f.Unmark("default-develop");
    await f.GitAsync("config", "--add", $"url.{f.BareUrl}.insteadOf", Fixture.ForkUrl);
    await f.GitAsync("remote", "set-url", "origin", Fixture.ForkUrl);
    var fork = await f.PrepareAsync("fork");
    f.Check(fork.Evidence.Text("repository") == "acme/widget" && fork.Evidence.Text("head_repository") == "acme/widget-fork", "fork base and head are resolved");
    f.Mark("no-parent");
    await f.RejectPrepareAsync("no-parent", "Fork parent");
    f.Unmark("no-parent");
    await f.GitAsync("remote", "set-url", "origin", Fixture.Url);
    foreach (var (marker, text) in new[] { ("no-auth", "auth"), ("no-assignee", "not assignable"), ("no-push", "cannot push") })
    {
        f.Mark(marker);
        await f.RejectPrepareAsync(marker, text);
        f.Unmark(marker);
    }
    f.Check(f.Writes.Length == 0, "resolution writes nothing to GitHub");
}

static async Task Preconditions(Fixture f)
{
    await f.GitAsync("checkout", "-q", "--detach", "HEAD");
    await f.RejectPrepareAsync("detached", "Detached HEAD");
    await f.GitAsync("switch", "-q", "main");
    await f.RejectPrepareAsync("default", "base branch");
    await f.GitAsync("switch", "-q", "-c", "empty");
    await f.GitAsync("push", "-q", "-u", "origin", "HEAD");
    await f.RejectPrepareAsync("empty", "no changed files");
    await f.GitAsync("switch", "-q", Fixture.Branch);
    f.Write("untracked.txt", "untracked");
    await f.RejectPrepareAsync("untracked", "untracked.txt");
    File.Delete(Path.Combine(f.Repository, "untracked.txt"));
    f.Write("a.txt", "uncommitted");
    await f.RejectPrepareAsync("tracked", "uncommitted or untracked");
    await f.GitAsync("restore", "a.txt");
    var inside = await f.RunAsync("prepare", "-OutputDirectory", Path.Combine(f.Repository, "scratch"));
    f.Check(inside.Code != 0 && inside.Stdout.Contains("outside the repository") && !Directory.Exists(Path.Combine(f.Repository, "scratch")), "scratch output inside the repository is refused");
    var notIgnored = await f.RunAsync("prepare", "-OutputDirectory", Path.Combine(f.Repository, ".bot", "pr"));
    f.Check(notIgnored.Code != 0 && notIgnored.Stdout.Contains(".bot/ is not ignored"), "an unignored .bot/ is refused");
}

static async Task Evidence(Fixture f)
{
    await f.GitAsync("switch", "-q", "main");
    f.Write("old name.txt", string.Concat(Enumerable.Range(1, 20).Select(line => $"line {line}\n")));
    f.Write("gone.txt", "gone\n");
    await f.CommitAsync("Add files to change");
    await f.GitAsync("push", "-q", "origin", "main");
    await f.GitAsync("switch", "-q", "-c", "v1/evidence");
    await f.GitAsync("mv", "old name.txt", "ny ø.txt");
    await f.GitAsync("rm", "-q", "gone.txt");
    f.Write("guide.md", "review guide\nsecond\n");
    File.WriteAllBytes(Path.Combine(f.Repository, "image.bin"), [0, 1, 2, 3, 4, 5]);
    await f.CommitAsync("Change everything", "Explains actual behavior");
    var prepared = await f.PrepareAsync("evidence");
    var files = prepared.Evidence["files"]!.AsArray().Select(file => file!.AsObject()).ToDictionary(file => file.Text("path")!);
    f.Check(prepared.Evidence["commit_count"]!.GetValue<int>() == 1 && files.Count == 4, "complete inventory");
    f.Check(prepared.Evidence["commits"]![0]!["message"]!.GetValue<string>().Contains("Explains actual behavior"), "commit body is kept");
    f.Check(files["ny ø.txt"].Text("status") == "R100" && files["ny ø.txt"].Text("old_path") == "old name.txt" && files["ny ø.txt"]["additions"]!.GetValue<int>() == 0, "rename with source");
    f.Check(files["gone.txt"].Text("status") == "D" && files["gone.txt"]["deletions"]!.GetValue<int>() == 1, "deletion");
    f.Check(files["guide.md"].Text("status") == "A" && files["guide.md"]["additions"]!.GetValue<int>() == 2 && !files["guide.md"].Flag("binary"), "line counts");
    f.Check(files["image.bin"].Flag("binary") && files["image.bin"]["additions"] is null, "binary marker");
    var patch = File.ReadAllText(prepared.File("final.patch"));
    f.Check(patch.Contains("review guide") && Regex.IsMatch(patch, "Binary files .*image.bin.* differ") && !Regex.IsMatch(patch, @"GIT binary patch|(?m)^literal \d+"), "patch has text and binary markers, not payloads");
    f.Check(await f.RemoteShaAsync("v1/evidence") == "" && f.Writes.Length == 0, "preparation writes nothing");
}

static async Task Planning(Fixture f)
{
    await f.AddGuideAsync();
    var prepared = await f.PrepareAsync("plan", file => file == "guide.md" ? "Documentation" : "Behavior");
    const string body = "This pull request changes behavior and review guidance.\n\n**BEHAVIOR:**\n\n- Updates the feature.\n\n**documentation:**\n\n- Adds review guidance.";
    File.WriteAllText(prepared.File("body.md"), body);
    var plan = (await f.PlanAsync(prepared)).Json;
    f.Check(plan.Flag("push_required") && plan.Text("metadata_write") == "CREATE" && plan.Flag("assignment_write"), "plan declares every write");
    var id = plan.Text("approval_id")!;
    var preview = File.ReadAllText(prepared.File("preview.md"));
    f.Check(Regex.IsMatch(id, "^APR-[0-9A-F]{12}$"), "readable approval ID");
    f.Check(plan.Text("preview_hash") == PullRequestRules.HashFile(prepared.File("preview.md")), "plan binds the preview file");
    f.Check(preview.Contains($"Approval ID: {id}") && preview.EndsWith($"To approve this exact preview, reply: approve {id}"), "preview shows the ID and the phrase");
    f.Check(preview.Contains("\n" + body + "\n\nTo approve this exact preview"), "preview holds the complete body");
    f.Check(new[] { Fixture.Title, $"main <- acme/widget:{Fixture.Branch}", "State: ready", "Normal push", "Assign reviewer" }.All(preview.Contains), "preview shows title, comparison, state and writes");
    var draft = await f.RunAsync("plan", "-EvidenceFile", prepared.File("evidence.json"), "-BodyFile", prepared.File("body.md"), "-Title", Fixture.Title, "-Draft");
    f.Check(draft.Json.Flag("draft") && File.ReadAllText(prepared.File("preview.md")).Contains("State: draft"), "an explicit draft is planned");

    async Task Rejected(string reason, params string[] texts)
    {
        var result = await f.PlanAsync(prepared, allowFailure: true);
        f.Check(result.Code != 0 && texts.All(result.Stdout.Contains) && texts.All(result.Stderr.Contains), $"{reason}: {result.Stdout}");
        f.Check(!File.Exists(prepared.File("plan.json")) && !File.Exists(prepared.File("preview.md")), $"{reason} leaves no stale plan or preview");
    }

    File.WriteAllText(prepared.File("body.md"), body.Replace("- Updates the feature.", "Updates the feature."));
    await Rejected("malformed body", "PR body structure:");
    File.WriteAllText(prepared.File("body.md"), "See diffhunk://#x");
    await Rejected("diffhunk", "diffhunk");
    File.WriteAllText(prepared.File("body.md"), body);
    await f.PlanAsync(prepared);
    var valid = File.ReadAllText(prepared.File("evidence.json"));
    prepared.SetThemes(file => file == "guide.md" ? "Missing documentation" : "Missing behavior");
    await Rejected("missing themes", "Missing theme 'Missing behavior'", "Missing theme 'Missing documentation'", "case-insensitive");
    prepared.SetThemes(file => file == "guide.md" ? "Missing documentation" : " ");
    await Rejected("unassigned theme", "Unassigned paths:", "Missing documentation");
    File.WriteAllText(prepared.File("evidence.json"), valid);
    await f.PlanAsync(prepared);
    f.Check(f.Writes.Length == 0, "planning writes nothing to GitHub");
}

static async Task Tampering(Fixture f)
{
    await f.AddGuideAsync();
    var prepared = await f.PrepareAsync("tamper");
    var planText = await f.PlanFileAsync(prepared);
    var id = JsonNode.Parse(planText)!.AsObject().Text("approval_id")!;
    string[] names = ["evidence.json", "body.md", "plan.json", "preview.md"];
    var original = names.ToDictionary(name => name, name => File.ReadAllBytes(prepared.File(name)));
    var remote = await f.RemoteShaAsync();

    async Task Attack(string reason, string diagnostic, Action<JsonObject> change)
    {
        var plan = JsonNode.Parse(planText)!.AsObject();
        change(plan);
        var altered = plan.ToJsonString();
        if (altered != JsonNode.Parse(planText)!.ToJsonString()) File.WriteAllText(prepared.File("plan.json"), altered);
        var before = File.ReadAllBytes(prepared.File("plan.json"));
        var result = await f.ExecuteAsync(prepared, id);
        f.Check(result.Code != 0 && result.Stdout.Contains(diagnostic) && result.Stdout.Contains("No remote writes were performed."), $"{reason}: {result.Stdout}");
        f.Check(f.Writes.Length == 0 && await f.RemoteShaAsync() == remote, $"{reason} writes nothing");
        f.Check(before.AsSpan().SequenceEqual(File.ReadAllBytes(prepared.File("plan.json"))), $"{reason} leaves the plan alone");
        f.Check(File.Exists(prepared.File("approval-invalidated.json")), $"{reason} ends the approval");
        foreach (var name in names) File.WriteAllBytes(prepared.File(name), original[name]);
        File.Delete(prepared.File("approval-invalidated.json"));
    }

    void TamperPreview(JsonObject plan, bool both)
    {
        var text = File.ReadAllText(prepared.File("preview.md")).Replace("- Updates the committed changes.", "- Submits a different feature.");
        File.WriteAllText(prepared.File("preview.md"), text);
        plan["preview_hash"] = PullRequestRules.HashFile(prepared.File("preview.md"));
        if (both) plan["review_hash"] = PullRequestRules.Hash(PullRequestRules.Utf8.GetBytes(PullRequestRules.SetApprovalSlots(text, id, PullRequestRules.ApprovalPlaceholder)));
    }

    await Attack("preview and its hash", "normalized review hash changed", plan => TamperPreview(plan, both: false));
    await Attack("review hash", "normalized review hash changed", plan => plan["review_hash"] = new string('0', 64));
    await Attack("preview and both hashes", "write intent changed", plan => TamperPreview(plan, both: true));
    (string Name, JsonNode? Value)[] fields =
    [
        ("title", "Unexpected retitle after approval"), ("draft", true), ("snapshot_key", "changed"), ("push_required", false), ("set_upstream_required", false),
        ("metadata_write", "NONE"), ("assignment_write", false), ("repository", "other/repo"), ("base", "other"), ("head", "other"), ("head_repository", "other/fork"),
        ("assignee", "other"), ("existing_pr_number", 99), ("existing_pr_url", "https://github.com/acme/widget/pull/99"), ("action", "UPDATE"), ("evidence_hash", "changed"), ("body_hash", "changed"),
    ];
    foreach (var (name, value) in fields) await Attack(name, "write intent changed after the preview", plan => plan[name] = value);
    await Attack("body bytes", "changed after the preview", _ => File.AppendAllText(prepared.File("body.md"), "\nAltered after preview."));
    await Attack("evidence bytes", "body or evidence changed", _ => File.AppendAllText(prepared.File("evidence.json"), " "));
    await Attack("preview bytes", "preview changed after planning", _ => File.AppendAllText(prepared.File("preview.md"), "\nTampered preview."));
    var accepted = await f.ExecuteAsync(prepared, id);
    f.Check(accepted.Code == 0 && accepted.Json.Text("result") == "created", $"the untouched plan still executes: {accepted.Stdout}");
}

static async Task ApprovalIdentity(Fixture f)
{
    await f.AddGuideAsync();
    var prepared = await f.PrepareAsync("identity");
    var planText = await f.PlanFileAsync(prepared);
    var plan = prepared.File("plan.json");
    foreach (var (text, arguments) in new (string, string[])[] { ("approval ID is required", []), ("-ApprovalId", ["-Approved"]), ("does not match", ["-ApprovalId", "APR-000000000000"]), ("approval ID is required", ["-ApprovalId", ""]) })
    {
        var result = await f.RunAsync(["execute", "-PlanFile", plan, .. arguments]);
        f.Check(result.Code != 0 && result.Stdout.Contains(text), $"'{string.Join(' ', arguments)}' is not an approval: {result.Stdout}");
    }
    f.Check(f.Writes.Length == 0 && await f.RemoteShaAsync() == "" && !File.Exists(prepared.File("approval-invalidated.json")), "a wrong ID writes nothing and does not end the approval");
    var id = JsonNode.Parse(planText)!.AsObject().Text("approval_id")!;
    var executed = await f.ExecuteAsync(prepared, id);
    f.Check(executed.Code == 0 && executed.Json.Text("assignee") == "reviewer", $"the exact ID executes: {executed.Stdout}");
    f.Check(f.Writes.SequenceEqual(["create", "assign"]), "only create and assign are written");
    f.Check(await f.RemoteShaAsync() == await f.GitAsync("rev-parse", "HEAD"), "the remote has the approved HEAD");
}

static async Task Lifecycle(Fixture f)
{
    await f.AddGuideAsync();
    await f.PlanAndExecuteAsync(await f.PrepareAsync("create"));
    var second = await f.PrepareAsync("second");
    f.Check(second.Evidence.Text("action") == "UPDATE" && !second.Evidence.Flag("push_required"), "the existing pull request is reused");
    f.Check((await f.PlanAndExecuteAsync(second)).Json.Text("result") == "already up to date" && f.Writes.Length == 2, "a no-op writes nothing");
    var preview = File.ReadAllText(second.File("preview.md"));
    f.Check(preview.Contains("Planned writes: None; verify already up to date") && preview.Contains("Replace body: No"), "a no-op preview promises no write");

    f.Write("extra.txt", "more");
    await f.CommitAsync("Add extra result");
    var stale = await f.ExecuteAsync(second, second.ApprovalId);
    f.Check(stale.Code != 0 && stale.Stdout.Contains("material state changed") && f.Writes.Length == 2, "a changed HEAD ends the approval");
    var third = await f.PrepareAsync("third");
    f.Check(third.Evidence.Flag("push_required") && third.Evidence["commit_count"]!.GetValue<int>() == 3 && third.Evidence["changed_file_count"]!.GetValue<int>() == 3, "the new commit is inventoried");
    File.WriteAllText(third.File("body.md"), Fixture.Body.Replace("committed changes", "feature and extra result"));
    f.Check((await f.PlanAndExecuteAsync(third)).Json.Text("result") == "updated", "refresh updates");
    f.Check(f.PullRequest.Text("body") == File.ReadAllText(third.File("body.md")), "the whole body is replaced");
    preview = File.ReadAllText(third.File("preview.md"));
    f.Check(preview.Contains("Replace body: Yes, the entire current body") && preview.Contains("https://github.com/acme/widget/pull/7") && preview.Contains("Edit PR"), "update preview shows the replacement");
}

static async Task Verification(Fixture f)
{
    await f.AddGuideAsync();
    await f.PlanAndExecuteAsync(await f.PrepareAsync("create"));
    foreach (var (marker, text) in new[] { ("bad-files", "GitHub lists"), ("bad-body", "persisted title or complete body"), ("bad-base", "Post-write verification"), ("bad-head", "Post-write verification"), ("bad-sha", "Post-write verification") })
    {
        var prepared = await f.PrepareAsync(marker);
        f.Mark(marker);
        var result = await f.PlanAndExecuteAsync(prepared, allowFailure: true);
        f.Check(result.Code != 0 && result.Stdout.Contains(text) && result.Stdout.Contains("/pull/7"), $"{marker} fails with the PR URL: {result.Stdout}");
        f.Unmark(marker);
    }

    var pr = f.PullRequest;
    pr["assignees"] = new JsonArray();
    f.PullRequest = pr;
    var assign = await f.PrepareAsync("assign");
    f.Mark("reject-assignee");
    var rejected = await f.PlanAndExecuteAsync(assign, allowFailure: true);
    f.Check(rejected.Code != 0 && rejected.Stdout.Contains("assignment rejected") && rejected.Stdout.Contains("/pull/7"), "a failed assignment shows the partial PR URL");
    f.Check(rejected.Stdout.Contains("Remote writes may have occurred; see the partial-state diagnostic."), "a failure after a write says so");
    f.Check(File.Exists(assign.File("approval-invalidated.json")), "a failure after a write ends the approval");
    f.Unmark("reject-assignee");
    var retry = await f.PlanAndExecuteAsync(await f.PrepareAsync("retry"));
    f.Check(retry.Json.Text("result") == "updated" && f.PullRequest["assignees"]!.AsArray().Count == 1, "a new transaction completes the assignment");
}

static async Task Drift(Fixture f)
{
    for (var index = 2; index <= 5; index++)
    {
        f.Write($"approval-{index}.txt", "A");
        if (index == 5) foreach (var extra in Enumerable.Range(6, 4)) f.Write($"approval-{extra}.txt", "A");
        await f.CommitAsync($"Prepare approval A {index}");
    }
    var a = await f.PrepareAsync("approval-a");
    var idA = JsonNode.Parse(await f.PlanFileAsync(a))!.AsObject().Text("approval_id")!;
    f.Check(a.Evidence["commit_count"]!.GetValue<int>() == 5 && a.Evidence["changed_file_count"]!.GetValue<int>() == 9, "scenario A is 5 commits and 9 files");
    var same = await f.PrepareAsync("approval-same");
    var samePlan = JsonNode.Parse(await f.PlanFileAsync(same))!.AsObject();
    f.Check(PullRequestRules.HashFile(same.File("evidence.json")) == PullRequestRules.HashFile(a.File("evidence.json")) && samePlan.Text("approval_id") != idA, "identical content in a new workspace gets a new ID");
    string[] names = ["evidence.json", "body.md", "plan.json", "preview.md"];
    var hashes = names.ToDictionary(name => name, name => PullRequestRules.HashFile(a.File(name)));
    void Unchanged(string reason) => f.Check(names.All(name => PullRequestRules.HashFile(a.File(name)) == hashes[name]), $"{reason} leaves workspace A unchanged");

    foreach (var index in Enumerable.Range(10, 57)) f.Write($"approval-{index}.txt", "B");
    await f.CommitAsync("Change to approval B");
    foreach (var index in Enumerable.Range(1, 31)) await f.GitAsync("commit", "-q", "--allow-empty", "-m", $"Additional B commit {index}");
    var plans = Directory.GetFiles(f.Root, "plan.json", SearchOption.AllDirectories).Length;
    var failed = await f.ExecuteAsync(a, idA);
    f.Check(failed.Code != 0 && new[] { "Approved snapshot:", "- Commits: 5", "- Changed files: 9", "Current snapshot:", "- Commits: 37", "- Changed files: 66", "No remote writes were performed." }.All(failed.Stdout.Contains), $"drift shows both snapshots: {failed.Stdout}");
    f.Check(f.Writes.Length == 0 && await f.RemoteShaAsync() == "", "drift writes nothing");
    f.Check(Directory.GetFiles(f.Root, "plan.json", SearchOption.AllDirectories).Length == plans, "drift creates no second plan");
    Unchanged("drift");
    var retry = await f.ExecuteAsync(a, idA);
    f.Check(retry.Code != 0 && retry.Stdout.Contains("already invalidated"), "an ended approval cannot be retried");
    var replan = await f.PlanAsync(a, allowFailure: true);
    f.Check(replan.Code != 0 && replan.Stdout.Contains("new scratch workspace"), "an ended workspace cannot be planned again");
    Unchanged("rejected replanning");

    var b = await f.PrepareAsync("approval-b");
    var idB = JsonNode.Parse(await f.PlanFileAsync(b))!.AsObject().Text("approval_id")!;
    f.Check(idB != idA && b.Evidence["commit_count"]!.GetValue<int>() == 37 && b.Evidence["changed_file_count"]!.GetValue<int>() == 66, "an explicit refresh gets its own ID");
    var crossed = await f.ExecuteAsync(b, idA);
    f.Check(crossed.Code != 0 && crossed.Stdout.Contains("does not match") && f.Writes.Length == 0, "approval A cannot execute plan B");
    var executed = await f.ExecuteAsync(b, idB);
    f.Check(executed.Code == 0, $"approval B executes plan B: {executed.Stdout}");
    Unchanged("refresh");
}

static async Task Template(Fixture f)
{
    await f.GitAsync("switch", "-q", "main");
    f.Write(".github/pull_request_template.md", "## Summary\n\n## Validation\n- [ ] Tests passed\n");
    await f.CommitAsync("Add PR template");
    await f.GitAsync("push", "-q", "origin", "main");
    await f.GitAsync("switch", "-q", Fixture.Branch);
    var prepared = await f.PrepareAsync("template", _ => "Summary");
    f.Check(File.ReadAllText(prepared.Json.Text("template")!).Contains("Tests passed"), "the template is collected");
    File.WriteAllText(prepared.File("body.md"), "## Summary\n\nUpdates behavior and guidance.\n\n## Validation\n\n- [ ] Tests passed\n");
    await f.PlanAsync(prepared);
    prepared.SetThemes(_ => "Missing template theme");
    var rejected = await f.PlanAsync(prepared, allowFailure: true);
    f.Check(rejected.Code != 0 && rejected.Stdout.Contains("Missing template theme"), "a template does not bypass theme coverage");

    await f.GitAsync("switch", "-q", "main");
    await f.GitAsync("rm", "-q", ".github/pull_request_template.md");
    f.Write(".github/PULL_REQUEST_TEMPLATE/bug.md", "bug\n");
    f.Write(".github/PULL_REQUEST_TEMPLATE/feature.md", "feature\n");
    await f.CommitAsync("Use named templates");
    await f.GitAsync("push", "-q", "origin", "main");
    await f.GitAsync("switch", "-q", Fixture.Branch);
    await f.RejectPrepareAsync("named", "Multiple PR templates exist without a default", "Ask which PR type to use");
}

static async Task Diverged(Fixture f)
{
    await f.GitAsync("push", "-q", "-u", "origin", "HEAD");
    var other = Path.Combine(f.Root, "other clone");
    await f.GitAsync("clone", "-q", f.Bare, other);
    await f.GitAsync("-C", other, "switch", "-q", Fixture.Branch);
    File.WriteAllText(Path.Combine(other, "remote.txt"), "diverged");
    await f.GitAsync("-C", other, "add", "remote.txt");
    await f.GitAsync("-C", other, "commit", "-q", "-m", "Remote-only commit");
    await f.GitAsync("-C", other, "push", "-q", "origin", "HEAD");
    await f.RejectPrepareAsync("diverged", "diverged");
}

static async Task CommandLine(Fixture f)
{
    var progressFile = Path.Combine(f.Root, "progress.json");
    var output = Path.Combine(f.Root, "kebab");
    var result = await f.RunAsync("prepare", "--output-directory", output, "--progress-file", progressFile);
    f.Check(result.Code == 0 && result.Stdout.Trim().Split('\n').Length == 1 && result.Json.Text("action") == "CREATE", "stdout is one JSON line");
    var lines = result.Stderr.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    f.Check(lines[0].StartsWith("[START]") && lines.Any(line => line.StartsWith("[PROGRESS]")) && lines[^1].StartsWith("[COMPLETE]"), "stderr has start, progress and terminal lines");
    f.Check(!result.Stderr.Contains('\u001b'), "stderr has no ANSI sequences");
    f.Check(JsonNode.Parse(File.ReadAllText(progressFile))!.AsObject().Text("state") == "succeeded", "terminal progress snapshot");

    var themes = await f.RunAsync("themes", "--evidence-file", Path.Combine(output, "evidence.json"), "--quiet");
    f.Check(themes.Json["themes"]!.AsArray().Count == 0 && themes.Json["unassigned"]!.AsArray().Count == 1, "themes lists what is missing");
    f.Check(themes.Stderr.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length == 1, "quiet keeps the terminal line only");

    File.WriteAllText(progressFile, "{\"mine\":true}");
    var overwrite = await f.RunAsync("prepare", "--progress-file", progressFile);
    f.Check(overwrite.Code == 1 && File.ReadAllText(progressFile) == "{\"mine\":true}", "a foreign file is never replaced by progress");

    // Fresh output paths and command inputs must never be replaced by progress snapshots.
    var freshOutput = Path.Combine(f.Root, "fresh-overlap");
    foreach (var candidate in new[]
    {
        Path.Combine(freshOutput, "evidence.json"),
        Path.Combine(freshOutput, "sub", "..", "evidence.json"),
        Path.Combine(freshOutput, "final.patch"),
        Path.Combine(freshOutput, "template.md"),
        freshOutput,
    })
    {
        var overlap = await f.RunAsync("prepare", "--output-directory", freshOutput, "--progress-file", candidate);
        f.Check(overlap.Code == 1 && overlap.Stdout.Contains("overlaps") && !Directory.Exists(freshOutput) && !File.Exists(candidate), $"prepare rejects overlapping progress path '{candidate}': {overlap.Stdout}");
    }

    var evidenceFile = Path.Combine(output, "evidence.json");
    var originalEvidence = File.ReadAllText(evidenceFile);
    var themesOverlap = await f.RunAsync("themes", "--evidence-file", evidenceFile, "--progress-file", evidenceFile);
    f.Check(themesOverlap.Code == 1 && themesOverlap.Stdout.Contains("overlaps") && File.ReadAllText(evidenceFile) == originalEvidence, "themes rejects progress overlapping evidence.json");

    var bodyFile = Path.Combine(output, "body.md");
    const string originalBody = "## Summary\n\nBody content.\n";
    File.WriteAllText(bodyFile, originalBody);
    foreach (var candidate in new[]
    {
        evidenceFile,
        bodyFile,
        Path.Combine(output, "plan.json"),
        Path.Combine(output, "preview.md"),
        Path.Combine(output, "approval-invalidated.json"),
    })
    {
        var planOverlap = await f.RunAsync("plan", "--evidence-file", evidenceFile, "--body-file", bodyFile, "--title", "Overlap check", "--progress-file", candidate);
        f.Check(planOverlap.Code == 1 && planOverlap.Stdout.Contains("overlaps"), $"plan rejects overlapping progress path '{candidate}': {planOverlap.Stdout}");
    }
    f.Check(File.ReadAllText(evidenceFile) == originalEvidence && File.ReadAllText(bodyFile) == originalBody
        && !File.Exists(Path.Combine(output, "plan.json")) && !File.Exists(Path.Combine(output, "preview.md")), "plan overlap leaves inputs intact and writes no artifacts");

    foreach (var arguments in new string[][] { ["unknown"], ["prepare", "--nope"], ["plan", "--title", "x"], ["prepare", "--timeout-seconds", "0"] })
    {
        var bad = await f.RunAsync(arguments);
        f.Check(bad.Code == 1 && bad.Stdout.StartsWith("ERROR: ") && bad.Stderr.Length > 0, $"'{string.Join(' ', arguments)}' fails on both streams");
    }

    f.Mark("slow");
    var slowProgress = Path.Combine(f.Root, "slow.json");
    var clock = Stopwatch.StartNew();
    var slow = await f.RunAsync("prepare", "--output-directory", Path.Combine(f.Root, "slow"), "--timeout-seconds", "3", "--heartbeat-seconds", "1", "--progress-file", slowProgress);
    f.Check(slow.Code == 1 && slow.Stdout.Contains("timed out after 3 seconds") && clock.Elapsed < TimeSpan.FromSeconds(20), $"a timeout is a failure: {slow.Stdout}");
    f.Check(slow.Stderr.Contains("[HEARTBEAT]") && slow.Stderr.TrimEnd().Split('\n')[^1].StartsWith("[FAILED]"), "a silent child still produces heartbeats");
    f.Check(JsonNode.Parse(File.ReadAllText(slowProgress))!.AsObject().Text("state") == "failed", "a timeout ends the progress file");
    var child = int.Parse(File.ReadAllText(Path.Combine(f.State, "slow-pid")));
    var gone = false;
    for (var attempt = 0; attempt < 40 && !gone; attempt++)
    {
        try { using var process = Process.GetProcessById(child); gone = process.HasExited; } catch (ArgumentException) { gone = true; }
        if (!gone) await Task.Delay(50);
    }
    f.Check(gone, "a timeout stops the child process");
}

internal sealed record ToolResult(int Code, string Stdout, string Stderr)
{
    public JsonObject Json => JsonNode.Parse(Stdout)!.AsObject();
}

internal static class JsonExtensions
{
    public static string? Text(this JsonObject value, string name) => PullRequestRules.Text(value[name]);

    public static bool Flag(this JsonObject value, string name) => PullRequestRules.Flag(value[name]);
}

internal sealed class Prepared(string directory, JsonObject json)
{
    public JsonObject Json { get; } = json;

    public JsonObject Evidence => JsonNode.Parse(System.IO.File.ReadAllText(File("evidence.json")))!.AsObject();

    public string ApprovalId => JsonNode.Parse(System.IO.File.ReadAllText(File("plan.json")))!.AsObject().Text("approval_id")!;

    public string File(string name) => Path.Combine(directory, name);

    public void SetThemes(Func<string, string> theme)
    {
        var evidence = Evidence;
        foreach (var file in PullRequestRules.Files(evidence)) file["theme"] = theme(file.Text("path")!);
        System.IO.File.WriteAllText(File("evidence.json"), evidence.ToJsonString(PullRequestRules.Indented));
    }
}

/// <summary>One isolated repository, bare remote and fake GitHub state.</summary>
internal sealed class Fixture(string app, string shim, CancellationToken token) : IDisposable
{
    public const string Branch = "v0.10.2/service-update";
    public const string Title = "V0.10.2/service update";
    public const string Url = "https://github.com/acme/widget.git";
    public const string ForkUrl = "https://github.com/acme/widget-fork.git";
    public const string Body = "This pull request updates the behavior.\n\n**Behavior:**\n\n- Updates the committed changes.";

    private readonly Dictionary<string, string> environment = [];

    public string Root { get; } = Path.Combine(Path.GetTempPath(), "git-remote-pr-test-" + Guid.NewGuid().ToString("N")[..12]);

    public string Repository => Path.Combine(Root, "working repo");

    public string Bare => Path.Combine(Root, "remote.git");

    public string BareUrl => new Uri(Bare).AbsoluteUri;

    public string State => Path.Combine(Root, "state");

    public int Assertions { get; set; }

    public bool Preserve { get; set; }

    public string[] Writes => File.Exists(Path.Combine(State, "writes.log")) ? File.ReadAllLines(Path.Combine(State, "writes.log")) : [];

    public JsonObject PullRequest
    {
        get => JsonNode.Parse(File.ReadAllText(Path.Combine(State, "pr.json")))!.AsObject();
        set => File.WriteAllText(Path.Combine(State, "pr.json"), value.ToJsonString());
    }

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(Repository);
        Directory.CreateDirectory(State);
        var config = Path.Combine(Root, "gitconfig");
        // No user configuration, and no automatic maintenance in any of the throwaway repositories.
        File.WriteAllText(config, "[user]\n\tname = Not The GitHub User\n\temail = test@example.invalid\n[gc]\n\tauto = 0\n[maintenance]\n\tauto = false\n[receive]\n\tautogc = false\n[init]\n\tdefaultBranch = main\n[core]\n\tautocrlf = false\n");
        environment["GIT_CONFIG_GLOBAL"] = config;
        environment["GIT_CONFIG_NOSYSTEM"] = "1";
        environment["GIT_TERMINAL_PROMPT"] = "0";
        environment["PR_TEST_STATE"] = State;
        environment["PR_TEST_REPO"] = Repository;
        environment["PATH"] = shim + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH");
        environment["DOTNET_ROOT"] = Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(typeof(object).Assembly.Location)!)!)!)!;
        await GitAsync("init", "-q", "--bare", Bare);
        await GitAsync("init", "-q");
        Write("a.txt", "base");
        await CommitAsync("base");
        await GitAsync("remote", "add", "origin", Url);
        await GitAsync("config", $"url.{BareUrl}.insteadOf", Url);
        await GitAsync("push", "-q", "-u", "origin", "main");
        await GitAsync("switch", "-q", "-c", Branch);
        Write("a.txt", "feature");
        await CommitAsync("Improve feature", "Changes actual behavior");
    }

    public void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
        Assertions++;
    }

    public void Mark(string name) => File.WriteAllText(Path.Combine(State, name), string.Empty);

    public void Unmark(string name) => File.Delete(Path.Combine(State, name));

    public void Write(string path, string content)
    {
        var full = Path.Combine(Repository, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
    }

    public async Task CommitAsync(string subject, string? body = null)
    {
        await GitAsync("add", "-A");
        string[] details = body is null ? [] : ["-m", body];
        await GitAsync(["commit", "-q", "-m", subject, .. details]);
    }

    public async Task AddGuideAsync()
    {
        Write("guide.md", "review guide");
        await CommitAsync("Document review flow");
    }

    public Task<Git.Result> TryGitAsync(params string[] arguments) => StartAsync("git", arguments);

    public async Task<string> GitAsync(params string[] arguments)
    {
        var result = await TryGitAsync(arguments);
        return result.Code == 0 ? result.Output.Trim() : throw new InvalidOperationException($"git {string.Join(' ', arguments)}: {result.Error}");
    }

    public async Task<string> RemoteShaAsync(string branch = Branch) => (await GitAsync("ls-remote", "--heads", "origin", $"refs/heads/{branch}")).Split('\t')[0];

    public async Task<ToolResult> RunAsync(params string[] arguments)
    {
        var result = await StartAsync("dotnet", [app, .. arguments]);
        return new(result.Code, result.Output, result.Error);
    }

    public async Task<Prepared> PrepareAsync(string name, Func<string, string>? theme = null)
    {
        var directory = Path.Combine(Root, name);
        var result = await RunAsync("prepare", "-OutputDirectory", directory);
        Check(result.Code == 0, $"prepare '{name}': {result.Stdout}");
        var prepared = new Prepared(directory, result.Json);
        prepared.SetThemes(theme ?? (_ => "Behavior"));
        File.WriteAllText(prepared.File("body.md"), Body);
        return prepared;
    }

    public async Task RejectPrepareAsync(string name, params string[] texts)
    {
        var result = await RunAsync("prepare", "-OutputDirectory", Path.Combine(Root, name));
        Check(result.Code != 0 && texts.All(result.Stdout.Contains), $"prepare '{name}' must fail with '{string.Join("', '", texts)}': {result.Stdout}");
    }

    public async Task<ToolResult> PlanAsync(Prepared prepared, bool allowFailure = false)
    {
        var result = await RunAsync("plan", "-EvidenceFile", prepared.File("evidence.json"), "-BodyFile", prepared.File("body.md"), "-Title", Title);
        Check(allowFailure || result.Code == 0, $"plan: {result.Stdout}");
        return result;
    }

    public async Task<string> PlanFileAsync(Prepared prepared)
    {
        await PlanAsync(prepared);
        return await File.ReadAllTextAsync(prepared.File("plan.json"), token);
    }

    public Task<ToolResult> ExecuteAsync(Prepared prepared, string id) => RunAsync("execute", "-PlanFile", prepared.File("plan.json"), "-ApprovalId", id);

    public async Task<ToolResult> PlanAndExecuteAsync(Prepared prepared, bool allowFailure = false)
    {
        await PlanAsync(prepared);
        var result = await ExecuteAsync(prepared, prepared.ApprovalId);
        Check(allowFailure || result.Code == 0, $"execute: {result.Stdout}");
        return result;
    }

    public void Dispose()
    {
        if (!Preserve) Delete(Root);
    }

    public static void Delete(string directory)
    {
        try
        {
            if (!Directory.Exists(directory)) return;
            foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)) File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(directory, recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }

    private async Task<Git.Result> StartAsync(string executable, string[] arguments)
    {
        var startInfo = Git.CreateStartInfo(executable, Repository, arguments);
        foreach (var (key, value) in environment) startInfo.Environment[key] = value;
        return await Git.RunProcessAsync(startInfo, token);
    }
}

internal static class FakeGitHub
{
    private static readonly string State = Environment.GetEnvironmentVariable("PR_TEST_STATE")!;
    private static readonly string Repository = Environment.GetEnvironmentVariable("PR_TEST_REPO")!;

    public static async Task<int> RunAsync(string[] args)
    {
        try
        {
            Console.OutputEncoding = PullRequestRules.Utf8;
            var output = await RespondAsync(args);
            if (output.Length > 0) Console.Out.WriteLine(output);
            return 0;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine(exception.Message);
            return 1;
        }
    }

    private static async Task<string> RespondAsync(string[] args)
    {
        if (args[0] == "auth")
        {
            if (Has("slow"))
            {
                await File.WriteAllTextAsync(Path.Combine(State, "slow-pid"), Environment.ProcessId.ToString());
                await Task.Delay(TimeSpan.FromMinutes(5));
            }
            return Has("no-auth") ? throw new InvalidOperationException("Not logged in; run gh auth login") : "Logged in";
        }

        return args[0] switch
        {
            "api" => await ApiAsync(args[^1]),
            "pr" when args[1] == "create" => await CreateAsync(args),
            "pr" when args[1] == "edit" => Edit(args),
            _ => throw new InvalidOperationException($"Unexpected gh command: {string.Join(' ', args)}"),
        };
    }

    private static async Task<string> ApiAsync(string endpoint)
    {
        switch (endpoint)
        {
            case "user":
                return "{\"login\":\"reviewer\"}";
            case "repos/acme/widget":
                return new JsonObject { ["full_name"] = "acme/widget", ["default_branch"] = Has("default-develop") ? "develop" : "main", ["fork"] = false, ["permissions"] = new JsonObject { ["push"] = !Has("no-push"), ["pull"] = true } }.ToJsonString();
            case "repos/acme/widget-fork":
                var fork = new JsonObject { ["full_name"] = "acme/widget-fork", ["default_branch"] = "main", ["fork"] = true, ["permissions"] = new JsonObject { ["push"] = true, ["pull"] = true } };
                if (!Has("no-parent")) fork["parent"] = new JsonObject { ["full_name"] = "acme/widget" };
                return fork.ToJsonString();
            case "repos/acme/widget/assignees/reviewer":
                return Has("no-assignee") ? throw new InvalidOperationException("not assignable") : string.Empty;
        }

        if (endpoint.StartsWith("repos/acme/widget/pulls?", StringComparison.Ordinal))
        {
            var open = Read();
            if (open is null) return "[[]]";
            var remote = await GitAsync("ls-remote", "origin", $"refs/heads/{Fixture.Branch}");
            if (remote.Length > 0) open["head"]!["sha"] = remote.Split('\t')[0];
            return new JsonArray(new JsonArray(open)).ToJsonString();
        }

        if (Regex.IsMatch(endpoint, @"^repos/acme/widget/pulls/\d+/files\?")) return await FilesAsync();
        var pr = Read()!;
        if (Regex.IsMatch(endpoint, @"^repos/acme/widget/issues/\d+$")) return new JsonObject { ["assignees"] = pr["assignees"]!.DeepClone() }.ToJsonString();
        if (!Regex.IsMatch(endpoint, @"^repos/acme/widget/pulls/\d+$")) throw new InvalidOperationException($"Unexpected API endpoint: {endpoint}");
        pr["head"]!["sha"] = await GitAsync("rev-parse", "HEAD");
        if (Has("bad-body")) pr["body"] = "altered";
        if (Has("bad-base")) pr["base"]!["ref"] = "other";
        if (Has("bad-head")) pr["head"]!["ref"] = "other";
        if (Has("bad-sha")) pr["head"]!["sha"] = new string('0', 40);
        return pr.ToJsonString();
    }

    private static async Task<string> FilesAsync()
    {
        var files = new JsonArray();
        if (!Has("bad-files"))
        {
            foreach (var line in (await GitAsync("diff", "--name-status", "main...HEAD")).Split('\n'))
            {
                var parts = line.TrimEnd('\r').Split('\t');
                var status = parts[0][0] switch { 'A' => "added", 'D' => "removed", 'R' => "renamed", _ => "modified" };
                files.Add(new JsonObject { ["filename"] = parts[^1], ["status"] = status, ["previous_filename"] = status == "renamed" ? parts[1] : null });
            }
        }
        return new JsonArray(files).ToJsonString();
    }

    private static async Task<string> CreateAsync(string[] args)
    {
        Log("create");
        Save(new JsonObject
        {
            ["number"] = 7,
            ["html_url"] = "https://github.com/acme/widget/pull/7",
            ["state"] = "open",
            ["title"] = After(args, "--title"),
            ["body"] = File.ReadAllText(After(args, "--body-file")),
            ["draft"] = args.Contains("--draft"),
            ["base"] = new JsonObject { ["ref"] = After(args, "--base"), ["sha"] = await GitAsync("rev-parse", "main") },
            ["head"] = new JsonObject { ["ref"] = Fixture.Branch, ["sha"] = await GitAsync("rev-parse", "HEAD"), ["repo"] = new JsonObject { ["full_name"] = "acme/widget" } },
            ["assignees"] = new JsonArray(),
        });
        return "https://github.com/acme/widget/pull/7";
    }

    private static string Edit(string[] args)
    {
        var pr = Read()!;
        if (args.Contains("--body-file"))
        {
            Log("edit-body");
            pr["body"] = File.ReadAllText(After(args, "--body-file"));
            pr["title"] = After(args, "--title");
        }
        if (args.Contains("--add-assignee"))
        {
            Log("assign");
            if (Has("reject-assignee")) throw new InvalidOperationException("assignment rejected");
            pr["assignees"] = new JsonArray(new JsonObject { ["login"] = After(args, "--add-assignee") });
        }
        Save(pr);
        return pr.Text("html_url")!;
    }

    private static bool Has(string marker) => File.Exists(Path.Combine(State, marker));

    private static void Log(string entry) => File.AppendAllText(Path.Combine(State, "writes.log"), entry + "\n");

    private static string After(string[] args, string name) => args[Array.IndexOf(args, name) + 1];

    private static JsonObject? Read() => File.Exists(Path.Combine(State, "pr.json")) ? JsonNode.Parse(File.ReadAllText(Path.Combine(State, "pr.json")))!.AsObject() : null;

    private static void Save(JsonObject pr) => File.WriteAllText(Path.Combine(State, "pr.json"), pr.ToJsonString());

    private static async Task<string> GitAsync(params string[] arguments)
    {
        var result = await Git.RunProcessAsync(Git.CreateStartInfo("git", Repository, arguments), CancellationToken.None);
        return result.Code == 0 ? result.Output.Trim() : throw new InvalidOperationException(result.Error);
    }
}
