using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxApiNaming;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxConsumerApiSymbols;

namespace Codebelt.Agentic.Cli.DotnetDocfxDigest;

internal static class DocfxConsumerApiInvocationAnalyzer
{
    public static Func<ApiTargetInfo, List<string>, bool>? CreateIndirectConsumerApiMatcher(
        ConsumerApiDiscoverySession? consumerApiSession)
    {
        if (consumerApiSession is null)
        {
            return null;
        }

        return (target, codeBlocks) =>
        {
            var discovery = consumerApiSession.DiscoverForTarget(target);
            return discovery.HasDirectEligible &&
                   MatchInvokedConsumerApiCandidates(discovery, codeBlocks, directEligibleOnly: true).Count > 0;
        };
    }

    public static HashSet<string> MatchInvokedConsumerApiCandidates(
        TargetConsumerApiDiscovery discovery,
        IReadOnlyList<string> codeBlocks,
        bool directEligibleOnly)
    {
        var matched = new HashSet<string>(StringComparer.Ordinal);
        var pool = directEligibleOnly
            ? discovery.Candidates.Where(c => c.IndirectUsageEligible).ToList()
            : discovery.Candidates;
        if (pool.Count == 0 || discovery.Compilation is null || codeBlocks.Count == 0)
        {
            return matched;
        }

        var byIdentity = pool.ToDictionary(c => c.MethodIdentity, StringComparer.Ordinal);
        var byMethodName = pool.GroupBy(c => c.MethodName, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);

        foreach (var rawCode in codeBlocks)
        {
            if (string.IsNullOrWhiteSpace(rawCode))
            {
                continue;
            }

            var tree = CSharpSyntaxTree.ParseText(rawCode, path: "__docfx_example__.cs");
            var root = tree.GetCompilationUnitRoot();
            var hasTopLevelOrMain = root.Members.OfType<GlobalStatementSyntax>().Any() ||
                                    root.DescendantNodes().OfType<MethodDeclarationSyntax>()
                                        .Any(m => m.Identifier.ValueText == "Main" &&
                                                  m.Modifiers.Any(mod => mod.IsKind(SyntaxKind.StaticKeyword)));
            var exampleCompilation = discovery.Compilation
                .WithOptions(discovery.Compilation.Options.WithOutputKind(
                    hasTopLevelOrMain ? OutputKind.ConsoleApplication : OutputKind.DynamicallyLinkedLibrary))
                .AddSyntaxTrees(tree);
            var model = exampleCompilation.GetSemanticModel(tree);

            var reachableInvocations = CollectReachableInvocations(root, model, hasTopLevelOrMain);
            if (reachableInvocations.Count == 0)
            {
                continue;
            }

            var importedNamespaces = new HashSet<string>(StringComparer.Ordinal);
            var staticImportedTypes = new HashSet<string>(StringComparer.Ordinal);
            foreach (var u in root.DescendantNodes().OfType<UsingDirectiveSyntax>())
            {
                if (u.Alias is not null) { continue; }
                var name = u.Name?.ToString();
                if (string.IsNullOrWhiteSpace(name)) { continue; }
                if (u.StaticKeyword.IsKind(SyntaxKind.StaticKeyword))
                {
                    staticImportedTypes.Add(name);
                }
                else
                {
                    importedNamespaces.Add(name);
                }
            }
            foreach (var nsDecl in root.DescendantNodes().OfType<BaseNamespaceDeclarationSyntax>())
            {
                var cur = nsDecl.Name.ToString();
                while (!string.IsNullOrEmpty(cur))
                {
                    importedNamespaces.Add(cur);
                    var dot = cur.LastIndexOf('.');
                    cur = dot > 0 ? cur[..dot] : string.Empty;
                }
            }

            var localMethodNames = new HashSet<string>(
                root.DescendantNodes().OfType<MethodDeclarationSyntax>().Select(m => m.Identifier.ValueText)
                    .Concat(root.DescendantNodes().OfType<LocalFunctionStatementSyntax>().Select(f => f.Identifier.ValueText)),
                StringComparer.Ordinal);
            var localTypeNames = new HashSet<string>(
                root.DescendantNodes().OfType<BaseTypeDeclarationSyntax>().Select(t => t.Identifier.ValueText),
                StringComparer.Ordinal);

            foreach (var inv in reachableInvocations)
            {
                var invName = inv.Expression switch
                {
                    MemberAccessExpressionSyntax ma => ma.Name.Identifier.ValueText,
                    SimpleNameSyntax sn => sn.Identifier.ValueText,
                    _ => null
                };
                if (string.IsNullOrEmpty(invName) || !byMethodName.TryGetValue(invName, out var nameCandidates))
                {
                    continue;
                }

                ConsumerApiCandidate? hit = null;
                var symInfo = model.GetSymbolInfo(inv);

                // 1. Authoritative Roslyn symbol resolution path.
                if (symInfo.Symbol is IMethodSymbol resolvedMethod)
                {
                    var canon = CanonicalMethodIdentity(resolvedMethod);
                    if (byIdentity.TryGetValue(canon, out var exactCandidate))
                    {
                        hit = exactCandidate;
                    }
                    else
                    {
                        // Roslyn bound this invocation to a DIFFERENT concrete method (e.g., an unrelated
                        // same-name extension, a related-only ServiceCollectionExtensions method, or a local helper).
                        continue;
                    }
                }
                else if (symInfo.CandidateSymbols.Length > 0)
                {
                    var argCount = inv.ArgumentList.Arguments.Count;
                    var matchingSymbols = symInfo.CandidateSymbols.OfType<IMethodSymbol>()
                        .Where(m =>
                        {
                            var id = CanonicalMethodIdentity(m);
                            if (!byIdentity.TryGetValue(id, out var c)) { return false; }
                            var isReceiverStyle = inv.Expression is MemberAccessExpressionSyntax ma &&
                                                  model.GetSymbolInfo(ma.Expression).Symbol is not INamedTypeSymbol;
                            var minArgs = isReceiverStyle && c.IsExtensionMethod ? c.MinReceiverCallArgs : c.MinTotalArgs;
                            var maxArgs = isReceiverStyle && c.IsExtensionMethod ? c.MaxReceiverCallArgs : c.MaxTotalArgs;
                            return argCount >= minArgs && argCount <= maxArgs;
                        })
                        .Select(m => byIdentity[CanonicalMethodIdentity(m)])
                        .Distinct()
                        .ToList();
                    var competingNonCandidate = symInfo.CandidateSymbols.OfType<IMethodSymbol>()
                        .Any(m => !byIdentity.ContainsKey(CanonicalMethodIdentity(m)));
                    if (matchingSymbols.Count == 1 && !competingNonCandidate)
                    {
                        hit = matchingSymbols[0];
                    }
                }
                else
                {
                    // 2. Strict fallback ONLY when an external unreferenced NuGet receiver type prevented full binding.
                    hit = TryStrictUnresolvedInvocationFallback(
                        inv, model, nameCandidates, importedNamespaces, staticImportedTypes,
                        localMethodNames, localTypeNames, discovery.Candidates);
                }

                if (hit is null)
                {
                    continue;
                }

                if (IsUnusedConsumerApiInvocation(inv, hit, model, root) || IsInUnreachableStatement(inv, model))
                {
                    continue;
                }

                matched.Add(hit.MethodIdentity);
            }
        }

        return matched;
    }

