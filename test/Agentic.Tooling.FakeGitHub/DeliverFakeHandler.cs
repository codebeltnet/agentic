using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

/// <summary>
/// Stateful fake GitHub for the <c>git-remote-deliver</c> tests, active when <c>DELIVER_TEST_STATE</c> is set. It answers from
/// <c>github.json</c> in that directory and logs every write to <c>writes.log</c>. An entry in <c>errors</c> makes an endpoint fail,
/// one in <c>races</c> changes the state after an endpoint was read that many times, and one in <c>after_write</c> after any write.
/// </summary>
internal static class DeliverFakeHandler
{
    private const string Repository = "repos/acme/widget";

    public static int Run(string directory, string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        try
        {
            var path = Path.Combine(directory, "github.json");
            var state = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
            if (state["hangs"] is not null)
            {
                File.WriteAllText(Path.Combine(directory, "hanging-pid"), Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
                Thread.Sleep(60000);
            }

            var output = Respond(state, args, entry =>
            {
                File.AppendAllText(Path.Combine(directory, "writes.log"), entry + "\n");
                Apply(state, state["after_write"]);
                File.WriteAllText(path, state.ToJsonString());
            });
            if (state["races"]?[args[1] == "graphql" ? args[1] : args[^1].Split('?')[0]] is JsonObject race)
            {
                race["reads"] = (int)race["reads"]! - 1;
                if ((int)race["reads"]! == 0) Apply(state, race["then"]);
                File.WriteAllText(path, state.ToJsonString());
            }

            Console.Out.WriteLine(output);
            return 0;
        }
        catch (InvalidOperationException exception)
        {
            Console.Error.WriteLine(exception.Message);
            return 1;
        }
    }

    private static void Apply(JsonObject state, JsonNode? changes)
    {
        foreach (var (name, value) in changes?.AsObject() ?? []) state[name] = value?.DeepClone();
    }

    private static string Respond(JsonObject state, string[] args, Action<string> save)
    {
        if (args[0] == "repo") return """{"nameWithOwner":"acme/widget"}""";
        if (args[1] == "graphql") return GraphQl(state, args, save);
        var endpoint = args[^1];
        var path = endpoint.Split('?')[0];
        if (state["errors"]?[path] is { } error) throw new InvalidOperationException((string)error!);
        if (args.Contains("POST")) return Post(state, path, save);

        var parts = path.Length > Repository.Length ? path[(Repository.Length + 1)..].Split('/') : [];
        return parts switch
        {
            [] => """{"full_name":"acme/widget","permissions":{"push":true}}""",
            ["pulls"] => Pages(state["open_pull_requests"]),
            ["pulls", _] => state["pull_request"]!.ToJsonString(),
            ["pulls", _, "reviews"] => Pages(state["reviews"]),
            ["issues", _, "comments"] => Pages(state["comments"]),
            ["commits", var sha, "check-runs"] => Listing(state, "check_runs", state["check_runs"]?[sha]),
            ["commits", var sha, "status"] => Listing(state, "statuses", state["statuses"]?[sha]),
            ["rules", "branches", "main"] => Pages(state["rules"]),
            ["rules", "branches", _] => Pages(state["head_rules"]),
            ["branches", "main"] => state["branch"]!.ToJsonString(),
            ["git", "ref", "tags", var tag] => state["tags"]?[tag]?.ToJsonString() ?? throw new InvalidOperationException("gh: Not Found (HTTP 404)"),
            ["actions", "runs"] => Listing(state, "workflow_runs", Where(state["runs"], run => endpoint.Contains($"head_sha={run["head_sha"]}", StringComparison.Ordinal))),
            ["actions", "runs", var id] => Find(state["runs"], id).ToJsonString(),
            ["actions", "jobs", var id] => Find(state["jobs"], id).ToJsonString(),
            ["actions", "runs", var id, "jobs"] => Listing(state, "jobs", Jobs(state, id, endpoint.Contains("filter=latest", StringComparison.Ordinal))),
            _ => throw new InvalidOperationException($"Unexpected endpoint: {endpoint}"),
        };
    }

    private static string Post(JsonObject state, string path, Action<string> save)
    {
        var parts = path[(Repository.Length + 1)..].Split('/');
        switch (parts)
        {
            case ["actions", "jobs", var id, "rerun"]:
                Restart(state, Find(state["runs"], Find(state["jobs"], id)["run_id"]!.ToString()));
                save($"rerun job {id}");
                return "{}";
            case ["actions", "runs", var id, "rerun-failed-jobs"]:
                Restart(state, Find(state["runs"], id));
                save($"rerun run {id}");
                return "{}";
            case ["pulls", _, "comments", var root, "replies"]:
                var body = (string)JsonNode.Parse(Console.In.ReadToEnd())!["body"]!;
                var comments = state["threads"]!.AsArray().Select(thread => thread!["comments"]!).Single(list => (string)list["nodes"]![0]!["fullDatabaseId"]! == root);
                var reply = new JsonObject { ["fullDatabaseId"] = $"{9_000_000_000 + comments["nodes"]!.AsArray().Count}", ["body"] = body, ["author"] = new JsonObject { ["login"] = "maintainer", ["__typename"] = "User" } };
                comments["nodes"]!.AsArray().Add(reply);
                if (state["bot_answers"] is { } answer) comments["nodes"]!.AsArray().Add(answer.DeepClone());
                comments["totalCount"] = comments["nodes"]!.AsArray().Count;
                save($"reply {root}");
                return new JsonObject { ["id"] = long.Parse((string)reply["fullDatabaseId"]!, CultureInfo.InvariantCulture) }.ToJsonString();
            default:
                throw new InvalidOperationException($"Unexpected write: {path}");
        }

        void Restart(JsonObject current, JsonObject run)
        {
            run["run_attempt"] = (int)run["run_attempt"]! + 1;
            run["status"] = "queued";
            run["conclusion"] = null;
            if (current["rerun_race"] is null) return;
            save("restarted by another agent");
            throw new InvalidOperationException("gh: This workflow is already running (HTTP 403)");
        }
    }

    private static string GraphQl(JsonObject state, string[] args, Action<string> save)
    {
        if (state["errors"]?["graphql"] is { } error) throw new InvalidOperationException((string)error!);
        // A query can succeed and still show no pull request.
        if (state["threads"] is not JsonArray threads) return """[{"data":{"viewer":{"login":"maintainer"},"repository":{"pullRequest":null}}}]""";
        if (args.Any(argument => argument.StartsWith("query=mutation", StringComparison.Ordinal)))
        {
            var id = args[^1]["thread=".Length..];
            threads.Single(thread => (string)thread!["id"]! == id)!["isResolved"] = true;
            save($"resolve {id}");
            return "{}";
        }

        // One thread per page proves that every page is read.
        var pages = threads.Select(thread => (JsonNode[])[thread!.DeepClone()]).DefaultIfEmpty([]).Select(nodes => (JsonNode)new JsonObject
        {
            ["data"] = new JsonObject
            {
                ["viewer"] = new JsonObject { ["login"] = "maintainer" },
                ["repository"] = new JsonObject
                {
                    ["pullRequest"] = new JsonObject { ["reviewDecision"] = null, ["reviewThreads"] = new JsonObject { ["totalCount"] = threads.Count, ["nodes"] = new JsonArray(nodes) } },
                },
            },
        });
        return new JsonArray([.. pages]).ToJsonString();
    }

    /// <summary>GitHub repeats the jobs that a later attempt did not rerun, so "latest" is every job of the last attempt that has any.</summary>
    private static JsonArray Jobs(JsonObject state, string run, bool isLatest)
    {
        var jobs = Where(state["jobs"], job => job["run_id"]!.ToString() == run);
        if (!isLatest || jobs.Count == 0) return jobs;
        var last = jobs.Max(job => (int)job!["run_attempt"]!);
        return Where(jobs, job => (int)job["run_attempt"]! == last);
    }

    private static JsonArray Where(JsonNode? items, Func<JsonNode, bool> predicate) => [.. (items?.AsArray() ?? []).Where(item => predicate(item!)).Select(item => item!.DeepClone())];

    private static JsonObject Find(JsonNode? items, string id) =>
        items?.AsArray().FirstOrDefault(item => item!["id"]!.ToString() == id)?.AsObject() ?? throw new InvalidOperationException("gh: Not Found (HTTP 404)");

    private static string Pages(JsonNode? items) => new JsonArray([.. Chunks(items).Select(chunk => (JsonNode)new JsonArray(chunk))]).ToJsonString();

    private static string Listing(JsonObject state, string property, JsonNode? items)
    {
        var total = (items?.AsArray().Count ?? 0) + int.Parse(state["withheld"]?[property]?.ToString() ?? "0", CultureInfo.InvariantCulture);
        return new JsonArray([.. Chunks(items).Select(chunk => (JsonNode)new JsonObject { ["total_count"] = total, [property] = new JsonArray(chunk) })]).ToJsonString();
    }

    private static IEnumerable<JsonNode[]> Chunks(JsonNode? items) => (items?.AsArray() ?? []).Select(item => item!.DeepClone()).Chunk(100).DefaultIfEmpty([]);
}
