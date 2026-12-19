#!/usr/bin/env dotnet
#:property TargetFramework=net10.0
#:property RollForward=Major
#:property Nullable=enable
#:property PublishAot=false
#:include ../../src/Codebelt.Agentic.Cli/Execution/GitProcess.cs
#:include ../../src/Codebelt.Agentic.Cli/Execution/ExecutableResolver.cs
#:include ../../src/Codebelt.Agentic.Cli/Execution/windows-owned-process.cs

using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Agentic.Tooling.Execution;

// Black-box tests for collect-release-evidence. A copy of this app named `gh` is first on PATH and answers from a
// routes file, so no case reaches GitHub. The cases are those of the former Python test-release-evidence.py, plus
// progress, heartbeat, timeout, missing-gh, usage, parallel-read and contributor-discovery cases.
if (Path.GetFileNameWithoutExtension(Environment.ProcessPath) == "gh") return FakeGitHub.Run(args);

if (args.Length < 1 || !File.Exists(args[0])) throw new ArgumentException("Pass the built agentic.dll, then optional case name filters.");
var app = Path.GetFullPath(args[0]);
var watch = Stopwatch.StartNew();
using var stop = new CancellationTokenSource(TimeSpan.FromMinutes(5));
var root = Path.Combine(Path.GetTempPath(), "git-remote-release-test-" + Guid.NewGuid().ToString("N")[..12]);
var shim = Path.Combine(root, "shim");
var noGh = Path.Combine(root, "no-gh");
var dotnet = ExecutableResolver.Resolve(OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
var dotnetRoot = Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(typeof(object).Assembly.Location)!)!)!)!;
var runs = 0;

var cases = new List<(string Name, Func<CancellationToken, Task> Body)>();
void Case(string name, Func<CancellationToken, Task> body) => cases.Add((name, body));

Case("squash expands all pages and preserves changes", async token =>
{
    var e = await CollectAsync(new Scenario(), "v1", "v2", token: token);
    MustComplete(e);
    Must(Sources(e).SequenceEqual(["* Service update by @service[bot], @automation and @human in https://github.com/example/widget/pull/22"]), $"sources: {e["sources"]}");
    Must(e["pull_requests"]![0]!["commits"]!.AsArray().Count == 3, "all three original commits");
    Must(e["files"]![0]!["patch"]!.GetValue<string>().Contains("New workflow"), "the patch is kept");
    await MustVerifyAsync(e, Draft(e), token);
});

Case("missing contributor and duplicate source fail verification", async token =>
{
    var e = await CollectAsync(new Scenario(), "v1", "v2", token: token);
    var draft = Draft(e);
    await MustRejectAsync(e, draft.Replace(", @automation and @human", ""), token);
    await MustRejectAsync(e, draft.Replace("Sources:", "Sources:\n" + Sources(e)[0]), token);
    await MustRejectAsync(e, draft.Replace("Sources:", "Sources:\n- Extra source by @someone"), token);
});

Case("new contributors render before changelog and preserve sources", async token =>
{
    var e = await CollectAsync(new Scenario(), "v1", "v2", Notes(), token: token);
    MustComplete(e);
    Must(Newcomers(e).SequenceEqual(["* **@service[bot]** made their first contribution in [#22](https://github.com/example/widget/pull/22)."]), $"newcomers: {e["new_contributors"]}");
    await MustVerifyAsync(e, WithNewcomers(e), token);
    await MustRejectAsync(e, Draft(e), token);
});

Case("new contributors deduplicate case and keep rest identity", async token =>
{
    var notes = Notes();
    notes["response"]!["body"] = notes["response"]!["body"]!.GetValue<string>().Replace("\n\n**Full Changelog**:",
        "\n* @SERVICE[bot] made their first contribution in https://github.com/example/widget/pull/22\n\n**Full Changelog**:");
    var e = await CollectAsync(new Scenario(), "v1", "v2", notes, token: token);
    MustComplete(e);
    Must(Newcomers(e).Count == 1 && Newcomers(e)[0].Contains("@service[bot]"), $"newcomers: {e["new_contributors"]}");
});

Case("unknown author, out-of-range PR and malformed notes fail closed", async token =>
{
    JsonNode[] variants =
    [
        Notes("* @unknown made their first contribution in https://github.com/example/widget/pull/22"),
        Notes("* @service[bot] made their first contribution in https://github.com/other/widget/pull/22"),
        Notes("* @service[bot] made their first contribution in https://github.com/example/widget/pull/99"),
        Notes("* Unrecognized contributor format"),
        WithBody(null),
        J("""{"response":{"body":"x"}}"""),
        J("{}"),
        Notes()["response"]!.DeepClone(),
    ];
    foreach (var notes in variants)
    {
        var e = await CollectAsync(new Scenario(), "v1", "v2", notes, token: token);
        Must(!Complete(e), $"incomplete for {notes.ToJsonString()}");
        await MustRejectAsync(e, Draft(e), token);
    }
});

Case("no newcomers or unavailable metadata omits section", async token =>
{
    foreach (var notes in new JsonNode?[] { null, Notes("") })
    {
        var e = await CollectAsync(new Scenario(), "v1", "v2", notes, token: token);
        MustComplete(e);
        Must(Newcomers(e).Count == 0, "no newcomers");
        await MustVerifyAsync(e, Draft(e), token);
        await MustRejectAsync(e, Draft(e).Replace("\n\n**Full Changelog**:", "\n\n## New Contributors\n\n**Full Changelog**:"), token);
    }
});

Case("initial release includes user commit author despite bot in name", async token =>
{
    var s = new Scenario();
    s.InitialRoutes();
    s.Pr["user"]!["type"] = "User";
    s.Routes["/pulls/22/commits?per_page=100"]![0]![0] = UserCommit("a", "aicia-bot");
    s.Routes["/pulls/22/commits?per_page=100"]![1]![1]!["author"]!["type"] = "Bot";
    var e = await CollectAsync(s, null, "v2", Notes(previous: null), token: token);
    MustComplete(e);
    Must(Newcomers(e).SequenceEqual([
        "* **@service[bot]** made their first contribution in [#22](https://github.com/example/widget/pull/22).",
        "* **@aicia-bot** made their first contribution in [#22](https://github.com/example/widget/pull/22)."]), $"newcomers: {e["new_contributors"]}");
    Must(Sources(e)[^1].Contains("@human"), "a bot still keeps its Sources credit");
    await MustVerifyAsync(e, WithNewcomers(e), token);
});

Case("generated newcomer can be a verified original commit author", async token =>
{
    var e = await CollectAsync(new Scenario(), "v1", "v2", Notes("* @HUMAN made their first contribution in https://github.com/example/widget/pull/22"), token: token);
    MustComplete(e);
    Must(Newcomers(e)[0].Contains("@human"), $"newcomers: {e["new_contributors"]}");
});

Case("empty generated section does not hide a new user", async token =>
{
    var s = new Scenario();
    s.Pr["user"]!["type"] = "User";
    s.Pr["user"]!["login"] = "new-user";
    s.PriorRoutes();
    var e = await CollectAsync(s, "v1", "v2", Notes(""), token: token);
    MustComplete(e);
    Must(Newcomers(e).Count == 1 && Newcomers(e)[0].Contains("@new-user"), $"newcomers: {e["new_contributors"]}");
});

Case("returning commit author is not new", async token =>
{
    var s = new Scenario();
    s.PriorRoutes([UserCommit("base", "AICIA-BOT")]);
    s.Routes["/pulls/22/commits?per_page=100"]![0]![0] = UserCommit("a", "aicia-bot");
    var e = await CollectAsync(s, "v1", "v2", token: token);
    MustComplete(e);
    Must(Newcomers(e).Count == 0, "no newcomers");
});

Case("returning author behind a prior squash is not new", async token =>
{
    var s = new Scenario();
    s.PriorRoutes();
    s.Routes["/commits/base/pulls?per_page=100"] = J("""[[{"number":9}]]""");
    s.Routes["/pulls/9"] = new JsonArray(s.PrCopy(9, "base", 1));
    s.Routes["/pulls/9/commits?per_page=100"] = new JsonArray(new JsonArray(UserCommit("old-original", "aicia-bot")));
    s.Routes["/pulls/9/files?per_page=100"] = J("""[[{"filename":"old.py"}]]""");
    s.Routes["/pulls/22/commits?per_page=100"]![0]![0] = UserCommit("a", "aicia-bot");
    var run = await RunCollectAsync(s, "v1", "v2", token: token);
    MustComplete(run.Evidence!);
    Must(Newcomers(run.Evidence!).Count == 0, "no newcomers");
    Must(DeterminationOf(run.Evidence!, "aicia-bot")["prior_contribution"]!["commit"]!.GetValue<string>() == "old-original", "the prior squash was expanded");
});

Case("prior files and trees are not newcomer prerequisites", async token =>
{
    foreach (var failure in new[] { "truncated tree", "denied tree", "missing tree metadata", "denied PR files", "capped PR files" })
    {
        var s = new Scenario();
        s.PriorSquashRoutes();
        switch (failure)
        {
            case "truncated tree": s.Routes["/git/trees/old-tree?recursive=1"]![0]!["truncated"] = true; break;
            case "denied tree": s.Routes["/git/trees/old-tree?recursive=1"] = Fail("HTTP 403 old tree"); break;
            case "missing tree metadata": s.Routes["/commits/base"] = J("""[{"sha":"base"}]"""); break;
            case "denied PR files": s.Routes["/pulls/9/files?per_page=100"] = Fail("HTTP 403 old files"); break;
            default: s.Routes["/pulls/9"]![0]!["changed_files"] = 3001; break;
        }
        var run = await RunCollectAsync(s, "v1", "v2", token: token);
        var e = run.Evidence!;
        MustComplete(e, failure);
        Must(Newcomers(e).SequenceEqual(["* **@new-user** made their first contribution in [#22](https://github.com/example/widget/pull/22)."]), $"{failure}: newcomers {e["new_contributors"]}");
        await MustVerifyAsync(e, WithNewcomers(e), token);
        Must(!run.Endpoints.Any(endpoint => endpoint.Contains("/git/trees/")), $"{failure}: a tree was read");
        Must(!run.Endpoints.Contains(Scenario.Prefix + "/pulls/9/files?per_page=100"), $"{failure}: prior PR files were read");
        Must(run.Endpoints.Contains(Scenario.Prefix + "/pulls/22/files?per_page=100"), $"{failure}: current PR files were not read");
        var history = e["contributor_history"]!;
        Must(history["history_only"]?.GetValue<bool>() == true, "history is marked history-only");
        var errors = await VerifyAsync(history, Draft(history), token);
        Must(errors.Any(error => error.Contains("Contributor history alone")), $"{failure}: history verified as release evidence");
    }
});

Case("prior co-authors are checked in history-only mode", async token =>
{
    foreach (var failMapping in new[] { false, true })
    {
        var s = new Scenario();
        s.PriorSquashRoutes();
        s.Routes["/pulls/9/commits?per_page=100"] = new JsonArray(new JsonArray(Commit("old-original", "helper", "Improve runner\n\nCo-authored-by: Returning <returning@example.com>")));
        s.Routes["graphql:old-original"] = failMapping ? Fail("HTTP 403 historical co-author mapping") : Authors(("Returning", "returning"));
        s.Routes["users/returning"] = J("""[{"login":"returning","type":"User"}]""");
        var e = await CollectAsync(s, "v1", "v2", token: token);
        Must(Complete(e) == !failMapping, $"fail={failMapping}: issues {e["issues"]}");
        if (failMapping)
        {
            Must(Newcomers(e).Count == 0, "no newcomers without the mapping");
            Must(string.Join(";", Issues(e)).Contains("historical co-author mapping"), $"issues: {e["issues"]}");
        }
        else
        {
            Must(Newcomers(e).Count == 1 && Newcomers(e)[0].Contains("@new-user"), $"newcomers: {e["new_contributors"]}");
        }
    }
});

Case("prior commit and membership failures still fail closed", async token =>
{
    foreach (var failure in new[] { "missing original commit", "failed association", "ambiguous membership" })
    {
        var s = new Scenario();
        s.PriorSquashRoutes();
        if (failure == "missing original commit") s.Routes["/pulls/9"]![0]!["commits"] = 2;
        else if (failure == "failed association") s.Routes["/commits/base/pulls?per_page=100"] = Fail("HTTP 403 associations");
        else s.Routes["/pulls/9"]![0]!["merge_commit_sha"] = "unreachable";
        var e = await CollectAsync(s, "v1", "v2", token: token);
        Must(!Complete(e), $"{failure}: complete");
        Must(Newcomers(e).Count == 0, $"{failure}: newcomers");
        Must(string.Join(";", Issues(e)).Contains("Prior contributor history is incomplete"), $"{failure}: issues {e["issues"]}");
    }
});

