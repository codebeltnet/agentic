using System.Diagnostics;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Agentic.Tooling.CommandLine;
using Agentic.Tooling.Diagnostics;

namespace Codebelt.Agentic.Cli.GitRemoteRelease;

/// <summary>The <c>collect-release-evidence</c> capability of git-remote-release.</summary>
internal static class CollectReleaseEvidenceCommand
{
    public static async Task<int> RunAsync(string[] args)
    {
        // Read-only GitHub collection and deterministic release-note source verification.
        const string usage = """
            collect-release-evidence collect <owner/repo> <previous-ref> <current-ref> --output <file> [--expected-current-sha <sha>] [--generated-notes <file>]
            collect-release-evidence collect <owner/repo> <current-ref> --initial-release --output <file> [--expected-current-sha <sha>] [--generated-notes <file>]
            collect-release-evidence verify <evidence-file> <draft-file>
            Collect options: [--max-parallel <1-8>] (default 4) [--call-timeout-seconds <n>] (default 120)
                             [--progress-file <path>] [--heartbeat-seconds <n>] (default 10) [--quiet] [--no-heartbeat]
            collect writes the evidence file and prints a one-line JSON summary; it exits 0 when the evidence is complete and 1 when it is not.
            verify prints each problem on its own line and exits 1, or prints "Release source verification passed" and exits 0.
            Progress goes to stderr. Usage errors exit 2.
            """;

        Console.OutputEncoding = new UTF8Encoding(false);
        var relaxed = new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
        if (args is [] or ["help" or "--help" or "-h"])
        {
            await Console.Error.WriteLineAsync(usage);
            return args.Length == 0 ? 2 : 0;
        }

        if (args[0] == "verify")
        {
            if (args.Length != 3) return UsageError("verify needs exactly an evidence file and a draft file.");
            try
            {
                var evidence = JsonNode.Parse(await File.ReadAllTextAsync(args[1], Encoding.UTF8)) ?? throw new EvidenceException("The evidence file is empty.");
                var errors = ReleaseEvidence.Verify(evidence, await File.ReadAllTextAsync(args[2], Encoding.UTF8));
                await Console.Out.WriteLineAsync(errors.Count > 0 ? string.Join('\n', errors) : "Release source verification passed");
                if (ContributorDiscovery.Disclosure(ContributorDiscovery.UndeterminedLogins(evidence)) is { } disclosure) await Console.Error.WriteLineAsync("Note: " + disclosure);
                return errors.Count > 0 ? 1 : 0;
            }
            catch (Exception error) when (ReleaseEvidence.IsDataError(error) || error is UnauthorizedAccessException)
            {
                await Console.Error.WriteLineAsync(error.Message);
                return 1;
            }
        }

        if (args[0] != "collect") return UsageError($"Unknown command '{args[0]}'.");

        CommandArguments options;
        string output;
        string? expectedCurrentSha;
        int maxParallel, callTimeout;
        string? progressPath;
        try
        {
            options = CommandArguments.Parse(args[1..], ["output", "generatednotes", "expectedcurrentsha", "maxparallel", "calltimeoutseconds", .. CommandArguments.ObservabilityValues],
                ["initialrelease", .. CommandArguments.ObservabilitySwitches], positional: true);
            output = options.Single("output") ?? throw new UsageException("--output is required.");
            expectedCurrentSha = options.Single("expectedcurrentsha");
            if (expectedCurrentSha is not null && !ReleaseEvidence.IsFullCommitSha(expectedCurrentSha))
            {
                throw new UsageException("--expected-current-sha must be a full 40- or 64-character hexadecimal commit SHA.");
            }

            maxParallel = options.Number("maxparallel", 4, 1, 8);
            callTimeout = options.Number("calltimeoutseconds", 120, 1, 3600);
            // The snapshot must replace neither the evidence file nor the generated notes it reads.
            progressPath = options.ProgressTarget(new ProgressGuardPath("--output", output), new ProgressGuardPath("--generated-notes", options.Single("generatednotes")));
        }
        catch (UsageException exception)
        {
            return UsageError(exception.Message);
        }

        var positional = options.Positional;
        string repository;
        string? previous;
        string current;
        if (options.Has("initialrelease"))
        {
            if (positional.Count != 2) return UsageError("--initial-release accepts only repository and current ref, without a previous ref.");
            (repository, previous, current) = (positional[0], null, positional[1]);
        }
        else
        {
            if (positional.Count != 3) return UsageError("Supply previous and current refs, or use --initial-release.");
            (repository, previous, current) = (positional[0], positional[1], positional[2]);
        }
        using var stop = new CancellationTokenSource();
        Console.CancelKeyPress += (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            stop.Cancel();
        };
        var range = previous is null ? $"{repository} {current} (initial release)" : $"{repository} {previous}...{current}";
        using var progress = ProgressWriter.Begin("git-remote-release", $"collect {range}", progressPath, "git-remote-release:collect",
            options.HeartbeatInterval, options.Quiet, options.NoHeartbeat);
        ReleaseEvidence.Step = progress.Progress;
        var gitHub = new GitHubCli(TimeSpan.FromSeconds(callTimeout), maxParallel, stop.Token);
        await using var reads = new ReadAhead(gitHub.PagesAsync, maxParallel, stop.Token);
        try
        {
            JsonNode? generatedNotes = null;
            if (options.Single("generatednotes") is { } notesPath) generatedNotes = JsonNode.Parse(await File.ReadAllTextAsync(notesPath, Encoding.UTF8, stop.Token));
            var source = new GitHubSource(reads.ReadAsync, gitHub.AuthorsAsync, gitHub.PullRequestsAsync, gitHub.PullRequestContentsAsync, maxParallel > 1 ? reads.Prefetch : null);
            var evidence = await ReleaseEvidence.CollectAsync(repository, previous, current, source, generatedNotes, expectedCurrentSha);
            WriteAtomically(output, evidence.ToJson().ToJsonString(relaxed));
            var summary = new JsonObject
            {
                ["complete"] = evidence.Complete,
                ["issues"] = new JsonArray([.. evidence.Issues.Select(issue => (JsonNode)issue)]),
                ["sources"] = new JsonArray([.. evidence.Sources.Select(source => (JsonNode)source)]),
            };
            // Withheld newcomer claims do not make the sources incomplete, but the release author has to disclose them.
            var undetermined = evidence.Determinations?.Where(item => item.Status == Determination.Undetermined).Select(item => item.Account.Login).ToArray() ?? [];
            if (undetermined.Length > 0) summary["undetermined_contributors"] = new JsonArray([.. undetermined.Select(login => (JsonNode)("@" + login))]);
            await Console.Out.WriteLineAsync(summary.ToJsonString(new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
            var outcome = evidence.Complete
                    ? $"{evidence.Sources.Count} sources from {evidence.Commits.Count} commits | evidence={Path.GetFullPath(output)}"
                    : $"evidence is incomplete ({evidence.Issues.Count} issues): {string.Join("; ", evidence.Issues.Take(3))} | evidence={Path.GetFullPath(output)}";
            if (ContributorDiscovery.Disclosure(undetermined) is { } disclosure) outcome += " | " + disclosure;
            progress.Finish(evidence.Complete, outcome, new { succeeded = evidence.Complete, summary = outcome });
            return evidence.Complete ? 0 : 1;
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            progress.Cancelled("cancelled before the evidence was complete; nothing was written", new { succeeded = false, summary = "cancelled before the evidence was complete; nothing was written" });
            return 1;
        }
        catch (Exception error) when (ReleaseEvidence.IsDataError(error) || error is UnauthorizedAccessException)
        {
            progress.Failed(error.Message, new { succeeded = false, summary = error.Message });
            return 1;
        }

        static int UsageError(string message)
        {
            Console.Error.WriteLine(message);
            Console.Error.WriteLine(usage);
            return 2;
        }

        static void WriteAtomically(string path, string content)
        {
            var full = Path.GetFullPath(path);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            var temporary = full + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
            File.WriteAllText(temporary, content, new UTF8Encoding(false));
            File.Move(temporary, full, overwrite: true);
        }
    }
}

/// <summary>Runs <c>gh api</c> read-only. Each call has its own time limit and is stopped as a process tree when it runs out.</summary>
internal sealed class GitHubCli(TimeSpan callTimeout, int maxParallel, CancellationToken token)
{
    private const int CommitsPerQuery = 50;
    private const int PullRequestsPerQuery = 25;

    // GitHub prices a query by the lists it nests, so the authors of co-authored commits are left to AuthorsAsync.
    private const string PullRequestFields = """
        number title url mergedAt headRefOid mergeCommit { oid } baseRepository { nameWithOwner }
        author { __typename login ... on User { databaseId } ... on Bot { databaseId } ... on Mannequin { databaseId } ... on Organization { databaseId } }
        commits(first:100) { totalCount pageInfo { hasNextPage } nodes { commit { oid url message author { name email user { databaseId login } } } } }
        """;

    public async Task<JsonArray> PagesAsync(string endpoint, CancellationToken cancel)
    {
        var result = await RunAsync(["api", "--method", "GET", "--paginate", "--slurp", endpoint], endpoint, cancel);
        if (result.Code != 0) throw new GitHubReadException($"{endpoint}: {result.Error.Trim()}");
        return JsonNode.Parse(result.Output) is JsonArray { Count: > 0 } pages ? pages : throw new EvidenceException($"Invalid page envelope: {endpoint}");
    }

    /// <summary>Resolves Co-authored-by identities through GitHub, never through name or email guesses.</summary>
    public Task<IReadOnlyDictionary<string, JsonArray>> AuthorsAsync(string repository, IReadOnlyList<string> shas) =>
        CommitListsAsync(repository, shas, "authors", "name email user { databaseId login }");

    /// <summary>The pull requests associated with each commit, as GET commits/{sha}/pulls reports them, but for many commits per request.</summary>
    public Task<IReadOnlyDictionary<string, JsonArray>> PullRequestsAsync(string repository, IReadOnlyList<string> shas) =>
        CommitListsAsync(repository, shas, "associatedPullRequests", "number");

    private async Task<IReadOnlyDictionary<string, JsonArray>> CommitListsAsync(string repository, IReadOnlyList<string> shas, string list, string fields)
    {
        var batches = await InBatchesAsync(shas, CommitsPerQuery, async batch =>
        {
            var result = new List<KeyValuePair<string, JsonArray>>();
            var answers = await CommitListPagesAsync(repository, batch, list, fields);
            for (var index = 0; index < batch.Length; index++)
            {
                var what = $"Commit {batch[index]} {list}";
                var pages = answers.Select(answer => answer?[$"c{index}"]?[list]).ToList();
                // One commit with more than a page of entries is read on its own, because a cursor belongs to one list.
                if (batch.Length > 1 && HasMore(pages[^1])) pages = [.. (await CommitListPagesAsync(repository, [batch[index]], list, fields)).Select(answer => answer?["c0"]?[list])];
                var entries = new JsonArray([.. pages.SelectMany(page => page?["nodes"] as JsonArray ?? throw new EvidenceException($"{what}: the response has no such list"))
                    .Select(node => node?.DeepClone() as JsonObject ?? throw new EvidenceException($"{what}: an entry is not an object"))]);
                if (HasMore(pages[^1]) || entries.Count != pages[^1]!["totalCount"]?.GetValue<int>()) throw new EvidenceException($"{what}: incomplete inventory");
                result.Add(new(batch[index], entries));
            }
            return result;
        });
        return batches.SelectMany(batch => batch).ToDictionary(StringComparer.Ordinal);

        static bool HasMore(JsonNode? page) => page is not null && page["pageInfo"]?["hasNextPage"]?.GetValue<bool>() != false;
    }

    /// <summary>Runs one query per batch, at most <c>maxParallel</c> at once. The first batch that failed decides the error.</summary>
    private async Task<T[]> InBatchesAsync<TItem, T>(IReadOnlyList<TItem> items, int size, Func<TItem[], Task<T>> query)
    {
        using var slots = new SemaphoreSlim(maxParallel, maxParallel);
        return await Task.WhenAll(items.Chunk(size).Select(async batch =>
        {
            await slots.WaitAsync(token);
            try
            {
                return await query(batch);
            }
            finally
            {
                slots.Release();
            }
        }));
    }

    /// <summary>Reads many pull requests per query. A batch that fails is left out, because the caller can still read each one through REST.</summary>
    public async Task<IReadOnlyDictionary<int, PullRequestContent>> PullRequestContentsAsync(string repository, IReadOnlyList<int> numbers)
    {
        var batches = await InBatchesAsync(numbers, PullRequestsPerQuery, async batch =>
        {
            try
            {
                return await PullRequestBatchAsync(repository, batch);
            }
            catch (Exception error) when (ReleaseEvidence.IsDataError(error))
            {
                return [];
            }
        });
        return batches.SelectMany(batch => batch).ToDictionary();
    }

    private async Task<List<KeyValuePair<int, PullRequestContent>>> PullRequestBatchAsync(string repository, int[] numbers)
    {
        var parts = repository.Split('/');
        var what = $"contents of {numbers.Length} pull requests from #{numbers[0]}";
        var query = "query($owner:String!, $name:String!) { repository(owner:$owner, name:$name) { "
            + string.Join(' ', numbers.Select(number => $"p{number}:pullRequest(number:{number}) {{ ...content }}")) + $" }} }} fragment content on PullRequest {{ {PullRequestFields} }}";
        var result = await RunAsync(["api", "graphql", "-f", "query=" + query, "-f", "owner=" + parts[0], "-f", "name=" + parts[1]], what, token);
        if (result.Code != 0) throw new GitHubReadException($"{what}: {result.Error.Trim()}");
        var response = JsonNode.Parse(result.Output);
        if (response?["errors"] is JsonArray { Count: > 0 } errors) throw new EvidenceException($"{what}: {errors.ToJsonString()}");
        return [.. numbers.Select(number => new KeyValuePair<int, PullRequestContent>(number,
            AsRest(response?["data"]?["repository"]?[$"p{number}"] as JsonObject ?? throw new EvidenceException($"{what}: #{number} is missing"))))];
    }

    /// <summary>
    /// Gives a GraphQL pull request the shape of the REST answers, limited to what contributor history uses. A field that is absent
    /// is an error, unlike one that is null: an unmerged pull request or an unknown author must be GitHub's statement, not a gap.
    /// </summary>
    private static PullRequestContent AsRest(JsonObject pr)
    {
        var commits = Present(pr, "commits");
        var metadata = new JsonObject
        {
            ["number"] = Present(pr, "number").DeepClone(),
            ["title"] = Present(pr, "title").DeepClone(),
            ["html_url"] = Present(pr, "url").DeepClone(),
            // REST shows the pull requests of a deleted account as ghost's; GraphQL names nobody.
            ["user"] = AsRestUser(Nullable(pr, "author")) ?? new JsonObject { ["login"] = "ghost", ["id"] = Account.GhostId, ["type"] = "User" },
            ["merged_at"] = Nullable(pr, "mergedAt")?.DeepClone(),
            ["merge_commit_sha"] = Nullable(pr, "mergeCommit") is { } merge ? Present(merge, "oid").DeepClone() : null,
            ["base"] = new JsonObject { ["repo"] = new JsonObject { ["full_name"] = Present(Present(pr, "baseRepository"), "nameWithOwner").DeepClone() } },
            ["head"] = new JsonObject { ["sha"] = Present(pr, "headRefOid").DeepClone() },
            ["commits"] = Present(commits, "totalCount").DeepClone(),
        };
        var isLong = Present(Present(commits, "pageInfo"), "hasNextPage").GetValue<bool>();
        if (isLong) return new(metadata, null);
        // REST links some commits to an account that GraphQL leaves unlinked, so only REST may call an author unknown.
        List<JsonObject> listed = [.. Present(commits, "nodes").AsArray().Select(node => AsRestCommit(Present(node, "commit")))];
        return new(metadata, listed.Any(commit => commit["author"] is null) ? null : listed);

        static JsonObject AsRestCommit(JsonNode commit)
        {
            var author = Present(commit, "author");
            return new JsonObject
            {
                ["sha"] = Present(commit, "oid").DeepClone(),
                ["html_url"] = Present(commit, "url").DeepClone(),
                ["author"] = AsRestUser(Nullable(author, "user")),
                ["commit"] = new JsonObject
                {
                    ["message"] = Present(commit, "message").DeepClone(),
                    ["author"] = new JsonObject { ["name"] = Nullable(author, "name")?.DeepClone(), ["email"] = Nullable(author, "email")?.DeepClone() },
                },
            };
        }

        static JsonObject? AsRestUser(JsonNode? actor)
        {
            if (actor is null) return null;
            // The author of a pull request says what it is, and a bot lacks the suffix that REST gives it. The author of a commit does
            // not, so its account gets no type and is never mistaken for a verified profile.
            var type = actor["__typename"]?.GetValue<string>();
            var user = new JsonObject { ["login"] = Present(actor, "login").GetValue<string>() + (type == "Bot" ? "[bot]" : string.Empty), ["id"] = actor["databaseId"]?.DeepClone() };
            if (type is not null) user["type"] = type;
            return user;
        }

        static JsonNode Present(JsonNode? node, string key) => Nullable(node, key) ?? throw new EvidenceException($"The pull request query returned no '{key}'");

        static JsonNode? Nullable(JsonNode? node, string key) =>
            node is JsonObject item && item.TryGetPropertyValue(key, out var value) ? value : throw new EvidenceException($"The pull request query did not answer '{key}'");
    }

    /// <summary>Asks for one list of several commits at once. gh follows one cursor, so only a query for one commit is paginated.</summary>
    private async Task<List<JsonNode?>> CommitListPagesAsync(string repository, string[] shas, string list, string fields)
    {
        var parts = repository.Split('/');
        var paginate = shas.Length == 1;
        var what = paginate ? $"Commit {shas[0]} {list}" : $"{list} of {shas.Length} commits from {shas[0]}";
        var query = $"query($owner:String!, $name:String!, $endCursor:String{string.Concat(shas.Select((_, index) => $", $s{index}:String!"))}) {{ repository(owner:$owner, name:$name) {{ "
            + string.Join(' ', shas.Select((_, index) => $"c{index}:object(expression:$s{index}) {{ ... on Commit {{ {list}(first:100, after:$endCursor) {{ totalCount nodes {{ {fields} }} pageInfo {{ hasNextPage endCursor }} }} }} }}")) + " } }";
        string[] mode = paginate ? ["--paginate", "--slurp"] : [];
        var result = await RunAsync(["api", "graphql", .. mode, "-f", "query=" + query, "-f", "owner=" + parts[0], "-f", "name=" + parts[1],
            .. shas.SelectMany((sha, index) => new[] { "-f", $"s{index}={sha}" })], what, token);
        if (result.Code != 0) throw new GitHubReadException($"{what}: {result.Error.Trim()}");
        var response = JsonNode.Parse(result.Output);
        var pages = paginate ? response as JsonArray : new JsonArray(response);
        if (pages is not { Count: > 0 }) throw new EvidenceException($"{what}: the response is not a list of pages");
        if (pages.FirstOrDefault(page => page?["errors"] is JsonArray { Count: > 0 }) is { } failed) throw new EvidenceException($"{what}: {failed["errors"]!.ToJsonString()}");
        return [.. pages.Select(page => page?["data"]?["repository"])];
    }

    private async Task<Git.Result> RunAsync(string[] arguments, string what, CancellationToken cancel)
    {
        ProcessStartInfo startInfo;
        try
        {
            startInfo = Git.CreateStartInfo(OperatingSystem.IsWindows() ? "gh.exe" : "gh", Directory.GetCurrentDirectory(), arguments);
        }
        catch (FileNotFoundException)
        {
            throw new GitHubReadException($"{what}: the GitHub CLI (gh) was not found on PATH");
        }
        startInfo.Environment["GH_PROMPT_DISABLED"] = "1";
        startInfo.Environment["GH_NO_UPDATE_NOTIFIER"] = "1";
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        limit.CancelAfter(callTimeout);
        try
        {
            return await Git.RunProcessAsync(startInfo, limit.Token);
        }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
        {
            throw new TimeoutException($"{what}: gh did not finish within {callTimeout.TotalSeconds:0} s and was stopped");
        }
    }
}

/// <summary>
/// Starts reads that the collector will make anyway before it asks for them, with at most <c>limit</c> gh calls at once.
/// Each endpoint is read ahead at most once and only if the collector has not read it yet, and each early answer is handed
/// over once, in the collector's own order, so the result and every failure land where a sequential read would put them.
/// </summary>
internal sealed class ReadAhead(Func<string, CancellationToken, Task<JsonArray>> read, int limit, CancellationToken token) : IAsyncDisposable
{
    private readonly SemaphoreSlim slots = new(limit, limit);
    private readonly CancellationTokenSource unused = CancellationTokenSource.CreateLinkedTokenSource(token);
    private readonly Dictionary<string, Task<JsonArray>> pending = new(StringComparer.Ordinal);
    private readonly HashSet<string> seen = new(StringComparer.Ordinal);
    private readonly List<Task> started = [];
    private readonly Lock gate = new();

    public Task<JsonArray> ReadAsync(string endpoint)
    {
        lock (gate)
        {
            seen.Add(endpoint);
            if (pending.Remove(endpoint, out var early)) return early;
        }
        return LimitedAsync(endpoint, null, token);
    }

    public void Prefetch(IEnumerable<Ahead> reads)
    {
        lock (gate)
        {
            foreach (var ahead in reads)
            {
                if (!seen.Add(ahead.Endpoint)) continue;
                var task = LimitedAsync(ahead.Endpoint, ahead.Then, unused.Token);
                pending[ahead.Endpoint] = task;
                started.Add(task);
            }
        }
    }

    private async Task<JsonArray> LimitedAsync(string endpoint, Func<JsonArray, IEnumerable<Ahead>>? then, CancellationToken cancel)
    {
        JsonArray pages;
        await slots.WaitAsync(cancel);
        try
        {
            pages = await read(endpoint, cancel);
        }
        finally
        {
            slots.Release();
        }

        // Decide the follow-up reads before the answer is handed over, so only one thread ever touches it.
        if (then is not null)
        {
            List<Ahead> next;
            try
            {
                next = [.. then(pages)];
            }
            catch (Exception)
            {
                // An answer the collector cannot use starts nothing; the collector reports it when it gets there.
                next = [];
            }
            Prefetch(next);
        }
        return pages;
    }

    /// <summary>Stops reads that were started but never handed over, and waits for them, so no gh process outlives the tool.</summary>
    public async ValueTask DisposeAsync()
    {
        await unused.CancelAsync();
        while (true)
        {
            Task[] snapshot;
            lock (gate) snapshot = [.. started];
            try
            {
                await Task.WhenAll(snapshot);
            }
            catch (Exception)
            {
                // Reads that were never handed over are not part of the result.
            }
            lock (gate)
            {
                if (started.Count == snapshot.Length) break;
            }
        }
        unused.Dispose();
    }
}
