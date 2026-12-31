// A fake GitHub CLI for the git-remote-pr tests. The pull request lives in PR_TEST_STATE/pr.json, every write is logged
// to PR_TEST_STATE/writes.log, and marker files in PR_TEST_STATE switch on failure modes. Git answers come from
// PR_TEST_REPO, the test's working repository.
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

var releaseState = Environment.GetEnvironmentVariable("RELEASE_TEST_STATE");
if (!string.IsNullOrEmpty(releaseState))
{
    return ReleaseFakeHandler.Run(releaseState, args);
}

var commitState = Environment.GetEnvironmentVariable("COMMIT_TEST_STATE");
if (!string.IsNullOrEmpty(commitState))
{
    return CommitFakeHandler.Run(commitState, args);
}

var protectState = Environment.GetEnvironmentVariable("PROTECT_TEST_STATE");
if (!string.IsNullOrEmpty(protectState))
{
    return await ProtectFakeHandler.RunAsync(protectState, args);
}

var deliverState = Environment.GetEnvironmentVariable("DELIVER_TEST_STATE");
if (!string.IsNullOrEmpty(deliverState))
{
    return DeliverFakeHandler.Run(deliverState, args);
}

var state = Environment.GetEnvironmentVariable("PR_TEST_STATE") ?? throw new InvalidOperationException("PR_TEST_STATE is not set.");
var repository = Environment.GetEnvironmentVariable("PR_TEST_REPO") ?? throw new InvalidOperationException("PR_TEST_REPO is not set.");
const string Branch = "v0.10.2/service-update";

try
{
    Console.OutputEncoding = new UTF8Encoding(false);
    var output = await RespondAsync(args);
    if (output.Length > 0)
    {
        Console.Out.WriteLine(output);
    }

    return 0;
}
catch (Exception exception)
{
    Console.Error.WriteLine(exception.Message);
    return 1;
}

async Task<string> RespondAsync(string[] arguments)
{
    if (arguments[0] == "auth")
    {
        if (Has("slow"))
        {
            await File.WriteAllTextAsync(Path.Combine(state, "slow-pid"), Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
            await Task.Delay(TimeSpan.FromMinutes(5));
        }

        return Has("no-auth") ? throw new InvalidOperationException("Not logged in; run gh auth login") : "Logged in";
    }

    return arguments[0] switch
    {
        "api" => await ApiAsync(arguments[^1]),
        "pr" when arguments[1] == "create" => await CreateAsync(arguments),
        "pr" when arguments[1] == "edit" => Edit(arguments),
        _ => throw new InvalidOperationException($"Unexpected gh command: {string.Join(' ', arguments)}"),
    };
}

async Task<string> ApiAsync(string endpoint)
{
    switch (endpoint)
    {
        case "user":
            return "{\"login\":\"reviewer\"}";
        case "repos/acme/widget":
            return new JsonObject { ["full_name"] = "acme/widget", ["default_branch"] = Has("default-develop") ? "develop" : "main", ["fork"] = false, ["permissions"] = new JsonObject { ["push"] = !Has("no-push"), ["pull"] = true } }.ToJsonString();
        case "repos/acme/widget-fork":
            var fork = new JsonObject { ["full_name"] = "acme/widget-fork", ["default_branch"] = "main", ["fork"] = true, ["permissions"] = new JsonObject { ["push"] = true, ["pull"] = true } };
            if (!Has("no-parent"))
            {
                fork["parent"] = new JsonObject { ["full_name"] = "acme/widget" };
            }

            return fork.ToJsonString();
        case "repos/acme/widget/assignees/reviewer":
            return Has("no-assignee") ? throw new InvalidOperationException("not assignable") : string.Empty;
        default:
            break; // Match parameterized endpoints below.
    }

    if (endpoint.StartsWith("repos/acme/widget/pulls?", StringComparison.Ordinal))
    {
        var open = await ReadHostedAsync();
        if (open is null || endpoint.Contains("state=closed", StringComparison.Ordinal) != ((string?)open["state"] == "closed"))
        {
            return "[[]]";
        }

        if (!Has("second-pr")) return new JsonArray(new JsonArray(open)).ToJsonString();
        var second = open.DeepClone();
        second["number"] = 8;
        second["base"]!["ref"] = "release/1.0";
        return new JsonArray(new JsonArray(open, second)).ToJsonString();
    }

    if (endpoint.StartsWith("repos/acme/widget/rules/branches/", StringComparison.Ordinal))
    {
        if (Has("restricted-creation")) return """[[{"type":"creation"}]]""";
        return Has("protected-head") ? """[[{"type":"pull_request"}]]""" : """[[{"type":"non_fast_forward"}]]""";
    }

    if (Has("restricted-creation") && endpoint.StartsWith("repos/acme/widget/branches/", StringComparison.Ordinal)) throw new InvalidOperationException("gh: Branch not found (HTTP 404)");
    if (endpoint.StartsWith("repos/acme/widget/branches/", StringComparison.Ordinal)) return """{"protection":{"enabled":false}}""";

    if (Regex.IsMatch(endpoint, @"^repos/acme/widget/pulls/\d+/files\?", RegexOptions.None, TimeSpan.FromSeconds(2)))
    {
        return await FilesAsync();
    }

    var pr = (await ReadHostedAsync())!;
    if (!Regex.IsMatch(endpoint, @"^repos/acme/widget/pulls/\d+$", RegexOptions.None, TimeSpan.FromSeconds(2)))
    {
        throw new InvalidOperationException($"Unexpected API endpoint: {endpoint}");
    }

    var published = (string)pr["head"]!["sha"]!;
    var recordedBase = (string)pr["base"]!["sha"]!;
    if (ReadText("hosted-commits") is { Length: > 0 } hostedCommits)
    {
        pr["commits"] = int.Parse(hostedCommits, CultureInfo.InvariantCulture);
    }
    else
    {
        pr["commits"] = int.Parse(await GitAsync("rev-list", "--count", $"{recordedBase}..{published}"), CultureInfo.InvariantCulture);
    }

    if (ReadText("hosted-file-count") is { Length: > 0 } hostedCountSpec)
    {
        pr["changed_files"] = int.Parse(hostedCountSpec.Split(':')[0], CultureInfo.InvariantCulture);
    }
    else if (File.Exists(Path.Combine(state, "hosted-files.json")))
    {
        pr["changed_files"] = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(state, "hosted-files.json")))!.AsArray().Count;
    }
    else
    {
        var names = await GitAsync("diff", "--name-only", $"{recordedBase}...{published}");
        pr["changed_files"] = names.Length == 0 ? 0 : names.Split('\n').Length;
    }

    if (HasActive("bad-title"))
    {
        pr["title"] = "altered-title";
    }

    if (HasActive("bad-body"))
    {
        pr["body"] = "altered";
    }

    if (HasActive("bad-base"))
    {
        pr["base"]!["ref"] = "other";
    }

    if (HasActive("bad-base-sha"))
    {
        pr["base"]!["sha"] = new string('1', 40);
    }

    if (HasActive("bad-head"))
    {
        pr["head"]!["ref"] = "other";
    }

    if (HasActive("bad-sha"))
    {
        pr["head"]!["sha"] = new string('0', 40);
    }

    if (ReadText("post-changed-files") is { Length: > 0 } postChanged && HasPostWrite("post-changed-files"))
    {
        pr["changed_files"] = int.Parse(postChanged.Split('|')[^1], CultureInfo.InvariantCulture);
    }

    return pr.ToJsonString();
}

