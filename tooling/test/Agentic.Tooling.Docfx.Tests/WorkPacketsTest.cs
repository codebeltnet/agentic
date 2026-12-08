using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Agentic.Tooling.Execution;
using Codebelt.Extensions.Xunit;
using Xunit;

namespace Agentic.Tooling.Docfx.Tests;

/// <summary>
/// Drives the work queue in-process over a synthetic inventory. Every disposition written here is a
/// deterministic double that exercises queue mechanics; none is evidence that an example was verified.
/// </summary>
public sealed class WorkPacketsTest(ITestOutputHelper output) : Test(output)
{
    private readonly TempDirectory _temp = new();

    protected override void OnDisposeManagedResources()
    {
        _temp.Dispose();
        base.OnDisposeManagedResources();
    }

    private sealed class Queue
    {
        private readonly Action<Options>? _configureOptions;
        private readonly List<Action<Options>> _optionMutators = [];

        public Queue(string root, string name)
        {
            Root = Path.Combine(root, name);
            Directory.CreateDirectory(Root);
            _configureOptions = null;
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

        public void Configure(Action<Options> mutator) => _optionMutators.Add(mutator);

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
            var context = CreateContext(reviewPath);
            var result = DocfxWorkPackets.Advance(context, Ledger);
            return (result.ExitCode, result.Response);
        }

        public (Summary Summary, NextActionReport? NextAction) EvaluateFullVerification(params string[] extraDiagnosticCodes)
        {
            var context = CreateContext(null);
            var options = context.Options;
            options.BehavioralLedgerPath = Ledger;
            options.BuildApiModel = true;
            options.ValidateSamples = true;
            options.VerifyDocfxBuild = true;

            var report = new Report { RepoRoot = Root };
            DocfxBehavioralLedger.Reconcile(Ledger, options, Root, context.DocfxPath, context.Scope, context.Inventory, report);
            foreach (var code in extraDiagnosticCodes)
            {
                report.Errors.Add(new Diagnostic(code, "page.md", null, "synthetic final verification diagnostic", null, null));
            }

            var exitCode = report.Errors.Count == 0 ? ExitCode.Success : ExitCode.ValidationFailed;
            DocfxCompletionEvaluator.Evaluate(options, report, exitCode);
            var nextAction = DocfxNextAction.Describe(options, report, exitCode);
            return (report.Summary, nextAction);
        }

        private WorkPacketContext CreateContext(string? reviewPath)
        {
            var options = new Options
            {
                Operation = Operation,
                OperationExplicitlySpecified = true,
                RecordReviewsPath = reviewPath
            };
            _configureOptions?.Invoke(options);
            foreach (var mutator in _optionMutators)
            {
                mutator(options);
            }

            return new WorkPacketContext
            {
                Options = options,
                RepoRoot = Root,
                DocfxPath = Path.Combine(Root, ".docfx", "docfx.json"),
                Scope = DocfxScopeResolver.ToBehavioralLedgerScope(new ScopePlan()),
                Inventory = [.. Items.Select(MakeItem)],
                EvaluateCandidates = item => item,
                Diagnostics = [.. Diagnostics.Select(code => new Diagnostic(code, "page.md", null, "synthetic diagnostic", null, null))],
                LedgerJsonOptions = new JsonSerializerOptions
                {
                    WriteIndented = true,
                    PropertyNamingPolicy = JsonNamingPolicy.CamelCase
                }
            };
        }

