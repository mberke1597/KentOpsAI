"""
KentOps loggen çalışma zamanı bayrakları ve çıktı yapıştırıcısı (generate_ispark.py ve generate_istanbulkart.py ortak kullanır).

Dosya modu varsayılanları değişmez: aynı --seed aynı JSONL'i üretir. Sözleşme öznitelikleri varsayılan olarak yalnızca OTLP/follow
çıktısına eklenir (--contract-attrs auto); dosya çıktısında istenirse --contract-attrs on.
"""
import argparse
import os
import sys
from datetime import datetime, timedelta

from common import (
    TZ,
    ContractCfg,
    default_endpoint,
    enrich,
    parse_hm,
    send_otlp,
    shift_records,
)
from follow import run_follow


def add_runtime_args(ap):
    ap.add_argument("--sink", choices=["file", "otlp"], default="file")
    ap.add_argument("--otlp-endpoint", default=default_endpoint(),
                    help="OTLP/HTTP taban adresi (varsayılan: OTEL_EXPORTER_OTLP_ENDPOINT, yoksa http://localhost:4318)")
    ap.add_argument("--contract-attrs", choices=["auto", "on", "off"], default="auto",
                    help="contracts/otel-conventions.md alanları (kentops.team, kentops.synthetic, deployment.environment, event.name, "
                         "kentops.request_id). auto: otlp/follow'da açık, dosyada kapalı (eski çıktı birebir aynı kalır)")
    ap.add_argument("--environment", default=os.environ.get("LOGGEN_ENVIRONMENT", "demo"),
                    help="deployment.environment değeri (sözleşme modunda; varsayılan demo)")
    ap.add_argument("--level-case", choices=["lower", "upper"], default="lower",
                    help="severityText harf biçimi (sözleşme modunda). Loki detected_level metni aynen alır; sözleşme örneği "
                         "detected_level=\"error\" için lower (varsayılan). severityNumber değişmez")
    ap.add_argument("--shift-to-now", action="store_true",
                    help="Tek seferlik gönderim: simüle günün (veya --from/--to penceresinin) sonunu 'şimdi'ye kaydır. Loki eski kayıtları reddeder")
    ap.add_argument("--from", dest="win_from", metavar="HH:MM", help="Yalnızca bu saatten sonraki kayıtlar (tek seferlik mod)")
    ap.add_argument("--to", dest="win_to", metavar="HH:MM", help="Yalnızca bu saatten önceki kayıtlar (tek seferlik mod)")
    f = ap.add_argument_group("follow (gerçek zamanlı) modu")
    f.add_argument("--follow", action="store_true",
                   help="Kayıtları duvar saati hızında, şimdiki zaman damgalarıyla OTLP'ye gönder; gün bitince sonraki güne geçer, sonsuz döner")
    f.add_argument("--scheduled-scenarios", action="store_true",
                   help="follow'da senaryoları sabit saatlerinde (--deploy-at vb.) çalıştır. Varsayılan: temiz taban çizgisi + isteğe bağlı tetikleme")
    f.add_argument("--control-port", type=int, default=int(os.environ.get("LOGGEN_CTL_PORT", "8081")),
                   help="Senaryo kontrol HTTP portu (0: kapalı). GET /scenarios, POST /scenarios/{id}/start|stop, POST /scenarios/{id}/actions/{name}")
    f.add_argument("--control-token", default=None, help="Verilirse kontrol uç noktası Bearer token ister (yoksa LOGGEN_CONTROL_TOKEN)")
    f.add_argument("--labels-file", default=os.environ.get("LOGGEN_LABELS_FILE", "labels/run-labels.jsonl"),
                   help="Çalıştırma başına gizli etiketin (ground truth) yazıldığı JSONL; log akışına girmez")
    f.add_argument("--flush-interval", type=float, default=1.0, help="OTLP toplu gönderim aralığı (sn)")
    f.add_argument("--batch-size", type=int, default=500, help="Bir OTLP isteğindeki en çok kayıt")
    f.add_argument("--metrics", choices=["on", "off"], default=os.environ.get("LOGGEN_METRICS", "on"),
                   help="follow'da OTLP metrikleri (http.server.request.duration, process.cpu.utilization) da gönder; loglardan türetilir")
    f.add_argument("--metrics-interval", type=float, default=15.0, help="Metrik gönderim aralığı (sn)")
    f.add_argument("--shutdown-timeout", type=float, default=10.0, help="SIGTERM'de kalan kayıtları boşaltma süresi (sn)")


def contract_cfg(args):
    mode = args.contract_attrs
    on = mode == "on" or (mode == "auto" and (args.sink == "otlp" or args.follow))
    return ContractCfg(environment=args.environment, level_case=args.level_case) if on else None


def runtime_setup(args, sentinel_fields):
    """Bayrak doğrulama + follow'da senaryo varsayılanı. sentinel_fields: 'no-scenarios' için "00:00" yapılacak arg adları."""
    if args.follow:
        if args.sink == "file":
            args.sink = "otlp"
        if args.demo:
            sys.exit("--follow ile --demo birlikte kullanılamaz")
        if not args.scheduled_scenarios:
            args.no_scenarios = True
    if args.no_scenarios:
        for name in sentinel_fields:
            setattr(args, name, "00:00")
    return contract_cfg(args)


def make_sim_factory(sim_cls, args):
    """Follow: her gün için yeni Sim (tarih bugün, seed = seed + gün sıra numarası; gün gün farklı ama tekrarlanabilir)."""
    def make(date, ordinal):
        a = argparse.Namespace(**vars(args))
        a.date, a.seed = date, args.seed + ordinal
        return sim_cls(a)
    return make


def select_and_shift(recs, args, day, now=None):
    """--from/--to penceresi ve --shift-to-now. Kayıtlar zaman sıralı varsayılır. (kayıtlar, açıklama) döner."""
    note = ""
    if args.win_from or args.win_to:
        a = day + timedelta(hours=parse_hm(args.win_from or "00:00")[0], minutes=parse_hm(args.win_from or "00:00")[1])
        b = day + timedelta(hours=parse_hm(args.win_to or "24:00")[0], minutes=parse_hm(args.win_to or "24:00")[1])
        recs = [r for r in recs if a <= r["ts"] < b]
        note += f"pencere {a:%H:%M}-{b:%H:%M}; "
    if args.shift_to_now and recs:
        now = now or datetime.now(TZ)
        delta = now - max(r["ts"] for r in recs)
        recs = shift_records(recs, delta)
        note += f"zaman damgaları +{delta} kaydırıldı (son kayıt = şimdi); "
    return recs, note.rstrip("; ")


def finish_output(args, recs, day, file_writer, cfg):
    """Dosya veya OTLP çıktısı. file_writer(recs) -> açıklama metni. Gönderilen/yazılan adedi döner."""
    recs.sort(key=lambda x: x["ts"])
    if cfg is not None:
        recs = [enrich(r, cfg) for r in recs]
    recs, note = select_and_shift(recs, args, day)
    if args.sink == "file":
        print(f"{len(recs)} log -> {file_writer(recs)}" + (f" ({note})" if note else ""))
    else:
        print(f"{len(recs)} log -> {send_otlp(recs, args.otlp_endpoint)}" + (f" ({note})" if note else ""))
    return len(recs)


__all__ = ["add_runtime_args", "contract_cfg", "finish_output", "make_sim_factory", "run_follow", "runtime_setup", "select_and_shift"]
