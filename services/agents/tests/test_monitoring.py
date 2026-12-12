from __future__ import annotations

import json
from collections.abc import Sequence
from datetime import UTC, datetime

import httpx

from kentops_agents.contracts import (
    ChatMessage,
    ChatResponse,
    ServiceNode,
    ServiceTopology,
    TaskEnvelope,
)
from kentops_agents.gateway import LLMProvider, MockProvider, ModelGateway
from kentops_agents.skills import InMemoryTelemetryBackend, PastIncidentStore
from kentops_agents.subagents import MonitoringSubagent


class FakeProvider(LLMProvider):
    def __init__(self, responses: list[str]) -> None:
        self._responses = list(responses)
        self._idx = 0
        self.recorded_messages: list[list[ChatMessage]] = []
        self._mock = MockProvider()

    def chat(
        self,
        messages: Sequence[ChatMessage],
        model: str | None = None,
        max_tokens: int = 512,
        json_mode: bool = False,
        agent: str = "agents",
        task: str = "generic",
    ) -> ChatResponse:
        self.recorded_messages.append(list(messages))
        text = self._responses[min(self._idx, len(self._responses) - 1)]
        self._idx += 1
        return ChatResponse(
            text=text,
            model="fake-qwen2.5:7b",
            local=True,
            tokens=100,
            latency_ms=1.0,
        )

    def embed(
        self,
        texts: Sequence[str],
        model: str | None = None,
        agent: str = "agents",
    ) -> list[list[float]]:
        return self._mock.embed(texts, model=model, agent=agent)

    def list_models(self) -> list[str]:
        return ["fake-qwen2.5:7b"]


def _make_env_and_backend(extra_message: str = "DB timeout") -> tuple[TaskEnvelope, InMemoryTelemetryBackend]:
    topo = ServiceTopology(
        services={
            "payment": ServiceNode(name="payment", shared_infra=["postgres-main"]),
        }
    )
    records = [
        {
            "layer": "app_log",
            "service": "payment",
            "timestamp": "2026-12-12T14:32:00Z",
            "level": "ERROR",
            "message": extra_message,
        },
        {
            "layer": "trace",
            "service": "payment",
            "timestamp": "2026-12-12T14:32:05Z",
            "level": "ERROR",
            "message": "span postgres-main timed out",
        },
    ]
    backend = InMemoryTelemetryBackend(records=records, topology=topo)
    env = TaskEnvelope(
        incident_id="INC-0001",
        services=["payment"],
        alert_summaries=["payment HighLatency"],
        window_start=datetime(2026, 12, 12, 14, 20, 0, tzinfo=UTC),
        window_end=datetime(2026, 12, 12, 14, 40, 0, tzinfo=UTC),
    )
    return env, backend


def test_gating_stops_early_after_first_layer() -> None:
    fake = FakeProvider(
        [
            json.dumps({"root_cause_visible": True, "reason": "App log yeterli"}),
            json.dumps(
                {
                    "hypothesis": "Pool leak",
                    "plainSummaryTr": "Havuz sizintisi",
                    "confidence": 0.9,
                    "root_cause_category": "connection_leak",
                    "evidence_ids": ["app_log-1"],
                }
            ),
        ]
    )
    gw = ModelGateway(provider=fake)
    env, backend = _make_env_and_backend()
    agent = MonitoringSubagent(gw, backend, PastIncidentStore(gw), use_llm_gating=True)
    res = agent.investigate(env)

    assert len(res.investigation_trace) == 1
    assert res.investigation_trace[0].skill_called == "get_app_logs"
    assert res.confidence == 0.9
    assert res.needs_review is False


def test_corrupt_json_sets_needs_review_and_zero_confidence() -> None:
    fake = FakeProvider(["bu json degil"])
    gw = ModelGateway(provider=fake)
    env, backend = _make_env_and_backend()
    agent = MonitoringSubagent(gw, backend, PastIncidentStore(gw), use_llm_gating=False)
    res = agent.investigate(env)

    assert res.needs_review is True
    assert res.confidence == 0.0
    assert res.root_cause_category == "unknown"