        private static BehavioralInventoryItem MakeItem((string Id, string Project, string Source, bool Changed, string Topology, int Lines) item)
        {
            var uid = item.Id[..item.Id.IndexOf('#')];
            return new BehavioralInventoryItem(
                item.Id,
                uid,
                $".docfx/api/types/{uid}.md",
                1,
                10,
                item.Changed,
                item.Source,
                "claim-1",
                "dependency-1",
                "recipe-1",
                item.Topology,
                true,
                ["native", "docker"],
                [],
                null,
                [])
            {
                OwnerProjects = [item.Project],
                Code = string.Join('\n', Enumerable.Repeat("var x = 1;", item.Lines))
            };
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

    private static JsonObject Blocked(Queue queue, JsonObject example, string command)
    {
        var capture = Path.Combine(queue.Root, $"capture-{Guid.NewGuid():N}.txt");
        File.WriteAllText(capture, "Synthetic output of " + command);
        File.SetLastWriteTimeUtc(capture, DateTime.UtcNow);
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

    [Fact]
    public void Advance_ShouldStartActionableAndForbidStopping()
    {
        var queue = new Queue(_temp.Path, "start");
        queue.Add("Demo.A", 3);

        var (exit, response) = queue.Next();

        Assert.Equal(0, exit);
        Assert.Equal("review", Text(response, "phase"));
        Assert.False(Flag(response, "stopAllowed"));
        Assert.False(Flag(response, "canClaimCompletion"));
        Assert.Equal(0, Number(response, "reviewed"));
        Assert.Equal(0, Number(response, "openFindings"));
        Assert.Equal(3, Examples(response).Count);
        Assert.Contains("not a stopping point", Text(response, "nextAction"), StringComparison.Ordinal);
        Assert.Contains("--record-reviews", Text(response["commands"]!, "save"), StringComparison.Ordinal);
        Assert.True(File.Exists(queue.Ledger));
    }

    [Fact]
    public void Advance_ShouldBoundPacketsAndGroupByProject()
    {
        var queue = new Queue(_temp.Path, "bounds");
        queue.Add("Demo.A", 40, lines: 1);
        queue.Add("Demo.Changed", 2, changed: true);
        var first = queue.Next().Response;
        Assert.Equal("src/Demo.Changed/Demo.Changed.csproj", Text(first["packet"]!, "project"));
        Assert.Equal(2, Examples(first).Count);
        Assert.Equal(42, Number(first, "examples"));
        Assert.Equal(15, Examples(queue.Save(VerifyAll(first)).Response).Count);

        var heavy = new Queue(_temp.Path, "heavy");
        heavy.Add("Demo.Heavy", 20, topology: "host", lines: 80);
        Assert.InRange(Examples(heavy.Next().Response).Count, 3, 5);

        var huge = new Queue(_temp.Path, "huge");
        huge.Add("Demo.Huge", 2, lines: 5000);
        Assert.Single(Examples(huge.Next().Response));

        var forced = new Queue(_temp.Path, "forced");
        forced.Add("Demo.Forced", 20, lines: 500);
        forced.Configure(o => o.PacketSize = 7);
        Assert.Equal(7, Examples(forced.Next().Response).Count);
    }

    [Fact]
    public void Advance_ShouldResumeUnfinishedPacketAndAdvanceFinishedPacket()
    {
        var queue = new Queue(_temp.Path, "resume");
        queue.Add("Demo.A", 12, lines: 1);
        queue.Add("Demo.B", 12, lines: 1);
        var first = queue.Next().Response;
        Assert.False(first["session"]!["resumed"]!.GetValue<bool>());

        var partial = queue.Save([.. Examples(first).Take(5).Select(Verified)]).Response;
        Assert.Equal(7, Examples(partial).Count);
        Assert.Equal(1, partial["packet"]!["number"]!.GetValue<int>());

        var resumed = queue.Next().Response;
        Assert.True(resumed["session"]!["resumed"]!.GetValue<bool>());
        Assert.Equal(Ids(partial), Ids(resumed));
        Assert.Equal(5, Number(resumed, "behaviorVerified"));

        var next = queue.Save(VerifyAll(resumed)).Response;
        Assert.Equal("review", Text(next, "phase"));
        Assert.Equal(2, next["packet"]!["number"]!.GetValue<int>());
        Assert.Equal("src/Demo.B/Demo.B.csproj", Text(next["packet"]!, "project"));
        Assert.Empty(Ids(next).Intersect(Ids(first)));
        Assert.Equal(24, Number(next, "examples"));

        var done = queue.Save(VerifyAll(next)).Response;
        Assert.Equal("final-gate", Text(done, "phase"));
        Assert.False(Flag(done, "canClaimCompletion"));
        Assert.False(Flag(done, "stopAllowed"));
        foreach (var flag in new[] { "--behavioral-ledger", "--build-api-model", "--validate-samples", "--verify-docfx-build" })
        {
            Assert.Contains(flag, Text(done["commands"]!, "finalGate"), StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Advance_ShouldReenterOnlyStaleEvidence()
    {
        var queue = new Queue(_temp.Path, "stale");
        queue.Add("Demo.A", 4);
        Assert.Equal("final-gate", Text(queue.Save(VerifyAll(queue.Next().Response)).Response, "phase"));

        queue.Edit("Demo.A.Type002#1");
        var stale = queue.Next().Response;

        Assert.Equal("review", Text(stale, "phase"));
        Assert.Equal(["Demo.A.Type002#1"], Ids(stale));
        Assert.Equal(1, stale["staleEvidence"]!["count"]!.GetValue<int>());
        Assert.Contains("sourceSha256", Text(stale["staleEvidence"]!["examples"]![0]!, "changed"), StringComparison.Ordinal);
        Assert.Equal(3, Number(stale, "behaviorVerified"));
    }

    [Fact]
    public void Advance_ShouldContinueIndependentWorkPastBlockers()
    {
        var queue = new Queue(_temp.Path, "blocked");
        queue.Add("Demo.A", 2);
        queue.Add("Demo.B", 2);
        var first = Examples(queue.Next().Response);
        var next = queue.Save(Blocked(queue, first[0], "start service"), Verified(first[1])).Response;

        Assert.Equal("review", Text(next, "phase"));
        Assert.Equal("Demo.B.Type000#1", Ids(next)[0]);
        Assert.Equal(1, Number(next, "blocked"));
        Assert.Equal(1, next["blocked"]!["count"]!.GetValue<int>());
        Assert.False(Flag(next, "stopAllowed"));

        var retry = queue.Save(VerifyAll(next)).Response;
        Assert.Equal("retry-blocked", Text(retry, "phase"));
        Assert.False(Flag(retry, "stopAllowed"));
        Assert.Equal("start service", Text(Examples(retry)[0]["attempts"]![0]!, "command"));

        var exhausted = queue.Save(Blocked(queue, Examples(retry)[0], "install service")).Response;
        Assert.Equal("blocked", Text(exhausted, "phase"));
        Assert.Equal(2, exhausted["blocked"]!["reasons"]![0]!["attempts"]!.AsArray().Count);
        Assert.False(Flag(exhausted, "stopAllowed"));
        Assert.False(Flag(exhausted, "canClaimCompletion"));
        Assert.Contains("Run commands.finalGate", Text(exhausted, "nextAction"), StringComparison.Ordinal);

        queue.Configure(o => o.RetryBlocked = true);
        var explicitRetry = queue.Next().Response;
        Assert.Equal("retry-blocked", Text(explicitRetry, "phase"));
        queue.Configure(o => o.RetryBlocked = false);
        Assert.Equal("final-gate", Text(queue.Save(VerifyAll(explicitRetry)).Response, "phase"));

        var missing = new Queue(_temp.Path, "missing");
        missing.Add("Demo.A", 1);
        var example = Examples(missing.Next().Response)[0];
        var unexecuted = missing.Save(With(Verified(example), "transportStatus", new JsonObject { ["native"] = "Verified", ["docker"] = "Unverified" })).Response;
        Assert.Equal("review", Text(unexecuted, "phase"));
        Assert.Equal(1, Number(unexecuted, "evidenceMissing"));
        Assert.Equal(0, Number(unexecuted, "blocked"));
    }

    [Fact]
    public void Advance_ShouldRejectInvalidAndRepeatedRecoveryAttempts()
    {
        var queue = new Queue(_temp.Path, "repeated");
        queue.Add("Demo.A", 1);
        var example = Examples(queue.Next().Response)[0];

        void Refused(JsonObject review, string expected)
        {
            var (exit, response) = queue.Save(review);
            Assert.Equal(1, exit);
            Assert.Contains(expected, Text(response["saved"]![0]!, "detail"), StringComparison.Ordinal);
            Assert.False(Flag(response, "stopAllowed"));
        }

        JsonObject Changed(string name, JsonNode? value)
        {
            var review = Blocked(queue, example, "start service");
            review["recoveryAttempt"]!.AsObject()[name] = value;
            return review;
        }

        Refused(BlockedBy(example, null), "needs a 'recoveryAttempt'");
        Refused(Changed("action", "tried"), "needs an 'action'");
        Refused(Changed("command", " "), "needs an 'action'");
        Refused(Changed("exitCode", 0), "failing exit code");
        Refused(Changed("exitCode", "1"), "failing exit code");
        Refused(Changed("evidencePath", "absent.txt"), "captured output");
        Refused(Changed("note", "x"), "Unknown 'recoveryAttempt' field");
        Refused(With(Verified(example), "recoveryAttempt", new JsonObject()), "only for unavailable-execution");
        var old = Blocked(queue, example, "start service");
        File.SetLastWriteTimeUtc(Text(old["recoveryAttempt"]!, "evidencePath"), DateTime.UtcNow.AddHours(-1));
        Refused(old, "is older than");

        var first = Blocked(queue, example, "start service");
        var capture = Text(first["recoveryAttempt"]!, "evidencePath");
        var captureTime = File.GetLastWriteTimeUtc(capture);
        SpinWait.SpinUntil(() => DateTime.UtcNow > captureTime, millisecondsTimeout: 100);
        Assert.Equal("retry-blocked", Text(queue.Save(first).Response, "phase"));
        for (var i = 0; i < 5; i++)
        {
            Refused(first, "already recorded");
            Refused(Blocked(queue, example, "START   service"), "already recorded");
        }

        var recycled = Blocked(queue, example, "install service");
        recycled["recoveryAttempt"]!["evidencePath"] = capture;
        Refused(recycled, "is older than");
        Assert.Equal("retry-blocked", Text(queue.Next().Response, "phase"));
        Assert.Equal("blocked", Text(queue.Save(Blocked(queue, example, "install service")).Response, "phase"));

        File.AppendAllText(capture, "changed");
        Assert.Equal("retry-blocked", Text(queue.Next().Response, "phase"));
        File.Delete(capture);
        Assert.False(Flag(queue.Next().Response, "stopAllowed"));

        Assert.Equal("blocked", Text(queue.Save(Blocked(queue, example, "start service")).Response, "phase"));
        queue.Edit("Demo.A.Type000#1");
        var restarted = queue.Next().Response;
        Assert.Equal("review", Text(restarted, "phase"));
        Assert.Null(Examples(restarted)[0]["attempts"]);
    }

    [Fact]
    public void NextAction_ShouldNameTheNextStepForEveryOutcome()
    {
        NextActionReport Describe(ExitCode exitCode, Action<Report> configure, params string[] errors)
        {
            var options = new Options
            {
                Operation = "repair-csrun",
                BehavioralLedgerPath = "session/ledger.json"
            };
            var report = new Report { RepoRoot = _temp.Path };
            foreach (var error in errors)
            {
                report.Errors.Add(new Diagnostic(error, "page.md", null, "synthetic", null, null));
            }

            configure(report);
            return DocfxNextAction.Describe(options, report, exitCode)!;
        }

        var stale = Describe(ExitCode.ValidationFailed, r => r.Summary.BehavioralEvidenceStale = 1, "BEHAVIORAL_EVIDENCE_STALE");
        Assert.Equal("work-remaining", stale.State);
        Assert.Contains("session/ledger.json --next-packet", stale.Command!, StringComparison.Ordinal);

        var unverified = Describe(ExitCode.ValidationFailed, r => r.Summary.BehavioralEvidenceMissing = 1, "BEHAVIORAL_TRANSPORT_UNVERIFIED");
        Assert.Equal("work-remaining", unverified.State);

        foreach (var exitCode in new[] { ExitCode.ValidationFailed, ExitCode.SampleCompilationFailed })
        {
            var failed = Describe(exitCode, _ => { }, "SAMPLE_COMPILE_FAILED");
            Assert.Equal("repair-diagnostics", failed.State);
            Assert.False(failed.StopAllowed);
            Assert.Contains("--next-packet", failed.Command!, StringComparison.Ordinal);
        }

        var early = Describe(ExitCode.BuildFailed, _ => { });
        Assert.Equal("repair-diagnostics", early.State);
        Assert.Contains("--next-packet", early.Command!, StringComparison.Ordinal);
        Assert.Null(Describe(ExitCode.RepoRootMissing, r => r.RepoRoot = string.Empty).Command);

        var blocked = Describe(ExitCode.ValidationFailed, r => r.Summary.BehavioralEvidenceMissing = 1, "BEHAVIORAL_EVIDENCE_UNAVAILABLE");
        Assert.Equal("blocked", blocked.State);
        Assert.False(blocked.StopAllowed);
        Assert.Contains("--next-packet", blocked.Command!, StringComparison.Ordinal);

        var terminalBlocker = Describe(ExitCode.ValidationFailed, r =>
        {
            r.Summary.BehavioralEvidenceMissing = 1;
            r.Summary.FullVerificationRan = true;
            r.BehavioralBlockersExhausted = true;
        }, "BEHAVIORAL_EVIDENCE_UNAVAILABLE");
        Assert.True(terminalBlocker.StopAllowed);
        Assert.Null(terminalBlocker.Command);

        Assert.Equal("repair-diagnostics", Describe(ExitCode.ValidationFailed, r => r.Summary.BehavioralEvidenceMissing = 1, "BEHAVIORAL_EVIDENCE_UNAVAILABLE", "SAMPLE_COMPILE_FAILED").State);
        Assert.Equal("work-remaining", Describe(ExitCode.ValidationFailed, r => r.Summary.BehavioralEvidenceMissing = 2, "BEHAVIORAL_EVIDENCE_UNAVAILABLE", "BEHAVIORAL_EVIDENCE_MISSING").State);

        var gates = Describe(ExitCode.Success, _ => { });
        Assert.Equal("final-gate", gates.State);
        Assert.Contains("--verify-docfx-build", gates.Command!, StringComparison.Ordinal);

        var done = Describe(ExitCode.Success, r => r.Summary.CanClaimCompletion = true);
        Assert.Equal("complete", done.State);
        Assert.True(done.StopAllowed);
    }

    [Fact]
    public void Advance_ShouldPreventDroppingOrOrphaningFindings()
    {
        var queue = new Queue(_temp.Path, "findings");
        queue.Add("Demo.A", 2);
        var examples = Examples(queue.Next().Response);
        var repair = queue.Save(Finding(examples[0], "open"), Verified(examples[1])).Response;
        Assert.Equal("repair-findings", Text(repair, "phase"));
        var again = queue.Save(With(Verified(Examples(repair)[0]), "findings", new JsonArray())).Response;
        Assert.Equal("repair-findings", Text(again, "phase"));
        var closed = queue.Save(Finding(Examples(again)[0], "repaired")).Response;
        Assert.Equal("final-gate", Text(closed, "phase"));
        Assert.Equal(1, Number(closed, "repaired"));

        var removed = new Queue(_temp.Path, "removed");
        removed.Add("Demo.A", 2);
        examples = Examples(removed.Next().Response);
        removed.Save(Finding(examples[0], "open"), Verified(examples[1]));
        removed.Items.RemoveAt(0);
        var orphaned = removed.Next().Response;
        Assert.Equal("ledger-issues", Text(orphaned, "phase"));
        Assert.Contains("--record-reviews", Text(orphaned["commands"]!, "save"), StringComparison.Ordinal);
        var settled = removed.Save(new JsonObject
        {
            ["exampleId"] = "Demo.A.Type000#1",
            ["findings"] = new JsonArray(new JsonObject { ["id"] = "F-1", ["status"] = "inapplicable", ["summary"] = "The example was removed" })
        }).Response;
        Assert.Equal("final-gate", Text(settled, "phase"));
    }

    [Fact]
    public void Advance_ShouldRejectInvalidReviewsWithoutCorruptingLedger()
    {
        var queue = new Queue(_temp.Path, "invalid");
        queue.Add("Demo.A", 3);
        var examples = Examples(queue.Next().Response);

        void Rejected(JsonObject review, string expected)
        {
            var (exit, response) = queue.Save(review);
            Assert.Equal(1, exit);
            Assert.False(response["saved"]![0]!["saved"]!.GetValue<bool>());
            Assert.Contains(expected, Text(response["saved"]![0]!, "detail"), StringComparison.Ordinal);
            Assert.Equal(3, Number(response, "unreviewed"));
        }

        Rejected(With(Verified(examples[0]), "revision", "0000000000000000"), "changed after this revision");
        Rejected(With(Verified(examples[0]), "revision", null), "'revision' is missing");
        Rejected(With(Verified(examples[0]), "exampleId", "Demo.Other#1"), "not in the active scope");
        Rejected(With(Verified(examples[0]), "disposition", "unreviewed"), "'disposition' must be");
        Rejected(With(Verified(examples[0]), "observed", "typo"), "Unknown field");
        Rejected(With(Verified(examples[0]), "expectedObservation", 42), "must be text");
        Rejected(With(Verified(examples[0]), "transportStatus", new JsonObject { ["wsl"] = "Verified" }), "'transportStatus' may only");
        Rejected(With(Verified(examples[0]), "findings", "none"), "'findings' must be");
        Rejected(With(BlockedBy(examples[0], null), "unavailabilityReason", null), "needs a concrete");

        var mixed = queue.Save(Verified(examples[0]), With(Verified(examples[1]), "revision", "bad"), Verified(examples[0]));
        Assert.Equal(1, mixed.ExitCode);
        Assert.Equal(1, Number(mixed.Response, "behaviorVerified"));
        var before = File.ReadAllText(queue.Ledger);
        foreach (var text in new[] { "not json", "{}", "{\"reviews\":[]}", "{\"reviews\":[{}]}" })
        {
            var (exit, response) = queue.SaveText(text);
            Assert.Equal(1, exit);
            Assert.Equal("command-error", Text(response, "phase"));
        }

        Assert.Equal("command-error", Text(queue.Advance(Path.Combine(queue.Root, "absent.json")).Response, "phase"));
        Assert.Equal(before, File.ReadAllText(queue.Ledger));
    }

    [Theory]
    [InlineData("{ broken")]
    [InlineData("[]")]
    [InlineData("{\"schemaVersion\":1}")]
    [InlineData("{\"schemaVersion\":2,\"examples\":[]}")]
    [InlineData("{\"schemaVersion\":1.5,\"examples\":[]}")]
    public void Advance_ShouldLeaveUnusableLedgerUntouched(string content)
    {
        var queue = new Queue(_temp.Path, "ledger-" + content.Length);
        queue.Add("Demo.A", 1);
        Directory.CreateDirectory(Path.GetDirectoryName(queue.Ledger)!);
        File.WriteAllText(queue.Ledger, content);

        var (exit, response) = queue.Next();

        Assert.Equal(1, exit);
        Assert.Equal("command-error", Text(response, "phase"));
        Assert.Equal(content, File.ReadAllText(queue.Ledger));
    }

    [Fact]
    public void Advance_ShouldRefuseLedgerBelongingToAnotherOperation()
    {
        var other = new Queue(_temp.Path, "ledger-operation");
        other.Add("Demo.A", 1);
        other.Save(VerifyAll(other.Next().Response));
        var recorded = File.ReadAllText(other.Ledger);

        other.Operation = "repair";
        Assert.Equal("command-error", Text(other.Next().Response, "phase"));
        Assert.Equal(recorded, File.ReadAllText(other.Ledger));
    }

    [Fact]
    public void Advance_ShouldSurfaceDiagnosticsBeforeFinalGate()
    {
        var queue = new Queue(_temp.Path, "diagnostics");
        queue.Add("Demo.A", 1);
        queue.Diagnostics.AddRange(Enumerable.Repeat("SYNTHETIC_ERROR", 30));

        var first = queue.Next().Response;
        Assert.Equal("review", Text(first, "phase"));
        Assert.Equal(30, first["diagnostics"]!["count"]!.GetValue<int>());
        Assert.Equal(10, first["diagnostics"]!["first"]!.AsArray().Count);

        var repair = queue.Save(VerifyAll(first)).Response;
        Assert.Equal("repair-diagnostics", Text(repair, "phase"));
        Assert.False(Flag(repair, "stopAllowed"));

        queue.Diagnostics.Clear();
        Assert.Equal("final-gate", Text(queue.Next().Response, "phase"));
    }

    [Fact]
    public void Advance_ShouldReconcilePartialRepairBeforeFinalVerification()
    {
        var queue = new Queue(_temp.Path, "moderate");
        queue.Add("Demo.A", 5, changed: true);
        queue.Add("Demo.B", 13);
        queue.Add("Demo.C", 13);
        queue.Add("Demo.D", 13);
        queue.Add("Demo.E", 14);

        var first = Examples(queue.Next().Response);
        var next = queue.Save(
            Finding(first[0], "repaired"),
            Finding(first[1], "repaired"),
            Finding(first[2], "repaired"),
            Verified(first[3]),
            Blocked(queue, first[4], "start fixture service")).Response;

        Assert.Equal(58, Number(next, "examples"));
        Assert.Equal(3, Number(next, "repaired"));
        Assert.Equal(53, Number(next, "unreviewed"));
        Assert.Equal(1, Number(next, "blocked"));
        Assert.Equal("review", Text(next, "phase"));
        Assert.False(Flag(next, "stopAllowed"));
        Assert.Null(next["commands"]!["finalGate"]);

        var (premature, prematureAction) = queue.EvaluateFullVerification();
        Assert.True(premature.DeterministicGatesPassed);
        Assert.False(premature.CanClaimCompletion);
        Assert.Equal(5, premature.ExamplesReviewed);
        Assert.Equal(53, premature.ExamplesUnreviewed);
        Assert.Equal("work-remaining", prematureAction!.State);
        Assert.False(prematureAction.StopAllowed);
        Assert.Contains("--next-packet", prematureAction.Command!, StringComparison.Ordinal);

        next = queue.Save(VerifyAll(queue.Next().Response)).Response;
        Assert.True(Number(next, "unreviewed") < 53);
        var (afterMoreReview, _) = queue.EvaluateFullVerification();
        Assert.True(afterMoreReview.ExamplesReviewed > 5);
        Assert.Equal(Number(next, "unreviewed"), afterMoreReview.ExamplesUnreviewed);
        while (Text(next, "phase") == "review")
        {
            next = queue.Save(VerifyAll(next)).Response;
        }

        Assert.Equal("retry-blocked", Text(next, "phase"));
        Assert.Equal(57, Number(next, "behaviorVerified"));
        next = queue.Save(VerifyAll(next)).Response;
        Assert.Equal("final-gate", Text(next, "phase"));

        var (finalDefect, finalDefectAction) = queue.EvaluateFullVerification("SAMPLE_COMPILE_FAILED");
        Assert.False(finalDefect.CanClaimCompletion);
        Assert.Equal("repair-diagnostics", finalDefectAction!.State);
        Assert.False(finalDefectAction.StopAllowed);
        Assert.Contains("--next-packet", finalDefectAction.Command!, StringComparison.Ordinal);

        var (finalClean, finalCleanAction) = queue.EvaluateFullVerification();
        Assert.True(finalClean.CanClaimCompletion);
        Assert.Equal("complete", finalCleanAction!.State);
        Assert.True(finalCleanAction.StopAllowed);

        var editedId = Text(first[0], "exampleId");
        queue.Edit(editedId);
        var (afterEdit, afterEditAction) = queue.EvaluateFullVerification();
        Assert.Equal(1, afterEdit.BehavioralEvidenceStale);
        Assert.False(afterEdit.CanClaimCompletion);
        Assert.Equal("work-remaining", afterEditAction!.State);
        Assert.False(afterEditAction.StopAllowed);

        next = queue.Next().Response;
        Assert.Equal(editedId, Assert.Single(Ids(next)));
        Assert.Equal(57, Number(next, "behaviorVerified"));
        Assert.Equal(57, Number(next, "nativeVerified"));
        Assert.Equal(57, Number(next, "dockerVerified"));
        Assert.Equal("final-gate", Text(queue.Save(VerifyAll(next)).Response, "phase"));
    }

    [Fact]
    public void Advance_ShouldDrainLargeInventoryCompletely()
    {
        var queue = new Queue(_temp.Path, "large");
        for (var project = 0; project < 42; project++)
        {
            queue.Add($"Demo.P{project:00}", project < 24 ? 14 : 13, changed: project == 41, topology: project % 9 == 0 ? "host" : "standalone-console", lines: 5 + project);
        }

        Assert.Equal(570, queue.Items.Count);
        var elapsed = Stopwatch.StartNew();
        var issued = new HashSet<string>(StringComparer.Ordinal);
        var response = queue.Next().Response;
        Assert.Equal("src/Demo.P41/Demo.P41.csproj", Text(response["packet"]!, "project"));
        var packets = 0;
        string? blockedId = null;

        while (Text(response, "phase") == "review")
        {
            packets++;
            var examples = Examples(response);
            Assert.InRange(examples.Count, 1, 15);
            Assert.Single(examples.Select(e => Text(e, "exampleId").Split(".Type")[0]).Distinct());
            Assert.All(examples, e => Assert.True(issued.Add(Text(e, "exampleId"))));
            Assert.Equal(570, Number(response, "examples"));
            Assert.Equal(570 - issued.Count + examples.Count, Number(response, "unreviewed"));
            Assert.False(Flag(response, "stopAllowed"));
            Assert.Null(response["commands"]!["finalGate"]);

            if (packets == 20)
            {
                var resumed = queue.Next().Response;
                Assert.Equal(Ids(response), Ids(resumed));
                Assert.Equal(Number(response, "behaviorVerified"), Number(resumed, "behaviorVerified"));
                var (premature, prematureAction) = queue.EvaluateFullVerification();
                Assert.True(premature.DeterministicGatesPassed);
                Assert.False(premature.CanClaimCompletion);
                Assert.Equal("work-remaining", prematureAction!.State);
                Assert.False(prematureAction.StopAllowed);
                Assert.Contains("--next-packet", prematureAction.Command!, StringComparison.Ordinal);
            }

            Assert.True(DocfxWorkPackets.Serialize(response).Length < 32_000);
            if (packets == 1)
            {
                blockedId = Text(examples[0], "exampleId");
                response = queue.Save([Blocked(queue, examples[0], "start fixture service"), .. examples.Skip(1).Select(Verified)]).Response;
                Assert.Equal(1, Number(response, "blocked"));
                Assert.Equal("review", Text(response, "phase"));
            }
            else
            {
                var reviewedBefore = Number(response, "behaviorVerified");
                response = queue.Save(VerifyAll(response)).Response;
                Assert.True(Number(response, "behaviorVerified") > reviewedBefore);
            }
        }

        Assert.Equal(570, issued.Count);
        Assert.Equal("retry-blocked", Text(response, "phase"));
        Assert.Equal(569, Number(response, "behaviorVerified"));
        response = queue.Save(VerifyAll(response)).Response;
        Assert.Equal("final-gate", Text(response, "phase"));
        Assert.Equal(570, Number(response, "behaviorVerified"));

        var (largeFinal, largeFinalAction) = queue.EvaluateFullVerification();
        Assert.True(largeFinal.CanClaimCompletion);
        Assert.True(largeFinalAction!.StopAllowed);

        queue.Edit(blockedId!);
        var (largeAfterEdit, largeEditAction) = queue.EvaluateFullVerification();
        Assert.Equal(1, largeAfterEdit.BehavioralEvidenceStale);
        Assert.False(largeAfterEdit.CanClaimCompletion);
        Assert.False(largeEditAction!.StopAllowed);
        var largeReopened = queue.Next().Response;
        Assert.Equal(blockedId!, Assert.Single(Ids(largeReopened)));
        Assert.Equal(569, Number(largeReopened, "behaviorVerified"));
        Assert.InRange(packets, 42, 130);
        Assert.True(elapsed.Elapsed < TimeSpan.FromMinutes(2));
    }

    [Fact]
    public void ResolveAutoLedgerPath_ShouldBeScopeSpecific()
    {
        string Resolve(string operation, bool changedOnly, bool bot) =>
            DocfxWorkPackets.ResolveAutoLedgerPath(
                new Options { Operation = operation, ChangedOnly = changedOnly },
                _temp.Path,
                Path.Combine(_temp.Path, "docfx.json"),
                DocfxScopeResolver.ToBehavioralLedgerScope(new ScopePlan()),
                bot);

        var repository = Resolve("repair", false, true);
        Assert.Equal(repository, Resolve("repair", false, true));
        Assert.NotEqual(repository, Resolve("repair-csrun", false, true));
        Assert.NotEqual(repository, Resolve("repair", true, true));
        Assert.StartsWith(Path.Combine(_temp.Path, ".bot", "dotnet-docfx-digest"), repository, StringComparison.Ordinal);

        // Outside the repository the ledger lives under a per-user root, never a directory other accounts can predict.
        var tempPath = Resolve("repair", false, false);
        var privateRoot = DocfxWorkPackets.PrivateLedgerRoot();
        Assert.Equal(Path.Combine(Path.GetTempPath(), "dotnet-docfx-digest-" + PrivateCacheDirectory.CurrentUserTag()), privateRoot);
        Assert.StartsWith(
            Path.Combine(privateRoot, Path.GetFileName(_temp.Path) + "-"),
            tempPath,
            StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void WorkProgress_ShouldEmitAppendOnlyLinesHeartbeatsAndAtomicSnapshots()
    {
        using var heartbeatSeen = new ManualResetEventSlim();
        using var writer = new SignallingWriter("[HEARTBEAT]", heartbeatSeen);
        var progressPath = Path.Combine(_temp.Path, "progress", "run.json");
        using (var progress = new DocfxWorkProgress("repair", "repository", false, writer, TimeSpan.FromMilliseconds(50), progressPath))
        {
            var operationId = progress.OperationId;
            Assert.False(string.IsNullOrWhiteSpace(operationId));
            Assert.Equal(Path.GetFullPath(progressPath), progress.ProgressFilePath);
            Assert.True(File.Exists(progressPath));

            var runningDoc = JsonNode.Parse(File.ReadAllText(progressPath))!.AsObject();
            Assert.Equal("codebeltnet/agentic/progress/1", Text(runningDoc, "schema"));
            Assert.Equal(operationId, Text(runningDoc, "operationId"));
            Assert.Equal(Environment.ProcessId, runningDoc["pid"]!.GetValue<int>());
            Assert.Equal("running", Text(runningDoc, "state"));
            Assert.NotNull(runningDoc["staleAfterUtc"]);
            Assert.Null(runningDoc["outcome"]);

            progress.Report("scanning examples");
            Assert.True(heartbeatSeen.Wait(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));

            progress.Complete("done");
            progress.Fail("a second terminal line must be ignored");
        }

        var text = writer.Snapshot();
        foreach (var marker in new[] { "[START]", "[HEARTBEAT]", "[COMPLETE]" })
        {
            Assert.Contains(marker, text, StringComparison.Ordinal);
        }

        Assert.Contains($"progressFile={Path.GetFullPath(progressPath)}", text, StringComparison.Ordinal);
        Assert.DoesNotContain("[FAILED]", text, StringComparison.Ordinal);
        Assert.DoesNotContain('\r', text.Replace("\r\n", "\n", StringComparison.Ordinal));
        Assert.DoesNotContain('\u001b', text);

        var completeDoc = JsonNode.Parse(File.ReadAllText(progressPath))!.AsObject();
        Assert.Equal("succeeded", Text(completeDoc, "state"));
        Assert.Null(completeDoc["staleAfterUtc"]);
        Assert.Equal(0, completeDoc["outcome"]!["exitCode"]!.GetValue<int>());
        Assert.Equal("done", Text(completeDoc["outcome"]!, "summary"));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(progressPath)!, "*.tmp"));

        using var quiet = new StringWriter();
        var quietProgressPath = Path.Combine(_temp.Path, "progress", "quiet.json");
        using (var quietProgress = new DocfxWorkProgress("repair", "repository", true, quiet, TimeSpan.FromMilliseconds(5), quietProgressPath))
        {
            quietProgress.Report("working");
        }

        Assert.Single(quiet.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries));
        Assert.Contains("[FAILED]", quiet.ToString(), StringComparison.Ordinal);
        var failedDoc = JsonNode.Parse(File.ReadAllText(quietProgressPath))!.AsObject();
        Assert.Equal("failed", Text(failedDoc, "state"));
        Assert.Null(failedDoc["staleAfterUtc"]);
        Assert.NotEqual(0, failedDoc["outcome"]!["exitCode"]!.GetValue<int>());
    }

    [Fact]
    public void WorkCommands_ShouldQuoteApostrophesAndSpecialCharactersSafely()
    {
        Assert.Equal("\"/home/O'Brien/repo\"", DocfxWorkCommands.Quote("/home/O'Brien/repo", powerShell: false));
        Assert.Equal("\"/home/O'Brien/repo\"", DocfxWorkCommands.Quote("/home/O'Brien/repo", powerShell: true));
        Assert.Equal("'Demo.Box`1#1'", DocfxWorkCommands.Quote("Demo.Box`1#1", powerShell: true));
        Assert.Equal("'/home/O''Brien/$work'", DocfxWorkCommands.Quote("/home/O'Brien/$work", powerShell: true));
        Assert.Equal("'/home/O'\\''Brien/$work'", DocfxWorkCommands.Quote("/home/O'Brien/$work", powerShell: false));

        var options = new Options { Operation = "repair" };
        var repo = Path.Combine(Path.GetTempPath(), "O'Brien", "repo");
        var ledger = Path.Combine(repo, ".bot", "ledger.json");
        var review = Path.Combine(repo, ".bot", "reviews.json");
        var shellRepo = Path.GetFullPath(repo).Replace('\\', '/');

        foreach (var command in new[]
                 {
                     DocfxWorkCommands.NextPacket(options, repo, ledger),
                     DocfxWorkCommands.RecordReviews(options, repo, ledger, review),
                     DocfxWorkCommands.FinalGate(options, repo, ledger)
                 })
        {
            Assert.Contains($"\"{shellRepo}\"", command, StringComparison.Ordinal);
            Assert.DoesNotContain($"'{shellRepo}'", command, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void CliOptions_ShouldParseValidWorkQueueOptions()
    {
        Assert.True(DocfxCliOptions.TryParse(["--next-packet", "--packet-size", "7", "--progress-file", "progress.json"], out var options, out var error, out _), error);
        Assert.Equal("repair", options.Operation);
        Assert.True(options.Json);
        Assert.Equal("progress.json", options.ProgressFilePath);

        Assert.True(DocfxCliOptions.TryParse(["--next-packet", "--progress-file=inline.json"], out _, out _, out _));
        Assert.False(DocfxCliOptions.TryParse(["--next-packet", "--progress-file"], out _, out _, out _));
        Assert.True(DocfxCliOptions.TryParse(["--operation", "audit", "--record-reviews", "r.json"], out _, out _, out _));
        Assert.True(DocfxCliOptions.TryParse(["--operation", "repair", "--consumer-apis", "Demo.Type#1"], out _, out _, out _));
    }

    public static TheoryData<string[]> RejectedWorkQueueCliOptions => new()
    {
        new[] { "--next-packet", "--operation", "validate" },
        new[] { "--next-packet", "--packet-size", "0" },
        new[] { "--next-packet", "--packet-size", "16" },
        new[] { "--next-packet", "--validate-samples" },
        new[] { "--next-packet", "--verify-docfx-build" },
        new[] { "--next-packet", "--dry-run" },
        new[] { "--next-packet", "--init-behavioral-ledger", "l.json" },
        new[] { "--retry-blocked" },
        new[] { "--consumer-apis" },
        new[] { "--consumer-apis", "Demo.Type#1", "--next-packet" },
        new[] { "--consumer-apis", "Demo.Type#1", "--operation", "validate" },
        new[] { "--record-reviews" }
    };

    [Theory]
    [MemberData(nameof(RejectedWorkQueueCliOptions))]
    public void CliOptions_ShouldRejectInvalidWorkQueueCombinations(string[] args)
    {
        Assert.False(DocfxCliOptions.TryParse(args, out _, out _, out _));
    }

    private sealed class SignallingWriter(string needle, ManualResetEventSlim signal) : TextWriter
    {
        private readonly Lock _gate = new();
        private readonly StringBuilder _buffer = new();

        public override Encoding Encoding => Encoding.UTF8;

        public override void Write(char value)
        {
            lock (_gate)
            {
                _buffer.Append(value);
                Check();
            }
        }

        public override void Write(string? value)
        {
            if (value is null)
            {
                return;
            }

            lock (_gate)
            {
                _buffer.Append(value);
                Check();
            }
        }

        public string Snapshot()
        {
            lock (_gate)
            {
                return _buffer.ToString();
            }
        }

        private void Check()
        {
            if (!signal.IsSet && _buffer.ToString().Contains(needle, StringComparison.Ordinal))
            {
                signal.Set();
            }
        }
    }
}
