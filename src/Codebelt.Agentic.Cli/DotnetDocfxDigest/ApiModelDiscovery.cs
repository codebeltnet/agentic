using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxApiNaming;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxConfigLayout;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxProjectInputs;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxReferenceAssemblyResolver;

namespace Codebelt.Agentic.Cli.DotnetDocfxDigest;

internal sealed record DiscoveryAssembly(ProjectInfo Project, string AssemblyPath, string? TargetFramework);

internal static class DocfxApiModelDiscovery
{
    private const string ExtensionAttributeFullName = "System.Runtime.CompilerServices.ExtensionAttribute";

    /// <summary>
    /// Builds only the library projects listed in <c>docfx.json</c> (via a temporary <c>.slnx</c>)
    /// so the build stays scoped to documented inputs and never builds the unrelated remainder of
    /// a large product solution. Only reached when the caller passes <c>--build-api-model</c>.
    /// </summary>
    public static (bool Ok, string Output) BuildDocfxProjects(
        List<ProjectInfo> libraryProjects, string repoRoot, string configuration, bool hasStrongNameKey,
        int parallelism, DocfxProcessRunner processRunner)
    {
        if (libraryProjects.Count == 0)
        {
            return (true, string.Empty);
        }

        var signingProperty = hasStrongNameKey ? string.Empty : " -p:SkipSignAssembly=true";

        // Build the documented projects through a temporary .slnx so MSBuild restores and
        // compiles the documented dependency graph in a single pass. This keeps the build
        // scoped to docfx.json inputs and avoids building the entire product solution.
        var tempSolution = Path.Combine(Path.GetTempPath(), "docfx-digest-build-" + Guid.NewGuid().ToString("N") + ".slnx");
        try
        {
            var sln = new StringBuilder();
            sln.AppendLine("<Solution>");
            foreach (var proj in libraryProjects)
            {
                sln.AppendLine(CultureInfo.InvariantCulture, $"  <Project Path=\"{proj.Path}\" />");
            }

            sln.AppendLine("</Solution>");
            File.WriteAllText(tempSolution, sln.ToString(), new UTF8Encoding(false));

            var result = processRunner.Run("dotnet",
                $"build \"{tempSolution}\" -c {configuration} --nologo -m:{parallelism}{signingProperty}", repoRoot,
                permission: ProcessPermission.BuildApiModel,
                progress: new ProcessProgress("API build",
                    $"{libraryProjects.Count} project(s), {parallelism} runner(s)"));
            if (result.ExitCode != 0)
            {
                return (false, result.StdOut + result.StdErr);
            }

            return (true, result.StdOut + result.StdErr);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (false, $"Unable to prepare a scoped build solution: {ex.Message}");
        }
        finally
        {
            try
            {
                if (File.Exists(tempSolution))
                {
                    File.Delete(tempSolution);
                }
            }
            catch
            {
                // best effort
            }
        }
    }

