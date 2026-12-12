using Agentic.Tooling.Validation;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Tests;

/// <summary>
/// Validating a ref builds file-based apps from the files of that ref, so the files to stage come from the apps'
/// own <c>#:include</c> lines at that ref rather than from a list that goes stale when an app gains an include.
/// </summary>
public sealed class RepoSourceReaderTest(ITestOutputHelper output) : Test(output)
{
    [Fact]
    public async Task CompiledFilesAsync_ShouldReadTheIncludesOfTheAppAtTheRef()
    {
        var files = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["test/regression-drivers/tool-tests.cs"] = "#!/usr/bin/env dotnet\n#:property TargetFramework=net10.0\n#:include ../../skills/demo/scripts/Shared.cs\r\n#:include ../../src/Codebelt.Agentic.Cli/Execution/owned.cs\n\nConsole.WriteLine();\n",
        };
        var source = new RepoSourceReader(Path.GetTempPath(), "v1", (path, _) =>
            files.TryGetValue(path, out var text) ? Task.FromResult(text) : throw new InvalidDataException($"Missing file at ref 'v1': {path}"));

        var compiled = await source.CompiledFilesAsync("test/regression-drivers/tool-tests.cs", TestContext.Current.CancellationToken);

        Assert.Equal(["test/regression-drivers/tool-tests.cs", "skills/demo/scripts/Shared.cs", "src/Codebelt.Agentic.Cli/Execution/owned.cs"], compiled);
    }
}
