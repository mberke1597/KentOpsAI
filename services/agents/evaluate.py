"""Blind evaluation harness for KentOps AI scenarios and loggen OTel JSONL samples."""

from __future__ import annotations

import argparse
import json
import os
import time
from datetime import UTC, datetime
from pathlib import Path

from kentops_agents.contracts import AlertEvent, ServiceNode, ServiceTopology
from kentops_agents.gateway import ModelGateway
from kentops_agents.orchestrator import Orchestrator
from kentops_agents.skills import (
    InMemoryTelemetryBackend,
    PastIncidentStore,
    RunbookStore,
)


def _evaluate_scenario(scenario_path: Path, base_dir: Path) -> dict[str, object]:
    scenario = json.loads(scenario_path.read_text(encoding="utf-8"))
    expected = scenario.get("expected", {})

    # Fresh orchestrator per scenario; expected labels are NEVER passed to it
    gateway = ModelGateway()
    topology = ServiceTopology.model_validate(scenario.get("topology", {}))
    alerts = [AlertEvent.model_validate(a) for a in scenario.get("alerts", [])]
    telemetry = InMemoryTelemetryBackend.from_scenario(scenario)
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

    exp_count = expected.get("incident_count")
    exp_cats = expected.get("root_cause_category")
    if isinstance(exp_cats, str):
        exp_cat_list = [exp_cats]
    elif isinstance(exp_cats, list):
        exp_cat_list = [str(c) for c in exp_cats]
    else:
        exp_cat_list = []

    actual_cats = [
        inc.root_cause.root_cause_category if inc.root_cause else "unknown"
        for inc in incidents
    ]
    count_ok = len(incidents) == exp_count
    cats_ok = all(cat in actual_cats for cat in exp_cat_list)
    passed = count_ok and cats_ok

    return {
        "scenario": scenario.get("scenario_id", scenario_path.stem),
        "exp_count": exp_count,
        "act_count": len(incidents),
        "exp_cats": exp_cat_list,
        "act_cats": actual_cats,
        "passed": passed,
        "ms": round(elapsed_ms, 1),
    }


def _run_ispark_sample(sample_path: Path, base_dir: Path) -> None:
    topo = ServiceTopology(
        services={
            "ispark-park-service": ServiceNode(
                name="ispark-park-service",
                team="otopark",
                depends_on=["ispark-postgres"],
                shared_infra=["ispark-postgres"],
            ),
            "ispark-payment-service": ServiceNode(
                name="ispark-payment-service",
                team="odeme",
                depends_on=["ispark-postgres"],
                shared_infra=["ispark-postgres"],
            ),
            "ispark-mobile-bff": ServiceNode(
                name="ispark-mobile-bff",
                team="otopark",
                depends_on=["ispark-park-service", "ispark-payment-service"],
            ),
        }
    )
    gateway = ModelGateway()
    telemetry = InMemoryTelemetryBackend.from_otel_jsonl(sample_path, topo)
    runbooks = RunbookStore.from_json_file(base_dir / "data" / "runbooks.json", gateway)
    past = PastIncidentStore.from_json_file(base_dir / "data" / "past_incidents.json", gateway)
    orch = Orchestrator(gateway, topo, telemetry, runbooks, past)

    # Synthesize 2 firing alerts matching the OTel excerpt services
    sample_ts = datetime(2026, 12, 11, 14, 56, 0, tzinfo=UTC)
    alerts = [
        AlertEvent(
            id="ispark-1",
            service="ispark-park-service",
            alert_name="HikariPoolExhausted",
            metric="db_pool_utilization",
            value=1.0,
            threshold=0.85,
            summary="ispark-park-service HikariPool baglanti havuzu doldu",
            timestamp=sample_ts,
        ),
        AlertEvent(
            id="ispark-2",
            service="ispark-payment-service",
            alert_name="PaymentTimeout",
            metric="http_5xx_rate",
            value=0.15,
            threshold=0.02,
            summary="ispark-payment-service zaman asimi hatalari",
            timestamp=sample_ts,
        ),
    ]
    incidents = orch.run_storm(alerts)
    print("\n--- ISPARK OTel JSONL Ornegi ---")
    for inc in incidents:
        cat = inc.root_cause.root_cause_category if inc.root_cause else "unknown"
        conf = inc.root_cause.confidence if inc.root_cause else 0.0
        print(f"[{inc.id}] servisler={inc.services} kategori={cat} guven={conf:.2f}")


