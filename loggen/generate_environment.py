"""
İBB Çevre / Hava Kalitesi dijital servisleri için sentetik ama gerçekçi log üretici (KentOps AI, 5. script).

Simüle edilen şey havanın kendisi değil, İBB Hava Kalitesi açık veri servisinin (`OpenDataPortalHandler`) arkasındaki dijital katman:
istasyon veri alımı, AQI hesaplayıcı, halka açık API ve sağlık uyarı servisi. Servis adları ve iç mimari KURGUDUR.
- Gerçek veri (data/, anlık görüntü 2026-12-12; script ağa çıkmaz):
    air_quality.json : `GetAQIStations` (28 gerçek istasyon, ad, koordinat) + `GetAQIByStationId` (2026-12-05..11 saatlik
                       PM10/SO2/O3/NO2/CO ve AQIIndex). Gerçek eksik ölçümler (ör. Bağcılar'ın neredeyse hiç verisi yok, CO hiçbir
                       istasyonda yok) log gürültüsü olarak aynen yansır.
  API rotaları gerçektir (apis.md §5): `/havakalitesi/OpenDataPortalHandler/GetAQIStations`, `.../GetAQIByStationId`.
- Senaryolar:
    J) aqi-calculator v2.3.0 deploy edilir: eksik ölçüm (CO her yerde null) kontrolü sertleşti, her istasyon için NullPointerException.
       AQI satırları yazılmaz; API 200 döner ama en yeni saat eksik/bayat, bir kısım istek JSON serileştirme hatasıyla 500 olur.
       Rollback + backfill ile çözülür.
    K) Meşru bir PM10 yükselişi (toz taşınımı) tüm istasyonlarda aynı anda görülür; halk ilgisi API trafiğini x6 artırır, 429 görülür,
       uyarı servisi halka bildirim yayınlar. Hata DEĞİL, gerçek olay: rollback çözmez. Kandilli 1'in sıkışmış sensörü ilgisiz tuzak.
    Gürültü) gerçek veri boşlukları (istasyon çevrimdışı), kalibrasyon uyarısı, TLS uyarısı, yavaş rapor sorgusu, tekil 404.
- Tamamen deterministiktir (--seed). IP'ler rastgele üretilmiştir.

Kullanım:
    python generate_environment.py --date 2026-12-11 --out out/
    python generate_environment.py --demo --out out/demo/
    python generate_environment.py --no-scenarios --out out/baseline/
    python generate_environment.py --sink otlp --otlp-endpoint http://localhost:4318
"""
import argparse
import json
import os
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
    send_otlp,
    to_otel,
    write_demo,
)

SVC = "env-"
API = "/havakalitesi/OpenDataPortalHandler/"
POLL = ("PM10", "SO2", "O3", "NO2", "CO")
# Türkiye HKDYY benzeri kırılma noktaları: (üst sınır µg/m3, AQI üst sınırı)
BP = {"PM10": [(50, 50), (100, 100), (260, 150), (400, 200), (520, 300), (1000, 500)],
      "SO2": [(100, 50), (250, 100), (500, 150), (850, 200), (1100, 300), (2000, 500)],
      "NO2": [(100, 50), (200, 100), (500, 150), (1000, 200), (2000, 300), (3000, 500)],
      "O3": [(120, 50), (160, 100), (180, 150), (240, 200), (700, 300), (1000, 500)]}
CATS = [(50, "İyi"), (100, "Orta"), (150, "Hassas"), (200, "Sağlıksız"), (300, "Çok Sağlıksız"), (999, "Tehlikeli")]


def load(name):
    return json.load(open(os.path.join(HERE, "data", name), encoding="utf-8"))


def sub_index(pol, c):
    lo_c, lo_i = 0, 0
    for hi_c, hi_i in BP[pol]:
        if c <= hi_c:
            return lo_i + (hi_i - lo_i) * (c - lo_c) / (hi_c - lo_c)
        lo_c, lo_i = hi_c, hi_i
    return 500


def category(aqi):
    return next(n for lim, n in CATS if aqi <= lim)


