"""
KentOps loggen ortak modülü: tüm app log üreticilerinin paylaştığı parçalar.

- OTel Log Data Model kaydı (Sink, to_otel, to_otlp_batches) ve OTLP/HTTP gönderimi (send_otlp)
- Deterministik rastgele yardımcılar (Rng), gerçek İBB trafik indeksinden yük profili
- Sahte kişisel veri üreticileri (plaka, telefon, TCKN, IP, e-posta); PII maskeleme katmanını test etmek içindir
Yalnızca Python standart kütüphanesi.
"""
import json
import math
import os
import random
import re as _re
import time
import urllib.error
import urllib.request
from collections import defaultdict
from datetime import timedelta, timezone

TZ = timezone(timedelta(hours=3))  # Europe/Istanbul
HERE = os.path.dirname(os.path.abspath(__file__))

SEV = {"TRACE": 1, "DEBUG": 5, "INFO": 9, "WARN": 13, "ERROR": 17, "FATAL": 21}

# Yedek (modellenmiş) saatlik yük profili. Varsayılan profil gerçek İBB trafik indeksinden gelir (aşağıda).
HOURLY = [.03, .02, .02, .02, .03, .08, .20, .45, .70, .60, .55, .60,
          .70, .65, .70, .75, .90, 1.00, .80, .55, .35, .20, .10, .05]


def build_profile(kind, weekday):
    """24 saatlik göreli yük (0-1). kind='traffic': İBB TrafficIndexHistory (7 gün) ortalaması.
    weekday: 0=Pzt ... 6=Pzr. Hafta içi = Pzt-Cum ortalaması; Cumartesi ve Pazar ayrı."""
    if kind == "model":
        return [h * (0.75 if weekday >= 5 else 1.0) for h in HOURLY]
    with open(os.path.join(HERE, "data", "traffic_index_hourly.json"), encoding="utf-8") as fh:
        d = json.load(fh)["days"]
    by = {k.split()[1][:3]: v for k, v in d.items()}   # 'Sun','Mon'...
    if weekday < 5:
        names = ["Mon", "Tue", "Wed", "Thu", "Fri"]
        series = [sum(by[n][h] for n in names) / len(names) for h in range(24)]
    else:
        series = by["Sat"] if weekday == 5 else by["Sun"]
    peak = max(max(v) for v in by.values())
    return [max(0.03, x / peak) for x in series]


def lerp_profile(profile, t):
    """Saatler arası doğrusal ara değer (dakika çözünürlüğü)."""
    x = t.hour + t.minute / 60
    i = int(x)
    return profile[i] + (profile[(i + 1) % 24] - profile[i]) * (x - i)

class Rng(random.Random):
    def hexid(self, n):
        return "".join(self.choice("0123456789abcdef") for _ in range(n))

    def lognorm(self, median, sigma):
        return median * math.exp(self.gauss(0, sigma))

    def poisson(self, lam):
        if lam <= 0:
            return 0
        if lam > 30:
            return max(0, int(self.gauss(lam, math.sqrt(lam)) + .5))
        L, k, p = math.exp(-lam), 0, 1.0
        while True:
            p *= self.random()
            if p <= L:
                return k
            k += 1


# --------------------------------------------------------------------------- yardımcılar (sahte PII)
PLATE_LETTERS = "ABCDEFGHJKLMNPRSTUVYZ"


def plate(r):
    city = r.choice([34] * 12 + [6, 35, 16, 41, 59, 54, 26])
    return f"{city:02d} {''.join(r.choice(PLATE_LETTERS) for _ in range(r.choice([2, 3])))} {r.randint(10, 9999)}"


def phone(r):
    return f"+90 5{r.choice([30, 31, 32, 33, 34, 35, 36, 37, 38, 39, 41, 42, 43, 44, 45, 46, 49, 50, 51, 52, 53, 54, 55, 56, 59])} {r.randint(100, 999)} {r.randint(10, 99)} {r.randint(10, 99)}"


def tckn(r):
    d = [r.randint(1, 9)] + [r.randint(0, 9) for _ in range(8)]
    d10 = ((sum(d[0:9:2]) * 7) - sum(d[1:8:2])) % 10
    d.append(d10)
    d.append(sum(d) % 10)
    return "".join(map(str, d))


