using System.Text.Json.Nodes;
using Agentic.Evals;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests.Evals;

/// <summary>
/// Package containment follows links in every segment, not only the last: eval packages hold model-generated work, so
/// a linked directory inside one must not lead a read or a write outside it.
/// </summary>
public sealed class EvalPathsTest(ITestOutputHelper output) : Test(output)
{
    [Fact]
    public async Task ResolveContainedPath_ShouldRefuseAPathBelowALinkedParentThatLeavesTheContainer()
    {
        using var temp = new TempDirectory();
        var package = temp.File("package");
        var outside = temp.File("outside");
        Directory.CreateDirectory(package);
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "secret.txt"), "secret");
        await DirectoryLink.CreateAsync(Path.Combine(package, "link"), outside);

        Assert.Throws<InvalidOperationException>(() => EvalPaths.ResolveContainedPath(package, "link/secret.txt", "field"));
        Assert.Throws<InvalidOperationException>(() => EvalPaths.ResolveContainedPath(package, "link/new.json", "field", "File", requireExists: false));
        Assert.Equal(Path.Combine(outside, "secret.txt"), EvalPaths.ResolveRealPath(Path.Combine(package, "link", "secret.txt")), ignoreCase: OperatingSystem.IsWindows());
    }

    [Fact]
    public async Task ResolveContainedPath_ShouldAcceptALinkThatStaysInsideTheContainer()
    {
        using var temp = new TempDirectory();
        var package = temp.File("package");
        var real = Path.Combine(package, "real");
        Directory.CreateDirectory(real);
        File.WriteAllText(Path.Combine(real, "result.json"), "{}");
        await DirectoryLink.CreateAsync(Path.Combine(package, "alias"), real);

        var resolved = EvalPaths.ResolveContainedPath(package, "alias/result.json", "field", "File");

        Assert.Equal(Path.Combine(EvalPaths.ResolveRealPath(real), "result.json"), resolved, ignoreCase: OperatingSystem.IsWindows());
    }

    [Fact]
    public async Task RequireInside_ShouldRefuseAWriteTargetBelowALinkedParentAndKeepTheWrittenPath()
    {
        using var temp = new TempDirectory();
        var iteration = temp.File("iteration");
        var outside = temp.File("outside");
        Directory.CreateDirectory(Path.Combine(iteration, "eval-1"));
        Directory.CreateDirectory(outside);
        await DirectoryLink.CreateAsync(Path.Combine(iteration, "eval-1", "out"), outside);

        Assert.Throws<InvalidOperationException>(() => EvalPaths.RequireInside(iteration, Path.Combine(iteration, "eval-1", "out", "eval-result.json"), "outside"));
        var inside = Path.Combine(iteration, "eval-1", "eval-result.json");
        Assert.Equal(inside, EvalPaths.RequireInside(iteration, inside, "outside"));
        Assert.Throws<InvalidOperationException>(() => EvalPaths.RequireInside(iteration, Path.Combine(temp.Path, "iteration-sibling", "x.json"), "outside"));
    }

    [Theory]
    [InlineData("3", 3)]
    [InlineData("3.0", 3)]
    [InlineData("1.5", -1)]
    [InlineData("1e10", -1)]
    [InlineData("\"7\"", 7)]
    public void ReadInt_ShouldAcceptIntegralNumbersAndNeverRoundAFraction(string json, int expected)
    {
        Assert.Equal(expected, EvalPaths.ReadInt(JsonNode.Parse(json), fallback: -1));
    }
}
