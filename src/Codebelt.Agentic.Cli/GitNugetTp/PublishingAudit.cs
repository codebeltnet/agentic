using System.Text;
using System.Text.Json;
using Codebelt.Extensions.YamlDotNet.Formatters;
using System.Text.RegularExpressions;
using YamlDotNet.RepresentationModel;

namespace Codebelt.Agentic.Cli.GitNugetTp;

internal static class PublishingAudit
{
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(2);

    internal sealed record Finding(string Workflow, string Job, string Mode, string[] Checks);

    internal static int Run(string[] arguments)
    {
        if (arguments.Length > 1 || arguments is [['-', ..]])
        {
            const string usage = """
                Usage: nuget-tp [repository-directory]
                Reads .github/workflows below the directory (default: the current one) and prints a JSON array with one entry per publishing job.
                Exit codes: 0 nothing to review, 1 at least one job needs review, 2 usage error or unreadable workflow.
                """;
            var help = arguments is ["--help"];
            if (!help) Console.Error.WriteLine($"Unexpected argument '{arguments[^1]}'.");
            Console.Error.WriteLine(usage);
            return help ? 0 : 2;
        }
        var repository = arguments.FirstOrDefault() ?? ".";
        if (!Directory.Exists(repository))
        {
            Console.Error.WriteLine($"Repository directory '{repository}' does not exist.");
            return 2;
        }
        var directory = Path.Combine(repository, ".github", "workflows");
        var findings = new List<Finding>();
        try
        {
            if (Directory.Exists(directory))
            {
                foreach (var file in Directory.EnumerateFiles(directory).Order(StringComparer.Ordinal))
                {
                    if (Path.GetExtension(file) is ".yaml" or ".yml")
                    {
                        using var input = File.OpenRead(file);
                        findings.AddRange(Inspect(Path.GetFileName(file), input));
                    }
                }
            }
            Console.WriteLine(JsonSerializer.Serialize(findings));
            return findings.Any(f => f.Checks.Length > 0) ? 1 : 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or YamlDotNet.Core.YamlException or InvalidOperationException)
        {
            Console.Error.WriteLine("Cannot inspect workflows. Check YAML structure and read access.");
            return 2;
        }
    }

    private static YamlNode? Get(YamlNode? node, string key) =>
        node is YamlMappingNode map && map.Children.TryGetValue(key, out var value) ? value : null;

    private static string Value(YamlNode? node) => (node as YamlScalarNode)?.Value ?? "";

    internal static IEnumerable<Finding> Inspect(string file, string text)
    {
        using var input = new MemoryStream(Encoding.UTF8.GetBytes(text));
        return Inspect(file, input).ToArray();
    }

    private static bool RequiresPin(string reference)
    {
        if (reference.Length == 0 || reference.StartsWith("./", StringComparison.Ordinal)) return false;
        var owner = reference.Split('/', 2)[0].ToLowerInvariant();
        if (owner is "codebeltnet" or "actions" or "github" or "microsoft" or "azure" or "nuget" or "google" or "google-github-actions") return false;
        return !Regex.IsMatch(reference, "@[a-fA-F0-9]{40}\\z", RegexOptions.None, RegexTimeout);
    }

    private static readonly string[] ReviewTriggers = ["pull_request", "pull_request_target", "workflow_run"];

    private static IEnumerable<Finding> Inspect(string file, Stream input)
    {
        var stream = new YamlStream();
        YamlFormatter.DeserializeObject(input, (_, parser) => stream.Load(parser));
        var root = stream.Documents.Single().RootNode;
        if (Get(root, "jobs") is not YamlMappingNode jobs) throw new InvalidOperationException();
        var trigger = Get(root, "on");
        var inherited = Value(Get(Get(root, "permissions"), "id-token")) == "write";
        foreach (var (name, job) in jobs.Children)
        {
            var call = Value(Get(job, "uses"));
            var steps = (Get(job, "steps") as YamlSequenceNode)?.Children.ToArray() ?? [];
            static bool Uses(YamlNode step, string action) => Value(Get(step, "uses")).StartsWith(action + "@", StringComparison.OrdinalIgnoreCase);
            var logins = steps.Where(s => Uses(s, "NuGet/login")).ToArray();
            var composites = steps.Where(s => Uses(s, "codebeltnet/nuget-push")).ToArray();
            var trusted = composites.Where(s => Value(Get(Get(s, "with"), "trusted-publishing")) == "true").ToArray();
            var pushes = steps.Where(s => Regex.IsMatch(Value(Get(s, "run")), @"(?im)^\s*(?:&\s+)?(?:dotnet\s+)?nuget(?:\.exe)?\s+push\b", RegexOptions.None, RegexTimeout)).ToArray();
            var oidc = logins.Length + trusted.Length > 0;
            var grants = Value(Get(Get(job, "permissions"), "id-token")) == "write";
            var legacyCall = call.StartsWith("codebeltnet/jobs-nuget-push/", StringComparison.OrdinalIgnoreCase);
            var unpinned = steps.Any(step => RequiresPin(Value(Get(step, "uses"))));
            if (!unpinned && !oidc && !grants && !inherited && call == "" && composites.Length + pushes.Length == 0) continue;

            var checks = new List<string>();
            if (unpinned) checks.Add("pin-action");
            if (RequiresPin(call)) checks.Add("pin-workflow");
            if (inherited) checks.Add("workflow-wide-oidc");
            if (legacyCall) checks.Add("legacy-workflow");
            if (call != "") checks.Add(call.StartsWith("./", StringComparison.Ordinal) ? "trace-local-call" : "trace-external-call");
            if (grants && !oidc) checks.Add("review-oidc-consumer");
            if (oidc)
            {
                if (!grants) checks.Add("missing-job-oidc");
                var environment = Get(job, "environment");
                var target = Value(Get(environment, "name") ?? environment);
                if (string.IsNullOrWhiteSpace(target) || target.Contains("${{", StringComparison.Ordinal)) checks.Add("verify-environment");
                if (target.ToLowerInvariant() is "production" or "development" or "staging") checks.Add("generic-environment");
                if (logins.Concat(trusted).Any(s => string.IsNullOrWhiteSpace(Value(Get(Get(s, "with"), "user"))))) checks.Add("missing-user");
                if (trusted.Any(s => Get(Get(s, "with"), "api-key") != null ||
                    Value(Get(Get(s, "with"), "source")) is not ("" or "https://api.nuget.org/v3/index.json"))) checks.Add("unsafe-credentials");
                if (logins.Length + trusted.Length > 1 || composites.Length + pushes.Length > 1) checks.Add("review-duplicate");
                if (pushes.Length + trusted.Length == 0) checks.Add("trace-push");
                if (logins.Length == 1 && pushes.Length == 1 && Array.IndexOf(steps, pushes[0]) != Array.IndexOf(steps, logins[0]) + 1) checks.Add("login-order");
                if (ReviewTriggers.Any(t =>
                    Value(trigger) == t || Get(trigger, t) != null || trigger is YamlSequenceNode list && list.Children.Any(n => Value(n) == t))) checks.Add("review-trigger");
                if (!steps.Any(s => Uses(s, "actions/download-artifact"))) checks.Add("trace-artifact");
            }
            string classification;
            if (oidc)
            {
                classification = "trusted-candidate";
            }
            else if (legacyCall || composites.Length + pushes.Length > 0)
            {
                classification = "legacy-candidate";
            }
            else
            {
                classification = "review";
            }
            yield return new Finding(file, Value(name), classification, checks.ToArray());
        }
    }
}
