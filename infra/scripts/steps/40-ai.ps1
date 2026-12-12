# Step "ai": GPU device plugin (WSL overlay), GPU allocatable check, Ollama in kentops-ai, optional smoke test.
# Models are NOT pulled here; run pull-models.ps1 first, then use -RunSmoke (or apply platform/ollama/smoke by hand).
param(
    [ValidateSet('dev', 'demo')]
    [string]$Profile = 'dev',
    [switch]$RunSmoke
)
. "$PSScriptRoot\00-common.ps1"

Assert-Context
$cfg = Get-ProfileConfig $Profile

Write-Step "ai: applying NVIDIA device plugin (wsl overlay)"
Invoke-Kustomize "$script:RepoRoot\infra\gpu\nvidia-device-plugin\overlays\wsl"
Wait-Rollout -Namespace kube-system -Kind daemonset -Name nvidia-device-plugin-daemonset -TimeoutSec 120

Write-Step "ai: checking node allocatable nvidia.com/gpu"
$gpu = [string](Invoke-Kubectl @('get', 'nodes', '-o', 'jsonpath={.items[0].status.allocatable.nvidia\.com/gpu}'))
$gpuCount = 0
if (-not [int]::TryParse($gpu.Trim(), [ref]$gpuCount) -or $gpuCount -lt 1) {
    throw ("No nvidia.com/gpu allocatable on the node (value: '" + $gpu.Trim() + "'). Check the device plugin logs: " +
        "kubectl -n kube-system logs ds/nvidia-device-plugin-daemonset. If the GPU cannot be exposed to pods, use the " +
        "host-native fallback: infra\scripts\ollama-native-fallback.ps1 -Enable")
}
Write-Info "allocatable nvidia.com/gpu: $gpuCount"

Write-Step "ai: applying Ollama overlay '$($cfg.KustomizeOverlay)'"
Invoke-Kustomize "$script:RepoRoot\infra\platform\ollama\overlays\$($cfg.KustomizeOverlay)"
Write-Info "First start pulls the ollama/ollama image (about 12 minutes on a cold machine); this can take a while."
Wait-Rollout -Namespace kentops-ai -Kind statefulset -Name ollama -TimeoutSec 600

if ($RunSmoke) {
    Write-Step "ai: running Ollama smoke test (requires pulled models)"
    Invoke-Kubectl @('delete', 'job', 'ollama-smoke', '-n', 'kentops-ai', '--ignore-not-found')
    Invoke-Kustomize "$script:RepoRoot\infra\platform\ollama\smoke"
    Wait-Job -Namespace kentops-ai -Name ollama-smoke -TimeoutSec 600
} else {
    Write-Info "Next steps: 1) infra\scripts\pull-models.ps1 -Profile $Profile"
    Write-Info "            2) infra\scripts\steps\40-ai.ps1 -Profile $Profile -RunSmoke   (or kubectl apply -k infra\platform\ollama\smoke)"
}

Write-Step "ai: done"
