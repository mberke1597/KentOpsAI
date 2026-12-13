#!/usr/bin/env python3
"""
İstanbulkart Mobil için sentetik ama gerçekçi log üretici (KentOps AI, 2. uygulama).

- Çıktı: OpenTelemetry Log Data Model alanlarıyla JSONL (+ isteğe bağlı OTLP/HTTP gönderimi).
- Servisler Go ile yazılmış kurgusal backend'dir (ibb-uygulama-secimi.md: "İstanbulkart Mobil = Go"):
  mobile-api -> wallet-service / topup-service / qr-service; paylaşılan Redis ve PostgreSQL.
- Senaryolar:
    B) banka POS geçidi (bank-pos-gateway) yavaşlaması/zaman aşımı: bakiye yükleme hataları, devre kesici,
       "para çekildi ama bakiye yüklenmedi" (PENDING_RECONCILE) vakaları. İSPARK senaryo B ile AYNI kök neden
       ailesidir; varsayılan zaman penceresi aynıdır (15:40-20), böylece iki script birlikte yüklenirse
       tek bir dış bağımlılık olayı iki servisi etkiler. Ayrı çalıştırıldığında tamamen bağımsızdır.
    D) qr-service v1.9.0 deployment'ı sabah zirvesinde Redis QR token anahtarlarını TTL'siz yazar;
       bellek dolar (noeviction), yazma komutları OOM ile reddedilir; QR üretimi ve doğrulaması çöker.
       Rollback tek başına çözmez, Redis'i temizlemek (UNLINK) gerekir.
    Gürültü) zararsız uyarılar: yetersiz bakiye, saat sapması, kara liste kart, goroutine uyarısı, FCM 503...
- Tamamen deterministiktir (--seed). Servis topolojisi, sınıf adları, ücret tarifeleri KURGUDUR; BELBİM/İBB'nin
  gerçek iç sistemlerini yansıttığı iddia edilmez. Kişisel veriler rastgele üretilmiştir.

Kullanım:
    python generate_istanbulkart.py --date 2026-12-11 --out out/
    python generate_istanbulkart.py --no-scenarios --out out/baseline/
    python generate_istanbulkart.py --sink otlp --otlp-endpoint http://localhost:4318
"""
import argparse
import json
import os
import sys
import uuid
from collections import defaultdict
from datetime import datetime, timedelta
from typing import ClassVar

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

SVC = "istanbulkart-"
# Kurgusal ücret tarifesi (TRY). Gerçek BELBİM tarifesi DEĞİLDİR; yalnızca log gerçekçiliği içindir.
MODES = [  # (mode, ağırlık, ücret, hat kodları)
    ("bus", 0.55, 20.00, ["34", "34G", "500T", "15F", "59R", "146", "25G", "E-10", "76D", "11ÜS"]),
    ("metro", 0.25, 22.00, ["M1A", "M2", "M4", "M5", "M7", "M9"]),
    ("metrobus", 0.10, 24.50, ["34"]),
    ("tram", 0.06, 20.00, ["T1", "T4", "T5"]),
    ("marmaray", 0.04, 28.50, ["B1"]),
]
TOPUP_AMOUNTS = [(50, .22), (100, .30), (150, .08), (200, .20), (250, .05), (300, .07), (500, .08)]


def ik_card(r):
    """Kurgusal İstanbulkart numarası (16 hane, rastgele)."""
    d = "5" + "".join(str(r.randint(0, 9)) for _ in range(15))
    return " ".join(d[i:i + 4] for i in range(0, 16, 4))


def bank_card(r):
    return f"{r.choice(['4543', '5406', '5528', '4025'])}-{r.randint(1000, 9999)}-****-{r.randint(1000, 9999)}"


SCENARIOS = (
    {"id": "D", "title": "senaryo D",
     "params": {"duration_min": 30, "fill_min": 15}},
    {"id": "B", "title": "senaryo B", "params": {"duration_min": 25}},
)
GITOPS_FILL_MIN = 0.25                             # GitOps modu: Redis ~15 sn'de dolar (canlı demoda alarm hızlı gelir)
GITOPS_PROFILE_FLOOR = 0.5                         # GitOps modu: yük profili bu değerin altına inmez (demo saatten bağımsız alarm üretir)
RELEASE_SERVICE = "istanbulkart-qr-service"     # GitOps sürüm izleme: loggen'in dinlediği servis adı (LOGGEN_RELEASE_URL)
ACTIONS = {"D": ("redis-purge", "rollback", "reset")}


