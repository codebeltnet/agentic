using System.Collections;
using System.Diagnostics;
using System.Text.Json.Nodes;

// Drives the work queue in process over a synthetic inventory. Every disposition written here is a
// deterministic double that exercises the queue; none of them is evidence that an example was verified.
internal static class WorkPacketTests
{
    public static T Identity<T>(T item) => item;

    public static void Run(DocfxTestHost h)
    {
        var root = RunActionTarget.NewTempRoot("docfx-work-packets");
        try
        {
            StartIsActionableAndCannotComplete(h, root);
            PacketsAreBoundedAndGroupedByProject(h, root);
            UnfinishedPacketResumesAndFinishedPacketAdvances(h, root);
            StaleEvidenceReenters(h, root);
            BlockedWorkDoesNotStopIndependentWork(h, root);
            RepeatedBlockersNeverAllowStopping(h, root);
            ReportsNameTheNextStep(h, root);
            FindingsCannotBeDropped(h, root);
            InvalidReviewsAreRejected(h, root);
            UnusableLedgersAreNeverOverwritten(h, root);
            DiagnosticsComeBeforeTheFinalGate(h, root);
            LargeInventoryDrainsCompletely(h, root);
            AutoLedgerPathsAreScopeSpecific(h, root);
            ProgressIsAppendOnlyAndHeartbeats(h);
            CommandLineContract(h);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private sealed class Queue
    {
        private readonly DocfxTestHost _h;
        private readonly Type _itemType;
        private readonly Dictionary<string, object> _options = new();

        public Queue(DocfxTestHost h, string root, string name)
        {
            _h = h;
            _itemType = h.Type("BehavioralInventoryItem");
            Root = Path.Combine(root, name);
            Directory.CreateDirectory(Root);
        }

        public string Root { get; }
        public string Ledger => Path.Combine(Root, "session", "ledger.json");
        public string Operation { get; set; } = "repair-csrun";
        public List<(string Id, string Project, string Source, bool Changed, string Topology, int Lines)> Items { get; } = [];
        public List<string> Diagnostics { get; } = [];

        public void Add(string project, int count, bool changed = false, string topology = "standalone-console", int lines = 10)
        {
            for (var i = 0; i < count; i++)
            {
                Items.Add(($"{project}.Type{i:000}#1", $"src/{project}/{project}.csproj", "source-1", changed, topology, lines));
            }
        }

        public void Edit(string id)
        {
            var index = Items.FindIndex(i => i.Id == id);
            Items[index] = Items[index] with { Source = Items[index].Source + "x" };
        }

        public void SetOption(string name, object value) => _options[name] = value;

        public (int ExitCode, JsonObject Response) Next() => Advance(null);

        public (int ExitCode, JsonObject Response) Save(params JsonObject[] reviews) =>
            SaveText(new JsonObject { ["reviews"] = new JsonArray(reviews.Select(r => r.DeepClone()).ToArray()) }.ToJsonString());

        public (int ExitCode, JsonObject Response) SaveText(string text)
        {
            var path = Path.Combine(Root, "reviews.json");
            File.WriteAllText(path, text);
            return Advance(path);
        }

        public (int ExitCode, JsonObject Response) Advance(string? reviewPath)
        {
            var options = _h.New(_h.Type("Options"));
            _h.Set(options, "Operation", Operation);
            _h.Set(options, "OperationExplicitlySpecified", true);
            _h.Set(options, "RecordReviewsPath", reviewPath);
            foreach (var (name, value) in _options)
            {
                _h.Set(options, name, value);
            }

            var inventory = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(_itemType))!;
            foreach (var item in Items)
            {
                inventory.Add(MakeItem(item));
            }

            var diagnosticType = _h.Type("Diagnostic");
            var diagnostics = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(diagnosticType))!;
            foreach (var code in Diagnostics)
            {
                diagnostics.Add(_h.New(diagnosticType, code, "page.md", null, "synthetic diagnostic", null, null));
            }

            var funcType = typeof(Func<,>).MakeGenericType(_itemType, _itemType);
            var identity = typeof(WorkPacketTests).GetMethod(nameof(Identity))!.MakeGenericMethod(_itemType);
            var context = Activator.CreateInstance(_h.Type("WorkPacketContext"), nonPublic: true)!;
            _h.Set(context, "Options", options);
            _h.Set(context, "RepoRoot", Root);
            _h.Set(context, "DocfxPath", Path.Combine(Root, ".docfx", "docfx.json"));
            _h.Set(context, "Scope", ScopeTarget.Call(_h, "ToBehavioralLedgerScope", _h.New(ScopeTarget.Model(_h, "ScopePlan"))));
            _h.Set(context, "Inventory", inventory);
            _h.Set(context, "EvaluateCandidates", Delegate.CreateDelegate(funcType, identity));
            _h.Set(context, "Diagnostics", diagnostics);
            _h.Set(context, "LedgerJsonOptions", new System.Text.Json.JsonSerializerOptions
            {
                WriteIndented = true,
                PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase
            });

            var result = _h.InvokeStatic(_h.Type("DocfxWorkPackets"), "Advance", context, Ledger)!;
            return (_h.Get<int>(result, "ExitCode"), _h.Get<JsonObject>(result, "Response"));
        }

        private object MakeItem((string Id, string Project, string Source, bool Changed, string Topology, int Lines) item)
        {
            var uid = item.Id[..item.Id.IndexOf('#')];
            var candidates = Activator.CreateInstance(typeof(List<>).MakeGenericType(_h.Type("ConsumerApiCandidateReport")))!;
            var result = _h.New(_itemType, item.Id, uid, $".docfx/api/types/{uid}.md", 1, 10, item.Changed, item.Source, "claim-1", "dependency-1", "recipe-1",
                item.Topology, true, new List<string> { "native", "docker" }, candidates, null, new HashSet<string>());
            _h.Set(result, "OwnerProjects", new[] { item.Project });
            _h.Set(result, "Code", string.Join('\n', Enumerable.Repeat("var x = 1;", item.Lines)));
            return result;
        }
    }

