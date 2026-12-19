# Run only on an empty disposable, elevated, hosted Windows runner.
$ErrorActionPreference = 'Stop'
if ($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted') { throw 'Requires GitHub-hosted runner' }
Add-Type -AssemblyName UIAutomationClient,UIAutomationTypes,System.Drawing
$exe = (Resolve-Path 'dist\Aura-Test-d929c007-win-x64-Setup.exe').Path
$edition = 'Aura Test d929c007'
$root = Join-Path $env:ProgramFiles $edition
$link = Join-Path ([Environment]::GetFolderPath('CommonPrograms')) "$edition.lnk"
$profileDir = Join-Path $env:LOCALAPPDATA 'AuraTest-d929c007'
$normal = Join-Path $env:LOCALAPPDATA 'Aura'
$normalMedia = Join-Path ([Environment]::GetFolderPath('MyVideos','DoNotVerify')) 'Aura'
$normalExe = Join-Path $env:ProgramFiles 'Aura'
$normalKey = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Aura'
foreach ($path in $root,$link,$profileDir,$normal,$normalMedia,$normalExe,$normalKey) {
    if (Test-Path $path) { throw "Expected clean runner: $path" }
}
if (Get-ScheduledTask -TaskName Aura -ErrorAction SilentlyContinue) { throw 'Existing scheduled task' }
$null = New-Item $normal -ItemType Directory -Force
$null = New-Item $normalMedia -ItemType Directory -Force
$settings = Join-Path $normal 'settings.json'
$sentinel = Join-Path $normalMedia 'keep.mp4'
Set-Content $settings '{"AutoStartReplayBuffer":false,"CaptureGameAudio":false,"CaptureMicrophone":false,"CheckForUpdates":false,"CheckNvidiaDriver":false,"AutoStartWithWindows":false,"TestSentinel":true}'
Set-Content $sentinel 'existing simulated archive'
$before = (Get-FileHash $settings).Hash
$beforeMedia = (Get-FileHash $sentinel).Hash

function Invoke-Checked([string]$Program,[string]$Arguments,[int]$Expected=0) {
    # Windows PowerShell Start-Process with a redirected handle sometimes
    # returns a detached Process whose ExitCode is null. Own the handle here.
    $info = [Diagnostics.ProcessStartInfo]::new($Program, $Arguments)
    $info.UseShellExecute = $false
    $info.RedirectStandardError = $true
    $p = [Diagnostics.Process]::Start($info)
    $stderr = $p.StandardError.ReadToEndAsync()
    if (!$p.WaitForExit(90000)) { throw "$Program timed out" }
    if ($p.ExitCode -ne $Expected) {
        if ($stderr.Wait(3000)) { Write-Host $stderr.Result }
        Get-ChildItem "$profileDir\logs" -Filter 'app-*-dev*.log' -ErrorAction SilentlyContinue |
            ForEach-Object { Get-Content $_.FullName -Encoding UTF8 -Tail 30 }
        throw "$Program $Arguments returned $($p.ExitCode), expected $Expected"
    }
}
function Confirm-Layout([string]$FileName) {
    $bitmap = [Drawing.Bitmap]::new($FileName)
    try {
        $colors = @{}
        for ($y=0; $y -lt $bitmap.Height; $y+=17) {
            for ($x=0; $x -lt $bitmap.Width; $x+=17) { $colors[$bitmap.GetPixel($x,$y).ToArgb()] = 1 }
        }
        if ($bitmap.Width -lt 600 -or $bitmap.Height -lt 400 -or $colors.Count -lt 5) { throw 'Invalid WPF layout' }
        Write-Host "PASS WPF $($bitmap.Width)x$($bitmap.Height), $($colors.Count) distinct sample colors"
    } finally { $bitmap.Dispose() }
}
function Invoke-SetupButton {
    $p = Start-Process $exe -PassThru
    $ui = $null
    for ($i=0; $i -lt 240 -and !$ui; $i++) {
        Start-Sleep -Milliseconds 200
        $p.Refresh()
        if ($p.HasExited) { throw "Early setup exit $($p.ExitCode)" }
        if ($p.MainWindowHandle -ne [IntPtr]::Zero) {
            $ui = [Windows.Automation.AutomationElement]::FromHandle($p.MainWindowHandle)
        }
    }
    if (!$ui) { throw 'No WPF window' }
    foreach ($button in 'TrialButton','DoneBtn') {
        $found = $null
        $match = [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::AutomationIdProperty,$button)
        for ($i=0; $i -lt 360 -and !$found; $i++) {
            Start-Sleep -Milliseconds 250
            $c = $ui.FindFirst([Windows.Automation.TreeScope]::Descendants,$match)
            if ($c -and $c.Current.IsEnabled -and !$c.Current.IsOffscreen) { $found=$c }
        }
        if (!$found) { throw "Missing button $button" }
        if ($button -eq 'DoneBtn') {
            foreach ($name in 'DoneTitle','DoneText') {
                $result = $ui.FindFirst([Windows.Automation.TreeScope]::Descendants,
                    [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::AutomationIdProperty,$name))
                if ($result) { Write-Host $result.Current.Name }
            }
        }
        $found.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
    }
    if (!$p.WaitForExit(20000) -or $p.ExitCode -ne 0) { throw 'Installer UI failed to close' }
}
function Confirm-Isolation {
    if ((Get-FileHash $settings).Hash -ne $before -or (Get-FileHash $sentinel).Hash -ne $beforeMedia -or
        (Test-Path $normalExe) -or (Test-Path $normalKey) -or
        (Get-ScheduledTask -TaskName Aura -ErrorAction SilentlyContinue)) { throw 'Production path was touched' }
    if ((Get-ChildItem $normal -Recurse -File).Count -ne 1 -or (Get-ChildItem $normalMedia -Recurse -File).Count -ne 1) { throw 'Unexpected files in production path' }
}
Invoke-Checked $exe '--update C:\invalid' 2
$png = Join-Path $env:RUNNER_TEMP 'test-setup.png'
Invoke-Checked $exe ('--snapshot "' + $png + '"')
Confirm-Layout $png
if (Test-Path $root) { throw 'Snapshot installed the application' }
Invoke-SetupButton
$program = Join-Path $root 'AuraTest.exe'
if (!(Test-Path $program) -or !(Test-Path $link)) { throw 'Missing test launcher or shortcut' }
$shortcut = (New-Object -ComObject WScript.Shell).CreateShortcut($link)
if ($shortcut.TargetPath -ne $program -or $shortcut.Arguments) { throw 'Unexpected shortcut' }
if (Test-Path $profileDir) { throw 'Installation started the app' }
Confirm-Isolation
$report = Get-Content 'dist\payload-report.json' -Raw -Encoding UTF8 | ConvertFrom-Json
$count = 0
foreach ($property in $report.Files.PSObject.Properties) {
    if ((Get-FileHash -LiteralPath (Join-Path $root $property.Name)).Hash -ne $property.Value) { throw "Changed file: $($property.Name)" }
    $count++
}
Write-Host "PASS real installer UI, shortcut and $count installed file hashes. No launch during setup."
$first = $false
$gate = [Threading.Mutex]::new($true,'Global\Aura.SingleInstance',[ref]$first)
try {
    if (!$first) { throw 'Unexpected existing process' }
    Invoke-Checked $program '--check-layout' 21
    if (Test-Path $profileDir) { throw 'Started a second instance' }
} finally { if ($first) { $gate.ReleaseMutex() }; $gate.Dispose() }
Write-Host 'PASS concurrent production instance refused before opening profile'
Invoke-Checked $program '--check-layout'
Confirm-Layout "$profileDir\layout.png"
$config = Get-Content "$profileDir\settings.json" -Raw -Encoding UTF8 | ConvertFrom-Json
foreach ($name in 'AutoStartReplayBuffer','AutoStartWithWindows','CheckForUpdates','CheckNvidiaDriver','CaptureMicrophone','CaptureGameAudio') {
    if ($config.$name -ne $false) { throw "Unexpected profile: $name" }
}
if ($config.SaveRootPath -ne "$profileDir\Clips" -or $config.ScreenshotFolder -ne "$profileDir\Shots") { throw 'Wrong media location' }
if ((Get-ChildItem $profileDir -Filter '*.mp4' -Recurse) -or !(Get-ChildItem "$profileDir\logs" -Filter 'app-*-dev*.log')) { throw 'Unexpected media or missing test log' }
# Exercise a real Start Menu launch with the same capture-disabled profile.
Start-Process -FilePath $link
$window = $null
for ($i=0; $i -lt 120 -and !$window; $i++) {
    Start-Sleep -Milliseconds 250
    $window = Get-Process -Name AuraTest -ErrorAction SilentlyContinue |
        Where-Object { $_.Path -eq $program -and $_.MainWindowTitle -eq $edition } | Select-Object -First 1
}
if (!$window) { throw 'Test shortcut did not open the branded main window' }
$window = [Diagnostics.Process]::GetProcessById($window.Id)
$null = $window.Handle # retain the open process handle across exit
Invoke-Checked $program '--check-layout' 21
$quit = [Threading.EventWaitHandle]::OpenExisting('Global\Aura.Quit.dev')
try { $null = $quit.Set() } finally { $quit.Dispose() }
if (!$window.WaitForExit(45000) -or $window.ExitCode -ne 0) { throw 'Normal exit failed' }
if (Get-ChildItem $profileDir -Filter '*.mp4' -Recurse) { throw 'Shortcut started a recording' }
Write-Host 'PASS normal Start Menu launch, title, duplicate guard and clean exit without recording'
Set-Content "$profileDir\Clips\keep.mp4" 'simulated saved test clip'
$testSettingsHash = (Get-FileHash "$profileDir\settings.json").Hash
Write-Host 'PASS installed Aura WPF entry, separate profile and logs, capture and startup off'
Confirm-Isolation
Invoke-SetupButton
if ((Test-Path $link) -or (Test-Path $root) -or !(Test-Path "$profileDir\Clips\keep.mp4") -or
    (Get-FileHash "$profileDir\settings.json").Hash -ne $testSettingsHash) { throw 'Removal or retention failed' }
Confirm-Isolation
Write-Host 'PASS uninstall UI removed test app and shortcut. Both simulated archives and profiles intact, no startup task.'
