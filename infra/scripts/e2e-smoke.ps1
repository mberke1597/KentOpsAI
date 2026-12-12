# KentOps end-to-end smoke test (Phase 2 "done" criterion).
# Injects a connection leak into the stub payment app (POST /chaos/leak) and checks that within -TimeoutSec
# (default 90) the BFF serves a new incident with a Turkish root-cause summary and a confidence value, that the
# web UI and the SignalR hub are reachable, and that the alert, the logs and the token metric exist in
# Prometheus/Loki/Grafana. Always resets the chaos state at the end (unless -KeepChaos).
# Usage: .\infra\scripts\e2e-smoke.ps1 [-TimeoutSec 90] [-KeepChaos]
# Exit code 0 = all checks passed, 1 = at least one check failed.
# Notes: Windows .NET does not resolve *.localhost, so HTTP goes through curl.exe with --resolve to 127.0.0.1.
param(
    [int]$TimeoutSec = 90,
    [switch]$KeepChaos
)
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot\steps\00-common.ps1"

$script:Results = New-Object System.Collections.ArrayList
$script:PortForwards = @()

function Add-Check {
    param([string]$Name, [bool]$Ok, [string]$Detail = '')
    [void]$script:Results.Add([pscustomobject]@{ Check = $Name; Result = $(if ($Ok) { 'PASS' } else { 'FAIL' }); Detail = $Detail })
    $color = if ($Ok) { 'Green' } else { 'Red' }
    Write-Host ("    [{0}] {1} {2}" -f $(if ($Ok) { 'PASS' } else { 'FAIL' }), $Name, $Detail) -ForegroundColor $color
}

function Invoke-Curl {
    # Returns @{ Code; Body }. host: ingress host name resolved to 127.0.0.1:80. Otherwise url is used as is.
    param([string]$Url, [string]$HostName, [string]$Method = 'GET', [int]$Max = 10)
    $curlArgs = @('-s', '-m', "$Max", '-w', '|%{http_code}', '-X', $Method)
    if ($HostName) { $curlArgs += @('--resolve', "${HostName}:80:127.0.0.1") }
    $curlArgs += $Url
    $out = & curl.exe @curlArgs
    $text = ($out -join "`n")
    $idx = $text.LastIndexOf('|')
    $code = 0
    [void][int]::TryParse($text.Substring($idx + 1), [ref]$code)
    return [pscustomobject]@{ Code = $code; Body = $text.Substring(0, $idx) }
}

