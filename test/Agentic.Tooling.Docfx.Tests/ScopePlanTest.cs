using Xunit;
using Codebelt.Extensions.Xunit;
namespace Agentic.Tooling.Docfx.Tests;

/// <summary>
/// <see cref="ScopePlan"/> membership for repository, project-scoped and UID-scoped runs, plus project hints, seeded
/// shuffling, seed generation and the behavioral-ledger scope projection.
/// </summary>
public sealed class ScopePlanTest(ITestOutputHelper output) : Test(output)
{
    [Fact]
    public void NewPlan_ShouldBeAnAuthoritativeRepositoryRunThatIncludesEverything()
    {
        var plan = new ScopePlan();

        Assert.Equal(("full", "repository", "authoritative", false, false, (long?)null), (plan.Mode, plan.ScopeKind, plan.ScopeState, plan.ScopeRestricted, plan.HasUidScope, plan.Seed));
        Assert.True(plan.IncludesNamespace("Any"));
        Assert.True(plan.IncludesUid("Any.Type"));
        Assert.True(plan.IncludesTarget(DocfxModels.TypeTarget("Any.Type", "Any")));
        Assert.True(plan.IncludesExample("Any.Type", "Any.Type#1", null));
        Assert.True(plan.IncludesMarkdownFile("C:/repo/x.md"));
    }

    [Fact]
    public void ProjectScope_ShouldIncludeOnlyPacketNamespacesAndTheirMembers()
    {
        var plan = new ScopePlan { ScopeRestricted = true };
        plan.SelectedNamespaces.Add("Demo.Core");
        plan.SelectedNamespaceUids.Add("Demo.Other");

        Assert.True(plan.IncludesNamespace("Demo.Core"));
        Assert.False(plan.IncludesNamespace("Demo.Other"), "UID-scope namespace selections do not apply to a project scope");
        Assert.True(plan.IncludesUid("Demo.Core"));
        Assert.True(plan.IncludesUid("Demo.Core.Widget"));
        Assert.True(plan.IncludesUid("Demo.Core.Widget.Run(System.Int32)"));
        Assert.False(plan.IncludesUid("Demo.Net.Client"));
        Assert.True(plan.IncludesTarget(DocfxModels.TypeTarget("Demo.Core.Widget", "Demo.Core")));
        Assert.False(plan.IncludesTarget(DocfxModels.TypeTarget("Demo.Net.Client", "Demo.Net")));
        Assert.True(plan.IncludesExample("Demo.Core.Widget", "Demo.Core.Widget#1", "Demo.Core"));
        Assert.False(plan.IncludesExample("Demo.Net.Client", "Demo.Net.Client#1", "Demo.Net"));
        Assert.False(plan.IncludesExample("docs/page.md", "docs/page.md#1", null), "an example without an owning namespace is excluded");
        Assert.True(plan.IncludesMarkdownFile("C:/repo/other.md"), "a project scope does not filter Markdown files by UID");
    }

    [Theory]
    [InlineData("Demo.Text", true)]
    [InlineData("Demo.Packet", false)]
    public void UidScope_IncludesNamespace_ShouldFollowOnlySelectedNamespaceUids(string ns, bool included)
    {
        Assert.Equal(included, UidPlan().IncludesNamespace(ns));
    }

    [Theory]
    [InlineData("Demo.Core.Widget", true)]
    [InlineData("Demo.Core.Gauge", true)]
    [InlineData("Demo.Core.Widget.Run(System.Int32)", true)]
    [InlineData("Demo.Core.Gauge.Read", true)]
    [InlineData("Demo.Text", true)]
    [InlineData("Demo.Text.Formatter", true)]
    [InlineData("Demo.Text.Formatter.Format()", true)]
    [InlineData("Demo.Core.Sibling", false)]
    [InlineData("Root", false)]
    [InlineData("Demo.Packet.Type", false)]
    public void UidScope_IncludesUid_ShouldCoverSelectionsOwnersMembersAndSelectedNamespaces(string uid, bool included)
    {
        Assert.Equal(included, UidPlan().IncludesUid(uid));
    }

