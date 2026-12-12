"""Wire models for the alerts.in envelope (contracts/schemas/streams-envelope.json and alert.v1.json)."""

from __future__ import annotations

from datetime import datetime
from typing import Any, Literal

from pydantic import BaseModel, ConfigDict, Field


class Envelope(BaseModel):
    model_config = ConfigDict(extra="ignore", populate_by_name=True)

    schema_name: str = Field(alias="schema")
    id: str
    ts: str
    type: str
    payload: dict[str, Any]


class AlertPayload(BaseModel):
    model_config = ConfigDict(extra="ignore")

    alertId: str
    fingerprint: str
    status: Literal["firing", "resolved"]
    alertname: str
    service: str
    team: str
    severity: Literal["info", "warning", "critical"]
    startsAt: datetime
    endsAt: datetime | None = None
    labels: dict[str, str] = Field(default_factory=dict)
    annotations: dict[str, str] = Field(default_factory=dict)
    value: float | None = None
