# Shared helpers for KentOps bootstrap steps. Dot-sourced by bootstrap.ps1 and by every step file.
# Contract: every kubectl/helm call targets the 'docker-desktop' context explicitly. Never change kube contexts here.
# Requires Windows PowerShell 5.1. Output never includes Secret values.
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$script:Ctx = 'docker-desktop'
$script:RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..\..\..')).Path

function Write-Step {
    param([Parameter(Mandatory)][string]$Message)
    Write-Host ''
    Write-Host ("==> " + $Message) -ForegroundColor Cyan
}

function Write-Info {
    param([Parameter(Mandatory)][string]$Message)
    Write-Host ("    " + $Message)
}

function Invoke-NativeCapture {
    # Runs a native command, returns its combined output lines and its exit code. Does not throw on non-zero.
    # Stderr is captured without tripping $ErrorActionPreference = 'Stop' (PS 5.1 wraps native stderr in ErrorRecords).
    param(
        [Parameter(Mandatory)][string]$Exe,
        [Parameter(Mandatory)][string[]]$Arguments
    )
    $prev = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        $lines = & $Exe @Arguments 2>&1 | ForEach-Object { $_.ToString() }
        $code = $LASTEXITCODE
    }
    finally {
        $ErrorActionPreference = $prev
    }
    return [pscustomobject]@{ Output = @($lines); ExitCode = $code }
}

function Assert-Context {
    # Offline check: reads the kubeconfig contexts list only, contacts no cluster.
    $r = Invoke-NativeCapture -Exe 'kubectl' -Arguments @('config', 'get-contexts', '-o', 'name')
    if ($r.ExitCode -ne 0) { throw "kubectl config get-contexts failed (exit $($r.ExitCode)). Is kubectl installed?" }
    if (-not ($r.Output -contains $script:Ctx)) {
        throw "Kubernetes context '$($script:Ctx)' not found. Enable Kubernetes in Docker Desktop (kubeadm mode)."
    }
}

function Invoke-Kubectl {
    param([Parameter(Mandatory)][string[]]$Args)
    $all = @('--context', $script:Ctx) + $Args
    $r = Invoke-NativeCapture -Exe 'kubectl' -Arguments $all
    if ($r.ExitCode -ne 0) {
        $r.Output | ForEach-Object { Write-Host $_ }
        throw "kubectl $($Args -join ' ') failed (exit $($r.ExitCode))"
    }
    return $r.Output
}

function Invoke-Helm {
    param([Parameter(Mandatory)][string[]]$Args)
    $all = @('--kube-context', $script:Ctx) + $Args
    $r = Invoke-NativeCapture -Exe 'helm' -Arguments $all
    if ($r.ExitCode -ne 0) {
        $r.Output | ForEach-Object { Write-Host $_ }
        throw "helm $($Args -join ' ') failed (exit $($r.ExitCode))"
    }
    return $r.Output
}

function Invoke-Kustomize {
    # Accepts a path relative to the repo root (for example 'infra/base') or an absolute path.
    param([Parameter(Mandatory)][string]$Dir)
    if (-not [System.IO.Path]::IsPathRooted($Dir)) { $Dir = Join-Path $script:RepoRoot $Dir }
    if (-not (Test-Path -LiteralPath $Dir)) { throw "Kustomize directory not found: $Dir" }
    Write-Info "kubectl apply -k $Dir"
    Invoke-Kubectl @('apply', '-k', $Dir) | ForEach-Object { Write-Host ("    " + $_) }
}

function Wait-Rollout {
    param(
        [Parameter(Mandatory)][string]$Namespace,
        [Parameter(Mandatory)][ValidateSet('statefulset', 'deployment', 'daemonset')][string]$Kind,
        [Parameter(Mandatory)][string]$Name,
        [Parameter(Mandatory)][int]$TimeoutSec
    )
    Invoke-Kubectl @('rollout', 'status', "$Kind/$Name", '-n', $Namespace, "--timeout=${TimeoutSec}s") |
        ForEach-Object { Write-Host ("    " + $_) }
}

