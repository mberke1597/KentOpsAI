"""Root-cause call through the model gateway (GatewayHttpProvider), with retries and a fallback on failure."""

from __future__ import annotations

import logging
import time
from collections.abc import Callable, Sequence

import httpx
from kentops_agents.contracts import ChatMessage
from kentops_agents.gateway.providers import LLMProvider

from stub_agent.analysis import AnalysisResult, fallback_analysis, parse_analysis
from stub_agent.retry import with_retries

log = logging.getLogger("stub_agent.analyzer")

TASK_NAME = "root-cause"


class RootCauseAnalyzer:
    def __init__(
        self,
        provider: LLMProvider,
        *,
        agent_name: str,
        max_tokens: int,
        review_threshold: float,
        sleep: Callable[[float], None] = time.sleep,
    ) -> None:
        self._provider = provider
        self._agent = agent_name
        self._max_tokens = max_tokens
        self._threshold = review_threshold
        self._sleep = sleep

    def analyze(self, messages: Sequence[ChatMessage]) -> tuple[AnalysisResult, str]:
        """Returns the analysis and the model name reported by the gateway ("unavailable" if no answer)."""
        try:
            resp = with_retries(
                lambda: self._provider.chat(
                    messages,
                    max_tokens=self._max_tokens,
                    json_mode=True,
                    agent=self._agent,
                    task=TASK_NAME,
                ),
                sleep=self._sleep,
                what="gateway chat",
            )
        except (httpx.HTTPError, ValueError) as exc:
            log.warning("gateway call failed (%s); posting fallback analysis", type(exc).__name__)
            return fallback_analysis(), "unavailable"

        parsed = parse_analysis(resp.text, self._threshold)
        if parsed is None:
            log.warning("model output was not a usable JSON analysis; posting fallback analysis")
            return fallback_analysis(), resp.model
        return parsed, resp.model
