"""Follow (gerçek zamanlı) modu: sahte saatle zaman damgası kayması, gün dönüşü, senaryo tetikleme, gizli etiket, HTTP kontrolü."""
import json
import threading
import time
import urllib.error
import urllib.request
from datetime import datetime, timedelta
from itertools import pairwise

import pytest
from common import TZ, ContractCfg
from conftest import FakeClock, sim_args
from follow import ControlServer, Follower
from generate_ispark import Sim as IsparkSim
from generate_istanbulkart import Sim as IstanbulkartSim
from runtime import make_sim_factory


class ListSender:
    """Sender yerine geçen basit kuyruk (iş parçacığı yok)."""

    def __init__(self):
        self.recs, self.sent, self.dropped, self.failed_posts = [], 0, 0, 0

    def submit(self, recs):
        self.recs.extend(recs)

    def pending(self):
        return 0


def make_follower(app, clock, tmp_path, **over):
    cls = IsparkSim if app == "ispark" else IstanbulkartSim
    over.setdefault("no_scenarios", True)
    a = sim_args(app, follow=True, **over)
    if a.no_scenarios:
        for k in ("deploy_at", "rollback_at", "qr_deploy_at", "qr_rollback_at", "qr_purge_at", "gw_start", "gw_end"):
            if hasattr(a, k):
                setattr(a, k, "00:00")
    sender = ListSender()
    f = Follower(app, make_sim_factory(cls, a), sender, clock=clock, cfg=ContractCfg(),
                 labels_path=str(tmp_path / "labels" / "run-labels.jsonl"), log=lambda *x, **k: None, stats_every_s=1e9)
    return f, sender


def advance(f, clock, seconds, dt=0.25):
    for _ in range(int(seconds / dt)):
        assert f.step()
        clock.sleep(dt)


def test_timestamps_are_wall_clock_and_never_in_the_future(fake_clock, tmp_path):
    f, s = make_follower("ispark", fake_clock, tmp_path)
    start = fake_clock.now()
    advance(f, fake_clock, 180)
    assert s.recs, "3 dakikada hiç kayıt çıkmadı"
    stamps = [r["ts"] for r in s.recs]
    assert min(stamps) >= start - timedelta(seconds=1)              # geçmiş dakikalar yeniden gönderilmez
    assert max(stamps) <= fake_clock.now()                          # gelecekten kayıt yok (Loki 'too new' reddi)
    # duvar saatinde yayılır: ilk ve son kayıt arasında gerçekten dakikalar var
    assert max(stamps) - min(stamps) > timedelta(minutes=2)
    worst_regress = max((a - b for a, b in pairwise(stamps)), default=timedelta(0))
    assert worst_regress <= timedelta(seconds=2)                    # ~sıralı (en çok 1-2 sn geri)
    assert all(r["res"]["kentops.team"] and r["res"]["service.namespace"] == "ispark" for r in s.recs)


def test_no_replay_after_restart_and_midday_state(fake_clock, tmp_path):
    f, s = make_follower("istanbulkart", fake_clock, tmp_path)
    advance(f, fake_clock, 30)
    assert all(r["ts"] >= datetime(2026, 12, 12, 11, 0, tzinfo=TZ) - timedelta(seconds=1) for r in s.recs)
    assert f.sim.day.strftime("%Y-%m-%d") == "2026-12-12"


def test_day_rollover_starts_next_day(tmp_path):
    clock = FakeClock(datetime(2026, 12, 12, 23, 59, 0, tzinfo=TZ))
    f, s = make_follower("ispark", clock, tmp_path)
    advance(f, clock, 150)
    assert f.sim.day.strftime("%Y-%m-%d") == "2026-12-13"
    stamps = [r["ts"] for r in s.recs]
    assert any(t.day == 12 for t in stamps) and any(t.day == 13 for t in stamps)
    assert max(stamps) <= clock.now()


