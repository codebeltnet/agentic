using System.Security.Cryptography;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxRunActionClassifier;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxRunActionDependencies;

namespace Codebelt.Agentic.Cli.DotnetDocfxDigest;

internal sealed record RunActionExampleAnalysis(
    bool Standalone,
    bool Eligible,
    bool IsTest,
    string SourceSha256,
    string WhitespaceSha256,
    string[] Imports,
    RunActionClassification Classification,
    object Dependencies);

internal static class DocfxRunActionInventory
{
    public static string[] PlatformAssemblyPaths() =>
        ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Where(p => Path.GetFileName(p).StartsWith("System.", StringComparison.Ordinal) || Path.GetFileName(p) is "netstandard.dll" or "mscorlib.dll")
            .ToArray();

    public static MetadataReference[] CreatePlatformReferences(string[] platformAssemblyPaths) =>
        platformAssemblyPaths.Select(p => (MetadataReference)MetadataReference.CreateFromFile(p)).ToArray();

    // Run-action evidence for one example's code (the fence without any docfx-context header lines).
    public static RunActionExampleAnalysis AnalyzeExample(
        string code,
        string? ownerUid,
        MetadataReference[] platformReferences,
        RunActionDependencyIndex dependencyIndex)
    {
        var tree = CSharpSyntaxTree.ParseText(code);
        var syntax = tree.GetCompilationUnitRoot();
        var normalizedCode = code.Replace("\r\n", "\n").TrimEnd('\r', '\n');
        var sourceHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalizedCode)));
        var wsCanonical = CanonicalizeWhitespaceForDiff(normalizedCode);
        var whitespaceHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(wsCanonical)));
        var standalone = !tree.GetDiagnostics().Any(d => d.Severity == DiagnosticSeverity.Error) &&
            (syntax.Members.OfType<GlobalStatementSyntax>().Any() || syntax.DescendantNodes().OfType<MethodDeclarationSyntax>().Any(m => m.Identifier.ValueText == "Main"));
        var isTest = syntax.DescendantNodes().OfType<AttributeSyntax>().Any(a =>
            a.Name.GetLastToken().ValueText is "Fact" or "Theory" or "FactAttribute" or "TheoryAttribute");
        var compilation = CSharpCompilation.Create("DocfxRunActionEligibility", [tree], platformReferences,
            new CSharpCompilationOptions(isTest ? OutputKind.DynamicallyLinkedLibrary : OutputKind.ConsoleApplication));
        var eligible = compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).All(d =>
            isTest && d.Location.IsInSource && d.Id is "CS0246" or "CS0103" &&
            tree.GetText().ToString(d.Location.SourceSpan) is "Xunit" or "Fact" or "Theory" or "FactAttribute" or "TheoryAttribute" or "Assert");
        var classification = ClassifyRunActionExample(syntax, tree, normalizedCode, isTest, eligible, dependencyIndex);
        var dependencies = ResolveRunActionDependencies(syntax, dependencyIndex, ownerUid, isTest, classification.SuggestedMode == "host");
        var imports = syntax.DescendantNodes().OfType<UsingDirectiveSyntax>().Select(u => u.Name?.ToString()).Where(s => !string.IsNullOrEmpty(s)).ToArray();
        return new RunActionExampleAnalysis(standalone, eligible, isTest, sourceHash, whitespaceHash, imports!, classification, dependencies);
    }

    public static string CanonicalizeWhitespaceForDiff(string text)
    {
        var lines = text.Replace("\r\n", "\n").Replace("\r", "\n").Split('\n')
            .Select(l => l.TrimEnd(' ', '\t'));
        return string.Join("\n", lines).TrimEnd('\n');
    }
}
