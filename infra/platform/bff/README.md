# BFF (Kubernetes)

**Sahip:** Berke

**Amaç:** `services/bff` için Kustomize manifest'leri (namespace `kentops`) ve migration Job'u (`migrations/`, namespace `data`).

## Dosyalar

- `deployment.yaml`: Deployment `bff`, imaj `kentops/bff:dev`, `IfNotPresent`, 1 replika, port 8080, probe'lar
  `/healthz` ve `/readyz`, Prometheus annotation'ları (`/metrics`). Güvenlik: non-root uid 1654, read-only root FS,
  tüm capability'ler düşürülmüş.
- `service.yaml`: `bff.kentops.svc:8080`.
- `ingress.yaml`: host `kentops.localhost`, yalnızca `/bff` (Prefix), `ingressClassName: nginx`, WebSocket için
  `proxy-read-timeout` ve `proxy-send-timeout` 3600. `/internal` ve `/metrics` yönlendirilmez.
- `networkpolicy.yaml`: ingress yalnızca ingress-nginx, `kentops-ai` içindeki `agents`, `observability` içindeki
  `alertmanager` ve `prometheus`. Egress: Postgres (`data`, 5432), Redis (`kentops`, 6379), OTel collector
  (`observability`, 4317/4318). DNS `allow-dns` ile.
- `migrations/`: Job `bff-migrations` (namespace `data`). Aynı imaj, `args: ["--migrate"]`, `backoffLimit: 3`,
  `restartPolicy: Never`, `ttlSecondsAfterFinished` yok. Kendi NetworkPolicy'si yalnızca Postgres'e egress verir.

## Secret'lar

Secret'lar bu klasörde tanımlanmaz; isimleriyle referans verilir (manager kopyalar):

| Secret | Anahtar | Ad alanı | Kullanım |
|---|---|---|---|
| `postgres-credentials` | `KENTOPS_BFF_PASSWORD` | `data` (kopyası `kentops`) | Postgres parolası |
| `redis-credentials` | `REDIS_PASSWORD` | `kentops` | Redis parolası |
| `bff-internal-token` | `TOKEN` | `kentops` | `Internal__Token` (opsiyonel; yoksa `/internal` tokensız) |

Bağlantı dizgileri parola değişkenlerini `$(...)` ile kullanır. Bu nedenle parola değişkenleri her zaman önce
tanımlanır.

## Uygulama ve doğrulama

```powershell
# Yerel imaj (Docker Desktop, kayıt defteri yok)
docker build -f services/bff/Dockerfile -t kentops/bff:dev .

# Manifest'ler (offline)
kubectl kustomize infra/platform/bff | kubeconform -strict -ignore-missing-schemas -summary
kubectl kustomize infra/platform/bff/migrations | kubeconform -strict -ignore-missing-schemas -summary

# Cluster (manager uygular; migration Job'u önce, sonra BFF)
kubectl --context docker-desktop delete job bff-migrations -n data --ignore-not-found
kubectl --context docker-desktop apply -k infra/platform/bff/migrations
kubectl --context docker-desktop -n data logs job/bff-migrations     # "migrations applied"
kubectl --context docker-desktop apply -k infra/platform/bff
```

Job immutable olduğundan her yeni migration öncesi eski Job silinir.

NetworkPolicy Docker Desktop'ta uygulanmaz (CNI yok); politikalar gerçek küme için geçerli tutulmuştur.
