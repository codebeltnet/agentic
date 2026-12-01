using System.Collections;
using System.Reflection;

internal static class ConsumerApiClassifierTests
{
    public static void Run(DocfxTestHost h)
    {
        var r = new RoslynTestHelper(h.Assembly);
        var symType = ConsumerApiTestTarget.SymbolsType(h);
        var clsType = ConsumerApiTestTarget.ClassifierType(h);
        var projNodeType = ConsumerApiTestTarget.ProjectNodeType(h);
        var projInfoType = ConsumerApiTestTarget.ProjectInfoType(h);

        // 1. IsRegistrationOrCompositionVerb
        h.True((bool)h.InvokeStatic(clsType, "IsRegistrationOrCompositionVerb", "AddWidget")!, "Add prefix");
        h.True((bool)h.InvokeStatic(clsType, "IsRegistrationOrCompositionVerb", "PostConfigureOptions")!, "PostConfigure prefix");
        h.False((bool)h.InvokeStatic(clsType, "IsRegistrationOrCompositionVerb", "CreateLogger")!, "ignored generic composition method");
        h.False((bool)h.InvokeStatic(clsType, "IsRegistrationOrCompositionVerb", "InspectWidget")!, "non-registration verb");

        // 2. Comprehensive C# source covering every classification & delegation branch
        var source = """
            using System;
            using System.Collections.Generic;
            using System.Threading.Tasks;

            namespace Demo.Cls
            {
                public interface ITarget { }
                public class Target : ITarget { }
                public class SubTarget : Target
                {
                    public Target FluentSame() => this;
                    public ITarget FluentInterface() => this;
                }
                public class TargetDescriptor { public TargetDescriptor(Type t) { } }
                public class TargetFilterAttribute { public TargetFilterAttribute(Type t) { } }
                public class TargetRegistration
                {
                    public TargetRegistration(Type t) { }
                    public TargetRegistration(string name, Type t) { }
                }

                public class CustomBuilder
                {
                    public void Add<T>() { }
                    public void Add(Type t) { }
                    public void Add(object o) { }
                    public void Configure<T>() { }
                    public void PostConfigure<T>() { }
                    public void TryConfigure<T>() { }
                }
                public class CustomCollection { }
                public class CustomOptions { }
                public class IServiceCollection { }
                public class PlainHolder { }

                public class TargetSelfMethods
                {
                    public Target Make() => new Target();
                }

                public class TargetWithMethods : Target
                {
                }

                public static class ClassifierSamples
                {
                    // Placeholders / throw-only (expression & block bodies)
                    public static Target ThrowExpr() => throw new NotImplementedException();
                    public static Target DefaultExpr() => default;
                    public static Target DefaultBangExpr() => default!;
                    public static Target NullExpr() => null;
                    public static Target NullBangExpr() => null!;
                    public static void EmptyBlock() { }
                    public static Target ThrowBlock() { throw new InvalidOperationException(); }
                    public static Target DefaultBlock() { return default!; }
                    public static Target ReturnNonDefaultBlock() { return new Target(); }
                    public static void VoidReturnBlock() { return; }

                    // Extension on target itself (must be excluded)
                    public static Target SelfExtension(this Target t) => new Target();

                    // IsConfigurationOrBuilderMethod receiver patterns
                    public static void PlainAction(Action<Target> setup) { var _ = setup; }
                    public static void SetupWidget(Action<Target> setup) { var _ = setup; }
                    public static void BuildWidget(Action<Target> setup) { var _ = setup; }
                    public static void CreateWidget(Action<Target> setup) { var _ = setup; }
                    public static void CustomExt(this IServiceCollection s, Action<Target> setup) { var _ = (s, setup); }
                    public static void BuilderExt(this CustomBuilder b, Action<Target> setup) { var _ = (b, setup); }
                    public static void CollectionExt(this CustomCollection c, Action<Target> setup) { var _ = (c, setup); }
                    public static void OptionsExt(this CustomOptions o, Action<Target> setup) { var _ = (o, setup); }
                    public static void PlainExt(this PlainHolder p, Action<Target> setup) { var _ = (p, setup); }
                    public static void SetupNonGenericAction(Action setup) { var _ = setup; }

                    // Registration / configuration calls
                    public static void RegGeneric(CustomBuilder b) => b.Add<Target>();
                    public static void RegBareGeneric() { Add<Target>(); }
                    private static void Add<T>() { }
                    public static void ConfigGeneric(CustomBuilder b) => b.Configure<Target>();
                    public static void PostConfigGeneric(CustomBuilder b) => b.PostConfigure<Target>();
                    public static void TryConfigGeneric(CustomBuilder b) => b.TryConfigure<Target>();
                    public static void RegTypeOf(CustomBuilder b) => b.Add(typeof(Target));
                    public static void RegNew(CustomBuilder b) => b.Add(new Target());
                    public static void RegDescriptor(CustomBuilder b) => b.Add(new TargetDescriptor(typeof(Target)));
                    public static void RegFilterAttr(CustomBuilder b) => b.Add(new TargetFilterAttribute(typeof(Target)));
                    public static void RegRegistration(CustomBuilder b) => b.Add(new TargetRegistration(typeof(Target)));
                    public static void RegRegistrationNamed(CustomBuilder b) => b.Add(new TargetRegistration("primary", typeof(Target)));
                    public static string NameofOnly() => nameof(Target);
                    public static void ComplexInvoke(Func<int>[] funcs) { funcs[0](); }
                    public static void NonRegVerb(CustomBuilder b) { Inspect(typeof(Target)); }
                    private static void Inspect(Type t) { }
                    public static void MultipleDirectHits(CustomBuilder b) { b.Configure<Target>(); b.Add<Target>(); }
                    public static void NonMatchingDescriptor(CustomBuilder b) => b.Add(new TargetDescriptor(typeof(int)));

                    // Object creation (outside vs inside throw, including non-throw-only guard methods)
                    public static void ThrowNewStatement() { throw new TargetException(); }
                    public static Exception ThrowNewExpr() => throw new TargetException();
                    public static void GuardThrowStmt(bool ok) { if (!ok) { throw new TargetException(); } }
                    public static int GuardThrowExpr(bool ok) => ok ? 1 : throw new TargetException();
                    public static TargetException ConstructDirect() => new TargetException();

                    // Return types: Target, Task<Target>, ValueTask<Target>
                    public static Target ReturnOnly(Target existing) => existing;
                    public static Task<Target> ReturnTask(Target existing) => Task.FromResult(existing);
                    public static ValueTask<Target> ReturnValueTask(Target existing) => ValueTask.FromResult(existing);

                    // Delegation chains declared in reverse order so each fixed-point iteration advances 1 hop (depth 1..3 hit, depth 4 exceeds bound)
                    public static void DelegateDepth4(CustomBuilder b) => DelegateDepth3(b);
                    public static void DelegateDepth3(CustomBuilder b) => DelegateDepth2(b);
                    public static void DelegateDepth2(CustomBuilder b) => DelegateDepth1(b);
                    public static void DelegateDepth1(CustomBuilder b) => RegGeneric(b);

                    // Self-recursive method without direct hit
                    public static void SelfRecursive() => SelfRecursive();

                    // Ambiguous candidate overload delegation + intra-class helper fallback with error receiver
                    public static void OverloadedHelper(int x, CustomBuilder b) => b.Add<Target>();
                    public static void OverloadedHelper(string s, CustomBuilder b) => b.Add<Target>();
                    public static void CallsCandidateOverload(object unknownArg, CustomBuilder b) => OverloadedHelper(unknownArg, b);

                    public static void ErrorReceiverHelper(UnknownExtType x, CustomBuilder b) => b.Add<Target>();
                    public static void CallsErrorReceiverHelper(UnknownExtType x) => x.ErrorReceiverHelper();
                    public static void CallsComplexDelegate(UnknownExtType[] arr) { arr[0](); }
                }

                public class TargetException : Exception { }

                public class TargetHost : Target
                {
                    public void OwnMethod(CustomBuilder b) => b.Add<TargetHost>();
                }
            }
            """;

        var tree = r.ParseTree(source, "Classifier.cs");
        var root = r.GetCompilationUnitRoot(tree);
        var comp = r.CreateCompilation("ClassifierComp", [tree]);
        var model = r.GetSemanticModel(comp, tree);

        var targetSym = h.InvokeStatic(symType, "FindNamedTypeByCanonicalUid", comp, "Demo.Cls.Target")!;
        var targetExSym = h.InvokeStatic(symType, "FindNamedTypeByCanonicalUid", comp, "Demo.Cls.TargetException")!;
        var targetHostSym = h.InvokeStatic(symType, "FindNamedTypeByCanonicalUid", comp, "Demo.Cls.TargetHost")!;
        var iTargetSym = h.InvokeStatic(symType, "FindNamedTypeByCanonicalUid", comp, "Demo.Cls.ITarget")!;

        var methodSyntaxes = r.DescendantNodesOfType(root, r.MethodDeclarationSyntaxType)
            .GroupBy(m => h.Get<string>(h.GetObj(m, "Identifier")!, "ValueText"))
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);

