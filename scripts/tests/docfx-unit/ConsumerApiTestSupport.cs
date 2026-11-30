using System.Collections;
using System.Reflection;

internal sealed class RoslynTestHelper
{
    public Assembly CodeAnalysisAssembly { get; }
    public Assembly CSharpAssembly { get; }

    public Type SyntaxTreeType { get; }
    public Type CSharpSyntaxTreeType { get; }
    public Type CSharpCompilationType { get; }
    public Type CSharpCompilationOptionsType { get; }
    public Type MetadataReferenceType { get; }
    public Type OutputKindType { get; }
    public Type SemanticModelType { get; }
    public Type BaseTypeDeclarationSyntaxType { get; }
    public Type MethodDeclarationSyntaxType { get; }
    public Type InvocationExpressionSyntaxType { get; }
    public Type CompilationUnitSyntaxType { get; }
    public Type INamedTypeSymbolType { get; }
    public Type IMethodSymbolType { get; }
    public Type ITypeSymbolType { get; }
    public Type ISymbolType { get; }
    public Type SyntaxNodeType { get; }

    private readonly MethodInfo _parseText;
    private readonly MethodInfo _createFromFile;
    private readonly Array _baseReferences;

    public RoslynTestHelper(Assembly docfxAssembly)
    {
        var dir = Path.GetDirectoryName(docfxAssembly.Location)!;
        CodeAnalysisAssembly = Assembly.LoadFrom(Path.Combine(dir, "Microsoft.CodeAnalysis.dll"));
        CSharpAssembly = Assembly.LoadFrom(Path.Combine(dir, "Microsoft.CodeAnalysis.CSharp.dll"));

        SyntaxTreeType = CodeAnalysisAssembly.GetType("Microsoft.CodeAnalysis.SyntaxTree", throwOnError: true)!;
        CSharpSyntaxTreeType = CSharpAssembly.GetType("Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree", throwOnError: true)!;
        CSharpCompilationType = CSharpAssembly.GetType("Microsoft.CodeAnalysis.CSharp.CSharpCompilation", throwOnError: true)!;
        CSharpCompilationOptionsType = CSharpAssembly.GetType("Microsoft.CodeAnalysis.CSharp.CSharpCompilationOptions", throwOnError: true)!;
        MetadataReferenceType = CodeAnalysisAssembly.GetType("Microsoft.CodeAnalysis.MetadataReference", throwOnError: true)!;
        OutputKindType = CodeAnalysisAssembly.GetType("Microsoft.CodeAnalysis.OutputKind", throwOnError: true)!;
        SemanticModelType = CodeAnalysisAssembly.GetType("Microsoft.CodeAnalysis.SemanticModel", throwOnError: true)!;
        BaseTypeDeclarationSyntaxType = CSharpAssembly.GetType("Microsoft.CodeAnalysis.CSharp.Syntax.BaseTypeDeclarationSyntax", throwOnError: true)!;
        MethodDeclarationSyntaxType = CSharpAssembly.GetType("Microsoft.CodeAnalysis.CSharp.Syntax.MethodDeclarationSyntax", throwOnError: true)!;
        InvocationExpressionSyntaxType = CSharpAssembly.GetType("Microsoft.CodeAnalysis.CSharp.Syntax.InvocationExpressionSyntax", throwOnError: true)!;
        CompilationUnitSyntaxType = CSharpAssembly.GetType("Microsoft.CodeAnalysis.CSharp.Syntax.CompilationUnitSyntax", throwOnError: true)!;
        INamedTypeSymbolType = CodeAnalysisAssembly.GetType("Microsoft.CodeAnalysis.INamedTypeSymbol", throwOnError: true)!;
        IMethodSymbolType = CodeAnalysisAssembly.GetType("Microsoft.CodeAnalysis.IMethodSymbol", throwOnError: true)!;
        ITypeSymbolType = CodeAnalysisAssembly.GetType("Microsoft.CodeAnalysis.ITypeSymbol", throwOnError: true)!;
        ISymbolType = CodeAnalysisAssembly.GetType("Microsoft.CodeAnalysis.ISymbol", throwOnError: true)!;
        SyntaxNodeType = CodeAnalysisAssembly.GetType("Microsoft.CodeAnalysis.SyntaxNode", throwOnError: true)!;

        _parseText = CSharpSyntaxTreeType.GetMethods(BindingFlags.Public | BindingFlags.Static)
            .First(m => m.Name == "ParseText" &&
                        m.GetParameters().Length >= 3 &&
                        m.GetParameters()[0].ParameterType == typeof(string) &&
                        m.GetParameters()[2].ParameterType == typeof(string));

        _createFromFile = MetadataReferenceType.GetMethods(BindingFlags.Public | BindingFlags.Static)
            .First(m => m.Name == "CreateFromFile" && m.GetParameters()[0].ParameterType == typeof(string));

        _baseReferences = BuildBaseReferences();
    }

