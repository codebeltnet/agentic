using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests.Skills;

/// <summary>
/// In-process tests of <c>skills/dotnet-csrun/scripts/SampleArtifacts.cs</c>, the deterministic logic behind
/// <c>sample-tools.cs identity|pair|extract-manifest|replace-region</c>. The project compiles the skill's own source, so these
/// tests exercise the distributed implementation; <see cref="CsrunCommandLineTest"/> covers the command-line contract.
/// </summary>
public partial class CsrunSampleArtifactsTest : Test
{
    private const string SpecialSource = "using System;\r\nConsole.WriteLine(\"\"\"\r\n'@\r\n$value æøå 世界 \"C#\"\r\n\"\"\" );";

    public CsrunSampleArtifactsTest(ITestOutputHelper output) : base(output)
    {
    }

    public static TheoryData<string> SourceFixtures() => new(Csrun.SourceFixtures());

    public static TheoryData<string, string> SemanticChanges() => new()
    {
        { "source", "SourceSha256" },
        { "framework", "ManifestSha256" },
        { "dependsOn", "ManifestSha256" },
        { "sdk", "ManifestSha256" },
        { "frameworkReferences", "ManifestSha256" },
        { "schemaVersion", "ManifestSha256" },
        { "mode", "ManifestSha256" },
    };

    public static TheoryData<string> Encodings() => new("utf-8-bom", "utf-8", "utf-16le-bom", "utf-16be-bom");

    [Fact]
    public void PublishedStandaloneExample_ShouldMatchTheGeneratedPairAndTheExecutedSource()
    {
        var published = File.ReadAllText(Path.Combine(Csrun.Root, "references", "standalone-example.md"));
        var blocks = PowerShellFences().Matches(published);
        var hostJson = Csrun.Fixture("standalone-host.json");
        var identity = SampleArtifacts.ComputeIdentity(hostJson);
        var pair = SampleArtifacts.BuildExecutionPair(hostJson, Csrun.Image, enginePath: null);

        Assert.Equal(2, blocks.Count);
        string[] expected = [pair.Native, pair.Docker];
        for (var index = 0; index < expected.Length; index++)
        {
            var block = blocks[index].Groups[1].Value;
            Assert.Equal(Csrun.Lf(expected[index]).TrimEnd('\n'), Csrun.Lf(block).TrimEnd('\n'));
            Assert.Equal(identity.ManifestSha256, SampleArtifacts.ComputeIdentity(SampleArtifacts.ExtractWrapperManifest(block)).ManifestSha256);
        }

        var displayed = CSharpFence().Match(published).Groups[1].Value;
        Assert.Equal(Csrun.Lf(identity.Source), Csrun.Lf(displayed));
    }

    [Theory]
    [MemberData(nameof(SourceFixtures))]
    public void EvalFixture_ShouldRoundTripThroughBothWrappers(string fixture)
    {
        using var temp = new TempDirectory();
        var json = Csrun.Fixture(fixture);
        var source = JsonNode.Parse(json)!["source"]!.GetValue<string>();
        var pair = SampleArtifacts.BuildExecutionPair(json, Csrun.Image, Csrun.WriteFakeEngine(temp));

        foreach (var block in new[] { pair.Native, pair.Docker })
        {
            Assert.StartsWith("& {\n", block, StringComparison.Ordinal);
            Assert.EndsWith("\n}", block.TrimEnd(), StringComparison.Ordinal);
            var actual = SampleArtifacts.ComputeIdentity(SampleArtifacts.ExtractWrapperManifest(block));
            Assert.Equal(pair.ManifestSha256, actual.ManifestSha256);
            Assert.Equal(source, actual.Source);
        }
    }

    [Fact]
    public void SpecialCharacters_ShouldSurviveTheWrapperUnchanged()
    {
        var pair = SampleArtifacts.BuildExecutionPair(SpecialManifest().ToJsonString(), Csrun.Image, enginePath: null);

        var extracted = SampleArtifacts.ComputeIdentity(SampleArtifacts.ExtractWrapperManifest(pair.Native));

        Assert.Equal(SpecialSource, extracted.Source);
    }