class Sim:
    def __init__(self, a):
        self.a = a
        self.r = Rng(a.seed)
        self.sink = Sink()
        d = datetime.strptime(a.date, "%Y-%m-%d").replace(tzinfo=TZ)
        self.day = d
        self.profile = build_profile(a.profile, d.weekday())

        def t(hm):
            return d + timedelta(hours=int(hm[:2]), minutes=int(hm[3:]))

        self.j_deploy, self.j_rb = t(a.j_deploy_at), t(a.j_rollback_at)
        self.k_start, self.k_end = t(a.k_start), t(a.k_end)
        self.j_on = self.j_deploy < self.j_rb
        self.k_on = self.k_start < self.k_end
        raw = load("air_quality.json")
        self.stations = []
        for s in raw["stations"]:
            byk = {}
            for row in s["rows"]:
                dt = datetime.fromisoformat(row[0])
                byk[(dt.weekday(), dt.hour)] = row[1:]       # aynı gün/saatin gerçek ölçümü (son geçerli hafta)
            self.stations.append({**{k: s[k] for k in ("id", "name", "address", "lon", "lat")}, "by": byk,
                                  "real_gap_hours": sum(1 for v in byk.values() if v[0] is None and v[3] is None and v[2] is None)})
        self.stuck = next(s for s in self.stations if s["name"] == "Kandilli 1")          # K'da sensörü sıkışan istasyon
        self.stuck_val = 36.4

        def mk(svc, n, h):
            return [f"{SVC}{svc}-{h}-{self.r.hexid(5)}" for _ in range(n)]

        self.pods = {"aqi-api": mk("aqi-api", 2, "6b8c7d9f5"), "station-ingest": mk("station-ingest", 2, "5d7c9b8f6"),
                     "aqi-calculator": mk("aqi-calculator", 1, "7f9d8c6b4"), "advisory-service": mk("advisory-service", 1, "8c6d7b9f5")}
        self.calc_new = mk("aqi-calculator", 1, "9a4b6c7d8")      # v2.3.0 (J)
        self.calc_rb = mk("aqi-calculator", 1, "7f9d8c6b4r")       # rollback sonrası pod
        self.last_aqi_t = None                                    # son başarıyla yazılan AQI zamanı
        self.advised = None
        self.city_bucket = 0
        self.hist = defaultdict(list)                             # istasyon -> son 24 saat PM10
        self.stats = defaultdict(int)
        self.cur = None

    # ------------------------------------------------------------------ yardımcılar
    def res(self, svc, pod=None, ver=None):
        versions = {"aqi-api": "4.2.1", "station-ingest": "1.9.3", "aqi-calculator": "2.2.4", "advisory-service": "1.4.0",
                    "postgres": "15.6", "cicd": "1.0"}
        langs = {"station-ingest": "go", "aqi-calculator": "java", "advisory-service": "python", "postgres": "postgresql", "cicd": "argo"}
        pod = pod or f"{SVC}{svc}-0"
        return {"service.name": SVC + svc, "service.namespace": "environment", "service.version": ver or versions[svc], "service.instance.id": pod,
                "k8s.pod.name": pod, "k8s.namespace.name": "environment-prod", "k8s.cluster.name": "ibb-prod-ist-1",
                "deployment.environment": "production", "telemetry.sdk.language": langs.get(svc, "dotnet"), "host.name": f"node-{pod.split('-')[-1][:3]}"}

    def emit(self, t, svc, sev, body, res, trace=None, span=None, **attrs):
        self.sink.emit(t, SVC + svc, sev, body, res, trace, span, **attrs)

    def calc_version(self, t):
        return "2.3.0" if self.j_on and self.j_deploy + timedelta(minutes=1) <= t < self.j_rb else "2.2.4"

    def dust(self, t):
        """K: toz taşınımı çarpanı (1 = yok). Yavaş yükselir, yavaş iner."""
        if not self.k_on:
            return 1.0
        ramp = timedelta(minutes=50)
        if t < self.k_start or t > self.k_end + ramp:
            return 1.0
        peak = 16.0
        if t < self.k_start + ramp:
            f = (t - self.k_start) / ramp
        elif t <= self.k_end:
            f = 1.0
        else:
            f = 1 - (t - self.k_end) / ramp
        return 1 + (peak - 1) * f

    def conc(self, st, t):
        """İstasyonun t anındaki gerçek (aynı gün-saat) ölçümü; K çarpanı ve sıkışmış sensör uygulanır. Eksik ise None."""
        row = st["by"].get((t.weekday(), t.hour))
        if row is None:
            return dict.fromkeys(POLL)
        v = dict(zip(POLL, row[:5], strict=False))
        if v["PM10"] is not None:
            v["PM10"] = v["PM10"] * (self.dust(t) * self.r.uniform(0.9, 1.1) if self.dust(t) > 1 else 1)
            if self.k_on and st is self.stuck and self.k_start <= t < self.k_end + timedelta(hours=1):
                v["PM10"] = self.stuck_val
        return {k: (round(x, 1) if x is not None else None) for k, x in v.items()}

    def aqi_of(self, st, c, t):
        subs = {}
        for p in ("SO2", "O3", "NO2"):
            if c[p] is not None:
                subs[p] = sub_index(p, c[p])
        h = self.hist[st["name"]]
        if c["PM10"] is not None:
            if t.minute == 0:                 # saatlik değer geçmişe yalnızca saat başında eklenir
                h.append(c["PM10"])
                del h[:-24]
            cur = h if t.minute == 0 else h + [c["PM10"]]
            subs["PM10"] = sub_index("PM10", sum(cur[-3:]) / len(cur[-3:]))      # PM10 için son 3 saatin ortalaması (NowCast benzeri)
        if not subs:
            return None, None
        p = max(subs, key=subs.get)
        return round(subs[p]), p

    # ------------------------------------------------------------------ ana döngü
    def run(self):
        r, a = self.r, self.a
        self.cur = self.day
        if self.j_on:
            self.deploy_events()
        t, end = self.day, self.day + timedelta(days=1)
        while t < end:
            self.cur = t
            surge = 6.0 if self.k_on and self.k_start + timedelta(minutes=20) <= t < self.k_end + timedelta(minutes=30) else 1.0
            lam = a.peak_rps * surge * lerp_profile(self.profile, t) * 60 * r.uniform(0.85, 1.15)
            for off in sorted(r.random() * 60 for _ in range(r.poisson(lam))):
                self.request(t + timedelta(seconds=off), surge > 1)
            if t.minute % 10 == 0:
                self.ingest_round(t)
                self.calculate(t)
            if t.minute == 0:
                self.advisory(t)
            self.background(t)
            t += timedelta(minutes=1)
        self.cur = None
        return self.sink.recs

    # ------------------------------------------------------------------ senaryo J: deploy / rollback
    def deploy_events(self):
        d, rb = self.j_deploy, self.j_rb
        cicd = self.res("cicd")
        self.emit(d - timedelta(minutes=4), "cicd", "INFO",
                  "Pipeline env-aqi-calculator#418 succeeded: image registry.ibb.local/environment/aqi-calculator:2.3.0 pushed", cicd,
                  **{"deployment.id": "dep-418", "git.commit": "c91f7a2", "git.message": "strict input validation: require all pollutant channels present (CO included)"})
        self.emit(d, "cicd", "INFO", "Rolling update started: deployment/env-aqi-calculator 2.2.4 -> 2.3.0 (maxUnavailable=0, replicas=1)", cicd, **{"deployment.id": "dep-418"})
        self.emit(d + timedelta(seconds=38), "aqi-calculator", "INFO", "Application started. Profile production. Version 2.3.0 (input validation: strict)",
                  self.res("aqi-calculator", self.calc_new[0], "2.3.0"), **{"deployment.id": "dep-418", "log.logger": "Application"})
        self.emit(d + timedelta(minutes=1), "cicd", "INFO", "Rollout complete: deployment/env-aqi-calculator 1/1 replicas ready (2.3.0)", cicd, **{"deployment.id": "dep-418"})
        self.emit(rb - timedelta(minutes=3), "cicd", "WARN", "Manual rollback requested by oncall (reason: AQI not updating, NullPointerException in AqiJob)", cicd,
                  **{"deployment.id": "dep-419", "actor": "oncall-cevre"})
        self.emit(rb, "cicd", "INFO", "Rolling update started: deployment/env-aqi-calculator 2.3.0 -> 2.2.4 (rollback of dep-418)", cicd, **{"deployment.id": "dep-419"})
        self.emit(rb + timedelta(seconds=35), "aqi-calculator", "INFO", "Application started. Profile production. Version 2.2.4 (input validation: lenient)",
                  self.res("aqi-calculator", self.calc_rb[0], "2.2.4"), **{"deployment.id": "dep-419", "log.logger": "Application"})
        self.emit(rb + timedelta(minutes=1), "cicd", "INFO", "Rollout complete: deployment/env-aqi-calculator 1/1 replicas ready (2.2.4)", cicd, **{"deployment.id": "dep-419"})
        self.emit(rb + timedelta(minutes=2), "aqi-calculator", "INFO",
                  f"AQI backfill completed: recomputed {int((rb - d).total_seconds() // 3600) + 1} hours x {len(self.stations)} stations after rollback",
                  self.res("aqi-calculator", self.calc_rb[0], "2.2.4"), **{"log.logger": "AqiJob", "deployment.id": "dep-419"})

    # ------------------------------------------------------------------ periyodik işler
    def ingest_round(self, t):
        """İstasyon veri kaydedicilerinden 10 dakikalık toplu paketler."""
        r = self.r
        ing = [self.res("station-ingest", p) for p in self.pods["station-ingest"]]
        ok = 0
        for st in self.stations:
            c = self.conc(st, t)
            if c["PM10"] is None and c["NO2"] is None and c["O3"] is None:
                if t.minute == 0:
                    self.emit(t + timedelta(seconds=r.randint(5, 50)), "station-ingest", "WARN",
                              f"no data package from station={st['name']} for 60 min (last_seen={(t - timedelta(minutes=60)):%H:%M}); marking channels unavailable", r.choice(ing),
                              **{"log.logger": "StationMonitor", "station.name": st["name"], "station.id": st["id"], "error.type": "StationOffline"})
                continue
            if t.minute % 30 == 0 and r.random() < 0.01:
                self.emit(t + timedelta(seconds=r.randint(5, 50)), "station-ingest", "WARN",
                          f"station={st['name']} CO analyzer calibration overdue (channel CO not reporting)", r.choice(ing),
                          **{"log.logger": "StationMonitor", "station.name": st["name"], "error.type": "CalibrationOverdue"})
            ok += 1
        self.emit(t + timedelta(seconds=3), "station-ingest", "INFO", f"ingest round completed: packages accepted={ok}/{len(self.stations)} stations", ing[0],
                  **{"log.logger": "IngestRound", "ingest.accepted": ok, "ingest.total": len(self.stations)})

    def calculate(self, t):
        """Her 10 dakikada kayan saatlik AQI hesabı; sonuç aqi_hourly tablosuna yazılır."""
        r = self.r
        ver = self.calc_version(t)
        pod = self.calc_new[0] if ver == "2.3.0" else (self.calc_rb[0] if self.j_on and t >= self.j_rb else self.pods["aqi-calculator"][0])
        cres = self.res("aqi-calculator", pod, ver)
        if ver == "2.3.0":
            # CO her istasyonda null (gerçek durum): sıkı doğrulama NullPointerException fırlatır, satır yazılmaz
            for st in self.stations:
                c = self.conc(st, t)
                if c["PM10"] is None:
                    continue
                self.emit(t + timedelta(seconds=r.uniform(1, 8)), "aqi-calculator", "ERROR",
                          f"AqiJob failed station={st['name']}: java.lang.NullPointerException: Cannot invoke \"java.lang.Double.doubleValue()\" because "
                          f"\"reading.co\" is null\n\tat tr.ibb.aqi.Validator.requireAll(Validator.java:57)\n\tat tr.ibb.aqi.AqiJob.compute(AqiJob.java:112)", cres,
                          **{"log.logger": "AqiJob", "station.name": st["name"], "error.type": "NullPointerException"})
            self.emit(t + timedelta(seconds=9), "aqi-calculator", "ERROR", f"AqiJob finished: succeeded=0 failed={len(self.stations)} (no AQI rows written)", cres,
                      **{"log.logger": "AqiJob", "aqi.succeeded": 0, "aqi.failed": len(self.stations), "error.type": "NullPointerException"})
            return
        okn, cat_changes = 0, []
        for st in self.stations:
            c = self.conc(st, t)
            aqi, pol = self.aqi_of(st, c, t)
            if aqi is None:
                continue
            okn += 1
            if aqi > 100 and t.minute == 0:
                cat_changes.append((st["name"], aqi, pol))
        self.last_aqi_t = t
        self.emit(t + timedelta(seconds=9), "aqi-calculator", "INFO", f"AqiJob finished: succeeded={okn} failed=0 skipped={len(self.stations) - okn} (no data)", cres,
                  **{"log.logger": "AqiJob", "aqi.succeeded": okn, "aqi.skipped": len(self.stations) - okn})
        if t.minute == 0:
            n100 = sum(1 for st in self.stations if self.hist[st["name"]] and sub_index("PM10", sum(self.hist[st["name"]][-3:]) / len(self.hist[st["name"]][-3:])) > 100)
            known = sum(1 for st in self.stations if self.hist[st["name"]])
            bucket = 0 if n100 == 0 else (1 if n100 < known * .25 else (2 if n100 < known * .5 else 3))
            if bucket != self.city_bucket:
                self.emit(t + timedelta(seconds=10), "aqi-calculator", "WARN" if bucket > 1 else "INFO",
                          f"city AQI state change: stations above 100 PM10 level {self.city_bucket} -> {bucket} ({n100}/{known} stations; level 3 = at least half)", cres,
                          **{"log.logger": "CitySummary", "aqi.stations_above_100": n100, "aqi.stations_known": known})
                self.city_bucket = bucket
        for name, aqi, pol in cat_changes:
            self.emit(t + timedelta(seconds=10), "aqi-calculator", "WARN", f"AQI above 100 station={name} aqi={aqi} ({category(aqi)}) dominant={pol}", cres,
                      **{"log.logger": "AqiJob", "station.name": name, "aqi.index": aqi, "aqi.pollutant": pol})

    def advisory(self, t):
        """K: şehir genelinde Sağlıksız/Hassas istasyon oranına göre halk uyarısı."""
        r = self.r
        ares = self.res("advisory-service", self.pods["advisory-service"][0])
        high = 0
        known = 0
        for st in self.stations:
            h = self.hist[st["name"]]
            if h:
                known += 1
                if sub_index("PM10", sum(h[-3:]) / len(h[-3:])) > 100:
                    high += 1
        share = high / known if known else 0
        high150 = sum(1 for st in self.stations if self.hist[st["name"]] and sub_index("PM10", sum(self.hist[st["name"]][-3:]) / len(self.hist[st["name"]][-3:])) > 150)
        level = "Sağlıksız" if known and high150 / known >= 0.5 else ("Hassas" if share >= 0.5 else None)
        if level and self.advised != level:
            self.emit(t + timedelta(seconds=30), "advisory-service", "WARN",
                      f"air quality advisory published level={level}: {high}/{known} stations above AQI 100, {high150} above 150 (PM10); push to subscribers queued", ares,
                      **{"log.logger": "AdvisoryJob", "advisory.level": level, "advisory.stations_above": high})
            self.emit(t + timedelta(minutes=1, seconds=r.randint(0, 30)), "advisory-service", "INFO", f"advisory push delivered to {r.randint(41000, 52000)} devices via fcm", ares,
                      **{"log.logger": "PushSender", "peer.service": "fcm"})
        elif not level and self.advised:
            self.emit(t + timedelta(seconds=30), "advisory-service", "INFO", f"air quality advisory cleared: {high}/{known} stations above AQI 100", ares,
                      **{"log.logger": "AdvisoryJob", "advisory.level": "none"})
        self.advised = level

    def background(self, t):
        r = self.r
        if r.random() < 0.01:
            self.emit(t + timedelta(seconds=r.randint(0, 59)), "aqi-api", "WARN", "TLS certificate for upstream cevre-reporting-gw expires in 9 days",
                      self.res("aqi-api", r.choice(self.pods["aqi-api"])), **{"peer.service": "cevre-reporting-gw"})
        if r.random() < 0.02:
            self.emit(t + timedelta(seconds=r.randint(0, 59)), "postgres", "WARN",
                      f"duration: {r.randint(1100, 2900)}.{r.randint(100, 999)} ms  statement: SELECT station_id, date_trunc('month', read_time), avg(pm10) FROM aqi_hourly GROUP BY 1, 2",
                      self.res("postgres"), **{"db.name": "airquality", "db.user": "report_ro"})
        if self.k_on and self.k_start <= t < self.k_end + timedelta(hours=1) and t.minute % 15 == 3:
            self.emit(t, "station-ingest", "WARN",
                      f"station={self.stuck['name']} PM10 value unchanged for {int(((t - self.k_start).total_seconds()) // 600 + 6)} consecutive packages (pm10={self.stuck_val}); possible stuck sensor",
                      self.res("station-ingest", self.pods["station-ingest"][0]),
                      **{"log.logger": "StationMonitor", "station.name": self.stuck["name"], "error.type": "StuckSensor"})
        if 10 <= t.hour < 11 and r.random() < 0.10:
            ip = "88.241.77.19"
            self.emit(t + timedelta(seconds=r.randint(0, 59)), "aqi-api", "WARN", f"rate limit exceeded for client {ip}: 60 req/min on {API}GetAQIByStationId (blocked 60s)",
                      self.res("aqi-api", r.choice(self.pods["aqi-api"])), **{"log.logger": "RateLimiter", "http.response.status_code": 429, "client.address": ip})

    # ------------------------------------------------------------------ API istekleri
    def request(self, t, surge=False):
        r = self.r
        self.stats["requests"] += 1
        res = self.res("aqi-api", r.choice(self.pods["aqi-api"]))
        trace, span = r.hexid(32), r.hexid(16)
        ip = client_ip(r)
        by_id = r.random() < 0.8
        if not by_id:
            path = API + "GetAQIStations"
            self.emit(t, "aqi-api", "INFO", f"incoming GET {path}", res, trace, span, **{"http.request.method": "GET", "http.route": path, "client.address": ip})
            d = r.lognorm(14, 0.4)
            self.emit(t + timedelta(milliseconds=d), "aqi-api", "INFO", f"HTTP GET {path} responded 200 in {d:.1f} ms rows={len(self.stations)}", res, trace, span,
                      **{"http.request.method": "GET", "http.route": path, "http.response.status_code": 200, "duration_ms": int(d)})
            self.stats["200"] += 1
            return
        st = r.choice(self.stations)
        path = API + "GetAQIByStationId"
        q = f"StationId={st['id']}&StartDate={(t - timedelta(days=1)):%d.%m.%Y}&EndDate={t:%d.%m.%Y}"
        self.emit(t, "aqi-api", "INFO", f"incoming GET {path}?{q}", res, trace, span,
                  **{"http.request.method": "GET", "http.route": path, "client.address": ip, "station.name": st["name"]})
        if surge and r.random() < 0.07:
            self.emit(t + timedelta(milliseconds=3), "aqi-api", "WARN", f"rate limit exceeded for client {ip}: 60 req/min (blocked 60s)", res, trace, span,
                      **{"log.logger": "RateLimiter", "http.response.status_code": 429, "client.address": ip, "error.type": "RateLimited"})
            self.stats["429"] += 1
            return
        if r.random() < 0.004:
            self.emit(t + timedelta(milliseconds=4), "aqi-api", "WARN", f"HTTP GET {path}?{q} responded 404 in 3.9 ms (station not found)", res, trace, span,
                      **{"http.route": path, "http.response.status_code": 404, "error.type": "StationNotFound"})
            self.stats["404"] += 1
            return
        d = r.lognorm(35 * (1.6 if surge else 1), 0.45)
        age = int((t - self.last_aqi_t).total_seconds() // 60) if self.last_aqi_t else 0
        age = age if age > 15 else 0
        attrs = {"http.request.method": "GET", "http.route": path, "station.name": st["name"], "duration_ms": int(d), "aqi.data_age_min": age}
        if age > 70:                       # J: hesaplayıcı yazmıyor, en yeni satır giderek eskiyor
            if r.random() < 0.06:
                self.emit(t + timedelta(milliseconds=d), "aqi-api", "ERROR",
                          f"HTTP GET {path}?{q} responded 500 in {d:.1f} ms: Newtonsoft.Json.JsonSerializationException: Out of range float value NaN (AQIIndex)", res, trace, span,
                          **{**attrs, "http.response.status_code": 500, "error.type": "JsonSerializationException"})
                self.stats["500"] += 1
                return
            self.emit(t + timedelta(milliseconds=d), "aqi-api", "WARN",
                      f"stale data: newest ReadTime for station={st['name']} is {age} min old (threshold 70 min); returning rows without latest hours", res, trace, span,
                      **{**attrs, "error.type": "StaleData"})
        rows = max(1, 25 - age // 60)
        self.emit(t + timedelta(milliseconds=d + 2), "aqi-api", "INFO", f"HTTP GET {path} responded 200 in {d:.1f} ms rows={rows}", res, trace, span,
                  **{**attrs, "http.response.status_code": 200, "aqi.rows": rows})
        self.stats["200"] += 1


# --------------------------------------------------------------------------- etiketler
def golden_labels(sim):
    def f(d):
        return d.isoformat()

    inc = []
    if sim.j_on:
        inc.append({"id": "INC-J", "root_cause": "env-aqi-calculator v2.3.0 deploy'u (dep-418) girdi doğrulamasını sıkılaştırdı: CO kanalı hiçbir istasyonda raporlanmadığı için "
                                                  "her istasyonda NullPointerException, AQI satırı yazılmıyor. API 200 döner ama en yeni saatler eksik/bayat; bir kısım istek NaN serileştirme hatasıyla 500.",
                    "root_cause_type": "bad_deployment_strict_validation_null_handling",
                    "started": f(sim.j_deploy), "mitigated": f(sim.j_rb), "resolution": "rollback 2.2.4 (dep-419) + AQI backfill",
                    "affected": ["env-aqi-calculator", "env-aqi-api (bayat veri, 500)"], "affected_routes": [API + "GetAQIByStationId"],
                    "evidence": ["Pipeline env-aqi-calculator#418 / Rolling update 2.2.4 -> 2.3.0", "NullPointerException ... reading.co is null (28 istasyon, her 10 dk)",
                                 "AqiJob finished: succeeded=0 failed=28", "stale data: newest ReadTime ... min old", "500 JsonSerializationException NaN", "rollback sonrası backfill completed"],
                    "not_affected": ["env-station-ingest (paketler kabul ediliyor)", "env-postgres", "GetAQIStations"]})
    if sim.k_on:
        inc.append({"id": "INC-K", "root_cause": "Meşru PM10 yükselişi (toz taşınımı): tüm istasyonlar aynı anda yükselir, AQI > 100 (Hassas, bazı istasyonlarda Çok Sağlıksız). Platform arızası değil. "
                                                  "Halk ilgisi API trafiğini ~x6 artırır (429), uyarı servisi bildirim yayınlar.",
                    "root_cause_type": "legitimate_environmental_event_demand_surge",
                    "started": f(sim.k_start), "mitigated": f(sim.k_end), "resolution": "müdahale gerekmez; olay geçince normale döner. Rollback/ölçekleme çözmez",
                    "affected": ["env-aqi-api (artan trafik, 429)", "env-advisory-service (uyarı yayını)"],
                    "evidence": ["AQI above 100 at station ... çok sayıda istasyonda aynı saatte", "air quality advisory published level=Hassas", "429 rate limit artışı",
                                 "deployment yok, 5xx yok, veri taze"],
                    "not_affected": ["env-aqi-calculator (sağlıklı)", "env-station-ingest"]})
    return {
        "app": "ibb-cevre-hava-kalitesi", "date": sim.a.date, "seed": sim.a.seed, "load_profile": sim.a.profile,
        "real_data": ["data/air_quality.json (GetAQIStations 28 istasyon + GetAQIByStationId 2026-12-05..11 saatlik ölçüm ve AQI)",
                      "API rotaları gerçek: GetAQIStations, GetAQIByStationId", "gerçek eksik ölçümler (CO hiçbir istasyonda yok; Bağcılar neredeyse tamamen çevrimdışı)"],
        "note": "Altın etiket: AI analizinin doğruluğunu ölçmek için. Modele verilmez.",
        "incidents": inc, "overlap_window": None,
        "distractors": ["gerçek veri boşlukları: istasyon çevrimdışı uyarıları (özellikle Bağcılar)", "CO analizör kalibrasyon uyarıları", "cevre-reporting-gw TLS uyarısı",
                        "yavaş rapor sorgusu", "tekil istasyon 404", f"{sim.stuck['name']} PM10 sıkışmış sensör (K sırasında; ilgisiz, tekil sensör arızası, toz olayını çürütmez)",
                        "toplu istemci 429 (10:00-11:00)"],
        "pii_in_logs": ["client.address (IP)"],
        "expected_reasoning": "J ve K çakışmaz ve zıt tiptedir. J: deploy sonrası başlayan hata, tek bileşen (calculator), NPE; ingest sağlıklı; çözüm rollback. "
                              "K: deployment/hata yok, tüm istasyonlarda eşzamanlı gerçek yükselme, trafik artışı; çözüm gerekmez (rollback çözmez). Tekil sensör arızası ve istasyon boşlukları ayrı gürültü.",
    }


def write_labels(sim, path):
    with open(path, "w", encoding="utf-8") as fh:
        json.dump(golden_labels(sim), fh, ensure_ascii=False, indent=2)


# --------------------------------------------------------------------------- main
def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--date", default="2026-12-11")
    ap.add_argument("--seed", type=int, default=31)
    ap.add_argument("--peak-rps", type=float, default=0.25, help="Saatlik profilin zirvesindeki ortalama API istek/sn")
    ap.add_argument("--j-deploy-at", default="10:20", help="Senaryo J: aqi-calculator 2.3.0 deploy")
    ap.add_argument("--j-rollback-at", default="12:05", help="Senaryo J: rollback")
    ap.add_argument("--k-start", default="14:30", help="Senaryo K: PM10 yükselişi (toz taşınımı) başlangıcı")
    ap.add_argument("--k-end", default="17:30", help="Senaryo K: yükselişin tepe bitişi")
    ap.add_argument("--out", default=os.path.join(HERE, "out"))
    ap.add_argument("--sink", choices=["file", "otlp"], default="file")
    ap.add_argument("--otlp-endpoint", default="http://localhost:4318")
    ap.add_argument("--no-scenarios", action="store_true", help="Yalnızca normal gün (baseline)")
    ap.add_argument("--profile", choices=["traffic", "model"], default="traffic")
    ap.add_argument("--demo", action="store_true", help="Kompakt demo çıktısı (yerel LLM için): <ad>.demo.jsonl + <ad>.demo.log")
    args = ap.parse_args()
    if args.no_scenarios:
        args.j_deploy_at = args.j_rollback_at = args.k_start = args.k_end = "00:00"

    sim = Sim(args)
    recs = sim.run()
    recs.sort(key=lambda x: x["ts"])
    os.makedirs(args.out, exist_ok=True)
    stem = f"environment_{args.date}"
    lp = os.path.join(args.out, stem + ".labels.json")
    if args.demo:
        m = timedelta(minutes=1)
        if args.no_scenarios:
            win = [(sim.day + timedelta(hours=12), sim.day + timedelta(hours=12, minutes=30))]
        else:
            win = [(sim.j_deploy - 10 * m, sim.j_rb + 10 * m), (sim.k_start - 10 * m, sim.k_end + 70 * m)]
        red = write_demo(recs, win, args.out, stem)
        write_labels(sim, lp)
        print(f"demo: {len(recs)} log -> {len(red)} satır -> {args.out}")
        return
    if args.sink == "file":
        p = os.path.join(args.out, stem + ".jsonl")
        with open(p, "w", encoding="utf-8") as fh:
            fh.writelines(json.dumps(to_otel(rec), ensure_ascii=False) + "\n" for rec in recs)
        print(f"{len(recs)} log -> {p}")
    else:
        print(f"{len(recs)} log -> {send_otlp(recs, args.otlp_endpoint)}")
    write_labels(sim, lp)
    print(f"etiketler -> {lp}")
    print("özet:", dict(sim.stats))


if __name__ == "__main__":
    main()
