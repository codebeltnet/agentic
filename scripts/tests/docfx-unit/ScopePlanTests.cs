using System.Collections;

// ScopePlan membership predicates for repository, project-scoped, and UID-scoped runs, plus the small scope helpers
// (project hints, seeded shuffling, seed generation, and the behavioral-ledger scope projection).
internal static class ScopePlanTests
{
    public static void Run(DocfxTestHost h)
    {
        Unrestricted(h);
        ProjectScoped(h);
        UidScoped(h);
        MarkdownFiles(h);
        Hints(h);
        Shuffle(h);
        LedgerScope(h);
    }

    private static bool Is(DocfxTestHost h, object plan, string method, params object?[] args) => (bool)h.InvokeInstance(plan, method, args)!;

    private static void Add(DocfxTestHost h, object plan, string property, params string[] values)
    {
        var set = (HashSet<string>)h.GetObj(plan, property)!;
        foreach (var value in values)
        {
            set.Add(value);
        }
    }

    private static void Unrestricted(DocfxTestHost h)
    {
        var plan = ScopeTarget.ScopePlan(h);
        h.Equal("full|repository|authoritative|False|False|", $"{h.Get<string>(plan, "Mode")}|{h.Get<string>(plan, "ScopeKind")}|{h.Get<string>(plan, "ScopeState")}|{h.Get<bool>(plan, "ScopeRestricted")}|{h.Get<bool>(plan, "HasUidScope")}|{h.GetObj(plan, "Seed")}",
            "a new scope plan is an authoritative repository run");
        var target = ScopeTarget.TypeTarget(h, "Any.Type", "Any");
        h.True(Is(h, plan, "IncludesNamespace", "Any"), "an unrestricted plan includes every namespace");
        h.True(Is(h, plan, "IncludesUid", "Any.Type"), "an unrestricted plan includes every UID");
        h.True(Is(h, plan, "IncludesTarget", target), "an unrestricted plan includes every target");
        h.True(Is(h, plan, "IncludesExample", "Any.Type", "Any.Type#1", null), "an unrestricted plan includes every example");
        h.True(Is(h, plan, "IncludesMarkdownFile", "C:/repo", "C:/repo/x.md", null), "an unrestricted plan includes every Markdown file");
    }

    private static void ProjectScoped(DocfxTestHost h)
    {
        var plan = ScopeTarget.ScopePlan(h, p => h.Set(p, "ScopeRestricted", true));
        Add(h, plan, "SelectedNamespaces", "Demo.Core");
        Add(h, plan, "SelectedNamespaceUids", "Demo.Other");
        h.True(Is(h, plan, "IncludesNamespace", "Demo.Core"), "a selected packet namespace is included");
        h.False(Is(h, plan, "IncludesNamespace", "Demo.Other"), "UID-scope namespace selections do not apply to a project scope");

        h.True(Is(h, plan, "IncludesUid", "Demo.Core"), "a selected namespace UID itself is included");
        h.True(Is(h, plan, "IncludesUid", "Demo.Core.Widget"), "a type in a selected namespace is included");
        h.True(Is(h, plan, "IncludesUid", "Demo.Core.Widget.Run(System.Int32)"), "a method whose declaring type is in a selected namespace is included");
        h.False(Is(h, plan, "IncludesUid", "Demo.Net.Client"), "a type outside the selected namespaces is excluded");

        h.True(Is(h, plan, "IncludesTarget", ScopeTarget.TypeTarget(h, "Demo.Core.Widget", "Demo.Core")), "a target in a selected namespace is included");
        h.False(Is(h, plan, "IncludesTarget", ScopeTarget.TypeTarget(h, "Demo.Net.Client", "Demo.Net")), "a target outside the selected namespaces is excluded");

        h.True(Is(h, plan, "IncludesExample", "Demo.Core.Widget", "Demo.Core.Widget#1", "Demo.Core"), "an example owned by a selected namespace is included");
        h.False(Is(h, plan, "IncludesExample", "Demo.Net.Client", "Demo.Net.Client#1", "Demo.Net"), "an example owned elsewhere is excluded");
        h.False(Is(h, plan, "IncludesExample", "docs/page.md", "docs/page.md#1", null), "an example without an owning namespace is excluded");
        h.True(Is(h, plan, "IncludesMarkdownFile", "C:/repo", "C:/repo/other.md", null), "a project scope does not filter Markdown files by UID");
    }

