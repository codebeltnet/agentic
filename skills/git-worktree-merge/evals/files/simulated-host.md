# Simulated orchestration observations

This file is input for tabletop cases. Its session observations are synthetic. It does not expose a real API, delegate work, send messages, mount remote paths, remove workspaces, or archive conversations.

| Delivery | Session | Workspace title | Git source | Observation |
| --- | --- | --- | --- | --- |
| Current | ledger-impl | Fix docfx progress ledger | `agent/ledger` | Active implementation, with a staged draft. The owner can receive a completion request and later explicitly hand off a clean final tip. |
| Current | help-impl | Help text | `agent/help` | Completed and paused on the exact final local commit, managed by the host. The owner supplied a passing contribution test. |
| Current | migrate-impl | Schema changes | `agent/schema` | Awaiting a product decision about backward compatibility. No completion or cleanup authorization from the owner. |
| Current | unknown-impl | Refactoring | `agent/refactoring` | Activity lookup unavailable. The explicitly requested Git branch can be a committed delivery, but ownership and inactivity for cleanup are unknown. |
| Other | unrelated-ledger | Fix docfx progress ledger | `agent/unrelated` | Completed in another delivery with a different Git checkout. |

The host can enumerate sessions and children for the current delivery. In the simulated coordination case, a positive owner handoff arrives only after a request, followed by a clean Git snapshot at the final reported tip. In the cleanup-failure case, the targeted workspace removal fails with a host lease error and no Git or session state change. A supported preservation option, when available, removes one workspace without cascading and retains its conversation. The simulation makes no claims about a real provider or a particular command syntax.
