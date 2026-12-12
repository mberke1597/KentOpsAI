# Scenario S1 end to end (bad release -> alerts -> incident + analysis -> AI fix PR -> human merge -> Argo sync -> recovery).
# Windows PowerShell 5.1, context docker-desktop. Prints a timeline with timings. Checklist and talking points: docs/demo/s1-kontrol-listesi.md
#
#   .\infra\scripts\demo-s1.ps1                 # waits for YOU to merge the PR in the Gitea UI (the real demo)
#   .\infra\scripts\demo-s1.ps1 -AutoMerge      # test mode: merges the PR as the human operator test account `berke` (says so)
#   .\infra\scripts\demo-s1.ps1 -Reset          # only put the healthy release back (1.4.1) and clear leak mode
#
# Honest notes:
#  * The stub image has no versioned behaviour (1.4.1 and 1.4.2 are the same build). Step 3 emulates the connection leak bug of
#    1.4.2 with POST /chaos/leak once the 1.4.2 pod is running. A new pod (the fix rollout) starts with leak mode off.
#  * The fix PR is opened by the Gitea fix PR skill (services/agents kentops_agents.skills.gitea_fix_pr, kentops-bot token) run from this host
#    through a port-forward. The stub agent does not open PRs yet; Mirac's Suggestion agent calls the same client in-process.
param(
    [switch]$AutoMerge,
    [switch]$Reset,
    [int]$AlertTimeoutSec = 180,
    [int]$MergeTimeoutSec = 900
)
. "$PSScriptRoot\steps\00-common.ps1"
. "$PSScriptRoot\gitops-lib.ps1"
Assert-Context
$repo = 'ibb/city-manifests'
$agentsDir = Join-Path $script:RepoRoot 'services\agents'
$forwards = @()
$timeline = New-Object System.Collections.ArrayList
$clock = [System.Diagnostics.Stopwatch]::StartNew()
function Mark { param([string]$What, [string]$Detail = '')
    $t = [math]::Round($clock.Elapsed.TotalSeconds, 1)
    [void]$timeline.Add([pscustomobject]@{ Seconds = $t; Event = $What; Detail = $Detail })
    Write-Host ("    [{0,6}s] {1} {2}" -f $t, $What, $Detail) -ForegroundColor Green
}
function Start-Fwd { param([string]$Ns, [string]$Target, [int]$Local, [int]$Remote)
    $p = Start-Process -FilePath 'kubectl' -WindowStyle Hidden -PassThru -ArgumentList @('--context', $script:Ctx, '-n', $Ns, 'port-forward', $Target, "${Local}:${Remote}")
    $script:forwards += $p
    for ($i = 0; $i -lt 40; $i++) {
        Start-Sleep -Milliseconds 500
        try { $c = New-Object System.Net.Sockets.TcpClient; $c.Connect('127.0.0.1', $Local); $c.Close(); return } catch { }
    }
    throw "port-forward $Ns/$Target failed"
}
function Invoke-CurlExe { param([string]$Url, [string]$Method = 'GET', [string]$HostName)
    $a = @('-s', '-m', '10', '-X', $Method)
    if ($HostName) { $a += @('--resolve', "${HostName}:80:127.0.0.1") }
    return (& curl.exe @a $Url) -join "`n"
}
function Get-AppState { # sync/health/revision/image of the Argo application
    $j = (Invoke-Kubectl @('get', 'application', 'odeme-api', '-n', 'gitops', '-o', 'json')) -join "`n" | ConvertFrom-Json
    $img = ''
    if ($j.status.summary.images) { $img = ($j.status.summary.images | Select-Object -First 1) }
    return [pscustomobject]@{ Sync = $j.status.sync.status; Health = $j.status.health.status; Image = $img; Revision = $j.status.sync.revision }
}
function Wait-Until { param([scriptblock]$Cond, [int]$TimeoutSec, [int]$PollSec = 2)
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    while ($sw.Elapsed.TotalSeconds -lt $TimeoutSec) { $r = & $Cond; if ($r) { return $r }; Start-Sleep -Seconds $PollSec }
    return $null
}
function Test-PodOnTag { param([string]$Tag)
    # exactly one odeme-api pod, Ready, running the given image tag (the old pod is gone)
    $j = (Invoke-Kubectl @('get', 'pods', '-n', 'demo-city', '-l', 'app.kubernetes.io/name=odeme-api', '-o', 'json')) -join "`n" | ConvertFrom-Json
    $pods = @($j.items)
    if ($pods.Count -ne 1) { return $false }
    $p = $pods[0]
    return ($p.spec.containers[0].image -like ('*:' + $Tag)) -and ($p.status.phase -eq 'Running') -and ($null -eq $p.metadata.PSObject.Properties['deletionTimestamp']) -and (@($p.status.containerStatuses | Where-Object { $_.ready }).Count -eq 1)
}
function Get-FiringOdeme {
    $q = [uri]::EscapeDataString('ALERTS{alertname=~"Odeme.*",alertstate="firing"}')
    # API-server proxy instead of a port-forward (a forward can die while pods roll)
    try { $o = ((Invoke-Kubectl @('get', '--raw', "/api/v1/namespaces/observability/services/prometheus:9090/proxy/api/v1/query?query=$q")) -join "`n") | ConvertFrom-Json } catch { return @() }
    if (-not $o -or -not $o.PSObject.Properties['data']) { return @() }
    return @($o.data.result | ForEach-Object { $_.metric.alertname })
}

