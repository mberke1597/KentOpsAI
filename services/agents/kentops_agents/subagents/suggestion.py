"""SuggestionSubagent: strictly isolated from raw telemetry/logs.

Accepts ONLY structured RootCauseResult / IncidentRecord metadata.
- propose(): deterministic RAG lookup + Security Guard classification + GitOps FixPrProposal.
- draft_postmortem(): LLM markdown draft + SkillCardDraft (status='draft').
"""

from __future__ import annotations

from kentops_agents.contracts import (
    ChatMessage,
    FixPrProposal,
    IncidentRecord,
    PostmortemDraft,
    RootCauseResult,
    RunbookProposal,
    RunbookStep,
    SkillCardDraft,
)
from kentops_agents.gateway.service import ModelGateway
from kentops_agents.skills.runbook_rag import RunbookDocument, RunbookStore
from kentops_agents.skills.security_guard import (
    classify_command,
    validate_gitops_pr_change,
)


class SuggestionSubagent:
    def __init__(self, gateway: ModelGateway, runbooks: RunbookStore) -> None:
        self.gateway = gateway
        self.runbooks = runbooks

    def propose(self, root_cause: RootCauseResult) -> RunbookProposal:
        if root_cause.needs_review:
            raise ValueError(
                f"Incident {root_cause.incident_id} needs manual review; suggestion skipped."
            )

        query = f"{root_cause.root_cause_category} {root_cause.hypothesis}"
        matches = self.runbooks.search(query, top_k=3)
        if not matches:
            return RunbookProposal(
                incident_id=root_cause.incident_id,
                runbook_title="Uygun runbook bulunamadi",
                similarity_score=0.0,
                steps=[],
            )

        chosen_doc: RunbookDocument = matches[0][0]
        chosen_score: float = matches[0][1]
        for doc, score in matches:
            if doc.category == root_cause.root_cause_category:
                chosen_doc = doc
                chosen_score = score
                break

        steps: list[RunbookStep] = []
        for idx, tmpl in enumerate(chosen_doc.steps, start=1):
            guard, reason = classify_command(tmpl.command)
            steps.append(
                RunbookStep(
                    action_id=f"{root_cause.incident_id}-a{idx}",
                    title=tmpl.title,
                    command=tmpl.command,
                    guard=guard,
                    guard_reason=reason,
                    rollback_hint=tmpl.rollback_hint,
                )
            )

        fix_pr: FixPrProposal | None = None
        if chosen_doc.target_manifest:
            pr_guard, pr_reason = validate_gitops_pr_change(
                chosen_doc.target_manifest, chosen_doc.fix_kind
            )
            fix_pr = FixPrProposal(
                repo="ibb/city-manifests",
                branch=f"ai/fix-{root_cause.incident_id.lower()}-{chosen_doc.category}",
                title=f"[KentOps AI] {chosen_doc.team}: {chosen_doc.title} ({root_cause.incident_id})",
                target_path=chosen_doc.target_manifest,
                change_summary=f"{chosen_doc.fix_kind}: {chosen_doc.title}",
                kind=chosen_doc.fix_kind,
                guard=pr_guard,
                guard_reason=pr_reason,
            )

        return RunbookProposal(
            incident_id=root_cause.incident_id,
            runbook_id=chosen_doc.id,
            runbook_title=chosen_doc.title,
            similarity_score=round(chosen_score, 4),
            steps=steps,
            fix_pr=fix_pr,
        )

    def draft_postmortem(self, incident: IncidentRecord) -> PostmortemDraft:
        # Strict context isolation: NEVER include incident.root_cause.evidence summaries
        alert_lines = [
            f"- {a.timestamp.isoformat()} [{a.service}] {a.alert_name}: {a.summary}"
            for a in incident.alerts[:10]
        ]
        rc = incident.root_cause
        rc_text = (
            f"Kategori: {rc.root_cause_category}, Guven: {rc.confidence:.2f}, "
            f"Hipotez: {rc.hypothesis}"
            if rc
            else "Kok neden henuz belirlenmedi."
        )
        step_lines = (
            [f"- {s.title} ({s.guard.value})" for s in incident.runbook.steps]
            if incident.runbook
            else ["- Manuel inceleme"]
        )

        prompt = (
            f"Asagidaki olay ozeti icin Turkce bir postmortem raporu taslagi hazirla.\n"
            f"Bolumler: Olay Ozeti, Zaman Cizelgesi, Kok Neden, Uygulanan/Onerilen Aksiyonlar, Onleyici Aksiyonlar.\n\n"
            f"Olay ID: {incident.id}\n"
            f"Baslik: {incident.title}\n"
            f"Ekip: {incident.team}\n"
            f"Servisler: {', '.join(incident.services)}\n"
            f"Alarmlar:\n" + "\n".join(alert_lines) + "\n\n"
            f"Kok Neden:\n{rc_text}\n\n"
            f"Aksiyonlar:\n" + "\n".join(step_lines)
        )

        resp = self.gateway.chat(
            task="suggestion.postmortem",
            agent="postmortem",
            messages=[
                ChatMessage(
                    role="system",
                    content="Sen SRE postmortem raportorusun. Kisa, net ve yapilandirilmis Turkce Markdown yaz.",
                ),
                ChatMessage(role="user", content=prompt),
            ],
            max_tokens=600,
        )

        fix_kind = (
            incident.runbook.fix_pr.kind
            if incident.runbook and incident.runbook.fix_pr
            else "manual"
        )
        skill_card = SkillCardDraft(
            title=f"{incident.team} - {rc.root_cause_category if rc else 'incident'} cozumu",
            team=incident.team,
            symptoms=[a.summary for a in incident.alerts[:5]],
            error_patterns=sorted({a.alert_name for a in incident.alerts})[:5],
            root_cause=rc.hypothesis if rc else incident.title,
            fix_steps=[s.title for s in incident.runbook.steps] if incident.runbook else [],
            fix_kind=fix_kind,
            source_incident_id=incident.id,
            status="draft",
        )

        return PostmortemDraft(
            incident_id=incident.id,
            markdown=resp.text,
            skill_card_draft=skill_card,
        )
