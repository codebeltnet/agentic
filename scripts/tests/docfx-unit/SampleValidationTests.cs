using System.Collections;

internal static class SampleValidationTests
{
    internal static Type Target(DocfxTestHost host) =>
        host.Assembly.GetType("DocfxSampleValidation") ?? host.Type("DocfxValidator");

    public static void Run(DocfxTestHost host)
    {
        var root = RunActionTarget.NewTempRoot("docfx-sample-unit");
        try
        {
            ValidateContexts(host, root);
            ValidateChangedPages(host, root);
            ValidateEmptySelection(host, root);
            ValidateAllowlist(host, root);
            ValidateSkipMatching(host, root);
            ValidateReferencePlans(host, root);
            ValidateParallelism(host);
            ValidateMissingBuildEvidence(host, root);
            ValidateDiagnostics(host, root);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static void ValidateEmptySelection(DocfxTestHost host, string root)
    {
        var page = RunActionTarget.Write(root, "Selection.md", """
            ---
            uid: Demo.Widget
            ---

            ```csharp
            Console.WriteLine(1);
            ```
            """);
        var workspace = ScopeTarget.Workspace(host, root, [], [page]);

        void Check(string[] arguments, HashSet<string>? changes, bool uidScoped)
        {
            var scope = host.New(ScopeTarget.Model(host, "ScopePlan"));
            host.Set(scope, "ScopeRestricted", uidScoped);
            host.Set(scope, "HasUidScope", uidScoped);
            host.Get<HashSet<string>>(scope, "SelectedUids").Add("Demo.Other");
            var report = host.New("Report");
            host.InvokeStatic(Target(host), "ValidateSamples", workspace, ProcessUnderTest.ParseOptions(host, arguments),
                changes, scope, new HashSet<string>(), false, 1, null, null, report);
            host.Equal(0, ((IList)host.GetObj(report, "Errors")!).Count,
                "an out-of-scope fence is excluded before validating its invalid standalone structure");
            host.Equal(0, host.Get<int>(host.GetObj(report, "Summary")!, "SamplesCompiled"),
                "an empty sample selection performs no compilation");
        }

        Check(["--json", "--changed-only"], new HashSet<string> { Path.Combine(root, "Unrelated.cs") }, false);
        Check(["--json"], null, true);
    }

    private static void ValidateContexts(DocfxTestHost host, string root)
    {
        var project = RunActionTarget.Write(root, "Demo.csproj", "<Project />");
        var source = RunActionTarget.Write(root, "Demo.cs", "namespace Demo;\r\npublic class Widget {}\r\n");
        var page = Path.Combine(root, "Demo.md");
        const string binding = "// docfx-context: Demo.csproj\n// docfx-source: Demo.cs\n";

        (string? Error, object? Context) Resolve(string code)
        {
            var args = new object?[] { host.New("SampleFence", page, 1, 1, code), root, null };
            var error = (string?)host.InvokeStatic(Target(host), "ResolveSampleContext", args);
            return (error, args[2]);
        }

        host.Equal<(string?, object?)>((null, null), Resolve("public class Standalone {}"), "unbound fence");
        var valid = Resolve(binding + "public class Widget {}");
        host.Equal<string?>(null, valid.Error, "whole-line excerpt can bind across newline styles");
        host.Equal(project, host.Get<string>(valid.Context!, "Project"), "resolved project");
        host.Equal(source, host.Get<string>(valid.Context!, "Source"), "resolved source");
        host.Contains("exactly two leading lines", Resolve("// docfx-context: Demo.csproj").Error!, "incomplete binding");
        host.Contains("exactly two leading lines", Resolve("namespace Demo;\n" + binding).Error!, "misplaced binding");
        host.Contains("repository-relative .csproj", Resolve(binding.Replace("Demo.csproj", project) + "public class Widget {}").Error!, "absolute project path");
        host.Contains("repository-relative .cs", Resolve(binding.Replace("Demo.cs\n", "Demo.txt\n") + "public class Widget {}").Error!, "wrong source extension");
        host.Contains("must exist inside", Resolve(binding.Replace("Demo.cs\n", "../Demo.cs\n") + "public class Widget {}").Error!, "source escapes repository");
        host.Contains("must exist inside", Resolve(binding.Replace("Demo.cs\n", "Missing.cs\n") + "public class Widget {}").Error!, "missing source");
        host.Contains("contiguous whole-line excerpt", Resolve(binding + "class Widget").Error!, "partial line");
        host.Contains("contiguous whole-line excerpt", Resolve(binding).Error!, "empty excerpt");
    }

    private static void ValidateChangedPages(DocfxTestHost host, string root)
    {
        var page = RunActionTarget.Write(root, "Context.md", """
            # Context

            ```csharp
            // docfx-context: Removed.csproj
            // docfx-source: Moved.cs
            public class Widget {}
            ```
            """);
        var invalidPage = RunActionTarget.Write(root, "InvalidContext.md",
            "```csharp\n// docfx-source: Bad\0.cs\npublic class Widget {}\n```");
        var workspace = ScopeTarget.Workspace(host, root, [], [page, invalidPage]);

        bool IsSelected(string changed) => (bool)host.InvokeStatic(Target(host), "ShouldValidateSamplePage", workspace, page,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Path.Combine(root, changed) })!;

        host.True(IsSelected("Context.md"), "changed Markdown selects its samples");
        host.True(IsSelected(".docfx/docfx.json"), "changed DocFX configuration selects samples");
        host.True(IsSelected("Removed.csproj"), "deleted projects still select their bound samples");
        host.True(IsSelected("Moved.cs"), "moved sources still select their bound samples");
        host.False(IsSelected("Unrelated.cs"), "unrelated changes leave the page out of sample validation");
        host.False((bool)host.InvokeStatic(Target(host), "ShouldValidateSamplePage", workspace, invalidPage,
            new HashSet<string> { Path.Combine(root, "Unrelated.cs") })!,
            "an invalid binding path does not abort changed-page selection");
    }

    private static void ValidateParallelism(DocfxTestHost host)
    {
        const string variable = "DOCFX_DIGEST_SAMPLE_PARALLELISM";
        var original = Environment.GetEnvironmentVariable(variable);
        var maximum = Math.Clamp(Environment.ProcessorCount, 1, 16);
        try
        {
            int Resolve(params string[] args) => (int)host.InvokeStatic(Target(host),
                "GetSampleValidationParallelism", ProcessUnderTest.ParseOptions(host, args), 2)!;

            Environment.SetEnvironmentVariable(variable, "999");
            host.Equal(maximum, Resolve(), "environment parallelism is capped by the host and supported limit");
            host.Equal(1, Resolve("--sample-parallelism", "1"), "CLI parallelism takes precedence");
            Environment.SetEnvironmentVariable(variable, "0");
            host.Equal(2, Resolve(), "a nonpositive environment override falls back");
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, original);
        }
    }

