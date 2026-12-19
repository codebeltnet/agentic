using System.Text.Json;
using System.Text.Json.Serialization;
using Codebelt.Extensions.Xunit;
using Xunit;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxBehavioralLedger;

namespace Agentic.Tooling.Docfx.Tests;

/// <summary>A repository with a docfx.json and a directory outside it, for ledgers and evidence on either side.</summary>
public abstract class BehavioralLedgerTestBase(ITestOutputHelper output) : Test(output)
{
    private readonly TempDirectory _repo = new();
    private readonly TempDirectory _outside = new();

    protected static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    protected string Root => _repo.Path;

    protected string Outside => _outside.Path;

    protected string DocfxPath => Path.Combine(Root, ".docfx", "docfx.json");

    protected override void OnDisposeManagedResources()
    {
        _repo.Dispose();
        _outside.Dispose();
    }

    protected string WriteInRepo(string relativePath, string content) => _repo.Write(relativePath, content);

    protected string WriteOutside(string relativePath, string content) => _outside.Write(relativePath, content);

    internal static Options Options(string operation = "repair", bool changedOnly = false) => new() { Operation = operation, ChangedOnly = changedOnly };

    internal static ScopePlan FullScope() => new();

    internal ScopePlan UidScope()
    {
        var scope = new ScopePlan { Mode = "scoped", ScopeKind = "uid", ScopeRestricted = true, HasUidScope = true };
        scope.CanonicalSelectors.AddRange(["Demo.Widget#1", "Demo.Alpha#1"]);
        scope.SelectedProjectPaths.Add(Path.Combine(Root, "src", "B.csproj"));
        scope.SelectedProjectPaths.Add(Path.Combine(Root, "src", "A.csproj"));
        return scope;
    }

    internal ScopePlan ProjectScope()
    {
        var scope = new ScopePlan { Mode = "scoped", ScopeRestricted = true };
        scope.SelectedProjectPaths.Add(Path.Combine(Root, "src", "B.csproj"));
        scope.SelectedProjectPaths.Add(Path.Combine(Root, "src", "A.csproj"));
        return scope;
    }

    internal static ConsumerApiCandidateReport Candidate(string identity, string scope, string methodName, string declaringType, string sourceLocation = "src/Demo/Factory.cs:10") => new()
    {
        MethodIdentity = identity,
        DeclaringType = declaringType,
        Namespace = "Demo",
        MethodName = methodName,
        IsExtensionMethod = true,
        ExtendedType = "System.String",
        OwningPackage = "Demo.Core",
        OwningProject = "src/Demo/Demo.csproj",
        SourceLocation = sourceLocation,
        RelationshipScope = scope,
        RelationshipKind = "factory",
        IndirectUsageEligible = scope == "direct",
        Evidence = "composes target",
    };

    internal static readonly ConsumerApiCandidateReport Direct = Candidate("Demo.Factory.Create(System.String)", "direct", "Create", "Demo.Factory");

    internal static readonly ConsumerApiCandidateReport Related = Candidate("Demo.Companion.Inspect(Demo.Widget)", "related", "Inspect", "Demo.Companion", "src/Demo/Companion.cs:20");

    internal static BehavioralInventoryItem Item(string exampleId = "Demo.Widget#1", string uid = "Demo.Widget", string file = ".docfx/api/types/Demo.Widget.md",
        int startLine = 10, bool changedPriority = false, string sourceSha = "SRC1", string claimSha = "CLM1", string depSha = "DEP1", string recipeSha = "RCP1",
        string topology = "standalone-console", bool executable = true, List<string>? transports = null, ConsumerApiCandidateReport[]? candidates = null,
        string? candidatesSha = null, HashSet<string>? invoked = null) =>
        new(exampleId, uid, file, 1, startLine, changedPriority, sourceSha, claimSha, depSha, recipeSha, topology, executable,
            transports ?? ["native", "docker"], [.. candidates ?? []], candidatesSha, invoked ?? new HashSet<string>(StringComparer.Ordinal));

    internal void Init(string path, ScopePlan scope, List<BehavioralInventoryItem> inventory, Report? report = null) =>
        Initialize(path, Options(), Root, DocfxPath, DocfxScopeResolver.ToBehavioralLedgerScope(scope), inventory, report ?? new Report(), JsonOptions);

