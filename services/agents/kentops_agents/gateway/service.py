"""ModelGateway: single choke point for all LLM & embedding calls.

Responsibilities:
- Enforces 2nd-layer PII redaction before any text reaches a model.
- Supports local Ollama, cluster HTTP model-gateway (/v1/chat, /v1/embed), or MockProvider.
- Tracks latency, GPU ms, token usage, local % (always 100% local), and PII blocks.
"""

from __future__ import annotations

import os
from collections.abc import Sequence

from kentops_agents.contracts import ChatMessage, ChatResponse, ModelCallMetric
from kentops_agents.gateway.providers import (
    GatewayHttpProvider,
    LLMProvider,
    MockProvider,
    OllamaProvider,
)
from kentops_agents.skills.redact_pii import redact_pii


class ModelGateway:
    def __init__(self, provider: LLMProvider | None = None) -> None:
        if provider is not None:
            self._provider = provider
        else:
            mode = os.getenv("KENTOPS_LLM_PROVIDER", "mock").lower()
            if mode == "ollama":
                self._provider = OllamaProvider(
                    base_url=os.getenv("OLLAMA_BASE_URL", "http://localhost:11434"),
                    default_chat_model=os.getenv("OLLAMA_CHAT_MODEL", "qwen2.5:7b"),
                    default_embed_model=os.getenv("OLLAMA_EMBED_MODEL", "bge-m3"),
                )
            elif mode == "http":
                self._provider = GatewayHttpProvider(
                    base_url=os.getenv("MODEL_GATEWAY_URL", "http://model-gateway.kentops.svc:8080"),
                )
            else:
                self._provider = MockProvider()
        self._metrics: list[ModelCallMetric] = []

    def chat(
        self,
        task: str,
        messages: Sequence[ChatMessage],
        model: str | None = None,
        max_tokens: int = 512,
        json_mode: bool = False,
        agent: str = "agents",
    ) -> ChatResponse:
        sanitized: list[ChatMessage] = []
        pii_blocked = 0
        for msg in messages:
            res = redact_pii(msg.content)
            pii_blocked += res.redacted_count
            sanitized.append(ChatMessage(role=msg.role, content=res.text))

        response = self._provider.chat(
            messages=sanitized,
            model=model,
            max_tokens=max_tokens,
            json_mode=json_mode,
            agent=agent,
            task=task,
        )
        self._metrics.append(
            ModelCallMetric(
                agent=agent,
                task=task,
                model=response.model,
                local=response.local,
                tokens=response.tokens,
                latency_ms=response.latency_ms,
                gpu_ms=response.gpu_ms,
                cost_usd=response.cost_usd,
                pii_blocked_count=pii_blocked,
            )
        )
        return response

    def embed(
        self,
        texts: Sequence[str],
        model: str | None = None,
        agent: str = "agents",
    ) -> list[list[float]]:
        sanitized = [redact_pii(t).text for t in texts]
        return self._provider.embed(sanitized, model=model, agent=agent)

    def list_models(self) -> list[str]:
        return self._provider.list_models()

    def get_usage(self) -> dict[str, float | int]:
        total = len(self._metrics)
        if total == 0:
            return {
                "calls": 0,
                "local_pct": 100.0,
                "avg_latency_ms": 0.0,
                "total_gpu_ms": 0.0,
                "total_tokens": 0,
                "external_calls": 0,
                "pii_blocked_total": 0,
            }
        local_calls = sum(1 for m in self._metrics if m.local)
        return {
            "calls": total,
            "local_pct": round((local_calls / total) * 100.0, 1),
            "avg_latency_ms": round(sum(m.latency_ms for m in self._metrics) / total, 2),
            "total_gpu_ms": round(sum(m.gpu_ms for m in self._metrics), 2),
            "total_tokens": sum(m.tokens for m in self._metrics),
            "external_calls": total - local_calls,
            "pii_blocked_total": sum(m.pii_blocked_count for m in self._metrics),
        }
