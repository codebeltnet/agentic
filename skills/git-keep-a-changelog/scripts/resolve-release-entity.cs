#!/usr/bin/env dotnet
#:property TargetFramework=net10.0
#:property RollForward=Major
#:property Nullable=enable
#:property LangVersion=latest
#:property PublishAot=false
#:include windows-owned-process.cs
#:include ExecutableResolver.cs
#:include GitProcess.cs

using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

// Classifies one release entity (a file or folder) as Added, Removed, Changed or Unchanged between the resolved
// release base and the final state, and checks a proposed changelog section against that classification.
const string usage = """
    resolve-release-entity --base-commit <commit> --entity-path <path> [--repository <path>] [--head-commit <ref>]
                           [--include-worktree] [--section Added|Changed|Deprecated|Removed|Fixed|Security] [--timeout-seconds <n>]
    PowerShell-style names such as -BaseCommit are accepted too. stdout carries the JSON result; errors go to stderr with exit code 1.
    """;
string[] sections = ["Added", "Changed", "Deprecated", "Removed", "Fixed", "Security"];
// A first release without an excluded commit uses the empty tree as its base (see resolve-release-scope.cs).
string[] emptyTrees = ["4b825dc642cb6eb9a060e54bf8d69288fbee4904", "6ef19b41225c5369f1c104d45d8d85efa9b057b53b14b4b9b939dd74decc5321"];

Console.OutputEncoding = new UTF8Encoding(false);
if (args is [] or ["help" or "--help" or "-h"])
{
    Console.Error.WriteLine(usage);
    return args.Length == 0 ? 1 : 0;
}

