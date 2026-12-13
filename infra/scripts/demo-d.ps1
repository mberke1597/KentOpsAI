# Scenario D end to end: bad release 1.9.0 -> the QR pod fails its token-store check (never Ready) -> Argo CD Degraded, alert in
# ~20 s, incident + Turkish analysis, metro stations red on the map -> AI fix PR -> human merge (the only human step) -> Argo CD
# syncs 1.8.6 -> Healthy, alert clears, incident resolves, map green -> the 1.8.6 janitor clears Redis. PowerShell 5.1, docker-desktop.
# Checklist: docs/demo/d-kontrol-listesi.md. Decision record: docs/adr/0005-istanbulkart-d-demo.md (section 12).
#
#   .\infra\scripts\demo-d.ps1                  # waits for YOU to merge the fix PR in Gitea (the real demo)
#   .\infra\scripts\demo-d.ps1 -Check           # read-only preflight, exits non-zero on the first failure
#   .\infra\scripts\demo-d.ps1 -Reset           # back to the initial state: 1.8.6, loggen D idle, open ai/fix-* PRs closed
#   .\infra\scripts\demo-d.ps1 -AutoMerge       # test mode: merge as berke (says so); -AutoPurge is accepted and ignored
#   .\infra\scripts\demo-d.ps1 -ForceRollback   # backup: triggers the loggen rollback action by hand (say so on stage)
#
# Honest notes:
#  * loggen acts on the minute at its cursor (1 to 61 s ahead of the wall clock, ADR-0005 A1). Timings are measured, not promised.
#  * The Redis purge is the loggen action redis-purge (targeted UNLINK of qr:tok:*). This script never sends FLUSHALL or FLUSHDB.
#  * The fix PR is opened by the Gitea fix PR CLI (services/agents, kentops-bot token) run from this host, and registered with the
#    BFF through a port-forward (--bff-url). The script text is ASCII only (Windows PowerShell 5.1 reads BOM-less files as ANSI).
param(
    [switch]$Check,
    [switch]$Reset,
    [switch]$AutoMerge,
    [switch]$AutoPurge,
    [switch]$ForceRollback,
    [int]$AlertTimeoutSec = 360,
    [int]$MergeTimeoutSec = 900,
    [int]$PurgeTimeoutSec = 300
)
. "$PSScriptRoot\steps\00-common.ps1"
. "$PSScriptRoot\gitops-lib.ps1"
Assert-Context
$repo = 'ibb/city-manifests'
$svc = 'istanbulkart-qr-service'
$img = 'kentops/istanbulkart-qr-service'
$path = 'istanbulkart-qr-service/kustomization.yaml'
$agentsDir = Join-Path $script:RepoRoot 'services\agents'
$forwards = @()
$timeline = New-Object System.Collections.ArrayList
$clock = [System.Diagnostics.Stopwatch]::StartNew()

function Mark { param([string]$What, [string]$Detail = '')
    $t = [math]::Round($clock.Elapsed.TotalSeconds, 1)
    [void]$timeline.Add([pscustomobject]@{ Seconds = $t; Event = $What; Detail = $Detail })
    Write-Host ("    [{0,6}s] {1} {2}" -f $t, $What, $Detail) -ForegroundColor Green
}

