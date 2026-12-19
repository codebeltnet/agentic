# Validate proposed sections

Section checks establish where an outcome belongs, not whether its description is accurate. For each proposed bullet, verify its subject, change verb, versions, affected scope, and stated effect against the working evidence record. Apply the same review to the release highlight and retained draft clauses. If a compound sentence contains an unsupported claim, remove or correct that clause even when the rest of the sentence is true.

For dependencies inside surviving manifests, read `dependency-removals.md`. Validate package-level existence and scope from the manifest delta; the containing file's `Changed` classification does not classify its added or removed entries. A surviving incoming package belongs under `Added`, and an outgoing direct package belongs under `Removed`; use `Changed` only for an independently evidenced migration effect.

For switches between package identifiers, verify rename and upgrade claims separately. If the outgoing package survives transitively, qualify `Removed` as removal of its direct reference and require dependency metadata or graph evidence for that retention claim.

For changed source files, validate user-facing sub-outcomes separately from the file's path classification. List a deleted public method under `Removed` even when the enclosing type survives in a `Changed` file. A pre-existing type can contain a new `Added` capability; keep its integral headers, protocol negotiation, lifecycle operations, examples, and configuration validation with that capability. Name a public configuration member with its declared type when the type determines the supported modes. The resolver classifies the containing file as `Changed`; validate it with `--section Changed` and place the new capability bullet under `Added` from symbol-level before/after evidence. A `Changed` path classification never vetoes an `Added` sub-outcome and never requires the resolver to list `Added` in `allowed_sections` for that path.

In yolo/auto, pending changes are already included. Pass `--include-worktree` during section validation as well as initial classification so pending-only additions and deletions are checked against the same effective final state. Reading untracked contents and reconciling pending manifest entries remain required even when the committed range is empty.

Validate each path-entity boundary before writing it. Reuse the full release scope from Step 1 and the entity boundary from Step 4e, including its supporting files. Pass the path's own section to the resolver (for example, `Changed` for a modified pre-existing file); validate semantic `Added` or `Removed` sub-outcomes inside a `Changed` path from their own before/after evidence instead of requiring the containing path to allow that section:

```text
dnx Codebelt.Agentic.Cli --yes -- resolve-release-entity --repository . --base-commit <merge_base> --head-commit <head_commit> --entity-path <entity-path> --section <proposed-section>
```

Use `--include-worktree` for approved pending changes as in Step 4e. A nonzero exit blocks that bullet. Correct its section and consolidate the outcome, then validate again. With more than a few bullets, validate them in one `--entities-file` run (path, tab, proposed section per line): exit code 2 marks each rejected row with `section_valid: false`, the other rows stand, and only the corrected rows need another check. Keep the same baseline on a subsequent invocation: the previous changelog edit, latest fix commit, and earlier invocation are draft checkpoints, not release boundaries. Re-resolve the complete branch scope even when the conversation already contains an earlier draft.

## Reduction examples

- Dependency `1.0 -> 2.0 -> 1.0` -> no changelog entry.
- Feature added, fixed three times, then removed -> no changelog entry.
- Existing behavior changed and then reverted exactly -> no changelog entry.
- File deleted and recreated identically -> no changelog entry.
- One capability added, revised, and still present -> usually one `Added` bullet describing its final form, not separate `Added`, `Changed`, and `Fixed` bullets.
- New `skills/dotnet-test/` capability added, then documented, validated, and refined before release -> `Added` only for the complete shipped capability. README registration and validator/eval wiring whose sole purpose is that introduction stay part of the added outcome.
- Existing `## [0.9.0]` draft with one `Added` bullet, then more commits refine the same unreleased `dotnet-test` capability -> rewrite the draft so `dotnet-test` stays under `Added`; do not append `Changed` or `Fixed` just because the earlier draft already exists.
- Existing draft written from the first 40 of 100 branch commits -> verify its bullets against the full scope, keep the ones the final tree supports, add what the later 60 commits introduced, and report any dropped bullet with its reason. Rebuilding from a handful of files instead is a coverage failure, not a regeneration.

## Layered capabilities

- A child adapter absent at the resolved base and present at `HEAD` is `Added` even when its parent directory already existed at the base or was introduced earlier in the branch. Resolve the parent and each independent child path separately.
- Keep implementation, fixtures, conformance tests, and wiring with the capability they introduce. Do not repeat an adapter in a parent `Added` bullet and again in `Changed` as “added to the lineup.”
- Refinements to a pre-existing adapter or framework are `Changed` or `Fixed` from their final delta. A defect repaired before first release of a base-absent capability remains part of that capability's `Added` outcome.
- A planned, blocked, or unsupported CLI/TUI/harness is not support and must not be listed as an `Added` adapter.

Use the final state, not commit verbs. For example, a new framework followed by GitHub Copilot and OpenCode adapters gets `Added` outcomes for the framework and adapters, while changes to an existing Codex adapter are classified separately as `Changed` or `Fixed`.

## Removal inside a surviving file is `Changed`

A pre-existing file that remains present but changes, including `CONTRIBUTING.md`, is `Changed` at the path level; it may be mentioned in a new capability's `Added` outcome but must not be described as newly introduced. Content removed from such a file (a target, option, or rule) is also `Changed`, not `Removed`.

`Removed` applies only to a whole path entity, such as a file, directory, or skill, that exists at the base and is absent at `HEAD`, or to a package identity under `dependency-removals.md`. When a pre-existing shared file survives but loses a target, section, option, or rule, the outcome is a change to that file:

```markdown
### Changed

- `assets/shared/Directory.Build.targets` no longer defines the `PreparePackageReleaseNotesFromFile` target.
```

Placing that bullet under `Removed` fails validation, because the file still exists at `HEAD`:

```text
resolve-release-entity ... --entity-path assets/shared/Directory.Build.targets --section Removed
-> exit 1: section 'Removed' is invalid. Allowed sections: Changed, Deprecated, Fixed, Security.
```

Use `Removed` for that content only if the whole file is deleted at `HEAD`.

## Consolidating refinements

For example, a new package-update capability followed by scoped-property, XML-decoding, conflict-routing, and encoding fixes still has only `Added` in `allowed_sections`. Summarize its final usable behavior in one `Added` bullet. A separate pre-existing capability is checked against its own entity path. Before writing, reconcile every bullet against these checked outcomes, with each distinct outcome appearing once across all sections.

