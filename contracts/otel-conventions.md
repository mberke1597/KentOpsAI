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

## Logs

OTel log data model: `Timestamp`, `SeverityText`, `Body` (human readable), `TraceId`, `SpanId`.
Attributes: `event.name` (e.g. `db.pool.exhausted`), `error.type`, `http.route`, `http.response.status_code`,
`db.system`, `kentops.request_id`. Only fake PII values may appear in logs.

Loki index labels (only these): `service_name`, `service_namespace`, `kentops_team`. Everything else is structured
metadata. Loki derives `detected_level` from `SeverityText` and stores it UPPERCASE (`ERROR`, `WARN`, `INFO`); match it case-insensitively (there is no `level` label).
Example LogQL: `{service_name="odeme-api"} | detected_level=~"(?i)error"`.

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
