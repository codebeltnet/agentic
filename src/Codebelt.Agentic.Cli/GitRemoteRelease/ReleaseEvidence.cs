using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Codebelt.Agentic.Cli.GitRemoteRelease;

/// <summary>A GitHub read that failed, for example a non-zero gh exit or an HTTP error.</summary>
internal sealed class GitHubReadException(string message) : Exception(message);

/// <summary>Data that does not have the expected shape or content.</summary>
internal sealed class EvidenceException(string message) : Exception(message);

/// <summary>Reads one REST endpoint and returns every page.</summary>
internal delegate Task<JsonArray> GitHubPages(string endpoint);

/// <summary>Returns the GitHub commit authors of one commit, with each account resolved through REST.</summary>
internal delegate Task<JsonArray> CommitAuthors(string repository, string sha);

/// <summary>
/// A read the collector will make later, and the reads that its answer makes certain. A read-ahead starts them early;
/// the collector still consumes every answer in its own order, so the result does not depend on it.
/// </summary>
internal sealed record Ahead(string Endpoint, Func<JsonArray, IEnumerable<Ahead>>? Then = null);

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
    public List<string>? FilesWithoutPatch { get; set; }
    public JsonNode? GeneratedNotes { get; set; }
    public bool HasGeneratedNotes { get; set; }
    public List<string>? NewContributors { get; set; }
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
        if (FilesWithoutPatch is not null) json["files_without_patch"] = Strings(FilesWithoutPatch);
        // The same key order as the former Python collector: the generation first, history before a late newcomer list.
        if (HasGeneratedNotes) json["generated_notes"] = GeneratedNotes?.DeepClone();
        if (HasGeneratedNotes && NewContributors is not null) json["new_contributors"] = Strings(NewContributors);
        if (ContributorHistory is not null) json["contributor_history"] = ContributorHistory.ToJson();
        if (!HasGeneratedNotes && NewContributors is not null) json["new_contributors"] = Strings(NewContributors);
        return json;

        static JsonArray Strings(IEnumerable<string> values) => new([.. values.Select(value => (JsonNode)value)]);
        static JsonArray Nodes(IEnumerable<JsonNode?> values) => new([.. values.Select(value => value?.DeepClone())]);
    }
}

