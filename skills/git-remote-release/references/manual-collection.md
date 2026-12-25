# Manual collection

Query GitHub and local Git yourself when the collector cannot run, or to close a gap that its `issues` name. Use only read-only requests. The attribution rules decide what the collected data means.

## Routes

Prefer available GitHub MCP tools, such as `github_list_commits`, `github_get_commit` and `github_pull_request_read`; they return structured data without shell access. Otherwise use `gh`:

```bash
gh api --paginate "repos/{owner}/{repo}/compare/{previousRef}...{currentRef}?per_page=100"
gh api --paginate "repos/{owner}/{repo}/commits/{sha}/pulls?per_page=100"
gh api repos/{owner}/{repo}/pulls/{number}
gh api --paginate "repos/{owner}/{repo}/pulls/{number}/commits?per_page=100"
gh api --paginate "repos/{owner}/{repo}/pulls/{number}/files?per_page=100"
```

## A current branch that GitHub does not have

When the user supplies the evidence and nothing can be queried, use what it says about the current default branch, the commits and the final diff instead of running these commands. Rules 1 to 5 still apply. Otherwise local Git defines the range, and GitHub adds what it knows about each commit in it. The local copy of the default branch may be outdated, so let a throwaway clone in a new temporary directory fetch the current one. It borrows the objects of the working repository and changes nothing there. In the working repository, note `{root}` (`git rev-parse --show-toplevel`), `{localHead}` (`git rev-parse HEAD`), `{remoteUrl}` (`git remote get-url` of the remote resolved in Step 1, because `origin` means the working repository inside the clone) and whether `git rev-parse --is-shallow-repository` prints `true`. Then run:

```bash
git clone --quiet --bare --shared "{root}" "{temporaryDirectory}/range.git"
git --git-dir="{temporaryDirectory}/range.git" fetch --quiet "{remoteUrl}" refs/heads/{defaultBranch}:refs/range/base
git --git-dir="{temporaryDirectory}/range.git" log --topo-order --format="%H%x09%an%x09%ae%x09%s%x09%b" refs/range/base..{localHead}
git --git-dir="{temporaryDirectory}/range.git" merge-tree --write-tree refs/range/base {localHead}
```

Only when `merge-tree` exits with 0, compare the tree it printed, as a separate command:

```bash
git --git-dir="{temporaryDirectory}/range.git" diff --no-ext-diff refs/range/base {mergeTree}
```

Keep `--git-dir` on every command, so that none of them can reach the working repository when the clone failed. Without the clone or the fetched default branch there is no range: retry, or report the error and stop. An outdated local base is no substitute, because it lists work that has already shipped as new.

1. **Take the inventory from this log and nothing else.** Whether the branch is ahead of its remote counterpart, has diverged from it or has none never changes the range. Another list, such as `{remoteTip}..HEAD`, also holds commits from outside it, for example after the default branch was merged into the branch.
2. **Read this diff as a prospective merge result.** It shows what merging the branch now would change in the current default branch, including removals, renames and changes made inside merges. That makes it the final diff for the notes. It is not the comparison that GitHub shows for a pull request, and nothing has been merged, so never present it as either.
3. **After a merge that is not clean there is no final diff.** This holds for a conflict (exit code 1), any other failure, a shallow repository and a Git version before 2.38. Never use a tree that a failed `merge-tree` printed, and never let another diff take its place. Describe only what the patches of the inventory's commits show. State the reason below the source lines and in the response, and call the evidence incomplete. Delete the clone afterwards.
4. **Ask GitHub for each commit of the inventory** by its SHA, and keep the answer per commit:
   - **Published:** collect everything below from GitHub. When the branch's tip on GitHub is an ancestor of `HEAD`, the collector can do that for the published part (`{defaultBranch}` to `{remoteTip}`, with `--expected-current-sha {remoteTip}`). Use its answer for commits of the inventory only. It does not cover the revision, so never report it as complete and never verify the notes against it.
   - **Unpublished**, because GitHub answers that it has no such commit (HTTP 404 or 422): local Git is all the evidence there is. Follow the rule for unpublished commits in [source-attribution.md](source-attribution.md#which-sources-qualify).
   - **Any other failure** leaves the commit unresolved, as under [Failed requests](#failed-requests).
5. **Say what is missing.** Tell the user which commits are unpublished, that pull requests, accounts and first contributions cannot be verified for them, and that the changelog link needs a push. Never push to collect evidence.

## Limits

Batch independent requests where supported, with at most four in flight, and honor rate-limit responses. Follow every pagination link, and finish the dependent pull request checks before you compose sources.

## What to collect

1. **Commits in the range**, or for an initial release all commits reachable from the current ref plus the final recursive tree. Record SHA, full message and author login. The compare API can return fewer commits than the range holds, so fetch pages until you have `total_commits` of them.
2. **Associated pull requests of every commit SHA**, with the qualifying URLs. The [endpoint](https://docs.github.com/en/rest/commits/commits#list-pull-requests-associated-with-a-commit) can also return open pull requests.
3. **Each qualifying pull request**: `title`, `html_url`, `user.login`, `user.type`, `merged_at`, `merge_commit_sha`, `base.repo.full_name`, `body` and `labels` from REST. Keep these raw identity fields even when another tool summarizes them.
4. **Its original commits**, with full messages, REST author identities and co-author trailers. Above 250 commits, page through `GET /repos/{owner}/{repo}/compare/{first parent of merge_commit_sha}...{head.sha}` instead and check that it contains every commit of the capped listing.
5. **Its complete changed-file inventory** and the relevant patches. When the compare response is capped or omits a needed patch, fetch the paginated pull request files or individual file and commit diffs.
6. **Co-author accounts**: the paginated GraphQL connection `Commit.authors` for each commit with trailers, then the account `type` through REST. GraphQL queries travel by POST but change nothing. A failed identity lookup is incomplete evidence.

## Failed requests

Authentication errors, rate limits, missing tool capabilities, truncated responses and failed detail requests leave metadata unresolved. Retry as appropriate or try another read-only route. What stays unresolved is reported as incomplete, never filled with commit substitutes.