    private static void ValidateMissingBuildEvidence(DocfxTestHost host, string root)
    {
        var args = new object?[] { Path.Combine(root, "missing.binlog"), null };
        var evidence = (IList)host.InvokeStatic(Target(host), "ReadSampleBuildEvidence", args)!;
        host.Equal(0, evidence.Count, "missing build log supplies no compiler evidence");
        host.Contains("Cannot read native build evidence", (string)args[1]!, "missing build log reports the evidence failure");
    }

    private static void ValidateAllowlist(DocfxTestHost host, string root)
    {
        (IList Entries, IList Errors) Load(string? contents)
        {
            if (contents is not null)
            {
                RunActionTarget.Write(root, "skip-compile-allowlist.json", contents);
            }
            var report = host.New("Report");
            var entries = (IList)host.InvokeStatic(Target(host), "LoadApprovedSkipEntries", root, root, report)!;
            return (entries, (IList)host.GetObj(report, "Errors")!);
        }

        host.Equal(0, Load(null).Errors.Count, "absent allowlist is optional");
        foreach (var invalid in new[] { "{", "[]", "{}", """{"entries": true}""" })
        {
            var result = Load(invalid);
            host.Equal(0, result.Entries.Count, "invalid allowlist contains no approvals");
            host.Equal(1, result.Errors.Count, "invalid allowlist is reported");
        }
        var mixed = Load("""
            {
              // Existing waivers.
              "entries": [
                42,
                {"diagnosticCode": 12},
                {"diagnosticCode":"SAMPLE_COMPILE_FAILED","filePath":"Demo.md","reason":"external service","approval":"review","lifetime":"temporary"},
                {"diagnosticCode":"SAMPLE_COMPILE_FAILED","filePath":"Demo.md","uid":"Demo.Widget","reason":"external service","approval":"review","lifetime":"forever"},
                {"diagnosticCode":"SAMPLE_COMPILE_FAILED","filePath":"Demo.md","uid":"Demo.Widget","reason":"external service","approval":"review","lifetime":"TEMPORARY"},
                {"diagnosticCode":"SAMPLE_COMPILE_FAILED","filePath":"Demo.md","uid":null,"symbol":"Widget","reason":"external service","approval":"review","lifetime":"PERMANENT"},
              ],
            }
            """);
        host.Equal(4, mixed.Errors.Count, "invalid entries are reported individually");
        host.Equal(2, mixed.Entries.Count, "valid UID and symbol entries survive");
        host.Equal("temporary", host.Get<string>(mixed.Entries[0]!, "Lifetime"), "normalized temporary lifetime");
        host.Equal("permanent", host.Get<string>(mixed.Entries[1]!, "Lifetime"), "normalized permanent lifetime");
    }

