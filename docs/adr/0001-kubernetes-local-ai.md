# ADR-0001: Run KentOps on Kubernetes, with the local AI in its own pod

**Status:** Proposed
**Date:** 2026-12-12
**Deciders:** KentOps team (backend, frontend, platform)

## Context

KentOps AI is an AIOps operations center for municipal services (see `spec.md`). The team builds the
backend, the frontend and the platform (Docker/Kubernetes). Constraints:

- Hackathon timeline: the platform must come up with one command on a laptop.
- The LLM must run inside the platform (Ollama: Qwen2.5 / Llama). Raw logs never leave the cluster.
- The jury should see real remediation, not a mock-up: "rollback the bad deployment" must actually happen.
- A local model needs a lot of memory (3B ≈ 2–3 GB, 7B q4 ≈ 5–6 GB) and may or may not have a GPU.

## Decision

Run everything on a **local Kubernetes cluster (k3d, or Docker Desktop Kubernetes)**, deployed with **Helm or Kustomize**.
Use 5 namespaces:

| Namespace | Workloads |
|---|---|
| `kentops` | `web`, `kentops-api` (×2), `agent-worker`, `model-gateway`, `executor`, `redis` |
| `kentops-ai` | `ollama` (StatefulSet + PVC for model files) |
| `data` | `postgres` with pgvector (StatefulSet + PVC) |
| `observability` | `otel-collector`, `prometheus`, `alertmanager`, `loki`, `grafana` |
| `demo-city` | `citizen-app`, `parking`, `payment`, `chaos-gen` (the simulated municipal services) |

**The local AI runs in its own pod (`ollama`), not inside the API pod.** Only `model-gateway` may call it
(enforced by NetworkPolicy). `model-gateway` is also the only pod allowed to reach the internet, and only
with masked summaries.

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

### Option B: Local Kubernetes (k3d / Docker Desktop) ← chosen
| Dimension | Assessment |
|---|---|
| Complexity | Medium |
| Cost | Free; needs a 16 GB+ RAM laptop |
| Scalability | Replicas, HPA, separate scaling for AI and API |
| Team familiarity | Medium |

**Pros:** the executor performs real remediation through the Kubernetes API (rollout undo/restart/scale), with RBAC limiting it to `demo-city`; NetworkPolicy *proves* the data-sovereignty claim; the same manifests run on a city's on-prem cluster.
**Cons:** more YAML; GPU passthrough inside k3d on Windows/WSL2 is fragile (see Consequences).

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
Kubernetes overhead: plan for qwen2.5:3b on CPU by default and 7B only when a GPU is available.

## Consequences

- **Easier:** real remediation demo; enforcing "only model-gateway leaves the cluster"; scaling API and AI separately; moving to a city's on-prem cluster.
- **Harder:** local setup (k3d + ingress + PVCs); debugging across pods (use OTel traces on our own services too).
- **Revisit:** GPU (NVIDIA device plugin) if a GPU machine is available; Redis vs Postgres outbox as the queue; keep a `docker-compose.yml` as a fallback in case the cluster fails on demo day.

## Action items

1. [ ] `infra/k3d-cluster.yaml` + `make up` (cluster, ingress-nginx, namespaces)
2. [ ] Helm chart / Kustomize base for the 5 namespaces; default-deny NetworkPolicies
3. [ ] `ollama` StatefulSet + PVC + init job that pulls `qwen2.5:3b` and an embedding model
4. [ ] `postgres` (pgvector image) StatefulSet + migrations job
5. [ ] `kentops-api` (ASP.NET Core, REST + SignalR, Redis backplane), `agent-worker`, `model-gateway`, `executor` images
6. [ ] `executor` ServiceAccount with a Role limited to `demo-city` deployments (get/list/patch), never delete
7. [ ] Observability stack + Alertmanager webhook → `kentops-api`
8. [ ] `demo-city` services with OTel SDK + `chaos-gen` scenarios (bad deploy → connection leak)
9. [ ] Fallback `docker-compose.yml` for demo day
