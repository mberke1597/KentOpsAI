"""GitOps modu (İstanbulkart D): sürüm izleme (ReleaseWatcher), 'release' komutu, eylem route'u (POST /scenarios/{id}/actions/{name})."""
import json
import threading
import time
from datetime import datetime, timedelta

import pytest
from common import TZ
from conftest import FakeClock
from follow import ControlServer, ReleaseWatcher
from test_follow import advance, call, make_follower

SVC = "istanbulkart-qr-service"


def rel(f, clock, v):
    return f._handle("release", None, {"service": SVC, "version": v}, clock.now())


def ooms(s, after=None):
    return [r for r in s.recs if "OOM command not allowed" in r["body"] and (after is None or r["ts"] > after)]


def labels(tmp_path):
    p = tmp_path / "labels" / "run-labels.jsonl"
    return [json.loads(x) for x in p.read_text(encoding="utf-8").splitlines()] if p.exists() else []


@pytest.fixture
def ik(tmp_path):
    clock = FakeClock(datetime(2026, 12, 12, 12, 0, 0, tzinfo=TZ))
    f, s = make_follower("istanbulkart", clock, tmp_path, peak_rps=3.0)
    advance(f, clock, 2)
    return f, s, clock


def test_release_19_starts_gitops_d(ik, tmp_path):
    f, s, clock = ik
    assert rel(f, clock, "1.9.0") == (200, {"applied": True, "scenario": "D", "event": "start"})
    assert f._state("D")["state"] == "active"
    advance(f, clock, 300)
    texts = [r["body"] for r in s.recs]
    assert any("1.8.6 -> 1.9.0" in t and "Rolling update started" in t for t in texts)
    assert ooms(s), "1.9.0 altında Redis dolmalı ve OOM görülmeli"
    lines = labels(tmp_path)
    assert lines[0]["event"] == "start" and lines[0]["mode"] == "gitops"


def test_same_version_repeat_is_noop(ik, tmp_path):
    f, _s, clock = ik
    assert rel(f, clock, "1.9.0")[1]["applied"] is True
    assert rel(f, clock, "1.9.0")[1]["applied"] is False
    assert len(labels(tmp_path)) == 1


def test_186_rolls_back_but_oom_continues(ik):
    f, s, clock = ik
    rel(f, clock, "1.9.0")
    advance(f, clock, 300)
    assert rel(f, clock, "1.8.6") == (200, {"applied": True, "scenario": "D", "event": "rollback"})
    advance(f, clock, 240)
    texts = [r["body"] for r in s.recs]
    assert any("GitOps sync: ibb/city-manifests main, 1.9.0 -> 1.8.6" in t for t in texts)
    assert not any("Manual rollback requested by oncall" in t for t in texts)
    assert not any("purge: UNLINK" in t for t in texts), "GitOps rollback purge planlamaz"
    assert ooms(s, after=f.sim.qr_rb + timedelta(seconds=30)), "rollback Redis'i temizlemez; OOM sürmeli"
    assert f._state("D")["state"] == "active"


def test_purge_after_rollback_stops_errors_and_closes_run(ik, tmp_path):
    f, s, clock = ik
    rel(f, clock, "1.9.0")
    advance(f, clock, 300)
    rel(f, clock, "1.8.6")
    advance(f, clock, 240)
    assert f._handle("action", "D", {"name": "redis-purge", "actor": "berke"}, clock.now())[0] == 200
    advance(f, clock, 240)
    texts = [r["body"] for r in s.recs]
    assert any("purge: UNLINK qr:tok:* (ttl=-1) removed" in t and "(requested by berke)" in t for t in texts)
    assert not ooms(s, after=f.sim.qr_purge + timedelta(seconds=70))
    assert f._state("D")["state"] == "idle"
    assert f._handle("action", "D", {"name": "redis-purge", "actor": "berke"}, clock.now())[0] == 409


def test_purge_while_19_deployed_refills(ik):
    f, s, clock = ik
    rel(f, clock, "1.9.0")
    advance(f, clock, 300)
    purged_at = f.cursor
    assert f._handle("action", "D", {"name": "redis-purge", "actor": "berke"}, clock.now())[0] == 200
    assert f._state("D")["state"] == "active", "rollback yapılmadan çalıştırma kapanmamalı"
    advance(f, clock, 300)
    assert ooms(s, after=purged_at + timedelta(seconds=120)), "1.9.0 hâlâ yayında: Redis yeniden dolmalı"


