using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Docfx.Tests;

/// <summary>
/// A repository with overwrite pages for every fence shape the behavioral inventory distinguishes: matched settings by example id,
/// source hash and sole UID, a maintained-source binding, syntax errors, library snippets, test attributes, a namespace page,
/// a page without fences, a page without front matter and a page with several overwrite sections.
/// </summary>
internal sealed class BehavioralInventoryRepository : IDisposable
{
    private readonly TempDirectory _temp = new();

    public BehavioralInventoryRepository()
    {
        Root = _temp.Path;
        Workspace = Path.Combine(Root, ".docfx");
        _temp.Write("Directory.Packages.props", "<Project />");
        _temp.Write("src/Demo.Core/Demo.Core.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
              <ItemGroup>
                <ProjectReference Include="..\Demo.Dep\Demo.Dep.csproj" />
                <ProjectReference Include="..\Demo.Dep\Demo.Dep.csproj" />
                <ProjectReference Include="   " />
                <ProjectReference />
              </ItemGroup>
            </Project>
            """);
        _temp.Write("src/Demo.Dep/Demo.Dep.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
              <ItemGroup>
                <ProjectReference Include="..\Demo.Core\Demo.Core.csproj" />
              </ItemGroup>
            </Project>
            """);
        _temp.Write("src/Demo.Bad/Demo.Bad.csproj", "<Project><Broken");
        _temp.Write("app/Demo.App/Demo.App.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>");
        _temp.Write("src/Demo.Core/TokenReader.cs", """
            namespace Demo.Core;

            public sealed class TokenReader
            {
                public TokenReader(string input) => Input = input;
                public string Input { get; }
            }

            public static class TokenReaderExtensions
            {
                public static TokenReader CreateReader(this string input) => new TokenReader(input);
            }
            """);
        _temp.Write("src/Demo.Core/PlainModel.cs", "namespace Demo.Core;\n\npublic sealed class PlainModel\n{\n    public string Name { get; set; } = string.Empty;\n}\n");
        HelperSource = _temp.Write("src/Demo.Dep/Helper.cs", "namespace Demo.Dep; public static class Helper {}");
        _temp.Write("app/Demo.App/Program.cs", "using System;\nConsole.WriteLine(\"bound\");\n");

        Reader = Page("types/Demo.Core.TokenReader.md", """
            ---
            uid: Demo.Core.TokenReader
            example: *content
            ---
            Demonstrates reading tokens.

            ```csharp
            using System;
            using Demo.Core;
            var reader = "abc".CreateReader();
            Console.WriteLine(reader.Input);
            ```

            Second snippet:

            ```csharp
            public static class Runner { public static void Main() => System.Console.WriteLine("main"); }
            ```
            """);
        var plainModel = Page("types/Demo.Core.PlainModel.md", $"---\nuid: Demo.Core.PlainModel\nexample: *content\n---\nPlain model usage.\n\n```csharp\n{HashedSnippet}\n```\n");
        Sole = Page("types/Demo.Core.SoleType.md", """
            ---
            uid: Demo.Core.SoleType
            example: *content
            ---
            Sole UID settings match and Fact test.

            ```csharp
            using Xunit;
            public class SoleTests { [Fact] public void Works() {} }
            ```
            """);
        var bound = Page("types/Demo.Core.BoundType.md", """
            ---
            uid: Demo.Core.BoundType
            example: *content
            ---
            Maintained source binding.

            ```csharp
            // docfx-context: app/Demo.App/Demo.App.csproj
            // docfx-source: app/Demo.App/Program.cs
            using System;
            Console.WriteLine("bound");
            ```
            """);
        var broken = Page("types/Demo.Bad.BrokenType.md", """
            ---
            uid: Demo.Bad.BrokenType
            example: *content
            ---
            Syntax error and library snippet.

            ```csharp
            class Broken { void M(
            ```

            ```csharp
            public class LibOnly { public int Value => 1; }
            ```
            """);
        var namespacePage = Page("namespaces/Demo.Core.md", """
            ---
            uid: Demo.Core
            summary: *content
            ---
            Namespace overview with code.

            ```csharp
            using Xunit;
            public class NsTests { [TheoryAttribute] public void T() {} }
            ```
            """);
        var noFence = Page("types/Demo.Empty.md", "---\nuid: Demo.Empty\n---\nNo fences here.\n");
        var unowned = Page("types/Unowned.md", "Just a standalone fence without frontmatter.\n\n```csharp\nSystem.Console.WriteLine(42);\n```\n");
        var multi = Page("types/Demo.Core.Multi.md", """
            Preamble snippet before first overwrite section:

            ```csharp
            System.Console.WriteLine("Pre");
            ```

            ---
            uid: Demo.Core.MultiA
            example: *content
            ---
            First section.

            ```csharp
            System.Console.WriteLine("A");
            ```

            ---
            uid: Demo.Core.MultiB
            example: *content
            ---
            Second section.

            ```csharp
            System.Console.WriteLine("B");
            ```
            """);
        MarkdownFiles = [Reader, plainModel, Sole, bound, broken, namespacePage, noFence, unowned, multi];

        WriteSettings($$"""
            {
              "examples": [
                { "exampleId": "Demo.Core.TokenReader#1", "uid": "Demo.Core.TokenReader", "manifest": { "mode": "console", "framework": "net10.0" } },
                { "exampleId": "Demo.Core.TokenReader#1", "uid": "Demo.Core.TokenReader", "manifest": { "mode": "test" } },
                { "exampleId": " ", "uid": "Demo.Core.PlainModel", "sourceSha256": "{{DocfxBehavioralEvidence.ComputeSha256Hex(HashedSnippet)}}", "repository": "acme/demo" },
                { "uid": "Demo.Core.PlainModel", "sourceSha256": "OTHER", "repository": "acme/other" },
                { "uid": "Demo.Core.SoleType", "manifest": { "mode": "test" } },
                { "uid": " " }
              ]
            }
            """, """
            {
              "examples": [
                { "exampleId": "Demo.Core.TokenReader#1", "strategy": "standalone", "transports": ["native", "docker"] },
                { "exampleId": "  ", "strategy": "host" }
              ]
            }
            """);

        Core = Project("src/Demo.Core/Demo.Core.csproj", "Demo.Core");
        Dep = Project("src/Demo.Dep/Demo.Dep.csproj", "Demo.Dep");
        Projects = [Core, Dep, Project("src/Demo.Bad/Demo.Bad.csproj", "Demo.Bad"), Project("src/Missing/Missing.csproj", "Missing")];
    }

