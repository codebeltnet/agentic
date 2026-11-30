using System.Collections;
using System.Reflection;

internal static class ConsumerApiModelsTests
{
    public static void Run(DocfxTestHost h)
    {
        var r = new RoslynTestHelper(h.Assembly);
        var symType = ConsumerApiTestTarget.SymbolsType(h);
        var candType = ConsumerApiTestTarget.CandidateType(h);
        var discType = ConsumerApiTestTarget.DiscoveryResultType(h);
        var projNodeType = ConsumerApiTestTarget.ProjectNodeType(h);
        var projInfoType = ConsumerApiTestTarget.ProjectInfoType(h);

        // 1. ContainsIdentifier: word boundaries, prefix/suffix collisions, underscore boundaries, multi-occurrence
        h.True((bool)h.InvokeStatic(symType, "ContainsIdentifier", "var x = new Foo();", "Foo")!, "exact identifier match");
        h.True((bool)h.InvokeStatic(symType, "ContainsIdentifier", "Foo", "Foo")!, "entire string match");
        h.False((bool)h.InvokeStatic(symType, "ContainsIdentifier", "var x = new MyFoo();", "Foo")!, "prefix prevents match");
        h.False((bool)h.InvokeStatic(symType, "ContainsIdentifier", "var x = new FooBar();", "Foo")!, "suffix prevents match");
        h.False((bool)h.InvokeStatic(symType, "ContainsIdentifier", "var x = _Foo_;", "Foo")!, "underscore prevents match");
        h.True((bool)h.InvokeStatic(symType, "ContainsIdentifier", "FooBar; Foo;", "Foo")!, "later occurrence matches after rejected first");
        h.False((bool)h.InvokeStatic(symType, "ContainsIdentifier", "nothing here", "Foo")!, "absent identifier");

        // 2. ExtractSimpleTypeName: nullable, generic, qualified, alias-qualified, plain
        h.Equal("Widget", (string)h.InvokeStatic(symType, "ExtractSimpleTypeName", "  Demo.Core.Widget?  ")!, "qualified nullable");
        h.Equal("IOptions", (string)h.InvokeStatic(symType, "ExtractSimpleTypeName", "Microsoft.Extensions.Options.IOptions<MyOptions>")!, "qualified generic");
        h.Equal("Thing", (string)h.InvokeStatic(symType, "ExtractSimpleTypeName", "global::Thing")!, "alias qualified");
        h.Equal("Plain", (string)h.InvokeStatic(symType, "ExtractSimpleTypeName", "Plain")!, "plain type");

        // 3. IsCommonFrameworkOrPrimitiveName (exhaustive list + non-framework negative)
        foreach (var common in new[]
        {
            "object", "string", "bool", "byte", "sbyte", "short", "ushort", "int", "uint",
            "long", "ulong", "float", "double", "decimal", "char", "void",
            "Object", "String", "Boolean", "Int32", "Int64", "Guid", "DateTime", "DateTimeOffset",
            "TimeSpan", "Uri", "Type", "Exception", "CancellationToken", "Task", "ValueTask",
            "IDisposable", "IAsyncDisposable", "IEquatable", "IComparable", "IFormattable",
            "IServiceProvider", "IServiceCollection", "IConfiguration", "IHostEnvironment",
            "IWebHostEnvironment", "ILogger", "ILoggerFactory", "HttpContext", "RequestDelegate",
            "IActionFilter", "IAsyncActionFilter", "IFilterMetadata", "IFilterFactory",
            "ActionFilterAttribute", "Attribute", "ControllerBase", "Controller"
        })
        {
            h.True((bool)h.InvokeStatic(symType, "IsCommonFrameworkOrPrimitiveName", common)!, $"common type '{common}'");
        }
        h.False((bool)h.InvokeStatic(symType, "IsCommonFrameworkOrPrimitiveName", "CustomOptions")!, "repo type not common");

        // 4. ExtractImportedNamespacesFromCode: blank, regular, alias skipped, using static (nested & top-level), duplicates
        var emptyImports = ((IEnumerable<string>)h.InvokeStatic(symType, "ExtractImportedNamespacesFromCode", "   ")!).ToList();
        h.Equal(0, emptyImports.Count, "blank code produces no imports");

        var codeWithUsings = """
            using System;
            using System;
            using Alias = Demo.Aliased;
            using Demo.Core;
            using static Demo.Core.Helpers;
            using static Demo.Ext.MoreHelpers;
            using static TopLevelStatic;
            namespace Sample;
            public class C {}
            """;
        var imports = ((IEnumerable<string>)h.InvokeStatic(symType, "ExtractImportedNamespacesFromCode", codeWithUsings)!).ToList();
        h.True(imports.Contains("System"), "includes System");
        h.True(imports.Contains("Demo.Core"), "includes Demo.Core once");
        h.Equal(1, imports.Count(x => x == "Demo.Core"), "deduplicates namespace from regular and static using");
        h.True(imports.Contains("Demo.Ext"), "extracts namespace from using static");
        h.False(imports.Contains("Demo.Aliased"), "skips using alias");
        h.False(imports.Contains("TopLevelStatic"), "skips global static class without dot");

        // Incomplete directives parse as a missing (empty) name rather than a null Name; they are skipped
        // without hiding the well-formed directives around them.
        var incompleteUsings = ((IEnumerable<string>)h.InvokeStatic(symType, "ExtractImportedNamespacesFromCode",
            "using ;\nusing static ;\nusing System.Text;\nnamespace Sample;")!).ToList();
        h.Equal(1, incompleteUsings.Count, "incomplete using directives contribute no namespace");
        h.Equal("System.Text", incompleteUsings[0], "well-formed directive after incomplete ones is still extracted");

        // 5. ComputeSyntaxTypeUid, GetEnclosingNamespace, FindMatchingTypeDeclarations, CanonicalTypeUid,
        //    FormatCanonicalSymbolType, CanonicalMethodIdentity, FindNamedTypeByCanonicalUid,
        //    IsPubliclyAccessibleMethod, MatchesTargetSymbol, InheritsFromTargetSymbol
        var source = """
            public class GlobalType
            {
                public void GlobalMethod() { }
            }

            namespace Demo.Outer
            {
                namespace Inner
                {
                    public class Container<T>
                    {
                        public class Nested<U> { }
                        internal class HiddenNested
                        {
                            public void HiddenPublic() { }
                        }
                        private void PrivateMethod() { }
                        public void PublicMethod(int x) { }
                        public void GenericMethod<V>(V value, params string[] tags) { }
                        public void OptionalMethod(int a, int b = 1) { }
                    }
                }
            }

            namespace Demo.Models
            {
                public class BaseWidget { }
                public class MidWidget : BaseWidget { }
                public class LeafWidget : MidWidget { }
                public class Unrelated { }

                public static class WidgetExt
                {
                    public static BaseWidget Configure(this BaseWidget w, int count = 1, params string[] tags) => w;
                    public static BaseWidget UsePlain(this BaseWidget w) => w;
                }
            }

            namespace Demo.Errors
            {
                public class UsesMissing
                {
                    public UnknownExternalType Make() => default!;
                }
            }
            """;
        var tree = r.ParseTree(source, "Models.cs");
        var root = r.GetCompilationUnitRoot(tree);
        var comp = r.CreateCompilation("ModelsComp", [tree]);
        var model = r.GetSemanticModel(comp, tree);

        // FindMatchingTypeDeclarations + ComputeSyntaxTypeUid (global, nested namespace, generic nested type)
        var globalDecls = (IList)h.InvokeStatic(symType, "FindMatchingTypeDeclarations", tree, "GlobalType")!;
        h.Equal(1, globalDecls.Count, "finds global type");
        h.Equal("GlobalType", (string)h.InvokeStatic(symType, "ComputeSyntaxTypeUid", globalDecls[0]!)!, "global syntax UID");
        h.Equal(string.Empty, (string)h.InvokeStatic(symType, "GetEnclosingNamespace", globalDecls[0]!)!, "global enclosing namespace");

        var nestedDecls = (IList)h.InvokeStatic(symType, "FindMatchingTypeDeclarations", tree, "Demo.Outer.Inner.Container`1.Nested`1")!;
        h.Equal(1, nestedDecls.Count, "finds nested generic type");
        h.Equal("Demo.Outer.Inner", (string)h.InvokeStatic(symType, "GetEnclosingNamespace", nestedDecls[0]!)!, "nested enclosing namespace");

        var noneDecls = (IList)h.InvokeStatic(symType, "FindMatchingTypeDeclarations", tree, "Demo.DoesNotExist")!;
        h.Equal(0, noneDecls.Count, "missing UID returns empty");

        // FindNamedTypeByCanonicalUid: top-level, nested, missing
        var globalSym = h.InvokeStatic(symType, "FindNamedTypeByCanonicalUid", comp, "GlobalType");
        h.True(globalSym is not null, "finds GlobalType symbol");
        h.Equal("GlobalType", (string)h.InvokeStatic(symType, "CanonicalTypeUid", globalSym!)!, "CanonicalTypeUid for global type");

        var nestedSym = h.InvokeStatic(symType, "FindNamedTypeByCanonicalUid", comp, "Demo.Outer.Inner.Container`1.Nested`1");
        h.True(nestedSym is not null, "finds nested generic symbol");
        h.Equal("Demo.Outer.Inner.Container`1.Nested`1", (string)h.InvokeStatic(symType, "CanonicalTypeUid", nestedSym!)!, "CanonicalTypeUid for nested generic");

        var missingSym = h.InvokeStatic(symType, "FindNamedTypeByCanonicalUid", comp, "Demo.Outer.Inner.NotFound");
        h.True(missingSym is null, "returns null for missing UID");

        // CanonicalMethodIdentity & FormatCanonicalSymbolType & IsPubliclyAccessibleMethod
        var methods = r.DescendantNodesOfType(root, r.MethodDeclarationSyntaxType)
            .Select(m => r.GetDeclaredSymbol(model, m)!)
            .ToDictionary(s => r.GetSymbolName(s), s => s, StringComparer.Ordinal);

        var globalMethodId = (string)h.InvokeStatic(symType, "CanonicalMethodIdentity", methods["GlobalMethod"])!;
        h.Equal("GlobalType.GlobalMethod()", globalMethodId, "CanonicalMethodIdentity for global method");

        var genericMethodId = (string)h.InvokeStatic(symType, "CanonicalMethodIdentity", methods["GenericMethod"])!;
        h.Equal("Demo.Outer.Inner.Container`1.GenericMethod`1(V, System.String[])", genericMethodId, "CanonicalMethodIdentity for generic method");

        h.True((bool)h.InvokeStatic(symType, "IsPubliclyAccessibleMethod", methods["PublicMethod"])!, "public method in public type");
        h.False((bool)h.InvokeStatic(symType, "IsPubliclyAccessibleMethod", methods["PrivateMethod"])!, "private method");
        h.False((bool)h.InvokeStatic(symType, "IsPubliclyAccessibleMethod", methods["HiddenPublic"])!, "public method inside internal nested type");

        // MatchesTargetSymbol & InheritsFromTargetSymbol
        var baseSym = h.InvokeStatic(symType, "FindNamedTypeByCanonicalUid", comp, "Demo.Models.BaseWidget")!;
        var leafSym = h.InvokeStatic(symType, "FindNamedTypeByCanonicalUid", comp, "Demo.Models.LeafWidget")!;
        var unrelatedSym = h.InvokeStatic(symType, "FindNamedTypeByCanonicalUid", comp, "Demo.Models.Unrelated")!;
        var errorReturnType = r.GetMethodReturnType(methods["Make"]);

        h.True((bool)h.InvokeStatic(symType, "MatchesTargetSymbol", baseSym, baseSym)!, "matches self");
        h.False((bool)h.InvokeStatic(symType, "MatchesTargetSymbol", null, baseSym)!, "null does not match");
        h.False((bool)h.InvokeStatic(symType, "MatchesTargetSymbol", errorReturnType, baseSym)!, "error type does not match");
        h.False((bool)h.InvokeStatic(symType, "MatchesTargetSymbol", unrelatedSym, baseSym)!, "unrelated type does not match");

        h.True((bool)h.InvokeStatic(symType, "InheritsFromTargetSymbol", leafSym, baseSym)!, "transitive inheritance matches");
        h.False((bool)h.InvokeStatic(symType, "InheritsFromTargetSymbol", unrelatedSym, baseSym)!, "unrelated does not inherit");

        // 6. BuildCandidateRecord (normal, params+optional+extension, global namespace, non-params extension)
        var projInfo = h.New(projInfoType, "src/Demo.Models/Demo.Models.csproj", "Demo.Models", new List<string> { "net10.0" }, false, "Demo.Models");
        h.Equal(1, h.Get<List<string>>(projInfo, "TargetFrameworks").Count, "ProjectInfo.TargetFrameworks");
        var projNode = Activator.CreateInstance(projNodeType, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, null, null)!;
        h.Set(projNode, "Project", projInfo);
        h.Set(projNode, "FullPath", Path.GetFullPath("src/Demo.Models/Demo.Models.csproj"));
        h.Set(projNode, "RelPath", "src/Demo.Models/Demo.Models.csproj");
        h.Set(projNode, "PackageId", "Demo.Models");

        var extParamsCand = h.InvokeStatic(symType, "BuildCandidateRecord",
            methods["Configure"],
            (string)h.InvokeStatic(symType, "CanonicalMethodIdentity", methods["Configure"])!,
            projNode, "src/Demo.Models/Ext.cs:10", "direct", "configures", true, null, "evidence")!;
        h.True(h.Get<bool>(extParamsCand, "IsExtensionMethod"), "extension method flag");
        h.Equal("BaseWidget", h.Get<string>(extParamsCand, "ExtendedType"), "extended type name");
        h.Equal(1, h.Get<int>(extParamsCand, "MinTotalArgs"), "min total args with optional+params");
        h.Equal(int.MaxValue, h.Get<int>(extParamsCand, "MaxTotalArgs"), "max total args with params");
        h.Equal(0, h.Get<int>(extParamsCand, "MinReceiverCallArgs"), "min receiver call args");
        h.Equal(int.MaxValue, h.Get<int>(extParamsCand, "MaxReceiverCallArgs"), "max receiver call args with params");

        var extPlainCand = h.InvokeStatic(symType, "BuildCandidateRecord",
            methods["UsePlain"],
            (string)h.InvokeStatic(symType, "CanonicalMethodIdentity", methods["UsePlain"])!,
            projNode, "src/Demo.Models/Ext.cs:11", "related", "registers", false, "Demo.Models.BaseWidget", "ev2")!;
        h.Equal(0, h.Get<int>(extPlainCand, "MinReceiverCallArgs"), "plain ext min receiver args");
        h.Equal(0, h.Get<int>(extPlainCand, "MaxReceiverCallArgs"), "plain ext max receiver args");

        var globalCand = h.InvokeStatic(symType, "BuildCandidateRecord",
            methods["GlobalMethod"],
            globalMethodId,
            projNode, "Global.cs:3", "direct", "constructs", true, null, "global ev")!;
        h.Equal(string.Empty, h.Get<string>(globalCand, "Namespace"), "global namespace candidate");
        h.False(h.Get<bool>(globalCand, "IsExtensionMethod"), "non-extension method");
        h.Equal<string?>(null, h.GetObj(globalCand, "ExtendedType") as string, "no extended type");

        // ToReport() + TargetConsumerApiDiscovery.HasDirectEligible + property checks
        var rep = h.InvokeInstance(extParamsCand, "ToReport")!;
        h.Equal("Configure", h.Get<string>(rep, "MethodName"), "ToReport preserves MethodName");
        h.True(h.Get<bool>(rep, "IndirectUsageEligible"), "ToReport preserves IndirectUsageEligible");

        var candList = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(candType))!;
        var emptyDisc = h.New(discType, "Demo.Models.BaseWidget", "BaseWidget", "Demo.Models", candList, comp);
        h.Equal("Demo.Models.BaseWidget", h.Get<string>(emptyDisc, "Uid"), "Discovery.Uid");
        h.Equal("BaseWidget", h.Get<string>(emptyDisc, "DisplayName"), "Discovery.DisplayName");
        h.Equal("Demo.Models", h.Get<string>(emptyDisc, "OwningPackage"), "Discovery.OwningPackage");
        h.False(h.Get<bool>(emptyDisc, "HasDirectEligible"), "empty discovery has no direct eligible");

        // ComputeConsumerApiCandidatesSha256: empty, deterministic ordering, changes on any metadata field
        h.Equal(string.Empty, (string)h.InvokeStatic(symType, "ComputeConsumerApiCandidatesSha256", candList)!, "empty candidate list hashes to empty");

        candList.Add(extParamsCand);
        candList.Add(extPlainCand);
        var shaA = (string)h.InvokeStatic(symType, "ComputeConsumerApiCandidatesSha256", candList)!;
        h.Equal(64, shaA.Length, "non-empty candidates produce SHA-256 hex");

        var reversedList = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(candType))!;
        reversedList.Add(extPlainCand);
        reversedList.Add(extParamsCand);
        var shaB = (string)h.InvokeStatic(symType, "ComputeConsumerApiCandidatesSha256", reversedList)!;
        h.Equal(shaA, shaB, "candidate fingerprint is order-independent");

        var nonEmptyDisc = h.New(discType, "Demo.Models.BaseWidget", "BaseWidget", "Demo.Models", candList, comp);
        h.True(h.Get<bool>(nonEmptyDisc, "HasDirectEligible"), "discovery with direct candidate is eligible");
    }
}