    [Theory]
    [MemberData(nameof(SemanticChanges))]
    public void Identity_ShouldChangeWhenASemanticFieldChanges(string field, string hash)
    {
        var baseline = SampleArtifacts.ComputeIdentity(SpecialManifest().ToJsonString());
        var changed = SpecialManifest();
        changed[field] = field switch
        {
            "source" => SpecialSource + " ",
            "framework" => "net11.0",
            "dependsOn" => new JsonArray("xunit.v3@4.0.4"),
            "sdk" => "Microsoft.NET.Sdk",
            "frameworkReferences" => new JsonArray(),
            "schemaVersion" => 2,
            "mode" => "test",
            _ => throw new ArgumentOutOfRangeException(nameof(field)),
        };

        var identity = SampleArtifacts.ComputeIdentity(changed.ToJsonString());

        Assert.NotEqual(Hash(baseline, hash), Hash(identity, hash));
    }

    [Fact]
    public void Identity_ShouldIgnorePropertyOrderAndJsonWhitespace()
    {
        var console = Csrun.Fixture("console.json");
        var source = JsonNode.Parse(console)!["source"]!.GetValue<string>();
        var reordered = new JsonObject { ["source"] = source, ["mode"] = "console", ["schemaVersion"] = 1, ["framework"] = "net10.0" }.ToJsonString();

        Assert.Equal(SampleArtifacts.ComputeIdentity(console).ManifestSha256, SampleArtifacts.ComputeIdentity(reordered).ManifestSha256);
    }

    [Theory]
    [InlineData("{\"mode\":\"console\"}")]
    [InlineData("{\"source\":42}")]
    [InlineData("[\"source\"]")]
    public void Identity_ShouldRejectAManifestWithoutASourceString(string manifest)
    {
        Assert.Throws<InvalidDataException>(() => SampleArtifacts.ComputeIdentity(manifest));
    }

    [Fact]
    public void WrapperDivergence_ShouldChangeTheExtractedSourceIdentity()
    {
        var pair = SampleArtifacts.BuildExecutionPair(Csrun.Fixture("console.json"), Csrun.Image, enginePath: null);
        var diverged = pair.Docker.Replace("WriteLine(42)", "WriteLine(43)", StringComparison.Ordinal);

        var identity = SampleArtifacts.ComputeIdentity(SampleArtifacts.ExtractWrapperManifest(diverged));

        Assert.NotEqual(pair.SourceSha256, identity.SourceSha256);
    }

    [Theory]
    [InlineData("$manifest = $(throw \"must never execute\")")]
    [InlineData("$manifest = \"{\\\"source\\\":\\\"$value\\\"}\"")]
    [InlineData("$manifest = $other")]
    [InlineData("$manifest =\n'{\"source\":\"x\"}'")]
    [InlineData("$manifest = ;")]
    [InlineData("$manifest = '{\"source\":\"x\"}' + $suffix")]
    public void Extraction_ShouldRejectANonLiteralManifestWithoutEvaluatingIt(string block)
    {
        Assert.Throws<InvalidDataException>(() => SampleArtifacts.ExtractWrapperManifest(block));
    }

    [Fact]
    public void Extraction_ShouldRejectMultipleManifestAssignments()
    {
        var pair = SampleArtifacts.BuildExecutionPair(Csrun.Fixture("console.json"), Csrun.Image, enginePath: null);

        Assert.Throws<InvalidDataException>(() => SampleArtifacts.ExtractWrapperManifest(pair.Native + "\n$manifest = '{}'"));
    }

    [Fact]
    public void Pair_ShouldKeepThePublishedNativeAndDockerTransportContracts()
    {
        using var temp = new TempDirectory();
        var pair = SampleArtifacts.BuildExecutionPair(Csrun.Fixture("console.json"), Csrun.Image, Csrun.WriteFakeEngine(temp));

        Assert.Contains("$containerInput | & docker run --rm -i", pair.Docker, StringComparison.Ordinal);
        Assert.Contains("'-ManifestJson'", pair.Native, StringComparison.Ordinal);
    }