    internal Report Check(string? path, ScopePlan scope, List<BehavioralInventoryItem> inventory, Options? options = null)
    {
        var report = new Report();
        Reconcile(path, options ?? Options(), Root, DocfxPath, DocfxScopeResolver.ToBehavioralLedgerScope(scope), inventory, report);
        return report;
    }

    internal static List<string> Codes(Report report) => report.Errors.Select(d => d.Code).ToList();
}

/// <summary>Initializing the ledger: where it is written, which reviews survive, and when stale evidence is reset.</summary>
public sealed class BehavioralLedgerInitializeTest(ITestOutputHelper output) : BehavioralLedgerTestBase(output)
{
    [Fact]
    public void Initialize_ShouldCreateTheLedgerAndReportAFullPathOutsideTheRepository()
    {
        var path = Path.Combine(Outside, "nested", "ledger.json");
        var report = new Report();

        Init(path, FullScope(), [Item(candidates: [Direct], candidatesSha: "CAND1"), Item("Demo.Other#1", "Demo.Other", ".docfx/api/types/Demo.Other.md")], report);

        Assert.True(File.Exists(path));
        Assert.Equal(Path.GetFullPath(path), report.BehavioralLedgerPath);
    }

    [Fact]
    public void Initialize_ShouldKeepAMatchingReviewAndResetAStaleOneWithItsFindings()
    {
        var path = WriteOutside("ledger.json", """
            {
              "schemaVersion": 1,
              "examples": [
                { "exampleId": "Demo.Widget#1", "uid": "Demo.Widget", "file": ".docfx/api/types/Demo.Widget.md", "sourceSha256": "SRC1", "claimSha256": "CLM1", "dependencySha256": "DEP1",
                  "recipeSha256": "RCP1", "executionTopology": "standalone-console", "consumerApiCandidatesSha256": "CAND1", "disposition": "verified-behavior", "actualObservation": "Printed Widget=42 cleanly." },
                { "exampleId": "Demo.Widget#1", "uid": "Demo.Widget" },
                { "exampleId": "   " },
                { "exampleId": "Demo.Other#1", "uid": "Demo.Other", "file": ".docfx/api/types/Demo.Other.md", "sourceSha256": "OLD_SRC", "claimSha256": "CLM1", "dependencySha256": "DEP1",
                  "recipeSha256": "RCP1", "executionTopology": "standalone-console", "disposition": "verified-behavior", "actualObservation": "Old stale observation.",
                  "findings": [{"id":"F-OPEN","status":"open","summary":"Keep me across re-init"}] }
              ]
            }
            """);

        Init(path, FullScope(), [Item(startLine: 25, changedPriority: true, candidates: [Direct], candidatesSha: "CAND1"), Item("Demo.Other#1", "Demo.Other", ".docfx/api/types/Demo.Other.md")]);

        using var ledger = JsonDocument.Parse(File.ReadAllText(path));
        var examples = ledger.RootElement.GetProperty("examples");
        Assert.Equal("verified-behavior", examples[0].GetProperty("disposition").GetString());
        Assert.Equal(25, examples[0].GetProperty("startLine").GetInt32()); // location refreshed
        Assert.True(examples[0].GetProperty("changedPriority").GetBoolean());
        Assert.Equal("unreviewed", examples[1].GetProperty("disposition").GetString());
        Assert.Equal(1, examples[1].GetProperty("findings").GetArrayLength());
        Assert.Equal("Unverified", examples[1].GetProperty("transportStatus").GetProperty("native").GetString());
    }