    public static bool IsInUnreachableStatement(InvocationExpressionSyntax invocation, SemanticModel model) =>
        invocation.FirstAncestorOrSelf<StatementSyntax>() is { } statement &&
        model.AnalyzeControlFlow(statement) is { Succeeded: true, StartPointIsReachable: false };

    public static ExpressionSyntax? FindExecutedCallback(IInvocationOperation call)
    {
        var method = (call.TargetMethod.ReducedFrom ?? call.TargetMethod).OriginalDefinition;
        if (method is { Name: "AddControllers", ContainingAssembly.Identity.Name: "Microsoft.AspNetCore.Mvc" } &&
            CanonicalMethodIdentity(method) ==
                "Microsoft.Extensions.DependencyInjection.MvcServiceCollectionExtensions.AddControllers(" +
                "Microsoft.Extensions.DependencyInjection.IServiceCollection, System.Action<Microsoft.AspNetCore.Mvc.MvcOptions>)")
        {
            // Preserve the existing contract for the callback registered with the MVC options pipeline.
            return FindArgument(call, "configure")?.Syntax as ExpressionSyntax;
        }

        // Enumerable.Select only executes its selector when the sequence is consumed. Limit this
        // inference to a direct source passed to a materializer with a known enumeration contract.
        // https://source.dot.net/System.Linq/System/Linq/Select.cs.html
        // https://source.dot.net/System.Linq/System/Linq/ToCollection.cs.html
        if (IsEnumerableMethod(method, "ToArray") &&
            FindArgument(call, "source") is IInvocationOperation projection &&
            IsEnumerableMethod(projection.TargetMethod, "Select"))
        {
            return FindArgument(projection, "selector")?.Syntax as ExpressionSyntax;
        }

        return null;

        static IOperation? FindArgument(IInvocationOperation invocation, string parameter) =>
            invocation.Arguments.FirstOrDefault(argument => argument.Parameter?.Name == parameter)?.Value;

        static bool IsEnumerableMethod(IMethodSymbol method, string name) =>
            method.Name == name && method.ContainingAssembly.Identity.Name == "System.Linq" &&
            method.ContainingType.ToDisplayString() == "System.Linq.Enumerable";
    }

