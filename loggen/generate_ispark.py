#!/usr/bin/env python3
"""
İSPARK Mobil için sentetik ama gerçekçi log üretici (KentOps AI).

- Çıktı: OpenTelemetry Log Data Model alanlarıyla JSONL (+ isteğe bağlı OTLP/HTTP gönderimi).
- Gerçek veri: data/ispark_parks.json (İBB Açık Veri, İSPARK Otopark Listesi Web Servisi anlık görüntüsü).
- Senaryolar:
    A) park-service v2.14.0 deployment'ı sonrası DB bağlantı sızıntısı (connection leak)
    B) ödeme geçidi (banka POS) yavaşlaması / zaman aşımı, A ile kısmen çakışır
    C) (gürültü) zararsız uyarılar: OCR düşük güven, token süresi, GC duraksaması, gece cache yenileme
- Tamamen deterministiktir (--seed). Servis topolojisi ve sınıf adları KURGUDUR; İBB'nin gerçek
  iç sistemlerini yansıttığı iddia edilmez. Kişisel veriler (plaka, telefon, TCKN, IP) rastgele üretilmiştir.

Kullanım:
    python generate_ispark.py --date 2026-12-11 --out out/
    python generate_ispark.py --peak-rps 2 --sink otlp --otlp-endpoint http://localhost:4318
"""
import argparse
import json
import os
import re
import sys
import uuid
from collections import defaultdict
from datetime import datetime, timedelta

from common import (
    HERE,
    TZ,
    Rng,
    Sink,
    build_profile,
    client_ip,
    email,
    lerp_profile,
    phone,
    plate,
    tckn,
    to_otel,
    write_demo,
)
from runtime import (
    add_runtime_args,
    finish_output,
    make_sim_factory,
    run_follow,
    runtime_setup,
)

# --------------------------------------------------------------------------- tarife (ParkDetay)
_TARIFF_RE = re.compile(r"^(?:(\d+)-(\d+) Saat|Tam Gün)(?: (.+))?$")


class Tariffs:
    """İBB ParkDetay anlık görüntüsünden (15 örnek otopark) gerçek tarife. Kapsanmayan otoparklar için
    aynı parkType'tan kararlı (deterministik) bir örnek tarife seçilir."""

    def __init__(self):
        with open(os.path.join(HERE, "data", "ispark_tariffs.json"), encoding="utf-8") as fh:
            raw = json.load(fh)["parks"]
        self.parks = {int(k): v for k, v in raw.items()}
        for v in self.parks.values():
            v["tiers"], v["full_day"] = self.parse(v["tariff"])
        self.by_type = {}
        for pid, v in self.parks.items():
            if v["tiers"] or v["full_day"]:
                self.by_type.setdefault(v["parkType"], []).append(pid)

    @staticmethod
    def parse(s):
        tiers, full = [], None
        for part in s.split(";"):
            label, _, price = part.partition(" : ")
            m = _TARIFF_RE.match(label.strip())
            if not m or m.group(3) not in (None, "Otomobil"):      # otobüs/tır/etkinlik tarifelerini atla
                continue
            p = float(price.replace(".", "").replace(",", "."))
            if m.group(1) is None:
                full = p
            else:
                tiers.append((int(m.group(2)) * 60, p, f"{m.group(1)}-{m.group(2)} Saat"))
        return tiers, full

    def for_park(self, park):
        pid = park["parkID"]
        if pid in self.parks and (self.parks[pid]["tiers"] or self.parks[pid]["full_day"]):
            return pid, self.parks[pid]
        pool = self.by_type.get(park["parkType"]) or [p for l in self.by_type.values() for p in l]
        src = pool[pid % len(pool)]
        return src, self.parks[src]

    def fee(self, park, minutes):
        """(tutar TRY, kademe adı, tarife kaynağı parkID). Ücretsiz süre içindeyse 0."""
        src, t = self.for_park(park)
        if minutes <= park.get("freeTime", 0):
            return 0.0, "free", src
        for hi, price, name in t["tiers"]:
            if minutes <= hi:
                return price, name, src
        return (t["full_day"] if t["full_day"] is not None else t["tiers"][-1][1]), "Tam Gün", src

    def monthly(self, park):
        src, _ = self.for_park(park)
        own =self.parks.get(park["parkID"], {}).get("monthlyFee")
        if own:
            return own, park["parkID"]
        vals = [self.parks[p]["monthlyFee"] for p in self.by_type.get(park["parkType"], []) if self.parks[p]["monthlyFee"]]
        vals = vals or [3500.0]
        return vals[park["parkID"] % len(vals)], src


# --------------------------------------------------------------------------- simülasyon
SCENARIOS = (
    {"id": "A", "title": "park-service v2.14.0 bağlantı sızıntısı (deploy + rollback)", "params": {"duration_min": 40, "leak_p": None}},
    {"id": "B", "title": "banka POS geçidi zaman aşımı / devre kesici", "params": {"duration_min": 25}},
)


