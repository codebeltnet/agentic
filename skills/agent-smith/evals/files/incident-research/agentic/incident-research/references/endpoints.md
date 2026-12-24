# Endpoints

Every read endpoint is `GET https://ops.example.test/v2/<name>?incident=<id>` and needs only the incident ID.

| Endpoint | Returns | Service limit |
| --- | --- | --- |
| `identity` | Service and owning team | none published |
| `deployments` | Deployments in the last 72 hours | none published |
| `alerts` | Alerts that fired | none published |
| `metrics` | Error rate and latency series | 2 concurrent requests per token, shared with `logs` and `traces` |
| `logs` | Sampled error logs | 2 concurrent requests per token, shared with `metrics` and `traces` |
| `traces` | Slowest request traces | 2 concurrent requests per token, shared with `metrics` and `logs` |
| `tickets` | Related tickets | none published |
| `changes` | Approved change requests | none published |
| `runbooks` | Matching runbooks | none published |
| `dependencies` | Upstream and downstream services | none published |
| `status` | Public status page entries | none published |
| `oncall` | On-call rota at the time | none published |

Requests over a limit receive `429` with a `Retry-After` header.

Posting to a ticket is `POST /v2/tickets/<id>/comments`. Setting its state is `PUT /v2/tickets/<id>/state`, which returns `409` when the ticket has no research comment.