def test_manual_rollback_action(ik):
    f, s, clock = ik
    rel(f, clock, "1.9.0")
    advance(f, clock, 120)
    assert f._handle("action", "D", {"name": "rollback", "actor": "berke"}, clock.now())[0] == 200
    advance(f, clock, 65)      # A1: olay imlecinde (cursor) damgalanır, duvar saatinin en çok 61 sn ilerisinde
    assert any("rollback triggered manually" in r["body"] for r in s.recs)
    assert f._handle("action", "D", {"name": "rollback", "actor": "berke"}, clock.now())[0] == 409


def test_reset_is_idempotent_and_clears_state(ik):
    f, _s, clock = ik
    rel(f, clock, "1.9.0")
    advance(f, clock, 120)
    assert f._handle("action", "D", {"name": "reset", "actor": "berke"}, clock.now())[0] == 200
    assert f._state("D")["state"] == "idle"
    assert f._handle("action", "D", {"name": "reset", "actor": "berke"}, clock.now())[0] == 200
    assert rel(f, clock, "1.9.0")[1]["applied"] is True, "reset sonrası yeni 1.9.0 D'yi yeniden başlatır"


def test_gitops_profile_floor_and_reset_restores(ik):
    """GitOps D'de yük profili GITOPS_PROFILE_FLOOR altına inmez (gece/hafta sonu da alarm üretir); reset özgün profili geri getirir."""
    from generate_istanbulkart import GITOPS_PROFILE_FLOOR
    f, _s, clock = ik
    base = list(f.sim.base_profile)
    assert min(base) < GITOPS_PROFILE_FLOOR, "test anlamlı olsun diye profilde tabanın altında saat olmalı"
    rel(f, clock, "1.9.0")
    assert min(f.sim.profile) >= GITOPS_PROFILE_FLOOR
    assert f.sim.profile == [max(x, GITOPS_PROFILE_FLOOR) for x in base]
    assert f._handle("action", "D", {"name": "reset", "actor": "berke"}, clock.now())[0] == 200
    assert list(f.sim.profile) == base


def test_unknown_action_and_scenario(ik, tmp_path):
    f, _s, clock = ik
    assert f._handle("action", "D", {"name": "nope", "actor": "berke"}, clock.now())[0] == 404
    assert f._handle("action", "Z", {"name": "reset", "actor": "berke"}, clock.now())[0] == 404
    assert f._handle("action", "D", {"name": "redis-purge", "actor": "berke"}, clock.now())[0] == 409   # gitops kapalı

    ispark_clock = FakeClock(datetime(2026, 12, 12, 14, 0, 0, tzinfo=TZ))
    fi, _ = make_follower("ispark", ispark_clock, tmp_path / "i", peak_rps=0.5)
    advance(fi, ispark_clock, 1)
    assert fi._handle("action", "A", {"name": "reset", "actor": "berke"}, ispark_clock.now())[0] == 404


def test_default_timer_mode_unchanged(tmp_path):
    clock = FakeClock(datetime(2026, 12, 12, 12, 0, 0, tzinfo=TZ))
    f, s = make_follower("istanbulkart", clock, tmp_path, peak_rps=1.5)
    advance(f, clock, 2)
    assert f.sim.release_seen is None
    assert f._handle("start", "D", {"duration_min": 5, "fill_min": 2}, clock.now())[0] == 200
    assert f.sim.on_release("istanbulkart-qr-service", "1.9.0", f.cursor) is None, "zamanlayıcı modu aktifken sürüm yok sayılır"
    advance(f, clock, 16 * 60)
    texts = [r["body"] for r in s.recs]
    assert any("purge: UNLINK" in t and "(requested by oncall-istanbulkart)" in t for t in texts)
    assert any("Manual rollback requested by oncall" in t for t in texts)
    assert f._state("D")["state"] == "idle"
    assert "mode" not in labels(tmp_path)[0]


