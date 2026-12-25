using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Agentic.Tooling.Execution;
using Codebelt.Agentic.Cli.GitRemoteRelease;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests.Skills;

/// <summary>
/// Deterministic in-process unit tests for <see cref="ReleaseEvidence"/> and <see cref="ContributorDiscovery"/>,
/// plus representative out-of-process CLI, transport, observability, and timeout integration tests for
/// <c>collect-release-evidence</c>.
/// </summary>
public sealed class GitRemoteReleaseTest(ITestOutputHelper output) : Test(output)
{
    private static readonly string DotnetExecutable = ExecutableResolver.Resolve(OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");

    [Fact]
    public async Task CollectAndVerify_ShouldExpandSquashPagesAndRejectTamperedSources()
    {
        var e = await CollectInProcessAsync(new ReleaseScenario(), "v1", "v2");

        AssertComplete(e);
        Assert.Equal(["* Service update by @service[bot], @automation and @human in https://github.com/example/widget/pull/22"], Sources(e));
        Assert.Equal(3, e["pull_requests"]![0]!["commits"]!.AsArray().Count);
        Assert.Contains("New workflow", e["files"]![0]!["patch"]!.GetValue<string>(), StringComparison.Ordinal);

        var draft = Draft(e);
        Assert.Empty(ReleaseEvidence.Verify(e, draft));
        Assert.NotEmpty(ReleaseEvidence.Verify(e, draft.Replace(", @automation and @human", string.Empty, StringComparison.Ordinal)));
        Assert.NotEmpty(ReleaseEvidence.Verify(e, draft.Replace("Sources:", "Sources:\n" + Sources(e)[0], StringComparison.Ordinal)));
        Assert.NotEmpty(ReleaseEvidence.Verify(e, draft.Replace("Sources:", "Sources:\n- Extra source by @someone", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task NewContributors_ShouldRenderDeduplicateCaseAndValidateGeneratedNotes()
    {
        var e = await CollectInProcessAsync(new ReleaseScenario(), "v1", "v2", Notes());
        AssertComplete(e);
        Assert.Equal(["* **@service[bot]** made their first contribution in [#22](https://github.com/example/widget/pull/22)."], Newcomers(e));
        Assert.Empty(ReleaseEvidence.Verify(e, WithNewcomers(e)));
        Assert.NotEmpty(ReleaseEvidence.Verify(e, Draft(e)));

        var dupNotes = Notes();
        dupNotes["response"]!["body"] = dupNotes["response"]!["body"]!.GetValue<string>().Replace("\n\n**Full Changelog**:",
            "\n* @SERVICE[bot] made their first contribution in https://github.com/example/widget/pull/22\n\n**Full Changelog**:", StringComparison.Ordinal);
        var deduped = await CollectInProcessAsync(new ReleaseScenario(), "v1", "v2", dupNotes);
        AssertComplete(deduped);
        Assert.Single(Newcomers(deduped));
        Assert.Contains("@service[bot]", Newcomers(deduped)[0], StringComparison.Ordinal);

        var originalCommitNewcomer = await CollectInProcessAsync(new ReleaseScenario(), "v1", "v2",
            Notes("* @HUMAN made their first contribution in https://github.com/example/widget/pull/22"));
        AssertComplete(originalCommitNewcomer);
        Assert.Contains("@human", Newcomers(originalCommitNewcomer)[0], StringComparison.Ordinal);
    }

    [Fact]
    public async Task MalformedOrMismatchedGeneratedNotes_ShouldFailClosed()
    {
        var narrower = Notes(string.Empty, previous: "v1.5");
        narrower["request"]!["previous_tag_name"] = "v1";
        var otherRepo = Notes(string.Empty);
        otherRepo["request"]!["repository"] = "other/widget";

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
            narrower,
            Notes(string.Empty, previous: "v1.5"),
            Notes(string.Empty, tag: "v3"),
            Notes(string.Empty, previous: null),
            WithBody("## What's Changed\n* Update"),
            otherRepo,
            Notes(string.Empty)["response"]!.DeepClone(),
        ];

        foreach (var notes in variants)
        {
            var e = await CollectInProcessAsync(new ReleaseScenario(), "v1", "v2", notes);
            Assert.False(Complete(e), $"expected incomplete for {notes.ToJsonString()}");
            Assert.NotEmpty(ReleaseEvidence.Verify(e, Draft(e)));
        }
    }

    [Fact]
    public async Task NoNewcomersOrEmptyGeneratedSection_ShouldOmitSectionUnlessNewUserExists()
    {
        foreach (var notes in new JsonNode?[] { null, Notes(string.Empty) })
        {
            var e = await CollectInProcessAsync(new ReleaseScenario(), "v1", "v2", notes);
            AssertComplete(e);
            Assert.Empty(Newcomers(e));
            Assert.Empty(ReleaseEvidence.Verify(e, Draft(e)));
            Assert.NotEmpty(ReleaseEvidence.Verify(e, Draft(e).Replace("\n\n**Full Changelog**:", "\n\n## New Contributors\n\n**Full Changelog**:", StringComparison.Ordinal)));
        }

        var s = new ReleaseScenario();
        s.Pr["user"]!["type"] = "User";
        s.Pr["user"]!["login"] = "new-user";
        s.PriorRoutes();
        var withNewUser = await CollectInProcessAsync(s, "v1", "v2", Notes(string.Empty));
        AssertComplete(withNewUser);
        Assert.Single(Newcomers(withNewUser));
        Assert.Contains("@new-user", Newcomers(withNewUser)[0], StringComparison.Ordinal);
    }

    [Fact]
    public async Task InitialRelease_ShouldCollectHistoryUseCommitsLinkAndFailClosedOnMissingOrTruncatedTree()
    {
        var s = new ReleaseScenario();
        s.InitialRoutes();
        s.Pr["user"]!["type"] = "User";
        s.Routes["/pulls/22/commits?per_page=100"]![0]![0] = UserCommit("a", "aicia-bot");
        s.Routes["/pulls/22/commits?per_page=100"]![1]![1]!["author"]!["type"] = "Bot";
        var (e, trace) = await CollectWithTraceAsync(s, null, "v2", Notes(previous: null));

        AssertComplete(e);
        Assert.Equal(["root", "squash"], e["commits"]!.AsArray().Select(c => c!["sha"]!.GetValue<string>()));
        Assert.Equal(["src/app.py", "vendor"], Strings(e["files_without_patch"]));
        Assert.DoesNotContain(trace.Endpoints, ep => ep.Contains("/compare/", StringComparison.Ordinal));
        Assert.Equal(
            [
                "* **@service[bot]** made their first contribution in [#22](https://github.com/example/widget/pull/22).",
                "* **@aicia-bot** made their first contribution in [#22](https://github.com/example/widget/pull/22).",
            ],
            Newcomers(e));
        Assert.Contains("@human", Sources(e)[^1], StringComparison.Ordinal);
        var draft = WithNewcomers(e);
        Assert.EndsWith("**Full Changelog**: https://github.com/example/widget/commits/v2", draft, StringComparison.Ordinal);
        Assert.Empty(ReleaseEvidence.Verify(e, draft));
        Assert.NotEmpty(ReleaseEvidence.Verify(e, draft.Replace("commits/v2", "compare/v1...v2", StringComparison.Ordinal)));

        // Direct commit newcomer gets commit link.
        var direct = new ReleaseScenario();
        direct.InitialRoutes();
        direct.Routes["/commits?sha=squash&per_page=100"]![1]![0] = UserCommit("root", "founder");
        var directE = await CollectInProcessAsync(direct, null, "v2");
        AssertComplete(directE);
        Assert.Equal(["* **@founder** made their first contribution in [root](https://github.com/example/widget/commit/root)."], Newcomers(directE));
        Assert.Empty(ReleaseEvidence.Verify(directE, WithNewcomers(directE)));

        // Truncated/missing tree and empty history fail closed.
        var truncated = new ReleaseScenario();
        truncated.InitialRoutes();
        truncated.Routes["/git/trees/tree?recursive=1"]![0]!["truncated"] = true;
        Assert.False(Complete(await CollectInProcessAsync(truncated, null, "v2")));

        truncated.Routes["/git/trees/tree?recursive=1"] = Fail("HTTP 403");
        Assert.False(Complete(await CollectInProcessAsync(truncated, null, "v2")));

        var emptyHistory = new ReleaseScenario();
        emptyHistory.InitialRoutes();
        emptyHistory.Routes["/commits?sha=squash&per_page=100"] = J("[[]]");
        var emptyE = await CollectInProcessAsync(emptyHistory, null, "v2");
        Assert.False(Complete(emptyE));
        Assert.Contains(Issues(emptyE), issue => issue.Contains("resolved current commit", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("truncated tree")]
    [InlineData("denied tree")]
    [InlineData("missing tree metadata")]
    [InlineData("denied PR files")]
    [InlineData("capped PR files")]
    public async Task PriorFilesAndTrees_ShouldNotBeNewcomerPrerequisites(string failure)
    {
        var s = new ReleaseScenario();
        s.PriorSquashRoutes();
        switch (failure)
        {
            case "truncated tree": s.Routes["/git/trees/old-tree?recursive=1"]![0]!["truncated"] = true; break;
            case "denied tree": s.Routes["/git/trees/old-tree?recursive=1"] = Fail("HTTP 403 old tree"); break;
            case "missing tree metadata": s.Routes["/commits/base"] = J("""[{"sha":"base"}]"""); break;
            case "denied PR files": s.Routes["/pulls/9/files?per_page=100"] = Fail("HTTP 403 old files"); break;
            default: s.Routes["/pulls/9"]![0]!["changed_files"] = 3001; break;
        }

        var (e, trace) = await CollectWithTraceAsync(s, "v1", "v2");
        AssertComplete(e);
        Assert.Equal(["* **@new-user** made their first contribution in [#22](https://github.com/example/widget/pull/22)."], Newcomers(e));
        Assert.Empty(ReleaseEvidence.Verify(e, WithNewcomers(e)));
        Assert.DoesNotContain(trace.Endpoints, ep => ep.Contains("/git/trees/", StringComparison.Ordinal));
        Assert.DoesNotContain(ReleaseScenario.Prefix + "/pulls/9/files?per_page=100", trace.Endpoints);
        Assert.Contains(ReleaseScenario.Prefix + "/pulls/22/files?per_page=100", trace.Endpoints);

        var history = e["contributor_history"]!;
        Assert.True(history["history_only"]?.GetValue<bool>());
        Assert.Contains(ReleaseEvidence.Verify(history, Draft(history)), err => err.Contains("Contributor history alone", StringComparison.Ordinal));
    }

    [Fact]
    public async Task PriorHistoryFailuresAndCoAuthors_ShouldFailClosedWhenIncomplete()
    {
        // Returning commit author & prior squash author are not new.
        var returningDirect = new ReleaseScenario();
        returningDirect.PriorRoutes([UserCommit("base", "AICIA-BOT")]);
        returningDirect.Routes["/pulls/22/commits?per_page=100"]![0]![0] = UserCommit("a", "aicia-bot");
        var eDirect = await CollectInProcessAsync(returningDirect, "v1", "v2");
        AssertComplete(eDirect);
        Assert.Empty(Newcomers(eDirect));

        var returningSquash = new ReleaseScenario();
        returningSquash.PriorRoutes();
        returningSquash.Routes["/commits/base/pulls?per_page=100"] = J("""[[{"number":9}]]""");
        returningSquash.Routes["/pulls/9"] = new JsonArray(returningSquash.PrCopy(9, "base", 1));
        returningSquash.Routes["/pulls/9/commits?per_page=100"] = new JsonArray(new JsonArray(UserCommit("old-original", "aicia-bot")));
        returningSquash.Routes["/pulls/9/files?per_page=100"] = J("""[[{"filename":"old.py"}]]""");
        returningSquash.Routes["/pulls/22/commits?per_page=100"]![0]![0] = UserCommit("a", "aicia-bot");
        var eSquash = await CollectInProcessAsync(returningSquash, "v1", "v2");
        AssertComplete(eSquash);
        Assert.Empty(Newcomers(eSquash));
        Assert.Equal("old-original", DeterminationOf(eSquash, "aicia-bot")["prior_contribution"]!["commit"]!.GetValue<string>());

        // Prior co-authors checked in history-only mode.
        foreach (var failMapping in new[] { false, true })
        {
            var s = new ReleaseScenario();
            s.PriorSquashRoutes();
            s.Routes["/pulls/9/commits?per_page=100"] = new JsonArray(new JsonArray(Commit("old-original", "helper", "Improve runner\n\nCo-authored-by: Returning <returning@example.com>")));
            s.Routes["graphql:old-original"] = failMapping ? Fail("HTTP 403 historical co-author mapping") : Authors(("Returning", "returning"));
            s.Routes["users/returning"] = J("""[{"login":"returning","type":"User"}]""");
            var e = await CollectInProcessAsync(s, "v1", "v2");
            Assert.Equal(!failMapping, Complete(e));
        }

        // Prior commit/membership/history failures fail closed.
        foreach (var failure in new[] { "missing original commit", "failed association", "ambiguous membership", "failed commits" })
        {
            var s = new ReleaseScenario();
            s.PriorSquashRoutes();
            if (failure == "missing original commit") s.Routes["/pulls/9"]![0]!["commits"] = 2;
            else if (failure == "failed association") s.Routes["/commits/base/pulls?per_page=100"] = Fail("HTTP 403 associations");
            else if (failure == "ambiguous membership") s.Routes["/pulls/9"]![0]!["merge_commit_sha"] = "unreachable";
            else s.Routes["/commits?sha=base&per_page=100"] = Fail("HTTP 403");

            var e = await CollectInProcessAsync(s, "v1", "v2");
            Assert.False(Complete(e));
            Assert.Empty(Newcomers(e));
            Assert.Contains(Issues(e), i => i.Contains("Prior contributor history is incomplete", StringComparison.Ordinal));
        }

        // Current release file inventory is still required.
        var missingFiles = new ReleaseScenario();
        missingFiles.PriorSquashRoutes();
        missingFiles.Routes["/pulls/22/files?per_page=100"] = Fail("HTTP 403 current files");
        var missingFilesE = await CollectInProcessAsync(missingFiles, "v1", "v2");
        Assert.False(Complete(missingFilesE));
        Assert.NotEmpty(ReleaseEvidence.Verify(missingFilesE, Draft(missingFilesE)));
    }

    [Fact]
    public async Task CoAuthors_ShouldKeepVerifiedUsersDropBotsAndFailClosedOnLookupErrors()
    {
        var s = new ReleaseScenario();
        s.InitialRoutes();
        var first = s.Routes["/pulls/22/commits?per_page=100"]![0]![0]!["commit"]!;
        first["message"] = first["message"]!.GetValue<string>()
            + "\n\nCo-authored-by: Misleading Name <co@example.com>"
            + "\nCo-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
            + "\nCo-authored-by: Claude <noreply@anthropic.com>"
            + "\nCo-authored-by: Freebuff <noreply@freebuff.dev>"
            + "\nCo-authored-by: Migrated <migrated@example.com>";
        s.Routes["graphql:a"] = Authors(("Misleading Name", "coauthor-bot"), ("Copilot", "Copilot"), ("Claude", null), ("Freebuff", null), ("Migrated", "migrated"));
        s.Routes["users/coauthor-bot"] = J("""[{"login":"coauthor-bot","type":"User"}]""");
        s.Routes["users/Copilot"] = J("""[{"login":"Copilot","type":"Bot"}]""");
        s.Routes["users/migrated"] = J("""[{"login":"migrated","type":"Mannequin"}]""");

        var e = await CollectInProcessAsync(s, null, "v2");
        AssertComplete(e);
        var last = Sources(e)[^1];
        Assert.Contains("@service[bot]", last, StringComparison.Ordinal);
        Assert.Contains("@coauthor-bot", last, StringComparison.Ordinal);
        foreach (var dropped in new[] { "Copilot", "Claude", "Freebuff", "Migrated", "migrated", "Misleading Name" })
        {
            Assert.DoesNotContain(dropped, last, StringComparison.Ordinal);
        }

        Assert.Single(Newcomers(e));
        Assert.Contains("@coauthor-bot", Newcomers(e)[0], StringComparison.Ordinal);

        // 404 is unmapped, not incomplete; 403 fails closed.
        var notFound = new ReleaseScenario();
        notFound.PriorRoutes();
        notFound.Routes["/pulls/22/commits?per_page=100"]![0]![0]!["commit"]!["message"] = "Service update\n\nCo-authored-by: Copilot <x@example.com>\nCo-authored-by: Human <human@example.com>";
        notFound.Routes["graphql:a"] = Authors(("Copilot", "Copilot"), ("Human", "human"));
        notFound.Routes["users/Copilot"] = Fail("gh: Not Found (HTTP 404)");
        notFound.Routes["users/human"] = J("""[{"login":"human","type":"User"}]""");
        var nfE = await CollectInProcessAsync(notFound, "v1", "v2");
        AssertComplete(nfE);
        Assert.Null(nfE["pull_requests"]![0]!["commits"]![0]!["github_authors"]![0]!["user"]);

        notFound.Routes["users/human"] = Fail("users/human: gh: HTTP 403");
        var errE = await CollectInProcessAsync(notFound, "v1", "v2");
        Assert.False(Complete(errE));
        Assert.Contains(Issues(errE), i => i.Contains("co-author identities", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Verify_ShouldEnforceSummaryStructureAlertsAndNewContributorSectionRules()
    {
        var e = await CollectInProcessAsync(new ReleaseScenario(), "v1", "v2", Notes());
        var draft = WithNewcomers(e);
        Assert.Empty(ReleaseEvidence.Verify(e, draft));

        // Bold paragraph regression & em-dash rejection.
        var boldErrors = ReleaseEvidence.Verify(e, Draft(e,
            "**Team catalog matching precision** — The API now matches exact team components.\n\n"
            + "**Enhanced test coverage** — Comprehensive fixtures."));
        foreach (var expected in new[] { "This release ", "Bold-leading prose paragraphs", "dash bullet", "Unicode em dash" })
        {
            Assert.Contains(boldErrors, err => err.Contains(expected, StringComparison.Ordinal));
        }

        // Missing bullets, label punctuation, plain blockquote, unsupported alert, missing prose, bullet punctuation.
        Assert.Contains(ReleaseEvidence.Verify(e, Draft(e, "This release improves verification.")), err => err.Contains("dash bullet", StringComparison.Ordinal));
        Assert.Contains(ReleaseEvidence.Verify(e, Draft(e, "This release improves verification.\n\n- **Attribution**: keeps contributors.")), err => err.Contains("label punctuation", StringComparison.Ordinal));
        const string validLead = "This release improves verification.\n\n- **Attribution** keeps every verified PR contributor on the shared source line.\n\n";
        Assert.Contains(ReleaseEvidence.Verify(e, Draft(e, validLead + "> Just a blockquote.")), err => err.Contains("Plain blockquotes are not allowed", StringComparison.Ordinal));
        Assert.Contains(ReleaseEvidence.Verify(e, Draft(e, validLead + "> [!OTHER]\n> Unsupported.")), err => err.Contains("supported alert markers", StringComparison.Ordinal));
        Assert.Empty(ReleaseEvidence.Verify(e, WithNewcomers(e).Replace(
            "- **Draft verification** rejects incomplete sources and malformed release-summary structure.",
            "- **Draft verification** rejects incomplete sources and malformed release-summary structure.\n\n> [!NOTE]\n> A supported alert.", StringComparison.Ordinal)));
        Assert.Contains(ReleaseEvidence.Verify(e, Draft(e, "This release improves verification.\n\n- **Attribution** .")), err => err.Contains("explanatory prose", StringComparison.Ordinal));
        Assert.Contains(ReleaseEvidence.Verify(e, Draft(e, "This release improves verification.\n\n- **A** first bullet.\n- **B** second bullet.")),
            err => err.Contains("Each non-final release-highlight bullet must end with a comma", StringComparison.Ordinal));
        Assert.Contains(ReleaseEvidence.Verify(e, Draft(e, "This release improves verification.\n\n- **A** only bullet,")),
            err => err.Contains("The final release-highlight bullet must end with a period", StringComparison.Ordinal));

        // New contributor section duplicates, wrong position, fabrication, em-dash.
        var section = "## New Contributors\n\n" + string.Join('\n', Newcomers(e));
        foreach (var invalid in new[]
        {
            draft.Replace(section, section + "\n" + section, StringComparison.Ordinal),
            draft.Replace(section + "\n\n", string.Empty, StringComparison.Ordinal).Replace("Sources:", section + "\n\nSources:", StringComparison.Ordinal),
            draft.Replace("@service[bot]**", "@invented**", StringComparison.Ordinal),
            draft.Replace("[#22]", "[#99]", StringComparison.Ordinal),
            draft.Replace("made their", "made — their", StringComparison.Ordinal),
            draft + "\n" + section,
        })
        {
            Assert.NotEmpty(ReleaseEvidence.Verify(e, invalid));
        }

        // Source title with em dash still verifies; compare release rejects initial commits link.
        var emDashTitle = new ReleaseScenario();
        emDashTitle.Pr["title"] = "Service — update";
        var emE = await CollectInProcessAsync(emDashTitle, "v1", "v2");
        AssertComplete(emE);
        Assert.Empty(ReleaseEvidence.Verify(emE, Draft(emE)));
        Assert.NotEmpty(ReleaseEvidence.Verify(emE, Draft(emE).Replace("compare/v1...v2", "commits/v2", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Collect_ShouldEnforceCapsPaginationAssociationsAndOpenPrRules()
    {
        // Failed association fails closed; empty association allows direct commit.
        var failedAssoc = new ReleaseScenario();
        failedAssoc.Routes["/commits/squash/pulls?per_page=100"] = Fail("HTTP 403");
        var faE = await CollectInProcessAsync(failedAssoc, "v1", "v2");
        Assert.False(Complete(faE));
        Assert.Empty(Sources(faE));

        var directCommit = new ReleaseScenario();
        directCommit.Routes["/commits/squash/pulls?per_page=100"] = J("[[]]");
        var dcE = await CollectInProcessAsync(directCommit, "v1", "v2");
        AssertComplete(dcE);
        Assert.Contains("/commit/squash", Sources(dcE)[0], StringComparison.Ordinal);

        // Caps fail closed.
        foreach (var field in new[] { "commits", "changed_files" })
        {
            var s = new ReleaseScenario();
            s.Pr[field] = s.Pr[field]!.GetValue<int>() + 1;
            Assert.False(Complete(await CollectInProcessAsync(s, "v1", "v2")));
        }

        var badTotal = new ReleaseScenario();
        badTotal.Routes["/compare/base...head?per_page=100"]![0]!["total_commits"] = 2;
        Assert.False(Complete(await CollectInProcessAsync(badTotal, "v1", "v2")));

        var fileCap = new ReleaseScenario();
        fileCap.Routes["/compare/base...head?per_page=100"]![0]!["files"] = new JsonArray([.. Enumerable.Range(0, 300).Select(i => (JsonNode)new JsonObject { ["filename"] = i.ToString() })]);
        var fcE = await CollectInProcessAsync(fileCap, "v1", "v2");
        Assert.False(Complete(fcE));
        Assert.Contains(Issues(fcE), i => i.Contains("300", StringComparison.Ordinal));

        // Open PR excluded; outside merge commit fails closed.
        var open = new ReleaseScenario();
        open.Pr["merged_at"] = null;
        AssertComplete(await CollectInProcessAsync(open, "v1", "v2"));

        var outside = new ReleaseScenario();
        outside.Pr["merge_commit_sha"] = "outside";
        var outE = await CollectInProcessAsync(outside, "v1", "v2");
        Assert.False(Complete(outE));
        Assert.Empty(Sources(outE));

        // Pagination deduplicates PR and keeps order.
        var (pagE, pagTrace) = await CollectWithTraceAsync(PaginatedScenario(), "v1", "v2");
        AssertComplete(pagE);
        Assert.Equal(2, Sources(pagE).Count);
        Assert.Contains("/commit/direct", Sources(pagE)[0], StringComparison.Ordinal);
        Assert.Single(pagE["pull_requests"]!.AsArray());
        Assert.Equal(1, pagTrace.Endpoints.Count(ep => ep == ReleaseScenario.Prefix + "/pulls/22/commits?per_page=100"));
    }

    [Fact]
    public async Task ContributorDiscovery_ShouldSettleEfficientlyAndRespectAccountIdsAndLargePulls()
    {
        // Returning contributors with reachable commits need 1 history read.
        var s1 = new ReleaseScenario();
        s1.CurrentCommits(UserCommit("a", "alice", id: 1), UserCommit("b", "bob", id: 2));
        s1.PriorRoutes([UserCommit("base-1", "alice", id: 1), UserCommit("base-2", "bob", id: 2), UserCommit("base", "carol", id: 3)]);
        var e1 = await CollectInProcessAsync(s1, "v1", "v2");
        AssertComplete(e1);
        Assert.Empty(Newcomers(e1));
        Assert.Equal("returning", Status(e1, "alice"));
        Assert.Equal("returning", Status(e1, "bob"));
        Assert.Null(e1["contributor_history"]);

        // History stops at newest squash settling everyone (9 prior PRs, alice in PR 7, PR 1 fails if read).
        var s2 = new ReleaseScenario();
        s2.CurrentCommits(UserCommit("a", "alice", id: 1));
        s2.PriorPulls([.. Enumerable.Range(1, 9).Select(n => new[] { UserCommit($"o{n}", n == 7 ? "alice" : "maintainer", id: n == 7 ? 1 : 9) })]);
        s2.Routes["/pulls/1"] = Fail("HTTP 403 an old pull request nobody needs");
        var e2 = await CollectInProcessAsync(s2, "v1", "v2");
        AssertComplete(e2);
        Assert.Equal(7, DeterminationOf(e2, "alice")["prior_contribution"]!["pull_request"]!.GetValue<int>());

        // Historical PRs below, at, and above 250-commit limit + release PR above 250 commits (400).
        foreach (var count in new[] { 249, 250, 251, 400 })
        {
            var commits = Enumerable.Range(1, count).Select(i => UserCommit($"o{i}", i == 1 ? "alice" : "maintainer", id: i == 1 ? 1 : 9)).ToArray();
            var s = new ReleaseScenario();
            s.CurrentCommits(UserCommit("a", "alice", id: 1), UserCommit("b", "bob", id: 2));
            s.PriorPulls(commits);
            var (e, trace) = await CollectWithTraceAsync(s, "v1", "v2");
            AssertComplete(e);
            Assert.Equal("returning", Status(e, "alice"));
            Assert.Equal("new", Status(e, "bob"));
            Assert.Equal(count > 250, trace.Endpoints.Contains(ReleaseScenario.Prefix + ReleaseScenario.ComparisonOf("base", commits)));
        }

        var largeRelease = new ReleaseScenario();
        var relCommits = Enumerable.Range(1, 400).Select(i => Commit($"c{i}", i == 1 ? "oldest" : "human")).ToArray();
        relCommits[149]["parents"]!.AsArray().Add(new JsonObject { ["sha"] = "main-1" });
        largeRelease.CurrentCommits(relCommits);
        var (lrE, lrTrace) = await CollectWithTraceAsync(largeRelease, "v1", "v2");
        AssertComplete(lrE);
        Assert.Equal(400, lrE["pull_requests"]![0]!["commits"]!.AsArray().Count);
        Assert.Contains("by @service[bot], @oldest and @human in", Sources(lrE).Single(), StringComparison.Ordinal);
        Assert.DoesNotContain(lrTrace.Endpoints, ep => ep.Contains("stale-22", StringComparison.Ordinal));

        // Account IDs decide identity, not logins; deleted accounts (ghost) are never called new; noreply IDs rule out others.
        var renamed = new ReleaseScenario();
        renamed.CurrentCommits(UserCommit("a", "alice", id: 1));
        renamed.PriorPulls([UserCommit("o1", "alice-before", id: 1)]);
        Assert.Equal("returning", Status(await CollectInProcessAsync(renamed, "v1", "v2"), "alice"));

        var reused = new ReleaseScenario();
        reused.CurrentCommits(UserCommit("a", "alice", id: 1));
        reused.PriorPulls([UserCommit("o1", "Alice", id: 7)]);
        Assert.Equal("new", Status(await CollectInProcessAsync(reused, "v1", "v2"), "alice"));

        var ghost = new ReleaseScenario();
        ghost.CurrentCommits(UserCommit("a", "ghost", id: 10137), UserCommit("b", "alice", id: 1));
        ghost.PriorPulls([UserCommit("o1", "ghost", id: 10137)]);
        var ghostE = await CollectInProcessAsync(ghost, "v1", "v2");
        AssertComplete(ghostE);
        Assert.Empty(Newcomers(ghostE));
        Assert.Equal("undetermined", Status(ghostE, "alice"));

        foreach (var (id, expected) in new[] { (2L, "new"), (1L, "undetermined") })
        {
            var noreply = new ReleaseScenario();
            noreply.CurrentCommits(UserCommit("a", "alice", id: 1));
            noreply.PriorPulls([UnlinkedCommit("o1", "Someone", $"{id}+someone@users.noreply.github.com")]);
            Assert.Equal(expected, Status(await CollectInProcessAsync(noreply, "v1", "v2"), "alice"));
        }

        // Generated claims conflicting with history fail closed even for bots.
        var botConflict = new ReleaseScenario();
        botConflict.PriorPulls([Commit("o1", "service[bot]")]);
        var bcE = await CollectInProcessAsync(botConflict, "v1", "v2", Notes());
        Assert.False(Complete(bcE));
        Assert.Empty(Newcomers(bcE));
        Assert.Contains(Issues(bcE), i => i.Contains("conflict", StringComparison.Ordinal));

        // Verification rejects tampered newcomer evidence.
        var mixed = new ReleaseScenario();
        mixed.PriorSquashRoutes();
        var mixedE = await CollectInProcessAsync(mixed, "v1", "v2");
        var mixedDraft = WithNewcomers(mixedE);
        Assert.Empty(ReleaseEvidence.Verify(mixedE, mixedDraft));
        foreach (var tamper in new Action<JsonObject>[]
        {
            copy => copy.Remove("contributor_history"),
            copy => copy["contributor_history"]!["complete"] = false,
            copy => DeterminationOf(copy, "new-user")["determination"] = "undetermined",
            copy => DeterminationOf(copy, "returning")["prior_contribution"]!["account"]!["login"] = "someone-else",
        })
        {
            var copy = (JsonObject)mixedE.DeepClone();
            tamper(copy);
            Assert.NotEmpty(ReleaseEvidence.Verify(copy, mixedDraft));
        }

        // Earlier evidence without contributor_determinations remains verifiable.
        var earlier = (JsonObject)mixedE.DeepClone();
        earlier.Remove("contributor_determinations");
        Assert.Empty(ReleaseEvidence.Verify(earlier, mixedDraft));
    }

    [Theory]
    [InlineData("duplicate commit", false, "expected 300 commits, collected 300")]
    [InlineData("missing commit", false, "expected 300 commits, collected 299")]
    [InlineData("missing page", false, "does not end at")]
    [InlineData("other total", false, "another number of commits")]
    [InlineData("other expected count", false, "expected 301 commits, collected 300")]
    [InlineData("unrelated commit among the unlisted", false, "does not descend from")]
    [InlineData("unrelated commit in place of a listed one", false, "does not contain the commits GitHub lists")]
    [InlineData("inaccessible ref", false, "HTTP 404")]
    [InlineData("unreadable listing", false, "HTTP 502 listing")]
    [InlineData("inaccessible ref", true, "HTTP 404")]
    [InlineData("unrelated commit among the unlisted", true, "does not descend from")]
    public async Task DamagedComparison_ShouldFailClosed(string damageName, bool historical, string expectedIssue)
    {
        var commits = Enumerable.Range(1, 300).Select(i => UserCommit($"c{i}", "human", id: 1)).ToArray();
        var s = new ReleaseScenario();
        if (historical)
        {
            s.CurrentCommits(UserCommit("a", "human", id: 1));
            s.PriorPulls(commits);
        }
        else
        {
            s.CurrentCommits(commits);
        }

        var route = ReleaseScenario.ComparisonOf(historical ? "base" : "squash", commits);
        var pull = historical ? s.Routes["/pulls/1"]![0]!.AsObject() : s.Pr;
        JsonArray Page(int index) => s.Routes[route]![index]!["commits"]!.AsArray();
        switch (damageName)
        {
            case "duplicate commit": Page(0)[10] = Page(0)[11]!.DeepClone(); break;
            case "missing commit": Page(0).RemoveAt(0); break;
            case "missing page": s.Routes[route]!.AsArray().RemoveAt(2); break;
            case "other total": s.Routes[route]![1]!["total_commits"] = 299; break;
            case "other expected count": pull["commits"] = 301; break;
            case "unrelated commit among the unlisted": Page(0)[10] = UserCommit("stray", "bystander"); break;
            case "unrelated commit in place of a listed one":
                var stray = UserCommit("stray", "bystander");
                stray["parents"]![0]!["sha"] = "c250";
                Page(2)[50] = stray;
                Page(2)[51]!["parents"]![0]!["sha"] = "stray";
                break;
            case "inaccessible ref": s.Routes[route] = Fail("gh: Not Found (HTTP 404)"); break;
            case "unreadable listing": s.Routes[$"/pulls/{pull["number"]}/commits?per_page=100"] = Fail("HTTP 502 listing"); break;
        }

        var e = await CollectInProcessAsync(s, "v1", "v2");
        Assert.False(Complete(e));
        Assert.Empty(Newcomers(e));
        if (historical)
        {
            Assert.NotEqual("returning", Status(e, "human"));
        }

        Assert.Contains(Issues(e), i => i.Contains(expectedIssue, StringComparison.Ordinal));
    }

    public static TheoryData<string[]> InvalidCliArguments => new()
    {
        new[] { "collect", "example/widget", "v2", "--output", "unused" },
        new[] { "collect", "example/widget", "v1", "v2", "--initial-release", "--output", "unused" },
        new[] { "collect", "example/widget", "v1", "v2" },
        new[] { "collect", "example/widget", "v1", "v2", "--output", "unused", "--max-parallel", "0" },
        new[] { "collect", "example/widget", "v1", "v2", "--output", "unused", "--force" },
        new[] { "publish", "example/widget" },
        new[] { "verify", "only-one-file" },
    };

    [Theory]
    [Trait("Category", "Integration")]
    [MemberData(nameof(InvalidCliArguments))]
    public async Task Cli_ShouldRejectInvalidArgumentsWithExitCode2(string[] arguments)
    {
        using var temp = new TempDirectory();
        var run = await RunCliAsync(arguments, PrepareState(temp.Path, new ReleaseScenario()));

        Assert.Equal(2, run.Code);
        Assert.Empty(run.Stdout.Trim());
        Assert.Empty(run.Calls);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task Cli_ShouldSupportInitialReleaseWithBomNotesUndeterminedDisclosureAndVerify()
    {
        using var temp = new TempDirectory();
        var initial = new ReleaseScenario();
        initial.InitialRoutes();
        var run = await RunCollectCliAsync(temp.File("initial"), initial, null, "v2", Notes(previous: null), byteOrderMark: true);
        Assert.Equal(0, run.Code);
        AssertComplete(run.Evidence!);
        Assert.Single(Newcomers(run.Evidence!));
        Assert.True(JsonNode.Parse(run.Stdout)!["complete"]!.GetValue<bool>());

        // Undetermined contributor disclosure on collect stdout, stderr, and verify stderr.
        var mixed = new ReleaseScenario();
        mixed.CurrentCommits(UserCommit("a", "alice", id: 1), UserCommit("b", "bob", id: 2), UserCommit("c", "carol", id: 3));
        mixed.PriorPulls([UserCommit("o1", "alice", id: 1)], [UnlinkedCommit("o2", "C", "3+c@users.noreply.github.com")]);
        var mixedRun = await RunCollectCliAsync(temp.File("mixed"), mixed, "v1", "v2");
        Assert.Equal(0, mixedRun.Code);
        Assert.Equal(["@carol"], Strings(JsonNode.Parse(mixedRun.Stdout)!["undetermined_contributors"]));
        Assert.Contains("@carol", mixedRun.Stderr, StringComparison.Ordinal);

        var verifyDir = PrepareState(temp.File("verify"), mixed);
        var evPath = Path.Combine(verifyDir, "evidence.json");
        var draftPath = Path.Combine(verifyDir, "draft.md");
        File.WriteAllText(evPath, mixedRun.Evidence!.ToJsonString());
        File.WriteAllText(draftPath, WithNewcomers(mixedRun.Evidence!));
        var verify = await RunCliAsync(["verify", evPath, draftPath], verifyDir);
        Assert.Equal(0, verify.Code);
        Assert.Equal("Release source verification passed", verify.Stdout.Trim());
        Assert.Contains("@carol", verify.Stderr, StringComparison.Ordinal);

        var missingVerify = await RunCliAsync(["verify", Path.Combine(verifyDir, "missing.json"), draftPath], verifyDir);
        Assert.Equal(1, missingVerify.Code);
        Assert.Empty(missingVerify.Stdout.Trim());
        Assert.Contains("missing.json", missingVerify.Stderr, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task Cli_ShouldEmitObservabilityHeartbeatsTimeoutMissingGhAndGuardProgressFile()
    {
        using var temp = new TempDirectory();
        var ok = await RunCollectCliAsync(temp.File("ok"), new ReleaseScenario(), "v1", "v2");
        Assert.Equal(0, ok.Code);
        Assert.Single(ok.Stdout.Trim().Split('\n'));
        foreach (var marker in new[] { "[START]", "[PROGRESS]", "[COMPLETE]" })
        {
            Assert.Contains(marker, ok.Stderr, StringComparison.Ordinal);
        }

        Assert.Equal("succeeded", JsonNode.Parse(File.ReadAllText(Path.Combine(ok.Directory, "progress.json")))!["state"]!.GetValue<string>());

        var quiet = await RunCollectCliAsync(temp.File("quiet"), new ReleaseScenario(), "v1", "v2", extra: ["--quiet"]);
        Assert.Equal(ok.Stdout, quiet.Stdout);
        Assert.DoesNotContain("[START]", quiet.Stderr, StringComparison.Ordinal);
        Assert.Contains("[COMPLETE]", quiet.Stderr, StringComparison.Ordinal);

        var slow = new ReleaseScenario();
        slow.Delays["/compare/base...head?per_page=100"] = 2500;
        var beat = await RunCollectCliAsync(temp.File("beat"), slow, "v1", "v2", extra: ["--heartbeat-seconds", "1"]);
        Assert.Equal(0, beat.Code);
        Assert.Contains("[HEARTBEAT]", beat.Stderr, StringComparison.Ordinal);

        var noBeat = await RunCollectCliAsync(temp.File("nobeat"), slow, "v1", "v2", extra: ["--heartbeat-seconds", "1", "--no-heartbeat"]);
        Assert.Equal(0, noBeat.Code);
        Assert.DoesNotContain("[HEARTBEAT]", noBeat.Stderr, StringComparison.Ordinal);

        var hang = new ReleaseScenario();
        hang.Delays["/pulls/22"] = 20000;
        var clock = Stopwatch.StartNew();
        var timedOut = await RunCollectCliAsync(temp.File("timeout"), hang, "v1", "v2", extra: ["--call-timeout-seconds", "1"]);
        Assert.Equal(1, timedOut.Code);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(12), $"Timeout took too long: {clock.Elapsed}");
        Assert.Contains(Issues(timedOut.Evidence!), i => i.Contains("did not finish within 1 s", StringComparison.Ordinal));

        var missingGh = await RunCollectCliAsync(temp.File("nogh"), new ReleaseScenario(), "v1", "v2", noGitHub: true);
        Assert.Equal(1, missingGh.Code);
        Assert.Contains(Issues(missingGh.Evidence!), i => i.Contains("(gh) was not found on PATH", StringComparison.Ordinal));

        // Parallel and sequential produce identical evidence.
        var seq = await RunCollectCliAsync(temp.File("seq"), PaginatedScenario(), "v1", "v2", extra: ["--max-parallel", "1"]);
        var par = await RunCollectCliAsync(temp.File("par"), PaginatedScenario(), "v1", "v2", extra: ["--max-parallel", "8"]);
        AssertComplete(seq.Evidence!);
        Assert.Equal(seq.Evidence!.ToJsonString(), par.Evidence!.ToJsonString());

        // Progress file overlap and foreign file guards.
        var guardDir = PrepareState(temp.File("guard"), new ReleaseScenario());
        var outFile = Path.Combine(guardDir, "evidence.json");
        var foreign = Path.Combine(guardDir, "foreign.json");
        File.WriteAllText(foreign, """{"mine":true}""");

        var overlap = await RunCliAsync(["collect", "example/widget", "v1", "v2", "--output", outFile, "--progress-file", outFile], guardDir);
        Assert.Equal(2, overlap.Code);
        Assert.Contains("overlaps", overlap.Stderr, StringComparison.OrdinalIgnoreCase);

        var foreignRun = await RunCliAsync(["collect", "example/widget", "v1", "v2", "--output", outFile, "--progress-file", foreign], guardDir);
        Assert.Equal(2, foreignRun.Code);
        Assert.Equal("""{"mine":true}""", File.ReadAllText(foreign));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task Cli_ShouldReadEveryAuthorPageAndFailClosedOnIncompleteAnswers()
    {
        static JsonNode Page(string name, string login, bool more)
        {
            var page = Authors((name, login))[0]!.DeepClone();
            var authors = page["data"]!["repository"]!["object"]!["authors"]!;
            authors["totalCount"] = 2;
            authors["pageInfo"] = new JsonObject { ["hasNextPage"] = more, ["endCursor"] = "next" };
            return page;
        }

        static ReleaseScenario Prepared(JsonNode pages)
        {
            var s = new ReleaseScenario();
            s.Routes["/pulls/22/commits?per_page=100"]![0]![0]!["commit"]!["message"] = "Service update\n\nCo-authored-by: App <app@example.com>";
            s.Routes["graphql:a"] = pages;
            s.Routes["users/author-bot"] = J("""[{"login":"author-bot","type":"User"}]""");
            s.Routes["users/app%5Bbot%5D"] = J("""[{"login":"app[bot]","type":"Bot"}]""");
            return s;
        }

        using var temp = new TempDirectory();
        var run = await RunCollectCliAsync(temp.File("pages"), Prepared(new JsonArray(Page("Author", "author-bot", true), Page("Co Author", "app[bot]", false))), "v1", "v2");
        AssertComplete(run.Evidence!);
        Assert.Equal(["User", "Bot"], run.Evidence!["pull_requests"]![0]!["commits"]![0]!["github_authors"]!.AsArray().Select(actor => actor!["user"]!["type"]!.GetValue<string>()));
        Assert.DoesNotContain("mutation", string.Join(' ', Assert.Single(AuthorQueries(run))), StringComparison.Ordinal);
        Assert.Equal(2, AccountLookups(run));

        (string Name, JsonNode Pages)[] incomplete =
        [
            ("missing-final-page", new JsonArray(Page("Author", "author-bot", true))),
            ("error-reply", J("""[{"errors":[{"message":"denied"}]}]""")),
            ("no-pages", new JsonArray()),
        ];
        foreach (var (name, pages) in incomplete)
        {
            var failed = await RunCollectCliAsync(temp.File(name), Prepared(pages), "v1", "v2");
            Assert.False(Complete(failed.Evidence!), name);
            Assert.Contains("co-author identities", string.Join(';', Issues(failed.Evidence!)), StringComparison.Ordinal);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task Cli_ShouldBatchAuthorQueriesAndLookEachAccountUpOnce()
    {
        var s = new ReleaseScenario();
        var commits = Enumerable.Range(1, 60).Select(index => UserCommit($"c{index}", "human", "Fix\n\nCo-authored-by: Helper <helper@example.com>", id: 1)).ToArray();
        s.CurrentCommits(commits);
        s.PriorRoutes([UserCommit("base-1", "human", id: 1), UserCommit("base", "helper", id: 2)]);
        foreach (var commit in commits)
        {
            var page = Authors(("Human", "human"), ("Helper", "helper"));
            var nodes = page[0]!["data"]!["repository"]!["object"]!["authors"]!["nodes"]!;
            nodes[0]!["user"]!["databaseId"] = 1;
            nodes[1]!["user"]!["databaseId"] = 2;
            s.Routes["graphql:" + commit["sha"]] = page;
        }

        s.Routes["users/helper"] = J("""[{"login":"helper","id":2,"type":"User"}]""");
        using var temp = new TempDirectory();
        var run = await RunCollectCliAsync(temp.File("batched"), s, "v1", "v2");
        AssertComplete(run.Evidence!);
        Assert.Contains("by @service[bot], @human and @helper in", Assert.Single(Sources(run.Evidence!)), StringComparison.Ordinal);
        Assert.Equal(2, AuthorQueries(run).Count);
        Assert.Equal(1, AccountLookups(run));

        // One failed batch leaves the whole read incomplete instead of dropping its co-authors.
        s.Routes["graphql:c60"] = Fail("HTTP 403 batch");
        var failed = await RunCollectCliAsync(temp.File("failed"), s, "v1", "v2");
        Assert.False(Complete(failed.Evidence!));
        Assert.Contains(Issues(failed.Evidence!), issue => issue.Contains("60 commits from c1 co-author identities", StringComparison.Ordinal) && issue.Contains("HTTP 403 batch", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ExpectedCurrentSha_ShouldFailClosedWhenRemoteRefDiffersFromLocalHead()
    {
        const string remoteTip = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        const string localAhead = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";

        var matched = new ReleaseScenario();
        matched.Routes["/commits/v2"] = J($$"""[{"sha":"{{remoteTip}}"}]""");
        matched.Routes[$"/compare/base...{remoteTip}?per_page=100"] = matched.Routes["/compare/base...head?per_page=100"]!.DeepClone();
        var (ok, okTrace) = await CollectWithTraceAsync(matched, "v1", "v2", expectedCurrentSha: remoteTip.ToUpperInvariant());
        AssertComplete(ok);
        Assert.Equal(remoteTip.ToUpperInvariant(), ok["expected_current_sha"]!.GetValue<string>());
        Assert.Empty(ReleaseEvidence.Verify(ok, Draft(ok)));
        Assert.Contains(okTrace.Endpoints, ep => ep.Contains($"/compare/base...{remoteTip}", StringComparison.Ordinal));

        // Published branch name resolves to older remoteTip while checked-out local HEAD is ahead at localAhead.
        var (mismatch, mismatchTrace) = await CollectWithTraceAsync(matched, "v1", "v2", expectedCurrentSha: localAhead);
        Assert.False(Complete(mismatch));
        Assert.Contains(Issues(mismatch), issue => issue.Contains(remoteTip, StringComparison.Ordinal) && issue.Contains(localAhead, StringComparison.Ordinal));
        Assert.DoesNotContain(mismatchTrace.Endpoints, ep => ep.Contains("/compare/", StringComparison.Ordinal));
        Assert.NotEmpty(ReleaseEvidence.Verify(mismatch, Draft(mismatch)));

        // Initial release with expectedCurrentSha mismatch also fails closed.
        var initial = new ReleaseScenario();
        initial.InitialRoutes();
        initial.Routes["/commits/v2"] = new JsonArray(new JsonObject { ["sha"] = remoteTip, ["commit"] = new JsonObject { ["tree"] = new JsonObject { ["sha"] = "tree" } } });
        var initialMismatch = await CollectInProcessAsync(initial, null, "v2", expectedCurrentSha: localAhead);
        Assert.False(Complete(initialMismatch));
        Assert.Contains(Issues(initialMismatch), issue => issue.Contains(remoteTip, StringComparison.Ordinal) && issue.Contains(localAhead, StringComparison.Ordinal));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CliExpectedCurrentSha_ShouldAcceptMatchRejectMismatchAndValidateFormat()
    {
        const string remoteTip = "1111111111111111111111111111111111111111";
        const string localAhead = "2222222222222222222222222222222222222222";
        using var temp = new TempDirectory();
        var s = new ReleaseScenario();
        s.Routes["/commits/feature"] = J($$"""[{"sha":"{{remoteTip}}"}]""");
        s.Routes[$"/compare/base...{remoteTip}?per_page=100"] = s.Routes["/compare/base...head?per_page=100"]!.DeepClone();

        var match = await RunCollectCliAsync(temp.File("match"), s, "v1", "feature", extra: ["--expected-current-sha", remoteTip]);
        Assert.Equal(0, match.Code);
        AssertComplete(match.Evidence!);

        var mismatch = await RunCollectCliAsync(temp.File("mismatch"), s, "v1", "feature", extra: ["--expected-current-sha", localAhead]);
        Assert.Equal(1, mismatch.Code);
        Assert.False(Complete(mismatch.Evidence!));
        Assert.Contains(Issues(mismatch.Evidence!), issue => issue.Contains(remoteTip, StringComparison.Ordinal) && issue.Contains(localAhead, StringComparison.Ordinal));

        var invalid = await RunCollectCliAsync(temp.File("invalid"), s, "v1", "feature", extra: ["--expected-current-sha", "not-a-sha"]);
        Assert.Equal(2, invalid.Code);
        Assert.Contains("40- or 64-character", invalid.Stderr);
    }

    private static List<string[]> AuthorQueries(CliRun run) => [.. run.Calls.Where(call => call.Any(argument => argument.Contains("authors(first:", StringComparison.Ordinal)))];
    private static int AccountLookups(CliRun run) => run.Calls.Count(call => call is ["api", "--method", "GET", ..] && call[^1].StartsWith("users/", StringComparison.Ordinal));

    private static async Task<JsonObject> CollectInProcessAsync(ReleaseScenario scenario, string? previous, string current, JsonNode? notes = null, string? expectedCurrentSha = null) =>
        (await CollectWithTraceAsync(scenario, previous, current, notes, expectedCurrentSha)).Evidence;

    private static async Task<(JsonObject Evidence, InProcessTrace Trace)> CollectWithTraceAsync(ReleaseScenario scenario, string? previous, string current, JsonNode? notes = null, string? expectedCurrentSha = null)
    {
        var trace = new InProcessTrace();
        var routes = scenario.ToRoutes();
        Task<JsonArray> PagesAsync(string endpoint)
        {
            trace.Endpoints.Add(endpoint);
            if (routes[endpoint] is not JsonObject route)
            {
                throw new GitHubReadException($"gh: Not Found (HTTP 404) for {endpoint}");
            }

            if (route["error"] is { } err)
            {
                throw new GitHubReadException(err.GetValue<string>());
            }

            return Task.FromResult((JsonArray)route["pages"]!.DeepClone());
        }

        Task<IReadOnlyDictionary<string, JsonArray>> AuthorsAsync(string _, IReadOnlyList<string> shas)
        {
            var result = new Dictionary<string, JsonArray>(StringComparer.Ordinal);
            foreach (var sha in shas)
            {
                if (routes["graphql:" + sha] is not JsonObject route)
                {
                    throw new GitHubReadException($"gh: no authors route for {sha}");
                }

                if (route["error"] is { } err)
                {
                    throw new GitHubReadException(err.GetValue<string>());
                }

                var nodes = new JsonArray();
                foreach (var page in route["pages"]!.AsArray())
                {
                    foreach (var node in page!["data"]!["repository"]!["object"]!["authors"]!["nodes"]!.AsArray())
                    {
                        nodes.Add(node!.DeepClone());
                    }
                }

                result[sha] = nodes;
            }

            return Task.FromResult<IReadOnlyDictionary<string, JsonArray>>(result);
        }

        Task<IReadOnlyDictionary<string, JsonArray>> PullRequestsAsync(string _, IReadOnlyList<string> shas)
        {
            var result = new Dictionary<string, JsonArray>(StringComparer.Ordinal);
            foreach (var sha in shas)
            {
                var key = $"{ReleaseScenario.Prefix}/commits/{sha}/pulls?per_page=100";
                if (routes[key] is not JsonObject route)
                {
                    throw new GitHubReadException($"gh: no pulls route for {sha}");
                }

                if (route["error"] is { } err)
                {
                    throw new GitHubReadException(err.GetValue<string>());
                }

                var list = new JsonArray();
                foreach (var page in route["pages"]!.AsArray())
                {
                    foreach (var pr in page!.AsArray())
                    {
                        list.Add(pr!.DeepClone());
                    }
                }

                result[sha] = list;
            }

            return Task.FromResult<IReadOnlyDictionary<string, JsonArray>>(result);
        }

        Task<IReadOnlyDictionary<int, PullRequestContent>> ContentsAsync(string _, IReadOnlyList<int> numbers)
        {
            var result = new Dictionary<int, PullRequestContent>();
            foreach (var number in numbers)
            {
                var detail = routes[$"{ReleaseScenario.Prefix}/pulls/{number}"] as JsonObject;
                var listing = routes[$"{ReleaseScenario.Prefix}/pulls/{number}/commits?per_page=100"] as JsonObject;
                if (routes["graphql:pulls"]?["error"] is not null || detail is null || listing is null || detail["error"] is not null || listing["error"] is not null)
                {
                    continue;
                }

                var pr = (JsonObject)detail["pages"]![0]!.DeepClone();
                var commits = listing["pages"]!.AsArray().SelectMany(p => p!.AsArray()).Select(c => (JsonObject)c!.DeepClone()).ToList();
                var total = pr["commits"]!.GetValue<int>();
                var allLinked = total <= 100 && commits.All(c => c["author"] is JsonObject a && a["rest_only"] is null);
                result[number] = new PullRequestContent(pr, allLinked ? commits : null);
            }

            return Task.FromResult<IReadOnlyDictionary<int, PullRequestContent>>(result);
        }

        var source = new GitHubSource(PagesAsync, AuthorsAsync, PullRequestsAsync, ContentsAsync);
        var evidence = await ReleaseEvidence.CollectAsync("example/widget", previous, current, source, notes, expectedCurrentSha);
        return (evidence.ToJson(), trace);
    }

    private static string PrepareState(string directory, ReleaseScenario scenario)
    {
        Directory.CreateDirectory(Path.Combine(directory, "calls"));
        File.WriteAllText(Path.Combine(directory, "routes.json"), scenario.ToRoutes().ToJsonString());
        return directory;
    }

    private static async Task<CliRun> RunCollectCliAsync(
        string directory, ReleaseScenario scenario, string? previous, string current, JsonNode? notes = null,
        string[]? extra = null, bool byteOrderMark = false, bool noGitHub = false)
    {
        PrepareState(directory, scenario);
        var output = Path.Combine(directory, "out", "evidence.json");
        var args = new List<string> { "collect", "example/widget" };
        if (previous is not null) args.Add(previous);
        args.Add(current);
        if (previous is null) args.Add("--initial-release");
        args.AddRange(["--output", output, "--progress-file", Path.Combine(directory, "progress.json")]);
        if (notes is not null)
        {
            var notesPath = Path.Combine(directory, "generated-notes.json");
            File.WriteAllText(notesPath, notes.ToJsonString(), new UTF8Encoding(byteOrderMark));
            args.AddRange(["--generated-notes", notesPath]);
        }

        if (extra is not null) args.AddRange(extra);
        var run = await RunCliAsync([.. args], directory, noGitHub);
        var evidence = File.Exists(output) ? JsonNode.Parse(File.ReadAllText(output))!.AsObject() : null;
        return run with { Evidence = evidence };
    }

    private static async Task<CliRun> RunCliAsync(string[] arguments, string directory, bool noGitHub = false)
    {
        var noGh = Directory.CreateDirectory(Path.Combine(directory, "no-gh")).FullName;
        var fakeGhDir = Path.GetDirectoryName(FakeGitHubExecutable())!;
        var env = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["PATH"] = noGitHub ? noGh : fakeGhDir + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH"),
            ["RELEASE_TEST_STATE"] = directory,
        };
        var result = await SkillScript.RunAsync(DotnetExecutable, [.. AgenticCli.Command("collect-release-evidence"), .. arguments], directory, env, TestContext.Current.CancellationToken);
        var callsDir = Path.Combine(directory, "calls");
        var calls = Directory.Exists(callsDir)
            ? Directory.EnumerateFiles(callsDir).Select(f => JsonSerializer.Deserialize<string[]>(File.ReadAllText(f))!).ToList()
            : [];
        return new CliRun(directory, result.ExitCode ?? -1, result.Stdout, result.Stderr, calls, null);
    }

    private static string FakeGitHubExecutable()
    {
        var output = new DirectoryInfo(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar));
        var path = Path.Combine(output.Parent!.Parent!.Parent!.Parent!.FullName, "Agentic.Tooling.FakeGitHub", "bin", output.Parent.Name, output.Name, OperatingSystem.IsWindows() ? "gh.exe" : "gh");
        return File.Exists(path) ? path : throw new FileNotFoundException("Build Agentic.Tooling.FakeGitHub first.", path);
    }

    private static ReleaseScenario PaginatedScenario()
    {
        var s = new ReleaseScenario();
        var pages = s.Routes["/compare/base...head?per_page=100"]!.AsArray();
        pages[0]!["commits"] = new JsonArray(Commit("direct", "person"));
        pages[0]!["total_commits"] = 3;
        pages.Add(new JsonObject { ["commits"] = new JsonArray(Commit("squash"), Commit("a")) });
        s.Routes["/commits/direct/pulls?per_page=100"] = J("[[]]");
        s.Routes["/commits/a/pulls?per_page=100"] = J("""[[{"number":22}]]""");
        return s;
    }

    private static JsonObject Commit(string sha, string? login = "service[bot]", string message = "Service update") => ReleaseScenario.CommitOf(sha, login, message);
    private static JsonObject UserCommit(string sha, string login, string message = "Improve runner", long? id = null) => ReleaseScenario.UserCommitOf(sha, login, message, id);
    private static JsonObject UnlinkedCommit(string sha, string name, string email)
    {
        var commit = ReleaseScenario.CommitOf(sha, null);
        commit["commit"]!["author"] = new JsonObject { ["name"] = name, ["email"] = email };
        return commit;
    }

    private static JsonNode Authors(params (string Name, string? Login)[] actors) => new JsonArray(new JsonObject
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
                            ["email"] = "recorded@example.com",
                            ["user"] = actor.Login is null ? null : new JsonObject { ["databaseId"] = null, ["login"] = actor.Login },
                        })]),
                        ["pageInfo"] = new JsonObject { ["hasNextPage"] = false, ["endCursor"] = null },
                    },
                },
            },
        },
    });

    private static JsonObject Notes(string? entries = null, string? previous = "v1", string tag = "v2")
    {
        entries ??= "* @service[bot] made their first contribution in https://github.com/example/widget/pull/22";
        var request = new JsonObject { ["repository"] = "example/widget", ["tag_name"] = tag };
        if (previous is not null) request["previous_tag_name"] = previous;
        var target = previous is null ? $"commits/{tag}" : $"compare/{previous}...{tag}";
        var section = entries.Length > 0 ? "\n\n## New Contributors\n" + entries : string.Empty;
        return new JsonObject
        {
            ["request"] = request,
            ["response"] = new JsonObject { ["body"] = "## What's Changed\n\n* Service update" + section + "\n\n**Full Changelog**: https://github.com/example/widget/" + target },
        };
    }

    private static JsonObject WithBody(string? body)
    {
        var notes = Notes();
        notes["response"]!["body"] = body;
        return notes;
    }

    private static string Draft(JsonNode e, string? summary = null)
    {
        summary ??= "This release improves contributor-complete verification for automated service updates.\n\n"
            + "- **Contributor attribution** now keeps every verified PR contributor on the shared source line,\n"
            + "- **Draft verification** rejects incomplete sources and malformed release-summary structure.";
        var target = e["previous"] is null ? "commits/v2" : "compare/v1...v2";
        return "## What's Changed\n\n" + summary + "\n\nSources:\n\n" + string.Join('\n', Sources(e)) + "\n\n**Full Changelog**: https://github.com/example/widget/" + target;
    }

    private static string WithNewcomers(JsonNode e) => Draft(e).Replace("\n\n**Full Changelog**:",
        "\n\n## New Contributors\n\n" + string.Join('\n', Newcomers(e)) + "\n\n**Full Changelog**:", StringComparison.Ordinal);

    private static JsonNode J(string json) => JsonNode.Parse(json)!;
    private static JsonNode Fail(string message) => new JsonObject { ["error"] = message };
    private static List<string> Strings(JsonNode? node) => node is JsonArray array ? [.. array.Select(item => item!.GetValue<string>())] : [];
    private static List<string> Sources(JsonNode e) => Strings(e["sources"]);
    private static List<string> Newcomers(JsonNode e) => Strings(e["new_contributors"]);
    private static List<string> Issues(JsonNode e) => Strings(e["issues"]);
    private static JsonNode DeterminationOf(JsonNode e, string login) => e["contributor_determinations"]!.AsArray().Single(item => item!["login"]!.GetValue<string>() == login)!;
    private static string Status(JsonNode e, string login) => DeterminationOf(e, login)["determination"]!.GetValue<string>();
    private static bool Complete(JsonNode e) => e["complete"]!.GetValue<bool>();
    private static void AssertComplete(JsonNode e) => Assert.True(Complete(e), $"incomplete: {e["issues"]}");

    private sealed class InProcessTrace
    {
        public List<string> Endpoints { get; } = [];
    }

    private sealed record CliRun(string Directory, int Code, string Stdout, string Stderr, List<string[]> Calls, JsonObject? Evidence);

    private sealed class ReleaseScenario
    {
        public const string Prefix = "repos/example/widget";

        public JsonObject Pr { get; } = (JsonObject)JsonNode.Parse("""
            {"number":22,"title":"Service update","user":{"login":"service[bot]"},"html_url":"https://github.com/example/widget/pull/22","merged_at":"today",
             "merge_commit_sha":"squash","base":{"repo":{"full_name":"example/widget"}},"commits":3,"changed_files":1,"body":"Only dependencies"}
            """)!;

        public Dictionary<string, JsonNode?> Routes { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, int> Delays { get; } = new(StringComparer.Ordinal);

        public ReleaseScenario()
        {
            Routes["/commits/v1"] = JsonNode.Parse("""[{"sha":"base"}]""");
            Routes["/commits/v2"] = JsonNode.Parse("""[{"sha":"head"}]""");
            Routes["/compare/base...head?per_page=100"] = new JsonArray(new JsonObject
            {
                ["total_commits"] = 1,
                ["commits"] = new JsonArray(CommitOf("squash")),
                ["files"] = JsonNode.Parse("""[{"filename":"CONTRIBUTING.md","patch":"+New workflow"}]"""),
            });
            Routes["/commits/squash/pulls?per_page=100"] = JsonNode.Parse("""[[{"number":22}]]""");
            Routes["/pulls/22"] = new JsonArray(Pr);
            Routes["/pulls/22/commits?per_page=100"] = new JsonArray(new JsonArray(CommitOf("a")), new JsonArray(CommitOf("b", "automation"), CommitOf("c", "human")));
            Routes["/pulls/22/files?per_page=100"] = JsonNode.Parse("""[[{"filename":"CONTRIBUTING.md","patch":"+New workflow"}]]""");
            PriorRoutes();
        }

        public void CurrentCommits(params JsonObject[] commits) => LargePull(22, "squash", commits);
        public static int PriorNumber(int index) => index < 21 ? index + 1 : index + 2;

        public void PriorPulls(params JsonObject[][] pulls)
        {
            string Squash(int index) => index == pulls.Length - 1 ? "base" : $"base-{index + 1}";
            PriorRoutes([.. pulls.Select((_, index) => CommitOf(Squash(index), "maintainer"))]);
            for (var index = 0; index < pulls.Length; index++)
            {
                Routes[$"/commits/{Squash(index)}/pulls?per_page=100"] = JsonNode.Parse($"[[{{\"number\":{PriorNumber(index)}}}]]");
                LargePull(PriorNumber(index), Squash(index), pulls[index]);
            }
        }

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
            Routes[$"/compare/stale-{number}...{commits[^1]["sha"]}?per_page=100"] = Comparison([UserCommitOf("main-1", "bystander"), .. commits.Skip(1)]);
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
            Routes["/commits?sha=squash&per_page=100"] = new JsonArray(new JsonArray(CommitOf("squash")), new JsonArray(CommitOf("root", "founder")));
            Routes["/git/trees/tree?recursive=1"] = JsonNode.Parse("""[{"truncated":false,"tree":[{"path":"src","type":"tree"},{"path":"src/app.py","type":"blob"},{"path":"vendor","type":"commit"}]}]""");
            Routes["/commits/root/pulls?per_page=100"] = JsonNode.Parse("[[]]");
        }

        public void PriorRoutes(JsonObject[]? commits = null)
        {
            commits ??= [CommitOf("base", "maintainer")];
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
            Routes["/pulls/9/commits?per_page=100"] = new JsonArray(new JsonArray(UserCommitOf("old-original", "returning")));
            Routes["/pulls/9/files?per_page=100"] = JsonNode.Parse("""[[{"filename":"old.py"}]]""");
            Routes["/pulls/22/commits?per_page=100"]![0]![0] = UserCommitOf("a", "returning");
            Routes["/pulls/22/commits?per_page=100"]![1]![0] = UserCommitOf("b", "new-user");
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
}
