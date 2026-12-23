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

/// <summary>The running copy: its version, its origin and the versions that lie beside it in the NuGet package cache.</summary>
internal sealed record ToolInstallation(string Version, ToolOrigin Origin, string? ToolDirectory, IReadOnlyList<string> CachedVersions)
{
    public const string PackageId = "Codebelt.Agentic.Cli";
    public const string DnxInvocation = $"dnx {PackageId} --yes --";

    public static ToolInstallation Current { get; } = Locate(
        AppContext.BaseDirectory,
        typeof(ToolInstallation).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion,
        Path.Combine(Environment.GetEnvironmentVariable("DOTNET_CLI_HOME") is { Length: > 0 } home ? home : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dotnet", "tools"));

    /// <summary>A build that a contributor's install sync packed from a checkout; it stamps <c>+local.&lt;fingerprint&gt;</c>.</summary>
    public bool IsContributorBuild => Version.Contains("+local.", StringComparison.Ordinal);

    /// <summary>The prefix that runs this copy's commands again from the same shell.</summary>
    public string Invocation => Origin == ToolOrigin.PackageCache ? DnxInvocation : "agentic";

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
                return new(version, isGlobal ? ToolOrigin.GlobalTool : ToolOrigin.ToolPath, tools.FullName, []);
            }

            return new(version, ToolOrigin.PackageCache, null, NuGetVersion.Sort(parent.Exists ? parent.EnumerateDirectories().Select(entry => entry.Name) : []));
        }

        return new(version, ToolOrigin.Unpackaged, null, []);
    }
}

/// <summary>A version that a tool manifest pins. Versionless <c>dnx</c> and <c>dotnet tool run</c> both honor it.</summary>
internal sealed record ManifestPin(string ManifestPath, string Version)
{
    /// <summary>
    /// The pin that applies in <paramref name="directory"/>: the nearest manifest upward that lists the package, up to and
    /// including the first one marked <c>isRoot</c>, as the SDK searches. An unreadable manifest is skipped.
    /// </summary>
    public static ManifestPin? Find(string directory)
    {
        for (var current = new DirectoryInfo(Path.GetFullPath(directory)); current is not null; current = current.Parent)
        {
            foreach (var path in new[] { Path.Combine(current.FullName, ".config", "dotnet-tools.json"), Path.Combine(current.FullName, "dotnet-tools.json") })
            {
                if (!File.Exists(path)) continue;
                try
                {
                    using var manifest = JsonDocument.Parse(File.ReadAllText(path), new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
                    var root = manifest.RootElement;
                    if (root.TryGetProperty("tools", out var tools) && tools.ValueKind == JsonValueKind.Object)
                    {
                        foreach (var tool in tools.EnumerateObject().Where(tool => tool.Name.Equals(ToolInstallation.PackageId, StringComparison.OrdinalIgnoreCase)))
                        {
                            if (tool.Value.TryGetProperty("version", out var version) && version.GetString() is { } pinned) return new(path, pinned);
                        }
                    }

                    if (root.TryGetProperty("isRoot", out var isRoot) && isRoot.ValueKind == JsonValueKind.True) return null;
                }
                catch (Exception exception) when (exception is JsonException or InvalidOperationException or IOException or UnauthorizedAccessException)
                {
                    // dnx reports an invalid manifest itself, so there is no pin to describe here.
                }
            }
        }

        return null;
    }
}
