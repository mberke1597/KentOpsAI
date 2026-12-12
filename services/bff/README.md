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
docker build -f services/bff/Dockerfile -t kentops/bff:dev .   # bağlam depo kökü (docs/knowledge için)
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
| `Internal__Token` | hayır | Boşsa `/internal` tokensız çalışır (yalnızca dev). Doluysa `X-KentOps-Internal-Token` zorunlu (sabit zamanlı karşılaştırma). Alertmanager ve webhook uç noktaları muaf. |
| `Webhooks__GiteaSecret` | prod'da evet | Gitea webhook HMAC anahtarı (`X-Gitea-Signature`). Boşsa Development dışında 503. Asla loglanmaz. |
| `Webhooks__ArgoSecret` | prod'da evet | Argo CD webhook paylaşılan sırrı (`X-KentOps-Webhook-Secret`). Boşsa Development dışında 503. |
| `OTEL_EXPORTER_OTLP_ENDPOINT` | hayır | Varsayılan `http://otel-collector.observability.svc:4317`. |
| `OTEL_SDK_DISABLED` | hayır | `true` ise OpenTelemetry kapalı. |
| `Workers__Enabled` | hayır | Varsayılan `true`. `false` ise outbox yayıncısı (`OutboxPublisher`) ve `incidents.events` tüketicisi (bff-hub) başlamaz. |
| `Topology__Path` | hayır | Topoloji dosyasının yolu. Varsayılan `/etc/kentops/topology.yaml`. |
| `Prometheus__Url` | hayır | Prometheus adresi. Varsayılan `http://prometheus.observability.svc:9090`. |
| `Prometheus__TimeoutSeconds` | hayır | İstek zaman aşımı, varsayılan 2 sn. |
| `Prometheus__CacheSeconds` | hayır | Sorgu sonucu önbelleği, varsayılan 10 sn. |
| `AiUsage__TryPerGpuSecond` | hayır | Tahmini maliyet: GPU saniye başına TRY (varsayılan 0,0065). Faturalanmaz. |
| `AiUsage__BudgetGpuSecondsPerMonth` | hayır | Aylık GPU saniye bütçesi, varsayılan 108000. Aralık pay oranında alınır. |
| `AiUsage__ModelName`, `AiUsage__ModelProfile`, `AiUsage__EmbeddingModel` | hayır | Yanıttaki model bilgisi (yalnızca lokal modeller). |
| `ASPNETCORE_URLS` | hayır | İmajda `http://+:8080`. |

Servis adı `kentops-bff` (OpenTelemetry resource). Tüketici adı `Environment.MachineName`.

## Endpoint'ler

