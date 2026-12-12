# infra/gitops

**Sahip:** Berke

**Amaç:** Cluster içi GitOps döngüsü (ADR-0002): Gitea (git sunucusu, `gitops` namespace), Argo CD ve Application tanımları.
AI düzeltmeleri `ibb/city-manifests` reposuna PR olarak gelir, insan merge eder, Argo CD senkronlar.

## Gitea (`gitea/`)

- Resmi `gitea/gitea:1.27.3-rootless` imajı (sürüm `infra/helm-versions.yaml`'da da not edilidir), SQLite, 2 Gi PVC, tek replika,
  istek 50m CPU / 128 Mi, limit 1 CPU / 512 Mi. SSH, kayıt, dış servis (Gravatar vb.) kapalı.
- `http://gitea.localhost` (ingress). Küme içi: `gitea-http.gitops.svc:80` (ROOT_URL ile aynı port, bkz. `service.yaml`).
- Secret'lar repoda yok. `infra/scripts/steps/70-gitops.ps1` üretir: `gitops/gitea-secrets` (SECRET_KEY), `gitops/gitea-admin` (berke parolası),
  `kentops-ai/gitea-bot-token` (kentops-bot), `demo-city/gitea-release-token` (release-bot).
- Kurulum + seed: `.\infra\scripts\bootstrap.ps1 -Only gitops` (ya da `steps\70-gitops.ps1`, yalnızca seed için `scripts\gitea-seed.ps1`).
- Hesaplar: `berke` (admin, insan operatör), `kentops-bot` (AI), `release-bot` (chaos). Org `ibb`, takım `operators`.

## İzin modeli (`main` koruması)

| Aktör | main'e push | PR merge | Branch + PR |
|---|---|---|---|
| `operators` takımı (berke) | evet | evet | evet |
| `release-bot` | evet (demo kararı: S1 kötü deploy'u simüle eder; yalnızca bu repo) | hayır | evet |
| `kentops-bot` | hayır | hayır | evet (`write:repository`, `write:issue`) |

Kanıt: `.\infra\scripts\gitea-protection-test.ps1` (bot ile main'e push ve merge reddedilir, branch + PR açılır).

## Admin parolasını okuma

```powershell
kubectl --context docker-desktop -n gitops get secret gitea-admin -o jsonpath='{.data.password}' | % { [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($_)) }
```

## Argo CD (`argocd/`, `apps/`)

- Helm chart `argo/argo-cd` 10.20.9 (Argo CD v3.6.6, sÃ¼rÃ¼m `infra/helm-versions.yaml`), release `argocd`, namespace `gitops`.
  dex, ApplicationSet controller (0 replika) ve Redis HA kapalÄ±. `timeout.reconciliation: 30s`. UI: `http://argocd.localhost`,
  kullanÄ±cÄ± `admin`, parola: `kubectl -n gitops get secret argocd-initial-admin-secret -o jsonpath='{.data.password}'` (base64).
- Application `odeme-api`: kaynak `http://gitea.localhost/ibb/city-manifests.git` yolu `stub-odeme`, hedef `demo-city`, otomatik sync (prune + selfHeal).
  AppProject `demo-city` yalnÄ±zca bu repoyu ve bu namespace'i kabul eder, cluster-scoped kaynak ve Secret/RBAC yasak.
- `gitea.localhost` kÃ¼me iÃ§inde Ã§Ã¶zÃ¼lmez: repo-server'a hostAlias (Gitea Service IP, Go istemcisi) ve `/etc/gitconfig`
  `url.insteadOf` (git CLI, `*.localhost` loopback sayÄ±lÄ±r) eklenir. BÃ¶ylece repoURL, Gitea webhook payload'Ä±ndaki URL ile aynÄ± kalÄ±r.
- Mevcut `kubectl apply` kaynaklarÄ± (odeme-api Deployment, Service, Ingress, NetworkPolicy) silinmeden benimsenir. `loggen`
  kubectl ile yÃ¶netilmeye devam eder (test altyapÄ±sÄ±, ÅŸehir uygulamasÄ± deÄŸil; risk almamak iÃ§in).
- `50-platform.ps1`, Application varsa stub-odeme'yi `kubectl` ile uygulamaz.

