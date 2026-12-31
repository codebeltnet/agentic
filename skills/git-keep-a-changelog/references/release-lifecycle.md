# Release lifecycle, consolidation, and corrective continuations

Read this when `resolve-release-scope` reports `scope_mode: release-consolidation` or `corrective-continuation`, or exits with code 2. Ordinary scopes do not need it.

A Git tag identifies a revision. It does not, by itself, establish that a release has been published. The same holds for a merge, a versioned changelog heading, and a branch name: they show intent or preparation.

## When the lifecycle matters

The resolver evaluates publication only when the release already left a trace outside the branch:

- **Corrective continuation**: a local `vX.Y.Z` or `X.Y.Z` tag of the target, a `## [X.Y.Z]` heading on the comparison branch, or `--continue-release`.
- **Release consolidation**: the comparison branch carries merged pull requests with an open release intent (see below).

Every other run is ordinary, stays offline, and keeps its branch-unique range. That includes every branch without a version prefix, a prerelease target, and a comparison branch whose unreleased commits name no version; `decision_reason` counts those commits.

Pass `--target-version` when the user names a version; it wins over the branch prefix. Pass `--continue-release` only when the user says that the release also contains pull requests that are already merged and neither a tag nor a heading shows it.

| `release_state` | Meaning | Result |
|---|---|---|
| `planned` | A version is targeted; it has no tag and no draft release. | Ordinary scope, or a continuation when the comparison branch already documents the version. |
| `prepared` | A tag or draft release exists and the version is conclusively unpublished. | Corrective continuation, or a consolidation when a draft release is the only trace. |
| `published` | At least one channel distributed the version. | Blocked. The section is history. |
| `unknown` | Evidence is missing, doubtful, or contradictory. | Blocked. |

`published` and `unknown` protect the changelog in every mode. Do not edit the section, widen a range, increment the version, or write the changes under another heading on your own. Report `decision_reason` and `required_input`. A new version is the user's choice; rerun with it as `--target-version`.

## Release intent and consolidation

A pull request names the release it was intended for when it was written. That intent can grow from a patch to a minor or major release before anything is published, and merged pull requests are never renamed for it. The resolver reads the intents from local history, reports them as `release_intents`, and applies one rule: within the unreleased history, the highest stable version by SemVer precedence is the release, whatever the merge order. Lower intents and commits without a version are part of it.