Case("current release file inventory is still required", async token =>
{
    var s = new Scenario();
    s.PriorSquashRoutes();
    s.Routes["/pulls/22/files?per_page=100"] = Fail("HTTP 403 current files");
    var e = await CollectAsync(s, "v1", "v2", token: token);
    Must(!Complete(e), "complete without the file list");
    await MustRejectAsync(e, Draft(e), token);
});

Case("failed history does not prove newcomer status", async token =>
{
    var s = new Scenario();
    s.Pr["user"]!["type"] = "User";
    s.PriorRoutes();
    s.Routes["/commits?sha=base&per_page=100"] = Fail("HTTP 403");
    var e = await CollectAsync(s, "v1", "v2", token: token);
    Must(!Complete(e) && Newcomers(e).Count == 0, "complete or newcomers without history");
    Must(string.Join(";", Issues(e)).Contains("Prior contributor history is incomplete"), $"issues: {e["issues"]}");
});

Case("direct commit newcomer gets a commit link", async token =>
{
    var s = new Scenario();
    s.InitialRoutes();
    s.Routes["/commits?sha=squash&per_page=100"]![1]![0] = UserCommit("root", "founder");
    var e = await CollectAsync(s, null, "v2", token: token);
    MustComplete(e);
    Must(Newcomers(e).SequenceEqual(["* **@founder** made their first contribution in [root](https://github.com/example/widget/commit/root)."]), $"newcomers: {e["new_contributors"]}");
    await MustVerifyAsync(e, WithNewcomers(e), token);
});

Case("co-authors keep verified users and drop unmapped or bot trailers", async token =>
{
    var s = new Scenario();
    s.InitialRoutes();
    var first = s.Routes["/pulls/22/commits?per_page=100"]![0]![0]!["commit"]!;
    first["message"] = first["message"]!.GetValue<string>() + "\n\nCo-authored-by: Misleading Name <co@example.com>\nCo-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
        + "\nCo-authored-by: Claude <noreply@anthropic.com>\nCo-authored-by: Freebuff <noreply@freebuff.dev>\nCo-authored-by: Migrated <migrated@example.com>";
    s.Routes["graphql:a"] = Authors(("Misleading Name", "coauthor-bot"), ("Copilot", "Copilot"), ("Claude", null), ("Freebuff", null), ("Migrated", "migrated"));
    s.Routes["users/coauthor-bot"] = J("""[{"login":"coauthor-bot","type":"User"}]""");
    s.Routes["users/Copilot"] = J("""[{"login":"Copilot","type":"Bot"}]""");
    s.Routes["users/migrated"] = J("""[{"login":"migrated","type":"Mannequin"}]""");
    var run = await RunCollectAsync(s, null, "v2", token: token);
    var e = run.Evidence!;
    MustComplete(e);
    var graphql = run.Calls.Where(call => call is ["api", "graphql", ..]).ToList();
    Must(graphql.Count == 1 && graphql[0].Contains("s0=a") && graphql[0].Contains("owner=example") && graphql[0].Contains("name=widget"), $"graphql calls: {graphql.Count}");
    var last = Sources(e)[^1];
    Must(last.Contains("@service[bot]") && last.Contains("@coauthor-bot"), $"source: {last}");
    foreach (var dropped in new[] { "Copilot", "Claude", "Freebuff", "Migrated", "migrated", "Misleading Name" }) Must(!last.Contains(dropped), $"{dropped} kept: {last}");
    Must(Newcomers(e).Count == 1 && Newcomers(e)[0].Contains("@coauthor-bot"), $"newcomers: {e["new_contributors"]}");
});

Case("co-author without a GitHub account is unmapped, not incomplete", async token =>
{
    var s = new Scenario();
    s.PriorRoutes();
    var first = s.Routes["/pulls/22/commits?per_page=100"]![0]![0]!["commit"]!;
    first["message"] = "Service update\n\nCo-authored-by: Copilot <x@example.com>\nCo-authored-by: Human <human@example.com>";
    s.Routes["graphql:a"] = Authors(("Copilot", "Copilot"), ("Human", "human"));
    s.Routes["users/Copilot"] = Fail("gh: Not Found (HTTP 404)");
    s.Routes["users/human"] = J("""[{"login":"human","type":"User"}]""");
    var e = await CollectAsync(s, "v1", "v2", token: token);
    MustComplete(e);
    var actors = e["pull_requests"]![0]!["commits"]![0]!["github_authors"]!.AsArray();
    Must(actors[0]!["user"] is null, $"Copilot mapped: {actors[0]}");
    Must(JsonNode.DeepEquals(actors[1]!["user"], J("""{"login":"human","type":"User"}""")), $"human: {actors[1]}");
});

Case("co-author lookup failure other than 404 still fails closed", async token =>
{
    var s = new Scenario();
    s.Routes["/pulls/22/commits?per_page=100"]![0]![0]!["commit"]!["message"] = "Service update\n\nCo-authored-by: Human <human@example.com>";
    s.Routes["graphql:a"] = Authors(("Human", "human"));
    s.Routes["users/human"] = Fail("users/human: gh: HTTP 403");
    var e = await CollectAsync(s, "v1", "v2", token: token);
    Must(!Complete(e) && string.Join(";", Issues(e)).Contains("co-author identities"), $"issues: {e["issues"]}");
});

Case("failed co-author mapping fails closed", async token =>
{
    var s = new Scenario();
    s.InitialRoutes();
    var first = s.Routes["/pulls/22/commits?per_page=100"]![0]![0]!["commit"]!;
    first["message"] = first["message"]!.GetValue<string>() + "\nCo-authored-by: X <x@example.com>";
    s.Routes["graphql:a"] = Fail("HTTP 403");
    var e = await CollectAsync(s, null, "v2", token: token);
    Must(!Complete(e) && Newcomers(e).Count == 0, "complete or newcomers without the mapping");
});

Case("returning co-author is found in prior direct history", async token =>
{
    var s = new Scenario();
    s.PriorRoutes([UserCommit("base", "coauthor")]);
    var first = s.Routes["/pulls/22/commits?per_page=100"]![0]![0]!["commit"]!;
    first["message"] = first["message"]!.GetValue<string>() + "\nCo-authored-by: Co Author <co@example.com>";
    s.Routes["graphql:a"] = Authors(("Co Author", "coauthor"));
    s.Routes["users/coauthor"] = J("""[{"login":"coauthor","type":"User"}]""");
    var e = await CollectAsync(s, "v1", "v2", token: token);
    MustComplete(e);
    Must(Newcomers(e).Count == 0, $"newcomers: {e["new_contributors"]}");
});

Case("generated newcomer conflicting with history fails closed", async token =>
{
    var s = new Scenario();
    s.Pr["user"]!["type"] = "User";
    s.PriorRoutes([UserCommit("base", "service[bot]")]);
    var e = await CollectAsync(s, "v1", "v2", Notes(), token: token);
    Must(!Complete(e) && string.Join(";", Issues(e)).Contains("conflict"), $"issues: {e["issues"]}");
});

Case("generation for another range or repository fails closed", async token =>
{
    // A narrower range can omit this release's newcomers; that must not read as "none".
    var narrower = Notes("", previous: "v1.5");
    narrower["request"]!["previous_tag_name"] = "v1";
    var otherRepository = Notes("");
    otherRepository["request"]!["repository"] = "other/widget";
    var mismatches = new Dictionary<string, JsonNode>
    {
        ["narrower response, matching request"] = narrower,
        ["narrower request and response"] = Notes("", previous: "v1.5"),
        ["other current tag"] = Notes("", tag: "v3"),
        ["initial generation for compare range"] = Notes("", previous: null),
        ["missing changelog link"] = WithBody("## What's Changed\n* Update"),
        ["other repository"] = otherRepository,
        ["bare response without request"] = Notes("")["response"]!.DeepClone(),
    };
    foreach (var (name, notes) in mismatches)
    {
        var e = await CollectAsync(new Scenario(), "v1", "v2", notes, token: token);
        Must(!Complete(e) && Newcomers(e).Count == 0, $"{name}: complete or newcomers");
        Must(Issues(e).Any(issue => issue.Contains("New contributor evidence")), $"{name}: issues {e["issues"]}");
        await MustRejectAsync(e, Draft(e), token);
    }
});

Case("generation for an unreleased tag matches target_commitish", async token =>
{
    var s = new Scenario();
    s.Routes["/commits/head"] = J("""[{"sha":"head"}]""");
    var notes = Notes();
    notes["request"]!["target_commitish"] = "head";
    var e = await CollectAsync(s, "v1", "head", notes, token: token);
    MustComplete(e);
    Must(Newcomers(e).Count == 1, $"newcomers: {e["new_contributors"]}");
});

Case("new contributor section rejects duplicates, wrong position and fabrication", async token =>
{
    var e = await CollectAsync(new Scenario(), "v1", "v2", Notes(), token: token);
    var draft = WithNewcomers(e);
    var section = "## New Contributors\n\n" + string.Join("\n", Newcomers(e));
    foreach (var invalid in new[]
    {
        draft.Replace(section, section + "\n" + section),
        draft.Replace(section + "\n\n", "").Replace("Sources:", section + "\n\nSources:"),
        draft.Replace("@service[bot]**", "@invented**"),
        draft.Replace("[#22]", "[#99]"),
        draft.Replace("made their", "made — their"),
        draft + "\n" + section,
    })
    {
        await MustRejectAsync(e, invalid, token);
    }
});

Case("initial release collects all history and uses the commits link", async token =>
{
    var s = new Scenario();
    s.InitialRoutes();
    var run = await RunCollectAsync(s, null, "v2", Notes(previous: null), token: token);
    var e = run.Evidence!;
    MustComplete(e);
    Must(e["commits"]!.AsArray().Select(commit => commit!["sha"]!.GetValue<string>()).SequenceEqual(["root", "squash"]), "oldest first");
    Must(Strings(e["files_without_patch"]).SequenceEqual(["src/app.py", "vendor"]), $"files without patch: {e["files_without_patch"]}");
    Must(!run.Endpoints.Any(endpoint => endpoint.Contains("/compare/")), "a comparison was read");
    Must(Sources(e)[0].Contains("/commit/root"), $"sources: {e["sources"]}");
    var draft = WithNewcomers(e);
    Must(draft.EndsWith("**Full Changelog**: https://github.com/example/widget/commits/v2"), "commits link");
    await MustVerifyAsync(e, draft, token);
    await MustRejectAsync(e, draft.Replace("commits/v2", "compare/v1...v2"), token);
});

Case("initial release with a missing or truncated tree fails closed", async token =>
{
    var s = new Scenario();
    s.InitialRoutes();
    s.Routes["/git/trees/tree?recursive=1"]![0]!["truncated"] = true;
    Must(!Complete(await CollectAsync(s, null, "v2", token: token)), "complete with a truncated tree");
    s.Routes["/git/trees/tree?recursive=1"] = Fail("HTTP 403");
    Must(!Complete(await CollectAsync(s, null, "v2", token: token)), "complete without a tree");
});

Case("compare release rejects the initial history link", async token =>
{
    var e = await CollectAsync(new Scenario(), "v1", "v2", token: token);
    await MustRejectAsync(e, Draft(e).Replace("compare/v1...v2", "commits/v2"), token);
});

Case("initial release with empty history cannot pass", async token =>
{
    var s = new Scenario();
    s.InitialRoutes();
    s.Routes["/commits?sha=squash&per_page=100"] = J("[[]]");
    var e = await CollectAsync(s, null, "v2", token: token);
    Must(!Complete(e) && Issues(e).Any(issue => issue.Contains("resolved current commit")), $"issues: {e["issues"]}");
});

Case("command line initial release with a saved generation response", async token =>
{
    var s = new Scenario();
    s.InitialRoutes();
    var run = await RunCollectAsync(s, null, "v2", Notes(previous: null), byteOrderMark: true, token: token);
    Must(run.Code == 0, $"exit {run.Code}: {run.Error}");
    MustComplete(run.Evidence!);
    Must(JsonNode.DeepEquals(run.Evidence!["generated_notes"], Notes(previous: null)), "the saved generation is kept as read");
    Must(Newcomers(run.Evidence!).Count == 1, $"newcomers: {run.Evidence!["new_contributors"]}");
    var summary = JsonNode.Parse(run.Output)!;
    Must(summary["complete"]!.GetValue<bool>() && Strings(summary["sources"]).SequenceEqual(Sources(run.Evidence!)), $"summary: {run.Output}");
});

