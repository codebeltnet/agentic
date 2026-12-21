using System.Security.Cryptography;
using System.Text;
using Agentic.Tooling.Execution;

namespace Agentic.Tooling.Validation;

/// <summary>Exact Git blob SHA-1 hashes (raw bytes and LF-normalized text when non-binary) for one build input file.</summary>
internal sealed record BuildInputBlobHash(string RawGitBlobSha1, string? LfGitBlobSha1);

/// <summary>
/// A built <c>Codebelt.Agentic.Cli</c> assembly paired with the exact build inputs, configuration, target framework and
/// SDK version that produced it. It may be reused for a working tree or Git revision only when every build input matches.
/// </summary>
internal sealed record PreparedCliArtifact(
    string AssemblyPath,
    string Configuration,
    string TargetFramework,
    string SdkVersion,
    IReadOnlyDictionary<string, BuildInputBlobHash> Inputs)
{
    public static async Task<PreparedCliArtifact> CaptureFromWorkingTreeAsync(
        string sourceRoot,
        string assemblyPath,
        CancellationToken cancellationToken,
        string configuration = "Release",
        string targetFramework = "net10.0")
    {
        var fullAssembly = Path.GetFullPath(assemblyPath);
        if (!HasRunnableAssembly(fullAssembly))
        {
            throw new InvalidDataException($"Prepared CLI assembly is missing or incomplete at '{fullAssembly}'.");
        }

        var sdkVersion = await FileBasedAppBuild.GetSdkVersionAsync().ConfigureAwait(false);
        var inputs = AgenticCliBuild.ComputeWorkingTreeInputHashes(sourceRoot);
        return new PreparedCliArtifact(fullAssembly, configuration, targetFramework, sdkVersion, inputs);
    }

    public async Task<bool> MatchesAsync(
        RepoSourceReader source,
        CancellationToken cancellationToken,
        string configuration = "Release",
        string targetFramework = "net10.0")
    {
        if (!HasRunnableAssembly(AssemblyPath)
            || !string.Equals(Configuration, configuration, StringComparison.Ordinal)
            || !string.Equals(TargetFramework, targetFramework, StringComparison.Ordinal))
        {
            return false;
        }

        var currentSdk = await FileBasedAppBuild.GetSdkVersionAsync().ConfigureAwait(false);
        if (!string.Equals(SdkVersion, currentSdk, StringComparison.Ordinal))
        {
            return false;
        }

        if (source.IsWorkingTree)
        {
            var actual = AgenticCliBuild.ComputeWorkingTreeInputHashes(source.RepositoryRoot);
            if (actual.Count != Inputs.Count)
            {
                return false;
            }

            foreach (var (path, expectedHash) in Inputs)
            {
                if (!actual.TryGetValue(path, out var actualHash))
                {
                    return false;
                }

                var matched = string.Equals(actualHash.RawGitBlobSha1, expectedHash.RawGitBlobSha1, StringComparison.Ordinal)
                    || (actualHash.LfGitBlobSha1 is not null
                        && expectedHash.LfGitBlobSha1 is not null
                        && string.Equals(actualHash.LfGitBlobSha1, expectedHash.LfGitBlobSha1, StringComparison.Ordinal));
                if (!matched)
                {
                    return false;
                }
            }

            return true;
        }

        var tracked = await source.ListTrackedBlobHashesAsync(cancellationToken).ConfigureAwait(false);
        var matchedCount = 0;
        foreach (var (path, blobSha1) in tracked)
        {
            if (!AgenticCliBuild.IsBuildInput(path))
            {
                continue;
            }

            if (!Inputs.TryGetValue(path, out var expectedHash))
            {
                return false;
            }

            var matched = string.Equals(blobSha1, expectedHash.RawGitBlobSha1, StringComparison.Ordinal)
                || (expectedHash.LfGitBlobSha1 is not null && string.Equals(blobSha1, expectedHash.LfGitBlobSha1, StringComparison.Ordinal));
            if (!matched)
            {
                return false;
            }

            matchedCount++;
        }

        return matchedCount == Inputs.Count;
    }

    private static bool HasRunnableAssembly(string assemblyPath) =>
        File.Exists(assemblyPath)
        && File.Exists(Path.Combine(Path.GetDirectoryName(assemblyPath)!, Path.GetFileNameWithoutExtension(assemblyPath) + ".runtimeconfig.json"));
}

/// <summary>
/// Builds the <c>Codebelt.Agentic.Cli</c> project of a repository tree (the working tree, or files staged from a Git
/// revision) into a private artifacts path, so regression drivers run the exact capabilities of that tree.
/// </summary>
internal static class AgenticCliBuild
{
    public const string Project = Packaging.AgenticCliVersion.Project;

    // Output templates are embedded at build time and are not distributed with the skill.
    private const string DocfxAssets = "assets/dotnet-docfx-digest/";

    internal static IEnumerable<string> SourceFiles(string root)
    {
        var assets = Path.Combine(root, DocfxAssets);
        return Directory.EnumerateFiles(Path.Combine(root, "src"), "*", SearchOption.AllDirectories)
            .Concat(Directory.Exists(assets) ? Directory.EnumerateFiles(assets) : []);
    }

