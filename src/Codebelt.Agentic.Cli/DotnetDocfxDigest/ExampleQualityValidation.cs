using System.Text;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxApiNaming;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxConfigLayout;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxMarkdownParser;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxNamespaceAndXrefValidator;

namespace Codebelt.Agentic.Cli.DotnetDocfxDigest;

internal sealed record ExampleQualityResult(bool Valid, string? Code, string? Message, int Priority)
{
    public static ExampleQualityResult Success { get; } = new(true, null, null, int.MaxValue);
}

internal static class DocfxExampleQualityValidator
{
    private static readonly HashSet<string> CSharpStructuralKeywords = new(StringComparer.Ordinal)
    {
        "abstract", "as", "async", "await", "base", "bool", "break", "byte", "case", "catch", "char",
        "checked", "class", "const", "continue", "decimal", "default", "delegate", "do", "double",
        "else", "enum", "event", "explicit", "extern", "false", "finally", "fixed", "float", "for",
        "foreach", "goto", "if", "implicit", "in", "int", "interface", "internal", "is", "lock", "long",
        "namespace", "new", "null", "object", "operator", "out", "override", "params", "private",
        "protected", "public", "readonly", "ref", "return", "sbyte", "sealed", "short", "sizeof",
        "stackalloc", "static", "string", "struct", "switch", "this", "throw", "true", "try", "typeof",
        "uint", "ulong", "unchecked", "unsafe", "ushort", "using", "var", "virtual", "void", "volatile",
        "while", "yield", "record", "init", "nameof", "when", "with", "global",
    };

    public static string DescribeExtensionCandidates(List<OverwriteSection> candidates, List<ExampleQualityResult> results, string repoRoot)
    {
        if (candidates.Count == 0)
        {
            return "none found (no overwrite section targets the declaring type UID or namespace page)";
        }

        var parts = new List<string>();
        for (var i = 0; i < candidates.Count; i++)
        {
            var stage = results[i].Code switch
            {
                "EXAMPLE_MISSING" => "no C# fence",
                "EXTENSION_EXAMPLE_NOT_INVOKED" => "fence present but method never invoked",
                "EXAMPLE_REFLECTION_ONLY" => "reflection/metadata lookup instead of a call",
                null => "valid",
                _ => results[i].Code!
            };
            parts.Add($"`{Rel(repoRoot, candidates[i].File)}` ({stage})");
        }

        return string.Join("; ", parts);
    }

    // Normalizes example code to a structural skeleton: comments and string contents are removed,
    // numeric literals and non-keyword identifiers are collapsed to placeholders, and whitespace is
    // dropped. Two examples that differ only by type or identifier names produce identical skeletons.
    public static string NormalizeExampleStructure(string body)
    {
        var code = string.Join("\n", ExtractCSharpCodeBlocks(body));
        if (string.IsNullOrWhiteSpace(code))
        {
            return string.Empty;
        }

        code = StripCodeCommentsAndStrings(code);
        var sb = new StringBuilder(code.Length);
        foreach (Match token in Regex.Matches(code, @"[A-Za-z_]\w*|\d+(?:\.\d+)?|[^\sA-Za-z0-9_]", RegexOptions.None, TimeSpan.FromSeconds(5)))
        {
            var value = token.Value;
            if (Regex.IsMatch(value, @"^[A-Za-z_]\w*$", RegexOptions.None, TimeSpan.FromSeconds(5)))
            {
                sb.Append(CSharpStructuralKeywords.Contains(value) ? value : "ID");
            }
            else if (Regex.IsMatch(value, @"^\d", RegexOptions.None, TimeSpan.FromSeconds(5)))
            {
                sb.Append('0');
            }
            else
            {
                sb.Append(value);
            }
        }

        return sb.ToString();
    }

    public static bool IsExampleCandidate(OverwriteSection section, ApiTargetInfo target)
    {
        if (string.Equals(section.Uid, target.Uid, StringComparison.Ordinal))
        {
            return true;
        }

        if (target.Kind == ApiTargetKind.ExtensionMethod)
        {
            return string.Equals(section.Uid, target.DeclaringTypeUid, StringComparison.Ordinal) ||
                   string.Equals(section.Uid, target.Namespace, StringComparison.Ordinal);
        }

        return false;
    }

