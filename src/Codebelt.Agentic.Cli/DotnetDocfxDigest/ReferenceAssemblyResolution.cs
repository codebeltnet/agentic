using System.Globalization;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxProjectInputs;

namespace Codebelt.Agentic.Cli.DotnetDocfxDigest;

internal static class DocfxReferenceAssemblyResolver
{
    private static readonly char[] PathSeparators = [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar];
    public static List<string> DistinctResolverPaths(IEnumerable<string> paths)
    {
        var byIdentity = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var fallback = new List<string>();
        foreach (var path in paths)
        {
            try
            {
                var identity = AssemblyName.GetAssemblyName(path).FullName;
                byIdentity.TryAdd(identity, path);
            }
            catch
            {
                fallback.Add(path);
            }
        }

        return byIdentity.Values.Concat(fallback).ToList();
    }

    public static void AddDotNetRuntimeAndPackResolverPaths(string runtimeDir, string? framework, Action<string> addPath)
    {
        var dotnetRoot = Directory.GetParent(runtimeDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))?
            .Parent?
            .Parent?
            .FullName;

        // When targeting a specific modern .NET TFM (e.g. net11.0 while host is net10.0), prefer
        // that TFM's installed Microsoft.NETCore.App shared runtime first so System.Private.CoreLib
        // and core BCL identities match the assembly's target framework.
        if (dotnetRoot is not null && TryParseDotNetMajorMinor(framework, out var targetMajor, out var targetMinor))
        {
            var sharedNetCoreDir = FindBestSharedFrameworkDir(dotnetRoot, "Microsoft.NETCore.App", targetMajor, targetMinor);
            if (sharedNetCoreDir is not null)
            {
                foreach (var dll in Directory.GetFiles(sharedNetCoreDir, "*.dll"))
                {
                    addPath(dll);
                }
            }
        }

        // Always keep host runtimeDir as core fallback (ensures System.Private.CoreLib is always
        // present for netstandard2.0/net48 or TFMs whose shared runtime is not installed).
        foreach (var dll in Directory.GetFiles(runtimeDir, "*.dll"))
        {
            addPath(dll);
        }