def client_ip(r):
    # Türk Telekom / Turkcell / Vodafone benzeri aralıklar (kurgusal)
    return f"{r.choice([78, 85, 88, 95, 176, 31, 46, 188])}.{r.randint(0, 255)}.{r.randint(0, 255)}.{r.randint(1, 254)}"


def email(r):
    return f"{r.choice(['ahmet', 'ayse', 'mehmet', 'fatma', 'can', 'elif', 'emre', 'zeynep'])}{r.randint(1, 99)}@{r.choice(['gmail.com', 'hotmail.com', 'outlook.com'])}"


# --------------------------------------------------------------------------- log akümülatörü
class Sink:
    def __init__(self):
        self.recs = []

    def emit(self, ts, svc, sev, body, res, trace=None, span=None, **attrs):
        self.recs.append({
            "ts": ts, "svc": svc, "sev": sev, "body": body, "res": res,
            "trace": trace, "span": span, "attrs": attrs})


def to_otel(rec):
    ns = int(rec["ts"].timestamp() * 1e9)
    out = {
        "timeUnixNano": str(ns), "observedTimeUnixNano": str(ns + 1_000_000),
        "severityText": rec.get("sev_text", rec["sev"]), "severityNumber": SEV[rec["sev"]],
        "body": rec["body"], "resource": rec["res"], "attributes": rec["attrs"],
    }
    if rec["trace"]:
        out["traceId"], out["spanId"] = rec["trace"], rec["span"]
    return out


def to_otlp_batches(recs):
    """Kayıtları resource'a göre gruplayıp OTLP/HTTP JSON gövdesi üretir."""
    def kv(d):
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

    groups = defaultdict(list)
    for r in recs:
        groups[json.dumps(r["res"], sort_keys=True)].append(r)
    rl = []
    for key, items in groups.items():
        res = json.loads(key)
        lrs = []
        for r in items:
            ns = int(r["ts"].timestamp() * 1e9)
            lr = {"timeUnixNano": str(ns), "observedTimeUnixNano": str(ns + 1_000_000),
                  "severityNumber": SEV[r["sev"]], "severityText": r.get("sev_text", r["sev"]),
                  "body": {"stringValue": r["body"]}, "attributes": kv(r["attrs"])}
            if r["trace"]:
                lr["traceId"], lr["spanId"] = r["trace"], r["span"]
            lrs.append(lr)
        rl.append({"resource": {"attributes": kv(res)},
                   "scopeLogs": [{"scope": {"name": "kentops.loggen"}, "logRecords": lrs}]})
    return {"resourceLogs": rl}


DEFAULT_ENDPOINT = "http://localhost:4318"


def default_endpoint():
    """OTLP/HTTP taban adresi: OTEL_EXPORTER_OTLP_ENDPOINT, yoksa http://localhost:4318."""
    return os.environ.get("OTEL_EXPORTER_OTLP_ENDPOINT") or DEFAULT_ENDPOINT


class OtlpError(Exception):
    """OTLP gönderimi başarısız. retriable=True: Collector yok/meşgul (ağ, 429, 5xx); False: istek reddedildi (4xx)."""

    def __init__(self, msg, status=None, body="", retriable=True):
        super().__init__(msg)
        self.status, self.body, self.retriable = status, body, retriable


def logs_url(endpoint):
    base = endpoint.rstrip("/")
    return base if base.endswith("/v1/logs") else base + "/v1/logs"


def post_otlp(url, body, timeout=30):
    """Tek OTLP/HTTP JSON isteği. Hata gövdesi OtlpError içinde taşınır (Loki/Collector'ın ret nedeni görünsün)."""
    req = urllib.request.Request(url, body, {"Content-Type": "application/json"})
    try:
        with urllib.request.urlopen(req, timeout=timeout) as resp:
            resp.read()
    except urllib.error.HTTPError as e:
        text = e.read().decode("utf-8", "replace")[:500]
        raise OtlpError(f"HTTP {e.code} {url}: {text}", e.code, text, e.code in (408, 429) or e.code >= 500) from e
    except (urllib.error.URLError, OSError) as e:
        raise OtlpError(f"bağlantı hatası {url}: {e}", None, "", True) from e


