using System.Net;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml;

namespace Codebelt.Agentic.Cli.DotnetNugetUpdate;

/// <summary>One row of the dependency audit: a declaration and what to do with it.</summary>
internal sealed record AuditRow(Declaration Declaration, string? Candidate, string? LatestOverall, int? Band, bool HeldByBand, string Bump, string Action, string Reason)
{
    public JsonObject ToJson() => new()
    {
        ["id"] = Declaration.Id,
        ["current"] = Declaration.Current,
        ["condition"] = Declaration.Condition,
        ["sourceFile"] = Declaration.SourceFile,
        ["note"] = Declaration.Note,
        ["candidate"] = Candidate,
        ["latestOverall"] = LatestOverall,
        ["band"] = Band,
        ["heldByBand"] = HeldByBand,
        ["bump"] = Bump,
        ["action"] = Action,
        ["reason"] = Reason,
    };
}

internal sealed record Audit(string RepoRoot, string Management, List<AuditRow> Rows, bool OutdatedOnly)
{
    public JsonObject ToJson()
    {
        var shown = OutdatedOnly ? Rows.Where(row => row.Action != "current") : Rows;
        return new JsonObject
        {
            ["repoRoot"] = RepoRoot,
            ["found"] = Rows.Count > 0,
            ["management"] = Management,
            ["declared"] = Rows.Count,
            ["summary"] = new JsonObject
            {
                ["declared"] = Rows.Count,
                ["current"] = Rows.Count(row => row.Action == "current"),
                ["auto"] = Rows.Count(row => row.Action == "auto"),
                ["approval"] = Rows.Count(row => row.Action == "approval"),
                ["unresolved"] = Rows.Count(row => row.Action == "unresolved"),
            },
            ["rows"] = Json.Array(shown.Select(row => row.ToJson())),
        };
    }
}

/// <summary>One requested version change, as the apply command receives it.</summary>
internal sealed record Update(string Id, string? Condition, string From, string To, string? SourceFile, string? Element);

internal static class Json
{
    public static JsonArray Array(IEnumerable<JsonNode?> items) => new([.. items]);

    public static JsonArray Strings(IEnumerable<string> items) => new([.. items.Select(item => (JsonNode?)JsonValue.Create(item))]);
}

internal static class Commands
{
    private static readonly StringComparer IgnoreCase = StringComparer.OrdinalIgnoreCase;

    // ---- graph -------------------------------------------------------------------------------------------------

    /// <summary>The condition graph of the root Directory.Packages.props.</summary>
    public static JsonObject Graph(string root, string? package)
    {
        var file = Path.Combine(root, "Directory.Packages.props");
        if (!File.Exists(file)) return new JsonObject { ["repoRoot"] = root, ["found"] = false };

        var document = MsBuildXml.Load(file);
        string? managed = null;
        foreach (var group in MsBuildXml.Select(document, "/Project/PropertyGroup"))
        {
            foreach (var node in MsBuildXml.ChildElements(group).Where(node => node.Name.Equals("ManagePackageVersionsCentrally", StringComparison.OrdinalIgnoreCase))) managed = node.InnerText;
        }

        var groups = new List<(string? Condition, List<JsonObject> Packages)>();
        foreach (var group in MsBuildXml.Select(document, "/Project/ItemGroup"))
        {
            var groupCondition = MsBuildXml.Attribute(group, "Condition");
            var items = new List<JsonObject>();
            foreach (var node in MsBuildXml.ChildElements(group))
            {
                if (!MsBuildXml.PackageElements.Contains(node.Name, IgnoreCase)) continue;
                var id = MsBuildXml.Attribute(node, "Include");
                if (string.IsNullOrWhiteSpace(id)) continue;
                if (!string.IsNullOrEmpty(package) && !id.Equals(package, StringComparison.OrdinalIgnoreCase)) continue;
                items.Add(new JsonObject
                {
                    ["id"] = id,
                    ["version"] = MsBuildXml.Version(node),
                    ["element"] = node.Name,
                    ["condition"] = MsBuildXml.Condition(node, groupCondition),
                    ["note"] = MsBuildXml.AdjacentComment(node),
                });
            }
            // With a package filter, only the groups that declare it are shown.
            if (string.IsNullOrEmpty(package) || items.Count > 0) groups.Add((groupCondition, items));
        }

        return new JsonObject
        {
            ["repoRoot"] = root,
            ["file"] = file,
            ["found"] = true,
            ["managePackageVersionsCentrally"] = managed,
            ["conditions"] = Json.Strings(groups.Select(group => group.Condition).Where(condition => !string.IsNullOrEmpty(condition)).Select(condition => condition!)
                .Distinct(IgnoreCase).Order(StringComparer.InvariantCultureIgnoreCase)),
            ["groupCount"] = groups.Count,
            ["packageCount"] = groups.Sum(group => group.Packages.Count),
            ["groups"] = Json.Array(groups.Select(group => new JsonObject
            {
                ["condition"] = group.Condition,
                ["count"] = group.Packages.Count,
                ["packages"] = Json.Array(group.Packages.Select(item => item.DeepClone())),
            })),
            ["packages"] = Json.Array(groups.SelectMany(group => group.Packages)),
        };
    }