// GitHub reads its own repository, whatever the remote configuration of the checkout says.
async Task<string> RemoteShaAsync(string branch) => (await GitAsync("ls-remote", Path.Combine(state, "..", "remote.git"), $"refs/heads/{branch}")).Split('\t')[0];

// GitHub compares a pull request with the base commit it recorded. Only a push to the head moves that to the tip of the base branch.
async Task<JsonObject?> ReadHostedAsync()
{
    var pr = Read();
    if (pr is null) return null;
    var published = await RemoteShaAsync(Branch);
    if (published.Length > 0 && published != (string?)pr["head"]!["sha"])
    {
        pr["head"]!["sha"] = published;
        pr["base"]!["sha"] = await RemoteShaAsync((string)pr["base"]!["ref"]!);
        Save(pr);
    }

    return pr;
}

async Task<string> FilesAsync()
{
    var files = new JsonArray();
    if (!HasActive("bad-files"))
    {
        if (ReadText("hosted-file-count") is { Length: > 0 } countSpec)
        {
            var specParts = countSpec.Split(':');
            var total = int.Parse(specParts[0], CultureInfo.InvariantCulture);
            var listed = specParts.Length > 1 ? int.Parse(specParts[1], CultureInfo.InvariantCulture) : Math.Min(total, 3000);
            for (var i = 1; i <= listed; i++)
            {
                files.Add(new JsonObject { ["filename"] = $"file-{i:D4}.txt", ["status"] = "added", ["previous_filename"] = null });
            }
        }
        else if (File.Exists(Path.Combine(state, "hosted-files.json")))
        {
            foreach (var entry in JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(state, "hosted-files.json")))!.AsArray())
            {
                files.Add(entry!.DeepClone());
            }
        }
        else
        {
            var hosted = (await ReadHostedAsync())!;
            var diffOutput = await GitAsync("diff", "--name-status", $"{(string)hosted["base"]!["sha"]!}...{(string)hosted["head"]!["sha"]!}");
            var count = 0;
            foreach (var line in diffOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                // GitHub's pull-request files API caps listings at 3,000 files across all pages.
                if (count >= 3000) break;
                var parts = line.TrimEnd('\r').Split('\t');
                var status = parts[0][0] switch { 'A' => "added", 'D' => "removed", 'R' => "renamed", _ => "modified" };
                files.Add(new JsonObject { ["filename"] = parts[^1], ["status"] = status, ["previous_filename"] = status == "renamed" ? parts[1] : null });
                count++;
            }
        }

        if (HasActive("incomplete-files") && files.Count > 0) files.RemoveAt(files.Count - 1);
        // The same number of files, but one of them is not what Git says.
        if (HasActive("bad-path") && files.Count > 0) files[^1]!["filename"] = "other.txt";
        if (HasActive("bad-status") && files.FirstOrDefault(file => (string?)file!["status"] == "added") is { } added) added["status"] = "modified";
        if (HasActive("bad-rename") && files.FirstOrDefault(file => (string?)file!["status"] == "renamed") is { } renamed) renamed["previous_filename"] = "other.txt";
    }

    // One file per page for small PRs (proving pagination); 100 per page for large PRs (matching GitHub).
    var pageSize = files.Count > 10 ? 100 : 1;
    var pages = new JsonArray();
    for (var i = 0; i < files.Count; i += pageSize)
    {
        var page = new JsonArray();
        for (var j = i; j < Math.Min(i + pageSize, files.Count); j++)
        {
            page.Add(files[j]!.DeepClone());
        }

        pages.Add(page);
    }

    if (pages.Count == 0) pages.Add(new JsonArray());
    return pages.ToJsonString();
}

