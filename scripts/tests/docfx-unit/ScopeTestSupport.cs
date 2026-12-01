using System.Collections;
using System.Reflection;
using System.Text.Json;

// Resolves Wave 6 (project and UID scoping) members either from their extracted module or, before
// extraction, from DocfxValidator. The same tests characterize the code before extraction and verify it afterwards.
internal static class ScopeTarget
{
    private static readonly string[] OwnerTypeNames =
    [
        "DocfxUidSelectors",
        "DocfxProjectPackets",
        "DocfxScopeResolver",
        "DocfxScopeReporting",
        "DocfxGenericArityFamilies",
        "DocfxSymbolOwnership",
        "DocfxValidationWorkspaces",
        "DocfxApiNaming",
        "DocfxValidator"
    ];

    public static Type Model(DocfxTestHost h, string name) =>
        h.Assembly.GetType(name) ?? h.NestedType("DocfxValidator", name);

    public static MethodInfo Method(DocfxTestHost h, string name, object?[] args)
    {
        foreach (var ownerName in OwnerTypeNames)
        {
            var owner = h.Assembly.GetType(ownerName);
            var candidates = owner?.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
                .Where(m => m.Name == name && m.GetParameters().Length == args.Length)
                .Where(m => m.GetParameters().Zip(args).All(p => p.Second is null
                    ? !p.First.ParameterType.IsValueType || Nullable.GetUnderlyingType(p.First.ParameterType) is not null
                    : p.First.ParameterType.IsInstanceOfType(p.Second)))
                .ToArray() ?? [];
            if (candidates.Length == 1)
            {
                return candidates[0];
            }

            if (candidates.Length > 1)
            {
                throw new InvalidOperationException($"Static method '{name}' with {args.Length} parameter(s) is ambiguous on {ownerName}.");
            }
        }

        throw new InvalidOperationException($"Static method '{name}' with {args.Length} compatible parameter(s) not found.");
    }

    public static object? Call(DocfxTestHost h, string name, params object?[] args)
    {
        try
        {
            return Method(h, name, args).Invoke(null, args);
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            throw ex.InnerException;
        }
    }

