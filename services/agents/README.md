
# KentOps Agents (`services/agents`)

**Sahip:** Mirac Alademiroğlu

Python tabanlı AIOps ajan çekirdeği:
- **Orchestrator:** Stream/alarm yönlendirme, görev zarfı (`TaskEnvelope`) ve bağlam bütçesi yönetimi.
- **`monitoring` Subagent:** İki aşamalı hibrit korelasyon + kod kontrollü çok katmanlı araştırma döngüsü (`app_log` → `trace` → `infra_event` → `change_event` → `past_incident`) + kök neden analizi.
- **`suggestion` Subagent:** Ham log görmeden yalnızca yapılandırılmış kök neden özetiyle çalışır; onaylı runbook / skill card araması, Security Guard / GitOps PR doğrulaması ve operatör önerileri üretir.
- **`postmortem`:** Olay kapanışında Markdown rapor ve `status=draft` skill card taslağı üretir.
- **`gateway/`:** Tek arayüz (`chat()`, `embed()`, `list_models()`, `get_usage()`). Geliştirmede doğrudan lokal Ollama veya Mock ile, cluster'da `model-gateway` HTTP servisiyle çalışır.

## Test
```powershell
cd services/agents
python -m pytest -q
```

Uygulama adımları ve kodlama rehberi için bkz. [IMPLEMENTATION_GUIDE.md](IMPLEMENTATION_GUIDE.md).
=======
# services/agents

**Sahip:** Mirac

**Amaç:** Python tabanlı AI ajanları (`pyproject.toml` ile yönetilir).

- `stub_agent/`: Claude'un stub ajanı.
- `kentops_agents/`: orchestrator, monitoring, suggestion, postmortem, tools ve masking modülleri.