    public static bool HasRootStrongNameKey(string repoRoot)
    {
        try
        {
            return Directory.EnumerateFiles(repoRoot, "*.snk", SearchOption.TopDirectoryOnly).Any();
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Resolves the candidate project list exclusively from the active <c>docfx.json</c>
    /// metadata configuration. Only <c>.csproj</c> files matched by a
    /// <c>metadata[].src[].files</c> include pattern and not excluded by a corresponding
    /// <c>exclude</c> pattern are returned. Paths are resolved relative to the
    /// <c>docfx.json</c> file location, de-duplicated, and sorted by normalised full path
    /// for deterministic ordering.
    /// </summary>
    public static List<ProjectInfo> DiscoverProjects(string docfxPath, string docfxWorkspace, Report report)
        => DiscoverProjects(docfxPath, docfxWorkspace, report, out _);

    public static List<ProjectInfo> DiscoverProjects(string docfxPath, string docfxWorkspace, Report report,
        out List<MetadataGroupInfo> groups)
    {
        groups = new List<MetadataGroupInfo>();
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(File.ReadAllText(docfxPath), new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip
            });
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            report.Errors.Add(new Diagnostic("PROJECT_DISCOVERY_FAILED", docfxPath, null,
                $"Unable to read docfx.json at '{docfxPath}' for project discovery: {ex.Message}"));
            return new List<ProjectInfo>();
        }

        var resolvedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var resolvedProjects = new List<(string NormalizedPath, ProjectInfo Project)>();
        var groupsByDest = new Dictionary<string, MetadataGroupInfo>(StringComparer.OrdinalIgnoreCase);

        using (doc)
        {
            if (!doc.RootElement.TryGetProperty("metadata", out var metadata))
            {
                report.Errors.Add(new Diagnostic("PROJECT_DISCOVERY_FAILED", docfxPath, null,
                    $"docfx.json at '{docfxPath}' has no 'metadata' section. " +
                    "Cannot determine which projects are included in the documentation surface."));
                return new List<ProjectInfo>();
            }

            var metadataIndex = -1;
            foreach (var entry in EnumerateMetadataEntries(metadata))
            {
                metadataIndex++;
                if (entry.ValueKind != JsonValueKind.Object || !entry.TryGetProperty("src", out var srcArray))
                {
                    continue;
                }

                // A metadata destination ("dest", default "api") defines a sampling group. Every
                // src.files mapping feeding that destination belongs to it; distinct destinations
                // are never collapsed into one ownership-free list.
                var dest = entry.TryGetProperty("dest", out var destEl) && destEl.ValueKind == JsonValueKind.String &&
                           !string.IsNullOrWhiteSpace(destEl.GetString())
                    ? NormalizeDocfxPath(destEl.GetString()!.Trim())
                    : "api";
                if (!groupsByDest.TryGetValue(dest, out var group))
                {
                    group = new MetadataGroupInfo(dest, metadataIndex, dest);
                    groupsByDest[dest] = group;
                    groups.Add(group);
                }

                if (entry.TryGetProperty("properties", out var props) && props.ValueKind == JsonValueKind.Object)
                {
                    foreach (var prop in props.EnumerateObject())
                    {
                        if (prop.Value.ValueKind == JsonValueKind.String)
                        {
                            group.Properties[prop.Name] = prop.Value.GetString() ?? string.Empty;
                        }
                    }
                }

                foreach (var srcEntry in EnumerateDocfxFileMappingEntries(srcArray))
                {
                    // Default base directory is the docfx.json workspace; overridden by src[].src.
                    var baseDir = docfxWorkspace;
                    var includePatterns = new List<string>();
                    var excludePatterns = new List<string>();

                    if (srcEntry.ValueKind == JsonValueKind.String)
                    {
                        includePatterns.Add(srcEntry.GetString() ?? string.Empty);
                    }
                    else if (srcEntry.ValueKind == JsonValueKind.Object)
                    {
                        if (srcEntry.TryGetProperty("src", out var srcBase) &&
                            srcBase.ValueKind == JsonValueKind.String &&
                            !string.IsNullOrWhiteSpace(srcBase.GetString()))
                        {
                            baseDir = Path.GetFullPath(srcBase.GetString()!, docfxWorkspace);
                        }

                        if (srcEntry.TryGetProperty("files", out var files))
                        {
                            includePatterns.AddRange(ReadDocfxGlobPatterns(files));
                        }

                        if (srcEntry.TryGetProperty("exclude", out var exclude))
                        {
                            excludePatterns.AddRange(ReadDocfxGlobPatterns(exclude));
                        }
                    }

                    foreach (var projectPath in ResolveCsprojGlobPatterns(baseDir, includePatterns, excludePatterns))
                    {
                        var normalizedPath = Path.GetFullPath(projectPath);
                        if (resolvedPaths.Add(normalizedPath))
                        {
                            resolvedProjects.Add((normalizedPath, ReadProject(normalizedPath)));
                        }

                        if (!group.ProjectPaths.Contains(normalizedPath, StringComparer.OrdinalIgnoreCase))
                        {
                            group.ProjectPaths.Add(normalizedPath);
                        }
                    }
                }
            }
        }

        if (resolvedProjects.Count == 0)
        {
            report.Errors.Add(new Diagnostic("PROJECT_DISCOVERY_FAILED", docfxPath, null,
                $"No projects were resolved from docfx.json at '{docfxPath}'. " +
                "Review the metadata[].src[].files and metadata[].src[].exclude configuration to ensure " +
                "it resolves to .csproj files in this repository. Projects not referenced by the active " +
                "docfx.json metadata configuration are intentionally excluded."));
            return new List<ProjectInfo>();
        }

        foreach (var group in groups)
        {
            group.ProjectPaths.Sort((a, b) => string.Compare(NormalizeDocfxPath(a), NormalizeDocfxPath(b), StringComparison.OrdinalIgnoreCase));
        }

        groups.Sort((a, b) => string.Compare(a.Dest, b.Dest, StringComparison.OrdinalIgnoreCase));

        // Sort by normalised path for deterministic, idempotent ordering.
        return resolvedProjects
            .OrderBy(p => NormalizeDocfxPath(p.NormalizedPath), StringComparer.OrdinalIgnoreCase)
            .Select(p => p.Project)
            .ToList();
    }

