from __future__ import annotations

from kentops_agents.contracts import RootCauseResult


def test_root_cause_result_camel_case_serialization() -> None:
    res = RootCauseResult(
        incident_id="INC-0001",
        affected_services=["odeme-api", "otopark-api"],
        hypothesis="Connection pool leak after deploy.",
        plain_summary_tr="Yeni surum sonrasi baglanti havuzu doldu.",
        confidence=0.87,
        needs_review=False,
        root_cause_category="connection_leak",
    )
    dumped = res.model_dump(by_alias=True, mode="json")
    assert dumped["incidentId"] == "INC-0001"
    assert dumped["affectedServices"] == ["odeme-api", "otopark-api"]
    assert dumped["plainSummaryTr"] == "Yeni surum sonrasi baglanti havuzu doldu."
    assert dumped["needsReview"] is False
    assert dumped["rootCauseCategory"] == "connection_leak"
