from __future__ import annotations

from pathlib import Path

from kentops_agents.gateway import ModelGateway
from kentops_agents.skills import RunbookStore


def test_runbook_store_loads_and_matches_categories() -> None:
    data_path = Path(__file__).resolve().parents[1] / "data" / "runbooks.json"
    gateway = ModelGateway()
    store = RunbookStore.from_json_file(data_path, gateway)

    res_leak = store.search("veritabani baglanti havuzu sizintisi connection pool leak", top_k=3)
    assert len(res_leak) == 3
    assert res_leak[0][0].category == "connection_leak"

    res_tls = store.search("tls sertifika handshake x509", top_k=3)
    assert len(res_tls) == 3
    assert res_tls[0][0].category == "tls_cert_change"
