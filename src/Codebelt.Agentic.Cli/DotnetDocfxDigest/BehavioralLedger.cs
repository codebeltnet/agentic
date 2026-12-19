using System.Text;
using System.Text.Json;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxApiNaming;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxBehavioralEvidence;
using static Codebelt.Agentic.Cli.DotnetDocfxDigest.DocfxConfigLayout;

namespace Codebelt.Agentic.Cli.DotnetDocfxDigest;

internal sealed record BehavioralLedgerScope(
    string Mode,
    string ScopeKind,
    bool ScopeRestricted,
    bool HasUidScope,
    IReadOnlyList<string> SelectedProjectPaths,
    IReadOnlyList<string> CanonicalSelectors);

internal static class BehavioralState
{
    public const string Unreviewed = "unreviewed";
    public const string Stale = "stale";
    public const string EvidenceMissing = "evidence-missing";
    public const string UnresolvedFinding = "unresolved-finding";
    public const string Blocked = "blocked";
    public const string SourceReviewed = "source-reviewed";
    public const string Verified = "verified";

    public static bool IsDone(string state) => state is SourceReviewed or Verified;
}

internal sealed record BehavioralExampleState(BehavioralInventoryItem Item, string State, string Detail);

internal static class DocfxBehavioralLedger
{
    public static void Initialize(
        string ledgerPath,
        Options options,
        string repoRoot,
        string docfxPath,
        BehavioralLedgerScope scope,
        IReadOnlyList<BehavioralInventoryItem> inventory,
        Report report,
        JsonSerializerOptions jsonOptions)
    {
        var fullPath = Path.GetFullPath(ledgerPath, repoRoot);
        var existingById = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        JsonDocument? existingDoc = null;
        try
        {
            if (File.Exists(fullPath))
            {
                try
                {
                    existingDoc = JsonDocument.Parse(File.ReadAllText(fullPath), new JsonDocumentOptions
                    {
                        AllowTrailingCommas = true,
                        CommentHandling = JsonCommentHandling.Skip
                    });
                    if (existingDoc.RootElement.TryGetProperty("schemaVersion", out var sv) &&
                        sv.ValueKind == JsonValueKind.Number && sv.GetInt32() == 1 &&
                        existingDoc.RootElement.TryGetProperty("examples", out var exArr) &&
                        exArr.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var el in exArr.EnumerateArray())
                        {
                            var id = ReadJsonString(el, "exampleId");
                            if (!string.IsNullOrWhiteSpace(id))
                            {
                                existingById.TryAdd(id.Trim(), el);
                            }
                        }
                    }
                }
                catch
                {
                    // Existing file unreadable/invalid; regenerate clean template.
                }
            }

            var serializedExamples = new List<object>();
            foreach (var item in inventory)
            {
                if (existingById.TryGetValue(item.ExampleId, out var prev) &&
                    IsPreservableEntry(prev, item))
                {
                    // Preserve still-current reviewed record while updating location/priority metadata.
                    var preserved = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(prev.GetRawText())
                        ?? new Dictionary<string, JsonElement>(StringComparer.Ordinal);
                    preserved["changedPriority"] = JsonSerializer.SerializeToElement(item.ChangedPriority);
                    preserved["startLine"] = JsonSerializer.SerializeToElement(item.StartLine);
                    preserved["applicableTransports"] = JsonSerializer.SerializeToElement(item.ApplicableTransports);
                    if (item.ConsumerApiCandidates.Count > 0)
                    {
                        preserved["consumerApiCandidates"] = JsonSerializer.SerializeToElement(
                            item.ConsumerApiCandidates, jsonOptions);
                        preserved["consumerApiCandidatesSha256"] = JsonSerializer.SerializeToElement(item.ConsumerApiCandidatesSha256);
                    }
                    serializedExamples.Add(preserved);
                }
                else
                {
                    var sameExecution = existingById.TryGetValue(item.ExampleId, out var stalePrev) && ExecutionMatches(stalePrev, item);
                    var transportStatus = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var transport in item.ApplicableTransports)
                    {
                        transportStatus[transport] = sameExecution && stalePrev.TryGetProperty("transportStatus", out var recorded) &&
                                                     recorded.ValueKind == JsonValueKind.Object
                            ? ReadJsonString(recorded, transport) ?? "Unverified"
                            : "Unverified";
                    }

                    // Preserve recorded review findings when an existing entry becomes stale so
                    // re-initializing after a repair never silently drops unresolved review IDs
                    // or repair notes, while still clearing stale execution evidence and forcing review.
                    object preservedFindings = Array.Empty<object>();
                    if (stalePrev.ValueKind == JsonValueKind.Object &&
                        stalePrev.TryGetProperty("findings", out var prevFindings) &&
                        prevFindings.ValueKind == JsonValueKind.Array)
                    {
                        preservedFindings = prevFindings.Clone();
                    }

                    serializedExamples.Add(new
                    {
                        exampleId = item.ExampleId,
                        uid = item.Uid,
                        file = item.File,
                        fenceOrdinal = item.FenceOrdinal,
                        startLine = item.StartLine,
                        changedPriority = item.ChangedPriority,
                        sourceSha256 = item.SourceSha256,
                        claimSha256 = item.ClaimSha256,
                        dependencySha256 = item.DependencySha256,
                        recipeSha256 = item.RecipeSha256,
                        executionTopology = item.ExecutionTopology,
                        executionApplicable = item.ExecutionApplicable,
                        applicableTransports = item.ApplicableTransports,
                        consumerApiCandidates = item.ConsumerApiCandidates.Count > 0
                            ? item.ConsumerApiCandidates
                            : null,
                        consumerApiCandidatesSha256 = item.ConsumerApiCandidatesSha256,
                        documentedOperation = string.Empty,
                        consumerScenario = string.Empty,
                        authoritativeEvidence = string.Empty,
                        expectedObservation = string.Empty,
                        actualObservation = string.Empty,
                        observationEvidencePath = sameExecution ? ReadJsonString(stalePrev, "observationEvidencePath") ?? string.Empty : string.Empty,
                        executionCommand = sameExecution ? ReadJsonString(stalePrev, "executionCommand") ?? string.Empty : string.Empty,
                        disposition = "unreviewed",
                        transportStatus,
                        findings = preservedFindings
                    });
                }
            }

