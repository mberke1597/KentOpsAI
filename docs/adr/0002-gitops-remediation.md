# ADR-0002: Remediation through GitOps pull requests, not direct cluster writes

**Status:** Proposed
**Date:** 2026-12-12
**Deciders:** KentOps team (backend, frontend, platform)

**Supersedes:** the `executor` component and the "real remediation through the Kubernetes API" argument in ADR-0001.

## Context

KentOps AI is an AIOps operations center for municipal services (see `plan.md` and `spec.md`). When the AI finds
the probable cause of an incident, for example a bad release of `odeme-api`, it must propose a fix. The fix has to
be real and reviewable, and a human has to approve it before anything changes in the cluster.

ADR-0001 proposed an `executor` pod that changes the cluster directly through the Kubernetes API (rollout undo,
restart, scale), limited by RBAC to the `demo-city` namespace. That design has three problems for this project:

- The AI-side component holds write access to the cluster. Even with RBAC limits, a prompt-injected log line
  (plan.md risk R14) would be one step away from a cluster change.
- The human approval step is an extra button in KentOps, not a step recorded anywhere that the city's operations
  team already uses.
- The desired state of `demo-city` lives in the cluster and not in version control, so a rollback made by the
  executor can drift from what is declared in the repository.

Constraints that shape the decision:

- Everything runs locally in the cluster: Gitea and Argo CD are deployed in-cluster (namespace `gitops`), and no
  AI component may reach the internet (see ADR-0003).
- The demo must show a real rollback, not a mock-up. The rollback must be visible in Git history and in Argo CD.
- The AI's Git identity (`kentops-bot`) must be able to open pull requests and push branches, but must not be able
  to merge into `main`.

## Decision

All remediation goes through **GitOps**. The AI never changes the cluster. It opens a **pull request** in Gitea
against the manifest repository `ibb/city-manifests`, and Argo CD synchronizes the cluster after a human merges.

- **Human approval** = merging the pull request.
- **Audit trail** = Git history (commit, author, PR description, review comments).
- **AI permissions** = the bot token (`kentops-bot`) can open PRs and push to branches. It cannot merge, and it has
  no write access to `main`, which is protected in `ibb/city-manifests`. Push and merge on `main` are allowed only
  for `berke` and the `operators` team. The protection is tested by an automated script (plan.md Phase 6).
- **Sync** = Argo CD reconciles `demo-city` from `main`, triggered by the Gitea webhook and by a 30 second
  reconciliation interval (`timeout.reconciliation: 30s`).

**Scope of an AI fix PR** (plan.md section 5.6):

- Only files under `infra/city-manifests/**`: the `kustomization.yaml` image tag and `configmap` values.
- Application code is never changed by an AI fix PR.
- Branch: `ai/fix-<incidentShortId>-<slug>`. Labels: `kentops-ai`, `team/<team>`.
- Body (Turkish): summary, root cause with confidence, evidence (PromQL/LogQL and masked quotes), change,
  verification steps, rollback, and a link to the incident in KentOps.

The fix PR is defined in plan.md section 5.6 and implemented in Phase 6.

## Options considered

### Option (a): Executor with the Kubernetes API

A small `executor` service performs `kubectl rollout undo`, `restart` or `scale` on `demo-city` through the
Kubernetes API, after an operator approves in KentOps. The ServiceAccount is limited by RBAC to `get`, `list` and
`patch` on `demo-city` deployments.

| Dimension | Assessment |
|---|---|
| Human approval | Button in KentOps; not recorded in Git |
| Audit trail | Kubernetes events and KentOps database; desired state is not versioned |
| AI write access to cluster | Yes, through the executor (RBAC-limited) |
| Demo realism | Real rollback, but the cluster drifts from the repository |
| Extra components | Executor service and RBAC roles |
| Time to fix taking effect | Seconds |

**Pros:** fastest path to a visible rollback; no Git or Argo CD dependency.
**Cons:** AI-side component with cluster write access; desired state diverges from Git; approval is not visible to
the operations team in their normal tooling.

