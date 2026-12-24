using System.Text;
using System.Text.Json;
using Agentic.Tooling.Execution;
using Codebelt.Agentic.Cli.DotnetNugetUpdate;

namespace Codebelt.Agentic.Cli.Installation;

/// <summary>An installed SDK and its driver, <c>dotnet.dll</c>.</summary>
internal sealed record InstalledSdk(string Version, string Driver)
{
    public int Major => int.Parse(Version.Split('.')[0], System.Globalization.CultureInfo.InvariantCulture);
}

/// <summary>One enabled package source by its configured name. Its address is never reported, because it can carry credentials or internal hosts.</summary>
internal sealed record SourceStatus(string Name, bool Readable, string? LatestStable);

/// <summary>What the enabled sources offer. <paramref name="Failure"/> explains why no source could be asked at all.</summary>
internal sealed record PackageLookup(IReadOnlyList<SourceStatus> Sources, string? Failure = null)
{
    /// <summary>Whether the NuGet configuration maps packages to sources, which the search does not apply.</summary>
    public bool IsSourceMapped { get; init; }

    /// <summary>The newest stable version on each source that has one.</summary>
    public string Offers() => string.Join(", ", Sources.Where(source => source.LatestStable is not null).Select(source => $"{source.LatestStable} on {source.Name}"));

    public string? LatestStable => NuGetVersion.Sort(Sources.Select(source => source.LatestStable).OfType<string>()).LastOrDefault();

    public IReadOnlyList<string> UnreadableSources() => [.. Sources.Where(source => !source.Readable).Select(source => source.Name)];

    /// <summary>
    /// Reads the result of <c>dotnet package search &lt;id&gt; --exact-match --format json</c>, which lists each version of the
    /// package once per source and reports an unreachable source as a problem of that source.
    /// </summary>
    internal static PackageLookup Parse(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var sources = document.RootElement.GetProperty("searchResult").EnumerateArray().Select(source => new SourceStatus(
                source.GetProperty("sourceName").GetString() ?? "unnamed",
                !(source.TryGetProperty("problems", out var problems) && problems.EnumerateArray().Any(problem => problem.TryGetProperty("problemType", out var type) && type.GetString() == "Error")),
                NuGetVersion.Sort(source.GetProperty("packages").EnumerateArray()
                    .Select(package => package.GetProperty("version").GetString() ?? string.Empty)
                    .Where(version => !version.Contains('-', StringComparison.Ordinal))).LastOrDefault())).ToArray();
            return sources.Length == 0 ? new([], "no NuGet package source is enabled") : new(sources);
        }
        catch (Exception exception) when (exception is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return new([], "the .NET SDK returned no readable search result");
        }
    }
}

/// <summary>Read-only questions to the installed .NET SDK, which owns SDK selection, NuGet configuration and authentication.</summary>
internal static class DotnetHost
{
    /// <summary>The first SDK with <c>dnx</c>.</summary>
    public const int MinimumDnxMajor = 10;

    /// <summary>The installed SDKs, oldest first, as <c>dotnet --list-sdks</c> prints them; empty when there is no <c>dotnet</c>.</summary>
    public static async Task<IReadOnlyList<InstalledSdk>> ListSdksAsync(CancellationToken cancellationToken)
    {
        var (exitCode, output) = await RunAsync(["--list-sdks"], TimeSpan.FromSeconds(15), cancellationToken).ConfigureAwait(false);
        return exitCode == 0 ? ParseSdks(output) : [];
    }

    internal static IReadOnlyList<InstalledSdk> ParseSdks(string output) =>
    [
        .. output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(line => line.Split(' ', 2))
            .Where(parts => parts.Length == 2 && NuGetVersion.IsLiteral(parts[0]) && parts[1].StartsWith('[') && parts[1].EndsWith(']'))
            .Select(parts => new InstalledSdk(parts[0], Path.Combine(parts[1][1..^1], parts[0], "dotnet.dll")))
    ];

    /// <summary>The SDK version <c>dotnet</c> selects in the current directory, or <see langword="null"/> when a <c>global.json</c> selects one that is not installed.</summary>
    public static async Task<string?> SelectedSdkAsync(CancellationToken cancellationToken)
    {
        var (exitCode, output) = await RunAsync(["--version"], TimeSpan.FromSeconds(15), cancellationToken).ConfigureAwait(false);
        return exitCode == 0 && NuGetVersion.IsLiteral(output) ? output.Trim() : null;
    }

    /// <summary>
    /// Asks every enabled source for the package through the SDK, so the NuGet configuration of the current directory,
    /// credential providers and proxies apply. The newest SDK runs it, whatever a <c>global.json</c> pins, as for <c>dnx</c>.
    /// </summary>
    public static async Task<PackageLookup> FindPackageAsync(IReadOnlyList<InstalledSdk> sdks, TimeSpan timeout, CancellationToken cancellationToken)
    {
        if (sdks is not [.., var newest] || newest.Major < MinimumDnxMajor) return new([], $".NET SDK {MinimumDnxMajor} or newer is not installed");
        var configuration = RunAsync(["exec", newest.Driver, "nuget", "config", "get", "all"], timeout, cancellationToken);
        var (exitCode, output) = await RunAsync(["exec", newest.Driver, "package", "search", ToolInstallation.PackageId, "--exact-match", "--format", "json"], timeout, cancellationToken).ConfigureAwait(false);
        var isSourceMapped = (await configuration.ConfigureAwait(false)).Output.Split('\n').Contains("packageSourceMapping:");
        return exitCode switch
        {
            0 => PackageLookup.Parse(output) with { IsSourceMapped = isSourceMapped },
            null => new([], $"the package sources did not answer within {timeout.TotalSeconds:0} seconds"),
            _ => new([], "the .NET SDK could not search the configured package sources; 'dotnet nuget list source' shows whether the NuGet configuration is valid"),
        };
    }

    private static async Task<(int? ExitCode, string Output)> RunAsync(string[] arguments, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var output = new StringBuilder();
        try
        {
            var outcome = await ChildProcess.RunAsync(
                new ChildProcessRequest("dotnet", arguments, Environment.CurrentDirectory, new Dictionary<string, string> { ["DOTNET_NOLOGO"] = "1" }, timeout),
                (line, isStderr) =>
                {
                    if (!isStderr) lock (output) output.Append(line).Append('\n');
                },
                onStarted: null,
                cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            return (outcome.ExitCode, output.ToString());
        }
        catch (FileNotFoundException)
        {
            return (-1, string.Empty);
        }
    }
}
