# ADR-0001: Run KentOps on Kubernetes, with the local AI in its own pod

**Status:** Accepted, partially superseded by ADR-0002/0003
**Date:** 2026-12-12
**Deciders:** KentOps team (backend, frontend, platform)

> **Partially superseded.** The following parts of this ADR are no longer current:
> - the `executor` component and remediation through the Kubernetes API: superseded by [ADR-0002](0002-gitops-remediation.md) (GitOps pull requests);
> - the k3d cluster, the `qwen2.5:3b` / CPU-only model assumptions and the internet path from `model-gateway`: superseded by [ADR-0003](0003-local-only-models-and-platform.md) (Docker Desktop Kubernetes, `qwen2.5:7b` on GPU, local-only models).
>
> Parts marked with an inline note below are superseded. The rest of this ADR still applies.

## Context

KentOps AI is an AIOps operations center for municipal services (see `spec.md`). The team builds the
backend, the frontend and the platform (Docker/Kubernetes). Constraints:

- Hackathon timeline: the platform must come up with one command on a laptop.
- The LLM must run inside the platform (Ollama: Qwen2.5 / Llama). Raw logs never leave the cluster.
- The jury should see real remediation, not a mock-up: "rollback the bad deployment" must actually happen.
- A local model needs a lot of memory (3B ≈ 2–3 GB, 7B q4 ≈ 5–6 GB) and may or may not have a GPU.

## Decision

Run everything on a **local Kubernetes cluster (k3d, or Docker Desktop Kubernetes)**, deployed with **Helm or Kustomize**. *(Superseded by ADR-0003: Docker Desktop Kubernetes only, single node.)*
Use 5 namespaces:

| Namespace | Workloads |
|---|---|
| `kentops` | `web`, `kentops-api` (×2), `agent-worker`, `model-gateway`, `executor` *(Superseded by ADR-0002: no executor)*, `redis` |
| `kentops-ai` | `ollama` (StatefulSet + PVC for model files) |
| `data` | `postgres` with pgvector (StatefulSet + PVC) |
| `observability` | `otel-collector`, `prometheus`, `alertmanager`, `loki`, `grafana` |
| `demo-city` | `citizen-app`, `parking`, `payment`, `chaos-gen` (the simulated municipal services) |

**The local AI runs in its own pod (`ollama`), not inside the API pod.** Only `model-gateway` may call it
(enforced by NetworkPolicy). `model-gateway` is also the only pod allowed to reach the internet, and only
with masked summaries. *(Superseded by ADR-0003: no AI component may reach the internet; no external LLM.)*

## Options considered

### Option A: Docker Compose only
| Dimension | Assessment |
|---|---|
| Complexity | Low |
| Cost | Free, runs on any laptop |
| Scalability | None (one host, no replicas) |
| Team familiarity | High |

**Pros:** fastest to set up, easiest to debug.
**Cons:** no real "rollout undo" to demonstrate; no NetworkPolicy, so the claim that raw logs stay inside cannot be enforced or shown; does not look like a municipal production environment.

### Option B: Local Kubernetes (k3d / Docker Desktop) ← chosen *(k3d part superseded by ADR-0003; Docker Desktop Kubernetes only)*
| Dimension | Assessment |
|---|---|
| Complexity | Medium |
| Cost | Free; needs a 16 GB+ RAM laptop |
| Scalability | Replicas, HPA, separate scaling for AI and API |
| Team familiarity | Medium |

**Pros:** the executor performs real remediation through the Kubernetes API (rollout undo/restart/scale), with RBAC limiting it to `demo-city` *(Superseded by ADR-0002: remediation is a GitOps PR)*; NetworkPolicy *proves* the data-sovereignty claim; the same manifests run on a city's on-prem cluster.
**Cons:** more YAML; GPU passthrough inside k3d on Windows/WSL2 is fragile (see Consequences). *(Superseded by ADR-0003: k3d is dropped; GPU path is Docker Desktop Kubernetes with the NVIDIA device plugin, to be verified in spike S3.)*

### Option C: Managed cloud Kubernetes (AKS/GKE/EKS)
| Dimension | Assessment |
|---|---|
| Complexity | Medium–High |
| Cost | GPU nodes are expensive; needs credits |
| Scalability | High |
| Team familiarity | Low–Medium |

**Pros:** real GPUs, closest to production.
**Cons:** cost, setup time, and "the logs are in a foreign cloud" contradicts the pitch unless it is a Turkish/on-prem region.

### Sub-decision: where the model runs
| Option | Verdict |
|---|---|
| Ollama as a sidecar in the `agent-worker` pod | Rejected: every worker replica would load its own 5 GB model; restarting the worker reloads the model |
| Ollama in its own pod behind `model-gateway` | **Chosen:** scales independently, PVC caches the models, one place to enforce masking and count costs |

## Trade-off analysis

Compose is faster to build, but the two strongest demo moments, *real rollback* and *provable data sovereignty*,
both depend on Kubernetes features (Deployments + RBAC, NetworkPolicy). The extra YAML cost is about half a day.
Managed cloud buys GPUs but weakens the KVKK story and costs money. The memory budget is the real limit, not
Kubernetes overhead: plan for qwen2.5:3b on CPU by default and 7B only when a GPU is available. *(Superseded by ADR-0003: the target is `qwen2.5:7b` (q4_K_M) on the RTX 4070; the 3B/CPU default no longer applies.)*

## Consequences

- **Easier:** real remediation demo; enforcing "only model-gateway leaves the cluster"; scaling API and AI separately; moving to a city's on-prem cluster.
- **Harder:** local setup (k3d *(superseded by ADR-0003)* + ingress + PVCs); debugging across pods (use OTel traces on our own services too).
- **Revisit:** GPU (NVIDIA device plugin) if a GPU machine is available; Redis vs Postgres outbox as the queue; keep a `docker-compose.yml` as a fallback in case the cluster fails on demo day.

## Action items

1. [ ] `infra/k3d-cluster.yaml` + `make up` (cluster, ingress-nginx, namespaces) *(Superseded by ADR-0003: Docker Desktop Kubernetes, no k3d)*
2. [ ] Helm chart / Kustomize base for the 5 namespaces; default-deny NetworkPolicies
3. [ ] `ollama` StatefulSet + PVC + init job that pulls `qwen2.5:3b` and an embedding model *(Superseded by ADR-0003: `qwen2.5:7b` and `bge-m3`)*
4. [ ] `postgres` (pgvector image) StatefulSet + migrations job
5. [ ] `kentops-api` (ASP.NET Core, REST + SignalR, Redis backplane), `agent-worker`, `model-gateway`, `executor` images *(`executor` superseded by ADR-0002)*
6. [ ] `executor` ServiceAccount with a Role limited to `demo-city` deployments (get/list/patch), never delete *(Superseded by ADR-0002)*
7. [ ] Observability stack + Alertmanager webhook → `kentops-api`
8. [ ] `demo-city` services with OTel SDK + `chaos-gen` scenarios (bad deploy → connection leak)
9. [ ] Fallback `docker-compose.yml` for demo day