    public static List<InvocationExpressionSyntax> CollectReachableInvocations(
        CompilationUnitSyntax root,
        SemanticModel model,
        bool hasTopLevelOrMain)
    {
        var invocations = new List<InvocationExpressionSyntax>();
        var visitedNodes = new HashSet<SyntaxNode>();
        var localMethodsBySymbol = new Dictionary<IMethodSymbol, SyntaxNode>(SymbolEqualityComparer.Default);
        var localMethodsByName = new Dictionary<string, List<SyntaxNode>>(StringComparer.Ordinal);
        var delegateBodies = new Dictionary<ILocalSymbol, AnonymousFunctionExpressionSyntax?>(SymbolEqualityComparer.Default);

        static ExpressionSyntax UnwrapDelegate(ExpressionSyntax expression)
        {
            while (true)
            {
                switch (expression)
                {
                    case ParenthesizedExpressionSyntax parens: expression = parens.Expression; break;
                    case CastExpressionSyntax cast: expression = cast.Expression; break;
                    default: return expression;
                }
            }
        }

        AnonymousFunctionExpressionSyntax? ResolveDelegateBody(ExpressionSyntax expression)
        {
            expression = UnwrapDelegate(expression);
            if (expression is AnonymousFunctionExpressionSyntax anonymous)
            {
                return anonymous;
            }
            if (model.GetSymbolInfo(expression).Symbol is not ILocalSymbol local)
            {
                return null;
            }
            if (!delegateBodies.TryGetValue(local, out var body))
            {
                body = local.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is
                    VariableDeclaratorSyntax { Initializer.Value: { } value }
                    ? UnwrapDelegate(value) as AnonymousFunctionExpressionSyntax : null;
                if (body is not null && root.DescendantNodes().OfType<IdentifierNameSyntax>().Any(id =>
                        id.Identifier.ValueText == local.Name &&
                        id.Ancestors().TakeWhile(n => n is not StatementSyntax).Any(n =>
                            n is AssignmentExpressionSyntax assignment && assignment.Left.Span.Contains(id.Span) ||
                            n is ArgumentSyntax argument && !argument.RefKindKeyword.IsKind(SyntaxKind.None) ||
                            n is RefExpressionSyntax) &&
                        SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(id).Symbol, local)))
                {
                    body = null;
                }
                delegateBodies.Add(local, body);
            }
            return body;
        }