Case("command line rejects a missing compare ref and an initial release with two refs", async token =>
{
    foreach (var arguments in new[]
    {
        new[] { "collect", "example/widget", "v2", "--output", "unused" },
        ["collect", "example/widget", "v1", "v2", "--initial-release", "--output", "unused"],
        ["collect", "example/widget", "v1", "v2"],
        ["collect", "example/widget", "v1", "v2", "--output", "unused", "--max-parallel", "0"],
        ["collect", "example/widget", "v1", "v2", "--output", "unused", "--force"],
        ["publish", "example/widget"],
        ["verify", "only-one-file"],
    })
    {
        var run = await RunToolAsync(arguments, NewRunDirectory(new Scenario()), token: token);
        Must(run.Code == 2, $"{string.Join(' ', arguments)}: exit {run.Code}");
        Must(run.Output.Length == 0, $"{string.Join(' ', arguments)}: wrote to stdout");
        Must(run.Calls.Count == 0, $"{string.Join(' ', arguments)}: gh was called");
    }
});

Case("multiple new contributors preserve first appearance order", async token =>
{
    var s = new Scenario();
    var compare = s.Routes["/compare/base...head?per_page=100"]![0]!;
    compare["commits"]!.AsArray().Add(Commit("squash2"));
    compare["total_commits"] = 2;
    s.Routes["/commits/squash2/pulls?per_page=100"] = J("""[[{"number":23}]]""");
    var other = s.PrCopy(23, "squash2", 1);
    other["user"] = J("""{"login":"Human"}""");
    other["title"] = "Human update";
    s.Routes["/pulls/23"] = new JsonArray(other);
    s.Routes["/pulls/23/commits?per_page=100"] = new JsonArray(new JsonArray(Commit("h1", "Human")));
    s.Routes["/pulls/23/files?per_page=100"] = J("""[[{"filename":"README.md"}]]""");
    var notes = Notes("* @Human made their first contribution in https://github.com/example/widget/pull/23\n"
        + "* @service[bot] made their first contribution in https://github.com/example/widget/pull/22");
    var e = await CollectAsync(s, "v1", "v2", notes, token: token);
    MustComplete(e);
    Must(Newcomers(e)[0].StartsWith("* **@Human**") && Newcomers(e)[1].StartsWith("* **@service[bot]**"), $"newcomers: {e["new_contributors"]}");
    await MustVerifyAsync(e, WithNewcomers(e), token);
});

Case("source titles with an em dash still verify", async token =>
{
    var s = new Scenario();
    s.Pr["title"] = "Service — update";
    var e = await CollectAsync(s, "v1", "v2", token: token);
    MustComplete(e);
    Must(Sources(e)[0].Contains('—'), "the title keeps its dash");
    await MustVerifyAsync(e, Draft(e), token);
});

Case("summary structure rejects the bold paragraph regression", async token =>
{
    var e = await CollectAsync(new Scenario(), "v1", "v2", token: token);
    var errors = await VerifyAsync(e, Draft(e,
        "**Team catalog matching precision** — The API now matches exact team components.\n\n"
        + "**Enhanced test coverage and infrastructure** — Comprehensive test fixtures exercise overlapping names.\n\n"
        + "**Dependency and tooling updates** — Updated dependencies and repository tooling."), token);
    foreach (var expected in new[] { "This release ", "Bold-leading prose paragraphs", "dash bullet", "Unicode em dash" })
    {
        Must(errors.Any(error => error.Contains(expected)), $"no error with '{expected}': {string.Join(" | ", errors)}");
    }
});

Case("summary structure requires bullets and natural bold leads", async token =>
{
    var e = await CollectAsync(new Scenario(), "v1", "v2", token: token);
    var withoutBullets = await VerifyAsync(e, Draft(e, "This release improves contributor-complete verification."), token);
    Must(withoutBullets.Any(error => error.Contains("dash bullet")), string.Join(" | ", withoutBullets));
    var labelStyle = await VerifyAsync(e, Draft(e, "This release improves contributor-complete verification.\n\n"
        + "- **Contributor attribution**: now keeps every verified PR contributor on the shared source line."), token);
    Must(labelStyle.Any(error => error.Contains("label punctuation")), string.Join(" | ", labelStyle));
});

Case("summary structure rejects plain blockquotes and unsupported alert markers", async token =>
{
    var e = await CollectAsync(new Scenario(), "v1", "v2", token: token);
    const string opening = "This release improves contributor-complete verification.\n\n- **Contributor attribution** now keeps every verified PR contributor on the shared source line.\n\n";
    foreach (var (summary, expected) in new[]
    {
        (opening + "> Just a blockquote.", "Plain blockquotes are not allowed"),
        (opening + "> [!OTHER]\n> Unsupported marker.", "supported alert markers on standalone marker lines"),
    })
    {
        var errors = await VerifyAsync(e, Draft(e, summary), token);
        Must(errors.Any(error => error.Contains(expected)), $"no error with '{expected}': {string.Join(" | ", errors)}");
    }
    await MustVerifyAsync(e, Draft(e, opening + "> [!NOTE]\n> A supported alert."), token);
});

Case("summary structure requires explanatory prose after the bold lead", async token =>
{
    var e = await CollectAsync(new Scenario(), "v1", "v2", token: token);
    var errors = await VerifyAsync(e, Draft(e, "This release improves contributor-complete verification.\n\n- **Contributor attribution** ."), token);
    Must(errors.Any(error => error.Contains("explanatory prose")), string.Join(" | ", errors));
});

Case("summary structure requires bullet punctuation", async token =>
{
    var e = await CollectAsync(new Scenario(), "v1", "v2", token: token);
    foreach (var (summary, expected) in new[]
    {
        ("This release improves contributor-complete verification.\n\n"
            + "- **Contributor attribution** now keeps every verified PR contributor on the shared source line.\n"
            + "- **Draft verification** rejects incomplete sources and malformed release-summary structure.",
            "Each non-final release-highlight bullet must end with a comma"),
        ("This release improves contributor-complete verification.\n\n"
            + "- **Contributor attribution** now keeps every verified PR contributor on the shared source line,",
            "The final release-highlight bullet must end with a period"),
    })
    {
        var errors = await VerifyAsync(e, Draft(e, summary), token);
        Must(errors.Any(error => error.Contains(expected)), $"no error with '{expected}': {string.Join(" | ", errors)}");
    }
});

Case("failed association is not a direct commit", async token =>
{
    var s = new Scenario();
    s.Routes["/commits/squash/pulls?per_page=100"] = Fail("HTTP 403");
    var e = await CollectAsync(s, "v1", "v2", token: token);
    Must(!Complete(e) && Sources(e).Count == 0, $"sources: {e["sources"]}");
    await MustRejectAsync(e, Draft(e), token);
});

Case("commit and file caps fail closed", async token =>
{
    foreach (var field in new[] { "commits", "changed_files" })
    {
        var s = new Scenario();
        s.Pr[field] = s.Pr[field]!.GetValue<int>() + 1;
        Must(!Complete(await CollectAsync(s, "v1", "v2", token: token)), $"complete with a wrong {field} count");
    }
    var compare = new Scenario();
    compare.Routes["/compare/base...head?per_page=100"]![0]!["total_commits"] = 2;
    Must(!Complete(await CollectAsync(compare, "v1", "v2", token: token)), "complete with a wrong comparison count");
});

Case("empty association allows a direct commit", async token =>
{
    var s = new Scenario();
    s.Routes["/commits/squash/pulls?per_page=100"] = J("[[]]");
    var e = await CollectAsync(s, "v1", "v2", token: token);
    MustComplete(e);
    Must(Sources(e)[0].Contains("/commit/squash"), $"sources: {e["sources"]}");
});

Case("compare pagination deduplicates the PR and keeps source order", async token =>
{
    var s = PaginatedScenario();
    var run = await RunCollectAsync(s, "v1", "v2", token: token);
    var e = run.Evidence!;
    MustComplete(e);
    Must(Sources(e).Count == 2 && Sources(e)[0].Contains("/commit/direct"), $"sources: {e["sources"]}");
    Must(e["pull_requests"]!.AsArray().Count == 1, "one PR");
    Must(run.Endpoints.Count(endpoint => endpoint == Scenario.Prefix + "/pulls/22/commits?per_page=100") == 1, "the PR commits were read more than once");
});

Case("compare file cap is explicit", async token =>
{
    var s = new Scenario();
    s.Routes["/compare/base...head?per_page=100"]![0]!["files"] = new JsonArray([.. Enumerable.Range(0, 300).Select(index => (JsonNode)new JsonObject { ["filename"] = index.ToString() })]);
    var e = await CollectAsync(s, "v1", "v2", token: token);
    Must(!Complete(e) && string.Join(" ", Issues(e)).Contains("300"), $"issues: {e["issues"]}");
});

Case("open PR is excluded and uncertain integration is reported", async token =>
{
    var open = new Scenario();
    open.Pr["merged_at"] = null;
    MustComplete(await CollectAsync(open, "v1", "v2", token: token));
    var outside = new Scenario();
    outside.Pr["merge_commit_sha"] = "outside";
    var e = await CollectAsync(outside, "v1", "v2", token: token);
    Must(!Complete(e) && Sources(e).Count == 0, $"sources: {e["sources"]}");
});

Case("author fallback drops unverified co-authors and deduplicates case", async token =>
{
    var s = new Scenario();
    s.Routes["/pulls/22/commits?per_page=100"] = new JsonArray(new JsonArray(Commit("a", "Human"), Commit("b", "human"),
        Commit("c", null, "Fix\n\nCo-authored-by: Claude <noreply@anthropic.com>\nCo-authored-by: Other Person <other@example.com>")));
    s.Routes["graphql:c"] = Authors(("Claude", null), ("Other Person", null));
    var e = await CollectAsync(s, "v1", "v2", token: token);
    MustComplete(e);
    Must(Sources(e).SequenceEqual(["* Service update by @service[bot], @Human and Recorded Name in https://github.com/example/widget/pull/22"]), $"sources: {e["sources"]}");
});

Case("gh transport uses a paginated read-only argument array", async token =>
{
    var run = await RunCollectAsync(new Scenario(), "v1", "v2", token: token);
    MustComplete(run.Evidence!);
    Must(run.Calls.Count > 0 && run.Calls.All(call => call is ["api", "--method", "GET", "--paginate", "--slurp", _]), $"calls: {string.Join(" | ", run.Calls.Select(call => string.Join(' ', call)))}");
    var failing = new Scenario();
    failing.Routes["/pulls/22"] = Fail("rate limited");
    var e = await CollectAsync(failing, "v1", "v2", token: token);
    Must(!Complete(e) && string.Join(";", Issues(e)).Contains("rate limited"), $"issues: {e["issues"]}");
});

Case("graphql authors transport paginates and resolves REST account types", async token =>
{
    JsonNode Page(string name, string login, bool more)
    {
        var page = Authors((name, login))[0]!.DeepClone();
        var authors = page["data"]!["repository"]!["object"]!["authors"]!;
        authors["totalCount"] = 2;
        authors["pageInfo"] = new JsonObject { ["hasNextPage"] = more, ["endCursor"] = "next" };
        return page;
    }
    Scenario Prepared(JsonNode pages)
    {
        var s = new Scenario();
        s.Routes["/pulls/22/commits?per_page=100"]![0]![0]!["commit"]!["message"] = "Service update\n\nCo-authored-by: App <app@example.com>";
        s.Routes["graphql:a"] = pages;
        s.Routes["users/author-bot"] = J("""[{"login":"author-bot","type":"User"}]""");
        s.Routes["users/app%5Bbot%5D"] = J("""[{"login":"app[bot]","type":"Bot"}]""");
        s.PriorRoutes();
        return s;
    }

    var run = await RunCollectAsync(Prepared(new JsonArray(Page("Author", "author-bot", true), Page("Co Author", "app[bot]", false))), "v1", "v2", token: token);
    MustComplete(run.Evidence!);
    var types = run.Evidence!["pull_requests"]![0]!["commits"]![0]!["github_authors"]!.AsArray().Select(actor => actor!["user"]!["type"]!.GetValue<string>());
    Must(types.SequenceEqual(["User", "Bot"]), $"types: {string.Join(',', types)}");
    var graphql = run.AuthorQueries.Single();
    Must(graphql[..5].SequenceEqual(["api", "graphql", "--paginate", "--slurp", "-f"]) && graphql[5].StartsWith("query=query(") && !graphql[5].Contains("mutation"), $"graphql call: {string.Join(' ', graphql)}");
    Must(run.Endpoints.Count(endpoint => endpoint.StartsWith("users/")) == 2, "two account lookups");
    foreach (var invalid in new[] { new JsonArray(Page("Author", "author-bot", true)), J("""[{"errors":[{"message":"denied"}]}]""").AsArray(), new JsonArray() })
    {
        var e = await CollectAsync(Prepared(invalid), "v1", "v2", token: token);
        Must(!Complete(e) && string.Join(";", Issues(e)).Contains("co-author identities"), $"{invalid.ToJsonString()}: issues {e["issues"]}");
    }
});

