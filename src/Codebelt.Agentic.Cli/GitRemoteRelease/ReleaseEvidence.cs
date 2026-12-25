using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Codebelt.Agentic.Cli.GitRemoteRelease;

/// <summary>A GitHub read that failed, for example a non-zero gh exit or an HTTP error.</summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("SonarAnalyzer.CSharp", "S3871:Exception types should be \"public\"", Justification = "Internal CLI domain exception handled within the executable assembly; not part of a public API.")]
internal sealed class GitHubReadException(string message) : Exception(message);

/// <summary>Data that does not have the expected shape or content.</summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("SonarAnalyzer.CSharp", "S3871:Exception types should be \"public\"", Justification = "Internal CLI domain exception handled within the executable assembly; not part of a public API.")]
internal sealed class EvidenceException(string message) : Exception(message);

/// <summary>Reads one REST endpoint and returns every page.</summary>
internal delegate Task<JsonArray> GitHubPages(string endpoint);

/// <summary>Returns one list that GitHub keeps per commit, such as its authors, for many commits at once, keyed by SHA.</summary>
internal delegate Task<IReadOnlyDictionary<string, JsonArray>> CommitLists(string repository, IReadOnlyList<string> shas);

/// <summary>
/// What contributor history needs of a pull request, in the shape of the REST answers for it. <c>Commits</c> is null when they
/// have to be read through REST: the pull request has more than one query returns, or one whose author the query cannot name.
/// </summary>
internal sealed record PullRequestContent(JsonObject Metadata, List<JsonObject>? Commits);

/// <summary>Returns the contents of many pull requests at once, keyed by number. One that could not be read that way is absent.</summary>
internal delegate Task<IReadOnlyDictionary<int, PullRequestContent>> PullRequestContents(string repository, IReadOnlyList<int> numbers);

/// <summary>
/// A read the collector will make later, and the reads that its answer makes certain. A read-ahead starts them early;
/// the collector still consumes every answer in its own order, so the result does not depend on it.
/// </summary>
internal sealed record Ahead(string Endpoint, Func<JsonArray, IEnumerable<Ahead>>? Then = null);

/// <summary>The read-only GitHub access of one run, with the accounts it has already verified, so none is looked up twice.</summary>
internal sealed class GitHubSource(GitHubPages pages, CommitLists authors, CommitLists pullRequests, PullRequestContents contents, Action<IEnumerable<Ahead>>? prefetch = null)
{
    private readonly Dictionary<long, JsonNode> known = [];
    private readonly Dictionary<string, JsonNode?> byLogin = new(StringComparer.OrdinalIgnoreCase);

    public Task<JsonArray> PagesAsync(string endpoint) => pages(endpoint);

    public void Prefetch(IEnumerable<Ahead> reads) => prefetch?.Invoke(reads);

    /// <summary>The numbers of the pull requests associated with each commit, the same ones and in the same order as the REST endpoint for one commit.</summary>
    public async Task<Dictionary<string, List<int>>> PullRequestsAsync(string repository, IReadOnlyList<string> shas) =>
        (await pullRequests(repository, shas)).ToDictionary(entry => entry.Key, entry => entry.Value.Select(pr => pr!["number"]!.GetValue<int>()).ToList(), StringComparer.Ordinal);

    public Task<IReadOnlyDictionary<int, PullRequestContent>> ContentsAsync(string repository, IReadOnlyList<int> numbers) => contents(repository, numbers);

    /// <summary>Remembers an account that another REST answer already carried with its id and type.</summary>
    public void Learn(JsonNode? user)
    {
        if (Account.From(user) is { Id: { } id } && user!["type"] is not null) known.TryAdd(id, user);
    }

    /// <summary>The authors of each commit. An account is resolved through REST, because only REST tells a user from a bot.</summary>
    public async Task<IReadOnlyDictionary<string, JsonArray>> AuthorsAsync(string repository, IReadOnlyList<string> shas)
    {
        var result = await authors(repository, shas);
        Prefetch(result.Values.SelectMany(actors => actors).Select(actor => Account.From(actor?["user"])).OfType<Account>()
            .Where(account => !(account.Id is { } id && known.ContainsKey(id)) && !byLogin.ContainsKey(account.Login)).Select(account => new Ahead(Profile(account))));
        foreach (var sha in shas)
        {
            foreach (var actor in result[sha])
            {
                if (actor?["user"] is not JsonObject { Count: > 0 } mapped) continue;
                var account = Account.From(mapped) ?? throw new EvidenceException($"Commit {sha} authors: a user has no login");
                var user = await AccountAsync(account);
                actor["user"] = user?.DeepClone();
                // GitHub knows whose contribution this is even though REST has no profile for it.
                if (user is null) actor["unverified_account"] = account.ToJson();
            }
        }
        return result;
    }

    private static string Profile(Account account) => "users/" + Uri.EscapeDataString(account.Login);

    /// <summary>The REST user, or null when GitHub has no profile for the login (HTTP 404).</summary>
    private async Task<JsonNode?> AccountAsync(Account account)
    {
        if (account.Id is { } id && known.TryGetValue(id, out var verified)) return verified;
        if (!byLogin.TryGetValue(account.Login, out var user))
        {
            try
            {
                user = (await pages(Profile(account)))[0];
            }
            catch (GitHubReadException error) when (error.Message.Contains("HTTP 404", StringComparison.Ordinal))
            {
                user = null;
            }
            byLogin[account.Login] = user;
        }
        if (Account.From(user) is { } found && !found.Is(account)) throw new EvidenceException($"@{account.Login} names another account than the one GitHub credits");
        return user;
    }
}

/// <summary>One merged pull request that belongs to the release.</summary>
internal sealed record PullRequestItem(int Number, JsonObject Metadata, List<JsonObject> Commits, List<JsonNode?> Files, List<string> Contributors);

