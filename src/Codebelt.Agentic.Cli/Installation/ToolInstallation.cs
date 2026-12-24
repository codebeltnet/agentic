using System.Reflection;
using System.Text.Json;
using Codebelt.Agentic.Cli.DotnetNugetUpdate;

namespace Codebelt.Agentic.Cli.Installation;

/// <summary>Where the running copy of the tool was started from, as far as its own path proves it.</summary>
internal enum ToolOrigin
{
    /// <summary>The NuGet global packages folder, which serves both <c>dnx</c> and local tools; the path cannot tell them apart.</summary>
    PackageCache,
    GlobalTool,
    ToolPath,

    /// <summary>Not an installed package, such as a build output.</summary>
    Unpackaged,
}

/// <summary>
/// The running copy: its version, its origin, the directory of an installed tool, and for a copy in the NuGet package cache
/// the directory that holds each downloaded version.
/// </summary>
internal sealed record ToolInstallation(string Version, ToolOrigin Origin, string? ToolDirectory = null, string? PackageDirectory = null)
{
    public const string PackageId = "Codebelt.Agentic.Cli";
    public const string DnxInvocation = $"dnx {PackageId} --yes --";

    public static ToolInstallation Current { get; } = Locate(
        AppContext.BaseDirectory,
        typeof(ToolInstallation).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion,
        Path.Combine(Environment.GetEnvironmentVariable("DOTNET_CLI_HOME") is { Length: > 0 } home ? home : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dotnet", "tools"));

    /// <summary>A build that a contributor's install sync packed from a checkout; it stamps <c>+local.&lt;fingerprint&gt;</c>.</summary>
    public bool IsContributorBuild => Version.Contains("+local.", StringComparison.Ordinal);

    /// <summary>
    /// The prefix that runs this copy's commands again from the same shell. A <c>--tool-path</c> directory need not be on
    /// PATH, so it is named. A path with a space needs quotes, and on Windows the call operator of PowerShell in front of them.
    /// </summary>
    public string Invocation => Origin switch
    {
        ToolOrigin.PackageCache => DnxInvocation,
        ToolOrigin.ToolPath => Quote(Path.Combine(ToolDirectory!, "agentic")),
        _ => "agentic",
    };

    private static string Quote(string path)
    {
        if (!path.Contains(' ', StringComparison.Ordinal)) return path;
        return OperatingSystem.IsWindows() ? $"& \"{path}\"" : $"\"{path}\"";
    }

    /// <summary>
    /// The versions in the NuGet package cache, or <see langword="null"/> when it cannot be listed. Read on demand, so that
    /// reporting the running version never depends on it.
    /// </summary>
    public IReadOnlyList<string>? ReadCachedVersions()
    {
        if (PackageDirectory is null) return [];
        try
        {
            return NuGetVersion.Sort(Directory.EnumerateDirectories(PackageDirectory).Select(path => Path.GetFileName(path)));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public string Description => Origin switch
    {
        ToolOrigin.PackageCache => "NuGet package cache (dnx or a local tool)",
        ToolOrigin.GlobalTool => "global .NET tool",
        ToolOrigin.ToolPath => "tool installed with --tool-path",
        _ => "unpackaged build",
    };

    internal static ToolInstallation Locate(string baseDirectory, string version, string globalToolDirectory)
    {
        // <packages>/codebelt.agentic.cli/<version>/tools/<tfm>/any, and below <tools>/.store/ for an installed tool.
        for (var directory = new DirectoryInfo(Path.TrimEndingDirectorySeparator(baseDirectory)); directory?.Parent is { } parent; directory = parent)
        {
            if (!parent.Name.Equals(PackageId, StringComparison.OrdinalIgnoreCase) || !NuGetVersion.IsLiteral(directory.Name)) continue;
            for (var store = parent.Parent; store is not null; store = store.Parent)
            {
                if (store is not { Name: ".store", Parent: { } tools }) continue;
                var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                var isGlobal = tools.FullName.Equals(Path.GetFullPath(globalToolDirectory), comparison);
                return new(version, isGlobal ? ToolOrigin.GlobalTool : ToolOrigin.ToolPath, tools.FullName);
            }

            return new(version, ToolOrigin.PackageCache, PackageDirectory: parent.FullName);
        }

        return new(version, ToolOrigin.Unpackaged);
    }
}

/// <summary>
/// A version that a tool manifest pins. Versionless <c>dnx</c> and <c>dotnet tool run</c> both honor it. Without a
/// <paramref name="Version"/> the manifest is one the SDK rejects, so both fail instead of looking further.
/// </summary>
internal sealed record ManifestPin(string ManifestPath, string? Version)
{
    public bool IsBehind(string? latest) => latest is not null && Version is not null && NuGetVersion.Compare(latest, Version) > 0;

    /// <summary>
    /// The pin that applies in <paramref name="directory"/>: the nearest manifest upward that lists the package, up to and
    /// including the first one marked <c>isRoot</c>, as the SDK searches. A manifest the SDK rejects ends the search.
    /// </summary>
    public static ManifestPin? Find(string directory)
    {
        var allowInRoot = AllowsManifestInRoot(Environment.GetEnvironmentVariable("DOTNET_TOOLS_ALLOW_MANIFEST_IN_ROOT"), OperatingSystem.IsWindows());
        foreach (var path in Candidates(directory, allowInRoot).Where(File.Exists))
        {
            try
            {
                var (version, isRoot) = Read(path);
                if (version is not null) return new(path, version);
                if (isRoot) return null;
            }
            catch (Exception exception) when (exception is JsonException or FormatException or InvalidOperationException or IOException or UnauthorizedAccessException)
            {
                return new(path, null);
            }
        }

        return null;
    }

    /// <summary>The manifest paths the SDK tries, nearest first.</summary>
    internal static IEnumerable<string> Candidates(string directory, bool allowInRoot)
    {
        for (var current = new DirectoryInfo(Path.GetFullPath(directory)); current is not null && (current.Parent is not null || allowInRoot); current = current.Parent)
        {
            yield return Path.Combine(current.FullName, ".config", "dotnet-tools.json");
            yield return Path.Combine(current.FullName, "dotnet-tools.json");
        }
    }

    /// <summary>Any user can write to a Windows drive root, so the SDK ignores a manifest there unless the variable allows it.</summary>
    internal static bool AllowsManifestInRoot(string? variable, bool isWindows) => string.IsNullOrWhiteSpace(variable)
        ? !isWindows
        : variable == "1" || variable.Equals("true", StringComparison.OrdinalIgnoreCase);

    /// <summary>Reads what the pin needs and throws for a manifest that the SDK rejects as a whole.</summary>
    private static (string? Version, bool IsRoot) Read(string path)
    {
        using var manifest = JsonDocument.Parse(File.ReadAllText(path));
        var root = manifest.RootElement;
        if (root.TryGetProperty("version", out var format) && format.GetInt32() != 1) throw new FormatException("Only manifest version 1 is supported.");
        string? pinned = null;
        if (root.TryGetProperty("tools", out var tools))
        {
            foreach (var tool in tools.EnumerateObject())
            {
                var version = tool.Value.TryGetProperty("version", out var value) ? value.GetString() : null;
                if (version is null || !NuGetVersion.IsLiteral(version) || !tool.Value.TryGetProperty("commands", out var commands) || commands.GetArrayLength() == 0 || commands.EnumerateArray().Any(command => command.ValueKind != JsonValueKind.String))
                {
                    throw new FormatException($"The entry '{tool.Name}' needs a version and a command.");
                }

                if (tool.Name.Equals(ToolInstallation.PackageId, StringComparison.OrdinalIgnoreCase)) pinned ??= version;
            }
        }

        return root.TryGetProperty("isRoot", out var isRoot) ? (pinned, isRoot.GetBoolean()) : throw new FormatException("isRoot is missing.");
    }
}