        object GetMethodSyntax(string name) => methodSyntaxes[name][0];
        object GetMethodSym(string name) => r.GetDeclaredSymbol(model, GetMethodSyntax(name))!;

        // 3. IsPlaceholderOrThrowOnlyMethodBody
        h.True((bool)h.InvokeStatic(clsType, "IsPlaceholderOrThrowOnlyMethodBody", GetMethodSyntax("ThrowExpr"))!, "throw expr");
        h.True((bool)h.InvokeStatic(clsType, "IsPlaceholderOrThrowOnlyMethodBody", GetMethodSyntax("DefaultExpr"))!, "default expr");
        h.True((bool)h.InvokeStatic(clsType, "IsPlaceholderOrThrowOnlyMethodBody", GetMethodSyntax("DefaultBangExpr"))!, "default! expr");
        h.True((bool)h.InvokeStatic(clsType, "IsPlaceholderOrThrowOnlyMethodBody", GetMethodSyntax("NullExpr"))!, "null expr");
        h.True((bool)h.InvokeStatic(clsType, "IsPlaceholderOrThrowOnlyMethodBody", GetMethodSyntax("NullBangExpr"))!, "null! expr");
        h.True((bool)h.InvokeStatic(clsType, "IsPlaceholderOrThrowOnlyMethodBody", GetMethodSyntax("EmptyBlock"))!, "empty block");
        h.True((bool)h.InvokeStatic(clsType, "IsPlaceholderOrThrowOnlyMethodBody", GetMethodSyntax("ThrowBlock"))!, "throw block");
        h.True((bool)h.InvokeStatic(clsType, "IsPlaceholderOrThrowOnlyMethodBody", GetMethodSyntax("DefaultBlock"))!, "default block");
        h.False((bool)h.InvokeStatic(clsType, "IsPlaceholderOrThrowOnlyMethodBody", GetMethodSyntax("ReturnNonDefaultBlock"))!, "real return block");
        h.False((bool)h.InvokeStatic(clsType, "IsPlaceholderOrThrowOnlyMethodBody", GetMethodSyntax("VoidReturnBlock"))!, "void return block");
        h.False((bool)h.InvokeStatic(clsType, "IsPlaceholderOrThrowOnlyMethodBody", GetMethodSyntax("RegGeneric"))!, "real expr body");

