# Version Classification

A release has two independent properties. Keep them apart in the highlight and in the handoff.

- **Version class**: which number the release increments. It comes from the version transition alone.
- **Compatibility impact**: whether the release breaks existing consumers, adds capabilities, or only fixes and maintains. It comes from the verified release evidence alone.

Neither one decides the other. A minor release can contain breaking changes, and a major release can contain none.

## Version class

`resolve-release-scope` emits `version_transition` whenever the run targets a concrete version:

| Field | Meaning |
|---|---|
| `previous_version` | The preceding stable release: the highest stable release tag in the history of `HEAD` that is lower than the target, otherwise the highest lower stable version documented in `CHANGELOG.md` at `HEAD`. Pre-release tags never serve as the predecessor. |
| `previous_source` | `release-tag` or `changelog-heading`; `null` when there is no predecessor. |
| `class` | `major`, `minor`, or `patch` for the first number that changes from `previous_version` to the target's `MAJOR.MINOR.PATCH` core; `initial` when there is no predecessor. A pre-release target such as `2.0.0-rc.1` is classified by its core. |
| `initial_development` | `true` when the target's major version is `0` (SemVer 2.0.0 item 4). |
| `allowed_changes` | The impacts the transition permits under SemVer 2.0.0: `breaking`, `additions`, `fixes`. |
| `problem` | A transition SemVer 2.0.0 does not allow for a stable release: minor and patch not reset after a major increment, patch not reset after a minor increment, or a target lower than a stable release already in the history of `HEAD`. |

Write the class exactly as the transition gives it. Never derive it from the changes, never relabel it to match the changes, and never change the target version: the version is the maintainer's decision. Publication state has no effect on the class; it decides the scope (see `release-lifecycle.md`). Without a concrete target (`[Unreleased]`) there is no transition, so summarize the verified outcomes without a class.

`allowed_changes` follows SemVer 2.0.0:

| Transition | Allows |
|---|---|
| any class while `initial_development` is `true` (0.y.z) | `breaking`, `additions`, `fixes`: anything may change at any time |
| `initial` | `breaking`, `additions`, `fixes`: there is no earlier public API to keep compatible |
| `major` (stable) | `breaking`, `additions`, `fixes` |
| `minor` (stable) | `additions`, `fixes` |
| `patch` (stable) | `fixes` |

## Compatibility impact

Decide the impact from the verified surviving outcomes in Step 4, never from commit wording. A `BREAKING CHANGE:` footer, a `!` marker, or a dramatic subject is a lead to verify, not a finding; a removal that was restored or a test-only dependency change is not breaking.

- `breaking`: a surviving change that requires existing consumers to change: removal or rename of a public capability, an incompatible contract, behavior, configuration, or requirement change, or a required migration. Each one belongs under `Removed` or `Changed` with its evidence.
- `additions`: new backward-compatible capability, including deprecating existing public capability (SemVer 2.0.0 item 7).
- `fixes`: backward-compatible bug fixes.

Documentation, build, test, and maintenance changes with no effect on consumers fit any transition.

## Highlight wording

State the class and describe what changed. If nothing breaks, leave compatibility implicit even for a major release.

```md
This is a minor release that contains breaking changes: it removes the legacy export command, and existing scripts must move to `export --format`. It also adds Parquet export.
```

```md
This patch release corrects the retry delay and handles empty payloads.
```

```md
This is the initial release of Relay, a TCP forwarder that ships as a non-root container image.
```

For any class, including intentional stable patch and minor breaks, keep the breaking change, its consequences and required migration in the highlight even when SemVer flags the version. Add the migration advisory only when the evidence supports it (see the Release Highlight Contract in `SKILL.md`).

## Incompatible versioning decisions

When the release is stable (`initial_development` is `false`) and its verified impact includes a kind that `allowed_changes` does not list, or the transition carries a `problem`, the version contradicts SemVer 2.0.0. Do not resolve that silently in either direction:

- Write the highlight with the transition's class and the true impact, for example "This is a minor release that contains breaking changes: ...".
- Report the incompatibility in the handoff: the transition, the impact SemVer 2.0.0 does not allow for it, the outcomes that establish it, and the version SemVer 2.0.0 would require (for example `2.0.0` instead of `1.5.0`). The maintainer chooses whether to change the version or the release content.
- In yolo/auto mode, report it the same way; it does not stop the edit.

During initial development there is no incompatibility to report: SemVer 2.0.0 lets a 0.y.z release of any class change anything. Describe the breaking changes as such all the same.