function Get-Prop { param($Obj, [string]$Name)
    # StrictMode-safe property read: returns $null when the property does not exist.
    if ($null -eq $Obj) { return $null }
    $p = $Obj.PSObject.Properties[$Name]
    if ($null -eq $p) { return $null }
    return $p.Value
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

function Get-IkIncidents {
    # BFF incident list through the ingress (as in the S1 script), filtered to this service.
    $all = @(((Invoke-CurlExe -Url 'http://kentops.localhost/bff/incidents' -HostName 'kentops.localhost') | ConvertFrom-Json))
    return @($all | Where-Object { @(Get-Prop $_ 'services') -contains $svc })
}

function Get-AppState { # sync/health/image of the Argo application
    $j = (Invoke-Kubectl @('get', 'application', $svc, '-n', 'gitops', '-o', 'json')) -join "`n" | ConvertFrom-Json
    $status = Get-Prop $j 'status'
    $sync = Get-Prop (Get-Prop $status 'sync') 'status'
    $health = Get-Prop (Get-Prop $status 'health') 'status'
    $images = @(Get-Prop (Get-Prop $status 'summary') 'images')
    $image = ''
    if ($images.Count -gt 0) { $image = [string]$images[0] }
    return [pscustomobject]@{ Sync = $sync; Health = $health; Image = $image }
}

function Test-PodOnTag { param([string]$Tag, [switch]$NotReady)
    # exactly one anchor pod running the given image tag (the old pod is gone); Ready, or with -NotReady: running but not Ready
    $j = (Invoke-Kubectl @('get', 'pods', '-n', 'demo-city', '-l', "app.kubernetes.io/name=$svc", '-o', 'json')) -join "`n" | ConvertFrom-Json
    $pods = @($j.items)
    if ($pods.Count -ne 1) { return $false }
    $p = $pods[0]
    $containers = @(Get-Prop (Get-Prop $p 'spec') 'containers')
    $image = if ($containers.Count -gt 0) { [string](Get-Prop $containers[0] 'image') } else { '' }
    $phase = Get-Prop (Get-Prop $p 'status') 'phase'
    $ready = @(Get-Prop (Get-Prop $p 'status') 'containerStatuses' | Where-Object { (Get-Prop $_ 'ready') })
    $deleting = $null -ne (Get-Prop (Get-Prop $p 'metadata') 'deletionTimestamp')
    $wantReady = if ($NotReady) { 0 } else { 1 }
    return ($image -like ('*:' + $Tag)) -and ($phase -eq 'Running') -and (-not $deleting) -and ($ready.Count -eq $wantReady)
}

function Get-FiringIk {
    $q = [uri]::EscapeDataString('ALERTS{alertname=~"IstanbulkartQr.*",alertstate="firing"}')
    # API-server proxy instead of a port-forward (a forward can die while pods roll)
    try { $o = ((Invoke-Kubectl @('get', '--raw', "/api/v1/namespaces/observability/services/prometheus:9090/proxy/api/v1/query?query=$q")) -join "`n") | ConvertFrom-Json } catch { return @() }
    $data = Get-Prop $o 'data'
    if ($null -eq $data) { return @() }
    return @($data.result | ForEach-Object { Get-Prop (Get-Prop $_ 'metric') 'alertname' })
}

function Wait-Until { param([scriptblock]$Cond, [int]$TimeoutSec, [int]$PollSec = 2)
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    while ($sw.Elapsed.TotalSeconds -lt $TimeoutSec) { $r = & $Cond; if ($r) { return $r }; Start-Sleep -Seconds $PollSec }
    return $null
}

function Invoke-LoggenCtl {
    # Operator kubeconfig -> kubectl exec deploy/loggen -c istanbulkart -> 127.0.0.1:8082 inside the pod
    # (the loggen NetworkPolicy keeps kentops-ai out). Python text uses single quotes only (PS 5.1 argument quoting).
    # Returns [pscustomobject]@{ Status = [int]; Data = <parsed JSON or text> }.
    param([string]$Method = 'GET', [string]$Path)
    $py = "import urllib.request as u; r=u.Request('http://127.0.0.1:8082$Path', method='$Method', data=(b'' if '$Method'=='POST' else None)); exec('try:\n print(200, u.urlopen(r, timeout=10).read().decode())\nexcept u.HTTPError as e:\n print(e.code, e.read().decode())')"
    $r = Invoke-NativeCapture -Exe 'kubectl' -Arguments @('--context', $script:Ctx, '-n', 'demo-city', 'exec', 'deploy/loggen', '-c', 'istanbulkart', '--', 'python', '-c', $py)
    $line = @($r.Output | Where-Object { $_ -match '^\d{3} ' }) | Select-Object -Last 1
    if (-not $line) { throw "loggen control call $Method $Path gave no answer (kubectl exit $($r.ExitCode))" }
    $code = [int]($line.Substring(0, 3))
    $body = $line.Substring(4)
    $data = $body
    try { $data = $body | ConvertFrom-Json } catch { }
    return [pscustomobject]@{ Status = $code; Data = $data }
}

function Get-LoggenDState {
    $r = Invoke-LoggenCtl -Path '/scenarios'
    if ($r.Status -ne 200) { throw "GET /scenarios returned $($r.Status)" }
    $d = @($r.Data.scenarios | Where-Object { $_.id -eq 'D' })
    if ($d.Count -ne 1) { throw 'loggen has no scenario D' }
    return [string]$d[0].state
}

function Get-AnchorVersionFromLoggen {
    # loggen -> anchor Service path (verifies the NetworkPolicy path and the /version read the watcher depends on)
    $py = "import urllib.request as u; print(u.urlopen('http://${svc}.demo-city.svc:8080/version', timeout=5).read().decode())"
    $r = Invoke-NativeCapture -Exe 'kubectl' -Arguments @('--context', $script:Ctx, '-n', 'demo-city', 'exec', 'deploy/loggen', '-c', 'istanbulkart', '--', 'python', '-c', $py)
    $line = @($r.Output | Where-Object { $_ -like '{*' }) | Select-Object -Last 1
    if (-not $line) { throw "loggen could not read $svc /version (kubectl exit $($r.ExitCode))" }
    return [string]((($line | ConvertFrom-Json)).version)
}

function Close-OpenIkFixPrs { param([switch]$DryRun)
    # Open PRs from ai/fix-* with label team/istanbulkart are closed (branches are kept). Admin Basic auth account berke (ADR-0005 A11).
    $list = (Invoke-GiteaApi -BaseUrl $script:GiteaBase -Method GET -Path "/repos/$repo/pulls?state=open&limit=50" -Token $script:Bot).Data
    $open = @($list | Where-Object { ([string](Get-Prop (Get-Prop $_ 'head') 'ref')) -like 'ai/fix-*' -and @(@(Get-Prop $_ 'labels') | Where-Object { $_.name -eq 'team/istanbulkart' }).Count -gt 0 })
    foreach ($pr in $open) {
        if ($DryRun) { continue }
        [void](Invoke-GiteaApi -BaseUrl $script:GiteaBase -Method PATCH -Path "/repos/$repo/pulls/$($pr.number)" -User berke -Password $script:Admin -Body @{ state = 'closed' })
        Write-Info "closed fix PR #$($pr.number) ($([string](Get-Prop (Get-Prop $pr 'head') 'ref')))"
    }
    return @($open | ForEach-Object { $_.number })
}

function Wait-IncidentWindow {
    # The BFF groups alarms within 60 s (as in the S1 script); wait until the newest IK incident is older than 75 s.
    $newest = [DateTimeOffset]::MinValue
    foreach ($i in (Get-IkIncidents)) {
        $u = Get-Prop $i 'updatedAt'
        if ($u) { $d = [DateTimeOffset]::Parse([string]$u); if ($d -gt $newest) { $newest = $d } }
    }
    if ($newest -eq [DateTimeOffset]::MinValue) { return }
    $age = ([DateTimeOffset]::UtcNow - $newest).TotalSeconds
    if ($age -lt 75) { $w = [int](75 - $age); Write-Info "latest incident is $([int]$age)s old, waiting ${w}s for the 60 s grouping window"; Start-Sleep -Seconds $w }
}

function Invoke-ReleaseReset {
    # Reset steps 2 and 3: put 1.8.6 back in Git, wait for Argo and the pod, then reset loggen scenario D.
    & "$PSScriptRoot\simulate-release.ps1" -Path $path -Image $img -Tag 1.8.6 -Message 'reset: demo-d -Reset' | Out-Null
    $ok = Wait-Until { $s = Get-AppState; ($s.Image -like '*:1.8.6') -and $s.Sync -eq 'Synced' -and $s.Health -eq 'Healthy' -and (Test-PodOnTag '1.8.6') } 150 3
    if (-not $ok) { throw 'could not reach the healthy release 1.8.6' }
    Write-Info 'healthy release 1.8.6 is in Git, Argo CD synced, pod ready'
    $rs = Invoke-LoggenCtl -Method POST -Path '/scenarios/D/actions/reset'
    if ($rs.Status -ne 200) {
        Write-Warning "loggen reset action returned $($rs.Status), restarting the loggen deployment instead"
        Invoke-Kubectl @('-n', 'demo-city', 'rollout', 'restart', 'deploy/loggen') | Out-Null
        Wait-Rollout -Namespace demo-city -Kind deployment -Name loggen -TimeoutSec 120
    }
}

function Test-Preflight {
    # Read-only checks in order. Throws on the first failure.
    Write-Step 'preflight (read-only)'
    $st = Get-AppState
    Write-Info "Argo application $svc : $($st.Sync)/$($st.Health), image $($st.Image)"
    if (-not (($st.Sync -eq 'Synced') -and ($st.Health -eq 'Healthy') -and ($st.Image -like '*:1.8.6'))) { throw 'CHECK 1 failed: Argo application is not Synced/Healthy on 1.8.6' }
    if (-not (Test-PodOnTag '1.8.6')) { throw 'CHECK 1 failed: exactly one Ready anchor pod on 1.8.6 is required' }
    Write-Info 'Argo and pod on 1.8.6: ok'
    $ver = Get-AnchorVersionFromLoggen
    Write-Info "loggen reads anchor version: $ver"
    if ($ver -ne '1.8.6') { throw "CHECK 2 failed: loggen reads version '$ver', expected 1.8.6" }
    $dState = Get-LoggenDState
    Write-Info "loggen scenario D state: $dState"
    if ($dState -ne 'idle') { throw "CHECK 3 failed: loggen scenario D is '$dState', expected idle (run -Reset)" }
    $openInc = @(Get-IkIncidents | Where-Object { -not (Get-Prop $_ 'resolvedAt') })
    if ($openInc.Count -gt 0) { throw "CHECK 4 failed: open incident for ${svc}: $(@($openInc | ForEach-Object { 'INC-' + $_.number }) -join ', ')" }
    $openPrs = @(Close-OpenIkFixPrs -DryRun)
    if ($openPrs.Count -gt 0) { throw "CHECK 4 failed: open ai/fix-* PR(s) for team/istanbulkart: $($openPrs -join ', ') (run -Reset)" }
    Write-Info 'no open incident and no open fix PR: ok'
    Write-Warning 'Ollama warm-up: run .\infra\scripts\e2e-smoke.ps1 (not checked here)'
}

function Start-Gitea {
    $script:GiteaBase = Start-GiteaForward
    $script:Admin = Get-SecretValue -Namespace gitops -Name gitea-admin -Key password
    $script:Bot = Get-SecretValue -Namespace kentops-ai -Name gitea-bot-token -Key TOKEN
}

try {
    if ($ForceRollback) {
        Write-Step 'D backup: rollback by hand'
        Write-Warning 'backup: rollback triggered by hand; say this on stage'
        $r = Invoke-LoggenCtl -Method POST -Path '/scenarios/D/actions/rollback?actor=berke'
        if ($r.Status -ne 200) { throw "rollback action returned $($r.Status): $($r.Data)" }
        Write-Info "rollback accepted: $($r.Data | ConvertTo-Json -Compress)"
        return
    }

    if ($Check) {
        Write-Step 'D -Check'
        Start-Gitea
        Test-Preflight
        Write-Host 'PREFLIGHT OK' -ForegroundColor Green
        return
    }

    Start-Gitea
    Start-Fwd -Ns kentops -Target 'svc/bff' -Local 18088 -Remote 8080

    if ($Reset) {
        Write-Step 'D -Reset'
        $closed = @(Close-OpenIkFixPrs)
        Write-Info "open ai/fix-* PRs closed: $(if ($closed.Count) { $closed -join ', ' } else { 'none' })"
        Invoke-ReleaseReset
        $clear = Wait-Until { @(Get-FiringIk | Where-Object { $_ -like 'IstanbulkartQr*' }).Count -eq 0 } 240 5
        if (-not $clear) { throw 'IstanbulkartQr alarm still firing after 240 s' }
        Wait-IncidentWindow
        Write-Info 'D reset: 1.8.6, loggen D idle, no firing IstanbulkartQr alarm'
        return
    }

    Write-Step 'D 0/8: preconditions'
    $pre = $null
    try { Test-Preflight; $pre = 'ok' } catch { Write-Info "not ready: $($_.Exception.Message)" }
    if ($pre -ne 'ok') {
        Write-Info 'putting the healthy release back and resetting loggen D first'
        Close-OpenIkFixPrs | Out-Null
        Invoke-ReleaseReset
        $clear = Wait-Until { @(Get-FiringIk | Where-Object { $_ -like 'IstanbulkartQr*' }).Count -eq 0 } 240 5
        if (-not $clear) { throw 'IstanbulkartQr alarm still firing after the reset' }
        Test-Preflight
    }
    Wait-IncidentWindow
    $clock.Restart()
    $knownIncidents = @{}
    foreach ($i in (Get-IkIncidents)) { $knownIncidents[[string](Get-Prop $i 'id')] = $true }
    $runSince = (Get-Date).ToUniversalTime().AddSeconds(-5).ToString('yyyy-MM-ddTHH:mm:ssZ')

    Write-Step 'D 1/8: release-bot pushes the bad release (1.9.0) to main'
    $sha = (& "$PSScriptRoot\simulate-release.ps1" -Path $path -Image $img -Tag 1.9.0 -Message 'release: istanbulkart-qr-service 1.9.0 (TTL''siz QR token anahtarlari iceriyor)') | Select-Object -Last 1
    Mark 'bad release pushed to main' "commit $($sha.ToString().Substring(0, 7))"

    Write-Step 'D 2/8: Argo CD syncs 1.9.0, the anchor pod rolls out, loggen starts scenario D'
    $synced = Wait-Until { $s = Get-AppState; ($s.Image -like '*:1.9.0') -and $s.Sync -eq 'Synced' } 120 1
    if (-not $synced) { throw 'Argo CD did not sync 1.9.0' }
    Mark 'Argo CD synced 1.9.0'
    $rolled = Wait-Until { Test-PodOnTag '1.9.0' -NotReady } 120 2
    if (-not $rolled) { throw 'anchor pod 1.9.0 did not start' }
    Mark 'anchor pod 1.9.0 running, not ready (token store check fails)'
    $degraded = Wait-Until { (Get-AppState).Health -eq 'Degraded' } 20 1
    if ($degraded) { Mark 'Argo CD: istanbulkart-qr-service Degraded' } else { Write-Warning 'Argo CD did not report Degraded within 20 s' }

    Write-Step 'D 3/8: alert, incident and analysis'
    $firing = Wait-Until { $f = @(Get-FiringIk | Where-Object { $_ -like 'IstanbulkartQr*' }); if ($f.Count -gt 0) { $f } } $AlertTimeoutSec 3
    if (-not $firing) { throw 'no IstanbulkartQr alarm fired' }
    Mark 'alerts firing' ($firing -join ', ')
    $incident = Wait-Until {
        foreach ($i in (Get-IkIncidents)) {
            if ((-not $knownIncidents.ContainsKey([string](Get-Prop $i 'id'))) -and (-not (Get-Prop $i 'resolvedAt')) -and (Get-Prop $i 'latestAnalysis') -and (Get-Prop (Get-Prop $i 'latestAnalysis') 'plainSummaryTr')) { return $i } } } $AlertTimeoutSec 3
    if (-not $incident) { throw 'no new incident with analysis' }
    $confidence = [double](Get-Prop (Get-Prop $incident 'latestAnalysis') 'confidence')
    Mark "incident INC-$($incident.number) with analysis" ("confidence {0:P0}" -f $confidence)
    Write-Info ('analysis: ' + (Get-Prop (Get-Prop $incident 'latestAnalysis') 'plainSummaryTr'))

    Write-Step 'D 4/8: AI opens the fix PR (kentops-bot token, cannot merge) and registers it with the BFF'
    $env:GITEA_URL = $script:GiteaBase; $env:GITEA_BOT_TOKEN = $script:Bot; $env:GITEA_PUBLIC_URL = 'http://gitea.localhost'
    $env:AGENT_NAME = 'suggestion-agent'
    $env:INTERNAL_TOKEN = $null
    if (Test-SecretExists -Namespace kentops -Name bff-internal-token) { $env:INTERNAL_TOKEN = Get-SecretValue -Namespace kentops -Name bff-internal-token -Key TOKEN }
    $cli = @('-m', 'kentops_agents.skills.gitea_fix_pr_cli', '--incident-id', $incident.id, '--incident-number', "$($incident.number)",
        '--service', $svc, '--team', 'istanbulkart', '--target-path', $path,
        '--image', $img, '--from-tag', '1.9.0', '--to-tag', '1.8.6',
        '--hypothesis', 'istanbulkart-qr-service 1.9.0 surumu QR token anahtarlarini TTL''siz yaziyor. Redis bellegi doluyor ve yazmalar OOM ile reddediliyor. 1.9.0 deploy''u alarmlardan hemen once yapildi.',
        '--confidence', ([math]::Max($confidence, 0.5).ToString([System.Globalization.CultureInfo]::InvariantCulture)),
        '--bff-url', 'http://127.0.0.1:18088')
    $env:PYTHONPATH = $agentsDir
    Push-Location $agentsDir
    try { $prJson = (& py -3.12 -P @cli) -join "`n" }
    finally {
        Pop-Location
        $env:GITEA_BOT_TOKEN = $null; $env:INTERNAL_TOKEN = $null; $env:PYTHONPATH = $null
        $env:GITEA_URL = $null; $env:GITEA_PUBLIC_URL = $null; $env:AGENT_NAME = $null
    }
    $prLine = ($prJson -split "`n" | Where-Object { $_ -like '{*' } | Select-Object -Last 1)
    if (-not $prLine) { throw 'fix PR was not created (see the CLI output above)' }
    $pr = $prLine | ConvertFrom-Json
    if (-not (Get-Prop $pr 'number')) { throw 'fix PR was not created (no number in the CLI answer)' }
    Mark "fix PR #$($pr.number) opened by kentops-bot" ([string]$pr.url)

    Write-Step 'D 5/8: human merge'
    if ($AutoMerge) {
        Write-Warning "-AutoMerge: merging as the human operator test account 'berke' (test mode, in the in-cluster Gitea only)"
        Start-Sleep -Seconds 2
        # Gitea answers 405 while it is still computing mergeability right after the PR opens: retry for up to 15 s.
        $mergeOk = Wait-Until { try { [void](Invoke-GiteaApi -BaseUrl $script:GiteaBase -Method POST -Path "/repos/$repo/pulls/$($pr.number)/merge" -User berke -Password $script:Admin -Body @{ Do = 'merge' }); $true } catch { $null } } 15 1
        if (-not $mergeOk) { throw "auto-merge of PR #$($pr.number) failed for 15 s" }
    }
    else {
        Write-Host ("`n    >>> Open {0} , review the PR and press Merge as operator berke. Waiting up to {1}s ...`n" -f $pr.url, $MergeTimeoutSec) -ForegroundColor Yellow
    }
    $merged = Wait-Until { $p = (Invoke-GiteaApi -BaseUrl $script:GiteaBase -Method GET -Path "/repos/$repo/pulls/$($pr.number)" -Token $script:Bot).Data; if (Get-Prop $p 'merged') { $p } } $MergeTimeoutSec 1
    if (-not $merged) { throw 'PR was not merged in time' }
    $mergedAt = [math]::Round($clock.Elapsed.TotalSeconds, 1)
    Mark "PR merged by $([string](Get-Prop (Get-Prop $merged 'merged_by') 'login'))"

    Write-Step 'D 6/8: Argo CD syncs 1.8.6, loggen sees the rollback'
    $fix = Wait-Until { $s = Get-AppState; ($s.Image -like '*:1.8.6') -and $s.Sync -eq 'Synced' } 120 1
    if (-not $fix) { throw 'Argo CD did not sync 1.8.6' }
    $syncSec = [math]::Round($clock.Elapsed.TotalSeconds - $mergedAt, 1)
    Mark 'Argo CD synced 1.8.6' "merge -> sync ${syncSec}s"
    $ready = Wait-Until { Test-PodOnTag '1.8.6' } 120 2
    if (-not $ready) { throw 'anchor pod 1.8.6 did not roll out' }
    Mark 'anchor pod 1.8.6 ready'
    $healthy = Wait-Until { (Get-AppState).Health -eq 'Healthy' } 60 1
    if ($healthy) { Mark 'Argo CD: istanbulkart-qr-service Healthy' } else { Write-Warning 'Argo CD did not report Healthy within 60 s' }

    Write-Step 'D 7/8: recovery (alert clears, incident resolves, map turns green)'
    $quiet = Wait-Until { @(Get-FiringIk | Where-Object { $_ -like 'IstanbulkartQr*' }).Count -eq 0 } $PurgeTimeoutSec 2
    if (-not $quiet) { throw "IstanbulkartQr alarm still firing after $PurgeTimeoutSec s" }
    Mark 'alert resolved'
    $resolved = Wait-Until { foreach ($i in (Get-IkIncidents)) { if ((-not $knownIncidents.ContainsKey([string](Get-Prop $i 'id'))) -and (Get-Prop $i 'resolvedAt')) { return $i } } } 120 2
    if ($resolved) { Mark "incident INC-$($resolved.number) resolved" } else { Write-Warning 'incident not resolved within 120 s' }

    Write-Step 'D 8/8: cleanup in the background story (1.8.6 janitor clears the TTL-less tokens)'
    $rb = Wait-Until { (Invoke-Kubectl @('-n', 'demo-city', 'logs', 'deploy/loggen', '-c', 'istanbulkart', "--since-time=$runSince")) -match 'senaryo D rollback' } 90 3
    if (-not $rb) { Write-Warning 'loggen did not log the rollback; purging anyway' } else { Mark 'loggen saw 1.8.6, rollback event logged' }
    $pg = Invoke-LoggenCtl -Method POST -Path '/scenarios/D/actions/redis-purge?actor=janitor'
    if ($pg.Status -ne 200) { Write-Warning "redis-purge returned $($pg.Status): $($pg.Data)" } else { Mark 'Redis cleaned by the 1.8.6 janitor (UNLINK qr:tok:*)' }
}
finally {
    foreach ($p in $forwards) { if ($p -and -not $p.HasExited) { Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue } }
    Stop-GiteaForward
}
if ($timeline.Count -gt 0) {
    Write-Step 'D timeline (targets from ADR-0005 are approximate; the A1 cursor delay of 0 to 60 s applies to loggen triggers)'
    $timeline | Format-Table -AutoSize | Out-String | Write-Host
}
