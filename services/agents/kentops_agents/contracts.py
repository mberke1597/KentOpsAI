"""Shared Pydantic contracts for KentOps Python agents.

Aligned with plan.md (§5.2 /internal API, §5.4 model-gateway, §5.5 skill-card, §5.6 fix-pr).
Supports camelCase JSON serialization via `model_dump(by_alias=True, mode="json")`
for seamless interoperability with the .NET BFF while keeping Pythonic snake_case internally.
"""

from __future__ import annotations

from datetime import datetime, timezone
from enum import Enum
from typing import Any

from pydantic import BaseModel, ConfigDict, Field


def _to_camel(value: str) -> str:
    parts = value.split("_")
    return parts[0] + "".join(p.capitalize() for p in parts[1:])


class CamelModel(BaseModel):
    model_config = ConfigDict(alias_generator=_to_camel, populate_by_name=True)


class Severity(str, Enum):
    INFO = "info"
    WARNING = "warning"
    CRITICAL = "critical"


class GuardClass(str, Enum):
    ALLOWED = "allowed"
    NEEDS_APPROVAL = "needs_approval"
    BLOCKED = "blocked"


class IncidentStatus(str, Enum):
    OPEN = "open"
    ANALYZING = "analyzing"
    NEEDS_REVIEW = "needs_review"
    MITIGATING = "mitigating"
    RESOLVED = "resolved"
    CLOSED = "closed"


class AlertEvent(CamelModel):
    """Normalized incoming alert (matches alerts.in stream / Alertmanager webhook)."""

    id: str
    service: str
    alert_name: str
    metric: str
    value: float
    threshold: float
    severity: Severity = Severity.WARNING
    summary: str
    team: str = "platform"
    timestamp: datetime = Field(default_factory=lambda: datetime.now(timezone.utc))
    labels: dict[str, str] = Field(default_factory=dict)


class ServiceNode(CamelModel):
    """Service + shared infrastructure dependencies (app-to-app and app-to-infra)."""

    name: str
    team: str = "platform"
    service_type: str = "api"
    depends_on: list[str] = Field(default_factory=list)
    shared_infra: list[str] = Field(
        default_factory=list,
        description="Shared resources: DB, Redis, Ingress, TLS Cert, K8s Node, etc.",
    )


class ServiceTopology(CamelModel):
    services: dict[str, ServiceNode] = Field(default_factory=dict)

    def are_related(self, svc_a: str, svc_b: str) -> bool:
        if svc_a == svc_b:
            return True
        node_a = self.services.get(svc_a)
        node_b = self.services.get(svc_b)
        if not node_a or not node_b:
            return False
        if svc_b in node_a.depends_on or svc_a in node_b.depends_on:
            return True
        return bool(set(node_a.shared_infra) & set(node_b.shared_infra))

    def shared_resources(self, svc_a: str, svc_b: str) -> list[str]:
        node_a = self.services.get(svc_a)
        node_b = self.services.get(svc_b)
        if not node_a or not node_b:
            return []
        return sorted(set(node_a.shared_infra) & set(node_b.shared_infra))


class TaskEnvelope(CamelModel):
    """Scoped task brief passed from Orchestrator to MonitoringSubagent (no raw logs)."""

    incident_id: str
    services: list[str]
    alert_summaries: list[str]
    window_start: datetime
    window_end: datetime
    max_investigation_steps: int = 4
    max_log_lines: int = 30


class EvidenceItem(CamelModel):
    """Single piece of masked evidence gathered from any observability layer."""

    evidence_id: str
    layer: str  # "app_log" | "trace" | "infra_event" | "change_event" | "past_incident"
    source: str
    timestamp: datetime
    summary: str
    query: str = ""
    pii_redacted_count: int = 0


class InvestigationStep(CamelModel):
    step_no: int
    skill_called: str
    reason: str
    findings_count: int


class RootCauseResult(CamelModel):
    """Structured output of MonitoringSubagent. Only this DTO is visible to SuggestionSubagent."""

    incident_id: str
    affected_services: list[str]
    hypothesis: str
    plain_summary_tr: str = ""
    confidence: float = Field(ge=0.0, le=1.0)
    needs_review: bool = False
    evidence: list[EvidenceItem] = Field(default_factory=list)
    investigation_trace: list[InvestigationStep] = Field(default_factory=list)
    root_cause_category: str = "unknown"


class RunbookStep(CamelModel):
    action_id: str
    title: str
    command: str
    guard: GuardClass
    guard_reason: str
    rollback_hint: str | None = None


class FixPrProposal(CamelModel):
    """GitOps Fix PR proposal validated by Security Guard (matches plan.md §5.6)."""

    repo: str = "ibb/city-manifests"
    branch: str
    title: str
    target_path: str
    change_summary: str
    kind: str  # "image_revert" | "config_change" | "scale"
    guard: GuardClass
    guard_reason: str


class RunbookProposal(CamelModel):
    incident_id: str
    runbook_id: str | None = None
    runbook_title: str
    similarity_score: float = 0.0
    similar_skill_cards: list[dict[str, Any]] = Field(default_factory=list)
    steps: list[RunbookStep] = Field(default_factory=list)
    fix_pr: FixPrProposal | None = None


class SkillCardDraft(CamelModel):
    """Draft skill card produced after incident resolution (status is always 'draft')."""

    title: str
    team: str
    service_type: str = "api"
    symptoms: list[str] = Field(default_factory=list)
    error_patterns: list[str] = Field(default_factory=list)
    root_cause: str
    fix_steps: list[str] = Field(default_factory=list)
    fix_kind: str = "manual"  # "image_revert" | "config_change" | "scale" | "manual"
    source_incident_id: str
    status: str = "draft"


class PostmortemDraft(CamelModel):
    incident_id: str
    markdown: str
    skill_card_draft: SkillCardDraft | None = None
    generated_at: datetime = Field(default_factory=lambda: datetime.now(timezone.utc))


class IncidentRecord(CamelModel):
    """Aggregate incident state aligned with BFF /internal and SignalR events."""

    id: str
    title: str
    team: str = "platform"
    status: IncidentStatus = IncidentStatus.OPEN
    services: list[str] = Field(default_factory=list)
    alerts: list[AlertEvent] = Field(default_factory=list)
    opened_at: datetime = Field(default_factory=lambda: datetime.now(timezone.utc))
    closed_at: datetime | None = None
    root_cause: RootCauseResult | None = None
    runbook: RunbookProposal | None = None
    postmortem: PostmortemDraft | None = None


class ChatMessage(CamelModel):
    role: str  # "system" | "user" | "assistant"
    content: str


class ChatResponse(CamelModel):
    text: str
    model: str
    local: bool
    tokens: int
    latency_ms: float
    gpu_ms: float = 0.0
    cost_usd: float = 0.0


class ModelCallMetric(CamelModel):
    timestamp: datetime = Field(default_factory=lambda: datetime.now(timezone.utc))
    agent: str = "agents"
    task: str
    model: str
    local: bool
    tokens: int
    latency_ms: float
    gpu_ms: float = 0.0
    cost_usd: float = 0.0
    pii_blocked_count: int = 0
    metadata: dict[str, Any] = Field(default_factory=dict)
