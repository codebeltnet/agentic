# Remove integrated sources

Once the combined result is validated, a source worktree and its branch have fulfilled their purpose. Remove each source selected for this integration together with its local branch. The integration request authorizes this, so do not ask again, and apply the same policy to human-created and agent-created worktrees. Handle one source at a time and leave unselected worktrees alone.

## Check

Remove a source only when all of these hold. Otherwise retain it and report the exact reason.

- **Unchanged:** the source still points to the integrated commit and the target to the validated commit.
- **Fully integrated:** the source commit is reachable from the target. In shallow repositories a passing local ancestry check is sufficient; never fetch, deepen, or unshallow to obtain one, and treat missing history as inconclusive. A squash, rebase, or cherry-pick needs a complete, reviewed source-to-target mapping bound to both commit IDs, covering conflict adaptations, deletions, binary and mode changes. Similar patch IDs or passing tests alone are inconclusive. A source holding another delivery is not fully integrated, even when it is clean.
- **Nothing to lose:** no staged, unstaged, hidden, or non-ignored untracked changes, no unresolved Git operation, and no refs under `refs/worktree/`, `refs/bisect/`, or `refs/rewritten/`. Commits superseded by an amend or rebase do not count: once the final tip is integrated, reflog entries never block removal.
- **Not in use:** no session, task, or person is known to be using it. Consult the host's session evidence when available. When activity is reported or explicitly in doubt, retain it.
- **Not protected:** not the primary or target worktree, a protected or default branch, a locked or prunable worktree, or one containing submodules or another registered worktree.

Ignored files are outside this decision: they never block removal, and Git deletes them with the worktree. That loss is permanent, because no commit holds them, so make it visible. List the files that go with `git -C <source-path> -c core.quotePath=false ls-files --others --ignored --exclude-standard`, without `--directory`, which would show a directory but not the files in it. In the progress update before removal, name every file of a short list, about 20 at most. Group a longer one by top-level entry with the file count of each, such as `bin/ (214 files)`, and still name the single files at the top level. Do not open, classify, or ask about them. When the user asked to keep ignored files, retain the worktree.

The verifier covers the Git conditions for ancestry-preserving integration. It reads local state only and cannot see sessions, validation results, or squash equivalence. Pass the confirmed default and any other protected local refs, and `-` as the source path for a branch that is not checked out. Exit `0` means eligible, `1` lists blockers, and `2` means inspection failed, which is inconclusive.

```text
dnx Codebelt.Agentic.Cli --yes -- worktree-state cleanup-check <target-directory> <target-ref> <validated-target-oid> <source-ref> <integrated-source-oid> <source-path-or-> <default-ref> [<protected-ref> ...]
```

Without the verifier, establish the same conditions with the Git commands in [discovery.md](discovery.md) and check the per-worktree refs named above with `git for-each-ref`. A detached source has no branch, so verify its path and commit with Git directly.

## Remove

1. List the ignored files that will be deleted, then run the check immediately before removal.
2. For a managed workspace, use the manager's documented, non-cascading action that preserves conversation history. If it refuses or is unavailable, retain the workspace rather than bypassing it with Git. Otherwise run `git worktree remove -- <absolute-path>`.
3. Run the check again with `-` as the source path, then run `git branch -d -- <branch>` from the validated target. Git may compare against the branch's upstream instead of the target, so a refusal is possible after a proven merge.
4. Confirm the worktree registration, directory, and branch are gone.

When an ordinary command refuses, retain what remains and report partial cleanup. Never escalate to `--force`, `git branch -D`, recursive filesystem deletion, or remote branch deletion. On Windows, Git can unregister a worktree yet leave a directory containing only an ignored junction; report the leftover path.