        // A declaration without any body (abstract/extern/partial signature) is not a placeholder body. Discovery filters
        // bodiless methods before classification, so this pins the helper's own contract for that input.
        var bodilessRoot = r.GetCompilationUnitRoot(r.ParseTree("public abstract class Pending { public abstract object Make(); }", "Bodiless.cs"));
        var bodilessMethod = r.DescendantNodesOfType(bodilessRoot, r.MethodDeclarationSyntaxType).Single();
        h.False((bool)h.InvokeStatic(clsType, "IsPlaceholderOrThrowOnlyMethodBody", bodilessMethod)!, "bodiless declaration is not a placeholder body");

        // 4. IsConfigurationOrBuilderMethod
        h.True((bool)h.InvokeStatic(clsType, "IsConfigurationOrBuilderMethod", GetMethodSym("SetupWidget"))!, "Setup prefix");
        h.True((bool)h.InvokeStatic(clsType, "IsConfigurationOrBuilderMethod", GetMethodSym("BuildWidget"))!, "Build prefix");
        h.True((bool)h.InvokeStatic(clsType, "IsConfigurationOrBuilderMethod", GetMethodSym("CreateWidget"))!, "Create prefix");
        h.True((bool)h.InvokeStatic(clsType, "IsConfigurationOrBuilderMethod", GetMethodSym("CustomExt"))!, "host receiver ext");
        h.True((bool)h.InvokeStatic(clsType, "IsConfigurationOrBuilderMethod", GetMethodSym("BuilderExt"))!, "Builder receiver ext");
        h.True((bool)h.InvokeStatic(clsType, "IsConfigurationOrBuilderMethod", GetMethodSym("CollectionExt"))!, "Collection receiver ext");
        h.True((bool)h.InvokeStatic(clsType, "IsConfigurationOrBuilderMethod", GetMethodSym("OptionsExt"))!, "Options receiver ext");
        h.False((bool)h.InvokeStatic(clsType, "IsConfigurationOrBuilderMethod", GetMethodSym("PlainExt"))!, "plain receiver ext");
        h.False((bool)h.InvokeStatic(clsType, "IsConfigurationOrBuilderMethod", GetMethodSym("PlainAction"))!, "plain non-config method");

