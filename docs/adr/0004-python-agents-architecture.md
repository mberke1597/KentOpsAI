# ADR-0004: Python Agents Architecture (Orchestrator, Multi-Step Monitoring, Scoped Suggestion, Pluggable Gateway)

**Status:** Proposed
**Date:** 2026-12-12
**Deciders:** Mirac Alademiroğlu (Agents Track), KentOps Team

## Context

`plan.md` assigns `services/agents/kentops_agents/` to the Python agents track (Track R) and leaves internal agent process structure and investigation design to Mirac (§11). Key requirements:

- Raw logs must never be dumped wholesale into an LLM prompt (strict context isolation).
- Opaque application errors (e.g., generic `502` or `timeout` with no explicit root cause in app logs) must still be diagnosable when clues exist in traces, shared infrastructure events, change events, or past incidents.
- Small local models (`qwen2.5:7b` on RTX 4070 **8 GB VRAM**, verified via `nvidia-smi`) are unreliable in free-form agentic tool-calling loops and degrade under high concurrent request volume.
- Remediation follows GitOps PRs (`plan.md` §0, §5.6) — agents never execute cluster mutations directly, but proposed PR changes and runbook steps still require deterministic safety validation before reaching operators.
- Accuracy must be measured on blind ground-truth datasets (such as `loggen/generate_ispark.py` + `*.labels.json`) without leaking labels to the agents.

## Decision

1. **Single-process modular deployment (`services/agents/kentops_agents/`):**
   - `Orchestrator` coordinates two isolated subagents (`monitoring`, `suggestion`) plus `postmortem` in one Python deployment (with clean module boundaries so any subagent can be split later if needed).
2. **Code-controlled multi-step investigation in `monitoring`:**
   - **Stage 1 (Fast Correlation):** Deterministic time window + service/shared-infra topology + `bge-m3` embedding similarity groups alarm storms in milliseconds without firing one LLM call per alert.
   - **Stage 2 (Layered Investigation):** Instead of a free-form tool loop, `monitoring` traverses a fixed, budgeted sequence of observability layers:
     1. `app_log` (ERROR/WARN only, deduplicated, PII-masked)
     2. `trace` (failure hop discovery)
     3. `infra_event` (shared infrastructure / proxy / K8s events)
     4. `change_event` (cluster-wide deploys, config/secret/cert changes)
     5. `past_incident` (episodic memory via `pgvector` / `v_approved_knowledge`)
   - An optional LLM gate checks after each layer whether the root cause is already visible; otherwise it proceeds to the next layer. One final LLM synthesis call produces `{hypothesis, plainSummaryTr, confidence, root_cause_category, evidence_ids}` with defensive JSON/ID validation.
3. **Strict context isolation in `suggestion`:**
   - `SuggestionSubagent` has **no access** to `TelemetryBackend` or raw logs. It accepts only `RootCauseResult`.
   - Retrieves approved runbooks and skill cards (`v_approved_knowledge`), validates every runbook command and GitOps Fix PR target (`infra/city-manifests/**`, `kustomization.yaml` / `configmap` only) with deterministic **Security Guard** rules (`allowed` / `needs_approval` / `blocked`).
4. **Pluggable `gateway/` interface (`chat()`, `embed()`, `list_models()`, `get_usage()`):**
   - Supports `mock` (unit tests / emergency fallback), `ollama` (standalone local GPU dev), and `http` (cluster `model-gateway` `/v1/chat` & `/v1/embed` per `plan.md` §5.4).
   - Applies 2nd-layer deterministic PII redaction (TCKN with checksum, IBAN, phone, email, IPv4, Turkish plate).
5. **Blind evaluation harness:**
   - Agents are evaluated directly against `loggen/` JSONL + `*.labels.json` outputs and custom blind scenarios without ever passing ground-truth labels to the orchestrator or LLM.

## Consequences

- **Easier:** Reliable structured output on `qwen2.5:7b` (8 GB VRAM); fast development independent of cluster/BFF availability; provable context isolation and PII safety; measurable accuracy on `loggen` overlapping scenarios (connection leak + bank POS timeout).
- **Harder / Coordination needed:** Final JSON field alignment with `contracts/` v1 (camelCase `CamelModel` alias serialization is already built into `contracts.py` to minimize friction).
- **Hardware note:** Local RTX 4070 has **8 GB VRAM** (not 12 GB as initially noted in `plan.md` §0). `qwen2.5:7b` (~4.7 GB) + `bge-m3` (~1.2 GB) fit together, but `OLLAMA_CONTEXT_LENGTH` and `OLLAMA_NUM_PARALLEL` must be tuned during Phase 1b smoke tests to avoid VRAM spillover.
