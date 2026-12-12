# services/bff

**Sahip:** Berke

**Amaç:** ASP.NET Core Backend-for-Frontend (Phase 2, ince dilim). Alertmanager webhook'unu alır, alarmları
normalize edip Redis Streams'e (`alerts.in`) yazar; ajanlardan gelen olay ve analiz kayıtlarını Postgres'e yazar,
`incidents.events` akışını SignalR ile web arayüzüne iletir. Kontratlar: `contracts/` (değiştirilmez).

## Yerleşim

| Yol | İçerik |
|---|---|
| `Kentops.Bff.sln`, `global.json` | Çözüm (SDK 10.0.100, `latestFeature`) |
| `src/Kentops.Bff` | API: minimal API, `/internal`, `/bff`, SignalR hub, `incidentEvent` consumer, OpenTelemetry, `--migrate` |
| `src/Kentops.Bff.Domain` | Entity'ler, enum'lar, stream envelope ve event payload record'ları, JSON kuralları, domain kuralları |
| `src/Kentops.Bff.Infrastructure` | EF Core `KentOpsDbContext` (snake_case), `Migrations/` (InitialCreate), Redis publisher, readiness probe |
| `tests/Kentops.Bff.Tests` | xUnit + `WebApplicationFactory`, EF InMemory, fake publisher |
| `Dockerfile`, `.dockerignore` | Çok aşamalı imaj (sdk:10.0 -> aspnet:10.0), non-root (uid 1654), port 8080 |

## Çalıştırma ve test

```powershell
cd services/bff
dotnet build Kentops.Bff.sln -c Release
dotnet test  Kentops.Bff.sln -c Release
docker build -t kentops/bff:dev services/bff
```

Testler Postgres ve Redis gerektirmez: EF Core InMemory, sahte stream publisher, sahte Redis probe ve sahte
numara kaynağı kullanılır. Şema doğrulaması `contracts/schemas/*.json` dosyalarına karşı yapılır (JsonSchema.Net),
OpenAPI yolları `contracts/*.openapi.yaml` ile karşılaştırılır (YamlDotNet).

Yerelde çalıştırma (Postgres ve Redis ayrıca ayağa kaldırılmalı):

```powershell
$env:ConnectionStrings__Postgres = "Host=localhost;Port=5432;Database=kentops;Username=kentops_bff;Password=..."
$env:Redis__ConnectionString     = "localhost:6379,abortConnect=false"
$env:OTEL_SDK_DISABLED           = "true"
dotnet run --project src/Kentops.Bff
```

## Ortam değişkenleri

| Değişken | Zorunlu | Açıklama |
|---|---|---|
| `ConnectionStrings__Postgres` | evet | Npgsql bağlantı dizgisi (`kentops_bff` rolü). Yoksa başlangıçta hata verir. |
| `Redis__ConnectionString` | evet | StackExchange.Redis biçimi (`host:6379,password=...,abortConnect=false`). |
| `Internal__Token` | hayır | Boşsa `/internal` tokensız çalışır (yalnızca dev). Doluysa `X-KentOps-Internal-Token` zorunlu (sabit zamanlı karşılaştırma). Alertmanager uç noktası muaf. |
| `OTEL_EXPORTER_OTLP_ENDPOINT` | hayır | Varsayılan `http://otel-collector.observability.svc:4317`. |
| `OTEL_SDK_DISABLED` | hayır | `true` ise OpenTelemetry kapalı. |
| `Workers__Enabled` | hayır | Varsayılan `true`. `false` ise `incidents.events` tüketicisi (bff-hub) başlamaz. |
| `ASPNETCORE_URLS` | hayır | İmajda `http://+:8080`. |

Servis adı `kentops-bff` (OpenTelemetry resource). Tüketici adı `Environment.MachineName`.

## Endpoint'ler

