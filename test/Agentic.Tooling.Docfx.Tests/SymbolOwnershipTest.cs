using Xunit;
using Codebelt.Extensions.Xunit;
namespace Agentic.Tooling.Docfx.Tests;

/// <summary>
/// Deterministic symbol ownership: duplicate simple type names across owning projects need exact-UID examples,
/// unattributable type forwarding is flagged, and extension containers spanning projects need receiver-call evidence.
/// </summary>
public sealed class SymbolOwnershipTest : Test
{
    private const string WidgetCollision = "SYMBOL_COLLISION_UNRESOLVED||Alpha|Simple type name 'Widget' exists in multiple assemblies/namespaces (Alpha.Widget [Alpha.Assembly]; Beta.Widget [Beta.Assembly]; Unknown.Widget [(unknown)]), and exact-UID example mappings are still missing for `Beta.Widget`, `Unknown.Widget`. Add a C# example mapped to each exact type UID; a namespace-level or simple-name mapping does not establish ownership.";
    private const string ExtensionOwner = "EXTENSION_OWNER_AMBIGUOUS||Alpha|Extension container 'TextExtensions' is declared in multiple namespaces/assemblies (Alpha [Alpha.Assembly], Beta [Beta.Assembly]), and receiver-style ownership evidence is still missing for `Beta.TextExtensions.Murmur(System.String)`, `Beta.TextExtensions.Whisper(System.String)`. Map each example to its exact declaring-type or method UID and invoke it through receiver syntax such as `receiver.Murmur(...)`; namespace-level mappings and static `TextExtensions.Murmur(receiver)` calls do not disambiguate the owner.";
    private const string Forwarding = """
        TYPE_FORWARDING_UNRESOLVED|src/A/Forwards.cs||Type 'Legacy.Old<T>' is forwarded from 'Alpha.Assembly' but cannot be matched to a documented type target. Resolve which project and UID documents the forwarded family before authoring.
        TYPE_FORWARDING_UNRESOLVED|src/A/Forwards.cs||Type 'Bare' is forwarded from 'Alpha.Assembly' but cannot be matched to a documented type target. Resolve which project and UID documents the forwarded family before authoring.
        """;

    private readonly TempDirectory _temp = new();
    private readonly string _projectB;
    private readonly string _locked;
    private readonly ValidationWorkspace _workspace;

    public SymbolOwnershipTest(ITestOutputHelper output) : base(output)
    {
        var repo = _temp.Combine("ownership");
        string Write(string relative, string content) => WriteFile(repo, relative, content);
        var a = Write("src/A/A.csproj", "<Project />");
        Write("src/A/Forwards.cs", """
            [assembly: TypeForwardedTo(typeof(Alpha.Widget))]
            [ assembly : TypeForwardedTo( typeof( Legacy.Old<T> ) ) ]
            [assembly:TypeForwardedTo(typeof(Bare))]
            """);
        _projectB = Write("src/B/B.csproj", "<Project />");
        _locked = Write("src/B/Locked.cs", "// declares nothing");
        var t = Write("test/T/T.csproj", "<Project />");
        var markdown = new[]
        {
            Write(".docfx/api/types/Alpha.Widget.md", "---\nuid: Alpha.Widget\n---\nOverview.\n\n## Examples\n\n```csharp\nvar w = new Widget();\n```\n"),
            Write(".docfx/api/types/Beta.Widget.md", "---\nuid: Beta.Widget\nexample:\n  - *content\n---\nNo code yet.\n"),
            Write(".docfx/api/types/Alpha.TextExtensions.md", """
                ---
                uid: Alpha.TextExtensions
                example:
                  - *content
                ---
                ```csharp
                var loud = text.Shout();
                var quiet = GetText()?.Echo();
                ```
                """),
            Write(".docfx/api/types/Alpha.TextExtensions.Indexed.md", """
                ---
                uid: Alpha.TextExtensions.Index(System.String)
                example:
                  - *content
                ---
                ```csharp
                var first = items[0].Index();
                ```
                """),
            Write(".docfx/api/types/Beta.TextExtensions.md", """
                ---
                uid: Beta.TextExtensions.Whisper(System.String)
                example:
                  - *content
                ---
                ```csharp
                using Te = global::Beta.TextExtensions;
                using Other = Gamma.Unrelated;
                var soft = TextExtensions.Whisper(text);
                var softer = Te.Whisper(text);
                // text.Whisper() in a comment is not evidence
                ```
                """),
        };
        var pa = DocfxModels.Project(a, "Alpha.Assembly");
        var pb = DocfxModels.Project(_projectB, "Beta.Assembly");
        var pt = DocfxModels.Project(t, "Test.Assembly", isTest: true);
        _workspace = DocfxModels.Workspace(repo, [pa, pb], markdown, new Dictionary<string, ProjectInfo[]>
        {
            ["Alpha"] = [pa],
            ["Alpha.Inner"] = [pa],
            ["Beta"] = [pb],
            ["Delta"] = [pa, pt],
        });
    }

    protected override void OnDisposeManagedResources() => _temp.Dispose();

