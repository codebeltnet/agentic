using System.Text.Json.Nodes;
using Codebelt.Agentic.Cli.GitRemoteProtect;
using static Codebelt.Agentic.Cli.GitRemoteProtect.ProtectRules;

namespace Codebelt.Agentic.Cli.GitRemoteDeliver;

/// <summary>Reads what GitHub knows about one pull request. An answer that is missing or incomplete becomes a gap, never an empty result.</summary>
internal sealed class HostedState(ProtectGitHubClient client, string repository)
{
    private const string ThreadQuery = """
        query($owner: String!, $name: String!, $number: Int!, $endCursor: String) {
          viewer { login }
          repository(owner: $owner, name: $name) {
            pullRequest(number: $number) {
              reviewDecision
              reviewThreads(first: 100, after: $endCursor) {
                totalCount
                pageInfo { hasNextPage endCursor }
                nodes {
                  id isResolved isOutdated path line viewerCanReply viewerCanResolve
                  comments(first: 100) {
                    totalCount
                    nodes { fullDatabaseId url body createdAt author { login __typename } originalCommit { oid } }
                  }
                }
              }
            }
          }
        }
        """;

    public const string BaseBranch = "of the base branch";

    private readonly List<string> gaps = [];

    /// <summary>What could not be read, in a stable order.</summary>
    public string[] GetGaps()
    {
        lock (gaps) return [.. gaps.Order(StringComparer.Ordinal)];
    }

    /// <summary>Whether a gap could hide a new failure, a pending check or a finding. What such a reading does not show is unknown, not unchanged.</summary>
    public bool HidesChanges { get; private set; }

    public void AddGap(string text, bool hidesChanges = false)
    {
        lock (gaps)
        {
            gaps.Add(text);
            HidesChanges |= hidesChanges;
        }
    }

    public async Task<JsonObject> ReadPullRequestAsync(int number)
    {
        var result = await client.TryGetJsonAsync($"repos/{repository}/pulls/{number}");
        if (result.Succeeded && result.Value is JsonObject pullRequest) return pullRequest;
        throw new InvalidOperationException(result.HttpStatus == 404
            ? $"GitHub shows no pull request {repository}#{number} to this account. Check the number, --repository and access."
            : $"Pull request {repository}#{number} could not be read. {result.Error}");
    }

    /// <summary>Every check run and commit status of <paramref name="sha"/>.</summary>
    public async Task<JsonObject[]> ReadChecksAsync(string sha, string revision)
    {
        var runs = ReadItemsAsync($"repos/{repository}/commits/{sha}/check-runs?per_page=100", "check_runs", $"check runs of the {revision} commit");
        var statuses = ReadItemsAsync($"repos/{repository}/commits/{sha}/status?per_page=100", "statuses", $"commit statuses of the {revision} commit");
        return
        [
            .. (await runs ?? []).Select(run => DeliverRules.ToCheck(run, revision, isStatus: false)),
            .. (await statuses ?? []).Select(status => DeliverRules.ToCheck(status, revision, isStatus: true)),
        ];
    }

    public Task<JsonObject[]?> ReadRunsAsync(string headSha) =>
        ReadItemsAsync($"repos/{repository}/actions/runs?head_sha={headSha}&per_page=100", "workflow_runs", "workflow runs");

