"""Shared test doubles for the stub agent: no network, no real Redis.

Imported by the test modules in this folder (pytest prepends this folder to sys.path).
"""

from __future__ import annotations

import json
import uuid
from collections.abc import Callable, Sequence
from dataclasses import dataclass, field
from typing import Any

import httpx
from kentops_agents.contracts import ChatMessage, ChatResponse
from kentops_agents.gateway.providers import LLMProvider
from stub_agent.analyzer import RootCauseAnalyzer
from stub_agent.bff import BffClient
from stub_agent.evidence import EvidenceCollector
from stub_agent.grouping import IncidentGrouper
from stub_agent.processor import AlertProcessor

BASE_EPOCH = 1_800_000_000.0
DEFAULT_LLM_TEXT = (
    '{"hypothesis": "Veritabani baglanti havuzunda sizinti var.", '
    '"plainSummaryTr": "Odeme servisi veritabani baglantilarini tuketti. Islemler yavaslad. '
    'Musteriler odeme yaparken gecikme yasiyor.", "confidence": 0.85}'
)


class FakeClock:
    def __init__(self, start: float = BASE_EPOCH) -> None:
        self.now = start

    def __call__(self) -> float:
        return self.now

    def advance(self, seconds: float) -> None:
        self.now += seconds


class FakeProvider(LLMProvider):
    """Records every chat call. Stands in for GatewayHttpProvider."""

    def __init__(self, text: str = DEFAULT_LLM_TEXT, fail: bool = False) -> None:
        self.text = text
        self.fail = fail
        self.calls: list[dict[str, Any]] = []

    def chat(
        self,
        messages: Sequence[ChatMessage],
        model: str | None = None,
        max_tokens: int = 512,
        json_mode: bool = False,
        agent: str = "agents",
        task: str = "generic",
    ) -> ChatResponse:
        self.calls.append(
            {"messages": list(messages), "max_tokens": max_tokens, "json_mode": json_mode, "agent": agent, "task": task}
        )
        if self.fail:
            raise httpx.ConnectError("gateway unreachable")
        return ChatResponse(text=self.text, model="test-model", local=True, tokens=1, latency_ms=1.0, gpu_ms=0.0)

    def embed(self, texts: Sequence[str], model: str | None = None, agent: str = "agents") -> list[list[float]]:
        return [[0.0] for _ in texts]

    def list_models(self) -> list[str]:
        return ["test-model"]

    @property
    def prompt_text(self) -> str:
        """Everything the model would see, joined (for masking assertions)."""
        return "\n".join(m.content for m in self.calls[-1]["messages"])


def loki_body(lines: list[str]) -> dict[str, Any]:
    values = [[str(BASE_EPOCH * 1e9 + i), line] for i, line in enumerate(lines)]
    return {"status": "success", "data": {"resultType": "streams", "result": [{"stream": {}, "values": values}] if lines else []}}


def prom_body(values: list[float]) -> dict[str, Any]:
    samples = [[BASE_EPOCH - 300 + i * 15, str(v)] for i, v in enumerate(values)]
    result = [{"metric": {}, "values": samples}] if values else []
    return {"status": "success", "data": {"resultType": "matrix", "result": result}}


def alert_payload(
    *,
    alert_id: str | None = None,
    service: str = "odeme-api",
    alertname: str = "OdemeDbPoolSaturation",
    status: str = "firing",
    severity: str = "critical",
    summary: str = "Odeme servisinde veritabani baglanti havuzu doldu",
) -> dict[str, Any]:
    return {
        "alertId": alert_id or str(uuid.uuid4()),
        "fingerprint": "fp-" + (alert_id or "x")[:8],
        "status": status,
        "alertname": alertname,
        "service": service,
        "team": "odeme",
        "severity": severity,
        "startsAt": "2026-12-12T10:00:00Z",
        "labels": {"alertname": alertname, "service": service, "team": "odeme", "severity": severity},
        "annotations": {"summary": summary, "description": "d", "runbook_id": "rb-1"},
    }


def envelope(payload: dict[str, Any], type_: str = "alert.firing") -> str:
    return json.dumps(
        {
            "schema": "kentops.alert.v1",
            "id": str(uuid.uuid4()),
            "ts": "2026-12-12T10:00:00Z",
            "type": type_,
            "payload": payload,
        }
    )


