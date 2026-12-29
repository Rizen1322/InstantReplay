# Выпуск новой версии Aura одной командой:
#   .\release.ps1                  — патч (1.1.0 → 1.1.1)
#   .\release.ps1 -Bump minor      — 1.1.0 → 1.2.0
#   .\release.ps1 -Bump major      — 1.1.0 → 2.0.0
#   .\release.ps1 -Notes "текст"   — описание релиза
#   .\release.ps1 -DryRun          — показать план, ничего не менять
#   .\release.ps1 -ResumeTag v3.2.1 — продолжить проверку и публикацию уже отправленного тега
#
# Делает всё: поднимает версию в csproj, собирает установщик, коммитит, ставит тег,
# пушит и создаёт GitHub-релиз с приложенным InstantReplaySetup.exe.
#
# ПОЧЕМУ ФАЙЛ РЕЛИЗА ВСЁ ЕЩЁ InstantReplaySetup.exe: установленные версии 1.0.x
# скачивают из релиза первый подходящий asset и запускают его с ключом /update.
# Они выпущены под именем Instant Replay и ищут именно этот файл — переименуем,
# и старые копии останутся без обновлений навсегда. Внутри уже Aura: установщик
# ставит Aura.exe, переносит настройки и убирает следы прежней версии.
[CmdletBinding()]
param(
    [ValidateSet('patch', 'minor', 'major')]
    [string]$Bump = 'patch',
    [string]$Notes = '',
    # Закрытый ключ подписи релиза. По умолчанию ищется release-key.pem в корне
    # (он в .gitignore) или путь из $env:AURA_RELEASE_KEY.
    [string]$SignKey = '',
    [ValidatePattern('^v\d+\.\d+\.\d+$')]
    [string]$ResumeTag,
    [switch]$DryRun
)

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$repo = 'Rizen1322/InstantReplay'
. (Join-Path $root 'packaging\release_checks.ps1')
$csproj = Join-Path $root 'src\Aura\Aura.csproj'
$setupExe = Join-Path $root 'dist\InstantReplaySetup.exe'
$appExe = Join-Path $root 'dist\app_publish\Aura.exe'

function Step($text) { Write-Host "`n== $text ==" -ForegroundColor Cyan }

# Версия в csproj поднята, но ещё не закоммичена. Любой провал до коммита обязан
# вернуть файл в прежнее состояние: иначе после неудачной сборки рабочее дерево
# остаётся с поднятой версией, следующий запуск релиза видит «грязный» git и
# отказывается работать, а номер версии уже потрачен.
$script:versionPendingRestore = $false

function Fail($text) {
    if ($script:versionPendingRestore) {
        try {
            [IO.File]::WriteAllText($csproj, $script:originalCsproj, $utf8)
            Write-Host "   Версия в Aura.csproj возвращена к $current" -ForegroundColor Yellow
        }
        catch { Write-Host "   Не удалось вернуть версию в Aura.csproj: $($_.Exception.Message)" -ForegroundColor Red }
        $script:versionPendingRestore = $false
    }
    Write-Host "ОШИБКА: $text" -ForegroundColor Red
    exit 1
}

# ---------- gh CLI ----------
# В PATH он есть не всегда (например, сразу после установки), поэтому ищем и по
# стандартным путям — иначе скрипт падал бы на последнем шаге, уже создав тег.
function Find-Gh {
    $cmd = Get-Command gh -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }
    foreach ($p in @(
            "$env:ProgramFiles\GitHub CLI\gh.exe",
            "${env:ProgramFiles(x86)}\GitHub CLI\gh.exe",
            "$env:LOCALAPPDATA\Programs\GitHub CLI\gh.exe")) {
        if (Test-Path $p) { return $p }
    }
    return $null
}
$gh = Find-Gh
if (-not $gh) { Fail "GitHub CLI не найден. Установи: winget install GitHub.cli" }

