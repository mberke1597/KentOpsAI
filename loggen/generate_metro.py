#!/usr/bin/env python3
"""
Metro İstanbul (mobil API ve arkasındaki dijital servisler) için sentetik ama gerçekçi log üretici (KentOps AI, 3. script).

Simüle edilen şey raylı sistemin kendisi değil, onun dijital katmanıdır: `MetroMobile/V2` API'sinin arkasındaki servisler.
- Gerçek veri (data/, anlık görüntü 2026-12-12; script ağa çıkmaz): 18 hat (GetLines), 248 istasyon (GetStations),
  gerçek arıza/aksama mesajları (GetServiceStatuses), ekipman sayıları (GetFaultyEquipments), bilet fiyatları (GetTicketPrice),
  saatlik yük profili (İBB trafik indeksi).
- Senaryolar:
    F) metro-timetable-service v3.4.0 deployment'ı: yeni sorgu için gereken indeks migration'ı sessizce atlandı (lock timeout);
       Seq Scan yüzünden sabah zirvesinde paylaşılan Postgres doygunluğa gelir; GetTimeTable yavaşlar/504, GetServiceStatuses da yavaşlar.
       Rollback ile düzelir (kalıcı çözüm: indeks).
    G) akşam zirvesinde gerçek bir hat arızası (M7) duyurulur: meşru trafik artışı (kullanıcılar durumu yeniler) + her durum güncellemesinde
       önbellek geçersizleşir ve cache stampede olur; durum servisinin Npgsql havuzu tükenir (503/504). Hatalı deployment YOK,
       yük sebebi iş olayıdır. Push servisi FCM 429 alır (ilgili ama kök neden değil).
    Gürültü) rate limit, 404 geçersiz istasyon, FCM 503, TLS uyarısı, yavaş rapor sorgusu, ekipman/durum senkronları.
- Tamamen deterministiktir (--seed). Servis topolojisi, sınıf adları ve hata biçimleri KURGUDUR; Metro İstanbul'un gerçek
  iç sistemlerini yansıttığı iddia edilmez. IP ve cihaz token'ları rastgele üretilmiştir.

Kullanım:
    python generate_metro.py --date 2026-12-11 --out out/
    python generate_metro.py --demo --out out/demo/          # yerel LLM için kompakt çıktı
    python generate_metro.py --no-scenarios --out out/baseline/
    python generate_metro.py --sink otlp --otlp-endpoint http://localhost:4318
"""
import argparse
import json
import math
import os
import sys
from collections import defaultdict
from datetime import datetime, timedelta

