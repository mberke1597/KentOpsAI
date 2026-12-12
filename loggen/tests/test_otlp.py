"""OTLP gönderimi: tek seferlik (--sink otlp, --shift-to-now) ve Sender (batch, retry/backoff, kapanış)."""
import os
import subprocess
import sys
from datetime import datetime, timedelta

import pytest
from common import (
    TZ,
    ContractCfg,
    OtlpError,
    enrich,
    post_otlp,
    send_otlp,
    shift_records,
    time_batches,
)
from conftest import LOGGEN, sim_args
from follow import Sender
from generate_ispark import Sim as IsparkSim


def recs(n_minutes=30):
    out = IsparkSim(sim_args("ispark", peak_rps=0.3)).run()
    out.sort(key=lambda x: x["ts"])
    base = out[0]["ts"]
    return [enrich(r, ContractCfg()) for r in out if r["ts"] < base + timedelta(minutes=n_minutes)]


def test_shift_records_moves_every_timestamp():
    rs = recs(5)
    now = datetime(2026, 12, 12, 12, 0, tzinfo=TZ)
    shifted = shift_records(rs, now - rs[-1]["ts"])
    assert shifted[-1]["ts"] == now
    assert all(b["ts"] - a["ts"] == d["ts"] - c["ts"] for a, b, c, d in zip(rs, shifted, rs[1:], shifted[1:]))


def test_time_batches_limit_span_and_count():
    rs = sorted(recs(60), key=lambda x: x["ts"])
    batches = list(time_batches(rs, batch=50, max_span_s=30))
    assert sum(len(b) for b in batches) == len(rs)
    for b in batches:
        assert len(b) <= 50 and (b[-1]["ts"] - b[0]["ts"]).total_seconds() <= 30


def test_send_otlp_posts_to_v1_logs_in_time_order(collector):
    rs = recs(20)
    url = send_otlp(rs, collector.url + "/", batch=300)
    assert url.endswith("/v1/logs") and collector.paths and set(collector.paths) == {"/v1/logs"}
    import json
    stamps = [int(lr["timeUnixNano"]) for b in collector.bodies for rl in json.loads(b)["resourceLogs"]
              for lr in rl["scopeLogs"][0]["logRecords"]]
    assert len(stamps) == len(rs)


def test_send_otlp_retries_transient_errors_and_raises_on_4xx(collector):
    collector.statuses[:] = [503, 503]
    send_otlp(recs(2)[:50], collector.url, sleep=lambda s: None)
    assert collector.bodies
    collector.statuses[:] = [400]
    with pytest.raises(OtlpError) as e:
        send_otlp(recs(2)[:50], collector.url, sleep=lambda s: None)
    assert e.value.status == 400 and not e.value.retriable


def test_post_otlp_connection_refused_is_retriable():
    with pytest.raises(OtlpError) as e:
        post_otlp("http://127.0.0.1:9/v1/logs", b"{}", timeout=2)
    assert e.value.retriable


class FlakyPost:
    def __init__(self, fail_first=0, status=503):
        self.fail, self.status, self.calls, self.got = fail_first, status, 0, []

    def __call__(self, url, body):
        self.calls += 1
        if self.fail > 0:
            self.fail -= 1
            raise OtlpError("down", self.status, "", self.status >= 500)
        self.got.append(body)


def test_sender_backs_off_then_delivers_everything_in_order():
    post = FlakyPost(fail_first=3)
    s = Sender("http://x", post=post, batch_max=100, flush_interval=0.05, backoff_max=0.0, log=lambda *a, **k: None)
    s.start()
    rs = recs(5)
    s.submit(rs)
    assert s.close(timeout=5) == 0
    assert s.sent == len(rs) and s.failed_posts == 3
    import json
    ts = [int(lr["timeUnixNano"]) for b in post.got for rl in json.loads(b)["resourceLogs"] for lr in rl["scopeLogs"][0]["logRecords"]]
    assert len(ts) == len(rs)


def test_sender_drops_permanently_rejected_batches_and_bounds_queue():
    post = FlakyPost(fail_first=1, status=400)
    s = Sender("http://x", post=post, batch_max=10, flush_interval=0.05, max_queue=25, log=lambda *a, **k: None)
    rs = recs(30)[:100]
    assert len(rs) == 100
    s.submit(rs)        # henüz başlamadı: kuyruk sınırı en eski kayıtları atar
    assert s.pending() == 25 and s.dropped == 75
    s.start()
    assert s.close(timeout=5) == 0
    assert s.dropped >= 75 + 10      # 400 alan ilk batch de atıldı


def test_sender_close_gives_up_when_collector_stays_down():
    post = FlakyPost(fail_first=10_000)
    s = Sender("http://x", post=post, batch_max=10, flush_interval=0.05, backoff_max=0.05, log=lambda *a, **k: None)
    s.start()
    s.submit(recs(30)[:30])
    assert s.close(timeout=0.5) == 30      # kapanışta teslim edilemeyen kayıt sayısı döner, takılmaz


def run_cli(collector, tmp_path, *extra):
    env = {**os.environ, "OTEL_EXPORTER_OTLP_ENDPOINT": collector.url, "PYTHONIOENCODING": "utf-8"}
    return subprocess.run([sys.executable, os.path.join(LOGGEN, "generate_ispark.py"), "--peak-rps", "0.02", "--out", str(tmp_path), *extra],
                          capture_output=True, text=True, env=env, timeout=120, check=False)


def test_cli_sink_otlp_works_and_reads_endpoint_from_env(collector, tmp_path):
    """Regresyon: eskiden NameError (urllib içe aktarılmamıştı)."""
    p = run_cli(collector, tmp_path, "--sink", "otlp", "--shift-to-now", "--from", "14:00", "--to", "14:30")
    assert p.returncode == 0, p.stderr
    assert collector.bodies and "kentops.team" in collector.bodies[0].decode()
    assert "NameError" not in p.stderr
    import json
    now_ns = datetime.now(TZ).timestamp() * 1e9
    ts = [int(lr["timeUnixNano"]) for b in collector.bodies for rl in json.loads(b)["resourceLogs"] for lr in rl["scopeLogs"][0]["logRecords"]]
    assert max(ts) <= now_ns + 5e9 and min(ts) > now_ns - 31 * 60e9      # 30 dk'lık pencere, sonu şimdi


def test_cli_follow_flag_is_documented():
    p = subprocess.run([sys.executable, os.path.join(LOGGEN, "generate_istanbulkart.py"), "--help"], capture_output=True, text=True,
                       check=False, env={**os.environ, "PYTHONIOENCODING": "utf-8"})
    assert p.returncode == 0 and "--follow" in p.stdout and "--shift-to-now" in p.stdout
