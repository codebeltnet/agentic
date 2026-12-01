using System.Collections;

// Deterministic symbol ownership: duplicate simple type names across owning projects need exact-UID examples,
// unattributable type forwarding is flagged, and extension containers spanning projects need receiver-call evidence.
internal static class SymbolOwnershipTests
{
    public static void Run(DocfxTestHost h)
    {
        var root = RunActionTarget.NewTempRoot("docfx-unit-ownership");
        try
        {
            var repo = Path.Combine(root, "ownership");
            var a = ScopeTarget.Write(repo, "src/A/A.csproj", "<Project />");
            ScopeTarget.Write(repo, "src/A/Forwards.cs", """
                [assembly: TypeForwardedTo(typeof(Alpha.Widget))]
                [ assembly : TypeForwardedTo( typeof( Legacy.Old<T> ) ) ]
                [assembly:TypeForwardedTo(typeof(Bare))]
                """);
            var b = ScopeTarget.Write(repo, "src/B/B.csproj", "<Project />");
            var locked = ScopeTarget.Write(repo, "src/B/Locked.cs", "// declares nothing");
            var t = ScopeTarget.Write(repo, "test/T/T.csproj", "<Project />");
            var markdown = new[]
            {
                ScopeTarget.Write(repo, ".docfx/api/types/Alpha.Widget.md", "---\nuid: Alpha.Widget\n---\nOverview.\n\n## Examples\n\n```csharp\nvar w = new Widget();\n```\n"),
                ScopeTarget.Write(repo, ".docfx/api/types/Beta.Widget.md", "---\nuid: Beta.Widget\nexample:\n  - *content\n---\nNo code yet.\n"),
                ScopeTarget.Write(repo, ".docfx/api/types/Alpha.TextExtensions.md", """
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
                ScopeTarget.Write(repo, ".docfx/api/types/Alpha.TextExtensions.Indexed.md", """
                    ---
                    uid: Alpha.TextExtensions.Index(System.String)
                    example:
                      - *content
                    ---
                    ```csharp
                    var first = items[0].Index();
                    ```
                    """),
                ScopeTarget.Write(repo, ".docfx/api/types/Beta.TextExtensions.md", """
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
            var pa = ScopeTarget.Project(h, a, "Alpha.Assembly");
            var pb = ScopeTarget.Project(h, b, "Beta.Assembly");
            var pt = ScopeTarget.Project(h, t, "Test.Assembly", isTest: true);
            var ws = ScopeTarget.Workspace(h, repo, [pa, pb], markdown, new Dictionary<string, object[]>
            {
                ["Alpha"] = [pa],
                ["Alpha.Inner"] = [pa],
                ["Beta"] = [pb],
                ["Delta"] = [pa, pt],
            });
            object Api() => ScopeTarget.ApiModel(h, ["Alpha", "Alpha.Inner", "Beta", "Delta", "Unknown"],
            [
                ScopeTarget.TypeTarget(h, "Alpha.Widget", "Alpha"),
                ScopeTarget.TypeTarget(h, "Beta.Widget", "Beta"),
                ScopeTarget.TypeTarget(h, "Unknown.Widget", "Unknown"),
                ScopeTarget.TypeTarget(h, "Alpha.Gauge", "Alpha"),
                ScopeTarget.TypeTarget(h, "Alpha.Inner.Gauge", "Alpha.Inner"),
                ScopeTarget.TypeTarget(h, "Delta.Thing", "Delta"),
                ScopeTarget.TypeTarget(h, "Unknown.Thing", "Unknown"),
                ScopeTarget.TypeTarget(h, "Alpha.Solo", "Alpha"),
                ScopeTarget.ExtensionTarget(h, "Alpha.TextExtensions.Shout(System.String)", "Alpha", "Shout", "Alpha.TextExtensions"),
                ScopeTarget.ExtensionTarget(h, "Alpha.TextExtensions.Echo(System.String)", "Alpha", "Echo", "Alpha.TextExtensions"),
                ScopeTarget.ExtensionTarget(h, "Alpha.TextExtensions.Index(System.String)", "Alpha", "Index", "Alpha.TextExtensions"),
                ScopeTarget.ExtensionTarget(h, "Beta.TextExtensions.Whisper(System.String)", "Beta", "Whisper", "Beta.TextExtensions"),
                ScopeTarget.ExtensionTarget(h, "Beta.TextExtensions.Murmur(System.String)", "Beta", "Murmur", "Beta.TextExtensions"),
                ScopeTarget.ExtensionTarget(h, "Alpha.MathExtensions.Twice(System.Int32)", "Alpha", "Twice", "Alpha.MathExtensions"),
                ScopeTarget.ExtensionTarget(h, "Alpha.Inner.MathExtensions.Half(System.Int32)", "Alpha.Inner", "Half", "Alpha.Inner.MathExtensions"),
                ScopeTarget.ExtensionTarget(h, "Unknown.MathExtensions.Third(System.Int32)", "Unknown", "Third", "Unknown.MathExtensions"),
                ScopeTarget.ExtensionTarget(h, "Alpha.LoneExtensions.Only(System.Int32)", "Alpha", "Only", "Alpha.LoneExtensions"),
            ]);

            string Validate(object plan)
            {
                var report = ScopeTarget.Report(h);
                // On Windows an exclusively locked source file is unreadable and skipped; elsewhere the lock is advisory.
                // The file declares nothing, so the outcome is the same either way.
                using (new FileStream(locked, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                {
                    ScopeTarget.Call(h, "ValidateSymbolOwnership", Api(), ws, plan, report);
                }
                return ScopeTarget.Messages(h, report) + "\n--\n" + ScopeTarget.Messages(h, report, "Warnings");
            }

            const string WidgetCollision = "SYMBOL_COLLISION_UNRESOLVED||Alpha|Simple type name 'Widget' exists in multiple assemblies/namespaces (Alpha.Widget [Alpha.Assembly]; Beta.Widget [Beta.Assembly]; Unknown.Widget [(unknown)]), and exact-UID example mappings are still missing for `Beta.Widget`, `Unknown.Widget`. Add a C# example mapped to each exact type UID; a namespace-level or simple-name mapping does not establish ownership.";
            const string ExtensionOwner = "EXTENSION_OWNER_AMBIGUOUS||Alpha|Extension container 'TextExtensions' is declared in multiple namespaces/assemblies (Alpha [Alpha.Assembly], Beta [Beta.Assembly]), and receiver-style ownership evidence is still missing for `Beta.TextExtensions.Murmur(System.String)`, `Beta.TextExtensions.Whisper(System.String)`. Map each example to its exact declaring-type or method UID and invoke it through receiver syntax such as `receiver.Murmur(...)`; namespace-level mappings and static `TextExtensions.Murmur(receiver)` calls do not disambiguate the owner.";
            const string Forwarding = """
                TYPE_FORWARDING_UNRESOLVED|src/A/Forwards.cs||Type 'Legacy.Old<T>' is forwarded from 'Alpha.Assembly' but cannot be matched to a documented type target. Resolve which project and UID documents the forwarded family before authoring.
                TYPE_FORWARDING_UNRESOLVED|src/A/Forwards.cs||Type 'Bare' is forwarded from 'Alpha.Assembly' but cannot be matched to a documented type target. Resolve which project and UID documents the forwarded family before authoring.
                """;

            using var check = new SoftAssert(h);
            check.Equal($"{WidgetCollision}\n{ExtensionOwner}\n--\n{Forwarding.ReplaceLineEndings("\n")}", Validate(ScopeTarget.ScopePlan(h)),
                "a repository run reports every cross-project collision without exact evidence and every unattributed forward");

            var project = ScopeTarget.ScopePlan(h, p => h.Set(p, "ScopeRestricted", true));
            ((HashSet<string>)h.GetObj(project, "SelectedNamespaces")!).Add("Alpha");
            ((HashSet<string>)h.GetObj(project, "SelectedProjectPaths")!).Add(Path.GetFullPath(b));
            check.Equal("\n--\n", Validate(project), "a project scope only compares in-scope namespaces and only scans selected projects for forwards");

            object UidPlan(params string[] uids)
            {
                var plan = ScopeTarget.ScopePlan(h, p => { h.Set(p, "ScopeRestricted", true); h.Set(p, "HasUidScope", true); });
                foreach (var uid in uids)
                {
                    ((HashSet<string>)h.GetObj(plan, "SelectedUids")!).Add(uid);
                }
                return plan;
            }

            check.Equal($"{WidgetCollision.Replace("for `Beta.Widget`, `Unknown.Widget`", "for `Beta.Widget`")}\n--\n", Validate(UidPlan("Beta.Widget")),
                "a UID scope reports only the selected colliding UID");
            check.Equal("\n--\n", Validate(UidPlan("Alpha.Widget")), "a selected UID with exact example evidence is resolved even when its siblings are not");
            check.Equal($"{ExtensionOwner}\n--\n", Validate(UidPlan("Beta.TextExtensions")), "a selected extension container reports its unresolved methods");
            check.Equal("\n--\n", Validate(UidPlan("Alpha.TextExtensions")), "receiver calls, including null-conditional, parenthesized and indexed receivers, resolve ownership");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
