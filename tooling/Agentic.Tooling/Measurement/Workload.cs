using System.Text.Json;
using System.Text.Json.Serialization;

namespace Agentic.Tooling.Measurement;

/// <summary>
/// A named, repeatable command whose execution is measured. Baseline and candidate measurements use the same
/// workload file, so that both run the identical workload.
/// </summary>
internal sealed record Workload
{
    public required string Name { get; init; }

    /// <summary>Who experiences this cost: <c>consumer</c> (skill users and agents) or <c>maintainer</c> (tests, CI).</summary>
    public required string Audience { get; init; }

    public required string[] Command { get; init; }

    /// <summary>Working directory relative to the measured repository root.</summary>
    public string WorkingDirectory { get; init; } = ".";

    public int TimeoutSeconds { get; init; } = 900;

    public string? Description { get; init; }

    /// <summary>
    /// When true the workload runs only if named with <c>--only</c>. Used for runs that need explicit approval each
    /// time, such as the full local validation matrix.
    /// </summary>
    public bool RequiresExplicitSelection { get; init; }

    /// <summary>Optional platform filter: <c>windows</c>, <c>linux</c> or <c>macos</c>. Empty means every platform.</summary>
    public string[] Platforms { get; init; } = [];

    public bool AppliesToCurrentPlatform() =>
        Platforms.Length == 0
        || Platforms.Any(p => (p == "windows" && OperatingSystem.IsWindows()) || (p == "linux" && OperatingSystem.IsLinux()) || (p == "macos" && OperatingSystem.IsMacOS()));
}

internal sealed record WorkloadSet
{
    public const string SchemaId = "codebeltnet/agentic/workloads/1";

    public required string Schema { get; init; }

    /// <summary>Environment applied to every workload, so baseline and candidate share the same settings.</summary>
    public Dictionary<string, string> Environment { get; init; } = new(StringComparer.Ordinal);

    public required Workload[] Workloads { get; init; }

    public static WorkloadSet Load(string path)
    {
        var set = JsonSerializer.Deserialize<WorkloadSet>(File.ReadAllText(path), MeasurementJson.Options)
            ?? throw new InvalidDataException($"Workload file '{path}' is empty.");
        if (set.Schema != SchemaId)
        {
            throw new InvalidDataException($"Workload file '{path}' declares schema '{set.Schema}', expected '{SchemaId}'.");
        }

        var duplicate = set.Workloads.GroupBy(w => w.Name, StringComparer.Ordinal).FirstOrDefault(g => g.Count() > 1);
        if (duplicate is not null)
        {
            throw new InvalidDataException($"Workload '{duplicate.Key}' is defined more than once.");
        }

        foreach (var workload in set.Workloads)
        {
            if (workload.Command.Length == 0)
            {
                throw new InvalidDataException($"Workload '{workload.Name}' has an empty command.");
            }

            if (workload.Audience is not ("consumer" or "maintainer"))
            {
                throw new InvalidDataException($"Workload '{workload.Name}' audience must be 'consumer' or 'maintainer'.");
            }

            // ChildProcess arms no timer for a non-positive limit, so it would measure without one rather than fail.
            if (workload.TimeoutSeconds <= 0)
            {
                throw new InvalidDataException($"Workload '{workload.Name}' timeoutSeconds must be positive.");
            }
        }

        return set;
    }
}

internal static class MeasurementJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        WriteIndented = false,
    };

    public static readonly JsonSerializerOptions Indented = new(Options) { WriteIndented = true };
}
