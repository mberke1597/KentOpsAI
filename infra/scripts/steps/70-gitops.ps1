param(
    [ValidateSet('dev', 'demo')][string]$Profile = 'dev',
    [switch]$SkipSeed        # deploy Gitea only, do not create users/repos/tokens
)
# Step "gitops": Gitea (namespace gitops) and, once the Argo CD branch is merged, Argo CD with the demo-city Applications.
# Prerequisites: steps base and platform are done (namespaces exist; stub-odeme is running, still applied with kubectl).
# Idempotent. Runs standalone or as `bootstrap.ps1 -Only gitops`. Secret values are never printed.
. "$PSScriptRoot\00-common.ps1"

Assert-Context
Write-Step "gitops: start (profile $Profile)"

Write-Step 'gitops: secrets (generated in-cluster, never in git)'
Ensure-Secret -Namespace gitops -Name gitea-secrets -Keys SECRET_KEY

Write-Step 'gitops: Gitea'
Invoke-Kustomize 'infra\gitops\gitea'
Wait-Rollout -Namespace gitops -Kind deployment -Name gitea -TimeoutSec 240

if (-not $SkipSeed) {
    & "$PSScriptRoot\..\gitea-seed.ps1"
}

Write-Info 'Gitea: http://gitea.localhost (login berke; password: see infra/scripts/gitea-seed.ps1 header)'
Write-Step 'gitops: done'
