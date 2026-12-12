"""
KentOps loggen OTLP metrik üretimi (yalnızca follow modu).

Üreteçler zaten istek simüle eder; bu modül, yayınlanan log kayıtlarından contracts/otel-conventions.md (v1) metriklerini türetir, böylece
metrik ile log aynı gerçeği anlatır (senaryo hatayı/gecikmeyi artırınca her ikisi de artar):

- http.server.request.duration (s, histogram, cumulative): http.request.method, http.route, http.response.status_code. BFF hata oranını,
  p95 gecikmeyi ve erişilebilirliği bundan hesaplar.
- process.cpu.utilization (gauge): her instance için; veritabanı/worker gibi HTTP sunmayan servislerin "up" sinyali. İstek yüküne bağlıdır.

Bir sunucu isteği (HTTP sunabilen servis: api|gateway|web) şöyle bulunur:
- İz (trace) taşıyan kayıtlar: (servis, trace) başına tek istek. Sonuç, istek bitince (kayıt gelmeyeli IDLE_REQUEST_S) belirlenir:
  durum = son `http.response.status_code`, yoksa ERROR/FATAL varsa 500, yoksa 200; süre = giden çağrı olmayan kayıtlardaki en büyük
  `duration_ms`, yoksa ilk-son kayıt aralığı (en az 5 ms).
- İz taşımayan ama `http.response.status_code` / `duration_ms` taşıyan kayıtlar doğrudan bir istektir (giden çağrılar `peer.service` hariç).
Dosya modu çıktısına dokunmaz. Yalnızca Python standart kütüphanesi.
"""
import json
import threading
import time
from bisect import bisect_left

from common import SEV, TEAMS, post_otlp, team_of

BOUNDS = [0.005, 0.01, 0.025, 0.05, 0.075, 0.1, 0.25, 0.5, 0.75, 1.0, 2.5, 5.0, 7.5, 10.0]
SERVER_TYPES = ("api", "gateway", "web")
DEFAULT_S = 0.005
IDLE_PRUNE_S = 3600
IDLE_REQUEST_S = 20.0


def metrics_url(endpoint):
    base = endpoint.rstrip("/")
    return base if base.endswith("/v1/metrics") else base + "/v1/metrics"


def _kv(d):
    out = []
    for k, v in d.items():
        if isinstance(v, bool):
            val = {"boolValue": v}
        elif isinstance(v, int):
            val = {"intValue": str(v)}
        elif isinstance(v, float):
            val = {"doubleValue": v}
        else:
            val = {"stringValue": str(v)}
        out.append({"key": k, "value": val})
    return out


def request_of(rec):
    """Kayıt bir sunucu isteğiyse (yöntem, rota, durum, saniye) döner; değilse None."""
    a = rec["attrs"]
    status, dur = a.get("http.response.status_code"), a.get("duration_ms")
    if (status is None and dur is None) or ("peer.service" in a and status is None):
        return None
    if team_of(rec["svc"])[1] not in SERVER_TYPES:
        return None
    if status is None:
        status = 500 if SEV[rec["sev"]] >= SEV["ERROR"] else 200
    seconds = float(dur) / 1000.0 if isinstance(dur, (int, float)) else DEFAULT_S
    return str(a.get("http.request.method") or "GET"), a.get("http.route"), int(status), seconds