    public static ExampleQualityResult ValidateExampleQuality(
        OverwriteSection section, ApiTargetInfo target, IReadOnlyList<string> relatedExtensionMethods,
        Func<ApiTargetInfo, List<string>, bool>? invokesIndirectConsumerApi = null)
    {
        // MappedToExample (front-matter example: *content or - *content) only requires
        // a bare csharp fence; the heading is added automatically by DocFX.
        // The summary: *content form (MappedToExample=false) still requires the explicit
        // heading to delimit the embedded example within conceptual content.
        var scope = section.MappedToExample ? section.Body : ExtractExampleSection(section.Body);
        var codeBlocks = ExtractCSharpCodeBlocks(scope);
        if (codeBlocks.Count == 0)
        {
            return new ExampleQualityResult(false, "EXAMPLE_MISSING",
                $"The overwrite section for `{target.DisplayName}` does not contain a C# fence in its mapped example content.", 50);
        }

        var combinedCode = string.Join(Environment.NewLine, codeBlocks);
        // This contract is specific to Codebelt's entrypoint-owned fixture, not a naming heuristic
        // for arbitrary hosting APIs. Inspect each source unit separately; never merge assemblies.
        if (target.Uid is "Codebelt.Extensions.Xunit.Hosting.ManagedApplicationFixture`1" or
            "Codebelt.Extensions.Xunit.Hosting.ApplicationTest`2")
        {
            foreach (var code in codeBlocks)
            {
                var collapsedType = FindLocalApplicationEntryPoint(code);
                if (collapsedType is not null)
                {
                    return new ExampleQualityResult(false, "EXAMPLE_APPLICATION_ASSEMBLY_COLLAPSED",
                        $"The example for `{target.DisplayName}` declares fixture entry-point type `{collapsedType}` in the test source unit. ManagedApplicationFixture selects typeof(TEntryPoint).Assembly; a library compile cannot prove the application entry point, and an executable xUnit v3 runner owns its own entry point. Keep the real Main and application registrations in a separate application project, reference it from the test project, label both files, and bind the fences to maintained project/source context. Do not remove Main or substitute test-owned registration to obtain a passing build.", 7);
                }
            }
        }
        var codeWithoutCommentsOrStrings = StripCodeCommentsAndStrings(combinedCode);
        // Only the question "does this example use the API?" looks inside interpolation holes.
        var executableCode = KeepExecutableCode(combinedCode);
        if (Regex.IsMatch(codeWithoutCommentsOrStrings,
                @"\.\s*GetType\s*\(\s*\)\s*\.\s*(?:Name|FullName)\b",
                RegexOptions.None, TimeSpan.FromSeconds(5)))
        {
            return new ExampleQualityResult(false, "EXAMPLE_RUNTIME_TYPE_NAME_OUTCOME",
                $"The example for `{target.DisplayName}` uses a runtime implementation type name as its visible outcome. Show application behavior, resolved data, configured state, an HTTP response, or another result that explains why a caller uses the API.", 13);
        }

        if (Regex.IsMatch(section.Body,
                @"(?i)\b(?:the documented type|the documented extension method|documented API at runtime|starting point for the extension surface)\b",
                RegexOptions.None, TimeSpan.FromSeconds(5)) ||
            Regex.IsMatch(combinedCode,
                @"(?i)\b(?:DocumentedTypeExample|DocumentedExtensionExample|Cuemon\.DocFxExamples)\b",
                RegexOptions.None, TimeSpan.FromSeconds(5)) ||
            Regex.IsMatch(combinedCode,
                @"(?is)\bclass\s+\w*(?:Documented|Example)\w*\b.*\b(?:string|Type)\s+Describe\s*\(\s*\)",
                RegexOptions.None, TimeSpan.FromSeconds(5)))
        {
            return new ExampleQualityResult(false, "EXAMPLE_PLACEHOLDER",
                $"The example for `{target.DisplayName}` contains generic generated scaffolding instead of a consumer scenario. Replace placeholder prose and helper names with a focused example derived from tests, source, or package documentation.", 10);
        }

        var hasReflectionLookup = Regex.IsMatch(combinedCode, @"\b(?:Type|Assembly)\.GetType\s*\(", RegexOptions.None, TimeSpan.FromSeconds(5)) ||
                                  Regex.IsMatch(combinedCode, @"\.Assembly\.GetType\s*\(", RegexOptions.None, TimeSpan.FromSeconds(5));

        if (IsApplicationEntryPointTarget(target) && HasEmptyProgramStub(codeWithoutCommentsOrStrings))
        {
            return new ExampleQualityResult(false, "EXAMPLE_EMPTY_ENTRY_POINT_STUB",
                $"The example for `{target.DisplayName}` declares an empty local `Program` type while claiming to bootstrap an application entry point. Use a real minimal or conventional entry point, identify the application-project prerequisite, and demonstrate behavior supplied by that application.", 15);
        }

        if (target.Kind == ApiTargetKind.ExtensionMethod)
        {
            if (!HasMethodInvocation(executableCode, target.DisplayName))
            {
                if (hasReflectionLookup)
                {
                    return new ExampleQualityResult(false, "EXAMPLE_REFLECTION_ONLY",
                        $"The example for `{target.DisplayName}` substitutes reflection metadata lookup for an extension-method call. Show a real receiver and invoke the method in C#.", 20);
                }

                return new ExampleQualityResult(false, "EXTENSION_EXAMPLE_NOT_INVOKED",
                    $"The C# example for extension method `{target.DisplayName}` never invokes that method. Mentions in prose, comments, strings, or metadata lookups do not satisfy the example requirement.", 30);
            }

            if (TryFindAvoidableFrameworkQualification(codeWithoutCommentsOrStrings, out var frameworkQualifiedReference))
            {
                return new ExampleQualityResult(false, "EXAMPLE_FULLY_QUALIFIED_FRAMEWORK_TYPE",
                    $"The example for `{target.DisplayName}` uses fully qualified framework reference `{frameworkQualifiedReference}` in executable code. Add the matching `using` directive and keep the call site focused on the documented API unless qualification is genuinely required to disambiguate.", 18);
            }

            var extensionNarrative = ValidateExampleNarrative(scope, target, codeBlocks);
            if (!extensionNarrative.Valid)
            {
                return extensionNarrative;
            }

            return ExampleQualityResult.Success;
        }

        var usesTargetType = Regex.IsMatch(executableCode,
            $@"\b{Regex.Escape(target.DisplayName)}\b",
            RegexOptions.None, TimeSpan.FromSeconds(5));
        var invokesRelatedExtension = relatedExtensionMethods.Any(method =>
            HasMethodInvocation(executableCode, method));
        var metadataOnly = Regex.Replace(executableCode,
            $@"\b(?:typeof|nameof)\s*\(\s*{Regex.Escape(target.DisplayName)}(?:<[^>]+>)?\s*\)", string.Empty,
            RegexOptions.None, TimeSpan.FromSeconds(5));
        var hasDirectNonMetadataUse = usesTargetType && Regex.IsMatch(metadataOnly, $@"\b{Regex.Escape(target.DisplayName)}\b", RegexOptions.None, TimeSpan.FromSeconds(5));

        var usesIndirectConsumerApi = false;
        if (!hasDirectNonMetadataUse && !invokesRelatedExtension && invokesIndirectConsumerApi is not null)
        {
            usesIndirectConsumerApi = invokesIndirectConsumerApi(target, codeBlocks);
        }

        if (!usesTargetType && !invokesRelatedExtension && !usesIndirectConsumerApi)
        {
            if (hasReflectionLookup)
            {
                return new ExampleQualityResult(false, "EXAMPLE_REFLECTION_ONLY",
                    $"The example for `{target.DisplayName}` substitutes reflection metadata lookup for real API use. Show a real input, construct or call the API, and make the result or next action visible.", 20);
            }

            return new ExampleQualityResult(false, "EXAMPLE_TARGET_NOT_USED",
                $"The C# example mapped to `{target.Uid}` does not use `{target.DisplayName}`. Reference or exercise the documented type in code (directly or through a verified public consumer API whose implementation composes it); mentions in prose, comments, strings, `typeof`, `nameof`, or reflection do not count.", 40);
        }

        if (!invokesRelatedExtension && !usesIndirectConsumerApi && !hasDirectNonMetadataUse)
        {
            return new ExampleQualityResult(false, "EXAMPLE_TARGET_NOT_USED",
                $"The C# example for `{target.DisplayName}` only names the type as metadata. Construct it, call it, configure it, or otherwise demonstrate a consumer-visible operation.", 40);
        }

        // The target is referenced beyond metadata; now reject scaffolds that mention it without
        // demonstrating a real consumer scenario. These are the dominant Cuemon filler patterns.
        if (!invokesRelatedExtension)
        {
            if (IsDefaultTargetHolder(codeWithoutCommentsOrStrings, target.DisplayName))
            {
                return new ExampleQualityResult(false, "EXAMPLE_DEFAULT_PLACEHOLDER",
                    $"The example for `{target.DisplayName}` only parks the type in a `default!`/`null!` holder property or field instead of constructing and using it. Replace the placeholder with a scenario that builds the type and produces an observable result or next action.", 8);
            }

            if (IsForwardingScaffold(codeWithoutCommentsOrStrings))
            {
                return new ExampleQualityResult(false, "EXAMPLE_FORWARDING_SCAFFOLD",
                    $"The example for `{target.DisplayName}` is dominated by one-line pass-through members that only re-expose documented API without a scenario. Show a consumer task with an operation and a visible result instead of a mechanical forwarding wrapper.", 12);
            }

            if (!HasObservableOutcome(codeWithoutCommentsOrStrings))
            {
                return new ExampleQualityResult(false, "EXAMPLE_NO_OBSERVABLE_OUTCOME",
                    $"The example for `{target.DisplayName}` only holds, returns, or constructs the type without an observable outcome. Configure it, invoke a member, pass it to an API, or otherwise produce a result a reader can see. For example, `return new {target.DisplayName}();` or a branch with placeholder comments still fails; printing a value produced by the API, showing configured state, or passing the value to a real consumer API gives the reader an observable result.", 14);
            }
        }

        if (relatedExtensionMethods.Count > 0)
        {
            var leadParagraph = ExtractLeadingNarrativeParagraph(section.Body);
            if (HasExtensionBlockSyntaxLedProse(leadParagraph))
            {
                return new ExampleQualityResult(false, "EXAMPLE_EXTENSION_CONTAINER_LANGUAGE_FOCUS",
                    $"The overwrite page for `{target.DisplayName}` leads with C# extension-block syntax instead of the caller task and outcome. Rewrite the opening around what the extensions let the receiver do, and keep any DocFX limitation note separate from the lead paragraph.", 16);
            }
        }

        if (TryFindAvoidableFrameworkQualification(codeWithoutCommentsOrStrings, out var fullyQualifiedFrameworkReference))
        {
            return new ExampleQualityResult(false, "EXAMPLE_FULLY_QUALIFIED_FRAMEWORK_TYPE",
                $"The example for `{target.DisplayName}` uses fully qualified framework reference `{fullyQualifiedFrameworkReference}` in executable code. Add the matching `using` directive and keep the call site focused on the documented API unless qualification is genuinely required to disambiguate.", 18);
        }

        var narrative = ValidateExampleNarrative(scope, target, codeBlocks);
        if (!narrative.Valid)
        {
            return narrative;
        }

        return ExampleQualityResult.Success;
    }

