using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Agentic.Tooling.CommandLine;
using Agentic.Tooling.Diagnostics;
using Codebelt.Agentic.Cli.CommandLine;
using Codebelt.Agentic.Cli.DotnetNugetUpdate;

namespace Codebelt.Agentic.Cli.Installation;

/// <summary>What <c>doctor</c> established about the environment. A <see langword="null"/> lookup was not requested; <see langword="null"/> cached versions could not be listed.</summary>
internal sealed record DoctorFacts(ToolInstallation Installation, IReadOnlyList<string>? CachedVersions, ManifestPin? Pin, IReadOnlyList<InstalledSdk> Sdks, string? SelectedSdk, PackageLookup? Lookup);

/// <summary>One finding: <c>ok</c>, <c>warning</c> (works, but worth knowing) or <c>problem</c>, with the action that resolves it.</summary>
internal sealed record DoctorCheck(string Name, string Status, string Detail, string? Action = null);

/// <summary><c>agentic doctor [--json]</c>: the version, SDK, pin and source facts behind most dependency problems. Read-only.</summary>
internal static class DoctorCommand
{
    private const string Usage = """
        doctor [--json] [--offline] [--timeout-seconds <1-300>] (default 30)
               [--quiet] [--no-heartbeat] [--heartbeat-seconds <n>] [--progress-file <path>]
        Reports the running version, the .NET SDKs, a version pinned for the current directory, the NuGet sources by
        name and whether a newer version exists. It changes nothing. --offline asks no package source.
        stdout carries the report, as one JSON object with --json. Progress goes to stderr.
        Exit codes: 0 no problem found (there may be warnings), 1 problem found, 2 usage error.
        """;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static async Task<int> RunAsync(string[] args)
    {
        if (args is ["--help"])
        {
            await Console.Error.WriteLineAsync(Usage);
            return 0;
        }

        CommandArguments options;
        TimeSpan timeout;
        string? progressPath;
        try
        {
            options = CommandArguments.Parse(args, ["timeoutseconds", .. CommandArguments.ObservabilityValues], ["json", "offline", .. CommandArguments.ObservabilitySwitches]);
            timeout = TimeSpan.FromSeconds(options.Number("timeoutseconds", 30, 1, 300));
            progressPath = options.ProgressTarget();
        }
        catch (ArgumentException exception)
        {
            await Console.Error.WriteLineAsync($"{exception.Message}\n{Usage}");
            return 2;
        }

        Console.OutputEncoding = new UTF8Encoding(false);
        var offline = options.Has("offline");
        using var progress = ProgressWriter.Begin("doctor", offline ? "checking this environment" : "checking this environment and its NuGet sources", progressPath, "doctor",
            options.HeartbeatInterval, options.Quiet, options.NoHeartbeat);
        var selected = DotnetHost.SelectedSdkAsync(CancellationToken.None);
        var sdks = await DotnetHost.ListSdksAsync(CancellationToken.None);
        var lookup = offline ? null : await DotnetHost.FindPackageAsync(sdks, timeout, CancellationToken.None);
        var facts = new DoctorFacts(ToolInstallation.Current, ToolInstallation.Current.ReadCachedVersions(), ManifestPin.Find(Environment.CurrentDirectory), sdks, await selected, lookup);
        var checks = Check(facts);
        var healthy = checks.All(check => check.Status != "problem");
        await Console.Out.WriteLineAsync(options.Has("json") ? ToJson(facts, checks) : ToText(facts, checks));
        var exitCode = healthy ? 0 : 1;
        progress.Finish(healthy, healthy ? "no problem found" : "problem found", new { exitCode });
        return exitCode;
    }

