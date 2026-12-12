# apps/stub-odeme

**Sahip:** Menesay (bu stub'ı Claude oluşturdu)

**Amaç:** Platform iskeleti için geçici bir ödeme uygulaması stub'ı. Sahte ödeme yapar, bağlantı havuzunu simüle eder ve
OpenTelemetry sinyallerini (trace, metric, log) OTLP gRPC ile gönderir. Gerçek ödeme veya veritabanı yoktur.

Menesay bu dizini gerçek uygulamayla değiştirebilir veya silebilir.

## Yapı

- `src/StubOdeme/`: .NET 10 minimal API (`Program.cs`, `Pool/` simüle bağlantı havuzu, `Payments/` endpoint'ler,
  `SelfTraffic/` arka plan trafiği, `Telemetry/` OpenTelemetry kurulumu ve custom metric'ler, `Web/` tek sayfalık HTML).
- `tests/StubOdeme.Tests/`: xunit testleri (havuz ve endpoint'ler, WebApplicationFactory ile).
- `StubOdeme.sln`: tek çözüm dosyası (CI bu dosyayı kullanır).
- `Dockerfile`: multi-stage (sdk:10.0 build, aspnet:10.0 runtime), non-root, port 8080.
- `global.json`: SDK 10.0.100, `latestFeature` roll-forward.

## Endpoint'ler

| Yöntem | Yol | Açıklama |
|---|---|---|
| GET | `/` | Türkçe "Ödeme yap" sayfası (dış kaynak yok). Butonu `POST /api/pay` çağırır. |
| POST | `/api/pay` | Sahte ödeme. Havuzdan bağlantı alır, 50-150 ms tutar, bırakır. 1 sn içinde bağlantı yoksa **503** döner. |
| GET | `/healthz` | 200 OK (readiness ve liveness). |
| POST | `/chaos/leak` | Leak modunu açar: `/api/pay` her istekte bir bağlantıyı bırakmaz. Havuz durumunu JSON döner. |
| POST | `/chaos/reset` | Leak modunu kapatır, sızan bağlantıların hepsini serbest bırakır. Havuz durumunu JSON döner. |

`/chaos/*` yalnızca küme içinden çağrılmalıdır. Ingress bu yolları yönlendirmez
(`infra/city-manifests/stub-odeme/ingress.yaml`).

Havuz durumu JSON'u: `{"max":10,"used":0,"idle":10,"leakMode":false,"leakedConnections":0}`.

## Ortam değişkenleri

| Değişken | Varsayılan | Not |
|---|---|---|
| `DB_POOL_MAX` | `10` | Simüle havuzun büyüklüğü. |
| `SELF_TRAFFIC` | `true` | `false` ise arka plan trafiği çalışmaz. |
| `SELF_BASE_URL` | `http://localhost:8080` | Arka plan trafiğinin çağrı adresi. |
| `APP_VERSION` | `1.0.0` | `service.version` olarak gider. |
| `OTEL_EXPORTER_OTLP_ENDPOINT` | `http://otel-collector.observability.svc:4317` | OTLP gRPC. |
| `OTEL_SDK_DISABLED` | (boş) | `true` ise OTLP exporter'lar kurulmaz (testler bunu kullanır). |
| `OTEL_RESOURCE_ATTRIBUTES`, `OTEL_SERVICE_NAME` | (boş) | Kod varsayılanlarının üzerine yazar. |

Arka plan trafiği saniyede yaklaşık 2 istek gönderir (500 ms aralık). Havuz doluyken de çalışmaya devam eder;
503 yanıtları yalnızca kaydedilir.

## Resource attribute'ları (`contracts/otel-conventions.md`)

`service.name=odeme-api`, `service.namespace=demo-city`, `service.version` (`APP_VERSION`), `deployment.environment=demo`,
`kentops.team=odeme`, `kentops.service_type=api`, `kentops.synthetic=false`.

## Üretilen metric'ler (Prometheus seri adları)

Metric'ler 5 sn aralıkla (`PeriodicExportingMetricReader`) OTLP ile gönderilir. Aşağıdaki adlar collector'ın
remote-write dönüşümünden sonraki Prometheus adlarıdır. Resource attribute'ları `service_name`, `service_namespace`,
`kentops_team`, ... etiketleri olur.

| OTel instrument | Prometheus seri(leri) | Etiketler |
|---|---|---|
| `http.server.request.duration` (s, ASP.NET Core, meter `Microsoft.AspNetCore.Hosting`) | `http_server_request_duration_seconds_bucket`, `_sum`, `_count` | `http_route`, `http_response_status_code`, `http_request_method` |
| `db.client.connection.count` (gauge, custom) | `db_client_connection_count` | `db_client_connection_state` = `used` \| `idle`, `db_client_connection_pool_name` = `main` |
| `db.client.connection.max` (gauge, custom) | `db_client_connection_max` | `db_client_connection_pool_name` = `main` |
| `kentops.business.payment.failed` (counter, custom) | `kentops_business_payment_failed_total` | (yok) |

Counter'ın `_total` eki Prometheus dönüşümünden gelir. Başarısız ödeme sayacı yalnızca 503 (havuz doldu) durumunda artar.

## Log'lar

OTel log provider'ı scope ve state değerlerini ekler. Kayıtlarda şu attribute'lar bulunur:

- `event.name`: `payment.completed` (başarılı ödeme, Information) veya `db.pool.exhausted` (503, Error).
- `error.type`: `PoolExhausted` (yalnızca hata kaydında).
- `http.route`: `/api/pay`.
- `kentops.request_id`: istek kimliği (trace identifier).

Loki'de `{service_name="odeme-api"} | detected_level="error"` ile filtrelenir.

## Uyarılar

`infra/observability/rules/demo-city.rules.yaml` (grup `demo-city`), Prometheus values içinde aynen tekrarlanır:

- `OdemeDbPoolSaturation` (critical, RB-ODEME-001): `max(db_client_connection_count{service_name="odeme-api",db_client_connection_state="used"}) / max(db_client_connection_max{service_name="odeme-api"}) > 0.9`, 15 sn.
- `OdemeHighErrorRate` (warning, RB-ODEME-002): 1 dakikalık 5xx oranı > 0.1, 30 sn.
- `OdemeLatencyHigh` (warning, RB-ODEME-003): 1 dakikalık p95 gecikmesi > 1 sn, 30 sn.

## Çalıştırma

Yerelde (OTLP'siz):

```powershell
cd apps/stub-odeme
$env:OTEL_SDK_DISABLED = "true"
dotnet run --project src/StubOdeme                 # http://localhost:8080
```

Test:

```powershell
dotnet test StubOdeme.sln
```

Container:

```powershell
docker build -t kentops/stub-odeme:dev apps/stub-odeme
```

Küme manifest'leri: `infra/city-manifests/stub-odeme/` (namespace `demo-city`, host `odeme.localhost`).
