# Simulates a release: the chaos bot `release-bot` pushes an image tag change straight to main of ibb/city-manifests
# (this is the only account besides the operators allowed to push main; user decision, demo repo only).
# Menesay's chaos service uses the same route (Gitea contents API + token Secret demo-city/gitea-release-token).
#   .\infra\scripts\simulate-release.ps1                  # 1.4.1 -> 1.4.2 (the bad release of scenario S1)
#   .\infra\scripts\simulate-release.ps1 -Tag 1.4.1       # put the healthy tag back (reset)
# Prints the commit SHA. Argo CD syncs the change by itself.
param(
    [string]$Tag = '1.4.2',
    [string]$Path = 'stub-odeme/kustomization.yaml',
    [string]$Image = 'kentops/stub-odeme',
    [string]$Message
)
. "$PSScriptRoot\steps\00-common.ps1"
. "$PSScriptRoot\gitops-lib.ps1"
Assert-Context
$repo = 'ibb/city-manifests'
$tok = Get-SecretValue -Namespace demo-city -Name gitea-release-token -Key TOKEN
try {
    $base = Start-GiteaForward
    $f = Invoke-GiteaApi -BaseUrl $base -Method GET -Path "/repos/$repo/contents/${Path}?ref=main" -Token $tok
    $text = [System.Text.Encoding]::UTF8.GetString([Convert]::FromBase64String(($f.Data.content -replace '\s', '')))
    $rx = [regex]('(?m)(- name: ' + [regex]::Escape($Image) + '\s*\r?\n\s*newTag:\s*)("?)([^"\r\n]+)("?)')
    $m = $rx.Match($text)
    if (-not $m.Success) { throw "no images entry for $Image with newTag in $Path" }
    $old = $m.Groups[3].Value
    if ($old -eq $Tag) { Write-Info "main already has newTag $Tag, nothing to do"; return }
    $new = $rx.Replace($text, ('${1}${2}' + $Tag + '${4}'), 1)
    if (-not $Message) { $Message = "release: $Image $old -> $Tag" }
    $body = @{ branch = 'main'; sha = $f.Data.sha; message = $Message; content = [Convert]::ToBase64String([System.Text.Encoding]::UTF8.GetBytes($new)) }
    $r = Invoke-GiteaApi -BaseUrl $base -Method PUT -Path "/repos/$repo/contents/$Path" -Token $tok -Body $body
    Write-Info "release-bot pushed to main: $old -> $Tag"
    Write-Output $r.Data.commit.sha
}
finally { Stop-GiteaForward }
