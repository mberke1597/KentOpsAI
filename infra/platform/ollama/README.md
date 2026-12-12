# platform/ollama

Ollama model server (GPU) in namespace `kentops-ai`. Owner: Berke.

## Layout

- `base/`: StatefulSet `ollama` (image `ollama/ollama:0.40.22`, 1 replica, PVC `ollama-models` 30Gi at `/root/.ollama`),
  Service `ollama` (ClusterIP 11434), ingress NetworkPolicy. No model name is in the StatefulSet.
- `overlays/dev`: profile for the 6 GB laptop. `CHAT_MODEL=qwen2.5:3b`, `EMBED_MODEL=nomic-embed-text`, `EMBED_DIM=768`,
  Ollama memory limit 5Gi.
- `overlays/demo`: profile for the 12 GB machine. `CHAT_MODEL=qwen2.5:7b`, `EMBED_MODEL=bge-m3`, `EMBED_DIM=1024`,
  Ollama memory limit 8Gi.
- `smoke/`: Job `ollama-smoke`. Checks health, chat throughput (tokens/s), GPU residency (`/api/ps`) and the embedding
  dimension against `EMBED_DIM`. Prints `OLLAMA SMOKE OK` on success. `MIN_TPS` (default 20) gives a WARN, not a failure.
- `tools/allow-egress-model-pull.yaml`: temporary egress for model pulls. Not in any kustomization. Applied and removed by
  `infra/scripts/pull-models.ps1`.

Both overlays create the ConfigMap `kentops-models` (no hash suffix). The smoke Job reads it through env.

## Resources

Every container has requests and limits. Ollama: CPU req 500m / limit 4, memory req 2Gi / limit per overlay, `nvidia.com/gpu: 1`.

## Apply (normally through infra/scripts/steps/40-ai.ps1)

```powershell
kubectl apply -k infra/platform/ollama/overlays/dev          # or demo
.\infra\scripts\pull-models.ps1 -Profile dev                 # pulls the models, removes the temporary egress policy
kubectl apply -k infra/platform/ollama/smoke                 # or: 40-ai.ps1 -RunSmoke
kubectl logs -n kentops-ai job/ollama-smoke
```

## Validate offline

```powershell
kubectl kustomize infra/platform/ollama/overlays/dev | kubeconform.exe -strict -summary -ignore-missing-schemas -kubernetes-version 1.34.0 -
kubectl kustomize infra/platform/ollama/overlays/demo | kubeconform.exe -strict -summary -ignore-missing-schemas -kubernetes-version 1.34.0 -
kubectl kustomize infra/platform/ollama/smoke | kubeconform.exe -strict -summary -ignore-missing-schemas -kubernetes-version 1.34.0 -
```

`dev` must not reference `7b` or `bge-m3`. Only `demo` does.

## Notes

- The NetworkPolicies are written and valid, but Docker Desktop has no enforcing CNI (spike S2). Ingress is allowed only from
  model-gateway (namespace `kentops`) and from `kentops.io/role=smoke` pods. The model-gateway branch must allow egress to
  `kentops-ai` port 11434 itself.
- The GPU uses the WSL hostPath and privileged recipe from `infra/gpu/README.md`.
- Native fallback (Ollama on the Windows host): `infra/platform/ollama-native/` and `infra/scripts/ollama-native-fallback.ps1`.
