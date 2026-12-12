# Proves the permission model of ibb/city-manifests (contracts/gitea-pr.md): with the kentops-bot token
#   - pushing to main is REJECTED, merging a PR is REJECTED
#   - creating an ai/ branch, committing to it and opening a PR WORKS (the test PR is closed and the branch deleted again)
# and the branch protection on main whitelists only the operators team plus release-bot. Exit code 1 on any failure.
. "$PSScriptRoot\steps\00-common.ps1"
. "$PSScriptRoot\gitops-lib.ps1"
Assert-Context
$repo = 'ibb/city-manifests'
$results = New-Object System.Collections.ArrayList
function Add-Check { param([string]$Name, [bool]$Ok, [string]$Detail = '')
    [void]$results.Add($Ok)
    Write-Host ("    [{0}] {1} {2}" -f $(if ($Ok) { 'PASS' } else { 'FAIL' }), $Name, $Detail) -ForegroundColor $(if ($Ok) { 'Green' } else { 'Red' }) }

Write-Step 'gitea-protection-test'
$tok = Get-SecretValue -Namespace kentops-ai -Name gitea-bot-token -Key TOKEN
$admin = Get-SecretValue -Namespace gitops -Name gitea-admin -Key password
$branch = 'ai/fix-00000000-protection-test'
try {
    $base = Start-GiteaForward
    $me = Invoke-GiteaApi -BaseUrl $base -Method GET -Path '/user' -Token $tok
    Add-Check 'bot token authenticates as kentops-bot' ($me.Data.login -eq 'kentops-bot')

    $file = Invoke-GiteaApi -BaseUrl $base -Method GET -Path "/repos/$repo/contents/README.md?ref=main" -Token $tok
    $content = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes("push attempt`n"))
    $push = Invoke-GiteaApi -BaseUrl $base -Method PUT -Path "/repos/$repo/contents/README.md" -Token $tok -Allow @(403, 404, 409, 422) `
        -Body @{ branch = 'main'; sha = $file.Data.sha; content = $content; message = 'test: must be rejected' }
    Add-Check 'bot push to main is rejected' ($push.Status -ge 400) "HTTP $($push.Status)"

    [void](Invoke-GiteaApi -BaseUrl $base -Method DELETE -Path "/repos/$repo/branches/$branch" -Token $tok -Allow @(404))
    $br = Invoke-GiteaApi -BaseUrl $base -Method POST -Path "/repos/$repo/branches" -Token $tok -Body @{ new_branch_name = $branch; old_branch_name = 'main' }
    Add-Check 'bot can create an ai/ branch' ($br.Status -eq 201) "HTTP $($br.Status)"
    $put = Invoke-GiteaApi -BaseUrl $base -Method PUT -Path "/repos/$repo/contents/README.md" -Token $tok `
        -Body @{ branch = $branch; sha = $file.Data.sha; content = $content; message = 'test: protection test commit' }
    Add-Check 'bot can commit to the ai/ branch' ($put.Status -eq 200) "HTTP $($put.Status)"
    $pr = Invoke-GiteaApi -BaseUrl $base -Method POST -Path "/repos/$repo/pulls" -Token $tok `
        -Body @{ head = $branch; base = 'main'; title = '[KentOps AI] protection test (closed automatically)'; body = 'Automated permission test.' }
    Add-Check 'bot can open a PR' ($pr.Status -eq 201) "PR #$($pr.Data.number)"
    $merge = Invoke-GiteaApi -BaseUrl $base -Method POST -Path "/repos/$repo/pulls/$($pr.Data.number)/merge" -Token $tok -Allow @(403, 405, 409, 422) `
        -Body @{ Do = 'merge' }
    Add-Check 'bot merge is rejected' ($merge.Status -ge 400) "HTTP $($merge.Status)"
    [void](Invoke-GiteaApi -BaseUrl $base -Method PATCH -Path "/repos/$repo/pulls/$($pr.Data.number)" -Token $tok -Body @{ state = 'closed' })

    $bp = (Invoke-GiteaApi -BaseUrl $base -Method GET -Path "/repos/$repo/branch_protections/main" -User berke -Password $admin).Data
    $pushTeams = @($bp.push_whitelist_teams); $pushUsers = @($bp.push_whitelist_usernames)
    Add-Check 'push whitelist = operators + release-bot only' (($pushTeams -join ',') -eq 'operators' -and ($pushUsers -join ',') -eq 'release-bot')
    Add-Check 'merge whitelist = operators only' ((@($bp.merge_whitelist_teams) -join ',') -eq 'operators' -and @($bp.merge_whitelist_usernames).Count -eq 0)
}
finally {
    try { [void](Invoke-GiteaApi -BaseUrl $base -Method DELETE -Path "/repos/$repo/branches/$branch" -Token $tok -Allow @(404, 403)) } catch { }
    Stop-GiteaForward
}
if ($results -contains $false) { Write-Host 'gitea-protection-test: FAILED' -ForegroundColor Red; exit 1 }
Write-Host 'gitea-protection-test: all checks passed' -ForegroundColor Green
