"""Runbook RAG store (in-memory vector search, pgvector-compatible interface)."""

from __future__ import annotations

import json
from pathlib import Path
from typing import TYPE_CHECKING

from kentops_agents.contracts import CamelModel
from kentops_agents.skills.correlate_alerts import cosine_similarity

if TYPE_CHECKING:
    from kentops_agents.gateway.service import ModelGateway


class RunbookStepTemplate(CamelModel):
    title: str
    command: str
    rollback_hint: str | None = None


class RunbookDocument(CamelModel):
    id: str
    title: str
    category: str
    team: str = "platform"
    description: str
    fix_kind: str = "manual"  # "image_revert" | "config_change" | "scale" | "manual"
    target_manifest: str | None = None
    steps: list[RunbookStepTemplate]


class RunbookStore:
    def __init__(self, gateway: ModelGateway) -> None:
        self.gateway = gateway
        self._items: list[tuple[RunbookDocument, list[float]]] = []

    def add(self, docs: list[RunbookDocument]) -> None:
        if not docs:
            return
        texts = [f"{d.title} {d.category} {d.description}" for d in docs]
        vectors = self.gateway.embed(texts, agent="suggestion")
        for doc, vec in zip(docs, vectors):
            self._items.append((doc, vec))

    def search(self, query: str, top_k: int = 3) -> list[tuple[RunbookDocument, float]]:
        if not self._items or top_k <= 0:
            return []
        q_vec = self.gateway.embed([query], agent="suggestion")[0]
        scored = [
            (doc, cosine_similarity(q_vec, vec)) for doc, vec in self._items
        ]
        scored.sort(key=lambda pair: pair[1], reverse=True)
        return scored[:top_k]

    @classmethod
    def from_json_file(cls, path: Path, gateway: ModelGateway) -> RunbookStore:
        raw = json.loads(path.read_text(encoding="utf-8"))
        docs = [RunbookDocument.model_validate(item) for item in raw]
        store = cls(gateway=gateway)
        store.add(docs)
        return store
