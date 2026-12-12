"""Grouping: same-service alerts within the window share one incident."""

from __future__ import annotations

from stub_agent.grouping import IncidentGrouper
from stub_harness import alert_payload, envelope, make_harness


def test_first_firing_alert_creates_incident_with_contract_body() -> None:
    h = make_harness(window_seconds=60)
    h.processor.handle(envelope(alert_payload(service="odeme-api", summary="Havuz doldu")))

    creates = h.creates()
    assert len(creates) == 1
    body = creates[0]["body"]
    assert body["title"] == "odeme-api: Havuz doldu"
    assert body["team"] == "odeme"
    assert body["services"] == ["odeme-api"]
    assert body["severity"] == "critical"
    assert len(body["alertIds"]) == 1
    assert body["correlation"] == {"rule": "same-service-window", "windowSec": 60}


def test_second_alert_same_service_within_window_attaches() -> None:
    h = make_harness(window_seconds=60)
    first = alert_payload(service="odeme-api")
    second = alert_payload(service="odeme-api", alertname="OdemeHighErrorRate")
    h.processor.handle(envelope(first))
    h.clock.advance(30)
    h.processor.handle(envelope(second))

    assert len(h.creates()) == 1
    attaches = h.posts("/alerts")
    assert len(attaches) == 1
    assert attaches[0]["path"] == f"/internal/incidents/{h.bff.incident_ids[0]}/alerts"
    assert attaches[0]["body"] == {"alertIds": [second["alertId"]]}


def test_alert_after_window_opens_new_incident() -> None:
    h = make_harness(window_seconds=60)
    h.processor.handle(envelope(alert_payload(service="odeme-api")))
    h.clock.advance(61)
    h.processor.handle(envelope(alert_payload(service="odeme-api")))

    assert len(h.creates()) == 2
    assert h.posts("/alerts") == []
    assert len(set(h.bff.incident_ids)) == 2


def test_different_services_get_separate_incidents() -> None:
    h = make_harness(window_seconds=60)
    h.processor.handle(envelope(alert_payload(service="odeme-api")))
    h.processor.handle(envelope(alert_payload(service="parkomat-api")))

    assert len(h.creates()) == 2


def test_grouper_reports_no_open_group_after_window() -> None:
    now = [0.0]
    grouper = IncidentGrouper(10, clock=lambda: now[0])
    assert grouper.open_group("svc") is None
    grouper.open("svc", "inc-1", {"alertname": "a", "summary": "s", "severity": "warning", "team": "t"}, "alert-1")
    now[0] = 9.9
    assert grouper.open_group("svc") is not None
    now[0] = 10.0
    assert grouper.open_group("svc") is None
