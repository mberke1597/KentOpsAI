# infra/scripts

**Sahip:** Berke

**Amaç:** Kurulum ve yönetim script'leri (Windows PowerShell 5.1, Docker Desktop Kubernetes, context `docker-desktop`).

## Script'ler

| Script | Ne yapar | Küme gerekir mi | Önemli parametreler |
| --- | --- | --- | --- |
| `bootstrap.ps1` | Step dosyalarını sırayla çalıştırır (idempotent) | Evet (`-List` hariç) | `-Only base,data,obs,ai,platform,loggen,gitops`, `-Profile dev\|demo` (varsayılan `dev`), `-List` |
| `doctor.ps1` | Salt okunur ön kontroller: kubectl/context, node Ready, helm >= 3.12, Docker VM belleği, nvidia-smi/VRAM, port 80/443, StorageClass `hostpath`. PASS/WARN/FAIL; FAIL varsa exit 1 | Kısmen | yok |
| `teardown.ps1` | Yalnızca bu projenin 6 namespace'ini ve `ingress-nginx` Helm release'ini siler | Evet | `-Yes` (zorunlu), `-KeepData` (`data` ve `kentops-ai` kalır) |
| `netpol-test.ps1` | Geçici `netpol-test` namespace'inde izinli ve yasak yolları dener; `ENFORCED` ya da `NOT ENFORCED` raporlar. Namespace her durumda silinir | Evet | `-ExpectEnforced` (enforce edilmiyorsa exit 1) |

| `gitea-seed.ps1` | Gitea'da kullanıcı, org `ibb`, takım `operators`, repolar, `main` koruması, etiketler ve bot token Secret'larını kurar (idempotent) | Evet | `-SkipApps` |
| `gitea-protection-test.ps1` | Bot token ile `main`'e push/merge'ün reddedildiğini, branch + PR'ın çalıştığını kanıtlar | Evet | yok |
| `gitops-lib.ps1` | GitOps script'lerinin ortak yardımcıları (Gitea REST, port-forward, Secret okuma/yazma) | - | - |

Hiçbir script `kube-system` veya başka bir context'e dokunmaz. `doctor.ps1` hiçbir şeyi değiştirmez (`.wslconfig` dahil).

Örnekler:

```powershell
.\infra\scripts\doctor.ps1
.\infra\scripts\bootstrap.ps1 -List
.\infra\scripts\bootstrap.ps1 -Only base
.\infra\scripts\bootstrap.ps1 -Profile demo
.\infra\scripts\netpol-test.ps1
.\infra\scripts\teardown.ps1 -Yes -KeepData
```

## Step convention

- Her adım `steps/NN-<ad>.ps1` dosyasıdır. `bootstrap.ps1` bu dosyaları glob ile bulur ve dosya adı sırasına göre çalıştırır.
- Adın `-Only` karşılığı `NN-` sonrasındaki kısımdır (`20-data.ps1` -> `data`).
- `steps/00-common.ps1` ortak yardımcıları içerir (`Assert-Context`, `Invoke-Kubectl`, `Invoke-Helm`, `Invoke-Kustomize`, `Wait-Rollout`, `Wait-Job`, `Ensure-Secret`, `Get-ProfileConfig`, `Get-HelmPin`, `Get-HelmRepo`). Adım dosyaları bunları çağırır, yeniden tanımlamaz. Bu dosya bir adım değildir.
- Her adım tek başına da çalışır: `.\infra\scripts\steps\10-base.ps1 -Profile dev`.

| Dosya | Adı | Durum |
| --- | --- | --- |
| `steps/10-base.ps1` | `base` | Bu dal: namespace, NetworkPolicy, ingress-nginx |
| `steps/20-data.ps1` | `data` | `feat/infra-data` |
| `steps/30-obs.ps1` | `obs` | `feat/infra-observability` |
| `steps/40-ai.ps1` | `ai` | `feat/infra-gpu-ollama` |
| `steps/50-platform.ps1` | `platform` | `feat/infra-e2e-wiring`: yerel image build, secret kopyası, model-gateway, bff + migration, stub-odeme, agents, web |
| `steps/60-loggen.ps1` | `loggen` | `feat/loggen-in-cluster`: loggen imajını derler, `demo-city`e loggen sentetik log üreticilerini kurar (yalnızca `loggen*` kaynakları) |
| (yok) | `gitops` | Sonraki faz |

`e2e-smoke.ps1` (Phase 2 kriteri): `POST /chaos/leak` sonrası ≤ 90 sn içinde olay + Türkçe analiz + alarm/log/token sinyallerini doğrular.

`-List` adımları küme olmadan listeler. Dosyası olmayan ama istenen bir adım (ör. `gitops`) uyarı verir ve atlanır.

Secret'lar repoda tutulmaz. Adımlar `Ensure-Secret` ile rastgele değerli Secret'ları yalnızca yoksa oluşturur ve değerleri hiçbir zaman yazdırmaz.

## Profiller

| Profil | Makine | Chat modeli | Embed modeli | Embed boyutu |
| --- | --- | --- | --- | --- |
| `dev` (varsayılan) | RTX 4050 Laptop 6 GB | `qwen2.5:3b` | `nomic-embed-text` | 768 |
| `demo` | RTX 4070 12 GB | `qwen2.5:7b` | `bge-m3` | 1024 |

Yalnızca model adları, Ollama kaynakları ve embed boyutu farklıdır. Kustomize overlay'i `infra/base` değil, profile bağlı katmanlardır (`overlays/dev`, `overlays/demo`).

## Sürüm pin'leri

Helm chart ve image sürümleri `infra/helm-versions.yaml` dosyasındadır. Script'lerde sürüm yazılmaz; `Get-HelmPin` ve `Get-HelmRepo` bu dosyadan okur.

## Doğrulama (küme gerektirmez)

```powershell
[void][System.Management.Automation.Language.Parser]::ParseFile('infra\scripts\bootstrap.ps1',[ref]$null,[ref]$errs)
.\infra\scripts\bootstrap.ps1 -List
```