    [Fact]
    public void Initialize_ShouldResetEveryKindOfStaleEntryAndRecordAUidScope()
    {
        var path = WriteInRepo(".tmp-ledger.json", """
            {
              "schemaVersion": 1,
              "examples": [
                {"exampleId":"A#1","file":"a.md","sourceSha256":"S","claimSha256":"C","dependencySha256":"D","recipeSha256":"R","executionTopology":"standalone-console","disposition":"verified-behavior"},
                {"exampleId":"B#1","file":"b.md","sourceSha256":"S","claimSha256":"DIFF","dependencySha256":"D","recipeSha256":"R","executionTopology":"standalone-console","findings":"not-array"},
                {"exampleId":"C#1","file":"c.md","sourceSha256":"S","claimSha256":"C","dependencySha256":"DIFF","recipeSha256":"R","executionTopology":"standalone-console"},
                {"exampleId":"D#1","file":"d.md","sourceSha256":"S","claimSha256":"C","dependencySha256":"D","recipeSha256":"DIFF","executionTopology":"standalone-console"},
                {"exampleId":"E#1","file":"e.md","sourceSha256":"S","claimSha256":"C","dependencySha256":"D","recipeSha256":"R","executionTopology":"host"},
                {"exampleId":"F#1","sourceSha256":"S","claimSha256":"C","dependencySha256":"D","recipeSha256":"R","executionTopology":"standalone-console"},
                {"exampleId":"G#1","file":"g.md","sourceSha256":"S","claimSha256":"C","dependencySha256":"D","recipeSha256":"R","executionTopology":"standalone-console","consumerApiCandidatesSha256":"OLD"}
              ]
            }
            """);
        var report = new Report();

        Init(path, UidScope(), [.. "ABCDEFG".Select(c => Item($"{c}#1", c.ToString(), $"{char.ToLowerInvariant(c)}.md", sourceSha: "S", claimSha: "C", depSha: "D", recipeSha: "R"))], report);

        Assert.Equal(".tmp-ledger.json", report.BehavioralLedgerPath); // relative inside the repository
        using var ledger = JsonDocument.Parse(File.ReadAllText(path));
        var examples = ledger.RootElement.GetProperty("examples");
        Assert.Equal("verified-behavior", examples[0].GetProperty("disposition").GetString());
        for (var i = 1; i < 7; i++)
        {
            Assert.Equal("unreviewed", examples[i].GetProperty("disposition").GetString()); // claim, dependency, recipe, topology, file, candidates
        }
        Assert.Equal(2, ledger.RootElement.GetProperty("selectedUids").GetArrayLength());
    }

    [Theory]
    [InlineData("{ broken")]
    [InlineData("""{"schemaVersion":2,"examples":[]}""")]
    [InlineData("""{"schemaVersion":1,"examples":"not-array"}""")]
    public void Initialize_ShouldRegenerateAnUnusableLedger(string existing)
    {
        var path = WriteInRepo(".tmp-ledger.json", existing);

        Init(path, FullScope(), [Item("Demo.Other#1", "Demo.Other", ".docfx/api/types/Demo.Other.md")]);

        using var ledger = JsonDocument.Parse(File.ReadAllText(path));
        Assert.Equal(1, ledger.RootElement.GetProperty("schemaVersion").GetInt32());
        Assert.Equal("unreviewed", Assert.Single(ledger.RootElement.GetProperty("examples").EnumerateArray()).GetProperty("disposition").GetString());
    }
}

/// <summary>Reconciling the ledger with the inventory: its presence, its shape, its scope, and every entry's review and evidence.</summary>
public sealed class BehavioralLedgerReconcileTest(ITestOutputHelper output) : BehavioralLedgerTestBase(output)
{
    private static readonly BehavioralInventoryItem Other = Item("Demo.Other#1", "Demo.Other", ".docfx/api/types/Demo.Other.md");

    [Fact]
    public void Reconcile_ShouldRequireALedgerOnlyWhenThereAreExamples()
    {
        Assert.Empty(Codes(Check(null, FullScope(), [])));
        Assert.Equal("BEHAVIORAL_LEDGER_MISSING", Assert.Single(Codes(Check(null, FullScope(), [Other]))));
        Assert.Equal("BEHAVIORAL_LEDGER_MISSING", Assert.Single(Codes(Check(Path.Combine(Outside, "no-such.json"), FullScope(), [Other]))));
    }

