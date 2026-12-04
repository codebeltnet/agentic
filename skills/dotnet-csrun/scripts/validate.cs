#!/usr/bin/env dotnet
#:property TargetFramework=net10.0
#:property RollForward=Major
#:property Nullable=enable
#:property LangVersion=latest
#:property PublishAot=false

using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

// Validates only maintained skill artifacts, never the csrun manifest contract.
const string usage = """
    validate <skills/dotnet-csrun directory> [--quiet]
    Exit codes: 0 passed, 1 validation failed, 2 usage error.
    """;

Console.OutputEncoding = new UTF8Encoding(false);
if (args is ["help" or "--help" or "-h"])
{
    Console.Error.WriteLine(usage);
    return 0;
}

var quiet = false;
var positional = new List<string>();
foreach (var arg in args)
{
    if (arg is "--quiet" or "-Quiet")
    {
        quiet = true;
    }
    else if (arg.StartsWith('-'))
    {
        Console.Error.WriteLine($"Unknown option '{arg}'.\n{usage}");
        return 2;
    }
    else
    {
        positional.Add(arg);
    }
}

if (positional.Count != 1)
{
    Console.Error.WriteLine($"Expected exactly one skill directory path.\n{usage}");
    return 2;
}

var watch = Stopwatch.StartNew();
var root = Path.GetFullPath(positional[0]);
if (!quiet)
{
    Console.Error.WriteLine(FormattableString.Invariant($"[START] {watch.Elapsed.TotalSeconds:0.0}s dotnet-csrun-validate | root={root}"));
}