    /// <summary>
    /// Resolves <c>.csproj</c> files from <paramref name="srcRoot"/> using DocFX-style glob
    /// <paramref name="includePatterns"/>, excluding paths matched by
    /// <paramref name="excludePatterns"/>. All patterns are resolved relative to
    /// <paramref name="srcRoot"/> and converted to case-insensitive regular expressions using
    /// the same <see cref="GlobToRegex"/> logic used for Markdown inputs.
    /// </summary>
    public static IEnumerable<string> ResolveCsprojGlobPatterns(
        string srcRoot,
        IEnumerable<string> includePatterns,
        IEnumerable<string> excludePatterns)
    {
        var excludes = excludePatterns
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(GlobToRegex)
            .ToList();

        foreach (var pattern in includePatterns)
        {
            if (string.IsNullOrWhiteSpace(pattern))
            {
                continue;
            }

            var searchRoot = ResolveGlobSearchRoot(srcRoot, pattern);

            if (!Directory.Exists(searchRoot))
            {
                // May be an exact path rather than a glob.
                var exactFile = Path.GetFullPath(pattern, srcRoot);
                if (File.Exists(exactFile) &&
                    string.Equals(Path.GetExtension(exactFile), ".csproj", StringComparison.OrdinalIgnoreCase))
                {
                    var rel = NormalizeDocfxPath(Path.GetRelativePath(srcRoot, exactFile));
                    if (!excludes.Any(excl => excl.IsMatch(rel)))
                    {
                        yield return exactFile;
                    }
                }

                continue;
            }

            var includeRegex = GlobToRegex(pattern);
            foreach (var file in EnumerateFiles(searchRoot, "*.csproj"))
            {
                var relative = NormalizeDocfxPath(Path.GetRelativePath(srcRoot, file));
                if (includeRegex.IsMatch(relative) && !excludes.Any(excl => excl.IsMatch(relative)))
                {
                    yield return Path.GetFullPath(file);
                }
            }
        }
    }