    private static void UidScoped(DocfxTestHost h)
    {
        var plan = ScopeTarget.ScopePlan(h, p => { h.Set(p, "ScopeRestricted", true); h.Set(p, "HasUidScope", true); });
        Add(h, plan, "SelectedUids", "Demo.Core.Widget");
        Add(h, plan, "SelectedExampleOwnerUids", "Demo.Core.Gauge");
        Add(h, plan, "SelectedExampleIds", "Demo.Core.Gauge#2");
        Add(h, plan, "SelectedNamespaceUids", "Demo.Text");
        Add(h, plan, "SelectedNamespaces", "Demo.Packet");

        h.True(Is(h, plan, "IncludesNamespace", "Demo.Text"), "a selected namespace UID is included");
        h.False(Is(h, plan, "IncludesNamespace", "Demo.Packet"), "packet namespaces do not widen a UID scope");

        h.True(Is(h, plan, "IncludesUid", "Demo.Core.Widget"), "a selected UID is included");
        h.True(Is(h, plan, "IncludesUid", "Demo.Core.Gauge"), "an example owner UID is included");
        h.True(Is(h, plan, "IncludesUid", "Demo.Core.Widget.Run(System.Int32)"), "a member of a selected type is included");
        h.True(Is(h, plan, "IncludesUid", "Demo.Core.Gauge.Read"), "a member of an example owner is included");
        h.True(Is(h, plan, "IncludesUid", "Demo.Text"), "a selected namespace UID itself is included");
        h.True(Is(h, plan, "IncludesUid", "Demo.Text.Formatter"), "a type in a selected namespace is included");
        h.True(Is(h, plan, "IncludesUid", "Demo.Text.Formatter.Format()"), "a method whose declaring type is in a selected namespace is included");
        h.False(Is(h, plan, "IncludesUid", "Demo.Core.Sibling"), "a sibling type of a selected type is excluded");
        h.False(Is(h, plan, "IncludesUid", "Root"), "a UID without a declaring type is excluded unless selected");
        h.False(Is(h, plan, "IncludesUid", "Demo.Packet.Type"), "packet namespaces do not widen a UID scope");

        h.True(Is(h, plan, "IncludesTarget", ScopeTarget.TypeTarget(h, "Demo.Text.Formatter", "Demo.Text")), "a target in a selected namespace UID is included");
        h.True(Is(h, plan, "IncludesTarget", ScopeTarget.TypeTarget(h, "Demo.Core.Widget", "Demo.Core")), "a selected target is included");
        h.True(Is(h, plan, "IncludesTarget", ScopeTarget.TypeTarget(h, "Demo.Core.Gauge", "Demo.Core")), "an example owner target is included");
        h.True(Is(h, plan, "IncludesTarget", ScopeTarget.ExtensionTarget(h, "Demo.Ext.WidgetExtensions.Tune(Demo.Core.Widget)", "Demo.Ext", "Tune", "Demo.Core.Widget")),
            "a target declared by a selected type is included");
        h.True(Is(h, plan, "IncludesTarget", ScopeTarget.ExtensionTarget(h, "Demo.Ext.GaugeExtensions.Read(Demo.Core.Gauge)", "Demo.Ext", "Read", "Demo.Core.Gauge")),
            "a target declared by an example owner is included");
        h.False(Is(h, plan, "IncludesTarget", ScopeTarget.ExtensionTarget(h, "Demo.Ext.OtherExtensions.Go(Demo.Core.Sibling)", "Demo.Ext", "Go", "Demo.Core.Sibling")),
            "a target declared by an unselected type is excluded");
        h.False(Is(h, plan, "IncludesTarget", ScopeTarget.TypeTarget(h, "Demo.Core.Sibling", "Demo.Core")), "an unselected type target without a declaring type is excluded");

        h.True(Is(h, plan, "IncludesExample", "Demo.Core.Gauge", "Demo.Core.Gauge#2", "Demo.Core"), "a selected example identity is included");
        h.False(Is(h, plan, "IncludesExample", "Demo.Core.Gauge", "Demo.Core.Gauge#1", "Demo.Core"), "a sibling example of a selected example is excluded");
        h.True(Is(h, plan, "IncludesExample", "Demo.Core.Widget", "Demo.Core.Widget#3", "Demo.Core"), "every example of a selected UID is included");
        h.True(Is(h, plan, "IncludesExample", "Demo.Core.Widget.Run(System.Int32)", "Demo.Core.Widget.Run(System.Int32)#1", "Demo.Core"),
            "an example on a member of a selected type is included");
        h.False(Is(h, plan, "IncludesExample", "docs/page.md", "docs/page.md#1", null), "an unowned page example without a namespace is excluded");
        h.False(Is(h, plan, "IncludesExample", "Root", "Root#1", null), "an example owner without a declaring type is excluded unless selected");
        h.True(Is(h, plan, "IncludesExample", "Demo.Text.Formatter", "Demo.Text.Formatter#1", "Demo.Text"), "an example in a selected namespace UID is included");
        h.False(Is(h, plan, "IncludesExample", "Demo.Core.Sibling", "Demo.Core.Sibling#1", "Demo.Core"), "an example in an unselected namespace is excluded");
    }