    internal static string? FindLocalApplicationEntryPoint(string code)
    {
        var tree = CSharpSyntaxTree.ParseText(code);
        var root = tree.GetCompilationUnitRoot();
        var model = CSharpCompilation.Create("DocfxArchitecture", [tree]).GetSemanticModel(tree);
        // Syntax-only evidence: only an unqualified, unambiguous imported Codebelt fixture or its
        // fully qualified name, and a matching local declaration. Aliases/conditional code that
        // cannot be established here stay with build-backed verification and source review.
        var imported = root.Usings.Any(u => u.Alias is null && u.Name?.ToString() == "Codebelt.Extensions.Xunit.Hosting");
        foreach (var fixture in root.DescendantNodes().OfType<GenericNameSyntax>()
                     .Where(n => n.Identifier.ValueText == "ManagedApplicationFixture" && n.Arity == 1))
        {
            // Establish test-class context rather than rejecting an application that legitimately
            // contains a marker and uses a fixture elsewhere. Never infer this from class names.
            var baseType = fixture.Ancestors().OfType<SimpleBaseTypeSyntax>().FirstOrDefault();
            if (baseType is null || !baseType.Type.DescendantNodesAndSelf().OfType<GenericNameSyntax>()
                    .Any(n => n.Identifier.ValueText == "ApplicationTest" && n.Arity == 2 &&
                              n.TypeArgumentList.Arguments[1].DescendantNodesAndSelf().Contains(fixture))) { continue; }
            var qualified = fixture.Parent is QualifiedNameSyntax q && q.Right == fixture;
            if (qualified ? ((QualifiedNameSyntax)fixture.Parent!).Left.ToString().Replace("global::", "") != "Codebelt.Extensions.Xunit.Hosting" : !imported)
            {
                continue;
            }

            var argument = fixture.TypeArgumentList.Arguments[0];
            if (argument is not IdentifierNameSyntax entryPoint) { continue; }
            var type = model.GetTypeInfo(argument).Type;
            // A Main is not required for this diagnostic: deleting it leaves the marker in the
            // test assembly and still violates the fixture's assembly-selection contract.
            if (type is not null && type.TypeKind != TypeKind.Error && type.DeclaringSyntaxReferences.Any(r => r.SyntaxTree == tree) &&
                !root.Usings.Any(u => u.Alias?.Name.Identifier.ValueText == entryPoint.Identifier.ValueText) &&
                !root.DescendantNodes().OfType<TypeDeclarationSyntax>().Any(t => t.Identifier.ValueText == "ManagedApplicationFixture"))
            {
                return entryPoint.Identifier.ValueText;
            }
        }
        return null;
    }