    private static List<JsonObject> Examples(JsonObject response) =>
        (response["packet"]?["examples"] as JsonArray)?.Select(e => e!.AsObject()).ToList() ?? [];

    private static List<string> Ids(JsonObject response) => Examples(response).Select(e => Text(e, "exampleId")).ToList();

    private static string Text(JsonNode node, string name) => node[name]!.GetValue<string>();

    private static bool Flag(JsonObject response, string name) => response[name]!.GetValue<bool>();

    private static int Number(JsonObject response, string name) => response["progress"]![name]!.GetValue<int>();

    private static JsonObject Verified(JsonObject example) => new()
    {
        ["exampleId"] = Text(example, "exampleId"),
        ["revision"] = Text(example, "revision"),
        ["documentedOperation"] = "Synthetic documented operation",
        ["consumerScenario"] = "Synthetic consumer scenario",
        ["authoritativeEvidence"] = "src/Synthetic.cs: deterministic double for queue mechanics",
        ["expectedObservation"] = "Synthetic expected observation",
        ["actualObservation"] = "Synthetic actual observation",
        ["executionCommand"] = "dotnet run synthetic.cs",
        ["disposition"] = "verified-behavior",
        ["transportStatus"] = new JsonObject { ["native"] = "Verified", ["docker"] = "Verified" }
    };

    private static JsonObject With(JsonObject review, string name, JsonNode? value)
    {
        review[name] = value;
        return review;
    }

    // Writes a new capture, because an attempt counts only with output that was captured for it.
    private static JsonObject Blocked(Queue queue, JsonObject example, string command)
    {
        Thread.Sleep(50);
        var capture = Path.Combine(queue.Root, $"capture-{Guid.NewGuid():N}.txt");
        File.WriteAllText(capture, "Synthetic output of " + command);
        return BlockedBy(example, new JsonObject
        {
            ["action"] = "Synthetic attempt to start the service",
            ["command"] = command,
            ["exitCode"] = 1,
            ["evidencePath"] = capture
        });
    }

    private static JsonObject BlockedBy(JsonObject example, JsonNode? attempt) =>
        With(With(With(Verified(example), "disposition", "unavailable-execution"), "unavailabilityReason", "Synthetic: the required service is not installed"), "recoveryAttempt", attempt);

    private static JsonObject Finding(JsonObject example, string status) =>
        With(With(Verified(example), "disposition", status == "open" ? "unresolved-finding" : "verified-behavior"), "findings",
            new JsonArray(new JsonObject { ["id"] = "F-1", ["status"] = status, ["summary"] = "Synthetic finding" }));

    private static JsonObject[] VerifyAll(JsonObject response) => [.. Examples(response).Select(Verified)];

    private static void StartIsActionableAndCannotComplete(DocfxTestHost h, string root)
    {
        var queue = new Queue(h, root, "start");
        queue.Add("Demo.A", 3);
        var (exit, response) = queue.Next();
        h.Equal(0, exit, "a packet with outstanding work is a successful command");
        h.Equal("review", Text(response, "phase"), "outstanding work starts in the review phase");
        h.False(Flag(response, "stopAllowed"), "initialization is not a stopping point");
        h.False(Flag(response, "canClaimCompletion"), "zero findings before review does not permit completion");
        h.Equal(0, Number(response, "reviewed"), "nothing is reviewed yet");
        h.Equal(0, Number(response, "openFindings"), "no findings exist before review");
        h.Equal(3, Examples(response).Count, "the packet contains the next work");
        h.Contains("not a stopping point", Text(response, "nextAction"), "the next action says that work continues");
        h.Contains("--record-reviews", Text(response["commands"]!, "save"), "the save command is copy-ready");
        h.True(File.Exists(queue.Ledger), "the ledger is persisted before any review");
    }