/// <summary>Everything collected for one release range. <see cref="ToJson"/> writes it in a stable key order.</summary>
internal sealed class Evidence(string repository, string? previous, string current)
{
    public string Repository { get; } = repository;
    public string? Previous { get; } = previous;
    public string Current { get; } = current;
    public bool Complete { get; set; }
    public List<string> Issues { get; } = [];
    public List<JsonObject> Commits { get; set; } = [];
    public List<PullRequestItem> PullRequests { get; } = [];
    public List<JsonNode?> Files { get; set; } = [];
    public List<string> Sources { get; set; } = [];
    public JsonObject Associations { get; } = [];
    public List<JsonObject> DirectCommits { get; } = [];
    public bool HistoryOnly { get; set; }
    public List<string>? ResolvedRefs { get; set; }
    public string? ExpectedCurrentSha { get; set; }
    public List<string>? FilesWithoutPatch { get; set; }
    public JsonNode? GeneratedNotes { get; set; }
    public bool HasGeneratedNotes { get; set; }
    public List<string>? NewContributors { get; set; }

    /// <summary>The accounts GitHub's generated notes call new, each with its rendered line. They still need prior-history checks.</summary>
    public List<(Account Account, string Line)> GeneratedClaims { get; } = [];

    /// <summary>What was established about each contributor, with the evidence; null when it was not examined.</summary>
    public List<Determination>? Determinations { get; set; }

    /// <summary>The prior history. It is retained only when a contributor could not be settled without reading all of it.</summary>
    public Evidence? ContributorHistory { get; set; }

    public JsonObject ToJson()
    {
        var json = new JsonObject
        {
            ["repository"] = Repository,
            ["previous"] = Previous,
            ["current"] = Current,
            ["complete"] = Complete,
            ["issues"] = Strings(Issues),
            ["commits"] = Nodes(Commits),
            ["pull_requests"] = new JsonArray([.. PullRequests.Select(item => (JsonNode)new JsonObject
            {
                ["number"] = item.Number,
                ["metadata"] = item.Metadata.DeepClone(),
                ["commits"] = Nodes(item.Commits),
                ["files"] = Nodes(item.Files),
                ["contributors"] = Strings(item.Contributors),
            })]),
            ["files"] = Nodes(Files),
            ["sources"] = Strings(Sources),
            ["associations"] = Associations.DeepClone(),
            ["direct_commits"] = Nodes(DirectCommits),
        };
        if (HistoryOnly) json["history_only"] = true;
        if (ResolvedRefs is not null) json["resolved_refs"] = Strings(ResolvedRefs);
        if (ExpectedCurrentSha is not null) json["expected_current_sha"] = ExpectedCurrentSha;
        if (FilesWithoutPatch is not null) json["files_without_patch"] = Strings(FilesWithoutPatch);
        // The same key order as the former Python collector: the generation first, history before a late newcomer list.
        if (HasGeneratedNotes) json["generated_notes"] = GeneratedNotes?.DeepClone();
        if (HasGeneratedNotes && NewContributors is not null) json["new_contributors"] = Strings(NewContributors);
        if (ContributorHistory is not null) json["contributor_history"] = ContributorHistory.ToJson();
        if (!HasGeneratedNotes && NewContributors is not null) json["new_contributors"] = Strings(NewContributors);
        if (Determinations is not null) json["contributor_determinations"] = new JsonArray([.. Determinations.Select(item => (JsonNode)item.ToJson())]);
        return json;

        static JsonArray Strings(IEnumerable<string> values) => new([.. values.Select(value => (JsonNode)value)]);
        static JsonArray Nodes(IEnumerable<JsonNode?> values) => new([.. values.Select(value => value?.DeepClone())]);
    }
}

/// <summary>Release evidence collection and release-note source verification. Process and network access happen only through the delegates.</summary>
internal static class ReleaseEvidence
{
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(2);
    private static readonly Regex SupportedAlertStart = new(@"^> \[!(NOTE|TIP|IMPORTANT|WARNING|CAUTION)\]\z", RegexOptions.CultureInvariant, RegexTimeout);
    private static readonly Regex AnyAlertMarker = new(@"^> \[!([A-Z]+)\]", RegexOptions.CultureInvariant, RegexTimeout);

    /// <summary>Called before each read, with the work that is about to happen. Used for progress output.</summary>
    public static Action<string>? Step { get; set; }

    /// <summary>GitHub lists at most this many commits per pull request. GraphQL reports the true total but stops at the same number.</summary>
    private const int ListedCommitLimit = 250;

    private static readonly Regex FullCommitShaPattern = new(@"^[0-9a-fA-F]{40}(?:[0-9a-fA-F]{24})?\z", RegexOptions.CultureInvariant, RegexTimeout);

    public static bool IsFullCommitSha(string? value) => !string.IsNullOrEmpty(value) && FullCommitShaPattern.IsMatch(value);

    public static Task<Evidence> CollectAsync(string repository, string? previous, string current, GitHubSource gitHub, JsonNode? generatedNotes = null, string? expectedCurrentSha = null) =>
        CollectAsync(repository, previous, current, gitHub, generatedNotes, settled: null, expectedCurrentSha);