    internal static bool IsApplicationEntryPointTarget(ApiTargetInfo target)
    {
        return target.Kind == ApiTargetKind.Type &&
               Regex.IsMatch(target.DisplayName,
                   @"^(?:(?:Web)?Application(?:Test)?|App|WebTest|Host)(?:Factory|Fixture)(?:<.*>)?$",
                   RegexOptions.None, TimeSpan.FromSeconds(5));
    }

    internal static bool HasEmptyProgramStub(string code)
    {
        if (!Regex.IsMatch(code, @"<\s*Program\s*>", RegexOptions.None, TimeSpan.FromSeconds(5)) &&
            !Regex.IsMatch(code, @"<\s*Program\s*,", RegexOptions.None, TimeSpan.FromSeconds(5)) &&
            !Regex.IsMatch(code, @",\s*Program\s*>", RegexOptions.None, TimeSpan.FromSeconds(5)))
        {
            return false;
        }

        return Regex.IsMatch(code,
            @"(?s)\b(?:class|record(?:\s+class)?|struct)\s+Program\b(?:\s*:\s*[^\{;\r\n]+)?\s*(?:\{\s*\}|;)",
            RegexOptions.None, TimeSpan.FromSeconds(5));
    }

    internal static ExampleQualityResult ValidateExampleNarrative(string scope, ApiTargetInfo target, List<string> codeBlocks)
    {
        var lead = ExtractExampleLeadParagraph(scope);
        if (!IsMeaningfulExampleLead(lead))
        {
            return new ExampleQualityResult(false, "EXAMPLE_LEAD_MISSING",
                $"The example for `{target.DisplayName}` starts with code or thin placeholder prose. Add a short human-written fly-in before the C# fence that explains the consumer task and expected outcome.", 22);
        }

        if (IsAdvancedExample(codeBlocks) && !HasAdvancedExampleContext(lead))
        {
            return new ExampleQualityResult(false, "EXAMPLE_ADVANCED_LEAD_MISSING",
                $"The example for `{target.DisplayName}` is large or multi-part but its fly-in does not explain the setup, prerequisite, or workflow outcome. Add a more in-depth lead paragraph before the C# fence.", 24);
        }

        return ExampleQualityResult.Success;
    }

