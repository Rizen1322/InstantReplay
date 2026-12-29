# No dependency on Get-FileHash/Expand-Archive. CI starts Windows PowerShell
# from pwsh, where the parent PSModulePath may not contain those cmdlets.
function Get-AuraZigHash([string]$Path) {
    $stream = [IO.File]::OpenRead($Path)
    $algorithm = [Security.Cryptography.SHA256]::Create()
    try { return [BitConverter]::ToString($algorithm.ComputeHash($stream)).Replace('-', '') }
    finally { $algorithm.Dispose(); $stream.Dispose() }
}

# Canonical inventory of the pinned archive: UTF-8 "relative/path|length",
# ordinal sort, LF between entries, no final LF. This also covers existing
# deployments that kept the extracted toolchain but not the original zip.
function Get-AuraZigLayoutHash([string]$Root) {
    $directory = [IO.DirectoryInfo]::new($Root)
    if (!$directory.Exists) { return $null }
    $pending = [Collections.Generic.Stack[IO.DirectoryInfo]]::new()
    $pending.Push($directory)
    $files = [Collections.Generic.List[string]]::new()
    while ($pending.Count) {
        $current = $pending.Pop()
        if ($current.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Indirect Zig cache root: $current" }
        foreach ($child in $current.EnumerateDirectories()) { $pending.Push($child) }
        foreach ($file in $current.EnumerateFiles()) {
            if ($file.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Indirect Zig cache file: $file" }
            $path = $file.FullName.Substring($directory.FullName.Length + 1).Replace('\', '/')
            $files.Add("$path|$($file.Length)")
        }
    }
    $files.Sort([StringComparer]::Ordinal)
    $data = [Text.Encoding]::UTF8.GetBytes([string]::Join([string][char]10, $files))
    $algorithm = [Security.Cryptography.SHA256]::Create()
    try { return [BitConverter]::ToString($algorithm.ComputeHash($data)).Replace('-', '') }
    finally { $algorithm.Dispose() }
}

function Get-AuraZigCache {
    param(
        [Parameter(Mandatory)][string]$ToolsRoot,
        [Parameter(Mandatory)][ValidatePattern('^\d+\.\d+\.\d+$')][string]$Version,
        [Parameter(Mandatory)][ValidatePattern('^[0-9a-fA-F]{64}$')][string]$ExpectedSha256,
        [Parameter(Mandatory)][ValidatePattern('^[0-9a-fA-F]{64}$')][string]$LayoutSha256,
        [Parameter(Mandatory)][scriptblock]$Fetch
    )
    $ErrorActionPreference = 'Stop'
    $base = [IO.Directory]::CreateDirectory((Join-Path $ToolsRoot "zig-$Version")).FullName
    $downloads = [IO.Directory]::CreateDirectory((Join-Path $ToolsRoot 'downloads')).FullName
    $name = "zig-x86_64-windows-$Version"
    $archive = Join-Path $downloads "$name.zip"
    $root = Join-Path $base $name
    $exe = Join-Path $root 'zig.exe'
    $id = [guid]::NewGuid().ToString('N')
    $partial = "$archive.partial-$id"
    $backup = "$archive.old-$id"
    $stage = Join-Path $base ".extract-$id"
    $old = Join-Path $base ".old-$id"
    foreach ($path in $root, $stage, $old) {
        if ([IO.Path]::GetDirectoryName([IO.Path]::GetFullPath($path)) -ne $base) { throw 'Unexpected Zig cache path' }
    }

    # Both native projects can arrive here concurrently. A terminated process
    # releases its file handle, so a leftover .lock file is harmless.
    $timer = [Diagnostics.Stopwatch]::StartNew()
    while ($true) {
        try {
            $lock = [IO.File]::Open((Join-Path $base '.lock'), 'OpenOrCreate', 'ReadWrite', 'None')
            break
        } catch [IO.IOException] {
            if ($timer.Elapsed.TotalMinutes -ge 12) { throw "Timed out waiting for Zig cache: $base" }
            Start-Sleep -Milliseconds 250
        }
    }
    try {
        if ((Get-AuraZigLayoutHash $root) -eq $LayoutSha256) { return $exe }
        if ([IO.Directory]::Exists($root)) { Write-Host "Incomplete Zig installation, repairing $root" }
        if (![IO.File]::Exists($archive) -or (Get-AuraZigHash $archive) -ne $ExpectedSha256) {
            if ([IO.File]::Exists($archive)) { Write-Host "Bad SHA-256, retrying Zig download: $archive" }
            $null = & $Fetch $partial $archive
            if ((Get-AuraZigHash $partial) -ne $ExpectedSha256) { throw "SHA-256 mismatch for Zig download. Retry or restore $archive." }
            if ([IO.File]::Exists($archive)) { [IO.File]::Replace($partial, $archive, $backup) }
            else { [IO.File]::Move($partial, $archive) }
        }
        Add-Type -AssemblyName System.IO.Compression.FileSystem
        [IO.Compression.ZipFile]::ExtractToDirectory($archive, $stage)
        if ((Get-AuraZigLayoutHash (Join-Path $stage $name)) -ne $LayoutSha256) {
            throw 'Incomplete Zig distribution. Check the pinned version and layout hash.'
        }
        if ([IO.Directory]::Exists($root)) {
            if (([IO.File]::GetAttributes($root) -band [IO.FileAttributes]::ReparsePoint)) {
                throw 'Refusing to replace an indirect Zig cache directory'
            }
            [IO.Directory]::Move($root, $old)
        }
        try { [IO.Directory]::Move((Join-Path $stage $name), $root) }
        catch {
            if ([IO.Directory]::Exists($old)) { [IO.Directory]::Move($old, $root) }
            throw
        }
        if ([IO.Directory]::Exists($old)) { Remove-Item -LiteralPath $old -Recurse -Force }
        return $exe
    } finally {
        try {
            [IO.File]::Delete($partial)
            [IO.File]::Delete($backup)
            if ([IO.Directory]::Exists($stage)) { Remove-Item -LiteralPath $stage -Recurse -Force }
        } finally { $lock.Dispose() }
    }
}
