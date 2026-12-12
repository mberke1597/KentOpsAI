# Demo bilgisayarında kurulum (profil `demo`)

Bu doküman, KentOps AI'ı **demo bilgisayarında** (RTX 4070) GitHub'dan sıfırdan kurmak içindir. Her şey depodan yeniden kurulur; geliştirici dizüstünden hiçbir dosya veya veritabanı kopyalanmaz.

> **Kurulumu demodan en az birkaç gün önce bir kez baştan sona deneyin.** İlk kurulum internet ister (imajlar, modeller, harita). Kurulum bittikten sonra demo **internetsiz** çalışır.

## Profil farkı

`-Profile demo` yalnızca yapay zekâ modellerini ve onlara bağlı ayarları değiştirir:

| | Geliştirici dizüstü (`dev`, RTX 4050 6 GB) | Demo bilgisayarı (`demo`, RTX 4070) |
|---|---|---|
| Sohbet modeli | `qwen2.5:3b` | `qwen2.5:7b` |
| Embedding modeli | `nomic-embed-text` (768 boyut) | `bge-m3` (1024 boyut) |
| Ollama bellek sınırı | 5 Gi | 8 Gi |

Vektör boyutu farklı olduğu için demo bilgisayarının veritabanı **kendi kurulumunda sıfırdan** oluşturulur. Dizüstündeki veritabanını asla demo bilgisayarına taşımayın.

## 1. Ön koşullar (bir kez, yaklaşık 30 dk)

- [ ] Windows 11, WSL2 kurulu ve güncel (`wsl --update`).
- [ ] Güncel NVIDIA sürücüsü. PowerShell'de `nvidia-smi` çalışmalı. **Ekran kartı belleğini (MiB) not edin:** 12 GB ise sorun yok; 8 GB ise aşağıdaki "Riskler" bölümüne bakın.
- [ ] Docker Desktop kurulu. Ayarlar:
  - **Kubernetes → Enable Kubernetes** açık (kubeadm modu, tek node).
  - Docker'ın WSL2 altyapısı kullanılıyor.
- [ ] Docker'a en az **16 GB bellek**: `%USERPROFILE%\.wslconfig` dosyasına şunu yazın, sonra Docker Desktop'ı yeniden başlatın:
  ```ini
  [wsl2]
  memory=16GB
  ```
- [ ] Git kurulu.
- [ ] Helm 3.12 veya üstü (`winget install Helm.Helm`).
- [ ] Python 3.12 (`winget install Python.Python.3.12`); `py -3.12 --version` çalışmalı. Demo betiği düzeltme PR'ını bu bilgisayardan açar.
- [ ] Diskte en az **40 GB** boş yer (imajlar + modeller + harita).

Kontrol:
```powershell
kubectl config get-contexts        # docker-desktop listede olmalı
kubectl --context docker-desktop get nodes   # STATUS: Ready
nvidia-smi
helm version
py -3.12 --version
```

## 2. Kodu indirme

```powershell
git clone https://github.com/mberke1597/KentOpsAI.git
cd KentOpsAI
kubectl config use-context docker-desktop
```

> PowerShell betik çalıştırmaya izin vermiyorsa, yalnızca bu pencere için: `Set-ExecutionPolicy -Scope Process Bypass`

## 3. Kurulum (internet gerekir, yaklaşık 30-60 dk)

Sırayla çalıştırın:

```powershell
# 1) Çevrimdışı İstanbul haritası (~36 MB, Git'te değil)
.\web\scripts\fetch-map.ps1

# 2) Tüm küme: base, data, obs, ai, platform, loggen, gitops
.\infra\scripts\bootstrap.ps1 -Profile demo

# 3) Demo modelleri (qwen2.5:7b + bge-m3, ~6 GB indirme)
.\infra\scripts\pull-models.ps1 -Profile demo

# 4) Bilgi tabanını modellerle indeksleyin (platform adımını tekrarlar)
.\infra\scripts\bootstrap.ps1 -Profile demo -Only platform

# 5) Demo betiğinin kullandığı Python paketleri
py -3.12 -m pip install -e .\services\agents
```

> 4. adım atlanmamalı: modeller henüz yokken çalışan ilk kurulum, bilgi tabanını boş bırakır ve hata vermeden devam eder.
>
> `doctor.ps1` yalnızca ön koşulları denetler; `bootstrap.ps1`'den önce de çalıştırabilirsiniz.

Sadece bir adımı tekrar çalıştırmak için: `.\infra\scripts\bootstrap.ps1 -Profile demo -Only platform` (adımları görmek için `-List`).

## 4. Doğrulama

```powershell
.\infra\scripts\doctor.ps1        # ön koşul kontrolleri: FAIL olmamalı
.\infra\scripts\e2e-smoke.ps1     # ödeme uygulamasını bozar, 90 sn içinde olay + Türkçe analiz bekler
```

Ek kontroller:
- `kubectl --context docker-desktop get pods -A` → hepsi `Running` veya `Completed`.
- GPU kullanılıyor mu: `kubectl --context docker-desktop -n kentops-ai logs statefulset/ollama | Select-String CUDA`

## 5. Adresler ve girişler

