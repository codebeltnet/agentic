# Repair existing documentation and verify behavior

## Assemble the packet queue

Before editing, run `dnx Codebelt.Agentic.Cli --yes -- docfx --repo-root <root> --operation <repair|repair-csrun> [<scope-flags>] --next-packet`. It creates or resumes the behavioral review ledger and prints the next small packet of work. When the request targets specific types, members, namespaces, or individual examples, pass repeatable `--uid <uid-or-uid#ordinal>` arguments (for example `--uid Cuemon.Data.TokenBuilder --uid Cuemon.AspNetCore.Mvc.Filters.Diagnostics.ServerTimingFilter`); use repeatable `--project <hint>` only when targeting whole projects, and omit scope flags for repository-wide invocations. Never substitute `--changed-only` for `--uid` — explicitly selected unchanged examples must stay in scope — and never use `--operation validate` as a completion path for repair. The tooling enumerates every in-scope example from the authoritative inventory — including untouched pages with zero deterministic diagnostics, passing compilation or cached transport logs — and tags `changedPriority` without narrowing scope. Key work by project, UID, page and fence ordinal. For every selected packet take the union of:

- Current validator diagnostics, including follow-on diagnostics after structural fixes.
- Documentation, sample, API or dependency changes since the task's base (for a PR use its merge base with the target branch), plus staged, unstaged and untracked work. Inspect the previous scenario before converting it.
- Every supplied review finding. Map each finding to its affected fence, including duplicates. Record repaired, already resolved or inapplicable with concrete evidence, or unresolved.
- Every in-scope example lacking a current passing behavioral comparison. Enumerate existing fences from the materialized ledger, including untouched files. A compile result, timestamp or previous transport pass alone supplies no comparison.

Deduplicate inspections, retaining all reasons and finding identities. Prioritize `changedPriority` entries within packets without dropping untouched examples. A missing baseline or empty diff still leaves the inventory and findings available.

## Work one packet at a time

The packet response tells you everything needed for the next step: the examples with their current `revision`, why each one is listed, open findings, consumer APIs to assess, and ready-to-run commands. The full ledger can be several megabytes, so do not read or edit it by hand.

1. Check every example in the packet as described below. Write expectations down before opening captures or running anything.
2. Repair what is wrong. Run `commands.compileCheck` on the changed examples, and for `repair csrun` also `commands.runActions`.
3. Review the repaired examples again in a separate pass.
4. If any file changed since the packet was printed, run `commands.refresh`. It returns the same packet with new revisions, because a review is accepted only for the revision it was written against.
5. Write `commands.reviewFile` and run `commands.save`. Exit code 1 means that some reviews were refused. Use `saved` to find and correct them. Accepted reviews are already stored. Use the reconciled response to report progress and immediately execute its next action.

Use the packet commands for focused verification. Defer repository-wide builds, tests, sample compilation and DocFX verification until the current queue offers `commands.finalGate`. Read `phase` for the next action.

| `phase` | What to do |
| --- | --- |
| `review` | Review the packet. Changed examples come first, and unchanged examples follow. Stale evidence returns here by itself. |
| `repair-findings` | Every example was reviewed. Fix the open findings in the packet. |
| `repair-diagnostics` | Fix the listed documentation problems, then run `commands.refresh`. |
| `retry-blocked` | Try something other than the listed attempts to remove each blocker, and capture the output. |
| `ledger-issues` | A removed example still has an open finding. Settle it. |
| `blocked` | Only blockers remain, and at least two different attempts to remove each one failed. Run `commands.finalGate` against the current files. Repair any independent diagnostics it finds. Report an incomplete outcome when the current final report has `nextAction.stopAllowed: true` and names exhausted external blockers. |
| `final-gate` | The current inventory and ledger are reconciled and every example has current evidence. Run the required repository checks and `commands.finalGate`. Follow the final report's `nextAction`. |
| `command-error` | Nothing was changed. Correct the input that `errors` names. |

A blocked review needs a `recoveryAttempt` with the `action`, the exact `command`, its failing `exitCode`, and the `evidencePath` of the captured output. An attempt counts once. The same command, an old capture, or a capture that was changed or deleted later does not count, and the example stays in the queue.

If a failed transport prevents the generator from publishing a packet's run actions, rerun with individual `--uid=<exampleId>` selectors so independent examples can finish. For the blocked example, generate valid deliverables without runtime verification where possible, and record only the transport results actually observed. An unresolved behavioral finding remains repair work even when execution for that example is blocked.

A packet names only the first consumer APIs of an example. When it says that there are more, run `commands.consumerApis` with the `exampleId`. It lists all of them for that one example and changes nothing, so the ledger does not have to be opened.