try
{
    var skill = File.ReadAllText(Path.Combine(root, "SKILL.md"));
    foreach (Match link in Regex.Matches(skill, @"\]\(([^)]+)\)"))
    {
        var path = link.Groups[1].Value;
        if (!path.Contains("://") && !File.Exists(Path.Combine(root, path)))
            throw new InvalidDataException($"Broken resource link: {path}");
    }

    var expectedSources = new Dictionary<string, string>
    {
        ["console"] = "Console.WriteLine(42)",
        ["passing"] = "Assert.Equal(42, value + 22)",
        ["failing"] = "Assert.Equal(42, 41)",
        ["invalid"] = "missingValue",
        ["empty"] = "public class NoTests",
        ["package"] = "new DateSpan",
        ["unicode"] = "Hello \"C#\" — æøå 世界\nsecond line",
        ["inventory-worker"] = "ApplicationTest<WorkerProgram, ManagedApplicationFixture<WorkerProgram>>",
        ["standalone-host"] = "StandaloneHostResolvesRegisteredIdentity",
        ["multiple-entrypoints"] = "public static void Main(string[] args)",
        ["safe-adaptation"] = "Assert.Equal(42, await Task.FromResult(42))",
        ["safe-adaptation-corrected"] = "Assert.Equal(42, await Task.FromResult(42))"
    };

    // The eval input must stay uncorrected (missing Xunit import); the corrected twin is for execution checks.
    foreach (var (name, hasImport) in new[] { ("safe-adaptation", false), ("safe-adaptation-corrected", true) })
    {
        using var f = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "evals", "files", name + ".json")));
        if (f.RootElement.GetProperty("source").GetString()!.Contains("using Xunit;", StringComparison.Ordinal) != hasImport)
            throw new InvalidDataException($"Xunit import state drift: {name}");
    }

    foreach (var (name, fragment) in expectedSources)
    {
        using var fixture = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "evals", "files", name + ".json")));
        var source = fixture.RootElement.GetProperty("source").GetString()!;
        if (!source.Contains(fragment, StringComparison.Ordinal)) throw new InvalidDataException($"Fixture intent drift: {name}");
        var options = new JsonSerializerOptions { TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver() };
        var roundTrip = JsonSerializer.Deserialize<string>(JsonSerializer.Serialize(source, options), options);
        if (source != roundTrip) throw new InvalidDataException($"Source round-trip failed: {name}");
    }

    // These repairs change only the diagnosed defect, never the assertion or observable operation.
    string Source(string name)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "evals", "files", name + ".json")));
        return document.RootElement.GetProperty("source").GetString()!;
    }

    if (Source("safe-adaptation").Replace("using System.Threading.Tasks; ", "using System.Threading.Tasks; using Xunit; ", StringComparison.Ordinal) != Source("safe-adaptation-corrected"))
        throw new InvalidDataException("Import repair changed the tested behavior.");
    if (Source("incorrect-package") != Source("package"))
        throw new InvalidDataException("Package repair changed the demonstrated operation.");
    foreach (var (name, pin) in new[] { ("incorrect-package", "Cuemon.Kernell@11.0.0"), ("package", "Cuemon.Kernel@11.0.0") })
    {
        using var fixture = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "evals", "files", name + ".json")));
        var item = fixture.RootElement;
        if (item.GetProperty("schemaVersion").GetInt32() != 1 || item.GetProperty("mode").GetString() != "console" ||
            item.GetProperty("framework").GetString() != "net11.0" ||
            !item.GetProperty("dependsOn").EnumerateArray().Select(p => p.GetString()).SequenceEqual(new[] { pin }))
            throw new InvalidDataException($"Package repair fixture semantics drifted: {name}");
    }

    foreach (var reference in Directory.EnumerateFiles(Path.Combine(root, "references"), "*.md"))
    {
        foreach (Match link in Regex.Matches(File.ReadAllText(reference), @"\]\(([^)]+)\)"))
        {
            var path = link.Groups[1].Value;
            if (!path.Contains("://") && !File.Exists(Path.Combine(Path.GetDirectoryName(reference)!, path)))
                throw new InvalidDataException($"Broken reference link: {reference}: {path}");
        }
    }

    // Ensure the published journey and the executable fixture describe the same program.
    using var console = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "evals", "files", "console.json")));
    var documented = Regex.Match(skill, "source = @'\\r?\\n(.*?)\\r?\\n'@", RegexOptions.Singleline).Groups[1].Value;
    if (documented.Replace("\r\n", "\n") != console.RootElement.GetProperty("source").GetString()!.Replace("\r\n", "\n"))
        throw new InvalidDataException("Published console source differs from fixture.");

    // Lock the exact regression, including its composition root and Main, against false repairs.
    using var inventory = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "evals", "files", "inventory-worker.json")));
    var original = inventory.RootElement.GetProperty("source").GetString()!;
    var originalHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(original.Replace("\r\n", "\n"))));
    if (originalHash != "6B54B2CA6E2D3EDF8EC3ED4B7CB1E1CFA7E28265F41B228E3EE9465DD9B7D9A4")
        throw new InvalidDataException("Original InventoryWorker source changed; do not remove the behavior under test.");

    foreach (var name in new[] { "inventory-worker", "standalone-host", "multiple-entrypoints", "safe-adaptation", "safe-adaptation-corrected" })
    {
        using var fixture = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "evals", "files", name + ".json")));
        var item = fixture.RootElement;
        var allowed = new[] { "schemaVersion", "mode", "framework", "dependsOn", "source" };
        if (item.EnumerateObject().Any(p => !allowed.Contains(p.Name)) || item.GetProperty("schemaVersion").GetInt32() != 1 || item.GetProperty("framework").GetString() != "net10.0" || item.GetProperty("mode").GetString() != "test")
            throw new InvalidDataException($"Regression manifest drift: {name}");
        var expectedPins = name is "inventory-worker" or "standalone-host" ? new[] { "Codebelt.Extensions.Xunit.App@13.0.0", "xunit.v3@4.0.3" } : new[] { "xunit.v3@4.0.3" };
        if (!item.GetProperty("dependsOn").EnumerateArray().Select(p => p.GetString()).SequenceEqual(expectedPins))
            throw new InvalidDataException($"Regression package pins changed: {name}");
    }

    var summary = $"dotnet-csrun artifacts passed: {expectedSources.Count} source fixtures, JSON round-trips, resource links, published source parity, original regression identity and pins.";
    Console.Out.WriteLine(summary);
    Console.Error.WriteLine(FormattableString.Invariant($"[COMPLETE] {watch.Elapsed.TotalSeconds:0.0}s dotnet-csrun-validate | {expectedSources.Count} source fixtures verified"));
    return 0;
}
catch (Exception exception)
{
    Console.Error.WriteLine(FormattableString.Invariant($"[FAILED] {watch.Elapsed.TotalSeconds:0.0}s dotnet-csrun-validate | {exception.Message}"));
    return 1;
}
