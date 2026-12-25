# Choose what to look back on

Use this form only for what the request leaves open. A request that names its comparison starts at once, and a request that names its defects skips the second field. Look at the repository first, with read-only commands, so that the choices carry real names.

| Field | Type | Prompt | Choices | Default | Required |
| --- | --- | --- | --- | --- | --- |
| Comparison | Single-choice | Which change should the retrospective cover? | The applicable ones of: current branch against its base branch; a pull request; a specific commit; a revision range; two release tags; staged changes; uncommitted changes | The current branch against its base when it is ahead, otherwise uncommitted changes when there are any, otherwise the last two release tags | When the request names no comparison |
| Revision | Text | Which one? Give a number, URL, SHA, range or tags. | Offer recent candidates of the chosen kind | The most recent candidate | When the chosen comparison needs an identity |
| Findings | Multi-choice | I identified N behavioral findings in M areas. Which should the report include? | All findings; each area with its number of findings; select individual findings | All findings | Never |

## Presentation

1. Ask one field at a time, with the host's native choices when it has them. Put the default first and mark it "(Recommended)".
2. Offer only what exists. Name the branch and its base, the open pull request, the latest tags or the number of changed files, for example "`feature/queue` against `main`, 14 commits (Recommended)". When the host shows fewer choices than apply, show the most likely ones and name the others in the prompt.
3. Without native choices, list the same choices in the same order with numbers, and accept a number, the text or a revision. An empty answer takes the default.
4. The comparison needs an answer. After asking, end the turn and leave the investigation until the user has replied. Do not take the default because it seems obvious, because only one branch is ahead, or because you have no tool for questions: then the numbered list is your reply.
5. Restate the resolved comparison with abbreviated SHAs in one line and continue. The investigation only reads the repository, so it needs no second confirmation.
6. Ask for findings only after step 2 of the workflow has established them, and only when the change spans several areas. This question, unlike the comparison, is optional: if the user does not answer, or the host cannot ask, include all of them.
7. The findings field sets how many cases the report has. Every included case gets the full treatment, and findings that were not selected are listed in the report by name.
