# Seeds the in-cluster Gitea (namespace gitops): users, org, operators team, repos, branch protection, labels, bot tokens.
# Idempotent. Run by steps/70-gitops.ps1 after Gitea is ready, or standalone:  .\infra\scripts\gitea-seed.ps1
#
#   users          berke (admin, human operator), kentops-bot (AI), release-bot (chaos, simulates a bad deploy)
#   org / team     org ibb, team operators (write access to every repo, members: berke)
#   repos          ibb/city-manifests (from infra/city-manifests/), ibb/<app> (from apps/<app>/, visibility only)
#   protection     main: push and merge only for team operators. release-bot may also push (user decision: demo only,
#                  simulates the bad deploy of scenario S1). kentops-bot can push branches and open PRs, never merge.
#   secrets        gitops/gitea-admin (password of berke), kentops-ai/gitea-bot-token, demo-city/gitea-release-token
#
# Secret values are generated in-cluster and never printed. Read the admin password with:
#   kubectl --context docker-desktop -n gitops get secret gitea-admin -o jsonpath='{.data.password}' | % { [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($_)) }
param(
    [switch]$SkipApps,        # do not create the ibb/<app> visibility repos
    [switch]$Reseed,          # add files missing from the existing repo (never overwrites; default: seed only when empty)
    [switch]$Update           # with -Reseed: also overwrite files that differ from infra/city-manifests, except */kustomization.yaml (GitOps owns the image tags)
)
. "$PSScriptRoot\steps\00-common.ps1"
. "$PSScriptRoot\gitops-lib.ps1"

Assert-Context
Write-Step 'gitea-seed: start'
$org = 'ibb'
$repo = 'city-manifests'

Ensure-Secret -Namespace gitops -Name gitea-admin -Keys password
$adminUser = 'berke'
$adminPass = Get-SecretValue -Namespace gitops -Name gitea-admin -Key password

function New-GiteaUser {
    param([string]$Name, [string]$Email, [switch]$Admin, [string]$Password)
    $exists = Invoke-GiteaApi -BaseUrl $base -Method GET -Path "/users/$Name"
    if ($exists.Status -eq 200) { Write-Info "user $Name exists"; return }
    $a = @('admin', 'user', 'create', '--username', $Name, '--email', $Email, '--must-change-password=false')
    if ($Admin) { $a += '--admin' }
    if ($Password) { $a += @('--password', $Password) } else { $a += '--random-password' }
    Invoke-GiteaCli -Arguments $a | Out-Null
    Write-Info "user $Name created"
}

function Ensure-BotToken {
    # Keeps a working token Secret; otherwise issues a new token with the given scopes and writes the Secret.
    param([string]$User, [string]$Scopes, [string]$Namespace, [string]$SecretName)
    if (Test-SecretExists -Namespace $Namespace -Name $SecretName) {
        $old = Get-SecretValue -Namespace $Namespace -Name $SecretName -Key TOKEN
        $chk = Invoke-GiteaApi -BaseUrl $base -Method GET -Path '/user' -Token $old -Allow @(401, 403)
        if ($chk.Status -eq 200 -and $chk.Data.login -eq $User) { Write-Info "token secret $Namespace/$SecretName is valid, keeping it"; return }
    }
    $name = 'kentops-' + (Get-Date -Format 'yyyyMMddHHmmss')
    $r = Invoke-GiteaCli -Arguments @('admin', 'user', 'generate-access-token', '--username', $User, '--token-name', $name, '--scopes', $Scopes, '--raw')
    $tok = ($r.Output | Where-Object { $_ -match '^[0-9a-f]{40}$' } | Select-Object -Last 1)
    if (-not $tok) { throw "could not read the generated token of $User" }
    Set-SecretValues -Namespace $Namespace -Name $SecretName -Values @{ TOKEN = $tok }
}