    public static ApiModel DiscoverApi(List<ProjectInfo> libraryProjects, string repoRoot, string configuration, string? framework,
        Report report, out List<string> discoveredFrameworks)
    {
        discoveredFrameworks = new List<string>();
        var discoveryAssemblies = FindAssembliesForDiscovery(libraryProjects, repoRoot, configuration, framework);
        if (discoveryAssemblies.Count == 0)
        {
            return new ApiModel(new List<NamespaceInfo>(), new List<ApiTargetInfo>());
        }

        var runtimeDir = RuntimeEnvironment.GetRuntimeDirectory();
        var namespaces = new Dictionary<string, NamespaceInfo>(StringComparer.Ordinal);
        var discoveredTfmSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Isolate MetadataLoadContext per target framework so incompatible reference-pack versions
        // (e.g. net11.0 vs net10.0 vs netstandard2.0) are never mixed into a single resolver, while
        // consolidating all discovered public API surfaces across the requested framework scope.
        var buckets = discoveryAssemblies
            .GroupBy(item => item.TargetFramework ?? string.Empty, StringComparer.OrdinalIgnoreCase)
            .OrderBy(group => group.Key, StringComparer.OrdinalIgnoreCase);

        foreach (var bucket in buckets)
        {
            var bucketFramework = string.IsNullOrWhiteSpace(bucket.Key) ? null : bucket.Key;
            var bucketItems = bucket.ToList();
            if (bucketFramework is not null)
            {
                discoveredTfmSet.Add(bucketFramework);
            }

            var resolverPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var orderedResolverPaths = new List<string>();

            void AddResolverPath(string path)
            {
                if (resolverPaths.Add(path))
                {
                    orderedResolverPaths.Add(path);
                }
            }

            // 1. Add target-framework runtime and reference packs before falling back to host runtime.
            AddDotNetRuntimeAndPackResolverPaths(runtimeDir, bucketFramework, AddResolverPath);

            // 2. Add target assemblies and sibling DLLs from each assembly's own output directory.
            foreach (var item in bucketItems)
            {
                AddResolverPath(item.AssemblyPath);
                var dir = Path.GetDirectoryName(item.AssemblyPath)!;
                foreach (var sibling in Directory.GetFiles(dir, "*.dll"))
                {
                    AddResolverPath(sibling);
                }
            }

            // 3. Add output-folder DLLs for all library projects matching this bucket framework
            //    (plus project-specific dependency assets from project.assets.json and deps.json).
            var bucketDependencyPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var proj in libraryProjects)
            {
                AddProjectOutputResolverPaths(proj, configuration, bucketFramework, bucketDependencyPaths);
            }

            foreach (var item in bucketItems)
            {
                var effectiveFramework = bucketFramework ?? DetectFrameworkFromAssemblyPath(item.Project, repoRoot, item.AssemblyPath);
                AddProjectDependencyResolverPaths(item.Project, item.AssemblyPath, configuration, effectiveFramework, bucketDependencyPaths);
            }

            foreach (var depPath in bucketDependencyPaths)
            {
                AddResolverPath(depPath);
            }

            var resolver = new PathAssemblyResolver(DistinctResolverPaths(orderedResolverPaths));
            using var mlc = new MetadataLoadContext(resolver, "System.Private.CoreLib");

            foreach (var item in bucketItems)
            {
                Assembly asm;
                try
                {
                    asm = mlc.LoadFromAssemblyPath(item.AssemblyPath);
                }
                catch
                {
                    continue;
                }

                Type[] types;
                try
                {
                    types = asm.GetTypes();
                }
                catch (ReflectionTypeLoadException rtle)
                {
                    types = rtle.Types.Where(t => t is not null).Cast<Type>().ToArray();
                }
                catch
                {
                    continue;
                }

                foreach (var type in types)
                {
                    if (type is null || !IsExternallyVisible(type))
                    {
                        continue;
                    }

                    var nsName = type.Namespace;
                    if (string.IsNullOrEmpty(nsName))
                    {
                        continue;
                    }

                    if (!namespaces.TryGetValue(nsName, out var info))
                    {
                        info = new NamespaceInfo(nsName);
                        namespaces[nsName] = info;
                    }

                    // Track synthetic C# 14 extension-block containers so we can warn about DocFX #11010.
                    if (IsSyntheticExtensionBlockContainer(type))
                    {
                        info.HasCSharp14ExtensionBlocks = true;
                    }

                    CollectApiTargets(type, info);
                    CollectExtensionMethods(type, info);
                }
            }
        }