    // A target-typed property/field whose initializer is `default`, `default!`, or `null!` only
    // names the type. Treat it as a placeholder unless the example also constructs the type, which
    // would indicate a legitimate field that a later operation consumes.
    internal static bool IsDefaultTargetHolder(string code, string target)
    {
        var holder = Regex.IsMatch(code,
            $@"(?<![\w.]){Regex.Escape(target)}(?:<[^>]*>)?\s+[A-Za-z_]\w*\s*(?:\{{[^{{}}]*\}}\s*)?=\s*(?:default\s*!?|null\s*!)\s*;",
            RegexOptions.None, TimeSpan.FromSeconds(5));
        if (!holder)
        {
            return false;
        }

        var constructsTarget = Regex.IsMatch(code, $@"\bnew\s+{Regex.Escape(target)}\b", RegexOptions.None, TimeSpan.FromSeconds(5)) ||
                               Regex.IsMatch(code, $@"\bnew\s*\(\s*\)\s*;?\s*$", RegexOptions.None, TimeSpan.FromSeconds(5));
        return !constructsTarget;
    }

    // Mass forwarding shells re-expose documented members through several one-line, expression-bodied
    // pass-throughs (`Name(args) => other.Member(args);`) and contain no other behavior. A single
    // forwarder is the normal shape of an extension example, so this only fires when forwarders
    // dominate and no statement body, local, initializer, or output demonstrates a scenario.
    internal static bool IsForwardingScaffold(string code)
    {
        var forwarders = Regex.Count(code,
            @"\b[A-Za-z_]\w*\s*\([^()]*\)\s*=>\s*[^;{}]*\b[A-Za-z_]\w*\s*(?:\.[A-Za-z_]\w*)*\s*(?:\([^;]*\))?\s*;",
            RegexOptions.None, TimeSpan.FromSeconds(5));
        if (forwarders < 2)
        {
            return false;
        }

        var hasStatementBody = Regex.IsMatch(code, @"\)\s*\{[^{}]*;[^{}]*\}", RegexOptions.None, TimeSpan.FromSeconds(5));
        var hasLocal = Regex.IsMatch(code, @"(?<![\w.])(?:var|return)\s+", RegexOptions.None, TimeSpan.FromSeconds(5)) &&
                       !Regex.IsMatch(code, @"=>\s*[^;{}]*\breturn\b", RegexOptions.None, TimeSpan.FromSeconds(5));
        var hasInitializer = Regex.IsMatch(code, @"\{\s*[@A-Za-z_]\w*\s*=", RegexOptions.None, TimeSpan.FromSeconds(5));
        var hasOutput = Regex.IsMatch(code, @"\b(?:Console|Debug|Trace)\s*\.", RegexOptions.None, TimeSpan.FromSeconds(5));
        if (forwarders >= 3)
        {
            return !hasStatementBody && !hasInitializer && !hasOutput;
        }

        return !hasStatementBody && !hasLocal && !hasInitializer && !hasOutput;
    }

