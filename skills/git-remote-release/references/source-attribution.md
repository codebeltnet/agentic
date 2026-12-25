# Source attribution

Decide which pull requests and commits are sources, whom each one credits and who is new. Apply this to raw evidence: a manual collection, a supplied snapshot, or a gap that the collector left open. Lines that the collector produced with complete evidence need none of this.

## Check the inventory first

A supplied snapshot and data that you fetched yourself need the same completeness checks:

- The number of collected commits equals the comparison's `total_commits`. If it stays lower, warn the user that commit data is capped and do not present Sources as complete.
- Every commit SHA has a successful, fully paginated lookup of its associated pull requests, whatever its subject says. Keep the status per SHA, so that a failed or skipped lookup cannot turn into a direct commit. The one exception is an unpublished commit: local Git has it in the range, and GitHub answered that it does not. That is a status of its own, neither a failed lookup nor proof that no pull request exists.
- Every qualifying pull request has its original commits, as many as its `commits` field states, even when the range holds a single squash commit.

Any other mismatch needs another read-only route or an explicitly incomplete inventory.

## Which sources qualify

**Pull requests.** Keep a pull request when it is merged, its base repository is the release repository, and its integration belongs to the range. Check `merge_commit_sha` against the range together with `merged_at`. For squash or rebase histories where that does not establish inclusion, verify the pull request's commits and their reachability against the resolved refs. Do not require a merge-commit subject, and do not rely on merge dates alone.

- Exclude open, unmerged, unrelated and later-merged pull requests. An association alone does not prove inclusion, so do not take the first API result blindly.
- When several pull requests qualify for one commit, keep each of them. List each pull request once, however many commits map to it.
- When inclusion stays ambiguous, report unresolved source data instead of guessing.
- For a partially included pull request, include only the changes and authors verified in the range.

**Direct commits.** Use a commit as a source only after its lookup shows that no qualifying pull request covers it. A subject without a pull request number is not evidence of a direct commit.

**Unpublished commits.** List each one, so that no work is missing from Sources, with its subject, the recorded Git author name and the short SHA: `* Cache parsed templates by Mia Berg in 4f2c9d1 (not published on GitHub yet)`. Give it no link, no `@handle` and no pull request, because none can be verified. Its co-author trailers are unresolved too: leave them out of Sources and name them to the user.

A pull request source replaces the links of the commits it covers, including its squash or merge commit. It does not replace their evidence or their contributors: credit those on the pull request line and do not list a covered commit just to credit someone.

## Titles, links and order

- Pull request: its title and URL, for example `* Add validation for skill templates by @gimlichael in https://github.com/codebeltnet/agentic/pull/19`.
- Direct commit: the commit subject and commit URL, for example `* Fix script path handling by @gimlichael in https://github.com/codebeltnet/agentic/commit/abc123def`.
- Order sources by first appearance in the comparison, and by pull request number for ties.

## Who is credited

Collect contributors from the pull request author, the REST `author.login` of every included original commit, and verified co-authors. For squash, rebase and merge integrations alike, the original pull request commits are the inventory. Their SHAs can be absent from the comparison; the verified integration establishes their membership.

- Use REST `user.login` for a pull request author and REST `author.login` for a commit, exactly as spelled. Do not use `committer.login`, the nested Git author name, or a login derived from an app slug, display name, email or profile URL.
- Keep a GitHub App's `[bot]` suffix; never strip or invent it. `gh pr view --json author` can return `app/codebelt-aicia` where REST returns `codebelt-aicia[bot]`, so verify a bot or ambiguous identity with `GET /repos/{owner}/{repo}/pulls/{number}`.
- Never drop a pull request opener or commit author because of the name, bot status or the account that opened the release pull request. Keep distinct accounts such as `codebelt-aicia[bot]` and `aicia-bot` apart; a Git display name such as `aicia[bot]` does not replace `author.login`.
- Credit a `Co-authored-by` trailer only when GitHub resolves it to an account with REST `type: User`. Drop unmapped trailers, such as `Claude`, `Freebuff` or an unlinked email, and `Bot` trailers, such as `Copilot`, from Sources and New Contributors.
- When authoritative metadata maps a commit author to no login, credit the recorded name without `@`: `* <title> by <author-name> in <commit-url-or-sha>`.
- Repository-wide contributor lists, reviewers, commenters and the merge actor are not evidence of authorship in this range.

Write each source once, with its unique contributors after `by`: the pull request author first, then the others in the order of their first commit, separated by commas with `and` before the last. Deduplicate logins case-insensitively and keep the API spelling. For example:

```markdown
* V10.0.12/service update by @codebelt-aicia[bot], @aicia-bot and @gimlichael in https://github.com/codebeltnet/aws-signature-v4/pull/34
```

## Who is new

Recognize every verified GitHub `User` whose first contribution to the repository falls in the range, whether they opened a pull request, authored or co-authored one of its commits, or committed directly. Decide by REST account `type`, never by the username: `aicia-bot` can be a `User`, while a GitHub App account is a `Bot`. Do not create a newcomer entry for a `Bot`; an authoritative claim that GitHub generated for one can stay.

- **Initial release:** the complete reachable history with the original merged pull request commits establishes that every verified contributor is new, also without GitHub's generated notes.
- **Returning:** one verified contribution reachable from the resolved previous SHA is enough. Compare immutable account ids, not logins.
- **New in a later release:** this needs the complete earlier history: all commits, pull request membership and author identities, with merged pull requests expanded into their original commits, because squash authors alone make earlier contributors look new. Historical file trees and pull request file lists are not needed, and a missing one is no gap. The current range still needs its own file evidence.
- **Undetermined:** when earlier history failed, is capped or is ambiguous, or an identity maps to no account, the earlier contributors are unknown, not absent. The author of an unpublished commit is undetermined unless a published contribution settles it.

Do not infer a first contribution from a single appearance in a later release, a display name, a contributor list or `author_association`. Evidence that the user supplied for the same range is valid when it is authoritative. When earlier history is unavailable, omit the unverified claim and tell the user, outside the paste-ready file, that first-contribution status could not be fully checked.

List each account once, in the order of first appearance. Link the first verified contributing pull request, or the earliest verified commit for someone who committed only directly. The Sources credit stays as it is.
