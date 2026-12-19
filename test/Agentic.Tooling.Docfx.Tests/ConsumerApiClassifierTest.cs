using Codebelt.Extensions.Xunit;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Xunit;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxConsumerApiClassifier;

namespace Agentic.Tooling.Docfx.Tests;

/// <summary>Consumer API relationship classification: registration verbs, placeholder bodies, builder methods, direct relationships and bounded delegation.</summary>
public sealed class ConsumerApiClassifierTest(ITestOutputHelper output) : Test(output)
{
    private const string Source = """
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

    // Parsed and bound once: every test reads the same immutable compilation.
    private static readonly SyntaxTree Tree = TestCompilation.Parse(Source, "Classifier.cs");
    private static readonly CSharpCompilation Compilation = TestCompilation.Create("ClassifierComp", [Tree]);
    private static readonly SemanticModel Model = Compilation.GetSemanticModel(Tree);
    private static readonly Dictionary<string, MethodDeclarationSyntax> Methods = Tree.GetCompilationUnitRoot().DescendantNodes().OfType<MethodDeclarationSyntax>()
        .GroupBy(m => m.Identifier.ValueText)
        .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

    private static INamedTypeSymbol Type(string uid) => DocfxConsumerApiSymbols.FindNamedTypeByCanonicalUid(Compilation, uid)!;

    private static IMethodSymbol Symbol(string method) => Model.GetDeclaredSymbol(Methods[method])!;

    private static string? Analyze(string method, string targetUid) =>
        AnalyzeMethodDirectRelationship(Methods[method], Symbol(method), Model, Type(targetUid))?.Kind;

    [Theory]
    [InlineData("AddWidget", true)]
    [InlineData("PostConfigureOptions", true)]
    [InlineData("CreateLogger", false)]
    [InlineData("InspectWidget", false)]
    public void IsRegistrationOrCompositionVerb_ShouldRecognizeRegistrationPrefixes(string name, bool expected)
    {
        Assert.Equal(expected, IsRegistrationOrCompositionVerb(name));
    }

    [Theory]
    [InlineData("ThrowExpr", true)]
    [InlineData("DefaultExpr", true)]
    [InlineData("DefaultBangExpr", true)]
    [InlineData("NullExpr", true)]
    [InlineData("NullBangExpr", true)]
    [InlineData("EmptyBlock", true)]
    [InlineData("ThrowBlock", true)]
    [InlineData("DefaultBlock", true)]
    [InlineData("ReturnNonDefaultBlock", false)]
    [InlineData("VoidReturnBlock", false)]
    [InlineData("RegGeneric", false)]
    public void IsPlaceholderOrThrowOnlyMethodBody_ShouldRecognizePlaceholderBodies(string method, bool expected)
    {
        Assert.Equal(expected, IsPlaceholderOrThrowOnlyMethodBody(Methods[method]));
    }

    [Fact]
    public void IsPlaceholderOrThrowOnlyMethodBody_ShouldNotTreatABodilessDeclarationAsAPlaceholder()
    {
        // Discovery filters bodiless methods before classification, so this pins the helper's own contract for that input.
        var method = CSharpSyntaxTree.ParseText("public abstract class Pending { public abstract object Make(); }", cancellationToken: TestContext.Current.CancellationToken)
            .GetCompilationUnitRoot(TestContext.Current.CancellationToken).DescendantNodes().OfType<MethodDeclarationSyntax>().Single();

        Assert.False(IsPlaceholderOrThrowOnlyMethodBody(method));
    }

    [Theory]
    [InlineData("SetupWidget", true)]
    [InlineData("BuildWidget", true)]
    [InlineData("CreateWidget", true)]
    [InlineData("CustomExt", true)]
    [InlineData("BuilderExt", true)]
    [InlineData("CollectionExt", true)]
    [InlineData("OptionsExt", true)]
    [InlineData("PlainExt", false)]
    [InlineData("PlainAction", false)]
    public void IsConfigurationOrBuilderMethod_ShouldRecognizeVerbsAndHostReceivers(string method, bool expected)
    {
        Assert.Equal(expected, IsConfigurationOrBuilderMethod(Symbol(method)));
    }

    [Fact]
    public void CompactSyntaxSnippet_ShouldTruncateBeyondTheMaximumLength()
    {
        Assert.DoesNotMatch(@"\.\.\.$", CompactSyntaxSnippet(Methods["EmptyBlock"], 96));
        Assert.EndsWith("...", CompactSyntaxSnippet(Methods["EmptyBlock"], 10));
    }

    [Theory]
    [InlineData("OwnMethod", "Demo.Cls.TargetHost", null)] // declared on the target itself
    [InlineData("SelfExtension", "Demo.Cls.Target", null)] // an extension on the target itself
    [InlineData("ThrowExpr", "Demo.Cls.Target", null)] // a placeholder body
    [InlineData("NameofOnly", "Demo.Cls.Target", null)]
    [InlineData("ComplexInvoke", "Demo.Cls.Target", null)] // not a named invocation
    [InlineData("NonRegVerb", "Demo.Cls.Target", null)]
    [InlineData("RegGeneric", "Demo.Cls.Target", "registers")]
    [InlineData("RegBareGeneric", "Demo.Cls.Target", "registers")]
    [InlineData("ConfigGeneric", "Demo.Cls.Target", "configures")]
    [InlineData("PostConfigGeneric", "Demo.Cls.Target", "configures")]
    [InlineData("TryConfigGeneric", "Demo.Cls.Target", "configures")]
    [InlineData("RegTypeOf", "Demo.Cls.Target", "registers")]
    [InlineData("RegNew", "Demo.Cls.Target", "registers")]
    [InlineData("RegDescriptor", "Demo.Cls.Target", "registers")]
    [InlineData("RegFilterAttr", "Demo.Cls.Target", "registers")]
    [InlineData("RegRegistration", "Demo.Cls.Target", "registers")]
    [InlineData("RegRegistrationNamed", "Demo.Cls.Target", "registers")] // typeof after a leading non-typeof argument
    [InlineData("ThrowNewStatement", "Demo.Cls.TargetException", null)]
    [InlineData("ThrowNewExpr", "Demo.Cls.TargetException", null)]
    [InlineData("GuardThrowStmt", "Demo.Cls.TargetException", null)]
    [InlineData("GuardThrowExpr", "Demo.Cls.TargetException", null)]
    [InlineData("ConstructDirect", "Demo.Cls.TargetException", "constructs")]
    [InlineData("MultipleDirectHits", "Demo.Cls.Target", "registers")] // registers outranks configures
    [InlineData("NonMatchingDescriptor", "Demo.Cls.Target", null)]
    [InlineData("SetupWidget", "Demo.Cls.Target", "configures")]
    [InlineData("PlainAction", "Demo.Cls.Target", null)]
    [InlineData("SetupNonGenericAction", "Demo.Cls.Target", null)]
    [InlineData("ReturnOnly", "Demo.Cls.Target", "returns")]
    [InlineData("ReturnTask", "Demo.Cls.Target", "returns")]
    [InlineData("ReturnValueTask", "Demo.Cls.Target", "returns")]
    [InlineData("FluentSame", "Demo.Cls.Target", null)] // an instance fluent method on a subtype
    [InlineData("FluentInterface", "Demo.Cls.ITarget", null)]
    public void AnalyzeMethodDirectRelationship_ShouldClassifyTheStrongestDirectRelationship(string method, string targetUid, string? kind)
    {
        Assert.Equal(kind, Analyze(method, targetUid));
    }

    [Fact]
    public void ComputeMethodHitsForSymbol_ShouldFollowDelegationToABoundedDepthWithinAllowedProjects()
    {
        var info = new ProjectInfo("src/Demo.Cls/Demo.Cls.csproj", "Demo.Cls", ["net10.0"], false, "Demo.Cls");
        var allowedPath = Path.GetFullPath("src/Demo.Cls/Demo.Cls.csproj");
        var allowed = new ConsumerApiProjectNode { Project = info, FullPath = allowedPath, RelPath = "src/Demo.Cls/Demo.Cls.csproj", PackageId = "Demo.Cls" };
        var disallowed = new ConsumerApiProjectNode { Project = info, FullPath = Path.GetFullPath("src/Other/Other.csproj"), RelPath = "src/Other/Other.csproj", PackageId = "Other" };
        var items = new List<(MethodDeclarationSyntax Syntax, IMethodSymbol Symbol, SemanticModel Model, ConsumerApiProjectNode Project, SyntaxTree Tree)>();
        foreach (var syntax in Tree.GetCompilationUnitRoot(TestContext.Current.CancellationToken).DescendantNodes().OfType<MethodDeclarationSyntax>())
        {
            var symbol = Model.GetDeclaredSymbol(syntax, TestContext.Current.CancellationToken)!;
            items.Add((syntax, symbol, Model, allowed, Tree));
            if (items.Count == 1)
            {
                items.Add((syntax, symbol, Model, disallowed, Tree)); // filtered out by the allowed projects
            }
        }
        var allowedSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { allowedPath };
        static string Id(string method) => DocfxConsumerApiSymbols.CanonicalMethodIdentity(Symbol(method));

        var hits = ComputeMethodHitsForSymbol(items, Type("Demo.Cls.Target"), allowedSet);
        var hostHits = ComputeMethodHitsForSymbol(items, Type("Demo.Cls.TargetHost"), allowedSet);

        Assert.Contains(Id("RegGeneric"), hits.Keys);
        Assert.Contains(Id("DelegateDepth1"), hits.Keys);
        Assert.Contains(Id("DelegateDepth2"), hits.Keys);
        Assert.Contains(Id("DelegateDepth3"), hits.Keys);
        Assert.DoesNotContain(Id("DelegateDepth4"), hits.Keys); // delegation stops at depth 3
        Assert.DoesNotContain(Id("SelfRecursive"), hits.Keys);
        Assert.Contains(Id("CallsCandidateOverload"), hits.Keys); // the CandidateSymbols overload fallback
        Assert.Contains(Id("CallsErrorReceiverHelper"), hits.Keys); // the intra-class helper fallback
        Assert.DoesNotContain(Id("SelfExtension"), hits.Keys);
        Assert.DoesNotContain(Id("ThrowExpr"), hits.Keys);
        Assert.DoesNotContain(Id("OwnMethod"), hostHits.Keys); // declared on the target itself
    }
}
