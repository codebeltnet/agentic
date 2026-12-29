# Commit and publish

Read this before you commit, push or create a pull request in a delivery. Discover the repository's own rules first: agent instructions, contribution guide, branch and commit conventions of recent history, pull request template, required local validation, and who maintains the changelog. They take precedence over the defaults here.

If the `git-visual-commits` skill is available, use it for commits, and `git-remote-pr` for publication. Tell them what is authorized: the delivery grant, whether `yolo` or `auto` applies, and for a commit the exact paths, because `git-visual-commits` otherwise takes the whole worktree. Their procedures then replace steps 3 to 6 below and the sections from [Create](#create) on. Without them, everything needed is here, and the CLI enforces the same checks.

## Commit

1. List every path with `git status --short --untracked-files=all` and read the changes. Decide for each path whether it is part of the approved work. Leave the rest alone and report it. It holds back publication, because `prepare` needs a clean worktree, so ask what to do with it after you committed the approved work. When the repository commits only complete worktrees, ask before you commit.
2. Keep changes unstaged until you commit. Run the validation that the repository requires for them.
3. Group by intent, so that each commit can be understood and reverted alone. A correction and its regression test belong together. Stage exact paths with `git add -A -- <paths>`, never the whole tree by habit, and compare `git diff --staged` with the group.
4. Follow the repository's message format. When it uses an emoji and a lowercase description, check the subject with `dnx Codebelt.Agentic.Cli --yes -- validate-commit subject --subject '<subject>'`. Write a short body that says why, unless the repository does otherwise. Leave out co-author and other attribution trailers, also when your host adds them by default, unless the repository or the person asks for them.
5. Commit with the identity that the person or the repository names, such as `git bot commit`. Otherwise use the configured identity. Never set `user.name`, `user.email` or an alias, and never replace a named identity that is unavailable: report it.
6. Check the author, message and remaining paths with `git log -1 --format='%an <%ae>%n%B'` and `git status --short`, and the trailers with `dnx Codebelt.Agentic.Cli --yes -- validate-commit trailers --commit HEAD`. Correct your own commit before you publish it.

Without `yolo` or `auto`, show the groups and messages and wait before step 3.

Change a changelog only when the person or a repository convention asks for it.

## Choose the operation

`inspect` without a number tells you what is needed:

| `inspect` result | Operation |
| --- | --- |
| `pull_request` is null | Create it. This also pushes the branch. |
| Open pull request, `unpushed_commits` above 0 | Push only. |
| Open pull request, `unpushed_commits` is 0 | Nothing. Go on to hosted validation. |
| `publication_issue` is set | Stop and report it. Never force push, rebase or merge to get past it. |
| `is_base_branch` is true | Stop. A delivery needs a feature branch, and creating one is the person's decision. |

Finding an open pull request makes this a push, never an edit. Its title, description, assignees and other metadata belong to the people who maintain it. If they no longer match the changes, say so in the report.

## Create

Use the commands in `SKILL.md`, with `--operation create`, and a new directory under the operating system's temporary directory for each transaction. When the repository has several templates, `plan` also takes `--template <path>`.

1. After `prepare`, read all of `evidence.json` and `final.patch`. The final difference decides what you describe; commit messages only explain it.
2. Give every entry in `evidence.json.files` a `theme`, a short reviewer-oriented heading that several files share. `plan` requires each theme in the body.
3. Use the repository's title convention, or the `title` that `prepare` returned. Write `<temp>/body.md` from the repository's template when `prepare` names one. Otherwise write one opening paragraph that starts with "This pull request", followed by a heading in the form `**Theme:**` for each theme with `-` bullets below it. Describe outcomes, not files. Claim only validation that you ran.
4. Go through [Preview and execute](#preview-and-execute).

## Push to an open pull request

Use the same commands with `--operation update` and `plan --push`. Add `--base <base_ref>` to `prepare` when the pull request does not target the default branch. Never pass `--edit`, `--title` or `--body-file` here.

## Preview and execute

`plan` writes `preview.md` with everything that will be written and its approval ID. Read it and give the person a link to it. First settle the `co_author_trailers` of the plan as `SKILL.md` says, whoever made the commits.

- With `yolo` or `auto`, that is status: execute this plan at once with its own ID.
- Otherwise wait for the exact phrase `approve APR-...` from that preview. "Yes" or "looks good" is not enough; show the same preview and phrase again.

One ID covers one plan. Every later correction needs new evidence, a new plan and a new preview.

When `execute` fails, its approval has ended, with `yolo` too. Keep the files, report what the message says was and was not written, and stop publishing this pull request until the person asks for a refresh. Never prepare a replacement on your own. If the branch was pushed or the pull request created before the failure, say so. Other pull requests in the delivery continue.

Afterwards, `inspect` again and confirm that `head_sha` is the commit you published.
