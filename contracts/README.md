# contracts/

**Sahip:** Ortak (Berke, Menesay, Mirac)

**Amaç:** Ekip arasındaki kontratlar: OTel alanları, BFF `/internal` API, Redis Streams, model-gateway OpenAPI, skill card şeması ve fix PR formatı.

- Kontrat değişiklikleri yalnızca ayrı bir `feat/contracts-*` PR'ı ile yapılır.
- Her kontrat PR'ı üç sahibin (Berke, Menesay, Mirac) incelemesini gerektirir.

## Sürüm: v0 (Phase 2, ince dilim)

| Dosya | İçerik |
|---|---|
| `otel-conventions.md` | Resource attribute'ları, log/metrik/Loki/alarm etiketleri (minimal) |
| `topology.yaml` | `odeme-api`, `odeme-web`, `odeme-db` + loggen servisleri (`ispark-*`, `istanbulkart-*`, `metro-*`; loggen adlandırması korunur) |
| `internal-api.openapi.yaml` | `POST /internal/alerts/alertmanager`, `GET/POST /internal/incidents`, `POST /internal/incidents/{id}/alerts`, `POST /internal/incidents/{id}/analysis` |
| `bff-api.openapi.yaml` | `GET /bff/incidents`, `GET /bff/incidents/{id}`, SignalR hub `/bff/hubs/ops` (`incidentEvent`) |
| `streams.md` | `alerts.in`, `agent.tasks`, `incidents.events` ve zarf (envelope) kuralları |
| `schemas/*.json` | `streams-envelope`, `alert.v1`, `incident-event.v1`, `agent-task.v1` (örnekler `examples/<ad>/` altında, CI doğrular) |
| `model-gateway.openapi.yaml` | `/v1/chat`, `/v1/embed`, `/v1/models`, token üst sınırı kuralı |
| `pii-patterns.yaml` | Ajan ve gateway'in ortak maskeleme regex'leri |

v1 (Phase 3) kalan dosyaları ekler (skill card, chaos senaryoları, gitea-pr). Kırıcı değişiklik sürüm artışı gerektirir.
Tüm JSON camelCase'dir; tarihler RFC 3339 UTC'dir.