from common import (
    HERE,
    TZ,
    Rng,
    Sink,
    build_profile,
    client_ip,
    lerp_profile,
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

SVC = "metro-"
API = "/api/MetroMobile/V2/"
STATUS_TTL_S = 30           # Redis durum önbelleği TTL
STAMPEDE_WINDOW_S = 8       # önbellek geçersizleşince yeniden dolana kadar geçen süre (single-flight yok)
STATUS_POOL_MAX = 20        # status-service Npgsql havuzu


SCENARIOS = (
    {"id": "F", "title": "timetable-service v3.4.0, eksik indeks (deploy + rollback)", "params": {"duration_min": 30}},
    {"id": "G", "title": "M7 hat arızası: talep artışı + cache stampede", "params": {"duration_min": 20}},
)


def load(name):
    with open(os.path.join(HERE, "data", name), encoding="utf-8") as fh:
        return json.load(fh)


class Sim:
    ROUTES = (("GetTimeTable", .34, "tt"), ("GetServiceStatuses", .24, "status"), ("GetAnnouncements/TR", .10, "status"),
              ("GetStationById", .14, "static"), ("GetLines", .08, "static"), ("GetFaultyEquipments", .06, "equip"),
              ("GetTicketPrice/TR", .04, "static"))

    def __init__(self, a):
        self.a = a
        self.r = Rng(a.seed)
        self.sink = Sink()
        d = datetime.strptime(a.date, "%Y-%m-%d").replace(tzinfo=TZ)
        self.day = d
        self.profile = build_profile(a.profile, d.weekday())
        t = lambda hm: d + timedelta(hours=int(hm[:2]), minutes=int(hm[3:]))
        self.f_deploy, self.f_rb = t(a.f_deploy_at), t(a.f_rollback_at)
        self.g_start = t(a.g_start)
        self.g_on = (not a.no_scenarios) and a.g_minutes > 0
        self.g_end = self.g_start + timedelta(minutes=a.g_minutes)
        self.f_on = self.f_deploy < self.f_rb

        self.lines = load("metro_lines.json")["lines"]
        self.stations = load("metro_stations.json")["stations"]
        self.snap = load("metro_snapshot.json")
        self.line_by_name = {l["name"]: l for l in self.lines}
        self.rail = [l for l in self.lines if l["name"] not in ("TF1", "TF2")]
        mk = lambda svc, n, h: [f"{SVC}{svc}-{h}-{self.r.hexid(5)}" for _ in range(n)]
        self.pods = {"mobile-api": mk("mobile-api", 3, "7d6b9c5f8"), "status-service": mk("status-service", 2, "6c8d7f9b5"),
                     "push-service": mk("push-service", 2, "5f7c9d8b6")}
        self.tt_old, self.tt_new, self.tt_rb = (mk("timetable-service", 2, "6b9d8c7f5"), mk("timetable-service", 2, "7f5c8d9b6"),
                                                mk("timetable-service", 2, "6b9d8c7f5"))
        # dakikalık zaman çizelgesi çağrı sayacı (Postgres yük göstergesi)
        self.tt_per_min = defaultdict(int)
        # durum önbelleği: durum güncelleme anları (stampede pencereleri)
        self.updates = self.build_updates()
        self.window_misses = defaultdict(int)
        self.minute_counts = defaultdict(lambda: defaultdict(int))
        self.stats = defaultdict(int)
        self.cur = None
        self.slow_logged = 0
        self.lazy = bool(getattr(a, "follow", False))      # follow: rollback olayları zamanı gelince üretilir
        self.rollback_pending = False

    # ------------------------------------------------------------------ zaman/durum yardımcıları
    def res(self, svc, pod=None, ver=None):
        versions = {"mobile-api": "4.9.1", "status-service": "2.3.0", "timetable-service": ver or "3.3.2", "push-service": "1.12.4",
                    "postgres": "15.6", "redis": "7.2.4", "cicd": "1.0", "equipment-sync": "1.4.0"}
        langs = {"push-service": "nodejs", "postgres": "postgresql", "redis": "c", "cicd": "argo"}
        pod = pod or f"{SVC}{svc}-0"
        return {"service.name": SVC + svc, "service.namespace": "metro-digital", "service.version": versions[svc],
                "service.instance.id": pod, "k8s.pod.name": pod, "k8s.namespace.name": "metro-digital-prod",
                "k8s.cluster.name": "ibb-prod-ist-1", "deployment.environment": "production",
                "telemetry.sdk.language": langs.get(svc, "dotnet"), "host.name": f"node-{pod.split('-')[-1][:3]}"}

    def emit(self, t, svc, sev, body, res, trace=None, span=None, **attrs):
        self.sink.emit(t, SVC + svc, sev, body, res, trace, span, **attrs)

    def tt_pods(self, t):
        out = []
        for i in range(2):
            rd = timedelta(seconds=30 * (i + 1) + 45)
            if t < self.f_deploy + rd:
                out.append((self.tt_old[i], "3.3.2"))
            elif t < self.f_rb + rd:
                out.append((self.tt_new[i], "3.4.0"))
            else:
                out.append((self.tt_rb[i], "3.3.2"))
        return out

    def stress(self, t):
        """0 = normal; >0 = Postgres doygunluğu. Yalnızca v3.4.0 pod'ları indekssiz sorgu çalıştırırken, önceki dakikanın çağrı yoğunluğuna bağlı."""
        if not self.f_on or not any(v == "3.4.0" for _, v in self.tt_pods(t)):
            return 0.0
        prev = (t - timedelta(minutes=1)).replace(second=0, microsecond=0)
        cur = t.replace(second=0, microsecond=0)
        return min(3.5, max(self.tt_per_min[prev], self.tt_per_min[cur]) / 3.0)

    def surge(self, t):
        """Senaryo G: trafik çarpanı (hızlı yükselme, doğrusal sönümlenme)."""
        if not (self.g_on and self.g_start <= t < self.g_end):
            return 1.0
        x = (t - self.g_start).total_seconds() / (self.g_end - self.g_start).total_seconds()
        return 1.0 + self.a.surge_mult * min(1.0, x / 0.07) * (1 - x) ** 0.7

    def build_updates(self):
        """Durum güncelleme anları (her biri önbelleği geçersiz kılar): gün boyu seyrek + G senaryosunda sık (hat durumu oynuyor)."""
        r = Rng(self.a.seed + 101)
        ups = []
        t = self.day + timedelta(minutes=r.randint(10, 40))
        while t < self.day + timedelta(days=1):
            ups.append((t, r.choice(["M1A", "M2", "M4", "M5", "M8", "T1", "T4"]), "routine"))
            t += timedelta(minutes=r.randint(25, 75))
        if self.g_on:
            ups.append((self.g_start, "M7", "outage"))
            t = self.g_start + timedelta(seconds=r.randint(40, 80))
            while t < self.g_end - timedelta(minutes=4):
                ups.append((t, "M7", "flap"))
                t += timedelta(seconds=r.randint(45, 90))
        return sorted(ups)

    def window_index(self, t):
        """t bir stampede penceresindeyse güncelleme indeksi (cache boş), değilse None."""
        for i, (u, _, _) in enumerate(self.updates):
            if u <= t < u + timedelta(seconds=STAMPEDE_WINDOW_S):
                return i
            if u > t:
                break
        return None

    # ------------------------------------------------------------------ ana döngü
    def run(self):
        for _ in self.run_iter():
            pass
        self.cur = None
        return self.sink.recs

    def run_iter(self):
        """Simülasyonu dakika dakika üretir; her dakika sonunda o dakikanın başlangıcını yield eder (dosya modu hepsini tüketir)."""
        r, a = self.r, self.a
        self.cur = self.day
        if self.f_on:
            self.emit_deploy_events()
        for u, line, kind in self.updates:
            self.status_update(u, line, kind)
        if self.g_on:
            self.push_broadcast()
        t, end = self.day, self.day + timedelta(days=1)
        while t < end:
            self.cur = t
            lam = a.peak_rps * lerp_profile(self.profile, t) * 60 * self.surge(t) * r.uniform(0.85, 1.15)
            for off in sorted(r.random() * 60 for _ in range(r.poisson(lam))):
                self.request(t + timedelta(seconds=off))
            self.periodic(t)
            self.background(t)
            self.scenario_tick(t)
            yield t
            t += timedelta(minutes=1)

    # ------------------------------------------------------------------ gerçek zamanlı senaryo kontrolü (--follow)
    def scenarios(self):
        return [dict(x) for x in SCENARIOS]

    def scenario_tick(self, t):
        if self.rollback_pending and t >= self.f_rb - timedelta(minutes=2):
            self.emit_rollback_events()
            self.rollback_pending = False

    def start_scenario(self, sid, cursor, duration_min=None):
        """Dönen: {start, end, params}. F: v3.4.0 yayınlanır, rollback süre sonunda. G: M7 arızası, talep artışı."""
        self.cur = cursor
        if sid == "F":
            dur = float(duration_min or 30)
            self.f_deploy = cursor + timedelta(minutes=5)
            self.f_rb = self.f_deploy + timedelta(minutes=dur)
            self.f_on = True
            self.emit_deploy_start()
            self.rollback_pending = True
            return {"start": self.f_deploy, "end": self.f_rb, "params": {"duration_min": dur}}
        if sid == "G":
            dur = float(duration_min or 20)
            self.g_start, self.g_end = cursor + timedelta(seconds=10), cursor + timedelta(seconds=10, minutes=dur)
            self.g_on = True
            r = Rng(self.a.seed + 101 + int(cursor.timestamp()) % 997)
            ups = [(self.g_start, "M7", "outage")]
            t = self.g_start + timedelta(seconds=r.randint(40, 80))
            while t < self.g_end - timedelta(minutes=4):
                ups.append((t, "M7", "flap"))
                t += timedelta(seconds=r.randint(45, 90))
            self.updates = sorted(self.updates + ups)
            for u, line, kind in ups:
                self.status_update(u, line, kind)
            self.push_broadcast()
            return {"start": self.g_start, "end": self.g_end, "params": {"duration_min": dur}}
        raise ValueError(sid)

    def stop_scenario(self, sid, cursor):
        """F: erken rollback. G: talep artışı biter (zamanlanmış ops-feed/bildirim olayları akışta kalır)."""
        self.cur = cursor
        if sid == "F":
            self.f_rb = max(cursor + timedelta(minutes=2), self.f_deploy + timedelta(minutes=1))
            return {"end": self.f_rb}
        self.g_end = max(cursor + timedelta(minutes=1), self.g_start + timedelta(minutes=1))
        return {"end": self.g_end}

    def scenario_labels(self, sid):
        """Bu çalıştırmanın altın etiketi (gerçek zamanlarla). Log akışına GİRMEZ."""
        return next(i for i in golden_labels(self)["incidents"] if i["id"] == "INC-" + sid)

    # ------------------------------------------------------------------ senaryo F: deployment
    def emit_deploy_events(self):
        """Dosya modu / zamanlanmış senaryo: deployment ve rollback olayları birlikte (Rng sırası değişmez)."""
        self.emit_deploy_start()
        self.emit_rollback_events()

    def emit_deploy_start(self):
        r = self.r
        d = self.f_deploy
        cicd = self.res("cicd")
        self.emit(d - timedelta(minutes=5), "cicd", "INFO",
                  "Pipeline metro-timetable-service#1031 succeeded: image registry.ibb.local/metro/timetable-service:3.4.0 pushed", cicd,
                  **{"deployment.id": "dep-1031", "git.commit": "e82b41f",
                     "git.subject": "timetable: replace materialized lookup with direct query on timetable_entries (needs V42 index)",
                     "git.author_team": "metro-digital"})
        self.emit(d - timedelta(minutes=3), "cicd", "WARN",
                  "db-migrate: V42__timetable_station_direction_idx.sql skipped: ERROR: canceling statement due to lock timeout (lock_timeout=3s); continuing (allow_skip=true)",
                  cicd, **{"deployment.id": "dep-1031", "log.logger": "flyway", "error.type": "LockTimeout"})
        self.emit(d, "cicd", "INFO", "Rolling update started: deployment/metro-timetable-service 3.3.2 -> 3.4.0 (maxUnavailable=1, replicas=2)", cicd,
                  **{"deployment.id": "dep-1031"})
        for i in range(2):
            self.emit(d + timedelta(seconds=30 * (i + 1) + r.random() * 5), "timetable-service", "INFO",
                      "Application started. Hosting environment: Production. Version 3.4.0 (timetable query mode: direct)",
                      self.res("timetable-service", self.tt_new[i], "3.4.0"), **{"deployment.id": "dep-1031", "log.logger": "Program"})
        self.emit(d + timedelta(minutes=2, seconds=5), "cicd", "INFO", "Rollout complete: deployment/metro-timetable-service 2/2 replicas ready (3.4.0)", cicd,
                  **{"deployment.id": "dep-1031"})

    def emit_rollback_events(self):
        r = self.r
        rb = self.f_rb
        cicd = self.res("cicd")
        self.emit(rb - timedelta(minutes=2), "cicd", "WARN", "Manual rollback requested by oncall (reason: GetTimeTable latency/504, postgres CPU saturated)", cicd,
                  **{"deployment.id": "dep-1032", "actor": "oncall-metro-digital"})
        self.emit(rb, "cicd", "INFO", "Rolling update started: deployment/metro-timetable-service 3.4.0 -> 3.3.2 (rollback of dep-1031)", cicd,
                  **{"deployment.id": "dep-1032"})
        for i in range(2):
            self.emit(rb + timedelta(seconds=30 * (i + 1) + r.random() * 5), "timetable-service", "INFO",
                      "Application started. Hosting environment: Production. Version 3.3.2 (timetable query mode: materialized)",
                      self.res("timetable-service", self.tt_rb[i], "3.3.2"), **{"deployment.id": "dep-1032", "log.logger": "Program"})

    # ------------------------------------------------------------------ durum güncellemesi / push (senaryo G + rutin)
    def status_update(self, t, line, kind):
        sres = self.res("status-service", self.pods["status-service"][0])
        if kind == "outage":
            real = next(s for s in self.snap["service_statuses"] if s["line"] == "M7")
            self.emit(t - timedelta(seconds=6), "status-service", "WARN",
                      f"ops-feed event received line=M7 status=FAULT description=\"{real['description']}\"", sres,
                      **{"log.logger": "OpsFeed", "peer.service": "ops-center-gateway", "metro.line": "M7", "metro.status": "FAULT"})
        elif kind == "flap":
            self.emit(t - timedelta(seconds=5), "status-service", "INFO",
                      "ops-feed event received line=M7 status=FAULT description updated (shuttle service segment changed)", sres,
                      **{"log.logger": "OpsFeed", "peer.service": "ops-center-gateway", "metro.line": "M7"})
        else:
            self.emit(t - timedelta(seconds=5), "status-service", "INFO",
                      f"ops-feed event received line={line} status=OK headway normalized", sres,
                      **{"log.logger": "OpsFeed", "peer.service": "ops-center-gateway", "metro.line": line})
        self.emit(t, "status-service", "INFO", f"status cache invalidated reason=line_status_changed line={line} keys=2", sres,
                  **{"log.logger": "StatusCache", "db.system": "redis", "metro.line": line})

    def push_broadcast(self):
        r = self.r
        t0 = self.g_start + timedelta(seconds=4)
        pres = self.res("push-service", self.pods["push-service"][0])
        n = 182340
        self.emit(t0, "push-service", "INFO", f"broadcast started topic=line-M7 recipients={n} batches={math.ceil(n / 500)} template=line_fault", pres,
                  **{"log.logger": "broadcast", "peer.service": "fcm", "metro.line": "M7"})
        done = 0
        for i, off in enumerate(range(20, 640, 28)):
            ts = t0 + timedelta(seconds=off + r.random() * 8)
            done += r.randint(11000, 16000)
            if i >= 3 and r.random() < 0.75:
                self.emit(ts, "push-service", "WARN",
                          f"FCM responded 429 RESOURCE_EXHAUSTED: quota exceeded for project (retry after {r.choice([20, 30, 45])}s) batch={i * 25 + r.randint(1, 24)}",
                          pres, **{"log.logger": "broadcast", "peer.service": "fcm", "error.type": "FcmQuotaExceeded", "http.response.status_code": 429})
            else:
                self.emit(ts, "push-service", "INFO", f"broadcast progress sent={min(done, n)}/{n}", pres, **{"log.logger": "broadcast", "peer.service": "fcm"})
        self.emit(t0 + timedelta(minutes=11, seconds=42), "push-service", "ERROR",
                  "broadcast completed with failures delivered=179120 failed=3220 (quota retries exhausted) duration=11m42s topic=line-M7", pres,
                  **{"log.logger": "broadcast", "error.type": "FcmQuotaExceeded", "peer.service": "fcm"})

    # ------------------------------------------------------------------ periyodik / gürültü
    def periodic(self, t):
        r = self.r
        # hız izleme: anomali tespiti için kısa "rate watch" satırı
        mc = self.minute_counts.get((t - timedelta(minutes=1)).replace(second=0, microsecond=0))
        if mc is not None:
            tot = sum(mc.values())
            base = self.a.peak_rps * lerp_profile(self.profile, t - timedelta(minutes=1)) * 60
            ratio = tot / max(base, 0.5)
            sev = "WARN" if (ratio >= 3 and tot >= 15) else "INFO"
            st = mc.get("GetServiceStatuses", 0) + mc.get("GetAnnouncements/TR", 0)
            if sev == "WARN" or t.minute % 5 == 0:
                self.emit(t + timedelta(seconds=1), "mobile-api", sev,
                          f"rate watch: requests/min={tot} baseline/min={base:.0f} (x{ratio:.1f}) status+announcements/min={st}", self.res("mobile-api", self.pods["mobile-api"][0]),
                          **{"log.logger": "RateWatch", "metro.requests_per_min": tot, "metro.baseline_per_min": round(base, 1)})
        if t.minute % 5 == 0:
            disrupted = ["T3", "TF1", "TF2"] + (["M7"] if self.g_on and self.g_start <= t < self.g_end + timedelta(hours=1) else [])
            self.emit(t + timedelta(seconds=2), "status-service", "INFO",
                      f"line statuses synced: lines=18 disruptions={len(disrupted)} [{','.join(disrupted)}]", self.res("status-service", self.pods["status-service"][0]),
                      **{"log.logger": "StatusSync", "peer.service": "ops-center-gateway"})
        if t.minute % 15 == 0:
            e = self.snap["equipment"]
            esc, lift = e["escalators"], e["elevators"]
            self.emit(t + timedelta(seconds=3), "status-service", "INFO",
                      f"equipment sync: escalators active={esc['active'] + r.randint(-3, 3)} inactive={esc['inactive'] + r.randint(-2, 2)} "
                      f"elevators active={lift['active'] + r.randint(-2, 2)} inactive={lift['inactive'] + r.randint(-2, 2)} stations_inactive={e['stations']['inactive']}",
                      self.res("status-service", self.pods["status-service"][0]), **{"log.logger": "EquipmentSync"})

    def background(self, t):
        r = self.r
        if r.random() < 0.02:
            self.emit(t + timedelta(seconds=r.randint(0, 59)), "mobile-api", "WARN",
                      f"rate limit exceeded for client {client_ip(r)}: 60 req/min (blocked 30s)", self.res("mobile-api", r.choice(self.pods["mobile-api"])),
                      **{"log.logger": "RateLimiter", "http.response.status_code": 429})
        if r.random() < 0.006:
            self.emit(t + timedelta(seconds=r.randint(0, 59)), "mobile-api", "WARN",
                      "TLS certificate for upstream ops-center-gateway expires in 24 days", self.res("mobile-api", r.choice(self.pods["mobile-api"])),
                      **{"peer.service": "ops-center-gateway"})
        if r.random() < 0.03:
            self.emit(t + timedelta(seconds=r.randint(0, 59)), "push-service", "ERROR",
                      "push notification delivery failed: FCM responded 503 Service Unavailable (will retry in 60s)", self.res("push-service", r.choice(self.pods["push-service"])),
                      **{"log.logger": "notify", "error.type": "FcmUnavailable", "peer.service": "fcm"})
        if r.random() < 0.02:
            self.emit(t + timedelta(seconds=r.randint(0, 59)), "postgres", "WARN",
                      f"duration: {r.randint(1100, 2600)}.{r.randint(100, 999)} ms  statement: SELECT date_trunc('day', created_at), count(*) FROM request_audit GROUP BY 1",
                      self.res("postgres"), **{"db.name": "metro_digital", "db.user": "report_ro"})

    # ------------------------------------------------------------------ istek
    def pick_route(self, t):
        w = [(n, p, k) for n, p, k in self.ROUTES]
        s = self.surge(t)
        if s > 1.5:       # arıza anında kullanıcılar hat durumuna/duyurulara bakar
            w = [(n, p * (6 if k == "status" else 1), k) for n, p, k in w]
        tot = sum(p for _, p, _ in w)
        x, acc = self.r.random() * tot, 0
        for n, p, k in w:
            acc += p
            if x <= acc:
                return n, k
        return w[-1][0], w[-1][2]

    def request(self, t):
        r = self.r
        self.stats["requests"] += 1
        name, kind = self.pick_route(t)
        self.minute_counts[t.replace(second=0, microsecond=0)][name] += 1
        trace, span = r.hexid(32), r.hexid(16)
        ares = self.res("mobile-api", r.choice(self.pods["mobile-api"]))
        st = r.choice(self.stations)
        path = API + name
        q = {}
        if name == "GetTimeTable":
            q = {"stationId": st["id"], "directionId": r.choice([0, 1])}
        elif name == "GetStationById":
            path += f"/{st['line_id']}"
        full = path + ("?" + "&".join(f"{k}={v}" for k, v in q.items()) if q else "")
        # istasyon yok: geçersiz parametre (gürültü)
        if name == "GetTimeTable" and r.random() < 0.01:
            q["stationId"] = r.randint(900, 999)
            full = path + f"?stationId={q['stationId']:d}&directionId={q['directionId']:d}"
            self.emit(t, "mobile-api", "WARN", f"HTTP GET {full} responded 404 in {r.uniform(2, 6):.1f} ms (station not found)", ares, trace, span,
                      **{"http.request.method": "GET", "http.route": API + name, "http.response.status_code": 404, "error.type": "StationNotFound"})
            self.stats["404"] += 1
            return
        client = r.choices(["android", "ios", "web"], [0.5, 0.35, 0.15])[0]
        common = {"http.request.method": "GET", "http.route": API + name, "client.type": client, "app.version": r.choice(["4.9.1", "4.9.1", "4.8.3"])}
        self.emit(t, "mobile-api", "INFO", f"incoming GET {full}", ares, trace, span, **{**common, "client.address": client_ip(r)})
        ctx = {"t": t, "trace": trace, "span": span, "ares": ares, "common": common, "full": full, "name": name, "st": st, "q": q}
        getattr(self, "route_" + kind)(ctx)

    def done(self, t, ctx, status, dur_ms, err=None, **extra):
        sev = "INFO" if status < 400 else ("WARN" if status < 500 else "ERROR")
        attrs = {**ctx["common"], "http.response.status_code": status, "duration_ms": int(dur_ms), **extra}
        if err:
            attrs["error.type"] = err
        self.emit(t, "mobile-api", sev, f"HTTP GET {ctx['full']} responded {status} in {dur_ms:.1f} ms", ctx["ares"], ctx["trace"], ctx["span"], **attrs)
        self.stats[str(status)] += 1

    def route_static(self, ctx):
        d = self.r.lognorm(3.5, 0.4)
        self.done(ctx["t"] + timedelta(milliseconds=d + 1), ctx, 200, d + 1.5)

    def route_equip(self, ctx):
        r, t = self.r, ctx["t"]
        s = self.stress(t)
        sp = r.hexid(16)
        d = r.lognorm(14 * (1 + 0.8 * s), 0.4)
        self.emit(t + timedelta(milliseconds=d), "status-service", "DEBUG", f"equipment status loaded in {int(d)}ms",
                  self.res("status-service", r.choice(self.pods["status-service"])), ctx["trace"], sp,
                  **{"log.logger": "EquipmentController", "db.system": "postgresql", "duration_ms": int(d)})
        self.done(t + timedelta(milliseconds=d + 6), ctx, 200, d + 9)

    # ---- durum/duyuru: Redis önbelleği + stampede (senaryo G)
    def route_status(self, ctx):
        r, t, tr = self.r, ctx["t"], ctx["trace"]
        wi = self.window_index(t)
        sres = self.res("status-service", r.choice(self.pods["status-service"]))
        sp = r.hexid(16)
        s = self.stress(t)
        key = "metro:statuses:v1" if ctx["name"] == "GetServiceStatuses" else "metro:announcements:tr"
        miss = wi is not None or r.random() < 0.04
        if not miss:
            d = r.lognorm(2.2, 0.35)
            self.emit(t + timedelta(milliseconds=1), "mobile-api", "DEBUG", f"redis GET {key} hit", ctx["ares"], tr, ctx["span"],
                      **{"log.logger": "StatusCache", "cache.hit": True, "db.system": "redis"})
            self.done(t + timedelta(milliseconds=d + 3), ctx, 200, d + 4)
            return
        self.emit(t + timedelta(milliseconds=1), "mobile-api", "DEBUG", f"redis GET {key} miss, calling status-service", ctx["ares"], tr, ctx["span"],
                  **{"log.logger": "StatusCache", "cache.hit": False, "db.system": "redis", "peer.service": SVC + "status-service"})
        n = 0
        if wi is not None:
            self.window_misses[wi] += 1
            n = self.window_misses[wi]
        exhausted = n > STATUS_POOL_MAX
        if exhausted:
            self.emit(t + timedelta(milliseconds=5000), "status-service", "ERROR",
                      f"Npgsql.NpgsqlException: The connection pool has been exhausted. Either raise 'Max Pool Size' (currently {STATUS_POOL_MAX}) "
                      "or 'Timeout' (currently 5 seconds) in the connection string.", sres, tr, sp,
                      **{"log.logger": "StatusRepository", "error.type": "NpgsqlException", "db.system": "postgresql",
                         "db.pool.active": STATUS_POOL_MAX, "db.pool.max": STATUS_POOL_MAX, "http.response.status_code": 503})
            self.emit(t + timedelta(milliseconds=4000), "mobile-api", "ERROR",
                      "System.Threading.Tasks.TaskCanceledException: The request was canceled due to the configured HttpClient.Timeout of 4 seconds elapsing "
                      f"(upstream {SVC}status-service)", ctx["ares"], tr, ctx["span"],
                      **{**ctx["common"], "log.logger": "StatusClient", "error.type": "TaskCanceledException", "peer.service": SVC + "status-service"})
            self.done(t + timedelta(milliseconds=4004), ctx, 504, 4004, "UpstreamTimeout")
            self.stats["status_exhausted"] += 1
            return
        d = r.lognorm(18 * (1 + 0.8 * s) * (1 + n / 6.0), 0.35)
        self.emit(t + timedelta(milliseconds=d), "status-service", "DEBUG",
                  f"statuses loaded from postgres in {int(d)}ms (pool active={min(STATUS_POOL_MAX, n)}/{STATUS_POOL_MAX})", sres, tr, sp,
                  **{"log.logger": "StatusRepository", "db.system": "postgresql", "duration_ms": int(d),
                     "db.pool.active": min(STATUS_POOL_MAX, n), "db.pool.max": STATUS_POOL_MAX})
        self.done(t + timedelta(milliseconds=d + 8), ctx, 200, d + 12)

    # ---- zaman çizelgesi (senaryo F)
    def route_tt(self, ctx):
        r, t, tr = self.r, ctx["t"], ctx["trace"]
        self.tt_per_min[t.replace(second=0, microsecond=0)] += 1
        pod, ver = r.choice(self.tt_pods(t))
        tres = self.res("timetable-service", pod, ver)
        sp = r.hexid(16)
        sid, did = ctx["st"]["id"], ctx["q"].get("directionId", 0)
        s = self.stress(t)
        buggy = ver == "3.4.0"
        d = r.lognorm(260 * (1 + 3.5 * s), 0.45) if buggy else r.lognorm(18, 0.4)
        sql = (f"Executed DbCommand ({int(d):,}ms) [Parameters=[@__stationId_0='{sid}', @__dir_1='{did}'], CommandType='Text', CommandTimeout='30'] "
               "SELECT t.departure_time, t.line_id, t.destination FROM timetable_entries AS t WHERE t.station_id = @__stationId_0 "
               "AND t.direction_id = @__dir_1 AND t.departure_time >= now()::time ORDER BY t.departure_time LIMIT 20")
        self.emit(t + timedelta(milliseconds=3), "timetable-service", "DEBUG" if d < 1000 else "WARN", sql if d < 5000 else sql.replace("Executed", "Failed"), tres, tr, sp,
                  **{"log.logger": "Microsoft.EntityFrameworkCore.Database.Command", "db.system": "postgresql", "duration_ms": int(d), "timetable.mode": "direct" if buggy else "materialized"})
        if buggy and d >= 1000:
            self.emit(t + timedelta(milliseconds=min(d, 5000)), "postgres", "WARN",
                      f"duration: {d:.3f} ms  statement: SELECT t.departure_time, t.line_id, t.destination FROM timetable_entries AS t WHERE t.station_id = {sid} "
                      f"AND t.direction_id = {did} AND t.departure_time >= now()::time ORDER BY t.departure_time LIMIT 20",
                      self.res("postgres"), **{"db.name": "metro_digital", "db.user": "timetable_svc"})
            if r.random() < 0.05:
                self.emit(t + timedelta(milliseconds=min(d, 5000) + 1), "postgres", "WARN",
                          f"duration: {d:.3f} ms  plan:\n Limit  (cost=48211.37..48211.42 rows=20 width=24) (actual time={d - 5:.3f}..{d - 4.9:.3f} rows=20 loops=1)\n"
                          "   ->  Sort  (cost=48211.37..48217.10 rows=2291 width=24)\n         ->  Seq Scan on timetable_entries t  (cost=0.00..48126.52 rows=2291 width=24)\n"
                          "               Filter: ((station_id = ...) AND (direction_id = ...))\n               Rows Removed by Filter: 2087311",
                          self.res("postgres"), **{"db.name": "metro_digital", "log.logger": "auto_explain"})
        if d > 5000:      # timetable-service -> mobile-api istemci zaman aşımı 5 sn
            self.emit(t + timedelta(milliseconds=5000), "timetable-service", "ERROR", f"timetable query timed out after 5000ms station_id={sid}", tres, tr, sp,
                      **{"log.logger": "TimetableController", "error.type": "TimeoutException", "http.response.status_code": 504})
            self.emit(t + timedelta(milliseconds=5004), "mobile-api", "WARN", f"upstream {SVC}timetable-service returned 504", ctx["ares"], tr, ctx["span"],
                      **{**ctx["common"], "peer.service": SVC + "timetable-service", "http.response.status_code": 504})
            self.done(t + timedelta(milliseconds=5008), ctx, 504, 5008, "UpstreamTimeout")
            self.stats["tt_504"] += 1
            return
        self.emit(t + timedelta(milliseconds=d + 2), "timetable-service", "INFO", f"timetable served station_id={sid} direction={did} rows=20 in {int(d)}ms", tres, tr, sp,
                  **{"log.logger": "TimetableController", "duration_ms": int(d), "http.response.status_code": 200})
        self.done(t + timedelta(milliseconds=d + 10), ctx, 200, d + 13)


# --------------------------------------------------------------------------- etiketler
def golden_labels(sim):
    f = lambda d: d.isoformat()
    inc = []
    if sim.f_on:
        inc.append({"id": "INC-F", "root_cause": "metro-timetable-service v3.4.0 (deployment dep-1031) timetable_entries üzerinde doğrudan sorgu çalıştırıyor; gereken indeks migration'ı "
                                                 "(V42) lock timeout ile sessizce atlandı. Seq Scan, sabah zirvesinde paylaşılan Postgres'i doyuruyor.",
                    "root_cause_type": "missing_index_after_deployment",
                    "started": f(sim.f_deploy), "mitigated": f(sim.f_rb), "permanent_fix": "V42 indeksini CONCURRENTLY oluşturmak, sonra 3.4.0'ı yeniden yayınlamak",
                    "affected": ["metro-timetable-service", "metro-postgres", "metro-mobile-api", "metro-status-service (yalnızca ortak DB nedeniyle yavaşlama)"],
                    "affected_routes": ["GetTimeTable (504/yavaş)", "GetServiceStatuses (hafif yavaşlama, önbellek miss'lerinde)"],
                    "evidence": ["db-migrate: V42 ... skipped: lock timeout", "git.subject: direct query ... (needs V42 index)", "postgres: duration > 1000ms statement ... timetable_entries (yalnızca 3.4.0)",
                                 "auto_explain: Seq Scan on timetable_entries, Rows Removed by Filter: 2087311", "timetable.mode=direct yalnızca 3.4.0",
                                 "yavaşlama trafik arttıkça büyür; rollback sonrası biter"],
                    "not_affected": ["GetStationById", "GetLines", "GetTicketPrice", "push-service"]})
    if sim.g_on:
        inc.append({"id": "INC-G", "root_cause": "Gerçek bir hat arızası (M7) duyurusu meşru trafik artışı yarattı; her durum güncellemesinde önbellek geçersizleşip "
                                                 "cache stampede oluşuyor (single-flight yok), metro-status-service Npgsql havuzu (max 20) tükeniyor. Deployment yok.",
                    "root_cause_type": "demand_surge_cache_stampede",
                    "business_trigger": "M7 arıza duyurusu (ops-feed event)", "started": f(sim.g_start), "mitigated": f(sim.g_end),
                    "affected": ["metro-status-service", "metro-mobile-api"],
                    "affected_routes": ["GetServiceStatuses (503/504)", "GetAnnouncements/TR (503/504)"],
                    "related_not_root": ["metro-push-service: FCM 429 (toplu bildirim kotası), yalnızca ilgili belirti"],
                    "evidence": ["ops-feed event received line=M7 status=FAULT", "rate watch: requests/min x5-x10 baseline", "status cache invalidated (sık tekrar)",
                                 "Npgsql: The connection pool has been exhausted (max 20)", "upstream timeout 4s (mobile-api) / 5s (pool) uyumsuzluğu",
                                 "aynı pencerede deployment yok", "FCM 429 RESOURCE_EXHAUSTED"],
                    "not_affected": ["GetTimeTable", "metro-timetable-service", "GetStationById/GetLines"]})
    return {
        "app": "metro-istanbul-dijital", "date": sim.a.date, "seed": sim.a.seed, "load_profile": sim.a.profile,
        "real_data": ["data/metro_lines.json (GetLines, 18 hat)", "data/metro_stations.json (GetStations, 248 istasyon)",
                      "data/metro_snapshot.json (GetServiceStatuses arıza metinleri, GetFaultyEquipments sayıları, GetTicketPrice)",
                      "data/traffic_index_hourly.json (saatlik yük şekli)"],
        "note": "Altın etiket: AI analizinin doğruluğunu ölçmek için. Modele verilmez.",
        "incidents": inc, "overlap_window": None,
        "distractors": ["rate limit 429 (tek istemci)", "404 geçersiz istasyon", "FCM 503 (tek tek)", "TLS sertifika uyarısı", "yavaş rapor sorgusu (postgres)",
                        "ekipman/durum senkronları", "T3/TF1/TF2 gerçek süregelen aksamalar (G ile ilgisiz)"],
        "pii_in_logs": ["client.address (IP)"],
        "expected_reasoning": "F ve G zamansal olarak çakışmaz. F: deployment sonrası, tek servis (timetable) ve yalnızca 3.4.0 sürümünde yavaş sorgu; indeks migration'ı atlandı; "
                              "çözüm rollback + indeks. G: deployment yok, trafik artışı gerçek bir hat arızasından, önbellek geçersizleşmesi + havuz tükenmesi; "
                              "çözüm single-flight/stale-while-revalidate ve havuz/ölçek ayarı, kod geri alma değil. FCM 429 kök neden değildir.",
    }


# --------------------------------------------------------------------------- main
def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--date", default="2026-12-11", help="Simüle edilen gün (Europe/Istanbul)")
    ap.add_argument("--seed", type=int, default=11)
    ap.add_argument("--peak-rps", type=float, default=0.5, help="Saatlik profilin zirvesindeki ortalama istek/sn (mobile-api)")
    ap.add_argument("--f-deploy-at", default="07:40", help="Senaryo F: timetable-service v3.4.0 deployment")
    ap.add_argument("--f-rollback-at", default="09:10", help="Senaryo F: rollback")
    ap.add_argument("--g-start", default="18:05", help="Senaryo G: M7 arıza duyurusu / trafik artışı başlangıcı")
    ap.add_argument("--g-minutes", type=int, default=30, help="Senaryo G süresi (dk); 0 = kapalı")
    ap.add_argument("--surge-mult", type=float, default=9.0, help="Senaryo G tepe trafik çarpanı (ek)")
    ap.add_argument("--out", default=os.path.join(HERE, "out"))
    ap.add_argument("--no-scenarios", action="store_true", help="Yalnızca normal gün (baseline)")
    ap.add_argument("--profile", choices=["traffic", "model"], default="traffic")
    ap.add_argument("--demo", action="store_true",
                    help="Kompakt demo çıktısı: yalnızca anomali pencereleri, tekrarlar şablona indirilir (yerel LLM için). <ad>.demo.jsonl + <ad>.demo.log")
    add_runtime_args(ap)
    args = ap.parse_args()
    cfg = runtime_setup(args, ("f_deploy_at", "f_rollback_at"))
    if args.follow:
        return run_follow(args, "metro", make_sim_factory(Sim, args), cfg)

    sim = Sim(args)
    recs = sim.run()
    recs.sort(key=lambda x: x["ts"])
    os.makedirs(args.out, exist_ok=True)
    stem = f"metro_{args.date}"
    lp = os.path.join(args.out, stem + ".labels.json")
    if args.demo:
        m = timedelta(minutes=1)
        if args.no_scenarios:
            win = [(sim.day + timedelta(hours=12), sim.day + timedelta(hours=12, minutes=30))]
        else:
            win = [(sim.f_deploy - 10 * m, sim.f_rb + 10 * m), (sim.g_start - 10 * m, sim.g_end + 15 * m)]
        red = write_demo(recs, win, args.out, stem)
        with open(lp, "w", encoding="utf-8") as fh:
            json.dump(golden_labels(sim), fh, ensure_ascii=False, indent=2)
        print(f"demo: {len(recs)} log -> {len(red)} satır -> {args.out}")
        return 0

    def write_file(rs):
        p = os.path.join(args.out, stem + ".jsonl")
        with open(p, "w", encoding="utf-8") as fh:
            fh.writelines(json.dumps(to_otel(rec), ensure_ascii=False) + "\n" for rec in rs)
        return p

    finish_output(args, recs, sim.day, write_file, cfg)
    with open(lp, "w", encoding="utf-8") as fh:
        json.dump(golden_labels(sim), fh, ensure_ascii=False, indent=2)
    print(f"etiketler -> {lp}")
    print("özet:", dict(sim.stats))
    return 0


if __name__ == "__main__":
    sys.exit(main())