    private static void PacketsAreBoundedAndGroupedByProject(DocfxTestHost h, string root)
    {
        var queue = new Queue(h, root, "bounds");
        queue.Add("Demo.A", 40, lines: 1);
        queue.Add("Demo.Changed", 2, changed: true);
        var first = queue.Next().Response;
        h.Equal("src/Demo.Changed/Demo.Changed.csproj", Text(first["packet"]!, "project"), "changed examples come first");
        h.Equal(2, Examples(first).Count, "a packet stays inside one owning project");
        h.Equal(42, Number(first, "examples"), "unchanged examples stay in scope");
        h.Equal(15, Examples(queue.Save(VerifyAll(first)).Response).Count, "small examples fill a packet up to the maximum");

        var heavy = new Queue(h, root, "heavy");
        heavy.Add("Demo.Heavy", 20, topology: "host", lines: 80);
        h.True(Examples(heavy.Next().Response).Count is >= 3 and <= 5, "large host examples make smaller packets");

        var huge = new Queue(h, root, "huge");
        huge.Add("Demo.Huge", 2, lines: 5000);
        h.Equal(1, Examples(huge.Next().Response).Count, "one oversized example still forms a packet");

        var forced = new Queue(h, root, "forced");
        forced.Add("Demo.Forced", 20, lines: 500);
        forced.SetOption("PacketSize", 7);
        h.Equal(7, Examples(forced.Next().Response).Count, "--packet-size sets the number of examples");
    }

    private static void UnfinishedPacketResumesAndFinishedPacketAdvances(DocfxTestHost h, string root)
    {
        var queue = new Queue(h, root, "resume");
        queue.Add("Demo.A", 12, lines: 1);
        queue.Add("Demo.B", 12, lines: 1);
        var first = queue.Next().Response;
        h.False(first["session"]!["resumed"]!.GetValue<bool>(), "the first call starts a session");

        var partial = queue.Save([.. Examples(first).Take(5).Select(Verified)]).Response;
        h.Equal(7, Examples(partial).Count, "the unfinished part of the packet comes back");
        h.Equal(1, partial["packet"]!["number"]!.GetValue<int>(), "the unfinished packet keeps its number");

        // An interrupted session has nothing but the ledger on disk.
        var resumed = queue.Next().Response;
        h.True(resumed["session"]!["resumed"]!.GetValue<bool>(), "an interrupted session resumes from the ledger");
        h.Equal(string.Join('|', Ids(partial)), string.Join('|', Ids(resumed)), "resuming continues the same packet");
        h.Equal(5, Number(resumed, "behaviorVerified"), "current evidence is kept and not re-reviewed");

        var next = queue.Save(VerifyAll(resumed)).Response;
        h.Equal("review", Text(next, "phase"), "one finished project does not finish the run");
        h.Equal(2, next["packet"]!["number"]!.GetValue<int>(), "the next packet is issued");
        h.Equal("src/Demo.B/Demo.B.csproj", Text(next["packet"]!, "project"), "the next project is exposed");
        h.Equal(0, Ids(next).Intersect(Ids(first)).Count(), "finished examples are not issued again");
        h.Equal(24, Number(next, "examples"), "the scope never shrinks");

        var done = queue.Save(VerifyAll(next)).Response;
        h.Equal("final-gate", Text(done, "phase"), "an empty queue leads to the final gate");
        h.False(Flag(done, "canClaimCompletion"), "an empty queue is not completion");
        h.False(Flag(done, "stopAllowed"), "an empty queue is not a stopping point");
        foreach (var flag in new[] { "--behavioral-ledger", "--build-api-model", "--validate-samples", "--verify-docfx-build" })
        {
            h.Contains(flag, Text(done["commands"]!, "finalGate"), "the final gate command keeps every gate");
        }
    }

    private static void StaleEvidenceReenters(DocfxTestHost h, string root)
    {
        var queue = new Queue(h, root, "stale");
        queue.Add("Demo.A", 4);
        h.Equal("final-gate", Text(queue.Save(VerifyAll(queue.Next().Response)).Response, "phase"), "all examples have current evidence");
        queue.Edit("Demo.A.Type002#1");
        var stale = queue.Next().Response;
        h.Equal("review", Text(stale, "phase"), "stale evidence reopens the queue");
        h.Equal("Demo.A.Type002#1", string.Join('|', Ids(stale)), "only the changed example re-enters");
        h.Equal(1, stale["staleEvidence"]!["count"]!.GetValue<int>(), "the stale example is reported");
        h.Contains("sourceSha256", Text(stale["staleEvidence"]!["examples"]![0]!, "changed"), "the reason is reported");
        h.Equal(3, Number(stale, "behaviorVerified"), "unaffected evidence is preserved");
    }

