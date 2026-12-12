param(
    [ValidateSet('dev', 'demo')][string]$Profile = 'dev',
    [switch]$SkipBuild,        # reuse the images already in the local Docker store
    [switch]$SkipRules         # do not re-run the prometheus Helm release (alert rules)
)
# Step "platform": builds the Phase 2 images locally (no registry), creates/copies secrets, then deploys
# model-gateway, bff (+ migrations), the stub app (demo-city), the stub agent and web.
# Prerequisites: steps base, data, obs and ai are done and the models are pulled (pull-models.ps1).
# Idempotent. Runs standalone or as `bootstrap.ps1 -Only platform`. Secret values are never printed.
. "$PSScriptRoot\00-common.ps1"

Assert-Context
$cfg = Get-ProfileConfig $Profile
Write-Step "platform: start (profile $Profile, chat model $($cfg.ChatModel))"

function Invoke-DockerBuild {
    param([Parameter(Mandatory)][string]$Tag, [Parameter(Mandatory)][string]$Context, [string]$File)
    $dockerArgs = @('build', '-t', $Tag)
    if ($File) { $dockerArgs += @('-f', (Join-Path $script:RepoRoot $File)) }
    $dockerArgs += (Join-Path $script:RepoRoot $Context)
    Write-Info "docker build -t $Tag"
    $r = Invoke-NativeCapture -Exe 'docker' -Arguments $dockerArgs
    if ($r.ExitCode -ne 0) {
        $r.Output | Select-Object -Last 40 | ForEach-Object { Write-Host $_ }
        throw "docker build $Tag failed (exit $($r.ExitCode))"
    }
}

function Copy-Secret {
    # Copies a Secret between namespaces (secrets are namespaced). Values stay in memory, never printed.
    param([string]$Name, [string]$From, [string]$To, [string[]]$Keys)
    $json = Invoke-Kubectl @('get', 'secret', $Name, '-n', $From, '-o', 'json')
    $obj = ($json -join "`n") | ConvertFrom-Json
    if ($Keys) {
        # Copy only the named keys (least privilege, e.g. never the Postgres superuser password).
        $filtered = [ordered]@{}
        foreach ($k in $Keys) { $filtered[$k] = $obj.data.$k }
        $obj.data = [pscustomobject]$filtered
    }
    $copy = [pscustomobject]@{
        apiVersion = 'v1'; kind = 'Secret'; type = 'Opaque'
        metadata = [pscustomobject]@{ name = $Name; namespace = $To; labels = [pscustomobject]@{ 'app.kubernetes.io/part-of' = 'kentops' } }
        data = $obj.data
    }
    $tmp = Join-Path $env:TEMP ("kentops-secret-" + [guid]::NewGuid().ToString('N') + '.json')
    try {
        Set-Content -Path $tmp -Value ($copy | ConvertTo-Json -Depth 6) -Encoding ascii
        Invoke-Kubectl @('apply', '-f', $tmp) | Out-Null
    }
    finally {
        Remove-Item -Path $tmp -Force -ErrorAction SilentlyContinue
    }
    Write-Info "secret $From/$Name copied to $To (values not shown)"
}

# 1. Images
if (-not $SkipBuild) {
    Write-Step 'platform: docker images'
    Invoke-DockerBuild -Tag 'kentops/stub-odeme:dev' -Context 'apps\stub-odeme'
    Invoke-DockerBuild -Tag 'kentops/bff:dev' -Context '.' -File 'services\bff\Dockerfile'
    Invoke-DockerBuild -Tag 'kentops/model-gateway:dev' -Context '.' -File 'services\model-gateway\Dockerfile'
    Invoke-DockerBuild -Tag 'kentops/stub-agent:dev' -Context 'services\agents' -File 'services\agents\stub_agent\Dockerfile'
    Invoke-DockerBuild -Tag 'kentops/web:dev' -Context 'web'
}

# The GitOps manifests (infra/city-manifests/stub-odeme) pin 1.4.1 / 1.4.2. Both tags are the same local build.
foreach ($t in @('1.4.1', '1.4.2')) {
    [void](Invoke-NativeCapture -Exe 'docker' -Arguments @('tag', 'kentops/stub-odeme:dev', "kentops/stub-odeme:$t"))
}

# 2. Secrets: internal token for /internal, redis password for the agents namespace.
Write-Step 'platform: secrets'
Ensure-Secret -Namespace kentops -Name bff-internal-token -Keys TOKEN
Copy-Secret -Name bff-internal-token -From kentops -To kentops-ai
Copy-Secret -Name redis-credentials -From kentops -To kentops-ai
Copy-Secret -Name postgres-credentials -From data -To kentops -Keys KENTOPS_BFF_PASSWORD   # BFF connects as kentops_bff
Ensure-Secret -Namespace kentops -Name bff-webhook-secrets -Keys GITEA_SECRET, ARGO_SECRET   # Gitea / Argo CD webhook shared secrets

