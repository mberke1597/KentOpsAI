# Fix PR format (gitea-pr, v1)

Who: the suggestion agent (Mirac) opens the PR with the `kentops-bot` token; Berke owns Gitea, branch protection and the BFF webhook.
Remediation is GitOps only (ADR-0002): merging the PR is the human approval, Argo CD then syncs. The bot can open PRs and push
branches but cannot merge (this is tested in Phase 6).

## Repository and scope
- Repo: `ibb/city-manifests` (seeded from `infra/city-manifests/`). Base branch: `main` (protected: push/merge whitelist is only the `operators` team).
- Allowed paths, enforced by the Security Guard before the PR is opened: `**/kustomization.yaml` (only the `images[].newTag` field)
  and `**/configmap*.yaml` (only values under `data:`). Anything else (Deployments, Secrets, RBAC, NetworkPolicy, application code) is rejected.
- One PR changes one service and one concern.

## Branch
`ai/fix-<incidentShortId>-<slug>`: `incidentShortId` = first 8 hex digits of the incident id, `slug` = `image-revert` or `config-<key>` in lower case ASCII, max 40 chars.
Example: `ai/fix-3f6b1d8e-image-revert`.

## Labels
`kentops-ai` and `team/<team>` (for example `team/odeme`). Create the labels in the seed job if missing.

## Title
`[KentOps AI] <service>: <short change in Turkish> (INC-<number, 4 digits>)`
Examples: `[KentOps AI] odeme-api: image 1.4.2 -> 1.4.1 geri al (INC-0042)`, `[KentOps AI] ispark-park-service: DB_POOL_MAX 20 -> 50 (INC-0057)`.

## Body (Turkish, Markdown, these headings in this order)
```
## Özet
## Kök neden (güven %82)
## Kanıtlar
## Değişiklik
## Doğrulama adımları
## Geri alma
## Olay
```
- Kök neden: hypothesis plus confidence as percent; if `needsReview` is true add the line "Bu analiz için insan incelemesi gerekli."
- Kanıtlar: each item is the evidence id, the PromQL/LogQL query in a code block and the PII-masked excerpt (never raw logs).
- Değişiklik: the exact diff summary (`image tag 1.4.2 -> 1.4.1`).
- Doğrulama adımları: the metrics/log checks that must return to normal after the sync.
- Geri alma: how to revert the PR (revert commit).
- Olay: link `http://kentops.localhost/operator/incidents/<incidentId>`.
Log or evidence text inside the body is quoted data and must be inside code fences.

## After opening
1. The agent calls `POST /internal/incidents/{id}/fix-prs` (`internal-api.openapi.yaml`, `CreateFixPr`), the BFF publishes `fixpr.opened`.
2. The Gitea webhook (`POST /internal/webhooks/gitea`) updates the state: `open` (UI: `waiting`), `merged` (with the `merged_by.login` as approver), `closed`.
3. Argo CD notifications call `POST /internal/webhooks/argocd`; the BFF publishes `sync.completed`; alerts resolve; the incident becomes `resolved`.

## Permissions summary
| Actor | May | May not |
|---|---|---|
| `kentops-bot` | push `ai/*` branches, open PRs, comment | push or merge `main`, change settings |
| `release-bot` | push to `main` (simulates a bad deploy; chaos only) | - |
| operators (`berke`, ...) | review, merge | - |
