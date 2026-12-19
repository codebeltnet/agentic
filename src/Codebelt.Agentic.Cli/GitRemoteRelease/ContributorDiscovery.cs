using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Codebelt.Agentic.Cli.GitRemoteRelease;

/// <summary>A GitHub account. The immutable id identifies it; the login, which can change hands, only stands in when an id is missing.</summary>
internal sealed record Account(long? Id, string Login)
{
    /// <summary>GitHub shows the contributions of every deleted account as this one user.</summary>
    public const long GhostId = 10137;

    public bool IsDeleted => Id == GhostId;

    /// <summary>Reads a REST account (<c>id</c>) or a GraphQL one (<c>databaseId</c>); null when GitHub mapped no account.</summary>
    public static Account? From(JsonNode? node)
    {
        if (node is not JsonObject user || user["login"] is not JsonValue login || login.GetValueKind() != JsonValueKind.String) return null;
        var id = user["id"] ?? user["databaseId"];
        return new Account(id?.GetValueKind() == JsonValueKind.Number ? id.GetValue<long>() : null, login.GetValue<string>());
    }

    public bool Is(Account other) => Id is { } id && other.Id is { } otherId ? id == otherId : Login.Equals(other.Login, StringComparison.OrdinalIgnoreCase);

    public JsonObject ToJson() => new() { ["id"] = Id, ["login"] = Login };
}

/// <summary>One verified contribution of an account, with the links that prove it.</summary>
internal sealed record Contribution(Account Account, string Kind, string ReachableCommit, int? PullRequest, string? Commit, string Url)
{
    public JsonObject ToJson()
    {
        var json = new JsonObject { ["kind"] = Kind, ["account"] = Account.ToJson(), ["reachable_commit"] = ReachableCommit };
        if (PullRequest is { } number) json["pull_request"] = number;
        if (Commit is not null) json["commit"] = Commit;
        json["url"] = Url;
        return json;
    }
}

/// <summary>A historical contribution that GitHub maps to no account, so nobody can say whose it is.</summary>
internal sealed record UnresolvedIdentity(string Name, string? Email, string Url)
{
    /// <summary>
    /// GitHub's own no-reply addresses carry the account id, so one with another id conclusively belongs to someone else.
    /// Nothing else about a name or an address rules an account out.
    /// </summary>
    public bool CanBe(Account account)
    {
        var match = Regex.Match(Email ?? string.Empty, @"^(\d{1,18})\+[^@]+@users\.noreply\.github\.com\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));
        return !match.Success || account.Id is not { } id || long.Parse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) == id;
    }

    public JsonObject ToJson() => new() { ["name"] = Name, ["email"] = Email, ["url"] = Url };
}

/// <summary>
/// What is known about one contributor of the release: returning once a prior contribution is verified, new only
/// when the whole prior history shows none, and otherwise undetermined.
/// </summary>
internal sealed record Determination(Account Account, Contribution? Prior, bool HistoryIsExhaustive, IReadOnlyList<UnresolvedIdentity> Unresolved)
{
    public const string Returning = "returning";
    public const string New = "new";
    public const string Undetermined = "undetermined";

    public string Status
    {
        get
        {
            if (Prior is not null) return Returning;
            return HistoryIsExhaustive && Unresolved.Count == 0 ? New : Undetermined;
        }
    }

    public JsonObject ToJson()
    {
        var json = new JsonObject { ["login"] = Account.Login, ["id"] = Account.Id, ["determination"] = Status };
        if (Prior is not null) json["prior_contribution"] = Prior.ToJson();
        if (Status == Undetermined) json["unresolved_identities"] = new JsonArray([.. Unresolved.Select(identity => (JsonNode)identity.ToJson())]);
        return json;
    }
}

/// <summary>Decides who is new from retained evidence. It reads nothing itself.</summary>
internal static class ContributorDiscovery
{
    /// <summary>The first verified prior contribution of the account in the history read so far, cheapest evidence first.</summary>
    public static Contribution? FindPrior(Evidence history, Account account) => PriorContributions(history).FirstOrDefault(prior => prior.Account.Is(account));

    private static IEnumerable<Contribution> PriorContributions(Evidence history)
    {
        // The author of a commit with one parent wrote it. A merge commit can name only whoever merged, so it counts only
        // once the whole history shows that no pull request explains it (a direct commit).
        foreach (var commit in history.Commits.Where(commit => commit["parents"] is JsonArray { Count: <= 1 }).Concat(history.DirectCommits))
        {
            foreach (var contribution in FromCommit(commit, Text(commit, "sha"), null)) yield return contribution;
        }
        foreach (var item in history.PullRequests)
        {
            var reachable = Text(item.Metadata, "merge_commit_sha");
            if (Account.From(item.Metadata["user"]) is { } opener) yield return new(opener, "pull-request-author", reachable, item.Number, null, Text(item.Metadata, "html_url"));
            foreach (var contribution in item.Commits.SelectMany(commit => FromCommit(commit, reachable, item.Number))) yield return contribution;
        }
    }

