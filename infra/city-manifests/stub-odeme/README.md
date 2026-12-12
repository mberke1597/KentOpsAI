# infra/city-manifests/stub-odeme

**Sahip:** Menesay (uygulama), Berke (manifest'ler)

**Amaç:** demo-city namespace'indeki `odeme-api` stub'ının Kubernetes manifest'leri (Kustomize). Uygulama kaynağı:
`apps/stub-odeme/`.

## Kaynaklar

- `deployment.yaml`: Deployment `odeme-api`, image `kentops/stub-odeme:dev` (`imagePullPolicy: IfNotPresent`), 1 replika,
  port 8080, readiness ve liveness `/healthz`, restricted securityContext (non-root uid 1654, read-only root filesystem,
  `drop: ALL`, `/tmp` emptyDir). Env: `OTEL_EXPORTER_OTLP_ENDPOINT`, `APP_VERSION`, `DB_POOL_MAX`, `SELF_TRAFFIC`.
- `service.yaml`: ClusterIP `odeme-api`, port 8080.
- `ingress.yaml`: host `odeme.localhost`, `ingressClassName: nginx`. Yalnızca `/` ve `/api/pay` (Exact) yönlendirilir.
  `/chaos` yönlendirilmez.
- `networkpolicy.yaml`:
  - `odeme-api-ingress`: 8080 portuna ingress-nginx, `kentops` ve `kentops-ai` namespace'lerinden ve her namespace'teki
    `kentops.io/role=smoke` pod'larından izin verir.
  - `odeme-api-egress`: observability namespace'indeki OpenTelemetry collector'a 4317 ve 4318. DNS, namespace'in
    `allow-dns` politikasından gelir. `SELF_TRAFFIC` localhost'a gider, bu yüzden ayrı kural gerekmez.

## Etiketler

`app.kubernetes.io/name=odeme-api`, `app.kubernetes.io/part-of=kentops`, `kentops.io/team=odeme`.

Collector pod'u `app.kubernetes.io/name=opentelemetry-collector` etiketiyle seçilir (chart varsayılanı,
`fullnameOverride: otel-collector`). Yerel kümede NetworkPolicy uygulanmadığı için bu seçici canlı olarak doğrulanmadı.

## Doğrulama (kümeye uygulamadan)

```powershell
kubectl kustomize infra/city-manifests/stub-odeme | kubeconform -strict -ignore-missing-schemas -summary
```

Kümeye uygulama, manager tarafından yapılır. Image yerel olarak derlenmelidir:
`docker build -t kentops/stub-odeme:dev apps/stub-odeme`.
