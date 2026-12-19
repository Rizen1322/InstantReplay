# Run inside a Windows checkout of the pinned source. No release/identity/signing scripts.
$ErrorActionPreference = 'Stop'
$source = 'd929c0075db2309cb43d82af5ac445db94110479'
$base = Resolve-Path "$PSScriptRoot\..\.."
Set-Location $base
if ((git rev-parse HEAD) -ne $source) { throw 'Unexpected source revision' }
git diff --exit-code HEAD -- src tools third_party build_setup.ps1 packaging
if ($LASTEXITCODE) { throw 'Unexpected changes in the application checkout' }

# Use the exact hook/protocol checks, native media, self-contained publish,
# runtime pruning and size checks from stages 1–4. No production setup steps.
$recipe = Get-Content .\build_setup.ps1 -Raw
$stop = $recipe.IndexOf('Write-Host "== 5/9 ', [StringComparison]::Ordinal)
if ($stop -lt 0) { throw 'Unsupported recipe' }
$recipe.Substring(0,$stop) | Set-Content -LiteralPath .\test-publish.ps1 -Encoding utf8BOM
& .\test-publish.ps1
if ($LASTEXITCODE) { throw 'Publish failed' }

$dist = Join-Path $base dist
$app = Join-Path $dist app_publish
$hostDir = Join-Path $dist test_host
$setupDir = Join-Path $dist test_setup
$original = @{}
Get-ChildItem $app -Recurse -File | ForEach-Object {
    $name = [IO.Path]::GetRelativePath($app,$_.FullName)
    if ($name -notin @('Aura.exe','Aura.runtimeconfig.json','Aura.deps.json')) {
        $original[$name] = (Get-FileHash -LiteralPath $_.FullName).Hash
    }
}
if ((Get-FileHash "$app\Aura.GameCaptureHook64.dll").Hash -ne ((Get-Content "$app\Aura.GameCaptureHook64.sha256" -Raw) -split '\s+')[0]) {
    throw 'Invalid native hook hash'
}
if ((Get-FileHash "$app\ffmpeg.exe").Hash -ne 'B145404C349D50BC4336B85D694E064D25B5635B3C32D10DDBD8941D0A427D60') { throw 'Unexpected FFmpeg' }
if (([Reflection.AssemblyName]::GetAssemblyName("$app\Aura.dll").Version).ToString() -ne '3.0.5.0') { throw 'Unexpected application version' }

# Replace only the apphost, preserving the unmodified release assembly and all
# of its self-contained runtime dependencies. No unguarded Aura.exe is shipped.
dotnet build "$PSScriptRoot\Host\AuraTest.csproj" -c Release -r win-x64 -p:Payload="$app" -o $hostDir --nologo
if ($LASTEXITCODE) { throw 'Host build failed' }
Copy-Item "$hostDir\AuraTest.exe","$hostDir\AuraTest.dll" $app
Move-Item "$app\Aura.runtimeconfig.json" "$app\AuraTest.runtimeconfig.json"
$deps = Get-Content "$app\Aura.deps.json" -Raw | ConvertFrom-Json -AsHashtable
$launcher = Get-Content "$hostDir\AuraTest.deps.json" -Raw | ConvertFrom-Json -AsHashtable
$key = 'AuraTest/3.0.5-test.d929c007'
$rid = $deps.runtimeTarget.name
if (!$deps.targets[$rid]['Aura/3.0.5'] -or !$launcher.targets[$rid][$key]) { throw 'Unexpected .NET graph' }
$deps.libraries[$key] = $launcher.libraries[$key]
$deps.targets[$rid][$key] = @{ dependencies = @{ Aura = '3.0.5' }; runtime = @{ 'AuraTest.dll' = @{} } }
$deps | ConvertTo-Json -Depth 100 -Compress | Set-Content "$app\AuraTest.deps.json" -Encoding utf8NoBOM
Remove-Item -LiteralPath "$app\Aura.exe","$app\Aura.deps.json"
Set-Content -Path "$app\source-commit.txt" -Value $source -Encoding utf8NoBOM

$payload = Join-Path $dist 'test-payload.zip'
[IO.Compression.ZipFile]::CreateFromDirectory($app, $payload, [IO.Compression.CompressionLevel]::Optimal, $false)
dotnet publish "$PSScriptRoot\Installer\AuraTestSetup.csproj" -c Release -r win-x64 --self-contained true -o $setupDir --nologo
if ($LASTEXITCODE) { throw 'Setup publish failed' }
$exe = Join-Path $dist 'Aura-Test-d929c007-win-x64-Setup.exe'
Copy-Item "$setupDir\AuraTestSetup.exe" $exe
$verify = Join-Path $dist 'payload-report.json'
$process = Start-Process $exe -ArgumentList ('--verify-payload 3.0.5.0 "' + $verify + '"') -PassThru
if (!$process.WaitForExit(120000) -or $process.ExitCode -ne 0) { throw 'Embedded payload validation failed' }
$report = Get-Content $verify -Raw | ConvertFrom-Json -AsHashtable
if ($report.Files.Count -ne (Get-ChildItem $app -File -Recurse).Count) { throw 'File count mismatch' }
foreach ($file in $original.Keys) {
    if ($original[$file] -ne $report.Files[$file.Replace('\','/')]) { throw "Original payload changed: $file" }
}
if ($report.Files.Count -ne ($original.Count + 5)) { throw 'Unexpected additional files' }
$signature = (Get-AuthenticodeSignature $exe).Status
if ($signature -ne 'NotSigned') { throw "Unexpected signer status $signature" }
function Confirm-X64([string] $FileName) {
    $binary = [IO.BinaryReader]::new([IO.File]::OpenRead($FileName))
    try {
        $binary.BaseStream.Position = 0x3c
        $binary.BaseStream.Position = $binary.ReadInt32()
        if ($binary.ReadInt32() -ne 0x4550 -or $binary.ReadUInt16() -ne 0x8664) { throw "Not x64: $FileName" }
    } finally { $binary.Dispose() }
}
Confirm-X64 $exe
foreach ($f in 'AuraTest.exe','Aura.Media64.dll','Aura.EncoderHost.exe','Aura.GameCaptureHook64.dll','ffmpeg.exe') {
    Confirm-X64 "$app\$f"
}
git diff --exit-code HEAD -- src tools third_party build_setup.ps1 packaging
if ($LASTEXITCODE) { throw 'Source checkout was changed by packaging' }
Write-Host "PASS stock=$($original.Count) total=$($report.Files.Count) bytes=$($report.TotalBytes) version=$($report.Version) source=$source"
Write-Host "PASS Aura.dll=$($report.Files['Aura.dll']) Aura.Media64.dll=$($report.Files['Aura.Media64.dll'])"
Write-Host "PASS installer SHA256=$((Get-FileHash $exe).Hash) bytes=$((Get-Item $exe).Length) x64 Authenticode=$signature"