class Sim:
    def __init__(self, args):
        self.a = args
        self.r = Rng(args.seed)
        self.sink = Sink()
        d = datetime.strptime(args.date, "%Y-%m-%d").replace(tzinfo=TZ)
        self.day = d
        with open(os.path.join(HERE, "data", "ispark_parks.json"), encoding="utf-8") as fh:
            self.parks = json.load(fh)
        self.parks_open = [p for p in self.parks if p["isOpen"]]
        # sensörlü otoparklar (YOL ÜSTÜ otoparklarda ParkDetay.updateDate null: sensör akışı yok)
        self.parks_sensor = [p for p in self.parks_open if p["parkType"] != "YOL ÜSTÜ"]
        self.profile = build_profile(args.profile, d.weekday())
        self.tariffs = Tariffs()

        # Senaryo zamanları
        t = lambda hm: d + timedelta(hours=int(hm[:2]), minutes=int(hm[3:]))
        self.deploy_at = t(args.deploy_at)
        self.rollback_at = t(args.rollback_at)
        self.gw_start, self.gw_end = t(args.gw_start), t(args.gw_end)

        # Pod'lar
        self.pods = {
            "ispark-mobile-bff": [f"ispark-mobile-bff-6c7d9b5f4-{self.r.hexid(5)}" for _ in range(3)],
            "ispark-park-service": [f"ispark-park-service-7d9f8b6c5-{self.r.hexid(5)}" for _ in range(3)],
            "ispark-payment-service": [f"ispark-payment-service-5b8c7d9f6-{self.r.hexid(5)}" for _ in range(2)],
        }
        self.pool_max = 20
        self.leaked = {p: 0 for p in self.pods["ispark-park-service"]}
        self.pod_ready_at = {p: d for p in self.leaked}   # rollout/restart sonrası
        self.leak_p = min(1.0, args.leak_p * 0.5 / args.peak_rps)
        # devre kesici (payment -> bank gw)
        self.cb_state, self.cb_open_until, self.cb_window = "CLOSED", None, []
        self.rolled_back = False
        self.stats = defaultdict(int)
        self.lazy = bool(getattr(args, "follow", False))     # follow: rollback olayları zamanı gelince (gün başında değil) üretilir
        self.rollback_pending = False

    # ---- resource
    def res(self, svc, pod=None, ver=None):
        versions = {"ispark-mobile-bff": "3.8.2", "ispark-park-service": self.park_version(self.cur),
                    "ispark-payment-service": "1.22.0", "ispark-occupancy-sync": "0.9.4",
                    "ispark-postgres": "15.6", "ispark-cicd": "1.0"}
        langs = {"ispark-mobile-bff": "nodejs", "ispark-park-service": "java", "ispark-payment-service": "java",
                 "ispark-occupancy-sync": "python", "ispark-postgres": "postgresql", "ispark-cicd": "argo"}
        pod = pod or f"{svc}-0"
        return {"service.name": svc, "service.namespace": "ispark", "service.version": ver or versions[svc],
                "service.instance.id": pod, "k8s.pod.name": pod, "k8s.namespace.name": "ispark-prod",
                "k8s.cluster.name": "ibb-prod-ist-1", "deployment.environment": "production",
                "telemetry.sdk.language": langs[svc], "host.name": f"node-{pod.split('-')[-1][:3]}"}

    def park_version(self, t):
        if t is None:
            return "2.13.4"
        return "2.14.0" if self.deploy_at <= t < self.rollback_at else "2.13.4"

    # ---- durum sorguları
    def leak_active(self, t):
        return self.deploy_at <= t < self.rollback_at

    def gw_factor(self, t):
        """0 = sağlıklı, 1 = tamamen yanıtsız. Rampa yukarı/aşağı."""
        if not (self.gw_start <= t < self.gw_end):
            return 0.0
        total = (self.gw_end - self.gw_start).total_seconds()
        x = (t - self.gw_start).total_seconds() / total
        return min(1.0, x / 0.12) * min(1.0, (1 - x) / 0.2)

    # ---- gerçek zamanlı senaryo kontrolü (--follow; HTTP uç noktası follow.py'de). Dosya modunda hiçbiri çağrılmaz.
    def scenarios(self):
        return [dict(x) for x in SCENARIOS]

    def scenario_tick(self, t):
        """Rollback olayları, zamanı gelince (rollback'ten 2 dk önce) üretilir; böylece 'stop' ile erkene çekilebilir."""
        if self.rollback_pending and t >= self.rollback_at - timedelta(minutes=2):
            self.emit_rollback_events()
            self.rollback_pending = False

    def start_scenario(self, sid, cursor, duration_min=None, leak_p=None):
        """Senaryoyu simülasyon saatinin 'cursor' anından itibaren başlatır. Dönen: {start, end, params}."""
        self.cur = cursor
        if sid == "A":
            dur = float(duration_min or 40)
            self.deploy_at = cursor + timedelta(minutes=3)
            self.rollback_at = self.deploy_at + timedelta(minutes=dur)
            self.leaked = dict.fromkeys(self.leaked, 0)
            if leak_p:
                self.leak_p = min(1.0, float(leak_p))
            self.emit_deploy_start()
            self.rollback_pending = True
            return {"start": self.deploy_at, "end": self.rollback_at, "params": {"duration_min": dur, "leak_p": self.leak_p}}
        if sid == "B":
            dur = float(duration_min or 25)
            self.gw_start, self.gw_end = cursor, cursor + timedelta(minutes=dur)
            return {"start": self.gw_start, "end": self.gw_end, "params": {"duration_min": dur}}
        raise ValueError(sid)

    def stop_scenario(self, sid, cursor):
        """Senaryoyu erkenden bitirir (A: rollback, B: banka geçidi toparlanır). Dönen: {end}."""
        self.cur = cursor
        if sid == "A":
            self.rollback_at = max(cursor + timedelta(minutes=2), self.deploy_at + timedelta(minutes=1))
            return {"end": self.rollback_at}
        self.gw_end = max(cursor + timedelta(minutes=1), self.gw_start + timedelta(minutes=1))
        return {"end": self.gw_end}

    def scenario_labels(self, sid):
        """Bu çalıştırmanın altın etiketi (gerçek zamanlarla). Log akışına GİRMEZ."""
        return next(i for i in golden_labels(self)["incidents"] if i["id"] == "INC-" + sid)

    # ---- ana döngü
    def run(self):
        for _ in self.run_iter():
            pass
        self.cur = None
        return self.sink.recs

    def run_iter(self):
        """Simülasyonu dakika dakika üretir; her dakika sonunda o dakikanın başlangıcını yield eder (dosya modu hepsini tüketir)."""
        r, a = self.r, self.a
        self.cur = self.day
        if self.deploy_at != self.rollback_at:
            self.emit_deploy_events()
        t = self.day
        end = self.day + timedelta(days=1)
        next_pool_log = {p: self.day for p in self.leaked}
        next_sync = self.day
        while t < end:
            self.cur = t
            w = lerp_profile(self.profile, t)
            lam = a.peak_rps * w * 60 * r.uniform(0.85, 1.15)
            n = r.poisson(lam)
            for off in sorted(r.random() * 60 for _ in range(n)):
                self.request(t + timedelta(seconds=off))
            # periyodik işler
            for p in self.leaked:
                if t >= next_pool_log[p]:
                    self.pool_stats(t, p)
                    next_pool_log[p] = t + timedelta(minutes=1)
            if t >= next_sync:
                self.occupancy_sync(t)
                next_sync = t + timedelta(minutes=5)
            self.background(t)
            self.scenario_tick(t)
            yield t
            t += timedelta(minutes=1)

    # ---- deployment olayları
    def emit_deploy_events(self):
        """Dosya modu / zamanlanmış senaryo: deployment ve rollback olayları birlikte (Rng sırası değişmez)."""
        self.emit_deploy_start()
        self.emit_rollback_events()

    def emit_deploy_start(self):
        r, S = self.r, self.sink
        d = self.deploy_at
        cicd = self.res("ispark-cicd")
        S.emit(d - timedelta(minutes=3), "ispark-cicd", "INFO",
               "Pipeline ispark-park-service#482 succeeded: image registry.ibb.local/ispark/park-service:2.14.0 pushed", cicd,
               **{"deployment.id": "dep-482", "git.commit": "9f3c1ab", "git.author_team": "ispark-backend"})
        S.emit(d, "ispark-cicd", "INFO",
               "Rolling update started: deployment/ispark-park-service 2.13.4 -> 2.14.0 (maxUnavailable=1, replicas=3)", cicd,
               **{"deployment.id": "dep-482", "k8s.deployment.name": "ispark-park-service"})
        for i, pod in enumerate(self.leaked):
            ts = d + timedelta(seconds=25 * (i + 1) + r.random() * 6)
            self.pod_ready_at[pod] = ts + timedelta(seconds=40)
            S.emit(ts, "ispark-park-service", "INFO",
                   "Started ParkServiceApplication in 18.4 seconds (process running for 19.1)",
                   self.res("ispark-park-service", pod, "2.14.0"), **{"deployment.id": "dep-482"})
        S.emit(d + timedelta(minutes=2, seconds=14), "ispark-cicd", "INFO",
               "Rollout complete: deployment/ispark-park-service 3/3 replicas ready (2.14.0)", cicd,
               **{"deployment.id": "dep-482"})

    def emit_rollback_events(self):
        S = self.sink
        rb = self.rollback_at
        cicd = self.res("ispark-cicd")
        S.emit(rb - timedelta(minutes=2), "ispark-cicd", "WARN",
               "Manual rollback requested by oncall (reason: elevated 5xx on ispark-park-service)", cicd,
               **{"deployment.id": "dep-483", "actor": "oncall-ispark"})
        S.emit(rb, "ispark-cicd", "INFO",
               "Rolling update started: deployment/ispark-park-service 2.14.0 -> 2.13.4 (rollback of dep-482)", cicd,
               **{"deployment.id": "dep-483"})
        for i, pod in enumerate(self.leaked):
            ts = rb + timedelta(seconds=25 * (i + 1))
            S.emit(ts, "ispark-park-service", "INFO",
                   "Started ParkServiceApplication in 17.9 seconds (process running for 18.5)",
                   self.res("ispark-park-service", pod, "2.13.4"), **{"deployment.id": "dep-483"})

    # ---- Hikari havuz istatistikleri (debug açık, gerçekçi mesaj biçimi)
    def pool_stats(self, t, pod):
        if not (self.pod_ready_at[pod] <= t):
            return
        leaked = self.leaked[pod] if self.leak_active(t) else 0
        inflight = self.r.randint(0, 2)
        active = min(self.pool_max, leaked + inflight)
        idle = self.pool_max - active
        waiting = max(0, int(self.r.gauss(4, 2))) if leaked >= self.pool_max else 0
        sev = "DEBUG" if active < 0.8 * self.pool_max else "WARN"
        extra = {}
        if sev == "WARN":
            extra["db.pool.utilization"] = round(active / self.pool_max, 2)
        self.sink.emit(
            t + timedelta(seconds=self.r.random() * 3), "ispark-park-service", sev,
            f"HikariPool-1 - Pool stats (total={self.pool_max}, active={active}, idle={idle}, waiting={waiting})",
            self.res("ispark-park-service", pod, self.park_version(t)),
            **{"log.logger": "com.zaxxer.hikari.pool.HikariPool", "db.pool.active": active, "db.pool.max": self.pool_max,
               "db.pool.waiting": waiting, **extra})

    # ---- yan işler / gürültü
    def background(self, t):
        r, S = self.r, self.sink
        # gece 03:00 cache yenileme
        if t.hour == 3 and t.minute == 0:
            S.emit(t, "ispark-park-service", "INFO", "Scheduled cache refresh: parks list reloaded (234 entries) in 412 ms",
                   self.res("ispark-park-service", r.choice(list(self.leaked)), self.park_version(t)),
                   **{"log.logger": "tr.gov.ibb.ispark.park.job.CacheRefreshJob"})
        # zararsız JVM GC uyarısı (gürültü, korelasyon yanlış pozitifi tuzağı)
        if r.random() < 0.012:
            pod = r.choice(list(self.leaked))
            S.emit(t + timedelta(seconds=r.randint(0, 59)), "ispark-park-service", "WARN",
                   f"[gc] Pause Young (Normal) (G1 Evacuation Pause) {r.randint(380, 910)}ms exceeds threshold 300ms",
                   self.res("ispark-park-service", pod, self.park_version(t)), **{"log.logger": "jvm.gc"})
        if r.random() < 0.008:
            pod = r.choice(self.pods["ispark-mobile-bff"])
            S.emit(t + timedelta(seconds=r.randint(0, 59)), "ispark-mobile-bff", "WARN",
                   "TLS certificate for upstream istanbul-senin-sso expires in 21 days",
                   self.res("ispark-mobile-bff", pod), **{"peer.service": "istanbul-senin-sso"})
        # arka plan hataları: gerçek sistemler hiçbir zaman "sıfır hata" olmaz (AI'ın tetikte kalmasını sağlar)
        if r.random() < 0.05:
            ts = t + timedelta(seconds=r.randint(0, 59))
            bpod = r.choice(self.pods["ispark-mobile-bff"])
            S.emit(ts, "ispark-mobile-bff", "ERROR",
                   r.choice(["upstream connect error: connection reset by peer (ispark-park-service)",
                             "ECONNRESET: socket hang up while proxying to istanbul-senin-sso",
                             "failed to serialize response: invalid UTF-8 in park name"]),
                   self.res("ispark-mobile-bff", bpod), **{"error.type": r.choice(["ECONNRESET", "SerializationError"])})
        if r.random() < 0.03:
            S.emit(t + timedelta(seconds=r.randint(0, 59)), "ispark-payment-service", "ERROR",
                   "push notification delivery failed: FCM responded 503 Service Unavailable (will retry in 60s)",
                   self.res("ispark-payment-service", r.choice(self.pods["ispark-payment-service"])),
                   **{"log.logger": "tr.gov.ibb.ispark.pay.notify.PushNotifier", "error.type": "FcmUnavailable", "peer.service": "fcm"})
        # postgres: idle-in-transaction (sızıntının DB tarafındaki izi)
        if self.leak_active(t) and t > self.deploy_at + timedelta(minutes=12) and r.random() < 0.55:
            n = r.randint(1, 3)
            for _ in range(n):
                S.emit(t + timedelta(seconds=r.randint(0, 59)), "ispark-postgres", "FATAL",
                       "terminating connection due to idle-in-transaction timeout",
                       self.res("ispark-postgres", "ispark-postgres-0"),
                       **{"db.name": "ispark", "db.user": "park_svc", "db.client_addr": f"10.42.{r.randint(1, 3)}.{r.randint(10, 250)}"})

    def occupancy_sync(self, t):
        """Gerçek otopark kayıtlarından doluluk senkronu (gerçek parkID, kapasite, ilçe)."""
        r = self.r
        sample = r.sample(self.parks_sensor, 12)
        busy = min(0.97, 0.15 + 0.8 * lerp_profile(self.profile, t) * r.uniform(0.8, 1.1))
        res = self.res("ispark-occupancy-sync", "ispark-occupancy-sync-28391847-xk2fq")
        for p in sample:
            empty = max(0, int(p["capacity"] * (1 - busy * r.uniform(0.7, 1.15))))
            ts = t + timedelta(seconds=r.random() * 45)
            if r.random() < 0.004:
                self.sink.emit(ts, "ispark-occupancy-sync", "WARN",
                               f"sensor feed stale for park_id={p['parkID']} ({p['parkName']}), last update {r.randint(11, 40)} min ago; keeping previous value",
                               res, park_id=p["parkID"], district=p["district"], **{"log.logger": "occupancy.sync"})
            else:
                self.sink.emit(ts, "ispark-occupancy-sync", "INFO",
                               f"occupancy updated park_id={p['parkID']} capacity={p['capacity']} empty={empty} district={p['district']}",
                               res, park_id=p["parkID"], capacity=p["capacity"], empty_capacity=empty,
                               district=p["district"], **{"log.logger": "occupancy.sync"})

    # ---- bir istek
    ROUTES = (("GET", "/api/v1/parks", 0.42), ("GET", "/api/v1/parks/{id}", 0.24),
              ("POST", "/api/v1/sessions", 0.10), ("POST", "/api/v1/payments", 0.13),
              ("GET", "/api/v1/me/vehicles", 0.07), ("POST", "/api/v1/subscriptions/renew", 0.04))

    def request(self, t):
        r, S = self.r, self.sink
        self.stats["requests"] += 1
        x, acc = r.random(), 0
        for m, route, wgt in self.ROUTES:
            acc += wgt
            if x <= acc:
                break
        trace = r.hexid(32)
        span_bff = r.hexid(16)
        bff_pod = r.choice(self.pods["ispark-mobile-bff"])
        bres = self.res("ispark-mobile-bff", bff_pod)
        client = r.choices(["android", "ios"], [0.62, 0.38])[0]
        app_ver = r.choice(["4.12.1", "4.12.1", "4.12.0", "4.11.7"])
        ip = client_ip(r)
        user = "u_" + r.hexid(10)
        park = r.choice(self.parks_open)
        path = route.replace("{id}", str(park["parkID"]))
        common = {"http.request.method": m, "http.route": route, "url.path": path,
                  "client.type": client, "app.version": app_ver, "enduser.id": user}
        t0 = t

        # 1) BFF isteği alır, SSO token doğrular
        S.emit(t0, "ispark-mobile-bff", "INFO", f"incoming request {m} {path}", bres, trace, span_bff,
               **{**common, "client.address": ip})
        sso_ms = max(8, r.lognorm(22, 0.45))
        t1 = t0 + timedelta(milliseconds=3 + sso_ms)
        if r.random() < 0.012:
            S.emit(t1, "ispark-mobile-bff", "WARN", "token validation failed: access token expired (exp skew 34s)", bres, trace, span_bff,
                   **{**common, "peer.service": "istanbul-senin-sso", "error.type": "TokenExpired", "http.response.status_code": 401})
            S.emit(t1 + timedelta(milliseconds=2), "ispark-mobile-bff", "INFO", f"request completed {m} {path} 401 {int(sso_ms + 5)}ms", bres, trace, span_bff,
                   **{**common, "http.response.status_code": 401, "duration_ms": int(sso_ms + 5)})
            self.stats["401"] += 1
            return
        S.emit(t1, "ispark-mobile-bff", "DEBUG", "token validated via istanbul-senin-sso (cache=miss)", bres, trace, span_bff,
               **{**common, "peer.service": "istanbul-senin-sso", "duration_ms": int(sso_ms)})

        # 2) Rota bazlı işlem
        if route == "/api/v1/parks":
            self.route_list(t1, trace, span_bff, bres, common)
        elif route == "/api/v1/parks/{id}":
            self.route_detail(t1, trace, span_bff, bres, common, park)
        elif route == "/api/v1/sessions":
            self.route_session(t1, trace, span_bff, bres, common, park)
        elif route == "/api/v1/payments":
            self.route_payment(t1, trace, span_bff, bres, common, park)
        elif route == "/api/v1/me/vehicles":
            self.route_simple(t1, trace, span_bff, bres, common, 35, 0.5)
        else:
            self.route_renew(t1, trace, span_bff, bres, common)

    def finish(self, t, trace, span, bres, common, status, dur_ms, err=None, extra_sev=None):
        sev = "INFO" if status < 400 else ("WARN" if status < 500 else "ERROR")
        attrs = {**common, "http.response.status_code": status, "duration_ms": int(dur_ms)}
        if err:
            attrs["error.type"] = err
        self.sink.emit(t, "ispark-mobile-bff", extra_sev or sev,
                       f"request completed {common['http.request.method']} {common['url.path']} {status} {int(dur_ms)}ms",
                       bres, trace, span, **attrs)
        self.stats[str(status)] += 1

    def route_simple(self, t, trace, span, bres, common, med, sigma):
        d = self.r.lognorm(med, sigma)
        self.finish(t + timedelta(milliseconds=d), trace, span, bres, common, 200, d + 25)

    def route_list(self, t, trace, span, bres, common):
        r = self.r
        pod = r.choice(list(self.leaked))
        pres = self.res("ispark-park-service", pod, self.park_version(t))
        sp = r.hexid(16)
        hit = r.random() < 0.9
        d = r.lognorm(9 if hit else 55, 0.4)
        S = self.sink
        S.emit(t + timedelta(milliseconds=4), "ispark-park-service", "DEBUG",
               f"GET /parks nearby cache={'hit' if hit else 'miss'} results={r.randint(8, 40)}", pres, trace, sp,
               **{"log.logger": "tr.gov.ibb.ispark.park.web.ParkController", "cache.hit": hit, "duration_ms": int(d)})
        self.finish(t + timedelta(milliseconds=d + 20), trace, span, bres, common, 200, d + 45)

    def pick_pod(self, t, exclude=None):
        pods = [p for p in self.leaked if p != exclude and self.pod_ready_at[p] <= t]
        return self.r.choice(pods or list(self.leaked))

    def route_detail(self, t, trace, span, bres, common, park):
        """DB gerektirir. v2.14.0'da yeni 'occupancy detail' sorgusu bağlantıyı kapatmıyor."""
        r, S = self.r, self.sink
        attempts, elapsed, last_pod, status = 0, 0.0, None, 200
        cur = t
        while attempts < 2:
            attempts += 1
            pod = self.pick_pod(cur, last_pod)
            last_pod = pod
            pres = self.res("ispark-park-service", pod, self.park_version(cur))
            sp = r.hexid(16)
            leaking = self.leak_active(cur) and self.pod_ready_at[pod] <= cur
            exhausted = leaking and self.leaked[pod] >= self.pool_max
            log = "tr.gov.ibb.ispark.park.repo.OccupancyRepository"
            if exhausted:
                wait = 10000 + r.uniform(0, 40)
                S.emit(cur + timedelta(milliseconds=wait), "ispark-park-service", "ERROR",
                       f"HikariPool-1 - Connection is not available, request timed out after {int(wait)}ms "
                       f"(total={self.pool_max}, active={self.pool_max}, idle=0, waiting={r.randint(1, 9)})",
                       pres, trace, sp, **{"log.logger": "com.zaxxer.hikari.pool.HikariPool", "error.type": "SQLTransientConnectionException",
                                           "db.pool.active": self.pool_max, "db.pool.max": self.pool_max, "http.route": common["http.route"]})
                S.emit(cur + timedelta(milliseconds=wait + 3), "ispark-park-service", "ERROR",
                       f"GET /parks/{park['parkID']} failed: org.springframework.jdbc.CannotGetJdbcConnectionException: "
                       "Failed to obtain JDBC Connection; nested exception is java.sql.SQLTransientConnectionException",
                       pres, trace, sp, **{"log.logger": "tr.gov.ibb.ispark.park.web.ParkController", "error.type": "CannotGetJdbcConnectionException",
                                           "http.response.status_code": 500, "duration_ms": int(wait)})
                self.stats["park_500"] += 1
                elapsed += wait
                cur += timedelta(milliseconds=wait + 5)
                status = 500
                if elapsed > 14000:
                    break
                # BFF idempotent GET'i bir kez yeniden dener
                S.emit(cur, "ispark-mobile-bff", "WARN",
                       f"upstream ispark-park-service returned 500, retrying (attempt {attempts + 1}/2)", bres, trace, span,
                       **{**common, "peer.service": "ispark-park-service", "retry.attempt": attempts + 1})
                continue
            d = r.lognorm(24 + (self.leaked[pod] * 3 if leaking else 0), 0.35)
            if leaking and r.random() < self.leak_p:
                self.leaked[pod] += 1
                # leakDetectionThreshold (Hikari) uyarısı: kod yolu kanıtı
                S.emit(cur + timedelta(seconds=60 + r.random() * 5), "ispark-park-service", "WARN",
                       "Connection leak detection triggered for org.postgresql.jdbc.PgConnection@" + r.hexid(7) + " on thread http-nio-8080-exec-" + str(r.randint(1, 40)) + ", stack trace follows\n"
                       "java.lang.Exception: Apparent connection leak detected\n"
                       "\tat tr.gov.ibb.ispark.park.repo.OccupancyRepository.findDetail(OccupancyRepository.java:88)\n"
                       "\tat tr.gov.ibb.ispark.park.service.OccupancyService.getDetail(OccupancyService.java:41)\n"
                       "\tat tr.gov.ibb.ispark.park.web.ParkController.detail(ParkController.java:57)",
                       pres, trace, sp, **{"log.logger": "com.zaxxer.hikari.pool.ProxyLeakTask", "db.pool.active": min(self.pool_max, self.leaked[pod])})
            S.emit(cur + timedelta(milliseconds=d), "ispark-park-service", "DEBUG",
                   f"GET /parks/{park['parkID']} detail loaded in {int(d)}ms", pres, trace, sp,
                   **{"log.logger": log, "park.id": park["parkID"], "duration_ms": int(d)})
            elapsed += d
            status = 200
            cur += timedelta(milliseconds=d)
            break
        total = elapsed + 40
        if total > 15000:
            self.finish(t + timedelta(milliseconds=15000), trace, span, bres, common, 499, 15000, "ClientClosedRequest")
        elif status != 200:
            self.finish(cur + timedelta(milliseconds=6), trace, span, bres, common, 504 if elapsed > 9000 else 502, total, "UpstreamTimeout")
        else:
            self.finish(cur + timedelta(milliseconds=8), trace, span, bres, common, 200, total)

    def route_session(self, t, trace, span, bres, common, park):
        r, S = self.r, self.sink
        pod = self.pick_pod(t)
        pres = self.res("ispark-park-service", pod, self.park_version(t))
        sp = r.hexid(16)
        pl = plate(r)
        exhausted = self.leak_active(t) and self.leaked[pod] >= self.pool_max and self.pod_ready_at[pod] <= t
        if exhausted:
            wait = 10000 + r.uniform(0, 40)
            S.emit(t + timedelta(milliseconds=wait), "ispark-park-service", "ERROR",
                   f"HikariPool-1 - Connection is not available, request timed out after {int(wait)}ms (total={self.pool_max}, active={self.pool_max}, idle=0, waiting={r.randint(1, 9)})",
                   pres, trace, sp, **{"log.logger": "com.zaxxer.hikari.pool.HikariPool", "error.type": "SQLTransientConnectionException"})
            S.emit(t + timedelta(milliseconds=wait + 4), "ispark-park-service", "ERROR",
                   f"POST /sessions failed for plate={pl} park_id={park['parkID']}: could not create parking session",
                   pres, trace, sp, **{"log.logger": "tr.gov.ibb.ispark.park.web.SessionController", "error.type": "CannotGetJdbcConnectionException", "http.response.status_code": 500})
            self.finish(t + timedelta(milliseconds=wait + 12), trace, span, bres, common, 504, wait + 40, "UpstreamTimeout")
            return
        d = r.lognorm(70, 0.4)
        sid = "ps_" + r.hexid(8)
        S.emit(t + timedelta(milliseconds=d), "ispark-park-service", "INFO",
               f"parking session started session_id={sid} plate={pl} park_id={park['parkID']} district={park['district']}",
               pres, trace, sp, **{"log.logger": "tr.gov.ibb.ispark.park.service.SessionService", "session.id": sid,
                                   "park.id": park["parkID"], "vehicle.plate": pl, "duration_ms": int(d)})
        if r.random() < 0.02:
            S.emit(t + timedelta(milliseconds=d + 3), "ispark-park-service", "WARN",
                   f"plate recognition confidence low ({r.randint(52, 78)}%) at gate for park_id={park['parkID']}; manual confirm requested",
                   pres, trace, sp, **{"log.logger": "tr.gov.ibb.ispark.park.gate.PlateMatcher"})
        self.finish(t + timedelta(milliseconds=d + 22), trace, span, bres, common, 201, d + 48)

    def route_renew(self, t, trace, span, bres, common):
        r, S = self.r, self.sink
        pod = self.pick_pod(t)
        pres = self.res("ispark-park-service", pod, self.park_version(t))
        sp = r.hexid(16)
        if r.random() < 0.3:  # geliştirici hatası: debug logda TCKN ve e-posta
            S.emit(t + timedelta(milliseconds=15), "ispark-park-service", "DEBUG",
                   f"subscriber lookup tckn={tckn(r)} email={email(r)} phone={phone(r)}", pres, trace, sp,
                   **{"log.logger": "tr.gov.ibb.ispark.park.service.SubscriptionService"})
        d = r.lognorm(95, 0.45)
        sub_park = r.choice([p for p in self.parks_open if p["parkType"] != "YOL ÜSTÜ"])
        fee, _src = self.tariffs.monthly(sub_park)
        S.emit(t + timedelta(milliseconds=d), "ispark-park-service", "INFO",
               f"subscription renewal quoted amount={fee:.2f} TRY period=MONTHLY park_id={sub_park['parkID']}", pres, trace, sp,
               **{"log.logger": "tr.gov.ibb.ispark.park.service.SubscriptionService", "duration_ms": int(d),
                  "park.id": sub_park["parkID"], "payment.amount": fee})
        self.finish(t + timedelta(milliseconds=d + 20), trace, span, bres, common, 200, d + 50)

    # ---- ödeme (senaryo B)
    def route_payment(self, t, trace, span, bres, common, park):
        r, S = self.r, self.sink
        pay_pod = r.choice(self.pods["ispark-payment-service"])
        pres = self.res("ispark-payment-service", pay_pod)
        sp = r.hexid(16)
        # süre ~ lognormal (medyan ~110 dk); tutar gerçek İSPARK tarifesinden (ParkDetay anlık görüntüsü)
        minutes = 0.0
        while minutes <= park.get("freeTime", 0):
            minutes = min(720.0, max(5.0, r.lognorm(110, 0.8)))
        amount, tier, tariff_src = self.tariffs.fee(park, minutes)
        dur = f"{int(minutes // 60)}h{int(minutes % 60):02d}m"
        pid = "pay_" + r.hexid(10)
        idem = str(uuid.UUID(int=r.getrandbits(128)))
        pl, ph = plate(r), phone(r)
        card = f"{r.choice(['4543', '5406', '5528', '4025'])}-{r.randint(1000, 9999)}-****-{r.randint(1000, 9999)}"
        base = {"payment.id": pid, "payment.amount": amount, "payment.currency": "TRY", "park.id": park["parkID"], "peer.service": "bank-pos-gateway",
                "parking.duration_min": int(minutes), "tariff.tier": tier, "tariff.source_park_id": tariff_src}
        S.emit(t + timedelta(milliseconds=18), "ispark-payment-service", "INFO",
               f"payment request received payment_id={pid} amount={amount:.2f} TRY duration={dur} tier=\"{tier}\" plate={pl} park_id={park['parkID']} idempotency_key={idem}",
               pres, trace, sp, **{**base, "log.logger": "tr.gov.ibb.ispark.pay.web.PaymentController", "vehicle.plate": pl})
        gw = self.gw_factor(t)
        cur = t + timedelta(milliseconds=25)
        total_wait = 0.0

        # devre kesici durumu
        if self.cb_state == "OPEN" and self.cb_open_until and t >= self.cb_open_until:
            self.cb_state = "HALF_OPEN"
            S.emit(t, "ispark-payment-service", "INFO",
                   "CircuitBreaker 'bankGateway' changed state from OPEN to HALF_OPEN", pres, trace, sp,
                   **{**base, "log.logger": "io.github.resilience4j.circuitbreaker.CircuitBreaker"})
        if self.cb_state == "OPEN":
            S.emit(cur, "ispark-payment-service", "ERROR",
                   "CircuitBreaker 'bankGateway' is OPEN and does not permit further calls", pres, trace, sp,
                   **{**base, "log.logger": "io.github.resilience4j.circuitbreaker.CallNotPermittedException", "error.type": "CallNotPermittedException"})
            self.finish(cur + timedelta(milliseconds=12), trace, span, bres, common, 503, 60, "PaymentUnavailable")
            self.stats["pay_cb_reject"] += 1
            return

        ok = False
        for attempt in (1, 2, 3):
            fail = gw > 0 and r.random() < gw * 0.9
            lat = r.lognorm(380, 0.4) if not fail else 10000.0
            if gw > 0 and not fail:
                lat = r.lognorm(380 + 1800 * gw, 0.5)
            S.emit(cur, "ispark-payment-service", "DEBUG",
                   f"POST https://pos.bankgw.ibb.local/3ds/init card={card} amount={amount:.2f} attempt={attempt}/3", pres, trace, sp,
                   **{**base, "log.logger": "tr.gov.ibb.ispark.pay.bank.BankClient", "retry.attempt": attempt})
            cur += timedelta(milliseconds=lat)
            self.cb_window.append((cur, not fail))
            self.cb_window = [x for x in self.cb_window if (cur - x[0]).total_seconds() < 120][-40:]
            if fail:
                total_wait += lat
                S.emit(cur, "ispark-payment-service", "WARN",
                       f"bank gateway call failed: java.net.SocketTimeoutException: Read timed out after 10000ms (attempt {attempt}/3)",
                       pres, trace, sp, **{**base, "log.logger": "tr.gov.ibb.ispark.pay.bank.BankClient", "error.type": "SocketTimeoutException",
                                           "retry.attempt": attempt, "duration_ms": 10000})
                fails = sum(1 for x in self.cb_window if not x[1])
                if len(self.cb_window) >= 12 and fails / len(self.cb_window) >= 0.5 and self.cb_state != "OPEN":
                    self.cb_state, self.cb_open_until = "OPEN", cur + timedelta(seconds=45)
                    S.emit(cur, "ispark-payment-service", "WARN",
                           f"CircuitBreaker 'bankGateway' changed state from CLOSED to OPEN (failureRate={fails / len(self.cb_window) * 100:.1f}% over last {len(self.cb_window)} calls)",
                           pres, trace, sp, **{**base, "log.logger": "io.github.resilience4j.circuitbreaker.CircuitBreaker"})
                    break
                if total_wait > 12000:  # mobil istemci zaman aşımına yaklaşıyor
                    break
                cur += timedelta(milliseconds=500 * attempt)
                continue
            ok = True
            S.emit(cur, "ispark-payment-service", "INFO",
                   f"bank authorization approved payment_id={pid} auth_code={r.randint(100000, 999999)} in {int(lat)}ms", pres, trace, sp,
                   **{**base, "log.logger": "tr.gov.ibb.ispark.pay.bank.BankClient", "duration_ms": int(lat)})
            if self.cb_state == "HALF_OPEN":
                self.cb_state = "CLOSED"
                S.emit(cur, "ispark-payment-service", "INFO", "CircuitBreaker 'bankGateway' changed state from HALF_OPEN to CLOSED", pres, trace, sp,
                       **{**base, "log.logger": "io.github.resilience4j.circuitbreaker.CircuitBreaker"})
            break
        if ok:
            if r.random() < 0.6:
                S.emit(cur + timedelta(milliseconds=30), "ispark-payment-service", "INFO",
                       f"SMS receipt queued to {ph} payment_id={pid}", pres, trace, sp,
                       **{**base, "log.logger": "tr.gov.ibb.ispark.pay.notify.SmsNotifier"})
            dur = (cur - t).total_seconds() * 1000 + 60
            if dur > 15000:
                self.finish(t + timedelta(milliseconds=15000), trace, span, bres, common, 499, 15000, "ClientClosedRequest")
            else:
                self.finish(cur + timedelta(milliseconds=45), trace, span, bres, common, 200, dur)
            return
        # başarısız
        dur = (cur - t).total_seconds() * 1000
        if True:
            # ücret çekildi ama callback gelmedi vakası (şikayet kaynaklı gerçek örüntü)
            if gw > 0.3 and r.random() < 0.12:
                S.emit(cur + timedelta(seconds=2), "ispark-payment-service", "ERROR",
                       f"PAYMENT_STATE_MISMATCH payment_id={pid}: bank capture reported by reconciliation but no callback received; queued for manual review",
                       pres, trace, sp, **{**base, "log.logger": "tr.gov.ibb.ispark.pay.recon.ReconciliationJob", "error.type": "PaymentStateMismatch"})
            if r.random() < 0.15 and gw > 0:
                S.emit(cur + timedelta(seconds=3), "ispark-payment-service", "WARN",
                       f"duplicate payment attempt detected for plate={pl} park_id={park['parkID']} within 20s (idempotency_key={idem})",
                       pres, trace, sp, **{**base, "log.logger": "tr.gov.ibb.ispark.pay.web.IdempotencyFilter"})
        S.emit(cur, "ispark-payment-service", "ERROR",
               f"payment failed payment_id={pid}: bank gateway unavailable after {attempt} attempts",
               pres, trace, sp, **{**base, "log.logger": "tr.gov.ibb.ispark.pay.service.PaymentService", "error.type": "BankGatewayUnavailable",
                                   "http.response.status_code": 502})
        self.stats["pay_fail"] += 1
        if dur > 15000:
            self.finish(t + timedelta(milliseconds=15000), trace, span, bres, common, 499, 15000, "ClientClosedRequest")
        else:
            self.finish(cur + timedelta(milliseconds=8), trace, span, bres, common, 502, dur + 20, "BankGatewayUnavailable")


