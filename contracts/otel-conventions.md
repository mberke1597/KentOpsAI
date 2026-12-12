# OpenTelemetry conventions (v1)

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
**additional** resource attributes: `kentops.team` (`odeme|ispark|istanbulkart|metro|traffic|environment`), `kentops.service_type`, `kentops.synthetic=true`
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

## v1 additions

v1 is additive over v0 (nothing above changed). The rules below are binding for Menesay's apps, `synthetic-logs` and `chaos`,
for Berke's alert rules and dashboards, and for what Mirac's agents may rely on.

### Team and service ids
`kentops.team` is one of `odeme`, `ispark`, `istanbulkart`, `metro`, `traffic`, `environment` (list and display names in `topology.yaml` under `teams`).
`service.name` must exist in `topology.yaml`; an unknown service is shown as "bilinmeyen servis" and cannot be correlated.
`service.version` equals the image tag in `infra/city-manifests/<app>/kustomization.yaml`; the BFF compares it with deploy events.

### Required telemetry per real app
- Traces: server span per request, client spans for DB and HTTP calls (`http.route`, `db.system`, `peer.service` for outgoing calls to other services).
- Metrics: `http.server.request.duration`, `db.client.connection.count` (`state=used|idle`) and `db.client.connection.max` for every service with a DB pool,
  `process.cpu.utilization`. Without these the executive dashboard cannot compute error rate, p95 latency and availability.
- Logs: ERROR/WARN lines carry `event.name`, `error.type` where applicable, and the trace ids. Deploy marker: one INFO log with
  `event.name=app.started` and the `service.version` on every start.

### What the dashboard derives from metrics (so apps must emit them)
| Dashboard value | Source |
|---|---|
| error rate (%) | `sum(rate(http_server_request_duration_seconds_count{http_response_status_code=~"5.."}[5m])) / sum(rate(http_server_request_duration_seconds_count[5m]))` per `service_name` |
| p95 latency (ms) | `histogram_quantile(0.95, sum by (le, service_name) (rate(http_server_request_duration_seconds_bucket[5m])))` |
| up state | collector last-seen timestamp / `up` per `service_name`; `up` = all instances, `partial` = some, `down` = none |
| availability 30 d | share of 1-minute samples where the service was `up` and its 5xx rate was below 5 % |
| users affected | BFF estimate from the request rate of the affected services during the incident |

### Alerts (Prometheus rules), v1
Labels: `alertname`, `service`, `team`, `severity` (`info|warning|critical`), `service_type`. A rule that belongs to a chaos scenario also
carries `scenario_id` (ground truth: stripped by the BFF before alerts reach agents; never show it on dashboards).
Annotations: `summary` (Turkish, one sentence), `description`, `runbook_id` (must equal the `id` of a file in `docs/knowledge/runbooks/`).
Alertnames are PascalCase and prefixed by the app (`OdemeDbPoolSaturation`). The Grafana data link
`http://kentops.localhost/operator?alert=${__field.labels.fingerprint}` works for alerts routed through Alertmanager.

### AI platform metrics (model gateway, see `model-gateway.openapi.yaml`)
`kentops_llm_requests_total`, `kentops_llm_tokens_total`, `kentops_llm_latency_seconds_bucket`, `kentops_llm_gpu_seconds_total`,
`kentops_llm_pii_masked_total`, `kentops_llm_external_calls_total` (always 0). Label `agent` values: `orchestrator`, `monitoring`,
`suggestion`, `postmortem`, `stub-agent`, `bff`.

### Cardinality rules
No user ids, request ids or URLs containing ids as metric labels. `http.route` is the route template. Loki labels stay
`service_name`, `service_namespace`, `kentops_team`.
