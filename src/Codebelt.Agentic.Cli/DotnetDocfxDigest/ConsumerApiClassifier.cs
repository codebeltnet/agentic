using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxConsumerApiSymbols;

namespace Codebelt.Agentic.Cli.DotnetDocfxDigest;

internal static class DocfxConsumerApiClassifier
{
    public static readonly HashSet<string> HostParameterizedTypes = new(StringComparer.Ordinal)
    {
        "IServiceCollection", "IApplicationBuilder", "IEndpointRouteBuilder", "IHostBuilder",
        "IWebHostBuilder", "WebApplicationBuilder", "HostApplicationBuilder", "HttpContext",
        "MvcOptions", "IConfiguration", "ILoggingBuilder", "WebApplication", "IHost",
        "IServiceProvider", "IMvcBuilder", "IRouteBuilder", "IWebHostEnvironment",
        "IHostEnvironment", "WebHostBuilderContext", "HostBuilderContext", "IMiddleware",
        "RequestDelegate", "IApplicationLifetime", "IHostApplicationLifetime", "IHttpClientBuilder"
    };

    private static readonly string[] RegistrationCompositionPrefixes =
    [
        "Add", "TryAdd", "Use", "Register", "Map", "With", "Decorate", "Replace", "Bind",
        "Enable", "Activate", "Set", "Append", "Insert", "Include", "Configure", "PostConfigure", "TryConfigure"
    ];

    private static readonly string[] IgnoredGenericCompositionMethods =
    [
        "CreateLogger", "GetLogger", "OfType", "Cast", "IsAssignableFrom", "GetType", "ReferenceEquals", "Equals", "Default", "Empty"
    ];

    public static bool IsPlaceholderOrThrowOnlyMethodBody(MethodDeclarationSyntax methodSyntax)
    {
        if (methodSyntax.ExpressionBody is { Expression: var expr })
        {
            if (expr is ThrowExpressionSyntax) { return true; }
            var exprText = expr.ToString().Trim();
            if (exprText is "default" or "default!" or "null" or "null!") { return true; }
            return false;
        }

        if (methodSyntax.Body is { Statements: var stmts })
        {
            if (stmts.Count == 0) { return true; }
            if (stmts.Count == 1)
            {
                if (stmts[0] is ThrowStatementSyntax) { return true; }
                if (stmts[0] is ReturnStatementSyntax ret && ret.Expression is not null)
                {
                    var text = ret.Expression.ToString().Trim();
                    if (text is "default" or "default!" or "null" or "null!") { return true; }
                }
            }
        }

        return false;
    }

    public static bool IsRegistrationOrCompositionVerb(string methodName)
    {
        if (IgnoredGenericCompositionMethods.Contains(methodName, StringComparer.Ordinal))
        {
            return false;
        }
        return RegistrationCompositionPrefixes.Any(p => methodName.StartsWith(p, StringComparison.Ordinal));
    }