    private static void ValidateSkipMatching(DocfxTestHost host, string root)
    {
        const string uid = "Demo.Widget";
        const string symbol = "Widget";
        const string reason = "requires an externally provisioned database schema";
        const string markerText = "// dotnet-docfx-digest:skip-compile - " + reason;
        var page = Path.Combine(root, "Demo.md");
        var workspace = ScopeTarget.Workspace(host, root, [], []);
        var sample = host.New("SampleFence", page, 2, 1, markerText);
        var skip = host.New("SkipMarkerInfo", true, markerText, reason, 0);
        var owner = host.New("SampleOwnerInfo", uid, symbol);

        foreach (var index in new[] { 1, 2 })
        {
            var location = index == 2 ? "at the same fence" : "after the fence moves";
            var plain = index == 2 ? ["Console.WriteLine(0);"] : Array.Empty<string>();
            string[] Current(string? currentUid, string text = markerText) =>
                [.. plain.Select(code => Owned(currentUid, code)), Owned(currentUid, text)];
            var current = index == 2 ? 2 : 1;
            CheckSkipHistory(host, root, Current(uid), [(index, markerText, reason, uid)], [current], $"unchanged waiver survives {location}");
            CheckSkipHistory(host, root, Current(uid, markerText + "."), [(index, markerText, reason, uid)], [], $"edited marker is new {location}");
            CheckSkipHistory(host, root, Current(uid), [(index, markerText, reason + ".", uid)], [], $"edited reason is new {location}");
            CheckSkipHistory(host, root, Current(uid), [(index, markerText, reason, "Demo.Other")], [], $"a different UID cannot inherit the waiver {location}");
            CheckSkipHistory(host, root, Current(uid), [(index, markerText, reason, null)], [current], $"an unowned baseline still matches {location}");
            CheckSkipHistory(host, root, Current(null), [(index, markerText, reason, uid)], [current], $"an unowned current fence still matches {location}");
        }

        ValidateSkipReconciliation(host, root, markerText, reason);

        var entries = (IList)host.GetObj(workspace, "SkipAllowlistEntries")!;
        foreach (var (code, path, entryUid, entrySymbol, entryReason) in new[]
        {
            ("OTHER_DIAGNOSTIC", page, uid, symbol, reason),
            ("SAMPLE_COMPILE_FAILED", Path.Combine(root, "Other.md"), uid, symbol, reason),
            ("SAMPLE_COMPILE_FAILED", page, "Demo.Other", symbol, reason),
            ("SAMPLE_COMPILE_FAILED", page, uid, "Other", reason),
            ("SAMPLE_COMPILE_FAILED", page, uid, symbol, reason + ".")
        })
        {
            entries.Add(host.New("ApprovedSkipEntry", code, Path.GetFileName(path), path,
                entryUid, entrySymbol, entryReason, "review", "temporary"));
        }
        object? FindApproval() => host.InvokeStatic(Target(host), "FindApprovedSkipEntry", workspace, sample, owner, skip);
        host.Equal<object?>(null, FindApproval(), "each approval criterion rejects its corresponding mismatch");
        var matching = host.New("ApprovedSkipEntry", "sample_compile_failed", "Demo.md", page, uid,
            symbol, "  " + reason + "  ", "review", "temporary");
        entries.Add(matching);
        host.Equal(matching, FindApproval(), "code is case-insensitive and reason whitespace is normalized");
    }

