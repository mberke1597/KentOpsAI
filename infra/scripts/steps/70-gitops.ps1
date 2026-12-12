param(
    [ValidateSet('dev', 'demo')][string]$Profile = 'dev',
    [switch]$SkipSeed,       # do not create users/repos/tokens
    [switch]$SkipApps        # install Argo CD but do not create the Applications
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

Write-Step 'gitops: Argo CD (helm)'
. "$PSScriptRoot\..\gitops-lib.ps1"
Invoke-Kustomize 'infra\gitops\argocd'      # NetworkPolicies + git config ConfigMap (mounted by the repo-server)
Ensure-Secret -Namespace gitops -Name gitea-webhook-secret -Keys SECRET
$hook = Get-SecretValue -Namespace gitops -Name gitea-webhook-secret -Key SECRET
# Argo notifications authenticate to the BFF with ARGO_SECRET of kentops/bff-webhook-secrets (copied in-cluster, never into git).
$notifSecret = $hook
if (Test-SecretExists -Namespace kentops -Name bff-webhook-secrets) { $notifSecret = Get-SecretValue -Namespace kentops -Name bff-webhook-secrets -Key ARGO_SECRET }
# Argo's Go client resolves gitea.localhost through /etc/hosts (hostAlias = Service ClusterIP); the git CLI uses url.insteadOf.
$giteaIp = ((Invoke-Kubectl @('get', 'svc', 'gitea-http', '-n', 'gitops', '-o', 'jsonpath={.spec.clusterIP}')) | Out-String).Trim()
# Secret values go through a temp values file (never git, never the command line).
$tmpValues = Join-Path $env:TEMP ("argocd-values-" + [guid]::NewGuid().ToString('N') + '.yaml')
try {
    $lines = @(
        'global:',
        '  hostAliases:',
        "    - ip: $giteaIp",
        '      hostnames: [gitea.localhost]',
        'configs:',
        '  secret:',
        "    gogsSecret: `"$hook`"",
        'notifications:',
        '  secret:',
        '    create: true',
        '    items:',
        "      webhook-secret: `"$notifSecret`""
    )
    Set-Content -Path $tmpValues -Value $lines -Encoding ascii
    Invoke-Helm @('repo', 'add', 'argo', (Get-HelmRepo 'argo-cd'), '--force-update') | Out-Null
    Invoke-Helm @('upgrade', '--install', 'argocd', 'argo/argo-cd', '--version', (Get-HelmPin 'argo-cd'), '-n', 'gitops',
                  '-f', (Join-Path $script:RepoRoot 'infra\gitops\argocd\values.yaml'), '-f', $tmpValues, '--wait', '--timeout', '8m') |
        ForEach-Object { Write-Host ("    " + $_) }
}
finally { Remove-Item -Path $tmpValues -Force -ErrorAction SilentlyContinue }
foreach ($d in @('argocd-server', 'argocd-repo-server', 'argocd-notifications-controller')) { Wait-Rollout -Namespace gitops -Kind deployment -Name $d -TimeoutSec 240 }
Wait-Rollout -Namespace gitops -Kind statefulset -Name argocd-application-controller -TimeoutSec 240

if (-not $SkipApps) {
    Write-Step 'gitops: Argo CD project and Applications (adopts the kubectl-applied demo-city resources, deletes nothing)'
    Invoke-Kustomize 'infra\gitops\apps'
    for ($i = 0; $i -lt 60; $i++) {
        $st = ((Invoke-Kubectl @('get', 'application', 'odeme-api', '-n', 'gitops', '-o', 'jsonpath={.status.sync.status}/{.status.health.status}')) | Out-String).Trim()
        if ($st -eq 'Synced/Healthy') { break }
        Start-Sleep -Seconds 3
    }
    Write-Info "application odeme-api: $st"
    if ($st -ne 'Synced/Healthy') { throw "odeme-api did not reach Synced/Healthy (got $st)" }
}

Write-Step 'gitops: webhooks (Gitea -> Argo CD, Gitea -> BFF)'
& "$PSScriptRoot\..\gitea-webhooks.ps1"

Write-Info 'Argo CD: http://argocd.localhost (login admin; password: kubectl -n gitops get secret argocd-initial-admin-secret)'
Write-Info 'Gitea: http://gitea.localhost (login berke; password: see infra/scripts/gitea-seed.ps1 header)'
Write-Step 'gitops: done'