try
{
    var (values, switches) = Parse(args);
    var seconds = values.TryGetValue("timeoutseconds", out var timeout) ? int.Parse(timeout) : 120;
    if (seconds is < 1 or > 3600) throw new ArgumentException("--timeout-seconds must be between 1 and 3600.");
    using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
    Console.CancelKeyPress += (_, eventArgs) =>
    {
        eventArgs.Cancel = true;
        stop.Cancel();
    };
    var token = stop.Token;

    var repository = values.GetValueOrDefault("repository", ".");
    var entityPath = Require(values, "entitypath");
    var section = values.GetValueOrDefault("section");
    if (section is not null && !sections.Contains(section, StringComparer.OrdinalIgnoreCase)) throw new ArgumentException($"--section must be one of {string.Join(", ", sections)}.");
    section = section is null ? null : sections.First(name => name.Equals(section, StringComparison.OrdinalIgnoreCase));
    var includeWorktree = switches.Contains("includeworktree");

    var root = (await GitAsync(["rev-parse", "--show-toplevel"])).Line;
    var normalized = entityPath.Replace('\\', '/').Trim('/');
    if (normalized.Length == 0 || Path.IsPathRooted(entityPath) || normalized.Split('/').Contains(".."))
    {
        throw new ArgumentException($"EntityPath must be a non-empty repository-relative path without parent traversal: {entityPath}");
    }

    var baseCommit = Require(values, "basecommit");
    var resolvedBase = emptyTrees.Contains(baseCommit) ? baseCommit : await ResolveCommitAsync(baseCommit);
    var resolvedHead = await ResolveCommitAsync(values.GetValueOrDefault("headcommit", "HEAD"));
    var baseExists = await ExistsAsync(resolvedBase);
    var headExists = await ExistsAsync(resolvedHead);
    var finalExists = includeWorktree ? Path.Exists(Path.Combine(root, normalized.Replace('/', Path.DirectorySeparatorChar))) : headExists;

    var hasDelta = false;
    if (baseExists && finalExists)
    {
        var committed = await GitAsync(["diff", "--quiet", resolvedBase, resolvedHead, "--", normalized], probe: true);
        if (committed.Code is not (0 or 1)) throw new InvalidOperationException($"Unable to compare entity path between base and HEAD: {normalized}");
        hasDelta = committed.Code == 1;
        if (includeWorktree && !hasDelta)
        {
            var pending = await GitAsync(["diff", "--quiet", resolvedHead, "--", normalized], probe: true);
            if (pending.Code is not (0 or 1)) throw new InvalidOperationException($"Unable to compare pending entity path against HEAD: {normalized}");
            var untracked = await GitAsync(["ls-files", "--others", "--exclude-standard", "--", normalized]);
            hasDelta = pending.Code == 1 || untracked.Output.Length > 0;
        }
    }

    var classification = (baseExists, finalExists) switch
    {
        (false, true) => "Added",
        (true, false) => "Removed",
        (true, true) when hasDelta => "Changed",
        _ => "Unchanged",
    };
    string[] allowed = classification switch
    {
        "Added" => ["Added"],
        "Removed" => ["Removed"],
        "Changed" => ["Changed", "Deprecated", "Fixed", "Security"],
        _ => [],
    };
    if (section is not null && !allowed.Contains(section))
    {
        throw new ArgumentException($"Entity '{normalized}' is {classification} from the resolved base to the final state; section '{section}' is invalid. Allowed sections: {string.Join(", ", allowed)}. Regenerate the outcome from the full release scope.");
    }

    var result = new JsonObject
    {
        ["entity_path"] = normalized,
        ["base_commit"] = resolvedBase,
        ["head_commit"] = resolvedHead,
        ["include_worktree"] = includeWorktree,
        ["base_exists"] = baseExists,
        ["final_exists"] = finalExists,
        ["classification"] = classification,
        ["allowed_sections"] = new JsonArray([.. allowed.Select(name => JsonValue.Create(name))]),
    };
    Console.Out.WriteLine(result.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    return 0;

    Task<Git.Result> GitAsync(string[] arguments, bool probe = false) => Git.RunAsync(repository, token, arguments, probe: probe);

    async Task<string> ResolveCommitAsync(string reference)
    {
        var result = await GitAsync(["rev-parse", "--verify", "--quiet", reference + "^{commit}"], probe: true);
        return result.Code == 0 && result.Line.Length > 0 ? result.Line : throw new ArgumentException($"Git ref does not resolve to a commit: {reference}");
    }

    async Task<bool> ExistsAsync(string commit) => (await GitAsync(["cat-file", "-e", $"{commit}:{normalized}"], probe: true)).Code == 0;
}
catch (OperationCanceledException)
{
    Console.Error.WriteLine("The entity check timed out or was cancelled before it finished.");
    return 1;
}
catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or FormatException or IOException)
{
    Console.Error.WriteLine(exception.Message);
    return 1;
}

static string Require(Dictionary<string, string> values, string name) =>
    values.TryGetValue(name, out var value) && value.Length > 0 ? value : throw new ArgumentException($"Missing --{name}.\n{usage}");

static (Dictionary<string, string>, HashSet<string>) Parse(string[] arguments)
{
    string[] known = ["repository", "basecommit", "headcommit", "entitypath", "section", "timeoutseconds"];
    var values = new Dictionary<string, string>(StringComparer.Ordinal);
    var switches = new HashSet<string>(StringComparer.Ordinal);
    for (var index = 0; index < arguments.Length; index++)
    {
        var name = arguments[index].TrimStart('-').Replace("-", string.Empty).ToLowerInvariant();
        if (!arguments[index].StartsWith('-') || name.Length == 0) throw new ArgumentException($"Unexpected argument '{arguments[index]}'.\n{usage}");
        if (name == "includeworktree")
        {
            switches.Add(name);
        }
        else if (known.Contains(name))
        {
            if (index + 1 >= arguments.Length) throw new ArgumentException($"{arguments[index]} needs a value.");
            if (!values.TryAdd(name, arguments[++index])) throw new ArgumentException($"{arguments[index - 1]} was given more than once.");
        }
        else
        {
            throw new ArgumentException($"Unknown option '{arguments[index]}'.\n{usage}");
        }
    }

    return (values, switches);
}
