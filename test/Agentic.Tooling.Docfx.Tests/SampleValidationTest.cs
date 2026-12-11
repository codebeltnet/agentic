using Codebelt.Extensions.Xunit;
using Xunit;
using static DocfxSampleValidation;

namespace Agentic.Tooling.Docfx.Tests;

/// <summary>Sample validation without compiling: contexts, page selection, allowlists, skip-marker history, reference plans and diagnostics.</summary>
public sealed class SampleValidationTest(ITestOutputHelper output) : Test(output)
{
    private readonly TempDirectory _temp = new();

    protected override void OnDisposeManagedResources() => _temp.Dispose();

    private string Root => _temp.Path;

    internal static Options Parse(params string[] args)
    {
        Assert.True(DocfxCliOptions.TryParse(args, out var options, out var error, out _), error);
        return options!;
    }

    [Theory]
    [InlineData(false)] // a changed-only run whose changes miss the page
    [InlineData(true)] // a UID scope that selects another UID
    public void ValidateSamples_ShouldNotCompileOrValidateAnUnselectedFence(bool uidScoped)
    {
        var page = _temp.Write("Selection.md", "---\nuid: Demo.Widget\n---\n\n```csharp\nConsole.WriteLine(1);\n```\n");
        var scope = new ScopePlan { ScopeRestricted = uidScoped, HasUidScope = uidScoped };
        scope.SelectedUids.Add("Demo.Other");
        var report = new Report();

        ValidateSamples(DocfxModels.Workspace(Root, [], [page]), uidScoped ? Parse("--json") : Parse("--json", "--changed-only"),
            uidScoped ? null : [Path.Combine(Root, "Unrelated.cs")], scope, [], false, 1, null!, null!, report);

        Assert.Empty(report.Errors); // the fence's invalid standalone structure is never examined
        Assert.Equal(0, report.Summary.SamplesCompiled);
    }

    private const string Binding = "// docfx-context: Demo.csproj\n// docfx-source: Demo.cs\n";

    private (string? Error, SampleContext? Context) Resolve(string code)
    {
        var error = ResolveSampleContext(new SampleFence(Path.Combine(Root, "Demo.md"), 1, 1, code), Root, out var context);
        return (error, context);
    }

    [Fact]
    public void ResolveSampleContext_ShouldBindAWholeLineExcerptOfAMaintainedSource()
    {
        var project = _temp.Write("Demo.csproj", "<Project />");
        var source = _temp.Combine("Demo.cs");
        File.WriteAllText(source, "namespace Demo;\r\npublic class Widget {}\r\n"); // the excerpt matches across newline styles

        Assert.Equal((null, null), Resolve("public class Standalone {}"));
        Assert.Equal((null, new SampleContext(project, source)), Resolve(Binding + "public class Widget {}"));
    }

    [Theory]
    [InlineData("// docfx-context: Demo.csproj", "exactly two leading lines")]
    [InlineData("namespace Demo;\n" + Binding, "exactly two leading lines")]
    [InlineData("// docfx-context: {project}\n// docfx-source: Demo.cs\npublic class Widget {}", "repository-relative .csproj")]
    [InlineData("// docfx-context: Demo.csproj\n// docfx-source: Demo.txt\npublic class Widget {}", "repository-relative .cs")]
    [InlineData("// docfx-context: Demo.csproj\n// docfx-source: ../Demo.cs\npublic class Widget {}", "must exist inside")]
    [InlineData("// docfx-context: Demo.csproj\n// docfx-source: Missing.cs\npublic class Widget {}", "must exist inside")]
    [InlineData(Binding + "class Widget", "contiguous whole-line excerpt")]
    [InlineData(Binding, "contiguous whole-line excerpt")]
    public void ResolveSampleContext_ShouldRejectAnInvalidBinding(string code, string error)
    {
        var project = _temp.Write("Demo.csproj", "<Project />");
        _temp.Write("Demo.cs", "namespace Demo;\npublic class Widget {}\n");

        Assert.Contains(error, Resolve(code.Replace("{project}", project)).Error!);
    }

