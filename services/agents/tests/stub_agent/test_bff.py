"""BFF client: auth headers, analysis body against CreateAnalysis (contracts/internal-api.openapi.yaml), retries."""

from __future__ import annotations

import json
from typing import Any

import httpx
import pytest
from stub_agent.bff import BffClient
from stub_agent.config import Settings
from stub_harness import alert_payload, envelope, make_harness

# CreateAnalysis.required in contracts/internal-api.openapi.yaml
CREATE_ANALYSIS_REQUIRED = ["hypothesis", "plainSummaryTr", "confidence", "needsReview", "model"]


def _client(handler: Any, token: str | None = None) -> BffClient:
    http = httpx.Client(transport=httpx.MockTransport(handler))
    return BffClient(http, "http://bff.test/", "stub-agent", token, sleep=lambda _s: None)


def test_every_call_sends_agent_header_and_token_when_configured() -> None:
    seen: list[httpx.Request] = []

    def handler(request: httpx.Request) -> httpx.Response:
        seen.append(request)
        return httpx.Response(201, json={"id": "x"})

    _client(handler, token="secret-token").create_incident(
        title="t", team="odeme", service="odeme-api", alert_id="a", severity="warning", window_seconds=60
    )
    assert seen[0].headers["X-KentOps-Agent"] == "stub-agent"
    assert seen[0].headers["X-KentOps-Internal-Token"] == "secret-token"
    assert seen[0].url.path == "/internal/incidents"  # trailing slash in base URL is stripped


def test_internal_token_header_is_omitted_when_not_configured() -> None:
    seen: list[httpx.Request] = []

    def handler(request: httpx.Request) -> httpx.Response:
        seen.append(request)
        return httpx.Response(200, json={})

    _client(handler, token=None).add_alerts("inc-1", ["a1"])
    assert "X-KentOps-Internal-Token" not in seen[0].headers
    assert seen[0].headers["X-KentOps-Agent"] == "stub-agent"


def test_analysis_body_has_every_required_contract_field_with_right_types() -> None:
    h = make_harness()
    h.processor.handle(envelope(alert_payload()))

    body = h.posts("/analysis")[0]["body"]
    for field in CREATE_ANALYSIS_REQUIRED:
        assert field in body, f"missing {field}"
    assert isinstance(body["hypothesis"], str) and body["hypothesis"]
    assert isinstance(body["plainSummaryTr"], str) and body["plainSummaryTr"]
    assert 0.0 <= body["confidence"] <= 1.0
    assert isinstance(body["needsReview"], bool)
    assert isinstance(body["model"], str) and body["model"]
    assert body["evidenceIds"] == []
    assert isinstance(body["agentRunId"], str) and len(body["agentRunId"]) == 36


def test_analysis_post_targets_incident_analysis_path_with_headers() -> None:
    h = make_harness(internal_token="tok")
    h.processor.handle(envelope(alert_payload()))

    call = h.posts("/analysis")[0]
    assert call["path"] == f"/internal/incidents/{h.bff.incident_ids[0]}/analysis"
    assert call["headers"]["x-kentops-internal-token"] == "tok"
    assert call["headers"]["x-kentops-agent"] == "stub-agent"


def test_transient_5xx_is_retried_until_success() -> None:
    attempts = {"n": 0}

    def handler(request: httpx.Request) -> httpx.Response:
        attempts["n"] += 1
        if attempts["n"] < 3:
            return httpx.Response(503)
        return httpx.Response(201, json={"id": "x"})

    _client(handler).create_incident(
        title="t", team="odeme", service="odeme-api", alert_id="a", severity="warning", window_seconds=60
    )
    assert attempts["n"] == 3


def test_client_error_is_not_retried() -> None:
    attempts = {"n": 0}

    def handler(request: httpx.Request) -> httpx.Response:
        attempts["n"] += 1
        return httpx.Response(400, json={"title": "bad"})

    with pytest.raises(httpx.HTTPStatusError):
        _client(handler).add_alerts("inc-1", ["a1"])
    assert attempts["n"] == 1


def test_create_incident_body_matches_contract_shape() -> None:
    captured: list[dict[str, Any]] = []

    def handler(request: httpx.Request) -> httpx.Response:
        captured.append(json.loads(request.content))
        return httpx.Response(201, json={"id": "x"})

    _client(handler).create_incident(
        title="odeme-api: x", team="odeme", service="odeme-api", alert_id="a1", severity="critical", window_seconds=60
    )
    body = captured[0]
    for field in ["title", "team", "services", "alertIds", "correlation"]:
        assert field in body
    assert body["services"] == ["odeme-api"]
    assert body["correlation"] == {"rule": "same-service-window", "windowSec": 60}


def test_settings_defaults_and_overrides() -> None:
    defaults = Settings.from_env({})
    assert defaults.redis_host == "redis.kentops.svc"
    assert defaults.redis_port == 6379
    assert defaults.bff_url == "http://bff.kentops.svc:8080"
    assert defaults.gateway_url == "http://model-gateway.kentops.svc:8080"
    assert defaults.loki_url == "http://loki.observability.svc:3100"
    assert defaults.prometheus_url == "http://prometheus.observability.svc:9090"
    assert defaults.internal_token is None and defaults.redis_password is None
    assert defaults.agent_name == "stub-agent"
    assert (defaults.group_window_seconds, defaults.review_confidence_threshold, defaults.max_tokens) == (60, 0.6, 400)

    custom = Settings.from_env({"INTERNAL_TOKEN": "t", "MAX_TOKENS": "128", "BFF_URL": "http://bff.test/"})
    assert custom.internal_token == "t"
    assert custom.max_tokens == 128
    assert custom.bff_url == "http://bff.test"
