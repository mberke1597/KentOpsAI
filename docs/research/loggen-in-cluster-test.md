# loggen küme içi test sonucu

Tarih: 2026-12-12. Küme: `docker-desktop`, namespace `demo-city`. Plan: `docs/plans/loggen-in-cluster.md`.

## Kurulum

- `infra/scripts/steps/60-loggen.ps1` imajı derler (`kentops/loggen:dev`) ve `infra/platform/loggen` kustomize'ını uygular. `bootstrap.ps1 -Only loggen` ile de çalışır.
- Tek Pod `loggen-...` 4/4 Ready, restart 0: containerlar `ispark` (8081), `istanbulkart` (8082), `metro` (8083), `traffic` (8084).
- Her container: istek 20m CPU / 64Mi, limit 250m / 192Mi. Toplam istek 80m / 256Mi.
- Sadece `loggen*` kaynakları değişti (ConfigMap, Service, Deployment, 2 NetworkPolicy). Collector, Loki ve ortak namespace'lere dokunulmadı.
- YAML çapaları (`&envFrom`, `<<: *probe`) okunabilirlik için kaldırıldı; manifest düz YAML. `kubectl kustomize infra/platform/loggen` dört containerı, portları 8081-8084 ve probe'ları doğru üretiyor; kubeconform: 5 kaynak geçerli, 0 hata.

## Gerçek zamanlı akış

Loki'de (`observability/loki`) dört uygulamanın logları anlık görünüyor. Index etiketleri `service_name`, `service_namespace`, `kentops_team`. Structured metadata: `kentops_request_id`, `kentops_synthetic=true`, `deployment_environment=demo`, `kentops_service_type`. `detected_level` küçük harf (`error`, `warn`, `info`).

## Tetiklenen olaylar (süre 8 dk)

Kontrol API'si Pod içinden çağrıldı (`ispark B`, `istanbulkart B`, `metro F`, `traffic I`). Son 10 dakikada `{service_namespace=~"ispark|istanbulkart|metro-digital|tkm"} | detected_level="error"`:

| service_name | service_namespace | kentops_team | error sayısı |
|---|---|---|---|
| ispark-payment-service | ispark | odeme | 16 |
| ispark-mobile-bff | ispark | otopark | 5 |
| istanbulkart-topup-service | istanbulkart | odeme | 11 |
| istanbulkart-mobile-api | istanbulkart | ulasim | 11 |
| tkm-signal-gw | tkm | ulasim | 39 |
| tkm-netmon | tkm | ulasim | 2 |

`{service_namespace="tkm"} |~ "linkDown|offline junction"`: tkm-signal-gw 39, tkm-netmon 1. Yani Avcılar fiber kopması senaryosu (I) birden çok kavşağın eşzamanlı çevrimdışı olmasıyla Loki'de görünüyor.

## Ground truth gizliliği

- `GET /labels` kaldırıldı (404). Pod içinden denendi: erişilemiyor.
- Etiketler yalnızca `/var/run/loggen/<uygulama>.jsonl` dosyasında; değerlendirici `kubectl exec deploy/loggen -c ispark -- cat /var/run/loggen/ispark.jsonl` ile okur. Dosyada kök neden, kanıt ve `run_id` var.
- `start`/`stop` yanıtları yalnızca `run_id`, zamanlama ve `duration_min` içerir; kök neden, kanıt veya ipucu veren parametre yok (testle doğrulandı).
- `loggen-ingress` kontrol portlarını yalnızca `kentops` namespace'ine ve `kentops.io/role=smoke` Pod'larına açar; `kentops-ai` kaldırıldı. Bu kümede NetworkPolicy zorlanmadığı için asıl koruma, etiketlerin HTTP ile hiç sunulmamasıdır.

## Testler

`ruff check loggen` temiz; `pytest loggen`: 36 geçti (dosya modu bire bir aynı çıktı, OTLP, follow, tkm). CI (`gh pr checks 24`) yeşil.

## Bilinen sınırlar

- Pod yeniden başlarsa emptyDir'deki etiketler silinir; değerlendirmeden hemen sonra kopyalayın.
- Metro G ve traffic H/I `stop` ile erken durdurulamaz (409).