    private Array BuildBaseReferences()
    {
        var refs = new List<object>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var tpa = (string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") ?? string.Empty;
        foreach (var path in tpa.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var name = Path.GetFileName(path);
            if ((name.StartsWith("System.", StringComparison.OrdinalIgnoreCase) ||
                 name.StartsWith("Microsoft.CSharp", StringComparison.OrdinalIgnoreCase) ||
                 name is "netstandard.dll" or "mscorlib.dll") &&
                seen.Add(name) && File.Exists(path))
            {
                refs.Add(CreateMetadataReference(path));
            }
        }

        var arr = Array.CreateInstance(MetadataReferenceType, refs.Count);
        for (var i = 0; i < refs.Count; i++)
        {
            arr.SetValue(refs[i], i);
        }
        return arr;
    }

    public object CreateMetadataReference(string path)
    {
        var ps = _createFromFile.GetParameters();
        var args = new object?[ps.Length];
        args[0] = path;
        for (var i = 1; i < ps.Length; i++)
        {
            args[i] = ps[i].HasDefaultValue ? ps[i].DefaultValue : null;
        }
        return _createFromFile.Invoke(null, args)!;
    }

    public object ParseTree(string code, string path = "Test.cs")
    {
        var ps = _parseText.GetParameters();
        var args = new object?[ps.Length];
        args[0] = code;
        args[2] = path;
        for (var i = 1; i < ps.Length; i++)
        {
            if (i == 2) continue;
            args[i] = ps[i].HasDefaultValue ? ps[i].DefaultValue : null;
        }
        return _parseText.Invoke(null, args)!;
    }

    public object GetCompilationUnitRoot(object tree)
    {
        var m = CSharpAssembly.GetType("Microsoft.CodeAnalysis.CSharp.CSharpExtensions", throwOnError: true)!
            .GetMethod("GetCompilationUnitRoot", BindingFlags.Public | BindingFlags.Static)!;
        var ps = m.GetParameters();
        var args = new object?[ps.Length];
        args[0] = tree;
        for (var i = 1; i < ps.Length; i++) args[i] = ps[i].DefaultValue;
        return m.Invoke(null, args)!;
    }

    public List<object> DescendantNodesOfType(object syntaxNode, Type targetSyntaxType)
    {
        var m = SyntaxNodeType.GetMethods(BindingFlags.Public | BindingFlags.Instance)
            .First(x => x.Name == "DescendantNodes" && x.GetParameters().Length == 2);
        var seq = (IEnumerable)m.Invoke(syntaxNode, [null, false])!;
        var list = new List<object>();
        foreach (var item in seq)
        {
            if (item is not null && targetSyntaxType.IsInstanceOfType(item))
            {
                list.Add(item);
            }
        }
        return list;
    }

    public object CreateCompilation(string assemblyName, IEnumerable<object> trees, bool isConsole = false, IEnumerable<object>? extraReferences = null)
    {
        var treeList = trees.ToList();
        var treeArr = Array.CreateInstance(SyntaxTreeType, treeList.Count);
        for (var i = 0; i < treeList.Count; i++) treeArr.SetValue(treeList[i], i);

        var refList = new List<object>();
        foreach (var r in _baseReferences) refList.Add(r!);
        if (extraReferences is not null) refList.AddRange(extraReferences);
        var refArr = Array.CreateInstance(MetadataReferenceType, refList.Count);
        for (var i = 0; i < refList.Count; i++) refArr.SetValue(refList[i], i);

        var outputKind = Enum.Parse(OutputKindType, isConsole ? "ConsoleApplication" : "DynamicallyLinkedLibrary");
        var ctor = CSharpCompilationOptionsType.GetConstructors(BindingFlags.Public | BindingFlags.Instance)
            .First(c => c.GetParameters().Length > 0 && c.GetParameters()[0].ParameterType == OutputKindType);
        var ctorArgs = ctor.GetParameters().Select((p, idx) => idx == 0 ? outputKind : p.DefaultValue).ToArray();
        var opts = ctor.Invoke(ctorArgs);

        var create = CSharpCompilationType.GetMethod("Create", BindingFlags.Public | BindingFlags.Static)!;
        return create.Invoke(null, [assemblyName, treeArr, refArr, opts])!;
    }

    public object GetSemanticModel(object compilation, object tree)
    {
        var m = CSharpCompilationType.GetMethods(BindingFlags.Public | BindingFlags.Instance)
            .First(x => x.Name == "GetSemanticModel" && x.GetParameters().Length == 2);
        return m.Invoke(compilation, [tree, false])!;
    }

    public object? GetDeclaredSymbol(object semanticModel, object syntaxNode)
    {
        var extType = CSharpAssembly.GetType("Microsoft.CodeAnalysis.CSharp.CSharpExtensions", throwOnError: true)!;
        var m = extType.GetMethods(BindingFlags.Public | BindingFlags.Static)
            .FirstOrDefault(x => x.Name == "GetDeclaredSymbol" &&
                                 x.GetParameters().Length == 3 &&
                                 x.GetParameters()[1].ParameterType.IsInstanceOfType(syntaxNode));
        if (m is null)
        {
            var modelExt = CodeAnalysisAssembly.GetType("Microsoft.CodeAnalysis.ModelExtensions", throwOnError: true)!;
            m = modelExt.GetMethods(BindingFlags.Public | BindingFlags.Static)
                .First(x => x.Name == "GetDeclaredSymbol" && x.GetParameters().Length == 3);
        }
        return m.Invoke(null, [semanticModel, syntaxNode, CancellationToken.None]);
    }

    public string GetSymbolName(object symbol) =>
        (string)ISymbolType.GetProperty("Name")!.GetValue(symbol)!;

    public object? GetMethodReturnType(object methodSymbol) =>
        IMethodSymbolType.GetProperty("ReturnType")!.GetValue(methodSymbol);
}

internal static class ConsumerApiTestTarget
{
    public static Type SymbolsType(DocfxTestHost h) =>
        h.Assembly.GetType("DocfxConsumerApiSymbols") ?? h.Type("DocfxValidator");