        void RegisterCallable(SyntaxNode node, string name)
        {
            if (model.GetDeclaredSymbol(node) is IMethodSymbol sym)
            {
                localMethodsBySymbol.TryAdd(sym.OriginalDefinition, node);
            }
            if (!localMethodsByName.TryGetValue(name, out var list))
            {
                list = new List<SyntaxNode>();
                localMethodsByName[name] = list;
            }
            list.Add(node);
        }

        foreach (var m in root.DescendantNodes().OfType<MethodDeclarationSyntax>())
        {
            RegisterCallable(m, m.Identifier.ValueText);
        }
        foreach (var lf in root.DescendantNodes().OfType<LocalFunctionStatementSyntax>())
        {
            RegisterCallable(lf, lf.Identifier.ValueText);
        }

        var queue = new Queue<SyntaxNode>();
        void EnqueueNode(SyntaxNode? node)
        {
            if (node is not null && visitedNodes.Add(node))
            {
                queue.Enqueue(node);
            }
        }

        if (hasTopLevelOrMain)
        {
            foreach (var gs in root.Members.OfType<GlobalStatementSyntax>())
            {
                if (gs.Statement is LocalFunctionStatementSyntax) { continue; }
                EnqueueNode(gs);
            }

            foreach (var m in root.DescendantNodes().OfType<MethodDeclarationSyntax>())
            {
                var isEntry = m.Identifier.ValueText == "Main" && m.Modifiers.Any(mod => mod.IsKind(SyntaxKind.StaticKeyword));
                var isFrameworkEntry = m.AttributeLists.SelectMany(al => al.Attributes).Any(a =>
                    a.Name.GetLastToken().ValueText is "Fact" or "Theory" or "FactAttribute" or "TheoryAttribute" or
                        "HttpGet" or "HttpPost" or "HttpPut" or "HttpDelete" or "HttpPatch" or "Route") ||
                    m.Identifier.ValueText is "Invoke" or "InvokeAsync" or "OnActionExecuting" or "OnActionExecuted" or
                        "Configure" or "ConfigureServices";
                if (isEntry || isFrameworkEntry)
                {
                    EnqueueNode(m);
                }
            }
        }
        else
        {
            foreach (var m in root.DescendantNodes().OfType<BaseMethodDeclarationSyntax>())
            {
                if (m.Modifiers.Any(mod => mod.IsKind(SyntaxKind.PrivateKeyword))) { continue; }
                EnqueueNode(m);
            }
            foreach (var p in root.DescendantNodes().OfType<PropertyDeclarationSyntax>())
            {
                if (p.Modifiers.Any(mod => mod.IsKind(SyntaxKind.PrivateKeyword))) { continue; }
                EnqueueNode(p);
            }
        }

