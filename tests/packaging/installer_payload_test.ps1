$ErrorActionPreference = 'Stop'
$project = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..'))
$setup = Join-Path $project 'src\InstantReplaySetup\InstantReplaySetup.csproj'
$version = ([xml][IO.File]::ReadAllText((Join-Path $project 'src\Aura\Aura.csproj'))).Project.PropertyGroup.AssemblyVersion
$temp = [IO.Path]::GetFullPath([IO.Path]::GetTempPath())
$name = 'Aura Payload ' + [guid]::NewGuid().ToString('N')
$sandbox = [IO.Directory]::CreateDirectory((Join-Path $temp $name)).FullName
$archive = Join-Path $sandbox 'payload.zip'
$options = @('-nologo', '-v:q', '-p:Configuration=Release', '-p:NuGetAudit=false',
             "-p:ArtifactsPath=$sandbox\artifacts", "-p:PayloadArchive=$archive")
Add-Type -AssemblyName System.IO.Compression.FileSystem

function New-TestPayload([string]$assemblyVersion, [string]$content) {
    # No app or hook binaries are required. The fixture contains one inert managed
    # assembly for the PE version check and small text placeholders for other files.
    $files = [IO.Directory]::CreateDirectory((Join-Path $sandbox 'files')).FullName
    $stub = Join-Path $sandbox 'Aura.csproj'
    [IO.File]::WriteAllText($stub, @"
<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework>
<EnableDefaultItems>false</EnableDefaultItems><AssemblyVersion>$assemblyVersion</AssemblyVersion>
</PropertyGroup></Project>
"@)
    dotnet build $stub -nologo -c Release -v:q -p:NuGetAudit=false
    if ($LASTEXITCODE) { throw 'Fixture build failed' }
    Copy-Item -LiteralPath (Join-Path $sandbox 'bin\Release\net10.0\Aura.dll') -Destination $files -Force
    foreach ($file in 'Aura.exe', 'Aura.runtimeconfig.json', 'Aura.deps.json', 'Aura.PluginSdk.dll',
        'Microsoft.CodeAnalysis.dll', 'Microsoft.CodeAnalysis.CSharp.dll', 'PluginTemplate/Keyframe.cs',
        'PluginTemplate/Api.cs', 'PluginTemplate/Plugin.cs', 'PluginTemplate/ClipLog.csproj',
        'Aura.Media64.dll', 'Aura.EncoderHost.exe', 'AuraUninstall.exe', 'Aura.Identity.msix',
        'Aura.GameCaptureHook64.dll', 'libvlc/win-x64/libvlc.dll', 'libvlc/win-x64/libvlccore.dll',
        'libvlc/win-x64/plugins/codec/libavcodec_plugin.dll', 'libvlc/win-x64/plugins/demux/libmp4_plugin.dll',
        'libvlc/win-x64/plugins/mux/libmux_mp4_plugin.dll') {
        $path = Join-Path $files $file
        $null = [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($path))
        [IO.File]::WriteAllText($path, $content)
    }
    $hash = (Get-FileHash -LiteralPath (Join-Path $files 'Aura.GameCaptureHook64.dll') -Algorithm SHA256).Hash
    [IO.File]::WriteAllText((Join-Path $files 'Aura.GameCaptureHook64.sha256'), $hash)
    [IO.File]::Delete($archive)
    [IO.Compression.ZipFile]::CreateFromDirectory($files, $archive)
}

function Test-PayloadGate([bool]$rebuild, [bool]$success, [string]$expected) {
    if ($rebuild) {
        dotnet build $setup @options
        if ($LASTEXITCODE) { throw 'UI-only setup build failed' }
    }
    # Invoke only the precondition used by publish. No setup exe, publication,
    # UAC, registration, installation or launch of the actual app.
    # Negative cases are intentional; check the exit code and report ourselves.
    $PSNativeCommandUseErrorActionPreference = $false
    $output = dotnet msbuild $setup @options -t:PrepareForPublish 2>&1 | Out-String
    if ($success -ne ($LASTEXITCODE -eq 0)) { throw "Unexpected gate result ($LASTEXITCODE): $output" }
    if (-not (Test-Path -LiteralPath $archive)) {
        if ($output -notmatch 'build_setup\.ps1') { throw "Missing payload not diagnosed: $output" }
        return
    }
    $report = @(Get-ChildItem (Join-Path $sandbox 'artifacts') -Filter 'verify-payload.json' -Recurse)
    if ($report.Count -ne 1) { throw "No unique verification report: $output" }
    $json = [IO.File]::ReadAllText($report[0].FullName) | ConvertFrom-Json
    if ($success) {
        if ($json.Version -ne $version -or !$json.Files.'Aura.dll') { throw 'Invalid payload accepted' }
    } elseif (!$json.Error -or !$json.Error.Contains($expected)) {
        throw "Unexpected verification error: $($json.Error) $output"
    }
    [IO.File]::Delete($report[0].FullName)
}

try {
    Test-PayloadGate $true $false 'missing'
    New-TestPayload '1.0.0.0' 'old'
    Test-PayloadGate $true $false '1.0.0.0'
    New-TestPayload $version 'current'
    Test-PayloadGate $true $true ''
    New-TestPayload $version 'same version, different bytes'
    Test-PayloadGate $false $false 'payload.zip'
    Test-PayloadGate $true $true ''
    Write-Host 'PASS: layout-only build, missing archive, stale version, matching archive, stale no-build binary and recovery'
} finally {
    if ([IO.Path]::GetFullPath((Join-Path $temp $name)) -ne $sandbox) { throw 'Unexpected test directory' }
    Remove-Item -LiteralPath $sandbox -Recurse -Force
}
