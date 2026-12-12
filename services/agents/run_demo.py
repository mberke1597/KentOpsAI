"""Run a single blind scenario through the KentOps Orchestrator (without passing expected labels)."""

from __future__ import annotations

import json
import sys
import time
from pathlib import Path

from kentops_agents.contracts import AlertEvent, ServiceTopology
from kentops_agents.gateway import ModelGateway
from kentops_agents.orchestrator import Orchestrator
from kentops_agents.skills import (
    InMemoryTelemetryBackend,
    PastIncidentStore,
    RunbookStore,
)


def main() -> int:
    if len(sys.argv) < 2:
        print("Kullanim: python run_demo.py <senaryo_json>")
        return 1

    base_dir = Path(__file__).resolve().parent
    scenario_path = Path(sys.argv[1])
    if not scenario_path.is_absolute():
        scenario_path = base_dir / scenario_path

    scenario = json.loads(scenario_path.read_text(encoding="utf-8"))
    # Blind guarantee: never pass scenario["expected"] or description to Orchestrator
    topology = ServiceTopology.model_validate(scenario.get("topology", {}))
    alerts = [AlertEvent.model_validate(a) for a in scenario.get("alerts", [])]
    telemetry = InMemoryTelemetryBackend.from_scenario(scenario)

    gateway = ModelGateway()
    runbooks = RunbookStore.from_json_file(base_dir / "data" / "runbooks.json", gateway)
    past = PastIncidentStore.from_json_file(base_dir / "data" / "past_incidents.json", gateway)

    orch = Orchestrator(
        gateway=gateway,
        topology=topology,
        telemetry=telemetry,
        runbooks=runbooks,
        past_incidents=past,
    )

    t0 = time.perf_counter()
    incidents = orch.run_storm(alerts)
    elapsed_ms = (time.perf_counter() - t0) * 1000.0

    print(f"Senaryo: {scenario.get('scenario_id', scenario_path.name)}")
    print(f"Alarm -> Olay: {len(alerts)} -> {len(incidents)} (sure: {elapsed_ms:.1f} ms)")
    print("-" * 72)

    for inc in incidents:
        rc = inc.root_cause
        print(f"[{inc.id}] Servisler: {', '.join(inc.services)} | Alarmlar: {len(inc.alerts)} | Durum: {inc.status.value}")
        if rc:
            print(f"  Kategori : {rc.root_cause_category} (guven: {rc.confidence:.2f}, review={rc.needs_review})")
            print(f"  Hipotez  : {rc.hypothesis}")
            steps_str = " -> ".join(f"{s.skill_called}({s.findings_count})" for s in rc.investigation_trace)
            print(f"  Arastirma: {steps_str}")
        if inc.runbook:
            print(f"  Runbook  : {inc.runbook.runbook_title}")
            for st in inc.runbook.steps:
                print(f"    - [{st.guard.value}] {st.title}: {st.command}")
            if inc.runbook.fix_pr:
                pr = inc.runbook.fix_pr
                print(f"  GitOps PR: [{pr.guard.value}] {pr.branch} -> {pr.target_path}")
        print()

    print("Model kullanimi:", gateway.get_usage())
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