    /// <summary>The tracked files a build of the tool needs: the distributable sources and the root build and analyzer settings.</summary>
    public static bool IsBuildInput(string path) =>
        path.StartsWith("src/", StringComparison.Ordinal) || path.StartsWith(DocfxAssets, StringComparison.Ordinal) ||
        path is ".editorconfig" or "Directory.Build.props" or "Directory.Build.targets" or "Directory.Packages.props";

    /// <summary>
    /// Reuses <paramref name="prepared"/> when its effective build inputs, configuration, target framework and SDK version
    /// match <paramref name="source"/>; otherwise builds <paramref name="source"/> cleanly under <paramref name="work"/>.
    /// </summary>
    public static async Task<string> ResolveOrBuildAsync(
        RepoSourceReader source,
        string work,
        PreparedCliArtifact? prepared,
        Action<string> onLine,
        CancellationToken cancellationToken)
    {
        if (prepared is not null && await prepared.MatchesAsync(source, cancellationToken).ConfigureAwait(false))
        {
            onLine($"Reusing verified prepared CLI for {(source.IsWorkingTree ? "WORKTREE" : source.GitRef)} ({prepared.AssemblyPath}).");
            return prepared.AssemblyPath;
        }

        return await BuildAsync(source, work, onLine, cancellationToken).ConfigureAwait(false);
    }

    internal static Dictionary<string, BuildInputBlobHash> ComputeWorkingTreeInputHashes(string root)
    {
        var hashes = new Dictionary<string, BuildInputBlobHash>(StringComparer.Ordinal);
        var files = SourceFiles(root).Concat(Directory.EnumerateFiles(root));
        foreach (var file in files)
        {
            var relative = Path.GetRelativePath(root, file).Replace('\\', '/');
            if (!IsBuildInput(relative) || relative.Split('/').Any(part => part is "bin" or "obj"))
            {
                continue;
            }

            var raw = File.ReadAllBytes(file);
            var rawSha1 = HashGitBlob(raw);
            var lf = TryNormalizeLf(raw);
            var lfSha1 = lf is null ? null : ReferenceEquals(lf, raw) ? rawSha1 : HashGitBlob(lf);
            hashes[relative] = new BuildInputBlobHash(rawSha1, lfSha1);
        }

        return hashes;
    }

    private static string HashGitBlob(byte[] content)
    {
        var header = Encoding.ASCII.GetBytes($"blob {content.Length}\0");
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        hash.AppendData(header);
        hash.AppendData(content);
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    private static byte[]? TryNormalizeLf(byte[] raw)
    {
        if (Array.IndexOf(raw, (byte)0) >= 0)
        {
            return null;
        }

        var crlfCount = 0;
        for (var i = 0; i < raw.Length - 1; i++)
        {
            if (raw[i] == '\r' && raw[i + 1] == '\n')
            {
                crlfCount++;
            }
        }

        if (crlfCount == 0)
        {
            return raw;
        }

        var normalized = new byte[raw.Length - crlfCount];
        var write = 0;
        for (var i = 0; i < raw.Length; i++)
        {
            if (raw[i] == '\r' && i + 1 < raw.Length && raw[i + 1] == '\n')
            {
                continue;
            }

            normalized[write++] = raw[i];
        }

        return normalized;
    }

    /// <summary>
    /// Builds the tool of <paramref name="source"/> under <paramref name="work"/> and returns its <c>agentic.dll</c>. A
    /// revision's tracked build inputs are staged under <c>work/tree</c> first, so the build sees exactly that revision.
    /// </summary>
    public static async Task<string> BuildAsync(RepoSourceReader source, string work, Action<string> onLine, CancellationToken cancellationToken)
    {
        var root = source.RepositoryRoot;
        if (!source.IsWorkingTree)
        {
            root = Path.Combine(work, "tree");
            await StageAsync(source, root, (await source.ListTrackedPathsAsync(cancellationToken).ConfigureAwait(false)).Where(IsBuildInput), cancellationToken)
                .ConfigureAwait(false);
        }

        return await BuildAsync(root, Path.Combine(work, "cli"), onLine, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Writes <paramref name="paths"/> as <paramref name="source"/> has them under <paramref name="tree"/>.</summary>
    public static async Task StageAsync(RepoSourceReader source, string tree, IEnumerable<string> paths, CancellationToken cancellationToken)
    {
        var utf8NoBom = new System.Text.UTF8Encoding(false);
        foreach (var relative in paths.Distinct(StringComparer.Ordinal))
        {
            var destination = Path.Combine(tree, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            await File.WriteAllTextAsync(destination, await source.ReadTextAsync(relative, cancellationToken).ConfigureAwait(false), utf8NoBom, cancellationToken)
                .ConfigureAwait(false);
        }
    }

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
            ? throw new InvalidDataException($"Building {Project} failed (exit {outcome.ExitCode?.ToString() ?? "timeout"}).")
            : targetPath;
    }
}
