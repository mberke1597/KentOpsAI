"""
KentOps loggen gerçek zamanlı (follow) modu: ortak altyapı.

- Clock: duvar saati (testte sahte saat verilebilir).
- Sender: OTLP/HTTP gönderici iş parçacığı; 1-2 sn'lik toplu (batch) gönderim, Collector yokken geri çekilmeli yeniden deneme,
  SIGTERM'de kalanı boşaltma.
- Follower: simülasyonu dakika dakika üretir, kayıtları kendi zaman damgalarında (duvar saati) bırakır. Simüle edilen gün
  "bugün" (Europe/Istanbul) olduğundan zaman damgaları gerçektir; kaydırma gerekmez. Gün bitince bir sonraki gün başlar (sonsuz döngü).
- ControlServer: yalnızca küme içi HTTP uç noktası (GET /healthz, GET /scenarios, POST /scenarios/{id}/start|stop|actions/{name}).
- ReleaseWatcher (yalnızca LOGGEN_RELEASE_URL verilen üreteçte): sürüm uç noktasını izler, onaylı sürümü 'release' komutu olarak Follower'a verir.

Gizli etiket (ground truth) log akışına GİRMEZ: --labels-file'a (pod'daki emptyDir) yazılır; HTTP ile OKUNAMAZ (kontrol portuna erişen herkes ajan olabilir).
Yalnızca Python standart kütüphanesi.
"""
import heapq
import json
import os
import queue
import random
import re
import signal
import threading
import time
import urllib.request
from collections import deque
from datetime import datetime, timedelta
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from urllib.parse import parse_qsl, urlparse

from common import TZ, OtlpError, enrich, logs_url, post_otlp, to_otlp_batches
from metrics import Metrics, MetricsExporter, metrics_url

MIN = timedelta(minutes=1)


def _public(info):
    """HTTP yanıtında yalnızca zamanlama ve süre görünür. Senaryoya özgü parametreler (sızıntı olasılığı, Redis dolum süresi...)
    kök nedene ipucu verebileceğinden yalnızca etiket dosyasına yazılır."""
    out = {k: v.isoformat() for k, v in info.items() if isinstance(v, datetime)}
    out["params"] = {k: v for k, v in info.get("params", {}).items() if k == "duration_min"}
    return out


class Clock:
    def now(self):
        return datetime.now(TZ)

    def sleep(self, s):
        time.sleep(s)


class Sender:
    """Kayıtları kuyruğa alır, arka plan iş parçacığında toplu OTLP/HTTP ile gönderir."""

    def __init__(self, endpoint, post=post_otlp, batch_max=500, flush_interval=1.0, max_queue=50000,
                 backoff_max=30.0, log=print, jitter=random.random):
        self.url = logs_url(endpoint)
        self.post, self.batch_max, self.flush_interval = post, batch_max, flush_interval
        self.max_queue, self.backoff_max, self.log, self.jitter = max_queue, backoff_max, log, jitter
        self.q = deque()
        self.cv = threading.Condition()
        self.closing = False
        self.deadline = float("inf")
        self.sent = self.failed_posts = self.dropped = 0
        self.backoff = 0.0
        self.thread = threading.Thread(target=self._loop, name="otlp-sender", daemon=True)

    def start(self):
        self.thread.start()

    def submit(self, recs):
        if not recs:
            return
        with self.cv:
            self.q.extend(recs)
            over = len(self.q) - self.max_queue
            for _ in range(max(0, over)):      # Collector uzun süre yoksa en eski kayıtlar atılır (bellek sınırı)
                self.q.popleft()
                self.dropped += 1
            if len(self.q) >= self.batch_max:
                self.cv.notify()

    def pending(self):
        with self.cv:
            return len(self.q)

    def _take(self):
        n = min(self.batch_max, len(self.q))
        return [self.q.popleft() for _ in range(n)]

    def _send(self, batch):
        """True: gönderildi veya kalıcı ret nedeniyle atıldı; False: yeniden denenecek."""
        body = json.dumps(to_otlp_batches(batch)).encode()
        try:
            self.post(self.url, body)
        except OtlpError as e:
            self.failed_posts += 1
            if e.retriable:
                self.backoff = min(self.backoff_max, max(1.0, self.backoff * 2))
                self.log(f"loggen: gönderim başarısız ({len(batch)} kayıt bekliyor), {self.backoff:.0f} sn sonra yeniden: {e}", flush=True)
                return False
            self.dropped += len(batch)
            self.log(f"loggen: Collector isteği reddetti (kalıcı hata, {len(batch)} kayıt atıldı): {e}", flush=True)
            return True
        self.sent += len(batch)
        self.backoff = 0.0
        return True

    def _loop(self):
        while True:
            with self.cv:
                if not self.q and not self.closing:
                    self.cv.wait(self.flush_interval)
                if not self.q:
                    if self.closing:
                        return
                    continue
                batch = self._take()
            if self._send(batch):
                continue
            with self.cv:                       # başarısız: aynı sırayla başa geri koy
                self.q.extendleft(reversed(batch))
                if self.closing:
                    if time.monotonic() >= self.deadline:
                        return
                    self.cv.wait(min(0.2, self.backoff))     # kapanışta daha sık dene, süre dolana kadar
                else:
                    self.cv.wait(self.backoff * (0.75 + 0.5 * self.jitter()))

    def close(self, timeout=10.0):
        """Kalanı boşaltmayı dener (timeout'a kadar yeniden dener). Gönderilemeyen kayıt sayısını döner."""
        with self.cv:
            self.deadline = time.monotonic() + timeout
            self.closing = True
            self.cv.notify_all()
        self.thread.join(timeout + 3)
        with self.cv:
            return len(self.q)


