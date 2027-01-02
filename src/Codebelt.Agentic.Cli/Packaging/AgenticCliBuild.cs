using System.Security.Cryptography;
using System.Text;
using Agentic.Tooling.Execution;

namespace Agentic.Tooling.Validation;

/// <summary>
/// Builds the <c>Codebelt.Agentic.Cli</c> project of a repository tree into a private artifacts path, so callers run the
/// exact capabilities of that tree.
/// </summary>
internal static class AgenticCliBuild
{
    /// <summary>What separates the version from the source fingerprint in the version that a build of this tooling reports.</summary>
    internal const string LocalMarker = "+local.";

    public const string Project = Packaging.AgenticCliVersion.Project;

    // Output templates are embedded at build time and are not distributed with the skill.
    private const string DocfxAssets = "assets/dotnet-docfx-digest/";

    internal static IEnumerable<string> SourceFiles(string root)
    {
        var assets = Path.Combine(root, DocfxAssets);
        return Directory.EnumerateFiles(Path.Combine(root, "src"), "*", SearchOption.AllDirectories)
            .Concat(Directory.Exists(assets) ? Directory.EnumerateFiles(assets) : []);
    }

    /// <summary>
    /// A short SHA-256 over every input that changes the packed tool: the distributable sources, the root build settings
    /// and the package metadata under <c>.nuget/</c>. Paths and bytes are hashed in ordinal path order.
    /// </summary>
    public static string Fingerprint(string repositoryRoot)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var relative in EnumeratePackageInputs(repositoryRoot).Order(StringComparer.Ordinal))
        {
            hash.AppendData(Encoding.UTF8.GetBytes(relative + "\0"));
            hash.AppendData(File.ReadAllBytes(Path.Combine(repositoryRoot, relative)));
            hash.AppendData("\0"u8);
        }

        return Convert.ToHexStringLower(hash.GetHashAndReset())[..12];
    }

    /// <summary>
    /// The one definition of what changes the packed tool. <see cref="IsBuildInput"/> answers another question:
    /// what an unpackaged build needs, which includes analyzer settings and leaves out the package metadata.
    /// </summary>
    internal static bool IsPackageInput(string relative) =>
        !relative.Split('/').Any(part => part is "bin" or "obj") &&
        (relative.StartsWith("src/", StringComparison.Ordinal) ||
            Path.GetDirectoryName(relative)?.Replace('\\', '/') == "assets/dotnet-docfx-digest" ||
            (relative.StartsWith("Directory.", StringComparison.Ordinal) && !relative.Contains('/', StringComparison.Ordinal)) ||
            relative == ".nuget/icon.png" || relative.StartsWith($".nuget/{Packaging.AgenticCliVersion.PackageId}/", StringComparison.Ordinal));

    /// <summary>The package inputs on disk, relative to the root, whether or not Git tracks or ignores them: the build reads them all.</summary>
    internal static IEnumerable<string> EnumeratePackageInputs(string repositoryRoot)
    {
        var metadata = Path.Combine(repositoryRoot, ".nuget");
        return SourceFiles(repositoryRoot)
            .Concat(Directory.EnumerateFiles(repositoryRoot))
            .Concat(Directory.Exists(metadata) ? Directory.EnumerateFiles(metadata, "*", SearchOption.AllDirectories) : [])
            .Select(file => Path.GetRelativePath(repositoryRoot, file).Replace('\\', '/'))
            .Where(IsPackageInput);
    }

    /// <summary>The tracked files a build of the tool needs: the distributable sources and the root build and analyzer settings.</summary>
    public static bool IsBuildInput(string path) =>
        path.StartsWith("src/", StringComparison.Ordinal) || path.StartsWith(DocfxAssets, StringComparison.Ordinal) ||
        path is ".editorconfig" or "Directory.Build.props" or "Directory.Build.targets" or "Directory.Packages.props";

    /// <summary>Copies the working tree's build inputs, without build output, from <paramref name="root"/> to <paramref name="destination"/>.</summary>
    public static void CopyBuildInputs(string root, string destination)
    {
        var files = SourceFiles(root)
            .Concat(Directory.EnumerateFiles(root));
        foreach (var file in files)
        {
            var relative = Path.GetRelativePath(root, file).Replace('\\', '/');
            if (IsBuildInput(relative) && !relative.Split('/').Any(part => part is "bin" or "obj"))
            {
                var target = Path.Combine(destination, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(file, target, overwrite: true);
            }
        }
    }

    /// <summary>
    /// Packs the working tree under <paramref name="root"/> as <paramref name="version"/> into <paramref name="output"/> and
    /// returns the package, or <see langword="null"/> when packing failed. The tool reports
    /// <c>&lt;version&gt;+local.&lt;fingerprint&gt;</c>: a version selects a package, the fingerprint tells which sources run. A
    /// private <paramref name="artifacts"/> path keeps version and marker out of the checkout's own build, which validation reuses.
    /// </summary>
    public static async Task<string?> PackAsync(string root, string version, string fingerprint, string output, string artifacts, Action<string> onLine, CancellationToken cancellationToken)
    {
        var pack = await ChildProcess.RunAsync(
            new ChildProcessRequest(
                "dotnet",
                ["pack", Path.Combine(root, Project), "-c", "Release", "-o", output, "--artifacts-path", artifacts, "--nologo",
                    $"-p:MinVerVersionOverride={version}", $"-p:SourceRevisionId={LocalMarker[1..]}{fingerprint}", "-p:IncludeSourceRevisionInInformationalVersion=true"],
                root,
                new Dictionary<string, string>
                {
                    ["DOTNET_CLI_UI_LANGUAGE"] = "en", ["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1", ["DOTNET_NOLOGO"] = "1",
                    ["MSBUILDDISABLENODEREUSE"] = "1", ["DOTNET_CLI_USE_MSBUILD_SERVER"] = "0", ["UseSharedCompilation"] = "false",
                },
                TimeSpan.FromMinutes(5)),
            (line, _) => onLine(line),
            onStarted: null,
            cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        var package = Path.Combine(output, $"{Packaging.AgenticCliVersion.PackageId}.{version}.nupkg");
        return pack.ExitCode == 0 && File.Exists(package) ? package : null;
    }

    /// <summary>Builds the tool under <paramref name="root"/> and returns the path of its built <c>agentic.dll</c>.</summary>
    public static async Task<string> BuildAsync(string root, string artifacts, Action<string> onLine, CancellationToken cancellationToken)
    {
        string? targetPath = null;
        var outcome = await ChildProcess.RunAsync(
            new ChildProcessRequest(
                "dotnet",
                ["build", Path.Combine(root, Project), "-c", "Release", "--artifacts-path", artifacts, "--nologo", "-v", "quiet", "-t:Build", "-getProperty:TargetPath"],
                root,
                new Dictionary<string, string> { ["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1", ["DOTNET_NOLOGO"] = "1", ["MSBUILDDISABLENODEREUSE"] = "1" },
                TimeSpan.FromMinutes(4)),
            (line, isStderr) =>
            {
                if (!isStderr && line.Trim() is { Length: > 0 } trimmed)
                {
                    targetPath = trimmed;
                }

                onLine(line);
            },
            onStarted: null,
            cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return outcome.TimedOut || outcome.ExitCode != 0 || !File.Exists(targetPath)
            ? throw new InvalidDataException($"Building {Project} failed (exit {outcome.ExitCode?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "timeout"}).")
            : targetPath;
    }
}
