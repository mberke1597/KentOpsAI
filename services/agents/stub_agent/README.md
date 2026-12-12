# services/agents/stub_agent

**Sahip:** Claude'un stub'ı (Mirac'ın gerçek ajan kodu `kentops_agents/` altındadır)

**Amaç:** Ajan iskeleti için geçici stub ajan. Gerçek ajan mantığı `kentops_agents/` altında Mirac tarafından yazılır.

## Ne yapar

- `alerts.in` Redis Stream'ini `agents` grubuyla okur (`contracts/streams.md`).
- Aynı servisten gelen alarmları 60 sn pencerede tek olaya bağlar (BFF `/internal/incidents`).
- Yeni olayda son 5 dakika Loki logları ve bir PromQL aralık sorgusu alınır, PII maskelenir ve model
  gateway'e (`/v1/chat`, JSON modu, `MAX_TOKENS` sınırı) gönderilir. Model çıktısı analiz olarak BFF'e yazılır.
- Gateway veya Loki/Prometheus hata verirse yedek analiz (`confidence` 0.2, `needsReview` true) yazılır.

Prompt yapısı `prompt.py` içindedir ve gerçek ajan için referanstır.

## Çalıştırma

```powershell
cd services/agents
py -3.12 -m pip install -e ".[stub]"
python -m stub_agent
```

Ortam değişkenleri: `REDIS_HOST`, `REDIS_PORT`, `REDIS_PASSWORD`, `BFF_URL`, `GATEWAY_URL`, `LOKI_URL`,
`PROMETHEUS_URL`, `INTERNAL_TOKEN` (isteğe bağlı), `AGENT_NAME`, `GROUP_WINDOW_SECONDS`,
`REVIEW_CONFIDENCE_THRESHOLD`, `MAX_TOKENS`. Varsayılanlar `config.py` içindedir.

Test: `cd services/agents; py -3.12 -m pytest tests/stub_agent`. Testler ağ veya gerçek Redis kullanmaz.

Imaj: `docker build -f services/agents/stub_agent/Dockerfile -t kentops/stub-agent:dev services/agents`.
Kubernetes: `infra/platform/agents/`.
