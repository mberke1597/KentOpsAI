# Senaryo S1 kontrol listesi: kötü deploy, AI düzeltme PR'ı, insan merge'i

Akış: `release-bot` kötü sürümü (`odeme-api` 1.4.2) Gitea `main`'e atar, Argo CD sync eder, bağlantı sızıntısı alarmları gelir,
KentOps AI olay + kök neden analizi üretir, `kentops-bot` düzeltme PR'ı açar, **insan** Gitea'da merge eder, Argo CD 1.4.1'e döner, alarmlar kapanır.
Script: `infra/scripts/demo-s1.ps1`. Süre: yaklaşık 5-7 dakika.

## Başlamadan önce (T-15 dk)

- [ ] Docker Desktop ve Kubernetes açık, `kubectl config current-context` = `docker-desktop`.
- [ ] `.\infra\scripts\doctor.ps1` hatasız.
- [ ] Pod'lar çalışıyor: `kubectl -n gitops get pods` (gitea, argocd-*), `kubectl -n demo-city get pods` (odeme-api), `kentops` ve `kentops-ai` namespace'leri.
- [ ] Ollama modeli ısıtıldı (ilk analiz yavaş olmasın): `.\infra\scripts\e2e-smoke.ps1` yeşil.
- [ ] Argo CD uygulaması `odeme-api` **Synced / Healthy**: `kubectl -n gitops get application`.
- [ ] Sağlıklı sürüm: `.\infra\scripts\demo-s1.ps1 -Reset` (1.4.1'i geri koyar, sızıntıyı temizler).
- [ ] Gitea'ya giriş: `http://gitea.localhost`, kullanıcı `berke`. Parola:
  `kubectl -n gitops get secret gitea-admin -o jsonpath='{.data.password}'` çıktısının base64 çözümü (README'de PowerShell komutu var). Parolayı ekranda göstermeyin.
- [ ] Argo CD: `http://argocd.localhost`, kullanıcı `admin`, parola `argocd-initial-admin-secret`.
- [ ] Tarayıcı sekmeleri: KentOps operatör ekranı (`http://kentops.localhost`), Gitea `ibb/city-manifests` PR listesi, Argo CD `odeme-api`, Grafana (`http://grafana.localhost`).
- [ ] Bot yetkisi kanıtı hazır: `.\infra\scripts\gitea-protection-test.ps1` (bot `main`'e push edemez, merge edemez).

## Çalıştırma

```powershell
.\infra\scripts\demo-s1.ps1            # PR'ı siz merge edersiniz (gerçek demo)
.\infra\scripts\demo-s1.ps1 -AutoMerge # test modu: berke test hesabıyla otomatik merge
```

## Dakika dakika

| Süre | Ne olur | Ne gösterilir / söylenir |
|---|---|---|
| 0:00 | `release-bot` `main`'e `odeme-api` 1.4.2 commit'ini atar | Gitea'da commit geçmişi: "release: odeme-api 1.4.1 -> 1.4.2". Bu sahne, gerçek bir kötü deploy'u temsil eder. |
| 0:10 | Argo CD webhook ile anında senkronlar | Argo CD ekranında `odeme-api` Syncing, ardından yeni pod. |
| 0:40 | 1.4.2 pod'u hazır, bağlantı sızıntısı başlar (stub'ta `POST /chaos/leak` ile temsil edilir) | Grafana: havuz doluluk oranı yükseliyor. |
| 1:30-2:30 | Alarmlar: `OdemeDbPoolSaturation`, `OdemeHighErrorRate`, `OdemeLatencyHigh` | Operatör ekranı: tek olay, Türkçe özet, güven skoru. "Onlarca alarm tek olaya indi." |
| 2:30-3:30 | `kentops-bot` düzeltme PR'ını açar: `ai/fix-xxxxxxxx-image-revert` | Gitea'da PR: başlık `[KentOps AI] odeme-api: image 1.4.2 -> 1.4.1 geri al (INC-xxxx)`, Özet, Kök neden, Kanıtlar, Değişiklik, Doğrulama, Geri alma, Olay bölümleri. Etiketler `kentops-ai`, `team/odeme`. |
| 3:30 | **Merge butonu yalnızca insanda**: bot hesabıyla merge denenirse reddedilir (`gitea-protection-test.ps1`) | "AI önerir, insan onaylar, Git geçmişi denetim kaydıdır." |
| 3:40 | `berke` PR'ı Gitea'da merge eder | Ekranda "Merge" tıklaması. |
| 3:45-4:15 | Argo CD 1.4.1'i senkronlar (merge'den sync'e hedef: 30 sn altı), yeni pod hazır | Argo CD: Synced/Healthy, revizyon değişti. |
| 4:15-6:30 | Alarmlar kapanır | Grafana'da metrikler normale döner, operatör ekranında olay zaman çizelgesi (BFF webhook'ları hazır olduğunda). |

## Beklenen sonuç ve ölçümler

- Merge -> Argo sync süresi (script çıktısında "merge -> sync Ns"): hedef <= 30 sn.
- Alarm -> olay + analiz süresi: e2e-smoke ile aynı sıra (yaklaşık 1-2 dk, model ısınmışsa).
- PR gövdesinde kök neden, kanıt (PII maskeli) ve geri alma bölümü var.

## Sorun giderme

| Belirti | Çözüm |
|---|---|
| Argo `Unknown` / ComparisonError | `kubectl -n gitops describe application odeme-api`; repo-server `hostAliases` için `.\infra\scripts\steps\70-gitops.ps1 -SkipSeed` tekrar çalıştırın (Gitea Service IP'sini yeniler). |
| Sync 30 sn'den uzun | Gitea webhook'u: Gitea > `ibb/city-manifests` > Ayarlar > Webhook'lar > son teslimat. Webhook yoksa Argo 30 sn aralıkla poll eder. |
| Yeni olay açılmadı | Önceki olay 60 sn gruplama penceresinde. Script bunu bekler, elle koşuyorsanız 75 sn bekleyin. |
| Alarm kapanmıyor | `kubectl -n demo-city get pods` (yeni pod mu?), `.\infra\scripts\demo-s1.ps1 -Reset`. |
| Bot ile `main`'e yazılabiliyor gibi görünüyor | `.\infra\scripts\gitea-protection-test.ps1` çalıştırın, `.\infra\scripts\gitea-seed.ps1` korumayı yeniden uygular. |

## Yedek plan

- Argo CD/Gitea sorun çıkarırsa: `kubectl -n demo-city set image deployment/odeme-api odeme-api=kentops/stub-odeme:1.4.1` (Argo selfHeal bunu geri alabilir, önce uygulamayı durdurun: `kubectl -n gitops patch application odeme-api --type merge -p '{"spec":{"syncPolicy":null}}'`).
- Ekran kaydı: `docs/demo/` (Phase 7).
