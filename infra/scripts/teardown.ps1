# KentOps teardown: removes ONLY this project's namespaces and the ingress-nginx Helm release.
# Never touches kube-system, other namespaces, or other kube contexts.
# Usage:
#   .\infra\scripts\teardown.ps1 -Yes                 # delete all six project namespaces + ingress-nginx
#   .\infra\scripts\teardown.ps1 -Yes -KeepData       # keep data and kentops-ai (PVCs: Postgres, Redis, Ollama models)
param(
    [switch]$Yes,
    [switch]$KeepData
)

$ErrorActionPreference = 'Stop'
. "$PSScriptRoot\steps\00-common.ps1"

if (-not $Yes) {
    throw 'Teardown deletes namespaces and their data. Re-run with -Yes to confirm.'
}

$projectNamespaces = @('kentops', 'kentops-ai', 'data', 'observability', 'demo-city', 'gitops')
$dataNamespaces = @('data', 'kentops-ai')

Write-Step "teardown: context $($script:Ctx)"
Assert-Context

$targets = $projectNamespaces
if ($KeepData) {
    $targets = @($projectNamespaces | Where-Object { $dataNamespaces -notcontains $_ })
    Write-Info "-KeepData: keeping namespaces $($dataNamespaces -join ', ')"
}

Write-Step "teardown: ingress-nginx helm release"
$releases = Invoke-Helm @('list', '-n', 'ingress-nginx', '-q')
if (@($releases | Where-Object { $_ -eq 'ingress-nginx' }).Count -gt 0) {
    Invoke-Helm @('uninstall', 'ingress-nginx', '-n', 'ingress-nginx', '--wait') | ForEach-Object { Write-Host ("    " + $_) }
}
else {
    Write-Info 'release ingress-nginx not installed, nothing to uninstall'
}

Write-Step "teardown: namespaces"
foreach ($ns in (@($targets) + @('ingress-nginx'))) {
    Write-Info "deleting namespace $ns"
    Invoke-Kubectl @('delete', 'namespace', $ns, '--ignore-not-found', '--wait=false') | ForEach-Object { Write-Host ("    " + $_) }
}

Write-Step "teardown: done (namespace finalization may take a minute; check with kubectl get ns)"