    private static void ValidateSkipReconciliation(DocfxTestHost host, string root, string marker, string reason)
    {
        const string widget = "Demo.Widget";
        const string gadget = "Demo.Gadget";
        const string plain = "Console.WriteLine(0);";
        var edited = marker + " in staging";

        CheckSkipHistory(host, root, [Owned(widget, marker), Owned(widget, marker)],
            [(1, marker, reason, widget)], [1], "a duplicated fence cannot reuse its original's historical marker");
        CheckSkipHistory(host, root, [Owned(widget, plain), Owned(widget, marker), Owned(widget, marker)],
            [(1, marker, reason, widget)], [2], "a moved marker keeps its approval while its later duplicate is new");
        CheckSkipHistory(host, root, [Owned(widget, edited), Owned(widget, marker)],
            [(1, marker, reason, widget)], [2], "an edited reason releases its historical marker to the unchanged fence");
        CheckSkipHistory(host, root, [Owned(widget, edited), Owned(widget, marker), Owned(widget, marker)],
            [(1, marker, reason, widget)], [2], "an edited reason does not give two unchanged fences one historical marker");
        CheckSkipHistory(host, root, [Owned(widget, marker), Owned(widget, marker), Owned(widget, marker)],
            [(1, marker, reason, widget), (2, marker, reason, widget)], [1, 2], "each legitimate historical marker approves exactly one fence");
        CheckSkipHistory(host, root, [Owned(widget, plain), Owned(widget, marker), Owned(widget, marker)],
            [(1, marker, reason, widget), (2, marker, reason, widget)], [2, 3], "multiple historical markers survive a shared move");
        CheckSkipHistory(host, root, [Owned(widget, marker), Owned(widget, marker), Owned(gadget, marker)],
            [(1, marker, reason, widget), (2, marker, reason, gadget)], [1, 3], "a duplicated UID cannot inherit an unselected sibling's historical marker");
        CheckSkipHistory(host, root, [Owned(gadget, marker), Owned(widget, marker)],
            [(1, marker, reason, widget), (2, marker, reason, null)], [1, 2], "an owned historical marker is reserved before an unowned one is shared");
        CheckSkipHistory(host, root, [Owned(widget, marker), Owned(gadget, marker)],
            [(1, marker, reason, null), (2, marker, reason, widget)], [1, 2], "an unowned historical marker is reassigned so both owners survive");
        CheckSkipHistory(host, root, [Owned(widget, plain), Owned(widget, marker), Owned(gadget, marker)],
            [(1, marker, reason, null), (3, marker, reason, widget)], [2, 3], "a moved owner ranks its own historical marker before an unowned one");
        CheckSkipHistory(host, root, [Owned(widget, marker), Owned(widget, marker)],
            [(2, marker, reason, widget)], [2], "a newly introduced earlier fence cannot take an unchanged later fence's historical marker");
    }

    private static string Owned(string? uid, string code)
    {
        var fence = $"```csharp\n{code}\nConsole.WriteLine(1);\n```\n\n";
        return uid is null ? fence : $"---\nuid: {uid}\nexample: *content\n---\n\n{fence}";
    }

    // Evaluates every current marker repository-wide, in reverse traversal and selected alone,
    // each in a fresh workspace, so the reconciliation cannot depend on scope or visiting order.
    private static void CheckSkipHistory(DocfxTestHost host, string root, string[] sections,
        (int Index, string Text, string Reason, string? Uid)[] baseline, int[] expected, string scenario)
    {
        var page = RunActionTarget.Write(root, "History.md", string.Concat(sections));
        var markers = ((IEnumerable)host.InvokeStatic(host.Type("DocfxMarkdownParser"), "ExtractFences", [typeof(string)], [page])!)
            .Cast<object>().Where(f => host.Get<string>(f, "Code").Contains("skip-compile", StringComparison.Ordinal)).ToList();
        var markerType = ScopeTarget.Model(host, "BaselineSkipMarker");

        HashSet<int> Approved(IEnumerable<object> selected)
        {
            var workspace = ScopeTarget.Workspace(host, root, [], [page]);
            ((IDictionary)host.GetObj(workspace, "BaselineSkipMarkersByFile")!)[Path.GetFullPath(page)] = ScopeTarget.List(markerType,
                baseline.Select(m => host.New(markerType, m.Index, m.Text, m.Reason, m.Uid, m.Uid ?? "History")));
            return selected.Where(f => (bool)host.InvokeStatic(Target(host), "SkipMarkerExistedBeforeRun", workspace, f, null)!)
                .Select(f => host.Get<int>(f, "FenceIndex")).ToHashSet();
        }

        var describe = (IEnumerable<int> set) => "[" + string.Join(",", set.Order()) + "]";
        host.Equal(describe(expected), describe(Approved(markers)), $"{scenario} (repository-wide)");
        host.Equal(describe(expected), describe(Approved(Enumerable.Reverse(markers))), $"{scenario} (reverse traversal)");
        foreach (var fence in markers)
        {
            var index = host.Get<int>(fence, "FenceIndex");
            host.Equal(expected.Contains(index), Approved([fence]).Contains(index), $"{scenario} (fence #{index} selected alone)");
        }
    }

