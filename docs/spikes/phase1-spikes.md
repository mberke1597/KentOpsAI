# Phase 1 spike results (S1, S2, S3)

Date: 2026-12-12. Machine: Windows 11, Docker Desktop 29.2.0, Kubernetes v1.34.1 (kubeadm mode), WSL2 kernel
6.18.58, GPU **NVIDIA GeForce RTX 4050 Laptop, 6 GB VRAM** (driver 610.91). `.wslconfig`: `memory=11GB`, `swap=8GB`.
All commands used `--context docker-desktop`.

## Model profiles

| Profile | Machine | Chat model | Embedding model | Vector dimension |
|---|---|---|---|---|
| `dev` | this laptop, 6 GB VRAM | `qwen2.5:3b` | `nomic-embed-text` | 768 |
| `demo` | teammate machine, RTX 4070 12 GB | `qwen2.5:7b` | `bge-m3` | 1024 |

Only model names, Ollama memory limits and the pgvector dimension differ between profiles. Measured on the dev
machine (see S3): `qwen2.5:3b` 2.2 GB VRAM at ctx 4096, about 77 tokens/s; `nomic-embed-text` 0.34 GB, 768 dimensions.

## S1 - cluster mode: PASS (kubeadm)

- Node `docker-desktop`, control-plane, `docker://29.2.0`, StorageClass `hostpath` (default, Delete reclaim).
- A locally built image (`docker build -t kentops-spike/local:1`) ran as a pod with `imagePullPolicy: IfNotPresent`
  with no registry. Shared image store confirmed. Decision: keep **kubeadm**.
- No CNI pods exist; pod IPs are `10.1.0.x` (Docker Desktop's own networking), kube-proxy is the service proxy.
- Storage is hostPath-backed; PVC data lives inside the Docker Desktop VM disk.

## S2 - NetworkPolicy enforcement: NOT ENFORCED, Calico not usable (risk R2 fallback)

- Test: nginx pod + Service, `default-deny-all` (Ingress+Egress) in the same namespace, then `wget` from a client
  pod. Result: **the request still succeeded**. Policies are accepted by the API but not enforced.
- Calico v3.33.1 (`manifests/calico.yaml`, pool `10.244.0.0/16`, IPIP off) was tried. The `mount-bpffs` init container
  fails (`/sys/fs is mounted on /sys but it is not a shared mount`). After removing that init container `calico-node`
  ran, but new pods kept Docker Desktop IPs (`10.1.0.x`), so Calico is not the pod network, and the same deny test still
  passed. Calico was **removed** (manifest deleted, CRDs gone) and the cluster was re-verified healthy.
- Verdict: use the plan's R2 fallback. Policies are still written and validated with `kubeconform`; the demo states that
  Calico or Cilium enforces them in production. The "no egress" claim is backed by code (no external client in
  the gateway) and the `kentops_llm_external_calls_total=0` metric. `netpol-test.ps1` must report "not enforced" as a
  documented result instead of failing.

## S3 - GPU in a pod: PASS with a workaround (native fallback not needed)

- The plain NVIDIA device plugin v0.20.2 fails (`ERROR_LIBRARY_NOT_FOUND`). Docker Desktop's default runtime is `runc`
  and `nvidia` is only registered. Changing the default runtime would alter Docker Desktop settings, so it was not
  done. No `RuntimeClass nvidia` exists in the cluster.
- The node (docker-desktop WSL distro) has `/usr/lib/wsl/lib` (libcuda, libnvidia-ml, nvidia-smi), `/usr/lib/wsl/drivers`
  and `/dev/dxg`. `nvidia-smi` in an `ubuntu:22.04` pod with these three hostPaths and `privileged: true` shows the GPU.
- The device plugin patched with the same hostPath mounts, `privileged: true` and `LD_LIBRARY_PATH=/usr/lib/wsl/lib`
  registers: node allocatable `nvidia.com/gpu: 1`.
- Ollama `ollama/ollama:0.40.22` pod requesting `nvidia.com/gpu: 1`, same hostPaths, privileged,
  `LD_LIBRARY_PATH=/usr/lib/wsl/lib:/usr/lib/ollama`: log `inference compute ... library=CUDA ... RTX 4050 ... total=6.0 GiB
  available=5.0 GiB`.
- Measured (`/api/generate`, `num_predict=128`): `qwen2.5:3b` **76.7 tokens/s** (eval 1.67 s), `100% GPU`, 2.2 GB;
  `qwen2.5:0.5b` about 230 tokens/s; `nomic-embed-text` 768 dimensions, 100% GPU. GPU memory with all three loaded:
  2.9 GB of 6 GB. First model load took about 12 s.
- Caveats: pods need `privileged` (or equivalent device access) plus hostPath mounts. Time-slicing is not needed for
  the dev profile (chat and embedding fit in 6 GB). Pulling the Ollama image took about 12 minutes.
- Risk found: the plan assumed 12 GB VRAM. `qwen2.5:7b` q4_K_M (about 4.7 GB) plus `bge-m3` (about 1.2 GB) and
  context will not fit comfortably on 6 GB, so 7B and bge-m3 are only for the demo machine and were not pulled here.
- A generation without `num_predict` looped forever at about 230 tok/s: every caller must set `num_predict`.

## Memory note (R3)

Docker reports 10.7 GiB total for the VM (`.wslconfig memory=11GB`), below the plan's 16 GB recommendation. Pod limits
are sized for this and `doctor.ps1` should warn below 16 GB.