    /// <summary>The rules that apply to the base branch and its older branch protection, which readers can see without administrator access.</summary>
    public async Task<(JsonObject[]? Rules, JsonObject? Branch)> ReadBaseAsync(string baseName)
    {
        var name = Uri.EscapeDataString(baseName);
        var rules = client.TryGetPagesAsync($"repos/{repository}/rules/branches/{name}?per_page=100");
        var branch = client.TryGetJsonAsync($"repos/{repository}/branches/{name}");
        return (TakeBase(await rules, $"rules {BaseBranch}"), TakeBase(await branch, $"protection {BaseBranch}") as JsonObject);

        // An outage could hide a required check that has not started. An account that may not read the rules never will, so its watch goes on.
        T? TakeBase<T>(ApiResult<T> result, string what) where T : class =>
            Take(result, what, hidesChanges: result.HttpStatus is not (403 or 404) || result.Error.Contains("rate limit", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Whether a branch takes changes only through a pull request, or <see langword="null"/> when that could not be read.</summary>
    public async Task<bool?> IsProtectedAsync(string branchName)
    {
        var name = Uri.EscapeDataString(branchName);
        var reading = client.TryGetJsonAsync($"repos/{repository}/branches/{name}");
        var rules = Take(await client.TryGetPagesAsync($"repos/{repository}/rules/branches/{name}?per_page=100"), $"rules of the head branch '{branchName}'", hidesChanges: false);
        var branch = await reading;
        if (rules?.Any(rule => Text(rule["type"]) is "pull_request" or "update" or "merge_queue" or "required_status_checks") == true || Flag(branch.Value?["protection"]?["enabled"])) return true;
        // A branch that is not published yet has no protection of its own, but a rule can restrict who creates it.
        if (branch.HttpStatus == 404 && rules?.Any(rule => Text(rule["type"]) == "creation") == true) return true;
        if (!branch.Succeeded && branch.HttpStatus != 404) Take(branch, $"protection of the head branch '{branchName}'", hidesChanges: false);
        return rules is null || (!branch.Succeeded && branch.HttpStatus != 404) ? null : false;
    }

    public async Task<JsonObject[]?> ReadListAsync(string path, string what, string filter = "") => Take(await client.TryGetPagesAsync($"repos/{repository}/{path}?{filter}per_page=100"), what);

    /// <summary>The numbers of the other open pull requests with the same head branch, or <see langword="null"/> when they could not be read.</summary>
    public async Task<int[]?> ReadSameHeadAsync(JsonObject pullRequest)
    {
        if (Text((pullRequest["head"]?["repo"] as JsonObject)?["full_name"]) is not { } headRepository) return [];
        var open = await ReadOfHeadAsync("open", headRepository, Text(pullRequest["head"]?["ref"])!);
        return open is null ? null : [.. open.Select(other => Int(other["number"])).OfType<int>().Where(number => number != Int(pullRequest["number"])).Order()];
    }

    /// <summary>The pull requests of one head branch, or <see langword="null"/> when they could not be read.</summary>
    public async Task<JsonObject[]?> ReadOfHeadAsync(string state, string headRepository, string headRef)
    {
        var head = Uri.EscapeDataString($"{headRepository.Split('/')[0]}:{headRef}");
        var found = await ReadListAsync("pulls", $"{state} pull requests with the same head", $"state={state}&head={head}&");
        // GitHub filters by owner and branch only, and one owner can have several repositories in a fork network.
        return found is null ? null : [.. found.Where(other => headRepository.Equals(Text((other["head"]?["repo"] as JsonObject)?["full_name"]), StringComparison.OrdinalIgnoreCase))];
    }

    /// <summary>All review threads, or <see langword="null"/> when they could not be read.</summary>
    public async Task<(JsonObject[]? Threads, string? Viewer, string? Decision)> ReadThreadsAsync(int number)
    {
        var parts = repository.Split('/');
        var result = await client.TryGhAsync(null, "api", "graphql", "--paginate", "--slurp", "-f", $"query={ThreadQuery}",
            "-f", $"owner={parts[0]}", "-f", $"name={parts[1]}", "-F", $"number={number}");
        if (result.Code != 0)
        {
            AddGap($"review threads: {(result.Output + result.Error).Trim()}", hidesChanges: true);
            return (null, null, null);
        }

        var pages = (JsonNode.Parse(result.Output) as JsonArray ?? []).Select(page => page?["data"]).OfType<JsonObject>().ToArray();
        var listings = pages.Select(page => page["repository"]?["pullRequest"]?["reviewThreads"]).OfType<JsonObject>().ToArray();
        if (listings.Length == 0)
        {
            AddGap("review threads: GitHub returned no listing.", hidesChanges: true);
            return (null, null, null);
        }

        JsonObject[] threads = [.. listings.SelectMany(listing => (listing["nodes"] as JsonArray ?? []).OfType<JsonObject>())];
        if (threads.Length != Int(listings[^1]["totalCount"])) AddGap($"review threads: {threads.Length} of {Int(listings[^1]["totalCount"])} were returned.", hidesChanges: true);
        var truncated = threads.Count(thread => DeliverRules.Comments(thread).Length != Int(thread["comments"]?["totalCount"]));
        if (truncated > 0) AddGap($"review threads: {truncated} have more comments than were read. They count as threads with a person.");
        return (threads, Text(pages[0]["viewer"]?["login"]), Text(pages[0]["repository"]?["pullRequest"]?["reviewDecision"]));
    }

    /// <summary>Follows every page of a listing and compares it with the total that GitHub states.</summary>
    public async Task<JsonObject[]?> ReadItemsAsync(string endpoint, string property, string what)
    {
        var pages = Take(await client.TryGetPagesAsync(endpoint), what);
        if (pages is null) return null;
        JsonObject[] items = [.. pages.SelectMany(page => (page[property] as JsonArray ?? []).OfType<JsonObject>())];
        var total = pages.Length == 0 ? null : Int(pages[^1]["total_count"]);
        if (items.Length != total) AddGap($"{what}: {items.Length} of {total?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "an unknown number"} were returned.", hidesChanges: true);
        return items;
    }

    private T? Take<T>(ApiResult<T> result, string what, bool hidesChanges = true) where T : class
    {
        if (result.Succeeded) return result.Value;
        AddGap($"{what}: {result.Error}", hidesChanges);
        return null;
    }
}