# --------------------------------------------------------------------------- etiketler
def golden_labels(sim):
    f = lambda d: d.isoformat()
    return {
        "app": "ispark-mobil", "date": sim.a.date, "seed": sim.a.seed, "load_profile": sim.a.profile,
        "real_data": ["data/ispark_parks.json (ispark/Park)", "data/ispark_tariffs.json (ispark/ParkDetay, 15 örnek)",
                      "data/traffic_index_hourly.json (tkmservices TrafficIndexHistory 7/H)"],
        "note": "Altın etiket: AI analizinin doğruluğunu ölçmek için. Modele verilmez.",
        "incidents": [
            {"id": "INC-A", "root_cause": "ispark-park-service v2.14.0 (deployment dep-482) OccupancyRepository.findDetail bağlantıyı kapatmıyor; Hikari havuzu doluyor",
             "root_cause_type": "connection_leak_after_deployment",
             "started": f(sim.deploy_at), "mitigated": f(sim.rollback_at),
             "affected": ["ispark-park-service", "ispark-mobile-bff", "ispark-postgres"],
             "affected_routes": ["GET /api/v1/parks/{id}", "POST /api/v1/sessions"],
             "evidence": ["Connection leak detection triggered", "HikariPool-1 - Connection is not available",
                          "db.pool.active == db.pool.max", "idle-in-transaction FATAL (ispark-postgres)", "service.version 2.14.0 yalnızca olay penceresinde"],
             "not_affected": ["GET /api/v1/parks (cache)", "POST /api/v1/payments"]},
            {"id": "INC-B", "root_cause": "bank-pos-gateway (dış bağımlılık) yavaşlaması/zaman aşımı; devre kesici açıldı",
             "root_cause_type": "external_dependency_timeout",
             "started": f(sim.gw_start), "mitigated": f(sim.gw_end),
             "affected": ["ispark-payment-service", "ispark-mobile-bff"], "affected_routes": ["POST /api/v1/payments"],
             "evidence": ["SocketTimeoutException Read timed out", "CircuitBreaker 'bankGateway' OPEN", "PAYMENT_STATE_MISMATCH", "duplicate payment attempt"],
             "not_affected": ["ispark-park-service", "ispark-postgres"]},
        ],
        "overlap_window": [f(max(sim.gw_start, sim.deploy_at)), f(min(sim.gw_end, sim.rollback_at))],
        "distractors": ["JVM GC pause WARN (ilgisiz)", "TLS sertifika süresi uyarısı", "token süresi doldu 401", "OCR düşük güven",
                        "sensor feed stale (tek park)", "03:00 cache refresh"],
        "pii_in_logs": ["vehicle.plate", "telefon (SMS receipt)", "TCKN+e-posta (SubscriptionService debug)", "client.address (IP)"],
        "expected_reasoning": "İki olay zamansal olarak çakışır; ödeme hataları park-service havuzundan değil banka geçidinden gelir. "
                              "Doğru çözüm: A ve B ayrı olaylar, A için rollback, B için dış bağımlılık takibi.",
    }