// Contributor discovery: what settles a contributor, how little is read for it, and what never counts as proof of absence.
Case("returning contributors with reachable commits need one history read", async token =>
{
    var s = new Scenario();
    s.CurrentCommits(UserCommit("a", "alice", id: 1), UserCommit("b", "bob", id: 2));
    s.PriorRoutes([UserCommit("base-1", "alice", id: 1), UserCommit("base-2", "bob", id: 2), UserCommit("base", "carol", id: 3)]);
    var run = await RunCollectAsync(s, "v1", "v2", token: token);
    var e = run.Evidence!;
    MustComplete(e);
    Must(Newcomers(e).Count == 0 && Status(e, "alice") == "returning" && Status(e, "bob") == "returning", $"determinations: {e["contributor_determinations"]}");
    Must(DeterminationOf(e, "bob")["prior_contribution"]!["commit"]!.GetValue<string>() == "base-2", $"evidence: {DeterminationOf(e, "bob")}");
    Must(e["contributor_history"] is null, "a partial history was retained as history");
    Must(run.Calls.Count == 8, $"expected 7 reads for the range and 1 for the history, got {run.Calls.Count}");
    await MustVerifyAsync(e, Draft(e), token);
});

Case("history stops at the newest squash that settles everyone", async token =>
{
    foreach (var parallel in new[] { "1", "8" })
    {
        var s = new Scenario();
        s.CurrentCommits(UserCommit("a", "alice", id: 1));
        // Windows hold 1, 4, 16, ... commits, so alice in pull request 7 of 9 is settled by the second one.
        s.PriorPulls([.. Enumerable.Range(1, 9).Select(number => new[] { UserCommit($"o{number}", number == 7 ? "alice" : "maintainer", id: number == 7 ? 1 : 9) })]);
        s.Routes["/pulls/1"] = Fail("HTTP 403 an old pull request nobody needs");
        var run = await RunCollectAsync(s, "v1", "v2", extra: ["--max-parallel", parallel], token: token);
        MustComplete(run.Evidence!);
        Must(DeterminationOf(run.Evidence!, "alice")["prior_contribution"]!["pull_request"]!.GetValue<int>() == 7, $"evidence: {DeterminationOf(run.Evidence!, "alice")}");
        var expanded = run.PullRequestQueries.SelectMany(numbers => numbers).Order().ToList();
        Must(expanded.SequenceEqual([5, 6, 7, 8, 9]), $"--max-parallel {parallel} expanded {string.Join(", ", expanded)}");
        Must(run.HistoryQueries == 2 && run.PullRequestQueries.Count == 2 && run.Calls.Count == 7 + 1 + 2 + 2, $"--max-parallel {parallel}: {run.Calls.Count} calls");
    }
});

Case("a returning co-author behind a squash is settled without looking a known account up again", async token =>
{
    var s = new Scenario();
    s.CurrentCommits(UserCommit("a", "alice", id: 1));
    s.PriorPulls([UserCommit("o1", "maintainer", "Fix\n\nCo-authored-by: Alice <alice@example.com>", id: 9)]);
    s.Routes["graphql:o1"] = AuthorsWithId(("Maintainer", "m@example.com", "maintainer", 9), ("Alice", "alice@example.com", "alice", 1));
    var run = await RunCollectAsync(s, "v1", "v2", token: token);
    MustComplete(run.Evidence!);
    var prior = DeterminationOf(run.Evidence!, "alice")["prior_contribution"]!;
    Must(prior["kind"]!.GetValue<string>() == "commit-co-author" && prior["pull_request"]!.GetValue<int>() == 1, $"evidence: {prior}");
    // The batched query does not tell a user from a bot, so an account that only history names is looked up, but once.
    Must(run.Endpoints.Where(endpoint => endpoint.StartsWith("users/")).SequenceEqual(["users/maintainer"]), "an account that REST already returned was looked up again");
});

Case("mixed, first-time, initial and ineligible releases are told apart", async token =>
{
    var mixed = new Scenario();
    mixed.PriorSquashRoutes();
    var e = await CollectAsync(mixed, "v1", "v2", token: token);
    MustComplete(e);
    Must(Status(e, "returning") == "returning" && Status(e, "new-user") == "new" && Newcomers(e).Count == 1, $"mixed: {e["contributor_determinations"]}");
    Must(e["contributor_history"]!["complete"]!.GetValue<bool>(), "a first contribution needs the whole history");
    await MustVerifyAsync(e, WithNewcomers(e), token);

    var fresh = new Scenario();
    fresh.CurrentCommits(UserCommit("a", "alice", id: 1), UserCommit("b", "bob", id: 2));
    fresh.PriorPulls([UserCommit("o1", "maintainer", id: 9)], [UserCommit("o2", "maintainer", id: 9)]);
    e = await CollectAsync(fresh, "v1", "v2", token: token);
    MustComplete(e);
    Must(Newcomers(e).Count == 2 && Newcomers(e)[0].Contains("@alice") && Newcomers(e)[1].Contains("@bob"), $"first-time only: {e["new_contributors"]}");
    Must(e["contributor_history"]!["pull_requests"]!.AsArray().Select(pr => pr!["number"]!.GetValue<int>()).SequenceEqual([1, 2]), "history is retained oldest first");

    var initial = new Scenario();
    initial.InitialRoutes();
    initial.Routes["/commits?sha=squash&per_page=100"]![1]![0] = UserCommit("root", "founder");
    e = await CollectAsync(initial, null, "v2", token: token);
    MustComplete(e);
    Must(Status(e, "founder") == "new" && e["contributor_history"] is null, $"initial: {e["contributor_determinations"]}");

    var run = await RunCollectAsync(new Scenario(), "v1", "v2", token: token);
    MustComplete(run.Evidence!);
    Must(run.Evidence!["contributor_determinations"]!.AsArray().Count == 0 && !run.Endpoints.Any(endpoint => endpoint.Contains("sha=base")), "history was read for nobody");
});

Case("historical pull requests are complete below, at and above the 250-commit listing limit", async token =>
{
    foreach (var count in new[] { 249, 250, 251, 400 })
    {
        // Alice wrote only the oldest commit, which a capped listing drops; Bob is new, so all of the history is needed.
        var commits = Enumerable.Range(1, count).Select(index => UserCommit($"o{index}", index == 1 ? "alice" : "maintainer", id: index == 1 ? 1 : 9)).ToArray();
        var s = new Scenario();
        s.CurrentCommits(UserCommit("a", "alice", id: 1), UserCommit("b", "bob", id: 2));
        s.PriorPulls(commits);
        var run = await RunCollectAsync(s, "v1", "v2", token: token);
        var e = run.Evidence!;
        MustComplete(e, $"{count} commits");
        Must(Status(e, "alice") == "returning" && Status(e, "bob") == "new", $"{count}: {e["contributor_determinations"]}");
        var original = e["contributor_history"]!["pull_requests"]![0]!["commits"]!.AsArray().Select(commit => commit!["sha"]!.GetValue<string>());
        Must(original.SequenceEqual(commits.Select(commit => commit["sha"]!.GetValue<string>())), $"{count}: commits are missing or out of order");
        Must(run.Endpoints.Contains(Scenario.Prefix + Scenario.ComparisonOf("base", commits)) == count > 250, $"{count}: wrong route");
    }
});

Case("a full history is read in batches, whatever its size", async token =>
{
    // Windows hold 1, 4, 16 and the remaining 39 commits, and a query asks for at most 25 pull requests.
    var s = new Scenario();
    s.CurrentCommits(UserCommit("a", "bob", id: 2));
    s.PriorPulls([.. Enumerable.Range(1, 60).Select(number => new[] { UserCommit($"o{number}", "maintainer", id: 9) })]);
    var run = await RunCollectAsync(s, "v1", "v2", token: token);
    MustComplete(run.Evidence!);
    Must(Status(run.Evidence!, "bob") == "new", $"determinations: {run.Evidence!["contributor_determinations"]}");
    Must(run.HistoryQueries == 4 && run.PullRequestQueries.Select(numbers => numbers.Length).SequenceEqual([25, 16, 14, 4, 1]) && run.Calls.Count == 7 + 1 + 4 + 5, $"{run.HistoryQueries} history queries, {run.PullRequestQueries.Count} pull request queries, {run.Calls.Count} calls");
    Must(!run.Endpoints.Any(endpoint => endpoint.Contains("/commits/base") && endpoint.Contains("/pulls")), "historical associations were read commit by commit");
    Must(run.Evidence!["contributor_history"]!["associations"]!.AsObject().Select(entry => entry.Value!.ToJsonString()).SequenceEqual(Enumerable.Range(0, 60).Select(index => $"[{Scenario.PriorNumber(index)}]")), "the retained associations changed");
});

Case("batched and one-by-one pull request reads reach the same conclusions", async token =>
{
    // An opener who is a bot, one whose account is gone, an unlinked commit, a co-author and a pull request longer than one query returns.
    async Task<Run> Collect(bool batched)
    {
        var s = new Scenario();
        s.CurrentCommits(UserCommit("a", "alice", id: 1), UserCommit("b", "bob", id: 2), UserCommit("c", "carol", id: 3), UserCommit("d", "dave", id: 4));
        s.PriorPulls(
            [UnlinkedCommit("o1", "C", "3+c@users.noreply.github.com")],
            [UserCommit("o2", "maintainer", "Work\n\nCo-authored-by: Dave <d@example.com>", 9)],
            [.. Enumerable.Range(1, 101).Select(index => UserCommit($"long{index}", index == 101 ? "alice" : "maintainer", id: index == 101 ? 1 : 9))],
            [UserCommit("o4", "maintainer", id: 9)]);
        s.Routes["graphql:o2"] = AuthorsWithId(("Maintainer", "m@example.com", "maintainer", 9), ("Dave", "d@example.com", "dave", 4));
        s.Routes["/pulls/4"]![0]!["user"] = JsonNode.Parse("""{"login":"ghost","id":10137,"type":"User"}""");
        s.Routes["users/dave"] = J("""[{"login":"dave","id":4,"type":"User"}]""");
        s.Routes["users/maintainer"] = J("""[{"login":"maintainer","id":9,"type":"User"}]""");
        if (!batched) s.Routes["graphql:pulls"] = Fail("gh: API rate limit exceeded");
        return await RunCollectAsync(s, "v1", "v2", token: token);
    }
    var runs = await Task.WhenAll(Collect(true), Collect(false));
    foreach (var run in runs)
    {
        MustComplete(run.Evidence!);
        Must(Status(run.Evidence!, "alice") == "returning" && Status(run.Evidence!, "dave") == "returning", $"determinations: {run.Evidence!["contributor_determinations"]}");
        Must(Status(run.Evidence!, "bob") == "undetermined" && Status(run.Evidence!, "carol") == "undetermined", $"determinations: {run.Evidence!["contributor_determinations"]}");
        await MustVerifyAsync(run.Evidence!, Draft(run.Evidence!), token);
    }
    foreach (var key in new[] { "complete", "issues", "sources", "new_contributors", "contributor_determinations" })
    {
        Must(JsonNode.DeepEquals(runs[0].Evidence![key], runs[1].Evidence![key]), $"{key}: {runs[0].Evidence![key]} and {runs[1].Evidence![key]}");
    }
    Must(runs[0].Endpoints.Count(endpoint => Regex.IsMatch(endpoint, "/pulls/[1-4](/|$)")) == 2, "only the long pull request and the one with an unlinked commit need their commits read");
    Must(runs[1].Endpoints.Count(endpoint => Regex.IsMatch(endpoint, "/pulls/[1-4](/|$)")) == 8, "a failed query must fall back to two reads per pull request");
    var histories = runs.Select(run => run.Evidence!["contributor_history"]!).ToList();
    foreach (var key in new[] { "complete", "sources", "associations", "direct_commits" })
    {
        Must(JsonNode.DeepEquals(histories[0][key], histories[1][key]), $"history {key}: {histories[0][key]} and {histories[1][key]}");
    }
    Must(Sources(histories[0]).Any(source => source.Contains("@dave")), $"a co-author lost the credit in the history: {histories[0]["sources"]}");
});

Case("an account that only REST links to a commit still settles a returning contributor", async token =>
{
    var s = new Scenario();
    s.CurrentCommits(UserCommit("a", "alice", id: 1));
    var linked = UserCommit("o1", "alice", id: 1);
    linked["author"]!["rest_only"] = true;
    s.PriorPulls([UserCommit("o0", "maintainer", id: 9)], [linked]);
    var run = await RunCollectAsync(s, "v1", "v2", token: token);
    MustComplete(run.Evidence!);
    Must(Status(run.Evidence!, "alice") == "returning", $"determinations: {run.Evidence!["contributor_determinations"]}");
});

