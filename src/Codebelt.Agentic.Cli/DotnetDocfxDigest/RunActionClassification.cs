using System.Globalization;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxConsumerApiClassifier;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxConsumerApiSymbols;

namespace Codebelt.Agentic.Cli.DotnetDocfxDigest;

internal sealed record RunActionEntryPoint(
    string Type,
    string Method,
    bool IsStatic,
    bool IsAsync,
    string ReturnType,
    bool HasReturnValue);

internal sealed record RunActionClassification(
    string Category,
    string ReasonCode,
    bool Convertible,
    string SuggestedMode,
    RunActionEntryPoint? EntryPoint,
    string? BlockingConstruct,
    int? BlockingLine,
    string? ManualHarness,
    string? CandidateSource);

internal static class DocfxRunActionClassifier
{
    public static readonly string[] PreferredEntryMethodNames =
    [
        "Demonstrate", "DemonstrateAsync", "Run", "RunAsync", "Execute", "ExecuteAsync",
        "Example", "ExampleAsync", "Invoke", "InvokeAsync", "Show", "ShowAsync"
    ];

    public static int GetOneBasedLine(SyntaxTree tree, SyntaxNode node)
        => tree.GetLineSpan(node.Span).StartLinePosition.Line + 1;

    public static bool HasBlockingHostRun(CompilationUnitSyntax syntax, out SyntaxNode? runNode)
    {
        runNode = null;
        var text = syntax.ToFullString();
        var mentionsHostBuilder =
            text.Contains("WebApplication.CreateBuilder", StringComparison.Ordinal) ||
            text.Contains("WebApplication.CreateSlimBuilder", StringComparison.Ordinal) ||
            text.Contains("Host.CreateDefaultBuilder", StringComparison.Ordinal) ||
            text.Contains("Host.CreateApplicationBuilder", StringComparison.Ordinal) ||
            text.Contains("WebHost.CreateDefaultBuilder", StringComparison.Ordinal) ||
            text.Contains("IWebHostBuilder", StringComparison.Ordinal) ||
            text.Contains("IHostBuilder", StringComparison.Ordinal);

        if (!mentionsHostBuilder) { return false; }

        foreach (var inv in syntax.DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            if (inv.Expression is MemberAccessExpressionSyntax ma &&
                ma.Name.Identifier.ValueText is "Run" or "RunAsync" &&
                inv.ArgumentList.Arguments.Count == 0)
            {
                runNode = inv;
                return true;
            }
        }
        return false;
    }

    public static string FormatTypeHeader(BaseTypeDeclarationSyntax typeDecl)
    {
        var mods = typeDecl.Modifiers.ToString();
        var keyword = typeDecl switch
        {
            ClassDeclarationSyntax => "class",
            StructDeclarationSyntax => "struct",
            InterfaceDeclarationSyntax => "interface",
            RecordDeclarationSyntax r => r.ClassOrStructKeyword.IsKind(SyntaxKind.StructKeyword) ? "record struct" : "record",
            EnumDeclarationSyntax => "enum",
            _ => "type"
        };
        var generic = typeDecl is TypeDeclarationSyntax td && td.TypeParameterList is not null
            ? td.TypeParameterList.ToString()
            : string.Empty;
        return string.IsNullOrWhiteSpace(mods)
            ? $"{keyword} {typeDecl.Identifier.ValueText}{generic}"
            : $"{mods} {keyword} {typeDecl.Identifier.ValueText}{generic}";
    }

    public static string FormatMethodSignature(MethodDeclarationSyntax method)
    {
        var mods = method.Modifiers.ToString();
        var generic = method.TypeParameterList?.ToString() ?? string.Empty;
        var sig = $"{method.ReturnType} {method.Identifier.ValueText}{generic}{method.ParameterList}";
        return string.IsNullOrWhiteSpace(mods) ? sig : $"{mods} {sig}";
    }