    private static void BlockedWorkDoesNotStopIndependentWork(DocfxTestHost h, string root)
    {
        var queue = new Queue(h, root, "blocked");
        queue.Add("Demo.A", 2);
        queue.Add("Demo.B", 2);
        var first = Examples(queue.Next().Response);
        var next = queue.Save(Blocked(queue, first[0], "start service"), Verified(first[1])).Response;
        h.Equal("review", Text(next, "phase"), "independent work continues past a blocker");
        h.Equal("Demo.B.Type000#1", Ids(next)[0], "the next project is issued");
        h.Equal(1, Number(next, "blocked"), "the blocker is counted separately");
        h.Equal(1, next["blocked"]!["count"]!.GetValue<int>(), "the blocker is reported with its reason");
        h.False(Flag(next, "stopAllowed"), "one blocker does not allow stopping");

        var retry = queue.Save(VerifyAll(next)).Response;
        h.Equal("retry-blocked", Text(retry, "phase"), "a blocker is tried again before it can be handed over");
        h.False(Flag(retry, "stopAllowed"), "a blocker that was tried once does not allow stopping");
        h.Equal("start service", Text(Examples(retry)[0]["attempts"]![0]!, "command"), "the earlier attempt is shown");
        var exhausted = queue.Save(Blocked(queue, Examples(retry)[0], "install service")).Response;
        h.Equal("blocked", Text(exhausted, "phase"), "only blockers with two different failed attempts remain");
        h.Equal(2, exhausted["blocked"]!["reasons"]![0]!["attempts"]!.AsArray().Count, "both attempts are reported");
        h.True(Flag(exhausted, "stopAllowed"), "a real blocker allows an incomplete handoff");
        h.False(Flag(exhausted, "canClaimCompletion"), "a blocker never permits a completion claim");
        h.Contains("Run commands.finalGate", Text(exhausted, "nextAction"), "a handoff still needs the final gate");

        queue.SetOption("RetryBlocked", true);
        var explicitRetry = queue.Next().Response;
        h.Equal("retry-blocked", Text(explicitRetry, "phase"), "--retry-blocked reopens blocked work");
        queue.SetOption("RetryBlocked", false);
        h.Equal("final-gate", Text(queue.Save(VerifyAll(explicitRetry)).Response, "phase"), "a resolved blocker completes the queue");

        // Missing evidence must not be disguised as a blocker.
        var missing = new Queue(h, root, "missing");
        missing.Add("Demo.A", 1);
        var example = Examples(missing.Next().Response)[0];
        var unexecuted = missing.Save(With(Verified(example), "transportStatus", new JsonObject { ["native"] = "Verified", ["docker"] = "Unverified" })).Response;
        h.Equal("review", Text(unexecuted, "phase"), "an unverified transport is still active work");
        h.Equal(1, Number(unexecuted, "evidenceMissing"), "an unverified transport counts as missing evidence");
        h.Equal(0, Number(unexecuted, "blocked"), "an unverified transport is not a blocker");
    }

    private static void RepeatedBlockersNeverAllowStopping(DocfxTestHost h, string root)
    {
        var queue = new Queue(h, root, "repeated");
        queue.Add("Demo.A", 1);
        var example = Examples(queue.Next().Response)[0];

        void Refused(JsonObject review, string expected, string context)
        {
            var (exit, response) = queue.Save(review);
            h.Equal(1, exit, context + " is refused");
            h.Contains(expected, Text(response["saved"]![0]!, "detail"), context + " explains why");
            h.False(Flag(response, "stopAllowed"), context + " does not allow stopping");
        }

        JsonObject Changed(string name, JsonNode? value)
        {
            var review = Blocked(queue, example, "start service");
            review["recoveryAttempt"]!.AsObject()[name] = value;
            return review;
        }

        Refused(BlockedBy(example, null), "needs a 'recoveryAttempt'", "a blocker without an attempt");
        Refused(Changed("action", "tried"), "needs an 'action'", "a vague action");
        Refused(Changed("command", " "), "needs an 'action'", "a missing command");
        Refused(Changed("exitCode", 0), "failing exit code", "a successful attempt");
        Refused(Changed("exitCode", "1"), "failing exit code", "a textual exit code");
        Refused(Changed("evidencePath", "absent.txt"), "captured output", "a missing capture");
        Refused(Changed("note", "x"), "Unknown 'recoveryAttempt' field", "an unknown attempt field");
        Refused(With(Verified(example), "recoveryAttempt", new JsonObject()), "only for unavailable-execution", "an attempt on a verified example");
        var old = Blocked(queue, example, "start service");
        File.SetLastWriteTimeUtc(Text(old["recoveryAttempt"]!, "evidencePath"), DateTime.UtcNow.AddHours(-1));
        Refused(old, "is older than", "a capture from before the session");

        var first = Blocked(queue, example, "start service");
        var capture = Text(first["recoveryAttempt"]!, "evidencePath");
        h.Equal("retry-blocked", Text(queue.Save(first).Response, "phase"), "one attempt is not enough");
        for (var i = 0; i < 5; i++)
        {
            Refused(first, "already recorded", "sending the same review again");
            Refused(Blocked(queue, example, "START   service"), "already recorded", "sending the same command again");
        }

        var recycled = Blocked(queue, example, "install service");
        recycled["recoveryAttempt"]!["evidencePath"] = capture;
        Refused(recycled, "is older than", "reusing the capture of an earlier attempt");
        h.Equal("retry-blocked", Text(queue.Next().Response, "phase"), "the example stays in the queue");
        h.Equal("blocked", Text(queue.Save(Blocked(queue, example, "install service")).Response, "phase"), "a second, different attempt counts");

        // An attempt counts only while its captured output is intact.
        File.AppendAllText(capture, "changed");
        h.Equal("retry-blocked", Text(queue.Next().Response, "phase"), "an altered capture no longer counts");
        File.Delete(capture);
        h.False(Flag(queue.Next().Response, "stopAllowed"), "a deleted capture no longer counts");

        // A changed example starts over, because the old attempts belong to the old code.
        h.Equal("blocked", Text(queue.Save(Blocked(queue, example, "start service")).Response, "phase"), "a new attempt replaces the lost one");
        queue.Edit("Demo.A.Type000#1");
        var restarted = queue.Next().Response;
        h.Equal("review", Text(restarted, "phase"), "a changed example is reviewed again");
        h.True(Examples(restarted)[0]["attempts"] is null, "old attempts do not carry over");
    }