    // ---- audit -------------------------------------------------------------------------------------------------

    public static async Task<Audit> AuditAsync(string root, string? package, bool includePrerelease, bool outdatedOnly, PackageFeeds feeds, IReadOnlyList<string> sources, CancellationToken token)
    {
        var management = Repository.CentralManagementEnabled(root) ? "central" : "project";
        var projectRows = Repository.ProjectDeclarations(root, package);
        var declarations = management == "central" ? [.. Repository.CentralDeclarations(root, package), .. projectRows] : projectRows;
        if (declarations.Count == 0) return new Audit(root, management, [], outdatedOnly);

        // Each distinct package is read once; conditional duplicates are rows, not extra reads.
        var ids = declarations.Where(declaration => NuGetVersion.IsLiteral(declaration.Current)).Select(declaration => declaration.Id)
            .Distinct(IgnoreCase).Order(StringComparer.InvariantCultureIgnoreCase).ToList();
        var lists = (await feeds.ReadAsync(ids, sources, token)).ToDictionary(list => list.Id, IgnoreCase);

        var rows = new List<AuditRow>();
        foreach (var declaration in declarations)
        {
            if (string.IsNullOrWhiteSpace(declaration.Current))
            {
                rows.Add(Unresolved(declaration, "declaration has no explicit version"));
                continue;
            }
            if (!NuGetVersion.IsLiteral(declaration.Current))
            {
                rows.Add(Unresolved(declaration, $"non-literal version expression '{declaration.Current}' requires human review; property indirection, floating versions, and ranges are never auto-updated"));
                continue;
            }
            var list = lists[declaration.Id];
            if (!list.Found)
            {
                rows.Add(Unresolved(declaration, $"not resolvable: {list.Error}"));
                continue;
            }

            var allowPrerelease = includePrerelease || NuGetVersion.Parse(declaration.Current).IsPrerelease;
            var pool = allowPrerelease ? list.Versions : [.. list.Versions.Where(version => !NuGetVersion.Parse(version).IsPrerelease)];
            var latestOverall = pool.Count > 0 ? pool[^1] : null;
            // A package pinned to the major version of a .NET band its condition names (net9 → 9.x) stays in that band.
            var pinnedMajor = NuGetVersion.Parse(declaration.Current).Major;
            int? band = NuGetVersion.TfmBands(declaration.Condition).Contains((int)Math.Min(pinnedMajor, int.MaxValue)) ? (int)pinnedMajor : null;
            var allowed = band is null ? pool : [.. pool.Where(version => NuGetVersion.Parse(version).Major == band)];
            var candidate = allowed.Count > 0 ? allowed[^1] : null;
            var heldByBand = band is not null && candidate is not null && latestOverall is not null && NuGetVersion.Compare(candidate, latestOverall) < 0;

            if (candidate is null)
            {
                rows.Add(new AuditRow(declaration, null, latestOverall, band, heldByBand, "unknown", "unresolved", "no candidate available within the allowed set"));
                continue;
            }

            var bump = NuGetVersion.Bump(declaration.Current, candidate);
            var action = bump switch
            {
                "none" => "current",
                "revision" or "patch" or "minor" or "prerelease" => "auto",
                _ => "approval",
            };
            var reason = (bump, action) switch
            {
                ("none", _) when heldByBand => $"newest within the net{band} band; {latestOverall} exists outside it",
                ("none", _) => "already newest allowed",
                (_, "approval") => "major step - requires human approval before applying",
                _ when heldByBand => $"{bump} step within the net{band} band; {latestOverall} exists outside it",
                _ => $"{bump} step",
            };
            if (!string.IsNullOrEmpty(declaration.Note) && action == "auto") reason += " - READ THE NOTE before applying";
            rows.Add(new AuditRow(declaration, candidate, latestOverall, band, heldByBand, bump, action, reason));
        }
        return new Audit(root, management, rows, outdatedOnly);

        static AuditRow Unresolved(Declaration declaration, string reason) => new(declaration, null, null, null, false, "unknown", "unresolved", reason);
    }

    // ---- resolve and compare -----------------------------------------------------------------------------------