@dataclass
class BffState:
    calls: list[dict[str, Any]] = field(default_factory=list)
    fail_analysis_status: int | None = None
    next_incident_seq: int = 0
    incident_ids: list[str] = field(default_factory=list)


@dataclass
class Harness:
    processor: AlertProcessor
    clock: FakeClock
    llm: FakeProvider
    bff: BffState
    loki_requests: list[httpx.Request]
    prom_requests: list[httpx.Request]

    def posts(self, path_part: str) -> list[dict[str, Any]]:
        return [c for c in self.bff.calls if c["method"] == "POST" and path_part in c["path"]]

    def creates(self) -> list[dict[str, Any]]:
        return [c for c in self.bff.calls if c["method"] == "POST" and c["path"] == "/internal/incidents"]


def _bff_handler(state: BffState) -> Callable[[httpx.Request], httpx.Response]:
    def handle(request: httpx.Request) -> httpx.Response:
        body = json.loads(request.content) if request.content else None
        state.calls.append(
            {
                "method": request.method,
                "path": request.url.path,
                "headers": dict(request.headers),
                "body": body,
            }
        )
        if request.method == "POST" and request.url.path == "/internal/incidents":
            state.next_incident_seq += 1
            incident_id = str(uuid.UUID(int=state.next_incident_seq))
            state.incident_ids.append(incident_id)
            return httpx.Response(201, json={"id": incident_id, "number": state.next_incident_seq})
        if request.method == "POST" and request.url.path.endswith("/alerts"):
            return httpx.Response(200, json={})
        if request.method == "POST" and request.url.path.endswith("/analysis"):
            if state.fail_analysis_status is not None:
                return httpx.Response(state.fail_analysis_status, json={"title": "boom"})
            return httpx.Response(201, json={})
        return httpx.Response(404, json={})

    return handle


def make_harness(
    *,
    window_seconds: int = 60,
    threshold: float = 0.6,
    llm: FakeProvider | None = None,
    loki_filtered: list[str] | None = None,
    loki_plain: list[str] | None = None,
    loki_down: bool = False,
    prom_values: list[float] | None = None,
    prom_down: bool = False,
    internal_token: str | None = None,
    max_tokens: int = 400,
) -> Harness:
    clock = FakeClock()
    llm = llm or FakeProvider()
    bff_state = BffState()
    loki_requests: list[httpx.Request] = []
    prom_requests: list[httpx.Request] = []
    filtered = loki_filtered if loki_filtered is not None else ["2026-12-12 ERROR pool exhausted"]
    plain = loki_plain if loki_plain is not None else []
    values = prom_values if prom_values is not None else [0.2, 0.5, 0.9]

    def side_channel(request: httpx.Request) -> httpx.Response:
        if request.url.path == "/loki/api/v1/query_range":
            loki_requests.append(request)
            if loki_down:
                return httpx.Response(503, text="down")
            query = request.url.params.get("query", "")
            return httpx.Response(200, json=loki_body(filtered if "detected_level" in query else plain))
        if request.url.path == "/api/v1/query_range":
            prom_requests.append(request)
            if prom_down:
                return httpx.Response(500, text="down")
            return httpx.Response(200, json=prom_body(values))
        return httpx.Response(404)

    def router(request: httpx.Request) -> httpx.Response:
        if request.url.host == "bff.test":
            return _bff_handler(bff_state)(request)
        return side_channel(request)

    transport = httpx.MockTransport(router)
    http = httpx.Client(transport=transport)
    def no_sleep(_seconds: float) -> None:
        return None


    bff = BffClient(http, "http://bff.test", "stub-agent", internal_token, sleep=no_sleep)
    evidence = EvidenceCollector(http, "http://loki.test", "http://prom.test", clock=clock)
    analyzer = RootCauseAnalyzer(
        llm,
        agent_name="stub-agent",
        max_tokens=max_tokens,
        review_threshold=threshold,
        sleep=no_sleep,
    )
    processor = AlertProcessor(
        bff=bff,
        grouper=IncidentGrouper(window_seconds, clock=clock),
        evidence=evidence,
        analyzer=analyzer,
        window_seconds=window_seconds,
    )
    return Harness(processor, clock, llm, bff_state, loki_requests, prom_requests)
