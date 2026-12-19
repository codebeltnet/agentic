using System.Text;
using System.Text.Json;
using Codebelt.Extensions.Xunit;
using Xunit;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxBehavioralEvidence;

namespace Agentic.Tooling.Docfx.Tests;

/// <summary>Behavioral evidence: JSON readers, claim and dependency fingerprints, execution topology, open findings, and consumer API assessment.</summary>
public sealed class BehavioralEvidenceTest(ITestOutputHelper output) : Test(output)
{
    private static JsonElement Json(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    private static ConsumerApiCandidateReport Candidate(string identity, string declaringType = "Demo.ReaderExtensions", string methodName = "CreateReader",
        string sourceLocation = "src/Demo.Core/ReaderExtensions.cs:14") => new()
    {
        MethodIdentity = identity,
        DeclaringType = declaringType,
        Namespace = "Demo",
        MethodName = methodName,
        IsExtensionMethod = true,
        ExtendedType = "System.String",
        OwningPackage = "Demo.Core",
        OwningProject = "src/Demo.Core/Demo.Core.csproj",
        SourceLocation = sourceLocation,
        RelationshipScope = "direct",
        RelationshipKind = "extension-factory",
        IndirectUsageEligible = true,
        Evidence = "returns Demo.TokenReader",
    };

    private static readonly List<ConsumerApiCandidateReport> Candidates = [Candidate("Demo.ReaderExtensions.CreateReader(System.String)")];

    [Fact]
    public void JsonReaders_ShouldReadOnlyStringsAndTrimNonBlankArrayItems()
    {
        var sample = Json("""{"s":"val","n":42,"arr":[" a "," ",99,"b"],"notArr":"x"}""");

        Assert.Equal("val", ReadJsonString(sample, "s"));
        Assert.Null(ReadJsonString(sample, "n"));
        Assert.Null(ReadJsonString(sample, "missing"));
        Assert.Equal(["a", "b"], ReadJsonStringArray(sample, "arr"));
        Assert.Empty(ReadJsonStringArray(sample, "notArr"));
        Assert.Empty(ReadJsonStringArray(sample, "missing"));
    }

    [Fact]
    public void ResolveSectionBodyForFence_ShouldUseTheContainingSectionOrTheWholePage()
    {
        List<OverwriteSection> sections = [new("a.md", "Demo.A", "Body A", true, 5, 12), new("a.md", "Demo.B", "Body B open-ended", true, 20, 0)];

        Assert.Equal("Body A", ResolveSectionBodyForFence(sections, new SampleFence("a.md", 0, 8, "var x = 1;"), "Full"));
        Assert.Equal("Body B open-ended", ResolveSectionBodyForFence(sections, new SampleFence("a.md", 1, 25, "var y = 2;"), "Full")); // BodyEndLine 0 is open-ended
        Assert.Equal("Full", ResolveSectionBodyForFence(sections, new SampleFence("a.md", 2, 2, "var z = 3;"), "Full"));
    }

    [Fact]
    public void ClaimFingerprint_ShouldIgnoreRunActionBlocksWhitespaceAndCSharpFencesButNotExpectedOutput()
    {
        var claim1 = ComputeClaimSha256("Expected output:   \r\n<!-- docfx-run-actions:start -->\n<div>btn1</div>\n<!-- docfx-run-actions:end -->\r```csharp\nConsole.WriteLine(1);\n```\n```text\nok\n```\t");
        var claim2 = ComputeClaimSha256("Expected output:\n<!-- docfx-run-actions:start -->\n<div>btn2</div>\n<!-- docfx-run-actions:end -->\n```cs\nConsole.WriteLine(999);\n```\n```text\nok\n```");

        Assert.Equal("2CF24DBA5FB0A30E26E83B2AC5B9E29E1B161E5C1FA7425E73043362938B9824", ComputeSha256Hex("hello"));
        Assert.Equal(claim1, claim2);
        Assert.NotEqual(claim1, ComputeClaimSha256("Expected output:\n```text\nchanged\n```"));
    }

    [Fact]
    public void CanonicalizeJsonElement_ShouldSortKeysRecursivelyAndKeepArrayOrder()
    {
        Assert.Equal(CanonicalizeJsonElement(Json("""{"b":2,"a":[true,null,"x",{"z":1,"y":2}]}""")), CanonicalizeJsonElement(Json("""{"a":[true,null,"x",{"y":2,"z":1}],"b":2}""")));
    }

    [Fact]
    public void AppendRecipeDependencyFingerprint_ShouldFingerprintSettingsManifestAndHostHarness()
    {
        var sb = new StringBuilder();
        AppendRecipeDependencyFingerprint(sb, null, Json("123"));
        Assert.Equal(string.Empty, sb.ToString());

        AppendRecipeDependencyFingerprint(sb, Json("""
            {
              "repository": "acme/repo", "commit": "abc123", "project": "src/App.csproj", "test": "AppTest", "framework": "net10.0",
              "image": "mcr.microsoft.com/dotnet/sdk:10.0", "csrunImage": "ghcr.io/codebeltnet/csrun:10",
              "manifest": { "framework": "net9.0", "sdk": "Microsoft.NET.Sdk", "dependsOn": ["Z.Pkg", "A.Pkg", 42] },
              "hostHarness": { "framework": "net8.0", "sdk": "Microsoft.NET.Sdk.Web", "dependsOn": ["B.Pkg"] }
            }
            """), Json("""{"manifest": {}, "hostHarness": {}}"""));
        var text = sb.ToString();

        Assert.Contains("settings.repository=acme/repo", text);
        Assert.Contains("settings.commit=abc123", text);
        Assert.Contains("settings.csrunImage=ghcr.io/codebeltnet/csrun:10", text);
        Assert.Contains("settings.manifest.framework=net9.0", text);
        Assert.Contains("settings.manifest.sdk=Microsoft.NET.Sdk", text);
        Assert.Contains("settings.manifest.dependsOn=A.Pkg;Z.Pkg", text); // sorted; non-strings ignored
        Assert.Contains("settings.hostHarness.framework=net8.0", text);
        Assert.Contains("settings.hostHarness.dependsOn=B.Pkg", text);
    }

    [Theory]
    [InlineData("""{"intrinsicLimitation":"Requires hardware HSM"}""", null, false, true, false, "intrinsic", false, "")]
    [InlineData("""{"repository":"acme/demo","framework":"net48","unsupportedTransports":{"native":" ","custom":"reason"}}""", null, false, false, false, "repository", true, "native")]
    [InlineData("""{"mode":"host","hostHarness":{"framework":"net472"}}""", null, false, false, false, "host", true, "native")]
    [InlineData("""{"hostHarness":{"entry":"Program.cs"},"unsupportedTransports":{"native":"Linux container only"}}""", null, false, false, false, "host", true, "docker")]
    [InlineData("""{"manifest":{"mode":"test","framework":"net10.0"}}""", null, false, false, false, "standalone-test", true, "native,docker")]
    [InlineData("""{"manifest":{"mode":"console"}}""", """{"framework":"net48","transports":["native","docker","native","",123]}""", false, false, false, "standalone-console", true, "native")]
    [InlineData("""{"repository":"x","unsupportedTransports":{"native":"no","docker":"no"}}""", """{"transports":["native","docker"]}""", false, false, false, "repository", true, "")]
    [InlineData(null, """{"strategy":"repository","manifest":{"framework":"net48"}}""", false, false, false, "repository", true, "native")]
    [InlineData(null, """{"strategy":"host"}""", false, false, false, "host", true, "native,docker")]
    [InlineData(null, """{"strategy":"standalone","manifest":{"mode":"test"}}""", false, false, false, "standalone-test", true, "native,docker")]
    [InlineData(null, """{"strategy":"standalone"}""", false, false, false, "standalone-console", true, "native,docker")]
    [InlineData(null, """{"strategy":"standalone","manifest":null}""", false, false, false, "standalone-console", true, "native,docker")]
    [InlineData("{}", """{"strategy":"unknown"}""", true, true, true, "project-bound", false, null)]
    [InlineData(null, null, false, false, true, "standalone-test", true, null)]
    [InlineData(null, null, false, true, false, "standalone-console", true, null)]
    [InlineData(null, null, false, false, false, "library-snippet", false, null)]
    public void ClassifyBehavioralTopology_ShouldPreferSettingsThenManifestThenContextThenSyntax(string? settings, string? manifest, bool sampleContext, bool standalone, bool test,
        string topology, bool applicable, string? transports)
    {
        var (actualTopology, actualApplicable, actualTransports) = ClassifyBehavioralTopology(settings is null ? null : Json(settings), manifest is null ? null : Json(manifest), sampleContext, standalone, test);

        Assert.Equal(topology, actualTopology);
        Assert.Equal(applicable, actualApplicable);
        if (transports is not null)
        {
            Assert.Equal(transports, string.Join(",", actualTransports));
        }
    }

    [Fact]
    public void CountOpenBehavioralFindings_ShouldCountOpenStringsAndUnresolvedObjects()
    {
        Assert.Equal(0, CountOpenBehavioralFindings(Json("{}")));
        Assert.Equal(0, CountOpenBehavioralFindings(Json("""{"findings":"not-array"}""")));
        Assert.Equal(3, CountOpenBehavioralFindings(Json("""
            {
              "findings": [
                "Open string finding", "   ", 42,
                {"id":"F1","resolved":true}, {"id":"F2","status":"resolved"}, {"id":"F3","status":"repaired"},
                {"id":"F4","status":"already-resolved"}, {"id":"F5","status":"inapplicable"}, {"id":"F6","status":"open"}, {"id":"F7"}
              ]
            }
            """)));
    }

    [Theory]
    [InlineData(null, 4, false)]
    [InlineData("   ", 4, false)]
    [InlineData("abc", 4, false)]
    [InlineData("looks good!", 4, false)] // a placeholder
    [InlineData("N/A", 2, false)]
    [InlineData("Parses JSON tokens into fields.", 8, true)]
    public void IsSubstantiveBehavioralText_ShouldRejectBlankShortAndPlaceholderText(string? text, int minimum, bool expected)
    {
        Assert.Equal(expected, IsSubstantiveBehavioralText(text, minimum));
    }

    [Theory]
    [InlineData("Process exited with exit code 0.", true)]
    [InlineData("Native and docker transports verified.", true)]
    [InlineData("cached native verification is green", true)]
    [InlineData("Console printed 'Sum=42' matching the expected arithmetic output.", false)]
    public void IsTransportOnlyObservation_ShouldRejectObservationsThatOnlyReportTransportStatus(string observation, bool expected)
    {
        Assert.Equal(expected, IsTransportOnlyObservation(observation));
    }

    [Fact]
    public void ContainsCaseInsensitiveIdentifier_ShouldMatchOnlyStandaloneIdentifiers()
    {
        Assert.False(ContainsCaseInsensitiveIdentifier("hello world", ""));
        Assert.False(ContainsCaseInsensitiveIdentifier("MyCreateReaderEx _CreateReader CreateReader_2", "CreateReader"));
        Assert.True(ContainsCaseInsensitiveIdentifier("MyCreateReaderEx then call createreader(x)", "CreateReader"));
    }

    [Fact]
    public void ReferencesAnyCandidate_ShouldMatchIdentityMethodTypeOrSourceFile()
    {
        Assert.False(ReferencesAnyCandidate("  ", Candidates));
        Assert.True(ReferencesAnyCandidate("Assessed Demo.ReaderExtensions.CreateReader(System.String) directly.", Candidates));
        Assert.True(ReferencesAnyCandidate("Checked CreateReader helper before composing.", Candidates));
        Assert.True(ReferencesAnyCandidate("Reviewed ReaderExtensions implementation.", Candidates));
        Assert.True(ReferencesAnyCandidate("Inspected ReaderExtensions.cs source file.", Candidates)); // the file name of a path:line location
        Assert.True(ReferencesAnyCandidate("Checked BuilderFile.cs directly.", [Candidate("Demo.Other.Build()", "Demo.Other", "Build", "BuilderFile.cs")]));
        Assert.False(ReferencesAnyCandidate("Unrelated text with no match.", [Candidate("Demo.Bare.Run()", "Demo.Bare", "Run", "")]));
    }

    [Fact]
    public void HasSubstantiveAssessmentRationale_ShouldNeedFourWordsBeyondCandidateTokens()
    {
        Assert.False(HasSubstantiveAssessmentRationale("short", Candidates));
        Assert.False(HasSubstantiveAssessmentRationale("src/Demo.Core/ReaderExtensions.cs:14 CreateReader Demo.Core ok verified", Candidates));
        Assert.True(HasSubstantiveAssessmentRationale("Reviewed CreateReader in src/Demo.Core/ReaderExtensions.cs:14; lower-level composition is intentional because callers configure custom buffer pools.", Candidates));
    }

    [Theory]
    [InlineData("""{"authoritativeEvidence":"Reviewed CreateReader; lower-level composition is intentional because custom streaming options are demonstrated."}""", true)]
    [InlineData("""{"consumerApiAssessment":"Evaluated ReaderExtensions and retained direct constructor because the page documents lifecycle disposal semantics."}""", true)]
    [InlineData("""{"findings":["str",{"id":"F_FALSE","resolved":false,"notes":"CreateReader skipped because of custom buffer ownership."},{"id":"F0","status":"open","notes":"CreateReader skipped because of custom buffer ownership."},{"id":"F1","status":"resolved"},{"id":"F2","resolved":true,"rationale":"Evaluated CreateReader and retained direct construction because the documented type exposes custom streaming controls."}]}""", true)]
    [InlineData("""{"findings":[{"status":"inapplicable","summary":"Evaluated CreateReader and retained direct construction because the page documents low-level buffer allocation."}]}""", true)]
    [InlineData("""{"authoritativeEvidence":"Lower-level composition is intentional because custom streaming options are required.","findings":[{"resolved":true,"notes":"CreateReader"}]}""", true)]
    [InlineData("""{"authoritativeEvidence":"General source review completed without mentioning alternatives."}""", false)]
    public void HasRecordedConsumerApiAssessment_ShouldNeedARationaleThatNamesACandidate(string entry, bool expected)
    {
        Assert.Equal(expected, HasRecordedConsumerApiAssessment(Json(entry), Candidates));
    }
}