def time_batches(recs, batch=2000, max_span_s=30):
    """Zamana göre sıralı kayıtları hem sayı hem zaman aralığına göre dilimler. Dar zaman aralığı, aynı Loki akışına giren
    farklı pod'ların kayıtlarının sıra dışı (out-of-order) penceresini aşmasını ve 'entry too far behind' hatasını önler."""
    cur, start = [], None
    for r in recs:
        ts = r["ts"].timestamp()
        if cur and (len(cur) >= batch or ts - start > max_span_s):
            yield cur
            cur, start = [], None
        if not cur:
            start = ts
        cur.append(r)
    if cur:
        yield cur


def send_otlp(recs, endpoint, batch=2000, max_span_s=30, retries=5, sleep=time.sleep, post=post_otlp):
    """Toplu (tek seferlik) gönderim. Kayıtlar zaman sırasına göre dar dilimlerle gider; geçici hatada üstel geri çekilmeyle yeniden dener."""
    url = logs_url(endpoint)
    for chunk in time_batches(sorted(recs, key=lambda x: x["ts"]), batch, max_span_s):
        body = json.dumps(to_otlp_batches(chunk)).encode()
        for attempt in range(retries + 1):
            try:
                post(url, body)
                break
            except OtlpError as e:
                if not e.retriable or attempt == retries:
                    raise
                sleep(min(30, 2 ** attempt))
    return url


# --------------------------------------------------------------------------- KentOps sözleşme öznitelikleri
# Loggen'in kendi adlandırması (ispark-*, istanbulkart-*, service.namespace=ispark|istanbulkart) kaynak doğrudur ve DEĞİŞMEZ.
# Sözleşmenin (contracts/otel-conventions.md) istediği alanlar EK öznitelik olarak eklenir. Kayıt üretimi (Rng akışı) etkilenmez:
# zenginleştirme, kayıt üretildikten sonra uygulanır.
TEAMS = {
    # service.name -> (kentops.team, kentops.service_type). Takım adı = loggen uygulama adı (contracts/topology.yaml `teams`).
    "ispark-mobile-bff": ("ispark", "api"), "ispark-park-service": ("ispark", "api"),
    "ispark-payment-service": ("ispark", "api"), "ispark-occupancy-sync": ("ispark", "worker"),
    "ispark-postgres": ("ispark", "db"), "ispark-cicd": ("ispark", "worker"),
    "istanbulkart-mobile-api": ("istanbulkart", "api"), "istanbulkart-qr-service": ("istanbulkart", "api"),
    "istanbulkart-wallet-service": ("istanbulkart", "api"), "istanbulkart-topup-service": ("istanbulkart", "api"),
    "istanbulkart-redis": ("istanbulkart", "db"), "istanbulkart-postgres": ("istanbulkart", "db"),
    "istanbulkart-cicd": ("istanbulkart", "worker"), "istanbulkart-settlement-job": ("istanbulkart", "worker"),
    "istanbulkart-reconcile-job": ("istanbulkart", "worker"),
    "metro-mobile-api": ("metro", "api"), "metro-timetable-service": ("metro", "api"),
    "metro-status-service": ("metro", "api"), "metro-push-service": ("metro", "worker"),
    "metro-postgres": ("metro", "db"), "metro-redis": ("metro", "db"),
    "metro-cicd": ("metro", "worker"), "metro-equipment-sync": ("metro", "worker"),
    "tkm-webapi": ("traffic", "api"), "tkm-index-calculator": ("traffic", "worker"),
    "tkm-probe-ingest": ("traffic", "worker"), "tkm-signal-gw": ("traffic", "gateway"),
    "tkm-netmon": ("traffic", "worker"), "tkm-postgres": ("traffic", "db"),
    "env-aqi-api": ("environment", "api"), "env-aqi-calculator": ("environment", "worker"),
    "env-station-ingest": ("environment", "worker"), "env-advisory-service": ("environment", "worker"),
    "env-postgres": ("environment", "db"), "env-cicd": ("environment", "worker"),
}
# generate_metro.py için ön ek tabanlı yedek eşleme (follow modu yok, yalnızca --contract-attrs)
TEAM_PREFIX = (("metro-", "metro"), ("tkm-", "traffic"), ("ispark-", "ispark"), ("istanbulkart-", "istanbulkart"), ("env-", "environment"))