def _run_istanbulkart_sample(sample_path: Path, base_dir: Path) -> None:
    topo = ServiceTopology(
        services={
            "istanbulkart-topup-service": ServiceNode(
                name="istanbulkart-topup-service",
                team="odeme",
                depends_on=["istanbulkart-wallet-service", "istanbulkart-redis"],
                shared_infra=["istanbulkart-redis"],
            ),
            "istanbulkart-wallet-service": ServiceNode(
                name="istanbulkart-wallet-service",
                team="odeme",
                depends_on=["istanbulkart-redis"],
                shared_infra=["istanbulkart-redis"],
            ),
            "istanbulkart-qr-service": ServiceNode(
                name="istanbulkart-qr-service",
                team="ulasim",
                depends_on=["istanbulkart-wallet-service"],
                shared_infra=["istanbulkart-redis"],
            ),
        }
    )
    gateway = ModelGateway()
    telemetry = InMemoryTelemetryBackend.from_otel_jsonl(sample_path, topo)
    runbooks = RunbookStore.from_json_file(base_dir / "data" / "runbooks.json", gateway)
    past = PastIncidentStore.from_json_file(base_dir / "data" / "past_incidents.json", gateway)
    orch = Orchestrator(gateway, topo, telemetry, runbooks, past)

    sample_ts = datetime(2026, 12, 11, 14, 56, 0, tzinfo=UTC)
    alerts = [
        AlertEvent(
            id="ikart-1",
            service="istanbulkart-topup-service",
            alert_name="TopupTimeout",
            metric="http_5xx_rate",
            value=0.22,
            threshold=0.02,
            summary="istanbulkart-topup-service bakiye yukleme zaman asimi",
            timestamp=sample_ts,
        ),
        AlertEvent(
            id="ikart-2",
            service="istanbulkart-wallet-service",
            alert_name="WalletErrorSpike",
            metric="http_5xx_rate",
            value=0.18,
            threshold=0.02,
            summary="istanbulkart-wallet-service cuzdan islem hatalari",
            timestamp=sample_ts,
        ),
    ]
    incidents = orch.run_storm(alerts)
    print("\n--- ISTANBULKART OTel JSONL Ornegi ---")
    for inc in incidents:
        cat = inc.root_cause.root_cause_category if inc.root_cause else "unknown"
        conf = inc.root_cause.confidence if inc.root_cause else 0.0
        print(f"[{inc.id}] servisler={inc.services} kategori={cat} guven={conf:.2f}")


def main() -> int:
    parser = argparse.ArgumentParser(description="KentOps AI Blind Evaluator")
    parser.add_argument("--ispark-sample", type=Path, default=None, help="Optional OTel JSONL path")
    args = parser.parse_args()

    base_dir = Path(__file__).resolve().parent
    provider_label = os.getenv("KENTOPS_LLM_PROVIDER", "mock").lower()
    scenario_files = sorted((base_dir / "scenarios").glob("*.json"))

    print(f"Degerlendirme Modu: {provider_label} (Not: mock modu yalnizca boru hattini dogrular)")
    print(f"{'Senaryo':<18} | {'Olay (B/G)':<10} | {'Beklenen':<28} | {'Gercek':<28} | {'Durum':<6} | {'Sure(ms)'}")
    print("-" * 112)

    passed_count = 0
    for path in scenario_files:
        row = _evaluate_scenario(path, base_dir)
        if row["passed"]:
            passed_count += 1
        status_str = "GECTI" if row["passed"] else "KALDI"
        print(
            f"{row['scenario']!s:<18} | "
            f"{str(row['exp_count']) + '/' + str(row['act_count']):<10} | "
            f"{','.join(row['exp_cats']):<28} | "
            f"{','.join(row['act_cats']):<28} | "
            f"{status_str:<6} | {row['ms']}"
        )

    total = len(scenario_files)
    print("-" * 112)
    print(f"Dogruluk ({provider_label}): {passed_count}/{total}")

    if args.ispark_sample is not None:
        sample_p = args.ispark_sample if args.ispark_sample.is_absolute() else base_dir / args.ispark_sample
    else:
        out_default = base_dir / "../../loggen/out/ispark_2026-12-11.jsonl"
        excerpt_default = base_dir / "../../loggen/samples/ispark_incident_excerpt.jsonl"
        sample_p = out_default if out_default.exists() else (excerpt_default if excerpt_default.exists() else None)

    if sample_p is not None and sample_p.exists():
        _run_ispark_sample(sample_p, base_dir)

    ikart_out = base_dir / "../../loggen/out/istanbulkart_2026-12-11.jsonl"
    ikart_excerpt = base_dir / "../../loggen/samples/istanbulkart_incident_excerpt.jsonl"
    ikart_p = ikart_out if ikart_out.exists() else (ikart_excerpt if ikart_excerpt.exists() else None)
    if ikart_p is not None and ikart_p.exists():
        _run_istanbulkart_sample(ikart_p, base_dir)

    return 0


if __name__ == "__main__":
    raise SystemExit(main())
