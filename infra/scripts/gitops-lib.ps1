# Helpers shared by the GitOps scripts (70-gitops step, gitea-seed.ps1, demo-s1.ps1, simulate-release.ps1, tests).
# Dot-source after steps/00-common.ps1. Windows PowerShell 5.1. Secret values are never printed.
# Windows .NET does not resolve *.localhost, so REST calls go through a kubectl port-forward to 127.0.0.1.

$script:GiteaForward = $null

function Get-SecretValue {
    # Reads one key of a Secret and returns the decoded string. Throws if the Secret or key is missing.
    param([Parameter(Mandatory)][string]$Namespace, [Parameter(Mandatory)][string]$Name, [Parameter(Mandatory)][string]$Key)
    $jp = '{.data.' + ($Key -replace '\.', '\.') + '}'
    $b64 = (Invoke-Kubectl @('get', 'secret', $Name, '-n', $Namespace, '-o', "jsonpath=$jp") | Out-String).Trim()
    if (-not $b64) { throw "Secret $Namespace/$Name has no key $Key" }
    return [System.Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($b64))
}

function Test-SecretExists {
    param([Parameter(Mandatory)][string]$Namespace, [Parameter(Mandatory)][string]$Name)
    $o = Invoke-Kubectl @('get', 'secret', $Name, '-n', $Namespace, '-o', 'name', '--ignore-not-found')
    return (@($o | Where-Object { $_ -ne '' }).Count -gt 0)
}

function Set-SecretValues {
    # Creates or updates an Opaque Secret from a hashtable. The manifest goes through a temp file (never the command line).
    param([Parameter(Mandatory)][string]$Namespace, [Parameter(Mandatory)][string]$Name, [Parameter(Mandatory)][hashtable]$Values)
    $data = [ordered]@{}
    foreach ($k in $Values.Keys) { $data[$k] = [Convert]::ToBase64String([System.Text.Encoding]::UTF8.GetBytes([string]$Values[$k])) }
    $obj = [pscustomobject]@{
        apiVersion = 'v1'; kind = 'Secret'; type = 'Opaque'
        metadata = [pscustomobject]@{ name = $Name; namespace = $Namespace; labels = [pscustomobject]@{ 'app.kubernetes.io/part-of' = 'kentops' } }
        data = [pscustomobject]$data
    }
    $tmp = Join-Path $env:TEMP ("kentops-secret-" + [guid]::NewGuid().ToString('N') + '.json')
    try {
        Set-Content -Path $tmp -Value ($obj | ConvertTo-Json -Depth 6) -Encoding ascii
        Invoke-Kubectl @('apply', '-f', $tmp) | Out-Null
    }
    finally { Remove-Item -Path $tmp -Force -ErrorAction SilentlyContinue }
    Write-Info "secret $Namespace/$Name written (keys: $($Values.Keys -join ', '); values not shown)"
}

function Start-GiteaForward {
    # Starts (once) a hidden port-forward to svc/gitea-http and returns the base URL, for example http://127.0.0.1:13000.
    param([int]$LocalPort = 13000)
    if ($script:GiteaForward -and -not $script:GiteaForward.HasExited) { return "http://127.0.0.1:$LocalPort" }
    $script:GiteaForward = Start-Process -FilePath 'kubectl' -WindowStyle Hidden -PassThru -ArgumentList @(
        '--context', $script:Ctx, '-n', 'gitops', 'port-forward', 'svc/gitea-http', "${LocalPort}:80")
    for ($i = 0; $i -lt 40; $i++) {
        Start-Sleep -Milliseconds 500
        try { $c = New-Object System.Net.Sockets.TcpClient; $c.Connect('127.0.0.1', $LocalPort); $c.Close(); return "http://127.0.0.1:$LocalPort" }
        catch { }
    }
    throw 'port-forward to gitops/gitea-http did not become ready'
}

function Stop-GiteaForward {
    if ($script:GiteaForward -and -not $script:GiteaForward.HasExited) { Stop-Process -Id $script:GiteaForward.Id -Force -ErrorAction SilentlyContinue }
    $script:GiteaForward = $null
}

function Invoke-GiteaApi {
    # Calls the Gitea REST API v1. Auth: -Token (bot/admin token) or -User/-Password (Basic). Returns @{ Status; Data }.
    # Non-2xx statuses do not throw unless the status is missing from -Allow (default: any 2xx plus 404).
    param(
        [Parameter(Mandatory)][string]$BaseUrl,
        [Parameter(Mandatory)][string]$Method,
        [Parameter(Mandatory)][string]$Path,
        $Body,
        [string]$Token,
        [string]$User,
        [string]$Password,
        [int[]]$Allow = @(404)
    )
    $headers = @{ Accept = 'application/json' }
    if ($Token) { $headers['Authorization'] = "token $Token" }
    elseif ($User) { $headers['Authorization'] = 'Basic ' + [Convert]::ToBase64String([System.Text.Encoding]::UTF8.GetBytes("${User}:${Password}")) }
    $params = @{ Uri = "$BaseUrl/api/v1$Path"; Method = $Method; Headers = $headers; UseBasicParsing = $true }
    if ($null -ne $Body) {
        $json = if ($Body -is [string]) { $Body } else { $Body | ConvertTo-Json -Depth 10 -Compress }
        $params['Body'] = [System.Text.Encoding]::UTF8.GetBytes($json)
        $params['ContentType'] = 'application/json; charset=utf-8'
    }
    $status = 0; $text = ''
    try {
        $resp = Invoke-WebRequest @params
        $status = [int]$resp.StatusCode
        $text = [System.Text.Encoding]::UTF8.GetString($resp.RawContentStream.ToArray())
    }
    catch [System.Net.WebException] {
        if ($null -eq $_.Exception.Response) { throw }
        $status = [int]$_.Exception.Response.StatusCode
        $sr = New-Object System.IO.StreamReader($_.Exception.Response.GetResponseStream(), [System.Text.Encoding]::UTF8)
        $text = $sr.ReadToEnd(); $sr.Dispose()
    }
    $data = $null
    if ($text) { try { $data = $text | ConvertFrom-Json } catch { $data = $text } }
    $ok = ($status -ge 200 -and $status -lt 300) -or ($Allow -contains $status)
    if (-not $ok) {
        $msg = if ($data -and $data.PSObject.Properties['message']) { $data.message } else { "$text" }
        throw "Gitea API $Method $Path returned $status : $msg"
    }
    return [pscustomobject]@{ Status = $status; Data = $data }
}

function Invoke-GiteaCli {
    # Runs the gitea CLI inside the pod. Returns captured lines; throws on non-zero exit unless -AllowFail.
    param([Parameter(Mandatory)][string[]]$Arguments, [switch]$AllowFail)
    $all = @('--context', $script:Ctx, '-n', 'gitops', 'exec', 'deploy/gitea', '--', 'gitea') + $Arguments
    $r = Invoke-NativeCapture -Exe 'kubectl' -Arguments $all
    # The deprecation notice about DISABLE_GRAVATAR and similar log lines are noise.
    $lines = @($r.Output | Where-Object { $_ -notmatch '^\d{4}/\d\d/\d\d ' })
    if ($r.ExitCode -ne 0 -and -not $AllowFail) { throw "gitea $($Arguments[0..2] -join ' ') failed (exit $($r.ExitCode)): $($lines -join ' ')" }
    return [pscustomobject]@{ Output = $lines; ExitCode = $r.ExitCode }
}