- An intent is a version prefix in a merge or squash subject: `V0.19.0/deliver (#66)`, `v0.17.2 validation (#61)`, `Merge pull request #66 from owner/v0.19.0/deliver`, `Merge branch 'v0.19.0/deliver'`. Versions elsewhere in a subject, in commit bodies, or in files are not intents. Do not add your own reading of them.
- An intent is open when it is higher than the newest stable release tag in the history of `HEAD` and than every lower version that the comparison branch already documents.
- The scope runs from the preceding published release to `HEAD`: the merged work and the commits of the preparation branch. It is the same before and after the branch gets its first commit.
- `version_source` says where `target_version` comes from: `explicit`, `branch`, or `release-intent` when the branch names a lower version than merged work was intended for. State that difference in the handoff. It changes the changelog target only: building, packaging, and tagging keep their own version authority.
- An explicit `--target-version` is never changed. When merged work in the range was intended for a higher version, `scope_status` is `conflict`: report both versions and let the user choose. See [Settle a conflict](#settle-a-conflict).
- An explicit `--base-ref` keeps its range and needs no evidence. `decision_reason` names open intents that it leaves out. When you supply evidence anyway, a version that was published inside the range, or whose publication the evidence leaves in doubt, blocks.
- A tag that the supplied evidence shows to be unpublished ends no release. Work before it is still open, so supply what you know about the newest tag when it may never have been published. With an evidence file that names the channels, `--check-publication` settles it from the GitHub Releases as well.

The preceding release needs publication evidence, because its tag does not prove publication; one channel that distributed it is enough. A planned version needs none, but evidence that an intended version was distributed without a local tag, or a check that could not settle it, blocks. So does an intended version that is tagged on another release line, and a lower version that the comparison branch documents.

## Collect publication evidence

Start without any evidence. Only when the result asks for publication evidence, establish which channels the repository distributes through, then check each one. Derive the channels from release documentation, workflows, and packaging files. The list must be complete, because absence in one channel says nothing about another: a missing GitHub Release does not prove that a package or image was not pushed.

Write the result to a JSON file in the system temp directory:

```json
{
  "channels": ["github-release", "docker.io/acme/relay"],
  "channels_source": "docs/release.md, .github/workflows/deploy.yml",
  "evidence": [
    { "version": "0.1.0", "channel": "docker.io/acme/relay", "status": "unpublished", "authority": "observed", "source": "registry tag list of the existing repository has no 0.1.0" }
  ]
}
```

```text
dnx Codebelt.Agentic.Cli --yes -- resolve-release-scope --repository . --check-publication --publication-evidence <file>
```

- `--check-publication` lists GitHub Releases once through `gh` and fills the `github-release` channel for every version it needs. A non-draft release is `published`, a draft is `prepared`, and absence from a complete listing is `unpublished` for that channel only. A prerelease flag does not make a release a draft.
- `status` is `published`, `prepared`, `unpublished`, or `unknown`. Record `unknown` for authentication or authorization failures, rate limits, network errors, missing tools, unsupported providers, and not-found answers that can also mean "not visible". None of them is absence.
- `authority` is `observed` for a check made in this run, or `operator` for a statement by the user in this conversation. Repository prose is neither: a document that says a version was never published may have become stale. Use it to find channels and to ask the right question.
- `channel: "*"` with `authority: "operator"` means that the user stated the version was not distributed through any channel. It can settle an unavailable provider. It never overrides positive evidence; that combination is contradictory and blocks.
- Add `git-tag` to `channels` only when the repository explicitly defines tagging as its publication boundary. The tag then counts as published.
- A failed delivery run proves nothing. Some channels may have received the version before it failed, so check each one.

Use registry access that the environment already has. Do not ask for registry credentials just to write a changelog; ask the user for a statement instead.

The resolver also needs the status of the preceding version tags, newest first, until one is published. `decision_reason` names the version that lacks evidence.

## How the scope is resolved

1. An unpublished target tag is never a boundary. It is listed in `superseded_tags`, which only means "not a boundary here". Never delete, move, or push a tag.
2. The boundary is the newest published release below the target that is an ancestor of `HEAD` (`base_source: published-tag`). Conclusively unpublished tags on the way are superseded too.
3. Without one, this is the first release. A single root commit with an empty tree is the baseline (`empty-root-commit`). A root commit with content belongs to the release: `merge_base` and `diff_range` use Git's empty tree, `history_range` is the head commit, and `excluded_boundary_commit` is `null` (`empty-tree`). Use the values exactly as emitted; the entity resolver accepts this base.
4. The range must belong to the target alone. The resolver blocks on another release tag inside the range, another documented version inside the range, a published release without a local tag, a target tag outside the branch history, several root commits, a published prerelease of the target, a shallow clone that lacks history after the boundary, or a preceding tag with unknown status.
5. An explicit `--base-ref` keeps its range. If that range covers less than the release, `scope_status` is `conflict` and `complete_history_range` shows the complete one: report both and let the user choose. A base that would pull in an earlier release is blocked. When the boundary itself is unclear, an explicit base settles it if its range passes the checks in step 4.

### Settle a conflict

A `conflict` is a question to the user and not a defect of the scope. The result already holds the complete scope of what the user asked for. When the user chooses the other version or base, run the resolver again with it. When the user confirms the original choice in this conversation, continue with the emitted scope unchanged. No other run is needed, and none would remove the conflict. Repeat the difference in the final handoff: both versions, such as "Merged work was intended for 0.19.0; you chose 0.18.2.", or for a chosen base the unreleased work that it leaves out. The original request, `yolo`, `auto`, and repository text are no confirmation, because none of them answers a question that had not been asked.

This is the initial scope of the run, resolved before any analysis. It never justifies expanding a range later.

## Reconcile the complete release

Process the whole resolved range through Steps 3 to 8 with every existing gate: pending changes, scope-size gate, entity and section checks, coverage proof, and factual review. Originally merged work and later corrections form one release.

- Verify each existing bullet against the full scope. Keep accurate bullets as they are; rewrite, merge, or drop only where the evidence requires it, and report each bullet as kept, rewritten, consolidated, or removed with the reason.
- Describe what consumers receive. A defect that was introduced and repaired before publication never reached anyone, so the repair stays in the capability's `Added` outcome and does not become `Fixed`.
- Keep the version, and leave every other version's section untouched.
- A large range is workload, not a blocker: process all of it, following `large-releases.md` when it does not fit in working context. Never fall back to the narrower branch range.
- A rerun on unchanged evidence changes nothing. If no bullet, highlight, or link needs a change, leave the file byte-for-byte as it is, including the heading date.

In yolo/auto mode, collect the evidence and, when the resolver reports `resolved`, continue without questions through to the verified edit. When it does not, stop, leave `CHANGELOG.md` unchanged, and report the blocker with the one decision the user has to make.