# ConfigMaps for the BFF: embedding dimension (copied from namespace data, single source of truth) and topology.yaml.
Write-Step 'platform: bff configmaps'
$embJson = Invoke-Kubectl @('get', 'configmap', 'kentops-embedding', '-n', 'data', '-o', 'json')
$emb = ($embJson -join "`n") | ConvertFrom-Json
$embTmp = Join-Path $env:TEMP ("kentops-emb-" + [guid]::NewGuid().ToString('N') + '.yaml')
try {
    Set-Content -Path $embTmp -Encoding ascii -Value @(
        'apiVersion: v1', 'kind: ConfigMap', 'metadata:', '  name: kentops-embedding', '  namespace: kentops',
        '  labels:', '    app.kubernetes.io/part-of: kentops', 'data:',
        "  EMBED_DIM: `"$($emb.data.EMBED_DIM)`"", "  EMBED_MODEL: `"$($emb.data.EMBED_MODEL)`"")
    Invoke-Kubectl @('apply', '-f', $embTmp) | Out-Null
}
finally { Remove-Item -Path $embTmp -Force -ErrorAction SilentlyContinue }
$topoYaml = Invoke-Kubectl @('create', 'configmap', 'kentops-topology', '-n', 'kentops',
    "--from-file=topology.yaml=$(Join-Path $script:RepoRoot 'contracts\topology.yaml')", '--dry-run=client', '-o', 'yaml')
$topoTmp = Join-Path $env:TEMP ("kentops-topo-" + [guid]::NewGuid().ToString('N') + '.yaml')
try {
    Set-Content -Path $topoTmp -Value ($topoYaml -join "`n") -Encoding utf8
    Invoke-Kubectl @('apply', '-f', $topoTmp) | Out-Null
}
finally { Remove-Item -Path $topoTmp -Force -ErrorAction SilentlyContinue }

# 3. Alert rules: re-apply the prometheus release so the demo-city rule group is loaded.
if (-not $SkipRules) {
    Write-Step 'platform: prometheus alert rules (helm upgrade)'
    Invoke-Helm @('repo', 'add', 'prometheus-community', (Get-HelmRepo 'prometheus'), '--force-update') | Out-Null
    Invoke-Helm @('upgrade', '--install', 'prometheus', 'prometheus-community/prometheus', '-n', 'observability',
                  '--version', (Get-HelmPin 'prometheus'), '-f', (Join-Path $script:RepoRoot 'infra\observability\values\prometheus.yaml'),
                  '--wait', '--timeout', '8m') | Out-Null
    Wait-Rollout -Namespace observability -Kind statefulset -Name prometheus -TimeoutSec 300
}
Write-Step 'platform: grafana dashboards'
Invoke-Kustomize 'infra\observability\extras'

# 4. Workloads. The migration Job runs before the BFF starts (Jobs are immutable: delete the old run first).
Write-Step 'platform: model-gateway'
Invoke-Kustomize "infra\platform\model-gateway\overlays\$($cfg.KustomizeOverlay)"

Write-Step 'platform: bff migrations'
Invoke-Kubectl @('-n', 'data', 'delete', 'job', 'bff-migrations', '--ignore-not-found') | Out-Null
Invoke-Kustomize 'infra\platform\bff\migrations'
Wait-Job -Namespace data -Name bff-migrations -TimeoutSec 180

Write-Step 'platform: bff'
Invoke-Kustomize 'infra\platform\bff'

Write-Step 'platform: stub-odeme (demo-city)'
$argoApp = @()
try { $argoApp = Invoke-Kubectl @('get', 'applications.argoproj.io', 'odeme-api', '-n', 'gitops', '-o', 'name', '--ignore-not-found') } catch { }   # CRD absent before the gitops step
if (@($argoApp | Where-Object { $_ -ne '' }).Count -gt 0) {
    Write-Info 'odeme-api is managed by Argo CD (step gitops): not applying infra/city-manifests with kubectl'
}
else { Invoke-Kustomize 'infra\city-manifests\stub-odeme' }

Write-Step 'platform: agents'
Invoke-Kustomize 'infra\platform\agents'

Write-Step 'platform: web'
Invoke-Kustomize 'infra\platform\web'

# Images are tagged :dev, so a re-run with fresh builds needs a restart to pick them up.
if (-not $SkipBuild) {
    foreach ($t in @(@('kentops', 'bff'), @('kentops', 'model-gateway'), @('kentops', 'web'), @('kentops-ai', 'agents'), @('demo-city', 'odeme-api'))) {
        Invoke-Kubectl @('rollout', 'restart', "deployment/$($t[1])", '-n', $t[0]) | Out-Null
    }
}

Write-Step 'platform: waiting for rollouts'
Wait-Rollout -Namespace kentops -Kind deployment -Name model-gateway -TimeoutSec 180
Wait-Rollout -Namespace kentops -Kind deployment -Name bff -TimeoutSec 180
Wait-Rollout -Namespace kentops -Kind deployment -Name web -TimeoutSec 180
Wait-Rollout -Namespace kentops-ai -Kind deployment -Name agents -TimeoutSec 180
Wait-Rollout -Namespace demo-city -Kind deployment -Name odeme-api -TimeoutSec 180

# Knowledge base seed: chunk docs/knowledge (baked into the BFF image) and embed through model-gateway. Idempotent.
Write-Step 'platform: knowledge reindex'
$r = Invoke-NativeCapture -Exe 'kubectl' -Arguments @('--context', 'docker-desktop', '-n', 'kentops', 'exec', 'deploy/bff', '--', 'dotnet', 'Kentops.Bff.dll', '--reindex')
$r.Output | Select-Object -Last 5 | ForEach-Object { Write-Info $_ }
if ($r.ExitCode -ne 0) { Write-Info 'knowledge reindex failed (models pulled? run again after pull-models.ps1)' }

Write-Info 'UI: http://kentops.localhost   stub app: http://odeme.localhost   Grafana: http://grafana.localhost'
Write-Info 'Next: infra\scripts\e2e-smoke.ps1'
Write-Step 'platform: done'