class Follower:
    """Simülasyonu duvar saatiyle yürütür. Sim sözleşmesi (generate_*.py):
       run_iter() -> her simüle dakika için yield; sink.recs; day;
       scenarios() / start_scenario(id, cursor, **p) / stop_scenario(id, cursor) / scenario_labels(id)."""

    def __init__(self, app, make_sim, sender, clock=None, cfg=None, labels_path=None, lookahead_s=1.0, tick_s=0.25,
                 log=print, stats_every_s=30.0, metrics=None):
        self.app, self.make_sim, self.sender = app, make_sim, sender
        self.metrics = metrics       # metrics.Metrics: yayınlanan kayıtlardan OTLP metrikleri türetir (None: kapalı)
        self.clock = clock or Clock()
        self.cfg, self.labels_path, self.log = cfg, labels_path, log
        self.look, self.tick, self.stats_every = timedelta(seconds=lookahead_s), tick_s, stats_every_s
        self.cmds = queue.Queue()
        self.stop_evt = threading.Event()
        self.heap, self.seq = [], 0
        self.sim = self.it = None
        self.cursor = self.day_end = self.floor = None
        self.exhausted = False
        self.runs = {}               # senaryo kimliği -> son çalıştırma bilgisi
        self.emitted = 0
        self._last_stats = 0.0

    # ---- zaman çizelgesi
    def _gen(self):
        """Bir sonraki simüle dakikayı üretir. Gün bittiyse False."""
        try:
            t = next(self.it)
        except StopIteration:
            self.exhausted = True
            return False
        self.cursor = t + MIN
        self._drain()
        return True

    def _drain(self):
        recs, self.sim.sink.recs = self.sim.sink.recs, []
        for r in recs:
            self.seq += 1
            heapq.heappush(self.heap, (r["ts"], self.seq, r))

    def _release(self, now, send=True):
        out = []
        while self.heap and self.heap[0][0] <= now:
            ts, _, r = heapq.heappop(self.heap)
            r = self.enrich(r)
            if self.metrics is not None:
                self.metrics.touch(r)        # sarma sırasında görülen servisler de 'up' sayılır
            if ts >= self.floor:
                out.append(r)
        if send and out:
            self.sender.submit(out)
            self.emitted += len(out)
            if self.metrics is not None:
                self.metrics.observe(out)

    def enrich(self, r):
        return enrich(r, self.cfg) if self.cfg is not None else r

    def start_day(self, now):
        date = now.strftime("%Y-%m-%d")
        self.sim = self.make_sim(date, now.toordinal())
        self.it = self.sim.run_iter()
        self.exhausted = False
        self.day_end = self.sim.day + timedelta(days=1)
        self.cursor = self.sim.day
        self.floor = self.sim.day if now - self.sim.day < MIN else now      # yeniden başlatmada geçmiş dakikalar tekrar gönderilmez
        while self.cursor + MIN <= now:                                    # hızlı sarma: bugünün durumunu şimdiye kadar ilerlet
            if not self._gen():
                break
        if self.metrics is not None:
            self.metrics.seed(self.sim, self.enrich)
        self._release(now, send=False)
        self.runs = {}
        self.log(f"loggen[{self.app}]: gün başladı {date}, simülasyon {self.cursor:%H:%M}'e sarıldı; gerçek zamanlı akış başlıyor", flush=True)

    # ---- komutlar (HTTP iş parçacığından kuyruğa, döngüden uygulanır: yarış yok)
    def submit_cmd(self, op, sid=None, params=None, timeout=10.0):
        ev, box = threading.Event(), {}
        self.cmds.put((op, sid, params or {}, ev, box))
        if not ev.wait(timeout):
            return 504, {"error": "loggen döngüsü yanıt vermedi"}
        return box["status"], box["body"]

    def _apply_cmds(self, now):
        while True:
            try:
                op, sid, params, ev, box = self.cmds.get_nowait()
            except queue.Empty:
                return
            try:
                box["status"], box["body"] = self._handle(op, sid, params, now)
            except Exception as e:      # noqa: BLE001  HTTP istemcisine hata dön, döngü çökmesin
                box["status"], box["body"] = 500, {"error": str(e)}
            ev.set()

    def _begin_run(self, sid, info, now, mode=None):
        run_id = f"{self.app}-{sid}-{now:%Y%m%dT%H%M%S}"
        self.runs[sid] = {"run_id": run_id, "started": info["start"].isoformat(), "planned_end": info["end"].isoformat(),
                          "_end": info["end"]}
        self._label("start", sid, run_id, info, mode)
        self.log(f"loggen[{self.app}]: senaryo {sid} başladı run_id={run_id} {info['start']:%H:%M:%S} -> {info['end']:%H:%M:%S}", flush=True)
        return run_id

    def _handle(self, op, sid, params, now):
        if op == "list":
            return 200, {"app": self.app, "sim_time": self.cursor.isoformat(), "scenarios": self._scenario_list()}
        if op == "release":
            fn = getattr(self.sim, "on_release", None)
            out = fn(params["service"], params["version"], self.cursor) if fn else None
            if out is None:
                return 200, {"applied": False}
            self._drain()
            sid, ev, info = out["sid"], out["event"], out["info"]
            if ev == "start":
                self._begin_run(sid, info, now, mode="gitops")
            else:
                run = self.runs[sid]
                self._label(ev, sid, run["run_id"], info, "gitops")
            self.log(f"loggen[{self.app}]: release {params['service']} {params['version']}: senaryo {sid} {ev}", flush=True)
            return 200, {"applied": True, "scenario": sid, "event": ev}
        known = {s["id"] for s in self.sim.scenarios()}
        if sid not in known:
            return 404, {"error": f"bilinmeyen senaryo '{sid}'", "known": sorted(known)}
        if op == "action":
            fn = getattr(self.sim, "scenario_action", None)
            if fn is None:
                return 404, {"error": "bu üreteç eylem desteklemiyor"}
            name = params.pop("name")
            try:
                info = fn(sid, name, self.cursor, **params)
            except KeyError:
                return 404, {"error": f"bilinmeyen eylem '{name}'"}
            except ValueError as e:
                return 409, {"error": str(e)}
            self._drain()
            run = self.runs.get(sid)
            if run and "end" in info:
                run["planned_end"], run["_end"] = info["end"].isoformat(), info["end"]
            self._label(name, sid, run["run_id"] if run else None, info, info.get("mode", "gitops"))
            self.log(f"loggen[{self.app}]: senaryo {sid} eylem {name} actor={params.get('actor', '-')}", flush=True)
            return 200, {"run_id": run["run_id"] if run else None, "action": name, "actor": params.get("actor")}
        if op == "start":
            cur = self._state(sid)
            if cur["state"] == "active":
                return 409, {"error": f"senaryo {sid} zaten etkin", "run": cur}
            info = self.sim.start_scenario(sid, self.cursor, **params)
            self._drain()
            run_id = self._begin_run(sid, info, now)
            return 200, {"run_id": run_id, **_public(info)}
        if op == "stop":
            cur = self._state(sid)
            if cur["state"] != "active":
                return 409, {"error": f"senaryo {sid} etkin değil", "run": cur}
            if sid in getattr(self.sim, "unstoppable", ()):
                return 409, {"error": f"senaryo {sid} erken durdurulamaz (olayları başlangıçta planlanır); duration_min ile süreyi kısa verin",
                             "run": cur}
            info = self.sim.stop_scenario(sid, self.cursor)
            self._drain()
            run = self.runs[sid]
            run["planned_end"], run["_end"] = info["end"].isoformat(), info["end"]
            self._label("stop", sid, run["run_id"], info)
            self.log(f"loggen[{self.app}]: senaryo {sid} durduruluyor run_id={run['run_id']} bitiş {info['end']:%H:%M:%S}", flush=True)
            return 200, {"run_id": run["run_id"], **_public(info)}
        return 400, {"error": f"bilinmeyen işlem {op}"}

    def _state(self, sid):
        run = self.runs.get(sid)
        if not run:
            return {"id": sid, "state": "idle"}
        active = self.cursor < run["_end"]
        return {"id": sid, "state": "active" if active else "idle", **{k: v for k, v in run.items() if k != "_end"}}

    def _scenario_list(self):
        return [{"id": s["id"], "title": s["title"], "params": {"duration_min": s["params"].get("duration_min")}, **self._state(s["id"])}
                for s in self.sim.scenarios()]

    def _label(self, event, sid, run_id, info, mode=None):
        entry = {"event": event, "run_id": run_id, "app": self.app, "scenario": sid, "at": self.clock.now().isoformat(),
                 "sim_cursor": self.cursor.isoformat(), "params": info.get("params", {}),
                 "incident": self.sim.scenario_labels(sid)}
        if mode:
            entry["mode"] = mode
        if self.labels_path:
            os.makedirs(os.path.dirname(os.path.abspath(self.labels_path)), exist_ok=True)
            with open(self.labels_path, "a", encoding="utf-8") as fh:
                fh.write(json.dumps(entry, ensure_ascii=False) + "\n")

    # ---- ana döngü
    def step(self):
        """Tek döngü adımı (testte doğrudan çağrılır). False: durdurulmalı."""
        now = self.clock.now()
        if self.sim is None or now >= self.day_end:
            if self.sim is not None:
                self._release(self.day_end, send=True)       # gün sonuna düşen kalan kayıtlar
            self.start_day(now)
        self._apply_cmds(now)
        while not self.exhausted and self.cursor <= now + self.look:
            if not self._gen():
                break
        self._release(now)
        mono = time.monotonic()
        if mono - self._last_stats >= self.stats_every:
            self._last_stats = mono
            s = self.sender
            self.log(f"loggen[{self.app}]: üretilen={self.emitted} gönderilen={s.sent} kuyrukta={s.pending()} "
                     f"atılan={s.dropped} başarısız_istek={s.failed_posts}", flush=True)
        return not self.stop_evt.is_set()

    def run(self):
        while self.step():
            self.clock.sleep(self.tick)

    def stop(self, *_):
        self.stop_evt.set()


