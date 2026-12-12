# KentOps doctor: read-only environment checks before bootstrap. Prints PASS / WARN / FAIL per check.
# Exit code 1 if any check FAILs. Never modifies the cluster, Docker, .wslconfig or firewall.
# Usage: .\infra\scripts\doctor.ps1
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot\steps\00-common.ps1"

$script:Fails = 0
$script:Warns = 0

function Write-Check {
    param([ValidateSet('PASS', 'WARN', 'FAIL')][string]$Level, [string]$Name, [string]$Detail = '')
    if ($Level -eq 'FAIL') { $script:Fails++ }
    if ($Level -eq 'WARN') { $script:Warns++ }
    $color = @{ PASS = 'Green'; WARN = 'Yellow'; FAIL = 'Red' }[$Level]
    Write-Host ("[{0}] {1}" -f $Level, $Name) -ForegroundColor $color
    if ($Detail) { Write-Host ("       " + $Detail) }
}

function Test-Command {
    param([string]$Name)
    return [bool](Get-Command $Name -ErrorAction SilentlyContinue)
}

Write-Step "doctor: KentOps environment checks (read-only)"

# kubectl and the docker-desktop context
$kubectlOk = Test-Command 'kubectl'
if (-not $kubectlOk) {
    Write-Check FAIL 'kubectl on PATH' 'Install kubectl (Docker Desktop bundles one).'
}
else {
    Write-Check PASS 'kubectl on PATH'
    $ctxRes = Invoke-NativeCapture -Exe 'kubectl' -Arguments @('config', 'get-contexts', '-o', 'name')
    if ($ctxRes.ExitCode -eq 0 -and ($ctxRes.Output -contains $script:Ctx)) {
        Write-Check PASS "kubectl context '$($script:Ctx)' exists"
    }
    else {
        Write-Check FAIL "kubectl context '$($script:Ctx)' exists" 'Enable Kubernetes in Docker Desktop (kubeadm mode).'
    }
}

# Cluster reachable and node Ready (only when the context exists)
$clusterOk = $false
if ($kubectlOk) {
    $node = Invoke-NativeCapture -Exe 'kubectl' -Arguments @('--context', $script:Ctx, '--request-timeout=10s', 'get', 'nodes', '-o', 'json')
    $readyNodes = 0
    if ($node.ExitCode -eq 0) {
        $doc = ($node.Output -join "`n") | ConvertFrom-Json
        foreach ($n in @($doc.items)) {
            foreach ($c in @($n.status.conditions)) {
                if ($c.type -eq 'Ready' -and $c.status -eq 'True') { $readyNodes++ }
            }
        }
    }
    if ($readyNodes -gt 0) {
        Write-Check PASS 'node Ready' "$readyNodes node(s) Ready"
        $clusterOk = $true
    }
    else {
        Write-Check FAIL 'node Ready' 'kubectl get nodes failed or no node is Ready. Start the Kubernetes cluster in Docker Desktop.'
    }
}

# helm >= 3.12
if (Test-Command 'helm') {
    $hv = Invoke-NativeCapture -Exe 'helm' -Arguments @('version', '--template', '{{.Version}}')
    $m = [regex]::Match(($hv.Output -join ' '), 'v(\d+)\.(\d+)')
    if ($m.Success -and ([int]$m.Groups[1].Value -gt 3 -or ([int]$m.Groups[1].Value -eq 3 -and [int]$m.Groups[2].Value -ge 12))) {
        Write-Check PASS "helm >= 3.12 ($($m.Value))"
    }
    else {
        Write-Check FAIL 'helm >= 3.12' ('found: ' + ($hv.Output -join ' ') + '. Install or upgrade helm.')
    }
}
else {
    Write-Check FAIL 'helm on PATH' 'Install helm 3.12 or newer.'
}

