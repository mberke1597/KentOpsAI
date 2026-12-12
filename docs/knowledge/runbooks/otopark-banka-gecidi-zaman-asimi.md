---
id: otopark-banka-gecidi-zaman-asimi
title: Otopark banka POS geçidi zaman aşımı
team: otopark
serviceType: api
alertnames: [OtoparkPaymentTimeout, OtoparkHighErrorRate]
tags: [bank, pos-gateway, timeout, circuit-breaker]
---

## Belirtiler

- `ispark-payment-service` içinde ödeme isteklerinde zaman aşımı artıyor.
- Devre kesici (circuit breaker) açık durumda.
- Uygulama loglarında `payment.gateway.timeout` olayı görülüyor.

## Olası nedenler

- Üst taraftaki banka POS geçidinin yavaşlaması veya erişilemez olması. Bu dış bir nedendir ve bizim tarafımızdan düzeltilemez.
- Yeniden deneme (retry) yoğunluğunun geçidi daha da yıpratan bir yeniden deneme fırtınasına dönüşmesi.
- Devre kesici eşiklerinin veya zaman aşımı değerlerinin mevcut trafiğe uygun olmaması.

## Doğrulama (kanıt toplama)

Hata oranı (5xx):

```promql
sum(rate(http_server_request_duration_seconds_bucket{service_name="ispark-payment-service", http_response_status_code=~"5.."}[5m]))
  / sum(rate(http_server_request_duration_seconds_bucket{service_name="ispark-payment-service"}[5m]))
```

p95 gecikme:

```promql
histogram_quantile(0.95,
  sum by (le) (rate(http_server_request_duration_seconds_bucket{service_name="ispark-payment-service"}[5m])))
```

Geçit zaman aşımı olayları ve hata logları:

```logql
{service_name="ispark-payment-service"} |= "payment.gateway.timeout"
```

```logql
{service_name="ispark-payment-service"} | detected_level=~"(?i)error"
```

Gecikme geçit çağrısında birikiyorsa ve uygulama içi işlem süreleri normalse neden üst taraftır. [Salt okunur]

## Çözüm adımları

1. Metrik ve loglarla hatanın üst taraftaki banka geçidinden kaynaklandığını doğrulayın. [Salt okunur]
2. Yeniden deneme yükünü azaltmak için retry sayısını ve aralığını düşüren bir GitOps PR açın. [GitOps PR]
3. Devre kesici eşiklerinin trafiğe uygun olması için gerekiyorsa ikinci bir GitOps PR açın. [GitOps PR]
4. Banka temas kişisine bildirim yapın ve arıza kaydı açtırın. [Manuel onay]
5. Kullanıcılara ve iş birimlerine sistemin kısıtlı (degraded) modda çalıştığını duyurun; mesaj metni ekip tarafından onaylanmalıdır. [Manuel onay]

## Doğrulama sonrası

- Hata oranı ve p95 gecikme normal aralığa dönmüş olmalı.
- Devre kesici kapalı (closed) duruma geçmiş olmalı.
- `payment.gateway.timeout` olayı yeni logda azalmış veya durmuş olmalı.
- Banka arızanın giderildiğini teyit etmeli ve kısıtlı mod duyurusu kapatılmalı. [Manuel onay]

## Geri alma

- Retry veya devre kesici değişikliği beklenmedik davranışa yol açarsa önceki değerlere dönen GitOps PR'ı açın. [GitOps PR]
- Yeniden deneme azaltımı geri alınırsa hata oranını izleyin; oran tekrar yükselirse ekibi bilgilendirin. [Salt okunur]
- Kısıtlı mod kapatılırken kullanıcılara güncel durumu bildiren mesaj onaylı kanaldan paylaşılmalıdır. [Manuel onay]