        void WalkExecutable(SyntaxNode node)
        {
            foreach (var child in node.ChildNodes())
            {
                if (child is LocalFunctionStatementSyntax or AnonymousFunctionExpressionSyntax)
                {
                    // Callable bodies are queued when a reachable invocation uses them.
                    continue;
                }

                if (child is IfStatementSyntax ifStmt)
                {
                    var constVal = model.GetConstantValue(ifStmt.Condition);
                    if (constVal.HasValue && constVal.Value is bool b)
                    {
                        if (b) { WalkExecutable(ifStmt.Statement); }
                        else if (ifStmt.Else is not null) { WalkExecutable(ifStmt.Else.Statement); }
                        continue;
                    }
                }
                else if (child is WhileStatementSyntax whileStmt)
                {
                    var constVal = model.GetConstantValue(whileStmt.Condition);
                    if (constVal.HasValue && constVal.Value is bool b && !b)
                    {
                        continue;
                    }
                }

                if (child is InvocationExpressionSyntax inv)
                {
                    if (IsInUnreachableStatement(inv, model))
                    {
                        continue;
                    }

                    invocations.Add(inv);
                    var callee = model.GetSymbolInfo(inv).Symbol as IMethodSymbol;
                    if (callee is not null && localMethodsBySymbol.TryGetValue(callee.OriginalDefinition, out var targetNode))
                    {
                        EnqueueNode(targetNode);
                    }
                    else if (callee?.MethodKind == MethodKind.DelegateInvoke)
                    {
                        var receiver = UnwrapDelegate(inv.Expression);
                        EnqueueNode(ResolveDelegateBody(receiver is MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Invoke" } access
                            ? access.Expression : receiver));
                    }
                    else if (callee is null)
                    {
                        var invName = inv.Expression switch
                        {
                            MemberAccessExpressionSyntax ma => ma.Name.Identifier.ValueText,
                            SimpleNameSyntax sn => sn.Identifier.ValueText,
                            _ => null
                        };
                        if (!string.IsNullOrEmpty(invName) && localMethodsByName.TryGetValue(invName, out var fallbackNodes))
                        {
                            foreach (var fn in fallbackNodes)
                            {
                                EnqueueNode(fn);
                            }
                        }
                    }
                    else if (model.GetOperation(inv) is IInvocationOperation call &&
                             FindExecutedCallback(call) is { } callback)
                    {
                        EnqueueNode(ResolveDelegateBody(callback));
                    }
                }

                WalkExecutable(child);
            }
        }

        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            WalkExecutable(current);
        }

        return invocations;
    }

    public static ConsumerApiCandidate? TryStrictUnresolvedInvocationFallback(
        InvocationExpressionSyntax inv,
        SemanticModel model,
        List<ConsumerApiCandidate> nameCandidates,
        HashSet<string> importedNamespaces,
        HashSet<string> staticImportedTypes,
        HashSet<string> localMethodNames,
        HashSet<string> localTypeNames,
        List<ConsumerApiCandidate> allTargetCandidates)
    {
        var argCount = inv.ArgumentList.Arguments.Count;
        var explicitTypeArgs = inv.Expression switch
        {
            MemberAccessExpressionSyntax ma when ma.Name is GenericNameSyntax g => g.TypeArgumentList.Arguments.Count,
            GenericNameSyntax g => g.TypeArgumentList.Arguments.Count,
            _ => (int?)null
        };

        var matches = new List<ConsumerApiCandidate>();
        foreach (var cand in nameCandidates)
        {
            if (explicitTypeArgs.HasValue && explicitTypeArgs.Value != cand.TypeParameterCount)
            {
                continue;
            }
            if (!explicitTypeArgs.HasValue && cand.TypeParameterCount > 0 && cand.MaxTotalArgs == 0)
            {
                continue;
            }

            var declaringSimple = SimpleNameFromUid(cand.DeclaringType);
            if (inv.Expression is MemberAccessExpressionSyntax ma)
            {
                var leftText = ma.Expression.ToString().Replace("global::", string.Empty, StringComparison.Ordinal);
                var leftType = model.GetTypeInfo(ma.Expression).Type;

                // Only an unresolved (error-typed) qualifier can stand for an unreferenced external receiver or type.
                // A real type contradicts the candidate, and a typeless qualifier (namespace, method group, lambda,
                // null literal) is never a receiver.
                if (leftType is not { TypeKind: TypeKind.Error })
                {
                    continue;
                }

                var isStaticTypeQualifier =
                    string.Equals(leftText, cand.DeclaringType, StringComparison.Ordinal) ||
                    (string.Equals(leftText, declaringSimple, StringComparison.Ordinal) &&
                     importedNamespaces.Contains(cand.Namespace) &&
                     !localTypeNames.Contains(declaringSimple));

                if (isStaticTypeQualifier)
                {
                    if (argCount >= cand.MinTotalArgs && argCount <= cand.MaxTotalArgs)
                    {
                        matches.Add(cand);
                    }
                }
                else if (cand.IsExtensionMethod)
                {
                    var inScope = importedNamespaces.Contains(cand.Namespace) ||
                                  staticImportedTypes.Contains(cand.DeclaringType);
                    if (!inScope || argCount < cand.MinReceiverCallArgs || argCount > cand.MaxReceiverCallArgs)
                    {
                        continue;
                    }

                    // If another non-eligible candidate with the same method name and compatible arity is ALSO in scope,
                    // refuse to guess without semantic receiver binding.
                    var competingInScope = allTargetCandidates.Any(other =>
                        !other.IndirectUsageEligible &&
                        string.Equals(other.MethodName, cand.MethodName, StringComparison.Ordinal) &&
                        other.IsExtensionMethod &&
                        (importedNamespaces.Contains(other.Namespace) || staticImportedTypes.Contains(other.DeclaringType)) &&
                        argCount >= other.MinReceiverCallArgs && argCount <= other.MaxReceiverCallArgs);
                    if (competingInScope)
                    {
                        continue;
                    }

                    matches.Add(cand);
                }
            }
            else if (inv.Expression is SimpleNameSyntax)
            {
                if (localMethodNames.Contains(cand.MethodName))
                {
                    continue;
                }
                if (staticImportedTypes.Contains(cand.DeclaringType) &&
                    argCount >= cand.MinTotalArgs && argCount <= cand.MaxTotalArgs)
                {
                    matches.Add(cand);
                }
            }
        }

        return matches.Count == 1 ? matches[0] : null;
    }

    public static bool IsUnusedConsumerApiInvocation(
        InvocationExpressionSyntax inv,
        ConsumerApiCandidate candidate,
        SemanticModel model,
        CompilationUnitSyntax root)
    {
        // Registrations and configurations mutate the target builder/collection as their primary effect.
        if (candidate.RelationshipKind is "registers" or "configures")
        {
            return false;
        }

        // Unwrap await / parenthesized expressions.
        SyntaxNode parent = inv.Parent!;
        while (parent is ParenthesizedExpressionSyntax or AwaitExpressionSyntax)
        {
            parent = parent.Parent!;
        }

        // A statement or void callback body discards the invocation result.
        if (parent is ExpressionStatementSyntax ||
            parent is AnonymousFunctionExpressionSyntax anonymous &&
            model.GetOperation(anonymous) is IAnonymousFunctionOperation { Symbol.ReturnsVoid: true })
        {
            return true;
        }

        if (parent is AssignmentExpressionSyntax assign &&
            assign.Left is IdentifierNameSyntax { Identifier.ValueText: "_" })
        {
            return true;
        }

        // Local variable assigned from factory (`var w = WidgetFactory.Create();`) must actually be used afterward.
        if (parent is EqualsValueClauseSyntax { Parent: VariableDeclaratorSyntax decl })
        {
            var localSym = model.GetDeclaredSymbol(decl);
            var scopeNode = decl.Ancestors().FirstOrDefault(a =>
                a is BlockSyntax or BaseMethodDeclarationSyntax or LocalFunctionStatementSyntax or CompilationUnitSyntax) ?? root;
            var used = false;
            foreach (var id in scopeNode.DescendantNodes().OfType<IdentifierNameSyntax>())
            {
                if (id.SpanStart <= decl.Span.End)
                {
                    continue;
                }
                if (id.Identifier.ValueText != decl.Identifier.ValueText)
                {
                    continue;
                }
                if (localSym is not null)
                {
                    var refSym = model.GetSymbolInfo(id).Symbol;
                    if (refSym is null || SymbolEqualityComparer.Default.Equals(refSym, localSym))
                    {
                        used = true;
                        break;
                    }
                }
                else
                {
                    used = true;
                    break;
                }
            }

            if (!used)
            {
                return true;
            }
        }

        return false;
    }
}
