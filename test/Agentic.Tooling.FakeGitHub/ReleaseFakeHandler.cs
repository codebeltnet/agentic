using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

// Fake GitHub CLI handler for git-remote-release integration tests.
internal static class ReleaseFakeHandler
{
    private const string Prefix = "repos/example/widget";

    public static int Run(string state, string[] args)
    {
        File.WriteAllText(Path.Combine(state, "calls", Guid.NewGuid().ToString("N") + ".json"), JsonSerializer.Serialize(args));
        var routes = JsonNode.Parse(File.ReadAllText(Path.Combine(state, "routes.json")))!.AsObject();
        string key;
        if (args is ["api", "--method", "GET", "--paginate", "--slurp", var endpoint])
        {
            key = endpoint;
        }
        else if (args is ["api", "graphql", ..])
        {
            return CommitLists(args, routes);
        }
        else
        {
            Console.Error.WriteLine($"unexpected gh call: {string.Join(' ', args)}");
            return 2;
        }

        if (routes[key] is not JsonObject route)
        {
            Console.Error.WriteLine($"gh: Not Found (HTTP 404) for {key}");
            return 1;
        }

        if (route["delay_ms"] is { } delay)
        {
            Thread.Sleep(delay.GetValue<int>());
        }

        if (route["error"] is { } error)
        {
            Console.Error.WriteLine(error.GetValue<string>());
            return 1;
        }

        Console.Out.Write(route["pages"]!.ToJsonString());
        return 0;
    }

    private static int PullRequests(string[] args, JsonObject routes)
    {
        var repository = new JsonObject();
        foreach (Match match in args.SelectMany(arg => Regex.Matches(arg, @"p(\d+):pullRequest\(")))
        {
            var number = match.Groups[1].Value;
            var (detail, listing) = (routes[$"{Prefix}/pulls/{number}"], routes[$"{Prefix}/pulls/{number}/commits?per_page=100"]);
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
                    ["__typename"] = opener.EndsWith("[bot]", StringComparison.Ordinal) ? "Bot" : "User",
                    ["login"] = opener.Replace("[bot]", string.Empty, StringComparison.Ordinal),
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
                                ["user"] = commit["author"] is { } user && user["rest_only"] is null
                                    ? new JsonObject { ["login"] = user["login"]!.DeepClone(), ["databaseId"] = user["id"]?.DeepClone() }
                                    : null,
                            },
                        },
                    })]),
                },
            };
            if (!pr.AsObject().ContainsKey("merged_at"))
            {
                repository["p" + number]!.AsObject().Remove("mergedAt");
            }
        }

        Console.Out.Write(new JsonObject { ["data"] = new JsonObject { ["repository"] = repository } }.ToJsonString());
        return 0;
    }

    private static int CommitLists(string[] args, JsonObject routes)
    {
        if (args.Any(arg => arg.Contains(":pullRequest(", StringComparison.Ordinal)))
        {
            return PullRequests(args, routes);
        }

        JsonObject? Route(string sha)
        {
            if (!args.Any(arg => arg.Contains("associatedPullRequests", StringComparison.Ordinal)))
            {
                return routes["graphql:" + sha] as JsonObject;
            }

            if (routes[$"{Prefix}/commits/{sha}/pulls?per_page=100"] is not JsonObject route || route["error"] is not null)
            {
                return routes[$"{Prefix}/commits/{sha}/pulls?per_page=100"] as JsonObject;
            }

            var nodes = new JsonArray([.. route["pages"]!.AsArray().SelectMany(page => page!.AsArray()).Select(pr => pr!.DeepClone())]);
            var list = new JsonObject { ["totalCount"] = nodes.Count, ["nodes"] = nodes, ["pageInfo"] = new JsonObject { ["hasNextPage"] = false, ["endCursor"] = null } };
            return new JsonObject { ["pages"] = new JsonArray(new JsonObject { ["data"] = new JsonObject { ["repository"] = new JsonObject { ["object"] = new JsonObject { ["associatedPullRequests"] = list } } } }) };
        }

        var shas = args.Where(arg => arg.Length > 2 && arg[0] == 's' && char.IsAsciiDigit(arg[1]) && arg.Contains('='))
            .Select(arg => arg[(arg.IndexOf('=') + 1)..]).ToArray();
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
                if (page!["data"]?["repository"] is JsonObject repository)
                {
                    repository["c0"] = repository["object"]!.DeepClone();
                }
            }

            Console.Out.Write(pages.ToJsonString());
            return 0;
        }

        var commits = new JsonObject();
        for (var index = 0; index < answers.Length; index++)
        {
            commits[$"c{index}"] = answers[index]["pages"]![0]!["data"]!["repository"]!["object"]!.DeepClone();
        }

        Console.Out.Write(new JsonObject { ["data"] = new JsonObject { ["repository"] = commits } }.ToJsonString());
        return 0;
    }
}