def test_scenario_b_visible_in_stream_labels_hidden(tmp_path):
    clock = FakeClock(datetime(2026, 12, 12, 14, 0, 0, tzinfo=TZ))
    f, s = make_follower("ispark", clock, tmp_path, peak_rps=2.0)
    advance(f, clock, 60)
    n_before = len(s.recs)
    status, body = f._handle("start", "B", {"duration_min": 6.0}, clock.now())
    assert status == 200 and body["run_id"].startswith("ispark-B-")
    assert f._handle("start", "B", {}, clock.now())[0] == 409          # zaten etkin
    assert f._handle("start", "Z", {}, clock.now())[0] == 404
    advance(f, clock, 7 * 60)
    stream = s.recs[n_before:]
    bank = [r for r in stream if r["svc"] == "ispark-payment-service" and r["sev"] in ("WARN", "ERROR")
            and ("bank gateway" in r["body"] or "CircuitBreaker" in r["body"])]
    assert len(bank) >= 3, "banka geçidi hata örüntüsü akışta görünmüyor"
    assert any(r["attrs"].get("event.name", "").startswith(("payment.", "circuitbreaker.")) for r in bank)
    # gizli etiket akışa girmez
    blob = json.dumps(stream, default=str)
    for secret in ("root_cause", "INC-B", "expected_reasoning", "ispark-B-", "not_affected", "external_dependency_timeout"):
        assert secret not in blob, secret
    # ... ama etiket dosyasında ve API'de
    lines = [json.loads(x) for x in (tmp_path / "labels" / "run-labels.jsonl").read_text(encoding="utf-8").splitlines()]
    assert lines[0]["event"] == "start" and lines[0]["scenario"] == "B" and lines[0]["incident"]["id"] == "INC-B"
    assert lines[0]["incident"]["root_cause_type"] == "external_dependency_timeout"
    assert lines[0]["run_id"] == body["run_id"]
    assert f._handle("labels", None, {}, clock.now())[0] == 404            # etiketler HTTP ile okunamaz
    # süre bitti: tekrar başlatılabilir
    assert f._state("B")["state"] == "idle"
    assert f._handle("start", "B", {}, clock.now())[0] == 200


def test_scenario_a_stop_brings_rollback_events(tmp_path):
    clock = FakeClock(datetime(2026, 12, 12, 14, 0, 0, tzinfo=TZ))
    f, s = make_follower("ispark", clock, tmp_path, peak_rps=1.0)
    advance(f, clock, 1)
    advance(f, clock, 1)
    assert f._handle("start", "A", {"duration_min": 60}, clock.now())[0] == 200
    advance(f, clock, 5 * 60)
    texts = [r["body"] for r in s.recs]
    assert any("Rolling update started" in t and "2.14.0" in t for t in texts)
    assert not any("Manual rollback" in t for t in texts), "rollback olayları 'stop'tan önce üretilmemeli"
    assert f._handle("stop", "A", {}, clock.now())[0] == 200
    advance(f, clock, 4 * 60)
    assert any("Manual rollback" in r["body"] for r in s.recs)
    assert any("rollback of dep-482" in r["body"] for r in s.recs)
    assert f._state("A")["state"] == "idle"
    ev = [json.loads(x)["event"] for x in (tmp_path / "labels" / "run-labels.jsonl").read_text(encoding="utf-8").splitlines()]
    assert ev == ["start", "stop"]


def test_istanbulkart_scenario_d_deploys_fills_purges(tmp_path):
    clock = FakeClock(datetime(2026, 12, 12, 12, 0, 0, tzinfo=TZ))
    f, s = make_follower("istanbulkart", clock, tmp_path, peak_rps=1.5)
    advance(f, clock, 1)
    advance(f, clock, 1)
    assert f._handle("start", "D",{"duration_min": 5, "fill_min": 2}, clock.now())[0] == 200
    advance(f, clock, 16 * 60)
    texts = [r["body"] for r in s.recs]
    assert any("1.9.0" in t and "starting version" in t for t in texts)
    assert any("failed OOM" in t or "OOM" in t for t in texts)
    assert any("purge: UNLINK" in t for t in texts)
    assert f._state("D")["state"] == "idle"


def test_scenario_b_istanbulkart_reconciles_after_end(tmp_path):
    clock = FakeClock(datetime(2026, 12, 12, 14, 0, 0, tzinfo=TZ))
    f, s = make_follower("istanbulkart", clock, tmp_path, peak_rps=2.0)
    advance(f, clock, 1)
    advance(f, clock, 1)
    assert f._handle("start", "B", {"duration_min": 6}, clock.now())[0] == 200
    advance(f, clock, 25 * 60)
    texts = [r["body"] for r in s.recs]
    assert any("PENDING_RECONCILE" in t or "state mismatch" in t for t in texts)
    assert any("reconciliation run finished" in t for t in texts)