def team_of(svc):
    if svc in TEAMS:
        return TEAMS[svc]
    for pre, team in TEAM_PREFIX:
        if svc.startswith(pre):
            return team, "api"
    return "platform", "api"


# event.name kuralları: sıralı, ilk eşleşen kazanır. (gövde regex'i, event.name). Önemsiz/rutin INFO satırlarında event.name yoktur.
EVENT_RULES = [(_re.compile(rx), name) for rx, name in [
    (r"Connection leak detection", "db.connection.leak_detected"),
    (r"Connection is not available", "db.pool.exhausted"),
    (r"Pool stats", "db.pool.stats"),
    (r"terminating connection due to idle-in-transaction", "db.connection.terminated"),
    (r"CannotGetJdbcConnection|failed for plate.*(JDBC|Hikari)", "db.connection.unavailable"),
    (r"CircuitBreaker '\w+' is OPEN|CallNotPermitted|circuit.*open", "circuitbreaker.rejected"),
    (r"CircuitBreaker .*changed state|circuit.*state", "circuitbreaker.state_change"),
    (r"PAYMENT_STATE_MISMATCH", "payment.state_mismatch"),
    (r"topup state mismatch resolved", "payment.reconciled"),
    (r"duplicate payment attempt", "payment.duplicate_attempt"),
    (r"bank gateway call failed|SocketTimeoutException", "payment.gateway.timeout"),
    (r"bank authorization approved", "payment.authorized"),
    (r"payment failed|topup failed", "payment.failed"),
    (r"token validation failed", "auth.token.expired"),
    (r"TLS certificate", "tls.certificate.expiring"),
    (r"gc.*Pause|GC pause", "jvm.gc.pause"),
    (r"plate recognition confidence low", "ocr.low_confidence"),
    (r"sensor feed stale", "sensor.feed.stale"),
    (r"redis SET .* failed OOM|OOM command not allowed", "redis.oom"),
    (r"memory watch", "redis.memory.watch"),
    (r"Can't save in background", "redis.persistence.fork_failed"),
    (r"qr generation failed", "qr.generation.failed"),
    (r"qr token issued", "qr.token.issued"),
    (r"qr janitor", "qr.janitor.skipped"),
    (r"purge: UNLINK", "redis.purge"),
    (r"goroutine count high", "runtime.goroutines.high"),
    (r"push notification delivery failed", "notification.push.failed"),
    (r"Pipeline .* succeeded", "deployment.pipeline.succeeded"),
    (r"Rolling update started", "deployment.rollout.started"),
    (r"Rollout complete", "deployment.rollout.completed"),
    (r"Manual rollback", "deployment.rollback.requested"),
    (r"Started \w+Application|starting version=", "service.started"),
    (r"upstream .* returned \d+, retrying", "http.upstream.retry"),
    (r"upstream connect error|ECONNRESET|socket hang up|read tcp|broken pipe|upstream error|introspect failed", "http.upstream.error"),
    (r"failed to serialize response", "http.serialization.failed"),
    (r"duration: .* statement:", "db.query.slow"),
    (r"daily settlement", "settlement.run"),
    (r"request completed", "http.request.completed"),
    (r"incoming request", "http.request.received"),
]]
# gövde kurallarıyla eşleşmeyen WARN+ kayıtlar için error.type'tan türetilen yedek: 'app.<error.type>'
_SNAKE = _re.compile(r"(?<=[a-z0-9])(?=[A-Z])")


def event_name(rec):
    body = rec["body"].split("\n", 1)[0]
    for rx, name in EVENT_RULES:
        if rx.search(body):
            return name
    et = rec["attrs"].get("error.type")
    if et:
        return "app.error." + _SNAKE.sub("_", str(et)).lower().replace(".", "_")
    if SEV[rec["sev"]] >= SEV["WARN"]:
        return "app.warning" if rec["sev"] == "WARN" else "app.error"
    return None


