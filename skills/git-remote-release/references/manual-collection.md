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

For the current branch, list local commits against the resolved base, never a hardcoded `origin/main`, and enrich them with pull request metadata, labels and descriptions from GitHub:

```bash
git merge-base HEAD {resolvedBase}
git log --format="%H%x09%an%x09%ae%x09%s%x09%b" {resolvedBase}..HEAD
```

Prefer GitHub metadata. Use the Git commit author only where GitHub has none.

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
