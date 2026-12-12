# loggen uçtan uca testi (2026-12-12)

Ortam: Windows, Python 3.12.1 (venv, harici paket yok), `kubectl --context docker-desktop`, Loki ve OTel Collector `observability` namespace'inde.
Kod olduğu gibi çalıştırıldı; `loggen/` ve `apis.md` değiştirilmedi. Kümede hiçbir kaynak oluşturulmadı/değiştirilmedi/silinmedi (yalnızca `port-forward` ve Loki'ye salt okunur sorgular, bir de aşağıda belirtilen Loki'ye OTLP **yazma** çağrıları: veri yazıldı, kaynak değil).

## 1. Soru: loglar API'den mi geliyor?

**Hayır.** Kanıtlar:

1. `grep` ile tüm `loggen/*.py` tarandı: dışarı ağ çağrısı yapan tek yer OTLP gönderimidir (`common.py:159` ve `generate_ispark.py:687`, `urllib.request.urlopen`, hedefi `--otlp-endpoint`). `api.ibb.gov.tr` veya başka bir dış adres kodda **hiç geçmiyor**; geçen adresler (`pos.bankgw.ibb.local`, `sso.istanbulsenin.istanbul`) yalnızca log metninin içindeki kurgusal metindir.
2. Girdiler dosyadan okunuyor: `generate_ispark.py:37` (`data/ispark_tariffs.json`), `:97` (`data/ispark_parks.json`), `common.py` içinde `data/traffic_index_hourly.json`. Dosya modunda üretim 6,6 sn (ispark) ve 8,0 sn (istanbulkart) sürdü ve ağ gerektirmedi.
3. Her log satırı (istek, süre, durum kodu, trace id, hata, kullanıcı) rastgele sayı üreticisiyle (`Rng`, seed=42) simüle ediliyor; aynı seed aynı çıktıyı veriyor.

Gerçek olan yalnızca tohum verisi: 233-234 otopark adı/konum/kapasite, 15 otopark tarifesi, 7 günlük saatlik trafik indeksi şekli. Gerisi sentetik. Bu `loggen/README.md`'deki "Sınırlar" bölümüyle de uyumlu.

## 2. Dosya modu: çıktı geçerli mi?