### Option (b): GitOps pull request (chosen)

The AI opens a PR in Gitea. A human merges it. Argo CD syncs the cluster.

| Dimension | Assessment |
|---|---|
| Human approval | Merge of the PR, in Gitea |
| Audit trail | Git history |
| AI write access to cluster | None; the AI can only open PRs and push branches |
| Demo realism | Real rollback; the cluster always matches Git |
| Extra components | Gitea and Argo CD, both in-cluster |
| Time to fix taking effect | Merge time plus sync (target: at most 30 seconds, to be measured in Phase 6) |

**Pros:** no AI component writes to the cluster; the approval is a normal code-review step; the desired state is
versioned; the same flow works for a city's own GitOps setup.
**Cons:** slower than auto-remediation, because a person must merge; requires Gitea and Argo CD, which add memory
use; bot permissions must be tested, not assumed.

### Option (c): Suggestions only

The AI shows the root cause and a suggested fix in the UI. Nothing is written anywhere; the operator applies the fix
by hand.

| Dimension | Assessment |
|---|---|
| Human approval | Implicit; the operator acts outside the system |
| Audit trail | None inside KentOps |
| AI write access to cluster | None |
| Demo realism | Low; no rollback is shown |
| Extra components | None |
| Time to fix taking effect | Manual |

**Pros:** simplest; no extra components; no permission risk.
**Cons:** the jury does not see remediation; the "provable" human-in-the-loop flow is missing.

## Consequences

- **Easier:** the AI has no path to change the cluster directly; approval and audit come from Git; desired state in
  Argo CD always matches the repository; the fix is reviewable by the same people who review code.
- **Harder:**
  - The fix is slower than auto-remediation, because a person must merge before Argo CD syncs. This is intended.
  - Gitea and Argo CD add memory and CPU use on a single laptop with one 12 GB GPU. See plan.md risk R3 (memory
    budget) and set Argo CD to a minimal install (dex and applicationset disabled).
  - Sync delay depends on the webhook and on reconciliation. Plan.md risk R6 covers this: the Gitea webhook plus
    `timeout.reconciliation: 30s` should give a short delay. If it is slower in practice, the fallback is a manual
    "Sync" in the Argo CD UI, which is a human action.
  - Bot permissions must be tested. Plan.md risk R7 (bot permissions too broad) is handled by branch protection and
    an automated test that proves the bot cannot push to or merge into `main`. The fallback is a bot that opens
    PRs from a fork, so it has no write access to the main repository.
  - Gitea and Argo CD must be running before the remediation demo works. Plan.md risk R9 covers the case where
    the work is late. Plan.md risk R10 (cluster failure on demo day) is covered by the fallback Compose file.
- **Revisit:** if the team later needs automatic remediation for low-risk fixes, it needs a new ADR. That ADR must
  define which changes can bypass human merge, and it must not give the AI direct cluster write access.

## Action items

1. [ ] Gitea Helm release in namespace `gitops`, plus `gitea-seed` job: org `ibb`, users `berke` (admin),
   `kentops-bot`, `release-bot`, team `operators` (plan.md Phase 6, `feat/gitops-gitea`)
2. [ ] Branch protection on `main` of `ibb/city-manifests`: push and merge allowed only for `operators`
3. [ ] Automated test: a push and a merge attempt with the bot token on `main` must be rejected
4. [ ] Argo CD Helm release (minimal: dex and applicationset disabled), `timeout.reconciliation: 30s`, Gitea webhook
5. [ ] `AppProject demo-city` limited to namespace `demo-city` and repository `ibb/city-manifests`
6. [ ] Reference fix PR helper in `services/agents/stub_agent/gitea_pr.py` that follows plan.md section 5.6
7. [ ] Remove the `executor` component and its RBAC role from the design, and mark them superseded in the
   Kubernetes diagrams (see ADR-0001)
8. [ ] Measure the time from merge to Argo CD sync, and record it in this ADR before setting status to `Accepted`
