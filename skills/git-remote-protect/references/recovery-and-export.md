# Export, Partial Failure Recovery, and Inherited Policies

## Portable backup export

Run `export` before any manual governance change or to archive a repository's current protection baseline:

```text
dnx Codebelt.Agentic.Cli --yes -- git-remote-protect export --repository owner/repo --output-directory <temp-directory>
```

The command writes two files in the scratch directory:

- `export.json` (`codebeltnet/git-remote-protect/export/1`): captures repository metadata, repository rulesets, inherited rulesets, legacy branch protection, environments with reviewers/wait-timer/self-review/bypass/custom ref policies, Actions permissions, workflow permissions, and any read-access gaps.
- `recovery.md`: concrete rollback principles and baseline `gh api` restoration commands tailored to the captured state.

During `apply`, the tool also automatically writes `pre-apply-export.json` into the transaction workspace before issuing the first remote mutation.

## Handling partial failures and idempotent retries

GitHub governance mutations span multiple REST endpoints and are not transactionally atomic. When `apply` fails partway through:

1. Execution stops immediately on the failing step and records `apply-result.json` with `status: "partial_failure"`, `completed_operations`, `failed_operation`, `remaining_operations`, and the path to `pre-apply-export.json`.
2. The tool writes `approval-invalidated.json` so the partially applied plan cannot be replayed against stale assumptions.
3. Preserve the failed workspace untouched for auditability.
4. Resolve the underlying transient or configuration error, then start a **fresh** `discover -> assess -> plan` cycle in a new scratch workspace. Already-applied rulesets, environment settings, and workflow permissions are recognized as compliant and skipped automatically, so the new plan contains only the remaining operations.
5. Show the new preview and obtain fresh approval under the [approval rules](../SKILL.md#authorization-and-safety-posture). Never carry `yolo` or `auto` over from a failed attempt. Apply the remaining steps and confirm post-apply verification passes.

When every write succeeds, `apply-result.json` is recorded with `status: "applied_unverified"` and all completed operations before post-apply verification starts. If verification cannot run, that record stays; if verification fails, the status becomes `verification_failed`. Either way the approval is invalidated, and recovery follows the same fresh cycle.

Only one `apply` runs in a workspace at a time. A second one exits before any check or remote write.

## Rollback caveats

- **Environment `PUT` safety:** Updating an environment via `PUT` preserves existing environment secrets and variables, but replaces protection rules and reviewer lists with the submitted body. Always restore the full payload from `export.json` or `pre-apply-export.json`; never issue an empty `PUT`.
- **Ruleset IDs:** Updating an existing ruleset preserves its numeric ID. Deleting and recreating a ruleset assigns a new ID; reference rulesets by name rather than stale IDs.
- **Inherited Organization and Enterprise policies:** Policies with `source_type` equal to `Organization` or `Enterprise` cannot be modified from repository scope. If an inherited policy returned HTTP 403 when hydrating details (`details_accessible: false`), inspect it with organization administrator permissions before assuming compatibility or requesting changes.
