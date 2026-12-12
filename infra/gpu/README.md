# infra/gpu

**Sahip:** Berke

**Amaç:** GPU altyapısı: nvidia-device-plugin (time-slicing yapılandırması) ve gpu-exporter.

## Contents

- `nvidia-device-plugin/base/`: DaemonSet `nvidia-device-plugin-daemonset` (kube-system, image `nvcr.io/nvidia/k8s-device-plugin:v0.20.2`)
  plus the time-slicing ConfigMap `nvidia-device-plugin-config` (one GPU advertised as 2 `nvidia.com/gpu`: Ollama and gpu-exporter).
- `nvidia-device-plugin/overlays/wsl` (default): WSL driver access for Docker Desktop (see below).
- `nvidia-device-plugin/overlays/nvidia-runtime`: alternative for a node whose default runtime is nvidia. Needs a
  RuntimeClass named `nvidia`. Not used by `scripts/steps/40-ai.ps1`.

## Why the WSL overlay exists

Docker Desktop's default container runtime is `runc`. Only `nvidia` is registered, and no `RuntimeClass nvidia` exists in the
cluster. The stock device plugin therefore fails with `ERROR_LIBRARY_NOT_FOUND`. Changing Docker Desktop's default runtime
would alter the user's Docker settings, so it is not done. Measured in spike S3 (`docs/spikes/phase1-spikes.md`, branch
`feat/infra-spikes`), the following works:

- The node (the docker-desktop WSL distro) exposes `/usr/lib/wsl/lib` (libcuda, libnvidia-ml, nvidia-smi),
  `/usr/lib/wsl/drivers` and the character device `/dev/dxg`.
- These are mounted as hostPath volumes at the same paths inside the container, with `privileged: true` and
  `LD_LIBRARY_PATH=/usr/lib/wsl/lib`.
- With this patch the device plugin registers `nvidia.com/gpu: 1`. Ollama logs `library=CUDA` and runs on the GPU.

A machine where the nvidia runtime works needs none of the hostPath or privileged settings. Use the
`nvidia-runtime` overlay there.

## Apply and validate (offline)

```powershell
kubectl kustomize infra/gpu/nvidia-device-plugin/overlays/wsl | kubeconform.exe -strict -summary -ignore-missing-schemas -kubernetes-version 1.34.0 -
kubectl kustomize infra/gpu/nvidia-device-plugin/overlays/nvidia-runtime | kubeconform.exe -strict -summary -ignore-missing-schemas -kubernetes-version 1.34.0 -
```

Normally applied by `infra/scripts/steps/40-ai.ps1`, which runs `kubectl apply -k` on the wsl overlay and waits for the
DaemonSet rollout (120 s). Check the result with:

```powershell
kubectl get nodes -o jsonpath="{.items[0].status.allocatable.nvidia\.com/gpu}"
```

## Notes

- `allowPrivilegeEscalation: true` is set in the wsl patch on purpose: Kubernetes rejects `privileged: true` together with
  `allowPrivilegeEscalation: false`.
- The time-slicing config (replicas 2) is in the base, so both overlays use it. Its exact effect on the WSL node is
  **to verify at apply time** (check that the node reports `nvidia.com/gpu: 2`).
- Pod requests and limits are small because the Docker Desktop VM has about 10.7 GiB RAM and 14 CPUs.
