using System.Text.RegularExpressions;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxApiModelDiscovery;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxApiNaming;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxConfigLayout;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxMarkdownParser;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxProjectInputs;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxValidationWorkspaces;

namespace Codebelt.Agentic.Cli.DotnetDocfxDigest;

internal static class DocfxNoBuildApiDiscovery
{
    private static readonly string[] YamlTypeKinds = ["Class", "Struct", "Interface", "Enum", "Delegate"];

    /// <summary>
    /// Builds the API model without compiling. Prefers existing DocFX ManagedReference YAML under
    /// the configured metadata destinations; falls back to a conservative source scan of the
    /// projects referenced by <c>docfx.json</c>. Never builds, restores, or deletes YAML.
    /// </summary>
    public static ApiModel BuildNoBuildApiModel(ValidationWorkspace ws, Report report, out ApiModelSource source)
    {
        var yaml = DiscoverApiFromYaml(ws, report);
        if (yaml is not null && yaml.Namespaces.Count > 0)
        {
            source = ApiModelSource.DocfxYaml;
            return yaml;
        }

        source = ApiModelSource.SourceScan;
        report.Warnings.Add(new Diagnostic("API_MODEL_SOURCE_SCANNER_LIMITED", null, null,
            "Fast source-based API discovery is conservative and may miss generic, nested, or conditionally compiled members. Run with --build-api-model for reflection-backed validation."));
        return DiscoverApiFromSource(ws, report);
    }