    [Theory]
    [InlineData("{ invalid")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("""{"schemaVersion":"1","examples":[]}""")]
    [InlineData("""{"schemaVersion":2,"examples":[]}""")]
    [InlineData("""{"schemaVersion":1}""")]
    [InlineData("""{"schemaVersion":1,"examples":{}}""")]
    public void Reconcile_ShouldRejectAnInvalidLedger(string content)
    {
        Assert.Equal("BEHAVIORAL_LEDGER_INVALID", Assert.Single(Codes(Check(WriteInRepo("bad-ledger.json", content), FullScope(), [Other]))));
    }

    public static TheoryData<string, string, bool, int, string?> ScopeCases => new()
    {
        // ledger, scope, changedOnly, expected mismatches, expected message fragment
        { """{"schemaVersion":1,"docfxPath":".docfx/other.json","scopeMode":"scoped","changedOnly":true,"selectedUids":["X"],"examples":[]}""", "full", false, 2, null }, // config and scope
        { """{"schemaVersion":1,"changedOnly":true,"examples":[]}""", "full", false, 1, "scopeMode='unknown'" },
        { """{"schemaVersion":1,"scopeMode":"full","selectedUids":["Demo.X"],"examples":[]}""", "full", false, 1, null },
        { """{"schemaVersion":1,"scopeMode":"full","selectedUids":["Demo.X"],"examples":[]}""", "full", true, 0, null }, // a changed-only run skips the full-scope check
        { """{"schemaVersion":1,"scopeMode":"full","scopeKind":"uid","selectedUids":["Demo.Widget#1"],"examples":[]}""", "uid", false, 1, null },
        { """{"schemaVersion":1,"scopeMode":"scoped","scopeKind":"project","selectedUids":["Demo.Widget#1"],"examples":[]}""", "uid", false, 1, null },
        { """{"schemaVersion":1,"selectedUids":["Demo.Other#1"],"examples":[]}""", "uid", false, 1, "scopeMode='unknown'" },
        { """{"schemaVersion":1,"docfxPath":".docfx/docfx.json","scopeMode":"scoped","scopeKind":"uid","selectedUids":["Demo.Widget#1","Demo.Alpha#1"],"examples":[]}""", "uid", false, 0, null },
        { """{"schemaVersion":1,"scopeMode":"full","selectedProjects":["src/B.csproj","src/A.csproj"],"examples":[]}""", "project", false, 1, null },
        { """{"schemaVersion":1,"selectedUids":["Demo.B","Demo.A"],"examples":[]}""", "project", false, 1, "scopeMode='unknown'" },
        { """{"schemaVersion":1,"scopeMode":"scoped","selectedProjects":["src/C.csproj","src/A.csproj"],"examples":[]}""", "project", false, 1, null },
        { """{"schemaVersion":1,"scopeMode":"scoped","selectedProjects":["src/B.csproj","src/A.csproj"],"examples":[]}""", "project", false, 0, null },
        { """{"schemaVersion":1,"scopeMode":"scoped","examples":[]}""", "project", false, 0, null }, // selectedProjects may be omitted
    };

    [Theory]
    [MemberData(nameof(ScopeCases))]
    public void Reconcile_ShouldRejectALedgerRecordedForAnotherScope(string ledger, string scope, bool changedOnly, int mismatches, string? message)
    {
        var plan = scope switch { "uid" => UidScope(), "project" => ProjectScope(), _ => FullScope() };

        var report = Check(WriteInRepo("scope-ledger.json", ledger), plan, [], Options(changedOnly: changedOnly));

        Assert.Equal(mismatches, report.Errors.Count);
        Assert.All(report.Errors, d => Assert.Equal("BEHAVIORAL_LEDGER_SCOPE_MISMATCH", d.Code));
        if (message is not null)
        {
            Assert.Contains(message, Assert.Single(report.Errors).Message);
        }
    }

    private static string Good(string extra = "") =>
        "\"sourceSha256\":\"SRC1\",\"claimSha256\":\"CLM1\",\"dependencySha256\":\"DEP1\",\"recipeSha256\":\"RCP1\",\"executionTopology\":\"standalone-console\","
        + "\"documentedOperation\":\"Formats widget records\",\"consumerScenario\":\"Caller formats a widget for console display\","
        + "\"authoritativeEvidence\":\"Reviewed Widget.cs implementation directly\",\"expectedObservation\":\"Prints formatted widget output\""
        + (extra.Length == 0 ? "" : "," + extra);