    private static void ReportsNameTheNextStep(DocfxTestHost h, string root)
    {
        (string State, bool StopAllowed, string? Command) Describe(string exitCode, Action<object> configure, params string[] errors)
        {
            var options = h.New(h.Type("Options"));
            h.Set(options, "Operation", "repair-csrun");
            h.Set(options, "BehavioralLedgerPath", "session/ledger.json");
            var report = h.New(h.Type("Report"));
            h.Set(report, "RepoRoot", root);
            var list = (IList)h.GetObj(report, "Errors")!;
            foreach (var error in errors)
            {
                list.Add(h.New(h.Type("Diagnostic"), error, "page.md", null, "synthetic", null, null));
            }

            configure(report);
            var next = h.InvokeStatic(h.Type("DocfxNextAction"), "Describe", options, report, Enum.Parse(h.Type("ExitCode"), exitCode))!;
            return (h.Get<string>(next, "State"), h.Get<bool>(next, "StopAllowed"), h.GetObj(next, "Command") as string);
        }

        void Summary(object report, string name, object value) => h.Set(h.GetObj(report, "Summary")!, name, value);

        var stale = Describe("ValidationFailed", r => Summary(r, "BehavioralEvidenceStale", 1), "BEHAVIORAL_EVIDENCE_STALE");
        h.Equal("work-remaining", stale.State, "stale evidence at the final gate is work");
        h.Contains("session/ledger.json --next-packet", stale.Command!, "the next step keeps the same ledger");

        var unverified = Describe("ValidationFailed", r => Summary(r, "BehavioralEvidenceMissing", 1), "BEHAVIORAL_TRANSPORT_UNVERIFIED");
        h.Equal("work-remaining", unverified.State, "an unverified transport at the final gate is work");

        foreach (var exitCode in new[] { "ValidationFailed", "SampleCompilationFailed" })
        {
            var failed = Describe(exitCode, _ => { }, "SAMPLE_COMPILE_FAILED");
            h.Equal("repair-diagnostics", failed.State, "a failed final gate is repair work");
            h.False(failed.StopAllowed, "a failed final gate is not a stopping point");
            h.Contains("--next-packet", failed.Command!, "fixed examples go back through the queue");
        }

        var early = Describe("BuildFailed", _ => { });
        h.Equal("repair-diagnostics", early.State, "an early stop still has a next step");
        h.Contains("--next-packet", early.Command!, "an early stop names its command");
        h.Equal<string?>(null, Describe("RepoRootMissing", r => h.Set(r, "RepoRoot", string.Empty)).Command, "an invalid root has no command to run");

        var blocked = Describe("ValidationFailed", r => Summary(r, "BehavioralEvidenceMissing", 1), "BEHAVIORAL_EVIDENCE_UNAVAILABLE");
        h.Equal("blocked", blocked.State, "only blocked examples are left");
        h.False(blocked.StopAllowed, "only the queue decides whether blockers may be reported");
        h.Contains("--next-packet", blocked.Command!, "the queue checks the attempts");
        h.Equal("repair-diagnostics", Describe("ValidationFailed", r => Summary(r, "BehavioralEvidenceMissing", 1), "BEHAVIORAL_EVIDENCE_UNAVAILABLE", "SAMPLE_COMPILE_FAILED").State,
            "a blocker does not hide other repairs");
        h.Equal("work-remaining", Describe("ValidationFailed", r => Summary(r, "BehavioralEvidenceMissing", 2), "BEHAVIORAL_EVIDENCE_UNAVAILABLE", "BEHAVIORAL_EVIDENCE_MISSING").State,
            "a blocker does not hide other reviews");

        var gates = Describe("Success", _ => { });
        h.Equal("final-gate", gates.State, "missing gates are the next step");
        h.Contains("--verify-docfx-build", gates.Command!, "the final gate runs every check");
        var done = Describe("Success", r => Summary(r, "CanClaimCompletion", true));
        h.Equal("complete", done.State, "only the completion flag ends the work");
        h.True(done.StopAllowed, "completed work may stop");
    }