class Metrics:
    """Cumulative istek histogramı ve instance başına CPU göstergesi. Çağrılar iş parçacığı güvenlidir."""

    def __init__(self, now=time.time):
        self.now = now
        self.start_ns = int(now() * 1e9)
        self.lock = threading.Lock()
        self.res = {}        # resource anahtarı -> {"res": dict, "seen": saniye, "recent": son aralıktaki istek sayısı}
        self.pending = {}    # (resource anahtarı, trace) -> bitmemiş istek durumu
        self.hist = {}       # (resource anahtarı, yöntem, rota, durum) -> [adet, toplam, kova sayıları]

    @staticmethod
    def _rkey(res):
        return json.dumps(res, sort_keys=True)

    def touch(self, rec, pinned=False):
        """Kaydın resource'unu 'görüldü' diye işaretler (istek sayılmaz). pinned: sessiz kalsa da atılmaz (bilinen servis)."""
        key = self._rkey(rec["res"])
        with self.lock:
            ent = self.res.setdefault(key, {"res": rec["res"], "seen": 0.0, "recent": 0, "pinned": False})
            ent["seen"] = self.now()
            ent["pinned"] = ent["pinned"] or pinned
        return key

    def seed(self, sim, enrich_fn=lambda r: r):
        """Simülasyonun bildiği her servis için bir resource kaydeder; az log yazan servisler (veritabanı, cicd) de 'up' görünür."""
        for svc in TEAMS:
            for name in (svc, svc.split("-", 1)[1]):
                try:
                    res = sim.res(name)
                except Exception:      # noqa: BLE001, S112  üreteçler tam ya da kısa ad bekler; uymayanı atla
                    continue
                if res.get("service.name") == svc:
                    self.touch(enrich_fn({"svc": svc, "res": res, "attrs": {}, "trace": None, "span": None, "body": "", "sev": "INFO", "ts": None}), pinned=True)
                    break

    def observe(self, recs):
        for rec in recs:
            key = self.touch(rec)
            if team_of(rec["svc"])[1] not in SERVER_TYPES:
                continue
            if rec["trace"]:
                self._pend(key, rec)
                continue
            req = request_of(rec)
            if req is not None:
                with self.lock:
                    self._count(key, *req)

    def _count(self, key, method, route, status, seconds):
        h = self.hist.setdefault((key, method, route, status), [0, 0.0, [0] * (len(BOUNDS) + 1)])
        h[0] += 1
        h[1] += seconds
        h[2][bisect_left(BOUNDS, seconds)] += 1
        self.res[key]["recent"] += 1

    def _pend(self, key, rec):
        a, ts = rec["attrs"], rec["ts"].timestamp()
        with self.lock:
            p = self.pending.setdefault((key, rec["trace"]), {"first": ts, "last": ts, "status": None, "err": False, "dur": None,
                                                              "method": "GET", "route": None, "wall": 0.0})
            p["first"], p["last"], p["wall"] = min(p["first"], ts), max(p["last"], ts), self.now()
            if a.get("http.response.status_code") is not None:
                p["status"] = int(a["http.response.status_code"])
            p["err"] = p["err"] or SEV[rec["sev"]] >= SEV["ERROR"]
            if isinstance(a.get("duration_ms"), (int, float)) and "peer.service" not in a:
                p["dur"] = max(p["dur"] or 0, float(a["duration_ms"]))
            p["method"] = str(a.get("http.request.method") or p["method"])
            p["route"] = a.get("http.route") or p["route"]

    def _settle(self, now, force=False):
        """Bitmiş (artık kayıt gelmeyen) istekleri histograma işler. Kilit altında çağrılır."""
        for pk in [k for k, p in self.pending.items() if force or now - p["wall"] >= IDLE_REQUEST_S]:
            p = self.pending.pop(pk)
            status = p["status"] if p["status"] is not None else (500 if p["err"] else 200)
            seconds = p["dur"] / 1000.0 if p["dur"] is not None else max(DEFAULT_S, p["last"] - p["first"])
            if pk[0] in self.res:
                self._count(pk[0], p["method"], p["route"], status, seconds)

    def snapshot(self):
        """Tüm seriler için OTLP/HTTP JSON gövdesi (cumulative). Uzun süre sessiz kalan resource'lar atılır."""
        now = self.now()
        ts = str(int(now * 1e9))
        start = str(self.start_ns)
        rms = []
        with self.lock:
            self._settle(now)
            for key in [k for k, e in self.res.items() if now - e["seen"] > IDLE_PRUNE_S and not e["pinned"]]:
                del self.res[key]
                for hk in [k for k in self.hist if k[0] == key]:
                    del self.hist[hk]
            by_res = {}
            for (key, method, route, status), (count, total, buckets) in self.hist.items():
                attrs = {"http.request.method": method, "http.response.status_code": status}
                if route:
                    attrs["http.route"] = str(route)
                by_res.setdefault(key, []).append({
                    "attributes": _kv(attrs), "startTimeUnixNano": start, "timeUnixNano": ts,
                    "count": str(count), "sum": round(total, 6), "bucketCounts": [str(b) for b in buckets],
                    "explicitBounds": BOUNDS})
            for key, ent in self.res.items():
                cpu = min(0.9, 0.03 + 0.01 * ent["recent"])
                ent["recent"] = 0
                ms = []
                if key in by_res:
                    ms.append({"name": "http.server.request.duration", "unit": "s",
                               "histogram": {"aggregationTemporality": 2, "dataPoints": by_res[key]}})
                ms.append({"name": "process.cpu.utilization", "unit": "1",
                           "gauge": {"dataPoints": [{"timeUnixNano": ts, "asDouble": round(cpu, 4)}]}})
                rms.append({"resource": {"attributes": _kv(ent["res"])},
                            "scopeMetrics": [{"scope": {"name": "kentops.loggen"}, "metrics": ms}]})
        return {"resourceMetrics": rms}


class MetricsExporter:
    """Metrikleri düzenli aralıkla OTLP/HTTP /v1/metrics'e gönderir. Cumulative olduğundan kaçan gönderim sonrakiyle kapanır."""

    def __init__(self, metrics, endpoint, interval=15.0, post=post_otlp, log=print):
        self.metrics, self.url, self.interval, self.post, self.log = metrics, metrics_url(endpoint), interval, post, log
        self.stop_evt = threading.Event()
        self.thread = threading.Thread(target=self._loop, name="otlp-metrics", daemon=True)
        self.sent = self.failed = 0

    def start(self):
        self.thread.start()

    def flush(self):
        body = self.metrics.snapshot()
        if not body["resourceMetrics"]:
            return True
        try:
            self.post(self.url, json.dumps(body).encode())
        except Exception as e:      # noqa: BLE001  metrik gönderimi log akışını asla durdurmaz
            self.failed += 1
            self.log(f"loggen: metrik gönderimi başarısız ({self.failed}): {e}", flush=True)
            return False
        self.sent += 1
        return True

    def _loop(self):
        while not self.stop_evt.wait(self.interval):
            self.flush()

    def close(self):
        self.stop_evt.set()
        if self.thread.is_alive():
            self.thread.join(5)
        self.flush()
