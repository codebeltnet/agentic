# Choose what to look back on

Use this form only for what the request leaves open or asks to choose. A request that identifies its comparison and asks for no choice starts at once: no field, no summary and nothing to confirm. Never ask about something the request already states. Look at the repository first, with read-only commands, so that the choices carry real names.

| Field | Type | Prompt | Choices | Default | Required |
| --- | --- | --- | --- | --- | --- |
| Comparison | Single-choice | Which change should the retrospective cover? | The applicable ones of: current branch against its base branch; a pull request; a specific commit; a revision range; two release tags; staged changes; uncommitted changes | The current branch against its base when it is ahead, otherwise uncommitted changes when there are any, otherwise the last two release tags | When the request names no comparison |
| Revision | Text | Which one? Give a number, URL, SHA, range or tags. | Offer recent candidates of the chosen kind | The most recent candidate | When the request or the chosen comparison names only a kind, such as "a specific commit", and more than one candidate exists |
| Findings | Multi-choice | I identified N behavioral findings. Which should the report include? | All findings; each finding by name; with several areas, also each area with its number of findings | All findings | When the user asks to see, preview or choose the findings first |

## Presentation

1. Ask one field at a time, with the host's native choices when it has them. Put the default first and mark it "(Recommended)".
2. Offer only what exists. Name the branch and its base, the open pull request, the latest tags or the number of changed files, for example "`feature/queue` against `main`, 14 commits (Recommended)". When the host shows fewer choices than apply, show the most likely ones and name the others in the prompt.
3. Without native choices, list the same choices in the same order with numbers, and accept a number, the text or a revision. An empty answer takes the default.
4. The comparison needs an answer. After asking, end the turn and leave the investigation until the user has replied. Do not take the default because it seems obvious, because only one branch is ahead, or because you have no tool for questions: then the numbered list is your reply.
5. An explicit request to see, preview or choose the findings always gets the findings field, also when they all concern one area, one commit or one method. Ask it once step 2 of the workflow has established the findings: say in a sentence each what every finding is, then end the turn. Without such a request, include all findings and do not ask.
6. The answer to the last field that applies starts the work. "A specific commit" without a revision is not that answer: ask for the revision next. Never ask for confirmation: the user has just said what they want, and the report is a local file that changes nothing else. Name the comparison in the user's words in one line together with your first tool call, not as a reply of its own. Leave out SHAs and the report location, which are not known yet. Once they are resolved, state them in one line together with the next tool call: abbreviated SHAs for commits, and for local work the SHA of `HEAD` and "staged changes" or "uncommitted changes". The user can interrupt to correct either.
7. That first tool call reads [references/historical-execution.md](references/historical-execution.md), or the next reference you need when you have read it already. A message without a tool call ends the turn and leaves the user with nothing. Continue in the same turn through the [workflow](SKILL.md#workflow) to the finished report, without asking again.
8. The findings field sets how many cases the report has. Every included case gets the full treatment, and findings that were not selected are listed in the report by name.
