using Agentic.Tooling.CommandLine;
using Agentic.Tooling.Diagnostics;
using Codebelt.Agentic.Cli.DotnetNugetUpdate;

namespace Codebelt.Agentic.Cli.Installation;

/// <summary>
/// <c>agentic update [--check]</c>: compares the running version with the newest stable one on the configured sources and
/// prints the command that gets it. It never installs: a transient <c>dnx</c> run has no installation to change, a pin is the
/// repository's decision, and a running global tool cannot replace its own files on Windows, so the SDK does that.
/// </summary>
internal static class UpdateCommand
{
    private const string Usage = """
        update [--check] [--timeout-seconds <1-300>] (default 30)
               [--quiet] [--no-heartbeat] [--heartbeat-seconds <n>] [--progress-file <path>]
        Compares the running version with the newest stable version on your NuGet sources and prints the command
        that gets it. It changes nothing, with or without --check.
        Exit codes: 0 compared (up to date or not), 1 no source could be read, 2 usage error.
        """;

    public static async Task<int> RunAsync(string[] args)
    {
        if (args is ["--help"])
        {
            await Console.Error.WriteLineAsync(Usage);
            return 0;
        }

        TimeSpan timeout;
        CommandArguments options;
        string? progressPath;
        try
        {
            options = CommandArguments.Parse(args, ["timeoutseconds", .. CommandArguments.ObservabilityValues], ["check", .. CommandArguments.ObservabilitySwitches]);
            timeout = TimeSpan.FromSeconds(options.Number("timeoutseconds", 30, 1, 300));
            progressPath = options.ProgressTarget();
        }
        catch (ArgumentException exception)
        {
            await Console.Error.WriteLineAsync($"{exception.Message}\n{Usage}");
            return 2;
        }

        using var progress = ProgressWriter.Begin("update", "asking the configured NuGet sources", progressPath, "update", options.HeartbeatInterval, options.Quiet, options.NoHeartbeat);
        var installation = ToolInstallation.Current;
        var pin = ManifestPin.Find(Environment.CurrentDirectory);
        var sdks = await DotnetHost.ListSdksAsync(CancellationToken.None);
        var lookup = await DotnetHost.FindPackageAsync(sdks, timeout, CancellationToken.None);
        await Console.Out.WriteLineAsync(string.Join(Environment.NewLine, Report(installation, pin, lookup)));
        var found = lookup.LatestStable is not null;
        progress.Finish(found, found ? "versions compared" : "no newest version found", new { exitCode = found ? 0 : 1 });
        return found ? 0 : 1;
    }

    internal static IReadOnlyList<string> Report(ToolInstallation installation, ManifestPin? pin, PackageLookup lookup)
    {
        var lines = new List<string> { $"Running version: {installation.Version} ({installation.Description})" };
        if (pin is { Version: null }) lines.Add(RejectedManifest(pin));
        if (lookup.LatestStable is not { } latest)
        {
            lines.Add($"Newest stable version: unknown, because {Unknown(lookup)}.");
            lines.Add("Check the sources with: dotnet nuget list source");
            lines.Add($"Sign in to a private source with: dotnet package search {ToolInstallation.PackageId} --exact-match --interactive");
            return lines;
        }

        lines.Add($"Newest stable version: {latest}");
        if (lookup.IsSourceMapped) lines.Add($"{SourceMappingLimit} Found: {lookup.Offers()}.");
        var unreadable = lookup.UnreadableSources();
        if (unreadable.Count > 0) lines.Add($"Not read: {string.Join(", ", unreadable)}. A newer version there would not show here.");
        if (installation.IsContributorBuild) lines.Add("This is a contributor build. The install sync of its Agentic checkout manages it.");
        var difference = NuGetVersion.Compare(latest, installation.Version);
        lines.Add(difference switch
        {
            > 0 => lookup.IsSourceMapped ? "A newer version may be available." : "A newer version is available.",
            0 => "This is the newest stable version.",
            _ => "The running version is newer than any stable version on your sources.",
        });
        IReadOnlyList<string> remedy = [.. pin is not null && pin.IsBehind(latest) ? PinRemedy(pin) : [], .. difference > 0 ? Remedy(installation, pin) : []];
        if (remedy.Count > 0) lines.AddRange([string.Empty, .. remedy]);
        return lines;
    }

    /// <summary><c>dotnet package search</c> asks every enabled source, whatever source the package is mapped to.</summary>
    internal const string SourceMappingLimit = "NuGet package source mapping is configured here. It may keep dnx and dotnet tool from using a source that this search read.";

    internal static string RejectedManifest(ManifestPin pin) => $"{pin.ManifestPath} is not a valid tool manifest, so dnx without a version fails here.";

    /// <summary>The commands that move an outdated pin, which no update of an installed tool does.</summary>
    internal static IReadOnlyList<string> PinRemedy(ManifestPin pin) =>
    [
        $"{pin.ManifestPath} pins {pin.Version}, so dnx runs that version here.",
        "To move the pin for everyone who uses this repository:",
        $"  dotnet tool update {ToolInstallation.PackageId}",
    ];

    /// <summary>The commands that get the newest version for how this copy was started; none where a manifest decides what dnx runs.</summary>
    internal static IReadOnlyList<string> Remedy(ToolInstallation installation, ManifestPin? pin) => installation.Origin switch
    {
        ToolOrigin.GlobalTool => ["Update the global tool:", $"  dotnet tool update --global {ToolInstallation.PackageId}"],
        ToolOrigin.ToolPath => ["Update the installed tool:", $"  dotnet tool update --tool-path \"{installation.ToolDirectory}\" {ToolInstallation.PackageId}"],
        _ when pin is not null => [],
        _ =>
        [
            "Nothing is installed when dnx runs the tool. Download the newest version once, and later dnx calls use it:",
            $"  dnx {ToolInstallation.PackageId} --no-http-cache --yes -- version",
        ],
    };

    internal static string Unknown(PackageLookup lookup)
    {
        if (lookup.Failure is { } failure) return failure;
        var unreadable = lookup.UnreadableSources();
        return unreadable.Count > 0
            ? $"these sources are unreachable or need authentication: {string.Join(", ", unreadable)}"
            : $"no configured source offers a stable version of {ToolInstallation.PackageId}";
    }
}