    public static string FormatMemberHeader(MemberDeclarationSyntax member)
    {
        return member switch
        {
            FieldDeclarationSyntax f => f.ToString().Split('\n')[0].Trim(),
            PropertyDeclarationSyntax p => $"{p.Modifiers} {p.Type} {p.Identifier.ValueText}".Trim(),
            ConstructorDeclarationSyntax c => $"{c.Modifiers} {c.Identifier.ValueText}{c.ParameterList}".Trim(),
            MethodDeclarationSyntax m => FormatMethodSignature(m),
            BaseTypeDeclarationSyntax t => FormatTypeHeader(t),
            _ => member.ToString().Split('\n')[0].Trim()
        };
    }

    public static bool IsAsyncReturnType(string returnType)
        => returnType is "Task" or "ValueTask" ||
           returnType.StartsWith("Task<", StringComparison.Ordinal) ||
           returnType.StartsWith("ValueTask<", StringComparison.Ordinal) ||
           returnType.EndsWith(".Task", StringComparison.Ordinal) ||
           returnType.Contains(".Task<", StringComparison.Ordinal) ||
           returnType.EndsWith(".ValueTask", StringComparison.Ordinal) ||
           returnType.Contains(".ValueTask<", StringComparison.Ordinal);

    public static bool MethodReturnsValue(string returnType)
        => returnType is not ("void" or "Task" or "ValueTask" or "System.Threading.Tasks.Task" or "System.Threading.Tasks.ValueTask");

