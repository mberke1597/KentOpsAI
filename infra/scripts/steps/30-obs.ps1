param(
    [string]$Profile = 'dev',          # dev | demo (accepted for the step contract; no effect on this step)
    [switch]$RunSmoke                  # also apply extras/smoke and wait for the smoke jobs
)
# Step "obs": Prometheus, Loki, OpenTelemetry collector, Grafana, then the observability extras
# (dashboards, GPU exporter, NetworkPolicies). Runs standalone or as step "obs" from bootstrap.ps1.
. "$PSScriptRoot\00-common.ps1"

$ns = 'observability'
$obsDir = Join-Path $script:RepoRoot 'infra\observability'

Assert-Context
Write-Step "obs: start (profile $Profile; observability does not depend on the profile)"

# 1. Grafana admin secret. Ensure-Secret creates it with a random admin-password only if it is missing.
#    admin-user is a fixed, non-secret value; it is merged in with a patch so the key always exists.
Write-Step 'obs: grafana admin secret'
Ensure-Secret -Namespace $ns -Name 'grafana-admin' -Keys @('admin-password')
$patchFile = Join-Path $env:TEMP 'kentops-grafana-admin-user.json'
Set-Content -Path $patchFile -Value '{"stringData":{"admin-user":"admin"}}' -Encoding ascii
try {
    Invoke-Kubectl @('-n', $ns, 'patch', 'secret', 'grafana-admin', '--type=merge', '--patch-file', $patchFile) | Out-Null
}
finally {
    Remove-Item -Path $patchFile -Force -ErrorAction SilentlyContinue
}

# 2. Helm repositories (idempotent) and pinned releases.
Write-Step 'obs: helm repositories'
Invoke-Helm @('repo', 'add', 'prometheus-community', (Get-HelmRepo 'prometheus'), '--force-update') | Out-Null
Invoke-Helm @('repo', 'add', 'grafana', (Get-HelmRepo 'grafana'), '--force-update') | Out-Null
Invoke-Helm @('repo', 'add', 'open-telemetry', (Get-HelmRepo 'opentelemetry-collector'), '--force-update') | Out-Null

function Install-ObsChart {
    param([string]$Release, [string]$ChartRef, [string]$ChartName, [string]$ValuesName)
    $version = Get-HelmPin $ChartName
    $valuesFile = Join-Path $obsDir ("values\" + $ValuesName + ".yaml")
    Write-Step "obs: helm $Release ($ChartName $version)"
    Invoke-Helm @('upgrade', '--install', $Release, $ChartRef, '-n', $ns, '--version', $version,
                  '-f', $valuesFile, '--wait', '--timeout', '8m')
}

Install-ObsChart -Release 'prometheus'     -ChartRef 'prometheus-community/prometheus'         -ChartName 'prometheus'             -ValuesName 'prometheus'
Install-ObsChart -Release 'loki'           -ChartRef 'grafana/loki'                           -ChartName 'loki'                   -ValuesName 'loki'
Install-ObsChart -Release 'otel-collector' -ChartRef 'open-telemetry/opentelemetry-collector' -ChartName 'opentelemetry-collector' -ValuesName 'otel-collector'
Install-ObsChart -Release 'grafana'        -ChartRef 'grafana/grafana'                        -ChartName 'grafana'                -ValuesName 'grafana'

# 3. Extras: dashboards ConfigMap, GPU exporter, NetworkPolicies.
Write-Step 'obs: extras (dashboards, gpu-exporter, networkpolicies)'
Invoke-Kustomize (Join-Path $obsDir 'extras')

# 4. Rollout waits.
Wait-Rollout -Namespace $ns -Kind statefulset -Name 'prometheus' -TimeoutSec 300
Wait-Rollout -Namespace $ns -Kind statefulset -Name 'alertmanager' -TimeoutSec 300
Wait-Rollout -Namespace $ns -Kind statefulset -Name 'loki' -TimeoutSec 300
Wait-Rollout -Namespace $ns -Kind deployment -Name 'otel-collector' -TimeoutSec 300
Wait-Rollout -Namespace $ns -Kind deployment -Name 'grafana' -TimeoutSec 300
Wait-Rollout -Namespace $ns -Kind deployment -Name 'gpu-exporter' -TimeoutSec 300

# 5. Optional smoke test: telemetrygen sends logs and metrics, smoke-verify checks Loki and Prometheus.
#    Jobs are immutable, so the previous run is deleted first.
if ($RunSmoke) {
    Write-Step 'obs: smoke test'
    Invoke-Kubectl @('-n', $ns, 'delete', 'job', 'telemetrygen-smoke', 'smoke-verify', '--ignore-not-found') | Out-Null
    Invoke-Kustomize (Join-Path $obsDir 'extras\smoke')
    Wait-Job -Namespace $ns -Name 'telemetrygen-smoke' -TimeoutSec 180
    Wait-Job -Namespace $ns -Name 'smoke-verify' -TimeoutSec 300
}

Write-Info 'Grafana: http://grafana.localhost (anonymous viewer; admin credentials in Secret grafana-admin)'
Write-Step "obs: done"
