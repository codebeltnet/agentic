using Xunit;
using Codebelt.Extensions.Xunit;
namespace Agentic.Tooling.Docfx.Tests;

/// <summary>
/// Auto-detected generic-arity families: grouping Foo`1..Foo`N, the anchor's behavioral example and the namespace
/// guidance that must exist before siblings are skipped, scope independence, and removal of covered targets.
/// </summary>
public sealed class GenericArityFamilyTest : Test
{
    private const string Lead = "Configure a realistic worker request with the type below and print the formatted response to the console.";

    private const string ExpectedFamilies = """
        Box-arity|Demo|Demo.Box`1|Demo.Box`2|generic-arity|True
        Pair-arity|Other|Other.Pair`1|Other.Pair`2,Other.Pair`3|generic-arity|False
        Map-arity|Third|Third.Map`1|Third.Map`2|generic-arity|False
        Kv-arity|Fourth|Fourth.Kv`1|Fourth.Kv`2|generic-arity|False
        """;

    private const string ExpectedErrors = """
        FAMILY_ANCHOR_EXAMPLE_MISSING|.docfx/api/types/Other.Pair`1.md|Other|Auto-detected generic-arity family 'Pair-arity' anchor 'Other.Pair`1' has no valid, behavioral example. The anchor must demonstrate the shared workflow before siblings can be skipped from standalone examples.
        FAMILY_NAMESPACE_GUIDANCE_MISSING|.docfx/api/namespaces/Other.md|Other|Auto-detected generic-arity family 'Pair-arity' requires the namespace page 'Other' to name the anchor 'Pair' and explain how consumers choose among the arity siblings.
        FAMILY_NAMESPACE_GUIDANCE_MISSING||Third|Auto-detected generic-arity family 'Map-arity' requires the namespace page 'Third' to name the anchor 'Map' and explain how consumers choose among the arity siblings.
        FAMILY_NAMESPACE_GUIDANCE_MISSING|.docfx/api/namespaces/Fourth.md|Fourth|Auto-detected generic-arity family 'Kv-arity' requires the namespace page 'Fourth' to name the anchor 'Kv' and explain how consumers choose among the arity siblings.
        """;

    private readonly TempDirectory _temp = new();
    private readonly string _repo;
    private readonly string _docfx;
    private readonly ValidationWorkspace _workspace;
    private readonly Dictionary<string, string> _pages;