# --------------------------------------------------------------------------- main
def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--date", default="2026-12-11", help="Simüle edilen gün (Europe/Istanbul)")
    ap.add_argument("--seed", type=int, default=42)
    ap.add_argument("--peak-rps", type=float, default=0.5, help="Saatlik profilin zirvesindeki ortalama istek/sn")
    ap.add_argument("--deploy-at", default="14:32", help="Senaryo A: v2.14.0 deployment")
    ap.add_argument("--rollback-at", default="16:05", help="Senaryo A: rollback")
    ap.add_argument("--gw-start", default="15:40", help="Senaryo B: banka geçidi bozulma başlangıcı")
    ap.add_argument("--gw-end", default="16:20", help="Senaryo B: bitiş")
    ap.add_argument("--leak-p", type=float, default=0.35, help="Sızıntı olasılığı (peak-rps'e göre otomatik ölçeklenir)")
    ap.add_argument("--out", default=os.path.join(HERE, "out"))
    ap.add_argument("--no-scenarios", action="store_true", help="Yalnızca normal gün (baseline)")
    ap.add_argument("--profile", choices=["traffic", "model"], default="traffic",
                    help="Saatlik yük profili: traffic=gerçek İBB trafik indeksi (varsayılan), model=eski elle modellenmiş eğri")
    ap.add_argument("--demo", action="store_true",
                    help="Kompakt demo çıktısı: yalnızca anomali penceresi, tekrarlar şablona indirilir (yerel LLM için). "
                         "<ad>.demo.jsonl + <ad>.demo.log yazar")
    add_runtime_args(ap)
    args = ap.parse_args()
    cfg = runtime_setup(args, ("deploy_at", "rollback_at", "gw_start", "gw_end"))
    if args.follow:
        return run_follow(args, "ispark", make_sim_factory(Sim, args), cfg)

    sim = Sim(args)
    recs = sim.run()
    recs.sort(key=lambda x: x["ts"])
    os.makedirs(args.out, exist_ok=True)
    if args.demo:
        m = timedelta(minutes=1)
        win = ([(sim.day + timedelta(hours=12), sim.day + timedelta(hours=12, minutes=30))] if args.no_scenarios else
               [(min(sim.deploy_at, sim.gw_start) - 10 * m, max(sim.rollback_at, sim.gw_end) + 5 * m)])
        red = write_demo(recs, win, args.out, f"ispark_{args.date}")
        lp = os.path.join(args.out, f"ispark_{args.date}.labels.json")
        with open(lp, "w", encoding="utf-8") as fh:
            json.dump(golden_labels(sim), fh, ensure_ascii=False, indent=2)
        print(f"demo: {len(recs)} log -> {len(red)} satır ({win[0][0]:%H:%M}-{win[-1][1]:%H:%M}) -> {args.out}")
        return 0

    def write_file(rs):
        p = os.path.join(args.out, f"ispark_{args.date}.jsonl")
        with open(p, "w", encoding="utf-8") as f:
            f.writelines(json.dumps(to_otel(rec), ensure_ascii=False) + "\n" for rec in rs)
        return p

    finish_output(args, recs, sim.day, write_file, cfg)
    lp = os.path.join(args.out, f"ispark_{args.date}.labels.json")
    with open(lp, "w", encoding="utf-8") as fh:
        json.dump(golden_labels(sim), fh, ensure_ascii=False, indent=2)
    print(f"etiketler -> {lp}")
    print("özet:", dict(sim.stats))
    return 0


if __name__ == "__main__":
    sys.exit(main())
