# loggen'i kümede gerçek zamanlı çalıştırma planı

Durum: uygulandı (bu PR). Sahip: Menesay (loggen), uygulama: Claude. Kanıt: `docs/research/loggen-e2e-test.md` (PR #20) ve `docs/research/loggen-in-cluster-test.md`.

## 1. Amaç

`loggen/` üreteçlerinin (İSPARK, İstanbulkart, Metro, Trafik/TKM) ürettiği korele loglar, kümedeki bir Pod'dan, gerçek zamanlı ve güncel zaman damgalarıyla OTel Collector'a (`otel-collector.observability.svc:4318`) aksın; Loki'de `service_name`, `service_namespace`, `kentops_team` etiketleriyle görünsün. Olaylar (incident) istenince, gizli doğru cevap (ground truth) log akışına sızmadan tetiklensin.

## 2. Karar: loggen Pod'da çalışır, yeni uygulama yazılmaz

| Seçenek | Artı | Eksi |
|---|---|---|
| **loggen'i Pod'a koy (seçildi)** | Menesay'ın veri, log kalıpları ve senaryoları tek kaynakta kalır; çiftlenme yok; yalnızca stdlib, imaj küçük; gerçek zamanlı mod 1 modüle (`follow.py`) sığdı | Üreteçler gün-bazlı simülasyondu; dakika dakika üretecek biçimde (`run_iter`) bölündü |
| Yeni küçük üreteç uygulaması | Sıfırdan temiz tasarım | Log kalıplarını ve ground truth'u yeniden yazmak gerekir, iki gerçek kaynak, Menesay'ın işi çöpe gider |

Gerekçe: loggen zaten deterministik, senaryolu ve etiketli; eksik olan yalnızca (a) duvar saatiyle yayın, (b) sözleşme alanları, (c) tetikleme. Üçü de mevcut koda ince bir katman olarak eklendi. Dosya modu çıktısı bayt bayt aynı kalır (tam gün sha256 eşitliği doğrulandı), `samples/` tekrar üretilebilir.

## 3. Adlandırma (kullanıcı kararı: loggen adları kaynak doğrudur)

loggen'in `service.name` ve `service.namespace` değerleri DEĞİŞTİRİLMEZ. `kentops.team` vb. EK özniteliktir. Eşleme `loggen/common.py` içindeki `TEAMS` sözlüğündedir ve `contracts/topology.yaml` v1'e yansıtıldı.

| service.name (loggen) | service.namespace | kentops.team | service_type | topology.yaml girdisi |
|---|---|---|---|---|
| ispark-mobile-bff | ispark | ispark | api | evet |
| ispark-park-service | ispark | ispark | api | evet |
| ispark-payment-service | ispark | ispark | api | evet |
| ispark-occupancy-sync | ispark | ispark | worker | evet |
| ispark-postgres | ispark | ispark | db | evet |
| ispark-cicd | ispark | ispark | worker | evet |
| istanbulkart-mobile-api | istanbulkart | istanbulkart | api | evet |
| istanbulkart-qr-service | istanbulkart | istanbulkart | api | evet |
| istanbulkart-wallet-service | istanbulkart | istanbulkart | api | evet |
| istanbulkart-topup-service | istanbulkart | istanbulkart | api | evet |
| istanbulkart-redis / -postgres | istanbulkart | istanbulkart | db | evet |
| istanbulkart-settlement-job / -reconcile-job | istanbulkart | istanbulkart | worker | evet |
| istanbulkart-cicd | istanbulkart | istanbulkart | worker | evet |
| metro-mobile-api, -timetable-service, -status-service | metro-digital | metro | api | evet |
| metro-push-service, -equipment-sync, -cicd | metro-digital | metro | worker | evet |
| metro-postgres / -redis | metro-digital | metro | db | evet |
| tkm-webapi | tkm | traffic | api | evet |
| tkm-index-calculator, -probe-ingest, -netmon | tkm | traffic | worker | evet |
| tkm-signal-gw | tkm | traffic | gateway | evet |
| tkm-postgres | tkm | traffic | db | evet |

Takım adları loggen uygulama adlarıdır (`ispark`, `istanbulkart`, `metro`, `traffic`, `environment`); `contracts/topology.yaml` `teams` ile aynıdır. Ödeme servisleri artık ayrı bir `odeme` ekibine değil, kendi uygulamasının ekibine aittir (banka geçidi B olayı iki uygulamanın ekibini ayrı ayrı etkiler).

## 4. Öznitelik değişiklikleri

- Resource: `kentops.team`, `kentops.service_type`, `kentops.synthetic=true`, `deployment.environment=demo` (`--environment` / `LOGGEN_ENVIRONMENT`). `k8s.*` alanları kurgusal kalır.
- Log: `event.name` (kural tablosu `EVENT_RULES`: `db.pool.exhausted`, `payment.gateway.timeout`, `redis.oom`, ...; kural yoksa WARN+ için `app.error.<error.type>`), `kentops.request_id` (= `req-` + trace id'nin ilk 16 hanesi; yalnızca iz taşıyan kayıtlarda).
- Önem: `severityText`/`severityNumber` her kayıtta dolu (DEBUG..FATAL). Loki `detected_level` değerinin biçimi canlı testle doğrulandı (test dokümanı).
- Zenginleştirme üretimden sonra uygulanır; Rng akışı etkilenmez. Varsayılan `--contract-attrs auto`: OTLP ve follow'da açık, dosya çıktısında kapalı.
- Bulunan hatalar: `urllib` NameError (İSPARK OTLP) giderildi; iki üreteç de `common.send_otlp` kullanır; HTTP hata gövdesi okunur; gönderim zaman sırasına göre en çok 30 sn'lik dilimlerle yapılır ("entry too far behind" önlenir).

## 5. Çalışma kipleri

| Kip | Komut | Not |
|---|---|---|
| Dosya (eski, değişmedi) | `python generate_ispark.py --out out/` | seed ile birebir tekrarlanır |
| Tek seferlik OTLP | `--sink otlp [--shift-to-now] [--from HH:MM --to HH:MM]` | gün (veya pencere) sonu "şimdi"ye kaydırılır |
| Gerçek zamanlı | `--follow` | bugünün (Europe/Istanbul) günü duvar saatiyle; gün bitince sonrakine geçer; zaman damgası gerçektir, kaydırma gerekmez |

Follow ayrıntısı: sim dakika dakika üretilir, kayıtlar kendi zaman damgasına gelince 1 sn'de bir toplu (en çok 500 kayıt) OTLP/HTTP ile gider; Collector yokken 1-30 sn üstel geri çekilme, bellek sınırı 50 bin kayıt (taşan en eski kayıtlar atılır, sayılır); SIGTERM'de kalan boşaltılır (10 sn). Başlangıçta bugünün şimdiye kadarki kısmı sessizce sarılır (yeniden başlatmada geçmiş tekrar gönderilmez). Varsayılan: temiz taban çizgisi (senaryosuz); `--scheduled-scenarios` sabit saatli eski senaryoyu çalıştırır.

## 6. Kubernetes tasarımı (`infra/platform/loggen/`)

- Namespace `demo-city`; tek Deployment `loggen`, tek Pod, dört container (aynı imaj `kentops/loggen:dev`, `imagePullPolicy: IfNotPresent`): `ispark`, `istanbulkart`, `metro`, `traffic`. Neden tek Pod: ortak NetworkPolicy, tek emptyDir, küçük kaynak; üreteçler bağımsız süreçtir (biri çökerse yalnızca o container yeniden başlar).
- `ConfigMap loggen-config`: `OTEL_EXPORTER_OTLP_ENDPOINT=http://otel-collector.observability.svc:4318`, `LOGGEN_ENVIRONMENT=demo`, `LOGGEN_PEAK_RPS=0.5`.
- Kaynak: container başına istek 20m CPU / 64Mi, sınır 250m / 192Mi. Non-root (10001), salt okunur kök dosya sistemi, tüm capability'ler düşük.
- NetworkPolicy: `default-deny-all` + `allow-dns` zaten var. `loggen-egress`: yalnızca `observability` içindeki Collector Pod'ları, TCP 4318. `loggen-ingress`: 8081-8083 yalnızca `kentops`, `kentops-ai` namespace'lerinden ve `kentops.io/role=smoke` Pod'larından.
- `Service loggen-control` (ClusterIP; Ingress yok). Pod'da `enableServiceLinks: false` (Service ortam değişkenleri ayarları ezmesin).
- Betik: `infra/scripts/steps/60-loggen.ps1` (docker build + `kubectl apply -k` + rollout bekleme). Yalnızca `loggen*` kaynaklarına dokunur.

## 7. Olay tetikleme ve ground truth

Kontrol API'si (her üreteçte, kendi portunda: 8081 ispark, 8082 istanbulkart, 8083 metro, 8084 traffic; yalnızca küme içi):

```
GET  /scenarios                       senaryolar ve durum (idle|active)
POST /scenarios/{id}/start?duration_min=..   (A, B | D, B | F, G | H, I)
POST /scenarios/{id}/stop
```
Başlatma, simüle saatin o anki dakikasından itibaren senaryoyu yürütür (yaklaşık en çok 1 dk gecikme); olayın canlı akıştaki görünümü dosya moduyla aynı kalıplardır (deploy, havuz dolması, banka zaman aşımı, devre kesici, Redis OOM...). `stop` erken çözümü simüle eder (rollback / banka toparlanması); rollback ve mutabakat olayları zamanı gelince üretilir (önceden değil).

Ground truth log akışına GİRMEZ ve HTTP ile OKUNAMAZ. Her `start` / `stop`, o çalıştırmanın altın etiketini (kök neden, kanıt, gerçek başlangıç/bitiş, `run_id`, senaryo parametreleri) yalnızca Pod'daki `/var/run/loggen/<uygulama>.jsonl` dosyasına (emptyDir) yazar. Değerlendirici `kubectl exec deploy/loggen -c <uygulama> -- cat /var/run/loggen/<uygulama>.jsonl` ile okur. `GET /labels` BİLEREK yoktur: bu kümede NetworkPolicy uygulanmıyor, kontrol portuna erişen her Pod (ajanlar dahil) okuyabilirdi. `GET /scenarios` ve start/stop yanıtları yalnızca nötr kimlik, durum, zamanlama ve `duration_min` döndürür; kök neden, kanıt veya ipucu veren parametre (sızıntı olasılığı, Redis dolum süresi) yanıtta yer almaz. Ajanlar yalnızca Loki/Prometheus/Grafana sorgular; etiketler Loki'ye hiç gönderilmez, dolayısıyla sorgularda 'dışlama filtresi' de gerekmez. NetworkPolicy `loggen-ingress` yine de kontrol portlarını yalnızca `kentops` namespace'ine (BFF/chaos tetikleyicisi) ve `kentops.io/role=smoke` Pod'larına açar; `kentops-ai` yoktur. Not: Pod yeniden başlarsa emptyDir silinir; uzun değerlendirmelerde etiketleri hemen kopyalayın.

## 8. Test planı

- Birim (`loggen/tests`, CI): dosya modu sha256 sabitliği, adlandırma, öznitelik varlığı, OTLP gövde biçimi, sahte saatle follow zaman damgası/gün dönüşü/senaryo/etiket gizliliği, HTTP kontrol API'si, Sender geri çekilme/kapanış, `--sink otlp` regresyonu.
- Küme: `docs/research/loggen-in-cluster-test.md` (Loki'de 3 etiketli gerçek zamanlı akış, incident tetikleme).
- `ruff check loggen` temiz; CI `python` işine eklendi.

## 9. Riskler

- Senaryo A (bağlantı sızıntısı) gece düşük yükte havuzu dolduramayabilir (yük profili trafik indeksidir); `leak_p` ve `--peak-rps` ile ayarlanır.
- Gün dönüşünde (00:00) etkin senaryo kesilir (yeni gün yeni simülasyondur).
- Metro G ve Trafik H/I olayları başlangıçta planlandığı için `stop` ile erken durdurulamaz (409); süre `duration_min` ile verilir. A, D, F ve B `stop` destekler.
- Loki'nin eski kayıt reddi: follow gerçek zamanlı olduğu için etkilenmez; tek seferlik gönderimde `--shift-to-now` gerekir.
- Tek Pod: Pod silinirse etiket dosyaları ve çalışan senaryolar kaybolur.
- Demo hacmi: 4 üreteç x 0.5 rps tepe, yaklaşık 4-6 log satırı/istek; Loki yükü küçük ama sürekli (retention için `loki.yaml` bakın).

## 10. Menesay için kalanlar

- `TEAMS` ekip atamalarını ve `EVENT_RULES` isimlerini gözden geçir.
- Başka uygulama (Beyaz Masa, su, İstanbul Senin) eklenirse `common.TEAMS`, `SCENARIOS`, `scenarios()/start_scenario()/stop_scenario()/scenario_labels()` ve `run_iter()` sözleşmesini uygula (bkz. `generate_ispark.py`).
- `README.md` bu PR'da güncellendi; kendi akışına uyuyor mu bak.
- Paylaşılan bileşen önerisi (yapılmadı): Collector OTLP alıcılarının `0.0.0.0` dinlemesi (port-forward ile yerel test için), Loki `detected_level` biçimi için test dokümanındaki bulguya bakın.