    private static void FindingsCannotBeDropped(DocfxTestHost h, string root)
    {
        var queue = new Queue(h, root, "findings");
        queue.Add("Demo.A", 2);
        var examples = Examples(queue.Next().Response);
        var repair = queue.Save(Finding(examples[0], "open"), Verified(examples[1])).Response;
        h.Equal("repair-findings", Text(repair, "phase"), "open findings are the next work");
        var again = queue.Save(With(Verified(Examples(repair)[0]), "findings", new JsonArray())).Response;
        h.Equal("repair-findings", Text(again, "phase"), "omitting a finding does not close it");
        var closed = queue.Save(Finding(Examples(again)[0], "repaired")).Response;
        h.Equal("final-gate", Text(closed, "phase"), "a repaired finding leaves the queue");
        h.Equal(1, Number(closed, "repaired"), "the repair is counted");

        var removed = new Queue(h, root, "removed");
        removed.Add("Demo.A", 2);
        examples = Examples(removed.Next().Response);
        removed.Save(Finding(examples[0], "open"), Verified(examples[1]));
        removed.Items.RemoveAt(0);
        h.Equal("ledger-issues", Text(removed.Next().Response, "phase"), "removing an example does not close its finding");
        var settled = removed.Save(new JsonObject
        {
            ["exampleId"] = "Demo.A.Type000#1",
            ["findings"] = new JsonArray(new JsonObject { ["id"] = "F-1", ["status"] = "inapplicable", ["summary"] = "The example was removed" })
        }).Response;
        h.Equal("final-gate", Text(settled, "phase"), "a settled finding releases the removed example");
    }

    private static void InvalidReviewsAreRejected(DocfxTestHost h, string root)
    {
        var queue = new Queue(h, root, "invalid");
        queue.Add("Demo.A", 3);
        var examples = Examples(queue.Next().Response);

        void Rejected(JsonObject review, string expected, string context)
        {
            var (exit, response) = queue.Save(review);
            h.Equal(1, exit, context + " exits 1");
            h.False(response["saved"]![0]!["saved"]!.GetValue<bool>(), context + " is not saved");
            h.Contains(expected, Text(response["saved"]![0]!, "detail"), context + " explains why");
            h.Equal(3, Number(response, "unreviewed"), context + " leaves the example unreviewed");
        }

        Rejected(With(Verified(examples[0]), "revision", "0000000000000000"), "changed after this revision", "an outdated revision");
        Rejected(With(Verified(examples[0]), "revision", null), "'revision' is missing", "a missing revision");
        Rejected(With(Verified(examples[0]), "exampleId", "Demo.Other#1"), "not in the active scope", "an unknown example");
        Rejected(With(Verified(examples[0]), "disposition", "unreviewed"), "'disposition' must be", "an unreviewed disposition");
        Rejected(With(Verified(examples[0]), "observed", "typo"), "Unknown field", "an unknown field");
        Rejected(With(Verified(examples[0]), "expectedObservation", 42), "must be text", "a non-text field");
        Rejected(With(Verified(examples[0]), "transportStatus", new JsonObject { ["wsl"] = "Verified" }), "'transportStatus' may only", "an unknown transport");
        Rejected(With(Verified(examples[0]), "findings", "none"), "'findings' must be", "malformed findings");
        Rejected(With(BlockedBy(examples[0], null), "unavailabilityReason", null), "needs a concrete", "a blocker without a reason");

        var mixed = queue.Save(Verified(examples[0]), With(Verified(examples[1]), "revision", "bad"), Verified(examples[0]));
        h.Equal(1, mixed.ExitCode, "a partly rejected file exits 1");
        h.Equal(1, Number(mixed.Response, "behaviorVerified"), "valid reviews in the same file are saved");
        var before = File.ReadAllText(queue.Ledger);
        foreach (var text in new[] { "not json", "{}", "{\"reviews\":[]}", "{\"reviews\":[{}]}" })
        {
            var (exit, response) = queue.SaveText(text);
            h.Equal(1, exit, "a malformed review file exits 1");
            h.Equal("command-error", Text(response, "phase"), "a malformed review file is a command error");
        }

        h.Equal("command-error", Text(queue.Advance(Path.Combine(queue.Root, "absent.json")).Response, "phase"), "a missing review file is a command error");
        h.Equal(before, File.ReadAllText(queue.Ledger), "a malformed review file changes nothing");
    }