    [Fact]
    public void RepositoryRun_ShouldReportEveryCollisionWithoutExactEvidenceAndEveryUnattributedForward()
    {
        Assert.Equal($"{WidgetCollision}\n{ExtensionOwner}\n--\n{Forwarding.ReplaceLineEndings("\n")}", Validate(new ScopePlan()));
    }

    [Fact]
    public void ProjectScope_ShouldCompareOnlyInScopeNamespacesAndScanOnlySelectedProjects()
    {
        var project = new ScopePlan { ScopeRestricted = true };
        project.SelectedNamespaces.Add("Alpha");
        project.SelectedProjectPaths.Add(Path.GetFullPath(_projectB));

        Assert.Equal("\n--\n", Validate(project));
    }

    [Fact]
    public void UidScope_ShouldReportOnlyTheSelectedCollidingUid()
    {
        Assert.Equal($"{WidgetCollision.Replace("for `Beta.Widget`, `Unknown.Widget`", "for `Beta.Widget`", StringComparison.Ordinal)}\n--\n", Validate(UidPlan("Beta.Widget")));
    }

    [Fact]
    public void UidScope_ShouldResolveASelectedUidWithExactExampleEvidence()
    {
        Assert.Equal("\n--\n", Validate(UidPlan("Alpha.Widget")));
    }

    [Fact]
    public void UidScope_ShouldReportTheUnresolvedMethodsOfASelectedExtensionContainer()
    {
        Assert.Equal($"{ExtensionOwner}\n--\n", Validate(UidPlan("Beta.TextExtensions")));
    }

    [Fact]
    public void ReceiverCalls_ShouldResolveOwnershipIncludingNullConditionalParenthesizedAndIndexedReceivers()
    {
        Assert.Equal("\n--\n", Validate(UidPlan("Alpha.TextExtensions")));
    }

    private string Validate(ScopePlan plan)
    {
        var report = new Report();
        // On Windows an exclusively locked source file is unreadable and skipped; elsewhere the lock is advisory.
        // The file declares nothing, so the outcome is the same either way.
        using (new FileStream(_locked, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            DocfxSymbolOwnership.ValidateSymbolOwnership(Api(), _workspace, plan, report);
        }

        return DocfxModels.Messages(report.Errors) + "\n--\n" + DocfxModels.Messages(report.Warnings);
    }

    private static ScopePlan UidPlan(params string[] uids)
    {
        var plan = new ScopePlan { ScopeRestricted = true, HasUidScope = true };
        plan.SelectedUids.UnionWith(uids);
        return plan;
    }

    private static ApiModel Api() => DocfxModels.ApiModel(["Alpha", "Alpha.Inner", "Beta", "Delta", "Unknown"],
    [
        DocfxModels.TypeTarget("Alpha.Widget", "Alpha"),
        DocfxModels.TypeTarget("Beta.Widget", "Beta"),
        DocfxModels.TypeTarget("Unknown.Widget", "Unknown"),
        DocfxModels.TypeTarget("Alpha.Gauge", "Alpha"),
        DocfxModels.TypeTarget("Alpha.Inner.Gauge", "Alpha.Inner"),
        DocfxModels.TypeTarget("Delta.Thing", "Delta"),
        DocfxModels.TypeTarget("Unknown.Thing", "Unknown"),
        DocfxModels.TypeTarget("Alpha.Solo", "Alpha"),
        DocfxModels.ExtensionTarget("Alpha.TextExtensions.Shout(System.String)", "Alpha", "Shout", "Alpha.TextExtensions"),
        DocfxModels.ExtensionTarget("Alpha.TextExtensions.Echo(System.String)", "Alpha", "Echo", "Alpha.TextExtensions"),
        DocfxModels.ExtensionTarget("Alpha.TextExtensions.Index(System.String)", "Alpha", "Index", "Alpha.TextExtensions"),
        DocfxModels.ExtensionTarget("Beta.TextExtensions.Whisper(System.String)", "Beta", "Whisper", "Beta.TextExtensions"),
        DocfxModels.ExtensionTarget("Beta.TextExtensions.Murmur(System.String)", "Beta", "Murmur", "Beta.TextExtensions"),
        DocfxModels.ExtensionTarget("Alpha.MathExtensions.Twice(System.Int32)", "Alpha", "Twice", "Alpha.MathExtensions"),
        DocfxModels.ExtensionTarget("Alpha.Inner.MathExtensions.Half(System.Int32)", "Alpha.Inner", "Half", "Alpha.Inner.MathExtensions"),
        DocfxModels.ExtensionTarget("Unknown.MathExtensions.Third(System.Int32)", "Unknown", "Third", "Unknown.MathExtensions"),
        DocfxModels.ExtensionTarget("Alpha.LoneExtensions.Only(System.Int32)", "Alpha", "Only", "Alpha.LoneExtensions"),
    ]);

    internal static string WriteFile(string root, string relativePath, string content)
    {
        var path = Path.Combine([root, .. relativePath.Split('/')]);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content.ReplaceLineEndings("\n"));
        return path;
    }
}