# ---------- openssl ----------
# Им подписывается установщик. Приезжает вместе с Git for Windows, а git у релиза
# и так в зависимостях. Windows PowerShell 5.1 сам с ключами PKCS#8 работать не умеет
# (ImportPkcs8PrivateKey появился только в .NET Core), поэтому внешний инструмент.
function Find-OpenSsl {
    $cmd = Get-Command openssl -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }
    foreach ($p in @(
            "$env:ProgramFiles\Git\usr\bin\openssl.exe",
            "${env:ProgramFiles(x86)}\Git\usr\bin\openssl.exe",
            "$env:ProgramFiles\Git\mingw64\bin\openssl.exe",
            "$env:LOCALAPPDATA\Programs\Git\usr\bin\openssl.exe")) {
        if (Test-Path $p) { return $p }
    }
    return $null
}

# ---------- Текущая версия ----------
# Читаем/пишем строго UTF-8: Get-Content/Set-Content в Windows PowerShell 5.1
# работают в ANSI и превращают кириллицу в комментариях csproj в мусор.
$utf8 = [Text.UTF8Encoding]::new($false)
$content = [IO.File]::ReadAllText($csproj, $utf8)
# Исходный текст — для отката, если сборка после подъёма версии не удастся.
$script:originalCsproj = $content
if ($content -notmatch '<Version>([\d]+)\.([\d]+)\.([\d]+)</Version>') {
    Fail "Не удалось прочитать <Version> из $csproj"
}
$major = [int]$Matches[1]; $minor = [int]$Matches[2]; $patch = [int]$Matches[3]
$current = "$major.$minor.$patch"

function Complete-AuraRelease([string]$ReleaseTag, [switch]$Resume) {
    $record = Join-Path $root "artifacts\release-verification\$ReleaseTag\release.json"
    try {
        Step "6/6 Проверка CI и публикация $ReleaseTag"
        Publish-AuraRelease $gh $root $repo $ReleaseTag $setupExe $record -Resume:$Resume
    } catch {
        Fail "$($_.Exception.Message) Для продолжения после устранения ошибки: .\release.ps1 -ResumeTag $ReleaseTag"
    }
    Write-Host "Готово: https://github.com/$repo/releases/tag/$ReleaseTag" -ForegroundColor Green
}

if ($ResumeTag) {
    if ($ResumeTag -cne "v$current") { Fail "Тег $ResumeTag не соответствует версии $current" }
    if ($PSBoundParameters.ContainsKey('Bump') -or $Notes -or $SignKey) {
        Fail "При продолжении используются артефакты и описание исходного релиза."
    }
    if ($DryRun) { Write-Host "Продолжение $ResumeTag без пересборки. DryRun — ничего не изменено."; exit 0 }
    Complete-AuraRelease $ResumeTag -Resume
    exit 0
}

switch ($Bump) {
    'major' { $major++; $minor = 0; $patch = 0 }
    'minor' { $minor++; $patch = 0 }
    'patch' { $patch++ }
}
$new = "$major.$minor.$patch"
# Первые три числа обязаны совпадать с тегом, иначе обновление предлагается по кругу
$assembly = "$new.0"
$tag = "v$new"

Write-Host "Версия: $current -> $new  (тег $tag)" -ForegroundColor Green
if ($DryRun) { Write-Host "DryRun — ничего не изменено."; exit 0 }

