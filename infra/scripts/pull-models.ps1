# Pulls Ollama models into the in-cluster Ollama StatefulSet (kentops-ai). Models are never baked into manifests.
# A temporary egress policy (platform/ollama/tools) is applied only for the pull and removed in a finally block.
param(
    [ValidateSet('dev', 'demo')]
    [string]$Profile = 'dev',
    [string[]]$Models,
    [ValidateSet('chat', 'embed', 'all')]
    [string]$Only = 'all',
    [switch]$Force
)
. "$PSScriptRoot\steps\00-common.ps1"

Assert-Context
$cfg = Get-ProfileConfig $Profile

if ($Models -and $Models.Count -gt 0) {
    $list = @($Models)
} else {
    $list = @()
    if ($Only -eq 'chat' -or $Only -eq 'all') { $list += $cfg.ChatModel }
    if ($Only -eq 'embed' -or $Only -eq 'all') { $list += $cfg.EmbedModel }
}

# Safety: the dev profile is for the 6 GB laptop. Large models only with -Force.
if ($Profile -eq 'dev' -and -not $Force) {
    foreach ($m in $list) {
        if ($m -match '7b' -or $m -match 'bge-m3') {
            throw "Refusing to pull '$m' with profile 'dev' (6 GB VRAM). Use -Profile demo, or add -Force if you are sure."
        }
    }
}

$policy = "$script:RepoRoot\infra\platform\ollama\tools\allow-egress-model-pull.yaml"

Write-Step "pull-models: profile=$Profile models=$($list -join ', ')"
try {
    Invoke-Kubectl @('apply', '-f', $policy)
    foreach ($m in $list) {
        Write-Info "ollama pull $m"
        Invoke-Kubectl @('exec', 'statefulset/ollama', '-n', 'kentops-ai', '--', 'ollama', 'pull', $m)
    }
} finally {
    Write-Info "removing temporary egress policy allow-egress-model-pull"
    Invoke-Kubectl @('delete', 'networkpolicy', 'allow-egress-model-pull', '-n', 'kentops-ai', '--ignore-not-found')
}

Write-Step "pull-models: models present in Ollama"
Invoke-Kubectl @('exec', 'statefulset/ollama', '-n', 'kentops-ai', '--', 'ollama', 'list')
