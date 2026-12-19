using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxConfigLayout;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxConsumerApiDiscovery;

namespace Codebelt.Agentic.Cli.DotnetDocfxDigest;

internal static class DocfxProjectInputs
{
    private static readonly char[] PathSeparators = [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar];
    public static ProjectInfo ReadProject(string projectPath)
    {
        string? assemblyName = null;
        string? packageId = null;
        var tfms = new List<string>();
        bool isTest = false;

        try
        {
            var doc = XDocument.Load(projectPath);
            foreach (var el in doc.Descendants())
            {
                switch (el.Name.LocalName)
                {
                    case "AssemblyName":
                        assemblyName = el.Value.Trim();
                        break;
                    case "PackageId":
                        if (!string.IsNullOrWhiteSpace(el.Value))
                        {
                            packageId = el.Value.Trim();
                        }

                        break;
                    case "TargetFramework":
                        if (!string.IsNullOrWhiteSpace(el.Value))
                        {
                            tfms.Add(el.Value.Trim());
                        }

                        break;
                    case "TargetFrameworks":
                        tfms.AddRange(el.Value.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
                        break;
                    case "IsTestProject":
                        if (!IsInsideConditionalElement(el) && bool.TryParse(el.Value.Trim(), out var b) && b)
                        {
                            isTest = true;
                        }

                        break;
                    case "PackageReference":
                        var include = el.Attribute("Include")?.Value ?? string.Empty;
                        if (include.Contains("Microsoft.NET.Test.Sdk", StringComparison.OrdinalIgnoreCase) ||
                            include.Equals("xunit", StringComparison.OrdinalIgnoreCase) ||
                            include.Equals("xunit.v3", StringComparison.OrdinalIgnoreCase) ||
                            include.StartsWith("xunit.runner.", StringComparison.OrdinalIgnoreCase) ||
                            include.StartsWith("xunit.v3.runner.", StringComparison.OrdinalIgnoreCase) ||
                            include.StartsWith("NUnit", StringComparison.OrdinalIgnoreCase) ||
                            include.Contains("MSTest", StringComparison.OrdinalIgnoreCase))
                        {
                            isTest = true;
                        }

                        break;
                }
            }
        }
        catch
        {
            // Ignore malformed project files; they simply contribute no metadata.
        }

        assemblyName ??= Path.GetFileNameWithoutExtension(projectPath);

        // Path-based heuristic: anything under a test/tests folder or named *Test(s).
        var segments = projectPath.Split(PathSeparators, StringSplitOptions.None);
        if (segments.Any(s => string.Equals(s, "test", StringComparison.OrdinalIgnoreCase) ||
                              string.Equals(s, "tests", StringComparison.OrdinalIgnoreCase)))
        {
            isTest = true;
        }

        var fileName = Path.GetFileNameWithoutExtension(projectPath);
        if (fileName.EndsWith("Test", StringComparison.OrdinalIgnoreCase) ||
            fileName.EndsWith("Tests", StringComparison.OrdinalIgnoreCase))
        {
            isTest = true;
        }

        return new ProjectInfo(projectPath, assemblyName, tfms, isTest, packageId);
    }

    public static IEnumerable<string> EnumerateProjectSourceFiles(ProjectInfo project)
    {
        var projectDir = Path.GetDirectoryName(project.Path);
        if (string.IsNullOrEmpty(projectDir) || !Directory.Exists(projectDir))
        {
            yield break;
        }

        foreach (var file in EnumerateFiles(projectDir, "*.cs"))
        {
            var name = Path.GetFileName(file);
            if (name.EndsWith(".g.cs", StringComparison.OrdinalIgnoreCase) ||
                name.EndsWith(".Designer.cs", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("AssemblyInfo.cs", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("GlobalUsings.cs", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            yield return file;
        }
    }

    public static IEnumerable<string> RunActionProjectInputs(string root, string project)
    {
        // These are inspection inputs. Imports and conditions still require MSBuild evaluation
        // for the chosen TFM before a package/framework pin can be authored.
        for (var directory = Path.GetDirectoryName(project); directory is not null && (PathsEqual(directory, root) || IsPathUnderDirectory(directory, root));
            directory = Path.GetDirectoryName(directory))
        {
            foreach (var name in new[] { "Directory.Packages.props", "Directory.Build.props", "Directory.Build.targets" })
            {
                var path = Path.Combine(directory, name);
                if (File.Exists(path)) { yield return Rel(root, path); }
            }
        }
    }

    public static List<string> CollectEvaluatedFrameworks(
        List<ProjectInfo> libraryProjects, string repoRoot, string configuration)
    {
        var all = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var proj in libraryProjects)
        {
            foreach (var tfm in ResolveProjectTargetFrameworks(proj, repoRoot, configuration))
            {
                all.Add(tfm);
            }
        }

        return all.OrderBy(tfm => tfm, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public static List<string> ResolveProjectTargetFrameworks(ProjectInfo project, string repoRoot, string configuration)
    {
        var tfms = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void AddTfm(string? value)
        {
            var trimmed = value?.Trim();
            if (!string.IsNullOrWhiteSpace(trimmed) && !trimmed.Contains('$', StringComparison.Ordinal) && seen.Add(trimmed))
            {
                tfms.Add(trimmed);
            }
        }

        var projectDir = Path.GetDirectoryName(project.Path)!;

        // 1. Authoritative MSBuild/NuGet evaluated target frameworks from obj/project.assets.json.
        var assetsPath = Path.Combine(projectDir, "obj", "project.assets.json");
        if (File.Exists(assetsPath))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(assetsPath), new JsonDocumentOptions
                {
                    AllowTrailingCommas = true,
                    CommentHandling = JsonCommentHandling.Skip
                });

                if (doc.RootElement.TryGetProperty("project", out var projectEl) &&
                    projectEl.ValueKind == JsonValueKind.Object &&
                    projectEl.TryGetProperty("frameworks", out var frameworksEl) &&
                    frameworksEl.ValueKind == JsonValueKind.Object)
                {
                    foreach (var fw in frameworksEl.EnumerateObject())
                    {
                        AddTfm(fw.Name);
                    }
                }

                if (tfms.Count == 0 &&
                    doc.RootElement.TryGetProperty("targets", out var targetsEl) &&
                    targetsEl.ValueKind == JsonValueKind.Object)
                {
                    foreach (var target in targetsEl.EnumerateObject())
                    {
                        var slash = target.Name.IndexOf('/');
                        var targetName = slash > 0 ? target.Name[..slash] : target.Name;
                        AddTfm(NormalizeNuGetFrameworkNameToTfm(targetName));
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or JsonException)
            {
                // Fall back to declared project metadata and build folders below.
            }
        }

        // Evaluated framework data in project.assets.json is authoritative; never re-add stale
        // bin/obj folders from removed target frameworks when evaluated data is present.
        if (tfms.Count > 0)
        {
            return tfms;
        }

        // 2. Declared TargetFramework/TargetFrameworks in the .csproj itself.
        foreach (var declared in project.TargetFrameworks)
        {
            AddTfm(declared);
        }

        // 3. Inherited TargetFramework/TargetFrameworks from Directory.Build.props when nothing else was found.
        if (tfms.Count == 0)
        {
            for (var dir = projectDir; dir is not null && (PathsEqual(dir, repoRoot) || IsPathUnderDirectory(dir, repoRoot));
                dir = Path.GetDirectoryName(dir))
            {
                var propsPath = Path.Combine(dir, "Directory.Build.props");
                if (!File.Exists(propsPath))
                {
                    continue;
                }

                try
                {
                    var doc = XDocument.Load(propsPath);
                    static bool IsNonLibraryCondition(XElement el)
                    {
                        for (var cur = el; cur is not null; cur = cur.Parent)
                        {
                            var cond = cur.Attribute("Condition")?.Value;
                            if (!string.IsNullOrWhiteSpace(cond) &&
                                (cond.Contains("IsTestProject", StringComparison.OrdinalIgnoreCase) ||
                                 cond.Contains("IsBenchmarkProject", StringComparison.OrdinalIgnoreCase) ||
                                 cond.Contains("IsToolingProject", StringComparison.OrdinalIgnoreCase)))
                            {
                                return true;
                            }
                        }
                        return false;
                    }

                    foreach (var el in doc.Descendants())
                    {
                        if (!project.IsTest && IsNonLibraryCondition(el))
                        {
                            continue;
                        }

                        if (el.Name.LocalName == "TargetFramework")
                        {
                            AddTfm(el.Value);
                        }
                        else if (el.Name.LocalName == "TargetFrameworks")
                        {
                            foreach (var part in el.Value.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                            {
                                AddTfm(part);
                            }
                        }
                    }
                }
                catch
                {
                    // Ignore unreadable Directory.Build.props.
                }

                if (tfms.Count > 0)
                {
                    break;
                }
            }
        }

        // 4. Built output directories under bin/<config>/<tfm> and obj/<config>/<tfm> only when
        //    neither evaluated nor declared framework data is available.
        if (tfms.Count == 0)
        {
            var dllName = project.AssemblyName + ".dll";
            foreach (var root in new[] { Path.Combine(projectDir, "bin", configuration), Path.Combine(projectDir, "obj", configuration) })
            {
                if (!Directory.Exists(root))
                {
                    continue;
                }

                try
                {
                    foreach (var subDir in Directory.GetDirectories(root))
                    {
                        var candidateTfm = Path.GetFileName(subDir);
                        if (!LooksLikeTargetFrameworkMoniker(candidateTfm))
                        {
                            continue;
                        }

                        if (File.Exists(Path.Combine(subDir, dllName)) ||
                            File.Exists(Path.Combine(subDir, "ref", dllName)))
                        {
                            AddTfm(candidateTfm);
                        }
                    }
                }
                catch
                {
                    // Best effort.
                }
            }
        }

        return tfms;
    }

    public static bool LooksLikeTargetFrameworkMoniker(string? segment)
    {
        if (string.IsNullOrWhiteSpace(segment))
        {
            return false;
        }

        return Regex.IsMatch(segment, @"^(?:net\d+(?:\.\d+)?(?:-[a-z0-9.]+)?|netstandard\d+\.\d+|netcoreapp\d+\.\d+|net\d{2,3})$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(5));
    }

    public static string? NormalizeNuGetFrameworkNameToTfm(string targetName)
    {
        if (string.IsNullOrWhiteSpace(targetName))
        {
            return null;
        }

        if (LooksLikeTargetFrameworkMoniker(targetName))
        {
            return targetName.Trim();
        }

        var nsMatch = Regex.Match(targetName, @"^\.NETStandard,Version=v(\d+\.\d+)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(5));
        if (nsMatch.Success)
        {
            return "netstandard" + nsMatch.Groups[1].Value;
        }

        var coreMatch = Regex.Match(targetName, @"^\.NETCoreApp,Version=v(\d+\.\d+)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(5));
        if (coreMatch.Success)
        {
            var ver = coreMatch.Groups[1].Value;
            return Version.TryParse(ver, out var parsed) && parsed.Major >= 5 ? "net" + ver : "netcoreapp" + ver;
        }

        var fxMatch = Regex.Match(targetName, @"^\.NETFramework,Version=v(\d+)\.(\d+)(?:\.(\d+))?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(5));
        if (fxMatch.Success)
        {
            return "net" + fxMatch.Groups[1].Value + fxMatch.Groups[2].Value + fxMatch.Groups[3].Value;
        }

        return null;
    }
}