    private const string Verified = "\"transportStatus\":{\"native\":\"Verified\",\"docker\":\"Verified\"}";

    private (string Ledger, List<BehavioralInventoryItem> Inventory) EveryEntryKind()
    {
        var rooted = WriteOutside("evidence/rooted.txt", "Output: 42");
        WriteOutside("ledger-rel.txt", "Output: ok");
        WriteInRepo("repo-rel.txt", "Output: repo");
        WriteOutside("empty.txt", "");
        List<BehavioralInventoryItem> inventory =
        [
            Item("Dup#1", "Demo.Dup", "dup.md"),
            Item("Missing#1", "Demo.Missing", "missing.md"),
            Item("NoDisp#1", "Demo.NoDisp", "nodisp.md"),
            Item("Unrev#1", "Demo.Unrev", "unrev.md"),
            Item("UnresNoOpen#1", "Demo.UnresNoOpen", "unres1.md"),
            Item("UnresWithOpen#1", "Demo.UnresWithOpen", "unres2.md"),
            Item("UnavailReason#1", "Demo.Unavail1", "u1.md"),
            Item("UnavailObs#1", "Demo.Unavail2", "u2.md"),
            Item("UnavailNone#1", "Demo.Unavail3", "u3.md"),
            Item("BadDisp#1", "Demo.BadDisp", "bad.md"),
            Item("StaleAll#1", "Demo.StaleAll", "stale1.md", sourceSha: "S1", claimSha: "C1", depSha: "D1", recipeSha: "R1", candidatesSha: "CS1"),
            Item("StaleNullCand#1", "Demo.StaleNullCand", "stale2.md"),
            Item("MissFields#1", "Demo.MissFields", "mf.md"),
            Item("UnassessedCands#1", "Demo.Unassessed", "uc.md", candidates: [Direct, Related], candidatesSha: "C2"),
            Item("AssessedInvoked#1", "Demo.AssessedInvoked", "ai.md", candidates: [Direct, Related], candidatesSha: "C2",
                invoked: new HashSet<string>(StringComparer.Ordinal) { Direct.MethodIdentity, Related.MethodIdentity }),
            Item("SrcRevNonExec#1", "Demo.SrcRev1", "sr1.md", executable: false, topology: "library-snippet", transports: []),
            Item("SrcRevExec#1", "Demo.SrcRev2", "sr2.md"),
            Item("NoActual#1", "Demo.NoActual", "na.md"),
            Item("TransportOnly#1", "Demo.TransportOnly", "to.md"),
            Item("MissEvidenceFile#1", "Demo.MissEv", "me.md"),
            Item("EmptyEvidenceFile#1", "Demo.EmptyEv", "ee.md"),
            Item("NoEvOrCmd#1", "Demo.NoEvCmd", "nec.md"),
            Item("GoodRooted#1", "Demo.GoodRooted", "gr.md"),
            Item("GoodLedgerRel#1", "Demo.GoodLedgerRel", "glr.md"),
            Item("GoodRepoRel#1", "Demo.GoodRepoRel", "grr.md"),
            Item("GoodCmdWithOpen#1", "Demo.GoodCmdOpen", "gco.md", transports: []),
            Item("UnverifiedTransports#1", "Demo.UnvTr", "ut.md"),
            Item("MissingTransportMap#1", "Demo.MissTr", "mt.md"),
        ];
        var ledger = WriteOutside("master-ledger.json", $$"""
            {
              "schemaVersion": 1,
              "docfxPath": ".docfx/docfx.json",
              "scopeMode": "full",
              "changedOnly": false,
              "examples": [
                "not-an-object",
                {"uid":"Demo.NoId"},
                {"exampleId":"Dup#1","uid":"Demo.Dup"},
                {"exampleId":"Dup#1","uid":"Demo.Dup"},
                {"exampleId":"Dup#1","uid":"Demo.Dup"},
                {"exampleId":"Orphan#1","uid":"Demo.Orphan"},
                {"exampleId":"NoDisp#1"},
                {"exampleId":"Unrev#1","disposition":"unreviewed"},
                {"exampleId":"UnresNoOpen#1","disposition":"unresolved-finding"},
                {"exampleId":"UnresWithOpen#1","disposition":"unresolved-finding","findings":["Broken output"]},
                {"exampleId":"UnavailReason#1","disposition":"unavailable-execution",{{Good("\"unavailabilityReason\":\"Docker daemon unavailable\"")}}},
                {"exampleId":"UnavailObs#1","disposition":"unavailable-execution",{{Good("\"actualObservation\":\"No Windows net48 runtime\"")}}},
                {"exampleId":"UnavailNone#1","disposition":"unavailable-execution",{{Good()}}},
                {"exampleId":"BadDisp#1","disposition":"skipped"},
                {"exampleId":"StaleAll#1","disposition":"verified-behavior","file":"other.md","sourceSha256":"X","claimSha256":"X","dependencySha256":"X","recipeSha256":"X","executionTopology":"host","consumerApiCandidatesSha256":"X"},
                {"exampleId":"StaleNullCand#1","disposition":"verified-behavior","sourceSha256":"SRC1","claimSha256":"CLM1","dependencySha256":"DEP1","recipeSha256":"RCP1","executionTopology":"standalone-console","consumerApiCandidatesSha256":"OLD"},
                {"exampleId":"MissFields#1","disposition":"verified-behavior","sourceSha256":"SRC1","claimSha256":"CLM1","dependencySha256":"DEP1","recipeSha256":"RCP1","executionTopology":"standalone-console","documentedOperation":"ok","consumerScenario":"short","authoritativeEvidence":"tbd","expectedObservation":"n/a"},
                {"exampleId":"UnassessedCands#1","disposition":"verified-behavior",{{Good("\"consumerApiCandidatesSha256\":\"C2\"")}}},
                {"exampleId":"AssessedInvoked#1","disposition":"verified-behavior",{{Good("\"consumerApiCandidatesSha256\":\"C2\",\"actualObservation\":\"Observed formatted output matching expectation.\",\"executionCommand\":\"dotnet run\"," + Verified)}}},
                {"exampleId":"SrcRevNonExec#1","disposition":"source-reviewed-only","sourceSha256":"SRC1","claimSha256":"CLM1","dependencySha256":"DEP1","recipeSha256":"RCP1","executionTopology":"library-snippet","documentedOperation":"Documents snippet","consumerScenario":"Caller configures library options","authoritativeEvidence":"Verified against source file","expectedObservation":"Configures options cleanly"},
                {"exampleId":"SrcRevExec#1","disposition":"source-reviewed-only",{{Good()}}},
                {"exampleId":"NoActual#1","disposition":"verified-behavior",{{Good("\"actualObservation\":\"ok\"")}}},
                {"exampleId":"TransportOnly#1","disposition":"verified-behavior",{{Good("\"actualObservation\":\"Process exited with exit code 0.\"")}}},
                {"exampleId":"MissEvidenceFile#1","disposition":"verified-behavior",{{Good("\"actualObservation\":\"Printed expected formatted widget output.\",\"observationEvidencePath\":\"missing-ev.txt\"")}}},
                {"exampleId":"EmptyEvidenceFile#1","disposition":"verified-behavior",{{Good("\"actualObservation\":\"Printed expected formatted widget output.\",\"observationEvidencePath\":\"empty.txt\"")}}},
                {"exampleId":"NoEvOrCmd#1","disposition":"verified-behavior",{{Good("\"actualObservation\":\"Printed expected formatted widget output.\"")}}},
                {"exampleId":"GoodRooted#1","disposition":"verified-behavior",{{Good("\"actualObservation\":\"Printed rooted formatted widget output.\",\"observationEvidencePath\":" + JsonSerializer.Serialize(rooted) + "," + Verified)}}},
                {"exampleId":"GoodLedgerRel#1","disposition":"verified-behavior",{{Good("\"actualObservation\":\"Printed ledger-rel formatted widget output.\",\"observationEvidencePath\":\"ledger-rel.txt\"," + Verified)}}},
                {"exampleId":"GoodRepoRel#1","disposition":"verified-behavior",{{Good("\"actualObservation\":\"Printed repo-rel formatted widget output.\",\"observationEvidencePath\":\"repo-rel.txt\"," + Verified)}}},
                {"exampleId":"GoodCmdWithOpen#1","disposition":"verified-behavior",{{Good("\"actualObservation\":\"Printed command output with open finding.\",\"executionCommand\":\"dotnet run\",\"findings\":[\"Still open note\"]")}}},
                {"exampleId":"UnverifiedTransports#1","disposition":"verified-behavior",{{Good("\"actualObservation\":\"Printed native output only.\",\"executionCommand\":\"dotnet run\",\"transportStatus\":{\"native\":\"Verified\",\"docker\":\"Unverified\"}")}}},
                {"exampleId":"MissingTransportMap#1","disposition":"verified-behavior",{{Good("\"actualObservation\":\"Printed output without transport map.\",\"executionCommand\":\"dotnet run\"")}}}
              ]
            }
            """);
        return (ledger, inventory);
    }

