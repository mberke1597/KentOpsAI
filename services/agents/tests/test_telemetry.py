from __future__ import annotations

from datetime import datetime, timezone
from pathlib import Path

from kentops_agents.contracts import ServiceNode, ServiceTopology
from kentops_agents.skills.telemetry import InMemoryTelemetryBackend


def _sample_topology() -> ServiceTopology:
    return ServiceTopology(
        services={
            "payment": ServiceNode(
                name="payment",
                depends_on=["postgres-main"],
                shared_infra=["postgres-main", "ingress-public"],
            ),
            "parking": ServiceNode(
                name="parking",
                depends_on=["payment"],
                shared_infra=["ingress-public"],
            ),
        }
    )


def test_app_logs_time_level_dedup_max_lines_and_pii() -> None:
    topo = _sample_topology()
    records = [
        {
            "layer": "app_log",
            "service": "payment",
            "timestamp": "2026-12-12T14:00:00Z",
            "level": "ERROR",
            "message": "Out of window error",
        },
        {
            "layer": "app_log",
            "service": "payment",
            "timestamp": "2026-12-12T14:31:00Z",
            "level": "INFO",
            "message": "Healthy info log",
        },
        *[
            {
                "layer": "app_log",
                "service": "payment",
                "timestamp": f"2026-12-12T14:32:0{i}Z",
                "level": "ERROR",
                "message": "DB pool timeout",
            }
            for i in range(5)
        ],
        {
            "layer": "app_log",
            "service": "payment",
            "timestamp": "2026-12-12T14:33:00Z",
            "level": "WARN",
            "message": "User failed ali@ibb.istanbul",
        },
        {
            "layer": "app_log",
            "service": "payment",
            "timestamp": "2026-12-12T14:34:00Z",
            "level": "ERROR",
            "message": "Third error cut by max_lines",
        },
    ]
    backend = InMemoryTelemetryBackend(records=records, topology=topo)
    start = datetime(2026, 12, 12, 14, 30, 0, tzinfo=timezone.utc)
    end = datetime(2026, 12, 12, 14, 40, 0, tzinfo=timezone.utc)

    items = backend.get_app_logs(["payment"], start, end, max_lines=2)
    assert len(items) == 2
    assert "(x5)" in items[0].summary
    assert items[0].evidence_id == "app_log-1"
    assert "[REDACTED_EMAIL]" in items[1].summary
    assert "ali@ibb.istanbul" not in items[1].summary
    assert items[1].pii_redacted_count == 1


def test_infra_events_shared_infra_and_recent_changes_all_services() -> None:
    topo = _sample_topology()
    records = [
        {
            "layer": "infra_event",
            "service": "postgres-main",
            "timestamp": "2026-12-12T14:35:00Z",
            "level": "WARN",
            "message": "Active connections at 98%",
        },
        {
            "layer": "infra_event",
            "service": "unrelated-redis",
            "timestamp": "2026-12-12T14:35:10Z",
            "level": "WARN",
            "message": "Unrelated event",
        },
        {
            "layer": "change_event",
            "service": "platform-team",
            "timestamp": "2026-12-12T14:31:00Z",
            "level": "INFO",
            "message": "Secret internal-ca rotated",
        },
    ]
    backend = InMemoryTelemetryBackend(records=records, topology=topo)
    start = datetime(2026, 12, 12, 14, 30, 0, tzinfo=timezone.utc)
    end = datetime(2026, 12, 12, 14, 40, 0, tzinfo=timezone.utc)

    infra = backend.get_infra_events(["payment"], start, end, max_lines=10)
    assert len(infra) == 1
    assert infra[0].source == "postgres-main"

    changes = backend.get_recent_changes(start, end, max_lines=10)
    assert len(changes) == 1
    assert changes[0].source == "platform-team"


def test_from_otel_jsonl_ispark_sample() -> None:
    sample_path = Path(__file__).resolve().parents[3] / "loggen" / "samples" / "ispark_incident_excerpt.jsonl"
    if not sample_path.exists():
        return

    topo = ServiceTopology(
        services={
            "ispark-park-service": ServiceNode(
                name="ispark-park-service",
                shared_infra=["ispark-postgres"],
            ),
            "ispark-payment-service": ServiceNode(
                name="ispark-payment-service",
                shared_infra=["ispark-postgres"],
            ),
            "ispark-mobile-bff": ServiceNode(
                name="ispark-mobile-bff",
                depends_on=["ispark-park-service", "ispark-payment-service"],
            ),
        }
    )
    backend = InMemoryTelemetryBackend.from_otel_jsonl(sample_path, topo)
    start = datetime(2020, 1, 1, tzinfo=timezone.utc)
    end = datetime(2030, 1, 1, tzinfo=timezone.utc)

    logs = backend.get_app_logs(["ispark-park-service", "ispark-payment-service"], start, end, max_lines=20)
    infra = backend.get_infra_events(["ispark-park-service"], start, end, max_lines=20)
    assert len(logs) > 0
    assert all(item.layer == "app_log" for item in logs)
    assert len(infra) > 0
    assert all(item.source == "ispark-postgres" for item in infra)
