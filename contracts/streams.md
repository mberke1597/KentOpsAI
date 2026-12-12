# Redis Streams (v0)

Redis: `redis.kentops.svc:6379`, password from Secret `redis-credentials` (key `REDIS_PASSWORD`).

Every message has ONE field, `data`, holding the JSON envelope from `schemas/streams-envelope.json`:

```json
{ "schema": "kentops.alert.v1", "id": "<uuid>", "ts": "<RFC3339 UTC>", "type": "alert.firing", "payload": { } }
```

| Stream | Writer | Consumer group | v0 types (payload schema) |
|---|---|---|---|
| `alerts.in` | BFF | `agents` | `alert.firing`, `alert.resolved` (`schemas/alert.v1.json`) |
| `agent.tasks` | BFF | `agents` | `chat.request`, `postmortem.request`, `reanalyze.request` (`schemas/agent-task.v1.json`; no v0 producer) |
| `incidents.events` | only the BFF | `bff-hub` (forwards to SignalR) | `incident.created`, `incident.updated`, `analysis.ready` (`schemas/incident-event.v1.json`) |

Rules:

- Writers use `XADD <stream> MAXLEN ~ 10000 * data <json>`.
- Delivery is at-least-once. Consumers are idempotent (agents key on `alertId`, the hub is stateless).
- Consumers read with `XREADGROUP`, create the group with `XGROUP CREATE <stream> <group> $ MKSTREAM` if missing
  (`$`: only new messages; a restarted consumer continues from its group position), and `XACK` after processing.
- A message that stays pending is re-claimed with `XAUTOCLAIM` (min idle 60 s).
- `scenario_id` (chaos ground truth) is never put on any stream.
- The BFF is the only writer to `incidents.events`; agents change state only through `/internal`.