The packet size adapts to the code and is at most 15 examples. Use `--packet-size <1-15>` for smaller or larger packets and `--retry-blocked` to return to blocked examples early. By default the ledger lives in an existing Git-ignored `.bot/` directory, or else in the temp directory, under a name that belongs to this repository, operation and scope.

## Check one example

Before reviewing or modifying any example involving framework integration, dependency injection, authentication, middleware, or hosting, load [example architecture](example-architecture.md) so registration ownership, request scopes, hosting lifecycle, and pipeline semantics are checked against authoritative usage.

1. Read the lead, fence, output comments and associated recipe. Before opening runtime captures or executing the example, record the intended consumer scenario, inputs and expected observations from authoritative C# source, public contracts or maintained consumer examples and tests for this version and overload, and compare the example's registration, configuration and acquisition patterns against established public APIs and maintained consumer examples. Cite concrete source paths. For variable data use a stable property or relationship. Revise an expectation only when authoritative evidence establishes the original expectation was wrong, and record the reason with that evidence.
2. Trace from the actual entry point. Check every promised branch runs, loops have the correct nesting and counts, and state is observed while valid. Follow data from the call through to the returned object, response, stream, emitted event or assertion. Would the example still appear successful if the documented operation were removed? If yes, inspect what the output actually measures.
3. Execute the example in a representative context or inspect a current capture. Compare values, cardinality, order and labels against the expectation. Inspect the promised response body, state changes and side effects as applicable. Confirm that the intended operation completes, including successful requests in an authentication scenario. An example that compiles, executes and produces correct output is not necessarily an example of recommended consumer usage: ignored configuration, truncated values, unexpected failures, incomplete scenarios and unjustified manual reconstruction of an established public consumer API are all repair findings even with exit code 0. When the materialized ledger lists `consumerApiCandidates` for the documented type, assess their suitability rather than assuming every candidate fits every scenario: either adopt a suitable established consumer API or record a substantive rationale for intentional lower-level composition naming the assessed candidate(s) in `authoritativeEvidence` or `findings`. Reconciliation enforces that this assessment was recorded without deterministically judging semantic suitability.
4. Establish correctness and idiomatic consumer usage first; the requirements to preserve in-flight work, keep already-correct examples intact and make the smallest correction apply after both have been established. Adopt established public consumer APIs—including from necessary published companion packages per [example architecture](example-architecture.md#discover-consumer-usage)—rather than preserving manual reconstruction to minimize package dependencies or diff size. Preserve host, runner and assembly boundaries, never rewrite the lead, comments or expected output to accommodate defective execution, and apply [consumer engineering checks](example-architecture.md#preserve-responsibilities) to changed code and any formerly dormant branch the repair activates.

## Critically review the final repair

Once a small, coherent packet is repaired, review its modified examples in a distinct pass before assigning a passing disposition. Prefer an independent reviewer context where supported and authorized, otherwise switch from authoring to a distinct critical review. Read the final diff, documented claims, authoritative evidence and actual observations together. Ask whether the repair introduced a defect, weakened the scenario, retained unjustified manual reconstruction of an established consumer API or demonstrates usage a consumer should avoid. Return failures to repair and review again. Apply this pass to modified examples, including prose-only repairs.

## Reconcile evidence after edits

Keep a comparison tied to the revision actually reviewed. After editing source, prose, expected output, dependencies, recipes or execution topology, reconcile against the live inventory before carrying forward any passing disposition. `commands.refresh` resets stale entries while preserving their findings (`--init-behavioral-ledger` does the same with a full report). You can also reconcile the existing ledger with `--behavioral-ledger` to see stale diagnostics. Never copy fresh hashes onto an earlier comparison. Reassess known relevant edits even if they fall outside the inventory fingerprints.

Compare the execution inputs independently of the claim. A prose-only change invalidates the comparison. Reuse the packet's retained transport results and `observationEvidencePath` when the capture's provenance still matches and it measures the current claim. Obtain fresh evidence when execution inputs change or the capture cannot answer the claim. Regenerate affected assets for `repair csrun` and verify each applicable transport independently.

Record the final `documentedOperation`, `consumerScenario`, `authoritativeEvidence`, `expectedObservation`, `actualObservation`, `observationEvidencePath` (or `executionCommand`), `transportStatus` and `findings` in the review file, and save it with `commands.save`. Assign `verified-behavior` after a passing comparison and applicable final review. Use `source-reviewed-only` for eligible non-executable/project-bound topologies, `unresolved-finding` for defects and `unavailable-execution` for blocked runtime checks.

If final checks expose another repair or any relevant file changes afterward, use `commands.refresh` or the report's next command with the same operation, scope and ledger. Finish reopened work, then get and run `commands.finalGate` again. Report the actual `operation`, `selectedUids` when UID-scoped, `behaviorReviewRequired`, behavioral review counts, outstanding obligations and `canClaimCompletion`. A scoped repair closes at `scoped-passed` with `canClaimCompletion: false`.
