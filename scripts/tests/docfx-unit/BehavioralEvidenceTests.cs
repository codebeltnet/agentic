using System.Collections;
using System.Text;
using System.Text.Json;

internal static class BehavioralEvidenceTests
{
    public static void Run(DocfxTestHost h)
    {
        var v = h.Type("DocfxBehavioralEvidence");
        var sectionType = h.Type("OverwriteSection");
        var fenceType = h.Type("SampleFence");
        var candidateType = h.Type("ConsumerApiCandidateReport");

        static JsonElement ParseJson(string json)
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.Clone();
        }

        object MakeCandidate(
            string identity,
            string declaringType = "Demo.ReaderExtensions",
            string ns = "Demo",
            string methodName = "CreateReader",
            string owningPackage = "Demo.Core",
            string sourceLocation = "src/Demo.Core/ReaderExtensions.cs:14",
            string scope = "direct",
            string kind = "extension-factory",
            bool eligible = true,
            string? relatedSymbol = null)
        {
            var c = h.New(candidateType);
            h.Set(c, "MethodIdentity", identity);
            h.Set(c, "DeclaringType", declaringType);
            h.Set(c, "Namespace", ns);
            h.Set(c, "MethodName", methodName);
            h.Set(c, "IsExtensionMethod", true);
            h.Set(c, "ExtendedType", "System.String");
            h.Set(c, "OwningPackage", owningPackage);
            h.Set(c, "OwningProject", "src/Demo.Core/Demo.Core.csproj");
            h.Set(c, "SourceLocation", sourceLocation);
            h.Set(c, "RelationshipScope", scope);
            h.Set(c, "RelationshipKind", kind);
            h.Set(c, "IndirectUsageEligible", eligible);
            h.Set(c, "RelatedSymbol", relatedSymbol);
            h.Set(c, "Evidence", "returns Demo.TokenReader");
            return c;
        }