    private const string HashedSnippet = "var model = new PlainModel();\nSystem.Console.WriteLine(model.Name);";

    public string Root { get; }

    public string Workspace { get; }

    public string HelperSource { get; }

    public string Reader { get; }

    public string Sole { get; }

    public List<string> MarkdownFiles { get; }

    internal ProjectInfo Core { get; }

    internal ProjectInfo Dep { get; }

    internal List<ProjectInfo> Projects { get; }

    private ProjectInfo Project(string relativePath, string assemblyName) => new(_temp.Combine(relativePath.Split('/')), assemblyName, ["net10.0"], false, assemblyName);

    private string Page(string relativePath, string content) => _temp.Write(".docfx/api/" + relativePath, content);

    /// <summary>Writes the run-action settings and manifest; a null value removes the file.</summary>
    public void WriteSettings(string? settings, string? manifest)
    {
        Apply("run-actions.settings.json", settings);
        Apply("run-actions.manifest.json", manifest);

        void Apply(string name, string? content)
        {
            if (content is null)
            {
                File.Delete(Path.Combine(Workspace, name));
            }
            else
            {
                _temp.Write(".docfx/" + name, content);
            }
        }
    }

    /// <summary>A workspace over the given pages, without cached text or extracted sections, mapping Demo and Demo.Core to the core project and Demo.Bad to the broken and missing projects.</summary>
    internal ValidationWorkspace CreateWorkspace(List<string> markdownFiles)
    {
        var workspace = new ValidationWorkspace
        {
            RepoRoot = Root,
            DocfxPath = Path.Combine(Workspace, "docfx.json"),
            DocfxWorkspace = Workspace,
            Projects = Projects,
            LibraryProjects = [.. Projects],
            MarkdownFiles = markdownFiles,
            MarkdownTextByPath = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
            OverwriteSections = [],
            SkipAllowlistEntries = [],
        };
        workspace.NamespaceProjects["Demo.Core"] = [Core];
        workspace.NamespaceProjects["Demo"] = [Core];
        workspace.NamespaceProjects["Demo.Bad"] = [Projects[2], Projects[3]];
        return workspace;
    }