    /// <summary>
    /// With <paramref name="settled"/>, reads only the contributor history reachable from <paramref name="current"/>, newest
    /// first, and returns early, with <see cref="Evidence.Complete"/> still false, as soon as it answers true.
    /// </summary>
    private static async Task<Evidence> CollectAsync(string repository, string? previous, string current, GitHubSource gitHub, JsonNode? generatedNotes, Func<Evidence, bool>? settled, string? expectedCurrentSha = null)
    {
        var historyOnly = settled is not null;
        if (!Regex.IsMatch(repository, @"^[\w.-]+/[\w.-]+\z", RegexOptions.None, TimeSpan.FromSeconds(2))) throw new EvidenceException("Repository must be owner/repo");
        var root = $"repos/{repository}";
        var evidence = new Evidence(repository, previous, current) { HistoryOnly = historyOnly, ExpectedCurrentSha = expectedCurrentSha };
        var issues = evidence.Issues;

        async Task<JsonArray?> Read(string endpoint)
        {
            try
            {
                return await gitHub.PagesAsync(endpoint);
            }
            catch (Exception error) when (error is GitHubReadException or EvidenceException or JsonException or IOException or TimeoutException)
            {
                issues.Add(error.Message);
                return null;
            }
        }

        var authorCache = new Dictionary<string, JsonArray?>(StringComparer.Ordinal);
        async Task EnrichAuthors(IReadOnlyCollection<JsonObject> commits)
        {
            foreach (var commit in commits) gitHub.Learn(commit["author"]);
            var credited = commits.Where(commit => Regex.IsMatch(Str(Field(Field(commit, "commit"), "message")), "^Co-authored-by:", RegexOptions.IgnoreCase | RegexOptions.Multiline, TimeSpan.FromSeconds(2))).ToList();
            var unread = credited.Select(commit => Str(Field(commit, "sha"))).Where(sha => !authorCache.ContainsKey(sha)).Distinct(StringComparer.Ordinal).ToList();
            if (unread.Count > 0)
            {
                try
                {
                    Step?.Invoke($"co-author identities of {unread.Count} commits");
                    foreach (var (sha, authors) in await gitHub.AuthorsAsync(repository, unread)) authorCache[sha] = authors;
                }
                catch (Exception error) when (IsDataError(error))
                {
                    issues.Add($"{(unread.Count == 1 ? $"Commit {unread[0]}" : $"{unread.Count} commits from {unread[0]}")} co-author identities: {error.Message}");
                    foreach (var sha in unread) authorCache[sha] = null;
                }
            }
            foreach (var commit in credited)
            {
                if (authorCache[Str(Field(commit, "sha"))] is { } authors) commit["github_authors"] = authors.DeepClone();
            }
        }

        // Resolve once so moving branches cannot change the range during collection.
        var refs = new List<string>();
        JsonArray? pages = null;
        if (historyOnly)
        {
            // The release range already resolved this SHA.
            refs.Add(current);
        }
        else
        {
            string[] references = previous is not null ? [previous, current] : [current];
            string Resolve(string reference) => $"{root}/commits/{Uri.EscapeDataString(reference)}";
            gitHub.Prefetch(references.Select(reference => new Ahead(Resolve(reference))));
            foreach (var reference in references)
            {
                Step?.Invoke($"resolving {reference}");
                pages = await Read(Resolve(reference));
                if (pages is null) return evidence;
                refs.Add(Str(Field(pages[0], "sha")));
            }
        }
        evidence.ResolvedRefs = refs;
        if (!historyOnly && expectedCurrentSha is not null)
        {
            var resolvedCurrent = refs[^1];
            if (!string.Equals(resolvedCurrent, expectedCurrentSha, StringComparison.OrdinalIgnoreCase))
            {
                issues.Add($"Resolved current ref '{current}' ({resolvedCurrent}) does not match expected commit ({expectedCurrentSha}); remote comparison does not cover the requested revision");
                return evidence;
            }
        }

        List<JsonObject> commits;
        if (previous is null)
        {
            // Initial releases include the whole reachable history, oldest first.
            Step?.Invoke("listing the whole history");
            var history = await Read($"{root}/commits?sha={refs[0]}&per_page=100");
            if (history is null) return evidence;
            commits = [.. Flatten(history).Select(AsCommit).Reverse()];
            if (!historyOnly)
            {
                var treeSha = Str(Field(Field(Field(pages![0], "commit"), "tree"), "sha"));
                Step?.Invoke("listing the final tree");
                var tree = await Read($"{root}/git/trees/{treeSha}?recursive=1");
                if (tree is null) return evidence;
                evidence.Files = [.. Items(Field(tree[0], "tree"))
                    .Where(item => Str(Field(item, "type")) is "blob" or "commit")
                    .Select(item => (JsonNode?)new JsonObject { ["filename"] = Str(Field(item, "path")), ["status"] = "added" })];
                if (Truthy(tree[0]?["truncated"])) issues.Add("Initial release tree is truncated; collect the complete final tree through another route");
            }
        }
        else
        {
            Step?.Invoke($"comparing {previous}...{current}");
            pages = await Read($"{root}/compare/{refs[0]}...{refs[1]}?per_page=100");
            if (pages is null) return evidence;
            commits = [.. pages.SelectMany(page => Items(Field(page, "commits"))).Select(AsCommit)];
            if (commits.Count != Int(Field(pages[0], "total_commits"))) issues.Add("Comparison commit count mismatch");
            evidence.Files = [.. Items(Field(pages[0], "files")).Select(file => file?.DeepClone())];
            if (evidence.Files.Count >= 300) issues.Add("Comparison files may be capped at 300; collect the final diff through another route");
        }

        evidence.Commits = commits;
        if (settled?.Invoke(evidence) == true) return evidence;
        await EnrichAuthors(commits);
        if (settled?.Invoke(evidence) == true) return evidence;
        var shas = commits.Select(commit => Str(Field(commit, "sha"))).ToHashSet(StringComparer.Ordinal);
        if (previous is null && !shas.Contains(refs[0])) issues.Add("Initial release history does not include the resolved current commit");
        if (shas.Count != commits.Count) issues.Add("Duplicate commit SHAs");
        evidence.FilesWithoutPatch = [.. evidence.Files.Where(file => file is not JsonObject item || !item.ContainsKey("patch")).Select(file => Str(Field(file, "filename")))];

        // The loop below reads every commit's pull requests, each pull request once, and the commits and files of each one
        // that belongs to the range. All of that is known as soon as the earlier answers arrive, so it can be read ahead.
        Ahead PullRead(int number) => new($"{root}/pulls/{number}", detail => BelongsToRange(detail) ? ContentReads(number, detail[0]) : []);
        IEnumerable<Ahead> PullReads(JsonArray associations) => Flatten(associations).Select(pr => Int(Field(pr, "number"))).Distinct().Select(PullRead);
        IEnumerable<Ahead> ContentReads(int number, JsonNode? pr)
        {
            yield return new(Listing(number));
            if (ExceedsListing(pr)) yield return new(Comparison(pr));
            if (!historyOnly) yield return new($"{root}/pulls/{number}/files?per_page=100");
        }
        bool BelongsToRange(JsonArray detail) => detail.Count > 0 && detail[0] is JsonObject pr && Truthy(Field(pr, "merged_at"))
            && Str(Field(Field(Field(pr, "base"), "repo"), "full_name")).Equals(repository, StringComparison.OrdinalIgnoreCase)
            && shas.Contains(Text(Field(pr, "merge_commit_sha")) ?? "\0");
        string Listing(int number) => $"{root}/pulls/{number}/commits?per_page=100";
        static bool ExceedsListing(JsonNode? pr) => Int(Field(pr, "commits")) > ListedCommitLimit;
        // What a pull request contributed is what its head reaches and the base branch did not when it was merged. The first parent
        // of the merge commit reaches exactly that base: it is the base for a merge or squash, and a rebased copy on top of it for a
        // rebase. The base recorded in the pull request can be older, when the branch has moved on.
        string Comparison(JsonNode? pr)
        {
            var merge = commits.First(commit => Str(Field(commit, "sha")) == Str(Field(pr, "merge_commit_sha")));
            return $"{root}/compare/{Str(Field(Items(Field(merge, "parents")).FirstOrDefault(), "sha"))}...{Str(Field(Field(pr, "head"), "sha"))}?per_page=100";
        }

        // History is read newest first, in windows that quadruple. The windows alone decide what is read, so the result does not
        // depend on the read-ahead, a recent contributor costs a few reads, and a full traversal still runs in parallel.
        IEnumerable<int[]> Windows()
        {
            if (!historyOnly)
            {
                yield return [.. Enumerable.Range(0, commits.Count)];
                yield break;
            }
            for (int end = commits.Count, size = 1; end > 0; end -= size, size *= 4)
            {
                yield return [.. Enumerable.Range(Math.Max(0, end - size), Math.Min(size, end)).Reverse()];
            }
        }

        var details = new Dictionary<int, JsonObject?>();
        var listings = new Dictionary<int, List<JsonObject>>();
        var covered = new HashSet<string>(StringComparer.Ordinal);
        var unresolved = new HashSet<string>(StringComparer.Ordinal);
        var firstPosition = new Dictionary<int, int>();
        var deferredReview = new List<(string Sha, List<int> Numbers)>();
        var deferredFetchFailed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var commit in commits) evidence.Associations[Str(Field(commit, "sha"))] = null;
        // GitHub lists only the newest commits of a large pull request. The comparison supplies all of them, and the listing, which
        // is GitHub's own statement of membership, and the ancestry of the head have to agree with it: a matching count proves little.
        async Task<(List<JsonObject> Commits, bool Valid)> ComparedCommits(int number, JsonObject pr, int expected, List<JsonObject> listed)
        {
            var answer = await Read(Comparison(pr)) ?? [];
            var compared = answer.SelectMany(page => Items(Field(page, "commits"))).Select(AsCommit).ToList();
            var members = compared.Select(commit => Str(Field(commit, "sha"))).ToHashSet(StringComparer.Ordinal);
            var parents = compared.SelectMany(commit => Items(Field(commit, "parents"))).Select(parent => Str(Field(parent, "sha"))).ToHashSet(StringComparer.Ordinal);
            var head = Str(Field(Field(pr, "head"), "sha"));
            parents.Add(head);
            string? problem = null;
            if (answer.Any(page => Int(Field(page, "total_commits")) != expected))
            {
                problem = "reports another number of commits";
            }
            else if (compared.Count == 0 || Str(Field(compared[^1], "sha")) != head)
            {
                problem = "does not end at the pull request's head";
            }
            else if (!members.IsSubsetOf(parents))
            {
                problem = "contains commits that the pull request's head does not descend from";
            }
            else if (listed.Count < ListedCommitLimit || !listed.All(commit => members.Contains(Str(Field(commit, "sha")))))
            {
                problem = "does not contain the commits GitHub lists for the pull request";
            }
            if (problem is not null) issues.Add($"PR #{number}: the comparison that replaces GitHub's {ListedCommitLimit}-commit listing {problem}");
            return (compared, problem is null);
        }