            JsonElement? session = null;
            if (existingDoc is not null && existingDoc.RootElement.ValueKind == JsonValueKind.Object &&
                existingDoc.RootElement.TryGetProperty("session", out var existingSession) &&
                existingSession.ValueKind == JsonValueKind.Object)
            {
                session = existingSession;
            }

            var ledger = new
            {
                schemaVersion = 1,
                operation = options.Operation,
                repoRoot = ".",
                docfxPath = NormalizeDocfxPath(Rel(repoRoot, docfxPath)),
                scopeMode = scope.Mode,
                scopeKind = scope.ScopeKind,
                selectedProjects = scope.SelectedProjectPaths
                    .Select(p => NormalizeDocfxPath(Rel(repoRoot, p)))
                    .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                    .ToList(),
                selectedUids = scope.HasUidScope ? scope.CanonicalSelectors.ToList() : new List<string>(),
                changedOnly = options.ChangedOnly,
                session,
                examples = serializedExamples
            };

            AtomicFile.WriteAllText(fullPath, JsonSerializer.Serialize(ledger, jsonOptions));
            report.BehavioralLedgerPath = IsInsideDirectory(fullPath, repoRoot) ? Rel(repoRoot, fullPath) : fullPath;
        }
        finally
        {
            existingDoc?.Dispose();
        }
    }

    public static List<BehavioralExampleState> Reconcile(
        string? ledgerPath,
        Options options,
        string repoRoot,
        string docfxPath,
        BehavioralLedgerScope scope,
        IReadOnlyList<BehavioralInventoryItem> inventory,
        Report report)
    {
        report.Summary.Operation = options.Operation;
        report.Summary.BehaviorReviewRequired = true;
        report.Summary.ExamplesInScope = inventory.Count;

        var examplesReviewed = 0;
        var examplesBehaviorVerified = 0;
        var examplesSourceReviewedOnly = 0;
        var examplesUnreviewed = 0;
        var behavioralFindingsRemaining = 0;
        var behavioralEvidenceMissing = 0;
        var behavioralEvidenceStale = 0;
        var exhaustedBlockers = 0;
        var states = new List<BehavioralExampleState>(inventory.Count);

        // Open states describe themselves with the diagnostic that was just reported for the example.
        void Track(BehavioralInventoryItem item, string state, string? detail = null) =>
            states.Add(new BehavioralExampleState(item, state,
                detail ?? (BehavioralState.IsDone(state) ? string.Empty : report.Errors[^1].Message)));

        bool TrackStale(JsonElement entry, BehavioralInventoryItem item)
        {
            var staleReasons = CollectStaleReasons(entry, item);
            if (staleReasons.Count == 0)
            {
                return false;
            }

            behavioralEvidenceStale++;
            report.Errors.Add(new Diagnostic("BEHAVIORAL_EVIDENCE_STALE", item.File, NamespaceFromUid(item.Uid),
                $"Behavioral evidence for example '{item.ExampleId}' is stale ({string.Join(", ", staleReasons)} changed since review). Re-inspect and update the ledger.",
                uid: item.Uid));
            Track(item, BehavioralState.Stale);
            return true;
        }

        void CommitSummary()
        {
            report.Summary.ExamplesReviewed = examplesReviewed;
            report.Summary.ExamplesBehaviorVerified = examplesBehaviorVerified;
            report.Summary.ExamplesSourceReviewedOnly = examplesSourceReviewedOnly;
            report.Summary.ExamplesUnreviewed = examplesUnreviewed;
            report.Summary.BehavioralFindingsRemaining = behavioralFindingsRemaining;
            report.Summary.BehavioralEvidenceMissing = behavioralEvidenceMissing;
            report.Summary.BehavioralEvidenceStale = behavioralEvidenceStale;
            report.BehavioralBlockersExhausted = exhaustedBlockers > 0 && exhaustedBlockers == states.Count(s => s.State == BehavioralState.Blocked);
        }

        if (string.IsNullOrWhiteSpace(ledgerPath))
        {
            if (inventory.Count > 0)
            {
                examplesUnreviewed = inventory.Count;
                behavioralEvidenceMissing = inventory.Count;
                report.Errors.Add(new Diagnostic("BEHAVIORAL_LEDGER_MISSING", null, null,
                    $"Operation '{options.Operation}' requires a behavioral review ledger covering all {inventory.Count} in-scope example(s). Materialize one with --init-behavioral-ledger <temp-path> and pass --behavioral-ledger <temp-path> on final validation."));
            }

            CommitSummary();
            return states;
        }

        var fullPath = Path.GetFullPath(ledgerPath, repoRoot);
        var displayLedgerPath = IsInsideDirectory(fullPath, repoRoot) ? Rel(repoRoot, fullPath) : fullPath;
        report.BehavioralLedgerPath = displayLedgerPath;

        if (!File.Exists(fullPath))
        {
            examplesUnreviewed = inventory.Count;
            behavioralEvidenceMissing = inventory.Count;
            report.Errors.Add(new Diagnostic("BEHAVIORAL_LEDGER_MISSING", displayLedgerPath, null,
                $"The behavioral review ledger does not exist at '{displayLedgerPath}'."));
            CommitSummary();
            return states;
        }

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(File.ReadAllText(fullPath), new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip
            });
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            examplesUnreviewed = inventory.Count;
            behavioralEvidenceMissing = inventory.Count;
            report.Errors.Add(new Diagnostic("BEHAVIORAL_LEDGER_INVALID", displayLedgerPath, null,
                $"Unable to parse behavioral review ledger: {ex.Message}"));
            CommitSummary();
            return states;
        }

        using (doc)
        {
            var rootEl = doc.RootElement;
            if (rootEl.ValueKind != JsonValueKind.Object ||
                !rootEl.TryGetProperty("schemaVersion", out var schemaEl) ||
                schemaEl.ValueKind != JsonValueKind.Number ||
                schemaEl.GetInt32() != 1 ||
                !rootEl.TryGetProperty("examples", out var examplesEl) ||
                examplesEl.ValueKind != JsonValueKind.Array)
            {
                examplesUnreviewed = inventory.Count;
                behavioralEvidenceMissing = inventory.Count;
                report.Errors.Add(new Diagnostic("BEHAVIORAL_LEDGER_INVALID", displayLedgerPath, null,
                    "The behavioral review ledger must be a JSON object with schemaVersion 1 and an 'examples' array."));
                CommitSummary();
                return states;
            }

            ValidateLedgerScope(rootEl, displayLedgerPath, options, repoRoot, docfxPath, scope, report);

            var entriesById = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
            var duplicateIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var ledgerIndex = 0;

            foreach (var entry in examplesEl.EnumerateArray())
            {
                ledgerIndex++;
                if (entry.ValueKind != JsonValueKind.Object)
                {
                    report.Errors.Add(new Diagnostic("BEHAVIORAL_LEDGER_INVALID", displayLedgerPath, null,
                        $"Behavioral ledger entry #{ledgerIndex} must be a JSON object."));
                    continue;
                }

                var entryId = ReadJsonString(entry, "exampleId")?.Trim();
                if (string.IsNullOrWhiteSpace(entryId))
                {
                    report.Errors.Add(new Diagnostic("BEHAVIORAL_LEDGER_INVALID", displayLedgerPath, null,
                        $"Behavioral ledger entry #{ledgerIndex} is missing a required 'exampleId'."));
                    continue;
                }

                if (!entriesById.TryAdd(entryId, entry) && duplicateIds.Add(entryId))
                {
                    report.Errors.Add(new Diagnostic("BEHAVIORAL_LEDGER_DUPLICATE", displayLedgerPath, null,
                        $"Duplicate behavioral ledger entries found for example '{entryId}'. Deduplicate the ledger; duplicate records cannot inflate review coverage.",
                        uid: ReadJsonString(entry, "uid")));
                }
            }

            var inventoryIds = new HashSet<string>(inventory.Select(i => i.ExampleId), StringComparer.OrdinalIgnoreCase);
            foreach (var ledgerId in entriesById.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase))
            {
                if (!inventoryIds.Contains(ledgerId))
                {
                    report.Errors.Add(new Diagnostic("BEHAVIORAL_LEDGER_ORPHANED", displayLedgerPath, null,
                        $"Behavioral ledger contains example '{ledgerId}' which is not present in the authoritative in-scope inventory."));
                }
            }

            var ledgerDirectory = Path.GetDirectoryName(fullPath) ?? repoRoot;

            foreach (var inv in inventory)
            {
                if (inv.ExecutionTopology == "invalid-source-context")
                {
                    // The fast gate reports SAMPLE_CONTEXT_INVALID. No ledger disposition can certify this display.
                    examplesUnreviewed++;
                    behavioralEvidenceMissing++;
                    Track(inv, BehavioralState.Unreviewed, "Repair the invalid source binding before reviewing behavior.");
                    continue;
                }

                if (duplicateIds.Contains(inv.ExampleId))
                {
                    examplesUnreviewed++;
                    behavioralEvidenceMissing++;
                    Track(inv, BehavioralState.Unreviewed, $"Example '{inv.ExampleId}' has duplicate ledger entries.");
                    continue;
                }

                if (!entriesById.TryGetValue(inv.ExampleId, out var entry))
                {
                    examplesUnreviewed++;
                    behavioralEvidenceMissing++;
                    report.Errors.Add(new Diagnostic("BEHAVIORAL_REVIEW_INCOMPLETE", inv.File, NamespaceFromUid(inv.Uid),
                        $"In-scope example '{inv.ExampleId}' is missing from the behavioral review ledger.",
                        uid: inv.Uid));
                    Track(inv, BehavioralState.Unreviewed);
                    continue;
                }

                var openFindings = CountOpenBehavioralFindings(entry);
                if (openFindings > 0)
                {
                    behavioralFindingsRemaining += openFindings;
                    report.Errors.Add(new Diagnostic("BEHAVIORAL_FINDING_UNRESOLVED", inv.File, NamespaceFromUid(inv.Uid),
                        $"Example '{inv.ExampleId}' has {openFindings} unresolved behavioral finding(s).",
                        uid: inv.Uid));
                }

                var disposition = ReadJsonString(entry, "disposition")?.Trim().ToLowerInvariant();
                if (string.IsNullOrWhiteSpace(disposition))
                {
                    examplesUnreviewed++;
                    behavioralEvidenceMissing++;
                    report.Errors.Add(new Diagnostic("BEHAVIORAL_LEDGER_INVALID", inv.File, NamespaceFromUid(inv.Uid),
                        $"Example '{inv.ExampleId}' is missing a valid 'disposition'.",
                        uid: inv.Uid));
                    Track(inv, BehavioralState.Unreviewed);
                    continue;
                }

                switch (disposition)
                {
                    case "unreviewed":
                        examplesUnreviewed++;
                        behavioralEvidenceMissing++;
                        report.Errors.Add(new Diagnostic("BEHAVIORAL_REVIEW_INCOMPLETE", inv.File, NamespaceFromUid(inv.Uid),
                            $"Example '{inv.ExampleId}' remains unreviewed in the behavioral ledger.",
                            uid: inv.Uid));
                        Track(inv, BehavioralState.Unreviewed);
                        continue;

                    case "unresolved-finding":
                        examplesReviewed++;
                        if (openFindings == 0)
                        {
                            behavioralFindingsRemaining++;
                            report.Errors.Add(new Diagnostic("BEHAVIORAL_FINDING_UNRESOLVED", inv.File, NamespaceFromUid(inv.Uid),
                                $"Example '{inv.ExampleId}' is marked 'unresolved-finding' and must be repaired before completion.",
                                uid: inv.Uid));
                        }

                        Track(inv, BehavioralState.UnresolvedFinding);
                        continue;

                    case "unavailable-execution":
                        if (TrackStale(entry, inv))
                        {
                            continue;
                        }

                        examplesReviewed++;
                        if (openFindings > 0)
                        {
                            Track(inv, BehavioralState.UnresolvedFinding, OpenFindingDetail(openFindings));
                            continue;
                        }

                        behavioralEvidenceMissing++;
                        var reason = ReadJsonString(entry, "unavailabilityReason") ?? ReadJsonString(entry, "actualObservation");
                        var reasonDetail = string.IsNullOrWhiteSpace(reason)
                            ? "No unavailability reason was recorded."
                            : $"Reason: {reason.Trim()}";
                        report.Errors.Add(new Diagnostic("BEHAVIORAL_EVIDENCE_UNAVAILABLE", inv.File, NamespaceFromUid(inv.Uid),
                            $"Execution evidence for example '{inv.ExampleId}' is unavailable and cannot satisfy unconditional completion. {reasonDetail}",
                            uid: inv.Uid));

                        // Only a concrete, recorded reason makes an example blocked; anything vaguer stays active work.
                        if (IsSubstantiveBehavioralText(reason, 8))
                        {
                            Track(inv, BehavioralState.Blocked, reason!.Trim());
                            if (options.BuildApiModel && options.ValidateSamples && options.VerifyDocfxBuild && DocfxWorkPackets.RecoveryAttemptsExhausted(entry))
                            {
                                exhaustedBlockers++;
                            }
                        }
                        else
                        {
                            Track(inv, BehavioralState.EvidenceMissing);
                        }

                        continue;

                    case "verified-behavior":
                    case "source-reviewed-only":
                        break;

                    default:
                        examplesUnreviewed++;
                        behavioralEvidenceMissing++;
                        report.Errors.Add(new Diagnostic("BEHAVIORAL_LEDGER_INVALID", inv.File, NamespaceFromUid(inv.Uid),
                            $"Example '{inv.ExampleId}' has unsupported disposition '{disposition}'. Expected verified-behavior, source-reviewed-only, unresolved-finding, unavailable-execution, or unreviewed.",
                            uid: inv.Uid));
                        Track(inv, BehavioralState.Unreviewed);
                        continue;
                }

                // 1. Check staleness against the live authoritative inventory (source, claim, dependency, recipe, topology, file).
                if (TrackStale(entry, inv))
                {
                    continue;
                }

                // 2. Validate required reasoning evidence fields.
                var missingFields = CollectMissingReasoningFields(entry);
                if (missingFields.Count > 0)
                {
                    behavioralEvidenceMissing++;
                    report.Errors.Add(new Diagnostic("BEHAVIORAL_EVIDENCE_MISSING", inv.File, NamespaceFromUid(inv.Uid),
                        $"Behavioral evidence for example '{inv.ExampleId}' is missing substantive field(s): {string.Join(", ", missingFields)}.",
                        uid: inv.Uid));
                    Track(inv, BehavioralState.EvidenceMissing);
                    continue;
                }

                // 2b. When applicable consumer API candidates exist for this documented type, require that
                //     their suitability was assessed (either by invoking an established candidate in the
                //     example or by recording why lower-level composition is intentional in authoritativeEvidence
                //     or findings). Never attempt to deterministically judge semantic suitability.
                if (!ValidateConsumerApiCandidateAssessments(entry, inv, report))
                {
                    behavioralEvidenceMissing++;
                    Track(inv, BehavioralState.EvidenceMissing);
                    continue;
                }

                // 3. Enforce execution topology obligations.
                if (disposition == "source-reviewed-only")
                {
                    examplesReviewed++;
                    examplesSourceReviewedOnly++;
                    if (inv.ExecutionApplicable)
                    {
                        behavioralEvidenceMissing++;
                        report.Errors.Add(new Diagnostic("BEHAVIORAL_EXECUTION_REQUIRED", inv.File, NamespaceFromUid(inv.Uid),
                            $"Example '{inv.ExampleId}' has executable topology '{inv.ExecutionTopology}' and cannot close as 'source-reviewed-only'. Compare actual execution output against the expectation or mark 'unavailable-execution' if blocked.",
                            uid: inv.Uid));
                        Track(inv, BehavioralState.EvidenceMissing);
                    }
                    else
                    {
                        Track(inv, openFindings > 0 ? BehavioralState.UnresolvedFinding : BehavioralState.SourceReviewed,
                            OpenFindingDetail(openFindings));
                    }

                    continue;
                }

                // disposition == "verified-behavior"
                if (!ValidateVerifiedBehaviorEntry(entry, inv, options, ledgerDirectory, repoRoot, report))
                {
                    behavioralEvidenceMissing++;
                    Track(inv, BehavioralState.EvidenceMissing);
                    continue;
                }

                examplesReviewed++;
                if (openFindings == 0)
                {
                    examplesBehaviorVerified++;
                }

                Track(inv, openFindings > 0 ? BehavioralState.UnresolvedFinding : BehavioralState.Verified,
                    OpenFindingDetail(openFindings));
            }
        }

        CommitSummary();
        return states;

        static string OpenFindingDetail(int openFindings) =>
            openFindings > 0 ? $"{openFindings} recorded finding(s) are still open." : string.Empty;
    }

    internal static bool IsPreservableEntry(JsonElement prev, BehavioralInventoryItem item)
    {
        var prevCandidatesSha = ReadJsonString(prev, "consumerApiCandidatesSha256");
        var candidatesMatch = !item.CandidatesEvaluated ||
            (string.IsNullOrEmpty(item.ConsumerApiCandidatesSha256)
                ? string.IsNullOrEmpty(prevCandidatesSha)
                : string.Equals(prevCandidatesSha, item.ConsumerApiCandidatesSha256, StringComparison.OrdinalIgnoreCase));

        return ExecutionMatches(prev, item) &&
               string.Equals(ReadJsonString(prev, "claimSha256"), item.ClaimSha256, StringComparison.OrdinalIgnoreCase) &&
               candidatesMatch;
    }

    // Transport results and captures depend on these inputs. The comparison also depends on the claim and assessed APIs.
    private static bool ExecutionMatches(JsonElement prev, BehavioralInventoryItem item) =>
               string.Equals(ReadJsonString(prev, "sourceSha256"), item.SourceSha256, StringComparison.OrdinalIgnoreCase) &&
               string.Equals(ReadJsonString(prev, "dependencySha256"), item.DependencySha256, StringComparison.OrdinalIgnoreCase) &&
               string.Equals(ReadJsonString(prev, "recipeSha256"), item.RecipeSha256, StringComparison.OrdinalIgnoreCase) &&
               string.Equals(ReadJsonString(prev, "executionTopology"), item.ExecutionTopology, StringComparison.OrdinalIgnoreCase) &&
               string.Equals(NormalizeDocfxPath(ReadJsonString(prev, "file") ?? string.Empty), item.File, StringComparison.OrdinalIgnoreCase);

    internal static void ValidateLedgerScope(
        JsonElement rootEl,
        string displayLedgerPath,
        Options options,
        string repoRoot,
        string docfxPath,
        BehavioralLedgerScope scope,
        Report report)
    {
        var ledgerDocfx = ReadJsonString(rootEl, "docfxPath");
        var expectedDocfx = NormalizeDocfxPath(Rel(repoRoot, docfxPath));
        if (!string.IsNullOrWhiteSpace(ledgerDocfx) &&
            !string.Equals(NormalizeDocfxPath(ledgerDocfx), expectedDocfx, StringComparison.OrdinalIgnoreCase))
        {
            report.Errors.Add(new Diagnostic("BEHAVIORAL_LEDGER_SCOPE_MISMATCH", displayLedgerPath, null,
                $"Behavioral ledger targets docfxPath '{ledgerDocfx}', which does not match active DocFX config '{expectedDocfx}'."));
        }

        var ledgerScopeMode = ReadJsonString(rootEl, "scopeMode");
        var ledgerScopeKind = ReadJsonString(rootEl, "scopeKind");
        var ledgerChangedOnly = rootEl.TryGetProperty("changedOnly", out var coEl) && coEl.ValueKind == JsonValueKind.True;
        var ledgerSelectedUids = ReadJsonStringArray(rootEl, "selectedUids")
            .Distinct(StringComparer.Ordinal)
            .OrderBy(u => u, StringComparer.Ordinal)
            .ToList();
        var ledgerSelectedProjects = ReadJsonStringArray(rootEl, "selectedProjects")
            .Select(NormalizeDocfxPath)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (scope.Mode == "full" && !options.ChangedOnly)
        {
            if ((!string.IsNullOrWhiteSpace(ledgerScopeMode) && !string.Equals(ledgerScopeMode, "full", StringComparison.OrdinalIgnoreCase)) ||
                ledgerChangedOnly ||
                ledgerSelectedUids.Count > 0)
            {
                report.Errors.Add(new Diagnostic("BEHAVIORAL_LEDGER_SCOPE_MISMATCH", displayLedgerPath, null,
                    $"Behavioral ledger scope (scopeMode='{ledgerScopeMode ?? "unknown"}', selectedUids=[{string.Join(", ", ledgerSelectedUids)}], changedOnly={ledgerChangedOnly.ToString().ToLowerInvariant()}) is narrower than the requested repository-wide repair scope."));
            }
        }
        else if (scope.HasUidScope)
        {
            var expectedUids = scope.CanonicalSelectors
                .Distinct(StringComparer.Ordinal)
                .OrderBy(u => u, StringComparer.Ordinal)
                .ToList();
            var modeMismatch = !string.IsNullOrWhiteSpace(ledgerScopeMode) &&
                               !string.Equals(ledgerScopeMode, "scoped", StringComparison.OrdinalIgnoreCase);
            var kindMismatch = !string.IsNullOrWhiteSpace(ledgerScopeKind) &&
                               !string.Equals(ledgerScopeKind, "uid", StringComparison.OrdinalIgnoreCase);
            var uidsMismatch = !ledgerSelectedUids.SequenceEqual(expectedUids, StringComparer.Ordinal);
            if (modeMismatch || kindMismatch || uidsMismatch)
            {
                report.Errors.Add(new Diagnostic("BEHAVIORAL_LEDGER_SCOPE_MISMATCH", displayLedgerPath, null,
                    $"Behavioral ledger scope (scopeMode='{ledgerScopeMode ?? "unknown"}', selectedUids=[{string.Join(", ", ledgerSelectedUids)}]) does not match requested UID scope (selectedUids=[{string.Join(", ", expectedUids)}]). Re-initialize and reconcile the ledger with the exact same --uid arguments."));
            }
        }
        else if (scope.ScopeRestricted)
        {
            var expectedProjects = scope.SelectedProjectPaths
                .Select(p => NormalizeDocfxPath(Rel(repoRoot, p)))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                .ToList();
            var modeMismatch = !string.IsNullOrWhiteSpace(ledgerScopeMode) &&
                               !string.Equals(ledgerScopeMode, scope.Mode, StringComparison.OrdinalIgnoreCase);
            var projectsMismatch = ledgerSelectedProjects.Count > 0 &&
                                   !ledgerSelectedProjects.SequenceEqual(expectedProjects, StringComparer.OrdinalIgnoreCase);
            if (modeMismatch || ledgerSelectedUids.Count > 0 || projectsMismatch)
            {
                report.Errors.Add(new Diagnostic("BEHAVIORAL_LEDGER_SCOPE_MISMATCH", displayLedgerPath, null,
                    $"Behavioral ledger scope (scopeMode='{ledgerScopeMode ?? "unknown"}', selectedProjects=[{string.Join(", ", ledgerSelectedProjects)}], selectedUids=[{string.Join(", ", ledgerSelectedUids)}]) does not match requested project scope (scopeMode='{scope.Mode}', selectedProjects=[{string.Join(", ", expectedProjects)}])."));
            }
        }
    }

    internal static List<string> CollectStaleReasons(JsonElement entry, BehavioralInventoryItem inv)
    {
        var staleReasons = new List<string>();
        if (!string.Equals(ReadJsonString(entry, "sourceSha256"), inv.SourceSha256, StringComparison.OrdinalIgnoreCase))
        {
            staleReasons.Add("sourceSha256");
        }

        if (!string.Equals(ReadJsonString(entry, "claimSha256"), inv.ClaimSha256, StringComparison.OrdinalIgnoreCase))
        {
            staleReasons.Add("claimSha256");
        }

        if (!string.Equals(ReadJsonString(entry, "dependencySha256"), inv.DependencySha256, StringComparison.OrdinalIgnoreCase))
        {
            staleReasons.Add("dependencySha256");
        }

        if (!string.Equals(ReadJsonString(entry, "recipeSha256"), inv.RecipeSha256, StringComparison.OrdinalIgnoreCase))
        {
            staleReasons.Add("recipeSha256");
        }

        if (!string.Equals(ReadJsonString(entry, "executionTopology"), inv.ExecutionTopology, StringComparison.OrdinalIgnoreCase))
        {
            staleReasons.Add("executionTopology");
        }

        var recordedFile = ReadJsonString(entry, "file");
        if (!string.IsNullOrWhiteSpace(recordedFile) &&
            !string.Equals(NormalizeDocfxPath(recordedFile), inv.File, StringComparison.OrdinalIgnoreCase))
        {
            staleReasons.Add("file");
        }

        var recordedCandidatesSha = ReadJsonString(entry, "consumerApiCandidatesSha256");
        if (inv.CandidatesEvaluated &&
            !string.IsNullOrWhiteSpace(recordedCandidatesSha) &&
            !string.Equals(recordedCandidatesSha, inv.ConsumerApiCandidatesSha256 ?? string.Empty, StringComparison.OrdinalIgnoreCase))
        {
            staleReasons.Add("consumerApiCandidatesSha256");
        }

        return staleReasons;
    }

    private static List<string> CollectMissingReasoningFields(JsonElement entry)
    {
        var missingFields = new List<string>();
        if (!IsSubstantiveBehavioralText(ReadJsonString(entry, "documentedOperation"), 4))
        {
            missingFields.Add("documentedOperation");
        }

        if (!IsSubstantiveBehavioralText(ReadJsonString(entry, "consumerScenario"), 10))
        {
            missingFields.Add("consumerScenario");
        }

        if (!IsSubstantiveBehavioralText(ReadJsonString(entry, "authoritativeEvidence"), 5))
        {
            missingFields.Add("authoritativeEvidence");
        }

        if (!IsSubstantiveBehavioralText(ReadJsonString(entry, "expectedObservation"), 8))
        {
            missingFields.Add("expectedObservation");
        }

        return missingFields;
    }

    private static bool ValidateConsumerApiCandidateAssessments(
        JsonElement entry,
        BehavioralInventoryItem inv,
        Report report)
    {
        if (inv.ConsumerApiCandidates.Count == 0)
        {
            return true;
        }

        var unassessedGroups = new List<string>();
        var directGroup = inv.ConsumerApiCandidates.Where(c => c.RelationshipScope == "direct").ToList();
        if (directGroup.Count > 0 &&
            !directGroup.Any(c => inv.InvokedConsumerApiIdentities.Contains(c.MethodIdentity)) &&
            !HasRecordedConsumerApiAssessment(entry, directGroup))
        {
            unassessedGroups.Add($"direct consumer API candidate(s) [{string.Join(", ", directGroup.Take(5).Select(c => $"{SimpleNameFromUid(c.DeclaringType)}.{c.MethodName}"))}]");
        }

        var relatedGroup = inv.ConsumerApiCandidates.Where(c => c.RelationshipScope == "related").ToList();
        if (relatedGroup.Count > 0 &&
            !relatedGroup.Any(c => inv.InvokedConsumerApiIdentities.Contains(c.MethodIdentity)) &&
            !HasRecordedConsumerApiAssessment(entry, relatedGroup))
        {
            unassessedGroups.Add($"companion/related consumer API candidate(s) [{string.Join(", ", relatedGroup.Take(5).Select(c => $"{SimpleNameFromUid(c.DeclaringType)}.{c.MethodName}"))}]");
        }

        if (unassessedGroups.Count > 0)
        {
            report.Errors.Add(new Diagnostic("BEHAVIORAL_EVIDENCE_MISSING", inv.File, NamespaceFromUid(inv.Uid),
                $"Behavioral review for example '{inv.ExampleId}' did not assess discovered {string.Join(" and ", unassessedGroups)}. Adopt a suitable established public consumer API or record why lower-level composition is intentional in 'authoritativeEvidence' or 'findings'.",
                uid: inv.Uid));
            return false;
        }

        return true;
    }

    private static bool ValidateVerifiedBehaviorEntry(
        JsonElement entry,
        BehavioralInventoryItem inv,
        Options options,
        string ledgerDirectory,
        string repoRoot,
        Report report)
    {
        var actualObservation = ReadJsonString(entry, "actualObservation");
        if (!IsSubstantiveBehavioralText(actualObservation, 8))
        {
            report.Errors.Add(new Diagnostic("BEHAVIORAL_EVIDENCE_MISSING", inv.File, NamespaceFromUid(inv.Uid),
                $"Example '{inv.ExampleId}' is marked 'verified-behavior' without a substantive 'actualObservation'.",
                uid: inv.Uid));
            return false;
        }

        if (IsTransportOnlyObservation(actualObservation!))
        {
            report.Errors.Add(new Diagnostic("BEHAVIORAL_TRANSPORT_ONLY_REJECTED", inv.File, NamespaceFromUid(inv.Uid),
                $"Example '{inv.ExampleId}' recorded only process exit or transport status in 'actualObservation' ('{actualObservation!.Trim()}'). Compare actual observed behavior against the documented expectation.",
                uid: inv.Uid));
            return false;
        }

        var evidenceLocation = ReadJsonString(entry, "observationEvidencePath")?.Trim();
        var executionCommand = ReadJsonString(entry, "executionCommand")?.Trim();
        if (!string.IsNullOrWhiteSpace(evidenceLocation))
        {
            var resolvedEvidence = ResolveEvidencePath(evidenceLocation, ledgerDirectory, repoRoot);
            if (!File.Exists(resolvedEvidence) || new FileInfo(resolvedEvidence).Length == 0)
            {
                report.Errors.Add(new Diagnostic("BEHAVIORAL_EVIDENCE_MISSING", inv.File, NamespaceFromUid(inv.Uid),
                    $"Example '{inv.ExampleId}' references missing or empty observation evidence at '{evidenceLocation}'.",
                    uid: inv.Uid));
                return false;
            }
        }
        else if (string.IsNullOrWhiteSpace(executionCommand))
        {
            report.Errors.Add(new Diagnostic("BEHAVIORAL_EVIDENCE_MISSING", inv.File, NamespaceFromUid(inv.Uid),
                $"Example '{inv.ExampleId}' is marked 'verified-behavior' without 'observationEvidencePath' or 'executionCommand'.",
                uid: inv.Uid));
            return false;
        }

        if (options.CsrunRequested && inv.ApplicableTransports.Count > 0)
        {
            var unverifiedTransports = new List<string>();
            var hasTransportMap = entry.TryGetProperty("transportStatus", out var tsEl) && tsEl.ValueKind == JsonValueKind.Object;
            foreach (var transport in inv.ApplicableTransports)
            {
                var statusVal = hasTransportMap ? ReadJsonString(tsEl, transport) : null;
                if (!string.Equals(statusVal, "Verified", StringComparison.OrdinalIgnoreCase))
                {
                    unverifiedTransports.Add($"{transport}={statusVal ?? "missing"}");
                }
            }

            if (unverifiedTransports.Count > 0)
            {
                report.Errors.Add(new Diagnostic("BEHAVIORAL_TRANSPORT_UNVERIFIED", inv.File, NamespaceFromUid(inv.Uid),
                    $"Example '{inv.ExampleId}' under operation '{options.Operation}' has unverified applicable transport(s): {string.Join(", ", unverifiedTransports)}.",
                    uid: inv.Uid));
                return false;
            }
        }

        return true;
    }
}
