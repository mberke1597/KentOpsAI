"""LLM & Embedding providers for ModelGateway (Ollama, cluster HTTP model-gateway, Mock)."""

from __future__ import annotations

import hashlib
import json
import math
import time
from abc import ABC, abstractmethod
from collections.abc import Sequence
from typing import ClassVar

import httpx

from kentops_agents.contracts import ChatMessage, ChatResponse


class LLMProvider(ABC):
    @abstractmethod
    def chat(
        self,
        messages: Sequence[ChatMessage],
        model: str | None = None,
        max_tokens: int = 512,
        json_mode: bool = False,
        agent: str = "agents",
        task: str = "generic",
    ) -> ChatResponse:
        ...

    @abstractmethod
    def embed(
        self,
        texts: Sequence[str],
        model: str | None = None,
        agent: str = "agents",
    ) -> list[list[float]]:
        ...

    @abstractmethod
    def list_models(self) -> list[str]:
        ...


class OllamaProvider(LLMProvider):
    """Calls local Ollama server directly (standalone dev on RTX 4070)."""

    def __init__(
        self,
        base_url: str = "http://localhost:11434",
        default_chat_model: str = "qwen2.5:7b",
        default_embed_model: str = "bge-m3",
        timeout_s: float = 60.0,
        keep_alive: str = "15m",
    ) -> None:
        self.base_url = base_url.rstrip("/")
        self.default_chat_model = default_chat_model
        self.default_embed_model = default_embed_model
        self.timeout_s = timeout_s
        self.keep_alive = keep_alive

    def chat(
        self,
        messages: Sequence[ChatMessage],
        model: str | None = None,
        max_tokens: int = 512,
        json_mode: bool = False,
        agent: str = "agents",
        task: str = "generic",
    ) -> ChatResponse:
        chosen = model or self.default_chat_model
        payload: dict[str, object] = {
            "model": chosen,
            "messages": [{"role": m.role, "content": m.content} for m in messages],
            "stream": False,
            "keep_alive": self.keep_alive,
            "options": {"num_predict": max_tokens, "temperature": 0.05, "seed": 42},
        }
        if json_mode:
            payload["format"] = "json"

        t0 = time.perf_counter()
        with httpx.Client(timeout=self.timeout_s) as client:
            resp = client.post(f"{self.base_url}/api/chat", json=payload)
            resp.raise_for_status()
            data = resp.json()
        latency_ms = (time.perf_counter() - t0) * 1000.0

        text = data.get("message", {}).get("content", "")
        tokens = int(data.get("prompt_eval_count", 0)) + int(data.get("eval_count", 0))
        gpu_ns = int(data.get("eval_duration", 0)) + int(data.get("prompt_eval_duration", 0))
        return ChatResponse(
            text=text,
            model=chosen,
            local=True,
            tokens=tokens,
            latency_ms=round(latency_ms, 2),
            gpu_ms=round(gpu_ns / 1_000_000.0, 2),
            cost_usd=0.0,
        )

    def embed(
        self,
        texts: Sequence[str],
        model: str | None = None,
        agent: str = "agents",
    ) -> list[list[float]]:
        chosen = model or self.default_embed_model
        with httpx.Client(timeout=self.timeout_s) as client:
            resp = client.post(
                f"{self.base_url}/api/embed",
                json={"model": chosen, "input": list(texts), "keep_alive": self.keep_alive},
            )
            resp.raise_for_status()
            data = resp.json()
        return data["embeddings"]

    def list_models(self) -> list[str]:
        with httpx.Client(timeout=5.0) as client:
            resp = client.get(f"{self.base_url}/api/tags")
            resp.raise_for_status()
            data = resp.json()
        return [m["name"] for m in data.get("models", [])]


