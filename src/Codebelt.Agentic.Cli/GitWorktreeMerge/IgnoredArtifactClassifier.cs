using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml;
using System.Xml.Linq;

namespace Codebelt.Agentic.Cli.GitWorktreeMerge;

internal sealed record IgnoredClassificationResult(
    bool AllDisposable,
    int DisposableFileCount,
    int DisposableDirectoryCount,
    IReadOnlyList<string> RetainedEntries,
    string Fingerprint);

/// <summary>
/// Deterministically classifies Git-ignored paths in a worktree, distinguishing positively evidenced,
/// reproducible .NET build/test/coverage artifacts from unknown, ambiguous, or potentially valuable local content.
/// Fails closed on reparse points, inspection errors, secrets, local configuration, or missing positive evidence.
/// </summary>
internal static class IgnoredArtifactClassifier
{
    private const int TextPrefixBytes = 4096;
    private const int MagicPrefixBytes = 32;
    private const long MaxManifestBytes = 4 * 1024 * 1024;

    private static readonly StringComparer PathComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private static readonly string[] ProjectExtensions = [".csproj", ".fsproj", ".vbproj"];

    private static readonly HashSet<string> ProtectedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".env", ".pfx", ".p12", ".pem", ".key", ".snk", ".jks", ".kdbx",
        ".cer", ".crt", ".der", ".user", ".suo", ".pubxml", ".runsettings",
        ".secret", ".credentials"
    };

    private static readonly HashSet<string> ProtectedExactFileNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ".env", "secrets.json", "appsettings.json", "local.settings.json",
        "nuget.config", "web.config", "app.config", "id_rsa", "id_ed25519",
        ".npmrc", ".pypirc", ".netrc"
    };

    private enum ContainerKind
    {
        None,
        DotNetObj,
        DotNetBin,
        DotNetTestResults
    }

    private sealed record ContainerContext(ContainerKind Kind, string ContainerRoot, string? ProjectDirectory, string? ProjectFileName);

    private sealed record ProjectObjEvidence(
        bool HasObjEvidence,
        HashSet<string> ManifestPaths,
        Dictionary<string, List<string>> NuGetAssetSources)
    {
        public Dictionary<string, string> PublishSources { get; } = new(PathComparer);
        public HashSet<string> PublishLists { get; } = new(PathComparer);
    }

    public static IgnoredClassificationResult Classify(string worktreeRoot, IReadOnlyList<string> ignoredRelativePaths)
    {
        if (ignoredRelativePaths.Count == 0)
        {
            return new(true, 0, 0, [], string.Empty);
        }

        string rootFull;
        try
        {
            rootFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(worktreeRoot));
        }
        catch (Exception exception) when (IsFilesystemException(exception))
        {
            return new(false, 0, 0, [worktreeRoot], string.Empty);
        }

        var retained = new List<string>();
        var disposableFiles = 0;
        var disposableDirectories = 0;
        var fingerprintEntries = new List<string>();
        var projectEvidenceCache = new Dictionary<string, ProjectObjEvidence>(PathComparer);

        foreach (var rawRelative in ignoredRelativePaths)
        {
            var trimmed = rawRelative.TrimEnd('/', '\\');
            if (string.IsNullOrEmpty(trimmed) || !TryResolveSafeChild(rootFull, trimmed, out var fullPath, out var attributes))
            {
                retained.Add(rawRelative);
                continue;
            }

            if ((attributes & FileAttributes.Directory) != 0)
            {
                if (!ClassifyDirectory(rootFull, fullPath, projectEvidenceCache, fingerprintEntries, retained,
                        ref disposableFiles, ref disposableDirectories))
                {
                    retained.Add(rawRelative);
                }
            }
            else
            {
                if (!ClassifySingleFile(rootFull, fullPath, projectEvidenceCache, fingerprintEntries))
                {
                    retained.Add(rawRelative);
                }
                else
                {
                    disposableFiles++;
                }
            }
        }

        if (retained.Count > 0)
        {
            return new(false, disposableFiles, disposableDirectories, retained, string.Empty);
        }

        fingerprintEntries.Sort(StringComparer.Ordinal);
        var fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', fingerprintEntries))));
        return new(true, disposableFiles, disposableDirectories, [], fingerprint);
    }

    private static bool ClassifyDirectory(
        string rootFull,
        string directoryPath,
        Dictionary<string, ProjectObjEvidence> projectEvidenceCache,
        List<string> fingerprintEntries,
        List<string> retained,
        ref int disposableFiles,
        ref int disposableDirectories)
    {
        var context = ResolveContainer(rootFull, directoryPath);
        if (context.Kind == ContainerKind.None)
        {
            return false;
        }

        var files = new List<FileInfo>();
        var directoryCount = 1;
        var stack = new Stack<string>();
        stack.Push(directoryPath);

        try
        {
            while (stack.Count > 0)
            {
                var current = stack.Pop();
                var currentInfo = new DirectoryInfo(current);
                if (IsReparsePoint(currentInfo))
                {
                    return false;
                }

                foreach (var entry in currentInfo.EnumerateFileSystemInfos())
                {
                    if (IsReparsePoint(entry))
                    {
                        retained.Add(Path.GetRelativePath(rootFull, entry.FullName).Replace('\\', '/'));
                        return false;
                    }

                    if (entry is DirectoryInfo childDirectory)
                    {
                        directoryCount++;
                        stack.Push(childDirectory.FullName);
                    }
                    else if (entry is FileInfo childFile)
                    {
                        files.Add(childFile);
                    }
                    else
                    {
                        return false;
                    }
                }
            }
        }
        catch (Exception exception) when (IsFilesystemException(exception))
        {
            return false;
        }

        // Never trust directory name alone; an empty ignored directory lacks positive evidence.
        if (files.Count == 0)
        {
            return false;
        }

        var hasPositiveEvidence = false;
        ProjectObjEvidence? projectEvidence = null;

        if (context.Kind is ContainerKind.DotNetObj or ContainerKind.DotNetBin)
        {
            projectEvidence = GetOrInspectProjectObj(rootFull, context.ProjectDirectory!, context.ProjectFileName!, projectEvidenceCache);
            if (projectEvidence.HasObjEvidence)
            {
                hasPositiveEvidence = true;
            }
        }

        var initialRetained = retained.Count;
        foreach (var file in files)
        {
            if (IsProtectedSecretOrConfig(file.Name)
                || !IsAllowedGeneratedFile(rootFull, file.FullName, file.Name, context, projectEvidence, out var providesPositiveEvidence))
            {
                retained.Add(Path.GetRelativePath(rootFull, file.FullName).Replace('\\', '/'));
                continue;
            }

            if (providesPositiveEvidence)
            {
                hasPositiveEvidence = true;
            }

            try
            {
                var relative = Path.GetRelativePath(rootFull, file.FullName).Replace('\\', '/');
                fingerprintEntries.Add($"{relative}|{file.Length}|{file.LastWriteTimeUtc.Ticks}");
            }
            catch (Exception exception) when (IsFilesystemException(exception))
            {
                return false;
            }
        }

        if (!hasPositiveEvidence || retained.Count != initialRetained)
        {
            return false;
        }

        disposableFiles += files.Count;
        disposableDirectories += directoryCount;
        return true;
    }

    private static bool ClassifySingleFile(
        string rootFull,
        string filePath,
        Dictionary<string, ProjectObjEvidence> projectEvidenceCache,
        List<string> fingerprintEntries)
    {
        FileInfo fileInfo;
        try
        {
            fileInfo = new FileInfo(filePath);
            if (!fileInfo.Exists || IsReparsePoint(fileInfo))
            {
                return false;
            }
        }
        catch (Exception exception) when (IsFilesystemException(exception))
        {
            return false;
        }

        if (IsProtectedSecretOrConfig(fileInfo.Name))
        {
            return false;
        }

        var parentDirectory = fileInfo.DirectoryName;
        var context = parentDirectory is null
            ? new ContainerContext(ContainerKind.None, string.Empty, null, null)
            : ResolveContainer(rootFull, parentDirectory);

        if (context.Kind == ContainerKind.None)
        {
            // Outside bin/, obj/, or TestResults/, only standalone content-verified test/coverage reports are disposable.
            if (!IsVerifiedTestOrCoverageReport(fileInfo.FullName, fileInfo.Name))
            {
                return false;
            }
        }
        else
        {
            ProjectObjEvidence? projectEvidence = null;
            var hasPositiveEvidence = false;

            if (context.Kind is ContainerKind.DotNetObj or ContainerKind.DotNetBin)
            {
                projectEvidence = GetOrInspectProjectObj(rootFull, context.ProjectDirectory!, context.ProjectFileName!, projectEvidenceCache);
                hasPositiveEvidence = projectEvidence.HasObjEvidence;
            }

            if (!IsAllowedGeneratedFile(rootFull, fileInfo.FullName, fileInfo.Name, context, projectEvidence, out var providesPositiveEvidence))
            {
                return false;
            }

            if (!hasPositiveEvidence && !providesPositiveEvidence)
            {
                return false;
            }
        }

        try
        {
            var relative = Path.GetRelativePath(rootFull, fileInfo.FullName).Replace('\\', '/');
            fingerprintEntries.Add($"{relative}|{fileInfo.Length}|{fileInfo.LastWriteTimeUtc.Ticks}");
            return true;
        }
        catch (Exception exception) when (IsFilesystemException(exception))
        {
            return false;
        }
    }

    private static ContainerContext ResolveContainer(string rootFull, string directoryPath)
    {
        var current = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directoryPath));
        while (IsStrictlyInsideOrEqual(rootFull, current) && !PathComparer.Equals(current, rootFull))
        {
            var name = Path.GetFileName(current);
            var parent = Path.GetDirectoryName(current);
            if (string.Equals(name, "obj", StringComparison.OrdinalIgnoreCase) && parent is not null
                && TryFindProjectFile(parent, out var objProjectFile))
            {
                return new(ContainerKind.DotNetObj, current, parent, objProjectFile);
            }

            if (string.Equals(name, "bin", StringComparison.OrdinalIgnoreCase) && parent is not null
                && TryFindProjectFile(parent, out var binProjectFile))
            {
                return new(ContainerKind.DotNetBin, current, parent, binProjectFile);
            }

            if (string.Equals(name, "TestResults", StringComparison.OrdinalIgnoreCase))
            {
                return new(ContainerKind.DotNetTestResults, current, parent, null);
            }

            if (parent is null)
            {
                break;
            }

            current = Path.TrimEndingDirectorySeparator(parent);
        }

        return new(ContainerKind.None, string.Empty, null, null);
    }

    private static ProjectObjEvidence GetOrInspectProjectObj(
        string rootFull,
        string projectDirectory,
        string projectFileName,
        Dictionary<string, ProjectObjEvidence> cache)
    {
        if (cache.TryGetValue(projectDirectory, out var cached))
        {
            return cached;
        }

        var manifestPaths = new HashSet<string>(PathComparer);
        var nuGetAssetSources = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var hasEvidence = false;
        var objDir = Path.Combine(projectDirectory, "obj");
        var binDir = Path.Combine(projectDirectory, "bin");
        var expectedManifestName = projectFileName + ".FileListAbsolute.txt";
        var publishLists = new List<FileInfo>();

        if (Directory.Exists(objDir) && TryResolveSafeChild(rootFull, Path.GetRelativePath(rootFull, objDir), out var safeObjDir, out var objAttrs)
            && (objAttrs & FileAttributes.Directory) != 0)
        {
            var stack = new Stack<string>();
            stack.Push(safeObjDir);
            try
            {
                while (stack.Count > 0)
                {
                    var current = stack.Pop();
                    var dirInfo = new DirectoryInfo(current);
                    if (IsReparsePoint(dirInfo))
                    {
                        cache[projectDirectory] = new(false, new HashSet<string>(PathComparer), new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase));
                        return cache[projectDirectory];
                    }

                    foreach (var entry in dirInfo.EnumerateFileSystemInfos())
                    {
                        if (IsReparsePoint(entry))
                        {
                            cache[projectDirectory] = new(false, new HashSet<string>(PathComparer), new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase));
                            return cache[projectDirectory];
                        }

                        if (entry is DirectoryInfo subDir)
                        {
                            stack.Push(subDir.FullName);
                        }
                        else if (entry is FileInfo file)
                        {
                            if (file.Name.StartsWith("PublishOutputs.", StringComparison.Ordinal)
                                && file.Name.EndsWith(".txt", StringComparison.Ordinal))
                            {
                                publishLists.Add(file);
                            }

                            if (IsObjPositiveEvidenceFile(file.FullName, file.Name, projectDirectory))
                            {
                                hasEvidence = true;
                            }

                            if (string.Equals(file.Name, "project.assets.json", StringComparison.OrdinalIgnoreCase)
                                && PathComparer.Equals(file.DirectoryName, safeObjDir))
                            {
                                TryReadProjectAssetsSources(file, nuGetAssetSources);
                            }

                            if (string.Equals(file.Name, expectedManifestName, StringComparison.OrdinalIgnoreCase)
                                && TryReadFileListAbsolute(file, projectDirectory, objDir, binDir, manifestPaths))
                            {
                                hasEvidence = true;
                            }
                        }
                    }
                }
            }
            catch (Exception exception) when (IsFilesystemException(exception))
            {
                cache[projectDirectory] = new(false, new HashSet<string>(PathComparer), new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase));
                return cache[projectDirectory];
            }
        }

        var result = new ProjectObjEvidence(hasEvidence, manifestPaths, nuGetAssetSources);
        foreach (var list in publishLists)
        {
            ReadPublishList(list, objDir, binDir, result);
        }
        cache[projectDirectory] = result;
        return result;
    }

    private static void TryReadProjectAssetsSources(FileInfo assetsFile, Dictionary<string, List<string>> assetSources)
    {
        if (assetsFile.Length == 0 || assetsFile.Length > MaxManifestBytes)
        {
            return;
        }

        try
        {
            using var stream = new FileStream(assetsFile.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var document = JsonDocument.Parse(stream);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            var packageFolders = new List<string>();
            if (document.RootElement.TryGetProperty("packageFolders", out var foldersElement) && foldersElement.ValueKind == JsonValueKind.Object)
            {
                foreach (var folderProperty in foldersElement.EnumerateObject())
                {
                    if (!string.IsNullOrWhiteSpace(folderProperty.Name) && Directory.Exists(folderProperty.Name))
                    {
                        packageFolders.Add(Path.TrimEndingDirectorySeparator(Path.GetFullPath(folderProperty.Name)));
                    }
                }
            }

            if (packageFolders.Count == 0)
            {
                return;
            }

            if (document.RootElement.TryGetProperty("libraries", out var libraries) && libraries.ValueKind == JsonValueKind.Object)
            {
                foreach (var library in libraries.EnumerateObject())
                {
                    if (library.Value.ValueKind != JsonValueKind.Object
                        || !library.Value.TryGetProperty("path", out var pathElement)
                        || pathElement.ValueKind != JsonValueKind.String
                        || !library.Value.TryGetProperty("files", out var files)
                        || files.ValueKind != JsonValueKind.Array)
                    {
                        continue;
                    }

                    var libraryPath = pathElement.GetString();
                    if (string.IsNullOrWhiteSpace(libraryPath))
                    {
                        continue;
                    }

                    foreach (var fileEntry in files.EnumerateArray())
                    {
                        if (fileEntry.ValueKind != JsonValueKind.String)
                        {
                            continue;
                        }

                        var relativeAsset = fileEntry.GetString();
                        if (string.IsNullOrEmpty(relativeAsset))
                        {
                            continue;
                        }

                        var name = Path.GetFileName(relativeAsset);
                        var ext = Path.GetExtension(name);
                        if (!ext.Equals(".dll", StringComparison.OrdinalIgnoreCase)
                            && !ext.Equals(".so", StringComparison.OrdinalIgnoreCase)
                            && !ext.Equals(".dylib", StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        foreach (var folder in packageFolders)
                        {
                            var candidate = Path.GetFullPath(Path.Combine(folder, libraryPath, relativeAsset));
                            if (!IsStrictlyInsideOrEqual(folder, candidate) || !File.Exists(candidate))
                            {
                                continue;
                            }

                            var candidateInfo = new FileInfo(candidate);
                            if (IsReparsePoint(candidateInfo))
                            {
                                continue;
                            }

                            if (!assetSources.TryGetValue(name, out var list))
                            {
                                list = [];
                                assetSources[name] = list;
                            }

                            list.Add(candidate);
                        }
                    }
                }
            }
        }
        catch (Exception exception) when (IsFilesystemException(exception) || exception is JsonException)
        {
            assetSources.Clear();
        }
    }

    private static bool TryReadFileListAbsolute(
        FileInfo manifestFile,
        string projectDirectory,
        string objDir,
        string binDir,
        HashSet<string> manifestPaths)
    {
        if (manifestFile.Length == 0 || manifestFile.Length > MaxManifestBytes)
        {
            return false;
        }

        try
        {
            var localEntries = new List<string>();
            using var reader = new StreamReader(manifestFile.FullName, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            while (reader.ReadLine() is { } rawLine)
            {
                var line = rawLine.Trim();
                if (line.Length == 0)
                {
                    continue;
                }

                if (!Path.IsPathRooted(line))
                {
                    return false;
                }

                var normalized = Path.GetFullPath(line);
                if (!IsStrictlyInsideOrEqual(projectDirectory, normalized))
                {
                    return false;
                }

                if (IsStrictlyInsideOrEqual(objDir, normalized) || IsStrictlyInsideOrEqual(binDir, normalized))
                {
                    localEntries.Add(normalized);
                }
            }

            if (localEntries.Count == 0)
            {
                return false;
            }

            foreach (var entry in localEntries)
            {
                manifestPaths.Add(entry);
            }

            return true;
        }
        catch (Exception exception) when (IsFilesystemException(exception))
        {
            return false;
        }
    }

    // The SDK records absolute publish destinations under the matching configuration and TFM.
    // Membership alone is insufficient. Every copy must also match its build or publish intermediate.
    private static void ReadPublishList(FileInfo list, string obj, string bin, ProjectObjEvidence evidence)
    {
        try
        {
            var token = list.Name.Split('.');
            var relative = Path.GetRelativePath(obj, list.DirectoryName!);
            if (token.Length != 3 || token[1].Length != 10 || !token[1].All(char.IsAsciiHexDigit) || list.Length is 0 or > MaxManifestBytes
                || !relative.Contains(Path.DirectorySeparatorChar)) return;

            var build = Path.Combine(bin, relative);
            var publish = Path.Combine(build, "publish");
            var copies = new Dictionary<string, string>(PathComparer);
            foreach (var path in File.ReadLines(list.FullName))
            {
                if (!Path.IsPathFullyQualified(path) || !PathComparer.Equals(path, Path.GetFullPath(path))
                    || !IsStrictlyInsideOrEqual(publish, path)
                    || !TryResolveSafeChild(bin, Path.GetRelativePath(bin, path), out _, out _)) return;

                var name = Path.GetRelativePath(publish, path);
                var source = Path.Combine(build, name);
                if (!evidence.ManifestPaths.Contains(source) || IsProtectedSecretOrConfig(Path.GetFileName(source))
                    || !TryResolveSafeChild(bin, Path.GetRelativePath(bin, source), out _, out _)) return;

                var intermediate = Path.Combine(list.DirectoryName!, name);
                if (name.EndsWith(".deps.json", StringComparison.Ordinal) && File.Exists(intermediate))
                    source = intermediate;

                if (!copies.TryAdd(path, source)) return;
            }

            if (copies.Count == 0) return;
            foreach (var copy in copies) evidence.PublishSources[copy.Key] = copy.Value;
            evidence.PublishLists.Add(list.FullName);
        }
        catch (Exception ex) when (IsFilesystemException(ex))
        {
            // Incomplete or unreadable lists confer no evidence.
        }
    }

    private static bool IsGeneratedPackage(string root, string path, ContainerContext context, ProjectObjEvidence evidence)
    {
        try
        {
            var output = new FileInfo(path);
            if (!PathComparer.Equals(output.Directory?.Parent?.FullName, context.ContainerRoot)) return false;
            var spec = Path.Combine(context.ProjectDirectory!, "obj", output.Directory.Name, Path.ChangeExtension(output.Name, ".nuspec"));
            if (!TryResolveSafeChild(root, Path.GetRelativePath(root, spec), out _, out _)) return false;
            var file = new FileInfo(spec);
            if (file.Length is 0 or > MaxManifestBytes)
                return false;

            using var stream = file.OpenRead();
            using var reader = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit });
            var package = XElement.Load(reader);
            var ns = package.Name.Namespace;
            var metadata = package.Element(ns + "metadata");
            var id = metadata?.Element(ns + "id")?.Value;
            var version = metadata?.Element(ns + "version")?.Value;
            if (package.Name != ns + "package" || !ns.NamespaceName.StartsWith("http://schemas.microsoft.com/packaging/", StringComparison.Ordinal)
                || !ns.NamespaceName.EndsWith("/nuspec.xsd", StringComparison.Ordinal)
                || metadata?.Element(ns + "authors") is null || metadata.Element(ns + "description") is null
                || string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(version)
                || file.Name != $"{id}.{version}.nuspec") return false;

            var sources = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var entry in package.Element(ns + "files")?.Elements(ns + "file") ?? [])
            {
                var source = (string?)entry.Attribute("src");
                var target = ((string?)entry.Attribute("target"))?.Replace('\\', '/').TrimStart('/');
                if (source is null || !Path.IsPathFullyQualified(source) || !PathComparer.Equals(source, Path.GetFullPath(source))
                    || !TryResolveSafeChild(root, Path.GetRelativePath(root, source), out _, out _)
                    || string.IsNullOrEmpty(target) || target.Split('/').Any(part => part is "" or "." or "..")
                    || IsProtectedSecretOrConfig(Path.GetFileName(source)) || IsProtectedSecretOrConfig(Path.GetFileName(target))
                    || !sources.TryAdd(target, source))
                    return false;
            }
            if (!sources.Values.Any(source => evidence.ManifestPaths.Contains(source) || evidence.PublishSources.ContainsKey(source)))
                return false;
            return context.Kind == ContainerKind.DotNetObj || MatchesPackageArchive(path, id, version, sources);
        }
        catch (Exception ex) when (IsFilesystemException(ex) || ex is XmlException or InvalidDataException)
        {
            return false;
        }
    }

    // Default pack output must match every declared payload without extracting the archive.
    private static bool MatchesPackageArchive(string path, string id, string version, Dictionary<string, string> sources)
    {
        using var archive = ZipFile.OpenRead(path);
        var descriptors = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [id + ".nuspec"] = "package",
            ["_rels/.rels"] = "Relationships",
            ["[Content_Types].xml"] = "Types",
            ["package/services/metadata/core-properties/nuget.psmdcp"] = "coreProperties"
        };
        foreach (var entry in archive.Entries)
        {
            using var content = entry.Open();
            if (descriptors.Remove(entry.FullName, out var expected))
            {
                using var xml = XmlReader.Create(content, new XmlReaderSettings { MaxCharactersInDocument = MaxManifestBytes });
                var document = XElement.Load(xml);
                if (document.Name.LocalName != expected) return false;
                if (expected == "package")
                {
                    var embedded = document.Element(document.Name.Namespace + "metadata");
                    if (embedded?.Element(document.Name.Namespace + "id")?.Value != id
                        || embedded.Element(document.Name.Namespace + "version")?.Value != version) return false;
                }
                continue;
            }
            if (!sources.Remove(entry.FullName, out var source)) return false;
            using var original = File.OpenRead(source);
            if (entry.Length != original.Length || !SHA256.HashData(content).AsSpan().SequenceEqual(SHA256.HashData(original)))
                return false;
        }
        return sources.Count == 0 && descriptors.Count == 0;
    }

    // Pack can override the project version after build. Permit only that key change in both maps.
    private static bool OnlyProjectVersionDiffers(string build, string intermediate, string? buildVersion = null, string? publishVersion = null)
    {
        try
        {
            if (new FileInfo(build).Length > MaxManifestBytes || new FileInfo(intermediate).Length > MaxManifestBytes)
                return false;
            var first = JsonNode.Parse(File.ReadAllBytes(build));
            var second = JsonNode.Parse(File.ReadAllBytes(intermediate));
            var name = Path.GetFileName(build)[..^".deps.json".Length];
            var prefix = name + "/";
            if (first?["libraries"] is not JsonObject libraries || second?["libraries"] is not JsonObject published
                || first["runtimeTarget"]?["name"]?.GetValue<string>() is not { } target
                || first["targets"]?[target] is not JsonObject entries) return false;

            string? ProjectKey(JsonObject map) => map.SingleOrDefault(pair =>
                pair.Key.StartsWith(prefix, StringComparison.Ordinal) && pair.Value?["type"]?.GetValue<string>() == "project").Key;

            var oldKey = ProjectKey(libraries);
            var newKey = ProjectKey(published);
            if (oldKey is null || newKey is null || oldKey == newKey
                || !Version.TryParse(oldKey[prefix.Length..].Split(['-', '+'], 2)[0], out _)
                || !Version.TryParse(newKey[prefix.Length..].Split(['-', '+'], 2)[0], out _)) return false;
            if (buildVersion is not null && (oldKey != prefix + buildVersion || newKey != prefix + publishVersion
                || entries[oldKey]?["runtime"]?[name + ".dll"] is not JsonObject)) return false;
            foreach (var map in new[] { libraries, entries })
            {
                if (!map.Remove(oldKey, out var value) || value is not JsonObject || map.ContainsKey(newKey)) return false;
                map.Add(newKey, value);
            }
            return JsonNode.DeepEquals(first, second);
        }
        catch (Exception ex) when (IsFilesystemException(ex) || ex is JsonException or InvalidOperationException)
        {
            return false;
        }
    }

    // A later build can replace bin/ while publish/ still holds the previous project version.
    // Only the project's own assembly and its paired Windows apphost qualify, never dependencies.
    private static bool IsVersionedProjectOutput(string path, string source, ProjectObjEvidence evidence)
    {
        try
        {
            var extension = Path.GetExtension(path);
            if (extension is not (".dll" or ".exe") || !HasBinaryMagic(path, extension)) return false;
            var name = Path.GetFileNameWithoutExtension(path);
            var dll = Path.ChangeExtension(path, ".dll");
            var deps = Path.ChangeExtension(path, ".deps.json");
            if (!PathComparer.Equals(path, Path.Combine(Path.GetDirectoryName(source)!, "publish", Path.GetFileName(path)))
                || !evidence.PublishSources.TryGetValue(dll, out var buildDll)
                || !evidence.PublishSources.TryGetValue(deps, out var intermediate)
                || !evidence.ManifestPaths.Contains(Path.Combine(Path.GetDirectoryName(intermediate)!, name + ".dll"))
                || !FilesHaveIdenticalContent(deps, intermediate)
                || AssemblyName.GetAssemblyName(dll).Name != name || AssemblyName.GetAssemblyName(buildDll).Name != name)
                return false;

            var current = FileVersionInfo.GetVersionInfo(buildDll);
            var previous = FileVersionInfo.GetVersionInfo(dll);
            if (current.ProductVersion is null || previous.ProductVersion is null
                || !OnlyProjectVersionDiffers(Path.ChangeExtension(buildDll, ".deps.json"), deps,
                    current.ProductVersion.Split('+')[0], previous.ProductVersion.Split('+')[0])) return false;

            return extension == ".dll" || (MatchesHost(path, previous) && MatchesHost(source, current));

            static bool MatchesHost(string host, FileVersionInfo assemblyInfo)
            {
                var info = FileVersionInfo.GetVersionInfo(host);
                return info.OriginalFilename == Path.GetFileName(assemblyInfo.FileName)
                    && info.ProductVersion == assemblyInfo.ProductVersion && info.ProductName == assemblyInfo.ProductName;
            }
        }
        catch (Exception ex) when (IsFilesystemException(ex) || ex is BadImageFormatException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    private static bool IsAllowedGeneratedFile(
        string root,
        string fullPath,
        string fileName,
        ContainerContext context,
        ProjectObjEvidence? projectEvidence,
        out bool providesPositiveEvidence)
    {
        providesPositiveEvidence = false;

        if (projectEvidence is not null)
        {
            if (projectEvidence.PublishSources.TryGetValue(fullPath, out var source))
            {
                return FilesHaveIdenticalContent(fullPath, source) || IsVersionedProjectOutput(fullPath, source, projectEvidence);
            }
            if (context.Kind == ContainerKind.DotNetBin)
            {
                if (fileName.EndsWith(".nupkg", StringComparison.OrdinalIgnoreCase))
                    return IsGeneratedPackage(root, fullPath, context, projectEvidence);
                if (Path.GetRelativePath(context.ContainerRoot, fullPath).Split(Path.DirectorySeparatorChar).Contains("publish", PathComparer))
                    return false;
                if (fileName.EndsWith(".inputs.sha256", StringComparison.Ordinal) && !projectEvidence.ManifestPaths.Contains(fullPath))
                    return IsCopiedInputsManifest(root, fullPath, context, projectEvidence);
            }

            if (context.Kind == ContainerKind.DotNetObj)
            {
                if (fileName.StartsWith("PublishOutputs.", StringComparison.Ordinal))
                    return projectEvidence.PublishLists.Contains(fullPath);
                if (fileName.EndsWith(".nuspec", StringComparison.OrdinalIgnoreCase))
                    return IsGeneratedPackage(root, fullPath, context, projectEvidence);
            }
        }

        if (projectEvidence is not null && projectEvidence.ManifestPaths.Contains(fullPath))
        {
            if (!VerifyManifestListedFile(fullPath, fileName, context, projectEvidence))
            {
                return false;
            }

            providesPositiveEvidence = true;
            return true;
        }

        return context.Kind switch
        {
            ContainerKind.DotNetObj => IsAllowedObjFile(fullPath, fileName, context, out providesPositiveEvidence),
            ContainerKind.DotNetBin => IsAllowedBinFile(fullPath, fileName, context, projectEvidence, out providesPositiveEvidence),
            ContainerKind.DotNetTestResults => IsAllowedTestResultsFile(fullPath, fileName, out providesPositiveEvidence),
            _ => false
        };
    }

    // Older builds registered the intermediate in FileWrites but omitted its output copy.
    private static bool IsCopiedInputsManifest(string root, string path, ContainerContext context, ProjectObjEvidence evidence)
    {
        try
        {
            var relative = Path.GetRelativePath(context.ContainerRoot, path);
            var assembly = path[..^".inputs.sha256".Length] + ".dll";
            if (relative.Split(Path.DirectorySeparatorChar) is not [var configuration, var framework, _]
                || !evidence.ManifestPaths.Contains(assembly)
                || !TryResolveSafeChild(root, Path.GetRelativePath(root, assembly), out _, out _) || !HasBinaryMagic(assembly, ".dll")
                || new FileInfo(path).Length is 0 or > MaxManifestBytes) return false;

            var intermediate = Path.Combine(context.ProjectDirectory!, "obj", relative);
            if (!evidence.ManifestPaths.Contains(intermediate)
                || !TryResolveSafeChild(root, Path.GetRelativePath(root, intermediate), out _, out _)
                || !FilesHaveIdenticalContent(path, intermediate)) return false;

            var project = Path.Combine(context.ProjectDirectory!, context.ProjectFileName!);
            using var stream = File.OpenRead(project);
            var projectInput = Path.GetRelativePath(root, project).Replace('\\', '/') + "=" + Convert.ToHexString(SHA256.HashData(stream));
            using var reader = File.OpenText(path);
            if (reader.ReadLine() != $"# configuration={configuration}"
                || reader.ReadLine() != $"# target-framework={framework}") return false;

            var foundProject = false;
            while (reader.ReadLine() is { } line)
            {
                var separator = line.LastIndexOf('=');
                if (separator <= 0 || line.Length - separator != 65 || !line[(separator + 1)..].All(char.IsAsciiHexDigit))
                    return false;
                var input = line[..separator];
                if (Path.IsPathRooted(input) || input.Contains('\\') || input.Split('/').Any(part => part is "" or "." or "..")
                    || IsProtectedSecretOrConfig(Path.GetFileName(input))) return false;
                if (line == projectInput) foundProject = true;
            }
            return foundProject;
        }
        catch (Exception ex) when (IsFilesystemException(ex))
        {
            return false;
        }
    }

    private static bool IsAllowedObjFile(string fullPath, string fileName, ContainerContext context, out bool providesPositiveEvidence)
    {
        providesPositiveEvidence = false;
        var projectDirectory = context.ProjectDirectory!;

        if (IsObjPositiveEvidenceFile(fullPath, fileName, projectDirectory))
        {
            providesPositiveEvidence = true;
            return true;
        }

        var extension = Path.GetExtension(fileName);
        if (fileName.EndsWith(".FileListAbsolute.txt", StringComparison.OrdinalIgnoreCase))
        {
            if (IsValidFileListAbsoluteHeader(fullPath, projectDirectory))
            {
                providesPositiveEvidence = true;
                return true;
            }

            return false;
        }

        if (fileName.EndsWith(".GeneratedMSBuildEditorConfig.editorconfig", StringComparison.OrdinalIgnoreCase))
        {
            return ContainsTextInPrefix(fullPath, "is_global = true");
        }

        if (fileName.EndsWith(".sourcelink.json", StringComparison.OrdinalIgnoreCase))
        {
            return ContainsAllTextInPrefix(fullPath, "\"documents\"");
        }

        if (fileName.EndsWith(".deps.json", StringComparison.OrdinalIgnoreCase))
        {
            if (ContainsAllTextInPrefix(fullPath, "\"runtimeTarget\"", "\"targets\""))
            {
                providesPositiveEvidence = true;
                return true;
            }

            return false;
        }

        if (fileName.EndsWith(".runtimeconfig.json", StringComparison.OrdinalIgnoreCase)
            || fileName.EndsWith(".runtimeconfig.dev.json", StringComparison.OrdinalIgnoreCase))
        {
            if (ContainsAllTextInPrefix(fullPath, "\"runtimeOptions\""))
            {
                providesPositiveEvidence = true;
                return true;
            }

            return false;
        }

        if (extension.Equals(".cs", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".fs", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".vb", StringComparison.OrdinalIgnoreCase))
        {
            if (ContainsTextInPrefix(fullPath, "<auto-generated") || ContainsTextInPrefix(fullPath, "<autogenerated"))
            {
                providesPositiveEvidence = true;
                return true;
            }

            return false;
        }

        if (extension.Equals(".cache", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".up2date", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".rsp", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".resources", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".baml", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".pri", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if ((fileName.Equals("apphost", StringComparison.OrdinalIgnoreCase)
                || fileName.Equals("apphost.exe", StringComparison.OrdinalIgnoreCase))
            && HasNestedBuildDepth(context.ContainerRoot, fullPath))
        {
            return HasBinaryMagic(fullPath, extension);
        }

        if (fileName.Equals("DotnetToolSettings.xml", StringComparison.OrdinalIgnoreCase)
            && HasNestedBuildDepth(context.ContainerRoot, fullPath))
        {
            return ContainsTextInPrefix(fullPath, "<DotNetCliTool");
        }

        if (extension.Equals(".props", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".targets", StringComparison.OrdinalIgnoreCase))
        {
            return ContainsTextInPrefix(fullPath, "<Project");
        }

        return false;
    }

    private static bool IsAllowedBinFile(
        string fullPath,
        string fileName,
        ContainerContext context,
        ProjectObjEvidence? projectEvidence,
        out bool providesPositiveEvidence)
    {
        providesPositiveEvidence = false;

        // Require nested <Config>/<TFM> depth under bin/ for non-manifest SDK outputs; never trust files at bin/ root.
        if (!HasNestedBuildDepth(context.ContainerRoot, fullPath))
        {
            return false;
        }

        var extension = Path.GetExtension(fileName);

        if (fileName.EndsWith(".deps.json", StringComparison.OrdinalIgnoreCase))
        {
            if (ContainsAllTextInPrefix(fullPath, "\"runtimeTarget\"", "\"targets\""))
            {
                providesPositiveEvidence = true;
                return true;
            }

            return false;
        }

        if (fileName.EndsWith(".runtimeconfig.json", StringComparison.OrdinalIgnoreCase)
            || fileName.EndsWith(".runtimeconfig.dev.json", StringComparison.OrdinalIgnoreCase))
        {
            if (ContainsAllTextInPrefix(fullPath, "\"runtimeOptions\""))
            {
                providesPositiveEvidence = true;
                return true;
            }

            return false;
        }

        if (fileName.EndsWith(".staticwebassets.endpoints.json", StringComparison.OrdinalIgnoreCase)
            || fileName.EndsWith(".staticwebassets.runtime.json", StringComparison.OrdinalIgnoreCase))
        {
            return ContainsTextInPrefix(fullPath, "{");
        }

        // Only allow unlisted native/managed libraries in bin/<Config>/<TFM>/ when byte-for-byte identical
        // to the exact NuGet package file resolved from obj/project.assets.json.
        if ((extension.Equals(".dll", StringComparison.OrdinalIgnoreCase)
                || extension.Equals(".so", StringComparison.OrdinalIgnoreCase)
                || extension.Equals(".dylib", StringComparison.OrdinalIgnoreCase))
            && projectEvidence is not null
            && projectEvidence.NuGetAssetSources.TryGetValue(fileName, out var nuGetCandidates)
            && HasBinaryMagic(fullPath, extension))
        {
            return MatchesAnySourceFileHash(fullPath, nuGetCandidates);
        }

        return false;
    }

    private static bool VerifyManifestListedFile(
        string fullPath,
        string fileName,
        ContainerContext context,
        ProjectObjEvidence projectEvidence)
    {
        if (!CanOpenForRead(fullPath))
        {
            return false;
        }

        var extension = Path.GetExtension(fileName);
        if ((extension.Equals(".dll", StringComparison.OrdinalIgnoreCase)
                || extension.Equals(".exe", StringComparison.OrdinalIgnoreCase)
                || extension.Equals(".so", StringComparison.OrdinalIgnoreCase)
                || extension.Equals(".dylib", StringComparison.OrdinalIgnoreCase))
            && !HasBinaryMagic(fullPath, extension))
        {
            return false;
        }

        if (context.Kind == ContainerKind.DotNetBin && context.ProjectDirectory is not null)
        {
            // When MSBuild keeps an intermediate counterpart in obj/<same-relative-path>, bin/ must match it byte-for-byte.
            var relativeToBin = Path.GetRelativePath(context.ContainerRoot, fullPath);
            var objCounterpart = Path.Combine(context.ProjectDirectory, "obj", relativeToBin);
            if (File.Exists(objCounterpart))
            {
                var counterpartInfo = new FileInfo(objCounterpart);
                return !IsReparsePoint(counterpartInfo) && (FilesHaveIdenticalContent(fullPath, objCounterpart)
                    || (fileName.EndsWith(".deps.json", StringComparison.Ordinal)
                        && projectEvidence.PublishSources.ContainsValue(objCounterpart)
                        && OnlyProjectVersionDiffers(fullPath, objCounterpart)));
            }

            // When a manifest-listed library resolves to a cached NuGet package file, verify byte-for-byte match.
            if ((extension.Equals(".dll", StringComparison.OrdinalIgnoreCase)
                    || extension.Equals(".so", StringComparison.OrdinalIgnoreCase)
                    || extension.Equals(".dylib", StringComparison.OrdinalIgnoreCase))
                && projectEvidence.NuGetAssetSources.TryGetValue(fileName, out var nuGetCandidates))
            {
                return MatchesAnySourceFileHash(fullPath, nuGetCandidates);
            }
        }

        return true;
    }

    private static bool MatchesAnySourceFileHash(string candidatePath, List<string> referencePaths)
    {
        foreach (var referencePath in referencePaths)
        {
            if (FilesHaveIdenticalContent(candidatePath, referencePath))
            {
                return true;
            }
        }

        return false;
    }

    private static bool FilesHaveIdenticalContent(string firstPath, string secondPath)
    {
        try
        {
            var firstInfo = new FileInfo(firstPath);
            var secondInfo = new FileInfo(secondPath);
            if (!firstInfo.Exists || !secondInfo.Exists || firstInfo.Length != secondInfo.Length)
            {
                return false;
            }

            using var firstStream = new FileStream(firstPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var secondStream = new FileStream(secondPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var firstHash = SHA256.HashData(firstStream);
            var secondHash = SHA256.HashData(secondStream);
            return firstHash.AsSpan().SequenceEqual(secondHash);
        }
        catch (Exception exception) when (IsFilesystemException(exception))
        {
            return false;
        }
    }

    private static bool HasNestedBuildDepth(string containerRoot, string fullPath)
    {
        var relative = Path.GetRelativePath(containerRoot, fullPath);
        var segments = relative.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
        // Require at least <Config>/<TFM>/<file> (3 segments) beneath bin/ or obj/.
        return segments.Length >= 3;
    }

    private static bool IsAllowedTestResultsFile(string fullPath, string fileName, out bool providesPositiveEvidence)
    {
        providesPositiveEvidence = false;

        if (IsVerifiedTestOrCoverageReport(fullPath, fileName))
        {
            providesPositiveEvidence = true;
            return true;
        }

        if (fileName.StartsWith("coverage", StringComparison.OrdinalIgnoreCase)
            && fileName.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
            && (ContainsTextInPrefix(fullPath, "\"Modules\"") || ContainsTextInPrefix(fullPath, "\"Classes\"") || ContainsTextInPrefix(fullPath, "\"Documents\"")))
        {
            providesPositiveEvidence = true;
            return true;
        }

        return false;
    }

    private static bool IsVerifiedTestOrCoverageReport(string fullPath, string fileName)
    {
        if (fileName.EndsWith(".trx", StringComparison.OrdinalIgnoreCase))
        {
            return ContainsTextInPrefix(fullPath, "<TestRun");
        }

        if (fileName.EndsWith(".cobertura.xml", StringComparison.OrdinalIgnoreCase))
        {
            return ContainsTextInPrefix(fullPath, "<coverage");
        }

        if (fileName.EndsWith(".opencover.xml", StringComparison.OrdinalIgnoreCase))
        {
            return ContainsTextInPrefix(fullPath, "<CoverageSession");
        }

        if (fileName.EndsWith(".junit.xml", StringComparison.OrdinalIgnoreCase)
            || (fileName.StartsWith("junit", StringComparison.OrdinalIgnoreCase) && fileName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase)))
        {
            return ContainsTextInPrefix(fullPath, "<testsuite");
        }

        if (fileName.StartsWith("coverage", StringComparison.OrdinalIgnoreCase)
            && fileName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
        {
            return ContainsTextInPrefix(fullPath, "<coverage") || ContainsTextInPrefix(fullPath, "<CoverageSession");
        }

        return false;
    }

    private static bool IsObjPositiveEvidenceFile(string fullPath, string fileName, string projectDirectory)
    {
        if (fileName.Equals("project.assets.json", StringComparison.OrdinalIgnoreCase))
        {
            return ContainsAllTextInPrefix(fullPath, "\"version\"", "\"targets\"")
                || ContainsAllTextInPrefix(fullPath, "\"version\"", "\"project\"");
        }

        if (fileName.Equals("project.nuget.cache", StringComparison.OrdinalIgnoreCase))
        {
            return ContainsAllTextInPrefix(fullPath, "\"version\"", "\"dgSpecHash\"");
        }

        if (fileName.EndsWith(".nuget.dgspec.json", StringComparison.OrdinalIgnoreCase))
        {
            return ContainsAllTextInPrefix(fullPath, "\"format\"", "\"restore\"");
        }

        if (fileName.EndsWith(".nuget.g.props", StringComparison.OrdinalIgnoreCase)
            || fileName.EndsWith(".nuget.g.targets", StringComparison.OrdinalIgnoreCase))
        {
            return ContainsTextInPrefix(fullPath, "<Project");
        }

        if (fileName.EndsWith(".FileListAbsolute.txt", StringComparison.OrdinalIgnoreCase))
        {
            return IsValidFileListAbsoluteHeader(fullPath, projectDirectory);
        }

        return false;
    }

    private static bool IsValidFileListAbsoluteHeader(string fullPath, string projectDirectory)
    {
        try
        {
            var info = new FileInfo(fullPath);
            if (!info.Exists || info.Length == 0 || info.Length > MaxManifestBytes)
            {
                return false;
            }

            using var reader = new StreamReader(fullPath, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            var validLines = 0;
            while (reader.ReadLine() is { } rawLine)
            {
                var line = rawLine.Trim();
                if (line.Length == 0)
                {
                    continue;
                }

                if (!Path.IsPathRooted(line))
                {
                    return false;
                }

                var normalized = Path.GetFullPath(line);
                if (!IsStrictlyInsideOrEqual(projectDirectory, normalized))
                {
                    return false;
                }

                validLines++;
            }

            return validLines > 0;
        }
        catch (Exception exception) when (IsFilesystemException(exception))
        {
            return false;
        }
    }

    internal static bool IsProtectedSecretOrConfig(string fileName)
    {
        if (ProtectedExactFileNames.Contains(fileName))
        {
            return true;
        }

        if (fileName.StartsWith(".env.", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (fileName.StartsWith("appsettings.", StringComparison.OrdinalIgnoreCase)
            && fileName.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (fileName.EndsWith(".secrets.json", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var extension = Path.GetExtension(fileName);
        return ProtectedExtensions.Contains(extension);
    }

    private static bool TryFindProjectFile(string directory, out string projectFileName)
    {
        projectFileName = string.Empty;
        try
        {
            var dirInfo = new DirectoryInfo(directory);
            if (!dirInfo.Exists || IsReparsePoint(dirInfo))
            {
                return false;
            }

            foreach (var file in dirInfo.EnumerateFiles())
            {
                if (IsReparsePoint(file))
                {
                    continue;
                }

                var ext = file.Extension;
                if (ProjectExtensions.Any(candidate => ext.Equals(candidate, StringComparison.OrdinalIgnoreCase)))
                {
                    projectFileName = file.Name;
                    return true;
                }
            }

            return false;
        }
        catch (Exception exception) when (IsFilesystemException(exception))
        {
            return false;
        }
    }

    private static bool TryResolveSafeChild(string rootFull, string relativePath, out string fullPath, out FileAttributes attributes)
    {
        fullPath = string.Empty;
        attributes = default;

        if (Path.IsPathRooted(relativePath))
        {
            return false;
        }

        var segments = relativePath.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0 || segments.Any(segment => segment is "." or ".."))
        {
            return false;
        }

        try
        {
            var current = rootFull;
            foreach (var segment in segments)
            {
                current = Path.Combine(current, segment);
                var segmentAttrs = File.GetAttributes(current);
                if ((segmentAttrs & FileAttributes.ReparsePoint) != 0)
                {
                    return false;
                }

                FileSystemInfo info = (segmentAttrs & FileAttributes.Directory) != 0
                    ? new DirectoryInfo(current)
                    : new FileInfo(current);
                if (info.LinkTarget is not null)
                {
                    return false;
                }

                attributes = segmentAttrs;
            }

            var resolved = Path.TrimEndingDirectorySeparator(Path.GetFullPath(current));
            if (!IsStrictlyInsideOrEqual(rootFull, resolved) || PathComparer.Equals(rootFull, resolved))
            {
                return false;
            }

            fullPath = resolved;
            return true;
        }
        catch (Exception exception) when (IsFilesystemException(exception))
        {
            return false;
        }
    }

    private static bool IsReparsePoint(FileSystemInfo info) =>
        (info.Attributes & FileAttributes.ReparsePoint) != 0 || info.LinkTarget is not null;

    private static bool IsStrictlyInsideOrEqual(string parent, string child)
    {
        var relative = Path.GetRelativePath(parent, child);
        return relative != ".." && !Path.IsPathRooted(relative)
            && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            && !relative.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal);
    }

    private static bool ContainsTextInPrefix(string fullPath, string token)
    {
        var text = TryReadTextPrefix(fullPath);
        return text is not null && text.Contains(token, StringComparison.OrdinalIgnoreCase);
    }

    private static bool ContainsAllTextInPrefix(string fullPath, params string[] tokens)
    {
        var text = TryReadTextPrefix(fullPath);
        if (text is null)
        {
            return false;
        }

        foreach (var token in tokens)
        {
            if (!text.Contains(token, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    private static bool CanOpenForRead(string fullPath)
    {
        try
        {
            using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            return true;
        }
        catch (Exception exception) when (IsFilesystemException(exception))
        {
            return false;
        }
    }

    private static string? TryReadTextPrefix(string fullPath)
    {
        try
        {
            using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var buffer = new byte[Math.Min(TextPrefixBytes, (int)Math.Min(stream.Length, TextPrefixBytes))];
            if (buffer.Length == 0)
            {
                return null;
            }

            var read = stream.Read(buffer, 0, buffer.Length);
            if (read == 0)
            {
                return null;
            }

            return Encoding.UTF8.GetString(buffer, 0, read);
        }
        catch (Exception exception) when (IsFilesystemException(exception))
        {
            return null;
        }
    }

    private static bool HasBinaryMagic(string fullPath, string extension)
    {
        var bytes = TryReadPrefixBytes(fullPath, MagicPrefixBytes);
        if (bytes is null || bytes.Length < 4)
        {
            return false;
        }

        // PE (.dll / .exe): "MZ"
        if (bytes[0] == 0x4D && bytes[1] == 0x5A)
        {
            return string.IsNullOrEmpty(extension)
                || extension.Equals(".dll", StringComparison.OrdinalIgnoreCase)
                || extension.Equals(".exe", StringComparison.OrdinalIgnoreCase);
        }

        // ELF (.so / Linux apphost): 0x7F 'E' 'L' 'F'
        if (bytes[0] == 0x7F && bytes[1] == 0x45 && bytes[2] == 0x4C && bytes[3] == 0x46)
        {
            return string.IsNullOrEmpty(extension) || extension.Equals(".so", StringComparison.OrdinalIgnoreCase);
        }

        // Mach-O (.dylib / macOS apphost)
        var magic = BitConverter.ToUInt32(bytes, 0);
        if (magic is 0xFEEDFACE or 0xFEEDFACF or 0xCEFAEDFE or 0xCFFAEDFE or 0xCAFEBABE or 0xBEBAFECA)
        {
            return string.IsNullOrEmpty(extension) || extension.Equals(".dylib", StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }

    private static byte[]? TryReadPrefixBytes(string fullPath, int maxLength)
    {
        try
        {
            using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var toRead = (int)Math.Min(stream.Length, maxLength);
            if (toRead <= 0)
            {
                return null;
            }

            var buffer = new byte[toRead];
            var read = stream.Read(buffer, 0, toRead);
            return read == toRead ? buffer : buffer[..read];
        }
        catch (Exception exception) when (IsFilesystemException(exception))
        {
            return null;
        }
    }

    private static bool IsFilesystemException(Exception exception) =>
        exception is IOException or UnauthorizedAccessException or SecurityException or ArgumentException or NotSupportedException;
}
