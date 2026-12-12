# platform/model-gateway

Model gateway in namespace `kentops` (`model-gateway.kentops.svc:8080`). The only client of Ollama. Owner: Berke.
Service code and config keys: `services/model-gateway/README.md`.

## Layout

- `base/`: Deployment `model-gateway` (image `kentops/model-gateway:dev`, IfNotPresent, 1 replica, probes `/readyz` and `/healthz`,
  Prometheus scrape annotations), Service `model-gateway` (8080), NetworkPolicies (ingress from bff, agents, prometheus and smoke pods;
  egress only to Ollama on 11434). Base has no ConfigMap, so apply an overlay.
- `overlays/dev`: `model-gateway-config` ConfigMap with `CHAT_MODEL=qwen2.5:3b`, `EMBED_MODEL=nomic-embed-text`, `MODEL_PROFILE` (free text for the dashboard).
  The BFF reads `CHAT_MODEL`, `EMBED_MODEL` and `MODEL_PROFILE` from this ConfigMap for the AI usage tile.
- `overlays/demo`: `model-gateway-config` with `CHAT_MODEL=qwen2.5:7b`, `EMBED_MODEL=bge-m3`.

The ConfigMap has no hash suffix, so the Deployment's `configMapKeyRef` stays valid.

## Security

Non-root (UID 1654, the image's `app` user), `readOnlyRootFilesystem`, `allowPrivilegeEscalation: false`, all capabilities dropped,
RuntimeDefault seccomp. `/tmp` is an emptyDir. Requests 100m / 128Mi, limits 500m / 256Mi.

## Build and apply

```powershell
docker build -f services/model-gateway/Dockerfile -t kentops/model-gateway:dev .   # repo root is the build context
kubectl --context docker-desktop apply -k infra/platform/model-gateway/overlays/dev  # or via infra/scripts
```

## Secrets

None. The gateway has no credentials: Ollama is in-cluster and unauthenticated.

## Validate offline

```powershell
kubectl kustomize infra/platform/model-gateway/base         | kubeconform.exe -strict -ignore-missing-schemas -summary -
kubectl kustomize infra/platform/model-gateway/overlays/dev  | kubeconform.exe -strict -ignore-missing-schemas -summary -
kubectl kustomize infra/platform/model-gateway/overlays/demo | kubeconform.exe -strict -ignore-missing-schemas -summary -
```

## Notes

- NetworkPolicy is not enforced on Docker Desktop (no CNI, spike S2). The policies are kept valid for the real cluster.
- Egress is limited to Ollama as specified, so OTLP trace export to `otel-collector.observability:4317` is blocked once policies
  are enforced. Open decision: add an egress rule for the in-cluster collector.
