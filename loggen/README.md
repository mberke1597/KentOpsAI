# loggen: KentOps sentetik log üreticileri

İBB uygulamalarının arayüzünü yeniden yapmıyoruz. Yalnızca **korele, gerçekçi loglar** üretiyoruz.
Tüm script'ler yalnızca Python standart kütüphanesini kullanır. Ortak parçalar (OTel kaydı, OTLP gönderimi, Rng, yük profili,
sahte PII) `common.py` içindedir; her app'in script'i `generate_<app>.py`.

## Ekip notu (önce bunu okuyun)

| App | Script | Durum | Senaryolar |
|---|---|---|---|
| İSPARK Mobil | `generate_ispark.py` | hazır | A (connection leak), B (banka geçidi) |
| İstanbulkart Mobil | `generate_istanbulkart.py` | hazır | D (QR token TTL'siz, Redis OOM), B (banka geçidi) |
| Metro İstanbul (dijital servisler) | `generate_metro.py` | hazır | F (timetable v3.4.0, eksik indeks), G (hat arızası talep artışı + cache stampede) |
| İBB Trafik Yönetimi (TKM) | `generate_traffic.py` | hazır | H (AVL kaynağı sertifikası doldu, sessiz bayatlama), I (Avcılar fiber kopması, 39 kavşak) |
| İBB Çevre / Hava Kalitesi | `generate_environment.py` | hazır | J (aqi-calculator v2.3.0 NullPointerException, bayat AQI), K (meşru PM10 yükselişi, halk trafiği x6) |
| İstanbul Senin, Mobiett, Beyaz Masa | – | yok | – |

(Metro İstanbul ve Trafik Yönetimi, `ibb-uygulama-secimi.md`'deki 5 uygulamaya ek örneklerdir.)

- **Demoda LLM'e ne verilir:** `--demo` çıktısı (`out/demo/*.demo.log`, olay başına yaklaşık 4-5 bin token). Tam gün çıktısı (~100 bin satır) 8k bağlama sığmaz.
- **Asla verilmez:** `*.labels.json` (altın etiket). Yalnızca AI sonucunu ölçmek için; kök neden ve kanıtlar içindedir.
- **İki app birlikte:** İSPARK-B ve İstanbulkart-B aynı banka geçidi bozulmasıdır (varsayılan 15:40-16:20, `peer.service=bank-pos-gateway`).
  İkisini aynı analize verirseniz doğru çıktı tek bir dış bağımlılık olayıdır. D ve A ayrı, ilgisiz kök nedenlerdir.
- **Yeni app eklemek:** `common.py`'yi kullanın, OTel alanlarını ve `service.namespace=<app>` düzenini koruyun, `--demo`/`--no-scenarios`/`--seed`
  bayraklarını ve `labels.json` çıktısını ekleyin. Varsayılan çıktı seed ile birebir tekrarlanabilir kalmalı.

## 1. İSPARK Mobil (`generate_ispark.py`)

```bash
python generate_ispark.py --date 2026-12-11 --out out/          # JSONL + altın etiket
python generate_ispark.py --no-scenarios --out out/baseline/    # yalnızca normal gün
python generate_ispark.py --sink otlp --otlp-endpoint http://localhost:4318   # OTel Collector'a gönder
```

Çıktı satırı OTel Log Data Model biçimindedir: `timeUnixNano`, `severityText`, `body`, `traceId`, `spanId`,
`resource` (service.name, service.version, k8s.pod.name...), `attributes`.

### Gerçek veri (`data/`, anlık görüntü 2026-12-12; script ağa çıkmaz)
| Dosya | Kaynak | Nerede kullanılıyor |
|---|---|---|
| `ispark_parks.json` | `ispark/Park` (234 otopark) | istek hedefi, doluluk senkron logları |
| `ispark_tariffs.json` | `ispark/ParkDetay` (15 örnek otopark) | ödeme tutarı (süreye göre gerçek tarife kademesi), aylık abonelik ücreti, sensör var/yok |
| `traffic_index_hourly.json` | `tkmservices/.../TrafficIndexHistory/7/H` | saatlik yük profili (hafta içi, Cumartesi, Pazar ayrı) |

Tarifesi çekilmemiş otoparklar için aynı `parkType`'tan kararlı bir örnek tarife seçilir; log alanı `tariff.source_park_id`
hangi parkın tarifesinin kullanıldığını gösterir. Yalnızca otomobil tarifesi kullanılır (otobüs/tır/kamyon atlanır).
`YOL ÜSTÜ` otoparklarda sensör akışı yok (`updateDate: null`), bu yüzden doluluk senkronuna girmezler.
Eski elle modellenmiş yük eğrisi için `--profile model`. Lisans: İBB Açık Veri Lisansı.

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
- Yük profili **trafik indeksinin** şeklidir (7 günlük örnek), otopark talebinin kendisi değil. Otopark yoğunluğu trafikle
  yakından ilişkilidir ama aynı şey değildir. Hafta içi profili yalnızca 5 günün ortalamasıdır.
- Tarifeler 15 otoparktan alındı; kalan ~220 otopark benzer tipteki örnekten tarife "ödünç alır".
- Anlık görüntü verisi güncellenmez; yenilemek için `ParkDetay`/`TrafficIndexHistory` çağrılıp `data/` dosyaları elle güncellenmeli.
- OTLP gönderimi kümedeki gerçek Collector'a karşı denendi (bkz. "Kümede gerçek zamanlı çalıştırma").

## 2. İstanbulkart Mobil (`generate_istanbulkart.py`)

```bash
python generate_istanbulkart.py --date 2026-12-11 --out out/          # JSONL + altın etiket
python generate_istanbulkart.py --no-scenarios --out out/baseline/    # yalnızca normal gün
python generate_istanbulkart.py --sink otlp --otlp-endpoint http://localhost:4318
```

Çıktı biçimi İSPARK ile aynıdır (OTel Log Data Model, aynı `resource` alanları, `service.namespace=istanbulkart`).
Saatlik yük şekli `data/traffic_index_hourly.json`'dan gelir. **BELBİM için canlı API yoktur** (`apis.md`); ücretler, hat kodları ve
yükleme tutarı dağılımı kurgudur, gerçek tarife değildir.

### Servisler (kurgusal topoloji, hepsi Go)
`istanbulkart-mobile-api` → `istanbulkart-wallet-service` (pgx + Postgres, bakiye önbelleği) / `istanbulkart-topup-service`
(gobreaker → `bank-pos-gateway`) / `istanbulkart-qr-service` (Redis); ayrıca `istanbulkart-redis`, `istanbulkart-postgres`,
`istanbulkart-settlement-job`, `istanbulkart-reconcile-job`, `istanbulkart-cicd`. SSO çağrıları `istanbul-senin-sso` olarak mobile-api loglarında görünür.
Araç/turnike okuyucudan gelen QR doğrulama trafiği (`peer.service=belbim-validator-gw`) qr-service'e ayrı trace olarak girer.

### Senaryolar (varsayılan zamanlar)
| Olay | Zaman | Özet |
|---|---|---|
| D | 07:10 deploy, Redis ~08:15'te dolar, 09:20 rollback, 09:26 Redis temizliği | qr-service v1.9.0 QR token'larını TTL'siz yazar; `noeviction` Redis dolar, `OOM command not allowed` ile QR üretimi çöker |
| B | 15:40 - 16:20 | banka POS geçidi zaman aşımı, gobreaker açılır/kapanır, para çekilip bakiye yüklenmeme (`PENDING_RECONCILE`), idempotency key ile istemci yeniden denemesi |
| Gürültü | gün boyu | yetersiz bakiye 402, QR saat sapması 422, kara liste kart, replay 409, goroutine uyarısı, FCM 503, yavaş rapor sorgusu, TLS uyarısı |

D ve B **çakışmaz**; iki ayrı kök neden, iki ayrı sistem sınıfı: D hızlı 5xx (Redis OOM, yavaşlık yok), B zaman aşımı (dış bağımlılık).
D'de rollback tek başına çözmez, Redis temizlenene kadar hata sürer. Wallet-service'in bakiye önbelleği fail-open olduğundan yalnızca
WARN ve hafif gecikme görülür (ilgili ama zararsız belirti). Topup (B) akışı Redis'e yazmadığı için D'den etkilenmez.

**İSPARK ile ilişki:** B, İSPARK senaryo B ile aynı kök neden ailesidir (aynı banka geçidi, aynı varsayılan 15:40-16:20 penceresi,
aynı `peer.service=bank-pos-gateway`). İki script aynı gün birlikte yüklenirse tek bir dış bağımlılık olayı iki servisi etkiler.
Bağımsız çalıştırıldığında hiçbir bağımlılık yoktur. Pencereyi `--gw-start/--gw-end` ile her iki script'te de değiştirebilirsiniz.
`*.labels.json` (**AI'a verilmez**) kök nedeni, kanıtları ve tuzakları içerir.

### Sahte kişisel veri
Kart numarası (kurgusal 16 hane), TCKN + telefon (kart bağlama), telefon (OTP), e-posta (makbuz) ve IP bilerek maskesiz bulunur.
Hepsi rastgele üretilmiştir.

### Sınırlar
- Servis topolojisi, sınıf adları, ücretler ve hata biçimleri kurgudur; BELBİM/İBB'nin iç loglarına erişim yoktur.
- Redis anahtar sayıları/bellek, düşük istek hızında (`--peak-rps`) üretim ölçeğini göstermek için ölçeklenir; yalnızca bellek ve anahtar
  metriğinde geçerlidir, log satırı sayısı ölçeklenmez.
- OTLP gönderimi kümedeki gerçek Collector'a karşı denendi (bkz. "Kümede gerçek zamanlı çalıştırma").

## Demo modu (`--demo`): yerel LLM için kompakt çıktı

Tam gün çıktısı (~100 bin satır) 8k bağlamlı yerel modele (qwen2.5:7b, RTX 4070) sığmaz. `--demo` simülasyonu aynen çalıştırır
(aynı seed, aynı anomaliler) ama çıktıyı küçültür; yalnızca **çıktı** değişir, kayıt üretimi aynıdır:

```bash
python generate_ispark.py       --demo --out out/demo/   # ~95 satır, ~16 KB
python generate_istanbulkart.py --demo --out out/demo/   # ~175 satır, ~30 KB (iki olay, iki pencere)
python generate_metro.py        --demo --out out/demo/   # ~80 satır, ~14 KB (iki olay, iki pencere)
python generate_traffic.py      --demo --out out/demo/   # ~45 satır, ~8 KB (iki olay, iki pencere)
python generate_environment.py  --demo --out out/demo/   # ~53 satır, ~9 KB (iki olay, iki pencere)
```

Her komut `<app>_<tarih>.demo.jsonl` (tam OTel alanları) ve `<app>_<tarih>.demo.log` (LLM için tek satırlık kompakt metin) yazar;
`*.labels.json` değişmez. Örnekler: `samples/*_demo.log`.

Küçültme kuralları (`common.reduce_demo`):
1. Yalnızca anomali pencereleri (olay başlangıcı -10 dk ... bitişi +5/+20 dk).
2. WARN+ içermeyen sağlıklı **istek** trafiği (iz taşıyan INFO/DEBUG) atılır; hatalı isteğin aynı `traceId`'li bağlam satırları kalır. İz taşımayan sistem satırları (cache invalidation, senkron, janitor, memory watch) şablona indirilerek kalır.
3. Aynı şablondaki (sayı, id, plaka, telefon, `=değer` normalize edilir) satırlardan ilk 1 (INFO/DEBUG) veya ilk 1 (WARN+) tutulur,
   kalanı tek özet satırında sayılır: `[tekrar: toplam 553 kez, 15:11:05-16:05:06]` + `kentops.repeat_count`. Özet satırı, kaç farklı `junction.no`/`site` etkilendiğini de taşır (`kentops.distinct_junction_no`).
4. Deployment, devre kesici, rollback, purge gibi durum değişiklikleri hiç atılmaz.

Kayıp: sağlıklı trafiğin taban çizgisi ve ham hacim demo dosyasında yoktur (özette sayılar vardır). Tam kanıt için gerçek sistemde
Loki/Prometheus sorgusu kullanılır (plan.md §4); demo dosyası ajanın **kanıt paketi** boyutunu temsil eder.

## 3. Metro İstanbul (`generate_metro.py`)

```bash
python generate_metro.py --date 2026-12-11 --out out/
python generate_metro.py --demo --out out/demo/
```

Simüle edilen raylı sistem değil, `MetroMobile/V2` API'sinin arkasındaki **dijital katman**: `metro-mobile-api` → `metro-status-service` (Redis önbellek, Npgsql)
/ `metro-timetable-service` (EF Core + Postgres); `metro-push-service` (FCM), `metro-postgres`, `metro-redis`, `metro-cicd`. Servis adları ve hata biçimleri kurgudur.

**Gerçek veri** (`data/`, anlık görüntü 2026-12-12, script ağa çıkmaz; kaynak `apis.md` §3): `metro_lines.json` (GetLines, 18 hat), `metro_stations.json`
(GetStations, 248 istasyon), `metro_snapshot.json` (GetServiceStatuses'taki gerçek aksama metinleri, GetFaultyEquipments ekipman sayıları, GetTicketPrice),
`traffic_index_hourly.json` (yük şekli). İstek hedefleri gerçek istasyon/hat; M7 arıza duyurusu gerçek API metnidir. Yenilemek için ilgili uçlar elle çağrılıp dosyalar güncellenir.

| Olay | Zaman | Özet |
|---|---|---|
| F | 07:40 deploy, 09:10 rollback | timetable-service v3.4.0 indekssiz sorgu çalıştırır (V42 migration lock timeout ile sessizce atlandı); sabah zirvesinde Postgres doyar, `GetTimeTable` yavaşlar/504 |
| G | 18:05 - 18:35 | gerçek bir hat arızası (M7) duyurulur; trafik x5-x10, her durum güncellemesinde önbellek geçersizleşir (stampede), status-service Npgsql havuzu (20) tükenir; push-service FCM 429 alır |
| Gürültü | gün boyu | rate limit, 404 geçersiz istasyon, FCM 503, TLS uyarısı, yavaş rapor sorgusu, durum/ekipman senkronları, T3/TF1/TF2 gerçek süregelen aksamalar |

(Gerçek zamanlı çalıştırma, senaryo tetikleme ve sözleşme öznitelikleri için sayfanın en altındaki "Kümede gerçek zamanlı çalıştırma" bölümüne bakın.)

F ve G çakışmaz ve zıt tiptedir: F deployment kaynaklı (rollback çözer); G'de **deployment yok**, sebep meşru talep artışı + önbellek tasarımı (rollback çözmez).

## Kümede gerçek zamanlı çalıştırma (`--follow`)

Tasarım ve kararlar: `docs/plans/loggen-in-cluster.md`. Kanıt: `docs/research/loggen-in-cluster-test.md`.
Kurulum: `infra/scripts/steps/60-loggen.ps1` (imajı derler, `demo-city`'ye `loggen` Deployment'ı kurar).

| Bayrak | Anlamı |
|---|---|
| `--follow` | Kayıtları duvar saati hızında ve gerçek (şimdiki) zaman damgasıyla OTLP/HTTP'ye yollar; sonsuz döner. Varsayılan: senaryosuz taban çizgisi |
| `--shift-to-now` (+ `--from/--to HH:MM`) | Tek seferlik gönderim: günün (veya pencerenin) sonunu "şimdi"ye kaydırır (Loki eski kaydı reddeder) |
| `--sink otlp` | Tek seferlik OTLP gönderimi. Uç nokta: `OTEL_EXPORTER_OTLP_ENDPOINT` (varsayılan `http://localhost:4318`) veya `--otlp-endpoint` |
| `--contract-attrs auto\|on\|off` | `kentops.team`, `kentops.service_type`, `kentops.synthetic`, `deployment.environment=demo` (`--environment`), `event.name`, `kentops.request_id`; `auto`: OTLP/follow'da açık, dosyada kapalı (dosya çıktısı eskisiyle bayt bayt aynı) |
| `--level-case lower\|upper` | `severityText` harf biçimi; Loki `detected_level` metni olduğu gibi alır (varsayılan `lower`) |
| `--scheduled-scenarios` | follow'da senaryoları sabit saatlerinde çalıştır |
| `--metrics on\|off` | follow'da OTLP metrikleri de gönderir (varsayılan açık): `http.server.request.duration` (loglardan türetilen istek histogramı) ve `process.cpu.utilization` (her servis için "up" sinyali). Bkz. `metrics.py` |
| `--metrics-interval` | Metrik gönderim aralığı (sn, varsayılan 15) |
| `--control-port` | Senaryo kontrol HTTP portu (varsayılan 8081; Pod'da ispark 8081, istanbulkart 8082, metro 8083, traffic 8084) |
| `LOGGEN_RELEASE_URL` (ortam değişkeni) | GitOps modu için sürüm uç noktası (`{"version": "1.9.0"}`). Yalnızca istanbulkart konteynerinde ayarlanır; ortak ConfigMap'e konmaz. Ayarlı değilse zamanlayıcı modu aynen çalışır |

Senaryo tetikleme (küme içi): `GET /scenarios` (nötr kimlik, durum), `POST /scenarios/{id}/start?duration_min=N`, `POST /scenarios/{id}/stop`,
`POST /scenarios/{id}/actions/{name}?actor=<ad>` (yalnızca istanbulkart D: `redis-purge`, `rollback`, `reset`; `actor` yalnızca
`[A-Za-z0-9._-]`, en çok 32 karakter, varsayılan `operator`; geçersiz ad 400, bilinmeyen eylem 404, reddedilen eylem 409).
Kimlikler: ispark `A` `B`; istanbulkart `D` `B`; metro `F` `G`; traffic `H` `I`. Altın etiket log akışına girmez; Pod'da `/var/run/loggen/<app>.jsonl`
üzerindedir; HTTP ile okunamaz (değerlendirici `kubectl exec deploy/loggen -c ispark -- cat /var/run/loggen/ispark.jsonl` ile okur). Servis adları (`ispark-*` vb.) loggen'in kendi adlarıdır ve değişmez; `contracts/topology.yaml` bunları içerir.

### GitOps modu (istanbulkart D)
`LOGGEN_RELEASE_URL` ayarlıysa loggen sürümü her 3 sn okur ve art arda 2 kez aynı değer okununca sürümü uygular (level-triggered; aynı
sürüm tekrar uygulanmaz).
- `1.9.*` görüldüğünde D başlar: `lead_min=0`, Redis `fill_min=0.25` dakika (~15 sn) içinde dolar, `min_cap=1`; yük profili 0,5 altına inmez (saatten bağımsız alarm), pod kayması 5/10/15 sn.
- `1.8.*` görüldüğünde rollback hemen başlar ve "GitOps sync: ibb/city-manifests main, 1.9.0 -> 1.8.6" satırını yazar. **Bu modda purge
  planlanmaz**: Redis dolu kalır ve OOM hatası sürer; temizlik `redis-purge` eylemiyle yapılır. İki adım da bitince çalıştırma kapanır.
- Gecikme: olaylar imleçte (`cursor`) damgalanır. Imleç duvar saatinin 1 ile 61 sn ilerisindedir, bu yüzden her tetikleyici
  (D başlangıcı, rollback, purge) ortalama 30 sn gecikmeli görünür.
- Etiket dosyasında `start` satırının `started`/`rollback_at`/`mitigated` alanları gerçekleşene kadar +2 gün sentineli taşır; son etiket
  satırı yetkilidir. GitOps ile yazılan etiket satırları `mode: gitops` alanı taşır.
- `LOGGEN_RELEASE_URL` ayarsızken zamanlayıcı modu değişmez (altın hash testi bunu korur).
- GitOps modu kör değerlendirme için değildir: sürüm değişikliği gerçek bir kümeye bağlıdır.

Yeni üreteç eklerken sözleşme: `Sim.run_iter()` (dakika başına yield), `scenarios()`, `start_scenario()`, `stop_scenario()`, `scenario_labels()`
ve `common.TEAMS` kaydı. Testler: `pytest loggen`; lint: `ruff check loggen`.
G'deki FCM 429 ilgili belirtidir, kök neden değildir. Diğer app'lerle bağımlılığı yoktur. `*.labels.json` AI'a verilmez.

## 4. İBB Trafik Yönetimi / TKM (`generate_traffic.py`)

```bash
python generate_traffic.py --date 2026-12-11 --out out/
python generate_traffic.py --demo --out out/demo/
```

Simüle edilen trafiğin kendisi değil, onu işleten dijital katman: `metro` gibi kurgusal iç mimari (`tkm-webapi`, `tkm-index-calculator`, `tkm-probe-ingest`, `tkm-signal-gw`,
`tkm-netmon`, `tkm-postgres`). **API rotaları gerçektir** (`apis.md` §4): `/tkmservices/api/TrafficData/v1/TrafficIndexHistory/{gün}/{periyot}`, `/web/api/junction`.

**Gerçek veri** (`data/`, anlık görüntü 2026-12-12): `traffic_junctions.json` (2592 gerçek sinyalize kavşak: no, ad, koordinat; script bunları ~5 km'lik coğrafi hücrelere
ayırıp her hücreyi bir toplama anahtarı/site sayar), `traffic_index_hourly.json` (gerçek saatlik trafik indeksi; indeks değerleri ve yük profili).

| Olay | Zaman | Özet |
|---|---|---|
| I | 08:35 - 09:20 | `agg-sw-avcilar-01` toplama anahtarının fiber bağlantısı koptu (LOS); aynı coğrafi hücredeki **39 gerçek kavşak** (AVCILAR İETT, ESENYURT..., hepsi gerçek ad) aynı dakikada heartbeat'i keser, otonom sabit plana düşer |
| H | 17:10 - 18:12 | AVL/prob kaynağının (`iett-avl-feed`) TLS sertifikası doldu. **Hata/5xx yok, sessiz bayatlama:** kapsama düşer, indeks hesaplayıcı son değeri taşır, API 200 döner ama indeks donuk |
| Gürültü | gün boyu | tekil kavşak kopmaları (farklı site; UPS/modem), toplu veri çeken istemci 429, başka upstream için TLS uyarısı, yavaş rapor sorgusu |

I'nın ayırt edici izi **coğrafi/zamansal kümelenme** ve ortak `site`; gürültüdeki tekil kopmalar farklı siteler ve farklı zamanlardır. H'nin izi, hata değil
**kapsama/throughput düşüşü** ve bir gün önceki "sertifika 26 saat içinde bitiyor" uyarısıdır. İki olay çakışmaz, diğer app'lerden bağımsızdır. `*.labels.json` AI'a verilmez.
Gerçek `TrafficIndexHistory/1/5M` yanıtı son 24 saati 5 dk çözünürlükle verir (XML); script şimdilik saatlik veriyi kullanır, 5 dk verisi eklenmedi.

## 5. İBB Çevre / Hava Kalitesi (`generate_environment.py`)

```bash
python generate_environment.py --date 2026-12-11 --out out/          # tam gün: ~43 bin satır JSONL + altın etiket
python generate_environment.py --demo --out out/demo/                # kompakt demo (~53 satır, ~9 KB)
python generate_environment.py --no-scenarios --out out/baseline/    # yalnızca normal gün
python generate_environment.py --sink otlp --otlp-endpoint http://localhost:4318
```

Simüle edilen hava değil, `OpenDataPortalHandler` API'sinin arkasındaki dijital katman (hepsi kurgusal): `env-station-ingest` (Go, 10 dk'lık istasyon paketleri) → `env-aqi-calculator` (Java, 10 dk'da bir kayan AQI) →
`env-postgres` ← `env-aqi-api` (.NET, halka açık REST); `env-advisory-service` (Python, FCM ile halk uyarısı), `env-cicd`. `service.namespace=environment`.

**Gerçek veri** (`data/air_quality.json`, anlık görüntü 2026-12-12, script ağa çıkmaz; kaynak `apis.md` §5): `GetAQIStations` (28 istasyon) ve `GetAQIByStationId` ile çekilen 2026-12-05..11 saatlik
PM10/SO2/O3/NO2/CO ölçümleri. Ölçüm, hedef günün aynı gün-saatinden gelir; **gerçek eksikler loglara yansır** (CO hiçbir istasyonda yok, Bağcılar'ın neredeyse hiç verisi yok, bazı saatlerde istasyonlar çevrimdışı).
AQI, Türkiye HKDYY benzeri kırılma noktalarıyla hesaplanır (PM10 son 3 saat ortalaması). API rotaları gerçektir: `GetAQIStations`, `GetAQIByStationId?StationId&StartDate&EndDate`.

| Olay | Zaman | Özet |
|---|---|---|
| J | 10:20 deploy, ~11:20'den itibaren bayatlık görünür, 12:05 rollback | aqi-calculator v2.3.0 girdi doğrulamasını sıkılaştırır; CO her yerde null olduğundan her istasyonda `NullPointerException`, AQI satırı yazılmaz. API 200 döner ama en yeni saatler eksik (`stale data`), %6 istek NaN serileştirme hatasıyla 500. Rollback + backfill çözer |
| K | 14:30 - 17:30 (+50 dk rampa) | meşru PM10 yükselişi (toz taşınımı): çok sayıda istasyon aynı anda AQI > 100, API trafiği x6 (429), uyarı servisi bildirim yayınlar. **Hata değil**; deployment yok, veri taze, rollback çözmez |
| Gürültü | gün boyu | gerçek istasyon boşlukları (StationOffline), CO kalibrasyon uyarısı, TLS uyarısı, yavaş rapor sorgusu, tekil 404, 10:00-11:00 toplu istemci 429, K sırasında Kandilli 1 sıkışmış sensör (ilgisiz tekil arıza) |

J ve K çakışmaz ve zıt tiptedir: J deployment kaynaklıdır (rollback çözer); K'de platform sağlıklıdır, belirti gerçek bir çevresel olaydır. Kandilli 1'in düz çizgi PM10'u toz olayını çürütmez, tekil sensör arızasıdır.
`city AQI state change` satırları (demoda hiç atılmaz) K'nin şehir geneli olduğunu gösterir. `*.labels.json` AI'a verilmez.

Sınırlar: servis topolojisi, sürümler ve hata biçimleri kurgudur; AQI formülü sadeleştirilmiştir (resmî `AQIIndex` ile birebir değil). Toz yükselişi gerçek PM10'a çarpan uygulanarak üretilir.
OTLP gönderimi biçim olarak üretilir, gerçek Collector'a karşı denenmedi. Anlık görüntüyü yenilemek için iki uç elle çağrılıp `data/air_quality.json` güncellenir.
Not: `common.reduce_demo` artık `station.name` varlıklarını da sayar (`kentops.distinct_station_name`); mevcut dört app'in demo çıktıları değişmedi.
