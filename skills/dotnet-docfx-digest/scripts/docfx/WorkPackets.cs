using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using static DocfxBehavioralEvidence;
using static DocfxConfigLayout;

internal sealed class WorkPacketContext
{
    public required Options Options { get; init; }
    public required string RepoRoot { get; init; }
    public required string DocfxPath { get; init; }
    public required BehavioralLedgerScope Scope { get; init; }
    public required IReadOnlyList<BehavioralInventoryItem> Inventory { get; init; }
    public required Func<BehavioralInventoryItem, BehavioralInventoryItem> EvaluateCandidates { get; init; }
    public required IReadOnlyList<Diagnostic> Diagnostics { get; init; }
    public required JsonSerializerOptions LedgerJsonOptions { get; init; }
    public Action<string>? ReportProgress { get; init; }
}

internal sealed record WorkPacketResult(int ExitCode, string Phase, string Summary, JsonObject Response);

// A bounded execution view over the behavioral ledger. The ledger stays the only source of truth: every
// call re-derives the queue from the live inventory through DocfxBehavioralLedger.Reconcile, so a packet
// can never disagree with the final gate about what is done.
internal static class DocfxWorkPackets
{
    public const string AutoLedger = "auto";
    public const int MaxPacketSize = 15;

    private const double AdaptiveBudget = 16;
    private const int AttemptsBeforeHandoff = 2;
    private const int MaxListed = 10;
    private const int MaxCandidatesListed = 4;

    private static readonly TimeSpan LockTimeout = TimeSpan.FromSeconds(30);

    private static readonly JsonSerializerOptions ResponseJsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static readonly JsonDocumentOptions LedgerDocumentOptions = new()
    {
        AllowTrailingCommas = true,
        CommentHandling = JsonCommentHandling.Skip
    };

    private static readonly string[] ReviewTextFields =
    [
        "documentedOperation", "consumerScenario", "authoritativeEvidence", "expectedObservation", "actualObservation",
        "observationEvidencePath", "executionCommand", "consumerApiAssessment", "unavailabilityReason"
    ];

    private static readonly string[] ReviewFields =
        ["exampleId", "revision", "disposition", "transportStatus", "findings", .. ReviewTextFields];

    private static readonly string[] Dispositions =
        ["verified-behavior", "source-reviewed-only", "unresolved-finding", "unavailable-execution"];

    public static string Serialize(JsonObject response) => response.ToJsonString(ResponseJsonOptions);