class ReleaseWatcher:
    """LOGGEN_RELEASE_URL'yi (JSON {"version": ...}) düzenli okur; aynı değer art arda 2 kez okununca Follower'a 'release' komutu gönderir
    (her yoklamada yeniden, level-triggered; Sim.on_release aynı sürümü yok sayar). Okuma hatasında seri sıfırlanır."""

    def __init__(self, follower, url, service, interval=3.0, fetch=None, log=print, fail_log_every_s=30.0, mono=time.monotonic):
        self.f, self.url, self.service, self.interval, self.log = follower, url, service, interval, log
        self.fetch = fetch or self._fetch
        self.fail_every, self.mono = fail_log_every_s, mono
        self._last, self._n, self._last_fail_log = None, 0, None
        self.stop_evt = threading.Event()
        self.thread = threading.Thread(target=self._loop, name="release-watcher", daemon=True)

    def _fetch(self):
        with urllib.request.urlopen(self.url, timeout=2) as r:
            return str(json.loads(r.read())["version"])

    def poll_once(self):
        """Tek yoklama (testte doğrudan çağrılır). İletilen sürümü döner, yoksa None."""
        try:
            v = self.fetch()
        except Exception as e:      # noqa: BLE001  ağ/JSON hatası: durum değişmez
            self._last, self._n = None, 0
            now = self.mono()
            if self._last_fail_log is None or now - self._last_fail_log >= self.fail_every:
                self._last_fail_log = now
                self.log(f"loggen: sürüm okunamadı ({self.url}): {e}", flush=True)
            return None
        self._n = self._n + 1 if v == self._last else 1
        self._last = v
        if self._n >= 2:
            self.f.submit_cmd("release", None, {"service": self.service, "version": v})
            return v
        return None

    def _loop(self):
        while not self.stop_evt.wait(self.interval):
            self.poll_once()

    def start(self):
        self.thread.start()

    def close(self):
        self.stop_evt.set()


