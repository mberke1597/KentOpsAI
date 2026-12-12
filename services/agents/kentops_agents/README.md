# services/agents/kentops_agents

**Sahip:** Mirac

**Amaç:** KentOps ajanlarının asıl Python paketi: `orchestrator/`, `monitoring/`, `suggestion/`, `postmortem/`, `tools/`, `masking/`.

## Skill: `gitea_fix_pr` (`skills/gitea_fix_pr.py`)

Deterministik GitOps düzeltme PR'ı aracı (`contracts/gitea-pr.md`); LLM kullanmaz.

- `apply_change(text, FixChange)`: `kustomization.yaml` içinde `images[].newTag` veya `configmap` `data:` değerini satır bazlı, yorum ve tırnak biçimini koruyarak değiştirir. Beklenen eski değer tutmazsa `ChangeError`.
- `build_branch_name`, `build_title`, `build_body`: branch (`ai/fix-<8 hex>-<slug>`), başlık (`[KentOps AI] ...`) ve Türkçe gövde (7 başlık, kanıtlar PII maskeli ve kod bloğunda).
- `GiteaFixPrClient.open_fix_pr(root_cause, change, incident_number)`: Security Guard, idempotency, `ai/*` branch, commit, etiketler, PR. Bot asla `main`'e yazmaz ve merge etmez; engellenen değişiklik `GuardBlocked` fırlatır.
- `register_with_bff(...)`: PR'ı BFF `POST /internal/incidents/{id}/fix-prs` ucuna bildirir; 404 veya bağlantı hatası uyarı olarak loglanır.
- Ortam değişkenleri: `GITEA_URL` (varsayılan `http://gitea-http.gitops.svc:3000`), `GITEA_BOT_TOKEN` (zorunlu, loglanmaz).
- Kentops arayüz tabanı için `GiteaFixPrClient(kentops_base_url=...)` (varsayılan `http://kentops.localhost`).