class Sim:
    def __init__(self, a):
        self.a = a
        self.r = Rng(a.seed)
        self.sink = Sink()
        d = datetime.strptime(a.date, "%Y-%m-%d").replace(tzinfo=TZ)
        self.day = d
        self.profile = build_profile(a.profile, d.weekday())
        self.base_profile = self.profile
        t = lambda hm: d + timedelta(hours=int(hm[:2]), minutes=int(hm[3:]))
        self.qr_deploy, self.qr_rb, self.qr_purge = t(a.qr_deploy_at), t(a.qr_rollback_at), t(a.qr_purge_at)
        self.gw_start, self.gw_end = t(a.gw_start), t(a.gw_end)
        mk = lambda svc, n, h: [f"{svc}-{h}-{self.r.hexid(5)}" for _ in range(n)]
        self.pods = {
            "mobile-api": mk("istanbulkart-mobile-api", 3, "6b8f7c9d4"),
            "wallet-service": mk("istanbulkart-wallet-service", 3, "5d7c8b6f9"),
            "topup-service": mk("istanbulkart-topup-service", 2, "7f9d6c8b5"),
        }
        self.qr_old = mk("istanbulkart-qr-service", 3, "68c5d7f9b")
        self.qr_new = mk("istanbulkart-qr-service", 3, "7b9f4d8c6")      # v1.9.0 ReplicaSet
        self.qr_rbk = mk("istanbulkart-qr-service", 3, "68c5d7f9b")      # rollback sonrası eski RS'in yeni pod'ları
        # Redis bellek modeli
        self.redis_max = 512 * 1024 * 1024
        self.redis_base = int(self.redis_max * 0.58)
        self.qr_leaked, self.redis_full, self.purged = 0, False, False
        self.oom_rejects = 0
        self.gitops, self.rb_done, self.release_seen = False, False, None
        self._timer_params()
        self.setup_redis_model()
        # devre kesici (topup -> bank gw), sony/gobreaker benzeri
        self.cb_state, self.cb_open_until, self.cb_window = "closed", None, []
        self.pending_reconcile = []
        self.stats = defaultdict(int)
        self.cur = None
        # follow modu: rollback ve mutabakat olayları gün başında değil, zamanı gelince üretilir
        self.lazy = bool(getattr(a, "follow", False))
        self.rollback_pending = False
        self.recon_pending = self.lazy and self.gw_end > self.gw_start

    def setup_redis_model(self):
        self.cap = self.compute_cap()
        headroom = self.redis_max - self.redis_base - int(self.redis_max * 0.004)
        self.keys_per_gen = max(1.0, headroom / (1100.0 * max(1, self.cap)))   # 1 gerçek üretim ~ N üretim ortamı anahtarı
        self.bytes_per_gen = headroom / max(1, self.cap)

    def _timer_params(self):
        """Zamanlayıcı (varsayılan) mod zamanlaması. Çıktı bu değerlerle bit-bit aynıdır (golden hash testi)."""
        self.min_cap, self.warm_s = 10, 120
        self.pod_off = tuple(25 * (i + 1) + 40 for i in range(3))     # (65, 90, 115) sn
        self.pod_start_off = (25, 50, 75)
        self.rollout_done = timedelta(minutes=2, seconds=9)
        self.pipeline_lead = timedelta(minutes=4)

    def _gitops_params(self):
        """GitOps modu: hızlı, tek seferlik zamanlama (gerçek kümedeki rollout süresine yakın)."""
        self.min_cap, self.warm_s = 1, 0
        self.pod_off = (5, 10, 15)
        self.pod_start_off = (2, 7, 12)
        self.rollout_done = timedelta(seconds=20)
        self.pipeline_lead = timedelta(seconds=30)
        self.profile = [max(x, GITOPS_PROFILE_FLOOR) for x in self.base_profile]

    # ------------------------------------------------------------------ yardımcılar
    def qr_scenario(self):
        return self.qr_deploy < self.qr_rb

    def compute_cap(self):
        """Redis'in dolması için gereken QR üretim sayısı: fill_min dakikada beklenen üretim sayısı."""
        if not self.qr_scenario():
            return 1
        total, t = 0.0, self.qr_deploy + timedelta(seconds=self.warm_s)
        end = self.qr_deploy + timedelta(minutes=self.a.fill_min)
        while t < end:
            total += self.a.peak_rps * lerp_profile(self.profile, t) * 60 * self.ROUTE_P["qr"]
            t += timedelta(minutes=1)
        return max(self.min_cap, int(total))

    def qr_pods(self, t):
        """(pod, sürüm) üçlüsü; rolling update'te slot slot geçiş."""
        out = []
        for i in range(3):
            rd = timedelta(seconds=self.pod_off[i])
            if t < self.qr_deploy + rd:
                out.append((self.qr_old[i], "1.8.6"))
            elif t < self.qr_rb + rd:
                out.append((self.qr_new[i], "1.9.0"))
            else:
                out.append((self.qr_rbk[i], "1.8.6"))
        return out

    def res(self, svc, pod=None, ver=None):
        versions = {"mobile-api": "5.3.1", "wallet-service": "2.7.3", "topup-service": "1.15.0", "qr-service": ver or "1.8.6",
                    "redis": "7.2.4", "postgres": "15.6", "cicd": "1.0", "settlement-job": "1.3.0", "reconcile-job": "1.3.0"}
        langs = {"redis": "c", "postgres": "postgresql", "cicd": "argo"}
        pod = pod or f"{SVC}{svc}-0"
        return {"service.name": SVC + svc, "service.namespace": "istanbulkart", "service.version": versions[svc],
                "service.instance.id": pod, "k8s.pod.name": pod, "k8s.namespace.name": "istanbulkart-prod",
                "k8s.cluster.name": "ibb-prod-ist-1", "deployment.environment": "production",
                "telemetry.sdk.language": langs.get(svc, "go"), "host.name": f"node-{pod.split('-')[-1][:3]}"}

    def gw_factor(self, t):
        """0 = sağlıklı, 1 = tamamen yanıtsız (rampa yukarı/aşağı)."""
        if not (self.gw_start <= t < self.gw_end):
            return 0.0
        x = (t - self.gw_start).total_seconds() / (self.gw_end - self.gw_start).total_seconds()
        return min(1.0, x / 0.12) * min(1.0, (1 - x) / 0.2)

    def emit(self, t, svc, sev, body, res, trace=None, span=None, **attrs):
        self.sink.emit(t, SVC + svc, sev, body, res, trace, span, **attrs)

    # ------------------------------------------------------------------ ana döngü
    ROUTES = (("GET", "/v1/cards/{id}/balance", .30, "balance"), ("POST", "/v1/qr", .27, "qr"),
              ("POST", "/v1/topups", .09, "topup"), ("GET", "/v1/cards/{id}/transactions", .16, "txns"),
              ("GET", "/v1/me/cards", .14, "cards"), ("POST", "/v1/cards", .04, "link"))
    ROUTE_P: ClassVar[dict] = {"balance": .30, "qr": .27, "topup": .09, "txns": .16, "cards": .14, "link": .04}

    def run(self):
        for _ in self.run_iter():
            pass
        self.cur = None
        if not self.lazy:
            self.emit_reconciliation()
        return self.sink.recs

    def run_iter(self):
        """Simülasyonu dakika dakika üretir; her dakika sonunda o dakikanın başlangıcını yield eder (dosya modu hepsini tüketir)."""
        r, a = self.r, self.a
        self.cur = self.day
        if self.qr_scenario():
            self.emit_qr_deploy_events()
        t, end = self.day, self.day + timedelta(days=1)
        while t < end:
            self.cur = t
            lam = a.peak_rps * lerp_profile(self.profile, t) * 60 * r.uniform(0.85, 1.15)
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
        """Gecikmeli olaylar zamanı gelince üretilir: D'de rollback olayları, B'de toparlanma (mutabakat) olayları."""
        if self.rollback_pending and t >= self.qr_rb - timedelta(minutes=2):
            self.emit_qr_rollback_events()
            self.rollback_pending = False
        if self.recon_pending and t >= self.gw_end:
            self.emit_reconciliation()
            self.pending_reconcile = []
            self.recon_pending = False

    def start_scenario(self, sid, cursor, duration_min=None, fill_min=None):
        """Dönen: {start, end, params}. D: yeni sürüm yayınlanır, Redis dolar, rollback + purge. B: banka geçidi bozulur."""
        self.cur = cursor
        if sid == "D":
            self._timer_params()
            self.gitops, self.rb_done = False, False
            self.a.fill_min = int(fill_min or 15)
            self.qr_deploy = cursor + timedelta(minutes=4)
            self.qr_rb = self.qr_deploy + timedelta(minutes=float(duration_min or 30))
            self.qr_purge = self.qr_rb + timedelta(minutes=6)
            self.qr_leaked, self.redis_full, self.purged, self.oom_rejects = 0, False, False, 0
            self.setup_redis_model()
            self.emit_qr_deploy_start()
            self.rollback_pending = True
            return {"start": self.qr_deploy, "end": self.qr_purge,
                    "params": {"duration_min": (self.qr_rb - self.qr_deploy).total_seconds() / 60, "fill_min": self.a.fill_min}}
        if sid == "B":
            dur = float(duration_min or 25)
            self.gw_start, self.gw_end = cursor, cursor + timedelta(minutes=dur)
            self.recon_pending = True
            return {"start": self.gw_start, "end": self.gw_end, "params": {"duration_min": dur}}
        raise ValueError(sid)

    def stop_scenario(self, sid, cursor):
        """Senaryoyu erkenden bitirir: D'de hemen rollback, ardından purge; B'de banka geçidi toparlanır."""
        self.cur = cursor
        if sid == "D":
            self.qr_rb = max(cursor + timedelta(minutes=2), self.qr_deploy + timedelta(minutes=1))
            self.qr_purge = self.qr_rb + timedelta(minutes=3)
            return {"end": self.qr_purge}
        self.gw_end = max(cursor + timedelta(minutes=1), self.gw_start + timedelta(minutes=1))
        return {"end": self.gw_end}

    def scenario_labels(self, sid):
        """Bu çalıştırmanın altın etiketi (gerçek zamanlarla). Log akışına GİRMEZ."""
        return next(i for i in golden_labels(self)["incidents"] if i["id"].endswith("-" + sid) or i["id"] == sid)

    # ------------------------------------------------------------------ deployment ve Redis olayları (senaryo D)
    def emit_qr_deploy_events(self):
        """Dosya modu / zamanlanmış senaryo: deployment ve rollback olayları birlikte (Rng sırası değişmez)."""
        self.emit_qr_deploy_start()
        self.emit_qr_rollback_events()

    def emit_qr_deploy_start(self):
        r = self.r
        d = self.qr_deploy
        cicd = self.res("cicd")
        self.emit(d - self.pipeline_lead, "cicd", "INFO",
                  "Pipeline istanbulkart-qr-service#217 succeeded: image registry.ibb.local/istanbulkart/qr-service:1.9.0 pushed", cicd,
                  **{"deployment.id": "dep-217", "git.commit": "c41e7d2",
                     "git.subject": "qr-service: simplify token store, plain SET (janitor handles cleanup, perf)",
                     "git.author_team": "istanbulkart-backend"})
        self.emit(d, "cicd", "INFO", "Rolling update started: deployment/istanbulkart-qr-service 1.8.6 -> 1.9.0 (maxUnavailable=1, replicas=3)", cicd,
                  **{"deployment.id": "dep-217", "k8s.deployment.name": "istanbulkart-qr-service"})
        for i in range(3):
            ts = d + timedelta(seconds=self.pod_start_off[i] + r.random() * 5)
            self.emit(ts, "qr-service", "INFO",
                      "qr-service starting version=1.9.0 go=1.22.5 flags={token_store:plain_set janitor:false} redis=istanbulkart-redis:6379",
                      self.res("qr-service", self.qr_new[i], "1.9.0"), **{"deployment.id": "dep-217", "log.logger": "main"})
        self.emit(d + self.rollout_done, "cicd", "INFO",
                  "Rollout complete: deployment/istanbulkart-qr-service 3/3 replicas ready (1.9.0)", cicd, **{"deployment.id": "dep-217"})

    def emit_qr_rollback_events(self, gitops=False, forced=False):
        r = self.r
        rb = self.qr_rb
        cicd = self.res("cicd")
        if gitops:
            body = "GitOps sync: ibb/city-manifests main, 1.9.0 -> 1.8.6" + (" (rollback triggered manually by demo operator)" if forced else "")
            self.emit(rb, "cicd", "INFO", body, cicd, **{"deployment.id": "dep-218", "actor": "argocd"})
        else:
            self.emit(rb - timedelta(minutes=2), "cicd", "WARN",
                      "Manual rollback requested by oncall (reason: QR generation failing, redis OOM on istanbulkart-redis)", cicd,
                      **{"deployment.id": "dep-218", "actor": "oncall-istanbulkart"})
        self.emit(rb, "cicd", "INFO", "Rolling update started: deployment/istanbulkart-qr-service 1.9.0 -> 1.8.6 (rollback of dep-217)", cicd,
                  **{"deployment.id": "dep-218"})
        for i in range(3):
            self.emit(rb + timedelta(seconds=self.pod_start_off[i] + r.random() * 5), "qr-service", "INFO",
                      "qr-service starting version=1.8.6 go=1.22.5 flags={token_store:set_ex janitor:false} redis=istanbulkart-redis:6379",
                      self.res("qr-service", self.qr_rbk[i], "1.8.6"), **{"deployment.id": "dep-218", "log.logger": "main"})

    def redis_purge(self, t, actor="oncall-istanbulkart"):
        """Operatör, TTL'siz kalan qr:tok:* anahtarlarını siler; bellek boşalır."""
        freed_keys = int(self.qr_leaked * self.keys_per_gen)
        mb = self.qr_leaked * self.bytes_per_gen / 1048576
        rs = self.res("redis", f"{SVC}redis-0")
        self.emit(t - timedelta(seconds=40), "redis", "INFO",
                  f"client list: {actor}@10.42.9.14 cmd=scan match=qr:tok:* count=1000 (keys without TTL: ttl=-1)", rs,
                  **{"db.system": "redis", "actor": actor})
        self.emit(t, "redis", "WARN",
                  f"purge: UNLINK qr:tok:* (ttl=-1) removed {freed_keys} keys, freed {mb:.1f}MB (requested by {actor})", rs,
                  **{"db.system": "redis", "actor": actor})
        self.qr_leaked, self.redis_full, self.purged = 0, False, True

    # ------------------------------------------------------------------ GitOps modu (senaryo D, gerçek sürüm izleme)
    def _timer_active(self, cursor):
        return self.qr_scenario() and not self.gitops and cursor < self.qr_purge

    def on_release(self, service, version, cursor):
        """Anchor sürümü (level-triggered). None: no-op. Aksi halde {"sid","event","info"}."""
        if service != RELEASE_SERVICE or version == self.release_seen:
            return None
        self.release_seen = version
        self.cur = cursor
        if version.startswith("1.9.") and not self.gitops and not self._timer_active(cursor):
            return {"sid": "D", "event": "start", "info": self._gitops_start(cursor)}
        if version.startswith("1.8.") and self.gitops and not self.rb_done:
            return {"sid": "D", "event": "rollback", "info": self._gitops_rollback(cursor)}
        return None

    def _gitops_start(self, cursor):
        self._gitops_params()
        self.gitops, self.rb_done = True, False
        far = self.day + timedelta(days=2)               # sentinel: zamanlayıcı yok
        self.a.fill_min = GITOPS_FILL_MIN
        self.qr_deploy, self.qr_rb, self.qr_purge = cursor, far, far
        self.qr_leaked, self.redis_full, self.purged, self.oom_rejects = 0, False, False, 0
        self.setup_redis_model()
        self.emit_qr_deploy_start()
        self.rollback_pending = False
        return {"start": cursor, "end": far, "params": {"duration_min": 0, "fill_min": GITOPS_FILL_MIN}, "mode": "gitops"}

    def _gitops_rollback(self, cursor, forced=False):
        self.qr_rb, self.rb_done = cursor, True           # purge PLANLANMAZ; Redis dolu kalır
        self.emit_qr_rollback_events(gitops=True, forced=forced)
        return {"mode": "gitops"}

    def _gitops_close(self, cursor):
        self.gitops, self.qr_purge = False, cursor

    def _gitops_reset(self, cursor):
        if self.qr_leaked or self.redis_full:
            self.redis_purge(cursor, actor="reset")
        self.qr_deploy = self.qr_rb = self.qr_purge = self.day
        self.qr_leaked, self.redis_full, self.purged, self.oom_rejects = 0, False, False, 0
        self.gitops, self.rb_done, self.release_seen, self.rollback_pending = False, False, None, False
        self._timer_params()
        self.profile = self.base_profile
        self.setup_redis_model()
        return {"end": cursor, "mode": "reset"}

    def scenario_action(self, sid, name, cursor, actor="operator", **_):
        """KeyError: bilinmeyen eylem (404). ValueError: reddedildi (409)."""
        if sid != "D" or name not in ACTIONS["D"]:
            raise KeyError(name)
        self.cur = cursor
        if name == "reset":
            return self._gitops_reset(cursor)
        if not self.gitops:
            raise ValueError("gitops modunda etkin bir D çalıştırması yok")
        if name == "redis-purge":
            self.redis_purge(cursor, actor=actor)
            info = {"mode": "gitops"}
            if self.rb_done:                               # rollback + purge tamam: çalıştırma kapanır
                self._gitops_close(cursor)
                info["end"] = cursor
            return info
        if self.rb_done:                                   # name == "rollback"
            raise ValueError("rollback zaten yapıldı")
        return self._gitops_rollback(cursor, forced=True)

    # ------------------------------------------------------------------ periyodik / yan işler
    def redis_state(self):
        """(used_bytes, keys, expires) — gerçek üretim ölçeğine çevrilmiş görünüm."""
        live = int(self.a.peak_rps * 60 * self.ROUTE_P["qr"] * 90 / 60 * 400)       # TTL'li canlı token + replay anahtarları
        base_keys = 38000 + live
        frac = min(1.0, self.qr_leaked / max(1, self.cap))
        used = int(self.redis_base + frac * (self.redis_max - self.redis_base - self.redis_max * 0.004)
                   + (self.redis_max * 0.004 if self.redis_full else 0))
        keys = base_keys + int(self.qr_leaked * self.keys_per_gen)
        return used, keys, base_keys - int(base_keys * 0.02)

    def periodic(self, t):
        r = self.r
        used, keys, expires = self.redis_state()
        rs = self.res("redis", f"{SVC}redis-0")
        pct = used / self.redis_max * 100
        sev = "INFO" if pct < 85 else ("WARN" if pct < 99.5 else "ERROR")
        extra = f" oom_rejected_commands={self.oom_rejects}" if self.oom_rejects else ""
        self.emit(t + timedelta(seconds=r.random() * 3), "redis", sev,
                  f"memory watch: used_memory={used / 1048576:.1f}MB maxmemory={self.redis_max // 1048576}MB ({pct:.0f}%) "
                  f"db0 keys={keys} expires={expires} evicted_keys=0 policy=noeviction{extra}", rs,
                  **{"db.system": "redis", "redis.used_memory_bytes": used, "redis.maxmemory_bytes": self.redis_max,
                     "redis.keys": keys, "redis.expires": expires, "redis.oom_rejected": self.oom_rejects,
                     "log.logger": "redis_watch"})
        self.oom_rejects = 0
        if self.redis_full and r.random() < 0.25:
            self.emit(t + timedelta(seconds=r.randint(0, 59)), "redis", "WARN",
                      "# Can't save in background: fork: Cannot allocate memory", rs, **{"db.system": "redis", "log.logger": "redis.server"})
        if t.minute % 5 == 0:
            for pod, ver in self.qr_pods(t):
                if ver == "1.9.0":
                    self.emit(t + timedelta(seconds=r.randint(0, 20)), "qr-service", "INFO",
                              "qr janitor: feature flag qr.janitor.enabled=false, expiry sweep skipped (scanned=0)",
                              self.res("qr-service", pod, ver), **{"log.logger": "qr.janitor"})
        if self.qr_scenario() and not self.purged and t >= self.qr_purge:
            self.redis_purge(t)

    def background(self, t):
        r = self.r
        # gece 02:00 mutabakat işi
        if t.hour == 2 and t.minute == 0:
            rs = self.res("settlement-job", f"{SVC}settlement-job-28391{r.randint(100, 999)}-q7x2d")
            n = r.randint(180000, 260000)
            self.emit(t, "settlement-job", "INFO", "daily settlement started business_date=" + (t - timedelta(days=1)).strftime("%Y-%m-%d"), rs,
                      **{"log.logger": "settlement"})
            self.emit(t + timedelta(minutes=14, seconds=r.randint(0, 50)), "settlement-job", "INFO",
                      f"daily settlement finished ledger_entries={n} mismatches={r.randint(0, 3)} duration=14m12s", rs, **{"log.logger": "settlement"})
        # Go'ya özgü gürültü: goroutine uyarısı (zararsız)
        if r.random() < 0.015:
            svc = r.choice(["mobile-api", "wallet-service"])
            self.emit(t + timedelta(seconds=r.randint(0, 59)), svc, "WARN",
                      f"goroutine count high: {r.randint(4020, 5200)} (threshold 4000), no leak suspected (stable over 10m)",
                      self.res(svc, r.choice(self.pods[svc])), **{"log.logger": "runtime.monitor"})
        if r.random() < 0.008:
            self.emit(t + timedelta(seconds=r.randint(0, 59)), "mobile-api", "WARN",
                      "TLS certificate for upstream istanbul-senin-sso expires in 18 days", self.res("mobile-api", r.choice(self.pods["mobile-api"])),
                      **{"peer.service": "istanbul-senin-sso"})
        if r.random() < 0.05:
            self.emit(t + timedelta(seconds=r.randint(0, 59)), "mobile-api", "ERROR",
                      r.choice(["upstream error: read tcp 10.42.3.17:48212->10.43.8.4:8080: read: connection reset by peer (wallet-service)",
                                "proxy: write: broken pipe while streaming response to client",
                                "sso introspect failed: Get \"https://sso.istanbulsenin.istanbul/introspect\": EOF"]),
                      self.res("mobile-api", r.choice(self.pods["mobile-api"])),
                      **{"error.type": r.choice(["ECONNRESET", "EPIPE", "EOF"])})
        if r.random() < 0.03:
            self.emit(t + timedelta(seconds=r.randint(0, 59)), "topup-service", "ERROR",
                      "push notification delivery failed: FCM responded 503 Service Unavailable (will retry in 60s)",
                      self.res("topup-service", r.choice(self.pods["topup-service"])),
                      **{"log.logger": "notify.push", "error.type": "FcmUnavailable", "peer.service": "fcm"})
        # postgres: rapor sorgusu yavaş (ilgisiz gürültü) ve autovacuum
        if r.random() < 0.02:
            self.emit(t + timedelta(seconds=r.randint(0, 59)), "postgres", "WARN",
                      f"duration: {r.randint(1100, 3400)}.{r.randint(100, 999)} ms  statement: SELECT date_trunc('hour', created_at), count(*) FROM ledger_entries "
                      "WHERE created_at > now() - interval '7 days' GROUP BY 1",
                      self.res("postgres", f"{SVC}postgres-0"), **{"db.name": "istanbulkart", "db.user": "report_ro"})
        if r.random() < 0.01:
            self.emit(t + timedelta(seconds=r.randint(0, 59)), "postgres", "INFO",
                      f"automatic vacuum of table \"istanbulkart.public.ledger_entries\": index scans: 1, pages: 0 removed, tuples: {r.randint(2000, 9000)} removed",
                      self.res("postgres", f"{SVC}postgres-0"), **{"db.name": "istanbulkart"})

    # ------------------------------------------------------------------ istek
    def request(self, t, retry_of=None):
        r = self.r
        self.stats["requests"] += 1
        x, acc = r.random(), 0
        for m, route, w, key in self.ROUTES:
            acc += w
            if x <= acc:
                break
        if retry_of and retry_of.get("key"):          # yeniden deneme aynı rotayı çağırır
            m, route, w, key = next(q for q in self.ROUTES if q[3] == retry_of["key"])
        trace, span = r.hexid(32), r.hexid(16)
        bres = self.res("mobile-api", r.choice(self.pods["mobile-api"]))
        card = retry_of["card"] if retry_of else ik_card(r)
        user = retry_of["user"] if retry_of else "u_" + r.hexid(10)
        client = r.choices(["android", "ios"], [0.6, 0.4])[0]
        path = route.replace("{id}", "c_" + card.replace(" ", "")[-6:])
        common = {"http.request.method": m, "http.route": route, "url.path": path, "client.type": client,
                  "app.version": r.choice(["5.3.1", "5.3.1", "5.3.0", "5.2.4"]), "enduser.id": user}
        ctx = {"t": t, "trace": trace, "span": span, "bres": bres, "common": common, "card": card, "user": user, "key": key}
        self.emit(t, "mobile-api", "INFO", f"incoming request {m} {path}", bres, trace, span, **{**common, "client.address": client_ip(r)})
        sso = max(7, r.lognorm(20, 0.45))
        t1 = t + timedelta(milliseconds=3 + sso)
        if r.random() < 0.012:
            self.emit(t1, "mobile-api", "WARN", "token validation failed: access token expired", bres, trace, span,
                      **{**common, "peer.service": "istanbul-senin-sso", "error.type": "TokenExpired", "http.response.status_code": 401})
            self.finish(t1 + timedelta(milliseconds=2), ctx, 401, sso + 5)
            return
        self.emit(t1, "mobile-api", "DEBUG", "token validated via istanbul-senin-sso (cache=miss)", bres, trace, span,
                  **{**common, "peer.service": "istanbul-senin-sso", "duration_ms": int(sso)})
        ctx["t"] = t1
        getattr(self, "route_" + key)(ctx, retry_of)

    def finish(self, t, ctx, status, dur_ms, err=None):
        c = ctx["common"]
        sev = "INFO" if status < 400 else ("WARN" if status < 500 else "ERROR")
        attrs = {**c, "http.response.status_code": status, "duration_ms": int(dur_ms)}
        if err:
            attrs["error.type"] = err
        self.emit(t, "mobile-api", sev, f"request completed {c['http.request.method']} {c['url.path']} {status} {int(dur_ms)}ms",
                  ctx["bres"], ctx["trace"], ctx["span"], **attrs)
        self.stats[str(status)] += 1

    def up_warn(self, t, ctx, peer, code):
        self.emit(t, "mobile-api", "WARN", f"upstream {SVC}{peer} returned {code}", ctx["bres"], ctx["trace"], ctx["span"],
                  **{**ctx["common"], "peer.service": SVC + peer, "http.response.status_code": code})

    # ------------------------------------------------------------------ basit rotalar
    def route_cards(self, ctx, _):
        r, t = self.r, ctx["t"]
        pod = r.choice(self.pods["wallet-service"])
        sp, d = r.hexid(16), r.lognorm(28, 0.4)
        self.emit(t + timedelta(milliseconds=4), "wallet-service", "DEBUG", f"list cards user={ctx['user']} count={r.choice([1, 1, 1, 2, 3])}",
                  self.res("wallet-service", pod), ctx["trace"], sp,
                  **{"log.logger": "wallet.http", "duration_ms": int(d), "db.system": "postgresql"})
        self.finish(t + timedelta(milliseconds=d + 18), ctx, 200, d + 40)

    def route_txns(self, ctx, _):
        r, t = self.r, ctx["t"]
        pod = r.choice(self.pods["wallet-service"])
        sp, d = r.hexid(16), r.lognorm(48, 0.45)
        self.emit(t + timedelta(milliseconds=4), "wallet-service", "DEBUG",
                  f"query ledger card={ctx['card']} limit=20 rows={r.randint(0, 20)} in {int(d)}ms", self.res("wallet-service", pod),
                  ctx["trace"], sp, **{"log.logger": "wallet.ledger", "duration_ms": int(d), "db.system": "postgresql"})
        self.finish(t + timedelta(milliseconds=d + 18), ctx, 200, d + 40)

    def route_link(self, ctx, _):
        r, t = self.r, ctx["t"]
        wres = self.res("wallet-service", r.choice(self.pods["wallet-service"]))
        sp, ph = r.hexid(16), phone(r)
        self.emit(t + timedelta(milliseconds=6), "wallet-service", "INFO",
                  f"card link requested card_no=\"{ctx['card']}\" tckn={tckn(r)} phone={ph}", wres, ctx["trace"], sp,
                  **{"log.logger": "wallet.cards", "card.no": ctx["card"]})
        sms = r.lognorm(320, 0.5)
        slow = r.random() < 0.03
        if slow:
            sms += r.uniform(2500, 4500)
            self.emit(t + timedelta(milliseconds=sms), "wallet-service", "WARN",
                      f"sms-otp-gateway slow response {int(sms)}ms (p95 budget 1200ms)", wres, ctx["trace"], sp,
                      **{"log.logger": "wallet.otp", "peer.service": "sms-otp-gateway", "duration_ms": int(sms)})
        self.emit(t + timedelta(milliseconds=sms + 5), "wallet-service", "INFO", f"OTP sent to {ph} (expires in 180s)", wres, ctx["trace"], sp,
                  **{"log.logger": "wallet.otp", "peer.service": "sms-otp-gateway", "duration_ms": int(sms)})
        self.finish(t + timedelta(milliseconds=sms + 40), ctx, 202, sms + 60)

    # ------------------------------------------------------------------ bakiye (Redis önbellek)
    def route_balance(self, ctx, _):
        r, t = self.r, ctx["t"]
        pod = r.choice(self.pods["wallet-service"])
        wres = self.res("wallet-service", pod)
        sp = r.hexid(16)
        full = self.redis_full
        hit = r.random() < (0.50 if full else 0.82)       # önbellek yazılamayınca isabet oranı düşer
        if hit:
            d = r.lognorm(5, 0.4)
            self.emit(t + timedelta(milliseconds=3), "wallet-service", "DEBUG", f"balance cache hit card={ctx['card']}", wres, ctx["trace"], sp,
                      **{"log.logger": "wallet.cache", "cache.hit": True, "duration_ms": int(d)})
        else:
            d = r.lognorm(26, 0.4)
            self.emit(t + timedelta(milliseconds=d), "wallet-service", "DEBUG",
                      f"balance cache miss card={ctx['card']}, loaded from postgres in {int(d)}ms", wres, ctx["trace"], sp,
                      **{"log.logger": "wallet.cache", "cache.hit": False, "duration_ms": int(d), "db.system": "postgresql"})
            if full:
                self.oom_rejects += 1
                self.emit(t + timedelta(milliseconds=d + 2), "wallet-service", "WARN",
                          "balance cache set skipped (fail-open): OOM command not allowed when used memory > 'maxmemory'.", wres, ctx["trace"], sp,
                          **{"log.logger": "wallet.cache", "error.type": "redis.OOMError", "db.system": "redis", "peer.service": SVC + "redis"})
        self.finish(t + timedelta(milliseconds=d + 20), ctx, 200, d + 42)

    # ------------------------------------------------------------------ QR üretimi (senaryo D)
    def route_qr(self, ctx, retry_of):
        r, t = self.r, ctx["t"]
        pod, ver = r.choice(self.qr_pods(t))
        qres = self.res("qr-service", pod, ver)
        sp = r.hexid(16)
        jti = r.hexid(20)
        tr = ctx["trace"]
        # bakiye ön kontrolü
        balance = max(0.0, r.lognorm(95, 0.9))
        if r.random() < 0.04:
            balance = r.uniform(0, 12)
        self.emit(t + timedelta(milliseconds=8), "qr-service", "DEBUG", f"wallet balance precheck card={ctx['card']} balance={balance:.2f} min_fare=20.00",
                  qres, tr, sp, **{"log.logger": "qr.precheck", "peer.service": SVC + "wallet-service", "duration_ms": 9})
        if balance < 20.0:
            self.emit(t + timedelta(milliseconds=14), "qr-service", "WARN", f"qr token refused: insufficient balance card={ctx['card']} balance={balance:.2f}",
                      qres, tr, sp, **{"log.logger": "qr.issue", "error.type": "InsufficientBalance", "http.response.status_code": 402})
            self.finish(t + timedelta(milliseconds=30), ctx, 402, 48, "InsufficientBalance")
            return
        ttl = "none" if ver == "1.9.0" else "90s"
        self.emit(t + timedelta(milliseconds=18), "qr-service", "DEBUG",
                  f"redis cmd: SET qr:tok:{jti} <payload 412B> ttl={ttl}", qres, tr, sp,
                  **{"log.logger": "qr.store", "db.system": "redis", "db.operation": "SET", "redis.ttl": ttl})
        if self.redis_full:
            self.oom_rejects += 1
            d = r.lognorm(9, 0.3)
            self.emit(t + timedelta(milliseconds=18 + d), "qr-service", "ERROR",
                      f"redis SET qr:tok:{jti} failed: OOM command not allowed when used memory > 'maxmemory'.", qres, tr, sp,
                      **{"log.logger": "qr.store", "error.type": "redis.OOMError", "db.system": "redis", "db.operation": "SET",
                         "peer.service": SVC + "redis"})
            self.emit(t + timedelta(milliseconds=18 + d + 2), "qr-service", "ERROR",
                      f"qr generation failed card={ctx['card']}: token store unavailable", qres, tr, sp,
                      **{"log.logger": "qr.issue", "error.type": "TokenStoreUnavailable", "http.response.status_code": 500})
            self.up_warn(t + timedelta(milliseconds=18 + d + 6), ctx, "qr-service", 500)
            self.finish(t + timedelta(milliseconds=18 + d + 10), ctx, 502, 60 + d, "UpstreamError")
            self.stats["qr_fail"] += 1
            if not (retry_of or {}).get("is_retry") and r.random() < 0.4:     # kullanıcı tekrar dener
                self.request_retry(t + timedelta(seconds=r.uniform(2, 7)), ctx)
            return
        d = r.lognorm(7, 0.35)
        gitops_fill = self.gitops and getattr(self.a, "gitops_oom", "on") == "on"   # off: GitOps D yalnızca sürüm olayı, OOM/5xx yok
        if ver == "1.9.0" and self.qr_scenario() and self.qr_deploy <= t and (gitops_fill or (not self.gitops and t < self.qr_purge)):
            self.qr_leaked += 1
            if self.qr_leaked >= self.cap:
                self.redis_full = True
        self.emit(t + timedelta(milliseconds=18 + d), "qr-service", "INFO",
                  f"qr token issued jti={jti} card={ctx['card']} exp_in=90s", qres, tr, sp,
                  **{"log.logger": "qr.issue", "qr.jti": jti, "duration_ms": int(18 + d), "card.no": ctx["card"]})
        self.finish(t + timedelta(milliseconds=18 + d + 22), ctx, 201, 18 + d + 45)
        if r.random() < 0.85:
            self.validate(t + timedelta(seconds=r.uniform(4, 50)), jti, ctx["card"], issued=t)

    def request_retry(self, t, ctx):
        self.request(t, retry_of={"card": ctx["card"], "user": ctx["user"], "is_retry": True, "key": ctx["key"]})

    # ------------------------------------------------------------------ QR doğrulama (turnike/araç okuyucu -> qr-service)
    def validate(self, t, jti, card, issued):
        r = self.r
        trace, sp = r.hexid(32), r.hexid(16)
        pod, ver = r.choice(self.qr_pods(t))
        qres = self.res("qr-service", pod, ver)
        mode, _, fare, lines = r.choices(MODES, [m[1] for m in MODES])[0]
        line = r.choice(lines)
        dev = f"{mode.upper()[:3]}-{line}-{r.randint(100, 999):04d}"
        common = {"http.request.method": "POST", "http.route": "/v1/qr/validate", "url.path": "/v1/qr/validate", "client.type": "validator",
                  "peer.service": "belbim-validator-gw", "validator.device": dev, "transit.mode": mode, "transit.line": line}
        self.emit(t, "qr-service", "INFO", f"incoming validate jti={jti} device={dev} line={line}", qres, trace, sp, **common)

        def done(ts, status, dur, err=None, sev=None):
            a = {**common, "http.response.status_code": status, "duration_ms": int(dur)}
            if err:
                a["error.type"] = err
            self.emit(ts, "qr-service", sev or ("INFO" if status < 400 else ("WARN" if status < 500 else "ERROR")),
                      f"validate completed {status} {int(dur)}ms jti={jti}", qres, trace, sp, **a)
            self.stats["v" + str(status)] += 1

        # nadir iş reddi (ilgisiz gürültü)
        x = r.random()
        for p, msg, code, err in [(0.010, f"qr token rejected: client clock skew {r.randint(35, 70)}s (token not yet valid)", 422, "ClockSkew"),
                                  (0.015, "qr token expired before validation", 410, "TokenExpired"),
                                  (0.002, f"replay detected: token jti={jti} already used {r.randint(2, 40)}s ago", 409, "ReplayDetected"),
                                  (0.0015, f"card blacklisted (reported lost) card={card}", 403, "CardBlacklisted")]:
            if x < p:
                self.emit(t + timedelta(milliseconds=12), "qr-service", "WARN", msg, qres, trace, sp,
                          **{**common, "error.type": err, "http.response.status_code": code})
                done(t + timedelta(milliseconds=15), code, 20, err)
                return
            x -= p
        d1 = r.lognorm(2.5, 0.4)
        self.emit(t + timedelta(milliseconds=d1), "qr-service", "DEBUG", f"redis cmd: GET qr:tok:{jti} hit", qres, trace, sp,
                  **{"log.logger": "qr.store", "db.system": "redis", "db.operation": "GET", "duration_ms": int(d1)})
        t2 = t + timedelta(milliseconds=d1 + 3)
        if self.redis_full:     # tekrar kullanım koruması SETNX yazma komutudur, OOM ile reddedilir
            self.oom_rejects += 1
            self.emit(t2 + timedelta(milliseconds=4), "qr-service", "ERROR",
                      f"redis SETNX qr:used:{jti} failed: OOM command not allowed when used memory > 'maxmemory'.", qres, trace, sp,
                      **{"log.logger": "qr.replayguard", "error.type": "redis.OOMError", "db.system": "redis", "db.operation": "SETNX",
                         "peer.service": SVC + "redis"})
            done(t2 + timedelta(milliseconds=8), 503, 14 + d1, "ReplayGuardUnavailable")
            self.stats["validate_fail"] += 1
            return
        self.emit(t2 + timedelta(milliseconds=2), "qr-service", "DEBUG", f"redis cmd: SET qr:used:{jti} NX EX 120", qres, trace, sp,
                  **{"log.logger": "qr.replayguard", "db.system": "redis", "db.operation": "SETNX"})
        wpod = r.choice(self.pods["wallet-service"])
        dd = r.lognorm(22, 0.4)
        wres = self.res("wallet-service", wpod)
        wsp = r.hexid(16)
        bal = max(0.0, r.lognorm(90, 0.9))
        ok = bal >= fare
        self.emit(t2 + timedelta(milliseconds=6 + dd), "wallet-service", "INFO" if ok else "WARN",
                  (f"ledger debit ok card={card} fare={fare:.2f} TRY mode={mode} line={line} balance_after={bal - fare:.2f}" if ok else
                   f"ledger debit refused: insufficient balance card={card} fare={fare:.2f} balance={bal:.2f}"), wres, trace, wsp,
                  **{"log.logger": "wallet.ledger", "payment.amount": fare, "db.system": "postgresql", "duration_ms": int(dd),
                     **({} if ok else {"error.type": "InsufficientBalance"})})
        end = t2 + timedelta(milliseconds=6 + dd + 8)
        if ok:
            self.stats["rides"] += 1
            done(end, 200, (end - t).total_seconds() * 1000)
        else:
            done(end, 402, (end - t).total_seconds() * 1000, "InsufficientBalance")

    # ------------------------------------------------------------------ bakiye yükleme (senaryo B)
    def route_topup(self, ctx, retry_of):
        r, t, tr = self.r, ctx["t"], ctx["trace"]
        tres = self.res("topup-service", r.choice(self.pods["topup-service"]))
        wres = self.res("wallet-service", r.choice(self.pods["wallet-service"]))
        sp = r.hexid(16)
        amount = float(r.choices([a for a, _ in TOPUP_AMOUNTS], [w for _, w in TOPUP_AMOUNTS])[0])
        tid = "tp_" + r.hexid(10)
        idem = retry_of["idem"] if retry_of and retry_of.get("idem") else str(uuid.UUID(int=r.getrandbits(128)))
        ctx["idem"] = idem
        card, bcard = ctx["card"], bank_card(r)
        base = {"topup.id": tid, "payment.amount": amount, "payment.currency": "TRY", "peer.service": "bank-pos-gateway", "card.no": card}
        self.emit(t + timedelta(milliseconds=10), "topup-service", "INFO",
                  f"topup request accepted topup_id={tid} amount={amount:.2f} TRY card={card} idempotency_key={idem}", tres, tr, sp,
                  **{**base, "log.logger": "topup.http"})
        cur = t + timedelta(milliseconds=22)
        # devre kesici
        if self.cb_state == "open" and self.cb_open_until and t >= self.cb_open_until:
            self.cb_state = "half-open"
            self.emit(t, "topup-service", "INFO", "gobreaker: state change name=bankGateway from=open to=half-open", tres, tr, sp,
                      **{**base, "log.logger": "gobreaker"})
        if self.cb_state == "open":
            self.emit(cur, "topup-service", "ERROR", f"topup rejected topup_id={tid}: circuit breaker is open (bankGateway)", tres, tr, sp,
                      **{**base, "log.logger": "topup.service", "error.type": "gobreaker.ErrOpenState"})
            self.up_warn(cur + timedelta(milliseconds=4), ctx, "topup-service", 503)
            self.finish(cur + timedelta(milliseconds=8), ctx, 503, 70, "TopupUnavailable")
            self.stats["topup_cb_reject"] += 1
            return
        self.emit(cur, "wallet-service", "DEBUG", f"pending ledger entry created topup_id={tid} state=PENDING", wres, tr, sp,
                  **{**base, "log.logger": "wallet.ledger", "db.system": "postgresql", "duration_ms": 6})
        gw = self.gw_factor(t)
        deadline = cur + timedelta(seconds=12)       # istemci/BFF bütçesi
        ok, attempt, captured = False, 0, False
        while attempt < 2:
            attempt += 1
            budget = (deadline - cur).total_seconds() * 1000
            if budget <= 300:
                break
            fail = gw > 0 and r.random() < gw * 0.9
            if not fail:
                lat = r.lognorm(430 + 2600 * gw, 0.45)
                fail = lat > min(8000, budget)
            self.emit(cur, "topup-service", "DEBUG",
                      f"bank 3ds init POST https://pos.bankgw.ibb.local/3ds/init card={bcard} amount={amount:.2f} attempt={attempt}/2", tres, tr, sp,
                      **{**base, "log.logger": "topup.bank", "retry.attempt": attempt})
            if not fail:
                cur += timedelta(milliseconds=lat)
                self.cb_window.append((cur, True))
            else:
                waited = min(8000.0, budget)
                cur += timedelta(milliseconds=waited)
                self.cb_window.append((cur, False))
            self.cb_window = [x for x in self.cb_window if (cur - x[0]).total_seconds() < 60][-30:]
            if fail:
                self.emit(cur, "topup-service", "WARN",
                          f"bank call failed topup_id={tid} attempt={attempt}/2 err=\"Post \\\"https://pos.bankgw.ibb.local/3ds/init\\\": "
                          "context deadline exceeded (Client.Timeout exceeded while awaiting headers)\"", tres, tr, sp,
                          **{**base, "log.logger": "topup.bank", "error.type": "context.DeadlineExceeded", "retry.attempt": attempt,
                             "duration_ms": int(waited)})
                fails = sum(1 for x in self.cb_window if not x[1])
                trip = len(self.cb_window) >= 10 and fails / len(self.cb_window) >= 0.6
                if self.cb_state == "half-open" or (trip and self.cb_state == "closed"):
                    prev = self.cb_state
                    self.cb_state, self.cb_open_until = "open", cur + timedelta(seconds=30)
                    self.emit(cur, "topup-service", "WARN",
                              f"gobreaker: state change name=bankGateway from={prev} to=open (failures={fails}/{len(self.cb_window)} in 60s)", tres, tr, sp,
                              **{**base, "log.logger": "gobreaker"})
                    break
                if gw > 0.3 and r.random() < 0.10:
                    captured = True        # banka tahsil etti ama yanıt bize ulaşmadı
                cur += timedelta(milliseconds=300)
                continue
            self.emit(cur, "topup-service", "INFO", f"bank authorization approved topup_id={tid} auth_code={r.randint(100000, 999999)} in {int(lat)}ms",
                      tres, tr, sp, **{**base, "log.logger": "topup.bank", "duration_ms": int(lat)})
            if self.cb_state == "half-open":
                self.cb_state = "closed"
                self.emit(cur, "topup-service", "INFO", "gobreaker: state change name=bankGateway from=half-open to=closed", tres, tr, sp,
                          **{**base, "log.logger": "gobreaker"})
            ok = True
            break
        if ok:
            cd = r.lognorm(20, 0.4)
            nb = r.lognorm(70, 0.7) + amount
            self.emit(cur + timedelta(milliseconds=cd), "wallet-service", "INFO",
                      f"ledger credit ok topup_id={tid} card={card} amount={amount:.2f} balance_after={nb:.2f} state=COMPLETED", wres, tr, sp,
                      **{**base, "log.logger": "wallet.ledger", "db.system": "postgresql", "duration_ms": int(cd)})
            self.emit(cur + timedelta(milliseconds=cd + 3), "wallet-service", "DEBUG", f"balance cache invalidated card={card}", wres, tr, sp,
                      **{**base, "log.logger": "wallet.cache", "db.system": "redis", "db.operation": "DEL"})   # DEL, OOM'da da çalışır
            if r.random() < 0.6:
                self.emit(cur + timedelta(milliseconds=cd + 8), "topup-service", "INFO",
                          f"topup receipt queued to {email(r)} topup_id={tid}", tres, tr, sp, **{**base, "log.logger": "notify.mail"})
            dur = (cur - t).total_seconds() * 1000 + cd + 30
            self.finish(cur + timedelta(milliseconds=cd + 30), ctx, 200, dur)
            self.stats["topup_ok"] += 1
            return
        # başarısız
        dur = (cur - t).total_seconds() * 1000
        state = "PENDING_RECONCILE" if captured else "FAILED"
        self.emit(cur, "wallet-service", "WARN" if captured else "INFO",
                  f"ledger entry topup_id={tid} state={state}" + (" (bank capture unconfirmed)" if captured else ""), wres, tr, sp,
                  **{**base, "log.logger": "wallet.ledger", "db.system": "postgresql"})
        if captured:
            self.pending_reconcile.append((cur, tid, card, amount, ctx["user"]))
        self.emit(cur, "topup-service", "ERROR", f"topup failed topup_id={tid}: bank gateway unavailable after {attempt} attempts", tres, tr, sp,
                  **{**base, "log.logger": "topup.service", "error.type": "BankGatewayUnavailable", "http.response.status_code": 502})
        self.stats["topup_fail"] += 1
        self.up_warn(cur + timedelta(milliseconds=3), ctx, "topup-service", 502)
        self.finish(cur + timedelta(milliseconds=8), ctx, 504, dur + 20, "UpstreamTimeout")
        if not (retry_of or {}).get("is_retry") and r.random() < 0.45:            # aynı idempotency key ile yeniden dene
            self.stats["topup_retry"] += 1
            self.request_retry_topup(cur + timedelta(seconds=r.uniform(4, 20)), ctx, idem)

    def request_retry_topup(self, t, ctx, idem):
        # aynı kullanıcı/kart, aynı idempotency key; yeni trace
        r = self.r
        self.stats["requests"] += 1
        trace, span = r.hexid(32), r.hexid(16)
        bres = self.res("mobile-api", r.choice(self.pods["mobile-api"]))
        common = dict(ctx["common"])
        c2 = {"t": t + timedelta(milliseconds=25), "trace": trace, "span": span, "bres": bres, "common": common,
              "card": ctx["card"], "user": ctx["user"], "key": "topup"}
        self.emit(t, "mobile-api", "INFO", f"incoming request POST /v1/topups (client retry, idempotency_key={idem})", bres, trace, span,
                  **{**common, "retry.attempt": 2})
        self.route_topup(c2, {"card": ctx["card"], "user": ctx["user"], "is_retry": True, "idem": idem})

    # ------------------------------------------------------------------ mutabakat (senaryo B toparlanma izi)
    def emit_reconciliation(self):
        """Mutabakat işi: pencere sürerken uyumsuzluğu ERROR olarak görür, banka toparlanınca bakiyeyi yükler."""
        r = self.r
        if not self.pending_reconcile:
            return
        rr = self.res("reconcile-job", f"{SVC}reconcile-job-2839{r.randint(1000, 9999)}-m4k8s")
        resolved = 0
        for (t0, tid, card, amount, user) in self.pending_reconcile:
            first = t0 + timedelta(minutes=5)
            first = first.replace(minute=(first.minute // 10) * 10, second=0, microsecond=0) + timedelta(minutes=10, seconds=r.randint(3, 40))
            if first < self.gw_end:
                age = int((first - t0).total_seconds() // 60)
                self.emit(first, "reconcile-job", "ERROR",
                          f"PAYMENT_STATE_MISMATCH topup_id={tid}: bank capture reported by reconciliation but ledger=PENDING_RECONCILE age={age}m; "
                          "bank status query timed out, retrying", rr,
                          **{"log.logger": "reconcile", "error.type": "TopupStateMismatch", "topup.id": tid, "peer.service": "bank-pos-gateway"})
            ts = self.gw_end + timedelta(minutes=3, seconds=r.randint(0, 540))
            age = int((ts - t0).total_seconds() // 60)
            self.emit(ts, "reconcile-job", "INFO",
                      f"topup state mismatch resolved topup_id={tid}: bank=CAPTURED ledger=PENDING_RECONCILE age={age}m -> credited {amount:.2f} TRY to card={card}",
                      rr, **{"log.logger": "reconcile", "topup.id": tid, "payment.amount": amount, "peer.service": "bank-pos-gateway"})
            resolved += 1
        self.emit(self.gw_end + timedelta(minutes=14), "reconcile-job", "INFO",
                  f"reconciliation run finished: credited={resolved} remaining_pending=0", rr, **{"log.logger": "reconcile"})


# --------------------------------------------------------------------------- etiketler
def golden_labels(sim):
    f = lambda d: d.isoformat()
    return {
        "app": "istanbulkart-mobil", "date": sim.a.date, "seed": sim.a.seed, "load_profile": sim.a.profile,
        "real_data": ["data/traffic_index_hourly.json (tkmservices TrafficIndexHistory 7/H) — yalnızca saatlik yük şekli",
                      "BELBİM için canlı API yok (apis.md); ücret, hat ve tutar dağılımları kurgudur"],
        "note": "Altın etiket: AI analizinin doğruluğunu ölçmek için. Modele verilmez.",
        "incidents": [
            {"id": "INC-D", "root_cause": "istanbulkart-qr-service v1.9.0 (deployment dep-217) QR token anahtarlarını TTL'siz yazıyor (plain SET, janitor kapalı); "
                                           "istanbulkart-redis maxmemory'ye ulaştı (noeviction) ve yazma komutları OOM ile reddedildi",
             "root_cause_type": "redis_memory_exhaustion_after_deployment",
             "started": f(sim.qr_deploy), "mitigated": f(sim.qr_purge),
             "rollback_at": f(sim.qr_rb), "note": "Rollback tek başına çözmez: Redis dolu kalır, qr:tok:* (ttl=-1) anahtarları UNLINK ile temizlenene kadar hata sürer",
             "affected": ["istanbulkart-qr-service", "istanbulkart-redis", "istanbulkart-mobile-api", "istanbulkart-wallet-service (yalnızca bakiye önbelleği, fail-open)"],
             "affected_routes": ["POST /v1/qr (asıl etki)", "POST /v1/qr/validate (yalnızca dolum anında uçuştaki token'lar; yeni token üretilemediği için sınırlı)"],
             "evidence": ["OOM command not allowed when used memory > 'maxmemory'", "redis cmd: SET qr:tok:<jti> ttl=none (yalnızca 1.9.0)",
                          "memory watch: keys artıyor, expires sabit (db0)", "qr janitor: feature flag qr.janitor.enabled=false",
                          "qr-service starting version=1.9.0 flags={token_store:plain_set janitor:false}",
                          "hata hızlı (<100ms) 5xx; zaman aşımı/yavaşlık değil", "rollback sonrası hata sürer, purge sonrası biter"],
             "not_affected": ["POST /v1/topups", "ödeme geçidi", "istanbulkart-postgres"]},
            {"id": "INC-B", "root_cause": "bank-pos-gateway (dış bağımlılık) yavaşlaması/zaman aşımı; gobreaker devre kesici açıldı",
             "root_cause_type": "external_dependency_timeout",
             "shared_with": "ispark INC-B (aynı kök neden; iki script birlikte yüklenirse tek olay)",
             "started": f(sim.gw_start), "mitigated": f(sim.gw_end),
             "affected": ["istanbulkart-topup-service", "istanbulkart-mobile-api"], "affected_routes": ["POST /v1/topups"],
             "evidence": ["context deadline exceeded (Client.Timeout exceeded while awaiting headers)", "gobreaker: state change name=bankGateway ... to=open",
                          "state=PENDING_RECONCILE / PAYMENT_STATE_MISMATCH", "aynı idempotency_key ile istemci yeniden denemesi",
                          "toparlanma: reconcile-job 'credited ... after bank capture'"],
             "not_affected": ["istanbulkart-qr-service", "istanbulkart-redis", "istanbulkart-postgres", "GET /v1/cards/{id}/balance"]},
        ],
        "overlap_window": None,
        "distractors": ["yetersiz bakiye 402 (iş kuralı)", "QR saat sapması 422", "QR süresi doldu 410", "replay 409 (güvenlik gürültüsü)", "kara liste kart 403",
                        "goroutine count high (kararlı)", "TLS sertifika süresi uyarısı", "401 token süresi doldu", "FCM 503", "yavaş rapor sorgusu (postgres)",
                        "02:00 settlement job"],
        "pii_in_logs": ["card.no (kart numarası)", "TCKN+telefon (card link)", "telefon (OTP)", "e-posta (makbuz)", "client.address (IP)"],
        "expected_reasoning": "D ve B zamansal olarak çakışmaz ve ayrı kök nedenlere sahiptir. D: hatalar hızlı 5xx, Redis OOM, tek sürüm (1.9.0) ve TTL'siz anahtar; "
                              "çözüm rollback + Redis temizliği. B: zaman aşımı, devre kesici, para çekilip bakiye yüklenmeme; çözüm dış bağımlılık takibi + mutabakat. "
                              "Topup hataları QR/Redis sorunundan, QR hataları ödeme geçidinden kaynaklanmaz.",
    }


# --------------------------------------------------------------------------- main
def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--date", default="2026-12-11", help="Simüle edilen gün (Europe/Istanbul)")
    ap.add_argument("--seed", type=int, default=7)
    ap.add_argument("--peak-rps", type=float, default=0.5, help="Saatlik profilin zirvesindeki ortalama istek/sn (mobile-api)")
    ap.add_argument("--gitops-oom", choices=("on", "off"), default="on",
                    help="GitOps modu (sürüm izleme) 1.9.x altında Redis'i doldurup OOM/5xx üretsin mi. off: hızlı canlı demo, bozulmayı pod hazırlığı gösterir")
    ap.add_argument("--qr-deploy-at", default="07:10", help="Senaryo D: qr-service v1.9.0 deployment")
    ap.add_argument("--qr-rollback-at", default="09:20", help="Senaryo D: rollback")
    ap.add_argument("--qr-purge-at", default="09:26", help="Senaryo D: Redis qr:tok:* temizliği (asıl çözüm)")
    ap.add_argument("--fill-min", type=int, default=55, help="Senaryo D: deploy'dan Redis'in dolmasına kadar dakika")
    ap.add_argument("--gw-start", default="15:40", help="Senaryo B: banka geçidi bozulma başlangıcı (İSPARK ile aynı varsayılan)")
    ap.add_argument("--gw-end", default="16:20", help="Senaryo B: bitiş")
    ap.add_argument("--out", default=os.path.join(HERE, "out"))
    ap.add_argument("--no-scenarios", action="store_true", help="Yalnızca normal gün (baseline)")
    ap.add_argument("--profile", choices=["traffic", "model"], default="traffic")
    ap.add_argument("--demo", action="store_true",
                    help="Kompakt demo çıktısı: yalnızca anomali pencereleri, tekrarlar şablona indirilir (yerel LLM için). "
                         "<ad>.demo.jsonl + <ad>.demo.log yazar")
    add_runtime_args(ap)
    args = ap.parse_args()
    cfg = runtime_setup(args, ("qr_deploy_at", "qr_rollback_at", "qr_purge_at", "gw_start", "gw_end"))
    if args.follow:
        return run_follow(args, "istanbulkart", make_sim_factory(Sim, args), cfg, release_service=RELEASE_SERVICE)

    sim = Sim(args)
    recs = sim.run()
    recs.sort(key=lambda x: x["ts"])
    os.makedirs(args.out, exist_ok=True)
    if args.demo:
        m = timedelta(minutes=1)
        win = ([(sim.day + timedelta(hours=12), sim.day + timedelta(hours=12, minutes=30))] if args.no_scenarios else
               [(sim.qr_deploy - 10 * m, sim.qr_purge + 5 * m), (sim.gw_start - 10 * m, sim.gw_end + 20 * m)])
        red = write_demo(recs, win, args.out, f"istanbulkart_{args.date}")
        lp = os.path.join(args.out, f"istanbulkart_{args.date}.labels.json")
        with open(lp, "w", encoding="utf-8") as fh:
            json.dump(golden_labels(sim), fh, ensure_ascii=False, indent=2)
        print(f"demo: {len(recs)} log -> {len(red)} satır -> {args.out}")
        return 0

    def write_file(rs):
        p = os.path.join(args.out, f"istanbulkart_{args.date}.jsonl")
        with open(p, "w", encoding="utf-8") as fh:
            fh.writelines(json.dumps(to_otel(rec), ensure_ascii=False) + "\n" for rec in rs)
        return p

    finish_output(args, recs, sim.day, write_file, cfg)
    lp = os.path.join(args.out, f"istanbulkart_{args.date}.labels.json")
    with open(lp, "w", encoding="utf-8") as fh:
        json.dump(golden_labels(sim), fh, ensure_ascii=False, indent=2)
    print(f"etiketler -> {lp}")
    print("özet:", dict(sim.stats))
    return 0


if __name__ == "__main__":
    sys.exit(main())
