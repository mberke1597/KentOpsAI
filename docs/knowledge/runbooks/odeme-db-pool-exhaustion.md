---
id: odeme-db-pool-exhaustion
title: Ödeme API veritabanı bağlantı havuzu tükenmesi
team: odeme
serviceType: api
alertnames: [OdemeDbPoolSaturation, OdemeHighErrorRate, OdemeLatencyHigh]
tags: [db, connection-pool, leak, rollback]
---

## Belirtiler

- `db_client_connection_count{db_client_connection_state="used"}` değeri `db_client_connection_max` değerine eşit veya yakın.
- HTTP 5xx oranında artış.
- İstek gecikmesinin p95 değeri yükseliyor.
- Uygulama loglarında `db.pool.exhausted` olayı görülüyor.

## Olası nedenler

- Yeni bir sürümde bağlantı sızıntısı (ör. görüntü `1.4.2` ile bağlantıların kapatılmaması).
- Havuz boyutunun yetersiz olması (`DB_POOL_MAX` düşük, ör. `20`).
- Yavaş sorgular nedeniyle bağlantıların uzun süre meşgul kalması.

## Doğrulama (kanıt toplama)

Havuz doluluk oranı:

```promql
db_client_connection_count{db_client_connection_state="used", service_name="odeme-api"}
  / db_client_connection_max{service_name="odeme-api"}
```

p95 gecikme:

```promql
histogram_quantile(0.95,
  sum by (le) (rate(http_server_request_duration_seconds_bucket{service_name="odeme-api"}[5m])))
```

Hata logları ve havuz olayı:

```logql
{service_name="odeme-api"} | detected_level=~"(?i)error"
```

```logql
{service_name="odeme-api"} |= "db.pool.exhausted"
```

Belirtinin son dağıtımla başlayıp başlamadığını GitOps deposunun commit geçmişinden kontrol edin. [Salt okunur]

## Çözüm adımları

1. Belirtinin son bir dağıtımdan hemen sonra başlayıp başlamadığını doğrulayın. [Salt okunur]
2. Dağıtım sonrası başladıysa `infra/city-manifests/odeme-api/kustomization.yaml` içindeki görüntü etiketini önceki sürüme döndüren bir GitOps PR açın. [GitOps PR]
3. Dağıtımla ilişki yoksa ConfigMap içinde `DB_POOL_MAX` değerini (ör. `20` değerinden `50` değerine) artıran bir GitOps PR açın. [GitOps PR]
4. Sızıntı şüphesi varsa uygulama ekibinden bağlantı kapatma kodunu incelemesini isteyin. [Manuel onay]
5. PR'ı ekip onayı ile birleştirin ve Argo CD senkronizasyonunu izleyin. [Manuel onay]

## Doğrulama sonrası

- `db_client_connection_count{db_client_connection_state="used"}` değeri `db_client_connection_max` değerinin belirgin şekilde altında olmalı.
- 5xx oranı ve p95 gecikme son 15 dakikada normal aralığa dönmüş olmalı.
- `db.pool.exhausted` olayı yeni logda görülmemeli ve alert'ler `resolved` olmalı.

## Geri alma

- Görüntü etiketi değiştirildiyse değişiklik öncesi sürüme dönen GitOps PR'ı açın. [GitOps PR]
- `DB_POOL_MAX` artırımı geri alınacaksa eski değere dönen GitOps PR'ı açın; yeni değer veritabanının bağlantı limitini aşmamalıdır. [GitOps PR]
- Geri alma sonrası yukarıdaki doğrulama sorgularını yeniden çalıştırın. [Salt okunur]
