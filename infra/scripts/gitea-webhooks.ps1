# Creates or updates the webhooks of ibb/city-manifests (idempotent). Run by steps/70-gitops.ps1 or standalone.
#   1. Gitea push        -> Argo CD  http://argocd-server.gitops.svc/api/webhook     (instant refresh instead of waiting for the poll)
#   2. Gitea pull_request -> BFF     <BffUrl>/internal/webhooks/gitea                (fixPrOpened / fixPrMerged / closed)
# Signatures are HMAC-SHA256 in X-Gitea-Signature. The Argo hook uses gitops/gitea-webhook-secret; the BFF hook uses GITEA_SECRET from\n# kentops/bff-webhook-secrets (owned by the BFF; the value is read in-cluster and never written to git). Without that Secret the BFF hook\n# falls back to the gitops secret.
# Argo CD notifications -> BFF /internal/webhooks/argocd is configured in infra/gitops/argocd/values.yaml; it sends the same secret in
# the header X-KentOps-Webhook-Secret (notification webhooks cannot compute an HMAC).
# The BFF reads the shared secret from a Secret it owns: copy gitops/gitea-webhook-secret key SECRET into kentops (Phase 4 decides the name).
param(
    [string]$BffUrl = 'http://bff.kentops.svc:8080',
    [string]$ArgoUrl = 'http://argocd-server.gitops.svc/api/webhook',
    [switch]$NoArgo
)
. "$PSScriptRoot\steps\00-common.ps1"
. "$PSScriptRoot\gitops-lib.ps1"
Assert-Context
Write-Step 'gitea-webhooks'
$repo = 'ibb/city-manifests'
$secret = Get-SecretValue -Namespace gitops -Name gitea-webhook-secret -Key SECRET
$bffSecret = $secret
if (Test-SecretExists -Namespace kentops -Name bff-webhook-secrets) { $bffSecret = Get-SecretValue -Namespace kentops -Name bff-webhook-secrets -Key GITEA_SECRET }
$admin = Get-SecretValue -Namespace gitops -Name gitea-admin -Key password
$wanted = @()
if (-not $NoArgo) { $wanted += [pscustomobject]@{ Url = $ArgoUrl; Events = @('push'); Secret = $secret } }
$wanted += [pscustomobject]@{ Url = "$($BffUrl.TrimEnd('/'))/internal/webhooks/gitea"; Events = @('pull_request'); Secret = $bffSecret }
try {
    $base = Start-GiteaForward
    $existing = @((Invoke-GiteaApi -BaseUrl $base -Method GET -Path "/repos/$repo/hooks" -User berke -Password $admin).Data)
    # Hooks of an earlier run that point at another BffUrl (for example the request catcher) are replaced, not duplicated.
    foreach ($h in $existing) {
        $u = $h.config.url
        $isOurs = ($u -like '*/internal/webhooks/gitea') -or ($u -like '*/api/webhook')
        if ($isOurs -and -not ($wanted | Where-Object { $_.Url -eq $u })) {
            Invoke-GiteaApi -BaseUrl $base -Method DELETE -Path "/repos/$repo/hooks/$($h.id)" -User berke -Password $admin | Out-Null
            Write-Info "removed old webhook $u"
        }
    }
    foreach ($w in $wanted) {
        $body = @{ type = 'gitea'; active = $true; events = $w.Events; branch_filter = '*'
            config = @{ url = $w.Url; content_type = 'json'; secret = $w.Secret } }
        $hit = $existing | Where-Object { $_.config.url -eq $w.Url } | Select-Object -First 1
        if ($hit) {
            Invoke-GiteaApi -BaseUrl $base -Method PATCH -Path "/repos/$repo/hooks/$($hit.id)" -User berke -Password $admin -Body $body | Out-Null
            Write-Info "webhook updated: $($w.Url) ($($w.Events -join ','))"
        }
        else {
            Invoke-GiteaApi -BaseUrl $base -Method POST -Path "/repos/$repo/hooks" -User berke -Password $admin -Body $body | Out-Null
            Write-Info "webhook created: $($w.Url) ($($w.Events -join ','))"
        }
    }
}
finally { Stop-GiteaForward }
Write-Step 'gitea-webhooks: done'