    internal List<BehavioralInventoryItem> Build(ValidationWorkspace workspace, ScopePlan scope, List<ProjectPacket> packets, GitState gitState,
        HashSet<string>? changedFiles = null, ApiModel? api = null, ConsumerApiDiscoverySession? session = null) =>
        DocfxBehavioralInventory.Build(DocfxValidator.CreateBehavioralInventoryInputs(workspace, Workspace, Root, scope, packets, gitState, changedFiles, api, session, false));

    public void Dispose() => _temp.Dispose();
}

/// <summary>The behavioral inventory: one item per C# fence, with its identity, fingerprints, execution topology and consumer API candidates.</summary>
public sealed class BehavioralInventoryTest(ITestOutputHelper output) : Test(output)
{
    private readonly BehavioralInventoryRepository _repo = new();

    protected override void OnDisposeManagedResources() => _repo.Dispose();

    private static BehavioralInventoryItem Item(List<BehavioralInventoryItem> inventory, string exampleId) => Assert.Single(inventory, x => x.ExampleId == exampleId);

    [Fact]
    public void Build_ShouldInventoryEveryFenceWithItsTopologyFingerprintsAndCandidates()
    {
        var workspace = _repo.CreateWorkspace(_repo.MarkdownFiles);
        var api = new ApiModel([],
        [
            DocfxModels.TypeTarget("Demo.Core.TokenReader", "Demo.Core"),
            DocfxModels.TypeTarget("Demo.Core.TokenReader", "Demo.Core"), // a duplicate target
            DocfxModels.ExtensionTarget("Demo.Core.TokenReaderExtensions.CreateReader(System.String)", "Demo.Core", "CreateReader", "Demo.Core.TokenReaderExtensions"),
        ]);
        var session = new ConsumerApiDiscoverySession(_repo.Root, workspace.LibraryProjects, workspace.NamespaceProjects, null);
        List<BehavioralInventoryItem> inventory;
        using (new FileStream(_repo.HelperSource, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) // an unreadable source still yields a dependency hash
        {
            inventory = _repo.Build(workspace, new ScopePlan(), [], DocfxModels.GitState(unstaged: [_repo.Sole]), api: api, session: session);
        }

        Assert.Equal(12, inventory.Count); // the page without fences contributes nothing
        var first = inventory[0];
        Assert.True(first.ChangedPriority); // dirty pages first
        Assert.Equal(("Demo.Core.SoleType#1", "Demo.Core.SoleType", 1), (first.ExampleId, first.Uid, first.FenceOrdinal));
        Assert.True(first.StartLine > 0);
        Assert.Equal("standalone-test", first.ExecutionTopology); // the settings entry matched by its sole UID
        Assert.True(first.ExecutionApplicable);
        Assert.Equal(2, first.ApplicableTransports.Count);
        Assert.All(new[] { first.SourceSha256, first.ClaimSha256, first.DependencySha256, first.RecipeSha256 }, hash => Assert.Equal(64, hash.Length));

        var reader = Item(inventory, "Demo.Core.TokenReader#1");
        Assert.NotEmpty(reader.ConsumerApiCandidates);
        Assert.False(string.IsNullOrEmpty(reader.ConsumerApiCandidatesSha256));
        Assert.NotEmpty(reader.InvokedConsumerApiIdentities); // CreateReader is called

        var plain = Item(inventory, "Demo.Core.PlainModel#1");
        Assert.Equal("repository", plain.ExecutionTopology); // matched by UID and source hash
        Assert.Null(plain.ConsumerApiCandidatesSha256);

        Assert.Equal("project-bound", Item(inventory, "Demo.Core.BoundType#1").ExecutionTopology);
        Assert.Equal("library-snippet", Item(inventory, "Demo.Bad.BrokenType#1").ExecutionTopology); // a syntax error
        Assert.Equal("standalone-test", Item(inventory, "Demo.Core#1").ExecutionTopology); // TheoryAttribute on a namespace page
        Assert.Contains(inventory, x => x.Uid.EndsWith("Unowned.md", StringComparison.OrdinalIgnoreCase)); // no front matter: the file stands in for the UID
    }

    [Fact]
    public void Build_ShouldInvalidateRepositoryEvidenceWhenOnlyOmittedSourceChanges()
    {
        const string id = "Demo.Core.BoundType#1";
        var page = Path.Combine(_repo.Workspace, "api/types/Demo.Core.BoundType.md");
        var source = Path.Combine(_repo.Root, "app/Demo.App/Program.cs");
        File.WriteAllText(page, File.ReadAllText(page).ReplaceLineEndings("\n")
            .Replace("using System;\nConsole.WriteLine(\"bound\");", "class Demo { void Check() {} }"));
        _repo.WriteSettings("""{"examples":[{"exampleId":"Demo.Core.BoundType#1","repository":"acme/demo"}]}""", null);

        BehavioralInventoryItem Read(int value)
        {
            File.WriteAllText(source, $"class Demo {{ void Check() {{}} int Other() => {value}; }}");
            return Item(_repo.Build(_repo.CreateWorkspace([page]), new ScopePlan(), [], DocfxModels.GitState()), id);
        }

        var before = Read(1);
        var after = Read(2);
        Assert.Equal("repository", before.ExecutionTopology);
        Assert.Equal(before.SourceSha256, after.SourceSha256);
        Assert.NotEqual(before.DependencySha256, after.DependencySha256);
        Assert.NotNull(before.BoundRunActionId);
        Assert.NotEqual(before.BoundRunActionId, after.BoundRunActionId);
    }

    [Fact]
    public void Build_ShouldRestrictTheInventoryToChangedFiles()
    {
        var inventory = _repo.Build(_repo.CreateWorkspace(_repo.MarkdownFiles), new ScopePlan(), [], DocfxModels.GitState(), [Path.GetFullPath(_repo.Reader)]);

        Assert.Equal(2, inventory.Count);
    }

    [Fact]
    public void Build_ShouldSelectTheExactExampleOfAUidScope()
    {
        var scope = new ScopePlan { ScopeRestricted = true, HasUidScope = true };
        scope.SelectedExampleIds.Add("Demo.Core.TokenReader#1");

        Assert.Single(_repo.Build(_repo.CreateWorkspace(_repo.MarkdownFiles), scope, [], DocfxModels.GitState()));
    }

    [Fact]
    public void Build_ShouldSelectByNamespaceProjectAndOverwritePath()
    {
        var workspace = _repo.CreateWorkspace(_repo.MarkdownFiles);
        var namespaceOnly = new ScopePlan { ScopeRestricted = true };
        namespaceOnly.SelectedNamespaces.Add("Demo.Bad");
        var broad = new ScopePlan { ScopeRestricted = true };
        broad.SelectedNamespaces.Add("Demo.Bad");
        broad.SelectedProjectPaths.Add(Path.GetFullPath(_repo.Core.Path));
        var selected = new ProjectPacket { Project = _repo.Core, NormalizedPath = "src/Demo.Core/Demo.Core.csproj", Selected = true };
        selected.OverwritePaths.Add(".docfx/api/types/Unowned.md");
        var unselected = new ProjectPacket { Project = _repo.Dep, NormalizedPath = "src/Demo.Dep/Demo.Dep.csproj", Selected = false };

        Assert.Equal(2, _repo.Build(workspace, namespaceOnly, [], DocfxModels.GitState()).Count); // only the Demo.Bad fences
        Assert.True(_repo.Build(workspace, broad, [selected, unselected], DocfxModels.GitState()).Count >= 8);
    }

    [Theory]
    [InlineData("{ broken json", "{ broken json")]
    [InlineData("{}", "{}")] // no examples array
    [InlineData(null, null)] // no files
    public void Build_ShouldIgnoreUnusableSettingsAndManifests(string? settings, string? manifest)
    {
        _repo.WriteSettings(settings, manifest);

        Assert.Single(_repo.Build(_repo.CreateWorkspace([_repo.Sole]), new ScopePlan(), [], DocfxModels.GitState()));
    }
}