class ControlServer:
    """Küme içi kontrol uç noktası. Kimlik doğrulama yok (NetworkPolicy ile sınırlı); token verilirse Bearer zorunlu."""

    def __init__(self, follower, port, token=None, host="0.0.0.0"):
        f = follower

        class H(BaseHTTPRequestHandler):
            def log_message(self, *a):
                pass

            def _send(self, status, body):
                data = json.dumps(body, ensure_ascii=False).encode()
                self.send_response(status)
                self.send_header("Content-Type", "application/json; charset=utf-8")
                self.send_header("Content-Length", str(len(data)))
                self.end_headers()
                self.wfile.write(data)

            def _authed(self):
                return not token or self.headers.get("Authorization") == f"Bearer {token}"

            def _route(self, method):
                u = urlparse(self.path)
                parts = [p for p in u.path.split("/") if p]
                if parts == ["healthz"]:
                    return self._send(200, {"status": "ok", "app": f.app})
                if not self._authed():
                    return self._send(401, {"error": "yetkisiz"})
                q = dict(parse_qsl(u.query))
                if method == "GET" and parts == ["scenarios"]:
                    return self._send(*f.submit_cmd("list"))
                if method == "POST" and len(parts) == 4 and parts[0] == "scenarios" and parts[2] == "actions":
                    actor = q.get("actor", "operator")
                    if not re.fullmatch(r"[A-Za-z0-9._-]{1,32}", actor):
                        return self._send(400, {"error": "actor yalnızca [A-Za-z0-9._-], en çok 32 karakter"})
                    return self._send(*f.submit_cmd("action", parts[1], {"name": parts[3], "actor": actor}))
                if method == "POST" and len(parts) == 3 and parts[0] == "scenarios" and parts[2] in ("start", "stop"):
                    n = int(self.headers.get("Content-Length") or 0)
                    params = dict(q)
                    if n:
                        try:
                            body = json.loads(self.rfile.read(n) or b"{}")
                            params.update(body if isinstance(body, dict) else {})
                        except ValueError:
                            return self._send(400, {"error": "gövde JSON değil"})
                    params = {k: float(v) if str(v).replace(".", "", 1).isdigit() else v for k, v in params.items()}
                    return self._send(*f.submit_cmd(parts[2], parts[1], params if parts[2] == "start" else {}))
                return self._send(404, {"error": "bulunamadı", "routes": [
                    "GET /healthz", "GET /scenarios", "POST /scenarios/{id}/start", "POST /scenarios/{id}/stop",
                    "POST /scenarios/{id}/actions/{name}"]})

            def do_GET(self):
                self._route("GET")

            def do_POST(self):
                self._route("POST")

        self.httpd = ThreadingHTTPServer((host, port), H)
        self.thread = threading.Thread(target=self.httpd.serve_forever, name="control", daemon=True)

    def start(self):
        self.thread.start()

    def close(self):
        self.httpd.shutdown()
        self.httpd.server_close()


