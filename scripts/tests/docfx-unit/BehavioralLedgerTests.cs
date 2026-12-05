using System.Collections;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;

internal static class BehavioralLedgerTests
{
    public static void Run(DocfxTestHost h)
    {
        var v = h.Type("DocfxValidator");
        var ledger = h.Type("DocfxBehavioralLedger");
        var invItemType = h.Type("BehavioralInventoryItem");
        var candidateType = h.Type("ConsumerApiCandidateReport");
        var scopePlanType = ScopeTarget.Model(h, "ScopePlan");
        var optionsType = h.Type("Options");
        var reportType = h.Type("Report");

        var jsonOptions = new JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        };

        object ToLedgerScope(object scopePlan) => ScopeTarget.Call(h, "ToBehavioralLedgerScope", scopePlan)!;

        void InitLedger(string path, object opts, string root, string docfx, object scopePlan, object inv, object rep) =>
            h.InvokeStatic(ledger, "Initialize", path, opts, root, docfx, ToLedgerScope(scopePlan), inv, rep, jsonOptions);

        void ReconcileLedger(string? path, object opts, string root, string docfx, object scopePlan, object inv, object rep) =>
            h.InvokeStatic(ledger, "Reconcile", path, opts, root, docfx, ToLedgerScope(scopePlan), inv, rep);

        object MakeCandidate(string identity, string scope, string methodName = "Create", string declaringType = "Demo.Factory", string sourceLocation = "src/Demo/Factory.cs:10")
        {
            var c = h.New(candidateType);
            h.Set(c, "MethodIdentity", identity);
            h.Set(c, "DeclaringType", declaringType);
            h.Set(c, "Namespace", "Demo");
            h.Set(c, "MethodName", methodName);
            h.Set(c, "IsExtensionMethod", true);
            h.Set(c, "ExtendedType", "System.String");
            h.Set(c, "OwningPackage", "Demo.Core");
            h.Set(c, "OwningProject", "src/Demo/Demo.csproj");
            h.Set(c, "SourceLocation", sourceLocation);
            h.Set(c, "RelationshipScope", scope);
            h.Set(c, "RelationshipKind", "factory");
            h.Set(c, "IndirectUsageEligible", scope == "direct");
            h.Set(c, "RelatedSymbol", null);
            h.Set(c, "Evidence", "composes target");
            return c;
        }