    public static ApiModel? DiscoverApiFromYaml(ValidationWorkspace ws, Report report)
    {
        var yamlFiles = new List<string>();
        foreach (var dest in ResolveMetadataDestinations(ws.DocfxPath, ws.DocfxWorkspace, report)
                     .Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!Directory.Exists(dest))
            {
                continue;
            }

            foreach (var file in EnumerateFiles(dest, "*.yml"))
            {
                if (string.Equals(Path.GetFileName(file), "toc.yml", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                yamlFiles.Add(file);
            }
        }

        if (yamlFiles.Count == 0)
        {
            return null;
        }

        var namespaces = new Dictionary<string, NamespaceInfo>(StringComparer.Ordinal);
        var staticClassExtensionCounts = new Dictionary<string, (string Namespace, string DisplayName, int Count)>(StringComparer.Ordinal);
        var allItems = new List<YamlApiItem>();
        foreach (var file in yamlFiles.OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
        {
            allItems.AddRange(ParseManagedReferenceItems(file));
        }

        var yamlTypeItemsByUid = allItems
            .Where(item => item.Type is not null && YamlTypeKinds.Contains(item.Type, StringComparer.OrdinalIgnoreCase))
            .GroupBy(item => item.Uid, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);

        var typeContextByUid = new Dictionary<string, (string Namespace, bool IsStatic)>(StringComparer.Ordinal);
        foreach (var item in allItems)
        {
            if (item.Type is null || !YamlTypeKinds.Contains(item.Type, StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }

            var nsName = !string.IsNullOrEmpty(item.Namespace) ? item.Namespace : NamespaceFromUid(item.Uid);
            if (string.IsNullOrEmpty(nsName))
            {
                continue;
            }

            var ns = GetOrAddNamespace(namespaces, nsName);
            if (TryGetCSharp14ExtensionBlockOwnerUid(item.Uid, yamlTypeItemsByUid, out _))
            {
                ns.HasCSharp14ExtensionBlocks = true;
                continue;
            }

            AddTypeUid(ns, item.Uid);
            var isStatic = Regex.IsMatch(item.Syntax, @"\bstatic\b");
            typeContextByUid[item.Uid] = (nsName, isStatic);

            if (isStatic && string.Equals(item.Type, "Class", StringComparison.OrdinalIgnoreCase))
            {
                staticClassExtensionCounts.TryAdd(item.Uid, (nsName, SimpleNameFromUid(item.Uid), 0));
            }
            else if (IsExampleRequiredKind(item.Type, item.Syntax))
            {
                AddTypeTarget(ns, item.Uid, nsName, SimpleNameFromUid(item.Uid));
            }
        }

        foreach (var item in allItems)
        {
            if (!string.Equals(item.Type, "Method", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!TryParseExtensionSignature(item.Syntax, out var extendedType, out var methodName, out var methodDisplayName))
            {
                continue;
            }

            var declaringUid = !string.IsNullOrEmpty(item.Parent) ? item.Parent : DeclaringTypeUidFromMethodUid(item.Uid);
            if (string.IsNullOrEmpty(declaringUid))
            {
                continue;
            }

            var hasSyntheticExtensionBlockOwner = TryGetCSharp14ExtensionBlockOwnerUid(declaringUid, yamlTypeItemsByUid, out var authoredDeclaringUid);
            if (hasSyntheticExtensionBlockOwner)
            {
                declaringUid = authoredDeclaringUid;
            }

            string nsName;
            if (typeContextByUid.TryGetValue(declaringUid, out var ctx) && !string.IsNullOrEmpty(ctx.Namespace))
            {
                nsName = ctx.Namespace;
            }
            else
            {
                nsName = !string.IsNullOrEmpty(item.Namespace) ? item.Namespace : NamespaceFromUid(declaringUid);
            }
            if (string.IsNullOrEmpty(nsName))
            {
                continue;
            }

            var ns = GetOrAddNamespace(namespaces, nsName);
            if (hasSyntheticExtensionBlockOwner)
            {
                ns.HasCSharp14ExtensionBlocks = true;
            }

            var declaringClass = SimpleNameFromUid(declaringUid);
            AddExtensionMethod(ns, methodName, methodDisplayName, extendedType, declaringClass);
            AddExtensionTarget(ns, item.Uid, nsName, methodDisplayName, declaringUid);

            if (staticClassExtensionCounts.TryGetValue(declaringUid, out var sc))
            {
                staticClassExtensionCounts[declaringUid] = (sc.Namespace, sc.DisplayName, sc.Count + 1);
            }
        }

        // Static extension containers (static classes that declare extension methods) are
        // themselves documentation targets that require a type-level example, mirroring the
        // reflection-backed model.
        foreach (var (uid, info) in staticClassExtensionCounts)
        {
            if (info.Count > 0 && namespaces.TryGetValue(info.Namespace, out var ns))
            {
                AddTypeTarget(ns, uid, info.Namespace, info.DisplayName);
            }
        }

        AddExtensionBlockWarnings(namespaces.Values, report);

        if (namespaces.Count == 0)
        {
            return null;
        }

        var requiredExampleTargets = namespaces.Values
            .SelectMany(ns => ns.RequiredExampleTargets)
            .OrderBy(t => t.Uid, StringComparer.Ordinal)
            .ToList();

        return new ApiModel(namespaces.Values.ToList(), requiredExampleTargets);
    }

    public static ApiModel DiscoverApiFromSource(ValidationWorkspace ws, Report report)
    {
        var namespaces = new Dictionary<string, NamespaceInfo>(StringComparer.Ordinal);
        var staticExtensionContainers = new Dictionary<string, (string Namespace, string DisplayName, int Count)>(StringComparer.Ordinal);

        foreach (var project in ws.LibraryProjects)
        {
            foreach (var file in EnumerateProjectSourceFiles(project))
            {
                string text;
                try
                {
                    text = File.ReadAllText(file);
                }
                catch
                {
                    continue;
                }

                ScanSourceFile(text, namespaces, staticExtensionContainers, ws, project, report);
            }
        }

        foreach (var (key, info) in staticExtensionContainers)
        {
            if (info.Count > 0 && namespaces.TryGetValue(info.Namespace, out var ns))
            {
                AddTypeTarget(ns, key, info.Namespace, info.DisplayName);
            }
        }

        AddExtensionBlockWarnings(namespaces.Values, report);

        var requiredExampleTargets = namespaces.Values
            .SelectMany(ns => ns.RequiredExampleTargets)
            .OrderBy(t => t.Uid, StringComparer.Ordinal)
            .ToList();

        return new ApiModel(namespaces.Values.ToList(), requiredExampleTargets);
    }

    private static void ScanSourceFile(
        string text,
        Dictionary<string, NamespaceInfo> namespaces,
        Dictionary<string, (string Namespace, string DisplayName, int Count)> staticExtensionContainers,
        ValidationWorkspace ws,
        ProjectInfo project,
        Report report)
    {
        var lines = text.Replace("\r\n", "\n").Replace("\r", "\n").Split('\n');
        var cleaned = StripCommentsAndStrings(lines);

        string? currentNamespace = null;
        var namespaceBodyDepth = 0;
        var pendingNamespaceBrace = false;
        var depth = 0;
        string? currentTopLevelStaticClass = null;
        var currentTopLevelStaticClassDepth = -1;
        var currentStaticClassEntered = false;

        for (var i = 0; i < lines.Length; i++)
        {
            var clean = cleaned[i];

            var nsMatch = Regex.Match(clean, @"^\s*namespace\s+(?<ns>[\w.]+)\s*(?<brace>\{)?\s*(?<semi>;)?\s*$", RegexOptions.None, TimeSpan.FromSeconds(5));
            if (nsMatch.Success)
            {
                currentNamespace = nsMatch.Groups["ns"].Value;
                RegisterNamespaceProject(ws, currentNamespace, project);
                GetOrAddNamespace(namespaces, currentNamespace);
                if (nsMatch.Groups["brace"].Success)
                {
                    // Block namespace whose opening brace is on the declaration line.
                    namespaceBodyDepth = depth + 1;
                    pendingNamespaceBrace = false;
                }
                else if (nsMatch.Groups["semi"].Success)
                {
                    // File-scoped namespace: the body shares the current brace depth.
                    namespaceBodyDepth = depth;
                    pendingNamespaceBrace = false;
                }
                else
                {
                    // Block namespace whose opening brace appears on a later line (Allman style). Defer the
                    // body-depth decision until that brace is seen so top-level types are not silently
                    // under-reported when the brace pushes real depth past a prematurely fixed namespaceBodyDepth.
                    pendingNamespaceBrace = true;
                }

                depth += CountChar(clean, '{') - CountChar(clean, '}');
                continue;
            }

            if (pendingNamespaceBrace)
            {
                // Only trivia (comments, blank lines) is legal between a block namespace
                // declaration and its opening brace, so the first '{' opens the body.
                if (clean.Contains('{'))
                {
                    namespaceBodyDepth = depth + 1;
                    pendingNamespaceBrace = false;
                }

                depth += CountChar(clean, '{') - CountChar(clean, '}');
                continue;
            }

            if (currentNamespace is not null)
            {
                var isTopLevel = depth == namespaceBodyDepth;

                if (isTopLevel && Regex.IsMatch(clean, @"\bextension\s*\(", RegexOptions.None, TimeSpan.FromSeconds(5)))
                {
                    GetOrAddNamespace(namespaces, currentNamespace).HasCSharp14ExtensionBlocks = true;
                }

                var typeMatch = Regex.Match(clean,
                    @"(?<mods>(?:public|abstract|sealed|static|partial|readonly|unsafe|ref|\s)*)\b(?<kind>class|struct|interface|enum|record)\b(?:\s+(?<recstruct>struct|class))?\s+(?<name>\w+)(?<generic><[^>]*>)?",
                    RegexOptions.None, TimeSpan.FromSeconds(5));
                if (isTopLevel && typeMatch.Success && Regex.IsMatch(typeMatch.Groups["mods"].Value, @"\bpublic\b"))
                {
                    var ns = GetOrAddNamespace(namespaces, currentNamespace);
                    var name = typeMatch.Groups["name"].Value;
                    var arity = CountGenericArity(typeMatch.Groups["generic"].Value);
                    var uid = currentNamespace + "." + name + (arity > 0 ? "`" + arity : string.Empty);
                    var mods = typeMatch.Groups["mods"].Value;
                    var kind = typeMatch.Groups["kind"].Value;
                    var isStatic = Regex.IsMatch(mods, @"\bstatic\b");

                    AddTypeUid(ns, uid);
                    if (isStatic && string.Equals(kind, "class", StringComparison.Ordinal))
                    {
                        // Public static classes are valid non-abstraction documentation targets
                        // even when they are not extension containers.
                        AddTypeTarget(ns, uid, currentNamespace, name);
                        currentTopLevelStaticClass = uid;
                        currentTopLevelStaticClassDepth = depth;
                        currentStaticClassEntered = false;
                        staticExtensionContainers.TryAdd(uid, (currentNamespace, name, 0));
                    }
                    else if (IsExampleRequiredSourceKind(kind, mods))
                    {
                        AddTypeTarget(ns, uid, currentNamespace, name);
                    }
                }

                // Public delegate types are required example targets: a delegate is a public
                // non-abstraction type, and the source scanner must surface it the same way it
                // surfaces classes, structs, interfaces, enums, and records. Supports simple or
                // generic return types and optional generic argument lists (including variance modifiers).
                var delegateMatch = Regex.Match(clean,
                    @"\bpublic\s+delegate\s+(?<return>.+?)\s+(?<name>\w+)\s*(?<generic><[^>]+>)?\s*\(",
                    RegexOptions.None, TimeSpan.FromSeconds(5));
                if (isTopLevel && delegateMatch.Success)
                {
                    var delegateNs = GetOrAddNamespace(namespaces, currentNamespace);
                    var delegateName = delegateMatch.Groups["name"].Value;
                    var delegateArity = CountGenericArity(delegateMatch.Groups["generic"].Value);
                    var delegateUid = currentNamespace + "." + delegateName + (delegateArity > 0 ? "`" + delegateArity : string.Empty);
                    AddTypeTarget(delegateNs, delegateUid, currentNamespace, delegateName);
                }

                // Classic extension methods inside the current top-level static class.
                if (currentTopLevelStaticClass is not null &&
                    TryParseExtensionSignature(clean, out var extendedType, out var methodName, out var methodDisplayName))
                {
                    var ns = GetOrAddNamespace(namespaces, currentNamespace);
                    AddExtensionMethod(ns, methodName, methodDisplayName, extendedType, SimpleNameFromUid(currentTopLevelStaticClass));
                    AddExtensionTarget(ns, currentTopLevelStaticClass + "." + methodName, currentNamespace, methodDisplayName, currentTopLevelStaticClass);
                    if (staticExtensionContainers.TryGetValue(currentTopLevelStaticClass, out var sc))
                    {
                        staticExtensionContainers[currentTopLevelStaticClass] = (sc.Namespace, sc.DisplayName, sc.Count + 1);
                    }
                }
            }

            depth += CountChar(clean, '{') - CountChar(clean, '}');
            if (currentTopLevelStaticClass is not null)
            {
                if (depth > currentTopLevelStaticClassDepth)
                {
                    currentStaticClassEntered = true;
                }
                else if (currentStaticClassEntered && depth <= currentTopLevelStaticClassDepth)
                {
                    currentTopLevelStaticClass = null;
                    currentTopLevelStaticClassDepth = -1;
                    currentStaticClassEntered = false;
                }
            }
        }

        if (pendingNamespaceBrace && currentNamespace is not null)
        {
            // A block namespace declaration was never paired with an opening brace. Surface this
            // rather than silently under-reporting the file's public types.
            report.Warnings.Add(new Diagnostic("API_MODEL_SOURCE_SCANNER_INCOMPLETE", null, currentNamespace,
                $"Source scanner could not pair the block namespace declaration '{currentNamespace}' with an opening brace, so its public types may be under-reported. Confirm the documentation scope with a build-backed audit before authoring."));
        }
    }
}
