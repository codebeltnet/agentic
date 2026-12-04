#!/usr/bin/env dotnet
#:property TargetFramework=net10.0
#:property RollForward=Major
#:property Nullable=enable
#:property LangVersion=latest
#:property PublishAot=false
#:include windows-owned-process.cs
#:include ExecutableResolver.cs
#:include GitProcess.cs
#:include CommitRules.cs

using System.Text;
using System.Text.Json.Nodes;

const string usage = """
    validate-commit subject  --subject <subject> [--prefix-mode Forbidden|Required]
    validate-commit trailers --message <message> [--allow-verified-co-authors]
    validate-commit trailers --commit <ref> [--repository-path <path>] [--allow-verified-co-authors]
    Common: [--timeout-seconds <n>] (default 120). PowerShell-style names such as -Subject are accepted too.
    stdout carries the JSON result. Errors go to stderr, one per line, with exit code 1.
    """;

Console.OutputEncoding = new UTF8Encoding(false);
var command = args.Length == 0 ? "help" : args[0];
if (command is "help" or "--help" or "-h")
{
    Console.Error.WriteLine(usage);
    return 0;
}

try
{
    var (values, switches) = Parse(command, args[1..]);
    var seconds = values.TryGetValue("timeoutseconds", out var text) ? int.Parse(text) : 120;
    if (seconds is < 1 or > 3600) throw new ArgumentException("--timeout-seconds must be between 1 and 3600.");
    using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
    Console.CancelKeyPress += (_, eventArgs) =>
    {
        eventArgs.Cancel = true;
        stop.Cancel();
    };

    var (errors, result) = command == "subject"
        ? Subject(values, switches)
        : await TrailersAsync(values, switches, stop.Token);
    if (errors.Count > 0)
    {
        foreach (var error in errors) Console.Error.WriteLine(error);
        return 1;
    }

    Console.Out.WriteLine(result.ToJsonString(CommitRules.Json));
    return 0;
}
catch (OperationCanceledException)
{
    Console.Error.WriteLine("The check timed out or was cancelled before it finished.");
    return 1;
}
catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or FormatException or IOException)
{
    Console.Error.WriteLine(exception.Message);
    return 1;
}

static (List<string>, JsonObject) Subject(Dictionary<string, string> values, HashSet<string> switches)
{
    var mode = values.GetValueOrDefault("prefixmode", "Forbidden");
    if (mode is not ("Forbidden" or "Required")) throw new ArgumentException("--prefix-mode must be Forbidden or Required.");
    var ranges = CommitRules.ReadEmojiRanges(Path.Combine(SkillRoot(), "references", "unicode-emoji-ranges.json"));
    return CommitRules.CheckSubject(Require(values, "subject"), mode == "Required", ranges);
}

static async Task<(List<string>, JsonObject)> TrailersAsync(Dictionary<string, string> values, HashSet<string> switches, CancellationToken token)
{
    if (values.ContainsKey("message") == values.ContainsKey("commit")) throw new ArgumentException("trailers needs exactly one of --message or --commit.");
    if (values.ContainsKey("repositorypath") && !values.ContainsKey("commit")) throw new ArgumentException("--repository-path works only with --commit.");

    var message = values.GetValueOrDefault("message");
    if (values.TryGetValue("commit", out var commit))
    {
        var directory = values.GetValueOrDefault("repositorypath", Directory.GetCurrentDirectory());
        var read = await Git.RunAsync(directory, token, ["log", "-1", "--format=%B", commit], probe: true);
        if (read.Code != 0) throw new InvalidOperationException($"Failed to read commit message for '{commit}': {(read.Output + read.Error).Trim()}");
        message = read.Output.TrimEnd('\n', '\r');
    }

    var lines = CommitRules.GetTrailerLines(message!);
    if (lines.Count == 0) return ([], Trailers(0, []));
    if (!switches.Contains("allowverifiedcoauthors"))
    {
        var details = string.Join(Environment.NewLine, lines.Select(line => $"- {line}"));
        return ([$"Co-authored-by trailers are forbidden by default. Remove every Co-authored-by trailer before committing (or amend the commit to strip it), unless the user explicitly requested a verified GitHub User co-author:{Environment.NewLine}{details}"], Trailers(0, []));
    }

    var (errors, verified) = await CommitRules.VerifyTrailersAsync(lines, endpoint => LookupAsync(endpoint, token));
    return (errors, Trailers(lines.Count, verified));

    static JsonObject Trailers(int count, JsonArray verified) => new() { ["Valid"] = true, ["TrailerCount"] = count, ["VerifiedCoAuthors"] = verified };
}

static async Task<JsonNode?> LookupAsync(string endpoint, CancellationToken token)
{
    System.Diagnostics.ProcessStartInfo startInfo;
    try
    {
        startInfo = Git.CreateStartInfo(OperatingSystem.IsWindows() ? "gh.exe" : "gh", Directory.GetCurrentDirectory(), ["api", "--method", "GET", endpoint]);
    }
    catch (FileNotFoundException)
    {
        throw new InvalidOperationException("GitHub CLI (gh) is unavailable; cannot verify Co-authored-by identity.");
    }

    var result = await Git.RunProcessAsync(startInfo, token);
    if (result.Code != 0) throw new InvalidOperationException($"GitHub API lookup failed for '{endpoint}': {(result.Output + result.Error).Trim()}");
    return JsonNode.Parse(result.Output);
}

static string Require(Dictionary<string, string> values, string name) =>
    values.TryGetValue(name, out var value) ? value : throw new ArgumentException($"Missing --{name}.\n{usage}");

static string SkillRoot()
{
    // A built copy runs from its output folder, so look for the skill's references beside the source first.
    foreach (var start in new[] { AppContext.GetData("EntryPointFileDirectoryPath") as string, AppContext.BaseDirectory })
    {
        if (start is null) continue;
        for (var directory = new DirectoryInfo(start); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "references", "unicode-emoji-ranges.json"))) return directory.FullName;
        }
    }

    throw new IOException("references/unicode-emoji-ranges.json was not found next to this tool.");
}

static (Dictionary<string, string>, HashSet<string>) Parse(string command, string[] arguments)
{
    string[] known = command switch
    {
        "subject" => ["subject", "prefixmode"],
        "trailers" => ["message", "commit", "repositorypath"],
        _ => throw new ArgumentException($"Unknown command '{command}'.\n{usage}"),
    };
    string[] flags = command == "trailers" ? ["allowverifiedcoauthors"] : [];
    var values = new Dictionary<string, string>(StringComparer.Ordinal);
    var switches = new HashSet<string>(StringComparer.Ordinal);
    for (var index = 0; index < arguments.Length; index++)
    {
        var name = arguments[index].TrimStart('-').Replace("-", string.Empty).ToLowerInvariant();
        if (!arguments[index].StartsWith('-') || name.Length == 0) throw new ArgumentException($"Unexpected argument '{arguments[index]}'.\n{usage}");
        if (flags.Contains(name))
        {
            switches.Add(name);
        }
        else if (known.Contains(name) || name == "timeoutseconds")
        {
            if (index + 1 >= arguments.Length) throw new ArgumentException($"{arguments[index]} needs a value.");
            if (!values.TryAdd(name, arguments[++index])) throw new ArgumentException($"{arguments[index - 1]} was given more than once.");
        }
        else
        {
            throw new ArgumentException($"Unknown option '{arguments[index]}' for {command}.\n{usage}");
        }
    }

    return (values, switches);
}
