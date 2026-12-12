# ADR-0003: Local-only models on Docker Desktop Kubernetes with an RTX 4070

**Status:** Proposed (spike results added 2026-12-12; stays Proposed until the 7B measurement on the demo machine)
**Date:** 2026-12-12
**Deciders:** KentOps team (backend, frontend, platform)

**Supersedes (partly):** the k3d, `qwen2.5:3b` and CPU-only assumptions in ADR-0001, and the statement that
`model-gateway` may reach the internet with masked summaries.

## Context

KentOps AI handles municipal logs and incident data. Raw logs must never leave the cluster (see `plan.md` section 0
and section 9 of `spec.md`). The demo runs on one Windows laptop with WSL2 and an NVIDIA RTX 4070 with 12 GB VRAM.

ADR-0001 assumed k3d, a 3B model that could run on CPU, and an optional internet path from `model-gateway`. The
team has since chosen the following platform and model:

- **Platform:** Docker Desktop's built-in Kubernetes, single node, on Windows with WSL2.
- **GPU:** NVIDIA RTX 4070, 12 GB VRAM.
- **Chat model:** `qwen2.5:7b` in q4_K_M quantization.
- **Embedding model:** `bge-m3` (Turkish support; 1024 dimensions, about 1.2 GB VRAM). Fallback:
  `nomic-embed-text` (768 dimensions, lighter). The choice is **still open**; a smoke test in Phase 1b decides it
  (plan.md section 11). The pgvector column size (`vector(1024)` or `vector(768)`) depends on it.
- **No external LLM.** No AI component has an internet route. No API key for an external model is used anywhere.

Nothing in this ADR has been verified on the target machine yet. The points below marked **(assumption)** must be
checked in the Phase 1 spikes before this ADR is set to `Accepted`.

## Decision

1. **Platform:** Docker Desktop Kubernetes (single node) on Windows with WSL2. The cluster mode (`kubeadm` or `kind`)
   is decided by spike **S1**. The current recommendation in `plan.md` is `kubeadm`, because it shares the Docker
   image store, so locally built images can be used without a registry.
2. **Models:** only local models, `qwen2.5:7b` (q4_K_M) for chat and `bge-m3` for embeddings, with
   `nomic-embed-text` as the fallback.
3. **Ollama in the cluster:** a StatefulSet in namespace `kentops-ai` with one `nvidia.com/gpu` resource (via the
   NVIDIA device plugin) and a 30 GiB PVC for model files. Its address is `ollama.kentops-ai.svc:11434`.
4. **Ollama fallback:** if the GPU is not visible inside the cluster (spike S3 fails, risk R1), run Ollama natively
   on Windows and expose it to the cluster through a Service **without a selector**, plus a manually written
   `Endpoints` object that points to the Windows host. The service name and port do not change, so only the gateway
   configuration is affected. **(assumption)** The Windows host address that pods can reach must be confirmed in
   spike S3.
5. **Only `model-gateway` knows the Ollama address.** Other pods call `model-gateway`; they never call Ollama
   directly. The NetworkPolicy for `ollama` allows ingress only from `model-gateway`.
6. **No egress for AI components.** `model-gateway` has no internet egress. Its egress is limited to `ollama` and
   DNS. The `agents` pods have no internet egress either. The metric `kentops_llm_external_calls_total` is kept
   and is expected to stay at 0; it is shown in the demo.

**Cost model.** The platform does not charge money per call. The measured cost is **GPU time, tokens and latency
per agent**. These are shown next to GPU and server metrics in Grafana. Token counts come from Ollama responses,
and GPU seconds are either read from the GPU exporter or, as a fallback (risk R12), derived from Ollama's
`eval_duration`.

## Options considered

### Option 1: Docker Desktop Kubernetes, single node (chosen)

| Dimension | Assessment |
|---|---|
| Setup | Built into Docker Desktop; no extra cluster tool to install |
| Image workflow | Locally built images are available to the cluster (to be confirmed in S1) |
| GPU | Possible through the NVIDIA device plugin; not yet verified (S3, risk R1) |
| NetworkPolicy | Depends on the CNI; the default may not enforce policies (S2, risk R2) |
| Multi-node tests | Not possible |

**Pros:** no separate cluster tool; the team already uses Docker Desktop; the same manifests run on a city cluster.
**Cons:** single node; NetworkPolicy and GPU support depend on the Docker Desktop version, and both must be checked.

### Option 2: k3d (ADR-0001)

| Dimension | Assessment |
|---|---|
| Setup | One more tool (k3d) with its own image import step |
| GPU | Fragile on Windows and WSL2, as noted in ADR-0001 |

**Cons:** adds a tool and an image import step, and GPU passthrough is harder. Replaced by Option 1.

### Option 3: Managed cloud Kubernetes with GPU nodes

Rejected, as in ADR-0001 (Option C): cost, and the data-sovereignty argument weakens when logs leave the laptop.

### Model options

| Option | Verdict |
|---|---|
| External LLM API (hosted) | **Rejected.** Breaks the rule that raw logs never leave the cluster; no egress allowed. |
| `model-gateway` with internet access and masked summaries (ADR-0001) | **Rejected.** A masking step cannot guarantee that no sensitive text leaves. |
| `qwen2.5:3b` on CPU (ADR-0001) | **Replaced** by the 7B model, because a GPU is now the target platform. CPU-only speed is not measured here. |
| `qwen2.5:7b` q4_K_M on GPU (chosen) | Fits in 12 GB VRAM **(assumption, to be measured in S3 and in the Phase 7 load test)**, together with `bge-m3`. |

