#!/usr/bin/env python3
"""
İBB Trafik Yönetimi (TKM) dijital servisleri için sentetik ama gerçekçi log üretici (KentOps AI, 4. script).

Simüle edilen şey trafiğin kendisi değil, onu işleten dijital katman: açık veri API'si (`tkmservices`, `web/api/junction`),
trafik indeksi hesaplayıcı, araç/prob veri alımı ve sinyalize kavşak kontrolör ağ geçidi. Servis adları ve iç mimari KURGUDUR.
- Gerçek veri (data/, anlık görüntü 2026-12-12; script ağa çıkmaz):
    traffic_junctions.json  : `web/api/junction`, 2592 gerçek sinyalize kavşak (no, ad, koordinat)
    traffic_index_hourly.json: `TrafficIndexHistory/7/H`, gerçek saatlik trafik indeksi (indeks değerleri ve yük profili)
  API rotaları gerçektir: `/tkmservices/api/TrafficData/v1/TrafficIndexHistory/{gün}/{periyot}` ve `/web/api/junction`.
- Senaryolar:
    H) AVL/prob veri kaynağının (iett-avl-feed) TLS sertifikası süresi dolar. Hata yok, sessiz bayatlama var: indeks hesaplayıcı
       kapsama düşünce son değeri taşır (carry-forward), API 200 döner ama indeks donar. Akşam zirvesinde.
    I) Bir bölgenin (Avcılar, 39 gerçek kavşak) toplama anahtarının fiber bağlantısı kopar: aynı coğrafi hücredeki tüm kontrolörler
       aynı anda heartbeat'i keser ve otonom sabit plana düşer. Tekil kavşak kopmalarından (gürültü) ayırt edilmelidir. Sabah zirvesinde.
    Gürültü) tekil kavşak heartbeat kopmaları, toplu veri çeken bir istemci (429), yavaş sorgu, başka bir upstream için TLS uyarısı.
- Tamamen deterministiktir (--seed). IP'ler rastgele üretilmiştir.

Kullanım:
    python generate_traffic.py --date 2026-12-11 --out out/
    python generate_traffic.py --demo --out out/demo/
    python generate_traffic.py --no-scenarios --out out/baseline/
    python generate_traffic.py --sink otlp --otlp-endpoint http://localhost:4318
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

SCENARIOS = (
    {"id": "H", "title": "AVL veri kaynağı TLS sertifikası süresi doldu (sessiz bayatlama)", "params": {"duration_min": 30}},
    {"id": "I", "title": "Avcılar toplama anahtarı fiber kopması (bölgesel kavşak kesintisi)", "params": {"duration_min": 20}},
)

SVC = "tkm-"
CELL = 0.06                       # kavşakları toplama anahtarı (agg-sw) hücrelerine ayırır (~5 km)
API_INDEX = "/tkmservices/api/TrafficData/v1/TrafficIndexHistory/"
API_JUNC = "/web/api/junction"
MIN_COVERAGE = 60                 # indeks hesaplayıcı: bunun altında son değer taşınır


def load(name):
    with open(os.path.join(HERE, "data", name), encoding="utf-8") as fh:
        return json.load(fh)


class Sim:
    def __init__(self, a):
        self.a = a
        self.r = Rng(a.seed)
        self.sink = Sink()
        d = datetime.strptime(a.date, "%Y-%m-%d").replace(tzinfo=TZ)
        self.day = d
        self.profile = build_profile(a.profile, d.weekday())
        t = lambda hm: d + timedelta(hours=int(hm[:2]), minutes=int(hm[3:]))
        self.h_start, self.h_end = t(a.h_start), t(a.h_end)
        self.i_start, self.i_end = t(a.i_start), t(a.i_end)
        self.h_on = self.h_start < self.h_end
        self.i_on = self.i_start < self.i_end
        # gerçek kavşaklar
        J = load("traffic_junctions.json")["junctions"]
        self.junctions = [{"no": n, "name": nm, "lon": lo, "lat": la, "cell": (math.floor(lo / CELL), math.floor(la / CELL))} for n, nm, lo, la in J]
        self.by_cell = defaultdict(list)
        for j in self.junctions:
            self.by_cell[j["cell"]].append(j)
        center = next(j for j in self.junctions if j["no"] == 2001)           # AVCILAR İETT
        self.inc_cell = center["cell"]
        self.inc_junctions = self.by_cell[self.inc_cell]
        self.site_names = {self.inc_cell: "agg-sw-avcilar-01"}
        # gerçek saatlik trafik indeksi (hafta içi ortalaması, 0-100)
        days = load("traffic_index_hourly.json")["days"]
        wk = [v for k, v in days.items() if k.split()[1][:3] in ("Mon", "Tue", "Wed", "Thu", "Fri")]
        self.idx_hourly = [sum(v[h] for v in wk) / len(wk) for h in range(24)]
        mk = lambda svc, n, h: [f"{SVC}{svc}-{h}-{self.r.hexid(5)}" for _ in range(n)]
        self.pods = {"webapi": mk("webapi", 3, "6d8b7c9f5"), "index-calculator": mk("index-calculator", 1, "7c9d8b6f4"),
                     "probe-ingest": mk("probe-ingest", 2, "5f7d9c8b6"), "signal-gw": mk("signal-gw", 2, "8b6c7d9f5")}
        self.state = {"idx": None, "last_good_t": None, "frozen_since": None}      # indeks hesaplayıcı durumu
        self.stale_junctions = {}      # junction no -> (since, kind)
        self.stats = defaultdict(int)
        self.cur = None

    # ------------------------------------------------------------------ yardımcılar
    def res(self, svc, pod=None):
        versions = {"webapi": "7.4.2", "index-calculator": "3.1.0", "probe-ingest": "2.8.5", "signal-gw": "5.2.1", "netmon": "1.6.0", "postgres": "15.6"}
        langs = {"index-calculator": "python", "probe-ingest": "java", "signal-gw": "java", "netmon": "python", "postgres": "postgresql"}
        pod = pod or f"{SVC}{svc}-0"
        return {"service.name": SVC + svc, "service.namespace": "tkm", "service.version": versions[svc], "service.instance.id": pod, "k8s.pod.name": pod,
                "k8s.namespace.name": "tkm-prod", "k8s.cluster.name": "ibb-prod-ist-1", "deployment.environment": "production",
                "telemetry.sdk.language": langs.get(svc, "dotnet"), "host.name": f"node-{pod.split('-')[-1][:3]}"}

    def emit(self, t, svc, sev, body, res, trace=None, span=None, **attrs):
        self.sink.emit(t, SVC + svc, sev, body, res, trace, span, **attrs)

    def feed_down(self, t):
        return self.h_on and self.h_start <= t < self.h_end

    def raw_index(self, t):
        x = t.hour + t.minute / 60
        i = int(x)
        return self.idx_hourly[i] + (self.idx_hourly[(i + 1) % 24] - self.idx_hourly[i]) * (x - i)

    def site(self, cell):
        return self.site_names.get(cell, f"agg-sw-{cell[0] % 1000}-{cell[1] % 1000}-01")

    # ------------------------------------------------------------------ ana döngü
    def run(self):
        for _ in self.run_iter():
            pass
        self.cur = None
        return self.sink.recs

    # ------------------------------------------------------------------ gerçek zamanlı senaryo kontrolü (--follow)
    # H ve I'nın olayları başlangıçta bir kerede üretilir (zaman damgaları geleceğe düşer), bu yüzden erken durdurulamaz.
    unstoppable = ("H", "I")

    def scenarios(self):
        return [dict(x) for x in SCENARIOS]

    def start_scenario(self, sid, cursor, duration_min=None):
        """Dönen: {start, end, params}."""
        self.cur = cursor
        if sid == "H":
            dur = float(duration_min or 30)
            self.h_start, self.h_end = cursor, cursor + timedelta(minutes=dur)
            self.h_on = True
            self.feed_events()
            return {"start": self.h_start, "end": self.h_end, "params": {"duration_min": dur}}
        if sid == "I":
            dur = float(duration_min or 20)
            self.i_start, self.i_end = cursor + timedelta(seconds=45), cursor + timedelta(seconds=45, minutes=dur)
            self.i_on = True
            self.link_events()
            return {"start": self.i_start, "end": self.i_end, "params": {"duration_min": dur}}
        raise ValueError(sid)

    def scenario_labels(self, sid):
        """Bu çalıştırmanın altın etiketi (gerçek zamanlarla). Log akışına GİRMEZ."""
        return next(i for i in golden_labels(self)["incidents"] if i["id"] == "INC-" + sid)

    def run_iter(self):
        """Simülasyonu dakika dakika üretir; her dakika sonunda o dakikanın başlangıcını yield eder (dosya modu hepsini tüketir)."""
        r, a = self.r, self.a
        self.cur = self.day
        if self.h_on:
            self.feed_events()
        if self.i_on:
            self.link_events()
        t, end = self.day, self.day + timedelta(days=1)
        while t < end:
            self.cur = t
            lam = a.peak_rps * lerp_profile(self.profile, t) * 60 * r.uniform(0.85, 1.15)
            for off in sorted(r.random() * 60 for _ in range(r.poisson(lam))):
                self.request(t + timedelta(seconds=off))
            if t.minute % 5 == 0:
                self.compute_index(t)
            self.probe_watch(t)
            self.heartbeat_minute(t)
            self.background(t)
            yield t
            t += timedelta(minutes=1)

    # ------------------------------------------------------------------ senaryo H: veri kaynağı sertifikası
    def feed_events(self):
        r = self.r
        pi = self.res("probe-ingest", self.pods["probe-ingest"][0])
        # sertifika süresi dolmadan önceki sessiz uyarı (tek başına yeterli kanıt değil)
        self.emit(self.h_start - timedelta(days=1, hours=2), "probe-ingest", "WARN",
                  "TLS certificate for upstream iett-avl-feed expires in 26 hours (notAfter=" + self.h_start.strftime("%Y-%m-%dT%H:%M:%S%z") + ")", pi,
                  **{"log.logger": "FeedClient", "peer.service": "iett-avl-feed"})
        t = self.h_start
        k = 0
        while t < self.h_end:
            k += 1
            pod = self.pods["probe-ingest"][k % 2]
            self.emit(t, "probe-ingest", "ERROR",
                      "avl feed connect failed: javax.net.ssl.SSLHandshakeException: PKIX path validation failed: "
                      f"java.security.cert.CertPathValidatorException: validity check failed (certificate expired {self.h_start:%Y-%m-%d %H:%M:%S})",
                      self.res("probe-ingest", pod), **{"log.logger": "FeedClient", "error.type": "SSLHandshakeException", "peer.service": "iett-avl-feed",
                                                          "retry.attempt": k})
            t += timedelta(seconds=min(300, 15 * (2 ** min(k, 5))) + r.randint(0, 9))      # üstel geri çekilme (azami 5 dk)
        pi0 = self.res("probe-ingest", self.pods["probe-ingest"][0])
        self.emit(self.h_end - timedelta(minutes=1), "probe-ingest", "INFO", "feed certificate reloaded by operator (new notAfter=2027-12-11T18:10:00+03:00)", pi0,
                  **{"log.logger": "FeedClient", "peer.service": "iett-avl-feed", "actor": "oncall-tkm"})
        self.emit(self.h_end, "probe-ingest", "INFO", "avl feed connected: TLS handshake ok, resuming consumption (backlog replay enabled)", pi0,
                  **{"log.logger": "FeedClient", "peer.service": "iett-avl-feed"})

    # ------------------------------------------------------------------ senaryo I: toplama anahtarı fiber kopması
    def link_events(self):
        r = self.r
        nm = self.res("netmon", f"{SVC}netmon-0")
        site = self.site(self.inc_cell)
        t0, t1 = self.i_start, self.i_end
        self.emit(t0 - timedelta(seconds=41), "netmon", "ERROR", f"SNMP trap linkDown device={site} ifName=Te1/0/1 ifOperStatus=down peer=core-sw-bakirkoy-02", nm,
                  **{"log.logger": "snmp.trap", "net.device": site, "net.interface": "Te1/0/1", "error.type": "linkDown"})
        self.emit(t0 - timedelta(seconds=42), "netmon", "WARN", f"optical RX power on {site} Te1/0/1 dropped to -35.4 dBm (LOS), threshold -24.0 dBm", nm,
                  **{"log.logger": "snmp.poll", "net.device": site, "error.type": "OpticalLossOfSignal"})
        self.emit(t0 - timedelta(seconds=38), "netmon", "ERROR", f"device {site} unreachable via ICMP (5/5 probes lost); upstream core-sw-bakirkoy-02 reachable", nm,
                  **{"log.logger": "icmp.probe", "net.device": site, "error.type": "DeviceUnreachable"})
        for j in self.inc_junctions:
            j0 = t0 + timedelta(seconds=r.uniform(3, 55))
            for n, off in ((1, 0), (2, 60), (3, 120)):
                ts = j0 + timedelta(seconds=off)
                if n < 3:
                    self.emit(ts, "signal-gw", "WARN", f"heartbeat missed junction={j['no']} ({j['name']}) ({n}/3), last_seen={(j0 - timedelta(seconds=60)).strftime('%H:%M:%S')}",
                              self.res("signal-gw", r.choice(self.pods["signal-gw"])),
                              **{"log.logger": "Heartbeat", "junction.no": j["no"], "junction.name": j["name"], "site": site, "geo.lat": j["lat"], "geo.lon": j["lon"]})
                else:
                    self.emit(ts, "signal-gw", "ERROR",
                              f"controller offline junction={j['no']} ({j['name']}) after 3 missed heartbeats; controller continues in autonomous fixed-time plan (expected), adaptive control suspended",
                              self.res("signal-gw", r.choice(self.pods["signal-gw"])),
                              **{"log.logger": "Heartbeat", "junction.no": j["no"], "junction.name": j["name"], "site": site, "error.type": "ControllerOffline",
                                 "geo.lat": j["lat"], "geo.lon": j["lon"]})
            self.stale_junctions[j["no"]] = (j0, "incident")
        self.emit(t1 - timedelta(seconds=30), "netmon", "INFO", f"field crew replaced SFP and spliced fiber on {site} Te1/0/1 (ticket NET-48213)", nm,
                  **{"log.logger": "ops.ticket", "net.device": site, "actor": "field-crew-bakirkoy"})
        self.emit(t1, "netmon", "INFO", f"SNMP trap linkUp device={site} ifName=Te1/0/1 ifOperStatus=up; optical RX power -9.8 dBm", nm,
                  **{"log.logger": "snmp.trap", "net.device": site, "net.interface": "Te1/0/1"})
        for j in self.inc_junctions:
            ts = t1 + timedelta(seconds=r.uniform(8, 70))
            down = int((ts - self.stale_junctions[j["no"]][0]).total_seconds())
            self.emit(ts, "signal-gw", "INFO", f"heartbeat restored junction={j['no']} ({j['name']}) downtime={down // 60}m{down % 60:02d}s; adaptive control resumed",
                      self.res("signal-gw", r.choice(self.pods["signal-gw"])),
                      **{"log.logger": "Heartbeat", "junction.no": j["no"], "junction.name": j["name"], "site": site})

    # ------------------------------------------------------------------ periyodik işler
    def coverage(self, t):
        """Prob veri kapsama oranı (%). Kaynak kesilince hızla düşer."""
        if self.feed_down(t):
            m = (t - self.h_start).total_seconds() / 60
            return max(3.0, 92 * math.exp(-m / 4.0) + self.r.uniform(0, 2))
        if self.h_on and self.h_end <= t < self.h_end + timedelta(minutes=8):       # backlog tekrar oynatma
            return min(97.0, 40 + (t - self.h_end).total_seconds() / 60 * 8 + self.r.uniform(0, 3))
        return self.r.uniform(90, 97)

    def probe_watch(self, t):
        if t.minute % 5 != 2 and not self.feed_down(t):
            return
        base = 640 * (0.15 + 0.85 * lerp_profile(self.profile, t))
        down = self.feed_down(t)
        rate = 0 if down else base * self.r.uniform(0.92, 1.08)
        pi = self.res("probe-ingest", self.pods["probe-ingest"][0])
        if down and t.minute % 3 != 0:
            return
        self.emit(t + timedelta(seconds=1), "probe-ingest", "WARN" if down else "INFO",
                  f"throughput watch: msgs/s={rate:.0f} baseline={base:.0f} consumer_lag=0 topic=probe.avl",
                  pi, **{"log.logger": "ThroughputWatch", "probe.msgs_per_s": round(rate), "probe.baseline": round(base)})

    def compute_index(self, t):
        r = self.r
        icr = self.res("index-calculator", self.pods["index-calculator"][0])
        cov = self.coverage(t)
        st = self.state
        if cov < MIN_COVERAGE and st["idx"] is not None:
            if st["frozen_since"] is None:
                st["frozen_since"] = t
            age = int((t - st["last_good_t"]).total_seconds() // 60)
            self.emit(t, "index-calculator", "WARN" if age < 30 else "ERROR",
                      f"probe coverage {cov:.0f}% below minimum {MIN_COVERAGE}%; carrying forward last index={st['idx']} (age={age}m) period=5M",
                      icr, **{"log.logger": "IndexJob", "traffic.index": st["idx"], "traffic.coverage_pct": round(cov), "error.type": "LowProbeCoverage",
                              "traffic.data_age_min": age})
            return
        val = max(0, min(100, round(self.raw_index(t) + r.uniform(-2, 2))))
        if st["frozen_since"] is not None:
            dur = int((t - st["frozen_since"]).total_seconds() // 60)
            self.emit(t, "index-calculator", "INFO", f"index backfill completed: recomputed {dur // 5} periods after coverage recovery (frozen {dur}m); history corrected", icr,
                      **{"log.logger": "IndexJob", "traffic.backfill_periods": dur // 5})
            st["frozen_since"] = None
        st["idx"], st["last_good_t"] = val, t
        self.emit(t, "index-calculator", "INFO", f"traffic index computed value={val} coverage={cov:.0f}% probes={int(18000 * lerp_profile(self.profile, t) * cov / 95)} period=5M",
                  icr, **{"log.logger": "IndexJob", "traffic.index": val, "traffic.coverage_pct": round(cov)})

    def heartbeat_minute(self, t):
        r = self.r
        gw = self.res("signal-gw", self.pods["signal-gw"][0])
        total = len(self.junctions)
        # tekil gürültü kopmaları
        if r.random() < 0.04:
            j = r.choice(self.junctions)
            if j["no"] not in self.stale_junctions:
                dur = r.randint(3, 9)
                self.stale_junctions[j["no"]] = (t, "noise")
                cause = r.choice(["UPS on battery", "modem reset requested"])
                self.emit(t + timedelta(seconds=r.randint(0, 40)), "signal-gw", "WARN",
                          f"heartbeat missed junction={j['no']} ({j['name']}) (3/3), last controller status: {cause}", gw,
                          **{"log.logger": "Heartbeat", "junction.no": j["no"], "junction.name": j["name"], "site": self.site(j["cell"]),
                             "error.type": "ControllerOffline", "geo.lat": j["lat"], "geo.lon": j["lon"]})
                self.emit(t + timedelta(minutes=dur, seconds=r.randint(0, 40)), "signal-gw", "INFO",
                          f"heartbeat restored junction={j['no']} ({j['name']}) downtime={dur}m", gw,
                          **{"log.logger": "Heartbeat", "junction.no": j["no"], "junction.name": j["name"], "site": self.site(j["cell"])})
                self.stale_junctions[j["no"]] = (t, f"noise:{dur}")
        offline = 0
        for no, (since, kind) in list(self.stale_junctions.items()):
            if kind == "incident":
                if self.i_start <= t < self.i_end + timedelta(minutes=1):
                    offline += 1
                else:
                    del self.stale_junctions[no]
            elif kind.startswith("noise:"):
                if t < since + timedelta(minutes=int(kind.split(":")[1])):
                    offline += 1
                else:
                    del self.stale_junctions[no]
        if t.minute % 5 == 0 or offline > 8:
            sev = "INFO" if offline <= 8 else "WARN"
            self.emit(t + timedelta(seconds=2), "signal-gw", sev, f"heartbeat summary: online={total - offline}/{total} offline={offline}", gw,
                      **{"log.logger": "HeartbeatSummary", "signal.online": total - offline, "signal.total": total})

    def background(self, t):
        r = self.r
        if r.random() < 0.01:
            self.emit(t + timedelta(seconds=r.randint(0, 59)), "webapi", "WARN", "TLS certificate for upstream isbak-camera-gw expires in 12 days",
                      self.res("webapi", r.choice(self.pods["webapi"])), **{"peer.service": "isbak-camera-gw"})
        if r.random() < 0.02:
            self.emit(t + timedelta(seconds=r.randint(0, 59)), "postgres", "WARN",
                      f"duration: {r.randint(1100, 2900)}.{r.randint(100, 999)} ms  statement: SELECT date_trunc('hour', ts), avg(value) FROM traffic_index GROUP BY 1",
                      self.res("postgres"), **{"db.name": "tkm", "db.user": "report_ro"})
        # toplu veri çeken istemci (kavşak listesini sürekli çeker): ilgisiz gürültü / güvenlik izlenimi
        if 10 <= t.hour < 12 and r.random() < 0.15:
            ip = "46.221.18.77"
            self.emit(t + timedelta(seconds=r.randint(0, 59)), "webapi", "WARN", f"rate limit exceeded for client {ip}: 30 req/min on {API_JUNC} (blocked 60s)",
                      self.res("webapi", r.choice(self.pods["webapi"])), **{"log.logger": "RateLimiter", "http.response.status_code": 429, "client.address": ip,
                                                                         "http.route": API_JUNC})

    # ------------------------------------------------------------------ API istekleri
    def request(self, t):
        r = self.r
        self.stats["requests"] += 1
        wres = self.res("webapi", r.choice(self.pods["webapi"]))
        trace, span = r.hexid(32), r.hexid(16)
        ip = client_ip(r)
        if r.random() < 0.82:
            day, per = r.choice([(1, "5M"), (1, "H"), (7, "H"), (1, "5M"), (30, "D")])
            path = f"{API_INDEX}{day}/{per}"
            self.emit(t, "webapi", "INFO", f"incoming GET {path}", wres, trace, span,
                      **{"http.request.method": "GET", "http.route": API_INDEX + "{day}/{period}", "client.address": ip})
            d = r.lognorm(22 if per != "D" else 60, 0.4)
            rows = {"5M": 288, "H": 24 * day if day <= 7 else 168, "D": day}[per]
            st = self.state
            attrs = {"http.request.method": "GET", "http.route": API_INDEX + "{day}/{period}", "http.response.status_code": 200, "duration_ms": int(d), "traffic.rows": rows}
            if per == "5M" and st["last_good_t"] is not None:
                age = int((t - st["last_good_t"]).total_seconds() // 60)
                attrs["traffic.data_age_min"] = age
                if age > 15:
                    self.emit(t + timedelta(milliseconds=d), "webapi", "WARN",
                              f"stale data: newest TrafficIndexDate is {age} min old (threshold 15 min) path={path}", wres, trace, span, **{**attrs, "error.type": "StaleData"})
            self.emit(t + timedelta(milliseconds=d + 3), "webapi", "INFO", f"HTTP GET {path} responded 200 in {d:.1f} ms rows={rows}", wres, trace, span, **attrs)
            self.stats["200"] += 1
        else:
            self.emit(t, "webapi", "INFO", f"incoming GET {API_JUNC}", wres, trace, span, **{"http.request.method": "GET", "http.route": API_JUNC, "client.address": ip})
            d = r.lognorm(38, 0.4)
            self.emit(t + timedelta(milliseconds=d + 3), "webapi", "INFO", f"HTTP GET {API_JUNC} responded 200 in {d:.1f} ms rows={len(self.junctions)} bytes=276544", wres, trace, span,
                      **{"http.request.method": "GET", "http.route": API_JUNC, "http.response.status_code": 200, "duration_ms": int(d)})
            self.stats["200"] += 1


# --------------------------------------------------------------------------- etiketler
def golden_labels(sim):
    f = lambda d: d.isoformat()
    inc = []
    if sim.h_on:
        inc.append({"id": "INC-H", "root_cause": "iett-avl-feed upstream'inin TLS sertifikası süresi doldu; tkm-probe-ingest bağlanamıyor (SSLHandshakeException). Prob kapsama düşünce "
                                                  "tkm-index-calculator son değeri taşıyor, trafik indeksi donuyor.",
                    "root_cause_type": "expired_certificate_silent_data_staleness",
                    "started": f(sim.h_start), "mitigated": f(sim.h_end), "note": "API hata vermez (200); belirti yalnızca bayat veri ve düşük kapsama",
                    "affected": ["tkm-probe-ingest", "tkm-index-calculator", "tkm-webapi (bayat veri)"],
                    "affected_routes": [API_INDEX + "{day}/5M (indeks donuk)"],
                    "evidence": ["SSLHandshakeException ... certificate expired", "throughput watch: msgs/s=0 consumer_lag=0", "probe coverage ... below minimum 60%; carrying forward",
                                 "stale data: newest TrafficIndexDate is N min old", "önceki gün 'certificate expires in 26 hours' uyarısı", "hata yok, 5xx yok"],
                    "not_affected": ["tkm-signal-gw", "web/api/junction", "tkm-postgres"]})
    if sim.i_on:
        inc.append({"id": "INC-I", "root_cause": f"{sim.site(sim.inc_cell)} toplama anahtarının fiber bağlantısı (Te1/0/1, core-sw-bakirkoy-02) koptu (LOS). Aynı coğrafi hücredeki "
                                                  f"{len(sim.inc_junctions)} gerçek kavşak kontrolörü aynı anda heartbeat'i kesti ve otonom sabit plana düştü.",
                    "root_cause_type": "network_link_failure_regional",
                    "started": f(sim.i_start), "mitigated": f(sim.i_end), "affected_junctions": [j["no"] for j in sim.inc_junctions],
                    "affected": ["tkm-signal-gw", "tkm-netmon", f"{len(sim.inc_junctions)} kavşak kontrolörü (Avcılar)"],
                    "evidence": ["SNMP trap linkDown agg-sw-avcilar-01 Te1/0/1", "optical RX power ... (LOS)", "ICMP unreachable; upstream core-sw reachable",
                                 "heartbeat missed: tüm kavşaklar aynı coğrafi küme/site, aynı dakika", "heartbeat summary offline=~39"],
                    "not_affected": ["tkm-webapi", "tkm-index-calculator", "tkm-probe-ingest"]})
    return {
        "app": "ibb-trafik-yonetimi", "date": sim.a.date, "seed": sim.a.seed, "load_profile": sim.a.profile,
        "real_data": ["data/traffic_junctions.json (web/api/junction, 2592 gerçek kavşak)", "data/traffic_index_hourly.json (TrafficIndexHistory/7/H, gerçek indeks değerleri)",
                      "API rotaları gerçek: TrafficIndexHistory/{gün}/{periyot}, web/api/junction"],
        "note": "Altın etiket: AI analizinin doğruluğunu ölçmek için. Modele verilmez.",
        "incidents": inc, "overlap_window": None,
        "distractors": ["tekil kavşak heartbeat kopmaları (farklı site, tekil, yerel neden: UPS/modem)", "toplu veri çeken istemci 429", "başka upstream (isbak-camera-gw) TLS uyarısı",
                        "yavaş rapor sorgusu"],
        "pii_in_logs": ["client.address (IP)"],
        "expected_reasoning": "H ve I çakışmaz. H: hata/5xx yok, sessiz bayatlama; kök neden kaynak sertifikası (önceki günün uyarısıyla), kapsama düşüşü ve throughput=0 ile doğrulanır. "
                              "I: tek bir toplama anahtarı/fiber, coğrafi küme ve zaman eşzamanlılığı; tekil kopmalardan ayrılmalı, çözüm saha müdahalesi.",
    }


# --------------------------------------------------------------------------- main
def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--date", default="2026-12-11")
    ap.add_argument("--seed", type=int, default=21)
    ap.add_argument("--peak-rps", type=float, default=0.4, help="Saatlik profilin zirvesindeki ortalama API istek/sn")
    ap.add_argument("--h-start", default="17:10", help="Senaryo H: AVL kaynağı sertifika süresi doldu")
    ap.add_argument("--h-end", default="18:12", help="Senaryo H: sertifika yenilendi")
    ap.add_argument("--i-start", default="08:35", help="Senaryo I: Avcılar toplama anahtarı fiber kopması")
    ap.add_argument("--i-end", default="09:20", help="Senaryo I: bağlantı onarıldı")
    ap.add_argument("--out", default=os.path.join(HERE, "out"))
    ap.add_argument("--no-scenarios", action="store_true", help="Yalnızca normal gün (baseline)")
    ap.add_argument("--profile", choices=["traffic", "model"], default="traffic")
    ap.add_argument("--demo", action="store_true", help="Kompakt demo çıktısı (yerel LLM için): <ad>.demo.jsonl + <ad>.demo.log")
    add_runtime_args(ap)
    args = ap.parse_args()
    cfg = runtime_setup(args, ("h_start", "h_end", "i_start", "i_end"))
    if args.follow:
        return run_follow(args, "traffic", make_sim_factory(Sim, args), cfg)

    sim = Sim(args)
    recs = sim.run()
    recs.sort(key=lambda x: x["ts"])
    os.makedirs(args.out, exist_ok=True)
    stem = f"traffic_{args.date}"
    lp = os.path.join(args.out, stem + ".labels.json")
    if args.demo:
        m = timedelta(minutes=1)
        if args.no_scenarios:
            win = [(sim.day + timedelta(hours=12), sim.day + timedelta(hours=12, minutes=30))]
        else:
            win = [(sim.i_start - 10 * m, sim.i_end + 10 * m), (sim.h_start - 10 * m, sim.h_end + 15 * m)]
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
