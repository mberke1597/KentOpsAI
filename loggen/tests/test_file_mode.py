"""Dosya modu: aynı seed aynı çıktıyı verir (mevcut samples/ tekrarlanabilir kalır), sözleşme alanları yalnızca isteğe bağlı eklenir."""
import hashlib
import json

import pytest
from common import SEV, ContractCfg, enrich, to_otel, to_otlp_batches
from conftest import sim_args
from generate_ispark import Sim as IsparkSim
from generate_istanbulkart import Sim as IstanbulkartSim

APPS = {"ispark": IsparkSim, "istanbulkart": IstanbulkartSim}
# Sabit sha256: Rng akışı veya log gövdeleri değişirse bu test kırılır (kasıtlı değişiklikte güncellenir).
GOLDEN = {
    "ispark": (13671, "6a3cf9cda61fc6d2f7d060528ca4829ea600f7ce541b2997dd5357ec621e93ee"),
    "istanbulkart": (12898, "67dd391f5f4581cbbe4eb328a2f2203e41fb3391297523d8b213eda9fc5158d1"),
}


def run(app, **over):
    recs = APPS[app](sim_args(app, **over)).run()
    recs.sort(key=lambda x: x["ts"])
    return recs


def digest(recs):
    return hashlib.sha256("\n".join(json.dumps(to_otel(r), ensure_ascii=False) for r in recs).encode()).hexdigest()


@pytest.mark.parametrize("app", APPS)
def test_file_mode_is_deterministic_and_pinned(app):
    a, b = run(app), run(app)
    assert digest(a) == digest(b)
    n, h = GOLDEN[app]
    assert (len(a), digest(a)) == (n, h)


@pytest.mark.parametrize("app", APPS)
def test_seed_changes_output(app):
    assert digest(run(app)) != digest(run(app, seed=1234))


@pytest.mark.parametrize("app", APPS)
def test_naming_is_loggens_own(app):
    """Karar: loggen adlandırması kaynak doğrudur (ispark-*, istanbulkart-*, service.namespace=ispark|istanbulkart)."""
    recs = run(app)
    assert {r["res"]["service.namespace"] for r in recs} == {app}
    assert all(r["svc"].startswith(app + "-") and r["res"]["service.name"] == r["svc"] for r in recs)


@pytest.mark.parametrize("app", APPS)
def test_legacy_file_output_has_no_contract_attrs(app):
    recs = run(app)
    assert not any("kentops.team" in r["res"] for r in recs)


@pytest.mark.parametrize("app", APPS)
def test_contract_attrs_present(app):
    recs = [enrich(r, ContractCfg()) for r in run(app)]
    for r in recs:
        res = r["res"]
        assert res["kentops.team"] in {"ispark", "istanbulkart", "metro", "traffic", "environment"}
        assert res["kentops.service_type"] in {"web", "api", "db", "worker", "gateway"}
        assert res["kentops.synthetic"] is True
        assert res["deployment.environment"] == "demo"
        assert res["service.name"].startswith(app + "-")
        assert res["service.namespace"] == app
        assert (r["trace"] is not None) == ("kentops.request_id" in r["attrs"])
        if SEV[r["sev"]] >= SEV["WARN"]:
            assert r["attrs"].get("event.name"), r["body"]
    assert len({r["attrs"]["kentops.request_id"] for r in recs if r["trace"]}) > 100


def test_environment_is_configurable():
    r = enrich(run("ispark")[0], ContractCfg(environment="staging"))
    assert r["res"]["deployment.environment"] == "staging"


def test_team_mapping_follows_app_names():
    by = {}
    for app in APPS:
        for r in (enrich(x, ContractCfg()) for x in run(app)):
            by[r["svc"]] = r["res"]["kentops.team"]
    assert by["ispark-payment-service"] == "ispark" and by["istanbulkart-topup-service"] == "istanbulkart"
    assert by["ispark-park-service"] == "ispark" and by["istanbulkart-qr-service"] == "istanbulkart"


@pytest.mark.parametrize("app", APPS)
def test_otlp_body_shape_and_severity(app):
    recs = [enrich(r, ContractCfg()) for r in run(app)[:500]]
    body = to_otlp_batches(recs)
    assert set(body) == {"resourceLogs"}
    n = 0
    for rl in body["resourceLogs"]:
        keys = {a["key"]: a["value"] for a in rl["resource"]["attributes"]}
        assert {"service.name", "service.namespace", "kentops.team", "kentops.synthetic", "deployment.environment"} <= set(keys)
        assert keys["kentops.synthetic"] == {"boolValue": True}
        for lr in rl["scopeLogs"][0]["logRecords"]:
            n += 1
            # sözleşme modunda severityText küçük harf (Loki detected_level="error"), severityNumber OTel'e göre kesin
            assert lr["severityText"].islower() and lr["severityNumber"] == SEV[lr["severityText"].upper()]
            assert lr["body"]["stringValue"]
            assert int(lr["timeUnixNano"]) > 0
            if "traceId" in lr:
                assert len(lr["traceId"]) == 32 and len(lr["spanId"]) == 16
    assert n == 500
