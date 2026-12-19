using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxBehavioralEvidence;

namespace Codebelt.Agentic.Cli.DotnetDocfxDigest;

internal sealed record ProjectInfo(
    string Path,
    string AssemblyName,
    List<string> TargetFrameworks,
    bool IsTest,
    string? PackageId = null);

internal sealed class ConsumerApiProjectNode
{
    public required ProjectInfo Project { get; init; }
    public required string FullPath { get; init; }
    public required string RelPath { get; init; }
    public required string PackageId { get; init; }
    public bool IsPackable { get; init; } = true;
    public HashSet<string> DirectReferences { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> ReverseReferences { get; } = new(StringComparer.OrdinalIgnoreCase);
}

internal sealed record ConsumerApiCandidate(
    string MethodIdentity,
    string DeclaringType,
    string Namespace,
    string MethodName,
    int TypeParameterCount,
    int MinTotalArgs,
    int MaxTotalArgs,
    int MinReceiverCallArgs,
    int MaxReceiverCallArgs,
    bool IsExtensionMethod,
    string? ExtendedType,
    string OwningPackage,
    string OwningProject,
    string SourceLocation,
    string RelationshipScope,
    string RelationshipKind,
    bool IndirectUsageEligible,
    string? RelatedSymbol,
    string Evidence)
{
    public ConsumerApiCandidateReport ToReport() => new()
    {
        MethodIdentity = MethodIdentity,
        DeclaringType = DeclaringType,
        Namespace = Namespace,
        MethodName = MethodName,
        IsExtensionMethod = IsExtensionMethod,
        ExtendedType = ExtendedType,
        OwningPackage = OwningPackage,
        OwningProject = OwningProject,
        SourceLocation = SourceLocation,
        RelationshipScope = RelationshipScope,
        RelationshipKind = RelationshipKind,
        IndirectUsageEligible = IndirectUsageEligible,
        RelatedSymbol = RelatedSymbol,
        Evidence = Evidence
    };
}

internal sealed record TargetConsumerApiDiscovery(
    string Uid,
    string DisplayName,
    string? OwningPackage,
    List<ConsumerApiCandidate> Candidates,
    CSharpCompilation? Compilation)
{
    public bool HasDirectEligible => Candidates.Any(c => c.IndirectUsageEligible);
}

internal sealed record MethodRelationshipHit(
    string Kind,
    string Evidence,
    int Priority);

internal sealed record RelatedTargetDescriptor(
    string Uid,
    string SimpleName,
    string Role,
    string OwningProjectFullPath,
    List<string> DeclaringFiles);

internal static class DocfxConsumerApiSymbols
{
    private static readonly SymbolDisplayFormat CanonicalSymbolTypeFormat = new(
        globalNamespaceStyle: SymbolDisplayGlobalNamespaceStyle.Omitted,
        typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypesAndNamespaces,
        genericsOptions: SymbolDisplayGenericsOptions.IncludeTypeParameters,
        miscellaneousOptions: SymbolDisplayMiscellaneousOptions.None);

    public static string GetEnclosingNamespace(SyntaxNode node)
    {
        var parts = new Stack<string>();
        for (var cur = node.Parent; cur is not null; cur = cur.Parent)
        {
            if (cur is BaseNamespaceDeclarationSyntax ns)
            {
                parts.Push(ns.Name.ToString());
            }
        }
        return string.Join(".", parts);
    }

    public static bool ContainsIdentifier(string sourceText, string identifier)
    {
        var idx = 0;
        while ((idx = sourceText.IndexOf(identifier, idx, StringComparison.Ordinal)) >= 0)
        {
            var beforeOk = idx == 0 || !(char.IsLetterOrDigit(sourceText[idx - 1]) || sourceText[idx - 1] == '_');
            var afterIdx = idx + identifier.Length;
            var afterOk = afterIdx >= sourceText.Length || !(char.IsLetterOrDigit(sourceText[afterIdx]) || sourceText[afterIdx] == '_');
            if (beforeOk && afterOk)
            {
                return true;
            }
            idx += identifier.Length;
        }
        return false;
    }

    public static string ExtractSimpleTypeName(string typeName)
    {
        var clean = typeName.Trim().TrimEnd('?');
        var lt = clean.IndexOf('<');
        if (lt >= 0) { clean = clean[..lt]; }
        var dot = clean.LastIndexOf('.');
        if (dot >= 0) { clean = clean[(dot + 1)..]; }
        var colon = clean.LastIndexOf("::", StringComparison.Ordinal);
        if (colon >= 0) { clean = clean[(colon + 2)..]; }
        return clean.Trim();
    }