    public static async Task<JsonObject> ResolveAsync(string id, bool includePrerelease, PackageFeeds feeds, IReadOnlyList<string> sources, CancellationToken token)
    {
        var list = (await feeds.ReadAsync([id], sources, token)).Single();
        if (!list.Found) return new JsonObject { ["id"] = id, ["found"] = false, ["error"] = list.Error, ["source"] = list.Source, ["versions"] = new JsonArray() };
        var stable = list.Versions.Where(version => !NuGetVersion.Parse(version).IsPrerelease).ToList();
        string? latestStable = stable.Count > 0 ? stable[^1] : null;
        string? latestAny = list.Versions.Count > 0 ? list.Versions[^1] : null;
        return new JsonObject
        {
            ["id"] = id,
            ["found"] = true,
            ["source"] = list.Source,
            ["count"] = list.Versions.Count,
            ["latest"] = includePrerelease ? latestAny : latestStable,
            ["latestStable"] = latestStable,
            ["latestAny"] = latestAny,
            ["versions"] = Json.Strings(list.Versions),
        };
    }

    public static JsonObject Compare(string a, string b)
    {
        var compare = NuGetVersion.Compare(a, b);
        return new JsonObject
        {
            ["a"] = a,
            ["b"] = b,
            ["compare"] = compare,
            ["relation"] = compare switch { < 0 => "lt", 0 => "eq", _ => "gt" },
            ["newer"] = compare < 0 ? b : a,
        };
    }

    // ---- sources -----------------------------------------------------------------------------------------------

    /// <summary>The package sources of the repository's NuGet.Config, or else the user's. Passwords are never read out.</summary>
    public static JsonObject Sources(string? root)
    {
        string? config = null;
        if (!string.IsNullOrWhiteSpace(root) && File.Exists(Path.Combine(root, "NuGet.Config"))) config = Path.Combine(root, "NuGet.Config");
        if (config is null)
        {
            var user = OperatingSystem.IsWindows()
                ? Path.Combine(Environment.GetEnvironmentVariable("APPDATA") ?? Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "NuGet", "NuGet.Config")
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "NuGet", "NuGet.Config");
            if (File.Exists(user)) config = user;
        }
        if (config is null)
        {
            return new JsonObject
            {
                ["configPath"] = null,
                ["sources"] = new JsonArray(new JsonObject
                {
                    ["key"] = "nuget.org",
                    ["value"] = "https://api.nuget.org/v3/index.json",
                    ["protocolVersion"] = null,
                    ["username"] = null,
                    ["hasCredentials"] = false,
                }),
            };
        }

        var document = MsBuildXml.Parse(File.ReadAllText(config));
        var credentials = new Dictionary<string, (string? Username, bool HasCredentials)>(IgnoreCase);
        foreach (var source in MsBuildXml.Select(document, "/configuration/packageSourceCredentials/*"))
        {
            string? username = null;
            var has = false;
            foreach (var add in MsBuildXml.ChildElements(source).Where(node => node.Name.Equals("add", StringComparison.OrdinalIgnoreCase)))
            {
                var key = MsBuildXml.Attribute(add, "key");
                if (string.Equals(key, "Username", StringComparison.OrdinalIgnoreCase)) username = MsBuildXml.Attribute(add, "value");
                if (key is not null && new[] { "Username", "Password", "ClearTextPassword", "ValidAuthenticationTypes" }.Contains(key, IgnoreCase)) has = true;
            }
            credentials[source.Name] = (username, has);
        }

