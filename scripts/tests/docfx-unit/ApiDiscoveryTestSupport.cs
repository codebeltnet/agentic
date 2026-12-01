using System.Collections;
using System.Reflection;

// Reflection adapter for Wave 7A (project discovery, reference-assembly resolution, no-build YAML/source
// discovery, and build-backed reflection discovery). Resolves members from their extracted modules or, before
// extraction, from DocfxValidator so the exact same suite runs before and after extraction.
internal static class ApiDiscoveryTarget
{
    private static readonly string[] OwnerTypeNames =
    [
        "DocfxApiModelDiscovery",
        "DocfxNoBuildApiDiscovery",
        "DocfxReferenceAssemblyResolver",
        "DocfxValidator"
    ];

    private const BindingFlags AnyStatic = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    public static MethodInfo Method(DocfxTestHost h, string name, int arity)
    {
        foreach (var ownerName in OwnerTypeNames)
        {
            var owner = h.Assembly.GetType(ownerName);
            var method = owner?.GetMethods(AnyStatic)
                .SingleOrDefault(m => m.Name == name && m.GetParameters().Length == arity);
            if (method is not null)
            {
                return method;
            }
        }

        throw new InvalidOperationException($"Static 7A method '{name}' with {arity} parameter(s) not found.");
    }

    public static object? Call(DocfxTestHost h, string name, params object?[] args)
    {
        try
        {
            return Method(h, name, args.Length).Invoke(null, args);
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            throw ex.InnerException;
        }
    }

    public static object? CallWithOut(DocfxTestHost h, string name, object?[] args)
    {
        try
        {
            return Method(h, name, args.Length).Invoke(null, args);
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            throw ex.InnerException;
        }
    }

    public static object NewWorkspace(DocfxTestHost h, string repoRoot, string docfxPath, string docfxWorkspace, IList libraryProjects)
    {
        var wsType = h.Assembly.GetType("ValidationWorkspace") ?? h.NestedType("DocfxValidator", "ValidationWorkspace");
        var ws = Activator.CreateInstance(wsType, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, null, null)!;
        var sectionType = h.Type("OverwriteSection");
        var skipType = h.Assembly.GetType("ApprovedSkipEntry") ?? h.NestedType("DocfxValidator", "ApprovedSkipEntry");
        h.Set(ws, "RepoRoot", repoRoot);
        h.Set(ws, "DocfxPath", docfxPath);
        h.Set(ws, "DocfxWorkspace", docfxWorkspace);
        h.Set(ws, "Projects", libraryProjects);
        h.Set(ws, "LibraryProjects", libraryProjects);
        h.Set(ws, "MarkdownFiles", new List<string>());
        h.Set(ws, "MarkdownTextByPath", new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));
        h.Set(ws, "OverwriteSections", Activator.CreateInstance(typeof(List<>).MakeGenericType(sectionType))!);
        h.Set(ws, "SkipAllowlistEntries", Activator.CreateInstance(typeof(List<>).MakeGenericType(skipType))!);
        return ws;
    }

    public static string EmitAssembly(RoslynTestHelper r, string path, string code, IEnumerable<string>? extraRefPaths = null, string? assemblyName = null)
    {
        var name = assemblyName ?? Path.GetFileNameWithoutExtension(path);
        var tree = r.ParseTree(code, Path.GetFileName(path) + ".cs");
        var extraRefs = extraRefPaths?.Select(r.CreateMetadataReference).ToList();
        var compilation = r.CreateCompilation(name, [tree], isConsole: false, extraReferences: extraRefs);
        var emit = compilation.GetType().GetMethods(BindingFlags.Public | BindingFlags.Instance)
            .First(m => m.Name == "Emit" &&
                        m.GetParameters().Length > 1 &&
                        m.GetParameters()[0].ParameterType == typeof(Stream) &&
                        m.GetParameters()[1].HasDefaultValue);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var stream = File.Create(path);
        var args = emit.GetParameters().Select((p, i) => i == 0 ? (object?)stream : p.DefaultValue).ToArray();
        var result = emit.Invoke(compilation, args)!;
        if (!(bool)result.GetType().GetProperty("Success")!.GetValue(result)!)
        {
            var diags = (IEnumerable)result.GetType().GetProperty("Diagnostics")!.GetValue(result)!;
            var msg = string.Join("\n", diags.Cast<object>().Select(d => d.ToString()));
            throw new InvalidOperationException($"Test assembly emit failed for {path}:\n{msg}");
        }

        return path;
    }
}