    public static Type ClassifierType(DocfxTestHost h) =>
        h.Assembly.GetType("DocfxConsumerApiClassifier") ?? h.Type("DocfxValidator");

    public static Type DiscoveryHelpersType(DocfxTestHost h) =>
        h.Assembly.GetType("DocfxConsumerApiDiscovery") ?? h.Type("DocfxValidator");

    public static Type InvocationAnalyzerType(DocfxTestHost h) =>
        h.Assembly.GetType("DocfxConsumerApiInvocationAnalyzer") ?? h.Type("DocfxValidator");

    public static Type SessionType(DocfxTestHost h) =>
        h.Assembly.GetType("ConsumerApiDiscoverySession") ?? h.NestedType("DocfxValidator", "ConsumerApiDiscoverySession");

    public static Type ProjectNodeType(DocfxTestHost h) =>
        h.Assembly.GetType("ConsumerApiProjectNode") ?? h.NestedType("DocfxValidator", "ConsumerApiProjectNode");

    public static Type CandidateType(DocfxTestHost h) =>
        h.Assembly.GetType("ConsumerApiCandidate") ?? h.NestedType("DocfxValidator", "ConsumerApiCandidate");

    public static Type DiscoveryResultType(DocfxTestHost h) =>
        h.Assembly.GetType("TargetConsumerApiDiscovery") ?? h.NestedType("DocfxValidator", "TargetConsumerApiDiscovery");