    private static void ValidateDiagnostics(DocfxTestHost host, string root)
    {
        string Hints(string diagnostics) =>
            (string)host.InvokeStatic(Target(host), "AddSampleCompileHints", diagnostics)!;

        const string helper = "CS1061: 'Widget' does not contain a definition for 'Tune' and no accessible extension method";
        const string linq = "CS1061: 'Widget' does not contain a definition for 'Select' and no accessible extension method";
        const string benchmark = "CS1061: 'Widget' does not contain a definition for 'AddJob' and no accessible extension method";
        host.Equal("CS0029: bad assignment", Hints("CS0029: bad assignment"), "unrelated diagnostics are preserved");
        var hints = Hints(string.Join("\n", helper, linq, benchmark, helper));
        host.Contains("namespace that defines extension method `Tune`", hints, "generic extension hint");
        host.Contains("using System.Linq;", hints, "LINQ hint");
        host.Contains("using BenchmarkDotNet.Configs;", hints, "BenchmarkDotNet hint");
        host.Equal(3, hints.Split("Hint:").Length - 1, "duplicate hints are suppressed");

        var project = Path.Combine(root, "Demo.csproj");
        var source = Path.Combine(root, "Demo.cs");
        var worker = host.New(host.NestedType(Target(host).Name, "SampleWorker"), 0, root, project, source, "Demo", false);
        string Extract(string stdout, string stderr) => (string)host.InvokeStatic(Target(host), "ExtractSampleDiagnostics",
            host.New(ProcessUnderTest.Model(host, "ProcessResult"), 1, stdout, stderr), worker)!;

        var compilerError = $"{source}(1,1): error CS0029 [{project}]";
        host.Equal(compilerError, Extract($"Unrelated build output\r\n{compilerError}\r\n", compilerError),
            "worker diagnostics omit unrelated output and repeated compiler errors");
        host.Equal(Hints("Build failed.\n" + linq),
            Extract("Build failed.\n", linq), "a batch-only error retains both streams and adds compiler guidance");

        const string linqMethods =
            "Aggregate All Any Append Average Cast Concat Contains Count DefaultIfEmpty Distinct ElementAt Except " +
            "First FirstOrDefault GroupBy GroupJoin Intersect Join Last LastOrDefault LongCount Max Min OfType OrderBy " +
            "OrderByDescending Prepend Reverse Select SelectMany SequenceEqual Single SingleOrDefault Skip SkipLast SkipWhile " +
            "Sum Take TakeLast TakeWhile ThenBy ThenByDescending ToArray ToDictionary ToHashSet ToList ToLookup Union Where Zip";
        foreach (var method in linqMethods.Split(' '))
        {
            host.Contains("using System.Linq;", Hints(linq.Replace("'Select'", $"'{method}'")), $"LINQ hint for {method}");
        }
    }