@pytest.fixture
def served(tmp_path):
    """Gerçek iş parçacığında çalışan Follower + ControlServer (saat sahte ama sleep çok kısa gerçek bekleme yapar)."""
    class QuickClock(FakeClock):
        def sleep(self, s):
            time.sleep(0.002)
            self.t += timedelta(seconds=s)

    clock = QuickClock(datetime(2026, 12, 12, 14, 0, 0, tzinfo=TZ))
    f, _ = make_follower("ispark", clock, tmp_path, peak_rps=0.5)
    srv = ControlServer(f, 0, token="sirr", host="127.0.0.1")
    srv.start()
    th = threading.Thread(target=f.run, daemon=True)
    th.start()
    yield f, f"http://127.0.0.1:{srv.httpd.server_address[1]}"
    f.stop()
    th.join(5)
    srv.close()


def call(url, method="GET", token="sirr", data=None):
    req = urllib.request.Request(url, data=json.dumps(data).encode() if data is not None else (b"" if method == "POST" else None), method=method)
    if token:
        req.add_header("Authorization", f"Bearer {token}")
    try:
        with urllib.request.urlopen(req, timeout=10) as r:
            return r.status, json.loads(r.read())
    except urllib.error.HTTPError as e:
        return e.code, json.loads(e.read())


def test_http_control_api(served):
    _, base = served
    assert call(base + "/healthz", token=None)[0] == 200
    assert call(base + "/scenarios", token=None)[0] == 401
    st, body = call(base + "/scenarios")
    assert st == 200 and {x["id"] for x in body["scenarios"]} == {"A", "B"} and all(x["state"] == "idle" for x in body["scenarios"])
    st, body = call(base + "/scenarios/B/start?duration_min=3", "POST")
    assert st == 200 and body["run_id"].startswith("ispark-B-") and body["params"]["duration_min"] == 3.0
    assert call(base + "/scenarios/B/start", "POST")[0] == 409
    assert call(base + "/scenarios/Q/start", "POST")[0] == 404
    assert next(x for x in call(base + "/scenarios")[1]["scenarios"] if x["id"] == "B")["state"] == "active"
    assert call(base + "/scenarios/B/stop", "POST")[0] == 200
    assert call(base + "/labels")[0] == 404                                 # ground truth HTTP ile okunamaz
    assert call(base + "/scenarios/A/start?duration_min=3&leak_p=1", "POST")[0] == 200
    blob = json.dumps([call(base + "/scenarios")[1], call(base + "/scenarios/A/stop", "POST")[1]], ensure_ascii=False)
    for secret in ("root_cause", "evidence", "external_dependency", "leak", "fill_min", "INC-", "banka", "sızıntı"):
        assert secret not in blob, secret
    assert call(base + "/nope")[0] == 404


def test_metro_scenarios_in_follow(tmp_path):
    from generate_metro import Sim as MetroSim
    clock = FakeClock(datetime(2026, 12, 12, 8, 0, 0, tzinfo=TZ))
    a = sim_args("ispark", follow=True, no_scenarios=True, seed=11, f_deploy_at="00:00", f_rollback_at="00:00",
                 g_start="18:05", g_minutes=30, surge_mult=9.0)
    sender = ListSender()
    f = Follower("metro", make_sim_factory(MetroSim, a), sender, clock=clock, cfg=ContractCfg(),
                 labels_path=str(tmp_path / "l.jsonl"), log=lambda *x, **k: None, stats_every_s=1e9)
    advance(f, clock, 1)
    assert f._handle("start", "G", {"duration_min": 5}, clock.now())[0] == 200
    advance(f, clock, 8 * 60)
    texts = [r["body"] for r in sender.recs]
    assert any("ops-feed event received line=M7" in t for t in texts)
    assert all(r["res"]["service.namespace"] == "metro-digital" and r["res"]["kentops.team"] == "ulasim" for r in sender.recs)
    assert f._handle("start", "F", {"duration_min": 4}, clock.now())[0] == 200
    advance(f, clock, 10 * 60)
    assert any("3.4.0" in r["body"] and "Rolling update" in r["body"] for r in sender.recs)
    assert any("rollback of dep-1031" in r["body"] for r in sender.recs)
