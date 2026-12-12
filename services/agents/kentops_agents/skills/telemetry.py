"""Telemetry skill and InMemoryTelemetryBackend (including OTel JSONL adapter for loggen)."""

from __future__ import annotations

import json
from abc import ABC, abstractmethod
from datetime import datetime, timezone
from pathlib import Path
from typing import Any

from kentops_agents.contracts import EvidenceItem, ServiceTopology
from kentops_agents.skills.redact_pii import redact_pii


def _parse_ts(value: datetime | str) -> datetime:
    if isinstance(value, datetime):
        return value if value.tzinfo is not None else value.replace(tzinfo=timezone.utc)
    dt = datetime.fromisoformat(value.replace("Z", "+00:00"))
    return dt if dt.tzinfo is not None else dt.replace(tzinfo=timezone.utc)


def _ns_to_utc(ns_value: int | str) -> datetime:
    ns = int(ns_value)
    return datetime.fromtimestamp(ns / 1_000_000_000, tz=timezone.utc)


class TelemetryBackend(ABC):
    @abstractmethod
    def get_app_logs(
        self, services: list[str], start: datetime, end: datetime, max_lines: int
    ) -> list[EvidenceItem]:
        ...

    @abstractmethod
    def get_trace_failure_points(
        self, services: list[str], start: datetime, end: datetime, max_lines: int
    ) -> list[EvidenceItem]:
        ...

    @abstractmethod
    def get_infra_events(
        self, services: list[str], start: datetime, end: datetime, max_lines: int
    ) -> list[EvidenceItem]:
        ...

    @abstractmethod
    def get_recent_changes(
        self, start: datetime, end: datetime, max_lines: int
    ) -> list[EvidenceItem]:
        ...


class InMemoryTelemetryBackend(TelemetryBackend):
    def __init__(self, records: list[dict[str, Any]], topology: ServiceTopology) -> None:
        self._records: list[dict[str, Any]] = []
        for rec in records:
            item = dict(rec)
            item["timestamp"] = _parse_ts(item["timestamp"])
            self._records.append(item)
        self.topology = topology
        self._id_counters: dict[str, int] = {}

    @classmethod
    def from_scenario(cls, scenario: dict[str, Any]) -> InMemoryTelemetryBackend:
        topology = ServiceTopology.model_validate(scenario.get("topology", {}))
        records = list(scenario.get("telemetry", []))
        return cls(records=records, topology=topology)

    @classmethod
    def from_otel_jsonl(
        cls, jsonl_path: Path, topology: ServiceTopology
    ) -> InMemoryTelemetryBackend:
        all_shared_infra: set[str] = set()
        for node in topology.services.values():
            all_shared_infra.update(node.shared_infra)

        records: list[dict[str, Any]] = []
        with jsonl_path.open("r", encoding="utf-8") as f:
            for line in f:
                line = line.strip()
                if not line:
                    continue
                raw = json.loads(line)
                ts = _ns_to_utc(raw["timeUnixNano"])
                resource = raw.get("resource", {})
                attrs = raw.get("attributes", {})
                service = str(resource.get("service.name", "unknown"))
                level = str(raw.get("severityText", "INFO")).upper()
                message = str(raw.get("body", ""))
                trace_id = str(raw.get("traceId", "") or "")

                attr_keys = {k.lower() for k in attrs.keys()}
                if "cicd" in service.lower() or "deployment.id" in attr_keys or "deploy" in attr_keys:
                    layer = "change_event"
                elif service in all_shared_infra:
                    layer = "infra_event"
                else:
                    layer = "app_log"

                records.append(
                    {
                        "layer": layer,
                        "service": service,
                        "timestamp": ts,
                        "level": level,
                        "message": message,
                    }
                )

                if layer == "app_log" and trace_id and level == "ERROR" and "peer.service" in attrs:
                    peer = attrs["peer.service"]
                    records.append(
                        {
                            "layer": "trace",
                            "service": service,
                            "timestamp": ts,
                            "level": level,
                            "message": f"trace={trace_id} peer={peer}: {message}",
                        }
                    )

        return cls(records=records, topology=topology)

    def _next_id(self, layer: str) -> str:
        idx = self._id_counters.get(layer, 0) + 1
        self._id_counters[layer] = idx
        return f"{layer}-{idx}"

    def _collect(
        self,
        layer: str,
        start: datetime,
        end: datetime,
        max_lines: int,
        allowed_services: set[str] | None = None,
        allowed_levels: set[str] | None = None,
    ) -> list[EvidenceItem]:
        if max_lines <= 0:
            return []

        start_utc = _parse_ts(start)
        end_utc = _parse_ts(end)

        grouped: dict[tuple[str, str], dict[str, Any]] = {}
        for rec in self._records:
            if rec.get("layer") != layer:
                continue
            ts: datetime = rec["timestamp"]
            if not (start_utc <= ts <= end_utc):
                continue
            svc = str(rec.get("service", ""))
            if allowed_services is not None and svc not in allowed_services:
                continue
            lvl = str(rec.get("level", "INFO")).upper()
            if allowed_levels is not None and lvl not in allowed_levels:
                continue

            msg = str(rec.get("message", ""))
            key = (svc, msg)
            if key not in grouped:
                grouped[key] = {"service": svc, "message": msg, "timestamp": ts, "count": 1}
            else:
                grouped[key]["count"] += 1
                if ts < grouped[key]["timestamp"]:
                    grouped[key]["timestamp"] = ts

        ordered = sorted(grouped.values(), key=lambda x: x["timestamp"])[:max_lines]
        items: list[EvidenceItem] = []
        for entry in ordered:
            raw_summary = entry["message"]
            if entry["count"] > 1:
                raw_summary = f"{raw_summary} (x{entry['count']})"
            redacted = redact_pii(raw_summary)
            items.append(
                EvidenceItem(
                    evidence_id=self._next_id(layer),
                    layer=layer,
                    source=entry["service"],
                    timestamp=entry["timestamp"],
                    summary=redacted.text,
                    pii_redacted_count=redacted.redacted_count,
                )
            )
        return items

    def get_app_logs(
        self, services: list[str], start: datetime, end: datetime, max_lines: int
    ) -> list[EvidenceItem]:
        return self._collect(
            layer="app_log",
            start=start,
            end=end,
            max_lines=max_lines,
            allowed_services=set(services),
            allowed_levels={"ERROR", "WARN"},
        )

    def get_trace_failure_points(
        self, services: list[str], start: datetime, end: datetime, max_lines: int
    ) -> list[EvidenceItem]:
        return self._collect(
            layer="trace",
            start=start,
            end=end,
            max_lines=max_lines,
            allowed_services=set(services),
        )

    def get_infra_events(
        self, services: list[str], start: datetime, end: datetime, max_lines: int
    ) -> list[EvidenceItem]:
        allowed = set(services)
        for svc in services:
            node = self.topology.services.get(svc)
            if node:
                allowed.update(node.shared_infra)
        return self._collect(
            layer="infra_event",
            start=start,
            end=end,
            max_lines=max_lines,
            allowed_services=allowed,
        )

    def get_recent_changes(
        self, start: datetime, end: datetime, max_lines: int
    ) -> list[EvidenceItem]:
        return self._collect(
            layer="change_event",
            start=start,
            end=end,
            max_lines=max_lines,
            allowed_services=None,
        )