    private static void ValidateReferencePlans(DocfxTestHost host, string root)
    {
        var corePath = Path.Combine(root, "Core", "Core.csproj");
        var utilitiesPath = Path.Combine(root, "Utility", "Utility.csproj");
        var unrelatedPath = Path.Combine(root, "Other", "Other.csproj");
        var core = ScopeTarget.Project(host, corePath, "Demo.Core", packageId: "Demo.Core");
        var utilities = ScopeTarget.Project(host, utilitiesPath, "Demo.Utility");
        var unrelated = ScopeTarget.Project(host, unrelatedPath, "Demo.Other");
        var page = RunActionTarget.Write(root, "Widget.md", "---\nuid: Demo.Core.Widget\nexample: *content\n---\n");
        var workspace = ScopeTarget.Workspace(host, root, [core, utilities, unrelated], [page],
            new Dictionary<string, object[]> { ["Demo.Core"] = [core], ["Demo.Utility"] = [utilities] });
        var session = ConsumerApiTestTarget.CreateSession(host, root,
            (IList)host.GetObj(workspace, "LibraryProjects")!, (IDictionary)host.GetObj(workspace, "NamespaceProjects")!);

        object Resolve(string path, string code, string kind, bool packages)
        {
            var sample = host.New("SampleFence", path, 1, 1, code);
            return host.InvokeStatic(Target(host), "ResolveSampleReferenceSet", sample, workspace, kind, packages, session)!;
        }

        var projectPlan = Resolve(page, "using Demo.Core;\nusing Demo.Utility;\nnamespace Examples; class Sample {}", "lib", false);
        host.Equal(string.Join("|", corePath, utilitiesPath), string.Join("|", host.Get<List<string>>(projectPlan, "Items")),
            "owning and imported references are scoped and deduplicated");

        var packagePlan = Resolve(Path.Combine(root, "Demo.Core.md"), "using Demo.Utility;\n// Program.cs", "app", true);
        host.Equal(string.Join("|", "pkg:Demo.Core@*", $"proj:{utilitiesPath}"), string.Join("|", host.Get<List<string>>(packagePlan, "Items")),
            "package mode retains projects that have no package id");
        var app = (string)host.InvokeStatic(Target(host), "GenerateSampleProject", packagePlan, "net10.0", true)!;
        host.Contains("<OutputType>Exe</OutputType>", app, "program sample generates an executable");
        host.Contains("""<PackageReference Include="Demo.Core" Version="*" />""", app, "package reference is generated");
        host.Contains($"""<ProjectReference Include="{utilitiesPath}" />""", app, "fallback project reference is generated");

        var fallback = Resolve(Path.Combine(root, "Unowned.md"), "", "lib", false);
        host.True(host.Get<List<string>>(fallback, "Items").Contains(unrelatedPath), "unowned samples use the documented project set");

        var namespacePage = RunActionTarget.Write(root, "Overview.md", "---\nuid: Demo.Utility\nexample: *content\n---\n");
        var namespaceWorkspace = ScopeTarget.Workspace(host, root, [core, utilities, unrelated], [namespacePage],
            new Dictionary<string, object[]> { ["Demo.Utility"] = [utilities] });
        var sample = host.New("SampleFence", namespacePage, 1, 1, "public class Sample {}");
        var namespacePlan = host.InvokeStatic(Target(host), "ResolveSampleReferenceSet", sample, namespaceWorkspace,
            "lib", false, session)!;
        host.Equal(utilitiesPath, string.Join("|", host.Get<List<string>>(namespacePlan, "Items")),
            "an exact namespace UID supplies the owning project even when the file stem differs");
        var library = (string)host.InvokeStatic(Target(host), "GenerateSampleProject", namespacePlan, "net10.0", false)!;
        host.Contains("<ImplicitUsings>disable</ImplicitUsings>", library, "library samples must state their imports explicitly");

        var multipleSections = RunActionTarget.Write(root, "MultipleSections.md",
            "---\nuid: Other.Unknown\n---\n\n---\nuid: Demo.Utility\n---\n");
        var multiWorkspace = ScopeTarget.Workspace(host, root, [core, utilities, unrelated], [multipleSections],
            new Dictionary<string, object[]> { ["Demo.Utility"] = [utilities] });
        var multiSample = host.New("SampleFence", multipleSections, 1, 1, "public class Sample {}");
        var multiPlan = host.InvokeStatic(Target(host), "ResolveSampleReferenceSet", multiSample, multiWorkspace, "lib", false, session)!;
        host.Equal(utilitiesPath, string.Join("|", host.Get<List<string>>(multiPlan, "Items")),
            "an unknown overwrite section cannot hide a documented namespace later in the same file");

        var emptyWorkspace = ScopeTarget.Workspace(host, root, [], []);
        var emptySample = host.New("SampleFence", page, 1, 1, "public class Sample {}");
        var emptyPlan = host.InvokeStatic(Target(host), "ResolveSampleReferenceSet", emptySample, emptyWorkspace,
            "lib", false, session)!;
        var noReferences = (string)host.InvokeStatic(Target(host), "GenerateSampleProject", emptyPlan, "net10.0", false)!;
        host.False(noReferences.Contains("<ItemGroup>", StringComparison.Ordinal),
            "a self-contained sample does not generate an empty reference group");
    }
}
