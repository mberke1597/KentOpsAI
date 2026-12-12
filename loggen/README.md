# loggen: KentOps sentetik log üreticileri

İBB uygulamalarının arayüzünü yeniden yapmıyoruz. Yalnızca **korele, gerçekçi loglar** üretiyoruz.
Tüm script'ler yalnızca Python standart kütüphanesini kullanır.

## 1. İSPARK Mobil (`generate_ispark.py`)

```bash
python generate_ispark.py --date 2026-12-11 --out out/          # JSONL + altın etiket
python generate_ispark.py --no-scenarios --out out/baseline/    # yalnızca normal gün
python generate_ispark.py --sink otlp --otlp-endpoint http://localhost:4318   # OTel Collector'a gönder
```

Çıktı satırı OTel Log Data Model biçimindedir: `timeUnixNano`, `severityText`, `body`, `traceId`, `spanId`,
`resource` (service.name, service.version, k8s.pod.name...), `attributes`.

### Gerçek veri
`data/ispark_parks.json`: İBB Açık Veri Portalı, İSPARK Otopark Listesi Web Servisi anlık görüntüsü
(234 otopark; parkID, ad, ilçe, kapasite, tür). Lisans: İBB Açık Veri Lisansı.
Doluluk senkron logları ve istekler bu gerçek kayıtlardan üretilir.

### Servisler (kurgusal topoloji)
`ispark-mobile-bff` (Node) → `ispark-park-service` (Spring, Hikari+Postgres) / `ispark-payment-service` (Spring, Resilience4j → bank-pos-gateway);
`ispark-occupancy-sync` (Python), `ispark-postgres`, `ispark-cicd`. SSO çağrıları `istanbul-senin-sso` olarak bff loglarında görünür.

### Senaryolar (varsayılan zamanlar)
| Olay | Zaman | Özet |
|---|---|---|
| A | 14:32 deploy, ~14:56 havuz doldu, 16:05 rollback | park-service v2.14.0 bağlantı sızıntısı |
| B | 15:40 - 16:20 | banka POS geçidi zaman aşımı, devre kesici açılıp kapanır |
| Gürültü | gün boyu | GC duraksaması, TLS uyarısı, 401, OCR düşük güven, arka plan ERROR'ları |

A ve B 15:40-16:05 arasında çakışır. Hedef: ödeme hatalarının sızıntıdan değil banka geçidinden geldiğini ayırt edebilmek.
`*.labels.json` dosyası gerçek kök nedeni, kanıtları ve tuzakları içerir; **AI'a verilmez**, sonucu ölçmek için kullanılır.

### Sahte kişisel veri
Plaka, telefon, e-posta, geçerli sağlama haneli TCKN ve IP bilerek bazı loglarda maskesiz bulunur
(PII maskeleme katmanını test etmek için). Hepsi rastgele üretilmiştir.

### Sınırlar (dürüst not)
- Servis topolojisi, sınıf adları ve hata biçimleri kurgudur. İBB'nin gerçek iç loglarına erişim yok.
- Saatlik yük profili modellenmiş bir şekildir; İBB saatlik ulaşım/trafik verisiyle kalibre edilmedi (sonraki adım).
- OTLP gönderimi biçim olarak üretilir ancak gerçek bir Collector'a karşı henüz denenmedi.