Case("a release pull request above 250 commits is complete and credits only its own authors", async token =>
{
    // The base branch advanced: the recorded base is stale, and comparing with it yields the same count but a bystander's commit.
    // One commit merges the base branch into the pull request.
    var commits = Enumerable.Range(1, 400).Select(index => Commit($"c{index}", index == 1 ? "oldest" : "human")).ToArray();
    commits[149]["parents"]!.AsArray().Add(new JsonObject { ["sha"] = "main-1" });
    var s = new Scenario();
    s.CurrentCommits(commits);
    var run = await RunCollectAsync(s, "v1", "v2", token: token);
    var e = run.Evidence!;
    MustComplete(e);
    Must(e["pull_requests"]![0]!["commits"]!.AsArray().Count == 400, "all 400 commits");
    Must(Sources(e).Single().Contains("by @service[bot], @oldest and @human in"), $"sources: {e["sources"]}");
    Must(!run.Endpoints.Any(endpoint => endpoint.Contains("stale-22")), "the stale base was compared");
    await MustVerifyAsync(e, Draft(e), token);
});

Case("a comparison that is not provably the pull request fails closed", async token =>
{
    JsonObject[] Commits() => [.. Enumerable.Range(1, 300).Select(index => UserCommit($"c{index}", "human", id: 1))];
    var damages = new Dictionary<string, (Action<Scenario, string, JsonObject> Apply, string Issue)>
    {
        ["duplicate commit"] = ((s, route, _) => Page(s, route, 0)[10] = Page(s, route, 0)[11]!.DeepClone(), "expected 300 commits, collected 300"),
        ["missing commit"] = ((s, route, _) => Page(s, route, 0).RemoveAt(0), "expected 300 commits, collected 299"),
        ["missing page"] = ((s, route, _) => s.Routes[route]!.AsArray().RemoveAt(2), "does not end at"),
        ["other total"] = ((s, route, _) => s.Routes[route]![1]!["total_commits"] = 299, "another number of commits"),
        ["other expected count"] = ((_, _, pull) => pull["commits"] = 301, "expected 301 commits, collected 300"),
        // The count still matches in the next two cases, so only the membership checks can object.
        ["unrelated commit among the unlisted"] = ((s, route, _) => Page(s, route, 0)[10] = UserCommit("stray", "bystander"), "does not descend from"),
        ["unrelated commit in place of a listed one"] = ((s, route, _) =>
        {
            var stray = UserCommit("stray", "bystander");
            stray["parents"]![0]!["sha"] = "c250";
            Page(s, route, 2)[50] = stray;
            Page(s, route, 2)[51]!["parents"]![0]!["sha"] = "stray";
        }, "does not contain the commits GitHub lists"),
        ["inaccessible ref"] = ((s, route, _) => s.Routes[route] = Fail("gh: Not Found (HTTP 404)"), "HTTP 404"),
        ["unreadable listing"] = ((s, route, pull) => s.Routes[$"/pulls/{pull["number"]}/commits?per_page=100"] = Fail("HTTP 502 listing"), "HTTP 502 listing"),
    };
    await Parallel.ForEachAsync(damages.SelectMany(damage => new[] { (damage, Historical: false), (damage, Historical: true) }), new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = token }, async (item, inner) =>
    {
        var ((name, (apply, issue)), historical) = item;
        var commits = Commits();
        var s = new Scenario();
        if (historical)
        {
            // A rejected inventory must not settle the only current contributor and hide its own errors.
            s.CurrentCommits(UserCommit("a", "human", id: 1));
            s.PriorPulls(commits);
        }
        else
        {
            s.CurrentCommits(commits);
        }
        apply(s, Scenario.ComparisonOf(historical ? "base" : "squash", commits), historical ? s.Routes["/pulls/1"]![0]!.AsObject() : s.Pr);
        var e = await CollectAsync(s, "v1", "v2", token: inner);
        Must(!Complete(e) && Newcomers(e).Count == 0, $"{name}, historical={historical}: accepted");
        if (historical) Must(Status(e, "human") != "returning", $"{name}: credited a rejected comparison");
        Must(Issues(e).Any(found => found.Contains(issue)), $"{name}, historical={historical}: {e["issues"]}");
        if (name == "inaccessible ref") await MustRejectAsync(e, Draft(e), inner);
    });

    static JsonArray Page(Scenario s, string route, int index) => s.Routes[route]![index]!["commits"]!.AsArray();
});

Case("returning, new and undetermined contributors are reported side by side", async token =>
{
    // GitHub's no-reply address names account 3, so the unlinked commit can be carol's but not bob's.
    var s = new Scenario();
    s.CurrentCommits(UserCommit("a", "alice", id: 1), UserCommit("b", "bob", id: 2), UserCommit("c", "carol", id: 3));
    s.PriorPulls([UserCommit("o1", "alice", id: 1)], [UnlinkedCommit("o2", "C", "3+c@users.noreply.github.com")]);
    var run = await RunCollectAsync(s, "v1", "v2", token: token);
    var e = run.Evidence!;
    MustComplete(e);
    Must(Status(e, "alice") == "returning" && Status(e, "bob") == "new" && Status(e, "carol") == "undetermined", $"determinations: {e["contributor_determinations"]}");
    Must(Newcomers(e).SequenceEqual(["* **@bob** made their first contribution in [#22](https://github.com/example/widget/pull/22)."]), $"newcomers: {e["new_contributors"]}");
    Must(Sources(e).Single().Contains("by @service[bot], @alice, @bob and @carol in"), $"an undetermined contributor lost the source credit: {e["sources"]}");

    // Every surface the skill reads names carol: the summary, the terminal line and the verification of a passing draft.
    Must(Strings(JsonNode.Parse(run.Output)!["undetermined_contributors"]).SequenceEqual(["@carol"]), $"summary: {run.Output}");
    Must(run.Error.Split('\n').Any(line => line.StartsWith("[COMPLETE]") && line.Contains("undetermined contributors") && line.Contains("@carol")), $"stderr: {run.Error}");
    var directory = NewRunDirectory(s);
    File.WriteAllText(Path.Combine(directory, "evidence.json"), e.ToJsonString());
    File.WriteAllText(Path.Combine(directory, "draft.md"), WithNewcomers(e));
    var verified = await RunToolAsync(["verify", Path.Combine(directory, "evidence.json"), Path.Combine(directory, "draft.md")], directory, token: token);
    Must(verified.Code == 0 && verified.Output.Trim() == "Release source verification passed" && verified.Error.Contains("@carol") && !verified.Error.Contains("@alice"), $"verify: {verified.Code} {verified.Output} {verified.Error}");

    foreach (var login in new[] { "alice", "carol" })
    {
        await MustRejectAsync(e, WithNewcomers(e).Replace("\n\n**Full Changelog**:", $"\n* **@{login}** made their first contribution in [#22](https://github.com/example/widget/pull/22).\n\n**Full Changelog**:"), token);
    }
    await MustRejectAsync(e, WithNewcomers(e).Replace(", @bob and @carol in", " and @bob in"), token);
    await MustRejectAsync(e, Draft(e), token);
});

Case("generated claims are checked against history for every account type", async token =>
{
    // No User takes part in this release, and the claimed bot contributed before.
    var s = new Scenario();
    s.PriorPulls([Commit("o1", "service[bot]")]);
    var e = await CollectAsync(s, "v1", "v2", Notes(), token: token);
    Must(!Complete(e) && Newcomers(e).Count == 0, $"a refuted claim survived: {e["new_contributors"]}");
    Must(Issues(e).Any(issue => issue.Contains("conflict") && issue.Contains("@service[bot]") && issue.Contains("/pull/1")), $"issues: {e["issues"]}");
    await MustRejectAsync(e, Draft(e), token);
});

Case("an unresolved historical identity withholds the claim and is disclosed", async token =>
{
    foreach (var coAuthor in new[] { false, true })
    {
        var s = new Scenario();
        s.CurrentCommits(UserCommit("a", "alice", id: 1));
        if (coAuthor)
        {
            s.PriorPulls([UserCommit("o1", "maintainer", "Fix\n\nCo-authored-by: Al <al@old.example>", id: 9)]);
            s.Routes["graphql:o1"] = AuthorsWithId(("Maintainer", "m@example.com", "maintainer", 9), ("Al", "al@old.example", null, null));
        }
        else
        {
            s.PriorPulls([UnlinkedCommit("o1", "Al", "al@old.example")]);
        }
        var run = await RunCollectAsync(s, "v1", "v2", token: token);
        var e = run.Evidence!;
        MustComplete(e);
        Must(Newcomers(e).Count == 0 && Status(e, "alice") == "undetermined", $"co-author={coAuthor}: {e["contributor_determinations"]} {e["new_contributors"]}");
        Must(DeterminationOf(e, "alice")["unresolved_identities"]!.AsArray().Single()!["email"]!.GetValue<string>() == "al@old.example", $"identities: {DeterminationOf(e, "alice")}");
        Must(Strings(JsonNode.Parse(run.Output)!["undetermined_contributors"]).SequenceEqual(["@alice"]), $"summary: {run.Output}");
        await MustVerifyAsync(e, Draft(e), token);
        await MustRejectAsync(e, Draft(e).Replace("\n\n**Full Changelog**:", "\n\n## New Contributors\n\n* **@alice** made their first contribution in [#22](https://github.com/example/widget/pull/22).\n\n**Full Changelog**:"), token);
    }
});

Case("an unreadable history leaves no determination behind", async token =>
{
    var s = new Scenario();
    s.CurrentCommits(UserCommit("a", "alice", id: 1));
    s.PriorPulls([UserCommit("o1", "maintainer", id: 9)]);
    s.Routes["/pulls/1"]![0]!.AsObject().Remove("merged_at");
    var e = await CollectAsync(s, "v1", "v2", token: token);
    Must(!Complete(e) && Newcomers(e).Count == 0 && e["contributor_determinations"] is null, $"determinations: {e["contributor_determinations"]}");
    await MustRejectAsync(e, Draft(e), token);
});

Case("a GitHub no-reply address rules out every other account id", async token =>
{
    foreach (var (id, expected) in new[] { (2L, "new"), (1L, "undetermined") })
    {
        var s = new Scenario();
        s.CurrentCommits(UserCommit("a", "alice", id: 1));
        s.PriorPulls([UnlinkedCommit("o1", "Someone", $"{id}+someone@users.noreply.github.com")]);
        Must(Status(await CollectAsync(s, "v1", "v2", token: token), "alice") == expected, $"id {id} is not {expected}");
    }
});

Case("account ids decide identity, not logins", async token =>
{
    async Task<JsonObject> With(Action<Scenario> prior)
    {
        var s = new Scenario();
        s.CurrentCommits(UserCommit("a", "alice", id: 1));
        prior(s);
        var e = await CollectAsync(s, "v1", "v2", token: token);
        MustComplete(e);
        return e;
    }

    var renamed = await With(s => s.PriorPulls([UserCommit("o1", "alice-before", id: 1)]));
    Must(Status(renamed, "alice") == "returning" && Newcomers(renamed).Count == 0, "a renamed account became new");
    var reused = await With(s => s.PriorPulls([UserCommit("o1", "Alice", id: 7)]));
    Must(Status(reused, "alice") == "new" && Newcomers(reused)[0].Contains("@alice"), "another account's history was credited to a reused login");
    var withoutProfile = await With(s =>
    {
        s.PriorPulls([UserCommit("o1", "maintainer", "Fix\n\nCo-authored-by: A <a@example.com>", id: 9)]);
        s.Routes["graphql:o1"] = AuthorsWithId(("A", "a@example.com", "alice-before", 1));
        s.Routes["users/alice-before"] = Fail("gh: Not Found (HTTP 404)");
    });
    Must(Status(withoutProfile, "alice") == "returning", "the id GitHub recorded was ignored");
});

Case("deleted accounts are never called new", async token =>
{
    var s = new Scenario();
    s.CurrentCommits(UserCommit("a", "ghost", id: 10137), UserCommit("b", "alice", id: 1));
    s.PriorPulls([UserCommit("o1", "ghost", id: 10137)]);
    var e = await CollectAsync(s, "v1", "v2", token: token);
    MustComplete(e);
    Must(Newcomers(e).Count == 0 && e["contributor_determinations"]!.AsArray().Count == 1 && Status(e, "alice") == "undetermined", $"determinations: {e["contributor_determinations"]}");
});

Case("co-author queries are batched and each account is looked up once", async token =>
{
    var s = new Scenario();
    var commits = Enumerable.Range(1, 60).Select(index => UserCommit($"c{index}", "human", "Fix\n\nCo-authored-by: Helper <helper@example.com>", id: 1)).ToArray();
    s.CurrentCommits(commits);
    s.PriorRoutes([UserCommit("base-1", "human", id: 1), UserCommit("base", "helper", id: 2)]);
    foreach (var commit in commits) s.Routes["graphql:" + commit["sha"]] = AuthorsWithId(("Human", "h@example.com", "human", 1), ("Helper", "helper@example.com", "helper", 2));
    s.Routes["users/helper"] = J("""[{"login":"helper","id":2,"type":"User"}]""");
    var run = await RunCollectAsync(s, "v1", "v2", token: token);
    MustComplete(run.Evidence!);
    Must(Sources(run.Evidence!).Single().Contains("by @service[bot], @human and @helper in"), $"sources: {run.Evidence!["sources"]}");
    Must(run.AuthorQueries.Count == 2 && run.AuthorQueries.All(call => !string.Join(' ', call).Contains("mutation")), "60 commits take two read-only queries");
    Must(run.Endpoints.Count(endpoint => endpoint.StartsWith("users/")) == 1, "one account lookup");

    s.Routes["graphql:c60"] = Fail("HTTP 403 batch");
    var e = await CollectAsync(s, "v1", "v2", token: token);
    Must(!Complete(e) && Issues(e).Any(issue => issue.Contains("60 commits from c1 co-author identities") && issue.Contains("HTTP 403 batch")), $"issues: {e["issues"]}");
});

