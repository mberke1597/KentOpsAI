from __future__ import annotations

import inspect
from datetime import datetime, timezone
from pathlib import Path

import pytest

from kentops_agents.contracts import (
    AlertEvent,
    EvidenceItem,
    GuardClass,
    IncidentRecord,
    RootCauseResult,
)
from kentops_agents.gateway import MockProvider, ModelGateway
from kentops_agents.skills import RunbookStore
from kentops_agents.subagents import SuggestionSubagent
from tests.test_monitoring import FakeProvider


def test_suggestion_init_signature_has_no_telemetry() -> None:
    params = list(inspect.signature(SuggestionSubagent.__init__).parameters.keys())
    assert params == ["self", "gateway", "runbooks"]


def test_propose_connection_leak_deterministic_no_llm_and_guard_classes() -> None:
    fake = FakeProvider([])
    gw = ModelGateway(provider=fake)
    rb_path = Path(__file__).resolve().parents[1] / "data" / "runbooks.json"
    store = RunbookStore.from_json_file(rb_path, gw)
    agent = SuggestionSubagent(gw, store)

    rc = RootCauseResult(
        incident_id="INC-0001",
        affected_services=["odeme-api"],
        hypothesis="Deployment sonrasi DB baglanti havuzu sizintisi.",
        confidence=0.87,
        needs_review=False,
        root_cause_category="connection_leak",
    )
    proposal = agent.propose(rc)

    assert len(fake.recorded_messages) == 0  # LLM never called during propose()
    guards = {s.guard for s in proposal.steps}
    assert GuardClass.ALLOWED in guards
    assert GuardClass.NEEDS_APPROVAL in guards
    assert GuardClass.BLOCKED in guards
    assert proposal.fix_pr is not None
    assert proposal.fix_pr.guard == GuardClass.NEEDS_APPROVAL


def test_propose_raises_when_needs_review() -> None:
    gw = ModelGateway(provider=MockProvider())
    rb_path = Path(__file__).resolve().parents[1] / "data" / "runbooks.json"
    store = RunbookStore.from_json_file(rb_path, gw)
    agent = SuggestionSubagent(gw, store)

    rc = RootCauseResult(
        incident_id="INC-0002",
        affected_services=["odeme-api"],
        hypothesis="Belirsiz",
        confidence=0.3,
        needs_review=True,
    )
    with pytest.raises(ValueError):
        agent.propose(rc)


def test_draft_postmortem_excludes_raw_evidence_and_sets_draft_skill_card() -> None:
    fake = FakeProvider(["## Postmortem\nOlay ozeti."])
    gw = ModelGateway(provider=fake)
    rb_path = Path(__file__).resolve().parents[1] / "data" / "runbooks.json"
    store = RunbookStore.from_json_file(rb_path, gw)
    agent = SuggestionSubagent(gw, store)

    rc = RootCauseResult(
        incident_id="INC-0003",
        affected_services=["odeme-api"],
        hypothesis="Connection leak",
        confidence=0.9,
        needs_review=False,
        root_cause_category="connection_leak",
        evidence=[
            EvidenceItem(
                evidence_id="app_log-1",
                layer="app_log",
                source="odeme-api",
                timestamp=datetime(2026, 12, 12, 14, 32, tzinfo=timezone.utc),
                summary="GIZLI_HAM_LOG_123",
            )
        ],
    )
    proposal = agent.propose(rc)
    incident = IncidentRecord(
        id="INC-0003",
        title="odeme-api: HighLatency",
        team="odeme",
        services=["odeme-api"],
        alerts=[
            AlertEvent(
                id="a1",
                service="odeme-api",
                alert_name="HighLatency",
                metric="http_p95_ms",
                value=2400,
                threshold=800,
                summary="odeme-api gecikme",
            )
        ],
        root_cause=rc,
        runbook=proposal,
    )

    draft = agent.draft_postmortem(incident)
    sent_text = "\n".join(m.content for batch in fake.recorded_messages for m in batch)
    assert "GIZLI_HAM_LOG_123" not in sent_text
    assert draft.skill_card_draft is not None
    assert draft.skill_card_draft.status == "draft"
