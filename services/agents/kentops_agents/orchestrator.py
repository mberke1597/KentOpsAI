"""Orchestrator: coordinates alert ingestion, scoped MonitoringSubagent, and isolated SuggestionSubagent."""

from __future__ import annotations

from collections.abc import Callable
from datetime import UTC, datetime, timedelta
from typing import Any

from kentops_agents.contracts import (
    AlertEvent,
    IncidentRecord,
    IncidentStatus,
    ServiceTopology,
    TaskEnvelope,
)
from kentops_agents.gateway.service import ModelGateway
from kentops_agents.skills.correlate_alerts import AlertCorrelator
from kentops_agents.skills.incident_memory import PastIncidentStore
from kentops_agents.skills.redact_pii import redact_pii
from kentops_agents.skills.runbook_rag import RunbookStore
from kentops_agents.skills.telemetry import TelemetryBackend
from kentops_agents.subagents.monitoring import MonitoringSubagent
from kentops_agents.subagents.suggestion import SuggestionSubagent

EventSink = Callable[[str, dict[str, Any]], None]


class Orchestrator:
    def __init__(
        self,
        gateway: ModelGateway,
        topology: ServiceTopology,
        telemetry: TelemetryBackend,
        runbooks: RunbookStore,
        past_incidents: PastIncidentStore,
        confidence_threshold: float = 0.60,
        event_sink: EventSink | None = None,
    ) -> None:
        self.gateway = gateway
        self.topology = topology
        self._event_sink = event_sink
        self._incidents: dict[str, IncidentRecord] = {}
        self._order: list[str] = []
        self._counter = 0

        self.correlator = AlertCorrelator(topology=topology, gateway=gateway)
        self.monitoring = MonitoringSubagent(
            gateway=gateway,
            telemetry=telemetry,
            past_incidents=past_incidents,
            confidence_threshold=confidence_threshold,
        )
        # Strict context isolation: SuggestionSubagent never receives telemetry
        self.suggestion = SuggestionSubagent(gateway=gateway, runbooks=runbooks)

    @property
    def incidents(self) -> list[IncidentRecord]:
        return [self._incidents[iid] for iid in self._order]

    def _emit(self, event_name: str, payload: dict[str, Any]) -> None:
        if self._event_sink is not None:
            self._event_sink(event_name, payload)

    def ingest(self, alert: AlertEvent) -> IncidentRecord:
        open_incidents = [
            inc
            for inc in self.incidents
            if inc.status
            in {
                IncidentStatus.OPEN,
                IncidentStatus.ANALYZING,
                IncidentStatus.NEEDS_REVIEW,
                IncidentStatus.MITIGATING,
            }
        ]
        matched = self.correlator.find_matching_incident(alert, open_incidents)
        if matched is not None:
            matched.alerts.append(alert)
            if alert.service not in matched.services:
                matched.services.append(alert.service)
            self._emit("incidentUpdated", matched.model_dump(by_alias=True, mode="json"))
            return matched

        self._counter += 1
        inc_id = f"INC-{self._counter:04d}"
        node = self.topology.services.get(alert.service)
        team = node.team if node else alert.team
        incident = IncidentRecord(
            id=inc_id,
            title=f"{alert.service}: {alert.alert_name}",
            team=team,
            status=IncidentStatus.OPEN,
            services=[alert.service],
            alerts=[alert],
            opened_at=alert.timestamp,
        )
        self._incidents[inc_id] = incident
        self._order.append(inc_id)
        self.correlator.register_incident(incident)
        self._emit("incidentCreated", incident.model_dump(by_alias=True, mode="json"))
        return incident

    def analyze(self, incident_id: str) -> IncidentRecord:
        incident = self._incidents[incident_id]
        timestamps = [a.timestamp for a in incident.alerts]
        min_ts = min(timestamps) if timestamps else incident.opened_at
        max_ts = max(timestamps) if timestamps else incident.opened_at

        alert_summaries = [
            redact_pii(f"{a.service} {a.alert_name}: {a.summary}").text
            for a in incident.alerts[:10]
        ]
        envelope = TaskEnvelope(
            incident_id=incident.id,
            services=list(incident.services),
            alert_summaries=alert_summaries,
            window_start=min_ts - timedelta(minutes=15),
            window_end=max_ts + timedelta(minutes=5),
        )

        root_cause = self.monitoring.investigate(envelope)
        incident.root_cause = root_cause
        self._emit("analysisReady", root_cause.model_dump(by_alias=True, mode="json"))

        if root_cause.needs_review:
            incident.status = IncidentStatus.NEEDS_REVIEW
        else:
            proposal = self.suggestion.propose(root_cause)
            incident.runbook = proposal
            self._emit("suggestionReady", proposal.model_dump(by_alias=True, mode="json"))

        self._emit("modelUsage", self.gateway.get_usage())
        return incident

    def close(self, incident_id: str) -> IncidentRecord:
        incident = self._incidents[incident_id]
        incident.status = IncidentStatus.RESOLVED
        incident.closed_at = datetime.now(UTC)
        draft = self.suggestion.draft_postmortem(incident)
        incident.postmortem = draft
        if draft.skill_card_draft is not None:
            self._emit(
                "skillCardDrafted",
                draft.skill_card_draft.model_dump(by_alias=True, mode="json"),
            )
        self._emit("incidentUpdated", incident.model_dump(by_alias=True, mode="json"))
        return incident

    def run_storm(self, alerts: list[AlertEvent]) -> list[IncidentRecord]:
        for alert in sorted(alerts, key=lambda a: a.timestamp):
            self.ingest(alert)
        for inc in self.incidents:
            if inc.status in {IncidentStatus.OPEN, IncidentStatus.NEEDS_REVIEW}:
                self.analyze(inc.id)
        return self.incidents
