"""Approved past incident memory store (enforces v_approved_knowledge rule)."""

from __future__ import annotations

import json
from datetime import datetime
from pathlib import Path
from typing import TYPE_CHECKING

from kentops_agents.contracts import CamelModel, EvidenceItem
from kentops_agents.skills.correlate_alerts import cosine_similarity

if TYPE_CHECKING:
    from kentops_agents.gateway.service import ModelGateway


class PastIncident(CamelModel):
    id: str
    occurred_at: datetime
    team: str
    services: list[str]
    symptom_summary: str
    root_cause_category: str
    resolution_summary: str
    approved: bool = True


class PastIncidentStore:
    def __init__(self, gateway: ModelGateway) -> None:
        self.gateway = gateway
        self._items: list[tuple[PastIncident, list[float]]] = []

    def add(self, incidents: list[PastIncident]) -> None:
        if not incidents:
            return
        texts = [f"{inc.symptom_summary} {inc.resolution_summary}" for inc in incidents]
        vectors = self.gateway.embed(texts, agent="monitoring")
        for inc, vec in zip(incidents, vectors):
            self._items.append((inc, vec))

    def search(
        self, query: str, top_k: int = 3, min_score: float = 0.5
    ) -> list[EvidenceItem]:
        if not self._items or top_k <= 0:
            return []
        q_vec = self.gateway.embed([query], agent="monitoring")[0]
        scored: list[tuple[PastIncident, float]] = []
        for inc, vec in self._items:
            # plan.md §5.5: unapproved skill cards/incidents must NEVER be returned
            if not inc.approved:
                continue
            score = cosine_similarity(q_vec, vec)
            if score >= min_score:
                scored.append((inc, score))

        scored.sort(key=lambda pair: pair[1], reverse=True)
        results: list[EvidenceItem] = []
        for inc, score in scored[:top_k]:
            results.append(
                EvidenceItem(
                    evidence_id=f"past_incident-{inc.id}",
                    layer="past_incident",
                    source=", ".join(inc.services),
                    timestamp=inc.occurred_at,
                    summary=(
                        f"[{inc.team} ekibi / {inc.root_cause_category}, skor={score:.2f}] "
                        f"Belirti: {inc.symptom_summary} | Cozum: {inc.resolution_summary}"
                    ),
                )
            )
        return results

    @classmethod
    def from_json_file(cls, path: Path, gateway: ModelGateway) -> PastIncidentStore:
        raw = json.loads(path.read_text(encoding="utf-8"))
        incidents = [PastIncident.model_validate(item) for item in raw]
        store = cls(gateway=gateway)
        store.add(incidents)
        return store