    public static bool IsCommonFrameworkOrPrimitiveName(string simpleName) => simpleName is
        "object" or "string" or "bool" or "byte" or "sbyte" or "short" or "ushort" or "int" or "uint" or
        "long" or "ulong" or "float" or "double" or "decimal" or "char" or "void" or
        "Object" or "String" or "Boolean" or "Int32" or "Int64" or "Guid" or "DateTime" or "DateTimeOffset" or
        "TimeSpan" or "Uri" or "Type" or "Exception" or "CancellationToken" or "Task" or "ValueTask" or
        "IDisposable" or "IAsyncDisposable" or "IEquatable" or "IComparable" or "IFormattable" or
        "IServiceProvider" or "IServiceCollection" or "IConfiguration" or "IHostEnvironment" or
        "IWebHostEnvironment" or "ILogger" or "ILoggerFactory" or "HttpContext" or "RequestDelegate" or
        "IActionFilter" or "IAsyncActionFilter" or "IFilterMetadata" or "IFilterFactory" or
        "ActionFilterAttribute" or "Attribute" or "ControllerBase" or "Controller";

    public static List<BaseTypeDeclarationSyntax> FindMatchingTypeDeclarations(SyntaxTree tree, string targetUid)
    {
        var matches = new List<BaseTypeDeclarationSyntax>();
        foreach (var decl in tree.GetCompilationUnitRoot().DescendantNodes().OfType<BaseTypeDeclarationSyntax>())
        {
            if (ComputeSyntaxTypeUid(decl) == targetUid)
            {
                matches.Add(decl);
            }
        }
        return matches;
    }

    public static string ComputeSyntaxTypeUid(BaseTypeDeclarationSyntax decl)
    {
        var typeChain = new Stack<string>();
        for (SyntaxNode? cur = decl; cur is BaseTypeDeclarationSyntax td; cur = cur.Parent)
        {
            var arity = td is TypeDeclarationSyntax g && g.TypeParameterList is not null
                ? g.TypeParameterList.Parameters.Count
                : 0;
            typeChain.Push(arity > 0 ? $"{td.Identifier.ValueText}`{arity}" : td.Identifier.ValueText);
        }

        var ns = GetEnclosingNamespace(decl);
        var typePart = string.Join(".", typeChain);
        return string.IsNullOrEmpty(ns) ? typePart : $"{ns}.{typePart}";
    }

    public static string CanonicalTypeUid(INamedTypeSymbol type)
    {
        var orig = type.OriginalDefinition;
        var parts = new Stack<string>();
        for (var cur = orig; cur is not null; cur = cur.ContainingType)
        {
            parts.Push(cur.MetadataName);
        }

        var ns = orig.ContainingNamespace is { IsGlobalNamespace: false }
            ? orig.ContainingNamespace.ToDisplayString()
            : string.Empty;
        var joined = string.Join(".", parts);
        return string.IsNullOrEmpty(ns) ? joined : $"{ns}.{joined}";
    }

    public static string FormatCanonicalSymbolType(ITypeSymbol type)
        => type.ToDisplayString(CanonicalSymbolTypeFormat);

    public static string CanonicalMethodIdentity(IMethodSymbol method)
    {
        var m = (method.ReducedFrom ?? method).OriginalDefinition;
        var declaringUid = m.ContainingType is not null ? CanonicalTypeUid(m.ContainingType) : string.Empty;
        var arity = m.Arity > 0 ? $"`{m.Arity}" : string.Empty;
        var paramTypes = string.Join(", ", m.Parameters.Select(p => FormatCanonicalSymbolType(p.Type)));
        return string.IsNullOrEmpty(declaringUid)
            ? $"{m.Name}{arity}({paramTypes})"
            : $"{declaringUid}.{m.Name}{arity}({paramTypes})";
    }

    public static INamedTypeSymbol? FindNamedTypeByCanonicalUid(CSharpCompilation compilation, string uid)
    {
        INamedTypeSymbol? SearchNamespace(INamespaceSymbol ns)
        {
            foreach (var member in ns.GetTypeMembers())
            {
                var hit = SearchType(member);
                if (hit is not null) { return hit; }
            }
            foreach (var childNs in ns.GetNamespaceMembers())
            {
                var hit = SearchNamespace(childNs);
                if (hit is not null) { return hit; }
            }
            return null;
        }

        INamedTypeSymbol? SearchType(INamedTypeSymbol type)
        {
            if (string.Equals(CanonicalTypeUid(type), uid, StringComparison.Ordinal))
            {
                return type;
            }
            foreach (var nested in type.GetTypeMembers())
            {
                var hit = SearchType(nested);
                if (hit is not null) { return hit; }
            }
            return null;
        }

        return SearchNamespace(compilation.Assembly.GlobalNamespace);
    }