    public static Type RelatedDescriptorType(DocfxTestHost h) =>
        h.Assembly.GetType("RelatedTargetDescriptor") ?? h.NestedType("DocfxValidator", "RelatedTargetDescriptor");

    public static Type ProjectInfoType(DocfxTestHost h) =>
        h.Assembly.GetType("ProjectInfo") ?? h.NestedType("DocfxValidator", "ProjectInfo");

    // Creates a session with the validator's pack resolver. Wave 5 removed the ReadProject and
    // EnumerateProjectSourceFiles callbacks (5-parameter constructor); earlier builds take all three (7 parameters).
    public static object CreateSession(DocfxTestHost h, string repoRoot, IList libraryProjects, IDictionary namespaceProjects, string? preferredFramework = null)
    {
        var packMethod = h.Type("DocfxValidator").GetMethod("AddDotNetPackResolverPaths", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)!;
        return CreateSession(h, repoRoot, libraryProjects, namespaceProjects, preferredFramework,
            (Action<string, string?, HashSet<string>>)Delegate.CreateDelegate(typeof(Action<string, string?, HashSet<string>>), packMethod));
    }

    public static object CreateSession(DocfxTestHost h, string repoRoot, IList libraryProjects, IDictionary namespaceProjects, string? preferredFramework,
        Action<string, string?, HashSet<string>> packResolver)
    {
        var sessionType = SessionType(h);
        var ctors = sessionType.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        if (ctors.FirstOrDefault(c => c.GetParameters().Length == 5) is { } ctor)
        {
            return ctor.Invoke([repoRoot, libraryProjects, namespaceProjects, preferredFramework, packResolver]);
        }

        var directCtor = ctors.FirstOrDefault(c => c.GetParameters().Length == 7);
        if (directCtor is not null)
        {
            var v = h.Type("DocfxValidator");
            var projectInfoType = ProjectInfoType(h);
            var readProjMethod = v.GetMethod("ReadProject", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)!;
            var enumSrcMethod = v.GetMethod("EnumerateProjectSourceFiles", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)!;

            var readProjDel = Delegate.CreateDelegate(typeof(Func<,>).MakeGenericType(typeof(string), projectInfoType), readProjMethod);
            var enumSrcDel = Delegate.CreateDelegate(typeof(Func<,>).MakeGenericType(projectInfoType, typeof(IEnumerable<string>)), enumSrcMethod);

            return directCtor.Invoke([repoRoot, libraryProjects, namespaceProjects, preferredFramework, readProjDel, enumSrcDel, packResolver]);
        }

        var wsType = h.NestedType("DocfxValidator", "ValidationWorkspace");
        var ws = Activator.CreateInstance(wsType, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, null, null)!;
        var sectionType = h.Type("OverwriteSection");
        var skipEntryType = h.NestedType("DocfxValidator", "ApprovedSkipEntry");
        h.Set(ws, "RepoRoot", repoRoot);
        h.Set(ws, "DocfxPath", Path.Combine(repoRoot, ".docfx", "docfx.json"));
        h.Set(ws, "DocfxWorkspace", Path.Combine(repoRoot, ".docfx"));
        h.Set(ws, "Projects", libraryProjects);
        h.Set(ws, "LibraryProjects", libraryProjects);
        h.Set(ws, "MarkdownFiles", new List<string>());
        h.Set(ws, "MarkdownTextByPath", new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));
        h.Set(ws, "OverwriteSections", Activator.CreateInstance(typeof(List<>).MakeGenericType(sectionType))!);
        h.Set(ws, "SkipAllowlistEntries", Activator.CreateInstance(typeof(List<>).MakeGenericType(skipEntryType))!);
        var wsNsMap = (IDictionary)h.GetObj(ws, "NamespaceProjects")!;
        foreach (DictionaryEntry entry in namespaceProjects)
        {
            wsNsMap[entry.Key] = entry.Value;
        }
        return h.New(sessionType, ws, preferredFramework);
    }
}