    [Fact]
    public void Reconcile_ShouldReportEveryReviewAndEvidenceProblemAndRequireVerifiedTransportsForCsrun()
    {
        var (ledger, inventory) = EveryEntryKind();

        var report = Check(ledger, FullScope(), inventory, Options("repair-csrun"));
        var codes = Codes(report);

        Assert.Contains("BEHAVIORAL_LEDGER_INVALID", codes); // a non-object, a missing id, an unknown disposition
        Assert.Single(codes, c => c == "BEHAVIORAL_LEDGER_DUPLICATE"); // once, though there are three copies
        Assert.Contains("BEHAVIORAL_LEDGER_ORPHANED", codes);
        Assert.Contains("BEHAVIORAL_REVIEW_INCOMPLETE", codes);
        Assert.Contains("BEHAVIORAL_FINDING_UNRESOLVED", codes);
        Assert.Contains("BEHAVIORAL_EVIDENCE_UNAVAILABLE", codes);
        Assert.Contains("BEHAVIORAL_EVIDENCE_STALE", codes);
        Assert.Contains("BEHAVIORAL_EVIDENCE_MISSING", codes);
        Assert.Contains("BEHAVIORAL_EXECUTION_REQUIRED", codes); // an executable example only reviewed in source
        Assert.Contains("BEHAVIORAL_TRANSPORT_ONLY_REJECTED", codes);
        Assert.Equal(2, codes.Count(c => c == "BEHAVIORAL_TRANSPORT_UNVERIFIED")); // an unverified and a missing transport map
        Assert.Equal(4, report.Summary.ExamplesBehaviorVerified);
        Assert.Equal(2, report.Summary.ExamplesSourceReviewedOnly);
        Assert.Equal(2, report.Summary.BehavioralEvidenceStale);
    }

