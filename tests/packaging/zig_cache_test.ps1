$ErrorActionPreference = 'Stop'
$project = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..'))
. (Join-Path $project 'packaging\zig_cache.ps1')
Add-Type -AssemblyName System.IO.Compression.FileSystem
$temp = [IO.Path]::GetFullPath([IO.Path]::GetTempPath())
$testName = 'Aura Zig ' + [guid]::NewGuid().ToString('N')
$sandbox = [IO.Directory]::CreateDirectory((Join-Path $temp $testName)).FullName
$tools = Join-Path $sandbox '.tools'
$packageName = 'zig-x86_64-windows-0.16.0'
$fixture = Join-Path $sandbox 'fixture.zip'
$source = Join-Path $sandbox "source\$packageName"
$cache = Join-Path $tools "zig-0.16.0\$packageName"
$cachedZip = Join-Path $tools "downloads\$packageName.zip"
$script:downloadsCount = 0

function Confirm-ZigFailure([scriptblock]$Action, [string]$Expected) {
    try { $null = & $Action }
    catch {
        if (!$_.Exception.Message.Contains($Expected)) { throw }
        return
    }
    throw "Cache should have failed with $Expected"
}

try {
    $null = [IO.Directory]::CreateDirectory((Join-Path $source 'lib\std'))
    foreach ($file in 'zig.exe', 'lib\std\std.zig', 'lib\std\math.zig') {
        [IO.File]::WriteAllText((Join-Path $source $file), "fake-$file")
    }
    [IO.Compression.ZipFile]::CreateFromDirectory((Join-Path $sandbox 'source'), $fixture)
    $params = @{ ToolsRoot = $tools; Version = '0.16.0'; ExpectedSha256 = (Get-AuraZigHash $fixture)
                 LayoutSha256 = (Get-AuraZigLayoutHash $source) }
    $fetch = {
        param($Destination)
        if ($Destination -eq $cachedZip) { throw 'Download touched the live archive' }
        $script:downloadsCount++
        [IO.File]::Copy($fixture, $Destination)
    }

    $null = [IO.Directory]::CreateDirectory($cache)
    $null = [IO.Directory]::CreateDirectory((Join-Path $tools 'downloads'))
    [IO.File]::WriteAllText($cachedZip, 'truncated')
    [IO.File]::WriteAllText((Join-Path $cache 'zig.exe'), 'partial')
    Confirm-ZigFailure { Get-AuraZigCache @params -Fetch {
        param($Destination)
        [IO.File]::WriteAllText($Destination, 'partial download')
        throw 'offline'
    }} 'offline'
    Confirm-ZigFailure { Get-AuraZigCache @params -Fetch {
        param($Destination)
        [IO.File]::WriteAllText($Destination, 'wrong binary')
    }} 'SHA-256'
    if ([IO.File]::ReadAllText($cachedZip) -ne 'truncated') { throw 'Failed download replaced archive' }
    $executable = Get-AuraZigCache @params -Fetch $fetch
    if ($executable -is [array] -or $executable -ne (Join-Path $cache 'zig.exe') -or
        [IO.File]::ReadAllText($executable) -ne 'fake-zig.exe') { throw 'Invalid result or stale executable' }
    $library = Join-Path $cache 'lib\std\math.zig'
    foreach ($case in 'deleted', 'truncated', 'renamed') {
        switch ($case) {
            deleted { [IO.File]::Delete($library) }
            truncated { [IO.File]::WriteAllText($library, 'x') }
            default { [IO.File]::Move($library, "$library.old") }
        }
        $null = Get-AuraZigCache @params -Fetch $fetch
        if ([IO.File]::ReadAllText($library) -ne 'fake-lib\std\math.zig') { throw "No repair: $case" }
    }
    [IO.File]::Delete($cachedZip)
    $null = Get-AuraZigCache @params -Fetch { throw 'Unnecessary download' }
    if ($script:downloadsCount -ne 1) { throw 'Unexpected network request' }

    # A pinned but incomplete fixture must never replace the previous destination.
    [IO.File]::Delete($library)
    [IO.File]::Delete($fixture)
    [IO.File]::Delete((Join-Path $source 'lib\std\std.zig'))
    [IO.Compression.ZipFile]::CreateFromDirectory((Join-Path $sandbox 'source'), $fixture)
    $params.ExpectedSha256 = Get-AuraZigHash $fixture
    Confirm-ZigFailure { Get-AuraZigCache @params -Fetch $fetch } 'Incomplete Zig'
    if (![IO.File]::Exists((Join-Path $cache 'lib\std\std.zig'))) { throw 'Previous cache lost' }
    $garbage = Get-ChildItem -LiteralPath $tools -Recurse -Force | Where-Object Name -Match '\.(partial|extract|old)-'
    if ($garbage) { throw "Leaked partial artifacts: $garbage" }
    Write-Host 'PASS: offline, bad hash, interrupted download and extraction, cache repair, rollback and warm reuse'
} finally {
    if ([IO.Path]::GetFullPath((Join-Path $temp $testName)) -ne $sandbox) { throw 'Unexpected test directory' }
    Remove-Item -LiteralPath $sandbox -Recurse -Force
}
