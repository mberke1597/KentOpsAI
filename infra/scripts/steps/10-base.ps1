# Step 'base': namespaces + default NetworkPolicies (Kustomize) and ingress-nginx (Helm).
# Runs standalone (.\infra\scripts\steps\10-base.ps1 -Profile dev) or via bootstrap.ps1 -Only base. Idempotent.
param([ValidateSet('dev', 'demo')][string]$Profile = 'dev')

. "$PSScriptRoot\00-common.ps1"

Write-Step "base: start (profile $Profile)"
$cfg = Get-ProfileConfig -Profile $Profile
Write-Info "profile $Profile uses chat model $($cfg.ChatModel), embed model $($cfg.EmbedModel) (dim $($cfg.EmbedDim))"

Assert-Context

Write-Step "base: namespaces and NetworkPolicies (kustomize infra/base)"
Invoke-Kustomize -Dir 'infra/base'

Write-Step "base: ingress-nginx (helm)"
$pin = Get-HelmPin -Name 'ingress-nginx'
$repo = Get-HelmRepo -Name 'ingress-nginx'
Invoke-Helm @('repo', 'add', 'ingress-nginx', $repo, '--force-update') | Out-Null
Invoke-Helm @('repo', 'update', 'ingress-nginx') | Out-Null
$values = Join-Path $script:RepoRoot 'infra\base\ingress-nginx\values.yaml'
Invoke-Helm @(
    'upgrade', '--install', 'ingress-nginx', 'ingress-nginx/ingress-nginx',
    '--version', $pin,
    '-n', 'ingress-nginx', '--create-namespace',
    '-f', $values,
    '--wait', '--timeout', '5m'
) | ForEach-Object { Write-Host ("    " + $_) }

Invoke-Kubectl @('label', 'namespace', 'ingress-nginx', 'kentops.io/zone=edge', '--overwrite') | Out-Null
Write-Info "namespace ingress-nginx labeled kentops.io/zone=edge"

Write-Step "base: verification (kubectl get ns)"
Invoke-Kubectl @('get', 'namespaces', '-L', 'kentops.io/zone') | ForEach-Object { Write-Host ("    " + $_) }

Write-Step "base: done"