class GatewayHttpProvider(LLMProvider):
    """Calls the cluster's model-gateway service (plan.md §5.4: POST /v1/chat, /v1/embed)."""

    def __init__(
        self,
        base_url: str = "http://model-gateway.kentops.svc:8080",
        timeout_s: float = 60.0,
    ) -> None:
        self.base_url = base_url.rstrip("/")
        self.timeout_s = timeout_s

    def chat(
        self,
        messages: Sequence[ChatMessage],
        model: str | None = None,
        max_tokens: int = 512,
        json_mode: bool = False,
        agent: str = "agents",
        task: str = "generic",
    ) -> ChatResponse:
        payload: dict[str, object] = {
            "agent": agent,
            "task": task,
            "messages": [{"role": m.role, "content": m.content} for m in messages],
            "maxTokens": max_tokens,
            "temperature": 0.05,
        }
        if json_mode:
            payload["format"] = "json"
        if model:
            payload["model"] = model

        with httpx.Client(timeout=self.timeout_s) as client:
            resp = client.post(f"{self.base_url}/v1/chat", json=payload)
            resp.raise_for_status()
            data = resp.json()

        tokens = int(data.get("promptTokens", 0)) + int(data.get("completionTokens", 0))
        return ChatResponse(
            text=data.get("text", ""),
            model=data.get("model", "local"),
            local=True,
            tokens=tokens,
            latency_ms=float(data.get("latencyMs", 0.0)),
            gpu_ms=float(data.get("gpuMs", 0.0)),
            cost_usd=0.0,
        )

    def embed(
        self,
        texts: Sequence[str],
        model: str | None = None,
        agent: str = "agents",
    ) -> list[list[float]]:
        payload: dict[str, object] = {"agent": agent, "texts": list(texts)}
        if model:
            payload["model"] = model
        with httpx.Client(timeout=self.timeout_s) as client:
            resp = client.post(f"{self.base_url}/v1/embed", json=payload)
            resp.raise_for_status()
            data = resp.json()
        return data["vectors"]

    def list_models(self) -> list[str]:
        with httpx.Client(timeout=5.0) as client:
            resp = client.get(f"{self.base_url}/v1/models")
            resp.raise_for_status()
            data = resp.json()
        if isinstance(data, list):
            return [str(x) for x in data]
        return [str(m) for m in data.get("models", [])]


