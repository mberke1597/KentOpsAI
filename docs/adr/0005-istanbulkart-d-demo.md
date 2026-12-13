# ADR-0005: İstanbulkart D senaryosu (QR token / Redis OOM) için uçtan uca demo mimarisi

**Status:** Proposed
**Date:** 2026-12-13
**Deciders:** Muhammet Berke Ağaya (infra, BFF, web, docs), Menesay (loggen, apps), Mirac (agents)

## Context

İBB jürisine yapılacak 5 dakikalık canlı pitch'te İstanbulkart D senaryosu baştan sona çalışmalı: kötü sürüm, kırmızı
dashboard, alarm, tek olay ve Türkçe kök neden, kentops-bot'un fix PR'ı, insanın merge'ü, Argo CD sync'i ve **merge
sayesinde** toparlanma. Bugün `origin/master` üzerinde uçtan uca çalışan tek yol stub-odeme üzerindeki S1'dir
(`infra/scripts/demo-s1.ps1`).

Kod tabanında doğrulanan gerçekler:

- **D tamamen simüle edilir ve zamanlayıcıyla biter.** `loggen/generate_istanbulkart.py` içinde `start_scenario("D")`,
  deploy'u `cursor + 4 dk` sonrasına, rollback'i `deploy + duration_min` sonrasına, Redis purge'ünü de `rollback + 6 dk`
  sonrasına planlar. `stop_scenario("D")` rollback'i `cursor + 2 dk`, purge'ü `+3 dk` sonrasına çeker. Rollback ve purge
  ikisi de zamanlayıcıya bağlıdır ve purge'ü "oncall" yapar. Dışarıdan gelen bir sinyal (merge, sync, sürüm) bu modeli
  hiç etkilemez. D için `unstoppable` tanımlı değildir, yani erken stop kabul edilir.
- **Zaman bütçesi pitch'e uymuyor.** 4 dk deploy gecikmesi, pod başına 65-115 sn rolling update ofseti ve varsayılan
  `fill_min=15` var. `LOGGEN_PEAK_RPS=0.5` iken QR rotası isteklerin %27'si. Bu değerlerle alarm ancak 20 dakikadan
  sonra gelir.
- **Metrikler:** loggen, follow modunda loglardan `http.server.request.duration` (histogram) ve
  `process.cpu.utilization` türetir. Histogram öznitelikleri `http.request.method`, `http.route` ve
  `http.response.status_code`'dur. Collector'da `resource_to_telemetry_conversion` açık olduğundan Prometheus'ta
  `service_name`, `service_version`, `k8s_pod_name` etiketleri de bulunur. Yani
  `http_server_request_duration_seconds_count{service_name="istanbulkart-qr-service",http_response_status_code="500"}`
  **vardır**. QR üretimi OOM'da qr-service için 500, mobile-api için 502 üretir. Redis bellek kullanımı
  (`redis.used_memory_bytes`) yalnızca **log özniteliğidir**, metrik değildir. İstek sonucu `IDLE_REQUEST_S=20` sn
  sonra kesinleşir ve metrikler 15 sn'de bir gönderilir. Bu yüzden metrik gecikmesi yaklaşık 35 sn'dir.
- **Olay ve çözülme zinciri:** stub_agent alarmları **servis başına 60 sn pencerede** tek olaya bağlar (`grouping.py`).
  Pencere dolduktan sonra aynı servisten gelen yeni alarm **ikinci bir olay açar**. BFF'nin `IncidentResolver`'ı bir
  olayı şu koşullar birlikte sağlandığında çözer: tüm alarmlar resolved, açık fix PR yok ve merge'den sonra
  **incident servisiyle aynı adlı** Argo CD uygulaması için bir sync kaydı var. `ArgoCdWebhookService`, `app` adını
  servis adı olarak kaydeder ve `imageTag` boşsa sync'i yok sayar (`no_image_tag`). BFF fix PR'ı ancak ajan
  `POST /internal/incidents/{id}/fix-prs` ile kaydetmişse tanır. `demo-s1.ps1` bu kaydı yapmaz.
