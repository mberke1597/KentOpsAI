"""Stage-1 Fast Alert Correlation (Deterministic time window + topology + embedding)."""

from __future__ import annotations

import math
from datetime import timedelta
from typing import TYPE_CHECKING

from kentops_agents.contracts import AlertEvent, IncidentRecord, ServiceTopology

if TYPE_CHECKING:
    from kentops_agents.gateway.service import ModelGateway


def cosine_similarity(a: list[float], b: list[float]) -> float:
    dot = sum(x * y for x, y in zip(a, b))
    na = math.sqrt(sum(x * x for x in a)) or 1.0
    nb = math.sqrt(sum(y * y for y in b)) or 1.0
    return dot / (na * nb)


class AlertCorrelator:
    def __init__(
        self,
        topology: ServiceTopology,
        gateway: ModelGateway,
        window_minutes: int = 10,
        similarity_threshold: float = 0.72,
    ) -> None:
        self.topology = topology
        self.gateway = gateway
        self.window = timedelta(minutes=window_minutes)
        self.similarity_threshold = similarity_threshold
        self._incident_embeddings: dict[str, list[float]] = {}

    def find_matching_incident(
        self, alert: AlertEvent, open_incidents: list[IncidentRecord]
    ) -> IncidentRecord | None:
        """Return an open incident that matches by time window + (topology OR semantic similarity)."""
        if not open_incidents:
            return None

        alert_text = f"{alert.service} {alert.alert_name} {alert.metric} {alert.summary}"
        alert_vec = self.gateway.embed([alert_text], agent="monitoring")[0]

        best_match: IncidentRecord | None = None
        best_score = -1.0

        for inc in open_incidents:
            latest_ts = max((a.timestamp for a in inc.alerts), default=inc.opened_at)
            if abs(alert.timestamp - latest_ts) > self.window:
                continue

            topo_related = any(
                self.topology.are_related(alert.service, svc) for svc in inc.services
            )

            inc_vec = self._incident_embeddings.get(inc.id)
            if inc_vec is None:
                inc_text = " ".join(
                    f"{a.service} {a.alert_name} {a.summary}" for a in inc.alerts[:5]
                )
                inc_vec = self.gateway.embed([inc_text], agent="monitoring")[0]
                self._incident_embeddings[inc.id] = inc_vec
            sim = cosine_similarity(alert_vec, inc_vec)

            if topo_related or sim >= self.similarity_threshold:
                score = sim + (0.25 if topo_related else 0.0)
                if score > best_score:
                    best_score = score
                    best_match = inc

        return best_match

    def register_incident(self, incident: IncidentRecord) -> None:
        inc_text = " ".join(
            f"{a.service} {a.alert_name} {a.summary}" for a in incident.alerts[:5]
        )
        self._incident_embeddings[incident.id] = self.gateway.embed(
            [inc_text], agent="monitoring"
        )[0]
