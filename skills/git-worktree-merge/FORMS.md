# Resolve a delivery choice

Use this form only when the target or source scope is unresolved after discovery. A uniquely evidenced scope proceeds directly. Present verified candidates using their exact branch, path, and delivery where available. Never ask the user to select a provider or identify a Git command.

| Field | Type | Prompt | Choices | Default | Required |
| --- | --- | --- | --- | --- | --- |
| Ambiguous identity | Single-choice | Which of these checkouts or contributions did you mean? | Exact candidates for the unresolved target or source | None | When the identifier matches multiple identities |
| Missing delivery scope | Multi-choice | Which contributions should go into this feature branch? | Verified candidates from the current delivery | None | When no source was named and more than one scope is plausible |
| Missing identity | Text | Which feature branch or contribution should I use? | Accept a name, branch, path, or worktree ID | None | When there are no verified choices and the user's intent can resolve the gap |

Ask one field at a time. Show the resolved target and current scope alongside the pending choice so the user can confirm the intended option in the same answer. In plain text, list the same choices in the same order and accept the corresponding exact value or identifier. After a scope choice, recheck Git and proceed with authorized steps. Ask separately only when a distinct repository authorization or actual design decision is required.