    public static TheoryData<string, string, string, string?, bool> UidScopeTargets => new()
    {
        { "Demo.Text.Formatter", "Demo.Text", "Formatter", null, true },
        { "Demo.Core.Widget", "Demo.Core", "Widget", null, true },
        { "Demo.Core.Gauge", "Demo.Core", "Gauge", null, true },
        { "Demo.Ext.WidgetExtensions.Tune(Demo.Core.Widget)", "Demo.Ext", "Tune", "Demo.Core.Widget", true },
        { "Demo.Ext.GaugeExtensions.Read(Demo.Core.Gauge)", "Demo.Ext", "Read", "Demo.Core.Gauge", true },
        { "Demo.Ext.OtherExtensions.Go(Demo.Core.Sibling)", "Demo.Ext", "Go", "Demo.Core.Sibling", false },
        { "Demo.Core.Sibling", "Demo.Core", "Sibling", null, false },
    };

    [Theory]
    [MemberData(nameof(UidScopeTargets))]
    public void UidScope_IncludesTarget_ShouldCoverSelectedTypesAndTheTargetsTheyDeclare(string uid, string ns, string display, string? declaringType, bool included)
    {
        var target = declaringType is null ? DocfxModels.TypeTarget(uid, ns) : DocfxModels.ExtensionTarget(uid, ns, display, declaringType);

        Assert.Equal(included, UidPlan().IncludesTarget(target));
    }

    [Theory]
    [InlineData("Demo.Core.Gauge", "Demo.Core.Gauge#2", "Demo.Core", true)]
    [InlineData("Demo.Core.Gauge", "Demo.Core.Gauge#1", "Demo.Core", false)]
    [InlineData("Demo.Core.Widget", "Demo.Core.Widget#3", "Demo.Core", true)]
    [InlineData("Demo.Core.Widget.Run(System.Int32)", "Demo.Core.Widget.Run(System.Int32)#1", "Demo.Core", true)]
    [InlineData("docs/page.md", "docs/page.md#1", null, false)]
    [InlineData("Root", "Root#1", null, false)]
    [InlineData("Demo.Text.Formatter", "Demo.Text.Formatter#1", "Demo.Text", true)]
    [InlineData("Demo.Core.Sibling", "Demo.Core.Sibling#1", "Demo.Core", false)]
    public void UidScope_IncludesExample_ShouldSelectExactExamplesOrEveryExampleOfASelectedUid(string owner, string exampleId, string? ns, bool included)
    {
        Assert.Equal(included, UidPlan().IncludesExample(owner, exampleId, ns));
    }

    [Theory]
    [InlineData("docs/chosen.md", true)]
    [InlineData("docs/./chosen.md", true)]
    [InlineData("api/namespaces/Demo.Text.md", true)]
    [InlineData("api/types/Demo.Core.Widget.md", true)]
    [InlineData("api/types/Demo.Core.Gauge.md", true)]
    [InlineData("api/types/Demo.Core.Sibling.md", false)]
    public void UidScope_IncludesMarkdownFile_ShouldSelectChosenFilesAndPagesNamedAfterSelections(string relative, bool included)
    {
        var root = Path.Combine(Path.GetTempPath(), "docfx-scope-md");
        var plan = new ScopePlan { ScopeRestricted = true, HasUidScope = true };
        plan.SelectedOverwriteFiles.Add(Path.Combine(root, "docs", "chosen.md"));
        plan.SelectedNamespaceUids.Add("Demo.Text");
        plan.SelectedUids.Add("Demo.Core.Widget");
        plan.SelectedExampleOwnerUids.Add("Demo.Core.Gauge");

        Assert.Equal(included, plan.IncludesMarkdownFile(Path.Combine(root, relative)));
        Assert.True(new ScopePlan { HasUidScope = true }.IncludesMarkdownFile(Path.Combine(root, "x.md")), "an unrestricted plan never filters Markdown files");
    }

