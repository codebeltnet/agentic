using System.Text.Json;

namespace Agentic.Tooling.Docfx.Tests;

/// <summary>Stable one-line JSON descriptions of evaluated project metadata and the run-action dependency index.</summary>
internal static class RunActionDescriptions
{
    public static string Describe(EvaluatedProjectMetadata evaluated) =>
        JsonSerializer.Serialize(new
        {
            evaluated.IsPackable,
            evaluated.IsTestProject,
            evaluated.PackageId,
            evaluated.AssemblyName,
            evaluated.Version,
            evaluated.OutputType,
            evaluated.Sdk,
            evaluated.TargetFrameworks,
            ProjectReferences = evaluated.ProjectReferences.Select(Path.GetFileName),
            PackageReferences = evaluated.PackageReferences.Select(p => p.ToString()),
            evaluated.FrameworkReferences,
            CentralPackageVersions = evaluated.CentralPackageVersions.Keys.OrderBy(k => k, StringComparer.Ordinal)
        });

    public static string Describe(RunActionProjectMeta meta) =>
        JsonSerializer.Serialize(new
        {
            meta.RelPath,
            meta.AssemblyName,
            meta.PackageId,
            meta.IsPackable,
            meta.IsTest,
            meta.Version,
            meta.Sdk,
            meta.TargetFrameworks,
            PackageReferences = meta.PackageReferences.Select(p => p.ToString()),
            ProjectReferences = meta.ProjectReferences.Select(Path.GetFileName),
            meta.FrameworkReferences,
            CentralPackageVersions = meta.CentralPackageVersions.OrderBy(e => e.Key, StringComparer.Ordinal).Select(e => $"{e.Key}={e.Value}")
        });

    public static string Describe(RunActionDependencyIndex index)
    {
        static string Owners<T>(Dictionary<string, List<T>> map, Func<T, string> describe) =>
            string.Join("; ", map.OrderBy(e => e.Key, StringComparer.Ordinal).Select(e => $"{e.Key}=>[{string.Join(", ", e.Value.Select(describe))}]"));

        // Separator-independent order across platforms.
        var projects = index.ProjectsByPath.OrderBy(e => e.Key.Replace('\\', '/'), StringComparer.OrdinalIgnoreCase).Select(e => Describe(e.Value));
        return string.Join("\n", projects) +
               "\nTYPES " + Owners(index.RepoTypesBySimpleName, o => $"{o.FullName}@{o.Project.PackageId}") +
               "\nNAMESPACES " + Owners(index.RepoNamespaces, m => m.PackageId) +
               "\nEXTENSIONS " + Owners(index.RepoExtensionMethods, o => $"{o.Namespace}.{o.DeclaringType}@{o.Project.PackageId}") +
               "\nCENTRAL " + string.Join(",", index.CentralPackageVersions.OrderBy(e => e.Key, StringComparer.Ordinal).Select(e => $"{e.Key}={e.Value}"));
    }
}