Case("verification rejects newcomer claims its evidence does not support", async token =>
{
    var s = new Scenario();
    s.PriorSquashRoutes();
    var e = await CollectAsync(s, "v1", "v2", token: token);
    var draft = WithNewcomers(e);
    await MustVerifyAsync(e, draft, token);
    foreach (var tamper in new Action<JsonObject>[]
    {
        copy => copy.Remove("contributor_history"),
        copy => copy["contributor_history"]!["complete"] = false,
        copy => DeterminationOf(copy, "new-user")["determination"] = "undetermined",
        copy => DeterminationOf(copy, "returning")["prior_contribution"]!["account"]!["login"] = "someone-else",
    })
    {
        var copy = (JsonObject)e.DeepClone();
        tamper(copy);
        await MustRejectAsync(copy, draft, token);
    }
    // Evidence written before determinations were recorded stays verifiable.
    var earlier = (JsonObject)e.DeepClone();
    earlier.Remove("contributor_determinations");
    await MustVerifyAsync(earlier, draft, token);
});

// Observability, time limits, a missing gh, and parallel reads.
Case("progress goes to stderr and stdout holds only the summary", async token =>
{
    var run = await RunCollectAsync(new Scenario(), "v1", "v2", token: token);
    Must(run.Code == 0, $"exit {run.Code}");
    Must(run.Output.Trim().Split('\n').Length == 1 && JsonNode.Parse(run.Output)!["complete"]!.GetValue<bool>(), $"stdout: {run.Output}");
    foreach (var marker in new[] { "[START]", "[PROGRESS]", "[COMPLETE]" }) Must(run.Error.Contains(marker), $"stderr lacks {marker}: {run.Error}");
    var progress = JsonNode.Parse(File.ReadAllText(Path.Combine(run.Directory, "progress.json")))!;
    Must(progress["state"]!.GetValue<string>() == "succeeded" && progress["operation"]!.GetValue<string>() == "git-remote-release:collect", $"progress file: {progress}");

    var quiet = await RunCollectAsync(new Scenario(), "v1", "v2", extra: ["--quiet"], token: token);
    Must(!quiet.Error.Contains("[START]") && !quiet.Error.Contains("[PROGRESS]") && quiet.Error.Contains("[COMPLETE]"), $"quiet stderr: {quiet.Error}");
    Must(quiet.Output == run.Output, "--quiet changed stdout");

    var failed = new Scenario();
    failed.Routes["/pulls/22"] = Fail("HTTP 403");
    var incomplete = await RunCollectAsync(failed, "v1", "v2", token: token);
    Must(incomplete.Code == 1 && incomplete.Error.Contains("[FAILED]") && incomplete.Error.Contains("HTTP 403"), $"exit {incomplete.Code}: {incomplete.Error}");
    Must(JsonNode.Parse(File.ReadAllText(Path.Combine(incomplete.Directory, "progress.json")))!["state"]!.GetValue<string>() == "failed", "progress file state");
});

Case("a heartbeat appears while a gh call is slow", async token =>
{
    var s = new Scenario();
    s.Delays["/compare/base...head?per_page=100"] = 2500;
    var run = await RunCollectAsync(s, "v1", "v2", extra: ["--heartbeat-seconds", "1"], token: token);
    MustComplete(run.Evidence!);
    Must(run.Error.Contains("[HEARTBEAT]") && run.Error.Contains("comparing v1...v2"), $"stderr: {run.Error}");
    var silent = await RunCollectAsync(s, "v1", "v2", extra: ["--heartbeat-seconds", "1", "--no-heartbeat"], token: token);
    Must(!silent.Error.Contains("[HEARTBEAT]"), $"--no-heartbeat stderr: {silent.Error}");
});

Case("a gh call over its time limit is stopped and the evidence is incomplete", async token =>
{
    var s = new Scenario();
    s.Delays["/pulls/22"] = 20000;
    var clock = Stopwatch.StartNew();
    var run = await RunCollectAsync(s, "v1", "v2", extra: ["--call-timeout-seconds", "1"], token: token);
    Must(run.Code == 1 && Issues(run.Evidence!).Any(issue => issue.Contains("did not finish within 1 s")), $"exit {run.Code}: {run.Error}");
    Must(clock.Elapsed < TimeSpan.FromSeconds(12), $"the slow call was not stopped: {clock.Elapsed}");
});

Case("a missing gh fails closed", async token =>
{
    var run = await RunCollectAsync(new Scenario(), "v1", "v2", noGitHub: true, token: token);
    Must(run.Code == 1 && Issues(run.Evidence!).Any(issue => issue.Contains("(gh) was not found on PATH")), $"exit {run.Code}: {run.Error}");
});

Case("parallel and sequential reads give the same evidence and calls", async token =>
{
    var scenarios = new Func<Scenario>[] { PaginatedScenario, () => { var s = new Scenario(); s.PriorSquashRoutes(); return s; } };
    foreach (var make in scenarios)
    {
        var sequential = await RunCollectAsync(make(), "v1", "v2", extra: ["--max-parallel", "1"], token: token);
        var parallel = await RunCollectAsync(make(), "v1", "v2", extra: ["--max-parallel", "8"], token: token);
        MustComplete(sequential.Evidence!);
        Must(sequential.Evidence!.ToJsonString() == parallel.Evidence!.ToJsonString(), "the evidence differs");
        Must(sequential.Output == parallel.Output, "the summary differs");
        Must(sequential.Endpoints.Order(StringComparer.Ordinal).SequenceEqual(parallel.Endpoints.Order(StringComparer.Ordinal)), "the calls differ");
    }
});

Case("verify reports an unreadable evidence file", async token =>
{
    var directory = NewRunDirectory(new Scenario());
    File.WriteAllText(Path.Combine(directory, "draft.md"), "## What's Changed");
    var run = await RunToolAsync(["verify", Path.Combine(directory, "missing.json"), Path.Combine(directory, "draft.md")], directory, token: token);
    Must(run.Code == 1 && run.Output.Length == 0 && run.Error.Contains("missing.json"), $"exit {run.Code}: {run.Output} {run.Error}");
});

Case("progress file rejects overlaps with output, generated notes and foreign files", async token =>
{
    var directory = NewRunDirectory(new Scenario());
    var output = Path.Combine(directory, "evidence.json");
    var notesPath = Path.Combine(directory, "generated-notes.json");
    var originalNotes = Notes().ToJsonString();
    File.WriteAllText(notesPath, originalNotes);
    var foreign = Path.Combine(directory, "foreign.json");
    File.WriteAllText(foreign, """{"mine":true}""");

    var outputOverlap = await RunToolAsync(["collect", "example/widget", "v1", "v2", "--output", output, "--progress-file", output], directory, token: token);
    Must(outputOverlap.Code == 2 && outputOverlap.Output.Length == 0 && outputOverlap.Calls.Count == 0 && outputOverlap.Error.Contains("overlaps") && !File.Exists(output), $"output overlap: {outputOverlap.Code} {outputOverlap.Error}");

    var dotDotOverlap = await RunToolAsync(["collect", "example/widget", "v1", "v2", "--output", output, "--progress-file", Path.Combine(directory, "sub", "..", "evidence.json")], directory, token: token);
    Must(dotDotOverlap.Code == 2 && dotDotOverlap.Output.Length == 0 && dotDotOverlap.Calls.Count == 0 && dotDotOverlap.Error.Contains("overlaps") && !File.Exists(output), $"normalized output overlap: {dotDotOverlap.Code} {dotDotOverlap.Error}");

    var notesOverlap = await RunToolAsync(["collect", "example/widget", "v1", "v2", "--output", output, "--generated-notes", notesPath, "--progress-file", notesPath], directory, token: token);
    Must(notesOverlap.Code == 2 && notesOverlap.Output.Length == 0 && notesOverlap.Calls.Count == 0 && notesOverlap.Error.Contains("overlaps") && File.ReadAllText(notesPath) == originalNotes, $"notes overlap: {notesOverlap.Code} {notesOverlap.Error}");

    var foreignOverlap = await RunToolAsync(["collect", "example/widget", "v1", "v2", "--output", output, "--progress-file", foreign], directory, token: token);
    Must(foreignOverlap.Code == 2 && foreignOverlap.Output.Length == 0 && foreignOverlap.Calls.Count == 0 && foreignOverlap.Error.Contains("not a progress snapshot") && File.ReadAllText(foreign) == """{"mine":true}""", $"foreign overlap: {foreignOverlap.Code} {foreignOverlap.Error}");
});