        // 5. CompactSyntaxSnippet (short & truncated > maxLength)
        var shortSnip = (string)h.InvokeStatic(clsType, "CompactSyntaxSnippet", GetMethodSyntax("EmptyBlock"), 96)!;
        h.False(shortSnip.EndsWith("...", StringComparison.Ordinal), "short snippet not truncated");
        var longSnip = (string)h.InvokeStatic(clsType, "CompactSyntaxSnippet", GetMethodSyntax("EmptyBlock"), 10)!;
        h.True(longSnip.EndsWith("...", StringComparison.Ordinal), "long snippet truncated");

        // 6. AnalyzeMethodDirectRelationship across every rule
        object? Analyze(string name, object sym) =>
            h.InvokeStatic(clsType, "AnalyzeMethodDirectRelationship", GetMethodSyntax(name), GetMethodSym(name), model, sym);

        h.True(Analyze("OwnMethod", targetHostSym) is null, "method declared on target itself excluded");
        h.True(Analyze("SelfExtension", targetSym) is null, "extension on target itself excluded");
        h.True(Analyze("ThrowExpr", targetSym) is null, "placeholder/throw body excluded");
        h.True(Analyze("NameofOnly", targetSym) is null, "nameof excluded");
        h.True(Analyze("ComplexInvoke", targetSym) is null, "complex non-named invocation skipped");
        h.True(Analyze("NonRegVerb", targetSym) is null, "non-registration verb skipped");

        h.Equal("registers", h.Get<string>(Analyze("RegGeneric", targetSym)!, "Kind"), "generic Add<Target>");
        h.Equal("registers", h.Get<string>(Analyze("RegBareGeneric", targetSym)!, "Kind"), "bare generic Add<Target>");
        h.Equal("configures", h.Get<string>(Analyze("ConfigGeneric", targetSym)!, "Kind"), "Configure<Target>");
        h.Equal("configures", h.Get<string>(Analyze("PostConfigGeneric", targetSym)!, "Kind"), "PostConfigure<Target>");
        h.Equal("configures", h.Get<string>(Analyze("TryConfigGeneric", targetSym)!, "Kind"), "TryConfigure<Target>");
        h.Equal("registers", h.Get<string>(Analyze("RegTypeOf", targetSym)!, "Kind"), "Add(typeof(Target))");
        h.Equal("registers", h.Get<string>(Analyze("RegNew", targetSym)!, "Kind"), "Add(new Target())");
        h.Equal("registers", h.Get<string>(Analyze("RegDescriptor", targetSym)!, "Kind"), "Add(new TargetDescriptor(typeof(Target)))");
        h.Equal("registers", h.Get<string>(Analyze("RegFilterAttr", targetSym)!, "Kind"), "Add(new TargetFilterAttribute(typeof(Target)))");
        h.Equal("registers", h.Get<string>(Analyze("RegRegistration", targetSym)!, "Kind"), "Add(new TargetRegistration(typeof(Target)))");
        h.Equal("registers", h.Get<string>(Analyze("RegRegistrationNamed", targetSym)!, "Kind"), "typeof(Target) found after a leading non-typeof descriptor argument");

        h.True(Analyze("ThrowNewStatement", targetExSym) is null, "throw statement new TargetException excluded");
        h.True(Analyze("ThrowNewExpr", targetExSym) is null, "throw expr new TargetException excluded");
        h.True(Analyze("GuardThrowStmt", targetExSym) is null, "guard throw statement new TargetException excluded");
        h.True(Analyze("GuardThrowExpr", targetExSym) is null, "guard throw expr new TargetException excluded");
        h.Equal("constructs", h.Get<string>(Analyze("ConstructDirect", targetExSym)!, "Kind"), "direct new TargetException constructs");
        h.Equal("registers", h.Get<string>(Analyze("MultipleDirectHits", targetSym)!, "Kind"), "higher-priority registers wins over configures");
        h.True(Analyze("NonMatchingDescriptor", targetSym) is null, "descriptor with unrelated typeof excluded");

        h.Equal("configures", h.Get<string>(Analyze("SetupWidget", targetSym)!, "Kind"), "Action<Target> configures");
        h.True(Analyze("PlainAction", targetSym) is null, "non-config method with Action<Target> excluded");
        h.True(Analyze("SetupNonGenericAction", targetSym) is null, "non-generic Action excluded");

