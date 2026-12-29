$ErrorActionPreference = 'Stop'
$project = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..'))
foreach ($file in 'release.ps1', 'packaging\release_checks.ps1') {
    $tokens = $errors = $null
    $null = [Management.Automation.Language.Parser]::ParseFile((Join-Path $project $file), [ref]$tokens, [ref]$errors)
    if ($errors) { throw "$file syntax errors: $errors" }
}
. (Join-Path $project 'packaging\release_checks.ps1')

# No real checkout, signing, network, CLI or installation. Fail on any unrecognised operation.
$script:checkout = Join-Path ([IO.Path]::GetTempPath()) ('Aura Release ' + [guid]::NewGuid().ToString('N'))
$null = [IO.Directory]::CreateDirectory($script:checkout)
$script:foreign = [IO.Directory]::CreateDirectory((Join-Path $script:checkout 'other checkout')).FullName
$script:target = 'Example/Fixture'
$script:remoteUrl = "git@github.com:$script:target.git"
$script:sha = '2' * 40
$script:remoteSha = $script:sha
$script:ciSha = $script:sha
$script:ci = 'success'
$script:ciStatus = 'completed'
$script:failFinalCheck = $false
$script:publishes = $script:creates = $script:uploads = 0
$script:draft = $false
$script:badDownload = $false
$script:skipUpload = $false
$script:tagName = 'v3.2.1'
$script:installer = Join-Path $script:checkout 'FixtureSetup.exe'
$script:recordPath = Join-Path $script:checkout 'release.json'
function git {
    $global:LASTEXITCODE = 0
    if ($args[0] -ne '-C' -or $args[1] -ne $script:checkout) { throw 'Git used the caller checkout' }
    switch ($args[2]) {
        'remote' { return $script:remoteUrl }
        'rev-parse' { return $script:sha }
        'status' { return }
        'ls-remote' { return "$script:remoteSha refs/tags/$script:tagName" }
        default { throw "Forbidden Git operation: $args" }
    }
}
function Invoke-FakeGithubCli {
    $global:LASTEXITCODE = 0
    if ($args -notcontains '--repo' -or $args[[array]::IndexOf($args, '--repo') + 1] -ne $script:target) {
        throw 'Missing or wrong explicit repository'
    }
    switch ($args[1]) {
        'list' {
            $required = @{ '--commit' = $script:sha; '--workflow' = 'ci.yml'; '--branch' = 'main'; '--event' = 'push'; '--limit' = '1' }
            foreach ($key in $required.Keys) {
                $position = [array]::IndexOf($args, $key)
                if ($position -lt 0 -or $args[$position + 1] -ne $required[$key]) {
                    throw "CI query is missing the exact '$key' constraint"
                }
            }
            return '[{"headSha":"' + $script:ciSha + '","status":"' + $script:ciStatus + '","conclusion":"' + $script:ci + '"}]'
        }
        'create' {
            if ($args -notcontains '--draft' -or $args -notcontains '--verify-tag') { throw 'Unsafe release creation' }
            $script:creates++
        }
        'view' {
            if (!$script:draft) { $global:LASTEXITCODE = 1; return }
            return '{"tagName":"v3.2.1","isDraft":true,"assets":[{"name":"FixtureSetup.exe"}]}'
        }
        'upload' {
            if ($script:skipUpload) { $global:LASTEXITCODE = 1; return }
            if ($script:draft -and $args -contains $script:installer) { throw 'Re-uploaded an existing asset' }
            $script:uploads++
        }
        'download' {
            $name = $args[[array]::IndexOf($args, '--pattern') + 1]
            $folder = $args[[array]::IndexOf($args, '--dir') + 1]
            $destination = Join-Path $folder $name
            Copy-Item -LiteralPath (Join-Path $script:checkout $name) -Destination $destination
            if ($script:badDownload) { [IO.File]::AppendAllText($destination, 'changed') }
            if ($script:failFinalCheck) { $script:ci = 'failure' }
        }
        'edit' { $script:publishes++ }
        default { throw "Forbidden GitHub operation: $args" }
    }
}
function Invoke-ReleaseFixture([switch]$Resume) {
    Publish-AuraRelease 'Invoke-FakeGithubCli' $script:checkout $script:target $script:tagName $script:installer $script:recordPath -Resume:$Resume
}
function Assert-ReleaseBlocked([string]$Expected) {
    $previous = $script:publishes
    try { Invoke-ReleaseFixture -Resume; throw 'Release was not blocked' }
    catch { if ($_.Exception.Message -notmatch $Expected) { throw } }
    if ($script:publishes -ne $previous) { throw 'Unexpected publication' }
}
if ((Get-Command git).CommandType -ne 'Function') { throw 'Git stub missing' }
Push-Location -LiteralPath $script:foreign
try {
    $files = @($script:installer, "$script:installer.sha256", "$script:installer.sig", "$script:installer.sig2")
    foreach ($file in $files) { [IO.File]::WriteAllText($file, 'fixture') }
    Save-AuraReleaseState $script:recordPath $script:checkout $script:target $script:tagName $files 'notes'
    foreach ($result in 'failure', 'timed_out', 'cancelled', 'skipped', 'neutral') {
        $script:ci = $result
        Assert-ReleaseBlocked "finished with $result"
    }
    $script:ci = 'success'
    foreach ($status in 'queued', 'in_progress') {
        $script:ciStatus = $status
        try {
            Wait-AuraReleaseChecks 'Invoke-FakeGithubCli' $script:target $script:sha -TimeoutSeconds 0
            throw 'An unfinished CI run was accepted'
        }
        catch { if ($_.Exception.Message -notmatch 'Timed out waiting for CI') { throw } }
    }
    $script:ciStatus = 'completed'
    $script:ciSha = '3' * 40
    Assert-ReleaseBlocked 'different commit'
    $script:ciSha = $script:sha
    $script:remoteSha = '4' * 40
    Assert-ReleaseBlocked 'remote tag'
    $script:remoteSha = $script:sha
    $script:remoteUrl = 'https://github.com/Other/Project.git'
    Assert-ReleaseBlocked 'single origin'
    $script:remoteUrl = "https://github.com/$script:target.git"
    [IO.File]::WriteAllText($script:installer, 'changed')
    Assert-ReleaseBlocked 'changed release artifact'
    [IO.File]::WriteAllText($script:installer, 'fixture')
    if ($script:creates) { throw 'Created draft before preflight checks' }
    $script:skipUpload = $true
    Assert-ReleaseBlocked 'upload failed'
    $script:skipUpload = $false
    $script:draft = $true
    $script:badDownload = $true
    Assert-ReleaseBlocked 'Changed remote file'
    $script:badDownload = $false
    $script:failFinalCheck = $true
    Assert-ReleaseBlocked 'finished with failure'
    $script:failFinalCheck = $false
    $script:ci = 'success'
    Invoke-ReleaseFixture -Resume
    if ($script:publishes -ne 1 -or $script:creates -ne 1 -or $script:uploads -ne 3) {
        throw 'Draft was lost or published twice'
    }
    Write-Host 'PASS: remote, commit, CI, local artifacts, failed upload, draft resume, remote artifacts'
} finally {
    Pop-Location
    $resolved = (Resolve-Path -LiteralPath $script:checkout).Path
    if ($resolved -eq $script:checkout -and (Split-Path -Leaf $resolved) -match '^Aura Release [0-9a-f]{32}$') {
        Remove-Item -LiteralPath $resolved -Recurse -Force
    }
}
