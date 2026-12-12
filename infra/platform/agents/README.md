# Agents (stub) for KentOps

Namespace `kentops-ai`. One Deployment `agents` running `kentops/stub-agent:dev`
(source: `services/agents/stub_agent/`, image built from `services/agents/stub_agent/Dockerfile`).

**Owner:** Claude (stub). The real agent code is Mirac's and lives in `services/agents/kentops_agents/`.

## What it does

- Consumes `alerts.in` (Redis Stream, consumer group `agents`, see `contracts/streams.md`).
- Groups alerts per service in a 60 s window into incidents via the BFF `/internal` API.
- Pulls the last 5 minutes of logs from Loki and one PromQL range query from Prometheus, masks PII, and asks
  the model gateway (`POST /v1/chat`, never Ollama directly) for a root-cause JSON.
- Posts the analysis to `/internal/incidents/{id}/analysis`.

## Layout

- `deployment.yaml`: Deployment `agents` (1 replica, no ports, no Service, no Ingress). Restricted securityContext,
  requests and limits set.
- `networkpolicy.yaml`: egress only to bff, model-gateway and redis (namespace `kentops`) and to loki and
  prometheus (namespace `observability`). No internet egress.
- `kustomization.yaml`: the base. Apply with `kubectl --context docker-desktop apply -k infra/platform/agents`.

## Secrets (referenced, never written here)

- `redis-credentials` / `REDIS_PASSWORD`: required.
- `bff-internal-token` / `TOKEN`: optional. When absent the agent sends no `X-KentOps-Internal-Token` header.

The manager copies these into `kentops-ai`.

## Configuration

All settings are environment variables (see `services/agents/stub_agent/config.py`):
`REDIS_HOST`, `REDIS_PORT`, `REDIS_PASSWORD`, `BFF_URL`, `GATEWAY_URL`,
`LOKI_URL`, `PROMETHEUS_URL`, `INTERNAL_TOKEN`, `AGENT_NAME`, `GROUP_WINDOW_SECONDS`,
`REVIEW_CONFIDENCE_THRESHOLD`, `MAX_TOKENS`. No model names are configured here; the gateway owns them.

## Build and check

```powershell
docker build -f services/agents/stub_agent/Dockerfile -t kentops/stub-agent:dev services/agents
kubectl kustomize infra/platform/agents | C:\Users\berke\.kentops-tools\kc\kubeconform.exe -strict -ignore-missing-schemas -summary
```

NetworkPolicy is not enforced on Docker Desktop (no CNI).