function Start-PortForward {
    param([string]$Namespace, [string]$Target, [int]$LocalPort, [int]$RemotePort)
    $p = Start-Process -FilePath 'kubectl' -ArgumentList @('--context', $script:Ctx, '-n', $Namespace, 'port-forward', $Target, "${LocalPort}:${RemotePort}") `
        -WindowStyle Hidden -PassThru
    $script:PortForwards += $p
    for ($i = 0; $i -lt 30; $i++) {
        Start-Sleep -Milliseconds 500
        try {
            $c = New-Object System.Net.Sockets.TcpClient
            $c.Connect('127.0.0.1', $LocalPort)
            $c.Close()
            return
        }
        catch { }
    }
    throw "port-forward $Namespace/$Target did not become ready on $LocalPort"
}

function Get-IncidentList {
    $r = Invoke-Curl -Url 'http://kentops.localhost/bff/incidents' -HostName 'kentops.localhost'
    if ($r.Code -ne 200) { throw "GET /bff/incidents returned $($r.Code)" }
    $items = $r.Body | ConvertFrom-Json
    return @($items)
}

$overall = [System.Diagnostics.Stopwatch]::StartNew()
Write-Step 'e2e-smoke: start'
Assert-Context

try {
    # --- Preflight -----------------------------------------------------------------------------------------
    Write-Step 'preflight'
    $web = Invoke-Curl -Url 'http://kentops.localhost/' -HostName 'kentops.localhost'
    Add-Check 'web UI served at kentops.localhost' ($web.Code -eq 200 -and $web.Body -match '<html') "HTTP $($web.Code)"
    $ready = Invoke-Curl -Url 'http://kentops.localhost/bff/incidents' -HostName 'kentops.localhost'
    Add-Check 'BFF /bff/incidents reachable through ingress' ($ready.Code -eq 200) "HTTP $($ready.Code)"
    $neg = Invoke-Curl -Url 'http://kentops.localhost/bff/hubs/ops/negotiate?negotiateVersion=1' -HostName 'kentops.localhost' -Method 'POST'
    Add-Check 'SignalR hub negotiate' ($neg.Code -eq 200 -and $neg.Body -match 'connectionId') "HTTP $($neg.Code)"
    if (-not ($web.Code -eq 200 -and $ready.Code -eq 200)) { throw 'preflight failed; is the platform step done?' }

    Start-PortForward -Namespace demo-city -Target 'svc/odeme-api' -LocalPort 18080 -RemotePort 8080
    Start-PortForward -Namespace observability -Target 'svc/prometheus' -LocalPort 19090 -RemotePort 9090
    Start-PortForward -Namespace observability -Target 'svc/loki' -LocalPort 13100 -RemotePort 3100

    # --- Baseline and chaos --------------------------------------------------------------------------------
    Write-Step 'baseline'
    [void](Invoke-Curl -Url 'http://127.0.0.1:18080/chaos/reset' -Method 'POST')
    Start-Sleep -Seconds 2
    $baseline = @{}
    $newest = [DateTimeOffset]::MinValue
    foreach ($i in Get-IncidentList) {
        $baseline[$i.id] = $true
        $u = [DateTimeOffset]::Parse($i.updatedAt)
        if ($u -gt $newest) { $newest = $u }
    }
    # The agent groups alerts of one service for 60 s; a leak injected right after a previous run would be
    # attached to that older incident instead of opening a new one. Wait until the window has passed.
    $age = ([DateTimeOffset]::UtcNow - $newest).TotalSeconds
    if ($age -lt 75) {
        $wait = [int](75 - $age)
        Write-Info "latest incident is only $([int]$age)s old; waiting ${wait}s so the 60 s grouping window expires"
        Start-Sleep -Seconds $wait
    }
    Write-Info "existing incidents: $($baseline.Count)"

    Write-Step 'inject: POST /chaos/leak'
    $t0 = [System.Diagnostics.Stopwatch]::StartNew()
    $leak = Invoke-Curl -Url 'http://127.0.0.1:18080/chaos/leak' -Method 'POST'
    Add-Check 'POST /chaos/leak accepted' ($leak.Code -ge 200 -and $leak.Code -lt 300) "HTTP $($leak.Code)"

    # --- Wait for incident + analysis ----------------------------------------------------------------------
    Write-Step "waiting up to ${TimeoutSec}s for a new incident with a Turkish analysis"
    $incident = $null
    $incidentSeenAt = $null
    while ($t0.Elapsed.TotalSeconds -lt $TimeoutSec) {
        foreach ($i in Get-IncidentList) {
            if ($baseline.ContainsKey($i.id)) { continue }
            if (-not $incidentSeenAt) { $incidentSeenAt = [math]::Round($t0.Elapsed.TotalSeconds, 1); Write-Info "incident INC-$($i.number) appeared after ${incidentSeenAt}s" }
            if ($i.latestAnalysis -and $i.latestAnalysis.plainSummaryTr) { $incident = $i; break }
        }
        if ($incident) { break }
        Start-Sleep -Seconds 2
    }
    $analysisAt = [math]::Round($t0.Elapsed.TotalSeconds, 1)
    Add-Check 'new incident created' ($null -ne $incidentSeenAt) $(if ($incidentSeenAt) { "after ${incidentSeenAt}s" } else { 'none within timeout' })
    if ($incident) {
        $a = $incident.latestAnalysis
        $conf = [double]$a.confidence
        Add-Check "analysis within ${TimeoutSec}s" $true "after ${analysisAt}s"
        Add-Check 'analysis has Turkish summary' ($a.plainSummaryTr.Length -gt 10) $a.plainSummaryTr
        Add-Check 'analysis has confidence 0..1' ($conf -ge 0 -and $conf -le 1) ("confidence {0:P0}, needsReview={1}, model={2}" -f $conf, $a.needsReview, $a.model)
    }
    else {
        Add-Check "analysis within ${TimeoutSec}s" $false "not ready after ${analysisAt}s"
    }

    # --- Signals visible in Prometheus / Loki / Grafana ----------------------------------------------------
    Write-Step 'signals'
    $q = [uri]::EscapeDataString('ALERTS{alertname="OdemeDbPoolSaturation",alertstate="firing"}')
    $alerts = Invoke-Curl -Url "http://127.0.0.1:19090/api/v1/query?query=$q"
    $alertCount = 0
    if ($alerts.Code -eq 200) { $alertCount = @(($alerts.Body | ConvertFrom-Json).data.result).Count }
    Add-Check 'alert OdemeDbPoolSaturation firing in Prometheus' ($alertCount -gt 0) "series: $alertCount"

    $now = [DateTimeOffset]::UtcNow
    $start = $now.AddMinutes(-10).ToUnixTimeSeconds() * 1000000000
    $end = $now.ToUnixTimeSeconds() * 1000000000
    $lq = [uri]::EscapeDataString('{service_name="odeme-api"}')
    $logs = Invoke-Curl -Url "http://127.0.0.1:13100/loki/api/v1/query_range?query=$lq&limit=50&start=$start&end=$end"
    $logLines = 0
    if ($logs.Code -eq 200) {
        foreach ($s in @(($logs.Body | ConvertFrom-Json).data.result)) { $logLines += @($s.values).Count }
    }
    Add-Check 'odeme-api logs in Loki' ($logLines -gt 0) "lines: $logLines"

    $tq = [uri]::EscapeDataString('sum(kentops_llm_tokens_total)')
    $tok = Invoke-Curl -Url "http://127.0.0.1:19090/api/v1/query?query=$tq"
    $tokens = 0.0
    if ($tok.Code -eq 200) {
        $res = @(($tok.Body | ConvertFrom-Json).data.result)
        if ($res.Count -gt 0) { $tokens = [double]$res[0].value[1] }
    }
    Add-Check 'token metric kentops_llm_tokens_total > 0' ($tokens -gt 0) "sum: $tokens"

    $gh = Invoke-Curl -Url 'http://grafana.localhost/api/health' -HostName 'grafana.localhost'
    Add-Check 'Grafana healthy' ($gh.Code -eq 200 -and $gh.Body -match '"ok"') "HTTP $($gh.Code)"
    $gd = Invoke-Curl -Url 'http://grafana.localhost/api/dashboards/uid/kentops-thin-slice' -HostName 'grafana.localhost'
    Add-Check 'Grafana dashboard kentops-thin-slice provisioned' ($gd.Code -eq 200) "HTTP $($gd.Code)"
}
catch {
    Add-Check 'script error' $false $_.Exception.Message
}
finally {
    if (-not $KeepChaos) {
        try { [void](Invoke-Curl -Url 'http://127.0.0.1:18080/chaos/reset' -Method 'POST') } catch { }
    }
    foreach ($p in $script:PortForwards) {
        try { Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue } catch { }
    }
    $overall.Stop()
}

Write-Step 'e2e-smoke: summary'
$script:Results | Format-Table -AutoSize -Wrap | Out-String | Write-Host
$failed = @($script:Results | Where-Object { $_.Result -eq 'FAIL' }).Count
Write-Info ("total {0}s, {1} check(s), {2} failed" -f [math]::Round($overall.Elapsed.TotalSeconds, 1), $script:Results.Count, $failed)
if ($failed -gt 0) { Write-Host 'e2e-smoke: FAILED' -ForegroundColor Red; exit 1 }
Write-Host 'e2e-smoke: PASSED' -ForegroundColor Green
exit 0
