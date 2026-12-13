# Senaryo D kontrol listesi: kötü QR sürümü, AI düzeltme PR'ı, insan merge'i ve insan Redis temizliği

Akış: `release-bot` kötü sürümü (`istanbulkart-qr-service` 1.9.0) Gitea `ibb/city-manifests` `main`'e atar, Argo CD sync eder,
loggen sürümü okuyup QR hata sürecini başlatır, 5xx alarmı tek olay açar, KentOps AI Türkçe kök neden üretir, `kentops-bot` düzeltme PR'ı açar,
**insan** Gitea'da merge eder, Argo CD 1.8.6'ya döner. Hatalar Redis dolu kaldığı için sürer. Guard `FLUSHALL`'u BLOCKED gösterir,
**insan** hedefli `UNLINK` ile Redis'i temizler ve alarm kapanır.
Script: `infra/scripts/demo-d.ps1`. Süre: yaklaşık 5 dakika. Süreler provizyondur, prova ile kesinleşecek.

## Başlamadan önce (T-15 dk)

- [ ] Docker Desktop ve Kubernetes açık, `kubectl config current-context` = `docker-desktop`.
- [ ] `.\infra\scripts\doctor.ps1` hatasız.
- [ ] Pod'lar çalışıyor: `kubectl -n gitops get pods`, `kubectl -n demo-city get pods` (`istanbulkart-qr-service` ve loggen).
- [ ] Argo CD uygulaması `istanbulkart-qr-service` **Synced / Healthy / 1.8.6**: `kubectl -n gitops get application istanbulkart-qr-service`.
- [ ] Ön uçuş: `.\infra\scripts\demo-d.ps1 -Check` hatasız (Argo sürümü, loggen D durumu, açık olay ve açık `ai/fix-*` PR kontrolü).
- [ ] Ollama modeli ısıtıldı (ilk analiz yavaş olmasın): `.\infra\scripts\e2e-smoke.ps1` yeşil.
- [ ] Sağlıklı sürüm: `.\infra\scripts\demo-d.ps1 -Reset` (1.8.6'yı geri koyar, Redis temizliğini ve run'ı kapatır).
- [ ] Gitea'ya giriş: `http://gitea.localhost`, kullanıcı `berke`. Parola:
  `kubectl -n gitops get secret gitea-admin -o jsonpath='{.data.password}'` çıktısının base64 çözümü (README'de PowerShell komutu var). Parolayı ekranda göstermeyin.
- [ ] Argo CD: `http://argocd.localhost`, kullanıcı `admin`. Parola:
  `kubectl -n gitops get secret argocd-initial-admin-secret -o jsonpath='{.data.password}'` çıktısının base64 çözümü.
- [ ] Tarayıcı sekmeleri: KentOps operatör ekranı (`http://kentops.localhost`), Gitea `ibb/city-manifests` PR listesi, Argo CD `istanbulkart-qr-service`, Grafana (`http://grafana.localhost`).
- [ ] Bot yetkisi kanıtı hazır: `.\infra\scripts\gitea-protection-test.ps1` (bot `main`'e push edemez, merge edemez).
- [ ] Ekran kaydı başlatıldı (yedek; kayıt paylaşılan klasöre konur, repoya eklenmez).

## Çalıştırma

```powershell
.\infra\scripts\demo-d.ps1                          # PR'ı siz merge edersiniz, Redis temizliğini siz tetiklersiniz (gerçek demo)
.\infra\scripts\demo-d.ps1 -AutoMerge -AutoPurge    # test modu: otomatik merge ve temizlik (ekrana "test modu" yazılır)
.\infra\scripts\demo-d.ps1 -Reset                   # sağlıklı sürüme (1.8.6) döner, run'ı kapatır, tekrar çalıştırmak zararsızdır
.\infra\scripts\demo-d.ps1 -ForceRollback           # yedek: geri almayı elle tetikler, sahnede söylenir
```

## Dakika dakika

Zamanlar ADR-0005 hedef zaman çizelgesinden alınmıştır. "Not" sütunu loggen'in zamanlama kısıtını gösterir (ADR madde A1):
loggen yalnızca henüz üretilmemiş bir dakikaya etki eder, bu yüzden sürüm görme, geri alma ve temizlik etkisi cursor'a göre 0 ile 60 sn gecikir.

| Zaman | Olay | Not |
|---|---|---|
| T-1:30 | `demo-d.ps1` release-bot ile 1.9.0'ı push eder (sunucu açılışı konuşurken). | - |
| ~T-1:10 | Argo CD sync eder, çapa pod'u 1.9.0. loggen 1.9.0'ı görür ve D başlar (`lead_min=0`). | cursor'a göre 0-60 sn gecikir (A1) |
| ~T-0:20 | Redis dolar, `OOM command not allowed`. | - |
| ~0:30 | qr-service 5xx oranı %20'yi aşar, dashboard kırmızıya döner (hata oranı %10 veya üzeri). | - |
| ~1:00 | Alarm firing, Alertmanager, BFF, **tek olay**. Türkçe kök neden yaklaşık 30 sn içinde gelir. | - |
| ~1:30 | kentops-bot fix PR'ı açar (1.9.0 → 1.8.6). Sunucu PR'ı jüriye gösterir. | - |
| ~2:00 | **İnsan merge eder** (berke). Argo CD yaklaşık 15 sn'de sync eder. loggen 1.8.6'yı görür ve geri alma olayı loglanır. | cursor'a göre 0-60 sn gecikir (A1) |
| ~2:30 | Hatalar **sürer**: Redis hâlâ dolu. Ekranda `classify_command("redis-cli FLUSHALL")` → BLOCKED gösterilir. | - |
| ~2:45 | **İnsan Redis temizliği** (Enter): UNLINK `qr:tok:*` (ttl=-1), "requested by berke". | cursor'a göre 0-60 sn gecikir (A1) |
| ~3:30 | 5xx oranı düşer, dashboard yeşile döner. | - |
| ~4:15 | Alarm resolved, olay `resolved` (merge → sync → resolved; "AI ile kapatıldı" KPI'si). | - |

## Konuşma notları

- "Çapa pod'u simülasyonun sürüm kaynağıdır, gerçek qr-service değildir." (Sürüm izlemesi için `istanbulkart-qr-service` adlı bir Deployment kullanılır, hatalar loggen tarafından simüle edilir.)
- "AI önerir, insan onaylar." Merge butonu yalnızca insanda, bot hesabı reddedilir.
- "Rollback tek başına çözmez." Geri alma sonrasında Redis dolu kalır.
- "FLUSHALL bloklanır, insan hedefli UNLINK yapar." Yalnızca `ttl=-1` olan `qr:tok:*` anahtarları silinir.

## Beklenen sonuç ve ölçümler

Prova sırasında doldurulacak (şimdilik yer tutucu):

- Hata başlangıcı → alarm firing süresi: `__ sn`
- Olay sayısı: 1 (tüm `IstanbulkartQr*` alarmları tek olayda, 60 sn gruplama penceresi içinde)
- Merge → Argo sync süresi (script çıktısındaki "merge -> sync Ns"): `__ sn` (hedef yaklaşık 15-25 sn)
- Redis temizliği → alarm resolved süresi: `__ sn`
- PR gövdesinde kök neden, kanıt (PII maskeli), geri alma ve Redis temizliği adımı var.

## Sorun giderme

| Belirti | Çözüm |
|---|---|
| Argo yavaş | `kubectl -n gitops annotate application istanbulkart-qr-service argocd.argoproj.io/refresh=hard` (yalnızca yeniden okuma yaptırır). |
| loggen sürümü görmüyor | `.\infra\scripts\demo-d.ps1 -ForceRollback` (yedek; sahnede söylenir). |
| İkinci olay açıldı | Gruplama penceresi 60 sn. `.\infra\scripts\demo-d.ps1 -Reset` çalıştırın ve 75 sn bekleyin. |
| Model yavaş | Yedek analiz devreye girer (`confidence` 0.2, `needsReview`). PR yine açılır. |

## Yedek plan

Artan müdahale sırasıyla:

1. Argo yavaşsa: yukarıdaki `refresh=hard` annotate komutu.
2. loggen sürümü görmüyorsa: `demo-d.ps1 -ForceRollback`.
3. Model veya gateway yavaşsa: stub_agent yedek analizi (`confidence` 0.2, `needsReview`) yazar, PR açılır.
4. Tamamen çökerse: prova sırasında kaydedilen ekran videosu ve ekran görüntüleriyle anlatılır. Video repoda tutulmaz, paylaşılan klasörde saklanır.

## Reset prosedürü

`.\infra\scripts\demo-d.ps1 -Reset` dört adımı sırayla çalıştırır. Her adım önce durumu kontrol eder, bu yüzden tekrar çalıştırmak zararsızdır.

1. kentops-bot'un `ai/fix-*` dalına ve `team/istanbulkart` etiketine sahip açık PR'larını kapatır. Dallar silinmez.
2. `simulate-release.ps1 -Tag 1.8.6` çalıştırır (zaten 1.8.6 ise işlem yapmaz). Argo `Synced / Healthy` ve pod 1.8.6 olana kadar beklenir.
3. loggen kontrol API'sine `POST /scenarios/D/actions/reset` gönderir. Redis temizliği yapılır, run kapanır, sayaçlar sıfırlanır. Durum kodu 200 değilse `kubectl -n demo-city rollout restart deploy/loggen` ile loggen yeniden başlatılır.
4. `IstanbulkartQr*` alarmlarının `resolved` olmasını ve son olayın 75 sn'den eski olmasını bekler.