        return new JsonObject
        {
            ["configPath"] = config,
            ["sources"] = Json.Array(MsBuildXml.Select(document, "/configuration/packageSources/add").Select(add =>
            {
                var key = MsBuildXml.Attribute(add, "key");
                var credential = key is not null && credentials.TryGetValue(key, out var found) ? found : ((string?)null, false);
                return (JsonNode)new JsonObject
                {
                    ["key"] = key,
                    ["value"] = MsBuildXml.Attribute(add, "value"),
                    ["protocolVersion"] = MsBuildXml.Attribute(add, "protocolVersion"),
                    ["username"] = credential.Item1,
                    ["hasCredentials"] = credential.Item2,
                };
            })),
        };
    }

    // ---- target frameworks -------------------------------------------------------------------------------------

    /// <summary>
    /// The target frameworks every project and props/targets file declares, with $(Property) references expanded from
    /// the nearest Directory.Build.props, the project, its imports and the nearest Directory.Build.targets, in MSBuild's
    /// order. Conditions are not evaluated.
    /// </summary>
    public static JsonObject TargetFrameworks(string root)
    {
        var propsFiles = Repository.Files(root, "*").Where(file => Path.GetExtension(file).ToLowerInvariant() is ".props" or ".targets").ToList();
        var projectFiles = Repository.Files(root, "*.csproj");

        // Files that something imports also count, even when the scan above skipped them.
        var known = new HashSet<string>(propsFiles, IgnoreCase);
        foreach (var file in propsFiles.Concat(projectFiles).ToList())
        {
            foreach (var import in ImportPaths(file))
            {
                if (ResolveImport(root, file, import) is { } resolved && File.Exists(resolved) && known.Add(resolved)) propsFiles.Add(resolved);
            }
        }
        propsFiles = [.. propsFiles.Order(StringComparer.InvariantCultureIgnoreCase)];

        var declaredIn = new JsonArray();
        var all = new List<string>();
        var unresolved = new HashSet<string>(IgnoreCase);

        foreach (var file in propsFiles)
        {
            var name = Path.GetFileName(file);
            string scope;
            if (name.Equals("Directory.Build.props", StringComparison.OrdinalIgnoreCase))
            {
                scope = "Directory.Build.props";
            }
            else if (Path.GetExtension(file).Equals(".props", StringComparison.OrdinalIgnoreCase))
            {
                scope = "Props";
            }
            else
            {
                scope = "Targets";
            }
            var map = PropertyMap(root, file, Path.GetDirectoryName(file)!, new Dictionary<string, string>(IgnoreCase), new HashSet<string>(IgnoreCase));
            foreach (var (property, condition, raw, _) in FrameworkProperties(file))
            {
                var resolved = Expand(raw, map);
                var frameworks = Split(resolved);
                foreach (var framework in frameworks)
                {
                    if (framework.Contains("$(")) unresolved.Add(framework);
                    else all.Add(framework);
                }
                declaredIn.Add(Declared(scope, Path.GetRelativePath(root, file), property, condition, raw, resolved, frameworks));
            }
        }

        var projects = new JsonArray();
        foreach (var project in projectFiles)
        {
            var directory = Path.GetDirectoryName(project)!;
            var map = new Dictionary<string, string>(IgnoreCase);
            if (Nearest(root, directory, "Directory.Build.props") is { } props) PropertyMap(root, props, directory, map, new HashSet<string>(IgnoreCase));
            PropertyMap(root, project, directory, map, new HashSet<string>(IgnoreCase));
            if (Nearest(root, directory, "Directory.Build.targets") is { } targets) PropertyMap(root, targets, directory, map, new HashSet<string>(IgnoreCase));

            var projectFrameworks = new List<string>();
            var projectUnresolved = new HashSet<string>(IgnoreCase);
            foreach (var (property, condition, raw, nodeHasCondition) in FrameworkProperties(project))
            {
                // An unconditional property keeps the value it had where the project declared it, before later
                // imports and Directory.Build.targets could change the properties it refers to.
                var value = string.IsNullOrEmpty(condition) && !nodeHasCondition && map.TryGetValue(property, out var declared) ? declared : raw;
                var resolved = Expand(value, map);
                var frameworks = Split(resolved);
                foreach (var framework in frameworks)
                {
                    if (framework.Contains("$("))
                    {
                        projectUnresolved.Add(framework);
                        unresolved.Add(framework);
                    }
                    else
                    {
                        projectFrameworks.Add(framework);
                        all.Add(framework);
                    }
                }
                declaredIn.Add(Declared("Project", Path.GetRelativePath(root, project), property, condition, raw, resolved, frameworks));
            }
            projects.Add(new JsonObject
            {
                ["path"] = Path.GetRelativePath(root, project),
                ["targetFrameworks"] = Json.Strings(SortUnique(projectFrameworks)),
                ["unresolvedTokens"] = Json.Strings(SortUnique(projectUnresolved)),
            });
        }

        return new JsonObject
        {
            ["repoRoot"] = root,
            ["targetFrameworks"] = Json.Strings(SortUnique(all)),
            ["unresolvedTokens"] = Json.Strings(SortUnique(unresolved)),
            ["declaredIn"] = declaredIn,
            ["projects"] = projects,
        };

        static JsonObject Declared(string scope, string path, string property, string? condition, string raw, string resolved, List<string> frameworks) => new()
        {
            ["scope"] = scope,
            ["path"] = path,
            ["property"] = property,
            ["condition"] = condition,
            ["rawValue"] = raw,
            ["resolvedValue"] = resolved,
            ["targetFrameworks"] = Json.Strings(frameworks),
        };
    }

    private static IEnumerable<string> SortUnique(IEnumerable<string> values) => values.Distinct(IgnoreCase).Order(StringComparer.InvariantCultureIgnoreCase);

    private static List<string> Split(string? value) => string.IsNullOrWhiteSpace(value) ? [] : [.. value.Split(';').Select(part => part.Trim()).Where(part => part.Length > 0)];

    private static IEnumerable<(string Property, string? Condition, string Raw, bool NodeHasCondition)> FrameworkProperties(string file)
    {
        foreach (var group in MsBuildXml.Select(MsBuildXml.Load(file), "/Project/PropertyGroup"))
        {
            var condition = MsBuildXml.Attribute(group, "Condition");
            foreach (var node in MsBuildXml.ChildElements(group))
            {
                if (node.Name.Equals("TargetFramework", StringComparison.OrdinalIgnoreCase) || node.Name.Equals("TargetFrameworks", StringComparison.OrdinalIgnoreCase))
                {
                    yield return (node.Name, condition, node.InnerText, node.Attributes?["Condition"] is not null);
                }
            }
        }
    }

    /// <summary>Collects every property a file sets, following its imports in document order. Conditions are ignored.</summary>
    private static Dictionary<string, string> PropertyMap(string root, string file, string projectDirectory, Dictionary<string, string> map, HashSet<string> active)
    {
        if (!File.Exists(file) || !active.Add(file)) return map;
        foreach (var element in MsBuildXml.Select(MsBuildXml.Load(file), "/Project/PropertyGroup | /Project/Import | /Project/ImportGroup/Import"))
        {
            if (element.Name == "Import")
            {
                var project = (MsBuildXml.Attribute(element, "Project") ?? string.Empty).Replace("$(MSBuildProjectDirectory)", projectDirectory);
                project = Expand(project, map);
                if (!string.IsNullOrEmpty(project) && ResolveImport(root, file, project) is { } path) PropertyMap(root, path, projectDirectory, map, active);
            }
            else
            {
                foreach (var node in MsBuildXml.ChildElements(element).Where(node => !string.IsNullOrWhiteSpace(node.InnerText))) map[node.Name] = Expand(node.InnerText, map);
            }
        }
        active.Remove(file);
        return map;
    }

    private static IEnumerable<string> ImportPaths(string file)
    {
        try
        {
            return [.. MsBuildXml.Select(MsBuildXml.Load(file), "/Project/Import").Select(import => MsBuildXml.Attribute(import, "Project")).OfType<string>()];
        }
        catch (Exception exception) when (exception is XmlException or IOException)
        {
            return [];
        }
    }

    /// <summary>The full path of an import inside the repository, or null when it points outside or nowhere.</summary>
    private static string? ResolveImport(string root, string fromFile, string import)
    {
        var candidate = import.Trim();
        if (candidate.Length == 0) return null;
        var directory = Path.GetDirectoryName(fromFile)! + Path.DirectorySeparatorChar;
        candidate = Regex.Replace(candidate, @"\$\(MSBuildThisFileDirectory\)", directory.Replace("$", "$$"), RegexOptions.IgnoreCase);
        candidate = Regex.Replace(candidate, @"\$\(MSBuildProjectDirectory\)", directory.Replace("$", "$$"), RegexOptions.IgnoreCase);
        try
        {
            var full = Path.GetFullPath(Path.IsPathRooted(candidate) ? candidate : Path.Combine(Path.GetDirectoryName(fromFile)!, candidate));
            // A separator-delimited prefix: "C:\repo-other" shares the text of "C:\repo" but lies outside it.
            var inside = full.Equals(root, StringComparison.OrdinalIgnoreCase) || full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
            return inside && Path.Exists(full) ? full : null;
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    /// <summary>The nearest file of this name in the directory or its parents, up to the repository root.</summary>
    private static string? Nearest(string root, string? directory, string name)
    {
        while (directory is not null && (directory.Equals(root, StringComparison.OrdinalIgnoreCase) || directory.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)))
        {
            var candidate = Path.Combine(directory, name);
            if (File.Exists(candidate)) return candidate;
            directory = Path.GetDirectoryName(directory);
        }
        return null;
    }

    /// <summary>Replaces $(Name) references with known property values, following nested references up to ten levels.</summary>
    private static string Expand(string value, Dictionary<string, string> map, int depth = 0)
    {
        if (string.IsNullOrWhiteSpace(value) || depth >= 10) return value;
        var expanded = Regex.Replace(value, @"\$\(([A-Za-z0-9_]+)\)", match => map.TryGetValue(match.Groups[1].Value, out var known) ? known : match.Value, RegexOptions.None, TimeSpan.FromSeconds(2));
        return expanded != value && expanded.Contains("$(") ? Expand(expanded, map, depth + 1) : expanded;
    }

    // ---- apply -------------------------------------------------------------------------------------------------

    public static List<Update> ParseUpdates(string json)
    {
        var node = JsonNode.Parse(json) ?? throw new ArgumentException("The updates JSON is empty.");
        var items = node is JsonArray array ? [.. array] : new List<JsonNode?> { node };
        return [.. items.Select((item, index) =>
        {
            if (item is not JsonObject update) throw new ArgumentException($"Update {index + 1} is not a JSON object.");
            string? Field(string name)
            {
                if (update.FirstOrDefault(pair => pair.Key.Equals(name, StringComparison.OrdinalIgnoreCase)).Value is not { } value)
                {
                    return null;
                }

                return value.GetValueKind() == System.Text.Json.JsonValueKind.String ? value.GetValue<string>() : value.ToJsonString();
            }
            string Required(string name) => Field(name) is { Length: > 0 } value ? value : throw new ArgumentException($"Update {index + 1} has no '{name}'.");
            // The new version is written into MSBuild XML as text, so only a literal NuGet version is accepted: a range,
            // a property reference or markup would change what the file means, not just which version it names.
            var to = Required("to");
            if (to != to.Trim() || !NuGetVersion.IsLiteral(to)) throw new ArgumentException($"Update {index + 1} has '{to}' as 'to', which is not a literal NuGet version.");
            return new Update(Required("id"), Field("condition"), Required("from"), to, Field("sourceFile"), Field("element"));
        })];
    }

    /// <summary>
    /// Changes the version of each targeted declaration with a minimal text edit that keeps comments, formatting,
    /// encoding and line endings. A declaration whose version no longer matches <c>from</c> is a conflict, and nothing
    /// is guessed.
    /// </summary>
    public static JsonObject Apply(string root, IReadOnlyList<Update> updates, bool dryRun)
    {
        // A retained Directory.Packages.props that sets ManagePackageVersionsCentrally to false is project management;
        // any other one, nested ones included, is central management for the projects beneath it.
        var centralFiles = Repository.Files(root, "Directory.Packages.props").Where(Repository.EnablesCentralManagement)
            .Select(file => Path.GetRelativePath(root, file)).ToHashSet(IgnoreCase);
        var central = centralFiles.Count > 0;
        var texts = new Dictionary<string, string>(IgnoreCase);
        var changed = new HashSet<string>(IgnoreCase);
        var results = new JsonArray();
        var projectDeclarations = Repository.ProjectDeclarations(root);

        void Result(Update update, string? sourceFile, string outcome) => results.Add(new JsonObject
        {
            ["id"] = update.Id,
            ["condition"] = update.Condition,
            ["sourceFile"] = sourceFile,
            ["outcome"] = outcome,
            ["from"] = update.From,
            ["to"] = update.To,
        });

        static bool Targets(Declaration declaration, Update update) =>
            IgnoreCase.Equals(declaration.Id, update.Id) && IgnoreCase.Equals(declaration.Condition ?? "", update.Condition ?? "")
            && (string.IsNullOrWhiteSpace(update.SourceFile) || IgnoreCase.Equals(declaration.SourceFile, update.SourceFile))
            && (string.IsNullOrWhiteSpace(update.Element) || IgnoreCase.Equals(declaration.Element, update.Element));

        // Returns false when the text edit found nothing to change.
        bool Edit(Declaration declaration, Update update)
        {
            var path = Path.Combine(root, declaration.SourceFile);
            if (!texts.TryGetValue(path, out var text)) texts[path] = text = TextFiles.Read(path);
            if (UpdateDeclaration(text, declaration.Element, update.Id, update.Condition, update.From, update.To) is not { } edited) return false;
            texts[path] = edited;
            changed.Add(path);
            declaration.Current = update.To;
            return true;
        }

        List<Declaration> centralDeclarations = central ? [.. Repository.CentralDeclarations(root).Where(declaration => centralFiles.Contains(declaration.SourceFile))] : [];
        foreach (var update in updates)
        {
            // Each request chooses its own management, so a central subtree never hides a project-level version: an update
            // that names a file, or that a central file declares, is central; any other update is a project update.
            if (central && (!string.IsNullOrWhiteSpace(update.SourceFile) || centralDeclarations.Any(declaration => Targets(declaration, update))))
            {
                var isProject = !string.IsNullOrWhiteSpace(update.SourceFile) && update.SourceFile.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase);
                var candidates = (isProject ? projectDeclarations : centralDeclarations).Where(declaration => Targets(declaration, update)).ToList();
                if (candidates.Count == 0)
                {
                    Result(update, update.SourceFile, "not-found");
                    continue;
                }
                var matching = candidates.Where(declaration => IgnoreCase.Equals(declaration.Current, update.From)).ToList();
                if (matching.Count > 1 && string.IsNullOrWhiteSpace(update.SourceFile))
                {
                    foreach (var conflict in matching) Result(update, conflict.SourceFile, "conflict");
                    continue;
                }
                if (matching.Count != 1)
                {
                    Result(update, update.SourceFile, "conflict");
                    continue;
                }
                var resolved = matching[0];
                if (dryRun) Result(update, resolved.SourceFile, "dry-run");
                else Result(update, resolved.SourceFile, Edit(resolved, update) ? "applied" : "not-found");
            }
            else
            {
                var targeted = projectDeclarations.Where(declaration => Targets(declaration, update)).ToList();
                var matches = targeted.Where(declaration => IgnoreCase.Equals(declaration.Current, update.From)).ToList();
                if (matches.Count == 0)
                {
                    if (targeted.Count == 0) Result(update, update.SourceFile, "not-found");
                    else if (string.IsNullOrWhiteSpace(update.SourceFile)) foreach (var conflict in targeted) Result(update, conflict.SourceFile, "conflict");
                    else Result(update, update.SourceFile, "conflict");
                    continue;
                }
                foreach (var match in matches)
                {
                    if (dryRun) Result(update, match.SourceFile, "dry-run");
                    else Result(update, match.SourceFile, Edit(match, update) ? "applied" : "not-found");
                }
            }
        }

        if (!dryRun)
        {
            foreach (var path in changed) TextFiles.WritePreservingLineEndings(path, texts[path]);
        }
        return new JsonObject { ["repoRoot"] = root, ["mode"] = central ? "central" : "project", ["results"] = results };
    }

    /// <summary>
    /// Finds the declaration of <paramref name="id"/> under <paramref name="condition"/> line by line and swaps its
    /// version. Returns the edited text with LF line endings, or null when no declaration with that version exists.
    /// </summary>
    internal static string? UpdateDeclaration(string text, string element, string id, string? condition, string from, string to)
    {
        const RegexOptions ci = RegexOptions.IgnoreCase;
        var lines = Regex.Split(text, "\r\n|\n|\r", RegexOptions.None, TimeSpan.FromSeconds(2));
        var open = new Regex("<" + Regex.Escape(element) + @"\b", ci, TimeSpan.FromSeconds(2));
        var close = new Regex("</" + Regex.Escape(element) + @"\s*>", ci, TimeSpan.FromSeconds(2));
        var conditionAttribute = new Regex(@"Condition\s*=\s*(['""])(.*?)\1", RegexOptions.None, TimeSpan.FromSeconds(2));
        string? groupCondition = null;

        var index = 0;
        while (index < lines.Length)
        {
            var line = lines[index];
            if (Regex.IsMatch(line, @"<ItemGroup\b", ci, TimeSpan.FromSeconds(2)))
            {
                var (tag, tagEnd) = Tag(index);
                var match = conditionAttribute.Match(tag);
                groupCondition = match.Success ? match.Groups[2].Value : null;
                if (tagEnd > index)
                {
                    index = tagEnd;
                    line = lines[index];
                }
            }
            if (Regex.IsMatch(line, @"</ItemGroup\s*>", ci, TimeSpan.FromSeconds(2))) groupCondition = null;
            if (!open.IsMatch(line))
            {
                index++;
                continue;
            }

            var blockStart = index;
            var (tagText, end) = Tag(index);
            var blockEnd = end;
            var block = lines[blockStart..(blockEnd + 1)].ToList();
            if (!Regex.IsMatch(tagText, @"/\s*>", RegexOptions.None, TimeSpan.FromSeconds(2)))
            {
                var greater = tagText.IndexOf('>');
                var afterStart = greater >= 0 && greater + 1 < tagText.Length ? tagText[(greater + 1)..] : string.Empty;
                if (!close.IsMatch(afterStart))
                {
                    var closed = false;
                    for (var next = end + 1; next < lines.Length; next++)
                    {
                        block.Add(lines[next]);
                        blockEnd = next;
                        if (close.IsMatch(lines[next]))
                        {
                            closed = true;
                            break;
                        }
                        if (Regex.IsMatch(lines[next], @"<ItemGroup\b", ci, TimeSpan.FromSeconds(2)) || open.IsMatch(lines[next])) break;
                    }
                    if (!closed)
                    {
                        index = blockEnd + 1;
                        continue;
                    }
                }
            }

            var blockText = string.Join('\n', block);
            if (!Regex.IsMatch(blockText, @"Include\s*=\s*(['""])" + Regex.Escape(id) + @"\1", RegexOptions.None, TimeSpan.FromSeconds(2)))
            {
                index = blockEnd + 1;
                continue;
            }
            var own = conditionAttribute.Match(tagText) is { Success: true } found ? Decode(found.Groups[2].Value) : null;
            var effective = !string.IsNullOrEmpty(own) ? own : Decode(groupCondition);
            if (!IgnoreCase.Equals(condition ?? "", effective ?? ""))
            {
                index = blockEnd + 1;
                continue;
            }
            if (ReplaceVersion(blockText, from, to) is not { } updated)
            {
                index = blockEnd + 1;
                continue;
            }
            return string.Join('\n', [.. lines[..blockStart], .. Regex.Split(updated, "\r\n|\n|\r", RegexOptions.None, TimeSpan.FromSeconds(2)), .. lines[(blockEnd + 1)..]]);
        }
        return null;

        // A start tag can span several lines; it ends at the first line holding '>'.
        (string Tag, int End) Tag(int start)
        {
            var end = start;
            while (end + 1 < lines.Length && !lines[end].Contains('>')) end++;
            return (string.Join('\n', lines, start, end - start + 1), end);
        }

        static string? Decode(string? value) => string.IsNullOrEmpty(value) ? value : WebUtility.HtmlDecode(value);
    }

    private static string? ReplaceVersion(string block, string from, string to)
    {
        var escaped = Regex.Escape(from);
        foreach (var name in new[] { "Version", "VersionOverride" })
        {
            var match = Regex.Match(block, "(" + name + @"\s*=\s*)(['""])" + escaped + @"\2", RegexOptions.None, TimeSpan.FromSeconds(2));
            if (match.Success) return Splice(match.Index + match.Groups[1].Length + match.Groups[2].Length);
        }
        foreach (var name in new[] { "Version", "VersionOverride" })
        {
            var match = Regex.Match(block, "(<" + name + @"\s*>\s*)" + escaped + @"(\s*</" + name + @"\s*>)", RegexOptions.None, TimeSpan.FromSeconds(2));
            if (match.Success) return Splice(match.Index + match.Groups[1].Length);
        }
        return null;

        string Splice(int start) => block[..start] + to + block[(start + from.Length)..];
    }

    // ---- update ------------------------------------------------------------------------------------------------

    /// <summary>Audits, plans every safe update without a note, and applies the plan, in one process.</summary>
    public static JsonObject Update(Audit audit, bool yolo, bool dryRun)
    {
        var auto = audit.Rows.Where(row => row.Action == "auto").ToList();
        var noteHeld = auto.Where(row => !string.IsNullOrWhiteSpace(row.Declaration.Note)).ToList();
        var ready = auto.Where(row => string.IsNullOrWhiteSpace(row.Declaration.Note)).ToList();
        var updates = ready.Select(row => new Update(row.Declaration.Id, row.Declaration.Condition, row.Declaration.Current!, row.Candidate!, row.Declaration.SourceFile, null)).ToList();

        JsonObject apply;
        if (updates.Count > 0)
        {
            apply = Apply(audit.RepoRoot, updates, dryRun);
        }
        else
        {
            apply = new JsonObject
            {
                ["skipped"] = true,
                ["reason"] = noteHeld.Count > 0 ? "no note-bearing auto candidates were applied automatically" : "no safe updates were found",
                ["results"] = new JsonArray(),
            };
        }
        var outcomes = apply["results"]!.AsArray().Select(result => (string?)result!["outcome"]).ToList();
        var applied = outcomes.Count(outcome => outcome == "applied");
        var failed = outcomes.Count(outcome => outcome is not ("applied" or "dry-run"));

        return new JsonObject
        {
            ["repoRoot"] = audit.RepoRoot,
            ["management"] = audit.Management,
            ["mode"] = yolo ? "yolo" : "apply-auto",
            ["dryRun"] = dryRun,
            ["audit"] = audit.ToJson(),
            ["updates"] = Json.Array(updates.Select(update => new JsonObject
            {
                ["id"] = update.Id,
                ["condition"] = update.Condition,
                ["sourceFile"] = update.SourceFile,
                ["from"] = update.From,
                ["to"] = update.To,
            })),
            ["appliedCount"] = applied,
            ["applyComplete"] = failed == 0 && applied == updates.Count,
            ["apply"] = apply,
            ["noteHeld"] = Json.Array(noteHeld.Select(row => row.ToJson())),
            ["heldMajors"] = Json.Array(audit.Rows.Where(row => row.Action == "approval").Select(row => row.ToJson())),
            ["unresolved"] = Json.Array(audit.Rows.Where(row => row.Action == "unresolved").Select(row => row.ToJson())),
        };
    }
}
