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

Write-Step "loggen: tagging the release anchor image (kentops/istanbulkart-qr-service 1.8.6 and 1.9.0 = same build)"
foreach ($t in @('1.8.6', '1.9.0')) {
    $r = Invoke-NativeCapture -Exe 'docker' -Arguments @('tag', 'kentops/loggen:dev', "kentops/istanbulkart-qr-service:$t")
    if ($r.ExitCode -ne 0) { throw "docker tag kentops/istanbulkart-qr-service:$t failed (exit $($r.ExitCode)); build kentops/loggen:dev first (run without -SkipBuild)" }
}

Write-Step "loggen: applying infra/platform/loggen (namespace demo-city)"
Invoke-Kustomize "$script:RepoRoot\infra\platform\loggen"
# The image is tagged :dev and the ConfigMap feeds env vars, so neither change reaches running pods by itself: restart to pick both up.
Invoke-Kubectl @('rollout', 'restart', 'deployment/loggen', '-n', 'demo-city') | Out-Null
Wait-Rollout -Namespace demo-city -Kind deployment -Name loggen -TimeoutSec $TimeoutSec

Write-Info "Control API (cluster-internal): kubectl --context docker-desktop -n demo-city port-forward svc/loggen-control 18081:8081"
Write-Info "  GET /scenarios, POST /scenarios/{id}/start|stop, GET /labels   (ports: 8081 ispark, 8082 istanbulkart, 8083 metro)"
Write-Step "loggen: done"