    [Theory]
    [InlineData("   ", false)]
    [InlineData(" acme.core.runtime ", true)]
    [InlineData("ACME.CORE.PACKAGE", true)]
    [InlineData("acme.core", true)]
    [InlineData("src/Core/Acme.Core.csproj", true)]
    [InlineData("Core/Acme.Core.csproj", true)]
    [InlineData("re/Acme.Core.csproj", true)]
    [InlineData("Acme.Core.csproj", true)]
    [InlineData("src/Net/Acme.Net.csproj", false)]
    public void HintMatches_ShouldMatchAssemblyPackageFileNameAndPathSuffix(string hint, bool matches)
    {
        var root = Path.Combine(Path.GetTempPath(), "docfx-scope-hints");
        var packet = Packet(Path.Combine(root, "src", "Core", "Acme.Core.csproj"), "Acme.Core.Runtime", "Acme.Core.Package");

        Assert.Equal(matches, DocfxProjectPackets.HintMatches(packet, hint));
        Assert.True(DocfxProjectPackets.HintMatches(packet, Path.Combine(root, "src", "Core", "Acme.Core.csproj").Replace('\\', '/')), "a full project path matches");
    }

    [Fact]
    public void HintMatches_ShouldNeverMatchAPackageIdOnAProjectWithoutOne()
    {
        var noPackage = Packet(Path.Combine(Path.GetTempPath(), "docfx-scope-hints", "src", "Net", "Acme.Net.csproj"), "Acme.Net");

        Assert.False(DocfxProjectPackets.HintMatches(noPackage, "Acme.Core.Package"));
    }

    [Fact]
    public void SeededShuffle_ShouldReproduceTheOrderForASeedAndCopyTheSource()
    {
        var root = Path.Combine(Path.GetTempPath(), "docfx-scope-shuffle");
        var packets = Enumerable.Range(1, 5).Select(i => Packet(Path.Combine(root, $"P{i}", $"P{i}.csproj"), $"P{i}")).ToList();
        string Order(Random rng) => string.Join(",", DocfxScopeResolver.SeededShuffle(packets, rng).Select(p => p.Project.AssemblyName));

        var first = Order(new Random(7));

        Assert.Equal(first, Order(new Random(7)));
        Assert.Equal("P1,P2,P3,P4,P5", string.Join(",", packets.Select(p => p.Project.AssemblyName)));
        Assert.Equal("P1,P2,P3,P4,P5", string.Join(",", first.Split(',').Order(StringComparer.Ordinal)));
        Assert.Empty(DocfxScopeResolver.SeededShuffle([], new Random(1)));
        Assert.True(DocfxScopeResolver.GenerateSeed() >= 1);
    }

    [Fact]
    public void ToBehavioralLedgerScope_ShouldCopyModeFlagsProjectsAndSelectors()
    {
        var plan = new ScopePlan { Mode = "scoped", ScopeKind = "uid", ScopeRestricted = true, HasUidScope = true };
        plan.SelectedProjectPaths.Add("C:/repo/src/A.csproj");
        plan.CanonicalSelectors.AddRange(["Demo.A", "Demo.B#1"]);

        var ledger = DocfxScopeResolver.ToBehavioralLedgerScope(plan);

        Assert.Equal(("scoped", "uid", true, true), (ledger.Mode, ledger.ScopeKind, ledger.ScopeRestricted, ledger.HasUidScope));
        Assert.Equal(["C:/repo/src/A.csproj"], ledger.SelectedProjectPaths);
        Assert.Equal(["Demo.A", "Demo.B#1"], ledger.CanonicalSelectors);
    }

    private static ScopePlan UidPlan()
    {
        var plan = new ScopePlan { ScopeRestricted = true, HasUidScope = true };
        plan.SelectedUids.Add("Demo.Core.Widget");
        plan.SelectedExampleOwnerUids.Add("Demo.Core.Gauge");
        plan.SelectedExampleIds.Add("Demo.Core.Gauge#2");
        plan.SelectedNamespaceUids.Add("Demo.Text");
        plan.SelectedNamespaces.Add("Demo.Packet");
        return plan;
    }

    private static ProjectPacket Packet(string path, string assembly, string? packageId = null) => new()
    {
        Project = DocfxModels.Project(path, assembly, packageId: packageId),
        NormalizedPath = Path.GetFullPath(path),
    };
}
