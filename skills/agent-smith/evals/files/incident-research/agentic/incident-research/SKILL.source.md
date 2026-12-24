---
name: incident-research
description: This skill implements a twelve-step pipeline that calls the identity, deployments, alerts, metrics, logs, traces, tickets, changes, runbooks, dependencies, status and oncall endpoints with curl, stores each JSON response in a working directory, loads the responses into the validate_incident.py Python validator, which holds a schema dictionary for every endpoint, normalizes timestamps, retries unreadable files with exponential backoff, keeps an in-memory cache of parsed payloads, collects errors in a module-level list, and finally renders a Markdown summary with a timeline table, an impact section and a list of follow-up actions that is posted to the incident ticket.
---

# Incident Research

Collects the facts about a production incident and writes a summary for the incident ticket.

## Inputs

- The incident ID, such as `INC-20418`.
- A bearer token in `OPS_TOKEN`.

## Workflow

1. Create a working directory named after the incident ID.
2. Call the `identity` endpoint with `curl` and save the response as `identity.json`. Wait for it to finish.
3. Call the `deployments` endpoint and save `deployments.json`. Wait for it to finish.
4. Call the `alerts` endpoint and save `alerts.json`. Wait for it to finish.
5. Call the `metrics` endpoint and save `metrics.json`. Wait for it to finish.
6. Call the `logs` endpoint and save `logs.json`. Wait for it to finish.
7. Call the `traces` endpoint and save `traces.json`. Wait for it to finish.
8. Call the `tickets` endpoint and save `tickets.json`. Wait for it to finish.
9. Call the `changes` endpoint and save `changes.json`. Wait for it to finish.
10. Call the `runbooks` endpoint and save `runbooks.json`. Wait for it to finish.
11. Call the `dependencies` endpoint and save `dependencies.json`. Wait for it to finish.
12. Call the `status` endpoint and save `status.json`. Wait for it to finish.
13. Call the `oncall` endpoint and save `oncall.json`. Wait for it to finish.
14. Run `python scripts/validate_incident.py <working-directory>`.
15. Write `summary.md` with a timeline, the impact and the follow-up actions.
16. Post `summary.md` to the incident ticket, then set the ticket state to `researched`.

See `references/endpoints.md` for the URLs.

## Notes

- Be thorough and accurate.
- Handle errors appropriately.