    private static void UnusableLedgersAreNeverOverwritten(DocfxTestHost h, string root)
    {
        foreach (var content in new[] { "{ broken", "[]", "{\"schemaVersion\":1}", "{\"schemaVersion\":2,\"examples\":[]}", "{\"schemaVersion\":1.5,\"examples\":[]}" })
        {
            var queue = new Queue(h, root, "ledger-" + content.Length);
            queue.Add("Demo.A", 1);
            Directory.CreateDirectory(Path.GetDirectoryName(queue.Ledger)!);
            File.WriteAllText(queue.Ledger, content);
            var (exit, response) = queue.Next();
            h.Equal(1, exit, "an unusable ledger exits 1");
            h.Equal("command-error", Text(response, "phase"), "an unusable ledger is a command error");
            h.Equal(content, File.ReadAllText(queue.Ledger), "an unusable ledger is left unchanged");
        }

        var other = new Queue(h, root, "ledger-operation");
        other.Add("Demo.A", 1);
        other.Save(VerifyAll(other.Next().Response));
        var recorded = File.ReadAllText(other.Ledger);
        other.Operation = "repair";
        h.Equal("command-error", Text(other.Next().Response, "phase"), "a ledger of another operation is refused");
        h.Equal(recorded, File.ReadAllText(other.Ledger), "a ledger of another operation is left unchanged");
    }

    private static void DiagnosticsComeBeforeTheFinalGate(DocfxTestHost h, string root)
    {
        var queue = new Queue(h, root, "diagnostics");
        queue.Add("Demo.A", 1);
        queue.Diagnostics.AddRange(Enumerable.Repeat("SYNTHETIC_ERROR", 30));
        var first = queue.Next().Response;
        h.Equal("review", Text(first, "phase"), "diagnostics do not hide review work");
        h.Equal(30, first["diagnostics"]!["count"]!.GetValue<int>(), "all diagnostics are counted");
        h.Equal(10, first["diagnostics"]!["first"]!.AsArray().Count, "the listed diagnostics are bounded");
        var repair = queue.Save(VerifyAll(first)).Response;
        h.Equal("repair-diagnostics", Text(repair, "phase"), "remaining diagnostics are the next work");
        h.False(Flag(repair, "stopAllowed"), "diagnostics are not a stopping point");
        queue.Diagnostics.Clear();
        h.Equal("final-gate", Text(queue.Next().Response, "phase"), "the final gate follows clean diagnostics");
    }

    private static void LargeInventoryDrainsCompletely(DocfxTestHost h, string root)
    {
        var queue = new Queue(h, root, "large");
        for (var project = 0; project < 42; project++)
        {
            queue.Add($"Demo.P{project:00}", project < 24 ? 14 : 13, changed: project == 41, topology: project % 9 == 0 ? "host" : "standalone-console", lines: 5 + project);
        }

        h.Equal(570, queue.Items.Count, "the synthetic inventory matches a large repository");
        var elapsed = Stopwatch.StartNew();
        var issued = new HashSet<string>(StringComparer.Ordinal);
        var response = queue.Next().Response;
        h.Equal("src/Demo.P41/Demo.P41.csproj", Text(response["packet"]!, "project"), "changed work starts a large run");
        var packets = 0;
        while (Text(response, "phase") == "review")
        {
            packets++;
            var examples = Examples(response);
            h.True(examples.Count is >= 1 and <= 15, "every packet stays bounded");
            h.Equal(1, examples.Select(e => Text(e, "exampleId").Split(".Type")[0]).Distinct().Count(), "every packet stays in one project");
            h.True(examples.All(e => issued.Add(Text(e, "exampleId"))), "no finished example is issued again");
            h.Equal(570, Number(response, "examples"), "the repository-wide scope stays intact");
            h.Equal(570 - issued.Count + examples.Count, Number(response, "unreviewed"), "remaining work is exact");
            h.False(Flag(response, "stopAllowed"), "no packet is a stopping point");
            h.True(((string)h.InvokeStatic(h.Type("DocfxWorkPackets"), "Serialize", response)!).Length < 32_000, "every packet response stays small");
            response = queue.Save(VerifyAll(response)).Response;
        }

        h.Equal(570, issued.Count, "every example was issued exactly once");
        h.Equal("final-gate", Text(response, "phase"), "the drained queue leads to the final gate");
        h.Equal(570, Number(response, "behaviorVerified"), "the synthetic dispositions are all recorded");
        h.True(packets is >= 42 and <= 130, $"the packet count is reasonable ({packets})");
        h.True(elapsed.Elapsed < TimeSpan.FromMinutes(2), $"draining stays fast ({elapsed.Elapsed})");
    }

