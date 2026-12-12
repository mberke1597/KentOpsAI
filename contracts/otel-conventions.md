# OpenTelemetry conventions (v0, minimal)

Applications send OTLP (gRPC 4317 or HTTP 4318) to `otel-collector.observability.svc`. Metrics land in Prometheus
via remote write, logs in Loki via native OTLP.

## Resource attributes (all signals)

| Attribute | Example | Note |
|---|---|---|
| `service.name` | `odeme-api` | |
| `service.namespace` | `demo-city` | |
| `service.version` | `1.4.1` | same as image tag |
| `deployment.environment` | `demo` | collector inserts it if missing |
| `kentops.team` | `odeme` | |
| `kentops.service_type` | `api` | `web\|api\|db\|worker\|gateway` |
| `kentops.synthetic` | `false` | |

### loggen (synthetic log generators)

`loggen/` keeps its own names: `service.name` is `ispark-*`, `istanbulkart-*` or `metro-*`, and `service.namespace` is
`ispark`, `istanbulkart` or `metro-digital` (not `demo-city`). That is a deliberate decision: the contracts follow loggen, not the
other way round. Every service is listed in `topology.yaml` with a `namespace` field. loggen adds the attributes above as
**additional** resource attributes: `kentops.team` (`otopark|odeme|ulasim`), `kentops.service_type`, `kentops.synthetic=true`
and `deployment.environment=demo`. Alert rules and dashboards that select by team should match on `kentops_team`, and on
`service_namespace=~"demo-city|ispark|istanbulkart|metro-digital"` when they need "all city apps". `k8s.*` resource attributes
stay fictional (`ispark-prod` etc.).

## Logs

OTel log data model: `Timestamp`, `SeverityText`, `Body` (human readable), `TraceId`, `SpanId`.
Attributes: `event.name` (e.g. `db.pool.exhausted`), `error.type`, `http.route`, `http.response.status_code`,
`db.system`, `kentops.request_id`. Only fake PII values may appear in logs.

Loki index labels (only these): `service_name`, `service_namespace`, `kentops_team`. Everything else is structured
metadata. Loki derives `detected_level` from `SeverityText` verbatim (no case normalisation); services that emit upper case get `ERROR`, `WARN`, `INFO`.
There is no `level` label. Match it case-insensitively so both styles work.
Example LogQL: `{service_name="odeme-api"} | detected_level=~"(?i)error"`.
loggen emits `SeverityText` in lower case by default (`--level-case lower`: `debug|info|warn|error|fatal`); `SeverityNumber` carries the exact OTel level.
`kentops.request_id` is derived from the trace id (`req-` + first 16 hex digits) for every record that has a trace; `event.name`
uses dotted names such as `db.pool.exhausted`, `payment.gateway.timeout`, `redis.oom` (see `EVENT_RULES` in `loggen/common.py`).

## Metrics

Prometheus metric names after the collector's remote-write translation. Resource attributes become labels
(`service_name`, `service_namespace`, `kentops_team`, ...).

| OTel instrument | Prometheus series | Notes |
|---|---|---|
| `http.server.request.duration` (s) | `http_server_request_duration_seconds_{bucket,sum,count}` | labels `http_route`, `http_response_status_code`, `http_request_method` |
| `db.client.connection.count` | `db_client_connection_count{db_client_connection_state="used\|idle"}` | gauge |
| `db.client.connection.max` | `db_client_connection_max` | gauge |
| `kentops.business.*` | `kentops_business_*` | app specific |

## Alerts (Prometheus rules)

Labels: `alertname`, `service`, `team`, `severity` (`info|warning|critical`), `service_type`.
Annotations: `summary` (Turkish), `description`, `runbook_id`.
Alertmanager routes everything to the BFF webhook (`contracts/internal-api.openapi.yaml`).