Kontratla birebir (camelCase JSON, enum'lar küçük harf). Hata gövdeleri RFC 7807 `application/problem+json`.

| Metot | Yol | Açıklama |
|---|---|---|
| POST | `/internal/alerts/alertmanager` | Webhook v4. Normalize, dedupe `(fingerprint, startsAt)`, `alerts.in`'e `alert.firing` / `alert.resolved` (outbox üzerinden). 202 `{accepted}`. |
| GET | `/internal/incidents?status=&since=` | Olaylar, en yeni önce. `since` (RFC 3339) `updatedAt >= since` süzer. |
| POST | `/internal/incidents` | Olay oluşturur (201). Aynı idempotency anahtarıyla tekrar çağrılırsa mevcut olayı 200 ile döner, yayın yapmaz. Numara Postgres sequence `incident_number_seq`'ten gelir. `incident.created` yayınlanır. |
| GET | `/internal/incidents/{id}` | Olay durumu ve bağlı alarm id'leri (ham kanıt yok). 404 bilinmeyen id. |
| PATCH | `/internal/incidents/{id}` | `status`, `severity`, `title`. Durum geçişi `IncidentStatusRules` ile denetlenir: ileri (open→analyzing→mitigating→resolved, open→mitigating/resolved olabilir), geriye ve `resolved`'dan çıkış 422. Değişiklik yoksa 200, yayın yok. İlk `resolved` `resolvedAt` yazar ve `incident.resolved` yayınlar; diğer değişiklikler `incident.updated`. |
| POST | `/internal/incidents/{id}/alerts` | Alarm bağlar (200). Yalnızca yeni alarm varsa `incident.updated` yayınlanır; zaten bağlı alarmlar no-op. |
| POST | `/internal/incidents/{id}/analysis` | Analiz kaydeder (201), olayı `analyzing` yapar. `analysis.ready` yayınlar. |
| POST | `/internal/incidents/{id}/evidence` | Maskelenmiş kanıt dizisi (1–100 öğe, gövde en fazla 64 KB, `excerpt` en fazla 4000 karakter; aşımda 413/400). Aynı `evidenceId` olayda tekrarlanırsa 409. Yayın yok. |
| POST | `/internal/incidents/{id}/suggestions` | Öneri seti (201). `suggestion.ready` yayınlar. |
| POST | `/internal/incidents/{id}/fix-prs` | Gitea'da açılmış fix PR'ı kaydeder (201, durum `open`). `fixpr.opened` (durum `waiting`) yayınlar. Aynı `repo` + `number` 409. |
| POST | `/internal/incidents/{id}/postmortem` | Postmortem taslağı (Markdown, 201). Yayın yok. |
| POST | `/internal/deployments` | Manuel/chaos dağıtım kaydı (201). Yayın yok. |
| POST | `/internal/chat/{sessionId}/messages` | Sohbet oturumuna AI cevabı (201). Oturum yoksa 404. Oturum bir olaya bağlıysa `chat.message` yayınlanır. |
| POST | `/internal/agent-runs` | Ajan çalışma kaydı (201). Yayın yok. |
| POST | `/internal/webhooks/gitea` | Gitea `pull_request` webhook'u (opened, reopened, closed/merged). `fix_prs` günceller, merge'de `fixpr.merged`. İmza: `X-Gitea-Signature`. Bkz. "Webhook'lar". |
| POST | `/internal/webhooks/argocd` | Argo CD notifications (`on-deployed`, `on-sync-succeeded`). `deployments` yazar, uygun fix PR varsa `sync.completed`. Gizli anahtar: `X-KentOps-Webhook-Secret`. |
| GET | `/bff/incidents?status=` | Web UI listesi, en yeni önce, her biri `latestAnalysis` (yoksa `null`) ile. |
| GET | `/bff/incidents/{id}` | Olay detayı, `alerts[]` ile. 404 bilinmeyen id. |
| HUB | `/bff/hubs/ops` | SignalR. Sunucu yöntemi `incidentEvent`, tek argüman: `incidents.events` envelope'u. |
| GET | `/healthz` | Canlılık, her zaman 200. |
| GET | `/readyz` | Postgres ve Redis erişilebilirse 200, değilse 503. |
| GET | `/bff/overview` | Şehir sağlığı, ekipler, aktif olaylar, başlık KPI'ları ve yerel model kanıtı. |
| GET | `/bff/summary` | Kurallarla üretilen Türkçe özet cümleleri (`generatedBy: rules`). |
| GET | `/bff/services?team=&status=&synthetic=` | Servisler: durum, erişilebilirlik, hata oranı, p95, bağımlılıklar. |
| GET | `/bff/services/topology` | Bağımlılık grafiği (düğüm ve kenarlar). |
| GET | `/bff/services/{id}` | Bir servis, açık ve son 30 gün kapanan olaylar, son AI fix PR'ları. 404 bilinmeyen id. |
| GET | `/bff/teams` | Ekipler, toplu durum ve açık olay sayısı. |
| GET | `/bff/agents` | Ajan durumu (`agent_runs` ve sabit ajan listesi). |
| GET | `/bff/stats/kpis?weeks=` | Haftalık KPI'lar (1..26, varsayılan 8). Son öğe bu hafta. |
| GET | `/bff/stats/alarms?weeks=` | Alarm istatistikleri ve alarm/olay oranı. |
| GET | `/bff/stats/ai-usage?range=24h\|7d\|30d` | Lokal model kullanımı, tahmini maliyet ve bütçe. |
| GET | `/metrics` | prometheus-net (HTTP metrikleri ve `kentops_bff_kpi_*`). Ingress'te yönlendirilmez. |
| GET | `/openapi/v1.json` | OpenAPI dokümanı. |

Her `/internal` çağrısı `audit_log` satırı yazar (`actor` = `X-KentOps-Agent`; başlık yoksa Alertmanager için
`alertmanager`, diğerleri için `unknown`). 401 ve 400/404 çağrıları da yazılır.

Olay yayınları `incidents.events` akışına `XADD ... MAXLEN ~ 10000 * data <envelope>` ile gider. Envelope şeması
`kentops.incident-event.v1`, payload `contracts/schemas/incident-event.v1.json`. `analysis` bloğu yalnızca
`analysis.ready` olaylarında bulunur (null alanlar yazılmaz).

### Webhook'lar (Gitea ve Argo CD)

Bu iki uç nokta `/internal` token filtresinin dışındadır (kontrat: bu çağıranlar token göndermez). Koruma kendi sırlarıyla
sağlanır; sır yoksa istek kabul edilmez.

| Kaynak | URL (küme içi) | Başlıklar | Sır (env) |
|---|---|---|---|
| Gitea | `http://bff.kentops.svc:8080/internal/webhooks/gitea` | `X-Gitea-Event: pull_request`, `X-Gitea-Signature: <hex HMAC-SHA256(gövde)>`, `X-Gitea-Delivery` (yalnızca loglanır) | `Webhooks__GiteaSecret` |
| Argo CD | `http://bff.kentops.svc:8080/internal/webhooks/argocd` | `X-KentOps-Webhook-Secret: <sır>` | `Webhooks__ArgoSecret` |

- Gitea: `X-Gitea-Signature`, ham gövdenin HMAC-SHA256'sı (anahtar: `Webhooks__GiteaSecret`), küçük harf hex. Karşılaştırma sabit
  zamanlıdır. Yanlış ya da eksik imza 401. Yalnızca `ibb/city-manifests` işlenir; bilinmeyen PR 202 `ignored` döner.
  İşlenen eylemler: `opened`, `reopened` (open), `closed` + `merged=true` (fixpr.merged), `closed` (closed, olay yok).
  Tekrar eden teslimat (aynı durum) ikinci olay üretmez.
- Argo CD: `on-deployed` ve `on-sync-succeeded` işlenir, `on-health-degraded` yok sayılır. Aynı (app, revision, imageTag)
  ikinci kez gelirse `duplicate` döner. Sync, aynı servisteki birleşmiş fix PR'dan sonraki ilk sync ise `sync.completed`
  yayınlanır; bağlı tüm alarmlar `resolved` ise olay da çözülür (`incident.resolved`).
- Gövde en fazla 256 KB. Geçersiz JSON 400.

**Phase 6'nın yapılandırması gerekenler:**
1. Gitea webhook'u: URL yukarıdaki, content type `application/json`, "Secret" alanı `Webhooks__GiteaSecret` ile aynı değer,
   yalnızca "Pull Request" olayı.
2. Argo CD notifications: `kentops-bff` webhook servisi, URL yukarıdaki, `headers` içinde
   `X-KentOps-Webhook-Secret: <ArgoSecret>`, trigger'lar `on-deployed` ve `on-sync-succeeded`; gövde şablonu
   `{event, app, revision, imageTag, health, syncedAt}` (kontrat `ArgoCdWebhook`).
3. Her iki sır da Kubernetes Secret'ından (`bootstrap.ps1` ile üretilir) `Webhooks__*` env'lerine bağlanır. Repoda sır yoktur.
4. NetworkPolicy: yalnızca Gitea ve Argo CD namespace'lerinden `bff` 8080 erişimi.

### Outbox (transactional outbox)

Domain değişikliği ile `outbox_messages` satırı aynı `SaveChanges` içinde yazılır; Redis'e doğrudan yazılmaz. Satırın
`id`'si envelope id'sidir, stream mesajı aynı id'yi taşır. `OutboxPublisher` (arka plan işçisi) her 500 ms'de satırları
`seq` sırasıyla okur, XADD eder ve `published_at` yazar. XADD hatasında `attempts` artar, parti durdurulur (sonraki
satırlar öne geçmez) ve bir sonraki turda yeniden denenir. Postgres'te parti `FOR UPDATE SKIP LOCKED` ile alınır, iki
replika aynı satırı paylaşmaz. Teslimat at-least-once'tır; tüketiciler `id` ile tekilleştirebilir.
Metrik: `kentops_bff_outbox_pending` (yayınlanmamış satır sayısı, `/metrics`).

### Idempotency

- `POST /internal/incidents`: `dedupe_key` (benzersiz indeks). Anahtar, `X-Idempotency-Key` başlığı varsa `key:<değer>`;
  yoksa `auto:` + SHA-256(`v1|alerts=<sıralı alert id'leri>|rule=<correlation.rule>|bucket=<unixSaniye / max(windowSec,1)>`).
  Aynı anahtar: 200 ve mevcut olay, ikinci kayıt ve ikinci olay yok. Eş zamanlı çakışmalar süreç içinde kilitle, replikalar
  arasında unique index ile çözülür (23505 yakalanıp kazanan satır döner).
- `POST /internal/incidents/{id}/alerts`: zaten bağlı alarmlar yok sayılır; yeni alarm yoksa hiçbir şey yazılmaz ve olay
  yayınlanmaz.

## Veritabanı

Tablolar (snake_case): `alerts`, `incidents`, `incident_alerts`, `analyses`, `audit_log`, `outbox_messages`; Phase 4 ile
`teams`, `services`, `deployments`, `evidence_items`, `suggestions`, `fix_prs`, `postmortems`, `feedback`, `chat_sessions`,
`chat_messages`, `agent_runs`, `kpi_snapshots`, `alert_ground_truth` (yalnızca BFF; `/internal` ve akışlarda yok).
`incidents` tablosuna `resolved_at` ve `first_operator_action_at` eklendi.
Migration'lar: `InitialCreate`, `Outbox`, `IncidentDedupe`, `DomainModel` (`src/Kentops.Bff.Infrastructure/Migrations`).
Yeni migration eklemek için:

```powershell
dotnet tool restore                      # .config/dotnet-tools.json: dotnet-ef 10.0.15 (yerel araç)
dotnet tool run dotnet-ef migrations add <Ad> --project src/Kentops.Bff.Infrastructure --startup-project src/Kentops.Bff
```

### Migration uygulama (sapma: efbundle yerine `--migrate`)

`plan.md` bir `efbundle` öneriyordu. Bunun yerine uygulama kendi içinde `--migrate` bayrağını destekler:

```powershell
dotnet src/Kentops.Bff/bin/Release/net10.0/Kentops.Bff.dll --migrate   # 0: uygulandı, 1: hata
```

Gerekçe: aynı imaj hem API hem Job olarak çalışır, ek bir bundle artefaktı yoktur. `--migrate` yalnızca EF
migration'larını uygular; Redis bağlantısı, arka plan işçileri ve HTTP dinleyicisi başlamaz. Job manifest'i:
`infra/platform/bff/migrations`.

### Topoloji seed'i

Başlangıçta `Topology:Path` (varsayılan `/etc/kentops/topology.yaml`, ConfigMap olarak bağlanır) okunur ve `teams` ile
`services` tabloları upsert edilir (`services.id` = OTel `service.name`). Dosya yoksa uyarı yazılır ve servis çalışmaya
devam eder. Dosya bozuksa ya da veritabanı henüz migrate edilmemişse hata loglanır, süreç durmaz. Silme yapılmaz.

### Phase 4 notu (pgvector)

v0'da vektör kolonu yoktur. `analyses`, `embeddings` ve bilgi tabanı tabloları (pgvector, boyut
`kentops-embedding` ConfigMap'inden) Phase 4 kapsamındadır ve yeni bir migration ile eklenecektir. Postgres
init betiği `vector` eklentisini zaten kurar.

## Bilgi tabanı (RAG) ve bilgi kartları

Bu bölüm `feat/bff-knowledge-rag` ile eklendi. Kontratlar: `bff-api` `/bff/skill-cards*`, `internal-api`
`/internal/skill-cards` ve `/internal/knowledge/reindex`.

**Veritabanı.** `KnowledgeBase` migration'ı `vector` eklentisini (yoksa) kurar ve şunları oluşturur:

- `knowledge_chunks`: `source_type` (runbook, postmortem, alert_rule, skill_card), `source_id`, `version`, `team`,
  `text`, `content_hash`, `embedding vector(N)`, `metadata jsonb`, `created_at`. HNSW indeksi (cosine). Benzersizlik:
  `(source_type, source_id, content_hash)`.
- `skill_cards` (başlık: son sürüm, durum, onay) ve `skill_card_versions` (sürüm başına kart gövdesi, durum, revizyon).
- `agent_views.v_approved_knowledge`: onaylı bilgi. Runbook, postmortem ve alert_rule parçaları her zaman girer; skill
  card parçası yalnızca kendi sürüm satırı `approved` ise girer. Bu görünümde `kentops_agent_ro` rolüne yalnızca
  `SELECT` verilir (`DO` bloğu; rol yoksa atlanır). Tablolar `public` şemasındadır ve ajan rolüne kapalıdır.

**Boyut kuralı.** Vektör boyutu C#'a ya da sabit bir migration'a yazılmaz. Migration `Embedding__Dim` ortam
değişkeninden okur (ConfigMap `kentops-embedding`, anahtar `EMBED_DIM`: dev 768, demo 1024). Değişken yoksa ve ortam
`Development` değilse migration hata verir. Yalnızca Development'ta varsayılan 768'dir. Değer 1 ile 2000 arasında olmalıdır
(pgvector HNSW sınırı). Çalışma zamanında üç değer karşılaştırılır: `Embedding:Dim`, kolonun boyutu ve gateway'in
döndürdüğü `dim` ile her vektör. Uyuşmazlıkta 422 ve açık bir mesaj döner; kart taslak kalır.

**Gateway.** Gömme yalnızca `POST {ModelGateway:Url}/v1/embed` ile yapılır (varsayılan
`http://model-gateway.kentops.svc:8080`, `agent: "bff"`). Başka bir model çağrısı yoktur.

**Yeniden indeksleme (seed).** `POST /internal/knowledge/reindex` (202, `{chunks}`) veya `dotnet Kentops.Bff.dll --reindex`
(0/1). İkisi de `Knowledge:Path` altındaki `runbooks/`, `postmortems/`, `alert-rules/` klasörlerini okur; `README.md`
dosyaları atlanır. İdempotenttir: içerik hash'i zaten varsa parça yeniden gömülmez, dosyadan çıkan parçalar silinir.
Konteyner imajında korpus `/app/knowledge` altındadır (Dockerfile bunu `docs/knowledge`'dan kopyalar).

**Bilgi kartı akışı.**

| Adım | Uç nokta | Kural |
|---|---|---|
| Taslak | `POST /internal/skill-cards` | `status` yalnızca `draft` (değilse 422). Şema denetimi (400, alan bazlı hata). Aynı `(id, version)` ve aynı gövde: 200, farklı gövde: 409. Kaynak olayı varsa `skillcard.drafted`. |
| Listele / oku | `GET /bff/skill-cards?status=&team=&service=`, `GET /bff/skill-cards/{id}` | Herkes görür. Bilinmeyen `status` 400. |
| Düzenle | `PUT /bff/skill-cards/{id}` | Yalnızca son sürümün taslağı; revizyon sayacı artar. Operatör rolü. |
| Onay | `POST /bff/skill-cards/{id}/approve` | Operatör rolü (403 değilse). `X-KentOps-Team` zorunlu; `approvedBy` = `{team}/operator`. Gömme metni başlık, belirtiler, kök neden cümlesi. Önceki onaylı sürüm `superseded` olur ve parçaları silinir. `skillcard.approved` yayınlanır. |
| Reddet | `POST /bff/skill-cards/{id}/reject` | Yalnızca taslak; operatör rolü. |

Yetki: yazma uçları `X-KentOps-Role: operator` ister; diğer değerler 403. Gömme, kolon ya da kapı hatasında kart taslak
kalır ve bilgi tabanına hiçbir şey yazılmaz (önce gömme, sonra parça yazımı, sonra durum güncellemesi).

**Benzer bilgi.** `SimilarKnowledgeService` sorguyu gömer ve yalnızca `v_approved_knowledge` üzerinde kosinüs araması
yapar. Öneri ve ajan tarafı bunu kullanacak; kontratta henüz bir uç nokta yoktur.

**Test.** Varsayılan testler EF InMemory ve sahte store/gömme ile çalışır. `SqlApprovedViewTests` yalnızca
`KENTOPS_TEST_PG` (ve isteğe bağlı `KENTOPS_TEST_PG_RO`) tanımlıysa koşar; onaysız kartın görünümde hiç
çıkmadığını ve ajan rolünün kısıtlarını veritabanında doğrular. Tanımlı değilse test sessizce geçer.
### Yönetici yüzeyi: Prometheus, KPI ve dayanıklılık

- **Prometheus:** `IPrometheusClient` anlık (`/api/v1/query`) ve aralık (`/api/v1/query_range`) sorgularını HTTP ile yapar.
  Sorgular `contracts/otel-conventions.md` (v1) ve model gateway metriklerinden gelir (`Services/Prometheus/PromQueries.cs`).
  Sonuçlar 10 sn önbelleğe alınır. Zaman aşımı, bağlantı hatası veya hata yanıtı `null` döner; istek 500 vermez.
- **Dayanıklılık:** Prometheus kapalıyken uç noktalar DB verisiyle yanıt verir. Metrik alanları boş kalır (hata oranı ve
  p95 `now: 0`, seriler boş, erişilebilirlik 0), `up` durumu `down` olur, özet "metrik kaynağına ulaşılamıyor" cümlesi ekler,
  `local` alanı tasarım değerini gösterir (`localModelRatio: 1`). AI kullanımı sıfırlarla döner.
- **Servis durumu (`ok|warn|bad`):** `bad` = açık kritik olay, ya da izlenen servis `down`, ya da hata oranı ≥ %10.
  `warn` = açık uyarı olayı, ya da `partial`, ya da hata oranı ≥ %1, ya da p95 ≥ 1000 ms. Metrik üretmeyen servis
  (placeholder, loggen) metriklerle başarısız sayılmaz.
- **KPI tanımları** (`Services/Ops/KpiMath.cs`, hafta UTC pazartesi ile başlar, pencere yarı açıktır):
  alarm/olay oranı = bu haftaki alarm sayısı / bu hafta açılan olay sayısı; MTTR = `resolved_at - created_at` (bu hafta
  çözülenler); tespit süresi = `created_at - ilk bağlı alarm startsAt`; AI yanıt süresi = ilk analiz - açılış;
  inceleme süresi = `first_operator_action_at - created_at`; PR'a kadar süre = ilk fix PR - açılış;
  AI ile kapanan = fix PR birleşmiş ve olay sonra çözülmüş (birleşme zamanı için `fix_prs.updated_at` kullanılır).
  Lokal model oranı: `kentops_llm_external_calls_total == 0` ise %100.
- **Maliyet:** Tahmini (`tahmini`), faturalanmaz. `cost.estimate = GPU saniye x AiUsage__TryPerGpuSecond` (TRY).
  Bütçe `limitGpuSeconds = BudgetGpuSecondsPerMonth x gün / 30`.
- **KPI worker:** `Workers:Enabled=true` iken her 5 dakikada `kentops_bff_kpi_*` gauge'larını günceller; her saat başı
  `kpi_snapshots` tablosuna (`team` boş, şehir geneli) yazar. Veri yoksa değer NaN (gauge) veya satır yok (snapshot).
- **Sınırlar:** `fix_prs` tablosunda `merged_at`, `approver` yok; birleşme zamanı `updated_at` ile tahmin edilir.
  `ai-usage` yanıtı modeli tek model olarak döner ve latency alanı şemada yok. Liste sorguları bellekte süzülür.

## Bilinen sınırlamalar (v0)

- Outbox sıralaması tek replikada kesindir; iki replikada parti sınırlarında sıra garanti edilmez.
- Idempotency anahtarı otomatik üretildiğinde başlık, ekip ve servis anahtara dahil değildir: aynı alarm kümesi ve kuralla
  aynı pencerede gelen farklı içerikli istekler tek olay olarak döner.
- Test ortamında (EF InMemory) unique indeks zorlanmaz; eş zamanlı yarışta 23505 yolu yalnızca Postgres'te çalışır.
- Tüketici yalnızca `>` ile yeni mesajları okur; yeniden bağlanmada kendi bekleyen (PEL) mesajlarını `0` ile
  yeniden işler. Düşen bir tüketicinin (farklı makine adı) bekleyen mesajları XAUTOCLAIM ile devralınmaz.
- Alertmanager webhook'u başlık gönderemez; koruma yalnızca NetworkPolicy ile sağlanır.
- v0'da kimlik doğrulama yoktur (`/bff` için).
- Alertmanager `scenario_id` etiketini henüz `alert_ground_truth`'a taşımıyor; tablo şemada hazır, yazıcı yok.
- Sohbet oturumu oluşturan uç nokta yok (`/bff` kapsamında); testler oturumu doğrudan veritabanına yazar.
- `feedback` ve `kpi_snapshots` tabloları şemada; yazan kod (`/bff`, KPI işi) henüz yok.
- `chat.message` yalnızca oturum bir olaya bağlıysa yayınlanır (olay şeması `incident` alanını zorunlu tutar).
- `POST /internal/incidents/{id}/evidence` dışındaki yazma uçlarının gövdesine boyut sınırı yok (Kestrel varsayılanı).

## Phase 4: /bff olay okuma yüzeyi (v1)

Kod: `Endpoints/IncidentReadEndpoints.cs`, `Services/IncidentReadService.cs`, `Services/OperatorService.cs`,
`Realtime/` (hub yönlendirmesi, debounce). Kontrat: `contracts/bff-api.openapi.yaml` (`x-status: implemented` olan yollar).

- `GET /bff/incidents`: `status`, `team`, `service`, `severity` filtreleri ve `limit` (varsayılan 50, en çok 200; dışı 400).
  Özet alanları: `displayId` (`INC-0042`), `summaryTr` (son analizin özeti), `alertCount`, `fixPrState`
  (`waiting|merged|closed`), `resolvedAt`. `usersAffected` her zaman `null`.
- `GET /bff/incidents/{id}`: ek bölümler `affectedServices`, `evidence`, `timeline`, `suggestion` (son öneri),
  `fixPrs`, `postmortemMarkdown`, `mttrMinutes`. Bilinmeyen id 404.
- `GET /bff/incidents/{id}/timeline` (en eski önce): olay açılışı, alarmlar, son 60 dk içindeki dağıtımlar, analiz,
  öneri, fix PR açılış/birleşme, çözülme, operatör ilk müdahalesi, geri bildirim.
- `GET /bff/incidents/{id}/evidence`, `GET /bff/incidents/{id}/suggestions` (son öneri; yoksa 404).
- `POST /bff/incidents/{id}/feedback` (204): `verdict` = `correct|wrong|corrected`, `note` en çok 2000 karakter. İlk
  operatör geri bildirimi `first_operator_action_at` alanını bir kez doldurur. `wrong` ise `agent.tasks` üzerine
  `reanalyze.request` yazılır.
- `GET /bff/alerts/{fingerprint}/incident`: Grafana bağlantısı için, o parmak izine bağlı en yeni olay (yoksa 404).
- `GET /bff/fix-prs?state=&service=&incidentId=`: `state` yalnızca `waiting|merged|closed` kabul eder.
- Sohbet: `POST /bff/chat/sessions` (201), `POST /bff/chat/sessions/{id}/messages` (202; `agent.tasks` üzerine
  `chat.request` yazılır, cevap `chatMessage` olarak gelir), `GET /bff/chat/sessions/{id}/messages` (bilinmeyen oturum 404).

Denetim: `/bff` üzerindeki her POST/PUT/PATCH/DELETE çağrısı `audit_log` satırı yazar. `actor` alanı
`X-KentOps-Role/X-KentOps-Team` değeridir (ör. `yonetici/odeme`, eksik başlık `-`). Ayrı bir sütun yoktur.

Hub (`/bff/hubs/ops`): `incidentEvent` her olayda değişmeden gider. Tipli metotlar (`incidentCreated`, `analysisReady`,
`fixPrOpened`, `chatMessage` ...) `incident:{id}` ve `team:{team}` gruplarına gider; istemci `JoinGroup("team:odeme")`
ile katılır. `resourceChanged` (`kentops.ops-event.v1`) tüm istemcilere gider ve kaynak başına en fazla 5 saniyede bir
gönderilir; pencere içindeki değişiklik tutulur ve pencere dolunca bir kez gönderilir.

Bilinen sınırlar (v1):
- `evidence`, `sync.completed` ve skill card olayları zaman çizelgesinde yer almaz (contract'ta karşılık yok ya da
  veri henüz saklanmıyor).
- `fix_prs` tablosunda `approver` ve `synced_at` yok: bu alanlar `null` döner. `mergedAt` / `closedAt` son
  güncelleme zamanından türetilir.
- Gruplara giden tipli metotları yalnızca gruba katılmış istemciler alır. Web uygulaması `incidentEvent` ile yetinir.
- `BffQueries` içindeki eski `ListIncidentsAsync` / `GetIncidentAsync` artık kullanılmıyor; bir sonraki temizlikte silinmeli.
- Yeni tablo ya da sütun gerekmedi; migration eklenmedi.