    [Fact]
    public void Reconcile_ShouldNotRequireTransportStatusOutsideCsrun()
    {
        var (ledger, inventory) = EveryEntryKind();

        var report = Check(ledger, FullScope(), inventory, Options("repair"));

        Assert.DoesNotContain("BEHAVIORAL_TRANSPORT_UNVERIFIED", Codes(report));
        Assert.Equal(6, report.Summary.ExamplesBehaviorVerified);
    }

    [Fact]
    public void Reconcile_ShouldAcceptARecordedAssessmentOfDirectAndRelatedCandidates()
    {
        var ledger = WriteOutside("assessed-ledger.json", $$"""
            {
              "schemaVersion": 1,
              "docfxPath": ".docfx/docfx.json",
              "scopeMode": "full",
              "examples": [
                {
                  "exampleId": "AssessedNote#1",
                  "disposition": "verified-behavior",
                  "file": "an.md",
                  {{Good("\"consumerApiCandidatesSha256\":\"C2\",\"consumerApiAssessment\":\"Reviewed Factory.Create and Companion.Inspect; direct construction is intentional because this example teaches option binding semantics.\",\"actualObservation\":\"Printed expected bound options to stdout.\",\"executionCommand\":\"dotnet run\"")}}
                }
              ]
            }
            """);

        Assert.Empty(Codes(Check(ledger, FullScope(), [Item("AssessedNote#1", "Demo.AssessedNote", "an.md", candidates: [Direct, Related], candidatesSha: "C2")])));
    }
}
