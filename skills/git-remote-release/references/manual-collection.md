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

For the current branch, resolve local `HEAD` and compare it against the resolved upstream default base (`{resolvedBase}`, never a hardcoded `origin/main`) and any published remote counterpart (`git ls-remote --heads {remote} refs/heads/{branch}`), without pushing:

```bash
git rev-parse HEAD
git merge-base HEAD {resolvedBase}
git log --format="%H%x09%an%x09%ae%x09%s%x09%b" {resolvedBase}..HEAD
git diff --no-ext-diff $(git merge-base HEAD {resolvedBase}) HEAD
```

Reconcile local and remote evidence according to the branch state:

- **Ahead of the remote branch** (remote tip is an ancestor of local `HEAD`): collect remote evidence for the published prefix (`{base}...{remoteTip}`) with the collector or GitHub read-only API so published commits keep full pull request expansion, original commit inventories and REST contributor attribution; read the unpublished local commits (`{remoteTip}..HEAD`) and the complete final diff (`{mergeBase}..HEAD`) from local Git.
- **Behind the remote branch** (local `HEAD` is a strict ancestor of the remote tip): local `HEAD` is already on GitHub, so run the collector with `{localHeadSha}` and `--expected-current-sha {localHeadSha}` instead of the moving branch name, and note beside the delivered link that the remote branch has additional commits beyond local `HEAD`.
- **Diverged or unpublished** (no remote counterpart, or local `HEAD` and the remote tip diverged): never treat the remote tip as representing local `HEAD`; read `{mergeBase}..HEAD` and the final diff locally, enrich any individual commits that already exist on GitHub with read-only pull request and contributor metadata, and disclose the divergence or unpublished state.

Prefer GitHub metadata where commits exist on GitHub. For unpublished local commits, credit the recorded Git author name without inventing `@handles` or broken remote commit URLs, and disclose that unpublished commits have no GitHub pull request or account verification yet. Never push local commits to collect evidence.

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