    // An observable outcome is a member invocation, an object/collection initializer that configures
    // state, an awaited operation, or visible output. Examples that merely construct, hold, or return
    // the target without any of these do not teach what the API does.
    internal static bool HasObservableOutcome(string code)
    {
        return Regex.IsMatch(code, @"(?<![\w.])(?!new\b)[A-Za-z_]\w*\s*\.\s*[A-Za-z_]\w*\s*\(", RegexOptions.None, TimeSpan.FromSeconds(5)) ||
               Regex.IsMatch(code, @"\{\s*[@A-Za-z_]\w*\s*=", RegexOptions.None, TimeSpan.FromSeconds(5)) ||
               Regex.IsMatch(code, @"\bawait\b", RegexOptions.None, TimeSpan.FromSeconds(5)) ||
               Regex.IsMatch(code, @"\b(?:Console|Debug|Trace)\s*\.", RegexOptions.None, TimeSpan.FromSeconds(5));
    }

    internal static string? ExtractLeadingNarrativeParagraph(string body)
    {
        foreach (var paragraph in body.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n')
                     .Split("\n\n", StringSplitOptions.None))
        {
            var trimmed = paragraph.Trim();
            if (trimmed.Length == 0)
            {
                continue;
            }

            if (trimmed.StartsWith("[!INCLUDE", StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith("<!--", StringComparison.Ordinal) ||
                trimmed.StartsWith('#') ||
                trimmed.StartsWith("```", StringComparison.Ordinal) ||
                trimmed.StartsWith('|') ||
                Regex.IsMatch(trimmed, @"^(?i)(?:Availability|Related)\s*:", RegexOptions.None, TimeSpan.FromSeconds(5)))
            {
                continue;
            }

            return Regex.Replace(trimmed, @"\s+", " ", RegexOptions.None, TimeSpan.FromSeconds(5));
        }

        return null;
    }

    internal static string? ExtractExampleLeadParagraph(string scope)
    {
        var normalized = scope.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        var firstFence = Regex.Match(normalized, @"(?im)^```\s*(?:csharp|cs)\s*$", RegexOptions.None, TimeSpan.FromSeconds(5));
        var beforeFence = firstFence.Success ? normalized[..firstFence.Index] : normalized;
        return ExtractLeadingNarrativeParagraph(beforeFence);
    }

    internal static bool IsMeaningfulExampleLead(string? prose)
    {
        if (string.IsNullOrWhiteSpace(prose))
        {
            return false;
        }

        if (Regex.IsMatch(prose,
                @"(?i)\b(?:the documented type|the documented extension method|documented API|example placeholder|todo)\b",
                RegexOptions.None, TimeSpan.FromSeconds(5)))
        {
            return false;
        }

        return CountWords(prose) >= 8;
    }

    internal static bool IsAdvancedExample(List<string> codeBlocks)
    {
        if (codeBlocks.Count > 1)
        {
            return true;
        }

        var combined = string.Join(Environment.NewLine, codeBlocks);
        var nonBlankLines = combined.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n')
            .Split('\n')
            .Count(line => line.Trim().Length > 0);
        if (nonBlankLines >= 35)
        {
            return true;
        }

        var typeDeclarations = Regex.Count(combined, @"(?m)^\s*(?:public|private|internal)?\s*(?:sealed\s+|static\s+|partial\s+|abstract\s+)*\b(?:class|struct|record)\b", RegexOptions.None, TimeSpan.FromSeconds(5));
        if (typeDeclarations >= 3)
        {
            return true;
        }

        return nonBlankLines >= 20 && Regex.IsMatch(combined,
            @"(?i)\b(?:Host\.Create|WebApplication|ServiceCollection|ConfigurationBuilder|IServiceCollection|await|async|HttpClient|JsonSerializerOptions)\b",
            RegexOptions.None, TimeSpan.FromSeconds(5));
    }

    internal static bool HasAdvancedExampleContext(string? prose)
    {
        if (string.IsNullOrWhiteSpace(prose))
        {
            return false;
        }

        if (CountSentenceLikeSegments(prose) >= 2)
        {
            return true;
        }

        return CountWords(prose) >= 16 &&
               Regex.IsMatch(prose,
                   @"(?i)\b(?:when|before|after|because|so that|requires?|configure|register|wire|build|pipeline|workflow|scenario|setup|prerequisite|outcome|result)\b",
                   RegexOptions.None, TimeSpan.FromSeconds(5));
    }

    internal static int CountWords(string prose)
    {
        return Regex.Count(prose, @"\b[\p{L}\p{N}][\p{L}\p{N}'-]*\b", RegexOptions.None, TimeSpan.FromSeconds(5));
    }

    internal static int CountSentenceLikeSegments(string prose)
    {
        return Regex.Count(prose, @"[.!?](?:\s|$)", RegexOptions.None, TimeSpan.FromSeconds(5));
    }

    internal static bool HasExtensionBlockSyntaxLedProse(string? prose)
    {
        if (string.IsNullOrWhiteSpace(prose))
        {
            return false;
        }

        return Regex.IsMatch(prose,
            @"(?i)\b(?:through|via|using|declared with)\s+(?:C#\s*\d+\s+)?extension blocks?\b",
            RegexOptions.None, TimeSpan.FromSeconds(5)) ||
               Regex.IsMatch(prose, @"(?i)\bC#\s*\d+\s+extension blocks?\b", RegexOptions.None, TimeSpan.FromSeconds(5));
    }

    internal static bool TryFindAvoidableFrameworkQualification(string code, out string qualifiedReference)
    {
        foreach (var rawLine in code.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 ||
                line.StartsWith("using ", StringComparison.Ordinal) ||
                line.StartsWith("global using ", StringComparison.Ordinal) ||
                line.StartsWith("namespace ", StringComparison.Ordinal))
            {
                continue;
            }

            var match = Regex.Match(line, @"\b(?<qualified>(?:System|Microsoft)(?:\.[A-Za-z_][A-Za-z0-9_]*){2,})\b", RegexOptions.None, TimeSpan.FromSeconds(5));
            if (match.Success)
            {
                qualifiedReference = match.Groups["qualified"].Value;
                return true;
            }
        }

        qualifiedReference = string.Empty;
        return false;
    }

