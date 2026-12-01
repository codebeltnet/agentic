---
name: git-keep-a-changelog
description: >
  Use when the user wants to create or update `CHANGELOG.md`, follow Keep a Changelog, or finalize a versioned changelog. Treat `ready to release` or `rtr` as triggers only with version context. Do not trigger for GitHub releases, NuGet package notes, commit execution, or bare `yolo`/`auto`.
compatibility: >
  Requires Git and PowerShell 7+ for deterministic branch-scope resolution.
---

# Git Keep A Changelog

![Git Keep A Changelog](https://raw.githubusercontent.com/codebeltnet/agentic/main/skills/git-keep-a-changelog/assets/hero.jpg)

This skill creates or updates `CHANGELOG.md` directly using the Keep a Changelog 1.1.0 structure. It is git-aware, changelog-focused, and optimized for a human-readable release summary rather than generated release-note noise.

## Writing contract

Explain what changed for the reader using verified differences between the release base and final state. Establish facts before choosing release language. A plausible description is insufficient: every factual clause in a bullet or highlight must be supported by inspected evidence.

For each surviving outcome, establish the entity and scope, its before and after state, the evidence location, and the supported effect. Keep this record in context (no repository artifact), draft from it, and review the written text against it. Existing changelog prose and commit messages are claims to check, not facts to carry forward.

Use the most specific wording the evidence supports. When a reason, identity relationship, or user impact is unknown, describe the observed change without it, investigating further only when the missing fact affects classification. Do not fill gaps from naming similarities or familiar migration patterns.

Before drafting prose, build a complete evidence ledger in working context: every changed and included pending path gets a base state, final state, user-facing outcome or evidence-backed omission, and proposed section; every package identity gets its own row; changed source and public documentation split into user-facing sub-outcomes instead of one broad label. Do not start writing until this inventory is reconciled against the final state.

Read `FORMS.md` when pending worktree changes require user confirmation and the host supports native structured input controls. If native structured input is unavailable, use the deterministic plain-text fallback defined there. `FORMS.md` is not used in yolo/auto mode — see **Yolo / Auto Mode** below.

## Yolo / Auto Mode

Only after this skill has been selected by explicit changelog or release-note intent, `yolo` or `auto` in that same request (case-insensitive) enables full-autonomy mode. Bare `yolo` / `auto`, `git bot commit yolo`, and other commit-execution requests do not activate this skill:

- **Skip Step 3's confirmation.** Do not ask the confirmation question. Do not present the `Yes / No / Custom` gate. Still discover and inspect every pending change in Step 4.
- **Include all pending changes automatically.** Staged, unstaged, and untracked files are all treated as part of the release scope without asking.
- **Keep committed history isolated.** Use the same resolved branch ranges and bleed guard as every other invocation.
- **Omit `[Unreleased]` in yolo/auto mode.** Write a concrete release entry without a `## [Unreleased]` heading or `[Unreleased]:` footer link, in new and existing changelogs and on subsequent runs. Both keywords have identical behavior.
- **Make all scope decisions independently.** The user has explicitly delegated judgment. Do not pause for input at any point in the workflow, including the scope-size gate.
- All other quality rules remain in force: the release highlight, SemVer classification, coverage proof, bullet punctuation, and compare-link footer.

## Non-Negotiable Rules

- Create or update `CHANGELOG.md` directly, then stop for user review.
- If `CHANGELOG.md` does not exist, create a compliant one before populating it.
- Read full commit subjects and bodies before writing the changelog.
- Inspect the net diff too; do not infer the release from subjects alone.
- Classify each user-facing release entity from whether it existed at the resolved base before considering intermediate commits or individual files.
- Treat branch or range topology, not author identity, as the scope source of truth. For branch-derived scope, run `scripts/resolve-release-scope.ps1` and use its emitted ranges without widening them; a merge-base is a boundary, not a release commit.
- For every path-backed release entity, run `scripts/resolve-release-entity.ps1` with the emitted `merge_base` and `head_commit`; use its classification instead of inferring `Added`, `Removed`, or `Changed` from commit verbs.
- Before writing each path-backed outcome, rerun that resolver with `-Section <proposed-section>` and require success. Its `allowed_sections` bind the final bullet, including on subsequent runs.
- Include commits from every author/contributor in the selected scope unless the user explicitly asks for an author-filtered changelog.
- If the current branch starts with a version hint such as `v0.3.0/`, use that to target a concrete release heading.
- If a concrete target heading already exists but its matching `vX.Y.Z` tag does not, treat that heading as an unreleased draft: classify from the resolved git result, carry forward only draft outcomes verified against the resolved scope, and never preserve unverified bullets as a second baseline.
- Otherwise, target `## [Unreleased]` unless yolo/auto mode is active; follow Step 2's concrete-version requirement instead.
- Before replacing an existing concrete draft, pass the Step 2 scope-size gate. Never silently drop an existing bullet; each one is kept, rewritten, or dropped with a reason you report.
- Do not write the entry until the Step 6 coverage line shows matching counts.
- Always write a release highlight immediately below the target heading.
- The release highlight must explicitly classify the release as `major`, `minor`, or `patch`.
- Use the standard Keep a Changelog section order: `Added`, `Changed`, `Deprecated`, `Removed`, `Fixed`, `Security`.
- Explicitly name removed dependencies under `Removed`, including test/build tooling, even when `Changed` explains their replacement. Read `references/dependency-removals.md` for classification and verification.
- Classify each package identity independently of its containing manifest: an incoming identifier absent at the base is `Added`, an outgoing direct identifier absent from the final declarations is `Removed`, and only an identity-preserving version change is `Changed`. One manifest can carry all three. A switch between identifiers is not proof of a rename or upgrade; do not collapse it into a generic `Changed` switch.
- An included untracked configuration file is an `Added` outcome when it is absent at the base and present in the final state. Read its contents and describe the behavior it configures; do not omit it because it has no committed diff.
- Omit empty sections instead of emitting placeholders.
- Always maintain the Keep a Changelog compare-link footer at the bottom of the file.
- **Never hard-wrap changelog prose.** Keep every paragraph and bullet item on one physical line, regardless of length or column width. Break lines only between Markdown structures, and rejoin wraps in prose you touch.
- End each bullet with `,` and end the last bullet in each section with `.`.
- Yolo/auto never widens committed history or includes the comparison boundary. Both modes also omit `[Unreleased]`.
- Do not dump commit subjects verbatim into the changelog.
- Git state is the release-classification baseline. Existing draft bullets are claims, not a baseline: they earn a place in the rebuilt entry only after verification against the resolved scope.
- Do not invent unsupported changes, risks, or migration guidance.

## Mandatory Checkpoints

These checkpoints cannot be skipped or bypassed, even when the user's opening request sounds like a shortcut.

1. Step 3 confirmation gate: if pending worktree changes exist for a concrete release such as `## [1.2.3]`, present the confirmation question before drafting or writing the changelog entry. **Bypassed in yolo/auto mode — all pending changes are included automatically.**
2. Release isolation: for branch-derived scope, run the bundled resolver and require `base_history_bleed` to be `false`. The `excluded_boundary_commit` must not appear in `selected_commits`.
3. Release highlight contract: every concrete release entry must include a release highlight paragraph that explicitly classifies the release as `major`, `minor`, or `patch`.
4. Bullet punctuation: all bullets must end with `,` except the final bullet in each populated section, which must end with `.` Do not finish the edit until this is consistent.
5. Factual review: reread the written target entry and verify every factual clause against the before/after evidence, including clauses retained from an existing draft. Section validation alone does not establish that the prose is true.
6. Scope-size gate: before replacing an existing concrete draft, compare the resolved scope with what the draft covers (Step 2). A much larger scope or unverified draft outcomes stops the run for a user decision. **In yolo/auto mode, take the recommended rebuild without pausing and report the kept, rewritten, and dropped bullets.**
7. Coverage proof: print the Step 6 coverage line before writing. Mismatched counts block the write.

## Deterministic Reduction Model

When the comparison scope is resolved, use this model:

```text
Result = semantic_delta(Base, HEAD [+ approved pending changes])
History = provenance used to explain Result
```

History is evidence; the resulting state is truth.

When pending changes are included, every `HEAD` endpoint below means the effective final state: committed content overlaid with the selected pending changes, which can also undo committed outcomes. An empty committed diff does not mean an empty release draft.

The current contents of the target heading are cached output, not a release baseline. They are still claims worth checking, so do not discard them unread. When rerunning on an unreleased version branch whose matching tag is absent, regenerate the heading from the resolved base-to-`HEAD` result and verify each prior bullet against that scope. Carry forward every outcome the final tree supports, reclassified from git state so later refinements to a new capability stay in its `Added` outcome. Rewrite or drop only what the evidence contradicts or cannot support, and report each drop. A draft written from a narrower range is incomplete, not wrong.

Reduce first. Interpret second. Summarize last.

Establish the classification baseline at the user-facing release-entity boundary, not per changed file. A repo-managed skill's entity includes its dedicated files and inseparable registration, catalog, documentation, validation, and eval wiring. If that entity is absent at the base and present at `HEAD`, its introduction is `Added`; intermediate commits that refine, fix, document, or validate it cannot create `Changed` or `Fixed` outcomes for that same new entity. A change to a separately pre-existing shared capability remains its own outcome and is classified from its own base state.

### Layered Capability Classification

Do not use a top-level directory or the first framework commit as the only release entity. Classify at the smallest independently selectable user-facing boundary. For layered eval tooling, the protocol/framework and each selectable runner, CLI, TUI, or harness adapter can have different release states.

- A child adapter absent at the resolved base and present at `HEAD` is `Added` even when its parent directory already existed at the base or was introduced earlier in the branch. Resolve the parent and each independent child path separately.
- Keep implementation, fixtures, conformance tests, and wiring with the capability they introduce. Do not repeat an adapter in a parent `Added` bullet and again in `Changed` as “added to the lineup.”
- Refinements to a pre-existing adapter or framework are `Changed` or `Fixed` from their final delta. A defect repaired before first release of a base-absent capability remains part of that capability's `Added` outcome.
- A planned, blocked, or unsupported CLI/TUI/harness is not support and must not be listed as an `Added` adapter.

Use the final state, not commit verbs. For example, a new framework followed by GitHub Copilot and OpenCode adapters gets `Added` outcomes for the framework and adapters, while changes to an existing Codex adapter are classified separately as `Changed` or `Fixed`.

Step 4 orders the work: manifests, cumulative diff, and pending changes first, then surviving outcomes, then history as explanation. Do not summarize commits one by one and deduplicate the prose afterward. Classify only surviving release outcomes.

Reconciliation rules:

- Base absent and `HEAD` absent -> omit it.
- Release entity absent at base and present at `HEAD` -> one surviving `Added` outcome in its final form. Do not emit `Changed` or `Fixed` outcomes for refinements within that same introduction cycle.
- Base present and `HEAD` absent -> one surviving `Removed` outcome. This applies to a whole entity; content removed from a file that survives is a `Changed` outcome of that file.
- Base present and identical `HEAD` state -> omit it.
- Base present and changed `HEAD` state -> one surviving modification whose section is derived from the final delta.
- Equivalent entity at path A in base and path B in `HEAD` -> treat it as a rename or move when the cumulative diff supports that, not `Added` plus `Removed`.

Worked reduction examples, including draft rewrites and pre-release refinements, are in `references/section-validation.md`.

## Release Highlight Contract

Every updated changelog entry must begin with a short human-written highlight paragraph directly below the heading.

It is the release TL;DR: it explicitly says `major`, `minor`, or `patch`, and summarizes the net effect of the populated sections from the full commit bodies and net diff, not just the subjects. Example shape:

```md
## [0.3.0] - 2026-03-16

This is a minor release focused on grouped git visual summaries,
validator hardening, and clearer changelog automation guidance.

### Added
...
```

Only when the commits or diff show migration risk, add an advisory block such as:

```md
> [!WARNING]
> Upgrading to this release requires ...
```

## User Intent vs. Mandatory Gates

Explicit instructions such as `staged only` or `exclude untracked` refine scope only after the Step 3 gate has been presented and answered. Hints such as `include everything`, `all changes`, `commit manually`, or `don't ask` do not skip Step 3, the release highlight, or its `major`/`minor`/`patch` classification. The Step 3 confirmation gate exists to prevent silent inclusion of worktree changes in a permanent release entry.

**Exception — scoped yolo/auto bypasses the gate by design.** `yolo` or `auto` passed within an explicit changelog or release-note request is a deliberate grant of full autonomy, not a vague hint: skip Step 3, include all pending changes, and proceed.

## Workflow

### Step 1: Resolve the source range

Use the most explicit scope the user gave you.

- If the user named a complete range, use that exact range. Do not silently add `^`, move its boundary, or reinterpret inclusivity.
- If the user named a base branch or PR target, pass it as `-BaseRef` to the bundled resolver.
- Otherwise, run the resolver without `-BaseRef`. It derives the remote's default branch from the current branch's tracking remote, then falls back to `origin/main`, `origin/master`, `main`, or `master` only when those refs exist locally.
- Never use the current feature branch's same-name tracking ref as its comparison base. For example, `origin/v1.2.3/service-update` tracks delivery of the feature branch; it is not the branch the PR changes are measured against.
- Do not fetch, pull, or contact a remote while resolving scope. Use local refs. If the correct PR target is not available locally, stop and ask for the base branch instead of guessing.

Never add `--author`, `--committer`, or other identity filters to ordinary branch-level scopes, and do not ask whether the latest, release-prep, or another contributor's commit "should count": every commit on the selected branch or range is in scope unless the user explicitly narrows it.

For a branch-derived scope, run:

```powershell
pwsh -NoProfile -File <skill-root>/scripts/resolve-release-scope.ps1 -Repository .

# When the user named the PR target or base branch:
pwsh -NoProfile -File <skill-root>/scripts/resolve-release-scope.ps1 -Repository . -BaseRef origin/release/1.x
```

The JSON output separates two evidence surfaces. `history_range` (SHA-pinned `<comparison-ref>..HEAD`) is for commit logs: it selects every branch-unique commit, including the earliest PR commit and every contributor. `diff_range` (SHA-pinned `<merge-base>..HEAD`) is for manifest and net diffs: it measures the branch's resulting file changes without treating later base-only work as removals.

The comparison boundary is always excluded from a branch-derived release, even when it is tagged or the changelog target is a concrete version. A previous release tag on the merge-base confirms that commit belongs to the previous release.

### Step 2: Resolve the changelog target

Determine whether to write a concrete release section or update `[Unreleased]`.

In yolo/auto mode, use the version explicitly supplied by the user, otherwise the current branch's version prefix. If neither provides a concrete version, stop without editing and report that yolo/auto requires an explicit version or a version-prefixed branch. Do not invent a version or fall back to `[Unreleased]`.

- If the branch name starts with a version prefix such as `v0.3.0/feature-name`, target `## [0.3.0] - YYYY-MM-DD` (today's date). Release-intent words ("finalize", "ready to release", "rtr", "release", "publish", "ship") use the same extraction.
- Strip the leading `v` from the visible changelog heading, but keep tag comparisons in `vX.Y.Z` form. When `refs/tags/vX.Y.Z` does not exist locally, an existing `## [X.Y.Z]` section is still a branch draft rather than released history.
- If no version hint exists, target `## [Unreleased]` only outside yolo/auto mode.
- If the target heading already exists, update it in place instead of duplicating it.
- For an existing concrete heading whose matching tag is absent, rebuild the release highlight and populated sections from the current resolved git evidence. Do not preserve an older `Added` bullet and then layer later pre-release refinements into `Changed` or `Fixed`.

#### Scope-size gate (existing concrete draft)

A rebuild that starts from a few files can quietly erase most of a release. Once the Step 4a inventory exists and before drafting, measure what a populated draft covers against the resolved scope: `selected_commit_count` and how many selected commits are newer than the last commit that edited the draft (`git log -1 --format=%H <history_range> -- CHANGELOG.md`), the Step 4a path entities no draft bullet mentions, and whether the draft's outcomes were verified against this scope in the current run.

Stop and ask the user when the resolved scope is much larger than the draft (for example, commits after the draft change entities it never mentions, or it names fewer than half of the resolved entities), or when you cannot verify the draft's outcomes. Show the counts and offer: **Rebuild from the full scope, keeping verified draft outcomes (Recommended)**, **Keep the draft and add only missing outcomes**, or **Stop**. Every option lists each existing bullet as kept, rewritten, or dropped with its reason. In yolo/auto mode, do not pause: take the recommended option and include that list in the handoff.

### Step 3: Confirm Pending Worktree Changes (MANDATORY GATE)

This is a required checkpoint. Do not proceed to Step 4 until this step is complete.

After resolving the target heading, check whether the worktree contains changes that are not part of the committed history yet.

**If yolo/auto mode is active: skip the confirmation gate.** Include all pending changes (staged, unstaged, untracked) automatically and proceed to Step 4's complete inventory and content inspection.

- Count staged, unstaged, and untracked changes separately. With none, continue normally.
- If there are pending changes and the target is a concrete release heading such as `## [1.2.3]`, you must ask a direct confirmation question before drafting the changelog entry.
- When the host supports native structured input controls, use `FORMS.md` for this confirmation flow, but keep the prompt text and `Yes / No / Custom` meaning identical to the plain-text path.
- Present this question:

```text
I found pending changes not yet committed for release 1.2.3: 4 staged, 2 unstaged, 1 untracked. Include them in the changelog draft? Yes / No / Custom
```

- Do not skip this question.
- Keep the prompt short and concrete, without commit-range jargon unless the user chooses `Custom` or asks.
- `Yes` means include the pending changes in addition to the committed range.
- `No` means use committed history only.
- `Custom` means let the user narrow the scope, for example `staged only` or `exclude untracked`.
- Wait for the user's explicit response before proceeding to Step 4.
- For `## [Unreleased]`, use the same prompt when pending changes are relevant, unless the user explicitly asked for current worktree coverage.

Count them with `git status --short --branch` and `git ls-files --others --exclude-standard`.

### Step 3b: Verify Release Isolation

For branch-derived scope, inspect the resolver output before reading history or diffs:

1. Require `base_history_bleed` to be `false`.
2. Confirm `excluded_boundary_commit` is absent from `selected_commits`.
3. Confirm `comparison_ref` is the intended PR target or default branch, not the current feature branch's tracking ref.
4. Record `history_range` and `diff_range` exactly as emitted. Do not append `^` or widen either range for a concrete release.

If any check fails, stop without editing `CHANGELOG.md`, report the resolved refs, and ask for the correct base branch instead of guessing another range.

### Step 4: Read the cumulative result before the chronology

Follow these sub-steps in order; manifests come before commit bodies.

**4a — Discover the complete changed-file inventory, then detect manifests.** Start with `git diff --name-only <diff_range>`. When pending changes are included (automatically in yolo/auto), union it with the selected staged, unstaged, and untracked paths, keep deletions, and read included untracked files. This inventory is the `M` denominator of the Step 6 coverage line. If any dependency or version manifest appears, proceed to 4b before reading commit bodies.

**4b — Diff each touched manifest.** Read `references/dependency-removals.md` for every dependency delta, including pending-only changes, and follow its manifest procedure: cumulative per-manifest diffs across `diff_range`, base-to-working-copy comparisons for included pending changes, and per-identity records before classifying `Added`, `Changed`, or `Removed`.

**4c — Inspect the cumulative diff before history.** Use the emitted `diff_range`:

```bash
git diff --name-status -M -C <diff_range>
git diff --stat <diff_range>
git diff <diff_range>
```

Resolve cumulative deltas from base to `HEAD`; never accumulate labels from individual commits.

**4d — Inspect approved pending changes when they are in scope.** Inspect the selected deltas (`git diff --cached`, `git diff`, included untracked contents) against the same base; with all pending changes included, `git diff <merge_base> --` shows the net tracked result. Pending changes overlay committed state and never widen `history_range` or `diff_range`.

**4e — Determine the surviving outcomes at the final state.**

- Identify each user-facing release entity and test its existence at the resolved base before classifying its child paths or commit verbs.
- For each path-backed entity, run the bundled classifier. Pass `-IncludeWorktree` on classification and `-Section` validation whenever the entity's full pending state is included (always in yolo/auto); for a custom subset, verify that subset's effective state separately:

```powershell
pwsh -NoProfile -File <skill-root>/scripts/resolve-release-entity.ps1 -Repository . -BaseCommit <merge_base> -HeadCommit <head_commit> -EntityPath skills/dotnet-test
```

- Treat the emitted `classification` as authoritative for the path entity's own existence (`Added`, `Removed`, `Changed`, or `Unchanged`). The resolver classifies whole paths, not manifest entries or source symbols. A `Changed` path can therefore carry `Added` or `Removed` sub-outcomes at package or capability level; validate those from their own before/after evidence (see both references). Use semantic analysis to group paths into user-facing entities and to choose `Fixed` or `Security` for entities that existed at the base.
- Eliminate exact reversions and churn that returned to the base value, and merge intermediate add/change/fix churn into the final surviving outcome.
- A new behavior introduced inside an existing source file is still an `Added` capability when that behavior was absent at the base. Validate the containing file itself as `Changed` via the resolver; place the new capability bullet under `Added` from symbol-level before/after evidence. For every changed source file, account for newly introduced public members, types, endpoints, headers, protocol constants, examples, and validation branches; `references/section-validation.md` covers keeping integral validation with the capability and naming configuration types.
- Before calling a repair `Fixed`, confirm the repaired behavior existed at the base. A repair to behavior introduced on the same branch stays inside that capability's `Added` outcome.
- A pre-existing file that remains present but changes, including `CONTRIBUTING.md`, is `Changed` at the path level; it may be mentioned in a new capability's `Added` outcome but must not be described as newly introduced. Content removed from such a file (a target, option, or rule) is also `Changed`, not `Removed`; see the example in `references/section-validation.md`.
- Preserve rename/move as one surviving outcome when the cumulative diff supports it.
- Do not place one surviving outcome under multiple changelog sections merely because its lifecycle crossed several verbs during development.

**4f — Read the full branch-unique commit log.** Use the emitted `history_range`:

```bash
git log --reverse --format=medium <history_range>
git log --reverse --stat --format=medium <history_range>
```

Read every selected contributor's full subject and body; the boundary commit stays absent by construction.

Use history only to explain the surviving outcomes: investigate rationale, terminology, and intended relationships, then check those claims against the resulting files and relevant metadata. A commit that calls something a rename, upgrade, fix, or optimization does not establish that outcome. Never let an intermediate commit override contradictory final-state evidence.

### Step 5: Classify the release

Infer the SemVer class from the surviving change set.

- `major` when the release includes breaking removals, required migration, incompatible contract changes, or other true breaking behavior.
- `minor` when the release adds meaningful new capabilities without breaking existing consumers.
- `patch` when the release is primarily fixes, service updates, docs, validation, maintenance, dependency work, or other non-breaking refinement.

Classify from the surviving delta, not dramatic commit wording.

### Step 6: Curate the changelog content

Draft the populated sections from the verified outcomes, then write the release highlight to summarize them. Place the highlight before the sections in the file.

Read `references/section-validation.md` and validate every path-entity boundary with `-Section` matching its own path classification before writing. Do not require the resolver to list `Added` for a `Changed` file's new-capability sub-outcome; validate the containing file as `Changed` and place the semantic capability under `Added` from symbol-level evidence. Reuse the complete branch baseline on subsequent runs and consolidate each outcome once across all sections.

**Coverage proof.** Skipped steps look identical to completed ones in the final prose, so prove coverage before writing. Print this line in the conversation:

```text
Commits read: N of N; entities resolved: M of M; section validations passed: K of K.
```

`N` is `selected_commit_count`, counted from the Step 4f log you actually read. `M` is every Step 4a path entity passed through `resolve-release-entity.ps1`. `K` is every path cited in the draft, validated with `-Section` (a `Changed` container of an `Added` sub-outcome validates as `Changed`). With an existing draft, add `Draft bullets: kept X, rewritten Y, dropped Z.` Do not edit `CHANGELOG.md` until every pair matches. A short count means a skipped step: do it, never lower the denominator.

- Map only the surviving outcomes into `Added`, `Changed`, `Deprecated`, `Removed`, `Fixed`, and `Security`.
- Keep bullets curated and human-written.
- Merge overlapping commits into one bullet when they describe the same real outcome.
- Supporting catalog, documentation, validator, and eval changes whose sole purpose is introducing that new capability stay with its `Added` outcome. Classify a shared-file change separately only when it changes a pre-existing capability independently of the new introduction.
- A capability, file, or dependency change that returned to the base state stays out of the changelog entirely.
- Drop low-signal churn such as typo-only commits, trivial fixups, or mechanical follow-ups unless they materially change the release story.
- Choose each change verb from the verified before/after facts. A sentence combining several claims must support each one separately; remove any unsupported qualifier, explanation, or effect.
- Before finalizing, reconcile the written entry against the evidence ledger: every included untracked file, every same-identity package version delta, every outgoing direct dependency, and every user-facing source-level addition must either appear in the appropriate section or have a recorded reason for omission. A broad summary is not a substitute for those surviving outcomes.

### Step 7: Update CHANGELOG.md carefully

Preserve the file's existing structure while editing.

- If `CHANGELOG.md` is missing, create it with the standard title, intro paragraph, and compare-link footer before inserting release content. Include `## [Unreleased]` only outside yolo/auto mode.
- Keep the introduction and existing release history intact. Insert a concrete release above older releases and below a retained `## [Unreleased]` heading (immediately after the introduction in yolo/auto mode).
- In yolo/auto mode, remove an existing `## [Unreleased]` heading and its `[Unreleased]:` footer link. Before removing a populated section, reconcile its entries against the selected release evidence and incorporate supported outcomes into the concrete target without duplication. If any entry belongs to unrelated work or cannot be safely accounted for, stop without editing and report the unresolved content rather than silently deleting it or assigning it to the wrong release.
- If writing to `## [Unreleased]`, keep the heading and update only its content.
- When updating an existing target heading, rebuild the release highlight and populated sections from the newly resolved surviving outcomes. Delete or rewrite only bullets that verification shows are stale or unsupported, rather than patching around them, and list them in the handoff.
- On every edit, verify that the compare-link footer exists at the bottom of the file. If it is missing or incomplete, insert or repair it instead of leaving the changelog without diff ranges.
- When adding or updating a concrete version, that version should compare from the previous version tag to the new tag. Outside yolo/auto mode, `[Unreleased]` should compare from the newest released version to `HEAD`; in yolo/auto mode, omit that footer link while maintaining concrete-version compare links.
- Preserve valid historical compare links and entries; repair only links that are missing, incomplete, or wrong, and remove nothing else except the yolo/auto `[Unreleased]` removal described above.

### Step 8: Stop after the edit

Reread the target entry from disk, including its highlight and retained text, and tie each factual clause to its supporting evidence, checking identity, versions, scope, behavior, and causal explanations independently. A valid section or successful resolver run does not validate these claims. Correct unsupported wording and repeat this review before handing the file back.

In yolo/auto mode, verify that neither a `## [Unreleased]` heading nor an `[Unreleased]:` footer link remains, and that the concrete target, reconciled outcomes, historical releases, and version compare links are intact.

Inspect the entry's physical line layout and rejoin every arbitrary wrap. Any hard-wrapped paragraph or bullet means the edit is incomplete.

After updating `CHANGELOG.md`, stop and let the user review the file. Do not commit, tag, push, or create a release unless the user asks.