        var packPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        AddDotNetPackResolverPaths(runtimeDir, framework, packPaths);
        foreach (var dll in packPaths)
        {
            addPath(dll);
        }
    }

    public static void AddDotNetPackResolverPaths(string runtimeDir, string? framework, HashSet<string> resolverPaths)
    {
        if (string.IsNullOrWhiteSpace(framework))
        {
            return;
        }

        var dotnetRoot = Directory.GetParent(runtimeDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))?
            .Parent?
            .Parent?
            .FullName;
        if (dotnetRoot is null)
        {
            return;
        }

        var candidateFrameworks = new List<string> { framework.Trim() };
        var dash = framework.IndexOf('-');
        if (dash > 0)
        {
            var baseTfm = framework[..dash].Trim();
            if (!string.IsNullOrWhiteSpace(baseTfm))
            {
                candidateFrameworks.Add(baseTfm);
            }
        }

        var packsRoot = Path.Combine(dotnetRoot, "packs");
        if (Directory.Exists(packsRoot))
        {
            foreach (var pack in Directory.GetDirectories(packsRoot))
            {
                var packName = Path.GetFileName(pack);
                string? refDir = null;
                foreach (var candidateTfm in candidateFrameworks)
                {
                    refDir = Directory.GetDirectories(pack)
                        .Select(versionDir => (VersionDir: versionDir, VersionName: Path.GetFileName(versionDir), RefPath: Path.Combine(versionDir, "ref", candidateTfm)))
                        .Where(x => Directory.Exists(x.RefPath))
                        .OrderByDescending(x => ParsePackVersionKey(x.VersionName))
                        .Select(x => x.RefPath)
                        .FirstOrDefault();
                    if (refDir is not null)
                    {
                        break;
                    }
                }

                if (refDir is null)
                {
                    continue;
                }

                foreach (var dll in Directory.GetFiles(refDir, "*.dll"))
                {
                    // Never let a reference-only System.Private.CoreLib shadow the real runtime CoreLib.
                    if (string.Equals(packName, "Microsoft.NETCore.App.Ref", StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(Path.GetFileName(dll), "System.Private.CoreLib.dll", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    resolverPaths.Add(dll);
                }
            }
        }

        // Supplement with matching-major shared Microsoft.AspNetCore.App runtime assemblies when
        // available (covers environments where shared runtime is installed without the .Ref pack).
        if (TryParseDotNetMajorMinor(framework, out var major, out var minor))
        {
            var sharedAspNetDir = FindBestSharedFrameworkDir(dotnetRoot, "Microsoft.AspNetCore.App", major, minor);
            if (sharedAspNetDir is not null)
            {
                foreach (var dll in Directory.GetFiles(sharedAspNetDir, "*.dll"))
                {
                    resolverPaths.Add(dll);
                }
            }
        }
    }

    public static bool TryParseDotNetMajorMinor(string? framework, out int major, out int minor)
    {
        major = 0;
        minor = 0;
        if (string.IsNullOrWhiteSpace(framework))
        {
            return false;
        }

        var match = Regex.Match(framework.Trim(), @"^(?:net|netcoreapp)(\d+)\.(\d+)(?:-|$)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(5));
        if (!match.Success)
        {
            return false;
        }

        return int.TryParse(match.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out major) &&
               int.TryParse(match.Groups[2].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out minor);
    }

    public static string? FindBestSharedFrameworkDir(string dotnetRoot, string sharedName, int major, int minor)
    {
        var sharedRoot = Path.Combine(dotnetRoot, "shared", sharedName);
        if (!Directory.Exists(sharedRoot))
        {
            return null;
        }

        return Directory.GetDirectories(sharedRoot)
            .Select(dir => (Dir: dir, Key: ParsePackVersionKey(Path.GetFileName(dir))))
            .Where(x => x.Key.Major == major && x.Key.Minor == minor)
            .OrderByDescending(x => x.Key)
            .Select(x => x.Dir)
            .FirstOrDefault();
    }

    public static (int Major, int Minor, int Patch, int IsStable, string PreRelease) ParsePackVersionKey(string versionName)
    {
        var dash = versionName.IndexOf('-');
        var core = dash >= 0 ? versionName[..dash] : versionName;
        var pre = dash >= 0 ? versionName[(dash + 1)..] : string.Empty;
        var parts = core.Split('.');
        var major = parts.Length > 0 && int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var ma) ? ma : 0;
        var minor = parts.Length > 1 && int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var mi) ? mi : 0;
        var patch = parts.Length > 2 && int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var pa) ? pa : 0;
        return (major, minor, patch, string.IsNullOrEmpty(pre) ? 1 : 0, pre);
    }

    public static void AddProjectDependencyResolverPaths(ProjectInfo project, string assemblyPath, string configuration,
        string? framework, HashSet<string> resolverPaths)
    {
        var projectFramework = framework ?? DetectFrameworkFromAssemblyPath(project, Path.GetDirectoryName(project.Path)!, assemblyPath);
        AddProjectAssetsResolverPaths(project, projectFramework, resolverPaths);
        AddDepsJsonResolverPaths(project, assemblyPath, configuration, projectFramework, resolverPaths);
    }

    public static void AddProjectOutputResolverPaths(ProjectInfo project, string configuration, string? framework,
        HashSet<string> resolverPaths)
    {
        var projectDir = Path.GetDirectoryName(project.Path)!;
        var outputRoot = Path.Combine(projectDir, "bin", configuration);
        var searchRoot = string.IsNullOrWhiteSpace(framework)
            ? outputRoot
            : Path.Combine(outputRoot, framework);
        if (!Directory.Exists(searchRoot))
        {
            return;
        }

        foreach (var dll in Directory.GetFiles(searchRoot, "*.dll", SearchOption.TopDirectoryOnly))
        {
            resolverPaths.Add(dll);
        }
    }

    public static string? DetectFrameworkFromAssemblyPath(ProjectInfo project, string repoRoot, string assemblyPath)
    {
        var segments = Path.GetFullPath(assemblyPath)
            .Split(PathSeparators, StringSplitOptions.None);

        if (project.TargetFrameworks.Count > 0)
        {
            var matchedDeclared = project.TargetFrameworks.FirstOrDefault(tfm =>
                segments.Any(s => string.Equals(s, tfm, StringComparison.OrdinalIgnoreCase)));
            if (matchedDeclared is not null)
            {
                return matchedDeclared;
            }
        }

        // Recognize TFM path segment even when TargetFrameworks was inherited from Directory.Build.props.
        for (var i = segments.Length - 2; i >= 0; i--)
        {
            if (LooksLikeTargetFrameworkMoniker(segments[i]))
            {
                return segments[i];
            }
        }

        return null;
    }

    internal static void AddProjectAssetsResolverPaths(ProjectInfo project, string? framework, HashSet<string> resolverPaths)
    {
        var projectDir = Path.GetDirectoryName(project.Path)!;
        var assetsPath = Path.Combine(projectDir, "obj", "project.assets.json");
        if (!File.Exists(assetsPath))
        {
            return;
        }

        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(assetsPath), new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip
            });

            if (!doc.RootElement.TryGetProperty("targets", out var targets) ||
                targets.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            var packageFolders = ReadPackageFolders(doc.RootElement);
            foreach (var target in targets.EnumerateObject())
            {
                if (!IsMatchingAssetsTarget(target.Name, framework))
                {
                    continue;
                }

                foreach (var dependency in target.Value.EnumerateObject())
                {
                    AddAssetGroupResolverPaths(dependency, "compile", packageFolders, resolverPaths);
                    AddAssetGroupResolverPaths(dependency, "runtime", packageFolders, resolverPaths);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            // Missing asset details should not block metadata discovery when output-folder resolution is enough.
        }
    }

    internal static List<string> ReadPackageFolders(JsonElement root)
    {
        var packageFolders = new List<string>();
        if (!root.TryGetProperty("packageFolders", out var folders) ||
            folders.ValueKind != JsonValueKind.Object)
        {
            return packageFolders;
        }

        foreach (var folder in folders.EnumerateObject())
        {
            if (!string.IsNullOrWhiteSpace(folder.Name))
            {
                packageFolders.Add(folder.Name);
            }
        }

        return packageFolders;
    }

    internal static bool IsMatchingAssetsTarget(string targetName, string? framework)
    {
        if (string.IsNullOrWhiteSpace(framework))
        {
            return true;
        }

        var slash = targetName.IndexOf('/');
        var baseTarget = slash > 0 ? targetName[..slash] : targetName;
        if (string.Equals(baseTarget, framework, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var normalized = NormalizeNuGetFrameworkNameToTfm(baseTarget);
        return normalized is not null && string.Equals(normalized, framework, StringComparison.OrdinalIgnoreCase);
    }

    private static void AddAssetGroupResolverPaths(JsonProperty dependency, string groupName, List<string> packageFolders,
        HashSet<string> resolverPaths)
    {
        if (dependency.Value.ValueKind != JsonValueKind.Object ||
            !dependency.Value.TryGetProperty("type", out var typeElement) ||
            typeElement.ValueKind != JsonValueKind.String ||
            !string.Equals(typeElement.GetString(), "package", StringComparison.OrdinalIgnoreCase) ||
            !dependency.Value.TryGetProperty(groupName, out var group) ||
            group.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        var slash = dependency.Name.IndexOf('/');
        if (slash <= 0 || slash == dependency.Name.Length - 1)
        {
            return;
        }

        var packageId = dependency.Name[..slash];
        var version = dependency.Name[(slash + 1)..];
        foreach (var asset in group.EnumerateObject())
        {
            if (!asset.Name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ||
                asset.Name.EndsWith("/_._", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            foreach (var packageFolder in packageFolders)
            {
                var packageRoot = Path.Combine(packageFolder, packageId.ToLowerInvariant(), version.ToLowerInvariant());
                var fullPath = Path.GetFullPath(asset.Name.Replace('/', Path.DirectorySeparatorChar), packageRoot);
                if (File.Exists(fullPath))
                {
                    resolverPaths.Add(fullPath);
                    break;
                }

                packageRoot = Path.Combine(packageFolder, packageId, version);
                fullPath = Path.GetFullPath(asset.Name.Replace('/', Path.DirectorySeparatorChar), packageRoot);
                if (File.Exists(fullPath))
                {
                    resolverPaths.Add(fullPath);
                    break;
                }
            }
        }
    }

    internal static void AddDepsJsonResolverPaths(ProjectInfo project, string assemblyPath, string configuration,
        string? framework, HashSet<string> resolverPaths)
    {
        var projectDir = Path.GetDirectoryName(project.Path)!;
        var outputDir = Path.GetDirectoryName(assemblyPath)!;
        var depsName = Path.GetFileNameWithoutExtension(assemblyPath) + ".deps.json";
        var candidates = new List<string> { Path.Combine(outputDir, depsName) };

        if (!string.IsNullOrWhiteSpace(framework))
        {
            candidates.Add(Path.Combine(projectDir, "bin", configuration, framework, depsName));
        }

        foreach (var depsPath in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!File.Exists(depsPath))
            {
                continue;
            }

            AddDepsJsonPackagePaths(depsPath, resolverPaths);
        }
    }

    private static void AddDepsJsonPackagePaths(string depsPath, HashSet<string> resolverPaths)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(depsPath), new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip
            });

            if (!doc.RootElement.TryGetProperty("targets", out var targets) ||
                targets.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            var packageFolders = ResolveNuGetPackageFolders();
            foreach (var target in targets.EnumerateObject())
            {
                foreach (var dependency in target.Value.EnumerateObject())
                {
                    AddDepsRuntimeResolverPaths(dependency, packageFolders, resolverPaths);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            // project.assets.json is the primary package resolver; deps.json only supplements it.
        }
    }

    internal static List<string> ResolveNuGetPackageFolders()
    {
        var folders = new List<string>();
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(userProfile))
        {
            folders.Add(Path.Combine(userProfile, ".nuget", "packages"));
        }

        var packages = Environment.GetEnvironmentVariable("NUGET_PACKAGES");
        if (!string.IsNullOrWhiteSpace(packages))
        {
            folders.Insert(0, packages);
        }

        return folders.Where(Directory.Exists).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static void AddDepsRuntimeResolverPaths(JsonProperty dependency, List<string> packageFolders,
        HashSet<string> resolverPaths)
    {
        if (dependency.Value.ValueKind != JsonValueKind.Object ||
            !dependency.Value.TryGetProperty("runtime", out var runtime) ||
            runtime.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        var slash = dependency.Name.IndexOf('/');
        if (slash <= 0 || slash == dependency.Name.Length - 1)
        {
            return;
        }

        var packageId = dependency.Name[..slash];
        var version = dependency.Name[(slash + 1)..];
        foreach (var asset in runtime.EnumerateObject())
        {
            if (!asset.Name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ||
                asset.Name.EndsWith("/_._", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            foreach (var packageFolder in packageFolders)
            {
                var packageRoot = Path.Combine(packageFolder, packageId.ToLowerInvariant(), version.ToLowerInvariant());
                var fullPath = Path.GetFullPath(asset.Name.Replace('/', Path.DirectorySeparatorChar), packageRoot);
                if (File.Exists(fullPath))
                {
                    resolverPaths.Add(fullPath);
                    break;
                }
            }
        }
    }
}