async Task<string> CreateAsync(string[] arguments)
{
    if (Has("reject-create"))
    {
        throw new InvalidOperationException("HTTP 502: Bad Gateway");
    }

    Log("create");
    Save(new JsonObject
    {
        ["number"] = 7,
        ["html_url"] = "https://github.com/acme/widget/pull/7",
        ["state"] = "open",
        ["title"] = After(arguments, "--title"),
        ["body"] = File.ReadAllText(After(arguments, "--body-file")),
        ["draft"] = arguments.Contains("--draft"),
        ["base"] = new JsonObject { ["ref"] = After(arguments, "--base"), ["sha"] = await RemoteShaAsync(After(arguments, "--base")) },
        ["head"] = new JsonObject { ["ref"] = Branch, ["sha"] = await GitAsync("rev-parse", "HEAD"), ["repo"] = new JsonObject { ["full_name"] = "acme/widget" } },
        ["assignees"] = new JsonArray(),
    });
    // GitHub applied the write, but its answer never arrives.
    return Has("lose-create-answer") ? throw new InvalidOperationException("unexpected EOF") : "https://github.com/acme/widget/pull/7";
}

string Edit(string[] arguments)
{
    var pr = Read()!;
    if (arguments.Contains("--body-file"))
    {
        Log("edit-body");
        pr["body"] = File.ReadAllText(After(arguments, "--body-file"));
    }

    if (arguments.Contains("--title"))
    {
        Log("edit-title");
        pr["title"] = After(arguments, "--title");
    }

    if (arguments.Contains("--add-assignee"))
    {
        Log("assign");
        if (Has("reject-assignee"))
        {
            throw new InvalidOperationException("assignment rejected");
        }

        // Adding an assignee keeps the others, as GitHub does.
        pr["assignees"]!.AsArray().Add(new JsonObject { ["login"] = After(arguments, "--add-assignee") });
    }

    // An empty description comes back as null.
    if ((string?)pr["body"] is "")
    {
        pr["body"] = null;
    }

    Save(pr);
    return (string)pr["html_url"]!;
}

bool Has(string marker) => File.Exists(Path.Combine(state, marker));

bool HasActive(string marker) => Has(marker) || HasPostWrite($"post-{marker}");

bool HasPostWrite(string marker)
{
    var path = Path.Combine(state, marker);
    if (!File.Exists(path)) return false;
    var text = File.ReadAllText(path).Trim();
    var baseline = int.Parse(text.Split('|')[0], CultureInfo.InvariantCulture);
    var currentWrites = File.Exists(Path.Combine(state, "writes.log")) ? File.ReadAllLines(Path.Combine(state, "writes.log")).Length : 0;
    return currentWrites > baseline;
}

string? ReadText(string marker)
{
    var path = Path.Combine(state, marker);
    return File.Exists(path) ? File.ReadAllText(path).Trim() : null;
}

void Log(string entry) => File.AppendAllText(Path.Combine(state, "writes.log"), entry + "\n");

static string After(string[] arguments, string name) => arguments[Array.IndexOf(arguments, name) + 1];

JsonObject? Read() => File.Exists(Path.Combine(state, "pr.json")) ? JsonNode.Parse(File.ReadAllText(Path.Combine(state, "pr.json")))!.AsObject() : null;

void Save(JsonObject pr) => File.WriteAllText(Path.Combine(state, "pr.json"), pr.ToJsonString());

async Task<string> GitAsync(params string[] arguments)
{
    var info = new ProcessStartInfo("git")
    {
        WorkingDirectory = repository,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        UseShellExecute = false,
        StandardOutputEncoding = Encoding.UTF8,
        StandardErrorEncoding = Encoding.UTF8,
    };
    foreach (var argument in arguments)
    {
        info.ArgumentList.Add(argument);
    }

    using var process = Process.Start(info)!;
    var output = process.StandardOutput.ReadToEndAsync();
    var error = process.StandardError.ReadToEndAsync();
    await process.WaitForExitAsync();
    return process.ExitCode == 0 ? (await output).Trim() : throw new InvalidOperationException(await error);
}