        async Task<Dictionary<string, List<int>>> HistoricalAssociations(string[] window)
        {
            try
            {
                Step?.Invoke($"prior contributor history, pull requests of {window.Length} commits");
                return await gitHub.PullRequestsAsync(repository, window);
            }
            catch (Exception error) when (IsDataError(error))
            {
                issues.Add($"Pull requests of {window.Length} commits from {window[0]}: {error.Message}");
                return [];
            }
        }
        async Task<List<int>?> Associations(string sha) =>
            await Read($"{root}/commits/{sha}/pulls?per_page=100") is { } answer ? [.. Flatten(answer).Select(pr => Int(Field(pr, "number")))] : null;

        foreach (var window in Windows())
        {
            string[] windowShas = [.. window.Select(position => Str(Field(commits[position], "sha")))];
            var history = historyOnly ? await HistoricalAssociations(windowShas) : null;
            if (history is null)
            {
                gitHub.Prefetch(windowShas.Select(sha => new Ahead($"{root}/commits/{sha}/pulls?per_page=100", PullReads)));
            }
            else
            {
                // History needs little of each pull request, so many share one query. Whatever that query cannot supply is read
                // one by one below: the commits of some pull requests, or everything when the query itself failed.
                int[] wanted = [.. windowShas.SelectMany(sha => history.GetValueOrDefault(sha) ?? []).Distinct().Where(number => !details.ContainsKey(number))];
                if (wanted.Length > 0) Step?.Invoke($"prior contributor history, {wanted.Length} pull requests");
                var contents = wanted.Length > 0 ? await gitHub.ContentsAsync(repository, wanted) : new Dictionary<int, PullRequestContent>();
                foreach (var (number, content) in contents)
                {
                    details[number] = content.Metadata;
                    if (content.Commits is not null) listings[number] = content.Commits;
                }
                gitHub.Prefetch(wanted.Where(number => !listings.ContainsKey(number)).SelectMany(IEnumerable<Ahead> (number) =>
                {
                    if (!contents.TryGetValue(number, out var content)) return [PullRead(number)];
                    return BelongsToRange([content.Metadata.DeepClone()]) ? ContentReads(number, content.Metadata) : [];
                }));
            }
            var expanded = new List<(int Number, JsonObject Metadata, List<JsonObject> Commits, List<JsonNode?> Files)>();
            foreach (var position in window)
            {
                var sha = Str(Field(commits[position], "sha"));
                Step?.Invoke($"{(historyOnly ? "prior contributor history, " : string.Empty)}commit {position + 1}/{commits.Count} ({Short(sha)})");
                var associated = history is null ? await Associations(sha) : history.GetValueOrDefault(sha);
                if (associated is null)
                {
                    unresolved.Add(sha);
                    continue;
                }
                evidence.Associations[sha] = new JsonArray([.. associated.Select(number => (JsonNode)number)]);
                var pendingReview = new List<int>();
                var pendingFetchFailed = false;
                foreach (var number in associated.Order())
                {
                    if (!details.TryGetValue(number, out var pr))
                    {
                        var detail = await Read($"{root}/pulls/{number}");
                        pr = detail is null || detail.Count == 0 ? null : AsCommit(detail[0]);
                        details[number] = pr;
                    }
                    if (pr is null)
                    {
                        pendingFetchFailed = true;
                        continue;
                    }
                    if (!Truthy(Field(pr, "merged_at")) || !Str(Field(Field(Field(pr, "base"), "repo"), "full_name")).Equals(repository, StringComparison.OrdinalIgnoreCase)) continue;
                    if (!shas.Contains(Text(Field(pr, "merge_commit_sha")) ?? "\0"))
                    {
                        // Do not guess about rebase, partial, or later integration histories. Defer: a later-merged PR outside the
                        // range is simply excluded when another associated PR already covers this commit.
                        pendingReview.Add(number);
                        continue;
                    }
                    covered.Add(sha);
                    var known = firstPosition.TryGetValue(number, out var first);
                    firstPosition[number] = known ? Math.Min(first, position) : position;
                    if (known) continue;
                    Step?.Invoke($"pull request #{number}");
                    var listed = listings.GetValueOrDefault(number) ?? [.. Flatten(await Read(Listing(number)) ?? []).Select(AsCommit)];
                    var expected = Int(Field(pr, "commits"));
                    var (original, valid) = ExceedsListing(pr) ? await ComparedCommits(number, pr, expected, listed) : (listed, true);
                    JsonArray filePages = historyOnly ? [] : await Read($"{root}/pulls/{number}/files?per_page=100") ?? [];
                    var files = Flatten(filePages).Select(file => file?.DeepClone()).ToList();
                    if (original.Count != expected || original.Select(commit => Str(Field(commit, "sha"))).Distinct(StringComparer.Ordinal).Count() != original.Count)
                    {
                        issues.Add($"PR #{number}: expected {expected} commits, collected {original.Count}");
                        valid = false;
                    }
                    // Rejected history cannot establish a prior contribution or cover other commits.
                    if (historyOnly && !valid) continue;
                    covered.UnionWith(original.Select(commit => Str(Field(commit, "sha"))).Where(shas.Contains));
                    if (!historyOnly && (files.Count != Int(Field(pr, "changed_files")) || files.Select(file => Str(Field(file, "filename"))).Distinct(StringComparer.Ordinal).Count() != files.Count))
                    {
                        issues.Add($"PR #{number}: changed-file count mismatch");
                    }
                    expanded.Add((number, pr, original, files));
                }
                // Defer reachability decisions until all commits are processed: a commit covered directly or via another PR's
                // original commits excludes any later-merged outside-range association instead of failing the run.
                if (pendingReview.Count > 0)
                {
                    var index = deferredReview.FindIndex(entry => entry.Sha == sha);
                    if (index < 0) deferredReview.Add((sha, pendingReview));
                    else deferredReview[index].Numbers.AddRange(pendingReview);
                }
                if (pendingFetchFailed) deferredFetchFailed.Add(sha);
            }

            foreach (var item in expanded) gitHub.Learn(Field(item.Metadata, "user"));
            await EnrichAuthors([.. expanded.SelectMany(item => item.Commits)]);
            evidence.PullRequests.AddRange(expanded.Select(item => new PullRequestItem(item.Number, item.Metadata, item.Commits, item.Files,
                Contributors(item.Commits, Str(Field(Field(item.Metadata, "user"), "login"))))));
            if (settled?.Invoke(evidence) == true) return evidence;
        }
        evidence.PullRequests.Sort((left, right) => (firstPosition[left.Number], left.Number).CompareTo((firstPosition[right.Number], right.Number)));
        var sources = evidence.PullRequests.Select(item => (Position: firstPosition[item.Number], item.Number,
            Line: Source(Str(Field(item.Metadata, "title")), Str(Field(item.Metadata, "html_url")), item.Contributors))).ToList();
        foreach (var (sha, numbers) in deferredReview)
        {
            if (covered.Contains(sha)) continue;
            foreach (var number in numbers) issues.Add($"Commit {sha}: PR #{number} integration needs reachability review");
            unresolved.Add(sha);
        }
        foreach (var sha in deferredFetchFailed)
        {
            if (!covered.Contains(sha)) unresolved.Add(sha);
        }
        for (var position = 0; position < commits.Count; position++)
        {
            var commit = commits[position];
            var sha = Str(Field(commit, "sha"));
            if (covered.Contains(sha) || unresolved.Contains(sha)) continue;
            evidence.DirectCommits.Add(commit);
            sources.Add((position, 0, Source(Str(Field(Field(commit, "commit"), "message")), Str(Field(commit, "html_url")), Contributors([commit]))));
        }
        evidence.Sources = [.. sources.OrderBy(source => source.Position).ThenBy(source => source.Number).Select(source => source.Line)];

