---
name: git-keep-a-changelog
description: >
  Use when the user wants to create or update `CHANGELOG.md`, follow Keep a Changelog, or finalize a versioned changelog. Treat `ready to release` or `rtr` as triggers only with version context. Do not trigger for GitHub releases, NuGet package notes, commit execution, or bare `yolo`/`auto`.
compatibility: >
  Requires Git and the .NET 10 SDK or newer for deterministic branch-scope resolution.
---

# Git Keep A Changelog

![Git Keep A Changelog](https://raw.githubusercontent.com/codebeltnet/agentic/main/assets/skills/git-keep-a-changelog/hero.jpg)

Before running any `dnx` command in this skill, read [references/sdk-launcher.md](references/sdk-launcher.md) and apply it.

Create or update `CHANGELOG.md` in the Keep a Changelog 1.1.0 structure, so that it tells readers what changed between the release base and the final state. The deliverable is the verified file, not a report about it. Then stop for review: do not commit, tag, push, or create a release unless the user asks.

| Read | When |
|---|---|
| `FORMS.md` | Step 3 has to ask about pending changes. |
| `references/release-lifecycle.md` | `scope_mode` is `release-consolidation` or `corrective-continuation`, or the scope resolver exits with code 2. |
| `references/dependency-removals.md` | A dependency or version manifest is in the Step 4a inventory. |
| `references/section-validation.md` | A surviving file gained or lost a capability, a framework and its adapters changed, a draft already exists, or the entity resolver rejects a section. |
| `references/version-classification.md` | The release breaks something, `version_transition.class` is `initial` or missing for a concrete target, a `problem` is reported, or the impact is not in `allowed_changes`. |
| `references/large-releases.md` | The work does not fit in working context, or a run resumes after an interruption. |

## Ground rules

**Evidence decides.** The state at the base and the final state establish what changed. Commit messages, pull request titles, and existing changelog text, including the current draft, are claims to check. Every factual clause needs inspected evidence. When a reason, an identity relationship, or a user impact is unknown, describe the observed change without it; do not fill the gap from similar names or familiar migration patterns.

**Finish the work.** Stop only after the verified edit or a verified no-op, when the user pauses the run, at a blocker, or at an unavoidable host limit. A large scope, an incomplete draft, and an unsupported claim are work, not blockers: correct or remove the claim and continue. A progress report is not a result.

**Blockers stop every mode before any edit:**

- a `blocked` scope, or a `conflict` that the user has not [settled](references/release-lifecycle.md#settle-a-conflict)
- a target whose `release_state` is `published` or `unknown`
- a failed release isolation check (Step 3b), or a base that local refs cannot establish
- yolo/auto without a concrete version
- in yolo/auto mode, `[Unreleased]` content that cannot be reconciled (Step 7)

**Ask only at the gates.** Otherwise, ordinary mode asks the user only about pending changes (Step 3) and the scope size (Step 2). Requests such as `include everything`, `staged only`, or `don't ask` do not answer Step 3 in advance and waive no other check.

### Yolo / Auto Mode

`yolo` or `auto` (any case) inside an explicit changelog or release-note request enables this mode. Bare `yolo`/`auto` or a commit request such as `git bot commit yolo` does not select this skill. In this mode:

- Ask nothing. Skip the Step 3 question, and take the recommended rebuild at the scope-size gate.
- Include all staged, unstaged, and untracked changes, and still discover and inspect every one.
- Write a concrete release without a `## [Unreleased]` heading or `[Unreleased]:` footer link, also on reruns.
- Everything else applies unchanged. The mode never widens the emitted range, includes the comparison boundary, reopens published history, touches tags or releases, or skips a check.

## Step 1: Resolve the source range

Run the scope resolver for every branch-derived scope and every concrete version:

```text
dnx Codebelt.Agentic.Cli --yes -- resolve-release-scope --repository .
```

| The user named | Pass |
|---|---|
| a complete range | `--base-ref <start> --head-ref <end>`, both exactly as given. Without `--head-ref` the range ends at `HEAD` and adds later commits. |
| a base branch or pull request target | `--base-ref <ref>` |
| a version | `--target-version <version>`; otherwise the resolver reads the branch prefix |
| no base | no `--base-ref`. The resolver uses the remote's default branch and prefers the canonical repository in a fork. If it cannot separate the two, ask for the base. |

- Never use the feature branch's own tracking ref, such as `origin/v1.2.3/service-update`, as the base: it tracks delivery, not the pull request target.
- Use local refs only. Do not fetch, pull, or contact a remote. If the intended base is not available locally, ask for it instead of guessing. The one exception is a publication check that the resolver asks for.
- Use the emitted ranges exactly. Never append `^`, move an endpoint, or substitute another range. `history_range` selects the commits to read. `diff_range` starts at the merge base and measures the resulting file changes, so that later base-only work does not look like a removal.
- The comparison boundary (`excluded_boundary_commit`) never belongs to the release, even when it is tagged. An unpublished tag of the target version is not a boundary.
- Topology decides the scope, not authorship. Include every contributor's commits, without `--author` or `--committer`, unless the user asks for an author filter.

Part of a release can already be merged or tagged without being published. The resolver then returns the complete scope since the preceding published release, as `release-consolidation` or `corrective-continuation`. Everything in it is one release with one entry for `target_version`; an earlier, lower version intent never gets its own. A tag, merge, heading, or branch name does not prove publication; `release_state` decides.

On exit code 2, follow `references/release-lifecycle.md`. If publication evidence is missing, collect it and rerun before you report a blocker; never replace it with a base you chose. Report a remaining blocker with `decision_reason` and `required_input`.

## Step 2: Resolve the changelog target

- **Concrete version:** the target is the resolver's `target_version`, written as `## [X.Y.Z] - YYYY-MM-DD` with today's date and without a leading `v`. It comes from the version the user named, else from the branch prefix (`v0.3.0/feature-name`), or from a higher version that merged work was intended for (`version_source: release-intent`). Never choose another version yourself.
- **No version:** target `## [Unreleased]`. In yolo/auto mode, stop without editing and report that the mode needs an explicit version or a version-prefixed branch.
- **Existing heading:** with `release_state` `planned` or `prepared` it is an unreleased draft. Update it in place from the full scope. It is never a second baseline.

**Scope-size gate.** When a concrete draft already has content, measure it after the Step 4a inventory and before drafting: `selected_commit_count`, the selected commits newer than the last draft edit (`git log -1 --format=%H <history_range> -- CHANGELOG.md`), and the inventory entities that no bullet mentions. If the scope is much larger than the draft (later commits change entities that it never mentions, or it names fewer than half of them), show the counts and ask once:

- **Rebuild from the full scope, keeping verified draft outcomes (Recommended)**
- **Keep the draft and add only missing outcomes**
- **Stop**

The answer chooses how to rebuild, not whether to verify. Unverified bullets alone never trigger the question.

## Step 3: Confirm pending worktree changes

Count staged, unstaged, and untracked changes separately with `git status --short --branch` and `git ls-files --others --exclude-standard`. Without any, continue. In yolo/auto mode, include them all and continue.

For a concrete release you must ask before drafting, and wait for the explicit answer. For `[Unreleased]`, ask when the changes are relevant, unless the user already asked to cover the worktree. Present the question as `FORMS.md` describes, without commit-range jargon:

```text
I found pending changes not yet committed for release 1.2.3: 4 staged, 2 unstaged, 1 untracked. Include them in the changelog draft? Yes / No / Custom
```

`Yes` adds all pending changes to the committed range, `No` uses committed history only, and `Custom` takes the subset that the user names. Never widen the approved selection.

## Step 3b: Verify release isolation

Before you read any history or diff of a branch-derived scope, check the resolver output:

1. `scope_status` is `resolved`, or a `conflict` whose emitted choice the user confirmed.
2. `base_history_bleed` is `false`.
3. `excluded_boundary_commit` is not in `selected_commits`.
4. `comparison_ref` is the intended pull request target or default branch. In a consolidation or continuation it is the boundary named by `base_source`.

If a check fails, stop, report the resolved refs, and ask for the correct base.

## Step 4: Read the result before the chronology

The release is the difference between two states. History only explains it:

```text
Result = semantic_delta(Base, HEAD [+ approved pending changes])
```

With pending changes included, the final state is the committed content overlaid with the selected changes, which can also undo committed outcomes. Pending changes never widen either range, and an empty committed diff does not mean an empty release.

**4a. Inventory.** List `git diff --name-only <diff_range>` and add the selected pending paths, including deletions. Read the contents of included untracked files. This list is `M` in the Step 6 coverage line.

**4b. Manifests.** If the inventory contains a dependency or version manifest, follow `references/dependency-removals.md` before you read commit bodies.

**4c. Cumulative diff.**

```bash
git diff --name-status -M -C <diff_range>
git diff --stat <diff_range>
git diff <diff_range>
```

**4d. Pending changes.** Inspect the selected deltas against the same base (`git diff --cached`, `git diff`, untracked contents). With all of them included, `git diff <merge_base> --` shows the net tracked result.

**4e. Surviving outcomes.** Classify every inventory path with the entity resolver:

```text
dnx Codebelt.Agentic.Cli --yes -- resolve-release-entity --repository . --base-commit <merge_base> --head-commit <head_commit> --entity-path <path>
```

For more than a few paths, replace `--entity-path` with one `--entities-file <file>` run: one path per line, optionally a tab and a proposed section. Add `--include-worktree` whenever all pending changes of the entity are included; verify the effective state of a custom subset yourself.

`classification` is authoritative for the path. Then group paths into release entities. An entity is the smallest capability that a user can select independently, not a file, a top-level directory, or the first commit of a framework: each runner, adapter, or command has its own state. It includes its dedicated files and the registration, documentation, tests, and eval wiring that exist only for it. A separate change to a shared capability that already existed is its own outcome.

| At the base | In the final state | Outcome |
|---|---|---|
| absent | absent | Omit. |
| absent | present | One `Added` outcome in its final form. Refinements, repairs, and options that work only with it share its bullet and never become `Changed` or `Fixed`. |
| present | absent | One `Removed` outcome. |
| present | identical | Omit, whatever happened in between. |
| present | changed | One outcome: `Fixed` only when the repaired behavior existed at the base, `Security` or `Deprecated` when the evidence shows it, otherwise `Changed`. |
| present at path A | equivalent at path B | One rename or move, when the cumulative diff supports it. |

A path and what it contains can have different sections:

- **Source files.** A surviving file is `Changed`, but a new capability inside it is `Added`, and a deleted public method or command is `Removed`. Decide this from symbol-level before and after evidence. In every changed source file, account for new public members, types, endpoints, headers, protocol constants, examples, and validation branches. Other content that a surviving file loses is a `Changed` outcome.
- **Packages.** Each package identity has its own outcome: absent at the base is `Added`, gone from the final direct declarations is `Removed`, and another version of the same identity is `Changed`. Name every removed package under `Removed`, including test and build tooling. A switch between two identities is an `Added` and a `Removed` outcome, not a rename, an upgrade, or one `Changed` bullet.
- **Configuration.** An included untracked configuration file that is absent at the base is `Added`. Describe what it configures.

**4f. Commit log.** Read the full subject and body of every selected commit, in batches when the range is large:

```bash
git log --reverse --format=medium <history_range>
git log --reverse --stat --format=medium <history_range>
```

Use them for rationale and terminology. A commit that calls something a fix, rename, upgrade, or optimization does not make it one.

**Evidence ledger.** Before you draft prose, give every inventory path, package identity, and source-level capability a record in working context or in the `references/large-releases.md` checkpoint, never in the tracked tree: base state, final state, evidence location, supported effect, and proposed section or reason for omission.

## Step 5: Classify the release

Determine two independent properties:

- **Version class**, for concrete targets only: `version_transition.class`. Never derive it from the changes, and never change the version to match them. `[Unreleased]` has no class.
- **Compatibility impact**: breaking changes, additions, or fixes only, decided from the surviving outcomes.

Report an impact that `allowed_changes` does not list, or a transition `problem`, as an incompatible versioning decision and still complete the edit. A 0.y.z release may contain breaking changes in any class.

## Step 6: Draft and prove coverage

**Sections.** Use the order `Added`, `Changed`, `Deprecated`, `Removed`, `Fixed`, `Security`, and omit empty ones. Write each outcome once, in one section, and merge commits that describe the same outcome. Drop low-signal churn such as typo fixes, unless it materially changes the release. Use the most specific verb and wording that the evidence supports, and never paste commit subjects. End each bullet with `,` and the last bullet of a section with `.`. Never hard-wrap: every paragraph and bullet is one physical line, whatever its length.

**Highlight.** Always write one short paragraph directly below the heading that summarizes the populated sections. For a concrete release it names the version class. Identify every verified breaking change with the words "breaking change", say what fails, and then give the migration that the evidence supports:

```md
## [0.3.0] - 2026-03-16

This minor release adds grouped Git summaries. Removing `legacy-summary` is a breaking change. Scripts calling it will fail until they switch to `summary --grouped`.
```

When nothing breaks, stop after what changed. Do not write that there are no breaking changes, that existing APIs still work or are unchanged, or that no migration is required, neither here nor in the handoff. Only when the evidence shows a migration risk, add a `> [!WARNING]` block such as "Upgrading to this release requires ...".

**Section check.** Before you write, rerun the entity resolver for every path that the draft cites, also on reruns. Keep the options from Step 4e, and add `--section <section>` or the tab-separated sections in `--entities-file`. Validate a path with its own classification: a `Changed` file that contains an `Added` or `Removed` capability is checked as `Changed`. Exit code 2 of a batch marks rejected rows with `section_valid: false`. Correct a rejected outcome and check it again.

**Coverage proof.** Reconcile the draft with the ledger: every record appears in a section or has a reason for omission. Then print this line in the conversation:

```text
Commits read: N of N; entities resolved: M of M; section validations passed: K of K.
```

`N` is `selected_commit_count` against the commits you read in Step 4f, `M` is the Step 4a inventory, and `K` is the paths that the draft cites. With an existing draft, add `Draft bullets: kept X, rewritten Y, dropped Z.` Do not edit `CHANGELOG.md` until every pair matches. A short count is a skipped step: do it, and never lower the denominator.

## Step 7: Update CHANGELOG.md

- **Missing file:** create it with the standard title, introduction, and compare-link footer. Include `## [Unreleased]` only outside yolo/auto mode.
- **Placement:** insert a concrete release above older releases and below a retained `## [Unreleased]`. Keep the introduction and every other release as they are. For an `[Unreleased]` target, change only its content.
- **Existing target:** never duplicate the heading. Rebuild the highlight and sections from the surviving outcomes. Keep each draft bullet that the evidence supports, rewrite or drop the others, and record the reason; never drop one silently. If nothing needs a change, leave the section and its date untouched.
- **`[Unreleased]` in yolo/auto mode:** remove the heading and its footer link. First move supported outcomes of a populated section into the release without duplicates. If an entry belongs to other work or cannot be accounted for, stop without editing and report it.
- **Compare links:** on every edit, make sure that the footer exists. A concrete version compares the previous version tag with its own (`vX.Y.Z`); outside yolo/auto mode `[Unreleased]` compares the newest released version with `HEAD`. Repair only missing, incomplete, or wrong links.

## Step 8: Verify and hand off

Reread the target entry from disk and tie every factual clause, including the highlight and retained bullets, to its evidence. Check identity, versions, scope, behavior, and causes separately; a passed section check does not prove the prose. Check the highlight against Step 6, rejoin hard-wrapped lines, and confirm that older releases and compare links are intact. In yolo/auto mode, confirm that no `[Unreleased]` heading or link remains. Correct what fails and review again.

Then stop and report, where it applies:

- each draft bullet as kept, rewritten, or dropped, with the reason
- an incompatible versioning decision, with the exact version that SemVer requires (for example `2.0.0` from `1.4.0`)
- with `version_source: release-intent`, the version that the branch names and the higher target of the entry
- after a confirmed conflict, the difference once more, even if an earlier message named it: both versions ("Merged work was intended for 0.19.0; you chose 0.18.2."), or the unreleased work that the chosen base leaves out
