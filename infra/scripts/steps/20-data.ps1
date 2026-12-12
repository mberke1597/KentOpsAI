# Step 'data': postgres (namespace data) and redis (namespace kentops), then their smoke Jobs.
# Run standalone:  .\infra\scripts\steps\20-data.ps1 -Profile dev|demo
# Also run by bootstrap.ps1 (-Only data). Secrets are generated only if missing and never printed.
param([string]$Profile = 'dev')
. "$PSScriptRoot\00-common.ps1"

Write-Step "data: start (profile $Profile)"
Assert-Context

$cfg = Get-ProfileConfig $Profile

Ensure-Secret -Namespace data -Name postgres-credentials -Keys POSTGRES_PASSWORD,KENTOPS_BFF_PASSWORD,KENTOPS_AGENT_RO_PASSWORD
Ensure-Secret -Namespace kentops -Name redis-credentials -Keys REDIS_PASSWORD

$pgOverlay    = Join-Path $script:RepoRoot "infra\platform\postgres\overlays\$($cfg.KustomizeOverlay)"
$redisBase    = Join-Path $script:RepoRoot "infra\platform\redis\base"
$pgSmoke      = Join-Path $script:RepoRoot "infra\platform\postgres\smoke"
$redisSmoke   = Join-Path $script:RepoRoot "infra\platform\redis\smoke"

Write-Info "applying postgres overlay '$($cfg.KustomizeOverlay)' (embed model $($cfg.EmbedModel), dim $($cfg.EmbedDim))"
Invoke-Kustomize $pgOverlay

Write-Info "applying redis base"
Invoke-Kustomize $redisBase

Wait-Rollout -Namespace data -Kind statefulset -Name postgres -TimeoutSec 300
Wait-Rollout -Namespace kentops -Kind statefulset -Name redis -TimeoutSec 180

# Jobs are immutable: remove any previous run before applying the smoke kustomization again.
Write-Info "postgres smoke"
Invoke-Kubectl -Args @('-n', 'data', 'delete', 'job', 'postgres-smoke', '--ignore-not-found')
Invoke-Kustomize $pgSmoke
Wait-Job -Namespace data -Name postgres-smoke -TimeoutSec 120

Write-Info "redis smoke"
Invoke-Kubectl -Args @('-n', 'kentops', 'delete', 'job', 'redis-smoke', '--ignore-not-found')
Invoke-Kustomize $redisSmoke
Wait-Job -Namespace kentops -Name redis-smoke -TimeoutSec 120

Write-Step "data: done"