## Trade-off analysis

Local-only models make the data-sovereignty claim simple to show: the NetworkPolicy and the zero external call
counter prove it. The cost is quality and speed. A 7B model can produce wrong root causes or broken JSON (plan.md
risk R4), and responses take longer than a hosted model (risk R5). The plan handles this with schema validation
and one retry, a confidence threshold that sends results to "review required", short and sliced context, and a
replay mode with a recorded video as a fallback.

The biggest unknowns are technical, not design: whether the GPU is visible inside Docker Desktop Kubernetes
(R1), whether NetworkPolicy is enforced (R2), and whether the model fits with the observability stack and Gitea and
Argo CD in 16 GB of RAM (R3). These are what spikes S1 to S3 test.

## Consequences

- **Easier:** data sovereignty can be shown, not only claimed; no API keys or external accounts are needed; the
  demo works offline.
- **Harder:**
  - GPU is required for acceptable speed. Without it, the fallback is native Ollama on Windows (decision 4).
  - Models must be downloaded once. Risk R11: the model pull needs internet, so it uses a temporary NetworkPolicy
    exception in `pull-models.ps1`, or models are copied from local disk. The exception is removed afterward.
  - Memory and VRAM are tight. Plan.md risk R3 requires limits on all pods, 24 hour retention for Loki and
    Prometheus, and minimal installs.
  - If NetworkPolicy is not enforced (R2), the demo must say so. The policies are still written and validated with
    kubeconform, and the jury is told that production uses Calico or Cilium.
  - GPU metrics may not be collectable inside WSL2 (R12). The fallback is an exporter on Windows or a value derived
    from Ollama's `eval_duration`.
- **Revisit:** the embedding model and the vector dimension after the Phase 1b smoke test; the cluster mode after
  S1; the native Ollama fallback if S3 fails.

## Action items

1. [ ] Spike **S1**: Docker Desktop Kubernetes mode (`kubeadm` or `kind`); check that a locally built image runs with
   `imagePullPolicy: IfNotPresent`. Record the result in this ADR.
2. [ ] Spike **S2**: NetworkPolicy enforcement. Test default-deny with a `curl` attempt. If not enforced, try Calico.
   Record the result in this ADR.
3. [ ] Spike **S3**: GPU visible in a pod (NVIDIA device plugin, `nvidia-smi` test pod). Check whether
   `runtimeClassName: nvidia` is needed. If it fails, switch to the native Ollama fallback and record the host
   address that pods can reach.
4. [ ] Measure `qwen2.5:7b` q4_K_M and `bge-m3` in 12 GB VRAM, and compare `bge-m3` with `nomic-embed-text` (plan.md
   section 11). Record the vector dimension decision here.
5. [ ] `pull-models.ps1` with a temporary NetworkPolicy exception, or models loaded from local disk (risk R11).
6. [ ] `model-gateway` configuration: the only place that holds the Ollama address.
7. [ ] Set `ADR-0003` to `Accepted` only after S1 to S3 results are written into this document.

## Spike results (2026-12-12)

Details and evidence: `docs/spikes/phase1-spikes.md`.

- **S1 (cluster mode): kubeadm confirmed.** A locally built image runs with `imagePullPolicy: IfNotPresent` without a
  registry.
- **S2 (NetworkPolicy): not enforced** by Docker Desktop's networking. Calico v3.33.1 was tried and does not become the
  pod network on Docker Desktop (and its `mount-bpffs` init container fails), so it was removed. The risk R2 fallback
  applies: write and validate the policies with kubeconform, and state clearly in the demo that Calico or Cilium
  enforces them in production. `netpol-test.ps1` reports "not enforced" as a known result.
- **S3 (GPU): works in the cluster, without the native fallback**, but not with the stock device plugin. Docker
  Desktop's default runtime is `runc` and there is no `RuntimeClass nvidia`. The plugin and the Ollama pod both need
  hostPath mounts of `/usr/lib/wsl/lib`, `/usr/lib/wsl/drivers` and `/dev/dxg`, `privileged: true` and
  `LD_LIBRARY_PATH=/usr/lib/wsl/lib`. Ollama then reports `library=CUDA` and the node advertises `nvidia.com/gpu: 1`.
  The native Windows Ollama fallback (decision 4) stays documented for machines where this does not work.
- **Hardware correction (dev machine):** the RTX 4050 Laptop has **6 GB VRAM**, not 12 GB. Measured: `qwen2.5:3b`
  76.7 tokens/s, 2.2 GB; `nomic-embed-text` 768 dimensions, 0.34 GB. The 12 GB assumption holds only on the demo
  machine.
- **Model profiles:** `dev` (this laptop): `qwen2.5:3b` + `nomic-embed-text` (768). `demo` (teammate's RTX 4070, 12
  GB): `qwen2.5:7b` + `bge-m3` (1024). Model names, Ollama resources and the vector dimension are configuration, not
  hard-coded.
- **Open decision:** pgvector column size. `vector(768)` (dev) and `vector(1024)` (demo) are incompatible, so the
  knowledge-base schema must take the dimension from configuration and the index must be rebuilt when the profile
  changes. The 7B measurement (target at least 20 tokens/s) is still to be taken on the demo machine.
- **New risk R-VRAM:** VRAM on the development machine is half the plan's assumption. Mitigation: the profile switch,
  and always setting `num_predict` (an unbounded generation looped at about 230 tokens/s).
- Docker Desktop VM memory is 11 GB here (`.wslconfig`), below the recommended 16 GB (R3).
