using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Xunit;
using Codebelt.Extensions.Xunit;

namespace Agentic.Tooling.Docfx.Tests;

/// <summary>Identifier and type-name helpers, Roslyn symbol identity and matching, and consumer API candidate records.</summary>
public sealed class ConsumerApiModelsTest : Test
{
    private const string Source = """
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

    // Parsed and bound once: every test reads the same immutable compilation.
    private static readonly SyntaxTree Tree = TestCompilation.Parse(Source, "Models.cs");
    private static readonly CSharpCompilation Compilation = TestCompilation.Create("ModelsComp", [Tree]);
    private static readonly Lazy<Dictionary<string, IMethodSymbol>> LazyMethods = new(() =>
    {
        var model = Compilation.GetSemanticModel(Tree);
        return Tree.GetCompilationUnitRoot().DescendantNodes().OfType<MethodDeclarationSyntax>()
            .Select(m => model.GetDeclaredSymbol(m)!)
            .ToDictionary(s => s.Name, StringComparer.Ordinal);
    });

    private static Dictionary<string, IMethodSymbol> MethodsByName => LazyMethods.Value;

    public ConsumerApiModelsTest(ITestOutputHelper output) : base(output)
    {
    }

    [Theory]
    [InlineData("var x = new Foo();", true)]
    [InlineData("Foo", true)]
    [InlineData("var x = new MyFoo();", false)]
    [InlineData("var x = new FooBar();", false)]
    [InlineData("var x = _Foo_;", false)]
    [InlineData("FooBar; Foo;", true)]
    [InlineData("nothing here", false)]
    public void ContainsIdentifier_ShouldMatchOnlyWholeIdentifiers(string text, bool contains)
    {
        Assert.Equal(contains, DocfxConsumerApiSymbols.ContainsIdentifier(text, "Foo"));
    }

    [Theory]
    [InlineData("  Demo.Core.Widget?  ", "Widget")]
    [InlineData("Microsoft.Extensions.Options.IOptions<MyOptions>", "IOptions")]
    [InlineData("global::Thing", "Thing")]
    [InlineData("Plain", "Plain")]
    public void ExtractSimpleTypeName_ShouldDropQualifiersGenericsAndNullability(string typeName, string simple)
    {
        Assert.Equal(simple, DocfxConsumerApiSymbols.ExtractSimpleTypeName(typeName));
    }

    [Theory]
    [InlineData("object")]
    [InlineData("string")]
    [InlineData("bool")]
    [InlineData("byte")]
    [InlineData("sbyte")]
    [InlineData("short")]
    [InlineData("ushort")]
    [InlineData("int")]
    [InlineData("uint")]
    [InlineData("long")]
    [InlineData("ulong")]
    [InlineData("float")]
    [InlineData("double")]
    [InlineData("decimal")]
    [InlineData("char")]
    [InlineData("void")]
    [InlineData("Object")]
    [InlineData("String")]
    [InlineData("Boolean")]
    [InlineData("Int32")]
    [InlineData("Int64")]
    [InlineData("Guid")]
    [InlineData("DateTime")]
    [InlineData("DateTimeOffset")]
    [InlineData("TimeSpan")]
    [InlineData("Uri")]
    [InlineData("Type")]
    [InlineData("Exception")]
    [InlineData("CancellationToken")]
    [InlineData("Task")]
    [InlineData("ValueTask")]
    [InlineData("IDisposable")]
    [InlineData("IAsyncDisposable")]
    [InlineData("IEquatable")]
    [InlineData("IComparable")]
    [InlineData("IFormattable")]
    [InlineData("IServiceProvider")]
    [InlineData("IServiceCollection")]
    [InlineData("IConfiguration")]
    [InlineData("IHostEnvironment")]
    [InlineData("IWebHostEnvironment")]
    [InlineData("ILogger")]
    [InlineData("ILoggerFactory")]
    [InlineData("HttpContext")]
    [InlineData("RequestDelegate")]
    [InlineData("IActionFilter")]
    [InlineData("IAsyncActionFilter")]
    [InlineData("IFilterMetadata")]
    [InlineData("IFilterFactory")]
    [InlineData("ActionFilterAttribute")]
    [InlineData("Attribute")]
    [InlineData("ControllerBase")]
    [InlineData("Controller")]
    public void IsCommonFrameworkOrPrimitiveName_ShouldRecognizeFrameworkTypes(string name)
    {
        Assert.True(DocfxConsumerApiSymbols.IsCommonFrameworkOrPrimitiveName(name));
        Assert.False(DocfxConsumerApiSymbols.IsCommonFrameworkOrPrimitiveName("CustomOptions"));
    }

    [Fact]
    public void ExtractImportedNamespacesFromCode_ShouldReadNamespaceAndStaticImportsOnce()
    {
        var imports = DocfxConsumerApiSymbols.ExtractImportedNamespacesFromCode("""
            using System;
            using System;
            using Alias = Demo.Aliased;
            using Demo.Core;
            using static Demo.Core.Helpers;
            using static Demo.Ext.MoreHelpers;
            using static TopLevelStatic;
            namespace Sample;
            public class C {}
            """).ToList();

        Assert.Empty(DocfxConsumerApiSymbols.ExtractImportedNamespacesFromCode("   "));
        Assert.Contains("System", imports);
        Assert.Single(imports, x => x == "Demo.Core");
        Assert.Contains("Demo.Ext", imports);
        Assert.DoesNotContain("Demo.Aliased", imports);
        Assert.DoesNotContain("TopLevelStatic", imports);
    }

    [Fact]
    public void ExtractImportedNamespacesFromCode_ShouldSkipIncompleteDirectives()
    {
        // Incomplete directives parse as a missing (empty) name; they are skipped without hiding well-formed ones.
        var imports = DocfxConsumerApiSymbols.ExtractImportedNamespacesFromCode("using ;\nusing static ;\nusing System.Text;\nnamespace Sample;");

        Assert.Equal(["System.Text"], imports);
    }

    [Fact]
    public void SyntaxHelpers_ShouldComputeUidsAndEnclosingNamespaces()
    {
        var global = Assert.Single(DocfxConsumerApiSymbols.FindMatchingTypeDeclarations(Tree, "GlobalType"));
        var nested = Assert.Single(DocfxConsumerApiSymbols.FindMatchingTypeDeclarations(Tree, "Demo.Outer.Inner.Container`1.Nested`1"));

        Assert.Equal("GlobalType", DocfxConsumerApiSymbols.ComputeSyntaxTypeUid(global));
        Assert.Equal(string.Empty, DocfxConsumerApiSymbols.GetEnclosingNamespace(global));
        Assert.Equal("Demo.Outer.Inner", DocfxConsumerApiSymbols.GetEnclosingNamespace(nested));
        Assert.Empty(DocfxConsumerApiSymbols.FindMatchingTypeDeclarations(Tree, "Demo.DoesNotExist"));
    }

    [Theory]
    [InlineData("GlobalType")]
    [InlineData("Demo.Outer.Inner.Container`1.Nested`1")]
    public void FindNamedTypeByCanonicalUid_ShouldRoundTripTheCanonicalUid(string uid)
    {
        var symbol = DocfxConsumerApiSymbols.FindNamedTypeByCanonicalUid(Compilation, uid);

        Assert.NotNull(symbol);
        Assert.Equal(uid, DocfxConsumerApiSymbols.CanonicalTypeUid(symbol));
        Assert.Null(DocfxConsumerApiSymbols.FindNamedTypeByCanonicalUid(Compilation, "Demo.Outer.Inner.NotFound"));
    }

    [Fact]
    public void MethodHelpers_ShouldFormatIdentityAndAccessibility()
    {
        Assert.Equal("GlobalType.GlobalMethod()", DocfxConsumerApiSymbols.CanonicalMethodIdentity(MethodsByName["GlobalMethod"]));
        Assert.Equal("Demo.Outer.Inner.Container`1.GenericMethod`1(V, System.String[])", DocfxConsumerApiSymbols.CanonicalMethodIdentity(MethodsByName["GenericMethod"]));
        Assert.True(DocfxConsumerApiSymbols.IsPubliclyAccessibleMethod(MethodsByName["PublicMethod"]));
        Assert.False(DocfxConsumerApiSymbols.IsPubliclyAccessibleMethod(MethodsByName["PrivateMethod"]));
        Assert.False(DocfxConsumerApiSymbols.IsPubliclyAccessibleMethod(MethodsByName["HiddenPublic"]), "a public method inside an internal nested type");
    }

    [Fact]
    public void TargetMatching_ShouldFollowIdentityAndTransitiveInheritanceOnly()
    {
        var baseWidget = Type("Demo.Models.BaseWidget");
        var leaf = Type("Demo.Models.LeafWidget");
        var unrelated = Type("Demo.Models.Unrelated");

        Assert.True(DocfxConsumerApiSymbols.MatchesTargetSymbol(baseWidget, baseWidget));
        Assert.False(DocfxConsumerApiSymbols.MatchesTargetSymbol(null, baseWidget));
        Assert.False(DocfxConsumerApiSymbols.MatchesTargetSymbol(MethodsByName["Make"].ReturnType, baseWidget), "an error type does not match");
        Assert.False(DocfxConsumerApiSymbols.MatchesTargetSymbol(unrelated, baseWidget));
        Assert.True(DocfxConsumerApiSymbols.InheritsFromTargetSymbol(leaf, baseWidget));
        Assert.False(DocfxConsumerApiSymbols.InheritsFromTargetSymbol(unrelated, baseWidget));
    }

    [Fact]
    public void BuildCandidateRecord_ShouldDeriveExtensionShapeAndArgumentRanges()
    {
        var configure = Candidate("Configure", "src/Demo.Models/Ext.cs:10", "direct", "configures", true, null, "evidence");
        var plain = Candidate("UsePlain", "src/Demo.Models/Ext.cs:11", "related", "registers", false, "Demo.Models.BaseWidget", "ev2");
        var global = Candidate("GlobalMethod", "Global.cs:3", "direct", "constructs", true, null, "global ev");

        Assert.True(configure.IsExtensionMethod);
        Assert.Equal("BaseWidget", configure.ExtendedType);
        Assert.Equal((1, int.MaxValue, 0, int.MaxValue), (configure.MinTotalArgs, configure.MaxTotalArgs, configure.MinReceiverCallArgs, configure.MaxReceiverCallArgs));
        Assert.Equal((0, 0), (plain.MinReceiverCallArgs, plain.MaxReceiverCallArgs));
        Assert.Equal(string.Empty, global.Namespace);
        Assert.False(global.IsExtensionMethod);
        Assert.Null(global.ExtendedType);

        var report = configure.ToReport();
        Assert.Equal("Configure", report.MethodName);
        Assert.True(report.IndirectUsageEligible);
    }

    [Fact]
    public void CandidateFingerprint_ShouldBeEmptyForNoneAndIndependentOfOrder()
    {
        var configure = Candidate("Configure", "src/Demo.Models/Ext.cs:10", "direct", "configures", true, null, "evidence");
        var plain = Candidate("UsePlain", "src/Demo.Models/Ext.cs:11", "related", "registers", false, "Demo.Models.BaseWidget", "ev2");

        var empty = new TargetConsumerApiDiscovery("Demo.Models.BaseWidget", "BaseWidget", "Demo.Models", [], Compilation);
        var filled = new TargetConsumerApiDiscovery("Demo.Models.BaseWidget", "BaseWidget", "Demo.Models", [configure, plain], Compilation);
        var sha = DocfxConsumerApiSymbols.ComputeConsumerApiCandidatesSha256([configure, plain]);

        Assert.Equal(string.Empty, DocfxConsumerApiSymbols.ComputeConsumerApiCandidatesSha256([]));
        Assert.Equal(64, sha.Length);
        Assert.Equal(sha, DocfxConsumerApiSymbols.ComputeConsumerApiCandidatesSha256([plain, configure]));
        Assert.Equal(("Demo.Models.BaseWidget", "BaseWidget", "Demo.Models"), (empty.Uid, empty.DisplayName, empty.OwningPackage));
        Assert.False(empty.HasDirectEligible);
        Assert.True(filled.HasDirectEligible);
    }

    private static INamedTypeSymbol Type(string uid) => DocfxConsumerApiSymbols.FindNamedTypeByCanonicalUid(Compilation, uid)!;

    private static ConsumerApiCandidate Candidate(string method, string location, string scope, string kind, bool eligible, string? related, string evidence)
    {
        var project = new ProjectInfo("src/Demo.Models/Demo.Models.csproj", "Demo.Models", ["net10.0"], false, "Demo.Models");
        var node = new ConsumerApiProjectNode
        {
            Project = project,
            FullPath = Path.GetFullPath("src/Demo.Models/Demo.Models.csproj"),
            RelPath = "src/Demo.Models/Demo.Models.csproj",
            PackageId = "Demo.Models",
        };
        var symbol = MethodsByName[method];
        return DocfxConsumerApiSymbols.BuildCandidateRecord(symbol, DocfxConsumerApiSymbols.CanonicalMethodIdentity(symbol), node, location, scope, kind, eligible, related, evidence);
    }
}