class MockProvider(LLMProvider):
    """Deterministic local mock for unit tests & pipeline smoke tests (never used as AI accuracy proof)."""

    _CONCEPT_GROUPS: ClassVar[list[tuple[str, ...]]] = [
        ("connection", "pool", "leak", "hikari", "postgres", "db", "veritabani", "baglanti", "deploy"),
        ("tls", "ssl", "cert", "certificate", "sertifika", "handshake", "x509", "ca", "truststore", "secret"),
        ("pos", "bank", "banka", "circuit", "breaker", "resilience4j", "payment-gateway", "odeme"),
        ("cpu", "throttle", "spike", "saturation", "load", "parking", "otopark", "latency", "gecikme"),
        ("memory", "oom", "oomkilled", "heap", "gc", "ram"),
        ("502", "503", "504", "gateway", "ingress", "upstream", "reset", "proxy", "envoy", "nginx"),
    ]

    def chat(
        self,
        messages: Sequence[ChatMessage],
        model: str | None = None,
        max_tokens: int = 512,
        json_mode: bool = False,
        agent: str = "agents",
        task: str = "generic",
    ) -> ChatResponse:
        t0 = time.perf_counter()
        # Only this incident's own signals may drive the answer: system prompts list every category name
        # and past_incident evidence describes other incidents.
        combined = "\n".join(
            line
            for m in messages
            if m.role != "system"
            for line in m.content.splitlines()
            if "(past_incident," not in line
        ).lower()

        if "postmortem" in combined:
            text = (
                "## Olay Ozeti\n"
                "Belediye servislerinde tespit edilen kesinti, cok katmanli kanit korelasyonu ile "
                "sinirlandirilmis ve onayli runbook/GitOps PR sureciyle giderilmistir.\n\n"
                "## Kok Neden\n"
                "Toplanan telemetri ve degisiklik kayitlarina gore ana neden belirlenmistir.\n\n"
                "## Onleyici Aksiyonlar\n"
                "- Canliya alim oncesi otomatik saglik ve baglanti havuzu testleri eklenecek.\n"
                "- Altyapi/sertifika degisiklikleri tum bagimli servislere bildirilecek.\n"
            )
        elif "tls" in combined or "sertifika" in combined or "certificate" in combined or "x509" in combined:
            text = json.dumps(
                {
                    "hypothesis": "Alt katman proxy ve degisiklik kayitlari ortak TLS/CA sertifika uyumsuzlugunu gostermektedir.",
                    "plainSummaryTr": "Ortak sertifika degisikligi nedeniyle servisler arasi guvenli baglanti kurulamadi.",
                    "confidence": 0.86,
                    "root_cause_category": "tls_cert_change",
                },
                ensure_ascii=False,
            )
        elif "bank-pos" in combined or "circuit" in combined or "banka" in combined:
            text = json.dumps(
                {
                    "hypothesis": "Banka POS gecidindeki zaman asimi nedeniyle odeme servisinde devre kesici acilmistir.",
                    "plainSummaryTr": "Banka odeme gecidi gec yanit verdigi icin odeme islemleri aksadi.",
                    "confidence": 0.85,
                    "root_cause_category": "upstream_5xx",
                },
                ensure_ascii=False,
            )
        elif "connection" in combined or "pool" in combined or "leak" in combined or "hikari" in combined:
            text = json.dumps(
                {
                    "hypothesis": "Son deployment sonrasinda veritabani baglanti havuzunda sizinti olusmustur.",
                    "plainSummaryTr": "Yeni surum sonrasi veritabani baglantilari tukendigi icin servisler yavasladi.",
                    "confidence": 0.87,
                    "root_cause_category": "connection_leak",
                },
                ensure_ascii=False,
            )
        elif "oomkilled" in combined or "outofmemory" in combined:
            text = json.dumps(
                {
                    "hypothesis": "Bellek siniri asildigi icin pod OOMKilled ile yeniden basliyor.",
                    "plainSummaryTr": "Servisin bellegi tukendigi icin surekli yeniden basliyor.",
                    "confidence": 0.83,
                    "root_cause_category": "memory_oom",
                },
                ensure_ascii=False,
            )
        elif "cpu" in combined or "throttle" in combined or "spike" in combined:
            text = json.dumps(
                {
                    "hypothesis": "Serviste ani yuk artisi nedeniyle CPU doygunlugu olusmustur.",
                    "plainSummaryTr": "Yuksek islemci kullanimi nedeniyle yanit sureleri uzadi.",
                    "confidence": 0.81,
                    "root_cause_category": "cpu_saturation",
                },
                ensure_ascii=False,
            )
        else:
            text = json.dumps(
                {
                    "hypothesis": "Mevcut kanitlar kesin bir kok neden icin yetersiz; manuel inceleme gerekli.",
                    "plainSummaryTr": "Otomatik analiz kesin neden bulamadi; operator incelemesi gerekiyor.",
                    "confidence": 0.42,
                    "root_cause_category": "unknown",
                },
                ensure_ascii=False,
            )

        latency_ms = (time.perf_counter() - t0) * 1000.0
        tokens = max(32, len(combined) // 4 + len(text) // 4)
        return ChatResponse(
            text=text,
            model=model or "mock-qwen2.5:7b",
            local=True,
            tokens=tokens,
            latency_ms=round(latency_ms, 2),
            gpu_ms=0.0,
            cost_usd=0.0,
        )

    def embed(
        self,
        texts: Sequence[str],
        model: str | None = None,
        agent: str = "agents",
    ) -> list[list[float]]:
        vectors: list[list[float]] = []
        for t in texts:
            low = t.lower()
            vec = [0.0] * (len(self._CONCEPT_GROUPS) + 8)
            for idx, group in enumerate(self._CONCEPT_GROUPS):
                vec[idx] = sum(1.0 for kw in group if kw in low)
            digest = hashlib.sha256(low.encode("utf-8")).digest()
            for i in range(8):
                vec[len(self._CONCEPT_GROUPS) + i] = (digest[i] / 255.0) * 0.15
            norm = math.sqrt(sum(v * v for v in vec)) or 1.0
            vectors.append([v / norm for v in vec])
        return vectors

    def list_models(self) -> list[str]:
        return ["mock-qwen2.5:7b", "mock-bge-m3"]
