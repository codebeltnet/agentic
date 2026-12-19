using System.Text.RegularExpressions;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxApiNaming;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxConfigLayout;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxExampleQualityValidator;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxMarkdownParser;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxNamespaceAndXrefValidator;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxProjectInputs;

namespace Codebelt.Agentic.Cli.DotnetDocfxDigest;

internal static class DocfxSymbolOwnership
{
    // Symbol ownership: duplicate simple type names across owning projects, type forwarding that
    // cannot be attributed, and extension containers that cross project boundaries. Collisions are
    // valid API shapes; only missing exact-UID or receiver-call evidence is a blocking diagnostic.
    public static void ValidateSymbolOwnership(ApiModel api, ValidationWorkspace ws, ScopePlan scope, Report report)
    {
        var ownerByNamespace = ws.NamespaceProjects;
        string OwnersOf(string ns) => ownerByNamespace.TryGetValue(ns, out var list)
            ? string.Join(", ", list.Where(o => !o.IsTest).Select(o => o.AssemblyName).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(n => n, StringComparer.OrdinalIgnoreCase))
            : "(unknown)";

        // Duplicate simple type names whose owning projects differ.
        foreach (var group in api.RequiredExampleTargets
                     .Where(t => t.Kind == ApiTargetKind.Type && (scope.HasUidScope || scope.IncludesNamespace(t.Namespace)))
                     .GroupBy(t => SimpleNameFromUid(t.Uid), StringComparer.Ordinal))
        {
            if (scope.HasUidScope && !group.Any(t => scope.IncludesTarget(t)))
            {
                continue;
            }

            var distinctUids = group.Select(t => t.Uid).Distinct(StringComparer.Ordinal).ToList();
            if (distinctUids.Count < 2)
            {
                continue;
            }

            var owners = group
                .SelectMany(t => ownerByNamespace.TryGetValue(t.Namespace, out var l) ? l.Where(o => !o.IsTest) : Enumerable.Empty<ProjectInfo>())
                .Select(o => Path.GetFullPath(o.Path))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (owners.Count >= 2)
            {
                var unresolvedUids = distinctUids
                    .Where(uid => !scope.HasUidScope || scope.IncludesUid(uid))
                    .Where(uid => !HasExactUidExample(ws.OverwriteSections, uid))
                    .OrderBy(uid => uid, StringComparer.Ordinal)
                    .ToList();
                if (unresolvedUids.Count > 0)
                {
                    report.Errors.Add(new Diagnostic("SYMBOL_COLLISION_UNRESOLVED", null, group.First().Namespace,
                        $"Simple type name '{group.Key}' exists in multiple assemblies/namespaces ({string.Join("; ", distinctUids.Select(u => $"{u} [{OwnersOf(NamespaceFromUid(u))}]"))}), and exact-UID example mappings are still missing for {string.Join(", ", unresolvedUids.Select(uid => $"`{uid}`"))}. Add a C# example mapped to each exact type UID; a namespace-level or simple-name mapping does not establish ownership."));
                }
            }
        }

        // Type forwarding declared in source that cannot be attributed to a documented owner.
        foreach (var project in ws.LibraryProjects)
        {
            if (scope.ScopeRestricted && !scope.SelectedProjectPaths.Contains(Path.GetFullPath(project.Path)))
            {
                continue;
            }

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

                foreach (Match m in Regex.Matches(text, @"\[\s*assembly\s*:\s*TypeForwardedTo\s*\(\s*typeof\s*\(\s*(?<type>[\w.<>, ]+?)\s*\)\s*\)\s*\]", RegexOptions.None, TimeSpan.FromSeconds(5)))
                {
                    var forwardedType = m.Groups["type"].Value.Trim();
                    var simple = forwardedType.Contains('.') ? forwardedType[(forwardedType.LastIndexOf('.') + 1)..] : forwardedType;
                    simple = simple.Split('<')[0];
                    var documented = api.RequiredExampleTargets.Any(t => string.Equals(SimpleNameFromUid(t.Uid), simple, StringComparison.Ordinal));
                    if (!documented)
                    {
                        report.Warnings.Add(new Diagnostic("TYPE_FORWARDING_UNRESOLVED", Rel(ws.RepoRoot, file), null,
                            $"Type '{forwardedType}' is forwarded from '{project.AssemblyName}' but cannot be matched to a documented type target. Resolve which project and UID documents the forwarded family before authoring."));
                    }
                }
            }
        }