var results = new string?[cases.Count];
Console.Error.WriteLine($"[START] +0.00s git-remote-release tests ({cases.Count} cases)");
try
{
    Directory.CreateDirectory(noGh);
    Directory.CreateDirectory(shim);
    foreach (var file in Directory.EnumerateFiles(AppContext.BaseDirectory)) File.Copy(file, Path.Combine(shim, Path.GetFileName(file)));
    var extension = OperatingSystem.IsWindows() ? ".exe" : string.Empty;
    File.Move(Path.Combine(shim, "git-remote-release-tests" + extension), Path.Combine(shim, "gh" + extension));

    var selected = Enumerable.Range(0, cases.Count).Where(index => args.Length == 1 || args.Skip(1).Any(filter => cases[index].Name.Contains(filter, StringComparison.OrdinalIgnoreCase))).ToArray();
    var done = 0;
    using var heartbeat = new Timer(_ => Console.Error.WriteLine(FormattableString.Invariant($"[HEARTBEAT] +{watch.Elapsed.TotalSeconds:F2}s {Volatile.Read(ref done)}/{selected.Length} cases finished")),
        null, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10));
    await Parallel.ForEachAsync(selected, new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 1, 8), CancellationToken = stop.Token }, async (index, token) =>
    {
        var clock = Stopwatch.StartNew();
        try
        {
            await cases[index].Body(token);
            results[index] = FormattableString.Invariant($"PASS {cases[index].Name} ({clock.Elapsed.TotalSeconds:F1}s)");
        }
        catch (Exception exception)
        {
            results[index] = $"FAIL {cases[index].Name}: {exception.Message}";
        }
        Console.Error.WriteLine(FormattableString.Invariant($"[PROGRESS] +{watch.Elapsed.TotalSeconds:F2}s {Interlocked.Increment(ref done)}/{selected.Length} {results[index]}"));
    });

    var failed = selected.Where(index => results[index]?.StartsWith("PASS ", StringComparison.Ordinal) != true).ToArray();
    Console.Error.WriteLine(FormattableString.Invariant($"[{(failed.Length == 0 ? "COMPLETE" : "FAILED")}] +{watch.Elapsed.TotalSeconds:F2}s {selected.Length - failed.Length}/{selected.Length} cases, {runs} tool runs"));
    foreach (var index in failed) Console.WriteLine(results[index] ?? $"FAIL {cases[index].Name}: did not run");
    if (failed.Length == 0) Console.WriteLine($"PASS git-remote-release deterministic tests ({selected.Length} cases)");
    return failed.Length == 0 ? 0 : 1;
}
finally
{
    try { Directory.Delete(root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
}

Scenario PaginatedScenario()
{
    var s = new Scenario();
    var pages = s.Routes["/compare/base...head?per_page=100"]!.AsArray();
    pages[0]!["commits"] = new JsonArray(Commit("direct", "person"));
    pages[0]!["total_commits"] = 3;
    pages.Add(new JsonObject { ["commits"] = new JsonArray(Commit("squash"), Commit("a")) });
    s.Routes["/commits/direct/pulls?per_page=100"] = J("[[]]");
    s.Routes["/commits/a/pulls?per_page=100"] = J("""[[{"number":22}]]""");
    return s;
}

async Task<JsonObject> CollectAsync(Scenario scenario, string? previous, string current, JsonNode? notes = null, CancellationToken token = default)
{
    var run = await RunCollectAsync(scenario, previous, current, notes, token: token);
    Must(run.Code is 0 or 1 && run.Evidence is not null, $"collect exited {run.Code} without evidence: {run.Error}");
    Must((run.Code == 0) == Complete(run.Evidence!), $"exit {run.Code} disagrees with complete={Complete(run.Evidence!)}");
    return run.Evidence!;
}

async Task<Run> RunCollectAsync(Scenario scenario, string? previous, string current, JsonNode? notes = null, string[]? extra = null,
    bool byteOrderMark = false, bool noGitHub = false, CancellationToken token = default)
{
    var directory = NewRunDirectory(scenario);
    var output = Path.Combine(directory, "out", "evidence.json");
    var arguments = new List<string> { "collect", "example/widget" };
    if (previous is not null) arguments.Add(previous);
    arguments.Add(current);
    if (previous is null) arguments.Add("--initial-release");
    arguments.AddRange(["--output", output, "--progress-file", Path.Combine(directory, "progress.json")]);
    if (notes is not null)
    {
        var path = Path.Combine(directory, "generated-notes.json");
        File.WriteAllText(path, notes.ToJsonString(), new UTF8Encoding(byteOrderMark));
        arguments.AddRange(["--generated-notes", path]);
    }
    arguments.AddRange(extra ?? []);
    var run = await RunToolAsync([.. arguments], directory, noGitHub, token);
    return run with { Evidence = File.Exists(output) ? JsonNode.Parse(File.ReadAllText(output))!.AsObject() : null };
}

async Task<List<string>> VerifyAsync(JsonNode evidence, string draft, CancellationToken token)
{
    var directory = NewRunDirectory(new Scenario());
    File.WriteAllText(Path.Combine(directory, "evidence.json"), evidence.ToJsonString());
    File.WriteAllText(Path.Combine(directory, "draft.md"), draft);
    var run = await RunToolAsync(["verify", Path.Combine(directory, "evidence.json"), Path.Combine(directory, "draft.md")], directory, token: token);
    if (run.Code == 0) return run.Output.Trim() == "Release source verification passed" ? [] : throw new Failure($"verify passed with stdout: {run.Output}");
    if (run.Code != 1 || run.Output.Trim().Length == 0) throw new Failure($"verify exited {run.Code}: {run.Output} {run.Error}");
    return [.. run.Output.Trim().Split('\n')];
}

async Task MustVerifyAsync(JsonNode evidence, string draft, CancellationToken token)
{
    var errors = await VerifyAsync(evidence, draft, token);
    Must(errors.Count == 0, $"verification failed: {string.Join(" | ", errors)}");
}

async Task MustRejectAsync(JsonNode evidence, string draft, CancellationToken token) =>
    Must((await VerifyAsync(evidence, draft, token)).Count > 0, $"verification passed for:\n{draft}");

string NewRunDirectory(Scenario scenario)
{
    var directory = Path.Combine(root, "run-" + Interlocked.Increment(ref runs));
    Directory.CreateDirectory(Path.Combine(directory, "calls"));
    File.WriteAllText(Path.Combine(directory, "routes.json"), scenario.ToRoutes().ToJsonString());
    return directory;
}

async Task<Run> RunToolAsync(string[] arguments, string directory, bool noGitHub = false, CancellationToken token = default)
{
    var startInfo = Git.CreateStartInfo(dotnet, directory, [app, "collect-release-evidence", .. arguments]);
    startInfo.Environment["PATH"] = noGitHub ? noGh : shim + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH");
    startInfo.Environment["DOTNET_ROOT"] = dotnetRoot;
    startInfo.Environment["RELEASE_TEST_STATE"] = directory;
    var result = await Git.RunProcessAsync(startInfo, token);
    var calls = Directory.EnumerateFiles(Path.Combine(directory, "calls"))
        .Select(file => JsonSerializer.Deserialize<string[]>(File.ReadAllText(file))!).ToList();
    return new Run(directory, result.Code, result.Output, result.Error, calls, null);
}

static JsonObject Commit(string sha, string? login = "service[bot]", string message = "Service update") => Program.CommitOf(sha, login, message);

static JsonObject UserCommit(string sha, string login, string message = "Improve runner", long? id = null) => Program.UserCommitOf(sha, login, message, id);

/// <summary>A commit whose author address belongs to no GitHub account.</summary>
static JsonObject UnlinkedCommit(string sha, string name, string email)
{
    var commit = Program.CommitOf(sha, null);
    commit["commit"]!["author"] = new JsonObject { ["name"] = name, ["email"] = email };
    return commit;
}

/// <summary>One GraphQL page listing commit authors by name and login (null for no account).</summary>
static JsonNode Authors(params (string Name, string? Login)[] actors) => AuthorsWithId([.. actors.Select(actor => (actor.Name, "recorded@example.com", actor.Login, (long?)null))]);

static JsonNode AuthorsWithId(params (string Name, string Email, string? Login, long? Id)[] actors) => new JsonArray(new JsonObject
{
    ["data"] = new JsonObject
    {
        ["repository"] = new JsonObject
        {
            ["object"] = new JsonObject
            {
                ["authors"] = new JsonObject
                {
                    ["totalCount"] = actors.Length,
                    ["nodes"] = new JsonArray([.. actors.Select(actor => (JsonNode)new JsonObject
                    {
                        ["name"] = actor.Name,
                        ["email"] = actor.Email,
                        ["user"] = actor.Login is null ? null : new JsonObject { ["databaseId"] = actor.Id, ["login"] = actor.Login },
                    })]),
                    ["pageInfo"] = new JsonObject { ["hasNextPage"] = false, ["endCursor"] = null },
                },
            },
        },
    },
});

static JsonObject Notes(string? entries = null, string? previous = "v1", string tag = "v2")
{
    entries ??= "* @service[bot] made their first contribution in https://github.com/example/widget/pull/22";
    var request = new JsonObject { ["repository"] = "example/widget", ["tag_name"] = tag };
    if (previous is not null) request["previous_tag_name"] = previous;
    var target = previous is null ? $"commits/{tag}" : $"compare/{previous}...{tag}";
    var section = entries.Length > 0 ? "\n\n## New Contributors\n" + entries : "";
    return new JsonObject
    {
        ["request"] = request,
        ["response"] = new JsonObject { ["body"] = "## What's Changed\n\n* Service update" + section + "\n\n**Full Changelog**: https://github.com/example/widget/" + target },
    };
}

static JsonObject WithBody(string? body)
{
    var notes = Notes();
    notes["response"]!["body"] = body;
    return notes;
}

static string Draft(JsonNode e, string? summary = null)
{
    summary ??= "This release improves contributor-complete verification for automated service updates.\n\n"
        + "- **Contributor attribution** now keeps every verified PR contributor on the shared source line,\n"
        + "- **Draft verification** rejects incomplete sources and malformed release-summary structure.";
    var target = e["previous"] is null ? "commits/v2" : "compare/v1...v2";
    return "## What's Changed\n\n" + summary + "\n\nSources:\n\n" + string.Join("\n", Sources(e)) + "\n\n**Full Changelog**: https://github.com/example/widget/" + target;
}

static string WithNewcomers(JsonNode e) => Draft(e).Replace("\n\n**Full Changelog**:",
    "\n\n## New Contributors\n\n" + string.Join("\n", Newcomers(e)) + "\n\n**Full Changelog**:");

static JsonNode J(string json) => JsonNode.Parse(json)!;
static JsonNode Fail(string message) => new JsonObject { ["error"] = message };
static List<string> Strings(JsonNode? node) => node is JsonArray array ? [.. array.Select(item => item!.GetValue<string>())] : [];
static List<string> Sources(JsonNode e) => Strings(e["sources"]);
static List<string> Newcomers(JsonNode e) => Strings(e["new_contributors"]);
static List<string> Issues(JsonNode e) => Strings(e["issues"]);
static JsonNode DeterminationOf(JsonNode e, string login) => e["contributor_determinations"]!.AsArray().Single(item => item!["login"]!.GetValue<string>() == login)!;
static string Status(JsonNode e, string login) => DeterminationOf(e, login)["determination"]!.GetValue<string>();
static bool Complete(JsonNode e) => e["complete"]!.GetValue<bool>();
static void MustComplete(JsonNode e, string context = "") => Must(Complete(e), $"{context} incomplete: {e["issues"]}");
static void Must(bool condition, string message)
{
    if (!condition) throw new Failure(message);
}

internal sealed class Failure(string message) : Exception(message);

internal sealed record Run(string Directory, int Code, string Output, string Error, List<string[]> Calls, JsonObject? Evidence)
{
    /// <summary>The REST endpoints that were read, in no particular order.</summary>
    public int HistoryQueries => Calls.Count(call => call.Any(argument => argument.Contains("associatedPullRequests")));

    /// <summary>The numbers that each query for pull request contents asked for, the largest query first.</summary>
    public List<int[]> PullRequestQueries => [.. Calls.Select(call => call.SelectMany(argument => Regex.Matches(argument, @"p(\d+):pullRequest\(")).Select(match => int.Parse(match.Groups[1].Value)).ToArray())
        .Where(numbers => numbers.Length > 0).OrderByDescending(numbers => numbers.Length)];

    public List<string[]> AuthorQueries => [.. Calls.Where(call => call.Any(argument => argument.Contains("authors(first:")))];

    public List<string> Endpoints => [.. Calls.Where(call => call is ["api", "--method", "GET", ..]).Select(call => call[^1])];
}

/// <summary>The fixture of the former Python test: one squash-merged PR with three original commits across two pages.</summary>
internal sealed class Scenario
{
    public const string Prefix = "repos/example/widget";

    public JsonObject Pr { get; } = (JsonObject)JsonNode.Parse("""
        {"number":22,"title":"Service update","user":{"login":"service[bot]"},"html_url":"https://github.com/example/widget/pull/22","merged_at":"today",
         "merge_commit_sha":"squash","base":{"repo":{"full_name":"example/widget"}},"commits":3,"changed_files":1,"body":"Only dependencies"}
        """)!;

    /// <summary>Keys that start with '/' are under <see cref="Prefix"/>; "users/..." and "graphql:&lt;sha&gt;" are as written.</summary>
    public Dictionary<string, JsonNode?> Routes { get; } = new(StringComparer.Ordinal);

    public Dictionary<string, int> Delays { get; } = new(StringComparer.Ordinal);

    public Scenario()
    {
        Routes["/commits/v1"] = JsonNode.Parse("""[{"sha":"base"}]""");
        Routes["/commits/v2"] = JsonNode.Parse("""[{"sha":"head"}]""");
        Routes["/compare/base...head?per_page=100"] = new JsonArray(new JsonObject
        {
            ["total_commits"] = 1,
            ["commits"] = new JsonArray(Program.CommitOf("squash")),
            ["files"] = JsonNode.Parse("""[{"filename":"CONTRIBUTING.md","patch":"+New workflow"}]"""),
        });
        Routes["/commits/squash/pulls?per_page=100"] = JsonNode.Parse("""[[{"number":22}]]""");
        Routes["/pulls/22"] = new JsonArray(Pr);
        Routes["/pulls/22/commits?per_page=100"] = new JsonArray(new JsonArray(Program.CommitOf("a")), new JsonArray(Program.CommitOf("b", "automation"), Program.CommitOf("c", "human")));
        Routes["/pulls/22/files?per_page=100"] = JsonNode.Parse("""[[{"filename":"CONTRIBUTING.md","patch":"+New workflow"}]]""");
        PriorRoutes();
    }

    /// <summary>The original commits of the release's pull request.</summary>
    public void CurrentCommits(params JsonObject[] commits) => LargePull(22, "squash", commits);

    /// <summary>The number of a pull request in the prior history, which skips the release's own.</summary>
    public static int PriorNumber(int index) => index < 21 ? index + 1 : index + 2;

    /// <summary>Squash-merged pull requests as the prior history, oldest first; each squash commit is <c>base-N</c>, the last one <c>base</c>.</summary>
    public void PriorPulls(params JsonObject[][] pulls)
    {
        string Squash(int index) => index == pulls.Length - 1 ? "base" : $"base-{index + 1}";
        PriorRoutes([.. pulls.Select((_, index) => Program.CommitOf(Squash(index), "maintainer"))]);
        for (var index = 0; index < pulls.Length; index++)
        {
            Routes[$"/commits/{Squash(index)}/pulls?per_page=100"] = JsonNode.Parse($"[[{{\"number\":{PriorNumber(index)}}}]]");
            LargePull(PriorNumber(index), Squash(index), pulls[index]);
        }
    }

    /// <summary>
    /// A pull request as GitHub serves it. The listing holds only the newest 250 commits. The comparison with the base branch at
    /// the merge holds all of them, and the one with the older base the pull request records picks up commits of the base branch.
    /// </summary>
    private void LargePull(int number, string squash, JsonObject[] commits)
    {
        static JsonArray Pages(IEnumerable<JsonObject> items) => new([.. items.Chunk(100).Select(page => (JsonNode)new JsonArray([.. page.Select(commit => commit.DeepClone())]))]);
        static JsonArray Comparison(IReadOnlyCollection<JsonObject> items) => new([.. Pages(items).Select(page => (JsonNode)new JsonObject { ["total_commits"] = items.Count, ["commits"] = page!.DeepClone() })]);
        for (var index = 1; index < commits.Length; index++) commits[index]["parents"]![0]!["sha"] = commits[index - 1]["sha"]!.DeepClone();
        var pull = number == 22 ? Pr : PrCopy(number, squash, commits.Length);
        pull["commits"] = commits.Length;
        pull["base"]!["sha"] = $"stale-{number}";
        pull["head"] = new JsonObject { ["sha"] = commits[^1]["sha"]!.DeepClone() };
        if (number != 22) Routes[$"/pulls/{number}"] = new JsonArray(pull);
        Routes[$"/pulls/{number}/commits?per_page=100"] = Pages(commits.TakeLast(250));
        Routes[ComparisonOf(squash, commits)] = Comparison(commits);
        Routes[$"/compare/stale-{number}...{commits[^1]["sha"]}?per_page=100"] = Comparison([Program.UserCommitOf("main-1", "bystander"), .. commits.Skip(1)]);
    }

    public static string ComparisonOf(string squash, JsonObject[] commits) => $"/compare/parent-of-{squash}...{commits[^1]["sha"]}?per_page=100";

    public JsonObject PrCopy(int number, string mergeCommit, int commits)
    {
        var copy = (JsonObject)Pr.DeepClone();
        copy["number"] = number;
        copy["merge_commit_sha"] = mergeCommit;
        copy["commits"] = commits;
        copy["html_url"] = $"https://github.com/example/widget/pull/{number}";
        return copy;
    }

    public void InitialRoutes()
    {
        Routes["/commits/v2"] = JsonNode.Parse("""[{"sha":"squash","commit":{"tree":{"sha":"tree"}}}]""");
        Routes["/commits?sha=squash&per_page=100"] = new JsonArray(new JsonArray(Program.CommitOf("squash")), new JsonArray(Program.CommitOf("root", "founder")));
        Routes["/git/trees/tree?recursive=1"] = JsonNode.Parse("""
            [{"truncated":false,"tree":[{"path":"src","type":"tree"},{"path":"src/app.py","type":"blob"},{"path":"vendor","type":"commit"}]}]
            """);
        Routes["/commits/root/pulls?per_page=100"] = JsonNode.Parse("[[]]");
    }

    public void PriorRoutes(JsonObject[]? commits = null)
    {
        commits ??= [Program.CommitOf("base", "maintainer")];
        Routes["/commits/base"] = JsonNode.Parse("""[{"sha":"base","commit":{"tree":{"sha":"old-tree"}}}]""");
        Routes["/commits?sha=base&per_page=100"] = new JsonArray(new JsonArray([.. Enumerable.Reverse(commits)]));
        Routes["/git/trees/old-tree?recursive=1"] = JsonNode.Parse("""[{"truncated":false,"tree":[]}]""");
        foreach (var commit in commits) Routes[$"/commits/{commit["sha"]}/pulls?per_page=100"] = JsonNode.Parse("[[]]");
    }

    public void PriorSquashRoutes()
    {
        PriorRoutes();
        Routes["/commits/base/pulls?per_page=100"] = JsonNode.Parse("""[[{"number":9}]]""");
        Routes["/pulls/9"] = new JsonArray(PrCopy(9, "base", 1));
        Routes["/pulls/9/commits?per_page=100"] = new JsonArray(new JsonArray(Program.UserCommitOf("old-original", "returning")));
        Routes["/pulls/9/files?per_page=100"] = JsonNode.Parse("""[[{"filename":"old.py"}]]""");
        Routes["/pulls/22/commits?per_page=100"]![0]![0] = Program.UserCommitOf("a", "returning");
        Routes["/pulls/22/commits?per_page=100"]![1]![0] = Program.UserCommitOf("b", "new-user");
    }

    public JsonObject ToRoutes()
    {
        var routes = new JsonObject();
        foreach (var (key, value) in Routes)
        {
            var route = value is JsonObject failure && failure.ContainsKey("error") ? (JsonObject)failure.DeepClone() : new JsonObject { ["pages"] = value?.DeepClone() };
            if (Delays.TryGetValue(key, out var delay)) route["delay_ms"] = delay;
            routes[key.StartsWith('/') ? Prefix + key : key] = route;
        }
        return routes;
    }
}

internal static partial class Program
{
    public static JsonObject CommitOf(string sha, string? login = "service[bot]", string message = "Service update") => new()
    {
        ["sha"] = sha,
        ["author"] = login is null ? null : new JsonObject { ["login"] = login },
        ["html_url"] = $"https://github.com/example/widget/commit/{sha}",
        ["commit"] = new JsonObject { ["message"] = message, ["author"] = new JsonObject { ["name"] = "Recorded Name" } },
        ["parents"] = new JsonArray(new JsonObject { ["sha"] = "parent-of-" + sha }),
    };

    public static JsonObject UserCommitOf(string sha, string login, string message = "Improve runner", long? id = null)
    {
        var commit = CommitOf(sha, login, message);
        commit["author"]!["type"] = "User";
        if (id is not null) commit["author"]!["id"] = id;
        return commit;
    }
}

/// <summary>Answers gh calls from the run's routes.json and records each call as its own file.</summary>
internal static class FakeGitHub
{
    public static int Run(string[] args)
    {
        var state = Environment.GetEnvironmentVariable("RELEASE_TEST_STATE")!;
        File.WriteAllText(Path.Combine(state, "calls", Guid.NewGuid().ToString("N") + ".json"), JsonSerializer.Serialize(args));
        string key;
        if (args is ["api", "--method", "GET", "--paginate", "--slurp", var endpoint]) key = endpoint;
        else if (args is ["api", "graphql", ..]) return CommitLists(args, JsonNode.Parse(File.ReadAllText(Path.Combine(state, "routes.json")))!.AsObject());
        else
        {
            Console.Error.WriteLine($"unexpected gh call: {string.Join(' ', args)}");
            return 2;
        }

        var routes = JsonNode.Parse(File.ReadAllText(Path.Combine(state, "routes.json")))!.AsObject();
        if (routes[key] is not JsonObject route)
        {
            Console.Error.WriteLine($"gh: Not Found (HTTP 404) for {key}");
            return 1;
        }
        if (route["delay_ms"] is { } delay) Thread.Sleep(delay.GetValue<int>());
        if (route["error"] is { } error)
        {
            Console.Error.WriteLine(error.GetValue<string>());
            return 1;
        }
        Console.Out.Write(route["pages"]!.ToJsonString());
        return 0;
    }

    /// <summary>
    /// Answers a query for the contents of several pull requests from the routes of the REST endpoints that report the same.
    /// GitHub fails the whole query when one of them cannot be read. The route <c>graphql:pulls</c> makes every such query fail.
    /// </summary>
    private static int PullRequests(string[] args, JsonObject routes)
    {
        var repository = new JsonObject();
        foreach (Match match in args.SelectMany(arg => Regex.Matches(arg, @"p(\d+):pullRequest\(")))
        {
            var number = match.Groups[1].Value;
            var (detail, listing) = (routes[$"{Scenario.Prefix}/pulls/{number}"], routes[$"{Scenario.Prefix}/pulls/{number}/commits?per_page=100"]);
            if (new[] { routes["graphql:pulls"], detail, listing }.FirstOrDefault(route => route?["error"] is not null) is { } failed || detail is null || listing is null)
            {
                Console.Error.WriteLine((routes["graphql:pulls"] ?? detail ?? listing)?["error"]?.GetValue<string>() ?? $"gh: Could not resolve to a PullRequest with the number of {number}.");
                return 1;
            }
            var pr = detail["pages"]![0]!;
            var commits = listing["pages"]!.AsArray().SelectMany(page => page!.AsArray()).ToList();
            var total = pr["commits"]!.GetValue<int>();
            var opener = pr["user"]?["login"]?.GetValue<string>();
            repository["p" + number] = new JsonObject
            {
                ["number"] = int.Parse(number),
                ["title"] = pr["title"]?.DeepClone(),
                ["url"] = pr["html_url"]?.DeepClone(),
                ["mergedAt"] = pr["merged_at"]?.DeepClone(),
                ["headRefOid"] = pr["head"]?["sha"]?.DeepClone() ?? "head-of-" + number,
                ["mergeCommit"] = pr["merge_commit_sha"] is { } merge ? new JsonObject { ["oid"] = merge.DeepClone() } : null,
                ["baseRepository"] = new JsonObject { ["nameWithOwner"] = pr["base"]!["repo"]!["full_name"]!.DeepClone() },
                ["author"] = opener is null or "ghost" ? null : new JsonObject
                {
                    ["__typename"] = opener.EndsWith("[bot]") ? "Bot" : "User",
                    ["login"] = opener.Replace("[bot]", string.Empty),
                    ["databaseId"] = pr["user"]!["id"]?.DeepClone(),
                },
                ["commits"] = new JsonObject
                {
                    ["totalCount"] = total,
                    ["pageInfo"] = new JsonObject { ["hasNextPage"] = total > 100 },
                    ["nodes"] = new JsonArray([.. commits.Take(100).Select(commit => (JsonNode)new JsonObject
                    {
                        ["commit"] = new JsonObject
                        {
                            ["oid"] = commit!["sha"]!.DeepClone(),
                            ["url"] = commit["html_url"]?.DeepClone(),
                            ["message"] = commit["commit"]!["message"]!.DeepClone(),
                            ["author"] = new JsonObject
                            {
                                ["name"] = commit["commit"]!["author"]?["name"]?.DeepClone(),
                                ["email"] = commit["commit"]!["author"]?["email"]?.DeepClone(),
                                ["user"] = commit["author"] is { } user && user["rest_only"] is null ? new JsonObject { ["login"] = user["login"]!.DeepClone(), ["databaseId"] = user["id"]?.DeepClone() } : null,
                            },
                        },
                    })]),
                },
            };
            // A field that the REST answer lacks is one that this answer lacks too.
            if (!pr.AsObject().ContainsKey("merged_at")) repository["p" + number]!.AsObject().Remove("mergedAt");
        }
        Console.Out.Write(new JsonObject { ["data"] = new JsonObject { ["repository"] = repository } }.ToJsonString());
        return 0;
    }

    /// <summary>
    /// Answers a query for one list per commit, which names each commit in a variable s0, s1, ...: authors come from the
    /// <c>graphql:&lt;sha&gt;</c> routes, associated pull requests from the routes of the REST endpoint that reports the same.
    /// </summary>
    private static int CommitLists(string[] args, JsonObject routes)
    {
        if (args.Any(arg => arg.Contains(":pullRequest("))) return PullRequests(args, routes);

        JsonObject? Route(string sha)
        {
            if (!args.Any(arg => arg.Contains("associatedPullRequests"))) return routes["graphql:" + sha] as JsonObject;
            if (routes[$"{Scenario.Prefix}/commits/{sha}/pulls?per_page=100"] is not JsonObject route || route["error"] is not null) return routes[$"{Scenario.Prefix}/commits/{sha}/pulls?per_page=100"] as JsonObject;
            var nodes = new JsonArray([.. route["pages"]!.AsArray().SelectMany(page => page!.AsArray()).Select(pr => pr!.DeepClone())]);
            var list = new JsonObject { ["totalCount"] = nodes.Count, ["nodes"] = nodes, ["pageInfo"] = new JsonObject { ["hasNextPage"] = false, ["endCursor"] = null } };
            return new JsonObject { ["pages"] = new JsonArray(new JsonObject { ["data"] = new JsonObject { ["repository"] = new JsonObject { ["object"] = new JsonObject { ["associatedPullRequests"] = list } } } }) };
        }

        var shas = args.Where(arg => arg.Length > 2 && arg[0] == 's' && char.IsAsciiDigit(arg[1]) && arg.Contains('=')).Select(arg => arg[(arg.IndexOf('=') + 1)..]).ToArray();
        var answers = shas.Select(sha => Route(sha) ?? new JsonObject { ["error"] = $"gh: no list route for {sha}" }).ToArray();
        if (answers.FirstOrDefault(answer => answer["error"] is not null) is { } failed)
        {
            Console.Error.WriteLine(failed["error"]!.GetValue<string>());
            return 1;
        }

        if (args.Contains("--slurp"))
        {
            var pages = (JsonArray)answers.Single()["pages"]!.DeepClone();
            foreach (var page in pages)
            {
                if (page!["data"]?["repository"] is JsonObject repository) repository["c0"] = repository["object"]!.DeepClone();
            }
            Console.Out.Write(pages.ToJsonString());
            return 0;
        }
        var commits = new JsonObject();
        for (var index = 0; index < answers.Length; index++) commits[$"c{index}"] = answers[index]["pages"]![0]!["data"]!["repository"]!["object"]!.DeepClone();
        Console.Out.Write(new JsonObject { ["data"] = new JsonObject { ["repository"] = commits } }.ToJsonString());
        return 0;
    }
}