    private static void MarkdownFiles(DocfxTestHost h)
    {
        var root = RunActionTarget.NewTempRoot("docfx-unit-scope-md");
        try
        {
            var plan = ScopeTarget.ScopePlan(h, p => { h.Set(p, "ScopeRestricted", true); h.Set(p, "HasUidScope", true); });
            ((HashSet<string>)h.GetObj(plan, "SelectedOverwriteFiles")!).Add(Path.Combine(root, "docs", "chosen.md"));
            Add(h, plan, "SelectedNamespaceUids", "Demo.Text");
            Add(h, plan, "SelectedUids", "Demo.Core.Widget");
            Add(h, plan, "SelectedExampleOwnerUids", "Demo.Core.Gauge");
            bool Includes(string relative) => Is(h, plan, "IncludesMarkdownFile", root, Path.Combine(root, relative), null);
            h.True(Includes("docs/chosen.md"), "a selected overwrite file is included");
            h.True(Includes("docs/./chosen.md"), "the overwrite file comparison uses the full path");
            h.True(Includes("api/namespaces/Demo.Text.md"), "a page named after a selected namespace UID is included");
            h.True(Includes("api/types/Demo.Core.Widget.md"), "a page named after a selected UID is included");
            h.True(Includes("api/types/Demo.Core.Gauge.md"), "a page named after an example owner is included");
            h.False(Includes("api/types/Demo.Core.Sibling.md"), "an unrelated page is excluded");

            var unscopedUid = ScopeTarget.ScopePlan(h, p => h.Set(p, "HasUidScope", true));
            h.True(Is(h, unscopedUid, "IncludesMarkdownFile", root, Path.Combine(root, "x.md"), null), "an unrestricted plan never filters Markdown files");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static object Packet(DocfxTestHost h, string path, string assembly, string? packageId = null) =>
        h.New(ScopeTarget.Model(h, "ProjectPacket"))
            .Also(p =>
            {
                ScopeTarget.Model(h, "ProjectPacket").GetProperty("Project")!.SetValue(p, ScopeTarget.Project(h, path, assembly, packageId: packageId));
                ScopeTarget.Model(h, "ProjectPacket").GetProperty("NormalizedPath")!.SetValue(p, Path.GetFullPath(path));
            });

    private static void Hints(DocfxTestHost h)
    {
        var root = RunActionTarget.NewTempRoot("docfx-unit-scope-hints");
        try
        {
            var packet = Packet(h, Path.Combine(root, "src", "Core", "Acme.Core.csproj"), "Acme.Core.Runtime", "Acme.Core.Package");
            var noPackage = Packet(h, Path.Combine(root, "src", "Net", "Acme.Net.csproj"), "Acme.Net");
            bool Matches(object p, string hint) => (bool)ScopeTarget.Call(h, "HintMatches", p, hint)!;
            h.False(Matches(packet, "   "), "a blank hint matches nothing");
            h.True(Matches(packet, " acme.core.runtime "), "an assembly name hint is trimmed and case-insensitive");
            h.True(Matches(packet, "ACME.CORE.PACKAGE"), "a package id hint is case-insensitive");
            h.True(Matches(packet, "acme.core"), "a project file name hint is case-insensitive");
            h.False(Matches(noPackage, "Acme.Core.Package"), "a package id never matches a project without one");
            h.True(Matches(packet, NormalizeSlashes(Path.Combine(root, "src", "Core", "Acme.Core.csproj"))), "a full project path matches");
            h.True(Matches(packet, "src/Core/Acme.Core.csproj"), "a repository-relative path matches its suffix");
            h.True(Matches(packet, "Core/Acme.Core.csproj"), "a partial path suffix matches on a segment boundary");
            h.True(Matches(packet, "re/Acme.Core.csproj"), "a partial path suffix containing a separator matches even mid-segment");
            h.True(Matches(packet, "Acme.Core.csproj"), "a project file name with extension matches as a segment-bounded path suffix");
            h.False(Matches(packet, "src/Net/Acme.Net.csproj"), "another project's path does not match");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static string NormalizeSlashes(string path) => path.Replace('\\', '/');

    private static void Shuffle(DocfxTestHost h)
    {
        var root = RunActionTarget.NewTempRoot("docfx-unit-scope-shuffle");
        try
        {
            var packets = ScopeTarget.List(ScopeTarget.Model(h, "ProjectPacket"),
                Enumerable.Range(1, 5).Select(i => Packet(h, Path.Combine(root, $"P{i}", $"P{i}.csproj"), $"P{i}")));
            string Order(object rng) => string.Join(",", ((IEnumerable)ScopeTarget.Call(h, "SeededShuffle", packets, rng)!).Cast<object>()
                .Select(p => h.Get<string>(h.GetObj(p, "Project")!, "AssemblyName")));
            var first = Order(new Random(7));
            h.Equal(first, Order(new Random(7)), "the same seed reproduces the same order");
            h.Equal("P1,P2,P3,P4,P5", string.Join(",", packets.Cast<object>().Select(p => h.Get<string>(h.GetObj(p, "Project")!, "AssemblyName"))),
                "shuffling copies the source list");
            h.Equal("P1,P2,P3,P4,P5", string.Join(",", Order(new Random(7)).Split(',').OrderBy(s => s, StringComparer.Ordinal)), "shuffling keeps every packet");
            h.Equal(string.Empty, string.Join(",", ((IEnumerable)ScopeTarget.Call(h, "SeededShuffle",
                ScopeTarget.List(ScopeTarget.Model(h, "ProjectPacket"), []), new Random(1))!).Cast<object>()), "an empty list shuffles to an empty list");

            var seed = (long)ScopeTarget.Call(h, "GenerateSeed")!;
            h.True(seed >= 1, "a generated seed is positive");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static void LedgerScope(DocfxTestHost h)
    {
        var plan = ScopeTarget.ScopePlan(h, p =>
        {
            h.Set(p, "Mode", "scoped");
            h.Set(p, "ScopeKind", "uid");
            h.Set(p, "ScopeRestricted", true);
            h.Set(p, "HasUidScope", true);
        });
        Add(h, plan, "SelectedProjectPaths", "C:/repo/src/A.csproj");
        ((List<string>)h.GetObj(plan, "CanonicalSelectors")!).AddRange(["Demo.A", "Demo.B#1"]);
        var ledger = ScopeTarget.Call(h, "ToBehavioralLedgerScope", plan)!;
        h.Equal("BehavioralLedgerScope { Mode = scoped, ScopeKind = uid, ScopeRestricted = True, HasUidScope = True, SelectedProjectPaths = System.Collections.Generic.List`1[System.String], CanonicalSelectors = System.Collections.Generic.List`1[System.String] }",
            ledger.ToString(), "the ledger scope copies the plan's mode and flags");
        h.Equal("C:/repo/src/A.csproj", string.Join(",", h.Get<List<string>>(ledger, "SelectedProjectPaths")), "the ledger scope copies the selected projects");
        h.Equal("Demo.A,Demo.B#1", string.Join(",", h.Get<List<string>>(ledger, "CanonicalSelectors")), "the ledger scope copies the canonical selectors");
    }
}

internal static class ScopeObjectExtensions
{
    public static T Also<T>(this T value, Action<T> configure)
    {
        configure(value);
        return value;
    }
}