    private static IEnumerable<Contribution> FromCommit(JsonObject commit, string reachable, int? pullRequest)
    {
        var (sha, url) = (Text(commit, "sha"), Text(commit, "html_url"));
        if (Account.From(commit["author"]) is { } author) yield return new(author, "commit-author", reachable, pullRequest, sha, url);
        foreach (var actor in commit["github_authors"] as JsonArray ?? [])
        {
            if (Account.From(actor?["user"] ?? actor?["unverified_account"]) is { } coAuthor) yield return new(coAuthor, "commit-co-author", reachable, pullRequest, sha, url);
        }
    }

    /// <summary>Contributions in the history that map to no account. A pull request's own commits stand in for its squash commit.</summary>
    public static List<UnresolvedIdentity> UnresolvedIdentities(Evidence history)
    {
        var result = new List<UnresolvedIdentity>();
        foreach (var item in history.PullRequests)
        {
            if (Account.From(item.Metadata["user"]) is not { IsDeleted: false }) result.Add(new("ghost", null, Text(item.Metadata, "html_url")));
        }
        foreach (var commit in history.DirectCommits.Concat(history.PullRequests.SelectMany(item => item.Commits)))
        {
            var url = Text(commit, "html_url");
            var recorded = commit["commit"]?["author"];
            if (Account.From(commit["author"]) is not { IsDeleted: false }) result.Add(new(recorded?["name"]?.ToString() ?? string.Empty, recorded?["email"]?.ToString(), url));
            foreach (var actor in commit["github_authors"] as JsonArray ?? [])
            {
                if (Account.From(actor?["user"] ?? actor?["unverified_account"]) is not { IsDeleted: false }) result.Add(new(actor?["name"]?.ToString() ?? string.Empty, actor?["email"]?.ToString(), url));
            }
        }
        return [.. result.DistinctBy(identity => (identity.Name, identity.Email))];
    }

    /// <summary>Checks that the newcomer list follows from the retained determinations. Evidence written before they existed has none to check.</summary>
    public static IEnumerable<string> Verify(JsonNode evidence, IReadOnlyCollection<string> newcomers)
    {
        if (evidence["contributor_determinations"] is not JsonArray determinations) yield break;
        var exhaustive = evidence["previous"] is null || evidence["contributor_history"]?["complete"]?.GetValueKind() == JsonValueKind.True;
        var confirmedNew = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var determination in determinations)
        {
            var account = Account.From(determination) ?? throw new EvidenceException("A contributor determination names no account");
            switch (determination!["determination"]?.ToString())
            {
                case Determination.Returning:
                    var prior = determination["prior_contribution"];
                    if (Account.From(prior?["account"]) is not { } contributor || !contributor.Is(account) || string.IsNullOrEmpty(prior!["url"]?.ToString()))
                    {
                        yield return $"Returning contributor @{account.Login} has no matching prior contribution in the evidence";
                    }
                    break;
                case Determination.New:
                    confirmedNew.Add(account.Login);
                    if (!exhaustive) yield return $"New contributor @{account.Login} is not supported by exhaustive prior history";
                    break;
            }
        }
        if (!confirmedNew.SetEquals(newcomers.Select(LoginOf))) yield return "New Contributors must match the contributors the evidence determines to be new";
    }

    /// <summary>The contributors a release author has to be told about, because the newcomer list cannot mention them; null when there are none.</summary>
    public static string? Disclosure(IEnumerable<string> undeterminedLogins)
    {
        var logins = undeterminedLogins.Select(login => "@" + login).ToList();
        return logins.Count == 0 ? null : $"undetermined contributors, neither confirmed new nor returning, to disclose outside the release note: {string.Join(", ", logins)}";
    }

    public static IEnumerable<string> UndeterminedLogins(JsonNode evidence) => (evidence["contributor_determinations"] as JsonArray ?? [])
        .Where(item => item?["determination"]?.ToString() == Determination.Undetermined).Select(item => item!["login"]!.ToString());

    public static string NewcomerLine(string login, string link) => $"* **@{login}** made their first contribution in {link}.";

    private static string LoginOf(string newcomerLine) => Regex.Match(newcomerLine, @"^\* \*\*@([^*]+)\*\*", RegexOptions.None, TimeSpan.FromSeconds(2)).Groups[1].Value;

    private static string Text(JsonObject node, string key) => node[key]?.ToString() ?? throw new EvidenceException($"missing '{key}'");
}
