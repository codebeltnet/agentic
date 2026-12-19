using System.Reflection;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Docfx.Tests;

/// <summary>Verifies the packaged DocFX assets and scoped tool fingerprint embedded in <c>Codebelt.Agentic.Cli</c>.</summary>
public sealed class DocfxPackagePinTest(ITestOutputHelper output) : Test(output)
{
    [Fact]
    public void EmbeddedAssets_ShouldMatchCanonicalSourceFiles()
    {
        foreach (var fileName in new[] { "BuildRunActions.ps1", "run-actions.js" })
        {
            var expected = File.ReadAllText(Path.Combine(RepositoryPaths.DocfxAssets, fileName));
            var actual = DocfxEmbeddedAssets.Read(fileName);
            Assert.Equal(expected.ReplaceLineEndings("\n"), actual.ReplaceLineEndings("\n"));
        }
    }

    [Fact]
    public void ToolFingerprint_ShouldBePopulatedFromScopedBuildMetadata()
    {
        var metadata = typeof(DocfxEmbeddedAssets).Assembly
            .GetCustomAttributes<AssemblyMetadataAttribute>()
            .SingleOrDefault(attribute => string.Equals(attribute.Key, "DocfxToolFingerprint", StringComparison.Ordinal));

        Assert.NotNull(metadata);
        Assert.False(string.IsNullOrWhiteSpace(metadata.Value));
        Assert.Equal(metadata.Value, DocfxEmbeddedAssets.ToolFingerprint);
    }
}