    [Fact]
    public void TestManifest_ShouldVerifyTheReleaseAssetAndTheTestOutputInBothTransports()
    {
        using var temp = new TempDirectory();
        var manifest = new JsonObject { ["schemaVersion"] = 1, ["mode"] = "test", ["source"] = "using Xunit;" }.ToJsonString();
        var local = SampleArtifacts.BuildExecutionPair(manifest, Csrun.Image, Csrun.WriteFakeEngine(temp));
        var remote = SampleArtifacts.BuildExecutionPair(manifest, Csrun.Image, enginePath: null);

        foreach (var (remoteBlock, localBlock) in new[] { (remote.Native, local.Native), (remote.Docker, local.Docker) })
        {
            Assert.Contains("releases/latest", remoteBlock, StringComparison.Ordinal);
            Assert.Contains("Get-FileHash", remoteBlock, StringComparison.Ordinal);
            Assert.Contains("Assert-CsrunTestOutput", localBlock, StringComparison.Ordinal);
            Assert.DoesNotMatch("RequirePassingTests|ManifestStdin", localBlock);
            Assert.Equal(local.ManifestJson, SampleArtifacts.ExtractWrapperManifest(localBlock));
        }

        Assert.Contains("--entrypoint pwsh", remote.Docker, StringComparison.Ordinal);
        Assert.Contains("WriteAllBytes($enginePath, $engineBytes)", remote.Docker, StringComparison.Ordinal);
        Assert.Contains("& $enginePath -ManifestJson", remote.Docker, StringComparison.Ordinal);
    }

    [Fact]
    public void EnginePathPair_ShouldUseTheLocalEngineAndKeepThePublishedManifest()
    {
        using var temp = new TempDirectory();
        var engine = Csrun.WriteFakeEngine(temp);
        var console = Csrun.Fixture("console.json");
        var verification = SampleArtifacts.BuildExecutionPair(console, Csrun.Image, engine);
        var published = SampleArtifacts.BuildExecutionPair(console, Csrun.Image, enginePath: null);

        foreach (var (verify, publish) in new[] { (verification.Native, published.Native), (verification.Docker, published.Docker) })
        {
            Assert.DoesNotContain("releases/latest", verify, StringComparison.Ordinal);
            Assert.Contains(Path.GetFullPath(engine), verify, StringComparison.Ordinal);
            Assert.Contains("releases/latest", publish, StringComparison.Ordinal);
            Assert.Equal(SampleArtifacts.ExtractWrapperManifest(publish), SampleArtifacts.ExtractWrapperManifest(verify));
        }

        // Generation needs no execution environment: the published manifest equals the verification manifest.
        Assert.Equal(verification.ManifestJson, SampleArtifacts.ExtractWrapperManifest(published.Native));
    }

    [Theory]
    [MemberData(nameof(Encodings))]
    public void ReplaceRegion_ShouldPreserveEncodingBomAndCrlfAndRejectStaleSource(string encodingName)
    {
        using var temp = new TempDirectory();
        Encoding encoding = encodingName switch
        {
            "utf-8-bom" => new UTF8Encoding(true),
            "utf-8" => new UTF8Encoding(false),
            "utf-16le-bom" => new UnicodeEncoding(false, true),
            _ => new UnicodeEncoding(true, true),
        };
        const string oldText = "Console.WriteLine(DateTime.UnixEpoch.Year)";
        const string newText = "Console.WriteLine(DateTime.UnixEpoch.Year);";
        var original = Csrun.Lf(Csrun.Fixture("repair.md")).Replace("\n", "\r\n", StringComparison.Ordinal);
        var path = temp.File("sample.md");
        File.WriteAllText(path, original, encoding);
        var start = original.IndexOf(oldText, StringComparison.Ordinal);

        SampleArtifacts.ReplaceSourceRegion(path, start, oldText, newText);

        var expected = encoding.GetPreamble().Concat(encoding.GetBytes(original.Replace(oldText, newText, StringComparison.Ordinal))).ToArray();
        Assert.Equal(expected, File.ReadAllBytes(path));
        Assert.Throws<InvalidOperationException>(() => SampleArtifacts.ReplaceSourceRegion(path, start, "stale source", newText));
        Assert.Equal(expected, File.ReadAllBytes(path));
    }

    private static JsonObject SpecialManifest() => new()
    {
        ["schemaVersion"] = 1,
        ["mode"] = "console",
        ["framework"] = "net10.0",
        ["source"] = SpecialSource,
        ["sdk"] = "Microsoft.NET.Sdk.Web",
        ["frameworkReferences"] = new JsonArray("Microsoft.AspNetCore.App"),
        ["dependsOn"] = new JsonArray("xunit.v3@4.0.3"),
    };

    private static string Hash(SampleIdentity identity, string name) => name == "SourceSha256" ? identity.SourceSha256 : identity.ManifestSha256;

    [GeneratedRegex(@"```powershell\r?\n(.*?)\r?\n```", RegexOptions.Singleline)]
    private static partial Regex PowerShellFences();

    [GeneratedRegex(@"```csharp\r?\n(.*?)\r?\n```", RegexOptions.Singleline)]
    private static partial Regex CSharpFence();
}
