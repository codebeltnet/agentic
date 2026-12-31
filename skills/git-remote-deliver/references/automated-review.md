# Automated review

Read this before you act on findings of Greptile or another automated reviewer.

## Collect

`inspect --reviews` returns the review threads that are open or in which a person took part, the reviews and the comments with their full text. Greptile usually puts its score, such as "Confidence Score: 4/5", in a comment or review and edits it after later pushes. Check which commit it covers: compare its commit or `updated_at` with your last push. A score for an earlier commit is outdated, not a result.

Read what people wrote before you judge a finding. A resolved discussion, the pull request description or the history may already hold the decision that the finding contradicts.

For a thread with `outdated: true`, or a finding on an earlier commit, look at the current code. It may be addressed already.

If the reviewer does not run again after a push, report the last covered commit. Post a trigger comment only when the person or the repository's own instructions ask for it.

## Decide

Write down for yourself what would have to be true for the finding to be a defect, and test exactly that. Trace the callers, run the case, or write the failing test. If you cannot confirm or refute it, say so, ask, and go on with the other findings.

Do not add defensive code for impossible states, abstractions, cosmetic changes or tests that only restate the implementation to raise a score.

## Reply and resolve

Only threads with `participation: automated` are yours. `person` includes the person you work for: leave the thread to them, and offer a draft answer in your report. The CLI refuses these threads. Never go around it with `gh` or the API.

Write the reply to a file outside the repository. Two or three sentences are enough: the disposition, the reason, and the evidence as a file, test, commit or documented decision. In ask mode, its text is part of the round that the person approves.

Then use `reply` and `resolve` as `SKILL.md` shows them:

- `--expected-head`, `--last-comment` and `--thread-version` are the `head_sha` and the `last_comment` and `version` of the thread as you assessed them. The version also changes when a comment is edited. If the command says that something changed, inspect and reassess. Do not just pass the new value.
- For `resolve`, `--last-comment` is your own reply, with the `version` that belongs to it. Take both from the result of `reply`, or from a later inspection in which the thread ends with your reply (`is_agent_reply` on the last comment) and the head commit is unchanged. When another comment follows your reply, read and assess it first. Never pass the newest ID only because it is the newest.
- `already-replied` means that the thread is what you assessed plus one agent reply for the same head commit, and `already-resolved` that it is closed. Continue. An agent reply for an earlier commit is not an answer for this one: after you read it, pass its ID and version, and `reply` adds yours.
- When the CLI says that GitHub accepted a write but could not confirm it, or that it is unknown whether it was applied, inspect before you repeat anything.
- GitHub offers no lock, so two agents can still answer a thread in the same moment. Deliver a pull request from one session only. After such a double reply, `resolve` refuses until you have read the thread again.
- Reply before you resolve, so that the reason stays visible.
- Leave a thread open when the reviewer answered with a new argument that you have not assessed.
- The reply is posted from the account that `gh` uses, usually the person's own. The CLI marks it invisibly as automated, which keeps it distinct from what the person writes. State facts; do not speak for the person's opinion.

A finding that exists only in a summary comment has no thread. Assess it the same way and put the disposition in your report.

## Confidential findings

If a finding shows an exploitable vulnerability that is not public, stop before any public trace: no reply, commit message, branch name or pull request text that describes it. Tell the person privately what you found and how the repository handles security reports.
