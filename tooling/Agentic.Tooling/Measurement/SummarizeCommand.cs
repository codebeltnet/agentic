using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Agentic.Tooling.Measurement;

/// <summary>Per-workload statistics over measured runs: median, range and sample count, never extrapolated.</summary>
internal sealed record WorkloadSummary(
    string Workload,
    string Audience,
    int Samples,
    int NonZeroOrTimedOut,
    double MedianWallSeconds,
    double MinWallSeconds,
    double MaxWallSeconds,
    double? FirstRunWallSeconds,
    double? MedianFirstOutputSeconds,
    double? MedianFirstStderrSeconds,
    double MaxSilenceSeconds,
    double MaxStderrSilenceSeconds,
    double? MedianPeakMemoryMiB,
    string? PeakMemorySemantics,
    double? MedianProcessesCreated,
    double? MedianCpuSeconds);

internal static class SummarizeCommand
{
    public static IReadOnlyList<MeasuredRun> Read(string path) =>
        File.ReadLines(path)
            .Where(line => !string.IsNullOrWhiteSpace(line))
            .Select(line => ReadRecord(line, path))
            .ToArray();

    // The raw field: the record type defaults its schema, so an absent one would otherwise pass as the current one.
    private static MeasuredRun ReadRecord(string line, string path)
    {
        var node = JsonNode.Parse(line);
        return node?["schema"] is JsonValue schema && schema.TryGetValue<string>(out var id) && id == MeasuredRun.SchemaId
            ? node.Deserialize<MeasuredRun>(MeasurementJson.Options)!
            : throw new InvalidDataException($"Every record in '{path}' must declare schema '{MeasuredRun.SchemaId}'.");
    }

    public static IReadOnlyList<WorkloadSummary> Summarize(IEnumerable<MeasuredRun> runs) =>
        runs.GroupBy(r => r.Workload, StringComparer.Ordinal)
            .Select(group =>
            {
                var items = group.OrderBy(r => r.Run).ToArray();
                var wall = items.Select(r => r.WallSeconds).ToArray();
                return new WorkloadSummary(
                    group.Key,
                    items[0].Audience,
                    items.Length,
                    items.Count(r => r.TimedOut || r.ExitCode != 0),
                    Median(wall)!.Value,
                    wall.Min(),
                    wall.Max(),
                    items.FirstOrDefault(r => r.Run == 1)?.WallSeconds,
                    Median(items.Select(r => r.FirstOutputSeconds)),
                    Median(items.Select(r => r.FirstStderrSeconds)),
                    items.Max(r => r.MaxSilenceSeconds),
                    items.Max(r => r.MaxStderrSilenceSeconds),
                    Median(items.Select(r => r.PeakMemoryMiB)),
                    items[0].PeakMemorySemantics,
                    Median(items.Select(r => (double?)r.ProcessesCreated)),
                    Median(items.Select(r => r.CpuSeconds)));
            })
            .OrderBy(s => s.Workload, StringComparer.Ordinal)
            .ToArray();

    /// <summary>Median of the values present; <see langword="null"/> when no run produced the value.</summary>
    public static double? Median(IEnumerable<double?> values)
    {
        var sorted = values.Where(v => v.HasValue).Select(v => v!.Value).Order().ToArray();
        if (sorted.Length == 0)
        {
            return null;
        }

        var middle = sorted.Length / 2;
        return sorted.Length % 2 == 1 ? sorted[middle] : (sorted[middle - 1] + sorted[middle]) / 2;
    }

    private static double? Median(IEnumerable<double> values) => Median(values.Select(v => (double?)v));

    public static string ToMarkdown(IReadOnlyList<WorkloadSummary> summaries)
    {
        static string S(double? value, string unit = " s") => value is { } v ? v.ToString("0.00", CultureInfo.InvariantCulture) + unit : "n/a";
        static string N(double? value) => value is { } v ? v.ToString("#,0", CultureInfo.InvariantCulture) : "n/a";

        var builder = new StringBuilder();
        builder.AppendLine("| Workload | Audience | Samples | Non-zero | Median wall | Range | Run 1 | First output | First stderr | Longest silence | Longest stderr silence | Peak memory (MiB) | Processes | CPU |");
        builder.AppendLine("|---|---|---:|---:|---:|---|---:|---:|---:|---:|---:|---:|---:|---:|");
        foreach (var s in summaries)
        {
            builder.AppendLine(string.Join(" | ",
                $"| `{s.Workload}`", s.Audience, s.Samples.ToString(CultureInfo.InvariantCulture), s.NonZeroOrTimedOut.ToString(CultureInfo.InvariantCulture),
                S(s.MedianWallSeconds), $"{S(s.MinWallSeconds, string.Empty)} to {S(s.MaxWallSeconds)}", S(s.FirstRunWallSeconds),
                S(s.MedianFirstOutputSeconds), S(s.MedianFirstStderrSeconds), S(s.MaxSilenceSeconds), S(s.MaxStderrSilenceSeconds),
                // The number means different things per platform, so it never appears without what it measures.
                s.PeakMemorySemantics is { } semantics ? $"{N(s.MedianPeakMemoryMiB)} ({semantics})" : N(s.MedianPeakMemoryMiB), N(s.MedianProcessesCreated), S(s.MedianCpuSeconds)) + " |");
        }

        return builder.ToString();
    }
}