# Docker reachable and VM memory
if (Test-Command 'docker') {
    $di = Invoke-NativeCapture -Exe 'docker' -Arguments @('info', '--format', '{{.MemTotal}}')
    $memBytes = 0L
    if ($di.ExitCode -eq 0 -and [long]::TryParse(($di.Output -join '').Trim(), [ref]$memBytes)) {
        Write-Check PASS 'docker reachable'
        $gib = [math]::Round($memBytes / 1GB, 1)
        if ($memBytes -lt 8GB) {
            Write-Check FAIL 'Docker VM memory >= 8 GiB' "Docker VM reports $gib GiB. Raise memory in Docker Desktop settings."
        }
        elseif ($memBytes -lt 16GB) {
            Write-Check WARN 'Docker VM memory >= 16 GiB' "Docker VM reports $gib GiB. Recommended: .wslconfig memory=16GB (this script does not edit it)."
        }
        else {
            Write-Check PASS 'Docker VM memory >= 16 GiB' "$gib GiB"
        }
    }
    else {
        Write-Check FAIL 'docker reachable' 'docker info failed. Start Docker Desktop.'
    }
}
else {
    Write-Check FAIL 'docker on PATH' 'Install or start Docker Desktop.'
}

# GPU (WARN only)
if (Test-Command 'nvidia-smi') {
    $gpu = Invoke-NativeCapture -Exe 'nvidia-smi' -Arguments @('--query-gpu=name,memory.total', '--format=csv,noheader,nounits')
    if ($gpu.ExitCode -eq 0 -and $gpu.Output.Count -gt 0) {
        $first = ($gpu.Output | Select-Object -First 1)
        $parts = $first -split ','
        $vramMiB = 0
        [void][int]::TryParse($parts[-1].Trim(), [ref]$vramMiB)
        $vramGiB = [math]::Round($vramMiB / 1024, 1)
        if ($vramMiB -lt 10240) {
            Write-Check WARN 'GPU VRAM >= 10 GiB' "$($parts[0].Trim()) with $vramGiB GiB. Use -Profile dev (qwen2.5:3b)."
        }
        else {
            Write-Check PASS 'GPU VRAM >= 10 GiB' "$($parts[0].Trim()) with $vramGiB GiB"
        }
    }
    else {
        Write-Check WARN 'nvidia-smi reports GPU' 'nvidia-smi failed. The GPU is not usable; Ollama will need the native fallback.'
    }
}
else {
    Write-Check WARN 'nvidia-smi present' 'No NVIDIA driver found. Ollama will need the native fallback (Phase 1b).'
}

# Ports 80 and 443 must be free or held by Docker
if (Get-Command Get-NetTCPConnection -ErrorAction SilentlyContinue) {
    foreach ($port in @(80, 443)) {
        $listeners = @(Get-NetTCPConnection -State Listen -LocalPort $port -ErrorAction SilentlyContinue)
        if ($listeners.Count -eq 0) {
            Write-Check PASS "port $port is free"
            continue
        }
        $owners = @($listeners | ForEach-Object {
            $p = Get-Process -Id $_.OwningProcess -ErrorAction SilentlyContinue
            if ($p) { $p.ProcessName } else { 'unknown' }
        } | Sort-Object -Unique)
        $byDocker = @($owners | Where-Object { $_ -match '(?i)docker|vpnkit' }).Count -eq $owners.Count
        if ($byDocker) {
            Write-Check PASS "port $port held by Docker" ($owners -join ', ')
        }
        else {
            Write-Check FAIL "port $port is free" ("held by: " + ($owners -join ', ') + '. Stop that program; ingress-nginx needs it.')
        }
    }
}
else {
    Write-Check WARN 'ports 80 and 443 free' 'Get-NetTCPConnection not available; check manually.'
}

# Cluster-level checks that need a reachable cluster
if ($clusterOk) {
    $sc = Invoke-NativeCapture -Exe 'kubectl' -Arguments @('--context', $script:Ctx, '--request-timeout=10s', 'get', 'storageclass', 'hostpath', '-o', 'name')
    if ($sc.ExitCode -eq 0) {
        Write-Check PASS 'StorageClass hostpath exists'
    }
    else {
        Write-Check FAIL 'StorageClass hostpath exists' 'Docker Desktop normally provides it. Check the cluster.'
    }
}
else {
    Write-Check WARN 'StorageClass hostpath exists' 'skipped: cluster not reachable'
}

Write-Host ''
if ($script:Fails -gt 0) {
    Write-Host ("doctor: {0} FAIL, {1} WARN. Fix the FAIL items before bootstrap." -f $script:Fails, $script:Warns) -ForegroundColor Red
    exit 1
}
Write-Host ("doctor: no FAIL, {0} WARN." -f $script:Warns) -ForegroundColor Green
exit 0
