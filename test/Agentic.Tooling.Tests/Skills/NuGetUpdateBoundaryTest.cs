using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests.Skills;

/// <summary>
/// What dotnet-nuget-update accepts and reads, tested in-process: only a literal version is written into a project
/// file, an import never leads outside the repository, and apply manages versions the way each central file decides.
/// </summary>
[Trait("Category", "Integration")]
public sealed class NuGetUpdateBoundaryTest(ITestOutputHelper output) : Test(output)
{
    [Theory]
    [InlineData("1.0.1\\\" Condition=\\\"false")]
    [InlineData("[1.0,2.0)")]
    [InlineData("$(NextVersion)")]
    [InlineData("1.0.*")]
    [InlineData("1.0.1\\n")]
    [InlineData(" 1.0.1")]
    public void ParseUpdates_ShouldRefuseAToVersionThatIsNotALiteral(string to)
    {
        var error = Assert.Throws<ArgumentException>(() => Commands.ParseUpdates($$"""{"id":"A","from":"1.0.0","to":"{{to}}"}"""));
        Assert.Contains("not a literal NuGet version", error.Message);
    }

    [Fact]
    public void ParseUpdates_ShouldAcceptAPrereleaseWithBuildMetadata()
    {
        Assert.Equal("1.0.1-beta.1+sha.5", Assert.Single(Commands.ParseUpdates("""{"id":"A","from":"1.0.0","to":"1.0.1-beta.1+sha.5"}""")).To);
    }

    [Fact]
    public void TargetFrameworks_ShouldNotFollowAnImportIntoASiblingThatSharesTheRootPrefix()
    {
        using var temp = new TempDirectory();
        var root = Directory.CreateDirectory(temp.File("repo")).FullName;
        var sibling = Directory.CreateDirectory(temp.File("repo-outside")).FullName;
        File.WriteAllText(Path.Combine(sibling, "escape.props"), "<Project><PropertyGroup><Framework>net99.0</Framework></PropertyGroup></Project>");
        File.WriteAllText(Path.Combine(root, "App.csproj"), """<Project><Import Project="../repo-outside/escape.props" /><PropertyGroup><TargetFramework>$(Framework)</TargetFramework></PropertyGroup></Project>""");

        var result = Commands.TargetFrameworks(root);

        Assert.DoesNotContain("net99.0", result.ToJsonString());
        Assert.Contains("$(Framework)", result["unresolvedTokens"]!.ToJsonString());
    }

    [Fact]
    public void Apply_ShouldUseProjectManagementWhenTheRetainedCentralFileTurnsItOff()
    {
        using var temp = new TempDirectory();
        var root = temp.Path;
        File.WriteAllText(Path.Combine(root, "Directory.Packages.props"), "<Project><PropertyGroup><ManagePackageVersionsCentrally>false</ManagePackageVersionsCentrally></PropertyGroup></Project>\n");
        File.WriteAllText(Path.Combine(root, "App.csproj"), "<Project>\n  <ItemGroup>\n    <PackageReference Include=\"A\" Version=\"1.0.0\" />\n  </ItemGroup>\n</Project>\n");

        var result = Commands.Apply(root, Commands.ParseUpdates("""{"id":"A","from":"1.0.0","to":"1.0.1"}"""), dryRun: false);

        Assert.Equal("project", (string?)result["mode"]);
        Assert.Equal("applied", (string?)result["results"]![0]!["outcome"]);
        Assert.Contains("Version=\"1.0.1\"", File.ReadAllText(Path.Combine(root, "App.csproj")));
    }

    [Fact]
    public void Apply_ShouldUpdateANestedCentralFileWhenTheRepositoryRootHasNone()
    {
        using var temp = new TempDirectory();
        var root = temp.Path;
        var nested = Directory.CreateDirectory(Path.Combine(root, "src", "A")).FullName;
        File.WriteAllText(Path.Combine(nested, "Directory.Packages.props"), "<Project>\n  <ItemGroup>\n    <PackageVersion Include=\"A\" Version=\"1.0.0\" />\n  </ItemGroup>\n</Project>\n");
        File.WriteAllText(Path.Combine(nested, "A.csproj"), "<Project>\n  <ItemGroup>\n    <PackageReference Include=\"A\" />\n  </ItemGroup>\n</Project>\n");
        var sourceFile = Path.Combine("src", "A", "Directory.Packages.props").Replace("\\", "\\\\");

        var result = Commands.Apply(root, Commands.ParseUpdates($$"""{"id":"A","from":"1.0.0","to":"1.0.1","sourceFile":"{{sourceFile}}"}"""), dryRun: false);

        Assert.Equal("central", (string?)result["mode"]);
        Assert.Equal("applied", (string?)result["results"]![0]!["outcome"]);
        Assert.Contains("Version=\"1.0.1\"", File.ReadAllText(Path.Combine(nested, "Directory.Packages.props")));
    }

    [Fact]
    public void Apply_ShouldUpdateAProjectVersionThatNoNestedCentralFileDeclares()
    {
        using var temp = new TempDirectory();
        var root = temp.Path;
        var nested = Directory.CreateDirectory(Path.Combine(root, "src", "B")).FullName;
        File.WriteAllText(Path.Combine(nested, "Directory.Packages.props"), "<Project>\n  <ItemGroup>\n    <PackageVersion Include=\"B\" Version=\"2.0.0\" />\n  </ItemGroup>\n</Project>\n");
        File.WriteAllText(Path.Combine(root, "App.csproj"), "<Project>\n  <ItemGroup>\n    <PackageReference Include=\"A\" Version=\"1.0.0\" />\n  </ItemGroup>\n</Project>\n");

        var result = Commands.Apply(root, Commands.ParseUpdates("""[{"id":"A","from":"1.0.0","to":"1.0.1"},{"id":"B","from":"2.0.0","to":"2.0.1"}]"""), dryRun: false);

        Assert.All(result["results"]!.AsArray(), item => Assert.Equal("applied", (string?)item!["outcome"]));
        Assert.Contains("Version=\"1.0.1\"", File.ReadAllText(Path.Combine(root, "App.csproj")));
        Assert.Contains("Version=\"2.0.1\"", File.ReadAllText(Path.Combine(nested, "Directory.Packages.props")));
    }
}
