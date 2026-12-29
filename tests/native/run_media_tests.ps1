[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$zig = & (Join-Path $root 'packaging\get_zig.ps1')
if ($LASTEXITCODE -ne 0 -or !(Test-Path -LiteralPath $zig -PathType Leaf)) {
    throw 'Could not prepare Zig for native media tests.'
}

# Each executable calls the production C routines with synthetic inputs.
# No GPU, display, microphone, injected hook or installed driver is needed.
$output = [IO.Directory]::CreateDirectory((Join-Path $root 'artifacts\native-tests')).FullName
$cases = [ordered]@{
    NvencInputLifecycle    = @()
    NvencRateAndTrace      = @()
    NvencHostTransfer      = @('-DUNICODE', '-D_UNICODE', '-luser32', '-lshell32', '-ld3d11', '-ldxgi')
    OpenGlFramePublication = @('-lopengl32', '-luser32')
}
foreach ($test in $cases.Keys) {
    $source = Join-Path $PSScriptRoot "$test\main.c"
    $binary = Join-Path $output "$test.exe"
    $options = $cases[$test]
    & $zig cc $source -I (Join-Path $root 'third_party\nvenc') @options -o $binary
    if ($LASTEXITCODE -ne 0) { throw "$test compilation failed ($LASTEXITCODE)" }
    & $binary
    if ($LASTEXITCODE -ne 0) { throw "$test failed ($LASTEXITCODE)" }
}