        h.Equal("returns", h.Get<string>(Analyze("ReturnOnly", targetSym)!, "Kind"), "returns Target");
        h.Equal("returns", h.Get<string>(Analyze("ReturnTask", targetSym)!, "Kind"), "returns Task<Target>");
        h.Equal("returns", h.Get<string>(Analyze("ReturnValueTask", targetSym)!, "Kind"), "returns ValueTask<Target>");
        h.True(Analyze("FluentSame", targetSym) is null, "instance fluent method on subtype excluded");
        h.True(Analyze("FluentInterface", iTargetSym) is null, "instance fluent method on interface impl excluded");

        // 7. ComputeMethodHitsForSymbol (allowed project filter, pass 1, pass 2 delegation depth 1..3 vs 4,
        //    CandidateSymbols overload fallback, intra-class helper fallback, target-self/self-ext/placeholder skips)
        var projInfo = h.New(projInfoType, "src/Demo.Cls/Demo.Cls.csproj", "Demo.Cls", new List<string> { "net10.0" }, false, "Demo.Cls");
        var allowedProjPath = Path.GetFullPath("src/Demo.Cls/Demo.Cls.csproj");
        var disallowedProjPath = Path.GetFullPath("src/Other/Other.csproj");

        var allowedNode = Activator.CreateInstance(projNodeType, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, null, null)!;
        h.Set(allowedNode, "Project", projInfo);
        h.Set(allowedNode, "FullPath", allowedProjPath);
        h.Set(allowedNode, "RelPath", "src/Demo.Cls/Demo.Cls.csproj");
        h.Set(allowedNode, "PackageId", "Demo.Cls");

        var disallowedNode = Activator.CreateInstance(projNodeType, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, null, null)!;
        h.Set(disallowedNode, "Project", projInfo);
        h.Set(disallowedNode, "FullPath", disallowedProjPath);
        h.Set(disallowedNode, "RelPath", "src/Other/Other.csproj");
        h.Set(disallowedNode, "PackageId", "Other");

        var computeMethod = clsType.GetMethod("ComputeMethodHitsForSymbol", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!;
        var listType = computeMethod.GetParameters()[0].ParameterType;
        var tupleType = listType.GetGenericArguments()[0];
        var methodItems = (IList)Activator.CreateInstance(listType)!;

        var firstMethod = true;
        foreach (var mSyntax in r.DescendantNodesOfType(root, r.MethodDeclarationSyntaxType))
        {
            var mSym = r.GetDeclaredSymbol(model, mSyntax);
            if (mSym is null) continue;
            var item = Activator.CreateInstance(tupleType, mSyntax, mSym, model, allowedNode, tree)!;
            methodItems.Add(item);
            if (firstMethod)
            {
                // Add one entry in a disallowed project to cover the allowedProjects filter branch
                methodItems.Add(Activator.CreateInstance(tupleType, mSyntax, mSym, model, disallowedNode, tree)!);
                firstMethod = false;
            }
        }

        var allowedSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { allowedProjPath };
        var hits = (IDictionary)computeMethod.Invoke(null, [methodItems, targetSym, allowedSet])!;

        string IdOf(string name) => (string)h.InvokeStatic(symType, "CanonicalMethodIdentity", GetMethodSym(name))!;

        h.True(hits.Contains(IdOf("RegGeneric")), "direct hit recorded");
        h.True(hits.Contains(IdOf("DelegateDepth1")), "depth 1 delegation recorded");
        h.True(hits.Contains(IdOf("DelegateDepth2")), "depth 2 delegation recorded");
        h.True(hits.Contains(IdOf("DelegateDepth3")), "depth 3 delegation recorded");
        h.False(hits.Contains(IdOf("DelegateDepth4")), "depth 4 delegation stops at bounded depth 3");
        h.False(hits.Contains(IdOf("SelfRecursive")), "self-recursive method not falsely classified");
        h.True(hits.Contains(IdOf("CallsCandidateOverload")), "CandidateSymbols overload fallback resolves delegation");
        h.True(hits.Contains(IdOf("CallsErrorReceiverHelper")), "intra-class helper fallback resolves delegation");
        h.False(hits.Contains(IdOf("SelfExtension")), "extension on target excluded in pass 2");
        h.False(hits.Contains(IdOf("ThrowExpr")), "placeholder excluded in pass 2");

        // Also test pass 2 skipping methods declared on targetHostSym itself + early break when addedAny==false
        var hostHits = (IDictionary)computeMethod.Invoke(null, [methodItems, targetHostSym, allowedSet])!;
        h.False(hostHits.Contains(IdOf("OwnMethod")), "method declared on target excluded in pass 2");
    }
}