Komutlar (venv scratchpad'de):

```
py -3.12 -m venv venv
python generate_ispark.py      --out <scratch>/out/
python generate_istanbulkart.py --out <scratch>/out/
```

| | İSPARK | İstanbulkart |
|---|---|---|
| Üretilen satır | 88.289 | 116.915 |
| Dosya boyutu | 79 MB | 106 MB |
| JSON ayrıştırma hatası | 0 | 0 |
| `severityNumber` ↔ `severityText` uyumu | tamam | tamam |
| `traceId` (32 hex) / `spanId` (16 hex) geçerli | 82.879 kayıt, 0 bozuk | 115.144 kayıt, 0 bozuk |
| Zaman damgası sıralı | evet | evet |
| Seviye dağılımı | INFO 50k, DEBUG 35k, WARN 1,2k, ERROR 1,4k, FATAL 89 | INFO 60k, DEBUG 52k, WARN 3k, ERROR 1,9k |
| Servis sayısı | 6 | 9 |
| Altın etiket dosyası | `ispark_2026-12-11.labels.json` ayrı | `istanbulkart_2026-12-11.labels.json` ayrı |

Sonuç: biçim, **OTel Log Data Model JSON** ile uyumlu (`timeUnixNano`, `observedTimeUnixNano`, `severityText/Number`, `body`, `resource`, `attributes`, `traceId`, `spanId`).
Not: dosya çıktısı OTLP/JSON dosya biçimi (`resourceLogs`) değil, **tek kayıt/satır** düzleştirilmiş bir biçimdir; standart `otlpjsonfilereceiver` bunu doğrudan okumaz. Collector'a yalnızca `--sink otlp` ile gidiyor.

**Etiket sızıntısı kontrolü:** `labels.json` ayrı dosya, ve log içeriğinde `root_cause`/`ground`/etiket alanı yok. (İlk tarama `ground` kelimesiyle 21 satır yakaladı; hepsi Redis'in gerçek mesajı `Can't save in background`, yani yanlış alarm.) Altın etiket karışmıyor.

Kapsam notu: `--demo` ve `samples/` bu testte çalıştırılmadı.

## 3. Kümeye gönderim

### 3.1 Collector'a port-forward çalışmıyor (küme yapılandırma bulgusu)

```
kubectl --context docker-desktop -n observability get svc            # otel-collector 4317/4318
kubectl --context docker-desktop -n observability port-forward svc/otel-collector 14318:4318
```

Port-forward açılıyor ama **ilk bağlantıda kopuyor**:

```
socat[...] E connect(6, AF=2 127.0.0.1:4318, 16): Connection refused
error: lost connection to pod
```

Sebep (salt okunur `configmap` okuma): Collector OTLP alıcısını `endpoint: ${env:MY_POD_IP}:4318` (ve gRPC için `:4317`) adresine bağlıyor, yani yalnızca Pod IP'sine; `kubectl port-forward` pod içindeki `127.0.0.1`'e bağlandığı için **hiçbir zaman ulaşamıyor**. Küme içinden `otel-collector.observability.svc:4318` çalışır (uygulamalar için sorun değil), ama geliştirici makinesinden test edilemez.
**Öneri (Phase 2 ajanına/Berke'ye):** receiver `endpoint`'lerini `0.0.0.0:4317/4318` yap (veya `${env:MY_POD_IP}` yerine `0.0.0.0`) ve `health_check` için de aynı. Bu yalnızca bir bulgu; uygulanmadı.

### 3.2 Yerine yapılan: Loki'nin yerel OTLP uç noktasına doğrudan gönderim

Collector'ı atlayarak Loki'nin `/otlp` uç noktasına (Collector'ın zaten `otlp_http/loki: http://loki.observability.svc:3100/otlp` ile kullandığı hedef) gönderildi:

```
kubectl --context docker-desktop -n observability port-forward svc/loki 13100:3100
python drive.py ispark       http://localhost:13100/otlp 15:30 16:30 0.5
python drive.py istanbulkart http://localhost:13100/otlp 15:30 16:30 0.5
```

`drive.py` (scratchpad, repoda yok) üreticiyi **değiştirmeden** çalıştırır, yalnızca 15:30-16:30 penceresini seçip zaman damgasını +1 gün kaydırır ve `to_otlp_batches`/`send_otlp` ile gönderir (Loki 7 günden eski/çok geride kalan kayıtları reddediyor, aşağıya bakın). İSPARK 6.931, İstanbulkart 8.309 kayıt gönderildi (peak-rps 0.5). Port-forward'lar iş bitince durduruldu.

### 3.3 Loki'de ne ulaştı

`/loki/api/v1/labels` (indeks etiketleri): `service_name`, `service_namespace`, `kentops_team`. Yani indeks etiketleri sözleşmeye uygun üç alan (Loki bu OTLP eşlemesini zaten yapıyor).

`query_range` ile (örnek: `sum by (service_name) (count_over_time({service_namespace=~"ispark|istanbulkart"}[2h]))`):

| Etiket | Beklenen (plan §5.1 / otel-conventions) | Gelen |
|---|---|---|
| `service_name` | `odeme-api` tarzı | `ispark-mobile-bff`, `ispark-park-service`, `ispark-payment-service`, `ispark-occupancy-sync`, `ispark-postgres`, `istanbulkart-mobile-api`, `-qr-service`, `-wallet-service`, `-topup-service`, `-redis`, `-reconcile-job` ✔ geldi (isimler topology.yaml'daki isimlerle eşleşmiyor, aşağı bakın) |
| `service_namespace` | `demo-city` | **`ispark`, `istanbulkart`** ✘ |
| `kentops_team` | `ulasim\|odeme\|otopark\|vatandas\|su` | **YOK** ✘ (Loki'de yalnızca duman testinden `platform` değeri var) |
| `detected_level` | `error` (conventions örneği) | **`ERROR`, `WARN`, `INFO`, `DEBUG`, `FATAL` büyük harfle** |
| `deployment_environment` | `demo` | **`production`** ✘ (loggen kendisi yazıyor; Collector'ın `resource` işlemcisi yalnızca eksikse `demo` ekliyor) |
| `kentops_service_type`, `kentops_synthetic` | `api`/`false\|true` | **YOK** ✘ |
| `event_name` | `db.pool.exhausted` benzeri | **YOK** ✘ |
| `kentops_request_id` | var | **YOK** |

Ulaşan yapılandırılmış metadata (stream çıktısında görüldü): `k8s_pod_name`, `k8s_namespace_name=ispark-prod`, `k8s_cluster_name=ibb-prod-ist-1`, `host_name`, `log_logger`, `http_*`, `park_id`, `duration_ms`, `peer_service`, `error_type` vb.; yani veri eksiksiz geçti, yalnızca sözleşme alanları yok. `error_type`, `http.route`, `http.response.status_code`, `db.system` mevcut (plan §5.1 ile uyumlu).

`detected_level` sorgusu doğrulaması: `{service_name="ispark-payment-service"} | detected_level="error"` → **0 sonuç**; aynı sorgu `="ERROR"` ile → sonuç (47-50). `otel-conventions.md`'deki örnek (`| detected_level="error"`) loggen verisinde çalışmaz.

Bütün seviyeler geldi (DEBUG 2,9k, INFO 3,4k, WARN 0,7k, ERROR 0,9k, FATAL 33 bir 2 saatlik pencerede). Kayıp denetimi (gönderilen = alınan) tam yapılmadı; pencere sayısı gönderilenle makul uyumlu ama birebir eşitlik ölçülmedi.

## 4. Bulunan sorunlar

| # | Sorun | Önem | Kanıt |
|---|---|---|---|
| 1 | **`generate_ispark.py --sink otlp` çalışmıyor**: `NameError: name 'urllib' is not defined`. Dosya yalnızca `import argparse, json, ...` yapıyor; `urllib.request` içe aktarılmıyor (`common.py` içe aktarıyor ama `from common import ...` bunu getirmez). README "OTLP henüz denenmedi" diyordu; doğru | **Yüksek** (ilk çalıştırmada patlıyor) | satır 686 |
| 2 | Resource'ta `kentops.team`, `kentops.service_type`, `kentops.synthetic` yok → Loki'de `kentops_team` etiketi yok | **Yüksek** (Phase 2 ekip bazlı sorgu/alarm) | §3.3 |
| 3 | `service.namespace` `ispark`/`istanbulkart`, `deployment.environment=production`, `k8s.namespace.name=ispark-prod`. Sözleşme: `demo-city` / `demo`. Gerçek hayat taklidi için bilinçli olabilir ama sözleşmeyle çelişiyor | Orta-yüksek | §3.3 |
| 4 | `event.name` ve `kentops.request_id` alanları yok (plan §5.1'de var). `db.pool.exhausted` gibi olay isimleri yok; ajan yalnızca serbest metne bakıyor | Orta | §3.3 |
| 5 | **Gönderim tarihsel toplu yükleme**: tüm gün (~100k satır) bir anda OTLP'ye basılıyor, zaman damgaları 2026-12-11. Loki `reject_old_samples` (7 gün) ve sıra-dışı pencere nedeniyle reddediyor (`entry too far behind`). Gözlem: tam gün gönderimi bir noktada HTTP 400 `entry too far behind, oldest acceptable ...` döndü ve veri yarım kaldı. Muhtemel iki sebep (ayrım yapılmadı): (a) tekrar çalıştırmada aynı gün zaten kısmen yazılmıştı; (b) batch içinde kayıtlar `resource` (pod) bazında gruplanınca aynı Loki akışına (service_name) pod'lar arası sıra bozuk girip, düşük hızda bir batch'in kapsadığı süre >1 sa olunca sıra-dışı penceresini aşıyor | **Yüksek** (canlı demo için) | §3.2; yöntem: pencere + kaydırma ile çözüldü |
| 6 | `--sink otlp` gerçek zamanlı değil: bir kerede tüm günü basıyor; "canlı akış" yok. Alarm/Prometheus kuralları `for: 5m` gibi pencerelerle zamanla çalışır; geçmişe dönük basılan log demoyu beslemez | **Yüksek** | §3.2 |
| 7 | Hata durumunda OTLP gövdesi yutuluyor: yalnızca `HTTPError 400` yığın izi, Loki'nin neden reddettiği görünmüyor (gövde `e.read()` ile okunmuyor) | Düşük | |
| 8 | Servis adları `ispark-*`, `istanbulkart-*`; `contracts/topology.yaml` v0 yalnızca `odeme-*`, v1 beş gerçek uygulama ve sentetik servisleri ekleyecek. Eşleme kararı yok (alarm etiketi `service`, `team`) | Orta | topology.yaml |
| 9 | Dosya çıktısı tek-kayıt/satır düzleştirilmiş JSONL; OTLP/JSON dosya formatı değil | Düşük | §2 |
| 10 | Park sayısı 233 (canlı) / 234 (anlık görüntü) | Önemsiz | public-apis-review.md |
| 11 | Ortak ek: OTLP yazılan veri Loki'de kalıcı. Bu testte `ispark`/`istanbulkart` namespace'lerine ~15 bin satır (zaman damgası 2026-12-12 15:30-16:30 yerel) + ilk yarım denemelerden artıklar (2026-12-11 / 12-12) yazıldı; `demo-city` etkilenmedi | Bilgi | |

## 5. Önerilen düzeltmeler (Menesay için; ben dokunmadım)

1. `generate_ispark.py` başına `import urllib.request` ekle (veya satır 678-690'ı `send_otlp(recs, args.otlp_endpoint)` ile değiştir; `istanbulkart` zaten böyle). `send_otlp` içinde `HTTPError` gövdesini yazdır.
2. `common.py`'de resource'a ortak alanlar ekle (bir `APP_META` sözlüğüyle):
   `kentops.team` (`otopark` / `odeme` …), `kentops.service_type` (`api|web|db|worker|gateway`), `kentops.synthetic="true"` ve `--namespace demo-city --environment demo` bayrakları (varsayılan sözleşmeye uygun, "gerçekçi" kurgusal adlar `k8s.*`'da kalabilir).
3. Her ERROR/WARN satırına `event.name` ekle (örn. `db.pool.exhausted`, `payment.gateway.timeout`, `qr.redis.oom`) ve her istek için `kentops.request_id` (trace'den türetilebilir).
4. Gönderimde zaman: `--shift-to-now` (gün başlangıcını "şimdi - N saat"e kaydır) ve `--follow --speed 1x` (kayıtları gerçek zamanlı sırayla gönderen döngü, dakikalık batch). Mevcut 15:30-16:30 penceresi gibi bir `--from/--to` penceresi de faydalı.
5. Batch'leri **zaman sırasına göre** gönder ve resource gruplamasını batch içinde zamanı bozmayacak şekilde yap (ör. küçük zaman dilimi başına batch, yüksek hızda sorun yaratmaz ama düşük hızda yaratır).
6. `otel-conventions.md`'de (Berke) örneği düzelt: Loki bu veride `detected_level`'i **büyük harfle** ("ERROR") veriyor; ya `SeverityText`'i küçük harfe çevir ya da sorguda `| detected_level=~"(?i)error"` kullan. Planın §5.1'i `level` diyor, otel-conventions `detected_level` diyor: tek isimde birleştirin.
7. Collector receiver'larını `0.0.0.0` dinlet (yalnızca bulgu, Phase 2 sahibine).
8. README'deki "OTLP … denenmedi" notunu güncelle: İSPARK yolu çalışmıyordu, istanbulkart yolu ve Loki `/otlp` kabulü bu testle doğrulandı.
9. Opsiyonel: `--follow` modunda gerçek bir canlı API çağrısı için bkz. `public-apis-review.md` §4B.

## 6. Tekrar üretmek için

```
# dosya modu
py -3.12 -m venv venv ; venv\Scripts\python loggen\generate_ispark.py --out out\
# kümeye (port-forward ayrı terminalde)
kubectl --context docker-desktop -n observability port-forward svc/loki 13100:3100
# Loki'ye OTLP: http://localhost:13100/otlp  (Collector'a değil, bkz. §3.1)
# sorgu: GET /loki/api/v1/query_range?query={service_namespace="ispark"}&start=...&end=...   (instant sorgu log seçicisini reddeder)
```
