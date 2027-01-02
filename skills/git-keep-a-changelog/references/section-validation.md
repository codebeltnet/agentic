# Classify capabilities and validate sections

Read this when a surviving file gained or lost a capability, a framework and its adapters changed, a draft already exists, or the entity resolver rejects a section. It adds detail to Steps 4e and 6 of `SKILL.md`. Package identities are covered by `dependency-removals.md`.

## Path and content

The resolver classifies whole paths. Its `allowed_sections` bind a bullet about the path itself. They do not veto an outcome inside a path that is `Changed`: validate the containing file with `--section Changed`, and place the inner outcome from its own before and after evidence.

| What happened in a surviving file | Section |
|---|---|
| A public type, member, endpoint, command, or option that the base did not have | `Added` |
| A public method, type, or command was deleted, even when its class and file survive | `Removed` |
| A target, configuration option, documentation section, or rule was deleted | `Changed` |
| The file changed in any other way, such as an edited `CONTRIBUTING.md` | `Changed`; never describe the file as new |

For example, the file still exists, so this is not a removal:

```markdown
### Changed

- `assets/shared/Directory.Build.targets` no longer defines the `PreparePackageReleaseNotesFromFile` target.
```

Keep the integral parts of a new capability with it under `Added`: headers, protocol negotiation, lifecycle operations, examples, and the validation of its own configuration. Name a public configuration member together with its declared type when the type determines the supported modes.

## Layered capabilities

Resolve a parent directory and each independently selectable child path separately.

- A child adapter that is absent at the base and present in the final state is `Added`, even when its parent existed at the base or was introduced earlier in the branch. Do not repeat it under `Changed` as "added to the lineup".
- Implementation, fixtures, conformance tests, and wiring stay with the capability they introduce.
- Refinements to an adapter or framework that existed at the base are `Changed` or `Fixed` from their final delta.
- A planned, blocked, or unsupported runner, CLI, TUI, or harness is not support, so it is not an `Added` adapter.

For example, a new framework followed by GitHub Copilot and OpenCode adapters gives `Added` outcomes for the framework and both adapters, while changes to an existing Codex adapter are classified on their own.

## Reduction examples

- Dependency `1.0 -> 2.0 -> 1.0`, a feature that was added, fixed, and removed, or a file that was deleted and recreated identically: no entry.
- A new `export` command that then gains a `--compress` flag and a repair for empty input: one `Added` bullet that describes its final behavior. A new `import` command beside it can be used on its own, so it gets its own bullet.
- A new `skills/dotnet-test/` with its README registration, validator, and eval wiring: one `Added` outcome for the complete capability.

## Existing drafts

- The previous changelog edit, the latest fix commit, and an earlier run in this conversation are not release boundaries. Resolve and use the complete scope every time.
- A draft with one `Added` bullet for a capability that later commits refine: rewrite that bullet. Do not append `Changed` or `Fixed`.
- A draft written from the first 40 of 100 commits is incomplete, not wrong. Verify its bullets against the full scope, keep what the final state supports, and add what the later 60 commits introduced. Rebuilding from a handful of files instead is a coverage failure.
- When a compound sentence contains an unsupported claim, correct or remove that clause, even when the rest of the sentence is true.

## A rejected section

A nonzero exit for a single path, or `section_valid: false` in a batch, blocks that bullet only; the other rows stand. Correct the section from the full scope, merge the outcome with any other bullet that describes it, and check only the corrected rows again.