def run_follow(args, app, make_sim, cfg, release_service=None):
    """Her iki üretecin ortak follow girişi."""
    sender = Sender(args.otlp_endpoint, batch_max=args.batch_size, flush_interval=args.flush_interval)
    metrics = exporter = None
    if getattr(args, "metrics", "on") == "on":
        metrics = Metrics()
        exporter = MetricsExporter(metrics, args.otlp_endpoint, interval=args.metrics_interval)
    fol = Follower(app, make_sim, sender, cfg=cfg, labels_path=args.labels_file, metrics=metrics)
    signal.signal(signal.SIGTERM, fol.stop)
    signal.signal(signal.SIGINT, fol.stop)
    sender.start()
    if exporter:
        exporter.start()
    srv = watcher = None
    if args.control_port:
        srv = ControlServer(fol, args.control_port, token=args.control_token or os.environ.get("LOGGEN_CONTROL_TOKEN"))
        srv.start()
        print(f"loggen[{app}]: kontrol uç noktası :{args.control_port} (GET /scenarios, POST /scenarios/{{id}}/start|stop|actions/{{name}})", flush=True)
    url = os.environ.get("LOGGEN_RELEASE_URL")
    if url and release_service:
        watcher = ReleaseWatcher(fol, url, release_service)
        watcher.start()
        print(f"loggen[{app}]: sürüm izleme {url} (servis {release_service})", flush=True)
    print(f"loggen[{app}]: follow modu, OTLP -> {logs_url(args.otlp_endpoint)}" + (f", metrikler -> {metrics_url(args.otlp_endpoint)}" if exporter else ""), flush=True)
    try:
        fol.run()
    finally:
        left = sender.close(timeout=args.shutdown_timeout)
        if exporter:
            exporter.close()
        if watcher:
            watcher.close()
        if srv:
            srv.close()
        print(f"loggen[{app}]: kapanıyor; gönderilen={sender.sent} gönderilemeyen={left} atılan={sender.dropped}", flush=True)
    return 0