        discoveredFrameworks = discoveredTfmSet
            .OrderBy(tfm => tfm, StringComparer.OrdinalIgnoreCase)
            .ToList();

        AddExtensionBlockWarnings(namespaces.Values, report);

        var requiredExampleTargets = namespaces.Values
            .SelectMany(ns => ns.RequiredExampleTargets)
            .OrderBy(t => t.Uid, StringComparer.Ordinal)
            .ToList();

        return new ApiModel(namespaces.Values.ToList(), requiredExampleTargets);
    }

    public static List<DiscoveryAssembly> FindAssembliesForDiscovery(
        List<ProjectInfo> libraryProjects, string repoRoot, string configuration, string? framework)
    {
        var results = new List<DiscoveryAssembly>();
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var proj in libraryProjects)
        {
            if (!string.IsNullOrWhiteSpace(framework))
            {
                var dll = FindAssembly(proj, configuration, framework);
                if (dll is not null && seenPaths.Add(Path.GetFullPath(dll)))
                {
                    results.Add(new DiscoveryAssembly(proj, dll, framework.Trim()));
                }

                continue;
            }

            var evaluatedTfms = ResolveProjectTargetFrameworks(proj, repoRoot, configuration);
            var addedForProject = false;
            foreach (var tfm in evaluatedTfms)
            {
                var dll = FindAssembly(proj, configuration, tfm);
                if (dll is not null && seenPaths.Add(Path.GetFullPath(dll)))
                {
                    results.Add(new DiscoveryAssembly(proj, dll, tfm));
                    addedForProject = true;
                }
            }

            if (!addedForProject)
            {
                var fallbackDll = FindAssembly(proj, configuration, null);
                if (fallbackDll is not null && seenPaths.Add(Path.GetFullPath(fallbackDll)))
                {
                    var inferred = DetectFrameworkFromAssemblyPath(proj, repoRoot, fallbackDll);
                    results.Add(new DiscoveryAssembly(proj, fallbackDll, inferred));
                }
            }
        }

        return results;
    }

    public static NamespaceInfo GetOrAddNamespace(Dictionary<string, NamespaceInfo> namespaces, string name)
    {
        if (!namespaces.TryGetValue(name, out var info))
        {
            info = new NamespaceInfo(name);
            namespaces[name] = info;
        }

        return info;
    }

    public static void AddExtensionBlockWarnings(IEnumerable<NamespaceInfo> namespaces, Report report)
    {
        foreach (var ns in namespaces.Where(n => n.HasCSharp14ExtensionBlocks))
        {
            report.Warnings.Add(new Diagnostic("DOCFX_EXTENSION_BLOCK_UNSUPPORTED", null, ns.Name,
                $"Namespace {ns.Name} contains C# 14 extension-block types. DocFX (issue #11010) does not currently generate correct API metadata for extension blocks, so generated UIDs for those members may be missing or synthetic. Classic static extension methods with 'this' parameters remain fully supported. Do not exclude these APIs or invent special rules; continue generating docs for all discoverable public APIs and document the limitation in the overwrite file when needed."));
        }
    }

    public static void AddTypeTarget(NamespaceInfo ns, string uid, string nsName, string displayName)
    {
        AddTypeUid(ns, uid);
        var target = new ApiTargetInfo(uid, nsName, ApiTargetKind.Type, displayName);
        if (!ns.RequiredExampleTargets.Contains(target))
        {
            ns.RequiredExampleTargets.Add(target);
        }
    }

    public static void AddTypeUid(NamespaceInfo ns, string uid)
    {
        if (!string.IsNullOrEmpty(uid))
        {
            ns.TypeUids.Add(uid);
        }
    }

    public static void AddExtensionTarget(NamespaceInfo ns, string uid, string nsName, string displayName, string declaringTypeUid)
    {
        var target = new ApiTargetInfo(uid, nsName, ApiTargetKind.ExtensionMethod, displayName, declaringTypeUid);
        if (!ns.RequiredExampleTargets.Contains(target))
        {
            ns.RequiredExampleTargets.Add(target);
        }
    }

    public static void AddExtensionMethod(NamespaceInfo ns, string methodName, string methodDisplayName, string extendedType, string declaringClass)
    {
        var info = new ExtensionMethodInfo(methodName, methodDisplayName, extendedType, declaringClass);
        if (!ns.ExtensionMethods.Contains(info))
        {
            ns.ExtensionMethods.Add(info);
        }
    }

    internal static void CollectApiTargets(Type type, NamespaceInfo ns)
    {
        var documentedType = DocumentedApiOwnerType(type);
        var typeUid = TypeUid(documentedType);
        if (typeUid is null)
        {
            return;
        }

        AddTypeUid(ns, typeUid);
        if (ReferenceEquals(documentedType, type) && IsExampleRequiredType(documentedType))
        {
            var typeTarget = new ApiTargetInfo(typeUid, ns.Name, ApiTargetKind.Type, SimpleTypeName(documentedType));
            if (!ns.RequiredExampleTargets.Contains(typeTarget))
            {
                ns.RequiredExampleTargets.Add(typeTarget);
            }
        }

        MethodInfo[] methods;
        try
        {
            methods = type.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly);
        }
        catch
        {
            return;
        }

        foreach (var method in methods)
        {
            if (!method.IsPublic || method.IsSpecialName || method.IsAbstract || !HasExtensionAttribute(method))
            {
                continue;
            }

            var methodTarget = new ApiTargetInfo(MethodUid(typeUid, method), ns.Name, ApiTargetKind.ExtensionMethod, MethodDisplayName(method), typeUid);
            if (!ns.RequiredExampleTargets.Contains(methodTarget))
            {
                ns.RequiredExampleTargets.Add(methodTarget);
            }
        }
    }

    internal static void CollectExtensionMethods(Type type, NamespaceInfo ns)
    {
        if (!type.IsClass || !IsExternallyVisible(type))
        {
            return;
        }

        var documentedType = DocumentedApiOwnerType(type);
        var declaringClass = SimpleTypeName(documentedType);

        MethodInfo[] methods;
        try
        {
            methods = type.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly);
        }
        catch
        {
            return;
        }

        foreach (var method in methods)
        {
            if (!method.IsStatic || !method.IsPublic)
            {
                continue;
            }

            if (!HasExtensionAttribute(method))
            {
                continue;
            }

            var parameters = method.GetParameters();
            if (parameters.Length == 0)
            {
                continue;
            }

            var extendedType = ExtensionReceiverDisplayName(parameters[0].ParameterType);
            var extensionInfo = new ExtensionMethodInfo(method.Name, MethodDisplayName(method), extendedType, declaringClass);
            if (!ns.ExtensionMethods.Contains(extensionInfo))
            {
                ns.ExtensionMethods.Add(extensionInfo);
            }
        }
    }

    internal static Type DocumentedApiOwnerType(Type type)
    {
        while (IsSyntheticExtensionBlockContainer(type))
        {
            type = type.DeclaringType!;
        }

        return type;
    }

    internal static bool IsSyntheticExtensionBlockContainer(Type type)
    {
        if (!type.IsNested || !ContainsSyntheticExtensionBlockUidMarker(type.Name) || type.DeclaringType is null)
        {
            return false;
        }

        var authoredOwner = type.DeclaringType;
        while (authoredOwner.IsNested &&
               ContainsSyntheticExtensionBlockUidMarker(authoredOwner.Name) &&
               authoredOwner.DeclaringType is not null)
        {
            authoredOwner = authoredOwner.DeclaringType;
        }

        return authoredOwner.IsClass &&
               authoredOwner.IsAbstract &&
               authoredOwner.IsSealed &&
               IsExternallyVisible(authoredOwner);
    }

    internal static bool HasExtensionAttribute(MemberInfo member)
    {
        try
        {
            foreach (var attr in member.GetCustomAttributesData())
            {
                if (string.Equals(attr.AttributeType.FullName, ExtensionAttributeFullName, StringComparison.Ordinal))
                {
                    return true;
                }
            }
        }
        catch
        {
            // ignore
        }

        return false;
    }

    internal static bool IsExternallyVisible(Type type)
    {
        try
        {
            if (type.IsNested)
            {
                return type.IsNestedPublic && type.DeclaringType is not null && IsExternallyVisible(type.DeclaringType);
            }

            return type.IsPublic;
        }
        catch
        {
            return false;
        }
    }

    internal static bool IsExampleRequiredType(Type type)
    {
        if (type.IsInterface)
        {
            return false;
        }

        // Exclude abstract types, but allow every public static class (abstract+sealed in IL).
        // Static factories and other non-extension entry points are documentation targets too.
        if (type.IsAbstract && (!type.IsClass || !type.IsSealed))
        {
            return false;
        }

        return true;
    }

    internal static string? TypeUid(Type type)
    {
        var fullName = type.FullName;
        if (string.IsNullOrWhiteSpace(fullName))
        {
            return null;
        }

        return fullName.Replace('+', '.');
    }

    internal static string MethodUid(string typeUid, MethodInfo method)
    {
        var parameters = method.GetParameters()
            .Select(p => TypeUid(p.ParameterType) ?? SimpleTypeName(p.ParameterType));
        var genericArity = method.IsGenericMethodDefinition || method.IsGenericMethod
            ? "``" + method.GetGenericArguments().Length
            : string.Empty;

        return typeUid + "." + method.Name + genericArity + "(" + string.Join(",", parameters) + ")";
    }

    internal static string SimpleTypeName(Type type)
    {
        var name = type.Name;
        var tick = name.IndexOf('`');
        return tick >= 0 ? name[..tick] : name;
    }

    internal static string ExtensionReceiverDisplayName(Type type)
    {
        if (type.IsByRef)
        {
            type = type.GetElementType()!;
        }

        if (type.IsArray)
        {
            return ExtensionReceiverDisplayName(type.GetElementType()!) + "[]";
        }

        if (type.IsGenericParameter)
        {
            return type.Name;
        }

        var name = SimpleTypeName(type);
        if (!type.IsGenericType)
        {
            return name;
        }

        var args = type.GetGenericArguments().Select(ExtensionReceiverDisplayName);
        return name + "<" + string.Join(", ", args) + ">";
    }

    internal static string MethodDisplayName(MethodInfo method)
    {
        if (!method.IsGenericMethodDefinition && !method.IsGenericMethod)
        {
            return method.Name;
        }

        return ComposeMethodDisplayName(method.Name,
            "<" + string.Join(", ", method.GetGenericArguments().Select(argument => argument.Name)) + ">");
    }

    internal static string? FindAssembly(ProjectInfo project, string configuration, string? framework)
    {
        var projDir = Path.GetDirectoryName(project.Path)!;
        var dllName = project.AssemblyName + ".dll";

        // Prefer reference assemblies (ref/) when present, then regular output. Honor --framework.
        var roots = new[] { Path.Combine(projDir, "bin", configuration), Path.Combine(projDir, "obj", configuration) };
        string? fallback = null;

        foreach (var root in roots)
        {
            if (!Directory.Exists(root))
            {
                continue;
            }

            IEnumerable<string> candidates;
            try
            {
                candidates = Directory.GetFiles(root, dllName, SearchOption.AllDirectories);
            }
            catch
            {
                continue;
            }

            foreach (var candidate in candidates)
            {
                if (framework is not null && !candidate.Replace('\\', '/').Contains($"/{framework}/", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var isRef = candidate.Replace('\\', '/').Contains("/ref/", StringComparison.OrdinalIgnoreCase);
                if (isRef)
                {
                    return candidate;
                }

                fallback ??= candidate;
            }
        }

        return fallback;
    }
}