    public static bool IsPubliclyAccessibleMethod(IMethodSymbol method)
    {
        if (method.DeclaredAccessibility != Accessibility.Public)
        {
            return false;
        }

        for (var cur = method.ContainingType; cur is not null; cur = cur.ContainingType)
        {
            if (cur.DeclaredAccessibility != Accessibility.Public)
            {
                return false;
            }
        }

        return true;
    }

    public static bool MatchesTargetSymbol(ITypeSymbol? candidate, INamedTypeSymbol targetSymbol)
    {
        if (candidate is not INamedTypeSymbol named || named.TypeKind == TypeKind.Error)
        {
            return false;
        }
        return SymbolEqualityComparer.Default.Equals(named.OriginalDefinition, targetSymbol.OriginalDefinition);
    }

    public static bool InheritsFromTargetSymbol(INamedTypeSymbol type, INamedTypeSymbol targetSymbol)
    {
        for (var cur = type.BaseType; cur is not null; cur = cur.BaseType)
        {
            if (MatchesTargetSymbol(cur, targetSymbol))
            {
                return true;
            }
        }
        return false;
    }

    public static ConsumerApiCandidate BuildCandidateRecord(
        IMethodSymbol method,
        string methodIdentity,
        ConsumerApiProjectNode projNode,
        string sourceLocation,
        string relationshipScope,
        string relationshipKind,
        bool indirectUsageEligible,
        string? relatedSymbol,
        string evidence)
    {
        var declaringUid = method.ContainingType is not null ? CanonicalTypeUid(method.ContainingType) : string.Empty;
        var ns = method.ContainingNamespace is { IsGlobalNamespace: false }
            ? method.ContainingNamespace.ToDisplayString()
            : string.Empty;
        var totalParams = method.Parameters.Length;
        var hasParams = totalParams > 0 && method.Parameters[^1].IsParams;
        var minTotal = method.Parameters.Count(p => !p.IsOptional && !p.IsParams);
        var maxTotal = hasParams ? int.MaxValue : totalParams;

        var isExt = method.IsExtensionMethod && totalParams > 0;
        var minReceiver = isExt ? Math.Max(0, minTotal - 1) : minTotal;
        int maxReceiver;
        if (!isExt)
        {
            maxReceiver = maxTotal;
        }
        else
        {
            maxReceiver = hasParams ? int.MaxValue : Math.Max(0, totalParams - 1);
        }
        var extendedType = isExt ? method.Parameters[0].Type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat) : null;

        return new ConsumerApiCandidate(
            MethodIdentity: methodIdentity,
            DeclaringType: declaringUid,
            Namespace: ns,
            MethodName: method.Name,
            TypeParameterCount: method.Arity,
            MinTotalArgs: minTotal,
            MaxTotalArgs: maxTotal,
            MinReceiverCallArgs: minReceiver,
            MaxReceiverCallArgs: maxReceiver,
            IsExtensionMethod: isExt,
            ExtendedType: extendedType,
            OwningPackage: projNode.PackageId,
            OwningProject: projNode.RelPath,
            SourceLocation: sourceLocation,
            RelationshipScope: relationshipScope,
            RelationshipKind: relationshipKind,
            IndirectUsageEligible: indirectUsageEligible,
            RelatedSymbol: relatedSymbol,
            Evidence: evidence);
    }

    public static string ComputeConsumerApiCandidatesSha256(IReadOnlyList<ConsumerApiCandidate> candidates)
    {
        if (candidates.Count == 0)
        {
            return string.Empty;
        }

        var sb = new StringBuilder();
        foreach (var c in candidates.OrderBy(x => x.MethodIdentity, StringComparer.Ordinal))
        {
            sb.Append(c.MethodIdentity).Append('|')
              .Append(c.OwningPackage).Append('|')
              .Append(c.RelationshipScope).Append('|')
              .Append(c.RelationshipKind).Append('|')
              .Append(c.IndirectUsageEligible ? "1" : "0").Append('|')
              .Append(c.RelatedSymbol ?? string.Empty).Append('\n');
        }

        return ComputeSha256Hex(sb.ToString());
    }

    public static IEnumerable<string> ExtractImportedNamespacesFromCode(string code)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            yield break;
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var tree = CSharpSyntaxTree.ParseText(code);
        foreach (var u in tree.GetCompilationUnitRoot().DescendantNodes().OfType<UsingDirectiveSyntax>())
        {
            if (u.Alias is not null) { continue; }
            var name = u.Name?.ToString();
            if (string.IsNullOrWhiteSpace(name)) { continue; }
            if (u.StaticKeyword.IsKind(SyntaxKind.StaticKeyword))
            {
                var dot = name.LastIndexOf('.');
                if (dot > 0)
                {
                    var ns = name[..dot];
                    if (seen.Add(ns)) { yield return ns; }
                }
            }
            else if (seen.Add(name))
            {
                yield return name;
            }
        }
    }
}
