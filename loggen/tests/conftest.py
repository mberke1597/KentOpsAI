"""loggen testleri: üreteç modüllerini (loggen/ dizini) içe aktarılabilir yapar ve ortak yardımcıları sağlar."""
import argparse
import os
import sys
import threading
from datetime import datetime, timedelta
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

import pytest

LOGGEN = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
if LOGGEN not in sys.path:
    sys.path.insert(0, LOGGEN)

from common import TZ


class FakeClock:
    """Sahte duvar saati: sleep() zamanı ilerletir, gerçekte beklemez."""

    def __init__(self, start):
        self.t = start

    def now(self):
        return self.t

    def sleep(self, s):
        self.t += timedelta(seconds=s)


@pytest.fixture
def fake_clock():
    return FakeClock(datetime(2026, 12, 12, 11, 0, 0, tzinfo=TZ))


def sim_args(app, **over):
    """Üreteçlerin varsayılan bayraklarıyla bir Namespace (küçük yük). app: 'ispark' | 'istanbulkart'."""
    a = {"date": "2026-12-11", "seed": {"ispark": 42, "istanbulkart": 7, "traffic": 21}[app], "peak_rps": 0.05, "profile": "traffic", "follow": False,
         "fill_min": 55, "leak_p": 0.35, "demo": False, "no_scenarios": False}
    if app == "ispark":
        a.update(deploy_at="14:32", rollback_at="16:05", gw_start="15:40", gw_end="16:20")
    elif app == "traffic":
        a.update(h_start="17:10", h_end="18:12", i_start="08:35", i_end="09:20")
    else:
        a.update(qr_deploy_at="07:10", qr_rollback_at="09:20", qr_purge_at="09:26", gw_start="15:40", gw_end="16:20")
    a.update(over)
    return argparse.Namespace(**a)


class Collector:
    """Sahte OTLP/HTTP alıcı: /v1/logs gövdelerini toplar. status: sıradaki yanıt kodları (boşsa 200)."""

    def __init__(self):
        self.bodies, self.paths, self.statuses = [], [], []
        outer = self

        class H(BaseHTTPRequestHandler):
            def log_message(self, *a):
                pass

            def do_POST(self):
                n = int(self.headers.get("Content-Length") or 0)
                body = self.rfile.read(n)
                code = outer.statuses.pop(0) if outer.statuses else 200
                if code == 200:
                    outer.bodies.append(body)
                    outer.paths.append(self.path)
                self.send_response(code)
                self.send_header("Content-Length", "2")
                self.end_headers()
                self.wfile.write(b"{}")

        self.httpd = ThreadingHTTPServer(("127.0.0.1", 0), H)
        self.url = f"http://127.0.0.1:{self.httpd.server_address[1]}"
        threading.Thread(target=self.httpd.serve_forever, daemon=True).start()

    def close(self):
        self.httpd.shutdown()
        self.httpd.server_close()


@pytest.fixture
def collector():
    c = Collector()
    yield c
    c.close()
