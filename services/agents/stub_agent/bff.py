"""Client for the BFF /internal API (contracts/internal-api.openapi.yaml), with retries on transient failures."""

from __future__ import annotations

import time
from collections.abc import Callable
from typing import Any

import httpx

from stub_agent.retry import with_retries


class BffClient:
    def __init__(
        self,
        http: httpx.Client,
        base_url: str,
        agent_name: str,
        internal_token: str | None = None,
        sleep: Callable[[float], None] = time.sleep,
    ) -> None:
        self._http = http
        self._base_url = base_url.rstrip("/")
        self._sleep = sleep
        self._headers = {"X-KentOps-Agent": agent_name}
        if internal_token:
            self._headers["X-KentOps-Internal-Token"] = internal_token

    def _post(self, path: str, body: dict[str, Any]) -> dict[str, Any]:
        def call() -> dict[str, Any]:
            resp = self._http.post(f"{self._base_url}{path}", json=body, headers=self._headers)
            resp.raise_for_status()
            data = resp.json()
            return data if isinstance(data, dict) else {}

        return with_retries(call, sleep=self._sleep, what=f"BFF POST {path}")

    def create_incident(
        self,
        *,
        title: str,
        team: str,
        service: str,
        alert_id: str,
        severity: str,
        window_seconds: int,
    ) -> dict[str, Any]:
        body = {
            "title": title,
            "team": team,
            "services": [service],
            "alertIds": [alert_id],
            "severity": severity,
            "correlation": {"rule": "same-service-window", "windowSec": window_seconds},
        }
        return self._post("/internal/incidents", body)

    def add_alerts(self, incident_id: str, alert_ids: list[str]) -> dict[str, Any]:
        return self._post(f"/internal/incidents/{incident_id}/alerts", {"alertIds": alert_ids})

    def add_analysis(self, incident_id: str, analysis: dict[str, Any]) -> dict[str, Any]:
        return self._post(f"/internal/incidents/{incident_id}/analysis", analysis)