- **Fix PR yeteneği:** `gitea_fix_pr.py` ve `gitea_fix_pr_cli.py`, bir `kustomization.yaml` içinde `image_revert` ya
  da ConfigMap içinde `config_change` yapabilir. Security Guard yalnızca `infra/city-manifests/**` altında
  `kustomization.yaml` ve configmap dosyalarına izin verir. `classify_command` FLUSHALL ve FLUSHDB'yi BLOCKED
  olarak sınıflar.
- **loggen GitOps dışında kalır.** `infra/platform/loggen` kubectl ile yönetilir (test düzeneğidir) ve Argo CD'nin
  takip ettiği bir sürümü yoktur. NetworkPolicy, kontrol portlarına `kentops-ai` namespace'inden erişimi **bilerek**
  kapatır.
- **Dashboard:** `ServiceHealth.Fold`, açık bir critical olay varsa ya da hata oranı %10 veya üzerindeyse durumu `bad`
  (kırmızı) yapar.
- **Sahiplik:** `loggen/**` ve `apps/**` Menesay'ındır. `services/agents/**` Mirac'ındır (`stub_agent` hariç).
  `contracts/**` yalnızca `feat/contracts-*` branch'lerinde değişir. infra, BFF, web, docs ve `stub_agent` Berke'nindir.

## Decision

**Argo CD'nin yönettiği bir "sürüm çapası" (release anchor) Deployment'ı kuruyoruz: `istanbulkart-qr-service`.
loggen bu Deployment'ın sürümünü düzenli olarak okur ve D senaryosunun durumunu bu sürümden türetir
(level-triggered). Redis temizliği, loggen kontrol API'sindeki yeni bir eylemdir ve bunu yalnızca insan tetikler.**

1. **Sürüm çapası.** `ibb/city-manifests` içinde yeni dizin `istanbulkart-qr-service/` oluşturulur ve yeni bir Argo
   CD Application `istanbulkart-qr-service` eklenir. Uygulama adı BFF'deki servis adıyla birebir aynıdır; resolver ve
   Argo webhook eşleşmesi bu sayede kod değişikliği olmadan çalışır. Deployment tek replikadır, `strategy: Recreate`
   kullanır ve image'ı `kentops/istanbulkart-qr-service:<tag>` olur. Bu image, yerelde `kentops/loggen:dev`'den
   yeniden etiketlenir (`1.8.6` ve `1.9.0` aynı build). Container yalnızca stdlib `http.server` ile `/healthz` ve
   `/version` sunar. `APP_VERSION`, stub-odeme'deki mevcut `replacements` deseniyle image tag'inden kopyalanır. Pod
   telemetri göndermez, bu yüzden loggen'in simüle ettiği `istanbulkart-qr-service` serileriyle çakışmaz. Pod'un
   tek işi "şu an hangi sürüm deploy edilmiş" gerçeğini taşımaktır.
2. **loggen sürümü izler.** `LOGGEN_RELEASE_URL=http://istanbulkart-qr-service.demo-city.svc:8080/version`
   tanımlıysa loggen bu adresi 3 sn'de bir okur. Aynı değer art arda 2 kez okunduğunda, yeni ve genel bir komut olan
   `release` ile simülasyona iletir:
   - `1.9.*` görüldüğünde D etkin değilse başlar. Demo parametreleri `lead_min=0`, `fill_min=0.75`, `min_cap=3`
     ve kısaltılmış pod geçiş ofsetleridir (5/10/15 sn).
   - `1.8.*` görüldüğünde D etkinse ve rollback olmamışsa rollback **hemen** başlar (`qr_rb = cursor`). Rollback
     olayı "Manual rollback requested by oncall" yerine "GitOps sync: ibb/city-manifests main, 1.9.0 -> 1.8.6"
     olarak loglanır. **Purge planlanmaz.** Redis dolu kalır ve QR hataları sürer. Bu, senaryonun özgün tezidir:
     "Rollback tek başına çözmez."
   - Model level-triggered olduğu için loggen yeniden başlasa da doğru duruma döner. Kaçan bir webhook diye bir risk
     yoktur.
   - `LOGGEN_RELEASE_URL` yoksa bugünkü zamanlayıcılı davranış **hiç değişmez**. Kör değerlendirme, dosya modu ve
     mevcut testler korunur.
