"""Processor behaviour: resolved and invalid messages, idempotency, retry after a failed analysis POST."""

from __future__ import annotations

import httpx
import pytest
from stub_harness import alert_payload, envelope, make_harness


def test_resolved_alert_is_ignored() -> None:
    h = make_harness()
    h.processor.handle(envelope(alert_payload(status="resolved"), type_="alert.resolved"))
    h.processor.handle(envelope(alert_payload(), type_="alert.resolved"))

    assert h.bff.calls == []
    assert h.llm.calls == []


def test_duplicate_alert_id_is_processed_once() -> None:
    h = make_harness()
    payload = alert_payload()
    h.processor.handle(envelope(payload))
    h.processor.handle(envelope(payload))

    assert len(h.creates()) == 1
    assert len(h.posts("/analysis")) == 1
    assert len(h.llm.calls) == 1


def test_garbage_message_is_dropped_without_calls() -> None:
    h = make_harness()
    h.processor.handle("this is not json")
    h.processor.handle(None)
    h.processor.handle('{"schema": "kentops.alert.v1"}')

    assert h.bff.calls == []


def test_invalid_alert_payload_is_dropped_without_calls() -> None:
    h = make_harness()
    broken = alert_payload()
    del broken["service"]
    h.processor.handle(envelope(broken))

    assert h.bff.calls == []


def test_failed_analysis_post_leaves_message_retryable_without_second_incident() -> None:
    h = make_harness()
    h.bff.fail_analysis_status = 500
    payload = alert_payload()

    with pytest.raises(httpx.HTTPStatusError):
        h.processor.handle(envelope(payload))

    h.bff.fail_analysis_status = None
    h.processor.handle(envelope(payload))  # re-delivery after the failure

    assert len(h.creates()) == 1
    assert len(h.posts("/analysis")) == 4  # 3 failed attempts + 1 success
    assert h.posts("/alerts") == []  # the re-delivered alert is not attached twice


def test_investigation_runs_once_per_incident() -> None:
    h = make_harness()
    h.processor.handle(envelope(alert_payload(service="odeme-api")))
    h.processor.handle(envelope(alert_payload(service="odeme-api")))
    h.processor.handle(envelope(alert_payload(service="odeme-api")))

    assert len(h.llm.calls) == 1
    assert len(h.posts("/analysis")) == 1
