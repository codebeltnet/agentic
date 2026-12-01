using System.Collections;
using System.Reflection;

internal static class NamespaceAndXrefValidationTests
{
    public static void Run(DocfxTestHost h)
    {
        var v = h.Type("DocfxNamespaceAndXrefValidator");
        var reportType = h.Type("Report");
        var nsType = h.Type("NamespaceInfo");
        var extMethodType = h.Type("ExtensionMethodInfo");
        var apiTargetType = h.Type("ApiTargetInfo");
        var apiTargetKindType = h.Type("ApiTargetKind");
        var apiModelType = h.Type("ApiModel");
        var apiModelSourceType = h.Type("ApiModelSource");

        List<string> ErrorCodes(object report) =>
            ((IList)h.GetObj(report, "Errors")!).Cast<object>().Select(d => h.Get<string>(d, "Code")).ToList();

        List<string> ErrorMessages(object report) =>
            ((IList)h.GetObj(report, "Errors")!).Cast<object>().Select(d => h.Get<string>(d, "Message")).ToList();

        object MakeNs(string name, bool withTwoTargets = false)
        {
            var ns = h.New(nsType, name);
            if (withTwoTargets)
            {
                var targets = (IList)h.GetObj(ns, "RequiredExampleTargets")!;
                var typeKind = Enum.Parse(apiTargetKindType, "Type");
                targets.Add(h.New(apiTargetType, name + ".Alpha", name, typeKind, "Alpha", null));
                targets.Add(h.New(apiTargetType, name + ".Beta", name, typeKind, "Beta", null));
            }
            return ns;
        }

        void AddExt(object ns, string methodName, string displayName, string extendedType, string declaringClass = "DemoExtensions")
        {
            var list = (IList)h.GetObj(ns, "ExtensionMethods")!;
            list.Add(h.New(extMethodType, methodName, displayName, extendedType, declaringClass));
        }

        Func<string, string> MakeReader(Dictionary<string, string> texts) =>
            path => texts.TryGetValue(Path.GetFullPath(path), out var content) ? content : string.Empty;

        // Verify top-level API model record/class properties
        var modelCheckNs = MakeNs("Demo.Model", withTwoTargets: true);
        h.Set(modelCheckNs, "HasCSharp14ExtensionBlocks", true);
        h.True(h.Get<bool>(modelCheckNs, "HasCSharp14ExtensionBlocks"), "NamespaceInfo.HasCSharp14ExtensionBlocks");
        AddExt(modelCheckNs, "M1", "M1", "string", "ModelExt");
        var firstExt = ((IList)h.GetObj(modelCheckNs, "ExtensionMethods")!)[0]!;
        h.Equal("ModelExt", h.Get<string>(firstExt, "DeclaringClass"), "ExtensionMethodInfo.DeclaringClass");
        var firstTarget = ((IList)h.GetObj(modelCheckNs, "RequiredExampleTargets")!)[0]!;
        h.Equal("Demo.Model.Alpha", h.Get<string>(firstTarget, "Uid"), "ApiTargetInfo.Uid");
        h.Equal("Demo.Model", h.Get<string>(firstTarget, "Namespace"), "ApiTargetInfo.Namespace");
        h.Equal("Alpha", h.Get<string>(firstTarget, "DisplayName"), "ApiTargetInfo.DisplayName");
        h.Equal<string?>(null, h.GetObj(firstTarget, "DeclaringTypeUid") as string, "ApiTargetInfo.DeclaringTypeUid");
        h.Equal("Type", h.GetObj(firstTarget, "Kind")!.ToString()!, "ApiTargetInfo.Kind");

        var tempDir = Path.Combine(Path.GetTempPath(), "docfx-ns-xref-unit-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var docfxWs = Path.Combine(tempDir, ".docfx");
            var nsDir = Path.Combine(docfxWs, "api", "namespaces");
            var typesDir = Path.Combine(docfxWs, "api", "types");
            Directory.CreateDirectory(nsDir);
            Directory.CreateDirectory(typesDir);

            // 1. ValidateNamespacePage: empty/null text
            var rEmpty = h.New(reportType);
            var nsDemo = MakeNs("Demo.Core");
            var pagePath = Path.Combine(nsDir, "Demo.Core.md");
            h.InvokeStatic(v, "ValidateNamespacePage", tempDir, pagePath, "", nsDemo, rEmpty, null, null);
            h.Equal("NAMESPACE_PAGE_MISSING", ErrorCodes(rEmpty).Single(), "empty namespace page");

            // 2. Missing uid, missing summary, missing fly-in, missing availability
            var rMissing = h.New(reportType);
            h.InvokeStatic(v, "ValidateNamespacePage", tempDir, pagePath, "---\nfoo: bar\n---\nShort\n\nStill TODO here with enough length.\n\nEllipsis... enough length here.\n\nDemo.Core contains types that\n", nsDemo, rMissing, null, null);
            var missingCodes = ErrorCodes(rMissing);
            h.True(missingCodes.Contains("NAMESPACE_UID_MISSING"), "NAMESPACE_UID_MISSING");
            h.True(missingCodes.Contains("NAMESPACE_SUMMARY_MISSING"), "NAMESPACE_SUMMARY_MISSING");
            h.True(missingCodes.Contains("NAMESPACE_FLYIN_MISSING"), "NAMESPACE_FLYIN_MISSING");
            h.True(missingCodes.Contains("AVAILABILITY_MISSING"), "AVAILABILITY_MISSING");

            // 3. Mismatched uid + inventory-only opening + missing usage guidance + multi-surface missing start-here
            var rMismatch = h.New(reportType);
            var nsMulti = MakeNs("Demo.Core", withTwoTargets: true);
            var inventoryOnlyMd = "---\nuid: Demo.Other\nsummary: *content\n---\nThe Demo.Core namespace contains types and abstractions for serialization models.\n\nAvailability: Demo.Core NuGet package.\n";
            h.InvokeStatic(v, "ValidateNamespacePage", tempDir, pagePath, inventoryOnlyMd, nsMulti, rMismatch, null, null);
            var mismatchCodes = ErrorCodes(rMismatch);
            h.True(mismatchCodes.Contains("NAMESPACE_UID_MISMATCH"), "NAMESPACE_UID_MISMATCH");
            h.True(mismatchCodes.Contains("NAMESPACE_PROSE_INVENTORY_ONLY"), "NAMESPACE_PROSE_INVENTORY_ONLY");
            h.True(mismatchCodes.Contains("NAMESPACE_USAGE_GUIDANCE_MISSING"), "NAMESPACE_USAGE_GUIDANCE_MISSING");
            h.True(mismatchCodes.Contains("NAMESPACE_START_HERE_MISSING"), "NAMESPACE_START_HERE_MISSING");
            h.False(mismatchCodes.Contains("AVAILABILITY_MISSING"), "Availability: text accepted");

            // 4. Append-only repair: inventory-led opening + usage guidance in later paragraph, and start-here in later paragraph
            var rAppend1 = h.New(reportType);
            var appendMd1 = "---\nuid: Demo.Core\nsummary: *content\n---\nThe Demo.Core namespace provides helpers that enable formatting pipelines.\n\nUse this surface when your service needs consistent formatting across workers.\n\n[!INCLUDE [availability](../../includes/availability.md)]\n";
            h.InvokeStatic(v, "ValidateNamespacePage", tempDir, pagePath, appendMd1, nsDemo, rAppend1, null, null);
            h.True(ErrorCodes(rAppend1).Contains("NAMESPACE_APPEND_ONLY_REPAIR"), "append-only repair via usage guidance");
            h.False(ErrorCodes(rAppend1).Contains("AVAILABILITY_MISSING"), "[!INCLUDE accepted for availability");

            var rAppend2 = h.New(reportType);
            var appendMd2 = "---\nuid: Demo.Core\nsummary: *content\n---\nThe Demo.Core namespace contains types and classes for wire encoding.\n\nStart with `WireEncoder` before exploring the lower-level stream adapters.\n\nAvailability: Demo.Core\n";
            h.InvokeStatic(v, "ValidateNamespacePage", tempDir, pagePath, appendMd2, nsMulti, rAppend2, null, null);
            h.True(ErrorCodes(rAppend2).Contains("NAMESPACE_APPEND_ONLY_REPAIR"), "append-only repair via start-here guidance");

            // 5. Clean concept-led namespace page + proseFingerprints (short skeleton, long lexical, rhetorical)
            var fingerprints = new List<(string Namespace, string Path, string Fingerprint)>();
            var rClean = h.New(reportType);
            var cleanMd = """
                ---
                uid: Demo.Core
                summary: *content
                ---
                # Heading ignored
                | Table | Row |
                <!-- comment -->
                ---
                ```csharp
                var ignored = "code inside fence";
                ```
                Complements: Demo.Other
                Related: Demo.More

                Use `Alpha` when your application needs deterministic retry policies across background workers without boilerplate. Start with `Alpha` then move to `Beta` for advanced backoff tuning.

                [!INCLUDE [availability](../../includes/availability.md)]
                """;
            h.InvokeStatic(v, "ValidateNamespacePage", tempDir, pagePath, cleanMd, nsMulti, rClean, fingerprints, null);
            h.Equal(0, ErrorCodes(rClean).Count, "clean concept-led namespace page passes");
            h.True(fingerprints.Any(f => f.Fingerprint.StartsWith("lexical:", StringComparison.Ordinal)), "lexical fingerprint recorded");
            h.True(fingerprints.Any(f => f.Fingerprint == "rhetorical:start-code-then-navigation"), "rhetorical start-then fingerprint recorded");

            // Short skeleton (<40 chars) does not record fingerprint
            var shortFp = new List<(string Namespace, string Path, string Fingerprint)>();
            var rShort = h.New(reportType);
            var shortMd = "---\nuid: Demo.Short\nsummary: *content\n---\nUse `Alpha` when `Beta` fails.\n\nAvailability: Demo.Short\n";
            h.InvokeStatic(v, "ValidateNamespacePage", tempDir, pagePath, shortMd, MakeNs("Demo.Short"), rShort, shortFp, null);
            h.Equal(0, shortFp.Count, "short prose skeleton skipped");

            // Long prose with non-rhetorical cadence records lexical only
            var lexOnlyFp = new List<(string Namespace, string Path, string Fingerprint)>();
            var lexOnlyMd = "---\nuid: Demo.Lex\nsummary: *content\n---\nWhen scheduling work across isolated queues, reach for `Alpha` to control concurrency bounds and keep downstream workers responsive under load.\n\nAvailability: Demo.Lex\n";
            h.InvokeStatic(v, "ValidateNamespacePage", tempDir, pagePath, lexOnlyMd, MakeNs("Demo.Lex"), h.New(reportType), lexOnlyFp, null);
            h.Equal(1, lexOnlyFp.Count, "lexical-only fingerprint recorded");

            // 6. ValidateNamespacePageOwnership: <=6 embedded UIDs and >6 embedded UIDs
            var rOwnSmall = h.New(reportType);
            var embeddedSmall = "---\nuid: Demo.Core\nsummary: *content\n---\nUse `Alpha` when coordinating retries across services.\n\nAvailability: Demo.Core\n---\nuid: Demo.Core.A\nexample: *content\n---\nBody\n---\nuid: Demo.Core.B\nexample: *content\n---\nBody\n";
            h.InvokeStatic(v, "ValidateNamespacePage", tempDir, pagePath, embeddedSmall, nsDemo, rOwnSmall, null, null);
            h.True(ErrorCodes(rOwnSmall).Contains("NAMESPACE_EMBEDDED_OVERWRITE_SECTION"), "embedded section reported");
            h.False(ErrorMessages(rOwnSmall).Any(m => m.Contains(" more)")), "no 'and N more' for <=6 embedded UIDs");

            var rOwnLarge = h.New(reportType);
            var sbLarge = new System.Text.StringBuilder("---\nuid: Demo.Core\nsummary: *content\n---\nUse `Alpha` when coordinating retries across services.\n\nAvailability: Demo.Core\n");
            for (var i = 1; i <= 8; i++)
            {
                sbLarge.Append($"---\nuid: Demo.Core.T{i}\nexample: *content\n---\nBody {i}\n");
            }
            h.InvokeStatic(v, "ValidateNamespacePage", tempDir, pagePath, sbLarge.ToString(), nsDemo, rOwnLarge, null, null);
            h.True(ErrorMessages(rOwnLarge).Any(m => m.Contains("and 2 more")), "'and 2 more' for 8 embedded UIDs");

            // 7. ValidateExtensionSection: every branch
            var nsExt = MakeNs("Demo.Ext");
            AddExt(nsExt, "ToUpper", "ToUpper", "string");
            AddExt(nsExt, "Convert", "Convert<T>", "string");

            // 7a. Missing Extension Members section (invoked through ValidateNamespacePage with null globalExtensionMethodBaseNames)
            var rNoExtSec = h.New(reportType);
            var noExtMd = "---\nuid: Demo.Ext\nsummary: *content\n---\nUse `ToUpper` when normalizing user input across pipelines. Start with `ToUpper` for text cleaning.\n\nAvailability: Demo.Ext\n";
            h.InvokeStatic(v, "ValidateNamespacePage", tempDir, pagePath, noExtMd, nsExt, rNoExtSec, null, null);
            h.True(ErrorCodes(rNoExtSec).Contains("EXTENSION_SECTION_MISSING"), "EXTENSION_SECTION_MISSING");

            // 7b. Missing table header (with following heading to cover nextHeading branch)
            var rNoTable = h.New(reportType);
            var noTableMd = "---\nuid: Demo.Ext\nsummary: *content\n---\nUse `ToUpper` when normalizing input across pipelines. Start with `ToUpper`.\n\nAvailability: Demo.Ext\n\n## Extension Members\n\nNo table here.\n\n## Next Heading\n\nOther text.\n";
            h.InvokeStatic(v, "ValidateNamespacePage", tempDir, pagePath, noTableMd, nsExt, rNoTable, null, new HashSet<string>(StringComparer.Ordinal));
            h.True(ErrorCodes(rNoTable).Contains("EXTENSION_TABLE_MISSING"), "missing table header");

            // 7c. Table header + separator with no data rows
            var rNoRows = h.New(reportType);
            var noRowsMd = "---\nuid: Demo.Ext\nsummary: *content\n---\nUse `ToUpper` when normalizing input across pipelines. Start with `ToUpper`.\n\nAvailability: Demo.Ext\n\n### Extension Members\n\n|Type|Ext|Methods|\n|---|---|---|\n";
            h.InvokeStatic(v, "ValidateNamespacePage", tempDir, pagePath, noRowsMd, nsExt, rNoRows, null, new HashSet<string>(StringComparer.Ordinal));
            h.True(ErrorCodes(rNoRows).Contains("EXTENSION_TABLE_MISSING"), "table header with no data rows");

            // 7d. Encoding corruption (missing U+2B07)
            var rBadEmoji = h.New(reportType);
            var badEmojiMd = "---\nuid: Demo.Ext\nsummary: *content\n---\nUse `ToUpper` when normalizing input across pipelines. Start with `ToUpper`.\n\nAvailability: Demo.Ext\n\n### Extension Members\n\n|Type|Ext|Methods|\n|---|---|---|\n|string|->|`ToUpper`, `Convert<T>`|\n";
            h.InvokeStatic(v, "ValidateNamespacePage", tempDir, pagePath, badEmojiMd, nsExt, rBadEmoji, null, new HashSet<string>(StringComparer.Ordinal));
            h.True(ErrorCodes(rBadEmoji).Contains("EXTENSION_TABLE_ENCODING"), "missing down arrow emoji");

            // 7e. Valid table + unknown method + global-allowed method + same-ns-other-receiver method + unrelated receiver row
            var nsExtRich = MakeNs("Demo.Ext");
            AddExt(nsExtRich, "ToUpper", "ToUpper", "string");
            AddExt(nsExtRich, "Convert", "Convert<T>", "string");
            AddExt(nsExtRich, "SumAll", "SumAll", "int[]");
            var globalNames = new HashSet<string>(StringComparer.Ordinal) { "GlobalHelper" };
            var rRich = h.New(reportType);
            var richMd = "---\nuid: Demo.Ext\nsummary: *content\n---\nUse `ToUpper` when normalizing input across pipelines. Start with `ToUpper`.\n\nAvailability: Demo.Ext\n\n### Extension Members\n\n|Type|Ext|Methods|\n|---|---|---|\n|UnrelatedType|⬇️|`Whatever`|\n|string|⬇️|`GlobalHelper`, `InventedMethod`|\n|string|⬇️|`ToUpper`, `Convert`, `SumAll`|\n|int[]|⬇️|`SumAll`|\n";
            h.InvokeStatic(v, "ValidateNamespacePage", tempDir, pagePath, richMd, nsExtRich, rRich, null, globalNames);
            var richCodes = ErrorCodes(rRich);
            h.True(richCodes.Contains("EXTENSION_METHOD_UNKNOWN"), "InventedMethod flagged");
            h.True(richCodes.Contains("EXTENSION_METHOD_SIGNATURE_MISSING"), "bare Convert flagged for generic signature");
            h.False(richCodes.Contains("EXTENSION_METHOD_MISSING"), "all methods listed");

            // 7f. Matching receiver row where expected method is missing vs present elsewhere in section
            var nsExtMatchMiss = MakeNs("Demo.Ext");
            AddExt(nsExtMatchMiss, "ToUpper", "ToUpper", "string");
            AddExt(nsExtMatchMiss, "MissingOne", "MissingOne", "string");
            AddExt(nsExtMatchMiss, "ListedElsewhere", "ListedElsewhere", "string");
            var rMatchMiss = h.New(reportType);
            var matchMissMd = "---\nuid: Demo.Ext\nsummary: *content\n---\nUse `ToUpper` when normalizing input across pipelines. Start with `ToUpper`.\n\nAvailability: Demo.Ext\n\n### Extension Members\n\n|Type|Ext|Methods|\n|---|---|---|\n|string|⬇️|`ToUpper`|\n|Other|⬇️|`ListedElsewhere`|\n";
            h.InvokeStatic(v, "ValidateNamespacePage", tempDir, pagePath, matchMissMd, nsExtMatchMiss, rMatchMiss, null, new HashSet<string>(StringComparer.Ordinal));
            var matchMissMsgs = ErrorMessages(rMatchMiss);
            h.True(matchMissMsgs.Any(m => m.Contains("MissingOne")), "MissingOne flagged as missing");
            h.False(matchMissMsgs.Any(m => m.Contains("ListedElsewhere")), "ListedElsewhere found in section");

            // 7g. Missing receiver type: IDecorator<T> collapsed to T (<=6 methods and >6 methods), non-overlapping collapsed row, missing generic signature, present generic display, missing method
            var nsDecSmall = MakeNs("Demo.Dec");
            AddExt(nsDecSmall, "Wrap", "Wrap<T>", "IDecorator<string>");
            AddExt(nsDecSmall, "FullGen", "FullGen<T>", "IDecorator<string>");
            AddExt(nsDecSmall, "Unlisted", "Unlisted", "IDecorator<string>");
            AddExt(nsDecSmall, "NoWrapMatch", "NoWrapMatch", "IDecorator<int>");
            AddExt(nsDecSmall, "NonDecMiss", "NonDecMiss", "Guid");
            var rDecSmall = h.New(reportType);
            var decSmallMd = "---\nuid: Demo.Dec\nsummary: *content\n---\nUse `Wrap` when decorating values across pipelines. Start with `Wrap`.\n\nAvailability: Demo.Dec\n\n### Extension Members\n\n|Type|Ext|Methods|\n|---|---|---|\n|string|⬇️|`OtherStringOp`|\n|string|⬇️|`Wrap`, `FullGen`, `FullGen<T>`|\n|int|⬇️|`UnrelatedIntMethod`|\n";
            h.InvokeStatic(v, "ValidateNamespacePage", tempDir, pagePath, decSmallMd, nsDecSmall, rDecSmall, null, new HashSet<string>(StringComparer.Ordinal));
            var decSmallCodes = ErrorCodes(rDecSmall);
            h.True(decSmallCodes.Contains("EXTENSION_RECEIVER_MISMATCH"), "IDecorator<string> collapsed to string flagged");
            h.True(decSmallCodes.Contains("EXTENSION_METHOD_SIGNATURE_MISSING"), "Wrap generic signature missing on missing receiver path");
            h.True(decSmallCodes.Contains("EXTENSION_METHOD_MISSING"), "Unlisted/NoWrapMatch/NonDecMiss missing");
            h.False(ErrorMessages(rDecSmall).Any(m => m.Contains("FullGen<T>") && m.Contains("not listed")), "FullGen<T> satisfied when both base and display appear");
            h.False(ErrorMessages(rDecSmall).Any(m => m.Contains("IDecorator<int>") && m.Contains("collapsed")), "non-overlapping IDecorator<int> does not emit receiver mismatch");

            // >6 overlapping methods on collapsed IDecorator receiver -> 'and 1 more'
            var nsDecLarge = MakeNs("Demo.DecLarge");
            for (var i = 1; i <= 7; i++)
            {
                AddExt(nsDecLarge, $"Op{i}", $"Op{i}", "IDecorator<Stream>");
            }
            var rDecLarge = h.New(reportType);
            var decLargeMd = "---\nuid: Demo.DecLarge\nsummary: *content\n---\nUse `Op1` when decorating streams across pipelines. Start with `Op1`.\n\nAvailability: Demo.DecLarge\n\n### Extension Members\n\n|Type|Ext|Methods|\n|---|---|---|\n|Stream|⬇️|`Op1`, `Op2`, `Op3`, `Op4`, `Op5`, `Op6`, `Op7`|\n";
            h.InvokeStatic(v, "ValidateNamespacePage", tempDir, pagePath, decLargeMd, nsDecLarge, rDecLarge, null, new HashSet<string>(StringComparer.Ordinal));
            h.True(ErrorMessages(rDecLarge).Any(m => m.Contains("and 1 more")), "collapsed receiver mismatch truncates at 6 with 'and 1 more'");

            // 8. ParseExtensionTableRows plain comma-separated methods + separator rows + helpers
            var plainRows = (IList)h.InvokeStatic(v, "ParseExtensionTableRows", "|---|---|\n|Type|Ext|Methods|\n|---|---|---|\n|---|:---:|---|\n|string|⬇️|Alpha, , Beta|\n")!;
            h.Equal(1, plainRows.Count, "ParseExtensionTableRows parses plain comma-separated row");
            h.Equal(2, h.Get<List<string>>(plainRows[0]!, "Methods").Count, "empty comma parts stripped");

            h.True((bool)h.InvokeStatic(v, "HasGenericMethodSignature", "Foo<T>")!, "generic signature true");
            h.False((bool)h.InvokeStatic(v, "HasGenericMethodSignature", "Foo")!, "generic signature false");
            h.Equal("Foo", (string)h.InvokeStatic(v, "NormalizeMethodDisplay", " Foo ")!, "non-generic NormalizeMethodDisplay");
            h.Equal("Foo<T, U>", (string)h.InvokeStatic(v, "NormalizeMethodDisplay", "Foo<T,U>")!, "generic NormalizeMethodDisplay");
            h.Equal("Foo", (string)h.InvokeStatic(v, "MethodBaseName", "Foo<T>")!, "MethodBaseName generic");
            h.Equal("Foo", (string)h.InvokeStatic(v, "MethodBaseName", " Foo ")!, "MethodBaseName plain");

            var unwrapMethod = v.GetMethod("TryUnwrapDecoratorDisplay", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)!;
            object?[] uwArgs = ["IDecorator<string>", ""];
            h.True((bool)unwrapMethod.Invoke(null, uwArgs)!, "unwrap IDecorator<string>");
            h.Equal("string", (string)uwArgs[1]!, "unwrapped string");
            uwArgs = ["IDecorator<>", ""];
            h.False((bool)unwrapMethod.Invoke(null, uwArgs)!, "empty IDecorator<> returns false");
            uwArgs = ["IDecorator<string", ""];
            h.False((bool)unwrapMethod.Invoke(null, uwArgs)!, "unclosed IDecorator returns false");
            uwArgs = ["string", ""];
            h.False((bool)unwrapMethod.Invoke(null, uwArgs)!, "non-decorator returns false");

            // 9. Helper edge cases: IsInventoryLedOpening, HasNamespaceProblemFraming, NormalizeNamespaceRhetoricalSkeleton, ValidateNamespaceProseRepetition
            h.True((bool)h.InvokeStatic(v, "IsInventoryLedOpening", "The Demo namespace contains helpers without punctuation")!, "inventory-led without punctuation");
            h.True((bool)h.InvokeStatic(v, "IsInventoryLedOpening", "This area exposes a set of helpers for tasks.")!, "inventory-led second pattern");
            h.False((bool)h.InvokeStatic(v, "IsInventoryLedOpening", "Use Demo when formatting dates.")!, "non-inventory opening");
            h.True((bool)h.InvokeStatic(v, "HasNamespaceProblemFraming", "Use Demo when formatting dates without punctuation")!, "problem framing without punctuation");
            h.True((bool)h.InvokeStatic(v, "HasNamespaceProblemFraming", "Use Demo when formatting dates.")!, "problem framing with punctuation");
            h.False((bool)h.InvokeStatic(v, "HasNamespaceProblemFraming", "The Demo namespace provides types.")!, "inventory fails problem framing");
            h.False((bool)h.InvokeStatic(v, "HasNamespaceProblemFraming", "Formatting dates in memory.")!, "plain statement fails problem framing");

            h.Equal("start-code-then-navigation", (string?)h.InvokeStatic(v, "NormalizeNamespaceRhetoricalSkeleton", "Start with `Alpha` and then explore `Beta`."), "rhetorical start-then");
            h.Equal("namespace-helps-you|use-it-when|conditional-start-code", (string?)h.InvokeStatic(v, "NormalizeNamespaceRhetoricalSkeleton", "The `Demo` namespace helps you manage streams. Use it when buffering matters. If you handle HTTP bodies, start with `Reader`."), "rhetorical namespace-helps-you");
            h.Equal<string?>(null, (string?)h.InvokeStatic(v, "NormalizeNamespaceRhetoricalSkeleton", "Use the `Demo` namespace when parsing. The namespace helps keep pipelines clean. Choose this namespace when throughput matters."), "rhetorical third frame returns null when no start-then");
            h.Equal<string?>(null, (string?)h.InvokeStatic(v, "NormalizeNamespaceRhetoricalSkeleton", "Ordinary unique prose explaining a specific domain problem."), "no rhetorical skeleton");

            var repReport = h.New(reportType);
            var repList = new List<(string Namespace, string Path, string Fingerprint)>
            {
                ("Demo.A", "a.md", "rhetorical:start-code-then-navigation"),
                ("Demo.A", "a.md", "rhetorical:start-code-then-navigation"),
                ("Demo.B", "b.md", "rhetorical:start-code-then-navigation"),
                ("Demo.C", "c.md", "lexical:shared skeleton repeated across three namespaces here"),
                ("Demo.D", "d.md", "lexical:shared skeleton repeated across three namespaces here"),
                ("Demo.E", "e.md", "lexical:shared skeleton repeated across three namespaces here"),
                ("Demo.F", "f.md", "lexical:only two namespaces should not trigger repetition"),
                ("Demo.G", "g.md", "lexical:only two namespaces should not trigger repetition")
            };
            h.InvokeStatic(v, "ValidateNamespaceProseRepetition", repList, repReport);
            h.Equal(5, ErrorCodes(repReport).Count, "2 rhetorical + 3 lexical repetition errors");
            h.True(ErrorMessages(repReport).Any(m => m.Contains("rhetorical frame")), "rhetorical frame wording");
            h.True(ErrorMessages(repReport).Any(m => m.Contains("prose skeleton")), "prose skeleton wording");

            // 10. ValidateApiIncludePlacement
            var outsideMd = Path.Combine(tempDir, "README.md");
            var typeCleanMd = Path.Combine(typesDir, "Demo.Clean.md");
            var typeBadMd = Path.Combine(typesDir, "Demo.Bad.md");
            var nsBeforeMd = Path.Combine(nsDir, "Demo.Before.md");
            var nsAfterHeadingMd = Path.Combine(nsDir, "Demo.AfterHeading.md");
            var nsAfterFenceMd = Path.Combine(nsDir, "Demo.AfterFence.md");
            var nsEscapedMd = Path.Combine(nsDir, "Demo.Escaped.md");
            var includeFiles = new List<string> { outsideMd, typeCleanMd, typeBadMd, nsBeforeMd, nsAfterHeadingMd, nsAfterFenceMd, nsEscapedMd };
            var includeTexts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                [Path.GetFullPath(outsideMd)] = "[!INCLUDE [ok](inc.md)]",
                [Path.GetFullPath(typeCleanMd)] = "---\nuid: Demo.Clean\n---\nNo include here.",
                [Path.GetFullPath(typeBadMd)] = "---\nuid: Demo.Bad\n---\n[!INCLUDE [bad](../../includes/availability.md)]",
                [Path.GetFullPath(nsBeforeMd)] = "---\nuid: Demo.Before\n---\n[!INCLUDE [ok](../../includes/availability.md)]\n## Examples\n```csharp\nvar x = 1;\n```",
                [Path.GetFullPath(nsAfterHeadingMd)] = "---\nuid: Demo.AfterHeading\n---\n## Examples\n[!INCLUDE [bad](../../includes/availability.md)]",
                [Path.GetFullPath(nsAfterFenceMd)] = "---\nuid: Demo.AfterFence\n---\n```cs\nvar x = 1;\n```\n[!INCLUDE [bad](../../includes/availability.md)]",
                [Path.GetFullPath(nsEscapedMd)] = "---\nuid: Demo.Escaped\n---\n## Examples\n\\[!INCLUDE [escaped](inc.md)]\n[!INCLUDE not-valid"
            };
            var rInc = h.New(reportType);
            h.InvokeStatic(v, "ValidateApiIncludePlacement", tempDir, docfxWs, includeFiles, MakeReader(includeTexts), rInc);
            h.Equal(3, ErrorCodes(rInc).Count, "3 invalid API include placements");
            h.True(ErrorMessages(rInc).Any(m => m.Contains("outside `api/namespaces/`")), "outside namespaces message");
            h.True(ErrorMessages(rInc).Any(m => m.Contains("after the examples begin")), "after examples message");

            // 11. ValidateXrefMemberLinks, IsXrefMemberUid, EmitXrefMemberLinkDiagnostic
            var nsKnown = MakeNs("Demo.Known");
            ((HashSet<string>)h.GetObj(nsKnown, "TypeUids")!).Add("Demo.Known.Widget");
            var nsList = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(nsType))!;
            nsList.Add(nsKnown);
            var targetList = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(apiTargetType))!;
            var apiModel = h.New(apiModelType, nsList, targetList);
            h.Equal(0, ((IList)h.GetObj(apiModel, "RequiredExampleTargets")!).Count, "ApiModel.RequiredExampleTargets");

            var xrefEmptyMd = Path.Combine(tempDir, "empty-xref.md");
            var xrefMd = Path.Combine(tempDir, "xrefs.md");
            var xrefFiles = new List<string> { xrefEmptyMd, xrefMd };
            var xrefText = """
                Valid ns: [Demo.Known](xref:Demo.Known)
                Valid type: [Widget](xref:Demo.Known.Widget)
                Valid bare: <xref:SingleSegment>
                Method paren: [Call](xref:Demo.Known.Widget.Run(System.String))
                Method encoded: [Enc](xref:Demo.Known.Widget.Stop%28System.Int32%29)
                Method encoded dup: <xref:Demo.Known.Widget.Stop%28System.Int32%29>
                Inline method: <xref:Demo.Known.Widget.Go(System.Boolean)>
                Property member: [Prop](xref:Demo.Known.Widget.Count)
                Property duplicate: [Prop2](xref:Demo.Known.Widget.Count)
                Inline property: <xref:Demo.Known.Widget.Title>
                """;
            var xrefTexts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                [Path.GetFullPath(xrefEmptyMd)] = "",
                [Path.GetFullPath(xrefMd)] = xrefText
            };

            // BuildBacked with siteBaseUrl
            var rXrefBuilt = h.New(reportType);
            h.InvokeStatic(v, "ValidateXrefMemberLinks", tempDir, xrefFiles, MakeReader(xrefTexts), "https://docs.example.test", apiModel, Enum.Parse(apiModelSourceType, "BuildBacked"), rXrefBuilt);
            h.Equal(5, ErrorCodes(rXrefBuilt).Count, "BuildBacked flags 3 method + 2 property xrefs (deduped)");
            h.True(ErrorMessages(rXrefBuilt).All(m => m.Contains("https://docs.example.test/xrefmap.yml")), "siteBaseUrl guidance present");

            // SourceScan without siteBaseUrl
            var rXrefSource = h.New(reportType);
            h.InvokeStatic(v, "ValidateXrefMemberLinks", tempDir, xrefFiles, MakeReader(xrefTexts), null, apiModel, Enum.Parse(apiModelSourceType, "SourceScan"), rXrefSource);
            h.Equal(3, ErrorCodes(rXrefSource).Count, "SourceScan flags only 3 method xrefs");
            h.True(ErrorMessages(rXrefSource).All(m => m.Contains("Set `build.sitemap.baseUrl`")), "fallback guidance when siteBaseUrl null");

            // Direct IsXrefMemberUid empty string branch
            h.False((bool)h.InvokeStatic(v, "IsXrefMemberUid", "", new HashSet<string>(), new HashSet<string>(), Enum.Parse(apiModelSourceType, "BuildBacked"))!, "empty uid returns false");
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }
}
