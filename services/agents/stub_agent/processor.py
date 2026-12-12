"""Handles one alerts.in message: grouping, idempotency, investigation and analysis posting.

Raises on retryable failures (the consumer then leaves the message pending). Returns normally for messages that
are done, including ones that are ignored or permanently invalid (those are acknowledged).
"""

from __future__ import annotations

import json
import logging
import uuid
from typing import Any

from kentops_agents.skills.redact_pii import redact_pii
from pydantic import ValidationError

from stub_agent.analyzer import RootCauseAnalyzer
from stub_agent.bff import BffClient
from stub_agent.evidence import EvidenceCollector
from stub_agent.grouping import Group, IncidentGrouper
from stub_agent.models import AlertPayload, Envelope
from stub_agent.prompt import build_messages

log = logging.getLogger("stub_agent.processor")

TITLE_MAX_CHARS = 200


class AlertProcessor:
    def __init__(
        self,
        *,
        bff: BffClient,
        grouper: IncidentGrouper,
        evidence: EvidenceCollector,
        analyzer: RootCauseAnalyzer,
        window_seconds: int,
    ) -> None:
        self._bff = bff
        self._grouper = grouper
        self._evidence = evidence
        self._analyzer = analyzer
        self._window_seconds = window_seconds
        self._seen: set[str] = set()  # alertIds already handled (idempotency, in-memory)

    def handle(self, raw: str | None) -> None:
        envelope = _parse_envelope(raw)
        if envelope is None:
            return
        if envelope.type != "alert.firing":
            log.info("ignoring message type=%s", envelope.type)
            return
        try:
            alert = AlertPayload.model_validate(envelope.payload)
        except ValidationError as exc:
            log.warning("invalid alert payload (%d validation errors); acknowledged and dropped", exc.error_count())
            return
        if alert.status != "firing":
            log.info("ignoring alert status=%s", alert.status)
            return
        if alert.alertId in self._seen:
            log.info("duplicate alert skipped alertId=%s", alert.alertId)
            return

        self._attach_or_open(alert)
        self._seen.add(alert.alertId)

    def _attach_or_open(self, alert: AlertPayload) -> None:
        summary = alert.annotations.get("summary") or alert.alertname
        group = self._grouper.open_group(alert.service)
        if group is None:
            created: dict[str, Any] = self._bff.create_incident(
                title=f"{alert.service}: {summary}"[:TITLE_MAX_CHARS],
                team=alert.team,
                service=alert.service,
                alert_id=alert.alertId,
                severity=alert.severity,
                window_seconds=self._window_seconds,
            )
            group = self._grouper.open(
                alert.service,
                str(created["id"]),
                {"alertname": alert.alertname, "summary": summary, "severity": alert.severity, "team": alert.team},
                alert.alertId,
            )
            log.info("incident created service=%s incident=%s", alert.service, group.incident_id)
        elif alert.alertId not in group.alert_ids:
            self._bff.add_alerts(group.incident_id, [alert.alertId])
            group.alert_ids.add(alert.alertId)
            log.info("alert attached service=%s incident=%s", alert.service, group.incident_id)

        if not group.investigated:
            self._investigate(group)

    def _investigate(self, group: Group) -> None:
        first = group.first_alert
        evidence = self._evidence.collect(group.service, first["alertname"])

        summary = redact_pii(first["summary"])
        status_notes = []
        if evidence.log_status != "ok":
            status_notes.append("Loki verisi alınamadı")
        elif not evidence.log_lines:
            status_notes.append("son 5 dakikada log satırı bulunamadı")
        if evidence.metric_status != "ok":
            status_notes.append("Prometheus verisi alınamadı" if evidence.metric_status == "unavailable" else "metrik verisi yok")

        log_block = "\n".join(
            [f"Loki: {len(evidence.log_lines)} satır, kapsam={evidence.log_scope}"]
            + [f"{i}. {line}" for i, line in enumerate(evidence.log_lines, start=1)]
        )
        metric_block = evidence.metric_text or "metrik verisi yok"

        messages = build_messages(
            alertname=first["alertname"],
            service=group.service,
            severity=first["severity"],
            summary=summary.text,
            status_notes=status_notes,
            log_block=log_block,
            metric_block=metric_block,
        )
        analysis, model = self._analyzer.analyze(messages)

        body = {
            "hypothesis": analysis.hypothesis,
            "plainSummaryTr": analysis.plain_summary_tr,
            "confidence": analysis.confidence,
            "needsReview": analysis.needs_review,
            "evidenceIds": [],
            "model": model,
            "agentRunId": str(uuid.uuid4()),
        }
        self._bff.add_analysis(group.incident_id, body)
        group.investigated = True
        log.info(
            "analysis posted incident=%s confidence=%.2f needsReview=%s fallback=%s logLines=%d logScope=%s "
            "metricStatus=%s maskedItems=%d",
            group.incident_id,
            analysis.confidence,
            analysis.needs_review,
            analysis.fallback,
            len(evidence.log_lines),
            evidence.log_scope,
            evidence.metric_status,
            evidence.masked_count + summary.redacted_count,
        )


def _parse_envelope(raw: str | None) -> Envelope | None:
    try:
        return Envelope.model_validate(json.loads(raw or ""))
    except (ValueError, ValidationError):
        log.warning("message is not a valid streams envelope; acknowledged and dropped")
        return None
