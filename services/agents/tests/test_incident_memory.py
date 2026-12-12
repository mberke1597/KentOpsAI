from __future__ import annotations

from pathlib import Path

from kentops_agents.gateway import ModelGateway
from kentops_agents.skills import PastIncidentStore


def test_past_incident_store_filters_unapproved_and_returns_evidence() -> None:
    data_path = Path(__file__).resolve().parents[1] / "data" / "past_incidents.json"
    gateway = ModelGateway()
    store = PastIncidentStore.from_json_file(data_path, gateway)

    # Query specifically matching the unapproved memory_oom draft
    results = store.search("OOMKilled bellek tuketimi memory oom ram", top_k=5, min_score=0.0)
    assert all("PI-105-DRAFT" not in item.evidence_id for item in results)
    assert all(item.layer == "past_incident" for item in results)

    # Query matching connection_leak (approved)
    leak_results = store.search("veritabani baglanti havuzu connection leak", top_k=3, min_score=0.3)
    assert len(leak_results) >= 1
    assert any("PI-101" in item.evidence_id for item in leak_results)
