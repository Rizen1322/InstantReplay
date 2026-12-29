# No side effects when dot-sourced. All Git operations target the checkout containing release.ps1.
function Get-AuraGitResult([string]$Root, [string[]]$Arguments) {
    $result = & git -C $Root @Arguments
    if ($LASTEXITCODE -ne 0) { throw "Git failed: $Arguments" }
    return $result
}

function Assert-AuraRemote([string]$Root, [string]$Repo) {
    $pattern = '^(?:https://github\.com/|git@github\.com:|ssh://git@github\.com/)' +
        [regex]::Escape($Repo) + '(?:\.git)?/?$'
    foreach ($arguments in @(@('remote', 'get-url', '--all', 'origin'), @('remote', 'get-url', '--push', '--all', 'origin'))) {
        $urls = @(Get-AuraGitResult $Root $arguments)
        if ($urls.Count -ne 1 -or $urls[0] -notmatch $pattern) {
            throw "Expected a single origin for github.com/$Repo (fetch and push)."
        }
    }
}

function Get-AuraReleaseCommit([string]$Root, [string]$Tag) {
    $head = Get-AuraGitResult $Root @('rev-parse', '--verify', 'HEAD')
    $tagCommit = Get-AuraGitResult $Root @('rev-parse', '--verify', "refs/tags/$Tag^{commit}")
    if ($head -notmatch '^[0-9a-f]{40,64}$' -or $head -ne $tagCommit) { throw "$Tag does not match HEAD." }
    if (Get-AuraGitResult $Root @('status', '--porcelain', '--untracked-files=no')) {
        throw 'Tracked files changed after the release commit.'
    }
    return $head
}

function Assert-AuraPublishedTag([string]$Root, [string]$Tag, [string]$Commit) {
    $remote = @(Get-AuraGitResult $Root @('ls-remote', '--refs', 'origin', "refs/tags/$Tag"))
    if ($remote.Count -ne 1 -or ($remote[0] -split '\s+')[0] -ne $Commit) {
        throw "The remote tag $Tag is missing or does not match $Commit."
    }
}

function Save-AuraReleaseState($Path, $Root, $Repo, $Tag, $Assets, $Notes) {
    $hashes = [ordered]@{}
    foreach ($asset in $Assets) {
        $hashes[[IO.Path]::GetFileName($asset)] = (Get-FileHash -LiteralPath $asset -Algorithm SHA256).Hash
    }
    $state = [ordered]@{
        Repo = $Repo
        Tag = $Tag
        Commit = Get-AuraReleaseCommit $Root $Tag
        Notes = $Notes
        Assets = $hashes
    }
    [IO.File]::WriteAllText($Path, ($state | ConvertTo-Json -Depth 4), [Text.UTF8Encoding]::new($false))
}

function Wait-AuraReleaseChecks($Gh, $Repo, $Commit, [int]$TimeoutSeconds = 2700) {
    # A previous green run for another SHA, workflow or branch cannot validate this release.
    $timer = [Diagnostics.Stopwatch]::StartNew()
    do {
        $json = & $Gh run list --repo $Repo --workflow ci.yml --branch main --event push --commit $Commit --limit 1 --json headSha,status,conclusion
        if ($LASTEXITCODE -ne 0) { throw "Failed to query CI for $Commit." }
        $run = ($json -join [Environment]::NewLine) | ConvertFrom-Json
        if ($run -and $run.headSha -ne $Commit) { throw 'CI returned a different commit.' }
        if ($run -and $run.status -eq 'completed') {
            if ($run.conclusion -ne 'success') { throw "CI for $Commit finished with $($run.conclusion)." }
            return
        }
        if ($timer.Elapsed.TotalSeconds -ge $TimeoutSeconds) { throw "Timed out waiting for CI for $Commit." }
        Start-Sleep -Seconds 10
    } while ($true)
}

function Publish-AuraRelease($Gh, $Root, $Repo, $Tag, $SetupExe, $StatePath, [switch]$Resume) {
    Assert-AuraRemote $Root $Repo
    $commit = Get-AuraReleaseCommit $Root $Tag
    Assert-AuraPublishedTag $Root $Tag $commit
    $state = [IO.File]::ReadAllText($StatePath, [Text.Encoding]::UTF8) | ConvertFrom-Json
    if ($state.Repo -ne $Repo -or $state.Tag -ne $Tag -or $state.Commit -ne $commit) {
        throw 'Release record does not match the repository, tag and commit.'
    }
    $assets = @($SetupExe, "$SetupExe.sha256")
    $names = @($state.Assets.PSObject.Properties.Name)
    if ($names.Count -eq 4) { $assets += @("$SetupExe.sig", "$SetupExe.sig2") }
    if ($names.Count -ne $assets.Count) { throw 'Incomplete release record.' }
    foreach ($asset in $assets) {
        $name = [IO.Path]::GetFileName($asset)
        if ($state.Assets.$name -ne (Get-FileHash -LiteralPath $asset -Algorithm SHA256).Hash) {
            throw "Missing or changed release artifact: $name."
        }
    }

    Wait-AuraReleaseChecks $Gh $Repo $commit
    $draft = $null
    if ($Resume) {
        # A failed draft creation can leave either no draft or an incomplete draft.
        $savedPreference = $ErrorActionPreference
        $ErrorActionPreference = 'Continue'
        try {
            $view = & $Gh release view $Tag --repo $Repo --json isDraft,tagName,assets 2>$null
            if ($LASTEXITCODE -eq 0) { $draft = ($view -join [Environment]::NewLine) | ConvertFrom-Json -ErrorAction Stop }
        }
        finally { $ErrorActionPreference = $savedPreference }
    }
    if ($null -eq $draft) {
        & $Gh release create $Tag --repo $Repo --verify-tag --title $Tag --notes $state.Notes --draft
        if ($LASTEXITCODE -ne 0) { throw "Failed to create a draft for $Tag." }
    } elseif ($draft.isDraft -ne $true -or $draft.tagName -ne $Tag) {
        throw 'The target release already exists and is not the expected draft.'
    }
    $existing = @($draft.assets | Where-Object { $_ } | ForEach-Object { $_.name })
    if (@($existing | Where-Object { $_ -notin $names }).Count) { throw 'Unexpected draft assets.' }
    $missing = @($assets | Where-Object { [IO.Path]::GetFileName($_) -notin $existing })
    if ($missing.Count) {
        & $Gh release upload $Tag --repo $Repo @missing
        if ($LASTEXITCODE -ne 0) { throw 'Asset upload failed. Release remains a draft.' }
    }
    $download = Join-Path (Split-Path -Parent $StatePath) ('download-' + [Guid]::NewGuid().ToString('N'))
    $null = [IO.Directory]::CreateDirectory($download)
    foreach ($name in $names) {
        & $Gh release download $Tag --repo $Repo --pattern $name --dir $download
        if ($LASTEXITCODE -ne 0) { throw "Failed to download $name. Release remains a draft." }
        $file = Join-Path $download $name
        if ($state.Assets.$name -ne (Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash) {
            throw "Changed remote file $name. Release remains a draft."
        }
    }
    Assert-AuraPublishedTag $Root $Tag $commit
    Wait-AuraReleaseChecks $Gh $Repo $commit
    & $Gh release edit $Tag --repo $Repo --draft=false
    if ($LASTEXITCODE -ne 0) { throw "Failed to publish $Tag." }
}
