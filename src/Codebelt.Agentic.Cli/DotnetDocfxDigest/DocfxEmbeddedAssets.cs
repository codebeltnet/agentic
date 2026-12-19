using System.Reflection;

namespace Codebelt.Agentic.Cli.DotnetDocfxDigest;

internal static class DocfxEmbeddedAssets
{
    private const string ResourcePrefix = "DotnetDocfxDigest.";

    private static readonly Lazy<string> CachedToolFingerprint = new(ResolveToolFingerprint);

    public static string ToolFingerprint => CachedToolFingerprint.Value;

    public static string Read(string fileName)
    {
        var assembly = typeof(DocfxEmbeddedAssets).Assembly;
        var resourceName = ResourcePrefix + fileName;
        using var stream = assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"Embedded DocFX asset '{resourceName}' was not found in '{assembly.GetName().Name}'.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static string ResolveToolFingerprint()
    {
        var assembly = typeof(DocfxEmbeddedAssets).Assembly;
        foreach (var metadata in assembly.GetCustomAttributes<AssemblyMetadataAttribute>())
        {
            if (string.Equals(metadata.Key, "DocfxToolFingerprint", StringComparison.Ordinal)
                && !string.IsNullOrWhiteSpace(metadata.Value))
            {
                return metadata.Value;
            }
        }

        return assembly.ManifestModule.ModuleVersionId.ToString("N");
    }
}