class ContractCfg:
    """Sözleşme özniteliklerinin ayarı. environment: deployment.environment (varsayılan demo)."""

    def __init__(self, environment="demo", synthetic=True, level_case="lower"):
        # level_case: Loki detected_level, severityText metnini aynen alır; sözleşme örneği `detected_level="error"` küçük harftir.
        # severityNumber (OTel) her durumda doğru kalır.
        self.environment, self.synthetic, self.level_case = environment, synthetic, level_case


def enrich(rec, cfg):
    """Kaydın kopyasını sözleşme alanlarıyla döndürür (service.name/service.namespace dokunulmaz)."""
    res = dict(rec["res"])
    attrs = dict(rec["attrs"])
    team, stype = team_of(rec["svc"])
    res["kentops.team"] = team
    res["kentops.service_type"] = stype
    res["kentops.synthetic"] = cfg.synthetic
    res["deployment.environment"] = cfg.environment
    if "event.name" not in attrs:
        ev = event_name(rec)
        if ev:
            attrs["event.name"] = ev
    if rec["trace"] and "kentops.request_id" not in attrs:
        attrs["kentops.request_id"] = "req-" + rec["trace"][:16]     # istek kimliği = iz kimliğinden türetilir (aynı istek, aynı kimlik)
    return {**rec, "res": res, "attrs": attrs, "sev_text": rec["sev"].lower() if cfg.level_case == "lower" else rec["sev"]}


def shift_records(recs, delta):
    """Tüm zaman damgalarını delta kadar kaydırır (kopya döndürür)."""
    return [{**r, "ts": r["ts"] + delta} for r in recs]


def parse_hm(s):
    return int(s[:2]), int(s[3:5])


# --------------------------------------------------------------------------- demo (kompakt) çıktı
# Yerel LLM (8k bağlam) için: anomali pencerelerine kırp, tekrarlayan satırları şablona indir (syslog'daki
# "message repeated N times" gibi). Simülasyon aynen çalışır, yalnızca çıktı küçülür; deterministiktir.
_NORM = [(_re.compile(r"[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}"), "<uuid>"),
         (_re.compile(r"\b\d{2} [A-ZÇĞİÖŞÜ]{1,3} \d{2,4}\b"), "<plate>"),
         (_re.compile(r"\+90 [\d ]+"), "<phone>"),
         (_re.compile(r"[\w.]+@[\w.]+"), "<email>"),
         (_re.compile(r"\b\w*[_@:][0-9a-f]{6,}\b|\b[0-9a-f]{8,}\b"), "<id>"),
         (_re.compile(r"\([^)]*[A-Za-zÇĞİÖŞÜçğıöşü][^)]*\)"), "(<name>)"),
         (_re.compile(r"=\"[^\"]*\"|=\S+"), "=<v>"),
         (_re.compile(r"\d+(?:[.,]\d+)?"), "#")]
ALWAYS_KEEP = ("state change", "starting version", "purge", "Rollout", "Rolling update", "rollback", "Pipeline ", "Manual rollback")
KEY_ATTRS = ("error.type", "peer.service", "deployment.id", "redis.ttl", "site", "kentops.repeat_count", "kentops.distinct_junction_no", "kentops.distinct_site")
ENTITY_ATTRS = ("junction.no", "site", "station.name")      # özet satırında kaç farklı varlık etkilendi


def _template(rec):
    b = rec["body"].split("\n", 1)[0]
    for rx, sub in _NORM:        # önce normalize et, sonra kırp (uzun varlık adları şablonu bölmesin)
        b = rx.sub(sub, b)
    return (rec["svc"], rec["sev"], b[:140])


def in_windows(ts, windows):
    return any(a <= ts < b for a, b in windows)


