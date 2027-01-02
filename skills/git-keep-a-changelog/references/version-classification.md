# Version Classification

Read this when the release breaks something, when `version_transition.class` is `initial` or missing for a concrete target, when the transition reports a `problem`, or when the impact is not in `allowed_changes`.

The version class comes from the version transition alone, and the compatibility impact from the verified evidence alone. Neither decides the other: a minor release can contain breaking changes, and a major release can contain none.

## Version class

`resolve-release-scope` emits `version_transition` for every concrete target:

| Field | Meaning |
|---|---|
| `previous_version` | The preceding stable release: the highest lower stable release tag in the history of `HEAD`, otherwise the highest lower stable version in `CHANGELOG.md` at `HEAD`. Pre-release tags never count. |
| `previous_source` | `release-tag` or `changelog-heading`; `null` without a predecessor. |
| `class` | `major`, `minor`, or `patch` for the first number that changes; `initial` without a predecessor. A pre-release target such as `2.0.0-rc.1` is classified by its `MAJOR.MINOR.PATCH` core. |
| `initial_development` | `true` when the target's major version is `0`. |
| `allowed_changes` | What SemVer 2.0.0 permits for the transition: `breaking`, `additions`, `fixes`. Everything during initial development, for an `initial` release, and for a major release; `additions` and `fixes` for a stable minor; `fixes` for a stable patch. |
| `problem` | A transition that SemVer 2.0.0 does not allow: lower numbers that were not reset, or a target below a stable release already in the history of `HEAD`. |

Write the class exactly as emitted. The version is the maintainer's decision, and publication state has no effect on the class.

## Compatibility impact

A `BREAKING CHANGE:` footer, a `!` marker, or a dramatic subject is a lead to verify, not a finding.

- `breaking`: a surviving change that requires existing consumers to change, such as a removed or renamed public capability, an incompatible contract, behavior, configuration, or requirement, or a required migration. Put each one under `Removed` or `Changed` with its evidence. A removal that was restored or a test-only dependency change is not breaking.
- `additions`: new backward-compatible capability, including the deprecation of an existing public capability.
- `fixes`: backward-compatible bug fixes.

Documentation, build, test, and maintenance changes without an effect on consumers fit any transition.

## Highlight wording

```md
This is a minor release that contains breaking changes: it removes the legacy export command. Scripts that call it fail until they move to `export --format`. It also adds Parquet export.
```

```md
This is the initial release of Relay, a TCP forwarder that ships as a non-root container image.
```

Name every breaking change, what fails, and the required migration in any class, also when a stable patch or minor release breaks something on purpose.

## Incompatible versioning decisions

When a stable release has an impact that `allowed_changes` does not list, or the transition carries a `problem`, the version contradicts SemVer 2.0.0. Do not resolve that silently:

- Keep the target version, and write the highlight with the emitted class and the true impact.
- In the handoff, report the transition, the impact it does not allow, the outcomes that establish it, and the exact version that SemVer 2.0.0 requires, for example `2.0.0` instead of `1.5.0`. The maintainer decides whether to change the version or the content.
- This never stops the edit, in any mode.

A 0.y.z release has no such incompatibility to report. Describe its breaking changes as such all the same.
