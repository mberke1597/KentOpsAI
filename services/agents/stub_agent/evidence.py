"""Evidence collection: Loki log lines and one Prometheus range query, summarized and PII-masked before use."""

from __future__ import annotations

import json
import logging
import math
import time
from collections.abc import Callable
from dataclasses import dataclass, field

import httpx
from kentops_agents.skills.redact_pii import redact_pii

log = logging.getLogger("stub_agent.evidence")

LOOKBACK_SECONDS = 300
LOG_LIMIT = 20
LOG_LINE_MAX_CHARS = 300
PROM_STEP_SECONDS = 15
LOG_FILTER = '| detected_level=~"(?i)error|warn.*"'


def promql_for(alertname: str, service: str) -> str:
    svc = json.dumps(service)  # quoted and escaped label value
    if alertname == "OdemeDbPoolSaturation":
        return (
            f"max(db_client_connection_count{{service_name={svc},db_client_connection_state=\"used\"}}) / "
            f"max(db_client_connection_max{{service_name={svc}}})"
        )
    if alertname in ("OdemeHighErrorRate", "IstanbulkartQrTokenStoreErrors"):
        return (
            f"sum(rate(http_server_request_duration_seconds_count{{service_name={svc},"
            f"http_response_status_code=~\"5..\"}}[1m])) / "
            f"sum(rate(http_server_request_duration_seconds_count{{service_name={svc}}}[1m]))"
        )
    if alertname == "OdemeLatencyHigh":
        return (
            f"histogram_quantile(0.95, sum by (le)(rate(http_server_request_duration_seconds_bucket"
            f"{{service_name={svc}}}[1m])))"
        )
    return f"sum(rate(http_server_request_duration_seconds_count{{service_name={svc}}}[1m]))"


@dataclass(frozen=True)
class SeriesSummary:
    points: int
    first: float
    minimum: float
    maximum: float
    last: float
    trend: str  # rising | falling | flat


def summarize_series(values: list[tuple[float, float]]) -> SeriesSummary | None:
    """Reduce a range-query series to a handful of numbers. Raw samples never reach the prompt."""
    clean = [v for _, v in values if math.isfinite(v)]
    if not clean:
        return None
    first, last = clean[0], clean[-1]
    if first == 0:
        trend = "flat" if last == 0 else ("rising" if last > 0 else "falling")
    else:
        change = (last - first) / abs(first)
        trend = "rising" if change > 0.05 else ("falling" if change < -0.05 else "flat")
    return SeriesSummary(
        points=len(clean),
        first=first,
        minimum=min(clean),
        maximum=max(clean),
        last=last,
        trend=trend,
    )


def _parse_samples(raw: list[list[object]]) -> list[tuple[float, float]]:
    samples: list[tuple[float, float]] = []
    for pair in raw:
        if len(pair) != 2:
            continue
        try:
            samples.append((float(pair[0]), float(str(pair[1]))))  # type: ignore[arg-type]
        except (TypeError, ValueError):
            continue
    return samples


def _truncate(line: str) -> str:
    return line if len(line) <= LOG_LINE_MAX_CHARS else line[:LOG_LINE_MAX_CHARS]


@dataclass
class Evidence:
    log_lines: list[str] = field(default_factory=list)
    log_scope: str = "none"  # error|warn | all | none
    log_status: str = "ok"  # ok | unavailable
    metric_text: str = ""
    metric_status: str = "ok"  # ok | unavailable | no-data
    masked_count: int = 0


class EvidenceCollector:
    def __init__(
        self,
        http: httpx.Client,
        loki_url: str,
        prometheus_url: str,
        clock: Callable[[], float] = time.time,
    ) -> None:
        self._http = http
        self._loki_url = loki_url.rstrip("/")
        self._prom_url = prometheus_url.rstrip("/")
        self._clock = clock

    def collect(self, service: str, alertname: str) -> Evidence:
        now = self._clock()
        evidence = Evidence()

        lines, scope, status = self._loki_lines(service, now)
        evidence.log_scope, evidence.log_status = scope, status
        # Mask first, then truncate: a PII value cut at the 300-char boundary must not survive half-masked.
        evidence.log_lines = [_truncate(self._mask(line, evidence)) for line in lines]

        try:
            text, metric_status = self._metric_text(service, alertname, now)
            evidence.metric_text = self._mask(text, evidence)
            evidence.metric_status = metric_status
        except (httpx.HTTPError, ValueError, AttributeError, TypeError) as exc:
            log.warning("prometheus query failed (%s)", type(exc).__name__)
            evidence.metric_status = "unavailable"
        return evidence

    @staticmethod
    def _mask(text: str, evidence: Evidence) -> str:
        result = redact_pii(text)
        evidence.masked_count += result.redacted_count
        return result.text

    def _loki_lines(self, service: str, now: float) -> tuple[list[str], str, str]:
        selector = f"{{service_name={json.dumps(service)}}}"
        attempts = (
            (f"{selector} {LOG_FILTER}", "error|warn"),
            (selector, "all"),
        )
        failures = 0
        for query, scope in attempts:
            try:
                lines = self._loki_query(query, now)
            except (httpx.HTTPError, ValueError, AttributeError, TypeError) as exc:
                failures += 1
                log.warning("loki query failed (%s)", type(exc).__name__)
                continue
            if lines:
                return lines, scope, "ok"
        status = "unavailable" if failures == len(attempts) else "ok"
        return [], "none", status

    def _loki_query(self, query: str, now: float) -> list[str]:
        resp = self._http.get(
            f"{self._loki_url}/loki/api/v1/query_range",
            params={
                "query": query,
                "start": str(int((now - LOOKBACK_SECONDS) * 1e9)),
                "end": str(int(now * 1e9)),
                "limit": str(LOG_LIMIT),
                "direction": "backward",
            },
        )
        resp.raise_for_status()
        data = resp.json().get("data", {})
        lines: list[str] = []
        for stream in data.get("result", []):
            for pair in stream.get("values", []):
                if len(pair) == 2:
                    lines.append(str(pair[1]))
        return lines[:LOG_LIMIT]

    def _metric_text(self, service: str, alertname: str, now: float) -> tuple[str, str]:
        query = promql_for(alertname, service)
        resp = self._http.get(
            f"{self._prom_url}/api/v1/query_range",
            params={
                "query": query,
                "start": str(now - LOOKBACK_SECONDS),
                "end": str(now),
                "step": str(PROM_STEP_SECONDS),
            },
        )
        resp.raise_for_status()
        result = resp.json().get("data", {}).get("result", [])
        samples: list[tuple[float, float]] = []
        if result:
            samples = _parse_samples(result[0].get("values", []))
        summary = summarize_series(samples)
        if summary is None:
            return f"metric query {query}: no data in the last 5 minutes", "no-data"
        return (
            f"metric query: {query}; window=5m step=15s; points={summary.points} "
            f"first={summary.first:.4g} min={summary.minimum:.4g} max={summary.maximum:.4g} "
            f"last={summary.last:.4g} trend={summary.trend}"
        ), "ok"
