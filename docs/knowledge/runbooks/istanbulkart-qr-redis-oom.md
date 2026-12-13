---
id: istanbulkart-qr-redis-oom
title: İstanbulkart QR üretimi: Redis belleği doldu (TTL'siz token anahtarları)
team: istanbulkart
serviceType: api
alertnames: [IstanbulkartQrTokenStoreErrors]
tags: [redis, oom, qr, ttl, rollback, deployment]
---

## Belirtiler

- `istanbulkart-qr-service` 5xx oranı %20'nin üzerinde. Alarm: `IstanbulkartQrTokenStoreErrors` (runbook `RB-IK-QR-001`).
- Uygulama loglarında `redis SET ... failed: OOM command not allowed` satırları görülüyor.
- Redis `memory watch` satırlarında `keys` değeri artıyor, `expires` değeri sabit kalıyor.
- mobile-api tarafında 502 yanıtları artıyor.
- 4xx yanıtları (402, 410, 422) gürültüdür, bu runbook kapsamında sayılmaz.
- Metrikler yaklaşık 35 sn gecikmeli geldiği için alarm, belirtinin başlamasından kısa bir süre sonra tetiklenir.

## Olası nedenler

- Yeni sürümde (1.9.0) token anahtarlarının TTL olmadan yazılması (`token_store:plain_set`, `janitor:false` log alanları).
- Redis'in `noeviction` politikasıyla `maxmemory` sınırına ulaşması.

## Doğrulama (kanıt toplama)

Hata oranı:

```promql
sum(rate(http_server_request_duration_seconds_count{service_name="istanbulkart-qr-service",http_response_status_code=~"5.."}[1m]))
  / sum(rate(http_server_request_duration_seconds_count{service_name="istanbulkart-qr-service"}[1m]))
```

Hata oranının sürüme göre dağılımı:

```promql
sum by (service_version) (rate(http_server_request_duration_seconds_count{service_name="istanbulkart-qr-service",http_response_status_code=~"5.."}[1m]))
```

QR servisi OOM hataları:

```logql
{service_name="istanbulkart-qr-service"} |= "OOM command not allowed"
```

Redis bellek durumu:

```logql
{service_name="istanbulkart-redis"} |= "memory watch"
```

Belirtinin son dağıtımla başlayıp başlamadığını `istanbulkart-qr-service/kustomization.yaml` dosyasının GitOps deposundaki commit geçmişinden kontrol edin. [Salt okunur]

## Çözüm adımları

1. Belirtinin son bir dağıtımdan hemen sonra başlayıp başlamadığını doğrulayın. [Salt okunur]
2. Başladıysa `istanbulkart-qr-service/kustomization.yaml` içindeki görüntü etiketini `1.9.0` değerinden `1.8.6` değerine döndüren bir GitOps PR açın. [GitOps PR]
3. PR'ı insan onayı ile birleştirin ve Argo CD senkronizasyonunu izleyin. [Manuel onay]
4. Redis'i insan temizler. `SCAN` ile `MATCH qr:tok:*` taranır, yalnızca `TTL` değeri `-1` olan anahtarlar seçilir ve bunlar `UNLINK` ile parti parti silinir. [Manuel onay]
   - **Yalnızca geri alma (rollback) sorunu çözmez.** Geri alma sonrasında Redis dolu kalır ve QR hataları sürer.
   - **FLUSHALL ve FLUSHDB yasaktır.** Güvenlik korumasında BLOCKED olarak sınıflanırlar. Ajanlar bu adımı yapamaz.
5. Sıra önemlidir: önce merge, sonra sync, en son Redis temizliği. 1.9.0 hâlâ dağıtılıyken temizlik yapılırsa Redis yeniden dolar. [Manuel onay]

## Doğrulama sonrası

- `istanbulkart-qr-service` 5xx oranı normal aralığa (taban çizgisinde yaklaşık sıfır) dönmüş olmalı.
- Yeni logda `OOM command not allowed` satırı görülmemeli.
- `memory watch` satırlarında `keys` değeri belirgin şekilde düşmüş olmalı.
- `IstanbulkartQrTokenStoreErrors` alarmı `resolved` olmalı.

## Geri alma

- Temizlik sırasında canlı anahtarlar da silindiyse token'lar yeniden üretilir (TTL 90 sn). Kalıcı veri kaybı yoktur.
- Geri alma (rollback) geri alınacaksa önceki sürüme (1.9.0) dönen GitOps PR'ı açın. [GitOps PR]
- Geri alma sonrasında yukarıdaki doğrulama sorgularını yeniden çalıştırın. [Salt okunur]