    internal static IReadOnlyList<DoctorCheck> Check(DoctorFacts facts)
    {
        var (installation, cached, pin, sdks, selected, lookup) = facts;
        var checks = new List<DoctorCheck> { new("version", "ok", $"{installation.Version}, from the {installation.Description}") };

        if (sdks.Count == 0 || sdks[^1].Major < DotnetHost.MinimumDnxMajor)
        {
            var found = sdks.Count == 0 ? "No .NET SDK was found" : $"The newest .NET SDK is {sdks[^1].Version}";
            checks.Add(new("sdk", "problem", $"{found}; dnx needs .NET SDK {DotnetHost.MinimumDnxMajor} or newer.", "Install it from https://dotnet.microsoft.com/download"));
        }
        else if (selected is null || int.Parse(selected.Split('.')[0], CultureInfo.InvariantCulture) < DotnetHost.MinimumDnxMajor)
        {
            checks.Add(new("sdk", "warning", $"{sdks[^1].Version} is installed, but a global.json here selects {selected ?? "an SDK that is not installed"}, which 'dotnet dnx' obeys.",
                "Use 'dnx' instead of 'dotnet dnx', or the SDK launcher in the skill's references/sdk-launcher.md"));
        }
        else
        {
            checks.Add(new("sdk", "ok", $"{sdks[^1].Version} is the newest installed; {selected} is selected here"));
        }

        checks.Add(PinCheck(pin, lookup?.LatestStable));
        if (cached is null)
        {
            checks.Add(new("cache", "warning", "The versions dnx has downloaded are unknown, because the NuGet package cache cannot be listed."));
        }
        else if (cached.Count > 0)
        {
            checks.Add(new("cache", "ok", $"dnx has downloaded {string.Join(", ", cached)}"));
        }

        if (lookup is null) return checks;
        var unreadable = lookup.UnreadableSources();
        if (lookup.LatestStable is null)
        {
            checks.Add(new("sources", "warning", $"The newest version is unknown, because {UpdateCommand.Unknown(lookup)}.", "Check the sources with 'dotnet nuget list source'"));
            return checks;
        }

        checks.Add(unreadable.Count > 0
            ? new("sources", "warning", $"Unreachable or in need of authentication: {string.Join(", ", unreadable)}", "Check the sources with 'dotnet nuget list source'")
            : new("sources", "ok", $"Read {string.Join(", ", lookup.Sources.Select(source => source.Name))}"));
        if (lookup.IsSourceMapped) checks.Add(new("mapping", "warning", $"{UpdateCommand.SourceMappingLimit} Found: {lookup.Offers()}.", "Check packageSourceMapping in the NuGet configuration"));
        var availability = lookup.IsSourceMapped ? "may be available" : "is available";
        var remedy = UpdateCommand.Remedy(installation, pin) is [.., var command] ? command.Trim() : null;
        checks.Add(NuGetVersion.Compare(lookup.LatestStable, installation.Version) > 0
            ? new("update", "warning", $"{lookup.LatestStable} {availability}", remedy)
            : new("update", "ok", $"No newer stable version than {installation.Version}"));
        return checks;
    }

    private static DoctorCheck PinCheck(ManifestPin? pin, string? latest)
    {
        if (pin is null) return new("pin", "ok", "No tool manifest pins a version here");
        if (pin.Version is null) return new("pin", "problem", UpdateCommand.RejectedManifest(pin), "Correct the file; 'dotnet tool list' names the error");
        return pin.IsBehind(latest)
            ? new("pin", "warning", $"{pin.ManifestPath} pins {pin.Version}; {latest} is available. dnx runs the pinned version here.", $"dotnet tool update {ToolInstallation.PackageId}")
            : new("pin", "ok", $"{pin.ManifestPath} pins {pin.Version}, which dnx runs here");
    }

    private static string ToText(DoctorFacts facts, IReadOnlyList<DoctorCheck> checks)
    {
        var text = new StringBuilder("Codebelt Agentic CLI ").Append(facts.Installation.Version).Append("\n\n");
        foreach (var check in checks)
        {
            text.Append(CultureInfo.InvariantCulture, $"  {check.Status,-8} {check.Name,-8} {check.Detail}\n");
            if (check.Action is not null) text.Append(CultureInfo.InvariantCulture, $"  {string.Empty,-17} -> {check.Action}\n");
        }

        return text.ToString().TrimEnd().ReplaceLineEndings();
    }

    internal static string ToJson(DoctorFacts facts, IReadOnlyList<DoctorCheck> checks) => JsonSerializer.Serialize(new
    {
        schemaVersion = 1,
        version = facts.Installation.Version,
        origin = facts.Installation.Origin.ToString(),
        runtime = RuntimeInformation.FrameworkDescription,
        sdks = facts.Sdks.Select(sdk => sdk.Version),
        selectedSdk = facts.SelectedSdk,
        pin = facts.Pin is { } pin ? new { manifest = pin.ManifestPath, version = pin.Version } : null,
        cachedVersions = facts.CachedVersions,
        latestStable = facts.Lookup?.LatestStable,
        sources = facts.Lookup?.Sources.Select(source => new { name = source.Name, readable = source.Readable, latestStable = source.LatestStable }),
        capabilities = CommandCatalog.All.Where(command => command.IsCapability).Select(command => command.Name).Order(StringComparer.Ordinal),
        checks,
    }, Json);
}