try {
    $kb = Start-GiteaForward
    Start-Fwd -Ns demo-city -Target 'svc/odeme-api' -Local 18080 -Remote 8080
    $script:odemeFwd = $script:forwards[-1]
    $admin = Get-SecretValue -Namespace gitops -Name gitea-admin -Key password
    $bot = Get-SecretValue -Namespace kentops-ai -Name gitea-bot-token -Key TOKEN

    if ($Reset) {
        Write-Step 'S1 reset'
        & "$PSScriptRoot\simulate-release.ps1" -Tag 1.4.1 -Message 'reset: demo-s1 -Reset' | Out-Null
        [void](Invoke-CurlExe -Url 'http://127.0.0.1:18080/chaos/reset' -Method POST)
        Write-Info 'healthy release (1.4.1) pushed; Argo CD will roll the pod'
        return
    }

    Write-Step 'S1 0/6: preconditions'
    $st = Get-AppState
    Write-Info "Argo application odeme-api: $($st.Sync)/$($st.Health), image $($st.Image)"
    if ($st.Image -notlike '*:1.4.1') {
        Write-Info 'putting the healthy release back first'
        & "$PSScriptRoot\simulate-release.ps1" -Tag 1.4.1 -Message 'reset: demo-s1 preconditions' | Out-Null
        $ok = Wait-Until { $s = Get-AppState; ($s.Image -like '*:1.4.1') -and $s.Sync -eq 'Synced' -and $s.Health -eq 'Healthy' -and (Test-PodOnTag '1.4.1') } 120
        if (-not $ok) { throw 'could not reach the healthy release 1.4.1' }
    }
    [void](Invoke-CurlExe -Url 'http://127.0.0.1:18080/chaos/reset' -Method POST)
    $baseline = @{}
    foreach ($i in ((Invoke-CurlExe -Url 'http://kentops.localhost/bff/incidents' -HostName 'kentops.localhost') | ConvertFrom-Json)) { $baseline[$i.id] = $true }
    $newest = [DateTimeOffset]::MinValue
    foreach ($i in ((Invoke-CurlExe -Url 'http://kentops.localhost/bff/incidents' -HostName 'kentops.localhost') | ConvertFrom-Json)) {
        $u = [DateTimeOffset]::Parse($i.updatedAt); if ($u -gt $newest) { $newest = $u } }
    $age = ([DateTimeOffset]::UtcNow - $newest).TotalSeconds
    if ($age -lt 75) { $w = [int](75 - $age); Write-Info "latest incident is $([int]$age)s old, waiting ${w}s for the 60 s grouping window"; Start-Sleep -Seconds $w }
    $clock.Restart()

    Write-Step 'S1 1/6: release-bot pushes the bad release (1.4.2) to main'
    $sha = (& "$PSScriptRoot\simulate-release.ps1" -Tag 1.4.2 -Message 'release: odeme-api 1.4.2 (baglanti sizintisi iceriyor)') | Select-Object -Last 1
    Mark 'bad release pushed to main' "commit $($sha.ToString().Substring(0, 7))"

    Write-Step 'S1 2/6: Argo CD syncs 1.4.2'
    $synced = Wait-Until { $s = Get-AppState; ($s.Image -like '*:1.4.2') -and $s.Sync -eq 'Synced' } 120 1
    if (-not $synced) { throw 'Argo CD did not sync 1.4.2' }
    Mark 'Argo CD synced 1.4.2'
    $rolled = Wait-Until { Test-PodOnTag '1.4.2' } 120 2
    if (-not $rolled) { throw 'odeme-api 1.4.2 did not roll out' }
    Mark 'odeme-api 1.4.2 pod ready'
    # A port-forward to a Service sticks to one pod: restart it so it reaches the new 1.4.2 pod.
    foreach ($p in $script:forwards) { if ($p.Id -eq $script:odemeFwd.Id -and -not $p.HasExited) { Stop-Process -Id $p.Id -Force } }
    Start-Fwd -Ns demo-city -Target 'svc/odeme-api' -Local 18080 -Remote 8080
    $script:odemeFwd = $script:forwards[-1]
    [void](Invoke-CurlExe -Url 'http://127.0.0.1:18080/chaos/leak' -Method POST)   # emulates the 1.4.2 connection leak bug
    Mark 'bug of 1.4.2 active (connection leak)'

    Write-Step 'S1 3/6: alerts and incident with analysis'
    $firing = Wait-Until { $f = @(Get-FiringOdeme); if ($f.Count -gt 0) { $f } } $AlertTimeoutSec 3
    if (-not $firing) { throw 'no Odeme alert fired' }
    Mark 'alerts firing' ($firing -join ', ')
    $incident = Wait-Until {
        foreach ($i in ((Invoke-CurlExe -Url 'http://kentops.localhost/bff/incidents' -HostName 'kentops.localhost') | ConvertFrom-Json)) {
            if (($i.services -contains 'odeme-api') -and -not $i.resolvedAt -and $i.latestAnalysis -and $i.latestAnalysis.plainSummaryTr) { return $i } } } $AlertTimeoutSec 3
    if (-not $incident) { throw 'no new incident with analysis' }
    Mark "incident INC-$($incident.number) with analysis" ("confidence {0:P0}" -f [double]$incident.latestAnalysis.confidence)
    Write-Info ("analysis: " + $incident.latestAnalysis.plainSummaryTr)

    Write-Step 'S1 4/6: AI opens the fix PR (kentops-bot token, cannot merge)'
    $env:GITEA_URL = $kb; $env:GITEA_BOT_TOKEN = $bot; $env:GITEA_PUBLIC_URL = 'http://gitea.localhost'
    $cli = @('-m', 'kentops_agents.skills.gitea_fix_pr_cli', '--incident-id', $incident.id, '--incident-number', "$($incident.number)",
        '--service', 'odeme-api', '--team', 'odeme', '--target-path', 'stub-odeme/kustomization.yaml',
        '--image', 'kentops/stub-odeme', '--from-tag', '1.4.2', '--to-tag', '1.4.1',
        '--hypothesis', 'odeme-api 1.4.2 surumundeki baglanti sizintisi veritabani baglanti havuzunu tuketiyor. 1.4.2 deploy''u alarmlardan hemen once yapildi.',
        '--confidence', ([string]([math]::Max([double]$incident.latestAnalysis.confidence, 0.5))))
    $env:PYTHONPATH = $agentsDir
    Push-Location $agentsDir
    try { $prJson = (& py -3.12 -P @cli) -join "`n" } finally { Pop-Location; $env:GITEA_BOT_TOKEN = $null; $env:PYTHONPATH = $null }
    $prLine = ($prJson -split "`n" | Where-Object { $_ -like '{*' } | Select-Object -Last 1)
    if (-not $prLine) { throw "fix PR was not created: $prJson" }
    $pr = $prLine | ConvertFrom-Json
    if (-not $pr.number) { throw "fix PR was not created: $prJson" }
    Mark "fix PR #$($pr.number) opened by kentops-bot" $pr.url

    Write-Step 'S1 5/6: human merge'
    if ($AutoMerge) {
        Write-Warning "-AutoMerge: merging as the human operator test account 'berke' (test mode, in the in-cluster Gitea only)"
        Start-Sleep -Seconds 2
        [void](Invoke-GiteaApi -BaseUrl $kb -Method POST -Path "/repos/$repo/pulls/$($pr.number)/merge" -User berke -Password $admin -Body @{ Do = 'merge' })
    }
    else {
        Write-Host ("`n    >>> Open {0} , review the PR and press Merge as operator berke. Waiting up to {1}s ...`n" -f $pr.url, $MergeTimeoutSec) -ForegroundColor Yellow
    }
    $merged = Wait-Until { $p = (Invoke-GiteaApi -BaseUrl $kb -Method GET -Path "/repos/$repo/pulls/$($pr.number)" -Token $bot).Data; if ($p.merged) { $p } } $MergeTimeoutSec 1
    if (-not $merged) { throw 'PR was not merged in time' }
    $mergedAt = [math]::Round($clock.Elapsed.TotalSeconds, 1)
    Mark "PR merged by $($merged.merged_by.login)"

    Write-Step 'S1 6/6: Argo CD syncs the fix, service recovers'
    $fix = Wait-Until { $s = Get-AppState; ($s.Image -like '*:1.4.1') -and $s.Sync -eq 'Synced' } 120 1
    if (-not $fix) { throw 'Argo CD did not sync 1.4.1' }
    $syncSec = [math]::Round($clock.Elapsed.TotalSeconds - $mergedAt, 1)
    Mark 'Argo CD synced 1.4.1' "merge -> sync ${syncSec}s"
    $ready = Wait-Until { Test-PodOnTag '1.4.1' } 120 2
    if ($ready) { Mark 'odeme-api 1.4.1 pod ready (leak mode gone with the old pod)' }
    $clear = Wait-Until { if (@(Get-FiringOdeme).Count -eq 0) { $true } } 240 5
    if ($clear) { Mark 'alerts resolved' } else { Write-Warning 'alerts still firing after 240 s' }
}
finally {
    foreach ($p in $forwards) { if ($p -and -not $p.HasExited) { Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue } }
    Stop-GiteaForward
}
Write-Step 'S1 timeline'
$timeline | Format-Table -AutoSize | Out-String | Write-Host