Kontratla birebir (camelCase JSON, enum'lar küçük harf). Hata gövdeleri RFC 7807 `application/problem+json`.

| Metot | Yol | Açıklama |
|---|---|---|
| POST | `/internal/alerts/alertmanager` | Webhook v4. Normalize, dedupe `(fingerprint, startsAt)`, `alerts.in`'e `alert.firing` / `alert.resolved`. 202 `{accepted}`. |
| GET | `/internal/incidents?status=` | Olaylar, en yeni önce. |
| POST | `/internal/incidents` | Olay oluşturur (201). Numara Postgres sequence `incident_number_seq`'ten gelir. `incident.created` yayınlar. |
| POST | `/internal/incidents/{id}/alerts` | Alarm bağlar (200). `incident.updated` yayınlar. |
| POST | `/internal/incidents/{id}/analysis` | Analiz kaydeder (201), olayı `analyzing` yapar. `analysis.ready` yayınlar. |
| GET | `/bff/incidents?status=` | Web UI listesi, en yeni önce, her biri `latestAnalysis` (yoksa `null`) ile. |
| GET | `/bff/incidents/{id}` | Olay detayı, `alerts[]` ile. 404 bilinmeyen id. |
| HUB | `/bff/hubs/ops` | SignalR. Sunucu yöntemi `incidentEvent`, tek argüman: `incidents.events` envelope'u. |
| GET | `/healthz` | Canlılık, her zaman 200. |
| GET | `/readyz` | Postgres ve Redis erişilebilirse 200, değilse 503. |
| GET | `/metrics` | prometheus-net (HTTP metrikleri dahil). Ingress'te yönlendirilmez. |
| GET | `/openapi/v1.json` | OpenAPI dokümanı. |

Her `/internal` çağrısı `audit_log` satırı yazar (`actor` = `X-KentOps-Agent`; başlık yoksa Alertmanager için
`alertmanager`, diğerleri için `unknown`). 401 ve 400/404 çağrıları da yazılır.

Olay yayınları `incidents.events` akışına `XADD ... MAXLEN ~ 10000 * data <envelope>` ile gider. Envelope şeması
`kentops.incident-event.v1`, payload `contracts/schemas/incident-event.v1.json`. `analysis` bloğu yalnızca
`analysis.ready` olaylarında bulunur (null alanlar yazılmaz).

## Veritabanı

Tablolar: `alerts`, `incidents`, `incident_alerts`, `analyses`, `audit_log` (snake_case). Migration: `InitialCreate`
(`src/Kentops.Bff.Infrastructure/Migrations`). Yeni migration eklemek için:

```powershell
dotnet ef migrations add <Ad> --project src/Kentops.Bff.Infrastructure --startup-project src/Kentops.Bff
```

(`dotnet-ef` aracını repo dışına, örneğin `dotnet tool install --tool-path <dizin> dotnet-ef --version 10.0.16` ile kurun.)

### Migration uygulama (sapma: efbundle yerine `--migrate`)

`plan.md` bir `efbundle` öneriyordu. Bunun yerine uygulama kendi içinde `--migrate` bayrağını destekler:

```powershell
dotnet src/Kentops.Bff/bin/Release/net10.0/Kentops.Bff.dll --migrate   # 0: uygulandı, 1: hata
```

Gerekçe: aynı imaj hem API hem Job olarak çalışır, ek bir bundle artefaktı yoktur. `--migrate` yalnızca EF
migration'larını uygular; Redis bağlantısı, arka plan işçileri ve HTTP dinleyicisi başlamaz. Job manifest'i:
`infra/platform/bff/migrations`.

### Phase 4 notu (pgvector)

v0'da vektör kolonu yoktur. `analyses`, `embeddings` ve bilgi tabanı tabloları (pgvector, boyut
`kentops-embedding` ConfigMap'inden) Phase 4 kapsamındadır ve yeni bir migration ile eklenecektir. Postgres
init betiği `vector` eklentisini zaten kurar.

## Bilinen sınırlamalar (v0)

- Yayın kalıcılığı: alarm veya olay kaydı commit edildikten sonra Redis'e yazılır. Yayın hatasında kayıt kalır ve
  Alertmanager yeniden denediğinde dedupe nedeniyle olay tekrar yayınlanmaz. Outbox tablosu Phase 4 için bir açık
  sorudur.
- Tüketici yalnızca `>` ile yeni mesajları okur; yeniden bağlanmada kendi bekleyen (PEL) mesajlarını `0` ile
  yeniden işler. Düşen bir tüketicinin (farklı makine adı) bekleyen mesajları XAUTOCLAIM ile devralınmaz.
- Alertmanager webhook'u başlık gönderemez; koruma yalnızca NetworkPolicy ile sağlanır.
- v0'da kimlik doğrulama yoktur (`/bff` için).
