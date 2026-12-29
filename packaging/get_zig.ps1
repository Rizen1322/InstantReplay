param()

$ErrorActionPreference = "Stop"
$repoRoot = Split-Path -Parent $PSScriptRoot
$toolsRoot = Join-Path $repoRoot ".tools"
. (Join-Path $PSScriptRoot 'zig_cache.ps1')
$expectedSha256 = "68659eb5f1e4eb1437a722f1dd889c5a322c9954607f5edcf337bc3684a75a7e"
# 19 546 имён и размеров из этого же проверенного архива. Проверка не требует
# сети на машинах, где уже распакован весь Zig, а исходного zip больше нет.
$layoutSha256 = "8ecd6f43e7f3229458effdb6d72a3f29bec87a57909b5a0302da8c603dd80e3f"
$downloadUrl = "https://ziglang.org/download/0.16.0/zig-x86_64-windows-0.16.0.zip"

$zigExe = Get-AuraZigCache -ToolsRoot $toolsRoot -Version '0.16.0' -ExpectedSha256 $expectedSha256 -LayoutSha256 $layoutSha256 -Fetch {
    param($path, $cacheArchive)
    Write-Host "Загрузка закреплённого Zig 0.16.0 (тайм-аут 600 с)..."
    $ProgressPreference = 'SilentlyContinue'
    try { Invoke-WebRequest -UseBasicParsing -Uri $downloadUrl -OutFile $path -TimeoutSec 600 }
    catch {
        throw "Не удалось получить Zig 0.16.0. Повторите сборку или положите полный архив в $cacheArchive. $($_.Exception.Message)"
    }
}

$prevEap = $ErrorActionPreference
$ErrorActionPreference = "Continue"
try { & icacls $zigExe /setintegritylevel Medium *> $null } finally { $ErrorActionPreference = $prevEap; $global:LASTEXITCODE = 0 }
Write-Output $zigExe
# Явный код выхода: вызывающие скрипты проверяют $LASTEXITCODE, а без exit он
# остаётся пустым, и свежескачанный Zig считался бы неудачей.
exit 0
