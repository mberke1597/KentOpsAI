"""generate_traffic.py (tkm-*): dosya modu sabitliği, adlandırma, sözleşme alanları, follow senaryoları."""
import hashlib
import json
from datetime import datetime

from common import TZ, ContractCfg, enrich, to_otel
from conftest import FakeClock, sim_args
from follow import Follower
from generate_traffic import Sim as TrafficSim
from runtime import make_sim_factory

GOLDEN = (5077, "04618969945f7945965b09d3d0ea8200fce4df89d5cc23e11253ac4ad55ca2cf")


def run(**over):
    recs = TrafficSim(sim_args("traffic", **over)).run()
    recs.sort(key=lambda x: x["ts"])
    return recs


def test_traffic_file_mode_pinned():
    recs = run()
    h = hashlib.sha256("\n".join(json.dumps(to_otel(r), ensure_ascii=False) for r in recs).encode()).hexdigest()
    assert (len(recs), h) == GOLDEN


def test_traffic_naming_and_contract_attrs():
    recs = run()
    assert {r["res"]["service.namespace"] for r in recs} == {"tkm"}
    assert all(r["svc"].startswith("tkm-") for r in recs)
    assert not any("kentops.team" in r["res"] for r in recs)          # dosya modunda eski çıktı
    for r in (enrich(x, ContractCfg()) for x in recs):
        assert r["res"]["kentops.team"] == "traffic" and r["res"]["kentops.synthetic"] is True
        assert r["res"]["deployment.environment"] == "demo"
        assert r["attrs"].get("event.name") or r["sev"] in ("DEBUG", "INFO")


def follower(tmp_path, clock):
    a = sim_args("traffic", follow=True, peak_rps=0.5, no_scenarios=True, h_start="00:00", h_end="00:00", i_start="00:00", i_end="00:00")

    class S:
        def __init__(self):
            self.recs = []
            self.sent = self.dropped = self.failed_posts = 0

        def submit(self, r):
            self.recs.extend(r)

        def pending(self):
            return 0

    s = S()
    f = Follower("traffic", make_sim_factory(TrafficSim, a), s, clock=clock, cfg=ContractCfg(),
                 labels_path=str(tmp_path / "l.jsonl"), log=lambda *x, **k: None, stats_every_s=1e9)
    return f, s


def advance(f, clock, seconds, dt=0.25):
    for _ in range(int(seconds / dt)):
        f.step()
        clock.sleep(dt)


def test_traffic_scenarios_follow(tmp_path):
    clock = FakeClock(datetime(2026, 12, 12, 16, 0, 0, tzinfo=TZ))
    f, s = follower(tmp_path, clock)
    advance(f, clock, 1)
    assert f._handle("start", "I", {"duration_min": 5}, clock.now())[0] == 200
    assert f._handle("stop", "I", {}, clock.now())[0] == 409                 # önceden planlandığı için erken durdurulamaz
    assert f._handle("start", "H", {"duration_min": 5}, clock.now())[0] == 200
    advance(f, clock, 8 * 60)
    texts = [r["body"] for r in s.recs]
    assert any("SNMP trap linkDown" in t for t in texts)
    assert sum("controller offline junction" in t for t in texts) >= 10     # aynı anda çok sayıda kavşak
    assert any("SSLHandshakeException" in t for t in texts)
    assert all(r["res"]["kentops.team"] == "traffic" for r in s.recs)
    blob = json.dumps(s.recs, default=str)
    assert "root_cause" not in blob and "INC-I" not in blob
    lines = [json.loads(x) for x in (tmp_path / "l.jsonl").read_text(encoding="utf-8").splitlines()]
    assert {x["incident"]["id"] for x in lines} == {"INC-I", "INC-H"}