    public static bool IsConfigurationOrBuilderMethod(IMethodSymbol method)
    {
        if (IsRegistrationOrCompositionVerb(method.Name) ||
            method.Name.StartsWith("Create", StringComparison.Ordinal) ||
            method.Name.StartsWith("Build", StringComparison.Ordinal) ||
            method.Name.StartsWith("Setup", StringComparison.Ordinal))
        {
            return true;
        }

        if (method.IsExtensionMethod && method.Parameters.Length > 0)
        {
            var receiverName = method.Parameters[0].Type.Name;
            if (HostParameterizedTypes.Contains(receiverName) ||
                receiverName.EndsWith("Builder", StringComparison.Ordinal) ||
                receiverName.EndsWith("Collection", StringComparison.Ordinal) ||
                receiverName.EndsWith("Options", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    public static string CompactSyntaxSnippet(SyntaxNode node, int maxLength = 96)
    {
        var single = Regex.Replace(node.ToString().Trim(), @"\s+", " ", RegexOptions.None, TimeSpan.FromSeconds(5));
        return single.Length <= maxLength ? single : single[..maxLength] + "...";
    }

    public static MethodRelationshipHit? AnalyzeMethodDirectRelationship(
        MethodDeclarationSyntax methodSyntax,
        IMethodSymbol methodSymbol,
        SemanticModel model,
        INamedTypeSymbol targetSymbol)
    {
        if (methodSymbol.ContainingType is not null &&
            SymbolEqualityComparer.Default.Equals(methodSymbol.ContainingType.OriginalDefinition, targetSymbol.OriginalDefinition))
        {
            return null;
        }

        // Exclude extension methods extending the target type itself (caller already holds an instance of target).
        if (methodSymbol.IsExtensionMethod &&
            methodSymbol.Parameters.Length > 0 &&
            MatchesTargetSymbol(methodSymbol.Parameters[0].Type, targetSymbol))
        {
            return null;
        }

        if (IsPlaceholderOrThrowOnlyMethodBody(methodSyntax))
        {
            return null;
        }

        SyntaxNode bodyRoot = (SyntaxNode?)methodSyntax.Body ?? methodSyntax.ExpressionBody!;
        MethodRelationshipHit? best = null;
        void Record(string kind, string evidence, int priority)
        {
            if (best is null || priority < best.Priority)
            {
                best = new MethodRelationshipHit(kind, evidence, priority);
            }
        }

        // 1. Inspect invocations for registration / configuration / composition of targetSymbol.
        foreach (var inv in bodyRoot.DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            var invName = inv.Expression switch
            {
                MemberAccessExpressionSyntax ma => ma.Name.Identifier.ValueText,
                SimpleNameSyntax sn => sn.Identifier.ValueText,
                _ => null
            };
            if (string.IsNullOrEmpty(invName) || invName == "nameof")
            {
                continue;
            }

            if (IsRegistrationOrCompositionVerb(invName))
            {
                // Generic type argument in registration/configuration call (e.g., filters.Add<ServerTimingFilter>(),
                // services.TryAddScoped<IServerTiming, T>(), app.UseMiddleware<ServerTimingMiddleware>()).
                GenericNameSyntax? genericName = inv.Expression switch
                {
                    MemberAccessExpressionSyntax ma when ma.Name is GenericNameSyntax g => g,
                    GenericNameSyntax g => g,
                    _ => null
                };
                if (genericName is not null)
                {
                    foreach (var typeArg in genericName.TypeArgumentList.Arguments)
                    {
                        if (MatchesTargetSymbol(model.GetTypeInfo(typeArg).Type, targetSymbol))
                        {
                            var isConfigVerb = invName.StartsWith("Configure", StringComparison.Ordinal) ||
                                               invName.StartsWith("PostConfigure", StringComparison.Ordinal) ||
                                               invName.StartsWith("TryConfigure", StringComparison.Ordinal);
                            Record(isConfigVerb ? "configures" : "registers", $"invokes {CompactSyntaxSnippet(inv)}", isConfigVerb ? 3 : 1);
                        }
                    }
                }

                // Direct arguments: typeof(T), new T(...), or descriptor/filter-attribute with typeof(T).
                foreach (var arg in inv.ArgumentList.Arguments)
                {
                    if (arg.Expression is TypeOfExpressionSyntax typeofExpr &&
                        MatchesTargetSymbol(model.GetTypeInfo(typeofExpr.Type).Type, targetSymbol))
                    {
                        Record("registers", $"invokes {CompactSyntaxSnippet(inv)}", 1);
                    }
                    else if (arg.Expression is BaseObjectCreationExpressionSyntax creation)
                    {
                        var createdType = model.GetTypeInfo(creation).Type;
                        if (MatchesTargetSymbol(createdType, targetSymbol))
                        {
                            Record("registers", $"registers new {targetSymbol.Name}(...) via {invName}", 1);
                        }
                        else if (createdType is INamedTypeSymbol descType &&
                                 (descType.Name.EndsWith("Descriptor", StringComparison.Ordinal) ||
                                  descType.Name.EndsWith("FilterAttribute", StringComparison.Ordinal) ||
                                  descType.Name.EndsWith("Registration", StringComparison.Ordinal)) &&
                                 creation.ArgumentList is not null &&
                                 creation.ArgumentList.Arguments.Any(a =>
                                     a.Expression is TypeOfExpressionSyntax tOf &&
                                     MatchesTargetSymbol(model.GetTypeInfo(tOf.Type).Type, targetSymbol)))
                        {
                            Record("registers", $"registers {targetSymbol.Name} via {CompactSyntaxSnippet(creation)}", 1);
                        }
                    }
                }
            }
        }

        // 2. Inspect object creation expressions constructing targetSymbol (outside throw statements/expressions).
        foreach (var creation in bodyRoot.DescendantNodes().OfType<BaseObjectCreationExpressionSyntax>())
        {
            if (creation.Ancestors().Any(a => a is ThrowStatementSyntax or ThrowExpressionSyntax))
            {
                continue;
            }

            if (MatchesTargetSymbol(model.GetTypeInfo(creation).Type, targetSymbol))
            {
                Record("constructs", $"constructs new {targetSymbol.Name}(...)", 2);
                break;
            }
        }

        // 3. Inspect configuration delegate parameters (Action<T> / Action<..., T>).
        if (IsConfigurationOrBuilderMethod(methodSymbol))
        {
            foreach (var param in methodSymbol.Parameters)
            {
                if (param.Type is INamedTypeSymbol pNamed &&
                    pNamed.Name == "Action" &&
                    pNamed.IsGenericType &&
                    pNamed.TypeArguments.Any(ta => MatchesTargetSymbol(ta, targetSymbol)))
                {
                    Record("configures", $"configures {targetSymbol.Name} via {param.Type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)} {param.Name}", 3);
                    break;
                }
            }
        }

        // 4. Inspect return type (T, Task<T>, ValueTask<T>).
        //    Exclude non-static fluent instance methods declared on a subtype/implementation of targetSymbol
        //    (e.g., `ServerTiming.AddServerTiming(...)` returning `this` as `IServerTiming`).
        var isInstanceMethodOnTargetSubtype = !methodSymbol.IsStatic &&
            methodSymbol.ContainingType is not null &&
            (methodSymbol.ContainingType.AllInterfaces.Any(i => MatchesTargetSymbol(i, targetSymbol)) ||
             InheritsFromTargetSymbol(methodSymbol.ContainingType, targetSymbol));
        if (!isInstanceMethodOnTargetSubtype)
        {
            ITypeSymbol? returnType = methodSymbol.ReturnType;
            if (returnType is INamedTypeSymbol retNamed &&
                retNamed.IsGenericType &&
                retNamed.TypeArguments.Length == 1 &&
                retNamed.Name is "Task" or "ValueTask")
            {
                returnType = retNamed.TypeArguments[0];
            }
            if (MatchesTargetSymbol(returnType, targetSymbol))
            {
                Record("returns", $"returns {targetSymbol.Name}", 4);
            }
        }

        return best;
    }

    public static Dictionary<string, MethodRelationshipHit> ComputeMethodHitsForSymbol(
        List<(MethodDeclarationSyntax Syntax, IMethodSymbol Symbol, SemanticModel Model, ConsumerApiProjectNode Project, SyntaxTree Tree)> methods,
        INamedTypeSymbol targetSymbol,
        HashSet<string> allowedProjects)
    {
        var hits = new Dictionary<string, MethodRelationshipHit>(StringComparer.Ordinal);
        var byIdentity = new Dictionary<string, (MethodDeclarationSyntax Syntax, IMethodSymbol Symbol, SemanticModel Model, ConsumerApiProjectNode Project)>(StringComparer.Ordinal);

        // Pass 1: direct evidence within each method's own signature/body.
        foreach (var item in methods)
        {
            if (!allowedProjects.Contains(item.Project.FullPath))
            {
                continue;
            }

            var id = CanonicalMethodIdentity(item.Symbol);
            byIdentity.TryAdd(id, (item.Syntax, item.Symbol, item.Model, item.Project));
            var hit = AnalyzeMethodDirectRelationship(item.Syntax, item.Symbol, item.Model, targetSymbol);
            if (hit is not null && (!hits.TryGetValue(id, out var existing) || hit.Priority < existing.Priority))
            {
                hits[id] = hit;
            }
        }

        // Pass 2: bounded intra-compilation delegation propagation (depth <= 3).
        for (var depth = 0; depth < 3; depth++)
        {
            var addedAny = false;
            foreach (var (id, item) in byIdentity)
            {
                if (hits.ContainsKey(id))
                {
                    continue;
                }
                if (item.Symbol.ContainingType is not null &&
                    SymbolEqualityComparer.Default.Equals(item.Symbol.ContainingType.OriginalDefinition, targetSymbol.OriginalDefinition))
                {
                    continue;
                }
                if (item.Symbol.IsExtensionMethod &&
                    item.Symbol.Parameters.Length > 0 &&
                    MatchesTargetSymbol(item.Symbol.Parameters[0].Type, targetSymbol))
                {
                    continue;
                }
                if (IsPlaceholderOrThrowOnlyMethodBody(item.Syntax))
                {
                    continue;
                }

                SyntaxNode bodyRoot = (SyntaxNode?)item.Syntax.Body ?? item.Syntax.ExpressionBody!;
                foreach (var inv in bodyRoot.DescendantNodes().OfType<InvocationExpressionSyntax>())
                {
                    var symInfo = item.Model.GetSymbolInfo(inv);
                    IMethodSymbol? callee = symInfo.Symbol as IMethodSymbol;
                    if (callee is null && symInfo.CandidateSymbols.Length > 0)
                    {
                        callee = symInfo.CandidateSymbols.OfType<IMethodSymbol>()
                            .FirstOrDefault(c => hits.ContainsKey(CanonicalMethodIdentity(c)));
                    }

                    // Fallback for intra-class helper call when receiver is an external error type.
                    if (callee is null && item.Symbol.ContainingType is not null)
                    {
                        var invName = inv.Expression switch
                        {
                            MemberAccessExpressionSyntax ma => ma.Name.Identifier.ValueText,
                            SimpleNameSyntax sn => sn.Identifier.ValueText,
                            _ => null
                        };
                        if (!string.IsNullOrEmpty(invName))
                        {
                            callee = item.Symbol.ContainingType.GetMembers(invName)
                                .OfType<IMethodSymbol>()
                                .FirstOrDefault(c => hits.ContainsKey(CanonicalMethodIdentity(c)) &&
                                                     !string.Equals(CanonicalMethodIdentity(c), id, StringComparison.Ordinal));
                        }
                    }

                    if (callee is null) { continue; }
                    var calleeId = CanonicalMethodIdentity(callee);
                    if (string.Equals(calleeId, id, StringComparison.Ordinal)) { continue; }
                    if (hits.TryGetValue(calleeId, out var calleeHit))
                    {
                        var calleeShort = callee.ContainingType is not null
                            ? $"{callee.ContainingType.Name}.{callee.Name}"
                            : callee.Name;
                        hits[id] = new MethodRelationshipHit(
                            calleeHit.Kind,
                            $"delegates to {calleeShort} ({calleeHit.Evidence})",
                            calleeHit.Priority + 1);
                        addedAny = true;
                        break;
                    }
                }
            }

            if (!addedAny)
            {
                break;
            }
        }

        return hits;
    }
}
