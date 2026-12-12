# Fallback when the GPU cannot be exposed to pods: Ollama runs on the Windows host and the cluster reaches it through a
# Service without selector plus a manual Endpoints object (plan 1b). Choose one mode at a time.
# Usage:
#   ollama-native-fallback.ps1 -Status
#   ollama-native-fallback.ps1 -Enable [-HostIp <ip>] [-ApplyFirewall]
#   ollama-native-fallback.ps1 -Disable
# This script never changes Windows environment variables. It prints the manual steps instead.
param(
    [switch]$Enable,
    [switch]$Disable,
    [switch]$Status,
    [string]$HostIp,
    [switch]$ApplyFirewall
)
. "$PSScriptRoot\steps\00-common.ps1"

$nativeDir = "$script:RepoRoot\infra\platform\ollama-native"
$inClusterService = "$script:RepoRoot\infra\platform\ollama\base\service.yaml"

function Get-HostIpForPods {
    # Host-side lookup (runs on Windows, no pod needed). host.docker.internal is the name Docker Desktop uses for the
    # host; if it does not resolve on Windows, fall back to 192.168.65.254, the Docker Desktop host gateway address.
    try {
        $addr = [System.Net.Dns]::GetHostAddresses('host.docker.internal') |
            Where-Object { $_.AddressFamily -eq 'InterNetwork' } | Select-Object -First 1
        if ($addr) { return $addr.IPAddressToString }
    } catch { }
    Write-Info "host.docker.internal does not resolve on Windows; using the Docker Desktop default 192.168.65.254"
    return '192.168.65.254'
}

function Test-Elevated {
    $id = [Security.Principal.WindowsIdentity]::GetCurrent()
    return (New-Object Security.Principal.WindowsPrincipal $id).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
}

$modes = @($Enable, $Disable, $Status) | Where-Object { $_ }
if ($modes.Count -gt 1) { throw "Use only one of -Enable, -Disable, -Status." }
if ($modes.Count -eq 0) { $Status = $true }

Assert-Context

if ($Status) {
    Write-Step "ollama-native: status"
    $selector = ''
    try { $selector = [string](Invoke-Kubectl @('get', 'service', 'ollama', '-n', 'kentops-ai', '-o', 'jsonpath={.spec.selector}')) } catch { $selector = 'ERROR' }
    if ($selector -eq 'ERROR') {
        Write-Info "Service kentops-ai/ollama not found. Ollama is not applied yet."
    } elseif ($selector.Trim() -eq '') {
        $ip = [string](Invoke-Kubectl @('get', 'endpoints', 'ollama', '-n', 'kentops-ai', '-o', 'jsonpath={.subsets[0].addresses[0].ip}'))
        Write-Info "mode: NATIVE (Service has no selector; endpoint ip: $($ip.Trim()))"
    } else {
        Write-Info "mode: IN-CLUSTER (Service selector: $($selector.Trim()))"
    }
    return
}

if ($Enable) {
    Write-Step "ollama-native: enabling native mode"
    if (-not $PSBoundParameters.ContainsKey('HostIp')) { $HostIp = Get-HostIpForPods }
    if ($HostIp -notmatch '^\d{1,3}(\.\d{1,3}){3}$') { throw "HostIp '$HostIp' is not an IPv4 address." }
    Write-Info "host address for pods: $HostIp"

    $renderedEndpoints = Join-Path $env:TEMP "kentops-ollama-endpoints.yaml"
    $renderedPolicy = Join-Path $env:TEMP "kentops-ollama-native-netpol.yaml"
    $endpointsText = (Get-Content -Path "$nativeDir\endpoints.yaml.tpl" -Raw) -replace '__HOST_IP__', $HostIp
    $policyText = (Get-Content -Path "$nativeDir\networkpolicy.yaml" -Raw) -replace '__HOST_CIDR__', "$HostIp/32"
    [System.IO.File]::WriteAllText($renderedEndpoints, $endpointsText, [System.Text.Encoding]::ASCII)
    [System.IO.File]::WriteAllText($renderedPolicy, $policyText, [System.Text.Encoding]::ASCII)

    Write-Info "Manual steps (not done by this script):"
    Write-Info "  1. Quit Ollama from the tray icon."
    Write-Info "  2. Set the user variable OLLAMA_HOST=0.0.0.0:11434 (Settings > Environment Variables, or: setx OLLAMA_HOST 0.0.0.0:11434)."
    Write-Info "  3. Start Ollama again and check it locally: curl http://127.0.0.1:11434/api/tags"
    $firewallCmd = "New-NetFirewallRule -DisplayName 'KentOps Ollama (Docker subnet)' -Direction Inbound -Protocol TCP -LocalPort 11434 -RemoteAddress 192.168.65.0/24 -Action Allow"
    Write-Info "Firewall rule (restricted to the Docker Desktop subnet, adjust if the firewall log shows another):"
    Write-Info "  $firewallCmd"
    if ($ApplyFirewall) {
        if (Test-Elevated) {
            Write-Info "elevated session: applying firewall rule"
            New-NetFirewallRule -DisplayName 'KentOps Ollama (Docker subnet)' -Direction Inbound -Protocol TCP -LocalPort 11434 -RemoteAddress 192.168.65.0/24 -Action Allow | Out-Null
        } else {
            throw "-ApplyFirewall needs an elevated PowerShell session. Nothing was changed in the firewall."
        }
    }

    Invoke-Kubectl @('apply', '-f', "$nativeDir\service.yaml")
    Invoke-Kubectl @('apply', '-f', $renderedEndpoints)
    Invoke-Kubectl @('apply', '-f', $renderedPolicy)
    Write-Info "Verify from a pod: kubectl run ollama-probe -n kentops-ai --rm -it --restart=Never --image=curlimages/curl:8.11.1 -- curl -sS http://ollama:11434/api/tags"
    Write-Info "Note: the in-cluster StatefulSet keeps running but receives no traffic in native mode."
}

if ($Disable) {
    Write-Step "ollama-native: disabling native mode"
    Invoke-Kubectl @('delete', 'networkpolicy', 'model-gateway-to-host-ollama', '-n', 'kentops', '--ignore-not-found')
    Invoke-Kubectl @('delete', 'endpoints', 'ollama', '-n', 'kentops-ai', '--ignore-not-found')
    Invoke-Kubectl @('apply', '-f', $inClusterService)
    Write-Info "in-cluster Service restored. Stop the host Ollama if you no longer need it."
}