    [Theory]
    [InlineData("Context.md", true)]
    [InlineData(".docfx/docfx.json", true)]
    [InlineData("Removed.csproj", true)] // a deleted project still selects its bound samples
    [InlineData("Moved.cs", true)]
    [InlineData("Unrelated.cs", false)]
    public void ShouldValidateSamplePage_ShouldSelectPagesWhoseSamplesAChangeAffects(string changed, bool expected)
    {
        var page = _temp.Write("Context.md", "# Context\n\n```csharp\n// docfx-context: Removed.csproj\n// docfx-source: Moved.cs\npublic class Widget {}\n```\n");

        Assert.Equal(expected, ShouldValidateSamplePage(DocfxModels.Workspace(Root, [], [page]), page, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { _temp.Combine(changed.Split('/')) }));
    }

    [Fact]
    public void ShouldValidateSamplePage_ShouldSurviveAnInvalidBindingPath()
    {
        var page = _temp.Write("InvalidContext.md", "```csharp\n// docfx-source: Bad\0.cs\npublic class Widget {}\n```");

        Assert.False(ShouldValidateSamplePage(DocfxModels.Workspace(Root, [], [page]), page, [_temp.Combine("Unrelated.cs")]));
    }

    [Fact]
    public void ReadSampleBuildEvidence_ShouldReportAMissingBuildLog()
    {
        Assert.Empty(ReadSampleBuildEvidence(_temp.Combine("missing.binlog"), out var error));
        Assert.Contains("Cannot read native build evidence", error);
    }

    private (List<ApprovedSkipEntry> Entries, List<Diagnostic> Errors) Load(string? contents)
    {
        if (contents is not null)
        {
            _temp.Write("skip-compile-allowlist.json", contents);
        }
        var report = new Report();
        return (LoadApprovedSkipEntries(Root, Root, report), report.Errors);
    }

    [Fact]
    public void LoadApprovedSkipEntries_ShouldTreatAMissingAllowlistAsEmpty()
    {
        Assert.Empty(Load(null).Errors);
    }

    [Theory]
    [InlineData("{")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("""{"entries": true}""")]
    public void LoadApprovedSkipEntries_ShouldReportAnInvalidAllowlist(string contents)
    {
        var (entries, errors) = Load(contents);

        Assert.Empty(entries);
        Assert.Single(errors);
    }