    // The same repository, operation, and scope always map to the same file, so a session that lost its
    // context resumes by repeating the command, and unrelated sessions never share a file.
    public static string ResolveAutoLedgerPath(Options options, string repoRoot, string docfxPath, BehavioralLedgerScope scope, bool useBotDirectory)
    {
        var identity = string.Join('\n',
            NormalizeDocfxPath(Rel(repoRoot, docfxPath)),
            scope.Mode,
            scope.ScopeKind,
            options.ChangedOnly ? "changed-only" : "all",
            options.FrameworkExplicitlySpecified ? options.Framework : string.Empty,
            string.Join('|', scope.SelectedProjectPaths.Select(p => NormalizeDocfxPath(Rel(repoRoot, p))).OrderBy(p => p, StringComparer.Ordinal)),
            string.Join('|', scope.CanonicalSelectors.OrderBy(s => s, StringComparer.Ordinal)));
        var session = $"{options.Operation}-{ShortHash(identity, 12)}";
        if (useBotDirectory)
        {
            return Path.Combine(repoRoot, ".bot", "dotnet-docfx-digest", session, "ledger.json");
        }

        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(repoRoot));
        var rootKey = OperatingSystem.IsWindows() ? root.ToUpperInvariant() : root;
        return Path.Combine(Path.GetTempPath(), "dotnet-docfx-digest",
            $"{Path.GetFileName(root)}-{ShortHash(rootKey, 12)}", session, "ledger.json");
    }

    public static string Revision(BehavioralInventoryItem item) =>
        ShortHash(string.Join('\n', item.File, item.SourceSha256, item.ClaimSha256, item.DependencySha256, item.RecipeSha256,
            item.ExecutionTopology, item.ConsumerApiCandidatesSha256 ?? string.Empty), 16);

    public static WorkPacketResult Advance(WorkPacketContext ctx, string ledgerPath)
    {
        var fullPath = Path.GetFullPath(ledgerPath, ctx.RepoRoot);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        using var writeLock = AcquireLock(fullPath);
        if (writeLock is null)
        {
            return Failure("Another command is still writing this ledger. Wait for it to finish, then repeat this command.",
                [new Diagnostic("BEHAVIORAL_LEDGER_BUSY", fullPath, null, "The behavioral ledger is locked by another process.")]);
        }

        var resumed = File.Exists(fullPath);
        JsonDocument? before = null;
        try
        {
            if (resumed)
            {
                // Initialize would replace an unreadable or differently scoped ledger. Recorded reviews are
                // expensive, so this command refuses instead of overwriting them.
                var problems = ReadExistingLedger(ctx, fullPath, out before);
                if (problems.Count > 0)
                {
                    return Failure("The saved ledger cannot be resumed as requested, and it was left unchanged. Repeat the command with the original operation and scope, or pass a new --behavioral-ledger path to start over.", problems);
                }
            }

            var reviews = new List<JsonObject>();
            if (ctx.Options.RecordReviewsPath is not null &&
                !TryReadReviews(Path.GetFullPath(ctx.Options.RecordReviewsPath, ctx.RepoRoot), reviews, out var reviewError))
            {
                return Failure("Nothing was saved. Correct the review file, then repeat this command.",
                    [new Diagnostic("BEHAVIORAL_REVIEWS_INVALID", ctx.Options.RecordReviewsPath, null, reviewError)]);
            }

            return Advance(ctx, fullPath, resumed, before, reviews);
        }
        finally
        {
            before?.Dispose();
        }
    }

    private static WorkPacketResult Advance(WorkPacketContext ctx, string fullPath, bool resumed, JsonDocument? before, List<JsonObject> reviews)
    {
        var inventory = ctx.Inventory.ToList();
        var indexById = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < inventory.Count; i++)
        {
            indexById.TryAdd(inventory[i].ExampleId, i);
        }

        void EvaluateCandidates(IEnumerable<string> exampleIds)
        {
            foreach (var id in exampleIds)
            {
                if (indexById.TryGetValue(id, out var index))
                {
                    inventory[index] = ctx.EvaluateCandidates(inventory[index]);
                }
            }
        }

        var previousSession = before is not null && before.RootElement.TryGetProperty("session", out var sessionEl) && sessionEl.ValueKind == JsonValueKind.Object
            ? JsonObject.Create(sessionEl.Clone())
            : null;
        var active = ActivePacket.Read(previousSession);
        var reentered = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        ctx.ReportProgress?.Invoke("refreshing the ledger");
        EvaluateCandidates(active.ExampleIds.Concat(reviews.Select(r => ReadString(r, "exampleId") ?? string.Empty)));
        var ledger = Refresh(ctx, fullPath, inventory, before?.RootElement, reentered);
        var results = ApplyReviews(reviews, ledger, inventory, indexById);
        Save(fullPath, ledger, ctx.LedgerJsonOptions);

        var accounting = new Report();
        var states = Reconcile(ctx, fullPath, inventory, accounting);
        var selection = Select(states, ledger, active, ctx.Options);
        if (selection is null)
        {
            // The queue looks empty. Confirm that with complete consumer API discovery, exactly as the
            // final gate will, so evidence that went stale meanwhile re-enters here and not at the gate.
            ctx.ReportProgress?.Invoke($"confirming that {inventory.Count} example(s) have current evidence");
            EvaluateCandidates(inventory.Select(i => i.ExampleId).ToList());
            (ledger, states, accounting) = RefreshAndReconcile(ctx, fullPath, inventory, reentered);
            selection = Select(states, ledger, active, ctx.Options);
        }

        var blocked = states.Where(s => s.State == BehavioralState.Blocked).ToList();
        if (selection is null && ctx.Diagnostics.Count == 0)
        {
            var retry = blocked.Where(s => BlockedAttempts(ledger, s.Item.ExampleId) < AttemptsBeforeHandoff).ToList();
            selection = retry.Count == 0 ? null : new Selection("retry-blocked", Compose(retry, ledger, ctx.Options.PacketSize));
        }

        if (selection is not null)
        {
            EvaluateCandidates(selection.States.Select(s => s.Item.ExampleId).ToList());
            (ledger, states, accounting) = RefreshAndReconcile(ctx, fullPath, inventory, reentered);
            var selectedIds = selection.States.Select(s => s.Item.ExampleId).ToHashSet(StringComparer.OrdinalIgnoreCase);
            selection = selection with { States = states.Where(s => selectedIds.Contains(s.Item.ExampleId)).ToList() };
        }

        var session = ledger["session"] as JsonObject ?? new JsonObject { ["startedUtc"] = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture) };
        var next = active.Continue(selection);
        next.Write(session);
        ledger["session"] = session;
        Save(fullPath, ledger, ctx.LedgerJsonOptions);

        return BuildResult(ctx, fullPath, resumed, ledger, states, accounting, selection, next, results, reentered);
    }

    private static (JsonObject Ledger, List<BehavioralExampleState> States, Report Accounting) RefreshAndReconcile(
        WorkPacketContext ctx, string fullPath, List<BehavioralInventoryItem> inventory, SortedDictionary<string, string> reentered)
    {
        using var current = JsonDocument.Parse(File.ReadAllText(fullPath), LedgerDocumentOptions);
        var ledger = Refresh(ctx, fullPath, inventory, current.RootElement, reentered);
        Save(fullPath, ledger, ctx.LedgerJsonOptions);
        var accounting = new Report();
        return (ledger, Reconcile(ctx, fullPath, inventory, accounting), accounting);
    }

    private static List<BehavioralExampleState> Reconcile(WorkPacketContext ctx, string fullPath, List<BehavioralInventoryItem> inventory, Report accounting) =>
        DocfxBehavioralLedger.Reconcile(fullPath, ctx.Options, ctx.RepoRoot, ctx.DocfxPath, ctx.Scope, inventory, accounting);

    // ------------------------------------------------------------------
    // Ledger refresh
    // ------------------------------------------------------------------

    private static List<Diagnostic> ReadExistingLedger(WorkPacketContext ctx, string fullPath, out JsonDocument? document)
    {
        document = null;
        try
        {
            document = JsonDocument.Parse(File.ReadAllText(fullPath), LedgerDocumentOptions);
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return [new Diagnostic("BEHAVIORAL_LEDGER_INVALID", fullPath, null, $"Unable to read the behavioral review ledger: {ex.Message}")];
        }

        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("schemaVersion", out var version) || version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out var schemaVersion) || schemaVersion != 1 ||
            !root.TryGetProperty("examples", out var examples) || examples.ValueKind != JsonValueKind.Array)
        {
            return [new Diagnostic("BEHAVIORAL_LEDGER_INVALID", fullPath, null, "The behavioral review ledger must be a JSON object with schemaVersion 1 and an 'examples' array.")];
        }

        var scopeReport = new Report();
        var recordedOperation = ReadJsonString(root, "operation");
        if (!string.IsNullOrWhiteSpace(recordedOperation) &&
            !string.Equals(recordedOperation, ctx.Options.Operation, StringComparison.OrdinalIgnoreCase))
        {
            scopeReport.Errors.Add(new Diagnostic("BEHAVIORAL_LEDGER_OPERATION_MISMATCH", fullPath, null,
                $"The ledger belongs to operation '{recordedOperation}', not '{ctx.Options.Operation}'."));
        }

        DocfxBehavioralLedger.ValidateLedgerScope(root, fullPath, ctx.Options, ctx.RepoRoot, ctx.DocfxPath, ctx.Scope, scopeReport);
        return scopeReport.Errors;
    }

    private static JsonObject Refresh(WorkPacketContext ctx, string fullPath, List<BehavioralInventoryItem> inventory, JsonElement? before, SortedDictionary<string, string> reentered)
    {
        var byId = inventory.GroupBy(i => i.ExampleId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var orphans = new List<JsonElement>();
        if (before is { } root)
        {
            foreach (var entry in root.GetProperty("examples").EnumerateArray())
            {
                var id = entry.ValueKind == JsonValueKind.Object ? ReadJsonString(entry, "exampleId")?.Trim() : null;
                if (string.IsNullOrWhiteSpace(id))
                {
                    continue;
                }

                if (!byId.TryGetValue(id, out var item))
                {
                    // A removed example takes its evidence with it, but never an open finding.
                    if (CountOpenBehavioralFindings(entry) > 0)
                    {
                        orphans.Add(entry.Clone());
                    }
                }
                else if (ReadJsonString(entry, "disposition") is { } disposition && disposition != "unreviewed" &&
                         !DocfxBehavioralLedger.IsPreservableEntry(entry, item))
                {
                    var reasons = DocfxBehavioralLedger.CollectStaleReasons(entry, item);
                    reentered[id] = reasons.Count > 0 ? string.Join(", ", reasons) : "consumerApiCandidatesSha256";
                }
            }
        }

        DocfxBehavioralLedger.Initialize(fullPath, ctx.Options, ctx.RepoRoot, ctx.DocfxPath, ctx.Scope, inventory, new Report(), ctx.LedgerJsonOptions);
        var ledger = JsonNode.Parse(File.ReadAllText(fullPath), documentOptions: LedgerDocumentOptions)!.AsObject();
        foreach (var orphan in orphans)
        {
            ledger["examples"]!.AsArray().Add(JsonObject.Create(orphan));
        }

        return ledger;
    }

    private static void Save(string fullPath, JsonObject ledger, JsonSerializerOptions options)
    {
        var tempPath = fullPath + ".tmp-" + Guid.NewGuid().ToString("N");
        File.WriteAllText(tempPath, ledger.ToJsonString(options), new UTF8Encoding(false));
        File.Move(tempPath, fullPath, overwrite: true);
    }

    private static FileStream? AcquireLock(string fullPath)
    {
        var waited = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                return new FileStream(fullPath + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && waited.Elapsed < LockTimeout)
            {
                Thread.Sleep(100);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }
    }

    // ------------------------------------------------------------------
    // Recording reviews
    // ------------------------------------------------------------------

    private sealed record ReviewResult(string ExampleId, bool Saved, string Detail);

    private static bool TryReadReviews(string path, List<JsonObject> reviews, out string error)
    {
        error = string.Empty;
        JsonNode? root;
        try
        {
            root = JsonNode.Parse(File.ReadAllText(path), documentOptions: LedgerDocumentOptions);
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            error = $"Unable to read the review file: {ex.Message}";
            return false;
        }

        if ((root as JsonObject)?["reviews"] is not JsonArray array || array.Count == 0)
        {
            error = "The review file must be a JSON object with a non-empty 'reviews' array.";
            return false;
        }

        foreach (var node in array)
        {
            if (node is not JsonObject review || string.IsNullOrWhiteSpace(ReadString(review, "exampleId")))
            {
                error = "Every entry in 'reviews' must be an object with an 'exampleId'.";
                return false;
            }

            reviews.Add(review);
        }

        return true;
    }

    private static List<ReviewResult> ApplyReviews(List<JsonObject> reviews, JsonObject ledger, List<BehavioralInventoryItem> inventory, Dictionary<string, int> indexById)
    {
        var examples = ledger["examples"]!.AsArray();
        var entries = new Dictionary<string, JsonObject>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in examples.OfType<JsonObject>())
        {
            entries.TryAdd(ReadString(entry, "exampleId") ?? string.Empty, entry);
        }

        var results = new List<ReviewResult>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var review in reviews)
        {
            var id = ReadString(review, "exampleId")!.Trim();
            var item = indexById.TryGetValue(id, out var index) ? inventory[index] : null;
            entries.TryGetValue(id, out var entry);
            var problem = !seen.Add(id) ? "The review file contains this example more than once."
                : entry is null ? "This example is not in the active scope."
                : ValidateReview(review, item);
            if (problem is not null)
            {
                results.Add(new ReviewResult(id, false, problem));
                continue;
            }

            MergeFindings(entry!, review["findings"] as JsonArray);
            if (item is not null)
            {
                ApplyReview(entry!, review);
            }

            results.Add(new ReviewResult(id, true, string.Empty));
        }

        // A removed example stays in the ledger only while it still carries an open finding.
        foreach (var orphan in examples.OfType<JsonObject>().Where(e => !indexById.ContainsKey(ReadString(e, "exampleId") ?? string.Empty)).ToList())
        {
            if (CountOpenBehavioralFindings(orphan.Deserialize<JsonElement>()) == 0)
            {
                examples.Remove(orphan);
            }
        }

        return results;
    }

    private static string? ValidateReview(JsonObject review, BehavioralInventoryItem? item)
    {
        var unknown = review.Select(p => p.Key).Where(k => !ReviewFields.Contains(k, StringComparer.Ordinal)).ToList();
        if (unknown.Count > 0)
        {
            return $"Unknown field(s): {string.Join(", ", unknown)}. Allowed: {string.Join(", ", ReviewFields)}.";
        }

        if (review["findings"] is { } findings && (findings is not JsonArray array || array.Any(f => f is not JsonObject)))
        {
            return "'findings' must be an array of objects.";
        }

        if (item is null)
        {
            return review["findings"] is JsonArray ? null : "This example was removed. Only its 'findings' can be updated.";
        }

        var revision = ReadString(review, "revision");
        if (!string.Equals(revision, Revision(item), StringComparison.OrdinalIgnoreCase))
        {
            return string.IsNullOrWhiteSpace(revision)
                ? "'revision' is missing. Copy it from the packet."
                : "The example changed after this revision was issued. Run commands.refresh, compare the current example again, and use its new revision.";
        }

        var disposition = ReadString(review, "disposition");
        if (disposition is null || !Dispositions.Contains(disposition, StringComparer.Ordinal))
        {
            return $"'disposition' must be one of: {string.Join(", ", Dispositions)}.";
        }

        var notText = ReviewTextFields.Where(f => review[f] is not null && ReadString(review, f) is null).ToList();
        if (notText.Count > 0)
        {
            return $"Field(s) must be text: {string.Join(", ", notText)}.";
        }

        if (disposition == "unavailable-execution" && !IsSubstantiveBehavioralText(ReadString(review, "unavailabilityReason"), 8))
        {
            return "'unavailable-execution' needs a concrete 'unavailabilityReason': what is missing and what you tried.";
        }

        if (review["transportStatus"] is not { } transports)
        {
            return null;
        }

        return transports is JsonObject map && map.All(t => item.ApplicableTransports.Contains(t.Key, StringComparer.OrdinalIgnoreCase) && t.Value is JsonValue v && v.GetValueKind() == JsonValueKind.String)
            ? null
            : $"'transportStatus' may only contain text values for: {string.Join(", ", item.ApplicableTransports)}.";
    }

    private static void ApplyReview(JsonObject entry, JsonObject review)
    {
        foreach (var field in ReviewTextFields)
        {
            if (ReadString(review, field) is { } value)
            {
                entry[field] = value;
            }
        }

        if (review["transportStatus"] is JsonObject transports)
        {
            var merged = entry["transportStatus"] as JsonObject ?? new JsonObject();
            entry["transportStatus"] = merged;
            foreach (var (transport, status) in transports)
            {
                merged[transport.ToLowerInvariant()] = status!.DeepClone();
            }
        }

        var disposition = ReadString(review, "disposition")!;
        entry["disposition"] = disposition;
        if (disposition == "unavailable-execution")
        {
            entry["blockedAttempts"] = ReadInt(entry, "blockedAttempts") + 1;
        }
        else
        {
            entry.Remove("blockedAttempts");
            entry.Remove("unavailabilityReason");
        }
    }

    // Submitted findings update the recorded ones with the same identity. Findings that the review does not mention stay.
    private static void MergeFindings(JsonObject entry, JsonArray? submitted)
    {
        if (submitted is null)
        {
            return;
        }

        var merged = new List<JsonNode?>(entry["findings"] is JsonArray recorded ? recorded.Select(f => f?.DeepClone()) : []);
        foreach (var finding in submitted.Select(f => f!.AsObject()))
        {
            var key = FindingKey(finding);
            var index = merged.FindIndex(f => key is not null && string.Equals(FindingKey(f), key, StringComparison.OrdinalIgnoreCase));
            if (index >= 0)
            {
                merged[index] = finding.DeepClone();
            }
            else
            {
                merged.Add(finding.DeepClone());
            }
        }

        entry["findings"] = new JsonArray([.. merged]);
    }

    private static string? FindingKey(JsonNode? finding) => finding switch
    {
        JsonObject obj => ReadString(obj, "id") ?? ReadString(obj, "summary"),
        JsonValue value when value.TryGetValue<string>(out var text) => text.Trim(),
        _ => null
    };

    // ------------------------------------------------------------------
    // Packet selection
    // ------------------------------------------------------------------

    private sealed record Selection(string Kind, List<BehavioralExampleState> States);

    private sealed record ActivePacket(int Number, string Kind, List<string> ExampleIds)
    {
        public static ActivePacket Read(JsonObject? session)
        {
            var packet = session?["activePacket"] as JsonObject;
            return new ActivePacket(
                packet is null ? 0 : ReadInt(packet, "number"),
                (packet is null ? null : ReadString(packet, "kind")) ?? string.Empty,
                (packet?["exampleIds"] as JsonArray)?.Select(n => n?.GetValue<string>() ?? string.Empty).ToList() ?? []);
        }

        public ActivePacket Continue(Selection? selection)
        {
            if (selection is null)
            {
                return this with { Kind = string.Empty, ExampleIds = [] };
            }

            var ids = selection.States.Select(s => s.Item.ExampleId).ToList();
            var sameWork = ids.Count > 0 && ids.All(id => ExampleIds.Contains(id, StringComparer.OrdinalIgnoreCase));
            return new ActivePacket(sameWork ? Number : Number + 1, selection.Kind, ids);
        }

        public void Write(JsonObject session) => session["activePacket"] = new JsonObject
        {
            ["number"] = Number,
            ["kind"] = Kind,
            ["exampleIds"] = new JsonArray(ExampleIds.Select(id => (JsonNode)JsonValue.Create(id)!).ToArray())
        };
    }

    private static Selection? Select(List<BehavioralExampleState> states, JsonObject ledger, ActivePacket active, Options options)
    {
        if (options.RetryBlocked && states.Where(s => s.State == BehavioralState.Blocked).ToList() is { Count: > 0 } blocked)
        {
            return new Selection("retry-blocked", Compose(blocked, ledger, options.PacketSize));
        }

        foreach (var (kind, pool) in new[]
                 {
                     ("review", states.Where(s => s.State is BehavioralState.Unreviewed or BehavioralState.Stale or BehavioralState.EvidenceMissing).ToList()),
                     ("repair-findings", states.Where(s => s.State == BehavioralState.UnresolvedFinding).ToList())
                 })
        {
            if (pool.Count == 0)
            {
                continue;
            }

            // An unfinished packet comes back first, so a resumed session continues where it stopped.
            var unfinished = pool.Where(s => active.ExampleIds.Contains(s.Item.ExampleId, StringComparer.OrdinalIgnoreCase)).ToList();
            return new Selection(kind, unfinished.Count > 0 ? unfinished : Compose(pool, ledger, options.PacketSize));
        }

        return null;
    }

    // One packet stays inside one owning project and prefers changed pages, then neighbouring pages that
    // execute the same way. Bigger examples make smaller packets.
    private static List<BehavioralExampleState> Compose(List<BehavioralExampleState> pool, JsonObject ledger, int? packetSize)
    {
        var ordered = pool
            .OrderBy(s => BlockedAttempts(ledger, s.Item.ExampleId))
            .ThenBy(s => s.Item.ChangedPriority ? 0 : 1)
            .ThenBy(s => OwnerProject(s.Item), StringComparer.OrdinalIgnoreCase)
            .ThenBy(s => s.Item.ExecutionTopology, StringComparer.Ordinal)
            .ThenBy(s => s.Item.File, StringComparer.OrdinalIgnoreCase)
            .ThenBy(s => s.Item.StartLine)
            .ToList();
        var owner = OwnerProject(ordered[0].Item);
        var packet = new List<BehavioralExampleState>();
        var weight = 0d;
        foreach (var state in ordered.Where(s => string.Equals(OwnerProject(s.Item), owner, StringComparison.OrdinalIgnoreCase)))
        {
            weight += Weight(state.Item);
            var full = packetSize is { } size ? packet.Count >= size : packet.Count >= MaxPacketSize || weight > AdaptiveBudget;
            if (packet.Count > 0 && full)
            {
                break;
            }

            packet.Add(state);
        }

        return packet;
    }

    private static double Weight(BehavioralInventoryItem item) =>
        1 + item.Code.Count(c => c == '\n') / 40d + (item.ExecutionTopology is "host" or "repository" or "project-bound" ? 1 : 0);

    private static string OwnerProject(BehavioralInventoryItem item) => item.OwnerProjects.Count > 0 ? item.OwnerProjects[0] : string.Empty;

    private static int BlockedAttempts(JsonObject ledger, string exampleId) =>
        FindEntry(ledger, exampleId) is { } entry ? ReadInt(entry, "blockedAttempts") : 0;

    private static JsonObject? FindEntry(JsonObject ledger, string exampleId) =>
        ledger["examples"]!.AsArray().OfType<JsonObject>().FirstOrDefault(e => string.Equals(ReadString(e, "exampleId"), exampleId, StringComparison.OrdinalIgnoreCase));

    // ------------------------------------------------------------------
    // Response
    // ------------------------------------------------------------------

    private static WorkPacketResult BuildResult(WorkPacketContext ctx, string fullPath, bool resumed, JsonObject ledger, List<BehavioralExampleState> states,
        Report accounting, Selection? selection, ActivePacket packet, List<ReviewResult> results, SortedDictionary<string, string> reentered)
    {
        var ledgerIssues = accounting.Errors
            .Where(e => e.Code is "BEHAVIORAL_LEDGER_ORPHANED" or "BEHAVIORAL_LEDGER_DUPLICATE" or "BEHAVIORAL_LEDGER_SCOPE_MISMATCH").ToList();
        var blocked = states.Where(s => s.State == BehavioralState.Blocked).ToList();
        var open = states.Count(s => !BehavioralState.IsDone(s.State));
        var phase = selection?.Kind
            ?? (ledgerIssues.Count > 0 ? "ledger-issues"
                : ctx.Diagnostics.Count > 0 ? "repair-diagnostics"
                : blocked.Count > 0 ? "blocked"
                : "final-gate");
        var stopAllowed = phase == "blocked";
        var directory = Path.GetDirectoryName(fullPath)!;
        var reviewFile = Path.Combine(directory, $"reviews-{packet.Number:0000}.json");
        var rejected = results.Count(r => !r.Saved);

        var response = new JsonObject
        {
            ["schemaVersion"] = 1,
            ["phase"] = phase,
            ["stopAllowed"] = stopAllowed,
            ["canClaimCompletion"] = false,
            ["nextAction"] = DescribeNextAction(phase, selection, packet, open, blocked.Count, rejected, ctx.Diagnostics.Count),
            ["progress"] = BuildProgress(ledger, states)
        };

        var session = ledger["session"]!.AsObject();
        response["session"] = new JsonObject
        {
            ["operation"] = ctx.Options.Operation,
            ["scope"] = ctx.Scope.HasUidScope ? string.Join(", ", ctx.Scope.CanonicalSelectors) : ctx.Scope.ScopeKind,
            ["resumed"] = resumed,
            ["ledger"] = ShellPath(fullPath),
            ["elapsedSecondsSinceStart"] = DateTime.TryParse(ReadString(session, "startedUtc"), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var started)
                ? Math.Round((DateTime.UtcNow - started.ToUniversalTime()).TotalSeconds)
                : null
        };

        if (results.Count > 0)
        {
            var stateById = states.ToDictionary(s => s.Item.ExampleId, s => s, StringComparer.OrdinalIgnoreCase);
            response["saved"] = new JsonArray(results.Select(r =>
            {
                var state = stateById.GetValueOrDefault(r.ExampleId);
                return (JsonNode)new JsonObject
                {
                    ["exampleId"] = r.ExampleId,
                    ["saved"] = r.Saved,
                    ["state"] = state?.State,
                    ["detail"] = r.Saved ? state?.Detail : r.Detail
                };
            }).ToArray());
        }

        if (reentered.Count > 0)
        {
            response["staleEvidence"] = new JsonObject
            {
                ["count"] = reentered.Count,
                ["examples"] = new JsonArray(reentered.Take(MaxListed).Select(r => (JsonNode)new JsonObject { ["exampleId"] = r.Key, ["changed"] = r.Value }).ToArray())
            };
        }

        if (selection is not null)
        {
            response["packet"] = new JsonObject
            {
                ["number"] = packet.Number,
                ["project"] = OwnerProject(selection.States[0].Item),
                ["examples"] = new JsonArray(selection.States.Select(s => (JsonNode)DescribeExample(s, FindEntry(ledger, s.Item.ExampleId)!)).ToArray())
            };
            response["steps"] = new JsonArray(Steps(ctx.Options).Select(s => (JsonNode)JsonValue.Create(s)!).ToArray());
            response["reviewFormat"] = ReviewFormat(selection.States[0].Item);
        }

        if (ctx.Diagnostics.Count > 0)
        {
            response["diagnostics"] = DescribeDiagnostics(ctx.Diagnostics);
        }

        if (ledgerIssues.Count > 0)
        {
            response["ledgerIssues"] = DescribeDiagnostics(ledgerIssues);
        }

        if (blocked.Count > 0)
        {
            response["blocked"] = new JsonObject
            {
                ["count"] = blocked.Count,
                ["reasons"] = new JsonArray(blocked.GroupBy(b => b.Detail, StringComparer.OrdinalIgnoreCase)
                    .OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase).Take(MaxListed)
                    .Select(g => (JsonNode)new JsonObject
                    {
                        ["reason"] = g.Key,
                        ["count"] = g.Count(),
                        ["examples"] = new JsonArray(g.Take(3).Select(b => (JsonNode)JsonValue.Create(b.Item.ExampleId)!).ToArray())
                    }).ToArray())
            };
        }

        var commands = new JsonObject
        {
            ["refresh"] = DocfxWorkCommands.NextPacket(ctx.Options, ctx.RepoRoot, fullPath)
        };
        if (selection is not null)
        {
            commands["reviewFile"] = ShellPath(reviewFile);
            commands["save"] = DocfxWorkCommands.RecordReviews(ctx.Options, ctx.RepoRoot, fullPath, reviewFile);
            var selectors = selection.States.Where(s => s.Item.HasOwnerUid).Select(s => s.Item.ExampleId).ToList();
            if (selectors.Count > 0)
            {
                commands["compileCheck"] = DocfxWorkCommands.CompileCheck(ctx.Options, ctx.RepoRoot, selectors);
                var runnable = selection.States.Where(s => s.Item.HasOwnerUid && s.Item.ApplicableTransports.Count > 0).Select(s => s.Item.ExampleId).ToList();
                if (ctx.Options.CsrunRequested && runnable.Count > 0)
                {
                    commands["runActions"] = DocfxWorkCommands.RunActions(ctx.Options, ctx.RepoRoot, runnable);
                }
            }
        }

        if (blocked.Count > 0 && phase != "retry-blocked")
        {
            commands["retryBlocked"] = DocfxWorkCommands.NextPacket(ctx.Options, ctx.RepoRoot, fullPath) + " --retry-blocked";
        }

        commands["finalGate"] = DocfxWorkCommands.FinalGate(ctx.Options, ctx.RepoRoot, fullPath);
        response["commands"] = commands;

        var summary = $"phase={phase} examples={states.Count - open}/{states.Count} open={open} blocked={blocked.Count}" +
                      (results.Count > 0 ? $" saved={results.Count - rejected} rejected={rejected}" : string.Empty);
        return new WorkPacketResult(rejected > 0 ? (int)ExitCode.ValidationFailed : (int)ExitCode.Success, phase, summary, response);
    }

    private static string DescribeNextAction(string phase, Selection? selection, ActivePacket packet, int open, int blocked, int rejected, int diagnostics)
    {
        var rejectedNote = rejected > 0 ? $"{rejected} review(s) were not saved; see 'saved'. " : string.Empty;
        var diagnosticsNote = diagnostics > 0 && selection is not null
            ? " The documentation checks also report problems; see 'diagnostics'. Fix encoding, scope, and layout problems first, and the rest together with their page."
            : string.Empty;
        var text = phase switch
        {
            "review" => $"Review the {selection!.States.Count} example(s) in packet {packet.Number}, fix what is wrong, and run commands.save. It saves the reviews and prints the next packet. This is not a stopping point: {open} example(s) still need work.",
            "repair-findings" => $"Every other example is reviewed. Fix the open findings of the {selection!.States.Count} example(s) in packet {packet.Number}, then run commands.save. This is not a stopping point: {open} example(s) still need work.",
            "retry-blocked" => $"Try to remove the blocker of each example in packet {packet.Number} (start the service, install the tool, or choose another supported way to run it). Finish what now works, save the rest as still blocked, and run commands.save.",
            "ledger-issues" => "A removed example still has an open finding. Check whether the finding applies to the new version of that example, then save its result under the removed exampleId with 'findings' only.",
            "repair-diagnostics" => $"The example reviews are done or blocked. Fix the {diagnostics} documentation problem(s) in 'diagnostics', then run commands.refresh.",
            "blocked" => $"Every remaining example ({blocked}) is blocked and each blocker was tried at least {AttemptsBeforeHandoff} times. Run commands.finalGate, fix everything else it reports, and only then report the blockers listed here with their evidence.",
            _ => "Every example has current evidence. Run commands.finalGate. Work is complete only when that report says so; fix whatever it reports and run it again."
        };

        return rejectedNote + text + diagnosticsNote;
    }

    private static JsonObject BuildProgress(JsonObject ledger, List<BehavioralExampleState> states)
    {
        int Count(string state) => states.Count(s => s.State == state);
        var progress = new JsonObject
        {
            ["examples"] = states.Count,
            ["reviewed"] = states.Count(s => s.State is not (BehavioralState.Unreviewed or BehavioralState.Stale)),
            ["behaviorVerified"] = Count(BehavioralState.Verified),
            ["sourceReviewedOnly"] = Count(BehavioralState.SourceReviewed),
            ["unreviewed"] = Count(BehavioralState.Unreviewed) + Count(BehavioralState.Stale),
            ["evidenceMissing"] = Count(BehavioralState.EvidenceMissing),
            ["openFindings"] = Count(BehavioralState.UnresolvedFinding),
            ["blocked"] = Count(BehavioralState.Blocked),
            ["repaired"] = ledger["examples"]!.AsArray().OfType<JsonObject>().Count(e =>
                e["findings"] is JsonArray findings && findings.OfType<JsonObject>().Any(f => string.Equals(ReadString(f, "status"), "repaired", StringComparison.OrdinalIgnoreCase)))
        };

        var entries = ledger["examples"]!.AsArray().OfType<JsonObject>()
            .GroupBy(e => ReadString(e, "exampleId") ?? string.Empty, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        foreach (var transport in new[] { "native", "docker" })
        {
            var applicable = states.Where(s => s.Item.ApplicableTransports.Contains(transport, StringComparer.OrdinalIgnoreCase)).ToList();
            progress[transport + "Verified"] = applicable.Count(s =>
                entries.TryGetValue(s.Item.ExampleId, out var entry) && entry["transportStatus"] is JsonObject map &&
                string.Equals(ReadString(map, transport), "Verified", StringComparison.OrdinalIgnoreCase));
            progress[transport + "Applicable"] = applicable.Count;
        }

        return progress;
    }

    private static JsonObject DescribeExample(BehavioralExampleState state, JsonObject entry)
    {
        var item = state.Item;
        var example = new JsonObject
        {
            ["exampleId"] = item.ExampleId,
            ["revision"] = Revision(item),
            ["file"] = item.File,
            ["line"] = item.StartLine,
            ["topology"] = item.ExecutionTopology,
            ["transports"] = string.Join(",", item.ApplicableTransports),
            ["state"] = state.State
        };
        if (item.OwnerProjects.Count > 1)
        {
            example["alsoOwnedBy"] = item.OwnerProjects.Count - 1;
        }

        if (state.State is not (BehavioralState.Unreviewed or BehavioralState.Stale))
        {
            example["why"] = state.Detail;
            var recorded = new JsonObject();
            foreach (var field in ReviewTextFields)
            {
                if (!string.IsNullOrWhiteSpace(ReadString(entry, field)))
                {
                    recorded[field] = ReadString(entry, field);
                }
            }

            if (recorded.Count > 0)
            {
                example["recorded"] = recorded;
            }
        }

        if (entry["findings"] is JsonArray { Count: > 0 } findings)
        {
            example["findings"] = findings.DeepClone();
        }

        if (item.ConsumerApiCandidates.Count > 0)
        {
            example["consumerApis"] = new JsonObject
            {
                ["direct"] = DescribeCandidates(item, "direct"),
                ["related"] = DescribeCandidates(item, "related")
            };
        }

        return example;
    }

    private static string DescribeCandidates(BehavioralInventoryItem item, string relationship)
    {
        var all = item.ConsumerApiCandidates.Where(c => c.RelationshipScope == relationship).ToList();
        var names = all.Select(c => $"{c.DeclaringType}.{c.MethodName} ({c.SourceLocation})").Distinct(StringComparer.Ordinal).ToList();
        var more = names.Count - MaxCandidatesListed;
        return names.Count == 0 ? "none" : string.Join("; ", names.Take(MaxCandidatesListed)) + (more > 0 ? $"; and {more} more in the ledger entry" : string.Empty);
    }

    private static JsonObject DescribeDiagnostics(IReadOnlyList<Diagnostic> diagnostics)
    {
        var byCode = new JsonObject();
        foreach (var group in diagnostics.GroupBy(d => d.Code, StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            byCode[group.Key] = group.Count();
        }

        return new JsonObject
        {
            ["count"] = diagnostics.Count,
            ["byCode"] = byCode,
            ["first"] = new JsonArray(diagnostics.Take(MaxListed).Select(d => (JsonNode)new JsonObject
            {
                ["code"] = d.Code,
                ["path"] = d.Path,
                ["uid"] = d.Uid,
                ["message"] = d.Message.Length <= 400 ? d.Message : d.Message[..400] + "..."
            }).ToArray())
        };
    }

    private static IEnumerable<string> Steps(Options options)
    {
        yield return "Read each page and the API's source or tests. Write down what the example should show before you run it.";
        yield return "Run the example or use a capture that still matches it. Compare what happened with what you wrote down.";
        yield return "Fix what is wrong and leave correct examples alone. Check each fix again in a separate pass.";
        if (options.CsrunRequested)
        {
            yield return "Regenerate and verify the Native and Docker run actions with commands.runActions.";
        }

        yield return "If a file changed, run commands.refresh: it returns this packet with new revisions.";
        yield return "Write commands.reviewFile in the reviewFormat shape and run commands.save.";
        yield return "If one example cannot run, save it as unavailable-execution with the concrete reason and finish the others.";
    }

    private static JsonObject ReviewFormat(BehavioralInventoryItem item)
    {
        var review = new JsonObject
        {
            ["exampleId"] = item.ExampleId,
            ["revision"] = Revision(item),
            ["documentedOperation"] = "API call that is shown",
            ["consumerScenario"] = "what the reader wants to do",
            ["authoritativeEvidence"] = "source or test path that proves the expectation, plus why a listed consumer API is not used",
            ["expectedObservation"] = "written before running",
            ["actualObservation"] = "values that were really observed",
            ["executionCommand"] = "exact command, or observationEvidencePath",
            ["disposition"] = string.Join(" | ", Dispositions),
            ["findings"] = new JsonArray(new JsonObject { ["id"] = "F-1", ["status"] = "open | repaired | already-resolved | inapplicable", ["summary"] = "what was wrong" })
        };
        if (item.ApplicableTransports.Count > 0)
        {
            var transports = new JsonObject();
            foreach (var transport in item.ApplicableTransports)
            {
                transports[transport] = "Verified | Failed | Unverified";
            }

            review["transportStatus"] = transports;
        }

        review["unavailabilityReason"] = "only for unavailable-execution: what is missing and what you tried";
        return new JsonObject { ["reviews"] = new JsonArray(review) };
    }

    private static WorkPacketResult Failure(string nextAction, IReadOnlyList<Diagnostic> errors)
    {
        var response = new JsonObject
        {
            ["schemaVersion"] = 1,
            ["phase"] = "command-error",
            ["stopAllowed"] = false,
            ["canClaimCompletion"] = false,
            ["nextAction"] = nextAction,
            ["errors"] = new JsonArray(errors.Select(e => (JsonNode)new JsonObject { ["code"] = e.Code, ["path"] = e.Path, ["message"] = e.Message }).ToArray())
        };
        return new WorkPacketResult((int)ExitCode.ValidationFailed, "command-error", string.Join(", ", errors.Select(e => e.Code)), response);
    }

    internal static string ShellPath(string path) => Path.GetFullPath(path).Replace('\\', '/');

    private static string? ReadString(JsonObject node, string name) =>
        node[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static int ReadInt(JsonObject node, string name) =>
        node[name] is JsonValue value && value.TryGetValue<int>(out var number) ? number : 0;

    private static string ShortHash(string text, int length) => ComputeSha256Hex(text)[..length].ToLowerInvariant();
}

// Copy-ready commands. Paths use forward slashes and arguments are single-quoted when needed, so the
// same text works in PowerShell and in POSIX shells (UIDs contain backticks).
internal static class DocfxWorkCommands
{
    public static string NextPacket(Options options, string repoRoot, string? ledgerPath) =>
        Docfx(repoRoot, [.. Operation(options), .. Scope(options), .. Ledger(ledgerPath), "--next-packet"]);

    public static string RecordReviews(Options options, string repoRoot, string ledgerPath, string reviewFile) =>
        Docfx(repoRoot, [.. Operation(options), .. Scope(options), .. Ledger(ledgerPath), "--record-reviews", DocfxWorkPackets.ShellPath(reviewFile)]);

    public static string FinalGate(Options options, string repoRoot, string? ledgerPath) =>
        Docfx(repoRoot, [.. Operation(options), .. Scope(options), .. Ledger(ledgerPath), "--build-api-model", "--validate-samples", "--verify-docfx-build", "--json"]);

    public static string CompileCheck(Options options, string repoRoot, IEnumerable<string> selectors) =>
        Docfx(repoRoot, ["--operation", "validate", .. Configuration(options), .. selectors.SelectMany(s => new[] { "--uid", s }), "--validate-samples", "--json"]);

    // pwsh -File binds a repeated '--uid' to one parameter and fails, so each selector is one '--uid=<value>' argument.
    public static string RunActions(Options options, string repoRoot, IEnumerable<string> selectors)
    {
        List<string> arguments = ["-RepoRoot", DocfxWorkPackets.ShellPath(repoRoot)];
        if (options.DocfxPath is not null)
        {
            arguments.AddRange(["-Docfx", DocfxWorkPackets.ShellPath(Path.GetFullPath(options.DocfxPath, repoRoot))]);
        }

        arguments.AddRange(selectors.Select(s => "--uid=" + s));
        arguments.AddRange(["--verify", "Both", "--verify-changed", "--summary-json"]);
        return $"pwsh -NoProfile -File {Quote(ScriptDirectory() + "/generate-run-actions.ps1")} {string.Join(' ', arguments.Select(Quote))}";
    }

    private static string Docfx(string repoRoot, IEnumerable<string> arguments) =>
        $"dotnet run --file {Quote(ScriptDirectory() + "/docfx.cs")} -- --repo-root {Quote(DocfxWorkPackets.ShellPath(repoRoot))} {string.Join(' ', arguments.Select(Quote))}";

    private static IEnumerable<string> Operation(Options options) => ["--operation", options.Operation];

    private static IEnumerable<string> Ledger(string? ledgerPath) =>
        ledgerPath is null ? [] : ["--behavioral-ledger", DocfxWorkPackets.ShellPath(ledgerPath)];

    private static IEnumerable<string> Scope(Options options) =>
    [
        .. options.UidSelectors.SelectMany(u => new[] { "--uid", u }),
        .. options.ProjectHints.SelectMany(p => new[] { "--project", p }),
        .. options.ChangedOnly ? new[] { "--changed-only" } : [],
        .. Configuration(options)
    ];

    private static IEnumerable<string> Configuration(Options options) =>
    [
        .. options.DocfxPath is null ? Array.Empty<string>() : ["--docfx", options.DocfxPath.Replace('\\', '/')],
        .. options.FrameworkExplicitlySpecified && options.Framework is not null ? new[] { "--framework", options.Framework } : [],
        .. options.Configuration == "Release" ? Array.Empty<string>() : ["--configuration", options.Configuration]
    ];

    private static string ScriptDirectory() =>
        AppContext.GetData("EntryPointFilePath") is string entryPoint && File.Exists(entryPoint)
            ? DocfxWorkPackets.ShellPath(Path.GetDirectoryName(entryPoint)!)
            : "<skill-dir>/scripts";

    private static string Quote(string argument) =>
        argument.Length > 0 && argument.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or '/' or ':' or '=')
            ? argument
            : "'" + argument + "'";
}

// Tells the caller of an ordinary audit/repair report whether it may stop and, if not, what to run next.
internal static class DocfxNextAction
{
    public static NextActionReport? Describe(Options options, Report report, ExitCode code)
    {
        var summary = report.Summary;
        if (options.Operation is not ("audit" or "repair" or "repair-csrun") || summary.RunMode == "dry-run")
        {
            return null;
        }

        var ledgerValue = options.BehavioralLedgerPath ?? options.InitBehavioralLedgerPath;
        var ledgerPath = string.IsNullOrWhiteSpace(ledgerValue) || report.RepoRoot.Length == 0 ? null : Path.GetFullPath(ledgerValue, report.RepoRoot);
        if (summary.CanClaimCompletion || summary.CompletionState?.EndsWith("-passed", StringComparison.Ordinal) == true)
        {
            return new NextActionReport("complete", true, "All gates for this scope passed. Report the result.", null);
        }

        var behavioralOpen = report.Errors.Any(e => e.Code.StartsWith("BEHAVIORAL_", StringComparison.Ordinal)) ||
                             (summary.ExamplesUnreviewed ?? 0) > 0 || (summary.BehavioralEvidenceMissing ?? 0) > 0 ||
                             (summary.BehavioralEvidenceStale ?? 0) > 0 || (summary.BehavioralFindingsRemaining ?? 0) > 0;
        if (behavioralOpen)
        {
            return new NextActionReport("work-remaining", false,
                "Example reviews are still open. This is work to do now, not a result to report. Run the command to get the next small packet, and keep going until it returns phase 'final-gate' or 'blocked'.",
                DocfxWorkCommands.NextPacket(options, report.RepoRoot, ledgerPath));
        }

        return report.Errors.Count > 0 || code != ExitCode.Success
            ? new NextActionReport("repair-diagnostics", false, "Fix the reported errors, then run the command again.",
                DocfxWorkCommands.FinalGate(options, report.RepoRoot, ledgerPath))
            : new NextActionReport("final-gate", false, "The remaining gates have not run yet. Run the command.",
                DocfxWorkCommands.FinalGate(options, report.RepoRoot, ledgerPath));
    }
}

// Append-only stderr progress for the work queue. Heartbeats run on a timer and state liveness only.
internal sealed class DocfxWorkProgress : IDisposable
{
    private readonly Stopwatch _elapsed = Stopwatch.StartNew();
    private readonly TextWriter _writer;
    private readonly bool _quiet;
    private readonly Timer? _heartbeat;
    private volatile string _active = "starting";
    private bool _finished;

    public DocfxWorkProgress(string operation, string scope, bool quiet, TextWriter writer, TimeSpan heartbeatInterval)
    {
        _writer = writer;
        _quiet = quiet;
        if (!quiet)
        {
            Write("START", $"operation={operation} scope={scope}");
            _heartbeat = new Timer(_ => Write("HEARTBEAT", $"still {_active}"), null, heartbeatInterval, heartbeatInterval);
        }
    }

    public void Report(string activity)
    {
        _active = activity;
        if (!_quiet)
        {
            Write("PROGRESS", activity);
        }
    }

    public void Complete(string detail) => Finish("COMPLETE", detail);

    public void Fail(string detail) => Finish("FAILED", detail);

    public void Dispose() => Finish("FAILED", "the command ended before it produced a packet; see its report");

    private void Finish(string marker, string detail)
    {
        if (_finished)
        {
            return;
        }

        _finished = true;
        _heartbeat?.Dispose();
        Write(marker, detail);
    }

    private void Write(string marker, string detail)
    {
        lock (_writer)
        {
            _writer.WriteLine(string.Create(CultureInfo.InvariantCulture, $"[{marker}] {_elapsed.Elapsed.TotalSeconds:0.0}s work-packet {detail}"));
            _writer.Flush();
        }
    }
}