/// <summary>Release evidence collection and release-note source verification. Process and network access happen only through the delegates.</summary>
internal static class ReleaseEvidence
{
    private static readonly Regex SupportedAlertStart = new(@"^> \[!(NOTE|TIP|IMPORTANT|WARNING|CAUTION)\]\z", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));
    private static readonly Regex AnyAlertMarker = new(@"^> \[!([A-Z]+)\]", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));

    /// <summary>Called before each read, with the work that is about to happen. Used for progress output.</summary>
    public static Action<string>? Step { get; set; }

    public static async Task<Evidence> CollectAsync(string repository, string? previous, string current, GitHubPages api, CommitAuthors authorApi,
        JsonNode? generatedNotes = null, bool identifyNew = true, bool historyOnly = false, Action<IEnumerable<Ahead>>? prefetch = null)
    {
        if (!Regex.IsMatch(repository, @"^[\w.-]+/[\w.-]+\z", RegexOptions.None, TimeSpan.FromSeconds(2))) throw new EvidenceException("Repository must be owner/repo");
        var root = $"repos/{repository}";
        var evidence = new Evidence(repository, previous, current);
        if (historyOnly)
        {
            if (previous is not null || identifyNew) throw new EvidenceException("Contributor history requires whole-history collection without newcomer discovery");
            evidence.HistoryOnly = true;
        }
        var issues = evidence.Issues;

        async Task<JsonArray?> Read(string endpoint)
        {
            try
            {
                return await api(endpoint);
            }
            catch (Exception error) when (error is GitHubReadException or EvidenceException or JsonException or IOException or TimeoutException)
            {
                issues.Add(error.Message);
                return null;
            }
        }

        var authorCache = new Dictionary<string, JsonArray?>(StringComparer.Ordinal);
        async Task EnrichAuthors(IEnumerable<JsonObject> commits)
        {
            foreach (var commit in commits)
            {
                if (!Regex.IsMatch(Str(Field(Field(commit, "commit"), "message")), "^Co-authored-by:", RegexOptions.IgnoreCase | RegexOptions.Multiline, TimeSpan.FromSeconds(2))) continue;
                var sha = Str(Field(commit, "sha"));
                if (!authorCache.ContainsKey(sha))
                {
                    try
                    {
                        Step?.Invoke($"co-author identities of {Short(sha)}");
                        authorCache[sha] = await authorApi(repository, sha);
                    }
                    catch (Exception error) when (IsDataError(error))
                    {
                        issues.Add($"Commit {sha} co-author identities: {error.Message}");
                        authorCache[sha] = null;
                    }
                }
                if (authorCache[sha] is { } authors) commit["github_authors"] = authors.DeepClone();
            }
        }

        // Resolve once so moving branches cannot change the range during collection.
        var refs = new List<string>();
        JsonArray? pages = null;
        foreach (var reference in previous is not null ? new[] { previous, current } : [current])
        {
            Step?.Invoke($"resolving {reference}");
            pages = await Read($"{root}/commits/{Uri.EscapeDataString(reference)}");
            if (pages is null) return evidence;
            refs.Add(Str(Field(pages[0], "sha")));
        }
        evidence.ResolvedRefs = refs;

        List<JsonObject> commits;
        if (previous is null)
        {
            // Initial releases include the whole reachable history, oldest first.
            var resolvedCommit = pages![0];
            Step?.Invoke("listing the whole history");
            var history = await Read($"{root}/commits?sha={refs[0]}&per_page=100");
            if (history is null) return evidence;
            commits = [.. Flatten(history).Select(AsCommit).Reverse()];
            if (!historyOnly)
            {
                var treeSha = Str(Field(Field(Field(resolvedCommit, "commit"), "tree"), "sha"));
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
        await EnrichAuthors(commits);
        var shas = commits.Select(commit => Str(Field(commit, "sha"))).ToHashSet(StringComparer.Ordinal);
        if (previous is null && !shas.Contains(refs[0])) issues.Add("Initial release history does not include the resolved current commit");
        if (shas.Count != commits.Count) issues.Add("Duplicate commit SHAs");
        evidence.FilesWithoutPatch = [.. evidence.Files.Where(file => file is not JsonObject item || !item.ContainsKey("patch")).Select(file => Str(Field(file, "filename")))];

        // The loop below reads every commit's pull requests, each pull request once, and the commits and files of each one
        // that belongs to the range. All of that is known as soon as the earlier answers arrive, so it can be read ahead.
        IEnumerable<Ahead> PullReads(JsonArray associations) => Flatten(associations).Select(pr => Int(Field(pr, "number"))).Distinct()
            .Select(number => new Ahead($"{root}/pulls/{number}", detail => BelongsToRange(detail) ? ContentReads(number) : []));
        IEnumerable<Ahead> ContentReads(int number) => historyOnly
            ? [new($"{root}/pulls/{number}/commits?per_page=100")]
            : [new($"{root}/pulls/{number}/commits?per_page=100"), new($"{root}/pulls/{number}/files?per_page=100")];
        bool BelongsToRange(JsonArray detail) => detail.Count > 0 && detail[0] is JsonObject pr && Truthy(Field(pr, "merged_at"))
            && Str(Field(Field(Field(pr, "base"), "repo"), "full_name")).Equals(repository, StringComparison.OrdinalIgnoreCase)
            && shas.Contains(Text(Field(pr, "merge_commit_sha")) ?? "\0");
        prefetch?.Invoke(commits.Select(commit => new Ahead($"{root}/commits/{Str(Field(commit, "sha"))}/pulls?per_page=100", PullReads)));

        var details = new Dictionary<int, JsonObject?>();
        var covered = new HashSet<string>(StringComparer.Ordinal);
        var unresolved = new HashSet<string>(StringComparer.Ordinal);
        var sourceOrder = new Dictionary<string, (int Position, int Number)>(StringComparer.Ordinal);
        var deferredReview = new List<(string Sha, List<int> Numbers)>();
        var deferredFetchFailed = new HashSet<string>(StringComparer.Ordinal);
        for (var position = 0; position < commits.Count; position++)
        {
            var sha = Str(Field(commits[position], "sha"));
            Step?.Invoke($"commit {position + 1}/{commits.Count} ({Short(sha)})");
            pages = await Read($"{root}/commits/{sha}/pulls?per_page=100");
            if (pages is null)
            {
                unresolved.Add(sha);
                evidence.Associations[sha] = null;
                continue;
            }
            var associated = Flatten(pages).ToList();
            evidence.Associations[sha] = new JsonArray([.. associated.Select(pr => (JsonNode)Int(Field(pr, "number")))]);
            var pendingReview = new List<int>();
            var pendingFetchFailed = false;
            foreach (var candidate in associated.OrderBy(pr => Int(Field(pr, "number"))))
            {
                var number = Int(Field(candidate, "number"));
                if (!details.ContainsKey(number))
                {
                    var detail = await Read($"{root}/pulls/{number}");
                    details[number] = detail is null || detail.Count == 0 ? null : AsCommit(detail[0]);
                }
                if (details[number] is not { } pr)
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
                if (evidence.PullRequests.Any(item => item.Number == number)) continue;
                Step?.Invoke($"pull request #{number}");
                var commitPages = await Read($"{root}/pulls/{number}/commits?per_page=100");
                JsonArray? filePages = historyOnly ? new JsonArray() : await Read($"{root}/pulls/{number}/files?per_page=100");
                var original = Flatten(commitPages ?? new JsonArray()).Select(AsCommit).ToList();
                await EnrichAuthors(original);
                var files = Flatten(filePages ?? new JsonArray()).Select(file => file?.DeepClone()).ToList();
                covered.UnionWith(original.Select(commit => Str(Field(commit, "sha"))).Where(shas.Contains));
                var expected = Int(Field(pr, "commits"));
                if (original.Count != expected || original.Select(commit => Str(Field(commit, "sha"))).Distinct(StringComparer.Ordinal).Count() != original.Count)
                {
                    issues.Add($"PR #{number}: expected {expected} commits, collected {original.Count}");
                }
                if (!historyOnly && (files.Count != Int(Field(pr, "changed_files")) || files.Select(file => Str(Field(file, "filename"))).Distinct(StringComparer.Ordinal).Count() != files.Count))
                {
                    issues.Add($"PR #{number}: changed-file count mismatch");
                }
                var authors = Contributors(original, Str(Field(Field(pr, "user"), "login")));
                evidence.PullRequests.Add(new(number, pr, original, files, authors));
                var line = Source(Str(Field(pr, "title")), Str(Field(pr, "html_url")), authors);
                evidence.Sources.Add(line);
                sourceOrder[line] = (position, number);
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
            var line = Source(Str(Field(Field(commit, "commit"), "message")), Str(Field(commit, "html_url")), Contributors([commit]));
            evidence.Sources.Add(line);
            sourceOrder[line] = (position, 0);
        }
        evidence.Sources = [.. evidence.Sources.OrderBy(line => sourceOrder[line].Position).ThenBy(line => sourceOrder[line].Number)];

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
        if (identifyNew && issues.Count == 0)
        {
            try
            {
                await SupplementNewContributorsAsync(evidence, api, authorApi, prefetch);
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
                var match = Regex.Match(line, @"^[*-] @([\w\[\]-]+) made their first contribution in (https://github\.com/[^\s]+/pull/\d+)\s*\z");
                if (!match.Success) throw new EvidenceException("Unrecognized first-contribution entry: " + line);
                var login = match.Groups[1].Value;
                var url = match.Groups[2].Value;
                var item = evidence.PullRequests.FirstOrDefault(pr => Str(Field(pr.Metadata, "html_url")).Equals(url, StringComparison.OrdinalIgnoreCase));
                var identities = item is null ? [] : new[] { Field(item.Metadata, "user") }.Concat(CommitAccounts(item.Commits)).ToList();
                var account = identities.FirstOrDefault(user => Str(Field(user, "login")).Equals(login, StringComparison.OrdinalIgnoreCase))
                    ?? throw new EvidenceException("First contribution is not a verified in-range PR by that author: " + line);
                if (seen.Add(login))
                {
                    result.Add($"* **@{Str(Field(account, "login"))}** made their first contribution in [#{item!.Number}]({Str(Field(item.Metadata, "html_url"))}).");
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

    private static async Task SupplementNewContributorsAsync(Evidence evidence, GitHubPages api, CommitAuthors authorApi, Action<IEnumerable<Ahead>>? prefetch)
    {
        var candidates = new List<(string Key, string Login, string Link)>();
        foreach (var (user, link) in ContributionAccounts(evidence))
        {
            if (Text(user?["type"]) != "User") continue;
            var login = Str(Field(user, "login"));
            if (!candidates.Any(candidate => candidate.Key.Equals(login, StringComparison.OrdinalIgnoreCase))) candidates.Add((login, login, link));
        }
        if (candidates.Count == 0) return;

        var previousAccounts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (evidence.Previous is not null)
        {
            // Expand prior squash PRs too: a compare-base commit author alone loses contributors.
            Step?.Invoke("prior contributor history");
            var history = await CollectAsync(evidence.Repository, null, evidence.ResolvedRefs![0], api, authorApi, identifyNew: false, historyOnly: true, prefetch: prefetch);
            evidence.ContributorHistory = history;
            if (!history.Complete) throw new EvidenceException("Prior contributor history is incomplete: " + string.Join("; ", history.Issues));
            previousAccounts.UnionWith(ContributionAccounts(history).Select(entry => Str(Field(entry.User, "login"))));
        }
        var result = new List<string>(evidence.NewContributors ?? []);
        var seen = result.Select(line => Regex.Match(line, @"^\* \*\*@([^*]+)\*\*").Groups[1].Value).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (seen.Overlaps(previousAccounts)) throw new EvidenceException("Generated newcomer claims conflict with verified prior contributor history");
        foreach (var (_, login, link) in candidates)
        {
            if (previousAccounts.Contains(login) || !seen.Add(login)) continue;
            result.Add($"* **@{login}** made their first contribution in {link}.");
        }
        evidence.NewContributors = result;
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
            if (Regex.IsMatch(bullet, @"^- \*\*[^*]+\*\*\s*[:—-]"))
            {
                errors.Add("Release-highlight bullets must continue naturally after the bold lead-in, not with label punctuation");
                break;
            }
            var match = Regex.Match(bullet, @"^- \*\*[^*]+\*\*\s+(.+)$");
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
        for (var index = 0; index < text.Length; index++)
        {
            var character = text[index];
            if (character is not ('\n' or '\r' or '\v' or '\f' or '\x1c' or '\x1d' or '\x1e' or '\x85' or '\u2028' or '\u2029')) continue;
            lines.Add(text[start..index]);
            if (character == '\r' && index + 1 < text.Length && text[index + 1] == '\n') index++;
            start = index + 1;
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
    private static JsonNode? Field(JsonNode? node, string key) => node is JsonObject item
        ? item.TryGetPropertyValue(key, out var value) ? value : throw new EvidenceException($"missing '{key}'")
        : throw new EvidenceException($"expected an object holding '{key}'");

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