    [Fact]
    public void LoadApprovedSkipEntries_ShouldReportInvalidEntriesAndNormalizeLifetimes()
    {
        var (entries, errors) = Load("""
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

        Assert.Equal(4, errors.Count);
        Assert.Equal(["temporary", "permanent"], entries.Select(e => e.Lifetime));
    }

    private const string Reason = "requires an externally provisioned database schema";
    private const string Marker = "// dotnet-docfx-digest:skip-compile - " + Reason;

    [Fact]
    public void FindApprovedSkipEntry_ShouldMatchEveryCriterion()
    {
        var page = Path.Combine(Root, "Demo.md");
        var workspace = DocfxModels.Workspace(Root, [], []);
        var sample = new SampleFence(page, 2, 1, Marker);
        var skip = new SkipMarkerInfo(true, Marker, Reason, 0);
        var owner = new SampleOwnerInfo("Demo.Widget", "Widget");
        foreach (var (code, path, uid, symbol, reason) in new[]
                 {
                     ("OTHER_DIAGNOSTIC", page, "Demo.Widget", "Widget", Reason),
                     ("SAMPLE_COMPILE_FAILED", Path.Combine(Root, "Other.md"), "Demo.Widget", "Widget", Reason),
                     ("SAMPLE_COMPILE_FAILED", page, "Demo.Other", "Widget", Reason),
                     ("SAMPLE_COMPILE_FAILED", page, "Demo.Widget", "Other", Reason),
                     ("SAMPLE_COMPILE_FAILED", page, "Demo.Widget", "Widget", Reason + "."),
                 })
        {
            workspace.SkipAllowlistEntries.Add(new ApprovedSkipEntry(code, Path.GetFileName(path), path, uid, symbol, reason, "review", "temporary"));
        }

        Assert.Null(FindApprovedSkipEntry(workspace, sample, owner, skip)); // each criterion rejects its mismatch

        var matching = new ApprovedSkipEntry("sample_compile_failed", "Demo.md", page, "Demo.Widget", "Widget", "  " + Reason + "  ", "review", "temporary");
        workspace.SkipAllowlistEntries.Add(matching);

        Assert.Same(matching, FindApprovedSkipEntry(workspace, sample, owner, skip)); // the code ignores case, the reason surrounding whitespace
    }

    private static string Owned(string? uid, string code)
    {
        var fence = $"```csharp\n{code}\nConsole.WriteLine(1);\n```\n\n";
        return uid is null ? fence : $"---\nuid: {uid}\nexample: *content\n---\n\n{fence}";
    }

    public static TheoryData<string, string[], (int Index, string Text, string Reason, string? Uid)[], int[]> SkipHistory()
    {
        const string widget = "Demo.Widget";
        const string gadget = "Demo.Gadget";
        const string plain = "Console.WriteLine(0);";
        var edited = Marker + " in staging";
        var data = new TheoryData<string, string[], (int, string, string, string?)[], int[]>();
        foreach (var index in new[] { 1, 2 })
        {
            var location = index == 2 ? "at the same fence" : "after the fence moves";
            string[] Current(string? uid, string text = Marker) => index == 2 ? [Owned(uid, plain), Owned(uid, text)] : [Owned(uid, text)];
            var current = index == 2 ? 2 : 1;
            data.Add($"an unchanged waiver survives {location}", Current(widget), [(index, Marker, Reason, widget)], [current]);
            data.Add($"an edited marker is new {location}", Current(widget, Marker + "."), [(index, Marker, Reason, widget)], []);
            data.Add($"an edited reason is new {location}", Current(widget), [(index, Marker, Reason + ".", widget)], []);
            data.Add($"a different UID cannot inherit the waiver {location}", Current(widget), [(index, Marker, Reason, "Demo.Other")], []);
            data.Add($"an unowned baseline still matches {location}", Current(widget), [(index, Marker, Reason, null)], [current]);
            data.Add($"an unowned current fence still matches {location}", Current(null), [(index, Marker, Reason, widget)], [current]);
        }

        data.Add("a duplicated fence cannot reuse its original's historical marker", [Owned(widget, Marker), Owned(widget, Marker)], [(1, Marker, Reason, widget)], [1]);
        data.Add("a moved marker keeps its approval while its later duplicate is new", [Owned(widget, plain), Owned(widget, Marker), Owned(widget, Marker)], [(1, Marker, Reason, widget)], [2]);
        data.Add("an edited reason releases its historical marker to the unchanged fence", [Owned(widget, edited), Owned(widget, Marker)], [(1, Marker, Reason, widget)], [2]);
        data.Add("an edited reason does not give two unchanged fences one historical marker", [Owned(widget, edited), Owned(widget, Marker), Owned(widget, Marker)], [(1, Marker, Reason, widget)], [2]);
        data.Add("each legitimate historical marker approves exactly one fence", [Owned(widget, Marker), Owned(widget, Marker), Owned(widget, Marker)],
            [(1, Marker, Reason, widget), (2, Marker, Reason, widget)], [1, 2]);
        data.Add("multiple historical markers survive a shared move", [Owned(widget, plain), Owned(widget, Marker), Owned(widget, Marker)],
            [(1, Marker, Reason, widget), (2, Marker, Reason, widget)], [2, 3]);
        data.Add("a duplicated UID cannot inherit an unselected sibling's historical marker", [Owned(widget, Marker), Owned(widget, Marker), Owned(gadget, Marker)],
            [(1, Marker, Reason, widget), (2, Marker, Reason, gadget)], [1, 3]);
        data.Add("an owned historical marker is reserved before an unowned one is shared", [Owned(gadget, Marker), Owned(widget, Marker)],
            [(1, Marker, Reason, widget), (2, Marker, Reason, null)], [1, 2]);
        data.Add("an unowned historical marker is reassigned so both owners survive", [Owned(widget, Marker), Owned(gadget, Marker)],
            [(1, Marker, Reason, null), (2, Marker, Reason, widget)], [1, 2]);
        data.Add("a moved owner ranks its own historical marker before an unowned one", [Owned(widget, plain), Owned(widget, Marker), Owned(gadget, Marker)],
            [(1, Marker, Reason, null), (3, Marker, Reason, widget)], [2, 3]);
        data.Add("a newly introduced earlier fence cannot take an unchanged later fence's historical marker", [Owned(widget, Marker), Owned(widget, Marker)],
            [(2, Marker, Reason, widget)], [2]);
        return data;
    }

    // Every current marker is evaluated repository-wide, in reverse traversal and selected alone, each in a fresh workspace,
    // so the reconciliation cannot depend on scope or visiting order.
    [Theory]
    [MemberData(nameof(SkipHistory))]
    public void SkipMarkerExistedBeforeRun_ShouldApproveEachHistoricalMarkerOnce(string scenario, string[] sections, (int Index, string Text, string Reason, string? Uid)[] baseline, int[] expected)
    {
        TestOutput.WriteLine(scenario);
        var page = _temp.Write("History.md", string.Concat(sections));
        var markers = DocfxMarkdownParser.ExtractFences(page).Where(f => f.Code.Contains("skip-compile", StringComparison.Ordinal)).ToList();

        HashSet<int> Approved(IEnumerable<SampleFence> selected)
        {
            var workspace = DocfxModels.Workspace(Root, [], [page]);
            workspace.BaselineSkipMarkersByFile[Path.GetFullPath(page)] = [.. baseline.Select(m => new BaselineSkipMarker(m.Index, m.Text, m.Reason, m.Uid, m.Uid ?? "History"))];
            return selected.Where(f => SkipMarkerExistedBeforeRun(workspace, f, null!)).Select(f => f.FenceIndex).ToHashSet();
        }

        Assert.Equal(expected.Order(), Approved(markers).Order());
        Assert.Equal(expected.Order(), Approved(Enumerable.Reverse(markers)).Order());
        foreach (var fence in markers)
        {
            Assert.Equal(expected.Contains(fence.FenceIndex), Approved([fence]).Contains(fence.FenceIndex));
        }
    }

    private const string Helper = "CS1061: 'Widget' does not contain a definition for 'Tune' and no accessible extension method";
    private const string Linq = "CS1061: 'Widget' does not contain a definition for 'Select' and no accessible extension method";
    private const string Benchmark = "CS1061: 'Widget' does not contain a definition for 'AddJob' and no accessible extension method";

    [Fact]
    public void AddSampleCompileHints_ShouldAddOneHintPerMissingExtensionKind()
    {
        var hints = AddSampleCompileHints(string.Join("\n", Helper, Linq, Benchmark, Helper));

        Assert.Equal("CS0029: bad assignment", AddSampleCompileHints("CS0029: bad assignment"));
        Assert.Contains("namespace that defines extension method `Tune`", hints);
        Assert.Contains("using System.Linq;", hints);
        Assert.Contains("using BenchmarkDotNet.Configs;", hints);
        Assert.Equal(3, hints.Split("Hint:").Length - 1); // duplicates are suppressed
    }

    [Theory]
    [InlineData("Aggregate All Any Append Average Cast Concat Contains Count DefaultIfEmpty Distinct ElementAt Except First FirstOrDefault GroupBy GroupJoin Intersect")]
    [InlineData("Join Last LastOrDefault LongCount Max Min OfType OrderBy OrderByDescending Prepend Reverse Select SelectMany SequenceEqual Single SingleOrDefault")]
    [InlineData("Skip SkipLast SkipWhile Sum Take TakeLast TakeWhile ThenBy ThenByDescending ToArray ToDictionary ToHashSet ToList ToLookup Union Where Zip")]
    public void AddSampleCompileHints_ShouldRecognizeEveryLinqOperator(string methods)
    {
        Assert.All(methods.Split(' '), method => Assert.Contains("using System.Linq;", AddSampleCompileHints(Linq.Replace("'Select'", $"'{method}'"))));
    }

    [Fact]
    public void ExtractSampleDiagnostics_ShouldKeepOnlyTheWorkersCompilerErrors()
    {
        var project = Path.Combine(Root, "Demo.csproj");
        var source = Path.Combine(Root, "Demo.cs");
        var worker = new SampleWorker(0, Root, project, source, "Demo", false);
        var compilerError = $"{source}(1,1): error CS0029 [{project}]";

        Assert.Equal(compilerError, ExtractSampleDiagnostics(new ProcessResult(1, $"Unrelated build output\r\n{compilerError}\r\n", compilerError), worker)); // no repeats
        Assert.Equal(AddSampleCompileHints("Build failed.\n" + Linq), ExtractSampleDiagnostics(new ProcessResult(1, "Build failed.\n", Linq), worker)); // a batch-only error keeps both streams
    }

    [Fact]
    public void ResolveSampleReferenceSet_ShouldScopeReferencesToTheOwnersAndImports()
    {
        var corePath = Path.Combine(Root, "Core", "Core.csproj");
        var utilitiesPath = Path.Combine(Root, "Utility", "Utility.csproj");
        var unrelatedPath = Path.Combine(Root, "Other", "Other.csproj");
        var core = DocfxModels.Project(corePath, "Demo.Core", packageId: "Demo.Core");
        var utilities = DocfxModels.Project(utilitiesPath, "Demo.Utility");
        var unrelated = DocfxModels.Project(unrelatedPath, "Demo.Other");
        ProjectInfo[] projects = [core, utilities, unrelated];
        var page = _temp.Write("Widget.md", "---\nuid: Demo.Core.Widget\nexample: *content\n---\n");
        var workspace = DocfxModels.Workspace(Root, projects, [page], new Dictionary<string, ProjectInfo[]> { ["Demo.Core"] = [core], ["Demo.Utility"] = [utilities] });
        var session = new ConsumerApiDiscoverySession(Root, workspace.LibraryProjects, workspace.NamespaceProjects, null);
        SampleReferenceSet Plan(ValidationWorkspace ws, string path, string code, string kind = "lib", bool packages = false) =>
            ResolveSampleReferenceSet(new SampleFence(path, 1, 1, code), ws, kind, packages, session);

        Assert.Equal([corePath, utilitiesPath], Plan(workspace, page, "using Demo.Core;\nusing Demo.Utility;\nnamespace Examples; class Sample {}").Items); // deduplicated

        var packagePlan = Plan(workspace, Path.Combine(Root, "Demo.Core.md"), "using Demo.Utility;\n// Program.cs", "app", true);
        Assert.Equal(["pkg:Demo.Core@*", $"proj:{utilitiesPath}"], packagePlan.Items); // a project without a package id stays a project
        var app = GenerateSampleProject(packagePlan, "net10.0", true);
        Assert.Contains("<OutputType>Exe</OutputType>", app);
        Assert.Contains("""<PackageReference Include="Demo.Core" Version="*" />""", app);
        Assert.Contains($"""<ProjectReference Include="{utilitiesPath}" />""", app);

        Assert.Contains(unrelatedPath, Plan(workspace, Path.Combine(Root, "Unowned.md"), "").Items); // unowned samples use the documented projects

        var overview = _temp.Write("Overview.md", "---\nuid: Demo.Utility\nexample: *content\n---\n");
        var namespacePlan = Plan(DocfxModels.Workspace(Root, projects, [overview], new Dictionary<string, ProjectInfo[]> { ["Demo.Utility"] = [utilities] }), overview, "public class Sample {}");
        Assert.Equal([utilitiesPath], namespacePlan.Items); // an exact namespace UID, though the file stem differs
        Assert.Contains("<ImplicitUsings>disable</ImplicitUsings>", GenerateSampleProject(namespacePlan, "net10.0", false));

        var sections = _temp.Write("MultipleSections.md", "---\nuid: Other.Unknown\n---\n\n---\nuid: Demo.Utility\n---\n");
        Assert.Equal([utilitiesPath], Plan(DocfxModels.Workspace(Root, projects, [sections], new Dictionary<string, ProjectInfo[]> { ["Demo.Utility"] = [utilities] }), sections, "public class Sample {}").Items);

        var selfContained = Plan(DocfxModels.Workspace(Root, [], []), page, "public class Sample {}");
        Assert.DoesNotContain("<ItemGroup>", GenerateSampleProject(selfContained, "net10.0", false), StringComparison.Ordinal);
    }
}

/// <summary>Sample parallelism, which reads the process-wide DOCFX_DIGEST_SAMPLE_PARALLELISM variable.</summary>
[Collection(ConsoleCollection.Name)]
public sealed class SampleParallelismTest(ITestOutputHelper output) : Test(output)
{
    private const string Variable = "DOCFX_DIGEST_SAMPLE_PARALLELISM";
    private readonly string? _original = Environment.GetEnvironmentVariable(Variable);

    protected override void OnDisposeManagedResources() => Environment.SetEnvironmentVariable(Variable, _original);

    [Theory]
    [InlineData("999", new string[0], -1)] // capped by the host and the supported limit
    [InlineData("999", new[] { "--sample-parallelism", "1" }, 1)] // the CLI wins
    [InlineData("0", new string[0], 2)] // a nonpositive override falls back to the default
    public void GetSampleValidationParallelism_ShouldPreferTheCliThenABoundedEnvironmentOverride(string environment, string[] args, int expected)
    {
        Environment.SetEnvironmentVariable(Variable, environment);

        Assert.Equal(expected < 0 ? Math.Clamp(Environment.ProcessorCount, 1, 16) : expected, DocfxSampleValidation.GetSampleValidationParallelism(SampleValidationTest.Parse(args), 2));
    }
}