    public static IList List(Type elementType, IEnumerable<object> items)
    {
        var list = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(elementType))!;
        foreach (var item in items)
        {
            list.Add(item);
        }
        return list;
    }

    public static object Project(DocfxTestHost h, string path, string assemblyName, bool isTest = false, string? packageId = null) =>
        RunActionTarget.ProjectInfo(h, path, assemblyName, ["net8.0"], isTest, packageId);

    public static object Kind(DocfxTestHost h, string kind) => Enum.Parse(h.Type("ApiTargetKind"), kind);

    // Type targets carry the simple name as their display name, like the validator's API model ("Box" for "Ns.Box`1").
    public static object TypeTarget(DocfxTestHost h, string uid, string ns) =>
        h.New("ApiTargetInfo", uid, ns, Kind(h, "Type"), (string)h.InvokeStatic(h.Type("DocfxApiNaming"), "SimpleNameFromUid", uid)!, null);

    public static object ExtensionTarget(DocfxTestHost h, string uid, string ns, string displayName, string declaringTypeUid) =>
        h.New("ApiTargetInfo", uid, ns, Kind(h, "ExtensionMethod"), displayName, declaringTypeUid);

    // ApiModel with one NamespaceInfo per namespace; each target is also listed on its namespace.
    public static object ApiModel(DocfxTestHost h, IEnumerable<string> namespaces, IEnumerable<object> targets)
    {
        var targetList = List(h.Type("ApiTargetInfo"), targets);
        var nsInfos = new List<object>();
        foreach (var ns in namespaces)
        {
            var info = h.New("NamespaceInfo", ns);
            foreach (var target in targetList)
            {
                if (h.Get<string>(target!, "Namespace") == ns)
                {
                    ((IList)h.GetObj(info, "RequiredExampleTargets")!).Add(target);
                    if (h.GetObj(target!, "Kind")!.ToString() == "Type")
                    {
                        ((HashSet<string>)h.GetObj(info, "TypeUids")!).Add(h.Get<string>(target!, "Uid"));
                    }
                }
            }
            nsInfos.Add(info);
        }
        return h.New("ApiModel", List(h.Type("NamespaceInfo"), nsInfos), targetList);
    }

    // A ValidationWorkspace over real files: Markdown is read and its overwrite sections extracted like the validator does.
    public static object Workspace(DocfxTestHost h, string repoRoot, IEnumerable<object> projects, IEnumerable<string> markdownFiles,
        IDictionary<string, object[]>? namespaceProjects = null)
    {
        var ws = Activator.CreateInstance(Model(h, "ValidationWorkspace"), BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, null, null)!;
        var projectInfoType = ConsumerApiTestTarget.ProjectInfoType(h);
        var all = List(projectInfoType, projects);
        var libraries = List(projectInfoType, projects.Where(p => !h.Get<bool>(p, "IsTest")));
        var files = markdownFiles.Select(Path.GetFullPath).ToList();
        var sections = List(h.Type("OverwriteSection"), files.SelectMany(f =>
            ((IEnumerable)h.InvokeStatic(h.Type("DocfxMarkdownParser"), "ExtractOverwriteSections", [typeof(string)], [f])!).Cast<object>()));
        h.Set(ws, "RepoRoot", repoRoot);
        h.Set(ws, "DocfxPath", Path.Combine(repoRoot, ".docfx", "docfx.json"));
        h.Set(ws, "DocfxWorkspace", Path.Combine(repoRoot, ".docfx"));
        h.Set(ws, "Projects", all);
        h.Set(ws, "LibraryProjects", libraries);
        h.Set(ws, "MarkdownFiles", files);
        h.Set(ws, "MarkdownTextByPath", new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));
        h.Set(ws, "OverwriteSections", sections);
        h.Set(ws, "SkipAllowlistEntries", Activator.CreateInstance(typeof(List<>).MakeGenericType(Model(h, "ApprovedSkipEntry")))!);
        if (namespaceProjects is not null)
        {
            var map = (IDictionary)h.GetObj(ws, "NamespaceProjects")!;
            foreach (var (ns, owners) in namespaceProjects)
            {
                map[ns] = List(projectInfoType, owners);
            }
        }
        return ws;
    }

    public static object GitState(DocfxTestHost h, IEnumerable<string>? unstaged = null, IEnumerable<string>? staged = null,
        IEnumerable<string>? renamed = null, IEnumerable<string>? deleted = null, IEnumerable<string>? untracked = null, bool available = true)
    {
        var state = h.New(Model(h, "GitState"));
        h.Set(state, "Available", available);
        void Fill(string property, IEnumerable<string>? paths)
        {
            var set = (HashSet<string>)h.GetObj(state, property)!;
            foreach (var path in paths ?? [])
            {
                set.Add(Path.GetFullPath(path));
            }
        }
        Fill("Unstaged", unstaged);
        Fill("Staged", staged);
        Fill("Renamed", renamed);
        Fill("Deleted", deleted);
        Fill("Untracked", untracked);
        return state;
    }

    public static object MetadataGroup(DocfxTestHost h, string id, int index, params string[] projectPaths)
    {
        var group = h.New(Model(h, "MetadataGroupInfo"), id, index, id);
        ((List<string>)h.GetObj(group, "ProjectPaths")!).AddRange(projectPaths.Select(Path.GetFullPath));
        return group;
    }

    public static IList MetadataGroups(DocfxTestHost h, params object[] groups) => List(Model(h, "MetadataGroupInfo"), groups);

    public static object Options(DocfxTestHost h, Action<object>? configure = null)
    {
        var options = h.New("Options");
        configure?.Invoke(options);
        return options;
    }

    public static object ScopePlan(DocfxTestHost h, Action<object>? configure = null)
    {
        var plan = h.New(Model(h, "ScopePlan"));
        configure?.Invoke(plan);
        return plan;
    }

    public static object Report(DocfxTestHost h) => h.New("Report");

    public static string Codes(DocfxTestHost h, object report, string property = "Errors") =>
        string.Join(",", ((IEnumerable)h.GetObj(report, property)!).Cast<object>().Select(d => h.Get<string>(d, "Code")));

    public static List<object> Diagnostics(DocfxTestHost h, object report, string property = "Errors") =>
        ((IEnumerable)h.GetObj(report, property)!).Cast<object>().ToList();

    public static string Messages(DocfxTestHost h, object report, string property = "Errors") =>
        string.Join("\n", Diagnostics(h, report, property).Select(d => $"{h.Get<string>(d, "Code")}|{h.GetObj(d, "Path")}|{h.GetObj(d, "Namespace")}|{h.Get<string>(d, "Message")}"));

    public static string Set(object set) =>
        string.Join("|", ((IEnumerable)set).Cast<object>().Select(o => o.ToString()).OrderBy(s => s, StringComparer.Ordinal));

    public static string Json(object? value) => JsonSerializer.Serialize(value);

    public static string Write(string root, string relativePath, string content) => RunActionTarget.Write(root, relativePath, content);
}

// Runs every check of a scenario and then fails once with all mismatches, so a characterization run reports them together.
internal sealed class SoftAssert(DocfxTestHost h) : IDisposable
{
    private readonly List<string> _failures = new();

    public void Equal<T>(T expected, T actual, string context) => Check(() => h.Equal(expected, actual, context));

    public void True(bool condition, string context) => Check(() => h.True(condition, context));

    public void Contains(string expected, string actual, string context) => Check(() => h.Contains(expected, actual, context));

    private void Check(Action assertion)
    {
        try
        {
            assertion();
        }
        catch (InvalidOperationException ex)
        {
            _failures.Add(ex.Message);
        }
    }

    public void Dispose()
    {
        if (_failures.Count > 0)
        {
            throw new InvalidOperationException($"{_failures.Count} check(s) failed:\n" + string.Join("\n----\n", _failures));
        }
    }
}
