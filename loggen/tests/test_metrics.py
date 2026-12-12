"""OTLP metrikleri: loglardan türetilen istek histogramı ve CPU göstergesi, senaryoda hata artışı, gönderim."""
import json
from datetime import datetime

from common import TZ, ContractCfg, enrich
from conftest import FakeClock
from metrics import BOUNDS, Metrics, MetricsExporter, metrics_url, request_of
from test_follow import ListSender, advance, make_follower


def rec(svc="ispark-mobile-bff", sev="INFO", **attrs):
    t = datetime(2026, 12, 12, 11, 0, tzinfo=TZ)
    return enrich({"ts": t, "svc": svc, "sev": sev, "body": "x", "trace": None, "span": None, "attrs": attrs,
                   "res": {"service.name": svc, "service.namespace": "ispark", "k8s.pod.name": svc + "-0"}}, ContractCfg())


def test_request_detection_rules():
    assert request_of(rec(**{"http.response.status_code": 502, "duration_ms": 1500, "http.route": "/a"})) == ("GET", "/a", 502, 1.5)
    assert request_of(rec(duration_ms=20)) == ("GET", None, 200, 0.02)
    assert request_of(rec(sev="ERROR", duration_ms=20))[2] == 500
    assert request_of(rec(**{"http.response.status_code": 429}))[3] == 0.005
    assert request_of(rec(duration_ms=20, **{"peer.service": "bank"})) is None          # giden çağrı
    assert request_of(rec(**{"peer.service": "bank", "http.response.status_code": 502}))[2] == 502
    assert request_of(rec(svc="ispark-postgres", duration_ms=20)) is None                # veritabanı HTTP sunmaz
    assert request_of(rec(svc="ispark-occupancy-sync", duration_ms=20)) is None         # worker
    assert request_of(rec()) is None


def points(body, name):
    out = []
    for rm in body["resourceMetrics"]:
        res = {a["key"]: next(iter(a["value"].values())) for a in rm["resource"]["attributes"]}
        for m in rm["scopeMetrics"][0]["metrics"]:
            if m["name"] == name:
                out.append((res, m))
    return out


def status_of(dp):
    return next(a["value"]["intValue"] for a in dp["attributes"] if a["key"] == "http.response.status_code")


def test_snapshot_is_cumulative_histogram_plus_cpu_for_every_resource():
    m = Metrics(now=lambda: 1000.0)
    m.observe([rec(duration_ms=20, **{"http.route": "/r"}), rec(duration_ms=3000, **{"http.route": "/r", "http.response.status_code": 503})])
    m.observe([rec(svc="ispark-postgres", duration_ms=5)])        # DB: istek değil ama 'up' sinyali var
    body = m.snapshot()
    hist = points(body, "http.server.request.duration")
    assert len(hist) == 1 and hist[0][0]["service.name"] == "ispark-mobile-bff" and hist[0][0]["kentops.team"] == "otopark"
    assert hist[0][1]["unit"] == "s" and hist[0][1]["histogram"]["aggregationTemporality"] == 2
    codes = {status_of(d): d for d in hist[0][1]["histogram"]["dataPoints"]}
    assert set(codes) == {"200", "503"}
    d = codes["503"]
    assert d["count"] == "1" and d["sum"] == 3.0 and len(d["bucketCounts"]) == len(BOUNDS) + 1 and sum(map(int, d["bucketCounts"])) == 1
    cpu = points(body, "process.cpu.utilization")
    assert {r["service.name"] for r, _ in cpu} == {"ispark-mobile-bff", "ispark-postgres"}
    m.observe([rec(duration_ms=20, **{"http.route": "/r"})])
    again = {d["count"] for d in points(m.snapshot(), "http.server.request.duration")[0][1]["histogram"]["dataPoints"]}
    assert "2" in again                                              # cumulative: sayaç sıfırlanmaz


def test_traced_records_become_one_request_per_service_trace():
    t = [1000.0]
    m = Metrics(now=lambda: t[0])
    ok = [rec(), rec(duration_ms=40, **{"http.route": "/p"})]
    bad = [rec(), rec(sev="ERROR", **{"peer.service": "bank", "http.response.status_code": 502})]
    for r, tr in ((ok, "a" * 32), (bad, "b" * 32)):
        for x in r:
            x["trace"] = tr
    m.observe(ok + bad)
    assert points(m.snapshot(), "http.server.request.duration") == []        # istek henüz bitmedi (kayıt gelebilir)
    t[0] += 30
    dps = points(m.snapshot(), "http.server.request.duration")[0][1]["histogram"]["dataPoints"]
    assert {status_of(d): d["count"] for d in dps} == {"200": "1", "502": "1"}


def test_idle_resources_are_pruned():
    t = [0.0]
    m = Metrics(now=lambda: t[0])
    m.observe([rec(duration_ms=5)])
    t[0] = 4000
    assert m.snapshot()["resourceMetrics"] == []


def test_exporter_posts_to_v1_metrics_and_survives_failures():
    m = Metrics()
    m.observe([rec(duration_ms=5)])
    sent, calls = [], []

    def post(url, body):
        calls.append(1)
        if len(calls) == 1:
            raise OSError("collector yok")
        sent.append((url, json.loads(body)))

    ex = MetricsExporter(m, "http://c:4318", post=post, log=lambda *a, **k: None)
    assert ex.flush() is False and ex.flush() is True
    assert sent[0][0] == "http://c:4318/v1/metrics" == metrics_url("http://c:4318/")
    assert ex.failed == 1 and ex.sent == 1


def run_ispark(tmp_path, minutes, scenario=None):
    clock = FakeClock(datetime(2026, 12, 12, 14, 0, 0, tzinfo=TZ))
    m = Metrics(now=lambda: clock.now().timestamp())
    f, _ = make_follower("ispark", clock, tmp_path, peak_rps=2.0)
    f.metrics, f.sender = m, ListSender()
    advance(f, clock, 120)
    if scenario:
        assert f._handle("start", scenario, {"duration_min": 6.0}, clock.now())[0] == 200
    advance(f, clock, minutes * 60)
    return m.snapshot()


def totals(body, service):
    n = err = 0
    for res, mt in points(body, "http.server.request.duration"):
        if res["service.name"] != service:
            continue
        for d in mt["histogram"]["dataPoints"]:
            n += int(d["count"])
            err += int(d["count"]) if status_of(d).startswith("5") else 0
    return n, err


def test_follow_emits_metrics_for_services_and_scenario_raises_errors(tmp_path):
    calm = run_ispark(tmp_path / "a", 8)
    n, err = totals(calm, "ispark-mobile-bff")
    assert n > 50 and err / n < 0.05
    cpu_services = {r["service.name"] for r, _ in points(calm, "process.cpu.utilization")}
    assert {"ispark-mobile-bff", "ispark-park-service", "ispark-postgres"} <= cpu_services
    hot = run_ispark(tmp_path / "b", 8, scenario="B")
    assert totals(hot, "ispark-payment-service")[1] > totals(calm, "ispark-payment-service")[1], \
        "senaryo B ödeme servisinin 5xx sayısını artırmalı"