    public static RunActionClassification ClassifyRunActionExample(
        CompilationUnitSyntax syntax,
        SyntaxTree tree,
        string normalizedCode,
        bool isTest,
        bool eligible,
        RunActionDependencyIndex index)
    {
        var firstSyntaxError = tree.GetDiagnostics().FirstOrDefault(d => d.Severity == DiagnosticSeverity.Error);
        if (firstSyntaxError is not null)
        {
            var errLine = firstSyntaxError.Location.GetLineSpan().StartLinePosition.Line + 1;
            return new RunActionClassification(
                Category: "syntax-error",
                ReasonCode: "syntax-error",
                Convertible: false,
                SuggestedMode: "console",
                EntryPoint: null,
                BlockingConstruct: firstSyntaxError.GetMessage(CultureInfo.InvariantCulture),
                BlockingLine: errLine,
                ManualHarness: "Fix the C# syntax error or supply a complete compilable example.",
                CandidateSource: null);
        }

        if (HasBlockingHostRun(syntax, out var hostRunNode) && hostRunNode is not null)
        {
            return new RunActionClassification(
                Category: "host-blocking",
                ReasonCode: "blocking-host-run",
                Convertible: true,
                SuggestedMode: "host",
                EntryPoint: null,
                BlockingConstruct: hostRunNode.ToString().Trim(),
                BlockingLine: GetOneBasedLine(tree, hostRunNode),
                ManualHarness: "Use a mode: host / hostHarness recipe that starts the host, probes or performs the demonstrated action, and shuts down within a timeout.",
                CandidateSource: normalizedCode);
        }

        if (isTest)
        {
            return new RunActionClassification(
                Category: "already-standalone",
                ReasonCode: "xunit-test",
                Convertible: true,
                SuggestedMode: "test",
                EntryPoint: null,
                BlockingConstruct: null,
                BlockingLine: null,
                ManualHarness: null,
                CandidateSource: normalizedCode);
        }

        var mainMethod = syntax.DescendantNodes().OfType<MethodDeclarationSyntax>()
            .FirstOrDefault(m => m.Identifier.ValueText == "Main" && m.Modifiers.Any(mod => mod.IsKind(SyntaxKind.StaticKeyword)));
        if (mainMethod is not null)
        {
            return new RunActionClassification(
                Category: "already-standalone",
                ReasonCode: "has-main",
                Convertible: true,
                SuggestedMode: "console",
                EntryPoint: new RunActionEntryPoint(
                    (mainMethod.Parent as TypeDeclarationSyntax)?.Identifier.ValueText ?? "Program",
                    "Main",
                    true,
                    IsAsyncReturnType(mainMethod.ReturnType.ToString()),
                    mainMethod.ReturnType.ToString(),
                    false),
                BlockingConstruct: null,
                BlockingLine: null,
                ManualHarness: null,
                CandidateSource: normalizedCode);
        }

        if (syntax.Members.OfType<GlobalStatementSyntax>().Any())
        {
            return new RunActionClassification(
                Category: eligible ? "already-standalone" : "top-level",
                ReasonCode: eligible ? "top-level-program" : "top-level-statements",
                Convertible: true,
                SuggestedMode: "console",
                EntryPoint: null,
                BlockingConstruct: null,
                BlockingLine: null,
                ManualHarness: null,
                CandidateSource: normalizedCode);
        }

        var allTypes = syntax.DescendantNodes().OfType<BaseTypeDeclarationSyntax>()
            .Where(t => t.Parent is CompilationUnitSyntax or BaseNamespaceDeclarationSyntax)
            .ToList();

        // Find parameterless entry method candidates on instantiable or static types.
        var entryCandidates = new List<(TypeDeclarationSyntax Type, MethodDeclarationSyntax Method, int Priority)>();
        foreach (var td in allTypes.OfType<TypeDeclarationSyntax>())
        {
            if (td is InterfaceDeclarationSyntax) { continue; }
            if (td.TypeParameterList is not null && td.TypeParameterList.Parameters.Count > 0) { continue; }
            var isStaticType = td.Modifiers.Any(m => m.IsKind(SyntaxKind.StaticKeyword));
            var isAbstractType = td.Modifiers.Any(m => m.IsKind(SyntaxKind.AbstractKeyword)) && !isStaticType;
            var ctors = td.Members.OfType<ConstructorDeclarationSyntax>()
                .Where(c => !c.Modifiers.Any(m => m.IsKind(SyntaxKind.StaticKeyword))).ToList();
            var hasDefaultCtor = !isAbstractType && !isStaticType && (
                ctors.Count == 0 ||
                ctors.Any(c => c.ParameterList.Parameters.All(p => p.Default is not null) &&
                               !c.Modifiers.Any(m => m.IsKind(SyntaxKind.PrivateKeyword) || m.IsKind(SyntaxKind.ProtectedKeyword))));
            // Also check primary constructor parameters on C# 12 classes/records.
            if (td.ParameterList is not null && td.ParameterList.Parameters.Any(p => p.Default is null))
            {
                hasDefaultCtor = false;
            }

            foreach (var m in td.Members.OfType<MethodDeclarationSyntax>())
            {
                if (m.Modifiers.Any(mod => mod.IsKind(SyntaxKind.AbstractKeyword))) { continue; }
                if (m.Modifiers.Any(mod => mod.IsKind(SyntaxKind.PrivateKeyword) || mod.IsKind(SyntaxKind.ProtectedKeyword))) { continue; }
                if (m.TypeParameterList is not null && m.TypeParameterList.Parameters.Count > 0) { continue; }
                if (m.ParameterList.Parameters.Any(p => p.Default is null)) { continue; }

                var isStaticMethod = m.Modifiers.Any(mod => mod.IsKind(SyntaxKind.StaticKeyword));
                if (!isStaticMethod && !hasDefaultCtor) { continue; }

                var prefIdx = Array.IndexOf(PreferredEntryMethodNames, m.Identifier.ValueText);
                var priority = prefIdx >= 0 ? prefIdx : 100;
                entryCandidates.Add((td, m, priority));
            }
        }

        if (entryCandidates.Count > 0)
        {
            var chosen = entryCandidates
                .OrderBy(c => c.Priority)
                .ThenBy(c => c.Method.SpanStart)
                .First();
            var ownerType = chosen.Type;
            var entryMethod = chosen.Method;
            var isStaticMethod = entryMethod.Modifiers.Any(m => m.IsKind(SyntaxKind.StaticKeyword));
            var retType = entryMethod.ReturnType.ToString();
            var isAsync = entryMethod.Modifiers.Any(m => m.IsKind(SyntaxKind.AsyncKeyword)) || IsAsyncReturnType(retType);
            var hasRet = MethodReturnsValue(retType);

            var hasThisRef = entryMethod.DescendantNodes().OfType<ThisExpressionSyntax>().Any();
            var otherMembers = ownerType.Members.Where(m => !ReferenceEquals(m, entryMethod)).ToList();
            var isClean = allTypes.Count == 1 &&
                          ownerType.BaseList is null &&
                          otherMembers.Count == 0 &&
                          !hasThisRef;

            var entryInfo = new RunActionEntryPoint(
                ownerType.Identifier.ValueText,
                entryMethod.Identifier.ValueText,
                isStaticMethod,
                isAsync,
                retType,
                hasRet);

            var candidate = BuildConvertedConsoleSource(syntax, ownerType, entryMethod, entryInfo, isClean, index);

            if (isClean)
            {
                return new RunActionClassification(
                    Category: "wrapper-clean",
                    ReasonCode: "clean-wrapper-entry-method",
                    Convertible: true,
                    SuggestedMode: "console",
                    EntryPoint: entryInfo,
                    BlockingConstruct: FormatTypeHeader(ownerType),
                    BlockingLine: GetOneBasedLine(tree, ownerType),
                    ManualHarness: null,
                    CandidateSource: candidate);
            }

            SyntaxNode blockerNode = otherMembers.Count > 0
                ? otherMembers[0]
                : allTypes.FirstOrDefault(t => !ReferenceEquals(t, ownerType)) as SyntaxNode
                  ?? (SyntaxNode?)ownerType.BaseList
                  ?? ownerType;
            var blockerText = blockerNode switch
            {
                MemberDeclarationSyntax mem => FormatMemberHeader(mem),
                BaseListSyntax bl => $"{FormatTypeHeader(ownerType)} {bl}",
                _ => FormatTypeHeader(ownerType)
            };

            return new RunActionClassification(
                Category: "wrapper-members",
                ReasonCode: "wrapper-requires-member-hoisting",
                Convertible: true,
                SuggestedMode: "console",
                EntryPoint: entryInfo,
                BlockingConstruct: blockerText,
                BlockingLine: GetOneBasedLine(tree, blockerNode),
                ManualHarness: null,
                CandidateSource: candidate);
        }

        // Check for parameterized host/DI methods (ConfigureServices(IServiceCollection), Configure(IApplicationBuilder), etc.).
        var allMethods = syntax.DescendantNodes().OfType<MethodDeclarationSyntax>().ToList();
        var hostMethod = allMethods.FirstOrDefault(m =>
            m.ParameterList.Parameters.Any(p =>
            {
                var pType = p.Type?.ToString() ?? string.Empty;
                var pTypeParts = pType.Split('.');
                var simpleType = pTypeParts[^1].Split('<')[0].TrimEnd('?');
                return HostParameterizedTypes.Contains(simpleType);
            }));

        if (hostMethod is not null)
        {
            var sig = FormatMethodSignature(hostMethod);
            return new RunActionClassification(
                Category: "host-parameterized",
                ReasonCode: "parameterized-host-method",
                Convertible: false,
                SuggestedMode: "host",
                EntryPoint: null,
                BlockingConstruct: sig,
                BlockingLine: GetOneBasedLine(tree, hostMethod),
                ManualHarness: $"Requires a host/DI harness invoking '{sig}' (use a mode: host / hostHarness recipe or build ServiceCollection/WebApplication to execute it).",
                CandidateSource: null);
        }

        // Otherwise classify why there is no usable entry point.
        if (allTypes.Count > 0)
        {
            var firstType = allTypes[0];
            var allAbstractOrInterface = allTypes.All(t =>
                t is InterfaceDeclarationSyntax or EnumDeclarationSyntax ||
                (t is TypeDeclarationSyntax td && td.Modifiers.Any(m => m.IsKind(SyntaxKind.AbstractKeyword)) && !td.Modifiers.Any(m => m.IsKind(SyntaxKind.StaticKeyword))));
            var allGeneric = allTypes.OfType<TypeDeclarationSyntax>().All(td => td.TypeParameterList is not null && td.TypeParameterList.Parameters.Count > 0);

            string reasonCode;
            SyntaxNode blocker = firstType;
            string blockerText = FormatTypeHeader(firstType);

            if (allAbstractOrInterface)
            {
                reasonCode = "abstract-or-interface-only";
            }
            else if (allGeneric && allTypes.OfType<TypeDeclarationSyntax>().Any())
            {
                reasonCode = "generic-type-only";
            }
            else if (allMethods.Count > 0)
            {
                reasonCode = "parameterized-methods-only";
                blocker = allMethods[0];
                blockerText = FormatMethodSignature(allMethods[0]);
            }
            else
            {
                reasonCode = "no-entry-point";
            }

            return new RunActionClassification(
                Category: "no-entry",
                ReasonCode: reasonCode,
                Convertible: false,
                SuggestedMode: "console",
                EntryPoint: null,
                BlockingConstruct: blockerText,
                BlockingLine: GetOneBasedLine(tree, blocker),
                ManualHarness: "Author a concrete invocation or driver exercising the documented API and writing an observable result.",
                CandidateSource: null);
        }

        return new RunActionClassification(
            Category: "no-entry",
            ReasonCode: "no-entry-point",
            Convertible: false,
            SuggestedMode: "console",
            EntryPoint: null,
            BlockingConstruct: normalizedCode.Split('\n').FirstOrDefault()?.Trim(),
            BlockingLine: 1,
            ManualHarness: "Author a complete standalone program or xUnit v3 test demonstrating the API.",
            CandidateSource: null);
    }