        // Extension containers whose simple name appears in more than one namespace/project.
        foreach (var group in api.RequiredExampleTargets
                     .Where(target => target.Kind == ApiTargetKind.ExtensionMethod &&
                                      target.DeclaringTypeUid is not null &&
                                      (scope.HasUidScope || scope.IncludesNamespace(target.Namespace)))
                     .GroupBy(target => SimpleNameFromUid(target.DeclaringTypeUid!), StringComparer.Ordinal))
        {
            if (scope.HasUidScope && !group.Any(target => scope.IncludesTarget(target)))
            {
                continue;
            }

            var namespaces = group.Select(target => target.Namespace).Distinct(StringComparer.Ordinal).ToList();
            if (namespaces.Count < 2)
            {
                continue;
            }

            var owners = namespaces
                .SelectMany(ns => ownerByNamespace.TryGetValue(ns, out var l) ? l.Where(o => !o.IsTest) : Enumerable.Empty<ProjectInfo>())
                .Select(o => Path.GetFullPath(o.Path))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (owners.Count >= 2)
            {
                var unresolvedTargets = group
                    .Where(target => !scope.HasUidScope || scope.IncludesTarget(target))
                    .Where(target => !HasExactOwnerReceiverExample(ws.OverwriteSections, target))
                    .OrderBy(target => target.Uid, StringComparer.Ordinal)
                    .ToList();
                if (unresolvedTargets.Count > 0)
                {
                    var exampleMethod = MethodBaseName(unresolvedTargets[0].DisplayName);
                    report.Errors.Add(new Diagnostic("EXTENSION_OWNER_AMBIGUOUS", null, namespaces[0],
                        $"Extension container '{group.Key}' is declared in multiple namespaces/assemblies ({string.Join(", ", namespaces.Select(ns => $"{ns} [{OwnersOf(ns)}]"))}), and receiver-style ownership evidence is still missing for {string.Join(", ", unresolvedTargets.Select(target => $"`{target.Uid}`"))}. Map each example to its exact declaring-type or method UID and invoke it through receiver syntax such as `receiver.{exampleMethod}(...)`; namespace-level mappings and static `{group.Key}.{exampleMethod}(receiver)` calls do not disambiguate the owner."));
                }
            }
        }
    }

    public static bool HasExactUidExample(IReadOnlyList<OverwriteSection> sections, string uid)
        => sections.Any(section =>
            string.Equals(section.Uid, uid, StringComparison.Ordinal) &&
            GetExampleCodeBlocks(section).Count > 0);

    public static bool HasExactOwnerReceiverExample(IReadOnlyList<OverwriteSection> sections, ApiTargetInfo target)
    {
        if (target.DeclaringTypeUid is null)
        {
            return false;
        }

        return sections
            .Where(section =>
                string.Equals(section.Uid, target.DeclaringTypeUid, StringComparison.Ordinal) ||
                string.Equals(section.Uid, target.Uid, StringComparison.Ordinal))
            .SelectMany(GetExampleCodeBlocks)
            .Any(code => HasReceiverMethodInvocation(code, target.DisplayName, target.DeclaringTypeUid));
    }

    public static List<string> GetExampleCodeBlocks(OverwriteSection section)
    {
        var scope = section.MappedToExample ? section.Body : ExtractExampleSection(section.Body);
        return ExtractCSharpCodeBlocks(scope);
    }

    public static bool HasReceiverMethodInvocation(string code, string methodDisplayName, string declaringTypeUid)
    {
        var stripped = KeepExecutableCode(code);
        var methodName = MethodBaseName(methodDisplayName);
        var declaringTypeName = SimpleNameFromUid(declaringTypeUid);
        var staticReceivers = new HashSet<string>(StringComparer.Ordinal)
        {
            declaringTypeName
        };

        foreach (Match alias in Regex.Matches(stripped,
                     @"(?m)^\s*using\s+(?<alias>[A-Za-z_]\w*)\s*=\s*(?:global::)?(?<type>[A-Za-z_]\w*(?:\.[A-Za-z_]\w*)*)\s*;",
                     RegexOptions.None, TimeSpan.FromSeconds(5)))
        {
            var aliasedType = alias.Groups["type"].Value;
            if (string.Equals(aliasedType, declaringTypeUid, StringComparison.Ordinal) ||
                string.Equals(aliasedType, declaringTypeName, StringComparison.Ordinal))
            {
                staticReceivers.Add(alias.Groups["alias"].Value);
            }
        }

        foreach (Match invocation in Regex.Matches(stripped,
                     $@"(?<receiver>[A-Za-z_]\w*|\)|\])\s*\??\.\s*{Regex.Escape(methodName)}(?:\s*<[^>\r\n]+>)?\s*\(",
                     RegexOptions.None, TimeSpan.FromSeconds(5)))
        {
            if (!staticReceivers.Contains(invocation.Groups["receiver"].Value))
            {
                return true;
            }
        }

        return false;
    }
}
