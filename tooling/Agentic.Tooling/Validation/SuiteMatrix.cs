using System.Text.RegularExpressions;
using Agentic.Tooling.Execution;
using YamlDotNet.RepresentationModel;

namespace Agentic.Tooling.Validation;

/// <summary>One CI matrix entry: <c>{ name: ..., suite: ... }</c>, run as <c>agentic-tooling validate-repository --suite</c>.</summary>
internal sealed record SuiteEntry(string Name, string Suite)
{
    /// <summary>The command that runs a suite: the .NET host and this tool's own built assembly.</summary>
    public static IReadOnlyList<string> DefaultLauncher { get; } = ["dotnet", typeof(SuiteEntry).Assembly.Location];

    public string Command => $"validate-repository --suite {Suite}";

    public ChildProcessRequest CreateRequest(string repoRoot, IReadOnlyList<string> launcher, TimeSpan? timeout, int? maxTestThreads = null, string? preparedArtifactsPath = null)
    {
        Dictionary<string, string>? environment = null;
        if (maxTestThreads is { } threads and > 0)
        {
            environment ??= new Dictionary<string, string>(StringComparer.Ordinal);
            environment[ResourceBudget.MaxTestThreadsEnvironmentVariable] = threads.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        if (!string.IsNullOrWhiteSpace(preparedArtifactsPath))
        {
            environment ??= new Dictionary<string, string>(StringComparer.Ordinal);
            environment[PreparedValidationArtifacts.EnvironmentVariable] = preparedArtifactsPath;
        }

        return new(launcher[0], [.. launcher.Skip(1), "validate-repository", "--repository-root", repoRoot, "--suite", Suite], repoRoot,
            Environment: environment,
            Timeout: timeout);
    }
}

/// <summary>
/// The CI workflow is the coverage source of truth: every literal <c>{ name, suite }</c> entry is one independently
/// scheduled suite, so local runs and CI cover the same checks.
/// </summary>
internal static partial class SuiteMatrix
{
    /// <summary>Every suite <c>validate-repository</c> runs; CI schedules each exactly once.</summary>
    public static IReadOnlyList<string> RepositorySuites { get; } = ["Templates", "Docfx", "Tooling"];

    /// <summary>
    /// Suites whose high CPU, memory, and nested child-process fanout warrant non-overlapping execution with other
    /// heavyweight suites so each owns its internal parallelism without contending against peer test or build hosts.
    /// </summary>
    public static bool IsHeavyweightSuite(string suite) => suite is "Tooling" or "Docfx";

    public static IReadOnlyList<SuiteEntry> Load(string workflowPath)
    {
        if (!File.Exists(workflowPath))
        {
            throw new ValidationSetupException($"Validation workflow was not found at '{workflowPath}'.");
        }

        var entries = EntryPattern().Matches(File.ReadAllText(workflowPath))
            .Select(match => new SuiteEntry(match.Groups["name"].Value, match.Groups["suite"].Value))
            .ToArray();
        if (entries.Length == 0)
        {
            throw new ValidationSetupException("The validation workflow defines no suite entries.");
        }

        if (entries.Select(entry => entry.Name).Distinct(StringComparer.Ordinal).Count() != entries.Length)
        {
            throw new ValidationSetupException("Validation suite names must be unique.");
        }

        return entries;
    }

    /// <summary>The test classes of <paramref name="project"/> that the Windows CI job selects; none when it runs another project.</summary>
    public static IReadOnlyCollection<string> WindowsTestClasses(string workflowPath, string project)
    {
        var workflow = new YamlStream();
        using (var reader = File.OpenText(workflowPath))
        {
            workflow.Load(reader);
        }

        YamlNode? node = workflow.Documents[0].RootNode;
        foreach (var key in new[] { "jobs", "validate-windows", "with" })
        {
            node = Child(node, key);
        }

        if (Path.GetFileNameWithoutExtension(Text(node, "projects")) != project)
        {
            return [];
        }

        var arguments = Text(node, "test-arguments").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return arguments.Zip(arguments.Skip(1)).Where(pair => pair.First == "--filter-class").Select(pair => pair.Second).ToHashSet(StringComparer.Ordinal);

        static YamlNode? Child(YamlNode? parent, string key) =>
            parent is YamlMappingNode map && map.Children.TryGetValue(new YamlScalarNode(key), out var child) ? child : null;

        static string Text(YamlNode? parent, string key) => (Child(parent, key) as YamlScalarNode)?.Value ?? string.Empty;
    }

    [GeneratedRegex(@"\{ name: (?<name>[\w-]+), suite: (?<suite>\w+) \}")]
    private static partial Regex EntryPattern();
}

/// <summary>
/// A suite passes only when <c>validate-repository</c> exits zero and also reports its terminal line with at least one
/// passed check, so a no-op or partially skipped suite is never a pass.
/// </summary>
internal static partial class SuiteLogVerifier
{
    public static (bool Verified, IReadOnlyList<string> Details) Verify(string content)
    {
        var details = new List<string>();
        if (!CompleteMarker().IsMatch(content))
        {
            details.Add("missing terminal marker: reports [COMPLETE] with at least one passed check");
        }

        if (FailureMarker().IsMatch(content))
        {
            details.Add("log reports a failing check");
        }

        return (details.Count == 0, details);
    }

    public static bool HasInnerCheckTimeout(string content) => InnerCheckTimeoutMarker().IsMatch(content);

    [GeneratedRegex(@"(?m)^\[COMPLETE\] validate-repository \| [1-9][0-9]* checks passed", RegexOptions.CultureInvariant)]
    private static partial Regex CompleteMarker();

    // Only the suite's own terminal line and check results count: a suite's tests legitimately print other tools' [FAILED] lines.
    [GeneratedRegex(@"(?m)^\[FAILED\] validate-repository |""Status"":""(?:FAIL|TIMEOUT)""", RegexOptions.CultureInvariant)]
    private static partial Regex FailureMarker();

    [GeneratedRegex(@"(?m)""Status"":""TIMEOUT""|inner check timed out", RegexOptions.CultureInvariant)]
    private static partial Regex InnerCheckTimeoutMarker();
}

/// <summary>A problem with the matrix or the requested output location, detected before any suite starts.</summary>
internal sealed class ValidationSetupException(string message) : Exception(message);