function Wait-Job {
    # Waits for a Job to complete, prints its logs, and throws if it failed or timed out.
    param(
        [Parameter(Mandatory)][string]$Namespace,
        [Parameter(Mandatory)][string]$Name,
        [Parameter(Mandatory)][int]$TimeoutSec
    )
    $ok = $true
    try {
        Invoke-Kubectl @('wait', '--for=condition=complete', "job/$Name", '-n', $Namespace, "--timeout=${TimeoutSec}s") | Out-Null
    }
    catch {
        $ok = $false
    }
    $logs = Invoke-NativeCapture -Exe 'kubectl' -Arguments @('--context', $script:Ctx, 'logs', "job/$Name", '-n', $Namespace, '--tail=200')
    Write-Info "logs of job/$Name (last 200 lines):"
    $logs.Output | ForEach-Object { Write-Host ("      " + $_) }
    if (-not $ok) { throw "Job $Namespace/$Name did not complete within ${TimeoutSec}s" }
}

function New-RandomAlnum {
    param([int]$Length = 24)
    $chars = 'ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789'
    $rng = [System.Security.Cryptography.RandomNumberGenerator]::Create()
    try {
        $bytes = New-Object byte[] $Length
        $rng.GetBytes($bytes)
        $sb = New-Object System.Text.StringBuilder
        foreach ($b in $bytes) { [void]$sb.Append($chars[$b % $chars.Length]) }
        return $sb.ToString()
    }
    finally {
        $rng.Dispose()
    }
}

function Ensure-Secret {
    # Creates an Opaque Secret with a random 24-char value per key, only if the Secret does not exist yet.
    # Values are never printed.
    param(
        [Parameter(Mandatory)][string]$Namespace,
        [Parameter(Mandatory)][string]$Name,
        [Parameter(Mandatory)][string[]]$Keys
    )
    $existing = Invoke-Kubectl @('get', 'secret', $Name, '-n', $Namespace, '-o', 'name', '--ignore-not-found')
    if (@($existing | Where-Object { $_ -ne '' }).Count -gt 0) {
        Write-Info "secret $Namespace/$Name already exists, keeping it"
        return
    }
    $literals = @()
    foreach ($k in $Keys) { $literals += "--from-literal=$k=$(New-RandomAlnum -Length 24)" }
    Invoke-Kubectl (@('create', 'secret', 'generic', $Name, '-n', $Namespace) + $literals) | Out-Null
    Write-Info "secret $Namespace/$Name created with keys: $($Keys -join ', ') (values not shown)"
}

function Get-ProfileConfig {
    param([Parameter(Mandatory)][ValidateSet('dev', 'demo')][string]$Profile)
    switch ($Profile) {
        'dev' {
            return @{ ChatModel = 'qwen2.5:3b'; EmbedModel = 'nomic-embed-text'; EmbedDim = 768; KustomizeOverlay = 'dev' }
        }
        'demo' {
            return @{ ChatModel = 'qwen2.5:7b'; EmbedModel = 'bge-m3'; EmbedDim = 1024; KustomizeOverlay = 'demo' }
        }
    }
}

function Get-HelmEntry {
    # Parses one flat line of infra/helm-versions.yaml under 'charts:', for example:
    #   ingress-nginx:   {version: 4.15.1,  repo: https://kubernetes.github.io/ingress-nginx}
    # Returns a hashtable with Version and Repo. No external YAML module is used.
    param([Parameter(Mandatory)][string]$Name)
    $file = Join-Path $script:RepoRoot 'infra\helm-versions.yaml'
    if (-not (Test-Path -LiteralPath $file)) { throw "Missing $file" }
    $pattern = '^\s*' + [regex]::Escape($Name) + ':\s*\{\s*version:\s*([^,}\s]+)\s*,\s*repo:\s*([^}\s]+)\s*\}'
    foreach ($line in Get-Content -LiteralPath $file) {
        $m = [regex]::Match($line, $pattern)
        if ($m.Success) {
            return @{ Version = $m.Groups[1].Value; Repo = $m.Groups[2].Value }
        }
    }
    throw "Chart '$Name' not found under charts: in $file"
}

function Get-HelmPin {
    param([Parameter(Mandatory)][string]$Name)
    return (Get-HelmEntry -Name $Name).Version
}

function Get-HelmRepo {
    param([Parameter(Mandatory)][string]$Name)
    return (Get-HelmEntry -Name $Name).Repo
}