def reduce_demo(recs, windows, keep_info=1, keep_warn=1):
    """windows: [(başlangıç, bitiş)]. Şablon başına INFO/DEBUG için ilk `keep_info`, WARN/ERROR/FATAL için ilk `keep_warn`
    kayıt tutulur; kalanlar tek bir özet satırında sayılır (kentops.repeat_count)."""
    recs = sorted((r for r in recs if in_windows(r["ts"], windows)), key=lambda x: x["ts"])
    bad_traces = {r["trace"] for r in recs if r["trace"] and SEV[r["sev"]] >= SEV["WARN"]}
    groups, out = {}, []
    for r in recs:
        if any(k in r["body"] for k in ALWAYS_KEEP) or "deployment.id" in r["attrs"]:
            out.append(r)
            continue
        # sağlıklı rutin trafik (WARN+ içermeyen INFO/DEBUG) demo çıktısına alınmaz; hatalı isteğin bağlamı (aynı trace) kalır
        if SEV[r["sev"]] < SEV["WARN"] and r["trace"] and r["trace"] not in bad_traces:
            continue        # iz taşımayan sistem/arka plan INFO satırları (cache invalidation, senkron, janitor...) kalır ve şablona indirilir
        k = _template(r)
        g = groups.setdefault(k, {"seen": 0, "first": r["ts"], "last": None, "lastrec": None, "ent": defaultdict(set)})
        for ea in ENTITY_ATTRS:
            if ea in r["attrs"]:
                g["ent"][ea].add(r["attrs"][ea])
        limit = keep_warn if SEV[r["sev"]] >= SEV["WARN"] else keep_info
        g["seen"] += 1
        g["last"], g["lastrec"] = r["ts"], r
        if g["seen"] <= limit:
            out.append(r)
    for k, g in groups.items():
        limit = keep_warn if SEV[k[1]] >= SEV["WARN"] else keep_info
        extra = g["seen"] - limit
        if extra > 0:
            lr = dict(g["lastrec"])
            lr["trace"] = lr["span"] = None      # özet satırı tek bir isteğe ait değildir
            lr["attrs"] = {**lr["attrs"], "kentops.repeat_count": g["seen"], "kentops.first_seen": g["first"].strftime("%H:%M:%S"),
                           "kentops.last_seen": g["last"].strftime("%H:%M:%S")}
            for ea, vals in g["ent"].items():
                if len(vals) > 1:
                    lr["attrs"]["kentops.distinct_" + ea.replace(".", "_")] = len(vals)
            lr["body"] = f"{lr['body'].splitlines()[0]} [tekrar: toplam {g['seen']} kez, {g['first']:%H:%M:%S}-{g['last']:%H:%M:%S}]"
            out.append(lr)
    out.sort(key=lambda x: x["ts"])
    return out


def to_compact(rec):
    """Tek satır, LLM dostu: 'HH:MM:SS SEV servis[sürüm] msg | anahtar=değer ...' (resource bloğu tekrarlanmaz)."""
    a = rec["attrs"]
    kv = " ".join(f"{k}={a[k]}" for k in KEY_ATTRS if k in a)
    body = _re.sub(r"\s(?:idempotency_key|auth_code|plate)=\S+(?: \S+ \S+)?", "", rec["body"])   # LLM için bilgi taşımayan alanlar
    body = body.replace("\n", " ⏎ ").replace("\t", " ")[:170]
    tr = f" t={rec['trace'][:6]}" if rec["trace"] else ""
    ver = rec["res"].get("service.version", "")
    return f"{rec['ts']:%H:%M:%S} {rec['sev']:<5} {rec['svc']}[{ver}]{tr} {body}" + (f" | {kv}" if kv else "")


def write_demo(recs, windows, out_dir, stem, **kw):
    """Demo çıktısını yazar: <stem>.demo.jsonl (tam OTel alanları) ve <stem>.demo.log (kompakt metin). Satır sayısını döner."""
    red = reduce_demo(recs, windows, **kw)
    os.makedirs(out_dir, exist_ok=True)
    with open(os.path.join(out_dir, stem + ".demo.jsonl"), "w", encoding="utf-8") as f:
        f.writelines(json.dumps(to_otel(r), ensure_ascii=False) + "\n" for r in red)
    with open(os.path.join(out_dir, stem + ".demo.log"), "w", encoding="utf-8") as f:
        f.writelines(to_compact(r) + "\n" for r in red)
    return red