        if (generatedNotes is not null)
        {
            try
            {
                AddNewContributors(evidence, generatedNotes);
            }
            catch (Exception error) when (IsDataError(error))
            {
                issues.Add("New contributor evidence: " + error.Message);
            }
        }
        if (!historyOnly && issues.Count == 0)
        {
            try
            {
                await DetermineNewContributorsAsync(evidence, gitHub);
            }
            catch (Exception error) when (IsDataError(error))
            {
                issues.Add("New contributor evidence: " + error.Message);
            }
        }
        evidence.Complete = issues.Count == 0;
        return evidence;
    }

    public static List<string> Contributors(IEnumerable<JsonObject> commits, string? opener = null)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(string value)
        {
            if (seen.Add(value)) result.Add(value);
        }

        if (!string.IsNullOrEmpty(opener)) Add("@" + opener);
        foreach (var commit in commits)
        {
            var login = Text(commit["author"]?["login"]);
            Add(!string.IsNullOrEmpty(login) ? "@" + login : Str(Field(Field(Field(commit, "commit"), "author"), "name")));
            foreach (var actor in Items(commit["github_authors"]))
            {
                var user = actor?["user"];
                if (!string.IsNullOrEmpty(Text(user?["login"])) && Text(user?["type"]) == "User") Add("@" + Text(user!["login"]));
            }
        }
        return result;
    }

    public static string Source(string title, string url, IReadOnlyList<string> authors)
    {
        var credit = authors.Count == 1 ? authors[0] : string.Join(", ", authors.Take(authors.Count - 1)) + " and " + authors[^1];
        return $"* {SplitLines(title).FirstOrDefault() ?? string.Empty} by {credit} in {url}";
    }

    /// <summary>Validates first-contribution claims from a saved GitHub generate-notes response against in-range source identities.</summary>
    public static void AddNewContributors(Evidence evidence, JsonNode generatedNotes)
    {
        evidence.GeneratedNotes = generatedNotes;
        evidence.HasGeneratedNotes = true;
        if (generatedNotes is not JsonObject) throw new EvidenceException("Saved generation must be a request and response envelope");
        if (TextOnly(Field(Field(generatedNotes, "response"), "body")) is not { } body) throw new EvidenceException("Generated release notes body must be text");
        CheckGenerationRange(evidence, generatedNotes["request"], body);
        var lines = SplitLines(body);
        var headings = lines.Select((line, index) => (line, index)).Where(entry => entry.line.Trim() == "## New Contributors").Select(entry => entry.index).ToList();
        if (headings.Count > 1) throw new EvidenceException("Duplicate New Contributors sections in generated notes");
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (headings.Count == 1)
        {
            foreach (var line in lines.Skip(headings[0] + 1))
            {
                if (line.StartsWith("## ", StringComparison.Ordinal) || line.StartsWith("**Full Changelog**:", StringComparison.Ordinal)) break;
                if (line.Trim().Length == 0) continue;
                var match = Regex.Match(line, @"^[*-] @([\w\[\]-]+) made their first contribution in (https://github\.com/[^\s]+/pull/\d+)\s*\z", RegexOptions.None, RegexTimeout);
                if (!match.Success) throw new EvidenceException("Unrecognized first-contribution entry: " + line);
                var login = match.Groups[1].Value;
                var url = match.Groups[2].Value;
                var item = evidence.PullRequests.FirstOrDefault(pr => Str(Field(pr.Metadata, "html_url")).Equals(url, StringComparison.OrdinalIgnoreCase));
                var identities = item is null ? [] : new[] { Field(item.Metadata, "user") }.Concat(CommitAccounts(item.Commits)).ToList();
                var account = identities.FirstOrDefault(user => Str(Field(user, "login")).Equals(login, StringComparison.OrdinalIgnoreCase))
                    ?? throw new EvidenceException("First contribution is not a verified in-range PR by that author: " + line);
                if (seen.Add(login))
                {
                    result.Add(ContributorDiscovery.NewcomerLine(Str(Field(account, "login")), $"[#{item!.Number}]({Str(Field(item.Metadata, "html_url"))})"));
                    evidence.GeneratedClaims.Add((Account.From(account)!, result[^1]));
                }
            }
        }
        evidence.NewContributors = result;
    }

    /// <summary>Binds a saved generate-notes response to the exact repository and range being collected.</summary>
    private static void CheckGenerationRange(Evidence evidence, JsonNode? request, string body)
    {
        if (request is not JsonObject) throw new EvidenceException("Saved generation must record its request inputs");
        if (!(request["repository"]?.ToString() ?? string.Empty).Equals(evidence.Repository, StringComparison.OrdinalIgnoreCase))
        {
            throw new EvidenceException("Generation request repository does not match the collected repository");
        }
        var previousTag = request["previous_tag_name"];
        if (evidence.Previous is null ? previousTag is not null : TextOnly(previousTag) != evidence.Previous)
        {
            throw new EvidenceException("Generation request previous_tag_name does not match the collected previous ref");
        }
        if (TextOnly(request["tag_name"]) is not { Length: > 0 } tag) throw new EvidenceException("Generation request must name tag_name");
        var target = TextOnly(request["target_commitish"]);
        if (tag != evidence.Current && (target is null || (target != evidence.Current && target != evidence.ResolvedRefs![^1])))
        {
            throw new EvidenceException("Generation request tag_name or target_commitish does not match the collected current ref");
        }
        var link = evidence.Previous is null ? $"commits/{tag}" : $"compare/{evidence.Previous}...{tag}";
        var expected = $"**Full Changelog**: https://github.com/{evidence.Repository}/{link}";
        var changelog = SplitLines(body).Where(line => line.StartsWith("**Full Changelog**:", StringComparison.Ordinal)).Select(line => line.Trim()).ToList();
        if (changelog.Count != 1 || !changelog[0].Equals(expected, StringComparison.OrdinalIgnoreCase))
        {
            throw new EvidenceException("Generated notes do not describe the requested range: expected " + expected);
        }
    }

    private static IEnumerable<JsonNode?> CommitAccounts(IEnumerable<JsonObject> commits)
    {
        foreach (var commit in commits)
        {
            if (commit["author"] is JsonObject { Count: > 0 } author) yield return author;
            foreach (var actor in Items(commit["github_authors"]))
            {
                var user = actor?["user"];
                if (user is JsonObject { Count: > 0 } && !string.IsNullOrEmpty(Text(user["login"])) && Text(user["type"]) == "User") yield return user;
            }
        }
    }

    /// <summary>Original PR authorship, plus direct commits; never merge-only attribution.</summary>
    private static IEnumerable<(JsonNode? User, string Link)> ContributionAccounts(Evidence evidence)
    {
        foreach (var item in evidence.PullRequests)
        {
            var link = $"[#{item.Number}]({Str(Field(item.Metadata, "html_url"))})";
            yield return (Field(item.Metadata, "user"), link);
            foreach (var user in CommitAccounts(item.Commits)) yield return (user, link);
        }
        foreach (var commit in evidence.DirectCommits)
        {
            var sha = Str(Field(commit, "sha"));
            foreach (var user in CommitAccounts([commit])) yield return (user, $"[{sha[..Math.Min(7, sha.Length)]}]({Str(Field(commit, "html_url"))})");
        }
    }

    /// <summary>
    /// Establishes who is new. One verified prior contribution settles a returning contributor, so reading stops once everyone
    /// is settled; a first contribution is claimed only after the whole prior history was read and leaves no identity open.
    /// </summary>
    private static async Task DetermineNewContributorsAsync(Evidence evidence, GitHubSource gitHub)
    {
        // Claims from generated notes are checked too, whatever the account type: GitHub looks only at who opened pull requests.
        var contributors = new List<(Account Account, string Line)>(evidence.GeneratedClaims);
        foreach (var (user, link) in ContributionAccounts(evidence))
        {
            if (Text(user?["type"]) != "User" || Account.From(user) is not { IsDeleted: false } account) continue;
            if (!contributors.Any(known => known.Account.Is(account))) contributors.Add((account, ContributorDiscovery.NewcomerLine(account.Login, link)));
        }
        if (contributors.Count == 0)
        {
            evidence.Determinations = [];
            return;
        }

        evidence.NewContributors = null;
        var prior = new Contribution?[contributors.Count];
        var exhaustive = evidence.Previous is null;
        if (evidence.Previous is not null)
        {
            // Expand prior squash PRs too: a compare-base commit author alone loses contributors.
            Step?.Invoke("prior contributor history");
            var history = await CollectAsync(evidence.Repository, null, evidence.ResolvedRefs![0], gitHub, null, Settled);
            exhaustive = history.Complete;
            // Ask again, because direct merge commits are recognized only at the end of a full traversal.
            if (!Settled(history)) evidence.ContributorHistory = history;
        }

        var open = evidence.ContributorHistory is { } unsettled ? ContributorDiscovery.UnresolvedIdentities(unsettled) : [];
        evidence.Determinations = [.. contributors.Select((contributor, index) =>
            new Determination(contributor.Account, prior[index], exhaustive, [.. open.Where(identity => identity.CanBe(contributor.Account))]))];
        if (evidence.ContributorHistory is { Complete: false } incomplete) throw new EvidenceException("Prior contributor history is incomplete: " + string.Join("; ", incomplete.Issues));
        evidence.NewContributors = [.. contributors.Where((_, index) => evidence.Determinations[index].Status == Determination.New).Select(contributor => contributor.Line)];
        var refuted = evidence.Determinations.Take(evidence.GeneratedClaims.Count).Where(claim => claim.Prior is not null)
            .Select(claim => $"@{claim.Account.Login} contributed earlier in {claim.Prior!.Url}").ToList();
        if (refuted.Count > 0) throw new EvidenceException("Generated newcomer claims conflict with verified prior contributor history: " + string.Join("; ", refuted) + "; collect again without the generated notes");

        bool Settled(Evidence read)
        {
            for (var index = 0; index < prior.Length; index++) prior[index] ??= ContributorDiscovery.FindPrior(read, contributors[index].Account);
            return prior.All(found => found is not null);
        }
    }

    /// <summary>Checks a release-notes draft against collected evidence. Returns the errors; an empty list means it passed.</summary>
    public static List<string> Verify(JsonNode evidence, string draft)
    {
        var errors = new List<string>();
        if (Truthy(evidence["history_only"])) errors.Add("Contributor history alone cannot verify current release notes; collect full release evidence");
        var issues = Items(Field(evidence, "issues")).Select(issue => Str(issue)).ToList();
        if (!Truthy(Field(evidence, "complete"))) errors.Add("Evidence is incomplete: " + string.Join("; ", issues));
        var lines = SplitLines(draft.Trim());
        var sourcesIndex = lines.IndexOf("Sources:");
        var sourcesCount = lines.Count(line => line == "Sources:");
        List<string> authored;
        if (sourcesCount == 1)
        {
            authored = lines[..sourcesIndex];
            var newcomerIndex = lines.IndexOf("## New Contributors");
            if (newcomerIndex >= 0) authored.AddRange(lines[newcomerIndex..]);
        }
        else
        {
            authored = lines;
        }
        if (authored.Any(line => line.Contains('—'))) errors.Add("Unicode em dash is not allowed in authored release-note prose");
        if (lines.Count == 0 || lines[0] != "## What's Changed") errors.Add("Missing required opening heading");
        if (sourcesCount != 1)
        {
            errors.Add("Expected exactly one Sources section");
        }
        else
        {
            errors.AddRange(VerifySummary(lines));
            var tail = (sourcesIndex + 1 < lines.Count - 1 ? lines[(sourcesIndex + 1)..^1] : []).Where(line => line.Trim().Length > 0).ToList();
            var sources = Items(Field(evidence, "sources")).Select(source => Str(source)).ToList();
            var newcomers = Items(evidence["new_contributors"]).Select(line => Str(line)).ToList();
            var expectedTail = newcomers.Count > 0 ? [.. sources, "## New Contributors", .. newcomers] : sources;
            if (!tail.Take(sources.Count).SequenceEqual(sources)) errors.Add("Sources must match collected source lines, including all contributors, exactly");
            errors.AddRange(ContributorDiscovery.Verify(evidence, newcomers));
            if (!tail.SequenceEqual(expectedTail)) errors.Add("Sources and verified New Contributors must appear exactly once in order before Full Changelog; omit empty or unverified contributor sections");
        }
        var previous = Text(evidence["previous"]);
        var target = previous is not null ? $"compare/{previous}...{Str(Field(evidence, "current"))}" : $"commits/{Str(Field(evidence, "current"))}";
        var expected = $"**Full Changelog**: https://github.com/{Str(Field(evidence, "repository"))}/{target}";
        if (lines.Count == 0 || lines[^1] != expected) errors.Add("Missing final changelog link or content follows it");
        return errors;
    }

    private static List<string> VerifySummary(List<string> lines)
    {
        var errors = new List<string>();
        var sourceIndex = lines.IndexOf("Sources:");
        var section = sourceIndex > 1 ? lines[1..sourceIndex] : [];
        var content = section.Select((line, index) => (line, index)).Where(entry => entry.line.Trim().Length > 0).Select(entry => entry.index).ToList();
        if (content.Count == 0) return ["Missing release summary before Sources"];

        var opening = section[content[0]];
        if (!opening.StartsWith("This release ", StringComparison.Ordinal))
        {
            errors.Add(opening.StartsWith("**", StringComparison.Ordinal)
                ? "Bold-leading prose paragraphs are not allowed; start with 'This release ' and use dash bullets for release highlights"
                : "First non-empty summary line must begin with 'This release '");
        }
        if (content.Count == 1)
        {
            errors.Add("Release summary must include at least one dash bullet after the opening paragraph");
            return errors;
        }

        var firstAfterOpening = content[1];
        if (section[firstAfterOpening].StartsWith("**", StringComparison.Ordinal)) errors.Add("Bold-leading prose paragraphs are not allowed; use dash bullets for release highlights");
        if (!section[firstAfterOpening].StartsWith("- ", StringComparison.Ordinal)) errors.Add("Opening summary paragraph must be followed by release-highlight bullets");

        var bullets = new List<string>();
        var withinAlertBlock = false;
        var alertHasContent = false;
        foreach (var line in section[firstAfterOpening..])
        {
            if (line.Trim().Length == 0) continue;
            if (line.StartsWith("- ", StringComparison.Ordinal))
            {
                if (withinAlertBlock) errors.Add("Release-highlight bullets must appear before any alert blocks");
                else bullets.Add(line.TrimEnd());
                continue;
            }
            if (SupportedAlertStart.IsMatch(line))
            {
                if (withinAlertBlock && !alertHasContent) errors.Add("GitHub alert blocks must be followed by at least one content line");
                withinAlertBlock = true;
                alertHasContent = false;
                continue;
            }
            if (line.StartsWith('>'))
            {
                var marker = AnyAlertMarker.IsMatch(line);
                if (withinAlertBlock)
                {
                    if (marker) errors.Add("GitHub alert blocks must use only supported alert markers on standalone marker lines");
                    else if (line[1..].Trim().Length > 0) alertHasContent = true;
                    continue;
                }
                errors.Add(marker
                    ? "GitHub alert blocks must use only supported alert markers on standalone marker lines"
                    : "Plain blockquotes are not allowed after the release highlights; use supported GitHub alert blocks only");
                continue;
            }
            withinAlertBlock = false;
            errors.Add(line.StartsWith("**", StringComparison.Ordinal)
                ? "Bold-leading prose paragraphs are not allowed; use dash bullets for release highlights"
                : "Only release-highlight bullets and supported GitHub alert blocks may follow the opening paragraph");
        }
        if (withinAlertBlock && !alertHasContent) errors.Add("GitHub alert blocks must be followed by at least one content line");
        if (bullets.Count == 0)
        {
            errors.Add("At least one release-highlight bullet is required before Sources");
            return errors;
        }

        foreach (var bullet in bullets)
        {
            if (Regex.IsMatch(bullet, @"^- \*\*[^*]+\*\*\s*[:—-]", RegexOptions.None, RegexTimeout))
            {
                errors.Add("Release-highlight bullets must continue naturally after the bold lead-in, not with label punctuation");
                break;
            }
            var match = Regex.Match(bullet, @"^- \*\*[^*]+\*\*\s+(.+)$", RegexOptions.None, RegexTimeout);
            if (!match.Success)
            {
                errors.Add("Release-highlight bullets must use a bold lead-in followed by natural sentence prose");
                break;
            }
            if (!Regex.IsMatch(match.Groups[1].Value, @"[\w`]", RegexOptions.None, TimeSpan.FromSeconds(2)))
            {
                errors.Add("Release-highlight bullets must include explanatory prose after the bold lead-in");
                break;
            }
        }
        if (bullets[..^1].Any(bullet => !bullet.EndsWith(','))) errors.Add("Each non-final release-highlight bullet must end with a comma");
        if (!bullets[^1].EndsWith('.')) errors.Add("The final release-highlight bullet must end with a period");
        return errors;
    }

    /// <summary>Splits text the way Python's str.splitlines does: every line break kind, and no empty last line.</summary>
    public static List<string> SplitLines(string text)
    {
        var lines = new List<string>();
        var start = 0;
        var index = 0;
        while (index < text.Length)
        {
            var character = text[index];
            if (character is not ('\n' or '\r' or '\v' or '\f' or '\x1c' or '\x1d' or '\x1e' or '\x85' or '\u2028' or '\u2029'))
            {
                index++;
                continue;
            }
            lines.Add(text[start..index]);
            if (character == '\r' && index + 1 < text.Length && text[index + 1] == '\n') index++;
            start = index + 1;
            index++;
        }
        if (start < text.Length) lines.Add(text[start..]);
        return lines;
    }

    /// <summary>Failures that mean "this evidence cannot be trusted", as opposed to cancellation or a programming error.</summary>
    public static bool IsDataError(Exception error) => error is GitHubReadException or EvidenceException or JsonException or IOException
        or TimeoutException or InvalidOperationException or KeyNotFoundException or FormatException or InvalidCastException;

    private static string Short(string sha) => sha[..Math.Min(7, sha.Length)];

    private static IEnumerable<JsonNode?> Flatten(JsonArray pages) => pages.SelectMany(page => Items(page));

    private static IEnumerable<JsonNode?> Items(JsonNode? node) => node switch
    {
        null => [],
        JsonArray array => array,
        _ => throw new EvidenceException($"expected a list, found {node.GetValueKind()}"),
    };

    private static JsonObject AsCommit(JsonNode? node) => node?.DeepClone() as JsonObject ?? throw new EvidenceException("expected an object");

    /// <summary>A member that must be present (its value may be null), like Python's <c>value[key]</c>.</summary>
    private static JsonNode? Field(JsonNode? node, string key)
    {
        if (node is not JsonObject item) throw new EvidenceException($"expected an object holding '{key}'");
        return item.TryGetPropertyValue(key, out var value) ? value : throw new EvidenceException($"missing '{key}'");
    }

    private static string Str(JsonNode? node) => TextOnly(node) ?? throw new EvidenceException("expected text");

    private static string? TextOnly(JsonNode? node) => node is JsonValue value && value.GetValueKind() == JsonValueKind.String ? value.GetValue<string>() : null;

    private static string? Text(JsonNode? node) => node is JsonValue ? node.ToString() : null;

    private static int Int(JsonNode? node) => node is JsonValue value && value.GetValueKind() == JsonValueKind.Number ? value.GetValue<int>() : throw new EvidenceException("expected a number");

    /// <summary>Python truthiness for JSON values.</summary>
    private static bool Truthy(JsonNode? node) => node switch
    {
        null => false,
        JsonArray array => array.Count > 0,
        JsonObject item => item.Count > 0,
        JsonValue value => value.GetValueKind() switch
        {
            JsonValueKind.False => false,
            JsonValueKind.String => value.GetValue<string>().Length > 0,
            JsonValueKind.Number => !value.GetValue<double>().Equals(0d),
            _ => true,
        },
        _ => true,
    };
}