| Adres | Ne |
|---|---|
| http://kentops.localhost | Yönetici paneli |
| http://grafana.localhost | Grafana (kullanıcı `admin`) |
| http://gitea.localhost | Gitea: yapay zekâ düzeltme PR'ları, demodaki birleştirme burada yapılır |
| http://argocd.localhost | Argo CD: birleştirilen değişikliğin kümeye uygulanması |

Parolalar kurulum sırasında **bu bilgisayarda** üretilir ve Git'te yoktur. Grafana için:

```powershell
kubectl --context docker-desktop -n observability get secret grafana-admin -o jsonpath="{.data.admin-password}"
```

Çıktıyı base64'ten çözün (Git Bash: `| base64 -d`). Gitea ve Argo CD parolalarının nasıl okunacağı `infra/gitops/README.md` dosyasındadır.

## 6. Demo akışı (Senaryo S1)

1. Yönetici panelini ve Grafana'yı açık tutun.
2. Senaryoyu başlatın: `.\infra\scripts\demo-s1.ps1` (hatalı yayın: ödeme veritabanı bağlantı sınırı düşürülür).
3. Alarmlar gelir → panelde **tek olay** ve Türkçe kök neden özeti görünür.
4. Gitea'da yapay zekâ botu (`kentops-bot`) adına bir **düzeltme PR'ı** açılır (botun birleştirme yetkisi yoktur). *Şu an PR'ı `demo-s1.ps1` tetikler; kümedeki geçici ajan (`stub_agent`) PR açmaz.*
5. **Siz** Gitea'da PR'ı birleştirirsiniz → Argo CD değişikliği uygular → hizmet düzelir, panel yeşile döner.

Ayrıntılı kontrol listesi: `docs/demo/s1-kontrol-listesi.md`.

## 7. Demo günü kontrol listesi

- [ ] Bilgisayar prize takılı, güç modu "En iyi performans".
- [ ] Docker Desktop açık, `kubectl --context docker-desktop get nodes` → Ready.
- [ ] `.\infra\scripts\doctor.ps1` temiz.
- [ ] Bir kez `.\infra\scripts\e2e-smoke.ps1` (modeli de ısıtır; ilk yanıt yavaş olur).
- [ ] Tarayıcıda dört adres açık ve giriş yapılmış.
- [ ] Wi-Fi kapalıyken de çalıştığını görün (yerel yapay zekâ vurgusu).

## Riskler ve çözümler

| Sorun | Belirti | Çözüm |
|---|---|---|
| Ekran kartı 8 GB | Model yüklenmez veya çok yavaş | `bge-m3` + `qwen2.5:7b` sığmayabilir. Hızlı çözüm: dizüstü profiliyle kurun (`-Profile dev`, `qwen2.5:3b`). |
| GPU kümede görünmüyor | `nvidia.com/gpu` 0, Ollama CPU'da | WSL için GPU düzeltmesi dizüstünde gerekiyordu (bkz. `docs/spikes/phase1-spikes.md`). Yedek olarak Ollama Windows'ta çalıştırılabilir; aşağıdaki "GPU yedeği" bölümüne bakın. |
| Bellek yetmiyor | Pod'lar `Pending` / `OOMKilled` | `.wslconfig` belleğini artırın; Docker Desktop'ı yeniden başlatın. |
| `*.localhost` açılmıyor | Tarayıcı hata verir | `kubectl --context docker-desktop -n ingress-nginx get pods` Running mi bakın; 80 portunu kullanan başka program (IIS, Skype) var mı kontrol edin. |
| Model ilk yanıtta yavaş | İlk analiz 15+ sn | Normal (soğuk başlangıç). Demodan önce bir kez `e2e-smoke.ps1` çalıştırın. |
| Harita gri | "Harita dosyası bulunamadı" uyarısı | `.\web\scripts\fetch-map.ps1` çalıştırıp `-Only platform` adımını tekrarlayın. |

### GPU yedeği: Ollama'yı Windows'ta çalıştırmak

GPU kümede görünmezse `bootstrap.ps1` `ai` adımında durur. Bu durumda:

1. Windows'a Ollama kurun ve modelleri orada indirin (`pull-models.ps1` yalnızca küme içi Ollama'ya indirir):
   ```powershell
   ollama pull qwen2.5:7b
   ollama pull bge-m3
   ```
2. Yedeği etkinleştirin ve betiğin ekrana yazdığı elle adımları (`OLLAMA_HOST`, güvenlik duvarı) uygulayın. Parametresiz çalıştırmak yalnızca durumu gösterir.
   ```powershell
   .\infra\scripts\ollama-native-fallback.ps1 -Enable
   ```
3. Kalan adımları çalıştırın:
   ```powershell
   .\infra\scripts\bootstrap.ps1 -Profile demo -Only platform,loggen,gitops
   py -3.12 -m pip install -e .\services\agents
   ```

## Her şeyi silip baştan kurmak

```powershell
.\infra\scripts\teardown.ps1 -Yes
.\infra\scripts\bootstrap.ps1 -Profile demo
.\infra\scripts\pull-models.ps1 -Profile demo
.\infra\scripts\bootstrap.ps1 -Profile demo -Only platform
```

`teardown.ps1` veritabanını ve indirilmiş modelleri de siler; modeller yeniden indirilir (internet gerekir).
