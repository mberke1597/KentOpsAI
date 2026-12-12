from __future__ import annotations

import json
from datetime import datetime, timedelta, timezone
from pathlib import Path

from kentops_agents.contracts import (
    AlertEvent,
    IncidentStatus,
    ServiceNode,
    ServiceTopology,
)
from kentops_agents.gateway import MockProvider, ModelGateway
from kentops_agents.orchestrator import Orchestrator
from kentops_agents.skills import InMemoryTelemetryBackend, PastIncidentStore, RunbookStore
from tests.test_monitoring import FakeProvider


def _build_orchestrator(
    gateway: ModelGateway | None = None,
    events: list[tuple[str, dict]] | None = None,
) -> Orchestrator:
    gw = gateway or ModelGateway(provider=MockProvider())
    topo = ServiceTopology(
        services={
            "odeme-api": ServiceNode(name="odeme-api", team="odeme", shared_infra=["postgres-main"]),
            "su-api": ServiceNode(name="su-api", team="su", shared_infra=["su-db"]),
        }
    )
    records = [
        {
            "layer": "app_log",
            "service": "odeme-api",
            "timestamp": "2026-12-12T14:32:00Z",
            "level": "ERROR",
            "message": "HikariPool-1 connection pool leak timeout",
        }
    ]
    telemetry = InMemoryTelemetryBackend(records=records, topology=topo)
    data_dir = Path(__file__).resolve().parents[1] / "data"
    runbooks = RunbookStore.from_json_file(data_dir / "runbooks.json", gw)
    past = PastIncidentStore.from_json_file(data_dir / "past_incidents.json", gw)
    sink = (lambda name, payload: events.append((name, payload))) if events is not None else None
    return Orchestrator(
        gateway=gw,
        topology=topo,
        telemetry=telemetry,
        runbooks=runbooks,
        past_incidents=past,
        event_sink=sink,
    )


def test_correlates_same_service_alerts_and_separates_unrelated() -> None:
    events: list[tuple[str, dict]] = []
    orch = _build_orchestrator(events=events)
    t0 = datetime(2026, 12, 12, 14, 30, tzinfo=timezone.utc)

    alerts = [
        AlertEvent(
            id="a1",
            service="odeme-api",
            alert_name="HighLatency",
            metric="http_p95_ms",
            value=2000,
            threshold=800,
            summary="odeme-api latency high",
            timestamp=t0,
        ),
        AlertEvent(
            id="a2",
            service="odeme-api",
            alert_name="PoolExhausted",
            metric="db_pool_used",
            value=20,
            threshold=18,
            summary="odeme-api pool exhausted",
            timestamp=t0 + timedelta(minutes=1),
        ),
        AlertEvent(
            id="a3",
            service="su-api",
            alert_name="DiskFull",
            metric="disk_used_pct",
            value=95,
            threshold=85,
            summary="su-api disk nearly full",
            timestamp=t0 + timedelta(minutes=30),
        ),
    ]
    incidents = orch.run_storm(alerts)
    assert len(incidents) == 2

    event_names = {name for name, _ in events}
    assert "incidentCreated" in event_names
    assert "analysisReady" in event_names
    assert "suggestionReady" in event_names
    assert "modelUsage" in event_names


def test_low_confidence_sets_needs_review_and_skips_suggestion() -> None:
    fake = FakeProvider(
        [
            json.dumps({"root_cause_visible": True, "reason": "ok"}),
            json.dumps(
                {
                    "hypothesis": "Belirsiz",
                    "confidence": 0.3,
                    "root_cause_category": "unknown",
                    "evidence_ids": [],
                }
            ),
        ]
    )
    gw = ModelGateway(provider=fake)
    orch = _build_orchestrator(gateway=gw)
    t0 = datetime(2026, 12, 12, 14, 30, tzinfo=timezone.utc)
    inc = orch.ingest(
        AlertEvent(
            id="a1",
            service="odeme-api",
            alert_name="Err",
            metric="err_rate",
            value=5,
            threshold=1,
            summary="err",
            timestamp=t0,
        )
    )
    analyzed = orch.analyze(inc.id)
    assert analyzed.status == IncidentStatus.NEEDS_REVIEW
    assert analyzed.runbook is None


def test_close_generates_postmortem_and_skill_card_draft_event() -> None:
    events: list[tuple[str, dict]] = []
    orch = _build_orchestrator(events=events)
    t0 = datetime(2026, 12, 12, 14, 30, tzinfo=timezone.utc)
    inc = orch.ingest(
        AlertEvent(
            id="a1",
            service="odeme-api",
            alert_name="PoolExhausted",
            metric="db_pool",
            value=20,
            threshold=18,
            summary="connection pool leak",
            timestamp=t0,
        )
    )
    orch.analyze(inc.id)
    closed = orch.close(inc.id)

    assert closed.status == IncidentStatus.RESOLVED
    assert closed.postmortem is not None
    assert closed.postmortem.skill_card_draft is not None
    assert closed.postmortem.skill_card_draft.status == "draft"
    assert any(name == "skillCardDrafted" for name, _ in events)
