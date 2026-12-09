using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using static DocfxConfigLayout;
using static DocfxConsumerApiSymbols;
using static DocfxMsBuildProjectEvaluator;
using static DocfxProjectInputs;

internal sealed record RunActionTypeOwner(
    string SimpleName,
    string Namespace,
    string FullName,
    RunActionProjectMeta Project);

internal sealed record RunActionExtensionOwner(
    string MethodName,
    string Namespace,
    string DeclaringType,
    RunActionProjectMeta Project);

internal sealed class RunActionDependencyIndex
{
    public Dictionary<string, RunActionProjectMeta> ProjectsByPath { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> CentralPackageVersions { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> BclNamespaces { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, HashSet<string>> BclTypesBySimpleName { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, List<RunActionTypeOwner>> RepoTypesBySimpleName { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, List<RunActionProjectMeta>> RepoNamespaces { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, List<RunActionExtensionOwner>> RepoExtensionMethods { get; } = new(StringComparer.Ordinal);
}

internal sealed record RunActionMissingPackage(
    string Type,
    string Package,
    string? Project,
    string Reason,
    string Diagnostic);

internal sealed record RunActionAmbiguousType(
    string Type,
    string[] Candidates,
    string Diagnostic);

internal static class DocfxRunActionDependencies
{
    public static RunActionDependencyIndex BuildRunActionDependencyIndex(
        string root,
        List<ProjectInfo> discoveredProjects,
        string[] platformAssemblyPaths,
        string? preferredFramework,
        Func<string, string, MsBuildProcessResult> runDotnet)
    {
        var index = new RunActionDependencyIndex();

        // 1. Index BCL public types and namespaces from TRUSTED_PLATFORM_ASSEMBLIES.
        try
        {
            var resolver = new PathAssemblyResolver(platformAssemblyPaths);
            using var mlc = new MetadataLoadContext(resolver);
            foreach (var asmPath in platformAssemblyPaths)
            {
                try
                {
                    var asm = mlc.LoadFromAssemblyPath(asmPath);
                    Type[] types;
                    try
                    {
                        types = asm.GetExportedTypes();
                    }
                    catch (ReflectionTypeLoadException rtle)
                    {
                        types = rtle.Types.Where(t => t is not null).ToArray()!;
                    }

                    foreach (var t in types)
                    {
                        if (string.IsNullOrEmpty(t.Namespace)) { continue; }
                        index.BclNamespaces.Add(t.Namespace);
                        var name = t.Name;
                        var tick = name.IndexOf('`');
                        if (tick >= 0) { name = name[..tick]; }
                        if (!index.BclTypesBySimpleName.TryGetValue(name, out var nsSet))
                        {
                            nsSet = new HashSet<string>(StringComparer.Ordinal);
                            index.BclTypesBySimpleName[name] = nsSet;
                        }
                        nsSet.Add(t.Namespace);
                    }
                }
                catch
                {
                    // Skip unloadable platform assemblies.
                }
            }
        }
        catch
        {
            // Fall back to empty BCL index if MetadataLoadContext fails.
        }

        // 2. Collect all relevant projects: docfx.json metadata projects + any src/**/*.csproj.
        var allProjectPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in discoveredProjects)
        {
            allProjectPaths.Add(Path.GetFullPath(p.Path));
        }
        var srcDir = Path.Combine(root, "src");
        if (Directory.Exists(srcDir))
        {
            foreach (var csproj in EnumerateFiles(srcDir, "*.csproj"))
            {
                allProjectPaths.Add(Path.GetFullPath(csproj));
            }
        }

        // 3. Evaluate MSBuild project properties/items in a single batched pass so conditional
        //    Directory.Build.props / .csproj settings (such as IsPackable, PackageId, Version, and
        //    TargetFrameworks) honor MSBuild conditions instead of raw XML traversal.
        var orderedProjectPaths = allProjectPaths.OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList();
        var msbuildEvaluated = EvaluateProjectsWithMsBuild(root, orderedProjectPaths, preferredFramework, runDotnet);

        var props = new StaticProjectPropsReader(root);
        foreach (var kvp in props.ReadDirectoryPackagesProps(root))
        {
            index.CentralPackageVersions[kvp.Key] = kvp.Value;
        }

        // 4. Populate every project's metadata, references, packability, and declared C# types/extensions.
        foreach (var projPath in orderedProjectPaths)
        {
            var info = discoveredProjects.FirstOrDefault(p => PathsEqual(p.Path, projPath)) ?? ReadProject(projPath);
            var meta = CreateProjectMeta(root, projPath, info, msbuildEvaluated.GetValueOrDefault(projPath), props);

            index.ProjectsByPath[projPath] = meta;

            if (meta.IsTest) { continue; }

            foreach (var csFile in EnumerateProjectSourceFiles(info))
            {
                string sourceText;
                try { sourceText = File.ReadAllText(csFile); }
                catch { continue; }

                var tree = CSharpSyntaxTree.ParseText(sourceText);
                var cu = tree.GetCompilationUnitRoot();

                foreach (var nsDecl in cu.DescendantNodes().OfType<BaseNamespaceDeclarationSyntax>())
                {
                    var nsName = nsDecl.Name.ToString();
                    if (!index.RepoNamespaces.TryGetValue(nsName, out var projList))
                    {
                        projList = new List<RunActionProjectMeta>();
                        index.RepoNamespaces[nsName] = projList;
                    }
                    if (!projList.Any(p => PathsEqual(p.FullPath, meta.FullPath)))
                    {
                        projList.Add(meta);
                    }
                }

                foreach (var typeDecl in cu.DescendantNodes().OfType<BaseTypeDeclarationSyntax>())
                {
                    if (!typeDecl.Modifiers.Any(m => m.IsKind(SyntaxKind.PublicKeyword))) { continue; }
                    var nsName = GetEnclosingNamespace(typeDecl);
                    if (string.IsNullOrEmpty(nsName)) { continue; }
                    var simpleName = typeDecl.Identifier.ValueText;
                    var fullName = $"{nsName}.{simpleName}";
                    if (!index.RepoTypesBySimpleName.TryGetValue(simpleName, out var owners))
                    {
                        owners = new List<RunActionTypeOwner>();
                        index.RepoTypesBySimpleName[simpleName] = owners;
                    }
                    if (!owners.Any(o => o.FullName == fullName && PathsEqual(o.Project.FullPath, meta.FullPath)))
                    {
                        owners.Add(new RunActionTypeOwner(simpleName, nsName, fullName, meta));
                    }

                    if (!index.RepoNamespaces.TryGetValue(nsName, out var projList))
                    {
                        projList = new List<RunActionProjectMeta>();
                        index.RepoNamespaces[nsName] = projList;
                    }
                    if (!projList.Any(p => PathsEqual(p.FullPath, meta.FullPath)))
                    {
                        projList.Add(meta);
                    }

                    if (typeDecl is ClassDeclarationSyntax classDecl &&
                        classDecl.Modifiers.Any(m => m.IsKind(SyntaxKind.StaticKeyword)))
                    {
                        foreach (var method in classDecl.Members.OfType<MethodDeclarationSyntax>())
                        {
                            if (!method.Modifiers.Any(m => m.IsKind(SyntaxKind.PublicKeyword)) ||
                                !method.Modifiers.Any(m => m.IsKind(SyntaxKind.StaticKeyword)))
                            {
                                continue;
                            }
                            if (method.ParameterList.Parameters.Count > 0 &&
                                method.ParameterList.Parameters[0].Modifiers.Any(m => m.IsKind(SyntaxKind.ThisKeyword)))
                            {
                                var mName = method.Identifier.ValueText;
                                if (!index.RepoExtensionMethods.TryGetValue(mName, out var extList))
                                {
                                    extList = new List<RunActionExtensionOwner>();
                                    index.RepoExtensionMethods[mName] = extList;
                                }
                                if (!extList.Any(e => e.Namespace == nsName && PathsEqual(e.Project.FullPath, meta.FullPath)))
                                {
                                    extList.Add(new RunActionExtensionOwner(mName, nsName, simpleName, meta));
                                }
                            }
                        }
                    }
                }
            }
        }

        return index;
    }

    public static object ResolveRunActionDependencies(
        CompilationUnitSyntax syntax,
        RunActionDependencyIndex index,
        string? ownerUid,
        bool isTest,
        bool isHostMode)
    {
        var importedNamespaces = new HashSet<string>(StringComparer.Ordinal);
        var aliasedNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var u in syntax.DescendantNodes().OfType<UsingDirectiveSyntax>())
        {
            if (u.Alias is not null)
            {
                aliasedNames.Add(u.Alias.Name.Identifier.ValueText);
                continue;
            }
            var nsName = u.Name?.ToString();
            if (!string.IsNullOrEmpty(nsName))
            {
                importedNamespaces.Add(nsName);
            }
        }

        var localNamespaces = new HashSet<string>(
            syntax.DescendantNodes().OfType<BaseNamespaceDeclarationSyntax>().Select(n => n.Name.ToString()),
            StringComparer.Ordinal);
        var localTypes = new HashSet<string>(
            syntax.DescendantNodes().OfType<BaseTypeDeclarationSyntax>().Select(t => t.Identifier.ValueText),
            StringComparer.Ordinal);

        // Collect unqualified type identifiers and static-access type identifiers referenced in the fence.
        var referencedSimpleTypes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in syntax.DescendantNodes())
        {
            switch (node)
            {
                case ObjectCreationExpressionSyntax obj when obj.Type is SimpleNameSyntax s:
                    referencedSimpleTypes.Add(s.Identifier.ValueText);
                    break;
                case VariableDeclarationSyntax vd when vd.Type is SimpleNameSyntax s && !s.IsVar:
                    referencedSimpleTypes.Add(s.Identifier.ValueText);
                    break;
                case ParameterSyntax p when p.Type is SimpleNameSyntax s:
                    referencedSimpleTypes.Add(s.Identifier.ValueText);
                    break;
                case BaseTypeSyntax bt when bt.Type is SimpleNameSyntax s:
                    referencedSimpleTypes.Add(s.Identifier.ValueText);
                    break;
                case TypeOfExpressionSyntax to when to.Type is SimpleNameSyntax s:
                    referencedSimpleTypes.Add(s.Identifier.ValueText);
                    break;
                case CastExpressionSyntax cast when cast.Type is SimpleNameSyntax s:
                    referencedSimpleTypes.Add(s.Identifier.ValueText);
                    break;
                case GenericNameSyntax gn:
                    referencedSimpleTypes.Add(gn.Identifier.ValueText);
                    break;
                case AttributeSyntax attr:
                    var aName = attr.Name.GetLastToken().ValueText;
                    referencedSimpleTypes.Add(aName);
                    if (!aName.EndsWith("Attribute", StringComparison.Ordinal))
                    {
                        referencedSimpleTypes.Add(aName + "Attribute");
                    }
                    break;
                case MemberAccessExpressionSyntax ma when ma.Expression is IdentifierNameSyntax id &&
                    id.Identifier.ValueText.Length > 0 && char.IsUpper(id.Identifier.ValueText[0]):
                    referencedSimpleTypes.Add(id.Identifier.ValueText);
                    break;
            }
        }
        referencedSimpleTypes.ExceptWith(localTypes);

        var invokedMethodNames = new HashSet<string>(
            syntax.DescendantNodes().OfType<InvocationExpressionSyntax>()
                .Select(i => i.Expression is MemberAccessExpressionSyntax ma ? ma.Name.Identifier.ValueText : null)
                .Where(n => !string.IsNullOrEmpty(n))!,
            StringComparer.Ordinal);

        var requiredProjects = new Dictionary<string, RunActionProjectMeta>(StringComparer.OrdinalIgnoreCase);
        var typeOwnership = new List<object>();
        var missingPackages = new List<RunActionMissingPackage>();
        var ambiguousTypes = new List<RunActionAmbiguousType>();
        var unresolvedUsings = new List<string>();
        var unversionedPackages = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var externalPins = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var frameworkReferences = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var sdk = isHostMode ? "Microsoft.NET.Sdk.Web" : "Microsoft.NET.Sdk";
        var resolvedNamespacesByType = new HashSet<string>(StringComparer.Ordinal);

        void AddProjectRequirement(RunActionProjectMeta proj, string? matchedType, string? matchedNs)
        {
            if (!proj.IsPackable)
            {
                var label = matchedType ?? matchedNs ?? proj.PackageId;
                var diag = $"missing-package: {label} -> {proj.PackageId} (unpublished project {proj.RelPath})";
                if (!missingPackages.Any(m => m.Diagnostic == diag))
                {
                    missingPackages.Add(new RunActionMissingPackage(label, proj.PackageId, proj.RelPath, "unpublished-project", diag));
                }
                return;
            }

            requiredProjects[proj.FullPath] = proj;
            if (proj.Sdk.Equals("Microsoft.NET.Sdk.Web", StringComparison.OrdinalIgnoreCase))
            {
                sdk = "Microsoft.NET.Sdk.Web";
                frameworkReferences.Add("Microsoft.AspNetCore.App");
            }
            foreach (var fw in proj.FrameworkReferences)
            {
                frameworkReferences.Add(fw);
            }
            if (string.IsNullOrEmpty(proj.Version))
            {
                unversionedPackages.Add(proj.PackageId);
            }
        }

        // 1. Resolve referenced simple types against repo type ownership.
        var searchNamespaces = new HashSet<string>(importedNamespaces, StringComparer.Ordinal);
        foreach (var lns in localNamespaces) { searchNamespaces.Add(lns); }

        foreach (var typeName in referencedSimpleTypes.OrderBy(t => t, StringComparer.Ordinal))
        {
            if (index.RepoTypesBySimpleName.TryGetValue(typeName, out var owners))
            {
                var matchingOwners = owners.Where(o => searchNamespaces.Contains(o.Namespace)).ToList();
                if (matchingOwners.Count == 0 && owners.Count == 1 && !string.IsNullOrEmpty(ownerUid) &&
                    ownerUid.StartsWith(owners[0].Namespace, StringComparison.Ordinal))
                {
                    matchingOwners = owners;
                }

                foreach (var owner in matchingOwners)
                {
                    resolvedNamespacesByType.Add(owner.Namespace);
                    typeOwnership.Add(new
                    {
                        type = owner.SimpleName,
                        @namespace = owner.Namespace,
                        package = owner.Project.PackageId,
                        project = owner.Project.RelPath,
                        packable = owner.Project.IsPackable,
                        version = owner.Project.Version
                    });
                    AddProjectRequirement(owner.Project, owner.SimpleName, owner.Namespace);
                }
            }
        }

        // 2. Resolve extension method calls against repo extension ownership.
        foreach (var mName in invokedMethodNames)
        {
            if (index.RepoExtensionMethods.TryGetValue(mName, out var extOwners))
            {
                foreach (var ext in extOwners.Where(e => searchNamespaces.Contains(e.Namespace)))
                {
                    resolvedNamespacesByType.Add(ext.Namespace);
                    AddProjectRequirement(ext.Project, $"{ext.DeclaringType}.{ext.MethodName}", ext.Namespace);
                }
            }
        }

        // 3. Detect CS0104 ambiguities for unqualified referenced types across BCL + Repo types in imported namespaces.
        foreach (var typeName in referencedSimpleTypes.OrderBy(t => t, StringComparer.Ordinal))
        {
            if (aliasedNames.Contains(typeName)) { continue; }
            var candidates = new SortedSet<string>(StringComparer.Ordinal);
            if (index.BclTypesBySimpleName.TryGetValue(typeName, out var bclNs))
            {
                foreach (var ns in bclNs.Where(importedNamespaces.Contains))
                {
                    candidates.Add($"{ns}.{typeName}");
                }
            }
            if (index.RepoTypesBySimpleName.TryGetValue(typeName, out var repoOwners))
            {
                foreach (var o in repoOwners.Where(o => importedNamespaces.Contains(o.Namespace)))
                {
                    candidates.Add(o.FullName);
                }
            }
            if (candidates.Count > 1)
            {
                var list = candidates.ToArray();
                ambiguousTypes.Add(new RunActionAmbiguousType(
                    typeName,
                    list,
                    $"ambiguous-type: {typeName} -> {string.Join(" | ", list)}"));
            }
        }

        // 4. Resolve remaining `using` directives (external packages, ASP.NET Core, xUnit, single-owner repo namespaces).
        var allExternalPkgRefs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        // Prefer versions from the example's own required projects first, then other packable projects, then non-packable projects, then root Directory.Packages.props.
        foreach (var proj in requiredProjects.Values.OrderBy(p => p.FullPath, StringComparer.OrdinalIgnoreCase))
        {
            foreach (var r in proj.PackageReferences.Where(r => !string.IsNullOrEmpty(r.Version)))
            {
                allExternalPkgRefs.TryAdd(r.Id, r.Version!);
            }
            foreach (var kvp in proj.CentralPackageVersions)
            {
                allExternalPkgRefs.TryAdd(kvp.Key, kvp.Value);
            }
        }
        foreach (var proj in index.ProjectsByPath.Values
            .OrderByDescending(p => p.IsPackable)
            .ThenBy(p => p.IsTest)
            .ThenBy(p => p.FullPath, StringComparer.OrdinalIgnoreCase))
        {
            foreach (var r in proj.PackageReferences.Where(r => !string.IsNullOrEmpty(r.Version)))
            {
                allExternalPkgRefs.TryAdd(r.Id, r.Version!);
            }
        }
        foreach (var kvp in index.CentralPackageVersions)
        {
            allExternalPkgRefs.TryAdd(kvp.Key, kvp.Value);
        }

        HashSet<string>? transitivePackages = null;
        foreach (var ns in importedNamespaces.OrderBy(n => n, StringComparer.Ordinal))
        {
            if (localNamespaces.Contains(ns)) { continue; }
            if (ns == "Xunit" || ns.StartsWith("Xunit.", StringComparison.Ordinal))
            {
                externalPins.TryAdd("xunit.v3", "4.0.3");
                continue;
            }
            if (ns == "Microsoft.AspNetCore" || ns.StartsWith("Microsoft.AspNetCore.", StringComparison.Ordinal))
            {
                sdk = "Microsoft.NET.Sdk.Web";
                frameworkReferences.Add("Microsoft.AspNetCore.App");
                continue;
            }
            if (index.BclNamespaces.Contains(ns) || ns == "System" || ns.StartsWith("System.", StringComparison.Ordinal))
            {
                if (!index.BclNamespaces.Contains(ns) && allExternalPkgRefs.TryGetValue(ns, out var sysPkgVer))
                {
                    externalPins[ns] = sysPkgVer;
                }
                continue;
            }
            if (resolvedNamespacesByType.Contains(ns)) { continue; }

            if (index.RepoNamespaces.TryGetValue(ns, out var repoProjs) && repoProjs.Count > 0)
            {
                if (repoProjs.Count == 1)
                {
                    AddProjectRequirement(repoProjs[0], null, ns);
                }
                else
                {
                    var matched = repoProjs.Where(p => !string.IsNullOrEmpty(ownerUid) && ownerUid.StartsWith(p.PackageId, StringComparison.OrdinalIgnoreCase)).ToList();
                    foreach (var p in (matched.Count > 0 ? matched : repoProjs.Where(p => p.IsPackable).Take(1).ToList()))
                    {
                        AddProjectRequirement(p, null, ns);
                    }
                }
                continue;
            }

            var bestPkg = allExternalPkgRefs.Keys
                .Where(pkg => (ns.Equals(pkg, StringComparison.OrdinalIgnoreCase) || ns.StartsWith(pkg + ".", StringComparison.OrdinalIgnoreCase)) &&
                              !pkg.Equals("xunit.v3.assert", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(pkg => pkg.Length)
                .FirstOrDefault();

            if (bestPkg is not null)
            {
                externalPins[bestPkg] = allExternalPkgRefs[bestPkg];
                continue;
            }

            // The ASP.NET Core shared framework already contains these.
            if (frameworkReferences.Contains("Microsoft.AspNetCore.App") && ns.StartsWith("Microsoft.Extensions.", StringComparison.Ordinal))
            {
                continue;
            }

            // A package that an already required package brings along needs no pin of its own.
            transitivePackages ??= requiredProjects.Values.SelectMany(ReadTransitivePackages).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (transitivePackages.Any(pkg => ns.Equals(pkg, StringComparison.OrdinalIgnoreCase) ||
                                              ns.StartsWith(pkg + ".", StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            if (FindRelatedPackage(ns, allExternalPkgRefs.Keys) is { } relatedExternal)
            {
                externalPins[relatedExternal] = allExternalPkgRefs[relatedExternal];
                continue;
            }

            unresolvedUsings.Add(ns);
            missingPackages.Add(new RunActionMissingPackage(
                ns,
                "unknown",
                null,
                "unresolved-using",
                $"missing-package: {ns} -> <unknown>"));
        }

        if (isTest)
        {
            externalPins.TryAdd("xunit.v3", "4.0.3");
        }

        var dependsOn = new List<string>();
        foreach (var proj in requiredProjects.Values.OrderBy(p => p.PackageId, StringComparer.OrdinalIgnoreCase))
        {
            dependsOn.Add(string.IsNullOrEmpty(proj.Version) ? proj.PackageId : $"{proj.PackageId}@{proj.Version}");
        }
        foreach (var kvp in externalPins.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (!requiredProjects.Values.Any(p => p.PackageId.Equals(kvp.Key, StringComparison.OrdinalIgnoreCase)))
            {
                dependsOn.Add($"{kvp.Key}@{kvp.Value}");
            }
        }

        var errors = missingPackages.Select(m => m.Diagnostic)
            .Concat(ambiguousTypes.Select(a => a.Diagnostic))
            .ToArray();

        return new
        {
            dependsOn = dependsOn.Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
            sdk,
            frameworkReferences = frameworkReferences.OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToArray(),
            typeOwnership = typeOwnership.ToArray(),
            missingPackages = missingPackages.ToArray(),
            ambiguousTypes = ambiguousTypes.ToArray(),
            unresolvedUsings = unresolvedUsings.ToArray(),
            unversionedPackages = unversionedPackages.OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToArray(),
            preflightPassed = errors.Length == 0,
            errors
        };
    }

    // Picks the declared package that shares the most leading name segments with the namespace. Microsoft and System are
    // shared by unrelated packages, so one common segment proves nothing there: it once matched Microsoft.NET.Test.Sdk,
    // which adds its own entry point and breaks every program that has a Main method.
    private static string? FindRelatedPackage(string ns, IEnumerable<string> packages)
    {
        var namespaceSegments = ns.Split('.');
        var required = namespaceSegments[0] is "Microsoft" or "System" ? 2 : 1;
        return packages
            .Where(pkg => pkg.Contains('.') && !pkg.Equals("xunit.v3.assert", StringComparison.OrdinalIgnoreCase))
            .Select(pkg => (Package: pkg, Shared: namespaceSegments.Zip(pkg.Split('.'))
                .TakeWhile(pair => pair.First.Equals(pair.Second, StringComparison.OrdinalIgnoreCase)).Count()))
            .Where(candidate => candidate.Shared >= required)
            .OrderByDescending(candidate => candidate.Shared)
            .ThenBy(candidate => candidate.Package.Length)
            .ThenBy(candidate => candidate.Package, StringComparer.OrdinalIgnoreCase)
            .Select(candidate => candidate.Package)
            .FirstOrDefault();
    }

    // Reads the packages that consumers of a restored project receive, for every modern target framework it has.
    // Without a restore there is no evidence, and the result is empty.
    private static HashSet<string> ReadTransitivePackages(RunActionProjectMeta project)
    {
        var none = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var assetsPath = Path.Combine(Path.GetDirectoryName(project.FullPath)!, "obj", "project.assets.json");
        if (!File.Exists(assetsPath)) { return none; }
        try
        {
            using var assets = JsonDocument.Parse(File.ReadAllText(assetsPath));
            var frameworks = assets.RootElement.GetProperty("project").GetProperty("frameworks");
            var restored = assets.RootElement.GetProperty("project").TryGetProperty("restore", out var restore) && restore.TryGetProperty("frameworks", out var restoreFrameworks)
                ? restoreFrameworks
                : default;
            var projectLibraries = ProjectLibraries(assets.RootElement, Path.GetDirectoryName(project.FullPath)!);
            HashSet<string>? common = null;
            foreach (var target in assets.RootElement.GetProperty("targets").EnumerateObject())
            {
                // A modern framework, also with a platform such as net10.0-windows; a runtime-specific target (net10.0/win-x64) repeats one.
                if (!Regex.IsMatch(target.Name, @"^(?:net\d+\.\d+(?:-[A-Za-z][A-Za-z0-9.]*)?|\.NETCoreApp,Version=v\d+\.\d+)$")) { continue; }
                var framework = target.Name.Replace(".NETCoreApp,Version=v", "net", StringComparison.Ordinal);
                var libraries = target.Value.EnumerateObject().ToDictionary(l => l.Name.Split('/')[0], l => l.Value, StringComparer.OrdinalIgnoreCase);
                // Only the project references that reach consumers: NuGet lists a PrivateAssets reference among the
                // project libraries like any other, and records its privacy only in the restore metadata.
                var pending = new Stack<string>();
                if (restored.ValueKind == JsonValueKind.Object && restored.TryGetProperty(framework, out var restoredFramework) && restoredFramework.TryGetProperty("projectReferences", out var references))
                {
                    foreach (var reference in references.EnumerateObject().Where(r => !IsPrivate(r.Value, "privateAssets")))
                    {
                        if (projectLibraries.TryGetValue(Path.GetFullPath(reference.Name), out var library)) { pending.Push(library); }
                    }
                }

                if (frameworks.TryGetProperty(framework, out var declared) && declared.TryGetProperty("dependencies", out var direct))
                {
                    foreach (var dependency in direct.EnumerateObject().Where(d => !IsPrivate(d.Value, "suppressParent")))
                    {
                        pending.Push(dependency.Name);
                    }
                }

                var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                while (pending.TryPop(out var id))
                {
                    if (!libraries.TryGetValue(id, out var library) || !found.Add(id)) { continue; }
                    if (!library.TryGetProperty("dependencies", out var next)) { continue; }
                    foreach (var dependency in next.EnumerateObject()) { pending.Push(dependency.Name); }
                }

                found.RemoveWhere(id => libraries[id].GetProperty("type").GetString() != "package");
                if (common is null) { common = found; } else { common.IntersectWith(found); }
            }

            return common ?? none;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or KeyNotFoundException or InvalidOperationException or ArgumentException)
        {
            return none;
        }
    }

    // suppressParent for a package reference, privateAssets for a project reference: All or Compile keeps it from consumers.
    private static bool IsPrivate(JsonElement dependency, string property) =>
        dependency.TryGetProperty(property, out var value) &&
        value.GetString() is { } assets && assets.Split(',').Any(a => a.Trim().Equals("All", StringComparison.OrdinalIgnoreCase) || a.Trim().Equals("Compile", StringComparison.OrdinalIgnoreCase));

    // The library name of each referenced project, by its full path; the lock file records the path relative to the project.
    private static Dictionary<string, string> ProjectLibraries(JsonElement assets, string projectDirectory)
    {
        var map = new Dictionary<string, string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        if (!assets.TryGetProperty("libraries", out var libraries)) { return map; }
        foreach (var library in libraries.EnumerateObject())
        {
            if (library.Value.TryGetProperty("type", out var type) && type.GetString() == "project"
                && library.Value.TryGetProperty("msbuildProject", out var path) && path.GetString() is { Length: > 0 } relative)
            {
                map[Path.GetFullPath(Path.Combine(projectDirectory, relative))] = library.Name.Split('/')[0];
            }
        }

        return map;
    }
}
