"""Runtime configuration read from environment variables (no model names here: the gateway owns them)."""

from __future__ import annotations

import os
from collections.abc import Mapping
from dataclasses import dataclass


@dataclass(frozen=True)
class Settings:
    redis_host: str
    redis_port: int
    redis_password: str | None
    bff_url: str
    gateway_url: str
    loki_url: str
    prometheus_url: str
    internal_token: str | None
    agent_name: str
    group_window_seconds: int
    review_confidence_threshold: float
    max_tokens: int

    @classmethod
    def from_env(cls, env: Mapping[str, str] | None = None) -> Settings:
        e = os.environ if env is None else env
        return cls(
            redis_host=e.get("REDIS_HOST", "redis.kentops.svc"),
            redis_port=int(e.get("REDIS_PORT", "6379")),
            redis_password=e.get("REDIS_PASSWORD") or None,
            bff_url=e.get("BFF_URL", "http://bff.kentops.svc:8080").rstrip("/"),
            gateway_url=e.get("GATEWAY_URL", "http://model-gateway.kentops.svc:8080").rstrip("/"),
            loki_url=e.get("LOKI_URL", "http://loki.observability.svc:3100").rstrip("/"),
            prometheus_url=e.get("PROMETHEUS_URL", "http://prometheus.observability.svc:9090").rstrip("/"),
            internal_token=e.get("INTERNAL_TOKEN") or None,
            agent_name=e.get("AGENT_NAME", "stub-agent"),
            group_window_seconds=int(e.get("GROUP_WINDOW_SECONDS", "60")),
            review_confidence_threshold=float(e.get("REVIEW_CONFIDENCE_THRESHOLD", "0.6")),
            max_tokens=int(e.get("MAX_TOKENS", "400")),
        )