def test_hallucinated_evidence_id_is_filtered_and_invalid_category_becomes_unknown() -> None:
    fake = FakeProvider(
        [
            json.dumps(
                {
                    "hypothesis": "Garip hata",
                    "confidence": 0.4,
                    "root_cause_category": "alien_attack",
                    "evidence_ids": ["app_log-1", "uydurma-99"],
                }
            )
        ]
    )
    gw = ModelGateway(provider=fake)
    env, backend = _make_env_and_backend()
    agent = MonitoringSubagent(gw, backend, PastIncidentStore(gw), use_llm_gating=False)
    res = agent.investigate(env)

    assert res.root_cause_category == "unknown"
    assert res.needs_review is True
    assert all(ev.evidence_id != "uydurma-99" for ev in res.evidence)
    assert res.evidence[0].evidence_id == "app_log-1"


def test_pii_is_redacted_and_prompt_injection_guard_present() -> None:
    fake = FakeProvider(
        [
            json.dumps(
                {
                    "hypothesis": "Pool leak",
                    "confidence": 0.85,
                    "root_cause_category": "connection_leak",
                    "evidence_ids": ["app_log-1"],
                }
            )
        ]
    )
    gw = ModelGateway(provider=fake)
    env, backend = _make_env_and_backend(
        "Kullanici 10000000146 ali@ibb.istanbul IBAN TR33 0006 1005 1978 6457 8413 26 hatasi"
    )
    agent = MonitoringSubagent(gw, backend, PastIncidentStore(gw), use_llm_gating=False)
    agent.investigate(env)

    all_sent = "\n".join(m.content for batch in fake.recorded_messages for m in batch)
    assert "10000000146" not in all_sent
    assert "ali@ibb.istanbul" not in all_sent
    assert "TR33 0006 1005 1978 6457 8413 26" not in all_sent

    sys_msg = fake.recorded_messages[0][0].content
    user_msg = fake.recorded_messages[0][1].content
    assert "VERIDIR" in sys_msg or "VERİDİR" in sys_msg or "DATA" in sys_msg
    assert "<evidence>" in user_msg and "</evidence>" in user_msg


class FailingProvider(FakeProvider):
    def chat(self, messages: Sequence[ChatMessage], **kwargs: object) -> ChatResponse:  # type: ignore[override]
        raise httpx.ConnectError("model server down")


def test_model_call_failure_ends_in_manual_review_instead_of_crashing() -> None:
    gw = ModelGateway(provider=FailingProvider([""]))
    env, backend = _make_env_and_backend()
    res = MonitoringSubagent(gw, backend, PastIncidentStore(gw)).investigate(env)

    assert res.needs_review is True
    assert res.confidence == 0.0
    assert len(res.investigation_trace) >= 2


def test_mock_answer_ignores_category_names_in_system_prompt() -> None:
    messages = [
        ChatMessage(role="system", content="tls_cert_change, connection_leak, memory_oom"),
        ChatMessage(role="user", content="HikariPool connection leak"),
    ]
    assert json.loads(MockProvider().chat(messages).text)["root_cause_category"] == "connection_leak"


def test_change_events_are_read_even_when_app_logs_fill_the_budget() -> None:
    env, _ = _make_env_and_backend()
    records = [
        {"layer": "app_log", "service": "payment", "timestamp": "2026-12-12T14:32:00Z",
         "level": "ERROR", "message": f"error {i}"}
        for i in range(100)
    ]
    records.append(
        {"layer": "change_event", "service": "cicd", "timestamp": "2026-12-12T14:30:00Z",
         "level": "INFO", "message": "Rolling update payment 1.0 -> 1.1"}
    )
    backend = InMemoryTelemetryBackend(records=records, topology=ServiceTopology(services={}))
    gw = ModelGateway(provider=FakeProvider(["{}"]))
    res = MonitoringSubagent(gw, backend, PastIncidentStore(gw)).investigate(env)

    assert any(ev.layer == "change_event" for ev in res.evidence)
    assert len(res.evidence) <= env.max_log_lines


def test_unknown_category_needs_review_even_with_high_confidence() -> None:
    fake = FakeProvider(['{"confidence": 0.95, "root_cause_category": "unknown"}'])
    gw = ModelGateway(provider=fake)
    env, backend = _make_env_and_backend()
    res = MonitoringSubagent(gw, backend, PastIncidentStore(gw)).investigate(env)

    assert res.needs_review is True
