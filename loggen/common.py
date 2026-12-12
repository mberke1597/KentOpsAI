"""
KentOps loggen ortak modülü: tüm app log üreticilerinin paylaştığı parçalar.

- OTel Log Data Model kaydı (Sink, to_otel, to_otlp_batches) ve OTLP/HTTP gönderimi (send_otlp)
- Deterministik rastgele yardımcılar (Rng), gerçek İBB trafik indeksinden yük profili
- Sahte kişisel veri üreticileri (plaka, telefon, TCKN, IP, e-posta); PII maskeleme katmanını test etmek içindir
Yalnızca Python standart kütüphanesi.
"""
import json, math, os, random, urllib.request
from datetime import datetime, timedelta, timezone
from collections import defaultdict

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
    d = json.load(open(os.path.join(HERE, "data", "traffic_index_hourly.json"), encoding="utf-8"))["days"]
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
        "severityText": rec["sev"], "severityNumber": SEV[rec["sev"]],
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
                  "severityNumber": SEV[r["sev"]], "severityText": r["sev"],
                  "body": {"stringValue": r["body"]}, "attributes": kv(r["attrs"])}
            if r["trace"]:
                lr["traceId"], lr["spanId"] = r["trace"], r["span"]
            lrs.append(lr)
        rl.append({"resource": {"attributes": kv(res)},
                   "scopeLogs": [{"scope": {"name": "kentops.loggen"}, "logRecords": lrs}]})
    return {"resourceLogs": rl}


def send_otlp(recs, endpoint, batch=2000):
    url = endpoint.rstrip("/") + "/v1/logs"
    for i in range(0, len(recs), batch):
        body = json.dumps(to_otlp_batches(recs[i:i + batch])).encode()
        req = urllib.request.Request(url, body, {"Content-Type": "application/json"})
        urllib.request.urlopen(req, timeout=30).read()
    return url


# --------------------------------------------------------------------------- demo (kompakt) çıktı
# Yerel LLM (8k bağlam) için: anomali pencerelerine kırp, tekrarlayan satırları şablona indir (syslog'daki
# "message repeated N times" gibi). Simülasyon aynen çalışır, yalnızca çıktı küçülür; deterministiktir.
import re as _re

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
        for r in red:
            f.write(json.dumps(to_otel(r), ensure_ascii=False) + "\n")
    with open(os.path.join(out_dir, stem + ".demo.log"), "w", encoding="utf-8") as f:
        for r in red:
            f.write(to_compact(r) + "\n")
    return red
