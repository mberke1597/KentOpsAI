# Step "loggen": builds the loggen image locally (no registry on the dev cluster) and applies infra/platform/loggen to demo-city.
# loggen = synthetic log generators (ispark, istanbulkart, metro, traffic) that stream real-time OTLP logs to the OTel Collector.
# Only resources named loggen* are touched. Use -SkipBuild when the image kentops/loggen:dev already exists.
param(
    [ValidateSet('dev', 'demo')]
    [string]$Profile = 'dev',
    [switch]$SkipBuild,
    [int]$TimeoutSec = 180
)
. "$PSScriptRoot\00-common.ps1"

Assert-Context

if (-not $SkipBuild) {
    Write-Step "loggen: building image kentops/loggen:dev"
    $r = Invoke-NativeCapture -Exe 'docker' -Arguments @('build', '-t', 'kentops/loggen:dev', (Join-Path $script:RepoRoot 'loggen'))
    $r.Output | Select-Object -Last 5 | ForEach-Object { Write-Info $_ }
    if ($r.ExitCode -ne 0) { throw "docker build failed (exit $($r.ExitCode))" }
}

Write-Step "loggen: applying infra/platform/loggen (namespace demo-city)"
Invoke-Kustomize "$script:RepoRoot\infra\platform\loggen"
Wait-Rollout -Namespace demo-city -Kind deployment -Name loggen -TimeoutSec $TimeoutSec

Write-Info "Control API (cluster-internal): kubectl --context docker-desktop -n demo-city port-forward svc/loggen-control 18081:8081"
Write-Info "  GET /scenarios, POST /scenarios/{id}/start|stop   (ports: 8081 ispark, 8082 istanbulkart, 8083 metro, 8084 traffic). Etiketler: kubectl exec deploy/loggen -c <app> -- cat /var/run/loggen/<app>.jsonl"
Write-Step "loggen: done"