# ---------- Проверки до изменений ----------
Step "1/6 Проверки"
Push-Location $root
try {
    try { Assert-AuraRemote $root $repo }
    catch { Fail $_.Exception.Message }
    if ((Get-AuraGitResult $root @('branch', '--show-current')) -ne 'main') {
        Fail "Сборка релиза выполняется из ветки main, для которой настроен CI."
    }

    if (git status --porcelain) { Fail "Перед релизом закоммитьте изменения: скрипт публикует только подготовленное дерево." }
    $existing = git tag --list $tag
    if ($existing) { Fail "Тег $tag уже существует. Укажи другой -Bump или удали тег." }

    # Запущенное из dist\app_publish приложение держит там файлы, и публикация не
    # сможет их перезаписать. Молча это приводит к установщику со СТАРОЙ версией.
    # Проверяем сами файлы, а не имя процесса: установленная Aura (она работает с
    # правами администратора, и закрыть её отсюда нельзя) или копия из bin\ сборке
    # не мешают, а раньше из-за них релиз не запускался вовсе.
    $publishDir = Join-Path $root 'dist\app_publish'
    foreach ($file in @('Aura.exe', 'Aura.dll')) {
        $path = Join-Path $publishDir $file
        if (-not (Test-Path $path)) { continue }
        try { $stream = [IO.File]::Open($path, 'Open', 'ReadWrite', 'None'); $stream.Close() }
        catch { Fail "$path занят: закрой Aura, запущенную из dist\app_publish, иначе соберётся старая версия" }
    }
    Write-Host "   git в порядке, тег $tag свободен, файлы публикации свободны"

    # Ключ подписи проверяем ЗДЕСЬ, до единого изменения. Спохватиться после того,
    # как тег уже отправлен, — значит выложить релиз без подписи: установленные копии
    # такой релиз отклонят, а тег придётся удалять руками из двух мест.
    $verifier = Join-Path $root 'src\Aura\Core\System\UpdateVerification.cs'
    $keyAssignment = [regex]::Match([IO.File]::ReadAllText($verifier, $utf8),
                                '(?s)PublicKeyBase64\s*=\s*(.*?);').Groups[1].Value
    $publicKey = (@([regex]::Matches($keyAssignment, '"([A-Za-z0-9+/=]*)"') | ForEach-Object { $_.Groups[1].Value }) -join '')
    $signRelease = $publicKey.Length -gt 0

    if ($signRelease) {
        if (-not $SignKey) { $SignKey = $env:AURA_RELEASE_KEY }
        if (-not $SignKey) { $SignKey = Join-Path $root 'release-key.pem' }
        $signKey = $SignKey
        if (-not (Test-Path $signKey)) {
            Fail @"
Ключ подписи не найден: $signKey
В приложение вшит открытый ключ, значит релиз ОБЯЗАН быть подписан — иначе
установленные копии его отклонят.
Положи закрытый ключ рядом (он в .gitignore) или укажи путь: -SignKey / `$env:AURA_RELEASE_KEY.
Новый ключ заводится так: .\packaging\new_release_key.ps1
"@
        }
        $openssl = Find-OpenSsl
        if (-not $openssl) { Fail "openssl не найден (обычно приезжает с Git for Windows)" }
        Write-Host "   Ключ подписи на месте, openssl найден"
    }
    else {
        Write-Host "   ВНИМАНИЕ: ключ подписи не заведён, релиз уйдёт только с контрольной суммой" -ForegroundColor Yellow
    }
}
finally { Pop-Location; $ErrorActionPreference = 'Stop' }

# ---------- Версия в csproj ----------
Step "2/6 Обновление версии в csproj"
$content = $content `
    -replace '<AssemblyVersion>[\d\.]+</AssemblyVersion>', "<AssemblyVersion>$assembly</AssemblyVersion>" `
    -replace '<FileVersion>[\d\.]+</FileVersion>', "<FileVersion>$assembly</FileVersion>" `
    -replace '<Version>[\d\.]+</Version>', "<Version>$new</Version>"
[IO.File]::WriteAllText($csproj, $content, $utf8)
$script:versionPendingRestore = $true
Write-Host "   AssemblyVersion/FileVersion = $assembly, Version = $new"

# ---------- Сборка ----------
Step "3/6 Сборка установщика"
# try/catch: build_setup.ps1 работает с ErrorActionPreference=Stop и падает
# исключением. Без перехвата скрипт завершился бы мимо Fail, и поднятая версия
# осталась бы в csproj незакоммиченной.
try { & (Join-Path $root 'build_setup.ps1') }
catch { Fail "Сборка не удалась: $($_.Exception.Message)" }
if ($LASTEXITCODE -ne 0 -and $null -ne $LASTEXITCODE) { Fail "Сборка не удалась" }
if (-not (Test-Path $setupExe)) { Fail "Установщик не собрался: $setupExe" }

$hook = Join-Path $root 'dist\app_publish\Aura.GameCaptureHook64.dll'
$hookManifest = Join-Path $root 'dist\app_publish\Aura.GameCaptureHook64.sha256'
if (-not (Test-Path -LiteralPath $hook -PathType Leaf) -or
    -not (Test-Path -LiteralPath $hookManifest -PathType Leaf)) {
    Fail 'В release payload отсутствует Minecraft capture hook или его manifest'
}
$expectedHookHash = (([IO.File]::ReadAllText($hookManifest, $utf8) -split '\s+')[0]).ToLowerInvariant()
$actualHookHash = (Get-FileHash -LiteralPath $hook -Algorithm SHA256).Hash.ToLowerInvariant()
if ($expectedHookHash -ne $actualHookHash) {
    Fail "В release payload устаревший Minecraft capture hook: $actualHookHash != $expectedHookHash"
}

$built = (Get-Item $appExe).VersionInfo.FileVersion
if ($built -ne $assembly) { Fail "В собранном exe версия $built, ожидалась $assembly" }
Write-Host "   Проверено: в Aura.exe версия $built"

# На этой машине файлы, созданные в рабочей папке, получают низкую метку
# целостности. Установщик с такой меткой не может распаковать себя во временную
# папку и --verify-payload завершается ошибкой 0x800080A0. Метка Medium —
# обычная для установщика и не влияет на UAC.
$prevEap = $ErrorActionPreference
$ErrorActionPreference = "Continue"
try { & icacls $setupExe /setintegritylevel Medium *> $null } finally { $ErrorActionPreference = $prevEap; $global:LASTEXITCODE = 0 }

# Проверяем ресурс из ГОТОВОГО single-file установщика, не только папку publish.
$verificationDir = Join-Path $root "artifacts\release-verification\$tag"
New-Item -ItemType Directory -Path $verificationDir -Force | Out-Null
$payloadReport = Join-Path $verificationDir 'payload.json'
$check = Start-Process -FilePath $setupExe -ArgumentList @('--verify-payload', $assembly, ('"' + $payloadReport + '"')) `
    -WindowStyle Hidden -Wait -PassThru
if ($check.ExitCode -ne 0 -or -not (Test-Path -LiteralPath $payloadReport)) { Fail "Проверка встроенной поставки не прошла: $payloadReport" }
$packed = [IO.File]::ReadAllText($payloadReport, $utf8) | ConvertFrom-Json
$publishPrefix = [IO.Path]::GetFullPath($publishDir).TrimEnd('\') + '\'
$sourceFiles = @(Get-ChildItem -LiteralPath $publishDir -Recurse -File)
$packedNames = @($packed.Files.PSObject.Properties | ForEach-Object { $_.Name })
if ($sourceFiles.Count -ne $packedNames.Count) { Fail 'Состав embedded payload не совпал с publish' }
foreach ($file in $sourceFiles) {
    $name = $file.FullName.Substring($publishPrefix.Length).Replace('\', '/')
    $actual = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash
    if ($packed.Files.PSObject.Properties[$name].Value -ne $actual) { Fail "В установщике не тот файл: $name" }
}
Write-Host "   Embedded payload: версия $($packed.Version), $($sourceFiles.Count) файлов, все SHA-256 совпали"

# Подготовить все файлы до коммита и отправки тега.
if (-not $Notes) { $Notes = "Aura $new" }
try {

# Контрольная сумма едет отдельным файлом релиза: приложение сверяет с ней
# скачанный установщик ДО запуска (Core\System\UpdateVerification.cs). Раньше
# проверка была одна — «файл больше мегабайта», при том что установщик
# запускается с правами администратора.
#
# Старые версии (1.0.x, 1.1.x) этот файл просто не заметят: они берут из релиза
# первый asset с расширением .exe/.msi/.zip, а тут .sha256.
$shaFile = "$setupExe.sha256"
$sha = (Get-FileHash $setupExe -Algorithm SHA256).Hash.ToLower()
[IO.File]::WriteAllText($shaFile, "$sha *$([IO.Path]::GetFileName($setupExe))", $utf8)
Write-Host "   SHA-256: $sha"

$assets = @($setupExe, $shaFile)

# Подпись ключом проекта: единственный слой, который защищает от угона аккаунта
# GitHub. Слепок, выложенный злоумышленником, он же и подпишет — а вот подписать
# НАШИМ ключом не сможет: ключ на GitHub никогда не попадает.
if ($signRelease) {
    $publicDer = Join-Path $verificationDir 'public.der'
    $publicPem = Join-Path $verificationDir 'public.pem'
    [IO.File]::WriteAllBytes($publicDer, [Convert]::FromBase64String($publicKey))
    & $openssl pkey -pubin -inform DER -in $publicDer -out $publicPem
    if ($LASTEXITCODE -ne 0) { Fail 'Не разобран открытый ключ, вшитый в Aura' }
    $sigDer = "$setupExe.signature.der"
    & $openssl dgst -sha256 -sign $signKey -out $sigDer $setupExe
    if ($LASTEXITCODE -ne 0) { Fail "openssl не смог подписать установщик" }
    & $openssl dgst -sha256 -verify $publicPem -signature $sigDer $setupExe
    if ($LASTEXITCODE -ne 0) { Fail 'Подпись установщика не проверяется вшитым открытым ключом' }

    # В релиз кладём base64: файл остаётся текстовым и его видно глазами.
    # Кодировка строго без BOM — иначе приложению не разобрать base64.
    $sigFile = "$setupExe.sig"
    [IO.File]::WriteAllText($sigFile, [Convert]::ToBase64String([IO.File]::ReadAllBytes($sigDer)), $utf8)
    Remove-Item $sigDer -Force
    $assets += $sigFile
    Write-Host "   Подпись: $([IO.Path]::GetFileName($sigFile))"

    # Вторая подпись: версия и слепок вместе (UpdateVerification.VersionMessage).
    # Без неё старый честно подписанный установщик можно выложить под новым
    # номером и откатить всех на версию с уже исправленной дырой. Текст обязан
    # совпадать с приложением байт в байт: UTF-8 без BOM, один перевод строки.
    $versionMessage = "$setupExe.version.txt"
    [IO.File]::WriteAllText($versionMessage, "Aura release $new`n$sha", $utf8)
    $sig2Der = "$setupExe.signature2.der"
    & $openssl dgst -sha256 -sign $signKey -out $sig2Der $versionMessage
    if ($LASTEXITCODE -ne 0) { Fail "openssl не смог подписать версию" }
    & $openssl dgst -sha256 -verify $publicPem -signature $sig2Der $versionMessage
    if ($LASTEXITCODE -ne 0) { Fail 'Подпись версии не проверяется вшитым открытым ключом' }
    $sig2File = "$setupExe.sig2"
    [IO.File]::WriteAllText($sig2File, [Convert]::ToBase64String([IO.File]::ReadAllBytes($sig2Der)), $utf8)
    Remove-Item $sig2Der, $versionMessage -Force
    $assets += $sig2File
    Write-Host "   Подпись версии: $([IO.Path]::GetFileName($sig2File))"
}

} catch { Fail "Не удалось подготовить артефакты: $($_.Exception.Message)" }

# ---------- Коммит и тег ----------
Step "4/6 Коммит и тег"
Push-Location $root
# Предупреждения git (например, о замене LF на CRLF) идут в stderr. При Stop
# PowerShell 5.1 превращает их в ошибку и обрывает релиз посреди коммита.
# Успех git здесь проверяется по $LASTEXITCODE.
$ErrorActionPreference = 'Continue'
try {
    git add -- src/Aura/Aura.csproj
    if ($LASTEXITCODE -ne 0) { Fail "Не удалось подготовить версию" }
    git commit -q -m "Release $tag"
    if ($LASTEXITCODE -ne 0) { Fail "Не удалось закоммитить версию; тег и релиз не созданы" }
    # Версия уже в коммите: откат файла сделал бы дерево грязным относительно HEAD.
    $script:versionPendingRestore = $false
    git tag $tag
    if ($LASTEXITCODE -ne 0) { Fail "Не удалось создать тег $tag" }
    Write-Host "   Коммит и тег $tag созданы"

    $ErrorActionPreference = 'Stop'
    $record = Join-Path $verificationDir 'release.json'
    Save-AuraReleaseState $record $root $repo $tag $assets $Notes
    Assert-AuraRemote $root $repo
    $ErrorActionPreference = 'Continue'
    # ---------- Пуш ----------
    Step "5/6 Отправка на GitHub"
    git push origin HEAD:refs/heads/main
    if ($LASTEXITCODE -ne 0) { Fail "git push не удался" }
    git push origin "refs/tags/$tag"
    if ($LASTEXITCODE -ne 0) { Fail "Не удалось отправить тег" }
    Write-Host "   Код и тег отправлены"
}
finally { Pop-Location; $ErrorActionPreference = 'Stop' }

Complete-AuraRelease $tag
