# Large releases and resumable runs

Read this when a release scope or an existing draft is too large to hold in working context, or when a run resumes after an interruption. It changes how the work is organized, not what it must establish: complete commit coverage, net-diff reconciliation, entity and package classification, section validation, factual review, publication protection, and historical changelog integrity all still apply. Size is never a reason to stop; see the completion contract in `SKILL.md`.

## Checkpoint workspace

Keep large inventories in one checkpoint directory per resolved scope instead of in working context, and never in the repository's tracked tree:

- `<system temp>/git-keep-a-changelog/<repository folder>-<first 12 of merge_base>-<first 12 of head_commit>/`, or
- the same name under `.bot/git-keep-a-changelog-workspace/` when the repository already has a `.bot/` directory that Git ignores (`git check-ignore -q .bot/probe` exits 0).

Write plain files; no tool or schema is required:

| File | Holds |
|---|---|
| `scope.json` | The scope resolver's stdout, verbatim. |
| `pending.txt` | Only when pending changes are included: the approved selection (`all`, or the Step 3 `Custom` narrowing such as `staged only`) and the selected paths, one per line, then `git status --porcelain=v2 --untracked-files=all`, the `git hash-object --stdin` of `git diff --binary <head_commit>`, and the `git hash-object` of each included untracked file. |
| `paths.txt` | The Step 4a inventory, one path per line (`M`). |
| `entities.json` | The batched entity resolver result. |
| `commits.txt` | `git rev-list --reverse <history_range>` (`N`), each line marked once read. |
| `ledger.md` | One row per outcome: entity and scope, base state, final state, evidence location, section, and status. |
| `draft.md` | Each existing draft bullet with its status: unverified, kept, rewritten, consolidated, or dropped with the reason. |
| `progress.md` | Completed phases and batches, and the next one to run. |

Update `progress.md` after each completed batch, so an interruption loses at most one batch.

## Reuse only matching evidence

Always run `resolve-release-scope.cs` first; a checkpoint never replaces it. Reuse a checkpoint only when `merge_base`, `head_commit`, `history_range`, `diff_range`, `release_state`, and the pending-change record, including the approved selection and its selected paths, all match the current run exactly. Then resume at the first incomplete phase or batch in `progress.md` and keep its classifications, ledger rows, and verified bullets. On any mismatch, start a new checkpoint: evidence from another scope is not evidence for this one. An earlier report, an earlier `CHANGELOG.md` edit, or a conversation summary is never a checkpoint.

## Process in bounded batches

1. **Classify once.** Write `paths.txt` and run `resolve-release-entity.cs --entities-file paths.txt` once, adding `--include-worktree` when pending changes are included, with stdout redirected to `entities.json`. Read the `[COMPLETE]` totals on stderr and only the rows of the group in progress.
2. **Group related entities.** Group paths into user-facing release entities (Step 4e) and process one group at a time: read its cumulative diff (`git diff <diff_range> -- <group paths>`), list its commits (`git log --format=%H <history_range> -- <group paths>`), write its ledger rows, and verify every draft bullet that cites it in the same pass.
3. **Read history in batches.** Read the commits in `commits.txt` in order, about 25 to 40 at a time, with `git log --no-walk=unsorted --stat --format=medium <batch commits>`. Record which outcomes each batch explains and which claims it contradicts, mark its lines, and work from those notes rather than rereading raw history. A large body can make a batch smaller; no commit is skipped. `N` counts marked lines.
4. **Validate sections once.** Write every cited path with a tab and its proposed section to one file and run the entity resolver with `--entities-file` again. Exit code 2 marks rejected rows with `section_valid: false`; correct those outcomes and recheck only them.
5. **Reuse built tooling.** Invoke the bundled scripts from the skill path every time, so the SDK reuses its cached build. Never copy them or run one process per path.

Independent read-only Git queries for different groups may run in parallel, about four at a time. Writes to the checkpoint and to `CHANGELOG.md` stay sequential.

## Verify draft claims

Load the target heading's existing bullets into `draft.md` as unverified, and verify each while processing the group it cites. Final-state evidence outranks both the draft and commit wording; record each contradiction with the evidence that settles it. Correct or remove an unsupported clause and continue: one bad claim never holds back the independent outcomes. An unverified bullet is remaining work. It is not a blocker, and it never survives into the written entry unverified.

## Finish or resume

Edit `CHANGELOG.md` once the Step 6 coverage line matches, from the ledger and the draft dispositions, then perform the Step 8 review. A run cut short by a host limit leaves `CHANGELOG.md` unedited and the checkpoint current: report it as interrupted, with the checkpoint path and the next batch, never as complete. The next invocation resumes from that checkpoint. Leave the checkpoint in place afterwards; it is outside the repository and is reused only on an exact match.