    public static string StripCodeCommentsAndStrings(string code)
    {
        var lines = code.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');
        return string.Join("\n", StripCommentsAndStrings(lines));
    }

    // Blanks comments, literals, and the text of interpolated strings, but keeps the expressions inside
    // interpolation holes: `$"{Limit.Between(1, 2, 3)}"` runs that call, `"Limit.Between(1, 2, 3)"` does not.
    public static string KeepExecutableCode(string code)
    {
        var options = CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Preview);
        var builder = new StringBuilder(code.Length);
        foreach (var token in CSharpSyntaxTree.ParseText(code, options).GetRoot().DescendantTokens())
        {
            AppendExecutableToken(builder, token);
        }

        return builder.ToString().Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
    }

    private static void AppendExecutableToken(StringBuilder builder, SyntaxToken token)
    {
        AppendExecutableTrivia(builder, token.LeadingTrivia);
        builder.Append(token.Kind() switch
        {
            SyntaxKind.StringLiteralToken or SyntaxKind.Utf8StringLiteralToken or
                SyntaxKind.SingleLineRawStringLiteralToken or SyntaxKind.MultiLineRawStringLiteralToken or
                SyntaxKind.Utf8SingleLineRawStringLiteralToken or SyntaxKind.Utf8MultiLineRawStringLiteralToken => "\"\"",
            SyntaxKind.CharacterLiteralToken => "' '",
            SyntaxKind.InterpolatedStringTextToken => string.Empty,
            SyntaxKind.InterpolatedStringStartToken or SyntaxKind.InterpolatedVerbatimStringStartToken or
                SyntaxKind.InterpolatedSingleLineRawStringStartToken or SyntaxKind.InterpolatedMultiLineRawStringStartToken => "$\"",
            SyntaxKind.InterpolatedStringEndToken or SyntaxKind.InterpolatedRawStringEndToken => "\"",
            // The parentheses keep a hole from looking like an object initializer or a statement body.
            SyntaxKind.OpenBraceToken when token.Parent is InterpolationSyntax => "{(",
            SyntaxKind.CloseBraceToken when token.Parent is InterpolationSyntax => ")}",
            _ => token.Text
        });
        AppendExecutableTrivia(builder, token.TrailingTrivia);
    }

    private static void AppendExecutableTrivia(StringBuilder builder, SyntaxTriviaList trivia)
    {
        foreach (var item in trivia)
        {
            switch (item.Kind())
            {
                case SyntaxKind.SingleLineCommentTrivia:
                case SyntaxKind.SingleLineDocumentationCommentTrivia:
                case SyntaxKind.MultiLineCommentTrivia:
                case SyntaxKind.MultiLineDocumentationCommentTrivia:
                    builder.Append(item.ToFullString().Contains('\n', StringComparison.Ordinal) ? "\n" : " ");
                    break;
                case SyntaxKind.SkippedTokensTrivia:
                    foreach (var skipped in item.GetStructure()!.DescendantTokens())
                    {
                        AppendExecutableToken(builder, skipped);
                    }

                    break;
                case SyntaxKind.DisabledTextTrivia:
                    // The snippet does not say which symbols are defined, so both branches count, as before.
                    builder.Append(KeepExecutableCode(item.ToFullString()));
                    break;
                default:
                    builder.Append(item.ToFullString());
                    break;
            }
        }
    }

    public static bool HasMethodInvocation(string code, string methodName)
    {
        methodName = MethodBaseName(methodName);
        return Regex.IsMatch(code,
            $@"(?:\.|\b){Regex.Escape(methodName)}(?:\s*<[^>\r\n]+>)?\s*\(",
            RegexOptions.None, TimeSpan.FromSeconds(5));
    }
}