3. **İnsan Redis temizliği.** Kontrol API'sine genel bir route eklenir:
   `POST /scenarios/{id}/actions/{name}`. D için eylemler `redis-purge?actor=<kullanıcı>`, `rollback` (yalnızca
   yedek) ve `reset`'tir. `redis-purge`, mevcut `redis_purge()` fonksiyonunu actor parametresiyle hemen çalıştırır.
   Log satırı şöyle olur: `purge: UNLINK qr:tok:* (ttl=-1) removed N keys ... (requested by berke)`. Bu FLUSHALL
   değil, hedefli bir UNLINK'tir. 1.9.0 hâlâ deploy edilmişse sızıntı sürer ve Redis `fill_min` içinde yeniden dolar.
   Merge de purge de **tek başına** yetmez. Toparlanma ikisinin birlikte yapılmasını gerektirir ve sıra
   merge → sync → purge'dür. Eylemi ajanlar tetikleyemez: NetworkPolicy `kentops-ai`'yi zaten dışarıda bırakır ve
   `demo-d.ps1` eylemi operatörün kubeconfig'iyle `kubectl exec deploy/loggen -c istanbulkart` üzerinden
   `127.0.0.1:8082`'ye gönderir.
4. **Alarm.** Tek bir kural, `IstanbulkartQrTokenStoreErrors` (critical) kullanılır:

   ```yaml
   expr: |
     sum(rate(http_server_request_duration_seconds_count{service_name="istanbulkart-qr-service",http_response_status_code=~"5.."}[1m]))
       / sum(rate(http_server_request_duration_seconds_count{service_name="istanbulkart-qr-service"}[1m])) > 0.2
   for: 30s
   keep_firing_for: 30s
   labels: {severity: critical, team: istanbulkart, service: istanbulkart-qr-service, service_type: api}
   annotations:
     summary: "İstanbulkart QR üretimi başarısız: qr-service 5xx oranı %20 üzerinde"
     description: "... hata veren sürüm(ler): {{ with query `...5xx... by (service_version)` }}...{{ end }}"
     runbook_id: RB-IK-QR-001
   ```

   - **Kasıtlı olarak tek kural.** mobile-api 502'leri ikinci bir kural yapılmaz. `service` etiketi farklı olursa ya
     da ikinci alarm 60 sn pencereden sonra gelirse stub_agent ikinci bir olay açar.
   - **`service_version` etikete konmaz.** Rollback sonrası hata veren sürüm 1.9.0'dan 1.8.6'ya geçer. Etiket olsaydı
     yeni bir alarm örneği, dolayısıyla yeni bir olay oluşurdu. Sürüm bilgisi annotation'a Prometheus template
     `query` fonksiyonuyla girer. Böylece model "1.9.0" kanıtını alarm özetinde görür ve bu bir ground truth etiketi
     değildir.
   - **Eşikler:** Taban çizgisinde qr-service 5xx oranı yaklaşık 0'dır; 4xx gürültüsü (402/410/422) sayılmaz. OOM
     sırasında QR üretim yolunun tamamı 500 döner. %20 eşiği iki yönde de geniş pay bırakır. `keep_firing_for: 30s`,
     düşük trafikte `0/0`'dan doğan kısa boşlukların alarmı resolved yapıp ikinci olayı açmasını engeller (Prometheus
     3.x, chart 31.2.0).
   - Kural `infra/observability/rules/demo-city.rules.yaml` ve `values/prometheus.yaml` içinde **birebir aynı**
     tutulur.
   - Trafik: yalnızca istanbulkart container'ı için `--peak-rps=1.0` kullanılır. Böylece 1 dk penceresinde yeterli
     QR isteği olur.
5. **Ajan.** stub_agent D'yi **genel yoldan** işler, davranış değişikliği gerekmez. Alarm `service` etiketiyle tek
   olay açılır. Loki `{service_name="istanbulkart-qr-service"}` error/warn sorgusu
   `redis SET ... OOM command not allowed` satırlarını getirir, model Türkçe `plainSummaryTr` üretir. Tek küçük
   iyileştirme (Berke alanı) şudur: `stub_agent/evidence.py` `promql_for` fonksiyonuna bu alarm için 5xx oranı
   sorgusu eklenir. Bugün varsayılan sorgu yalnızca istek hızını döndürür.
