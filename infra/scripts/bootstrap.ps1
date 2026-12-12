# KentOps bootstrap: runs the step files in infra/scripts/steps in file-name order.
# Usage:
#   .\infra\scripts\bootstrap.ps1                      # all steps, profile dev
#   .\infra\scripts\bootstrap.ps1 -Only base           # only the base step
#   .\infra\scripts\bootstrap.ps1 -Profile demo        # demo profile (RTX 4070 12 GB)
#   .\infra\scripts\bootstrap.ps1 -List                # list steps; needs no cluster
# Idempotent: every step can be re-run safely.
param(
    [string[]]$Only,
    [ValidateSet('dev', 'demo')][string]$Profile = 'dev',
    [switch]$List
)

$ErrorActionPreference = 'Stop'
. "$PSScriptRoot\steps\00-common.ps1"

$knownSteps = @('base', 'data', 'obs', 'ai', 'platform', 'loggen', 'gitops')

if ($Only) {
    foreach ($name in $Only) {
        if ($knownSteps -notcontains $name) {
            throw "Unknown step '$name' in -Only. Known steps: $($knownSteps -join ', ')"
        }
    }
}

# Discover step files: NN-<name>.ps1 in steps/, sorted by file name. 00-common.ps1 is not a step.
$stepFiles = @(Get-ChildItem -LiteralPath (Join-Path $PSScriptRoot 'steps') -Filter '*.ps1' |
    Where-Object { $_.Name -match '^\d\d-' -and $_.Name -ne '00-common.ps1' } | Sort-Object -Property Name)
$steps = @($stepFiles | ForEach-Object {
    [pscustomobject]@{ Name = ($_.BaseName -replace '^\d+-', ''); File = $_.FullName; Leaf = $_.Name }
})

if ($List) {
    Write-Step "steps (file order)"
    foreach ($s in $steps) { Write-Info ("{0,-8} {1}" -f $s.Name, $s.Leaf) }
    Write-Step "known steps without a step file yet"
    foreach ($k in $knownSteps) {
        if (-not ($steps | Where-Object { $_.Name -eq $k })) { Write-Info ("{0,-8} (not implemented yet)" -f $k) }
    }
    return
}

$selected = @($steps | Where-Object { (-not $Only) -or ($Only -contains $_.Name) })
foreach ($name in $(if ($Only) { $Only } else { @() })) {
    if (-not ($steps | Where-Object { $_.Name -eq $name })) {
        Write-Warning "No step file for '$name' yet (a later phase). Skipping it."
    }
}
if ($selected.Count -eq 0) { Write-Warning 'Nothing to run.'; return }

Write-Step "bootstrap: profile $Profile, steps: $(($selected | ForEach-Object { $_.Name }) -join ', ')"
Assert-Context

$results = @()
$overall = [System.Diagnostics.Stopwatch]::StartNew()
try {
    foreach ($s in $selected) {
        $sw = [System.Diagnostics.Stopwatch]::StartNew()
        try {
            & $s.File -Profile $Profile
            $status = 'OK'
        }
        catch {
            $status = 'FAILED'
            $results += [pscustomobject]@{ Step = $s.Name; Status = $status; Seconds = [math]::Round($sw.Elapsed.TotalSeconds, 1) }
            throw
        }
        $sw.Stop()
        $results += [pscustomobject]@{ Step = $s.Name; Status = $status; Seconds = [math]::Round($sw.Elapsed.TotalSeconds, 1) }
        Write-Info ("step {0}: {1} in {2}s" -f $s.Name, $status, [math]::Round($sw.Elapsed.TotalSeconds, 1))
    }
}
finally {
    $overall.Stop()
    Write-Step "bootstrap summary"
    $results | ForEach-Object { Write-Info ("{0,-8} {1,-7} {2,7}s" -f $_.Step, $_.Status, $_.Seconds) }
    Write-Info ("total {0}s" -f [math]::Round($overall.Elapsed.TotalSeconds, 1))
}
Write-Step "bootstrap: done"
