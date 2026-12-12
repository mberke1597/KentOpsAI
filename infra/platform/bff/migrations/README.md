# BFF migrations Job

**Sahip:** Berke

**Amaç:** `services/bff` EF Core şemasını (`InitialCreate`: alerts, incidents, incident_alerts, analyses, audit_log)
Postgres'e uygulayan tek seferlik Job. Namespace `data`.

- Komut: `dotnet Kentops.Bff.dll --migrate` (imaj `kentops/bff:dev`). Başarı 0, hata 1.
- Bağlantı: `kentops_bff` rolü; parola `postgres-credentials` Secret'ından (`KENTOPS_BFF_PASSWORD`).
- Egress: yalnızca Postgres 5432 (`networkpolicy.yaml`).

```powershell
kubectl --context docker-desktop delete job bff-migrations -n data --ignore-not-found
kubectl --context docker-desktop apply -k infra/platform/bff/migrations
kubectl --context docker-desktop -n data logs job/bff-migrations
```

Offline doğrulama: `kubectl kustomize infra/platform/bff/migrations | kubeconform -strict -ignore-missing-schemas -summary`.