def test_release_on_generator_without_handler(tmp_path):
    clock = FakeClock(datetime(2026, 12, 12, 14, 0, 0, tzinfo=TZ))
    f, _ = make_follower("ispark", clock, tmp_path)
    assert f._handle("release", None, {"service": "x", "version": "1.9.0"}, clock.now()) == (200, {"applied": False})


class Rec:
    """Follower yerine geçen kayıt: submit_cmd çağrılarını toplar."""

    def __init__(self):
        self.calls = []

    def submit_cmd(self, op, sid=None, params=None, timeout=10.0):
        self.calls.append((op, sid, params))
        return 200, {}


def test_watcher_needs_two_equal_reads():
    ERR = object()
    seq = ["1.8.6", "1.9.0", "1.9.0", ERR, "1.9.0", "1.9.0", "1.9.0"]

    def fetch():
        v = seq.pop(0)
        if v is ERR:
            raise OSError("bağlantı yok")
        return v

    rec = Rec()
    w = ReleaseWatcher(rec, "http://x", SVC, fetch=fetch, log=lambda *a, **k: None)
    out = [w.poll_once() for _ in range(7)]
    assert out == [None, None, "1.9.0", None, None, "1.9.0", "1.9.0"]
    assert len(rec.calls) == 3
    assert all(c == ("release", None, {"service": SVC, "version": "1.9.0"}) for c in rec.calls)


def test_watcher_failure_log_is_throttled():
    class Mono:
        t = 0.0

        def __call__(self):
            self.t += 3.0
            return self.t

    logs = []

    def fetch():
        raise OSError("sürüm uç noktası kapalı")

    w = ReleaseWatcher(Rec(), "http://x", SVC, fetch=fetch, log=lambda *a, **k: logs.append(a), fail_log_every_s=30.0, mono=Mono())
    for _ in range(100):
        assert w.poll_once() is None
    assert 1 <= len(logs) <= 10


@pytest.fixture
def served_ik(tmp_path):
    class QuickClock(FakeClock):
        def sleep(self, s):
            time.sleep(0.002)
            self.t += timedelta(seconds=s)

    clock = QuickClock(datetime(2026, 12, 12, 14, 0, 0, tzinfo=TZ))
    f, _ = make_follower("istanbulkart", clock, tmp_path, peak_rps=0.5)
    srv = ControlServer(f, 0, token="sirr", host="127.0.0.1")
    srv.start()
    th = threading.Thread(target=f.run, daemon=True)
    th.start()
    yield f, f"http://127.0.0.1:{srv.httpd.server_address[1]}"
    f.stop()
    th.join(5)
    srv.close()


def test_http_actions_route_and_actor_validation(served_ik):
    _, base = served_ik
    assert call(base + "/scenarios/D/actions/reset?actor=berke", "POST")[0] == 200
    assert call(base + "/scenarios/D/actions/reset?actor=a%20b", "POST")[0] == 400
    assert call(base + "/scenarios/D/actions/zzz", "POST")[0] == 404
    assert call(base + "/scenarios/D/actions/redis-purge", "POST")[0] == 409
    assert call(base + "/scenarios/D/actions/reset", "POST", token=None)[0] == 401


def test_action_and_release_responses_leak_no_ground_truth(ik):
    f, _s, clock = ik
    responses = [rel(f, clock, "1.9.0")[1], f._handle("action", "D", {"name": "rollback", "actor": "berke"}, clock.now())[1],
                 f._handle("action", "D", {"name": "reset", "actor": "berke"}, clock.now())[1]]
    blob = json.dumps(responses, ensure_ascii=False)
    for secret in ("root_cause", "evidence", "INC-", "leak", "fill_min", "expected_reasoning"):
        assert secret not in blob, secret


def test_gitops_oom_off_emits_no_oom(tmp_path):
    clock = FakeClock(datetime(2026, 12, 12, 12, 0, 0, tzinfo=TZ))
    f, s = make_follower("istanbulkart", clock, tmp_path, peak_rps=3.0, gitops_oom="off")
    advance(f, clock, 2)
    assert rel(f, clock, "1.9.0")[0] == 200
    advance(f, clock, 150)
    assert not ooms(s), "gitops-oom off: Redis dolmamalı"
    assert rel(f, clock, "1.8.6")[0] == 200