        object MakeInvItem(
            string exampleId = "Demo.Widget#1",
            string uid = "Demo.Widget",
            string file = ".docfx/api/types/Demo.Widget.md",
            int ordinal = 1,
            int startLine = 10,
            bool changedPriority = false,
            string sourceSha = "SRC1",
            string claimSha = "CLM1",
            string depSha = "DEP1",
            string recipeSha = "RCP1",
            string topology = "standalone-console",
            bool execApplicable = true,
            List<string>? transports = null,
            object[]? candidates = null,
            string? candidatesSha = null,
            HashSet<string>? invokedIds = null)
        {
            var candList = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(candidateType))!;
            if (candidates is not null)
            {
                foreach (var c in candidates) { candList.Add(c); }
            }
            return h.New(invItemType,
                exampleId, uid, file, ordinal, startLine, changedPriority,
                sourceSha, claimSha, depSha, recipeSha,
                topology, execApplicable, transports ?? new List<string> { "native", "docker" },
                candList, candidatesSha, invokedIds ?? new HashSet<string>(StringComparer.Ordinal));
        }

        object MakeInvList(params object[] items)
        {
            var list = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(invItemType))!;
            foreach (var item in items) { list.Add(item); }
            return list;
        }

        List<string> ErrorCodes(object report) =>
            ((IList)h.GetObj(report, "Errors")!).Cast<object>().Select(d => h.Get<string>(d, "Code")).ToList();

        List<string> ErrorMessages(object report) =>
            ((IList)h.GetObj(report, "Errors")!).Cast<object>().Select(d => h.Get<string>(d, "Message")).ToList();

        object MakeOptions(string operation = "repair", bool changedOnly = false)
        {
            var o = h.New(optionsType);
            h.Set(o, "Operation", operation);
            h.Set(o, "ChangedOnly", changedOnly);
            return o;
        }

        var tempDir = Path.Combine(Path.GetTempPath(), "docfx-beh-ledger-unit-" + Guid.NewGuid().ToString("N"));
        var outsideDir = Path.Combine(Path.GetTempPath(), "docfx-beh-ledger-out-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        Directory.CreateDirectory(outsideDir);
        try
        {
            var docfxPath = Path.Combine(tempDir, ".docfx", "docfx.json");
            Directory.CreateDirectory(Path.GetDirectoryName(docfxPath)!);
            File.WriteAllText(docfxPath, "{}");

            var fullScope = h.New(scopePlanType);
            var directCand = MakeCandidate("Demo.Factory.Create(System.String)", "direct", "Create", "Demo.Factory");
            var relatedCand = MakeCandidate("Demo.Companion.Inspect(Demo.Widget)", "related", "Inspect", "Demo.Companion", "src/Demo/Companion.cs:20");

            // ================================================================
            // PART 1: InitializeBehavioralLedger
            // ================================================================
            var item1 = MakeInvItem(candidates: [directCand], candidatesSha: "CAND1");
            var item2 = MakeInvItem(exampleId: "Demo.Other#1", uid: "Demo.Other", file: ".docfx/api/types/Demo.Other.md");
            var invTwo = MakeInvList(item1, item2);

            // 1a. Create fresh ledger in non-existent nested dir outside repoRoot (full path reported)
            var outLedger = Path.Combine(outsideDir, "nested", "ledger.json");
            var rInit1 = h.New(reportType);
            InitLedger(outLedger, MakeOptions("repair"), tempDir, docfxPath, fullScope, invTwo, rInit1);
            h.True(File.Exists(outLedger), "ledger file created atomically");
            h.Equal(Path.GetFullPath(outLedger), h.Get<string>(rInit1, "BehavioralLedgerPath"), "outside repo reports full path");

            // 1b. Re-initialize when entry 1 matches (preserved with updated startLine/changedPriority/transports/candidates)
            //     and entry 2 is stale (findings preserved, evidence reset)
            var editedLedger = """
            {
              "schemaVersion": 1,
              "examples": [
                {
                  "exampleId": "Demo.Widget#1",
                  "uid": "Demo.Widget",
                  "file": ".docfx/api/types/Demo.Widget.md",
                  "sourceSha256": "SRC1",
                  "claimSha256": "CLM1",
                  "dependencySha256": "DEP1",
                  "recipeSha256": "RCP1",
                  "executionTopology": "standalone-console",
                  "consumerApiCandidatesSha256": "CAND1",
                  "disposition": "verified-behavior",
                  "actualObservation": "Printed Widget=42 cleanly."
                },
                {
                  "exampleId": "Demo.Widget#1",
                  "uid": "Demo.Widget"
                },
                {
                  "exampleId": "   "
                },
                {
                  "exampleId": "Demo.Other#1",
                  "uid": "Demo.Other",
                  "file": ".docfx/api/types/Demo.Other.md",
                  "sourceSha256": "OLD_SRC",
                  "claimSha256": "CLM1",
                  "dependencySha256": "DEP1",
                  "recipeSha256": "RCP1",
                  "executionTopology": "standalone-console",
                  "disposition": "verified-behavior",
                  "actualObservation": "Old stale observation.",
                  "findings": [{"id":"F-OPEN","status":"open","summary":"Keep me across re-init"}]
                }
              ]
            }
            """;
            File.WriteAllText(outLedger, editedLedger);
            var item1Moved = MakeInvItem(startLine: 25, changedPriority: true, candidates: [directCand], candidatesSha: "CAND1");
            var item2Current = MakeInvItem(exampleId: "Demo.Other#1", uid: "Demo.Other", file: ".docfx/api/types/Demo.Other.md");
            var rInit2 = h.New(reportType);
            InitLedger(outLedger, MakeOptions("repair"), tempDir, docfxPath, fullScope, MakeInvList(item1Moved, item2Current), rInit2);
            using (var parsed = JsonDocument.Parse(File.ReadAllText(outLedger)))
            {
                var arr = parsed.RootElement.GetProperty("examples");
                h.Equal("verified-behavior", arr[0].GetProperty("disposition").GetString(), "matching entry preserved");
                h.Equal(25, arr[0].GetProperty("startLine").GetInt32(), "preserved entry updated startLine");
                h.True(arr[0].GetProperty("changedPriority").GetBoolean(), "preserved entry updated changedPriority");
                h.Equal("unreviewed", arr[1].GetProperty("disposition").GetString(), "stale entry reset to unreviewed");
                h.Equal(1, arr[1].GetProperty("findings").GetArrayLength(), "stale entry preserved findings");
                h.Equal("Unverified", arr[1].GetProperty("transportStatus").GetProperty("native").GetString(), "stale entry reset transports");
            }

            // 1c. Stale check on every remaining field (claimSha, depSha, recipeSha, topology, file, candidatesSha mismatch, missing candidatesSha, non-array findings)
            // Also test inside repoRoot (relative BehavioralLedgerPath) + UID scope + preserved item with NO candidates
            var inRepoLedger = Path.Combine(tempDir, ".tmp-ledger.json");
            var uidScope = h.New(scopePlanType);
            h.Set(uidScope, "Mode", "scoped");
            h.Set(uidScope, "ScopeKind", "uid");
            h.Set(uidScope, "ScopeRestricted", true);
            h.Set(uidScope, "HasUidScope", true);
            ((List<string>)h.GetObj(uidScope, "CanonicalSelectors")!).Add("Demo.Widget#1");
            ((List<string>)h.GetObj(uidScope, "CanonicalSelectors")!).Add("Demo.Alpha#1");
            ((HashSet<string>)h.GetObj(uidScope, "SelectedProjectPaths")!).Add(Path.Combine(tempDir, "src", "B.csproj"));
            ((HashSet<string>)h.GetObj(uidScope, "SelectedProjectPaths")!).Add(Path.Combine(tempDir, "src", "A.csproj"));

            File.WriteAllText(inRepoLedger, """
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
            var rInit3 = h.New(reportType);
            var invMany = MakeInvList(
                MakeInvItem("A#1", "A", "a.md", sourceSha: "S", claimSha: "C", depSha: "D", recipeSha: "R"),
                MakeInvItem("B#1", "B", "b.md", sourceSha: "S", claimSha: "C", depSha: "D", recipeSha: "R"),
                MakeInvItem("C#1", "C", "c.md", sourceSha: "S", claimSha: "C", depSha: "D", recipeSha: "R"),
                MakeInvItem("D#1", "D", "d.md", sourceSha: "S", claimSha: "C", depSha: "D", recipeSha: "R"),
                MakeInvItem("E#1", "E", "e.md", sourceSha: "S", claimSha: "C", depSha: "D", recipeSha: "R"),
                MakeInvItem("F#1", "F", "f.md", sourceSha: "S", claimSha: "C", depSha: "D", recipeSha: "R"),
                MakeInvItem("G#1", "G", "g.md", sourceSha: "S", claimSha: "C", depSha: "D", recipeSha: "R"));
            InitLedger(inRepoLedger, MakeOptions("repair"), tempDir, docfxPath, uidScope, invMany, rInit3);
            h.Equal(".tmp-ledger.json", h.Get<string>(rInit3, "BehavioralLedgerPath"), "inside repo reports relative path");
            using (var parsed = JsonDocument.Parse(File.ReadAllText(inRepoLedger)))
            {
                var arr = parsed.RootElement.GetProperty("examples");
                h.Equal("verified-behavior", arr[0].GetProperty("disposition").GetString(), "A#1 preserved without candidates");
                for (var i = 1; i < 7; i++)
                {
                    h.Equal("unreviewed", arr[i].GetProperty("disposition").GetString(), $"stale item #{i} reset");
                }
                h.Equal(2, parsed.RootElement.GetProperty("selectedUids").GetArrayLength(), "UID scope serialized selectedUids");
            }

            // 1d. Corrupt existing file & wrong schemaVersion -> clean regeneration
            File.WriteAllText(inRepoLedger, "{ broken");
            InitLedger(inRepoLedger, MakeOptions("repair"), tempDir, docfxPath, fullScope, MakeInvList(item2), h.New(reportType));
            File.WriteAllText(inRepoLedger, """{"schemaVersion":2,"examples":[]}""");
            InitLedger(inRepoLedger, MakeOptions("repair"), tempDir, docfxPath, fullScope, MakeInvList(item2), h.New(reportType));
            File.WriteAllText(inRepoLedger, """{"schemaVersion":1,"examples":"not-array"}""");
            InitLedger(inRepoLedger, MakeOptions("repair"), tempDir, docfxPath, fullScope, MakeInvList(item2), h.New(reportType));

            // ================================================================
            // PART 2: ReconcileBehavioralLedger
            // ================================================================
            // 2a. Null ledgerPath with empty vs non-empty inventory
            var rEmptyNull = h.New(reportType);
            ReconcileLedger(null, MakeOptions("repair"), tempDir, docfxPath, fullScope, MakeInvList(), rEmptyNull);
            h.Equal(0, ErrorCodes(rEmptyNull).Count, "null ledger with 0 examples has no errors");

            var rMissingNull = h.New(reportType);
            ReconcileLedger(null, MakeOptions("repair"), tempDir, docfxPath, fullScope, MakeInvList(item2), rMissingNull);
            h.Equal("BEHAVIORAL_LEDGER_MISSING", ErrorCodes(rMissingNull).Single(), "null ledger with examples emits BEHAVIORAL_LEDGER_MISSING");

            // 2b. Missing file (outside repo)
            var rMissingFile = h.New(reportType);
            ReconcileLedger(Path.Combine(outsideDir, "no-such.json"), MakeOptions("repair"), tempDir, docfxPath, fullScope, MakeInvList(item2), rMissingFile);
            h.Equal("BEHAVIORAL_LEDGER_MISSING", ErrorCodes(rMissingFile).Single(), "missing file emits BEHAVIORAL_LEDGER_MISSING");

            // 2c. Corrupt JSON + invalid root shapes
            var badLedger = Path.Combine(tempDir, "bad-ledger.json");
            File.WriteAllText(badLedger, "{ invalid");
            var rBadJson = h.New(reportType);
            ReconcileLedger(badLedger, MakeOptions("repair"), tempDir, docfxPath, fullScope, MakeInvList(item2), rBadJson);
            h.Equal("BEHAVIORAL_LEDGER_INVALID", ErrorCodes(rBadJson).Single(), "corrupt JSON emits BEHAVIORAL_LEDGER_INVALID");

            foreach (var invalidRoot in new[] { "[]", "{}", """{"schemaVersion":"1","examples":[]}""", """{"schemaVersion":2,"examples":[]}""", """{"schemaVersion":1}""", """{"schemaVersion":1,"examples":{}}""" })
            {
                File.WriteAllText(badLedger, invalidRoot);
                var rInvRoot = h.New(reportType);
                ReconcileLedger(badLedger, MakeOptions("repair"), tempDir, docfxPath, fullScope, MakeInvList(), rInvRoot);
                h.Equal("BEHAVIORAL_LEDGER_INVALID", ErrorCodes(rInvRoot).Single(), $"invalid root '{invalidRoot}' rejected");
            }

            // 2d. Scope mismatches: docfxPath, full scope (mode/changedOnly/selectedUids), UID scope (mode/kind/uids), project scope (mode/uids/projects), changedOnly bypass
            var scopeLedger = Path.Combine(tempDir, "scope-ledger.json");
            File.WriteAllText(scopeLedger, """{"schemaVersion":1,"docfxPath":".docfx/other.json","scopeMode":"scoped","changedOnly":true,"selectedUids":["X"],"examples":[]}""");
            var rFullScopeMismatch = h.New(reportType);
            ReconcileLedger(scopeLedger, MakeOptions("repair", changedOnly: false), tempDir, docfxPath, fullScope, MakeInvList(), rFullScopeMismatch);
            h.Equal(2, ErrorCodes(rFullScopeMismatch).Count(c => c == "BEHAVIORAL_LEDGER_SCOPE_MISMATCH"), "docfxPath + full scope mismatch");

            File.WriteAllText(scopeLedger, """{"schemaVersion":1,"changedOnly":true,"examples":[]}""");
            var rFullChangedMismatch = h.New(reportType);
            ReconcileLedger(scopeLedger, MakeOptions("repair", changedOnly: false), tempDir, docfxPath, fullScope, MakeInvList(), rFullChangedMismatch);
            h.True(ErrorMessages(rFullChangedMismatch).Single().Contains("scopeMode='unknown'"), "missing scopeMode reports unknown");

            File.WriteAllText(scopeLedger, """{"schemaVersion":1,"scopeMode":"full","selectedUids":["Demo.X"],"examples":[]}""");
            var rFullUidMismatch = h.New(reportType);
            ReconcileLedger(scopeLedger, MakeOptions("repair", changedOnly: false), tempDir, docfxPath, fullScope, MakeInvList(), rFullUidMismatch);
            h.Equal("BEHAVIORAL_LEDGER_SCOPE_MISMATCH", ErrorCodes(rFullUidMismatch).Single(), "full scope rejects selectedUids");

            // Full + changedOnly=true skips full scope check
            var rFullChangedOnlyOk = h.New(reportType);
            ReconcileLedger(scopeLedger, MakeOptions("repair", changedOnly: true), tempDir, docfxPath, fullScope, MakeInvList(), rFullChangedOnlyOk);
            h.Equal(0, ErrorCodes(rFullChangedOnlyOk).Count, "changedOnly=true skips full scope check");

            // UID scope mismatches (mode, kind, uids) & exact match
            File.WriteAllText(scopeLedger, """{"schemaVersion":1,"scopeMode":"full","scopeKind":"uid","selectedUids":["Demo.Widget#1"],"examples":[]}""");
            var rUidMode = h.New(reportType);
            ReconcileLedger(scopeLedger, MakeOptions("repair"), tempDir, docfxPath, uidScope, MakeInvList(), rUidMode);
            h.Equal("BEHAVIORAL_LEDGER_SCOPE_MISMATCH", ErrorCodes(rUidMode).Single(), "UID scope mode mismatch");

            File.WriteAllText(scopeLedger, """{"schemaVersion":1,"scopeMode":"scoped","scopeKind":"project","selectedUids":["Demo.Widget#1"],"examples":[]}""");
            var rUidKind = h.New(reportType);
            ReconcileLedger(scopeLedger, MakeOptions("repair"), tempDir, docfxPath, uidScope, MakeInvList(), rUidKind);
            h.Equal("BEHAVIORAL_LEDGER_SCOPE_MISMATCH", ErrorCodes(rUidKind).Single(), "UID scope kind mismatch");

            File.WriteAllText(scopeLedger, """{"schemaVersion":1,"selectedUids":["Demo.Other#1"],"examples":[]}""");
            var rUidList = h.New(reportType);
            ReconcileLedger(scopeLedger, MakeOptions("repair"), tempDir, docfxPath, uidScope, MakeInvList(), rUidList);
            h.True(ErrorMessages(rUidList).Single().Contains("scopeMode='unknown'"), "UID scope uids mismatch with null mode");

            File.WriteAllText(scopeLedger, """{"schemaVersion":1,"docfxPath":".docfx/docfx.json","scopeMode":"scoped","scopeKind":"uid","selectedUids":["Demo.Widget#1","Demo.Alpha#1"],"examples":[]}""");
            var rUidOk = h.New(reportType);
            ReconcileLedger(scopeLedger, MakeOptions("repair"), tempDir, docfxPath, uidScope, MakeInvList(), rUidOk);
            h.Equal(0, ErrorCodes(rUidOk).Count, "matching UID scope passes");

            // Project scope mismatches (mode, selectedUids, selectedProjects) & match (with projects and with empty projects)
            var projScope = h.New(scopePlanType);
            h.Set(projScope, "Mode", "scoped");
            h.Set(projScope, "ScopeRestricted", true);
            ((HashSet<string>)h.GetObj(projScope, "SelectedProjectPaths")!).Add(Path.Combine(tempDir, "src", "B.csproj"));
            ((HashSet<string>)h.GetObj(projScope, "SelectedProjectPaths")!).Add(Path.Combine(tempDir, "src", "A.csproj"));

            File.WriteAllText(scopeLedger, """{"schemaVersion":1,"scopeMode":"full","selectedProjects":["src/B.csproj","src/A.csproj"],"examples":[]}""");
            var rProjMode = h.New(reportType);
            ReconcileLedger(scopeLedger, MakeOptions("repair"), tempDir, docfxPath, projScope, MakeInvList(), rProjMode);
            h.Equal("BEHAVIORAL_LEDGER_SCOPE_MISMATCH", ErrorCodes(rProjMode).Single(), "project scope mode mismatch");

            File.WriteAllText(scopeLedger, """{"schemaVersion":1,"selectedUids":["Demo.B","Demo.A"],"examples":[]}""");
            var rProjUids = h.New(reportType);
            ReconcileLedger(scopeLedger, MakeOptions("repair"), tempDir, docfxPath, projScope, MakeInvList(), rProjUids);
            h.True(ErrorMessages(rProjUids).Single().Contains("scopeMode='unknown'"), "project scope rejects selectedUids");

            File.WriteAllText(scopeLedger, """{"schemaVersion":1,"scopeMode":"scoped","selectedProjects":["src/C.csproj","src/A.csproj"],"examples":[]}""");
            var rProjDiff = h.New(reportType);
            ReconcileLedger(scopeLedger, MakeOptions("repair"), tempDir, docfxPath, projScope, MakeInvList(), rProjDiff);
            h.Equal("BEHAVIORAL_LEDGER_SCOPE_MISMATCH", ErrorCodes(rProjDiff).Single(), "project scope selectedProjects mismatch");

            File.WriteAllText(scopeLedger, """{"schemaVersion":1,"scopeMode":"scoped","selectedProjects":["src/B.csproj","src/A.csproj"],"examples":[]}""");
            var rProjOk = h.New(reportType);
            ReconcileLedger(scopeLedger, MakeOptions("repair"), tempDir, docfxPath, projScope, MakeInvList(), rProjOk);
            h.Equal(0, ErrorCodes(rProjOk).Count, "matching project scope passes");

            File.WriteAllText(scopeLedger, """{"schemaVersion":1,"scopeMode":"scoped","examples":[]}""");
            var rProjEmptyOk = h.New(reportType);
            ReconcileLedger(scopeLedger, MakeOptions("repair"), tempDir, docfxPath, projScope, MakeInvList(), rProjEmptyOk);
            h.Equal(0, ErrorCodes(rProjEmptyOk).Count, "project scope with omitted selectedProjects passes");

            // 2e. Comprehensive entry reconciliation covering every disposition, staleness reason, evidence rule, candidates, and transports
            var evidenceDir = Path.Combine(outsideDir, "evidence");
            Directory.CreateDirectory(evidenceDir);
            var rootedEvidence = Path.Combine(evidenceDir, "rooted.txt");
            var ledgerRelEvidence = Path.Combine(outsideDir, "ledger-rel.txt");
            var repoRelEvidence = Path.Combine(tempDir, "repo-rel.txt");
            var emptyEvidence = Path.Combine(outsideDir, "empty.txt");
            File.WriteAllText(rootedEvidence, "Output: 42");
            File.WriteAllText(ledgerRelEvidence, "Output: ok");
            File.WriteAllText(repoRelEvidence, "Output: repo");
            File.WriteAllText(emptyEvidence, "");

            var masterInv = MakeInvList(
                MakeInvItem("Dup#1", "Demo.Dup", "dup.md"),
                MakeInvItem("Missing#1", "Demo.Missing", "missing.md"),
                MakeInvItem("NoDisp#1", "Demo.NoDisp", "nodisp.md"),
                MakeInvItem("Unrev#1", "Demo.Unrev", "unrev.md"),
                MakeInvItem("UnresNoOpen#1", "Demo.UnresNoOpen", "unres1.md"),
                MakeInvItem("UnresWithOpen#1", "Demo.UnresWithOpen", "unres2.md"),
                MakeInvItem("UnavailReason#1", "Demo.Unavail1", "u1.md"),
                MakeInvItem("UnavailObs#1", "Demo.Unavail2", "u2.md"),
                MakeInvItem("UnavailNone#1", "Demo.Unavail3", "u3.md"),
                MakeInvItem("BadDisp#1", "Demo.BadDisp", "bad.md"),
                MakeInvItem("StaleAll#1", "Demo.StaleAll", "stale1.md", sourceSha: "S1", claimSha: "C1", depSha: "D1", recipeSha: "R1", candidatesSha: "CS1"),
                MakeInvItem("StaleNullCand#1", "Demo.StaleNullCand", "stale2.md", candidatesSha: null),
                MakeInvItem("MissFields#1", "Demo.MissFields", "mf.md"),
                MakeInvItem("UnassessedCands#1", "Demo.Unassessed", "uc.md", candidates: [directCand, relatedCand], candidatesSha: "C2"),
                MakeInvItem("AssessedInvoked#1", "Demo.AssessedInvoked", "ai.md", candidates: [directCand, relatedCand], candidatesSha: "C2",
                    invokedIds: new HashSet<string>(StringComparer.Ordinal) { "Demo.Factory.Create(System.String)", "Demo.Companion.Inspect(Demo.Widget)" }),
                MakeInvItem("SrcRevNonExec#1", "Demo.SrcRev1", "sr1.md", execApplicable: false, topology: "library-snippet", transports: []),
                MakeInvItem("SrcRevExec#1", "Demo.SrcRev2", "sr2.md", execApplicable: true),
                MakeInvItem("NoActual#1", "Demo.NoActual", "na.md"),
                MakeInvItem("TransportOnly#1", "Demo.TransportOnly", "to.md"),
                MakeInvItem("MissEvidenceFile#1", "Demo.MissEv", "me.md"),
                MakeInvItem("EmptyEvidenceFile#1", "Demo.EmptyEv", "ee.md"),
                MakeInvItem("NoEvOrCmd#1", "Demo.NoEvCmd", "nec.md"),
                MakeInvItem("GoodRooted#1", "Demo.GoodRooted", "gr.md"),
                MakeInvItem("GoodLedgerRel#1", "Demo.GoodLedgerRel", "glr.md"),
                MakeInvItem("GoodRepoRel#1", "Demo.GoodRepoRel", "grr.md"),
                MakeInvItem("GoodCmdWithOpen#1", "Demo.GoodCmdOpen", "gco.md", transports: []),
                MakeInvItem("UnverifiedTransports#1", "Demo.UnvTr", "ut.md"),
                MakeInvItem("MissingTransportMap#1", "Demo.MissTr", "mt.md")
            );

            string GoodFields(string extra = "") =>
                $$"""
                "sourceSha256":"SRC1","claimSha256":"CLM1","dependencySha256":"DEP1","recipeSha256":"RCP1","executionTopology":"standalone-console",
                "documentedOperation":"Formats widget records","consumerScenario":"Caller formats a widget for console display",
                "authoritativeEvidence":"Reviewed Widget.cs implementation directly","expectedObservation":"Prints formatted widget output"{{(string.IsNullOrEmpty(extra) ? "" : "," + extra)}}
                """;

            var masterLedgerPath = Path.Combine(outsideDir, "master-ledger.json");
            var masterJson = $$"""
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
                {"exampleId":"UnavailReason#1","disposition":"unavailable-execution",{{GoodFields("\"unavailabilityReason\":\"Docker daemon unavailable\"")}}},
                {"exampleId":"UnavailObs#1","disposition":"unavailable-execution",{{GoodFields("\"actualObservation\":\"No Windows net48 runtime\"")}}},
                {"exampleId":"UnavailNone#1","disposition":"unavailable-execution",{{GoodFields()}}},
                {"exampleId":"BadDisp#1","disposition":"skipped"},
                {"exampleId":"StaleAll#1","disposition":"verified-behavior","file":"other.md","sourceSha256":"X","claimSha256":"X","dependencySha256":"X","recipeSha256":"X","executionTopology":"host","consumerApiCandidatesSha256":"X"},
                {"exampleId":"StaleNullCand#1","disposition":"verified-behavior","sourceSha256":"SRC1","claimSha256":"CLM1","dependencySha256":"DEP1","recipeSha256":"RCP1","executionTopology":"standalone-console","consumerApiCandidatesSha256":"OLD"},
                {"exampleId":"MissFields#1","disposition":"verified-behavior","sourceSha256":"SRC1","claimSha256":"CLM1","dependencySha256":"DEP1","recipeSha256":"RCP1","executionTopology":"standalone-console","documentedOperation":"ok","consumerScenario":"short","authoritativeEvidence":"tbd","expectedObservation":"n/a"},
                {"exampleId":"UnassessedCands#1","disposition":"verified-behavior",{{GoodFields("\"consumerApiCandidatesSha256\":\"C2\"")}}},
                {"exampleId":"AssessedInvoked#1","disposition":"verified-behavior",{{GoodFields("\"consumerApiCandidatesSha256\":\"C2\",\"actualObservation\":\"Observed formatted output matching expectation.\",\"executionCommand\":\"dotnet run\",\"transportStatus\":{\"native\":\"Verified\",\"docker\":\"Verified\"}")}}},
                {"exampleId":"SrcRevNonExec#1","disposition":"source-reviewed-only","sourceSha256":"SRC1","claimSha256":"CLM1","dependencySha256":"DEP1","recipeSha256":"RCP1","executionTopology":"library-snippet","documentedOperation":"Documents snippet","consumerScenario":"Caller configures library options","authoritativeEvidence":"Verified against source file","expectedObservation":"Configures options cleanly"},
                {"exampleId":"SrcRevExec#1","disposition":"source-reviewed-only",{{GoodFields()}}},
                {"exampleId":"NoActual#1","disposition":"verified-behavior",{{GoodFields("\"actualObservation\":\"ok\"")}}},
                {"exampleId":"TransportOnly#1","disposition":"verified-behavior",{{GoodFields("\"actualObservation\":\"Process exited with exit code 0.\"")}}},
                {"exampleId":"MissEvidenceFile#1","disposition":"verified-behavior",{{GoodFields("\"actualObservation\":\"Printed expected formatted widget output.\",\"observationEvidencePath\":\"missing-ev.txt\"")}}},
                {"exampleId":"EmptyEvidenceFile#1","disposition":"verified-behavior",{{GoodFields("\"actualObservation\":\"Printed expected formatted widget output.\",\"observationEvidencePath\":\"empty.txt\"")}}},
                {"exampleId":"NoEvOrCmd#1","disposition":"verified-behavior",{{GoodFields("\"actualObservation\":\"Printed expected formatted widget output.\"")}}},
                {"exampleId":"GoodRooted#1","disposition":"verified-behavior",{{GoodFields($"\"actualObservation\":\"Printed rooted formatted widget output.\",\"observationEvidencePath\":{JsonSerializer.Serialize(rootedEvidence)},\"transportStatus\":{{\"native\":\"Verified\",\"docker\":\"Verified\"}}")}}},
                {"exampleId":"GoodLedgerRel#1","disposition":"verified-behavior",{{GoodFields("\"actualObservation\":\"Printed ledger-rel formatted widget output.\",\"observationEvidencePath\":\"ledger-rel.txt\",\"transportStatus\":{\"native\":\"Verified\",\"docker\":\"Verified\"}")}}},
                {"exampleId":"GoodRepoRel#1","disposition":"verified-behavior",{{GoodFields("\"actualObservation\":\"Printed repo-rel formatted widget output.\",\"observationEvidencePath\":\"repo-rel.txt\",\"transportStatus\":{\"native\":\"Verified\",\"docker\":\"Verified\"}")}}},
                {"exampleId":"GoodCmdWithOpen#1","disposition":"verified-behavior",{{GoodFields("\"actualObservation\":\"Printed command output with open finding.\",\"executionCommand\":\"dotnet run\",\"findings\":[\"Still open note\"]")}}},
                {"exampleId":"UnverifiedTransports#1","disposition":"verified-behavior",{{GoodFields("\"actualObservation\":\"Printed native output only.\",\"executionCommand\":\"dotnet run\",\"transportStatus\":{\"native\":\"Verified\",\"docker\":\"Unverified\"}")}}},
                {"exampleId":"MissingTransportMap#1","disposition":"verified-behavior",{{GoodFields("\"actualObservation\":\"Printed output without transport map.\",\"executionCommand\":\"dotnet run\"")}}}
              ]
            }
            """;
            File.WriteAllText(masterLedgerPath, masterJson);

            // Reconcile under repair-csrun (enforces transportStatus)
            var rCsrun = h.New(reportType);
            ReconcileLedger(masterLedgerPath, MakeOptions("repair-csrun"), tempDir, docfxPath, fullScope, masterInv, rCsrun);
            var csrunCodes = ErrorCodes(rCsrun);
            h.True(csrunCodes.Contains("BEHAVIORAL_LEDGER_INVALID"), "invalid entries/dispositions reported");
            h.True(csrunCodes.Contains("BEHAVIORAL_LEDGER_DUPLICATE"), "duplicate entry reported once");
            h.Equal(1, csrunCodes.Count(c => c == "BEHAVIORAL_LEDGER_DUPLICATE"), "duplicate reported exactly once even with 3 occurrences");
            h.True(csrunCodes.Contains("BEHAVIORAL_LEDGER_ORPHANED"), "orphaned entry reported");
            h.True(csrunCodes.Contains("BEHAVIORAL_REVIEW_INCOMPLETE"), "missing & unreviewed reported");
            h.True(csrunCodes.Contains("BEHAVIORAL_FINDING_UNRESOLVED"), "open findings reported");
            h.True(csrunCodes.Contains("BEHAVIORAL_EVIDENCE_UNAVAILABLE"), "unavailable-execution reported");
            h.True(csrunCodes.Contains("BEHAVIORAL_EVIDENCE_STALE"), "stale entries reported");
            h.True(csrunCodes.Contains("BEHAVIORAL_EVIDENCE_MISSING"), "missing fields/candidates/evidence reported");
            h.True(csrunCodes.Contains("BEHAVIORAL_EXECUTION_REQUIRED"), "executable source-reviewed-only rejected");
            h.True(csrunCodes.Contains("BEHAVIORAL_TRANSPORT_ONLY_REJECTED"), "transport-only observation rejected");
            h.Equal(2, csrunCodes.Count(c => c == "BEHAVIORAL_TRANSPORT_UNVERIFIED"), "both unverified & missing transportStatus reported under repair-csrun");

            var summaryCsrun = h.GetObj(rCsrun, "Summary")!;
            h.Equal(4, h.Get<int>(summaryCsrun, "ExamplesBehaviorVerified"), "4 verified-behavior items without open findings");
            h.Equal(2, h.Get<int>(summaryCsrun, "ExamplesSourceReviewedOnly"), "2 source-reviewed-only items counted");
            h.Equal(2, h.Get<int>(summaryCsrun, "BehavioralEvidenceStale"), "2 stale items counted");

            // Reconcile under repair (non-csrun): UnverifiedTransports#1 and MissingTransportMap#1 pass!
            var rRepair = h.New(reportType);
            ReconcileLedger(masterLedgerPath, MakeOptions("repair"), tempDir, docfxPath, fullScope, masterInv, rRepair);
            h.Equal(0, ErrorCodes(rRepair).Count(c => c == "BEHAVIORAL_TRANSPORT_UNVERIFIED"), "repair does not enforce csrun transportStatus");
            h.Equal(6, h.Get<int>(h.GetObj(rRepair, "Summary")!, "ExamplesBehaviorVerified"), "6 verified-behavior items under repair");

            // Also cover recorded consumerApiAssessment passing for both direct & related candidates (not invoked)
            var assessedItem = MakeInvItem("AssessedNote#1", "Demo.AssessedNote", "an.md", candidates: [directCand, relatedCand], candidatesSha: "C2");
            var assessedLedger = Path.Combine(outsideDir, "assessed-ledger.json");
            File.WriteAllText(assessedLedger, $$"""
            {
              "schemaVersion": 1,
              "docfxPath": ".docfx/docfx.json",
              "scopeMode": "full",
              "examples": [
                {
                  "exampleId": "AssessedNote#1",
                  "disposition": "verified-behavior",
                  "file": "an.md",
                  {{GoodFields("\"consumerApiCandidatesSha256\":\"C2\",\"consumerApiAssessment\":\"Reviewed Factory.Create and Companion.Inspect; direct construction is intentional because this example teaches option binding semantics.\",\"actualObservation\":\"Printed expected bound options to stdout.\",\"executionCommand\":\"dotnet run\"")}}
                }
              ]
            }
            """);
            var rAssessed = h.New(reportType);
            ReconcileLedger(assessedLedger, MakeOptions("repair"), tempDir, docfxPath, fullScope, MakeInvList(assessedItem), rAssessed);
            h.Equal(0, ErrorCodes(rAssessed).Count, "assessed direct+related candidates pass cleanly");
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
            Directory.Delete(outsideDir, recursive: true);
        }
    }
}