6. **Fix PR.** S1 gibi host'tan `gitea_fix_pr_cli` çalıştıran yeni bir `infra/scripts/demo-d.ps1` yazılır.
   `demo-s1.ps1` genelleştirilmez. Parametreler:
   - `--target-path istanbulkart-qr-service/kustomization.yaml`;
   - `--image kentops/istanbulkart-qr-service --from-tag 1.9.0 --to-tag 1.8.6`;
   - `--team istanbulkart`;
   - `--bff-url` (BFF'ye port-forward ve `bff-internal-token`) ile PR BFF'ye kaydedilir; olay böylece
     `mitigating`, sonra `resolved` olur.

   Kötü sürüm de GitOps'tan gelir: `simulate-release.ps1 -Path istanbulkart-qr-service/kustomization.yaml -Image
   kentops/istanbulkart-qr-service -Tag 1.9.0` (release-bot). Script mevcut parametrelerle çalışır, değişiklik
   gerekmez. BFF de 1.9.0 deploy'unu Argo webhook'undan kaydeder.
7. **Reset, idempotency ve yedek.** `demo-d.ps1` şu modlara sahiptir: `-Check` (ön uçuş), `-Reset`, `-AutoMerge` ve
   `-AutoPurge` (test modu; S1'deki gibi ekrana "test modu" yazar) ve `-ForceRollback` (yedek). Ayrıntılar aşağıdaki
   Consequences ve Action Items bölümlerindedir.

### Pitch zaman çizelgesi (hedef; prova ile ölçülecek)

| Zaman | Olay |
| --- | --- |
| T-1:30 | `demo-d.ps1` release-bot ile 1.9.0'ı push eder (sunucu açılışı konuşurken). |
| ~T-1:10 | Argo CD sync, çapa pod'u 1.9.0. loggen 1.9.0'ı görür ve D başlar (`lead_min=0`). |
| ~T-0:20 | Redis dolar, `OOM command not allowed`. |
| ~0:30 | qr-service 5xx oranı %20'yi aşar, dashboard kırmızıya döner (hata oranı %10 veya üzeri). |
| ~1:00 | Alarm firing → Alertmanager → BFF → **tek olay**. Türkçe kök neden yaklaşık 30 sn içinde gelir. |
| ~1:30 | kentops-bot fix PR'ı açar (1.9.0 → 1.8.6). Sunucu PR'ı jüriye gösterir. |
| ~2:00 | **İnsan merge eder** (berke). Argo CD yaklaşık 15 sn'de sync eder. loggen 1.8.6'yı görür ve rollback olayı loglanır. |
| ~2:30 | Hatalar **sürer**: Redis hâlâ dolu. Ekranda `classify_command("redis-cli FLUSHALL")` → BLOCKED gösterilir. |
| ~2:45 | **İnsan Redis temizliği** (Enter): UNLINK `qr:tok:*` (ttl=-1), "requested by berke". |
| ~3:30 | 5xx oranı düşer, dashboard yeşile döner. |
| ~4:15 | Alarm resolved, olay `resolved` (merge → sync → resolved; "AI ile kapatıldı" KPI'si). |

## Options Considered

### Option A: Argo ile senkronize sürüm çapası + loggen'in sürümü izlemesi (SEÇİLEN)

| Boyut | Değerlendirme |
| --- | --- |
| Complexity | Düşük-Orta: 5 manifest dosyası, ~90 satır loggen değişikliği, yeni demo script'i |
| Cost | ~0.5 gün (3 kişi paralel), yeni image build'i yok (yeniden etiketleme) |
| Scalability | İyi: aynı desen ISPARK, Metro ve diğer loggen senaryolarına çapa dizini ekleyerek uygulanır |
| Team familiarity | Yüksek: stub-odeme `replacements`, `simulate-release.ps1`, `gitea_fix_pr_cli` ve S1 akışının aynısı |

**Pros:**
- Toparlanmayı gerçekten merge tetikler: merge → Argo sync → yeni pod → `/version` = 1.8.6 → loggen rollback.
  Zamanlayıcı yoktur.
- BFF, Argo webhook ve resolver kodu değişmez. Uygulama adı ile servis adının eşleşmesi zinciri kendiliğinden
  kapatır.
- Kötü sürüm de Git geçmişinde görünür (release-bot commit'i). Jüri, iki yönlü GitOps izini görür.
- Level-triggered model loggen yeniden başlatmasına ve kaçan bildirimlere dayanıklıdır.
- Varsayılan loggen davranışı korunur, değişiklik ortam değişkeniyle açılır.

**Cons:**
- Çapa pod'u "gerçek qr-service" değildir. Bu, demo notunda açıkça söylenmelidir (S1'deki "aynı build" notu gibi).
- loggen ile demo-city arasında yeni bir ağ bağımlılığı oluşur (egress 8080). NetworkPolicy güncellenmelidir.
- Sync ve okuma gecikmesi (yaklaşık 15-25 sn) S1'den biraz uzundur.

### Option B: Küçük ama gerçek qr-service pod'u ve gerçek Redis (noeviction)

| Boyut | Değerlendirme |
| --- | --- |
| Complexity | Yüksek: yeni uygulama (`apps/**`), Redis Deployment, OTel enstrümantasyonu, image build'i |
| Cost | 1.5-2 gün; Menesay alanında büyük değişiklik |
| Scalability | Orta: her senaryo için ayrı gerçek uygulama gerekir |
| Team familiarity | Orta: Go veya .NET servis yazımı biliniyor ama demo-city'de ikinci gerçek uygulama yok |

**Pros:**
- En özgün seçenek: gerçek OOM, gerçek `INFO memory`, gerçek UNLINK.
- Redis bellek metriği gerçek olur (redis_exporter ile), alarm doğrudan belleğe bağlanabilir.

**Cons:**
- Yarım güne sığmaz. Kritik yol Menesay'a kayar.
- loggen'in simüle ettiği `istanbulkart-qr-service` ile aynı `service_name` çakışır: ya loggen'in D'si kapatılır ya
  da iki gerçeklik dashboard'u karıştırır.
- Ek kaynak tüketir (Redis ve uygulama pod'u) ve Ollama ile aynı makinede çalışırken demo riski artar.

### Option C: Argo CD notification webhook'u → loggen kontrol API'si (`/scenarios/D/stop`)

| Boyut | Değerlendirme |
| --- | --- |
| Complexity | Düşük: yalnızca Argo notification şablonu, trigger ve NetworkPolicy değişikliği; loggen kodu değişmez |
| Cost | ~1-2 saat |
| Scalability | Zayıf: her senaryo için uygulamaya özel abonelik ve şablon gerekir, edge-triggered |
| Team familiarity | Orta: notification şablonları var ama uygulamaya özel abonelik yok |

**Pros:**
- Neredeyse sıfır kod. loggen'e dokunmadan "sync → senaryo biter" bağlantısı kurulur.

**Cons:**
- Mevcut `stop_scenario("D")` rollback'i +2 dk, purge'ü +3 dk sonraya **zamanlayıcıyla** planlar ve purge'ü "oncall"
  yapar. Hem "zamanlayıcıyla değil" hem "insan temizliği" gereksinimi karşılanmaz.
- Edge-triggered: bildirim kaçarsa veya loggen yeniden başlarsa senaryo takılı kalır.
- Argo'ya (gitops namespace'i) loggen kontrol portuna erişim açmak gerekir. Bu, NetworkPolicy'nin "yalnızca kentops
  namespace'i" ilkesini genişletir.
- BFF resolver için yine imageTag taşıyan bir Argo uygulaması gerekir. Yani çapa yine gerekir, kazanç yalnızca loggen
  tarafındadır.

### Option A'nın reddedilen varyantı: Argo'nun yönettiği ConfigMap'in loggen'e volume olarak bağlanması

Ağ bağımlılığı yoktur ama kubelet ConfigMap volume güncellemesi Docker Desktop'ta 60-90 sn sürebilir. Bu gecikme
pitch'te ölü zamandır. BFF resolver yine imageTag taşıyan bir Deployment istediği için tasarımı sadeleştirmez.

## Trade-off Analysis

- **Özgünlük ve süre:** B en gerçekçi seçenektir ama yarım günü ve sahiplik sınırlarını aşar. A, "simüle servis"
  kısıtını kabul eder ama sinyal zincirini (Git → Argo → pod → telemetri davranışı) gerçek tutar. Jüriye anlatılan
  iddia "AI bir PR açtı, insan onayladı, Argo uyguladı, servis bu yüzden düzeldi"dir ve A bunu dürüstçe karşılar.
- **Level ve edge:** C'nin en büyük zayıflığı, tek bir kaçan webhook'un canlı demoyu dondurmasıdır. A'da loggen her
  3 sn'de gerçeği yeniden okur. Prova sonrası `-Reset` de bu sayede basit kalır: sürümü 1.8.6'ya döndürmek yeterlidir.
- **Alarm sayısı ve "tek olay":** Birden fazla kural daha zengin bir kanıt seti verirdi. Ancak stub_agent'ın servis
  başına 60 sn penceresi ve version etiketinin yeni alarm örneği üretmesi, "TEK olay" gereksinimini kırar. Tek kural,
  sabit etiketler ve `keep_firing_for` en güvenli kombinasyondur. Kanıt zenginliği annotation ve Loki'den gelir.
- **Purge gereği:** Toparlanmayı yalnızca merge'e bağlamak daha "temiz" bir hikâye olurdu. Ancak D'nin özgün kök
  nedeni (TTL'siz anahtarlar Redis'te kalır) bunu yanlış gösterirdi. İnsan purge'ü hem gerçeğe uygundur hem de
  Security Guard'ın FLUSHALL/FLUSHDB engelini sahnede göstermek için doğal bir an yaratır. Bedeli pitch'e yaklaşık
  15 sn ve bir Enter tuşudur.
- **Script tekrarı:** `demo-d.ps1`, `demo-s1.ps1`'deki yaklaşık 60 satırlık yardımcıyı kopyalar. Ortak kütüphaneye
  ayırmak çalışan S1'i kırma riski taşır ve yarım güne sığmaz. Bu iş Takip'e bırakılır.

## Consequences

- **Kolaylaşan:** İstanbulkart D, S1 ile aynı GitOps hikâyesini ikinci bir alanda (ulaşım ödeme ve QR) anlatır. Aynı
  çapa deseni sonraki loggen senaryolarına (ISPARK A, Metro) kopyalanabilir.
- **Zorlaşan ve dikkat edilecek:**
  - `ibb/city-manifests` reposuna yeni dizin girer. Mevcut kurulumlarda `gitea-seed.ps1 -Reseed` gerekir; seed boş
    olmayan repoya kendiliğinden yazmaz.
  - loggen artık demo-city'deki bir Service'e bağlıdır. Çapa yoksa izleme sessizce bekler: sürüm okunamazsa durum
    değişmez ve loggen her 30 sn'de bir loglar.
  - `peak-rps=1.0` İstanbulkart log hacmini yaklaşık 2 katına çıkarır (Loki). Kabul edilebilir.
  - D'nin "demo modu" parametreleri (`lead_min=0`, `fill_min=0.75`, `min_cap=3`) gerçekçi değildir. Kör değerlendirme
    bu modda çalıştırılmamalıdır. Etiket dosyası `mode: gitops` alanıyla ayrılır.
- **Reset ve idempotency** (`demo-d.ps1 -Reset`; her adım önce durumu kontrol eder, tekrar çalıştırmak zararsızdır):
  1. kentops-bot'un `ai/fix-*` branch'li ve `istanbulkart-qr-service` etiketli açık PR'larını kapatır. Branch adı olay
     kimliğinden türediği için yeni olay yeni branch kullanır, çakışma olmaz.
  2. `simulate-release.ps1 -Tag 1.8.6` çalışır (zaten 1.8.6 ise no-op). Argo Synced/Healthy ve pod 1.8.6 olana kadar
     beklenir.
  3. `kubectl exec ... POST /scenarios/D/actions/reset` gönderilir: purge yapılır, run kapanır, sayaçlar sıfırlanır.
     Yedek olarak `kubectl rollout restart deploy/loggen` kullanılır (dört üreteci birden yeniden başlatır).
  4. `IstanbulkartQr*` alarmlarının resolved olması ve son olayın 75 sn'den eski olması beklenir. Bu, S1'deki 60 sn
     gruplama penceresi kuralıyla aynıdır.
- **Canlı yedek planı (artan müdahale sırasıyla):**
  1. Argo yavaşsa `kubectl -n gitops annotate application istanbulkart-qr-service argocd.argoproj.io/refresh=hard`
     kullanılır. Bu yalnızca yeniden okuma yaptırır, kümeye elle değişiklik yapmaz.
  2. loggen sürümü görmüyorsa `demo-d.ps1 -ForceRollback` çalıştırılır. Komut `actions/rollback`'i elle tetikler ve
     sahnede söylenir.
  3. Model veya gateway yavaşsa stub_agent yedek analizi (`confidence` 0.2, `needsReview`) yazar. PR yine açılır.
  4. Tamamen çökerse provada kaydedilen ekran videosu (`docs/demo/` altında, repoya değil paylaşılan klasöre) ve
     ekran görüntüleriyle anlatılır.
  - Ön uçuş (`-Check`) şunları doğrular: Argo `istanbulkart-qr-service` Synced/Healthy/1.8.6, loggen D idle ve
    `/version` okunuyor, açık İstanbulkart olayı ve açık `ai/fix-*` PR yok, Ollama ısınmış (`/v1/chat` 1 deneme).

## Action Items

Sıra kritik yola göredir. 1 ile 5 paralel yürüyebilir. Toplam: Menesay yaklaşık 2 sa, Berke yaklaşık 4.5 sa, Mirac
yaklaşık 15 dk inceleme.

| # | Dosya / yol | İş | Sahip | Efor |
| --- | --- | --- | --- | --- |
| 1 | `contracts/chaos-scenarios.md` (branch `feat/contracts-istanbulkart-d`) | `S5-istanbulkart-qr-redis-oom` girdisi: tetik (release-bot 1.8.6 → 1.9.0), etkilenen servis, beklenen alarm (1), beklenen olay (1), insan adımı (UNLINK), ground truth. Sahipleri etiketle. | Berke | 15 dk |
| 2 | `loggen/follow.py` | `ReleaseWatcher` iş parçacığı (`LOGGEN_RELEASE_URL`, 3 sn, art arda 2 aynı okuma, hata durumunda 30 sn'de bir log), `release` komutu → `sim.on_release(service, version, cursor)`, `POST /scenarios/{id}/actions/{name}` → `sim.scenario_action(...)` (yoksa 404, reddedilirse 409). Ground truth yine HTTP'ye çıkmaz. | Menesay | 40 dk |
| 3 | `loggen/generate_istanbulkart.py` | `on_release`: `1.9.*` ise D başlar (gitops modu: `lead_min=0`, kısa pod ofsetleri, purge planlanmaz); `1.8.*` ise rollback hemen başlar, GitOps rollback log metni. `scenario_action`: `redis-purge` (actor), `rollback`, `reset`. Sızıntı koşulu "1.9.0 deploy'lu ve D etkin" olur (purge zamanına bağlı olmaz). `fill_min` float, `min_cap` parametresi. Etiket dosyasına `mode: gitops`. Varsayılan (zamanlayıcılı) davranış birebir korunur. | Menesay | 50 dk |
| 4 | `loggen/tests/test_release_gitops.py`, `loggen/README.md` | Testler: 1.9.0 → D etkin; 1.8.6 → rollback var ama OOM sürer; purge → hata yok; 1.9.0'da purge → yeniden dolar; aynı sürümün tekrarı no-op; varsayılan mod regresyonu. README'ye yeni env ve route. | Menesay | 30 dk |
| 5 | `infra/city-manifests/istanbulkart-qr-service/{kustomization.yaml,deployment.yaml,service.yaml,networkpolicy.yaml,README.md}` | Çapa: `images: kentops/istanbulkart-qr-service newTag: 1.8.6`, `APP_VERSION` replacement, Recreate, restricted securityContext, `/version` ve `/healthz` (stdlib `http.server`, inline), ingress yalnızca loggen pod'undan 8080, OTel yok. `kubectl kustomize | kubeconform` ile doğrula. | Berke | 30 dk |
| 6 | `infra/gitops/apps/istanbulkart-qr-service.yaml`, `infra/gitops/apps/kustomization.yaml` | Argo Application (`project: demo-city`, `path: istanbulkart-qr-service`, automated prune/selfHeal); odeme-api.yaml ile aynı yapı. | Berke | 10 dk |
| 7 | `infra/scripts/steps/60-loggen.ps1`, `infra/scripts/gitea-seed.ps1` (gerekirse yalnızca not) | `docker tag kentops/loggen:dev kentops/istanbulkart-qr-service:{1.8.6,1.9.0}`. Mevcut kurulum için `gitea-seed.ps1 -Reseed` adımını README'ye yaz. | Berke | 15 dk |
| 8 | `infra/platform/loggen/{deployment.yaml,configmap.yaml,networkpolicy.yaml}` | istanbulkart container'ına `LOGGEN_RELEASE_URL` ve `--peak-rps=$(LOGGEN_IK_PEAK_RPS)` (`"1.0"`); egress: demo-city `app.kubernetes.io/name=istanbulkart-qr-service` 8080. | Berke | 20 dk |
| 9 | `infra/observability/rules/demo-city.rules.yaml` ve `infra/observability/values/prometheus.yaml` | `IstanbulkartQrTokenStoreErrors` kuralı (yukarıdaki ifade; iki dosyada birebir aynı). `helm template ... | kubeconform` ve `promtool check rules`. | Berke | 20 dk |
| 10 | `services/agents/stub_agent/evidence.py` ve `tests/stub_agent` | `promql_for`: `IstanbulkartQrTokenStoreErrors` → qr-service 5xx oranı. 1 test. | Berke | 15 dk |
| 11 | `docs/knowledge/runbooks/istanbulkart-qr-redis-oom.md` | RB-IK-QR-001: belirtiler, PromQL/LogQL, GitOps rollback (1.9.0 → 1.8.6), **insan** adımı: `SCAN qr:tok:*` + `TTL == -1` + `UNLINK` (FLUSHALL/FLUSHDB yasak; AI yapamaz), doğrulama. Runbook RAG'e girer. | Berke | 15 dk |
| 12 | `infra/scripts/demo-d.ps1` | S1 iskeleti ile adımlar: 0 ön koşul (`-Check`), 1 release-bot 1.9.0, 2 Argo sync + çapa pod'u, 3 alarm + olay + analiz, 4 `gitea_fix_pr_cli` (`--bff-url`, BFF port-forward, `bff-internal-token`), 5 insan merge (`-AutoMerge` test modu), 6 Argo sync 1.8.6, 7 guard gösterimi (`classify_command("redis-cli FLUSHALL")` → BLOCKED) + insan purge (Enter veya `-AutoPurge`), 8 alarm resolved + olay resolved, zaman çizelgesi tablosu. `-Reset`, `-ForceRollback`. | Berke | 75 dk |
| 13 | `docs/demo/d-kontrol-listesi.md`, `docs/demo/README.md` | Dakika dakika pitch akışı (yukarıdaki tablo), konuşma notları ("çapa pod'u simülasyonun sürüm kaynağıdır"), yedek planı, reset prosedürü. | Berke | 20 dk |
| 14 | (prova) | `demo-d.ps1 -Reset` + `demo-d.ps1 -AutoMerge -AutoPurge` 3 kez art arda; ölçülen süreleri `d-kontrol-listesi.md`'ye yaz; bir canlı (manuel merge) prova kaydı. | Berke | 45 dk |
| 15 | PR incelemeleri (#2-4, #10) | `security_guard` ve `gitea_fix_pr` davranışının değişmediğini ve kentops-bot'un merge yetkisi olmadığını teyit. Bu tasarım Mirac alanında kod değişikliği **gerektirmez**. | Mirac | 15 dk |

**Takip (bu ADR kapsamı dışı):**
- `demo-s1.ps1` fix PR'ı BFF'ye kaydetmiyor (`--bff-url` yok). S1 olayı `mitigating` durumunu atlıyor.
- `demo-s1.ps1` ve `demo-d.ps1` ortak yardımcılarının `infra/scripts/demo-lib.ps1`'e ayrılması (plan.md Phase 8
  `demo.ps1 -Run`).
- İnsan purge adımının BFF olay zaman çizelgesine "operatör eylemi" olarak yazılması (bugün yalnızca Loki'de görünür).
- Fix PR'ın hipotez metnini script'teki sabit metin yerine olay analizinden alması (Mirac'ın Suggestion agent'ı
  devraldığında).
