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
        var open = Read();
        if (open is null)
        {
            return "[[]]";
        }

        var remote = await GitAsync("ls-remote", "origin", $"refs/heads/{Branch}");
        if (remote.Length > 0)
        {
            open["head"]!["sha"] = remote.Split('\t')[0];
        }

        return new JsonArray(new JsonArray(open)).ToJsonString();
    }

    if (Regex.IsMatch(endpoint, @"^repos/acme/widget/pulls/\d+/files\?", RegexOptions.None, TimeSpan.FromSeconds(2)))
    {
        return await FilesAsync();
    }

    var pr = Read()!;
    if (!Regex.IsMatch(endpoint, @"^repos/acme/widget/pulls/\d+$", RegexOptions.None, TimeSpan.FromSeconds(2)))
    {
        throw new InvalidOperationException($"Unexpected API endpoint: {endpoint}");
    }

    var published = await PublishedShaAsync();
    pr["head"]!["sha"] = published;
    pr["commits"] = int.Parse(await GitAsync("rev-list", "--count", $"main..{published}"), CultureInfo.InvariantCulture);
    pr["changed_files"] = (await GitAsync("diff", "--name-only", $"main...{published}")).Split('\n').Length;
    if (Has("bad-body"))
    {
        pr["body"] = "altered";
    }

    if (Has("bad-base"))
    {
        pr["base"]!["ref"] = "other";
    }

    if (Has("bad-head"))
    {
        pr["head"]!["ref"] = "other";
    }

    if (Has("bad-sha"))
    {
        pr["head"]!["sha"] = new string('0', 40);
    }

    return pr.ToJsonString();
}

async Task<string> PublishedShaAsync() => (await GitAsync("ls-remote", "origin", $"refs/heads/{Branch}")).Split('\t')[0];

async Task<string> FilesAsync()
{
    var files = new JsonArray();
    if (!Has("bad-files"))
    {
        foreach (var line in (await GitAsync("diff", "--name-status", $"main...{await PublishedShaAsync()}")).Split('\n'))
        {
            var parts = line.TrimEnd('\r').Split('\t');
            var status = parts[0][0] switch { 'A' => "added", 'D' => "removed", 'R' => "renamed", _ => "modified" };
            files.Add(new JsonObject { ["filename"] = parts[^1], ["status"] = status, ["previous_filename"] = status == "renamed" ? parts[1] : null });
        }

        // The same number of files, but one of them is not what Git says.
        if (Has("bad-path")) files[^1]!["filename"] = "other.txt";
        if (Has("bad-status")) files.First(file => (string?)file!["status"] == "added")!["status"] = "modified";
        if (Has("bad-rename")) files.First(file => (string?)file!["status"] == "renamed")!["previous_filename"] = "other.txt";
    }

    // One file per page, so that a caller that stops after the first page sees too few.
    return new JsonArray([.. files.Select(file => (JsonNode)new JsonArray(file!.DeepClone()))]).ToJsonString();
}

async Task<string> CreateAsync(string[] arguments)
{
    Log("create");
    Save(new JsonObject
    {
        ["number"] = 7,
        ["html_url"] = "https://github.com/acme/widget/pull/7",
        ["state"] = "open",
        ["title"] = After(arguments, "--title"),
        ["body"] = File.ReadAllText(After(arguments, "--body-file")),
        ["draft"] = arguments.Contains("--draft"),
        ["base"] = new JsonObject { ["ref"] = After(arguments, "--base"), ["sha"] = await GitAsync("rev-parse", "main") },
        ["head"] = new JsonObject { ["ref"] = Branch, ["sha"] = await GitAsync("rev-parse", "HEAD"), ["repo"] = new JsonObject { ["full_name"] = "acme/widget" } },
        ["assignees"] = new JsonArray(),
    });
    return "https://github.com/acme/widget/pull/7";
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