    private static void AutoLedgerPathsAreScopeSpecific(DocfxTestHost h, string root)
    {
        string Resolve(string operation, bool changedOnly, bool bot)
        {
            var options = h.New(h.Type("Options"));
            h.Set(options, "Operation", operation);
            h.Set(options, "ChangedOnly", changedOnly);
            return (string)h.InvokeStatic(h.Type("DocfxWorkPackets"), "ResolveAutoLedgerPath", options, root, Path.Combine(root, "docfx.json"),
                ScopeTarget.Call(h, "ToBehavioralLedgerScope", h.New(ScopeTarget.Model(h, "ScopePlan"))), bot)!;
        }

        var repository = Resolve("repair", false, true);
        h.Equal(repository, Resolve("repair", false, true), "the same scope resolves to the same ledger");
        h.True(repository != Resolve("repair-csrun", false, true), "operations do not share a ledger");
        h.True(repository != Resolve("repair", true, true), "scopes do not share a ledger");
        h.True(repository.StartsWith(Path.Combine(root, ".bot", "dotnet-docfx-digest"), StringComparison.Ordinal), "an ignored .bot directory is used");
        var temp = Resolve("repair", false, false);
        h.True(temp.StartsWith(Path.Combine(Path.GetTempPath(), "dotnet-docfx-digest", Path.GetFileName(root) + "-"), StringComparison.OrdinalIgnoreCase),
            "otherwise the ledger lives in a repository-specific temp directory");
    }

    private static void ProgressIsAppendOnlyAndHeartbeats(DocfxTestHost h)
    {
        var writer = new StringWriter();
        var progress = h.New(h.Type("DocfxWorkProgress"), "repair", "repository", false, writer, TimeSpan.FromMilliseconds(50));
        var deadline = Stopwatch.StartNew();
        while (deadline.Elapsed < TimeSpan.FromSeconds(10))
        {
            lock (writer)
            {
                if (writer.ToString().Contains("[HEARTBEAT]", StringComparison.Ordinal))
                {
                    break;
                }
            }

            Thread.Sleep(20);
        }

        h.InvokeInstance(progress, "Complete", "done");
        h.InvokeInstance(progress, "Fail", "a second terminal line must be ignored");
        ((IDisposable)progress).Dispose();
        string text;
        lock (writer)
        {
            text = writer.ToString();
        }

        foreach (var marker in new[] { "[START]", "[HEARTBEAT]", "[COMPLETE]" })
        {
            h.Contains(marker, text, "progress lines");
        }

        h.False(text.Contains("[FAILED]", StringComparison.Ordinal), "only one terminal line is written");
        h.False(text.Replace("\r\n", "\n").Contains('\r') || text.Contains('\u001b'), "progress is plain append-only text");

        var quiet = new StringWriter();
        var quietProgress = h.New(h.Type("DocfxWorkProgress"), "repair", "repository", true, quiet, TimeSpan.FromMilliseconds(5));
        h.InvokeInstance(quietProgress, "Report", "working");
        ((IDisposable)quietProgress).Dispose();
        h.Equal(1, quiet.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Length, "--quiet keeps only the terminal line");
        h.Contains("[FAILED]", quiet.ToString(), "an unfinished command reports failure");
    }

    private static void CommandLineContract(DocfxTestHost h)
    {
        var tryParse = h.Type("DocfxCliOptions").GetMethod("TryParse", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public)!;

        (bool Ok, object Options, string Error) Parse(params string[] args)
        {
            var values = new object?[tryParse.GetParameters().Length];
            values[0] = args;
            var ok = (bool)tryParse.Invoke(null, values)!;
            return (ok, values[1]!, values[2] as string ?? string.Empty);
        }

        var parsed = Parse("--next-packet", "--packet-size", "7");
        h.True(parsed.Ok, "--next-packet parses: " + parsed.Error);
        h.Equal("repair", h.Get<string>(parsed.Options, "Operation"), "the work queue defaults to repair");
        h.True(h.Get<bool>(parsed.Options, "Json"), "the work queue always prints JSON");
        h.True(Parse("--operation", "audit", "--record-reviews", "r.json").Ok, "audits use the same queue");
        h.True(Parse("--operation", "repair", "--consumer-apis", "Demo.Type#1").Ok, "the consumer APIs of one example can be listed");
        foreach (var rejected in new[]
                 {
                     new[] { "--next-packet", "--operation", "validate" },
                     ["--next-packet", "--packet-size", "0"],
                     ["--next-packet", "--packet-size", "16"],
                     ["--next-packet", "--validate-samples"],
                     ["--next-packet", "--verify-docfx-build"],
                     ["--next-packet", "--dry-run"],
                     ["--next-packet", "--init-behavioral-ledger", "l.json"],
                     ["--retry-blocked"],
                     ["--consumer-apis"],
                     ["--consumer-apis", "Demo.Type#1", "--next-packet"],
                     ["--consumer-apis", "Demo.Type#1", "--operation", "validate"],
                     ["--record-reviews"]
                 })
        {
            h.False(Parse(rejected).Ok, "rejects " + string.Join(' ', rejected));
        }
    }
}
