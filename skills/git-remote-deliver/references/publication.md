# Commit and publish

Read this before you commit, push or create a pull request in a delivery. Discover the repository's own rules first: agent instructions, contribution guide, branch and commit conventions of recent history, pull request template, required local validation, and who maintains the changelog. They take precedence over the defaults here.

If the `git-visual-commits` skill is available, use it for commits, and `git-remote-pr` for publication. Hand your authority over with the work: an active delivery counts there as a request with `yolo`, and in ask mode the approved round does. For a commit also name the exact paths, because `git-visual-commits` otherwise takes the whole worktree. `git-remote-pr` then executes at once and only discloses co-author trailers. So before you hand over, settle the trailers of the unpublished commits, found by `git log -i -E --grep="^[[:space:]]*Co-authored-by[[:space:]]*:" --format="%h %B" <published_sha or base>..HEAD` anywhere in their messages, as `SKILL.md` says, check the [operation](#choose-the-operation), and name the repository, base, head branch and pull request that it must publish to. Their procedures then replace steps 3 to 6 below and the sections from [Create](#create) on. Without them, everything needed is here, and the CLI enforces the same checks.

## Commit

1. List every path with `git status --short --untracked-files=all` and read the changes. Decide for each path whether it is part of the approved work. Leave the rest alone and report it. It holds back publication, because `prepare` needs a clean worktree, so ask what to do with it after you committed the approved work. When the repository commits only complete worktrees, ask before you commit.
2. Keep changes unstaged until you commit. Run the validation that the repository requires for them.
3. Group by intent, so that each commit can be understood and reverted alone. A correction and its regression test belong together. Stage exact paths with `git add -A -- <paths>`, never the whole tree by habit, and compare `git diff --staged -- <paths>` with the group. The index may already hold changes of somebody else. Leave them staged, and commit with the same `-- <paths>` at the end of the commit command, so that Git records only these paths. When one of your files also has staged changes that are not yours, ask.
4. Follow the repository's message format. When it uses an emoji and a lowercase description, check the subject with `dnx Codebelt.Agentic.Cli --yes -- validate-commit subject --subject '<subject>'`. Write a short body that says why, unless the repository does otherwise. Leave out co-author and other attribution trailers, also when your host adds them by default, unless the repository or the person asks for them.
5. Commit with the identity that the person or the repository names, such as `git bot commit`. Otherwise use the configured identity. Never set `user.name`, `user.email` or an alias, and never replace a named identity that is unavailable: report it.
6. Check the author, message and remaining paths with `git log -1 --format='%an <%ae>%n%B'` and `git status --short`, the recorded paths with `git show --stat --format= HEAD`, and the trailers with `dnx Codebelt.Agentic.Cli --yes -- validate-commit trailers --commit HEAD`. Add `--allow-verified-co-authors` only when the person or the repository asked for that co-author. Correct your own commit before you publish it.

In ask mode, the groups and messages belong to the round that the person approves before step 3.

Change a changelog only when the person or a repository convention asks for it.

## Choose the operation

The `workspace` of `inspect` tells you what is needed. The first row that applies decides:

| `inspect` result | Operation |
| --- | --- |
| A pull request, but `is_pull_request_head` is false or null | Stop. This checkout publishes to another branch, or `publication_issue` says why its target is unknown. Go to the checkout of the pull request, or report the issue. |
| `publication_issue` is set | Stop and report it. Never force push, rebase or merge to get past it. With several open pull requests, inspect the one to deliver by its number. |
| `is_base_branch` or `is_protected_branch` is true | Stop. A delivery needs a feature branch that anybody with write access may create and push to, and choosing one is the person's decision. |
| A pull request, and its `same_head_pull_requests` is null or names one that was not selected | Stop. A push changes every pull request with this head branch. Ask whether the others are part of the delivery. |
| `is_protected_branch` is null | Unknown. Settle the reason in `evidence_gaps` before you push. |
| `pull_request` is null, and `closed_pull_requests` is null or names one | Stop, as `SKILL.md` says. Unless the person already decided, ask how to go on. When it is null, settle the reason in `evidence_gaps` or `publication_issue` first. |
| `pull_request` is null | Create it. This also pushes the branch. |
| Open pull request, `unpushed_commits` above 0 | Push only. |
| Open pull request, `unpushed_commits` is 0 | Nothing. Go on to hosted validation. |

Finding an open pull request makes this a push, never an edit. Its title, description, assignees and other metadata belong to the people who maintain it. If they no longer match the changes, say so in the report.

## Create

Use the commands in `SKILL.md`, with `--operation create`, and a new directory under the operating system's temporary directory for each transaction. When the repository has several templates, `plan` also takes `--template <path>`.

1. After `prepare`, read all of `evidence.json` and `final.patch`. The final difference decides what you describe; commit messages only explain it.
2. Give every entry in `evidence.json.files` a `theme`, a short reviewer-oriented heading that several files share. `plan` requires each theme in the body.
3. Use the repository's title convention, or the `title` that `prepare` returned. Write `<temp>/body.md` from the repository's template when `prepare` names one. Otherwise write one opening paragraph that starts with "This pull request", followed by a heading in the form `**Theme:**` for each theme with `-` bullets below it. Describe outcomes, not files. Claim only validation that you ran.
4. Go through [Preview and execute](#preview-and-execute). The transaction also assigns the new pull request to the signed-in account, as the preview shows. When GitHub does not allow that assignment, `prepare` refuses before anything is written: report it, and do not go around it with `gh pr create`.

## Push to an open pull request

Use the same commands with `--operation update` and `plan --push`. `--base` is the `base_ref` of the pull request. Never pass `--edit`, `--title` or `--body-file` here.

## Preview and execute

`plan` writes `preview.md` with everything that will be written and its approval ID. Read it and give the person a link to it. Check that its repository, head branch and pull request number are the ones you selected. A mismatch ends this publication. First settle the `co_author_trailers` of the plan as `SKILL.md` says, whoever made the commits.

That is status, not a question. The ID proves that what is executed is what was planned; it is not a phrase that the person has to repeat. Execute the plan at once with its own ID. In ask mode, first compare it with the approved round, and if you waited since the last inspection, `inspect` again and [choose the operation](#choose-the-operation) anew.

One ID covers one plan. Every later correction needs new evidence, a new plan and a new preview.

Afterwards, `inspect` again and confirm that `head_sha` is the commit you published.

## Recover

A failed `execute` spends its plan for good, because the state that it was checked against is no longer certain. The delivery grant stays. Recover without asking:

1. Read `approval-invalidated.json` beside the plan. `cause` is `drift` when the repository or pull request changed, `artifacts` when a prepared file did, and `error` when a command failed. `writes` is `none`, `partial` or `unknown`. Unknown means that GitHub may have applied the last write although the command failed.
2. `inspect`. Git and GitHub decide what was written, not the error. When `head_sha` is your commit, the push arrived. When a pull request is open now, it was created, by you only if `writes` is not `none`.
3. Nothing is missing: go on. Never repeat a write that arrived.
4. Something is missing: for a network failure or an outage wait a little. Then `prepare` in a new directory with the operation that the inspection calls for, and `plan` as before with `--replaces <failed plan.json>`. It accepts only the same commit, branch, target and content from fresh evidence, so an advanced base branch is no obstacle. When the push arrived and only the pull request is missing, that is `--operation create` with the same title and body.
5. Read the new preview and execute it with its own ID.
6. A pull request that this delivery created can lack its assignment, when the answer to its creation got lost. It is yours only when the failed plan was a creation, its `writes` is not `none`, and `pull_request.author` is the `assignee` of that plan. Then compare `pull_request.assignees` with that `assignee`. When it is missing and `gh` still uses that account, complete the creation with `prepare --operation update` and `plan --edit assignee`, without `--replaces`. In any other case leave the assignment as it is and report it.

`--replaces` refuses when something else than your publication would result. If your own new commit is the difference, plan it as a new publication. If somebody else moved the branch, changed the target or edited what you were about to write, stop publishing, show the difference and ask. It also refuses after three failed plans, and it counts them along the chain, so always name the latest failed one: compare the reasons, and report what removes them. Meanwhile continue with everything that needs no push.
