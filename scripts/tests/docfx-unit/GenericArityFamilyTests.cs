using System.Collections;

// Auto-detected generic-arity families: grouping Foo`1..Foo`N, the anchor's behavioral example and the namespace
// guidance that must exist before siblings are skipped, scope-gated discovery, and removal of covered targets.
internal static class GenericArityFamilyTests
{
    private const string Lead = "Configure a realistic worker request with the type below and print the formatted response to the console.";

    private static string Section(string uid, string code) =>
        $"---\nuid: {uid}\nexample:\n  - *content\n---\n\n{Lead}\n\n```csharp\n{code}\n```\n";

    public static void Run(DocfxTestHost h)
    {
        var root = RunActionTarget.NewTempRoot("docfx-unit-families");
        try
        {
            var repo = Path.Combine(root, "families");
            var docfx = Path.Combine(repo, ".docfx");
            var markdown = new[]
            {
                ScopeTarget.Write(repo, ".docfx/api/types/Demo.Box`1.md", Section("Demo.Box`1", "var box = new Box<int>(42);\nConsole.WriteLine(box.Format());")),
                ScopeTarget.Write(repo, ".docfx/api/types/Other.Pair`1.md", $"---\nuid: Other.Pair`1\nexample:\n  - *content\n---\n\n{Lead}\n"),
                ScopeTarget.Write(repo, ".docfx/api/types/Third.Map`1.md", Section("Third.Map`1", "var map = new Map<int>(42);\nConsole.WriteLine(map.Format());")),
                ScopeTarget.Write(repo, ".docfx/api/types/Fourth.Kv`1.md", Section("Fourth.Kv`1", "var kv = new Kv<int>(42);\nConsole.WriteLine(kv.Format());")),
            };
            var pages = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["Demo"] = ScopeTarget.Write(repo, ".docfx/api/namespaces/Demo.md", "---\nuid: Demo\n---\nStart with Box and choose a higher arity when you need more values.\n"),
                ["Other"] = ScopeTarget.Write(repo, ".docfx/api/namespaces/Other.md", "---\nuid: Other\n---\nChoose the type that matches your data.\n"),
                ["Fourth"] = ScopeTarget.Write(repo, ".docfx/api/namespaces/Fourth.md", "---\nuid: Fourth\n---\nThe Kv family is documented here.\n"),
            };
            var ws = ScopeTarget.Workspace(h, repo, [], markdown);
            object Api() => ScopeTarget.ApiModel(h, ["Demo", "Other", "Third", "Fourth"],
            [
                ScopeTarget.TypeTarget(h, "Demo.Box`2", "Demo"),
                ScopeTarget.TypeTarget(h, "Demo.Box`1", "Demo"),
                ScopeTarget.TypeTarget(h, "Demo.Single`1", "Demo"),
                ScopeTarget.TypeTarget(h, "Demo.Plain", "Demo"),
                ScopeTarget.TypeTarget(h, "Demo.Odd`x", "Demo"),
                ScopeTarget.ExtensionTarget(h, "Demo.BoxExtensions.Fold``1(Demo.Box{``0})", "Demo", "Fold<T>", "Demo.BoxExtensions"),
                ScopeTarget.TypeTarget(h, "Other.Pair`3", "Other"),
                ScopeTarget.TypeTarget(h, "Other.Pair`1", "Other"),
                ScopeTarget.TypeTarget(h, "Other.Pair`2", "Other"),
                ScopeTarget.TypeTarget(h, "Third.Map`1", "Third"),
                ScopeTarget.TypeTarget(h, "Third.Map`2", "Third"),
                ScopeTarget.TypeTarget(h, "Fourth.Kv`1", "Fourth"),
                ScopeTarget.TypeTarget(h, "Fourth.Kv`2", "Fourth"),
            ]);

            (string Families, string Errors) Detect(object api, object plan)
            {
                var report = ScopeTarget.Report(h);
                var families = (IEnumerable)ScopeTarget.Call(h, "DetectGenericArityFamilies", repo, docfx, api, ws, pages, plan, report, null)!;
                return (string.Join("\n", families.Cast<object>().Select(f => string.Join("|",
                        h.Get<string>(f, "FamilyId"), h.Get<string>(f, "NamespaceUid"), h.Get<string>(f, "AnchorUid"),
                        string.Join(",", h.Get<List<string>>(f, "CoveredUids")), h.Get<string>(f, "Rationale"), h.Get<bool>(f, "Valid")))),
                    ScopeTarget.Messages(h, report));
            }

            const string ExpectedFamilies = """
                Box-arity|Demo|Demo.Box`1|Demo.Box`2|generic-arity|True
                Pair-arity|Other|Other.Pair`1|Other.Pair`2,Other.Pair`3|generic-arity|False
                Map-arity|Third|Third.Map`1|Third.Map`2|generic-arity|False
                Kv-arity|Fourth|Fourth.Kv`1|Fourth.Kv`2|generic-arity|False
                """;
            const string ExpectedErrors = """
                FAMILY_ANCHOR_EXAMPLE_MISSING|.docfx/api/types/Other.Pair`1.md|Other|Auto-detected generic-arity family 'Pair-arity' anchor 'Other.Pair`1' has no valid, behavioral example. The anchor must demonstrate the shared workflow before siblings can be skipped from standalone examples.
                FAMILY_NAMESPACE_GUIDANCE_MISSING|.docfx/api/namespaces/Other.md|Other|Auto-detected generic-arity family 'Pair-arity' requires the namespace page 'Other' to name the anchor 'Pair' and explain how consumers choose among the arity siblings.
                FAMILY_NAMESPACE_GUIDANCE_MISSING||Third|Auto-detected generic-arity family 'Map-arity' requires the namespace page 'Third' to name the anchor 'Map' and explain how consumers choose among the arity siblings.
                FAMILY_NAMESPACE_GUIDANCE_MISSING|.docfx/api/namespaces/Fourth.md|Fourth|Auto-detected generic-arity family 'Kv-arity' requires the namespace page 'Fourth' to name the anchor 'Kv' and explain how consumers choose among the arity siblings.
                """;

            using (var a = new SoftAssert(h))
            {
                var full = Detect(Api(), ScopeTarget.ScopePlan(h));
                a.Equal(ExpectedFamilies.ReplaceLineEndings("\n"), full.Families, "families group arity siblings under the lowest-arity anchor");
                a.Equal(ExpectedErrors.ReplaceLineEndings("\n"), full.Errors, "a family needs an anchor example and namespace guidance that names the anchor and explains the choice");

                // Detection and its diagnostics do not depend on scope; scope only gates consumer API discovery.
                var project = ScopeTarget.ScopePlan(h, p => h.Set(p, "ScopeRestricted", true));
                ((HashSet<string>)h.GetObj(project, "SelectedNamespaces")!).Add("Demo");
                a.Equal(full, Detect(Api(), project), "a project scope detects the same families");
                foreach (var selected in new[] { "Other.Pair`3", "Third.Map`1", "Nope" })
                {
                    var uid = ScopeTarget.ScopePlan(h, p => { h.Set(p, "ScopeRestricted", true); h.Set(p, "HasUidScope", true); });
                    ((HashSet<string>)h.GetObj(uid, "SelectedUids")!).Add(selected);
                    a.Equal(full, Detect(Api(), uid), $"a UID scope selecting '{selected}' detects the same families");
                }
            }

            var api = Api();
            var report = ScopeTarget.Report(h);
            var families = ScopeTarget.Call(h, "DetectGenericArityFamilies", repo, docfx, api, ws, pages, ScopeTarget.ScopePlan(h), report, null)!;
            ScopeTarget.Call(h, "ApplySkippedFamilies", api, families);
            string Targets(object model) => string.Join(",", ((IEnumerable)h.GetObj(model, "RequiredExampleTargets")!).Cast<object>().Select(t => h.Get<string>(t, "Uid")));
            h.Equal("Demo.Box`1,Demo.Single`1,Demo.Plain,Demo.Odd`x,Demo.BoxExtensions.Fold``1(Demo.Box{``0}),Other.Pair`3,Other.Pair`1,Other.Pair`2,Third.Map`1,Third.Map`2,Fourth.Kv`1,Fourth.Kv`2",
                Targets(api), "only a valid family's covered siblings lose their standalone example obligation");
            var demo = ((IEnumerable)h.GetObj(api, "Namespaces")!).Cast<object>().First();
            h.Equal("Demo.Box`1,Demo.Single`1,Demo.Plain,Demo.Odd`x,Demo.BoxExtensions.Fold``1(Demo.Box{``0})", Targets(demo), "covered siblings are also removed from their namespace");

            var invalidOnly = Api();
            var invalidFamilies = ScopeTarget.List(ScopeTarget.Model(h, "SkippedFamily"), ((IEnumerable)families).Cast<object>().Where(f => !h.Get<bool>(f, "Valid")));
            ScopeTarget.Call(h, "ApplySkippedFamilies", invalidOnly, invalidFamilies);
            h.Equal(13, ((IList)h.GetObj(invalidOnly, "RequiredExampleTargets")!).Count, "invalid families never remove targets");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