        object MakeCandidateList(params object[] items)
        {
            var list = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(candidateType))!;
            foreach (var item in items) { list.Add(item); }
            return list;
        }

        // 0. ReadJsonString & ReadJsonStringArray
        var sampleObj = ParseJson("""{"s":"val","n":42,"arr":[" a "," ",99,"b"],"notArr":"x"}""");
        h.Equal("val", (string?)h.InvokeStatic(v, "ReadJsonString", sampleObj, "s"), "ReadJsonString string");
        h.Equal<string?>(null, (string?)h.InvokeStatic(v, "ReadJsonString", sampleObj, "n"), "ReadJsonString non-string");
        h.Equal<string?>(null, (string?)h.InvokeStatic(v, "ReadJsonString", sampleObj, "missing"), "ReadJsonString missing");
        var arrRes = (List<string>)h.InvokeStatic(v, "ReadJsonStringArray", sampleObj, "arr")!;
        h.Equal("a,b", string.Join(",", arrRes), "ReadJsonStringArray trims and skips blank/non-string");
        h.Equal(0, ((List<string>)h.InvokeStatic(v, "ReadJsonStringArray", sampleObj, "notArr")!).Count, "ReadJsonStringArray non-array");
        h.Equal(0, ((List<string>)h.InvokeStatic(v, "ReadJsonStringArray", sampleObj, "missing")!).Count, "ReadJsonStringArray missing");

        // 1. ResolveSectionBodyForFence
        var sections = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(sectionType))!;
        sections.Add(h.New(sectionType, "a.md", "Demo.A", "Body A", true, 5, 12));
        sections.Add(h.New(sectionType, "a.md", "Demo.B", "Body B open-ended", true, 20, 0));
        var fInA = h.New(fenceType, "a.md", 0, 8, "var x = 1;");
        var fInB = h.New(fenceType, "a.md", 1, 25, "var y = 2;");
        var fOutside = h.New(fenceType, "a.md", 2, 2, "var z = 3;");
        h.Equal("Body A", (string)h.InvokeStatic(v, "ResolveSectionBodyForFence", sections, fInA, "Full")!, "matching bounded section");
        h.Equal("Body B open-ended", (string)h.InvokeStatic(v, "ResolveSectionBodyForFence", sections, fInB, "Full")!, "matching BodyEndLine==0 section");
        h.Equal("Full", (string)h.InvokeStatic(v, "ResolveSectionBodyForFence", sections, fOutside, "Full")!, "fallback to full markdown");

        // 2. ComputeClaimSha256 & ComputeSha256Hex
        var hashA = (string)h.InvokeStatic(v, "ComputeSha256Hex", "hello")!;
        h.Equal("2CF24DBA5FB0A30E26E83B2AC5B9E29E1B161E5C1FA7425E73043362938B9824", hashA, "SHA-256 hex uppercase");

        var claim1 = (string)h.InvokeStatic(v, "ComputeClaimSha256",
            "Expected output:   \r\n<!-- docfx-run-actions:start -->\n<div>btn1</div>\n<!-- docfx-run-actions:end -->\r```csharp\nConsole.WriteLine(1);\n```\n```text\nok\n```\t")!;
        var claim2 = (string)h.InvokeStatic(v, "ComputeClaimSha256",
            "Expected output:\n<!-- docfx-run-actions:start -->\n<div>btn2</div>\n<!-- docfx-run-actions:end -->\n```cs\nConsole.WriteLine(999);\n```\n```text\nok\n```")!;
        var claim3 = (string)h.InvokeStatic(v, "ComputeClaimSha256",
            "Expected output:\n```text\nchanged\n```")!;
        h.Equal(claim1, claim2, "run-actions block, trailing spaces, EOLs, and C# fence edits do not alter claimSha256");
        h.True(claim1 != claim3, "non-C# expected output fence edit invalidates claimSha256");

        // 3. CanonicalizeJsonElement
        var canonA = (string)h.InvokeStatic(v, "CanonicalizeJsonElement", ParseJson("""{"b":2,"a":[true,null,"x",{"z":1,"y":2}]}"""))!;
        var canonB = (string)h.InvokeStatic(v, "CanonicalizeJsonElement", ParseJson("""{"a":[true,null,"x",{"y":2,"z":1}],"b":2}"""))!;
        h.Equal(canonA, canonB, "canonical JSON sorts object keys recursively while preserving array order");

        // 4. AppendRecipeDependencyFingerprint
        var sb = new StringBuilder();
        h.InvokeStatic(v, "AppendRecipeDependencyFingerprint", sb, null, ParseJson("123"));
        h.Equal(string.Empty, sb.ToString(), "null and non-object entries append nothing");

        var richSettings = ParseJson("""
        {
          "repository": "acme/repo",
          "commit": "abc123",
          "project": "src/App.csproj",
          "test": "AppTest",
          "framework": "net10.0",
          "image": "mcr.microsoft.com/dotnet/sdk:10.0",
          "csrunImage": "ghcr.io/codebeltnet/csrun:10",
          "manifest": {
            "framework": "net9.0",
            "sdk": "Microsoft.NET.Sdk",
            "dependsOn": ["Z.Pkg", "A.Pkg", 42]
          },
          "hostHarness": {
            "framework": "net8.0",
            "sdk": "Microsoft.NET.Sdk.Web",
            "dependsOn": ["B.Pkg"]
          }
        }
        """);
        var emptyManifestObj = ParseJson("""{"manifest": {}, "hostHarness": {}}""");
        h.InvokeStatic(v, "AppendRecipeDependencyFingerprint", sb, richSettings, emptyManifestObj);
        var fpText = sb.ToString();
        h.Contains("settings.repository=acme/repo", fpText, "repository fingerprinted");
        h.Contains("settings.commit=abc123", fpText, "commit fingerprinted");
        h.Contains("settings.csrunImage=ghcr.io/codebeltnet/csrun:10", fpText, "csrunImage fingerprinted");
        h.Contains("settings.manifest.framework=net9.0", fpText, "manifest framework fingerprinted");
        h.Contains("settings.manifest.sdk=Microsoft.NET.Sdk", fpText, "manifest sdk fingerprinted");
        h.Contains("settings.manifest.dependsOn=A.Pkg;Z.Pkg", fpText, "dependsOn sorted and non-strings ignored");
        h.Contains("settings.hostHarness.framework=net8.0", fpText, "hostHarness framework fingerprinted");
        h.Contains("settings.hostHarness.dependsOn=B.Pkg", fpText, "hostHarness dependsOn fingerprinted");

        // 5. ClassifyBehavioralTopology: every branch
        (string Topology, bool Applicable, List<string> Transports) Classify(
            JsonElement? settings, JsonElement? manifest, bool hasSampleContext, bool standalone, bool isTest)
        {
            var res = h.InvokeStatic(v, "ClassifyBehavioralTopology", settings, manifest, hasSampleContext, standalone, isTest)!;
            var t = res.GetType();
            return (
                (string)t.GetField("Item1")!.GetValue(res)!,
                (bool)t.GetField("Item2")!.GetValue(res)!,
                (List<string>)t.GetField("Item3")!.GetValue(res)!
            );
        }

        // Settings: intrinsicLimitation
        var cIntrinsic = Classify(ParseJson("""{"intrinsicLimitation":"Requires hardware HSM"}"""), null, false, true, false);
        h.Equal("intrinsic", cIntrinsic.Topology, "intrinsic topology");
        h.False(cIntrinsic.Applicable, "intrinsic not execution applicable");
        h.Equal(0, cIntrinsic.Transports.Count, "intrinsic has no transports");

        // Settings: repository + unsupportedTransports (one valid reason, one blank ignored) + net48 framework
        var cRepoNet48 = Classify(
            ParseJson("""{"repository":"acme/demo","framework":"net48","unsupportedTransports":{"native":" ","custom":"reason"}}"""),
            null, false, false, false);
        h.Equal("repository", cRepoNet48.Topology, "settings repository topology");
        h.True(cRepoNet48.Applicable, "repository executable");
        h.Equal("native", string.Join(",", cRepoNet48.Transports), "net48 excludes docker, blank unsupported reason ignored");

        // Settings: mode=host with framework from hostHarness (net472 -> native only)
        var cHostMode = Classify(
            ParseJson("""{"mode":"host","hostHarness":{"framework":"net472"}}"""),
            null, false, false, false);
        h.Equal("host", cHostMode.Topology, "settings mode=host");
        h.Equal("native", string.Join(",", cHostMode.Transports), "hostHarness net472 excludes docker");

        // Settings: hostHarness object without mode=host + unsupported native -> docker only
        var cHostHarness = Classify(
            ParseJson("""{"hostHarness":{"entry":"Program.cs"},"unsupportedTransports":{"native":"Linux container only"}}"""),
            null, false, false, false);
        h.Equal("host", cHostHarness.Topology, "settings hostHarness object");
        h.Equal("docker", string.Join(",", cHostHarness.Transports), "unsupported native leaves docker");

        // Settings: manifest.mode == test vs console + framework from settings.manifest
        var cSettingsTest = Classify(
            ParseJson("""{"manifest":{"mode":"test","framework":"net10.0"}}"""),
            null, false, false, false);
        h.Equal("standalone-test", cSettingsTest.Topology, "settings manifest test");
        h.Equal("native,docker", string.Join(",", cSettingsTest.Transports), "net10.0 allows native and docker");

        var cSettingsConsole = Classify(
            ParseJson("""{"manifest":{"mode":"console"}}"""),
            ParseJson("""{"framework":"net48","transports":["native","docker","native","",123]}"""),
            false, false, false);
        h.Equal("standalone-console", cSettingsConsole.Topology, "settings manifest console");
        h.Equal("native", string.Join(",", cSettingsConsole.Transports), "manifest explicit transports deduped & filtered by net48");

        // Manifest explicit transports all filtered out -> fallback to BuildTransports default (empty when both unsupported)
        var cAllUnsupported = Classify(
            ParseJson("""{"repository":"x","unsupportedTransports":{"native":"no","docker":"no"}}"""),
            ParseJson("""{"transports":["native","docker"]}"""),
            false, false, false);
        h.Equal(0, cAllUnsupported.Transports.Count, "all transports unsupported yields empty list");

        // Manifest strategies: repository, host, standalone (test, console, missing nested manifest) + framework from manifest.manifest
        var cManRepo = Classify(null, ParseJson("""{"strategy":"repository","manifest":{"framework":"net48"}}"""), false, false, false);
        h.Equal("repository", cManRepo.Topology, "manifest strategy repository");
        h.Equal("native", string.Join(",", cManRepo.Transports), "manifest.manifest net48 excludes docker");

        var cManHost = Classify(null, ParseJson("""{"strategy":"host"}"""), false, false, false);
        h.Equal("host", cManHost.Topology, "manifest strategy host");
        h.Equal("native,docker", string.Join(",", cManHost.Transports), "manifest host default transports");

        var cManStandaloneTest = Classify(null, ParseJson("""{"strategy":"standalone","manifest":{"mode":"test"}}"""), false, false, false);
        h.Equal("standalone-test", cManStandaloneTest.Topology, "manifest standalone test");

        var cManStandaloneConsole = Classify(null, ParseJson("""{"strategy":"standalone"}"""), false, false, false);
        h.Equal("standalone-console", cManStandaloneConsole.Topology, "manifest standalone without nested manifest defaults console");

        var cManStandaloneNullManifest = Classify(null, ParseJson("""{"strategy":"standalone","manifest":null}"""), false, false, false);
        h.Equal("standalone-console", cManStandaloneNullManifest.Topology, "manifest standalone with non-object manifest defaults console");

        // Context / syntax fallbacks (settings object with no matching keys falls through to manifest/context/syntax)
        var cProjectBound = Classify(ParseJson("{}"), ParseJson("""{"strategy":"unknown"}"""), true, true, true);
        h.Equal("project-bound", cProjectBound.Topology, "sample context yields project-bound");
        h.False(cProjectBound.Applicable, "project-bound not execution applicable");

        var cSyntaxTest = Classify(null, null, false, false, true);
        h.Equal("standalone-test", cSyntaxTest.Topology, "test syntax fallback");
        h.True(cSyntaxTest.Applicable, "test syntax executable");

        var cSyntaxConsole = Classify(null, null, false, true, false);
        h.Equal("standalone-console", cSyntaxConsole.Topology, "standalone syntax fallback");
        h.True(cSyntaxConsole.Applicable, "standalone syntax executable");

        var cLibrary = Classify(null, null, false, false, false);
        h.Equal("library-snippet", cLibrary.Topology, "library-snippet fallback");
        h.False(cLibrary.Applicable, "library-snippet not executable");

        // 6. CountOpenBehavioralFindings
        h.Equal(0, (int)h.InvokeStatic(v, "CountOpenBehavioralFindings", ParseJson("{}"))!, "no findings property");
        h.Equal(0, (int)h.InvokeStatic(v, "CountOpenBehavioralFindings", ParseJson("""{"findings":"not-array"}"""))!, "non-array findings");
        var mixedFindings = ParseJson("""
        {
          "findings": [
            "Open string finding",
            "   ",
            42,
            {"id":"F1","resolved":true},
            {"id":"F2","status":"resolved"},
            {"id":"F3","status":"repaired"},
            {"id":"F4","status":"already-resolved"},
            {"id":"F5","status":"inapplicable"},
            {"id":"F6","status":"open"},
            {"id":"F7"}
          ]
        }
        """);
        h.Equal(3, (int)h.InvokeStatic(v, "CountOpenBehavioralFindings", mixedFindings)!, "counts open string + 2 open objects");

        // 7. IsSubstantiveBehavioralText
        h.False((bool)h.InvokeStatic(v, "IsSubstantiveBehavioralText", null, 4)!, "null text");
        h.False((bool)h.InvokeStatic(v, "IsSubstantiveBehavioralText", "   ", 4)!, "whitespace text");
        h.False((bool)h.InvokeStatic(v, "IsSubstantiveBehavioralText", "abc", 4)!, "below min length");
        h.False((bool)h.InvokeStatic(v, "IsSubstantiveBehavioralText", "looks good!", 4)!, "placeholder rejected");
        h.False((bool)h.InvokeStatic(v, "IsSubstantiveBehavioralText", "N/A", 2)!, "N/A rejected");
        h.True((bool)h.InvokeStatic(v, "IsSubstantiveBehavioralText", "Parses JSON tokens into fields.", 8)!, "substantive text accepted");

        // 8. IsTransportOnlyObservation
        h.True((bool)h.InvokeStatic(v, "IsTransportOnlyObservation", "Process exited with exit code 0.")!, "exit code 0 rejected");
        h.True((bool)h.InvokeStatic(v, "IsTransportOnlyObservation", "Native and docker transports verified.")!, "transports verified rejected");
        h.True((bool)h.InvokeStatic(v, "IsTransportOnlyObservation", "cached native verification is green")!, "cached status rejected");
        h.False((bool)h.InvokeStatic(v, "IsTransportOnlyObservation", "Console printed 'Sum=42' matching the expected arithmetic output.")!, "concrete behavior accepted");

        // 9. ContainsCaseInsensitiveIdentifier, ReferencesAnyCandidate, HasSubstantiveAssessmentRationale, HasRecordedConsumerApiAssessment
        h.False((bool)h.InvokeStatic(v, "ContainsCaseInsensitiveIdentifier", "hello world", "")!, "empty identifier false");
        h.False((bool)h.InvokeStatic(v, "ContainsCaseInsensitiveIdentifier", "MyCreateReaderEx _CreateReader CreateReader_2", "CreateReader")!, "boundary rejects embedded identifiers");
        h.True((bool)h.InvokeStatic(v, "ContainsCaseInsensitiveIdentifier", "MyCreateReaderEx then call createreader(x)", "CreateReader")!, "skips embedded match and matches standalone identifier");

        var cand1 = MakeCandidate("Demo.ReaderExtensions.CreateReader(System.String)");
        var candNoColon = MakeCandidate("Demo.Other.Build()", declaringType: "Demo.Other", methodName: "Build", sourceLocation: "BuilderFile.cs");
        var candEmptyLoc = MakeCandidate("Demo.Bare.Run()", declaringType: "Demo.Bare", methodName: "Run", sourceLocation: "");
        var cands = MakeCandidateList(cand1);

        h.False((bool)h.InvokeStatic(v, "ReferencesAnyCandidate", "  ", cands)!, "blank text references nothing");
        h.True((bool)h.InvokeStatic(v, "ReferencesAnyCandidate", "Assessed Demo.ReaderExtensions.CreateReader(System.String) directly.", cands)!, "matches MethodIdentity");
        h.True((bool)h.InvokeStatic(v, "ReferencesAnyCandidate", "Checked CreateReader helper before composing.", cands)!, "matches MethodName");
        h.True((bool)h.InvokeStatic(v, "ReferencesAnyCandidate", "Reviewed ReaderExtensions implementation.", cands)!, "matches DeclaringType simple name");
        h.True((bool)h.InvokeStatic(v, "ReferencesAnyCandidate", "Inspected ReaderExtensions.cs source file.", cands)!, "matches SourceLocation file name with :line");
        h.True((bool)h.InvokeStatic(v, "ReferencesAnyCandidate", "Checked BuilderFile.cs directly.", MakeCandidateList(candNoColon))!, "matches SourceLocation without colon");
        h.False((bool)h.InvokeStatic(v, "ReferencesAnyCandidate", "Unrelated text with no match.", MakeCandidateList(candEmptyLoc))!, "no match with empty SourceLocation");

        h.False((bool)h.InvokeStatic(v, "HasSubstantiveAssessmentRationale", "short", cands)!, "rationale < 20 chars false");
        h.False((bool)h.InvokeStatic(v, "HasSubstantiveAssessmentRationale", "src/Demo.Core/ReaderExtensions.cs:14 CreateReader Demo.Core ok verified", cands)!, "candidate tokens and stopwords alone < 4 words");
        h.True((bool)h.InvokeStatic(v, "HasSubstantiveAssessmentRationale", "Reviewed CreateReader in src/Demo.Core/ReaderExtensions.cs:14; lower-level composition is intentional because callers configure custom buffer pools.", cands)!, "substantive rationale >= 4 words");

        // HasRecordedConsumerApiAssessment: authoritativeEvidence, consumerApiAssessment, resolved finding early return, unresolved finding skipped, non-object skipped, empty resolved finding skipped
        h.True((bool)h.InvokeStatic(v, "HasRecordedConsumerApiAssessment",
            ParseJson("""{"authoritativeEvidence":"Reviewed CreateReader; lower-level composition is intentional because custom streaming options are demonstrated."}"""),
            cands)!, "assessed via authoritativeEvidence");
        h.True((bool)h.InvokeStatic(v, "HasRecordedConsumerApiAssessment",
            ParseJson("""{"consumerApiAssessment":"Evaluated ReaderExtensions and retained direct constructor because the page documents lifecycle disposal semantics."}"""),
            cands)!, "assessed via consumerApiAssessment");
        h.True((bool)h.InvokeStatic(v, "HasRecordedConsumerApiAssessment",
            ParseJson("""{"findings":["str",{"id":"F_FALSE","resolved":false,"notes":"CreateReader skipped because of custom buffer ownership."},{"id":"F0","status":"open","notes":"CreateReader skipped because of custom buffer ownership."},{"id":"F1","status":"resolved"},{"id":"F2","resolved":true,"rationale":"Evaluated CreateReader and retained direct construction because the documented type exposes custom streaming controls."}]}"""),
            cands)!, "assessed via resolved finding (early return)");
        h.True((bool)h.InvokeStatic(v, "HasRecordedConsumerApiAssessment",
            ParseJson("""{"findings":[{"status":"inapplicable","summary":"Evaluated CreateReader and retained direct construction because the page documents low-level buffer allocation."}]}"""),
            cands)!, "assessed via inapplicable finding status");
        h.True((bool)h.InvokeStatic(v, "HasRecordedConsumerApiAssessment",
            ParseJson("""{"authoritativeEvidence":"Lower-level composition is intentional because custom streaming options are required.","findings":[{"resolved":true,"notes":"CreateReader"}]}"""),
            cands)!, "combined authoritativeEvidence + resolved finding satisfies assessment");
        h.False((bool)h.InvokeStatic(v, "HasRecordedConsumerApiAssessment",
            ParseJson("""{"authoritativeEvidence":"General source review completed without mentioning alternatives."}"""),
            cands)!, "unreferenced candidate fails assessment");
    }
}