function Send-RepoFiles {
    # Creates files in an (empty or existing) repo through the contents API, in batches. Skips files over 512 KB and binaries.
    param([string]$Repo, [string]$Root, [string[]]$Files, [string]$Message)
    $items = @()
    foreach ($f in $Files) {
        $full = Join-Path $Root $f
        $info = Get-Item -LiteralPath $full
        if ($info.Length -gt 524288) { continue }
        $bytes = [System.IO.File]::ReadAllBytes($full)
        if ($bytes -contains 0) { continue }
        $items += [pscustomobject]@{ operation = 'create'; path = ($f -replace '\\', '/'); content = [Convert]::ToBase64String($bytes) }
    }
    for ($i = 0; $i -lt $items.Count; $i += 25) {
        $chunk = @($items[$i..([Math]::Min($i + 24, $items.Count - 1))])
        $body = [ordered]@{ branch = 'main'; message = $Message; files = $chunk }
        Invoke-GiteaApi -BaseUrl $base -Method POST -Path "/repos/$Repo/contents" -Body $body -User $adminUser -Password $adminPass | Out-Null
    }
    Write-Info "${Repo}: $($items.Count) files committed to main"
}

try {
    $base = Start-GiteaForward
    $ready = Invoke-GiteaApi -BaseUrl $base -Method GET -Path '/settings/api'
    if ($ready.Status -ne 200) { throw 'Gitea API is not ready' }

    # 1. Users
    Write-Step 'gitea-seed: users'
    New-GiteaUser -Name $adminUser -Email 'berke@kentops.local' -Admin -Password $adminPass
    New-GiteaUser -Name 'kentops-bot' -Email 'kentops-bot@kentops.local'
    New-GiteaUser -Name 'release-bot' -Email 'release-bot@kentops.local'

    # 2. Org and team
    Write-Step 'gitea-seed: org ibb and team operators'
    $o = Invoke-GiteaApi -BaseUrl $base -Method GET -Path "/orgs/$org" -User $adminUser -Password $adminPass
    if ($o.Status -eq 404) {
        Invoke-GiteaApi -BaseUrl $base -Method POST -Path '/orgs' -User $adminUser -Password $adminPass `
            -Body @{ username = $org; full_name = 'Istanbul Buyuksehir Belediyesi (demo)'; visibility = 'public' } | Out-Null
        Write-Info "org $org created"
    }
    $teams = Invoke-GiteaApi -BaseUrl $base -Method GET -Path "/orgs/$org/teams" -User $adminUser -Password $adminPass
    $team = @($teams.Data) | Where-Object { $_.name -eq 'operators' } | Select-Object -First 1
    if (-not $team) {
        $team = (Invoke-GiteaApi -BaseUrl $base -Method POST -Path "/orgs/$org/teams" -User $adminUser -Password $adminPass -Body @{
                name = 'operators'; description = 'Human operators: the only ones who can merge into main'; permission = 'write'
                includes_all_repositories = $true; can_create_org_repo = $false
                units = @('repo.code', 'repo.issues', 'repo.pulls', 'repo.releases')
            }).Data
        Write-Info 'team operators created'
    }
    Invoke-GiteaApi -BaseUrl $base -Method PUT -Path "/teams/$($team.id)/members/$adminUser" -User $adminUser -Password $adminPass | Out-Null

    # 3. Repos
    Write-Step 'gitea-seed: repositories'
    $r = Invoke-GiteaApi -BaseUrl $base -Method GET -Path "/repos/$org/$repo" -User $adminUser -Password $adminPass
    if ($r.Status -eq 404) {
        Invoke-GiteaApi -BaseUrl $base -Method POST -Path "/orgs/$org/repos" -User $adminUser -Password $adminPass `
            -Body @{ name = $repo; description = 'Demo-city manifests managed by Argo CD (GitOps source of truth)'; private = $false; default_branch = 'main'; auto_init = $false } | Out-Null
        $r = Invoke-GiteaApi -BaseUrl $base -Method GET -Path "/repos/$org/$repo" -User $adminUser -Password $adminPass
        Write-Info "repo $org/$repo created"
    }
    $manifestRoot = Join-Path $script:RepoRoot 'infra\city-manifests'
    $manifestFiles = @(Get-ChildItem -LiteralPath $manifestRoot -Recurse -File | ForEach-Object { $_.FullName.Substring($manifestRoot.Length + 1) })
    if ($r.Data.empty) {
        Send-RepoFiles -Repo "$org/$repo" -Root $manifestRoot -Files $manifestFiles -Message 'chore: infra/city-manifests ilk icerik (seed)'
    }
    elseif ($Reseed) {
        # Adds only the files that are missing on main (never overwrites, never rewrites history). New city-manifests directories reach existing installs this way.
        $tree = Invoke-GiteaApi -BaseUrl $base -Method GET -Path "/repos/$org/$repo/git/trees/main?recursive=true&per_page=1000" -User $adminUser -Password $adminPass
        $have = @{}
        foreach ($e in @($tree.Data.tree)) { if ($e.type -eq 'blob') { $have[[string]$e.path] = $true } }
        $missing = @($manifestFiles | Where-Object { -not $have.ContainsKey(($_ -replace '\\', '/')) })
        if ($missing.Count -gt 0) {
            Send-RepoFiles -Repo "$org/$repo" -Root $manifestRoot -Files $missing -Message 'chore: eksik city-manifests dosyalari (reseed)'
        }
        else { Write-Info "reseed: nothing missing in $org/$repo" }
        if ($Update) {
            $sha1 = [System.Security.Cryptography.SHA1]::Create()
            $ops = @()
            foreach ($e in @($tree.Data.tree)) {
                if ($e.type -ne 'blob' -or ([string]$e.path) -like '*kustomization.yaml') { continue }
                $full = Join-Path $manifestRoot (([string]$e.path) -replace '/', '\')
                if (-not (Test-Path -LiteralPath $full)) { continue }
                $bytes = [System.IO.File]::ReadAllBytes($full)
                $header = [System.Text.Encoding]::ASCII.GetBytes("blob $($bytes.Length)`0")
                $local = -join ($sha1.ComputeHash([byte[]]($header + $bytes)) | ForEach-Object { $_.ToString('x2') })
                if ($local -ne [string]$e.sha) {
                    $ops += [pscustomobject]@{ operation = 'update'; path = [string]$e.path; sha = [string]$e.sha; content = [Convert]::ToBase64String($bytes) }
                }
            }
            if ($ops.Count -gt 0) {
                $body = [ordered]@{ branch = 'main'; message = 'chore: city-manifests guncellendi (reseed -Update)'; files = $ops }
                $u = Invoke-GiteaApi -BaseUrl $base -Method POST -Path "/repos/$org/$repo/contents" -Body $body -User $adminUser -Password $adminPass
                if ($u.Status -ge 300) { throw "reseed -Update failed: HTTP $($u.Status)" }
                Write-Info "reseed -Update: $($ops.Count) file(s) updated: $((@($ops) | ForEach-Object { $_.path }) -join ', ')"
            }
            else { Write-Info 'reseed -Update: nothing differs' }
        }
    }
    else { Write-Info "repo $org/$repo already has content, not seeding again (GitOps owns it now)" }

    if (-not $SkipApps) {
        foreach ($dir in @(Get-ChildItem -LiteralPath (Join-Path $script:RepoRoot 'apps') -Directory)) {
            $app = $dir.Name
            $ar = Invoke-GiteaApi -BaseUrl $base -Method GET -Path "/repos/$org/$app" -User $adminUser -Password $adminPass
            if ($ar.Status -eq 404) {
                Invoke-GiteaApi -BaseUrl $base -Method POST -Path "/orgs/$org/repos" -User $adminUser -Password $adminPass `
                    -Body @{ name = $app; description = "Source of apps/$app (read-only mirror for visibility)"; private = $false; default_branch = 'main'; auto_init = $false } | Out-Null
                $ar = Invoke-GiteaApi -BaseUrl $base -Method GET -Path "/repos/$org/$app" -User $adminUser -Password $adminPass
            }
            if ($ar.Data.empty) {
                Push-Location $script:RepoRoot
                try { $tracked = @(& git ls-files -- "apps/$app") } finally { Pop-Location }
                $rel = @($tracked | ForEach-Object { $_.Substring(("apps/$app/").Length) } | Where-Object { $_ })
                if ($rel.Count -gt 0) {
                    Send-RepoFiles -Repo "$org/$app" -Root (Join-Path $script:RepoRoot "apps\$app") -Files $rel -Message "chore: apps/$app ilk icerik (seed)"
                }
            }
        }
    }

    # 4. Collaborators, labels, branch protection
    Write-Step 'gitea-seed: access, labels, branch protection on main'
    foreach ($bot in @('kentops-bot', 'release-bot')) {
        Invoke-GiteaApi -BaseUrl $base -Method PUT -Path "/repos/$org/$repo/collaborators/$bot" -User $adminUser -Password $adminPass -Body @{ permission = 'write' } | Out-Null
    }
    $labels = (Invoke-GiteaApi -BaseUrl $base -Method GET -Path "/repos/$org/$repo/labels?limit=100" -User $adminUser -Password $adminPass).Data
    foreach ($l in @(@('kentops-ai', '7c3aed', 'Opened by the KentOps AI suggestion agent'), @('team/odeme', '0ea5e9', 'Team odeme'))) {
        if (-not (@($labels) | Where-Object { $_.name -eq $l[0] })) {
            Invoke-GiteaApi -BaseUrl $base -Method POST -Path "/repos/$org/$repo/labels" -User $adminUser -Password $adminPass `
                -Body @{ name = $l[0]; color = $l[1]; description = $l[2] } | Out-Null
            Write-Info "label $($l[0]) created"
        }
    }
    $prot = [ordered]@{
        branch_name = 'main'; rule_name = 'main'
        enable_push = $true; enable_push_whitelist = $true
        push_whitelist_teams = @('operators'); push_whitelist_usernames = @('release-bot')
        enable_merge_whitelist = $true; merge_whitelist_teams = @('operators'); merge_whitelist_usernames = @()
        required_approvals = 0; block_on_rejected_reviews = $false; dismiss_stale_approvals = $false
    }
    $bp = Invoke-GiteaApi -BaseUrl $base -Method GET -Path "/repos/$org/$repo/branch_protections/main" -User $adminUser -Password $adminPass
    if ($bp.Status -eq 404) {
        Invoke-GiteaApi -BaseUrl $base -Method POST -Path "/repos/$org/$repo/branch_protections" -User $adminUser -Password $adminPass -Body $prot | Out-Null
        Write-Info 'branch protection created'
    }
    else {
        Invoke-GiteaApi -BaseUrl $base -Method PATCH -Path "/repos/$org/$repo/branch_protections/main" -User $adminUser -Password $adminPass -Body $prot | Out-Null
        Write-Info 'branch protection updated'
    }

    # 5. Bot tokens as Secrets
    Write-Step 'gitea-seed: bot tokens'
    Ensure-BotToken -User 'kentops-bot' -Scopes 'write:repository,write:issue,read:user' -Namespace 'kentops-ai' -SecretName 'gitea-bot-token'
    Ensure-BotToken -User 'release-bot' -Scopes 'write:repository,read:user' -Namespace 'demo-city' -SecretName 'gitea-release-token'
}
finally {
    Stop-GiteaForward
}
Write-Info 'Gitea UI: http://gitea.localhost   login: berke   password: kubectl -n gitops get secret gitea-admin (see header of this script)'
Write-Step 'gitea-seed: done'
