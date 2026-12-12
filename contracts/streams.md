# Redis Streams (v1)

Redis: `redis.kentops.svc:6379`, password from Secret `redis-credentials` (key `REDIS_PASSWORD`).

Every message has ONE field, `data`, holding the JSON envelope from `schemas/streams-envelope.json`:

```json
{ "schema": "kentops.alert.v1", "id": "<uuid>", "ts": "<RFC3339 UTC>", "type": "alert.firing", "payload": { } }
```

## Streams

| Stream | Writer | Consumer group | Types (payload schema) |
|---|---|---|---|
| `alerts.in` | BFF | `agents` | `alert.firing`, `alert.resolved` (`schemas/alert.v1.json`) |
| `agent.tasks` | BFF | `agents` | `chat.request`, `postmortem.request`, `reanalyze.request` (`schemas/agent-task.v1.json`) |
| `incidents.events` | only the BFF | `bff-hub` (forwards to SignalR), `agents` (optional) | see below (`schemas/incident-event.v1.json`) |

`incidents.events` types (envelope `schema` is always `kentops.incident-event.v1`). The base fields of the payload are
always present; the optional section named in the last column is added for that type.

| Type | Published when | Extra section |
|---|---|---|
| `incident.created` | agent `POST /internal/incidents` | - |
| `incident.updated` | alerts attached, `PATCH /internal/incidents/{id}` | - |
| `analysis.ready` | `POST .../analysis` | `analysis` |
| `suggestion.ready` | `POST .../suggestions` | `suggestion` |
| `fixpr.opened` | `POST .../fix-prs` | `fixPr` (state `waiting`) |
| `fixpr.merged` | Gitea webhook: PR merged by a human | `fixPr` (state `merged`, `approver`) |
| `sync.completed` | Argo CD webhook | `sync` |
| `incident.resolved` | status becomes `resolved` | - |
| `skillcard.drafted` | `POST /internal/skill-cards` | `skillCard` |
| `skillcard.approved` | operator approves in the BFF | `skillCard` |
| `chat.message` | `POST /internal/chat/{sessionId}/messages` (and the operator's own message) | `chatMessage` |

Producers of `agent.tasks` (BFF): `chat.request` from `POST /bff/chat/sessions/{id}/messages`; `postmortem.request` when an
incident becomes `resolved`; `reanalyze.request` when an operator marks an analysis wrong (`POST /bff/incidents/{id}/feedback`).

SignalR (`/bff/hubs/ops`) is fed from `incidents.events` by the `bff-hub` consumer; the generic `resourceChanged` hub event
(`schemas/ops-event.v1.json`, envelope schema `kentops.ops-event.v1`) is produced inside the BFF and is NOT on a Redis stream.
Hub methods are listed in `bff-api.openapi.yaml`.

## Rules

- Writers use `XADD <stream> MAXLEN ~ 10000 * data <json>`.
- Delivery is at-least-once. Consumers are idempotent (agents key on `alertId`, the hub is stateless).
- Consumers read with `XREADGROUP`, create the group with `XGROUP CREATE <stream> <group> $ MKSTREAM` if missing
  (`$`: only new messages; a restarted consumer continues from its group position), and `XACK` after processing.
- A message that stays pending is re-claimed with `XAUTOCLAIM` (min idle 60 s).
- `scenario_id` (chaos ground truth) is never put on any stream.
- The BFF is the only writer to `incidents.events`; agents change state only through `/internal`.
- Compatibility: payload schemas only gain optional fields within `v1`; consumers ignore unknown fields and unknown
  `type` values. A breaking change creates `*.v2.json` and a new envelope `schema` (`kentops.<name>.v2`).
