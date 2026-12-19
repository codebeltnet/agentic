using System.Text.RegularExpressions;
using System.Xml.Linq;
using Agentic.Tooling.Validation;
using Xunit;
using Codebelt.Extensions.Xunit;

namespace Agentic.Tooling.Docfx.Tests;

/// <summary>The tests compile the skill sources against the same packages that docfx.cs pins for consumers.</summary>
public sealed partial class DocfxPackagePinTest(ITestOutputHelper output) : Test(output)
{
    [Fact]
    public void PackageVersions_ShouldMatchTheFileBasedAppPins()
    {
        var directives = File.ReadAllLines(Path.Combine(RepositoryPaths.DocfxScripts, "docfx.cs"));
        var pins = directives
            .Select(line => PackageDirective().Match(line))
            .Where(match => match.Success)
            .ToDictionary(match => match.Groups["id"].Value, match => match.Groups["version"].Value, StringComparer.OrdinalIgnoreCase);
        // A package with one version per target framework has conditional entries; docfx.cs pins the one for its own framework.
        var framework = directives.Select(line => TargetFrameworkDirective().Match(line)).Single(match => match.Success).Groups["tfm"].Value;
        var central = XDocument.Load(Path.Combine(RepositoryPaths.Root, "Directory.Packages.props"))
            .Descendants("PackageVersion")
            .Where(e => ((string?)e.Attribute("Condition") ?? (string?)e.Parent!.Attribute("Condition")) is not { } condition
                || condition.Contains($"'{framework}'", StringComparison.Ordinal))
            .ToDictionary(e => (string)e.Attribute("Include")!, e => (string)e.Attribute("Version")!, StringComparer.OrdinalIgnoreCase);

        Assert.NotEmpty(pins);
        foreach (var (id, version) in pins)
        {
            Assert.True(central.TryGetValue(id, out var centralVersion), $"{id} is pinned by docfx.cs but missing from Directory.Packages.props.");
            Assert.Equal(version, centralVersion);
        }
    }

    [Fact]
    public void EntryPoint_ShouldIncludeEveryModuleThatTheTestsCompile()
    {
        var included = File.ReadLines(Path.Combine(RepositoryPaths.DocfxScripts, "docfx.cs"))
            .Where(line => line.StartsWith("#:include ", StringComparison.Ordinal))
            .Select(line => line["#:include ".Length..].Trim())
            .Order(StringComparer.Ordinal)
            .ToArray();
        var includedModules = included
            .Where(path => path.StartsWith("docfx/", StringComparison.Ordinal))
            .ToArray();
        var vendoredHelpers = included
            .Where(path => !path.StartsWith("docfx/", StringComparison.Ordinal))
            .ToArray();
        var modules = Directory.GetFiles(Path.Combine(RepositoryPaths.DocfxScripts, "docfx"), "*.cs")
            .Select(path => "docfx/" + Path.GetFileName(path))
            .Order(StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(modules, includedModules);
        foreach (var helper in vendoredHelpers)
        {
            // Anything outside docfx/ is a shared helper, vendored from its canonical source and checked for drift.
            Assert.True(VendoredSourceValidation.Canonical.ContainsKey(helper), $"{helper} is included but is not a registered vendored helper.");
            Assert.True(File.Exists(Path.Combine(RepositoryPaths.DocfxScripts, helper)), $"Missing vendored helper {helper}.");
        }
    }

    [GeneratedRegex(@"^#:package\s+(?<id>[^@\s]+)@(?<version>\S+)\s*$")]
    private static partial Regex PackageDirective();

    [GeneratedRegex(@"^#:property\s+TargetFramework=(?<tfm>net\d+)\.\d+\s*$")]
    private static partial Regex TargetFrameworkDirective();
}
