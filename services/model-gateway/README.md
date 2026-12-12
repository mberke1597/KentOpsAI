# services/model-gateway

**Sahip:** Berke

**Amaç:** ASP.NET Core minimal API. Ollama'ya çağrı yapabilen tek istemci budur; ajanlar ve BFF model çağrılarını buradan yapar. Dış LLM yok, dış internet çıkışı yok.

Kontrat: `contracts/model-gateway.openapi.yaml` (kaynak). PII desenleri: `contracts/pii-patterns.yaml`.

## Layout

- `Kentops.ModelGateway.sln`, `global.json` (SDK 10.0, `latestFeature`), net10.0.
- `src/Kentops.ModelGateway/`: API. `Program.cs` (endpoint'ler, DI, OTel), `Api/` (contract DTO + doğrulama),
  `Gateway/` (token tavanı, PII geçişi, eşzamanlılık kapısı, metrikler), `Ollama/` (tek HTTP istemcisi, retry/timeout),
  `Pii/` (YAML'dan desen yükleme, maskeleme), `Observability/` (Prometheus metrikleri).
- `tests/Kentops.ModelGateway.Tests/`: xunit + `WebApplicationFactory`. Sahte Ollama `Support/FakeOllama.cs` içinde (süreç içi).
- `Dockerfile`: build context **repo kökü**. `contracts/pii-patterns.yaml` imaja `/app/contracts/` altına kopyalanır.

## Endpoint'ler

| Yol | Açıklama |
| --- | --- |
| `POST /v1/chat` | `{agent, task, incidentId?, messages[], maxTokens?, temperature?=0.2, format?="json", jsonSchema?}` → `{text, model, promptTokens, completionTokens, latencyMs, gpuMs, masked{count,kinds}}` |
| `POST /v1/embed` | `{agent, texts[]}` → `{model, dim, vectors}`. `dim` çıktıdan okunur. |
| `GET /v1/models` | Ollama'daki yerel modeller (`/api/tags`). |
| `GET /healthz` | Canlılık. |
| `GET /readyz` | Ollama `GET /api/tags` yanıt veriyorsa 200, yoksa 503. |
| `GET /metrics` | Prometheus (prometheus-net). |

Hata kodları: 400 geçersiz gövde (ayrıca bilinmeyen alanlar yok sayılır), 429 eşzamanlılık sınırı ve kuyruk beklemesi aşıldı,
502 Ollama hatası (4xx dahil), 504 Ollama zaman aşımı.

## Token tavanı

Her Ollama çağrısı `options.num_predict` taşır (yoksa Ollama sonsuz üretebilir). `maxTokens` yoksa `Gateway:DefaultMaxTokens`,
varsa `min(maxTokens, Gateway:MaxTokens)` kullanılır.

## Yeniden deneme ve zaman aşımı

- Her çağrının `Ollama:RequestTimeoutSeconds` süresi vardır. Aşılırsa 504; yeniden denenmez.
- Bağlantı hatası (`HttpRequestException`) veya 5xx: bir kez daha denenir (250 ms bekleme). Sonra 502.
- 4xx: denenmez, 502.

## PII ikinci geçiş

`Pii:PatternsPath` dosyasındaki desenler dosya sırasıyla, her mesaj içeriğine uygulanır, Ollama'ya gitmeden önce.
Yanıttaki `masked.count` toplam değişimi, `masked.kinds` ayırt edilmiş türleri verir. Ham içerik hiçbir zaman loglanmaz.

## Eşzamanlılık

`SemaphoreSlim(Gateway:MaxConcurrency)`. Boş yuva `Gateway:QueueWaitSeconds` içinde açılmazsa 429. Tüm Ollama çağrıları (chat ve embed) bu kapıdan geçer.

## Yapılandırma

Ortam değişkenleri `__` ile ayrılır (örn. `Ollama__ChatModel`).

| Anahtar | Varsayılan | Açıklama |
| --- | --- | --- |
| `Ollama:BaseUrl` | `http://ollama.kentops-ai.svc:11434` | Ollama adresi. Bu URL yalnızca bu servisin config'inde bulunur. |
| `Ollama:ChatModel` | (zorunlu, boş olamaz) | Sohbet modeli. dev: `qwen2.5:3b`, demo: `qwen2.5:7b`. |
| `Ollama:EmbedModel` | (zorunlu, boş olamaz) | Gömme modeli. dev: `nomic-embed-text`, demo: `bge-m3`. |
| `Ollama:RequestTimeoutSeconds` | `120` | Çağrı başına zaman aşımı. |
| `Gateway:DefaultMaxTokens` | `512` | `maxTokens` yoksa kullanılan tavan. |
| `Gateway:MaxTokens` | `1024` | Üst sınır. Büyük değerler buna kırpılır. `DefaultMaxTokens` bunu aşamaz. |
| `Gateway:MaxConcurrency` | `2` | Eşzamanlı Ollama çağrısı (`OLLAMA_NUM_PARALLEL` ile hizalı). |
| `Gateway:QueueWaitSeconds` | `30` | Yuva beklemesi; aşılırsa 429. |
| `Pii:PatternsPath` | `/app/contracts/pii-patterns.yaml` | PII desen dosyası. Yoksa servis başlamaz. |
| `OTLP_ENDPOINT` | `http://otel-collector.observability.svc:4317` | OTel trace hedefi (gRPC). |
| `OTEL_SDK_DISABLED` | (boş) | `true` ise OTel kapalı. |

Dağıtımda `CHAT_MODEL` ve `EMBED_MODEL` değerleri `infra/platform/model-gateway/overlays/*` içindeki
`model-gateway-config` ConfigMap'inden gelir. Model adları ve gömme boyutu kodda sabit değildir.

## Metrikler

| Ad | Etiketler | Not |
| --- | --- | --- |
| `kentops_llm_requests_total` | `agent,model,task,outcome` | outcome: `ok`, `error` (502), `timeout` (504), `rejected` (429). 400 sayılmaz. |
| `kentops_llm_tokens_total` | `agent,model,direction` | `prompt`, `completion`. Yalnızca başarılı çağrılar. |
| `kentops_llm_latency_seconds` (`_bucket`, `_sum`, `_count`) | `agent,model` | Ollama çağrısı süresi (yeniden denemeler dahil). |
| `kentops_llm_gpu_seconds_total` | `agent,model` | Ollama `eval_duration + prompt_eval_duration`, saniye. |
| `kentops_llm_pii_masked_total` | `kind` | İkinci geçişte maskelenen değer sayısı. |
| `kentops_llm_external_calls_total` | (yok) | Her zaman 0. Başlangıçta 0 olarak dışa aktarılır (kanıt). |

Traces: servis adı `kentops-model-gateway`, OTLP gRPC.

## Çalıştırma ve test

```powershell
dotnet build services/model-gateway/Kentops.ModelGateway.sln -c Release
dotnet test  services/model-gateway/Kentops.ModelGateway.sln -c Release
docker build -f services/model-gateway/Dockerfile -t kentops/model-gateway:dev .   # repo kökünden
```

Yerel çalıştırma için `Ollama__ChatModel` ve `Ollama__EmbedModel` ortam değişkenleri zorunludur; yoksa başlangıçta hata verir.
Ollama'ya erişim gerekir (`Ollama__BaseUrl`).

## Kubernetes

`infra/platform/model-gateway/` (base, overlays/dev, overlays/demo). Namespace `kentops`, Service `model-gateway:8080`.
Ağ politikası: giriş bff, agents, prometheus ve smoke pod'larından; çıkış yalnızca Ollama'ya (11434).