    public static string BuildConvertedConsoleSource(
        CompilationUnitSyntax syntax,
        TypeDeclarationSyntax ownerType,
        MethodDeclarationSyntax entryMethod,
        RunActionEntryPoint entry,
        bool isClean,
        RunActionDependencyIndex index)
    {
        var usings = syntax.Usings.Select(u => u.ToString().Trim()).ToList();
        var declaredNs = GetEnclosingNamespace(ownerType);

        void EnsureUsing(string ns)
        {
            var directive = $"using {ns};";
            if (!usings.Any(u => string.Equals(u, directive, StringComparison.Ordinal)))
            {
                usings.Add(directive);
            }
        }

        // Unwrap clean wrapper directly to top-level statements when safe (no return statements inside block).
        if (isClean && entryMethod.Body is not null &&
            !entryMethod.Body.DescendantNodes().OfType<ReturnStatementSyntax>().Any())
        {
            if (!string.IsNullOrEmpty(declaredNs) && index.RepoNamespaces.ContainsKey(declaredNs))
            {
                EnsureUsing(declaredNs);
            }

            var rawBody = entryMethod.Body.Statements.ToFullString().Replace("\r\n", "\n").Trim('\r', '\n');
            var bodyLines = rawBody.Split('\n');
            var nonEmptyIndents = bodyLines
                .Where(l => !string.IsNullOrWhiteSpace(l))
                .Select(l => l.TakeWhile(c => c is ' ' or '\t').Count())
                .ToList();
            var minIndent = nonEmptyIndents.Count > 0 ? nonEmptyIndents.Min() : 0;
            var dedented = string.Join("\n", bodyLines.Select(l =>
                l.Length >= minIndent ? l[minIndent..] : l.TrimStart()));

            var sb = new StringBuilder();
            foreach (var u in usings) { sb.AppendLine(u); }
            if (usings.Count > 0) { sb.AppendLine(); }
            sb.Append(dedented.TrimEnd());
            return sb.ToString().Replace("\r\n", "\n").TrimEnd('\r', '\n');
        }

        if (isClean && entryMethod.ExpressionBody is not null)
        {
            if (!string.IsNullOrEmpty(declaredNs) && index.RepoNamespaces.ContainsKey(declaredNs))
            {
                EnsureUsing(declaredNs);
            }
            if (entry.HasReturnValue) { EnsureUsing("System"); }
            var exprNode = entryMethod.ExpressionBody.Expression;
            var expr = exprNode.ToString().Trim();
            var hasAsyncModifier = entryMethod.Modifiers.Any(m => m.IsKind(SyntaxKind.AsyncKeyword));
            var needsAwait = entry.IsAsync && !hasAsyncModifier;
            string awaitedExpr;
            if (!needsAwait)
            {
                awaitedExpr = expr;
            }
            else if (exprNode is InvocationExpressionSyntax or MemberAccessExpressionSyntax or IdentifierNameSyntax or ParenthesizedExpressionSyntax or ObjectCreationExpressionSyntax)
            {
                awaitedExpr = $"await {expr}";
            }
            else
            {
                awaitedExpr = $"await ({expr})";
            }

            var sb = new StringBuilder();
            foreach (var u in usings) { sb.AppendLine(u); }
            if (usings.Count > 0) { sb.AppendLine(); }
            if (entry.HasReturnValue)
            {
                sb.Append(CultureInfo.InvariantCulture, $"Console.WriteLine({awaitedExpr});");
            }
            else
            {
                sb.Append(CultureInfo.InvariantCulture, $"{awaitedExpr};");
            }
            return sb.ToString().Replace("\r\n", "\n").TrimEnd('\r', '\n');
        }

        // Preserve types/members and hoist a top-level driver statement before type/namespace declarations.
        if (entry.HasReturnValue) { EnsureUsing("System"); }
        if (!string.IsNullOrEmpty(declaredNs)) { EnsureUsing(declaredNs); }

        var invokeExpr = entry.IsStatic
            ? $"{entry.Type}.{entry.Method}()"
            : $"new {entry.Type}().{entry.Method}()";
        if (entry.IsAsync) { invokeExpr = $"await {invokeExpr}"; }
        var driverLine = entry.HasReturnValue
            ? $"Console.WriteLine({invokeExpr});"
            : $"{invokeExpr};";

        var sbHoist = new StringBuilder();
        foreach (var u in usings) { sbHoist.AppendLine(u); }
        if (usings.Count > 0) { sbHoist.AppendLine(); }
        sbHoist.AppendLine(driverLine);
        sbHoist.AppendLine();

        foreach (var member in syntax.Members)
        {
            if (member is FileScopedNamespaceDeclarationSyntax fsns)
            {
                sbHoist.AppendLine(CultureInfo.InvariantCulture, $"namespace {fsns.Name}");
                sbHoist.AppendLine("{");
                foreach (var inner in fsns.Members)
                {
                    var innerLines = inner.ToFullString().Replace("\r\n", "\n").Trim('\r', '\n').Split('\n');
                    foreach (var line in innerLines)
                    {
                        sbHoist.AppendLine(string.IsNullOrWhiteSpace(line) ? string.Empty : "    " + line);
                    }
                }
                sbHoist.AppendLine("}");
            }
            else
            {
                sbHoist.AppendLine(member.ToFullString().Replace("\r\n", "\n").Trim('\r', '\n'));
            }
        }

        return sbHoist.ToString().Replace("\r\n", "\n").TrimEnd('\r', '\n');
    }
}
