# contracts/

**Sahip:** Ortak (Berke, Menesay, Mirac)

**Amaç:** Ekip arasındaki kontratlar: OTel alanları, BFF `/internal` ve `/bff` API, Redis Streams, model-gateway OpenAPI, skill card şeması ve fix PR formatı.

- Kontrat değişiklikleri yalnızca ayrı bir `feat/contracts-*` PR'ı ile yapılır.
- Her kontrat PR'ı üç sahibin (Berke, Menesay, Mirac) incelemesini gerektirir.
- Tüm JSON camelCase'dir; tarihler RFC 3339 UTC'dir; OpenAPI dosyaları 3.1'dir.

## Sürüm: v1 (Phase 3)

v1, v0'ın üzerine **yalnızca ekleme** yapar. v0 istemcileri (stub agent, `web-bare`) değişmeden çalışır. Kırıcı değişiklik sürüm artışı (`2.0.0` / `*.v2.json`) gerektirir.

| Dosya | İçerik | Sürüm | Kim kodlar |
|---|---|---|---|
| `otel-conventions.md` | Resource/log/metrik/Loki/alarm etiketleri, dashboard'un metriklerden türettiği değerler | v1 | Menesay (üretir), Mirac (okur), Berke (alarm kuralları) |
| `topology.yaml` + `schemas/topology.schema.json` | Takımlar, servisler (odeme, loggen: ispark/istanbulkart/metro/tkm, 4 yer tutucu uygulama), bağımlılıklar, görünen ad, dil/runtime | v1 | Menesay (yazar), Mirac (korelasyon), Berke (UI, seed) |
| `internal-api.openapi.yaml` | BFF `/internal/*` (alarm, olay, kanıt, analiz, öneri, fix PR, postmortem, skill card, chat, agent-runs, webhooks, reindex) | 1.0.0 | Berke (sunar), Mirac (çağırır) |
| `bff-api.openapi.yaml` | BFF `/bff/*` (yönetici paneli, operatör sayfası) + SignalR hub olayları | 1.0.0 | Berke (BFF + web) |
| `streams.md` + `schemas/*.json` | `alerts.in`, `agent.tasks`, `incidents.events`, envelope, payload şemaları, `ops-event.v1` | v1 | Berke, Mirac |
| `model-gateway.openapi.yaml` | `/v1/chat`, `/v1/embed`, `/v1/models`, metrikler | 1.0.0 | Berke (sunar), Mirac (çağırır) |
| `skill-card.schema.json` | Skill card şeması ve durum makinesi | v1 | Mirac (taslak), Berke (saklar, onaylatır, UI) |
| `gitea-pr.md` | Fix PR branch/başlık/gövde formatı, etiketler, izinler | v1 | Mirac (açar), Berke (Gitea + webhook) |
| `chaos-scenarios.md` | S1–S4 senaryoları, tetikleme API'si, ground truth kuralları | v1 iskelet | Menesay (sunar), Berke (demo/ölçüm) |
| `pii-patterns.yaml` | Ortak maskeleme regex'leri (ajan + gateway) | v0, değişmedi | Mirac, Berke |
| `examples/<şema>/*.json` | Her JSON şema için örnek payload | v1 | herkes |
| `tools/validate.py` | OpenAPI (3.1, `$ref`, her şemanın `examples` girdisi şemaya göre doğrulanır), topology, runbook front-matter | v1 | Berke |

### v0 → v1 farkları (kırıcı değişiklik yok)
- OpenAPI 3.0.3 → 3.1.0: `nullable: true` yerine `type: [x, "null"]`. Tel formatı aynı; yalnızca üretilen tipler değişir.
- Her path item'da `x-status: implemented|planned`. `planned` uçlar Phase 4'te gelir; web MSW mock'larıyla ilerler. BFF contract testi yalnızca `implemented` uçları zorlar.
- `incident-event.v1`: yeni opsiyonel bölümler (`suggestion`, `fixPr`, `sync`, `skillCard`, `chatMessage`) ve yeni olay tipleri. Mevcut alanlar aynı.
- SignalR: v0'ın `incidentEvent` metodu korunur; tiplenmiş metodlar ve `resourceChanged` eklendi.
- `EvidenceKind` genişledi (`infra_event`, `change_event`, `past_incident`).
- Fix PR durumu: dahili `open|merged|closed`, public `waiting|merged|closed`.

## Doğrulama

```
python -m pip install "jsonschema>=4.18" pyyaml
python .github/scripts/validate_contracts.py   # JSON şemalar + examples/ + YAML ayrıştırma
python contracts/tools/validate.py             # OpenAPI examples, topology, runbook front-matter
```

CI'daki `contracts` işi ikisini de çalıştırır.