    public GenericArityFamilyTest(ITestOutputHelper output) : base(output)
    {
        _repo = _temp.Combine("families");
        _docfx = Path.Combine(_repo, ".docfx");
        var markdown = new[]
        {
            Write(".docfx/api/types/Demo.Box`1.md", Section("Demo.Box`1", "var box = new Box<int>(42);\nConsole.WriteLine(box.Format());")),
            Write(".docfx/api/types/Other.Pair`1.md", $"---\nuid: Other.Pair`1\nexample:\n  - *content\n---\n\n{Lead}\n"),
            Write(".docfx/api/types/Third.Map`1.md", Section("Third.Map`1", "var map = new Map<int>(42);\nConsole.WriteLine(map.Format());")),
            Write(".docfx/api/types/Fourth.Kv`1.md", Section("Fourth.Kv`1", "var kv = new Kv<int>(42);\nConsole.WriteLine(kv.Format());")),
        };
        _pages = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Demo"] = Write(".docfx/api/namespaces/Demo.md", "---\nuid: Demo\n---\nStart with Box and choose a higher arity when you need more values.\n"),
            ["Other"] = Write(".docfx/api/namespaces/Other.md", "---\nuid: Other\n---\nChoose the type that matches your data.\n"),
            ["Fourth"] = Write(".docfx/api/namespaces/Fourth.md", "---\nuid: Fourth\n---\nThe Kv family is documented here.\n"),
        };
        _workspace = DocfxModels.Workspace(_repo, [], markdown);
    }

    protected override void OnDisposeManagedResources() => _temp.Dispose();

    [Fact]
    public void Detect_ShouldGroupAritySiblingsAndRequireAnchorExampleAndNamespaceGuidance()
    {
        var (families, errors) = Detect(Api(), new ScopePlan());

        Assert.Equal(ExpectedFamilies.ReplaceLineEndings("\n"), families);
        Assert.Equal(ExpectedErrors.ReplaceLineEndings("\n"), errors);
    }

    [Fact]
    public void Detect_ShouldNotDependOnAProjectScope()
    {
        var project = new ScopePlan { ScopeRestricted = true };
        project.SelectedNamespaces.Add("Demo");

        Assert.Equal(Detect(Api(), new ScopePlan()), Detect(Api(), project));
    }

    [Theory]
    [InlineData("Other.Pair`3")]
    [InlineData("Third.Map`1")]
    [InlineData("Nope")]
    public void Detect_ShouldNotDependOnAUidScope(string selected)
    {
        var uid = new ScopePlan { ScopeRestricted = true, HasUidScope = true };
        uid.SelectedUids.Add(selected);

        Assert.Equal(Detect(Api(), new ScopePlan()), Detect(Api(), uid));
    }

    [Fact]
    public void ApplySkippedFamilies_ShouldRemoveOnlyAValidFamilysCoveredSiblings()
    {
        var api = Api();
        var families = DocfxGenericArityFamilies.DetectGenericArityFamilies(_repo, _docfx, api, _workspace, _pages, new ScopePlan(), new Report());

        DocfxGenericArityFamilies.ApplySkippedFamilies(api, families);

        Assert.Equal("Demo.Box`1,Demo.Single`1,Demo.Plain,Demo.Odd`x,Demo.BoxExtensions.Fold``1(Demo.Box{``0}),Other.Pair`3,Other.Pair`1,Other.Pair`2,Third.Map`1,Third.Map`2,Fourth.Kv`1,Fourth.Kv`2",
            Uids(api.RequiredExampleTargets));
        Assert.Equal("Demo.Box`1,Demo.Single`1,Demo.Plain,Demo.Odd`x,Demo.BoxExtensions.Fold``1(Demo.Box{``0})", Uids(api.Namespaces[0].RequiredExampleTargets));

        var invalidOnly = Api();
        DocfxGenericArityFamilies.ApplySkippedFamilies(invalidOnly, families.Where(f => !f.Valid).ToList());
        Assert.Equal(13, invalidOnly.RequiredExampleTargets.Count);
    }

    private (string Families, string Errors) Detect(ApiModel api, ScopePlan plan)
    {
        var report = new Report();
        var families = DocfxGenericArityFamilies.DetectGenericArityFamilies(_repo, _docfx, api, _workspace, _pages, plan, report);
        return (string.Join("\n", families.Select(f => string.Join("|", f.FamilyId, f.NamespaceUid, f.AnchorUid, string.Join(",", f.CoveredUids), f.Rationale, f.Valid))),
            DocfxModels.Messages(report.Errors));
    }

    private static ApiModel Api() => DocfxModels.ApiModel(["Demo", "Other", "Third", "Fourth"],
    [
        DocfxModels.TypeTarget("Demo.Box`2", "Demo"),
        DocfxModels.TypeTarget("Demo.Box`1", "Demo"),
        DocfxModels.TypeTarget("Demo.Single`1", "Demo"),
        DocfxModels.TypeTarget("Demo.Plain", "Demo"),
        DocfxModels.TypeTarget("Demo.Odd`x", "Demo"),
        DocfxModels.ExtensionTarget("Demo.BoxExtensions.Fold``1(Demo.Box{``0})", "Demo", "Fold<T>", "Demo.BoxExtensions"),
        DocfxModels.TypeTarget("Other.Pair`3", "Other"),
        DocfxModels.TypeTarget("Other.Pair`1", "Other"),
        DocfxModels.TypeTarget("Other.Pair`2", "Other"),
        DocfxModels.TypeTarget("Third.Map`1", "Third"),
        DocfxModels.TypeTarget("Third.Map`2", "Third"),
        DocfxModels.TypeTarget("Fourth.Kv`1", "Fourth"),
        DocfxModels.TypeTarget("Fourth.Kv`2", "Fourth"),
    ]);

    private static string Uids(IEnumerable<ApiTargetInfo> targets) => string.Join(",", targets.Select(t => t.Uid));

    private static string Section(string uid, string code) =>
        $"---\nuid: {uid}\nexample:\n  - *content\n---\n\n{Lead}\n\n```csharp\n{code}\n```\n";

    private string Write(string relativePath, string content)
    {
        var full = Path.Combine([_repo, .. relativePath.Split('/')]);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content.ReplaceLineEndings("\n"));
        return full;
    }
}
