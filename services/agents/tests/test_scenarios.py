from __future__ import annotations

import json
from pathlib import Path


def test_hidden_tls_app_logs_have_no_tls_keywords() -> None:
    path = Path(__file__).resolve().parents[1] / "scenarios" / "hidden_tls.json"
    scenario = json.loads(path.read_text(encoding="utf-8"))
    forbidden = ("tls", "ssl", "cert", "sertifika", "x509", "handshake")

    app_logs = [r for r in scenario["telemetry"] if r.get("layer") == "app_log"]
    assert len(app_logs) > 0
    for rec in app_logs:
        msg = rec["message"].lower()
        for kw in forbidden:
            assert kw not in msg, f"Forbidden keyword '{kw}' found in app_log: {msg}"
