<#
.SYNOPSIS
  Stages and switches the Windows daily package without moving the original project data.
.DESCRIPTION
  The staged package pins its project root with LinkFlow.root. Package folders stay directly
  under dist and hold no static or data copy. The previous package is kept for rollback.
.PARAMETER Target
  Daily package folder. Defaults to dist\LinkFlow-<Version from LinkFlow.csproj>-local.
.PARAMETER StopRunning
  Request a graceful exit after staging if the running version can confirm transfers are idle.
.PARAMETER Start
  Start the new package and verify that it uses this project's runtime and records.
.PARAMETER CheckOnly
  Print the preflight result without publishing, stopping, or moving any files.
#>
[CmdletBinding()]
param(
    [string]$Target,
    [switch]$StopRunning,
    [switch]$Start,
    [switch]$CheckOnly
)
$ErrorActionPreference = 'Stop'

$root = (Resolve-Path -LiteralPath (Split-Path -Parent $PSScriptRoot)).ProviderPath
$dist = Join-Path $root 'dist'
$projectFile = Join-Path $root 'LinkFlow.csproj'
$dataDir = Join-Path $root 'data'
$runtimeFile = Join-Path $dataDir 'runtime.json'
$version = ([regex]::Match((Get-Content -LiteralPath $projectFile -Raw), '<Version>([^<]+)</Version>')).Groups[1].Value
if (!$version) { throw "Version not found in $projectFile" }
if (!$Target) { $Target = Join-Path $dist "LinkFlow-$version-local" }
$Target = [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath($Target))
if (![string]::Equals([IO.Path]::GetDirectoryName($Target), $dist, [StringComparison]::OrdinalIgnoreCase)) {
    throw 'The daily run folder must be directly inside the project dist directory.'
}
$exe = Join-Path $Target 'LinkFlow.exe'
$previous = "$Target.previous"

function Get-MessageCount {
    $db = Join-Path $dataDir 'messages.db'
    if (!(Test-Path -LiteralPath $db)) { return $null }
    $python = (Get-Command python -ErrorAction SilentlyContinue).Source
    if (!$python) { return $null }
    $code = "from pathlib import Path;import sqlite3,sys;c=sqlite3.connect(Path(sys.argv[1]).as_uri()+'?mode=ro',uri=True);print(c.execute('select count(*) from messages').fetchone()[0])"
    $out = & $python -c $code $db 2>$null
    if ($LASTEXITCODE -ne 0) { return $null }
    return [int]$out
}

function Get-RunningFromTarget {
    Get-Process -Name LinkFlow -ErrorAction SilentlyContinue |
        Where-Object { $_.Path -eq $exe }
}

function Confirm-PackageFolder([string]$Folder) {
    if (!(Test-Path -LiteralPath $Folder)) { return }
    $item = Get-Item -LiteralPath $Folder
    if (!$item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw "Expected a real package directory at $Folder."
    }
    foreach ($name in 'static', 'data') {
        $stray = Join-Path $Folder $name
        if (Test-Path -LiteralPath $stray) {
            throw "Found $stray. Leave it in place and check the data root before updating."
        }
    }
}

function Stop-IdleInstance($Running) {
    $runtime = Get-Content -LiteralPath $runtimeFile -Raw | ConvertFrom-Json
    if ($runtime.pid -ne $Running.Id) { throw 'The runtime record does not match the running daily executable.' }
    $info = Invoke-RestMethod -NoProxy -TimeoutSec 5 -Uri "http://127.0.0.1:$($runtime.port)/api/system/info"
    if (!$info.is_host -or $null -eq $info.active_file_transfers) {
        throw 'This version cannot confirm file transfers. Exit it from the tray once idle, then run the update again.'
    }
    if ($info.active_file_transfers -gt 0) { throw 'File transfers are still active. The installed package is intact.' }
    $stop = Start-Process -FilePath $exe -ArgumentList '--stop' -WindowStyle Hidden -Wait -PassThru
    if ($stop.ExitCode -ne 0 -and (Get-RunningFromTarget)) {
        throw 'LinkFlow declined to exit. Check its transfers before running the update again.'
    }
    $deadline = (Get-Date).AddSeconds(15)
    while ((Get-RunningFromTarget) -and (Get-Date) -lt $deadline) { Start-Sleep -Milliseconds 300 }
    if (Get-RunningFromTarget) { throw 'LinkFlow has not exited. The installed package is intact.' }
}

Write-Host "Project root : $root"
Write-Host "Version      : $version"
Write-Host "Run folder   : $Target"
if ((Test-Path -LiteralPath $dist) -and ((Get-Item -LiteralPath $dist).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
    throw 'The project dist directory must stay in the original workspace.'
}
if (!(Test-Path -LiteralPath (Join-Path $root 'static\index.html') -PathType Leaf)) {
    throw 'The original project is missing static\index.html.'
}
Confirm-PackageFolder $Target
Confirm-PackageFolder $previous
$before = Get-MessageCount
Write-Host ("Messages     : {0} (project data)" -f $(if ($null -eq $before) { 'unknown' } else { $before }))
$running = @(Get-RunningFromTarget)
if ($running.Count) { Write-Host "Running      : PID $($running.Id -join ',')" }
if ($CheckOnly) { Write-Host 'CheckOnly: pre-checks passed, nothing published.'; return }
if ($running.Count -and !$StopRunning) { throw 'Exit LinkFlow or use -StopRunning to request an idle shutdown.' }

$mutex = [Threading.Mutex]::new($false, 'Local\LinkFlow.UpdateLocalDaily')
$locked = $false
try {
    try { $locked = $mutex.WaitOne(0) } catch [Threading.AbandonedMutexException] { $locked = $true }
    if (!$locked) { throw 'Another LinkFlow daily update is in progress.' }
    if (!(Test-Path -LiteralPath $Target) -and (Test-Path -LiteralPath $previous)) {
        [IO.Directory]::Move($previous, $Target)
        Write-Host "Restored the previous package at $Target"
    }

    $staged = "$Target.staged-$([Guid]::NewGuid().ToString('N'))"
    Write-Host "Staging      : $staged"
    dotnet publish $projectFile -c Release -r win-x64 --self-contained true -o $staged --nologo
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed with exit code $LASTEXITCODE" }
    Confirm-PackageFolder $staged
    foreach ($name in 'LinkFlow.exe', 'LinkFlow.dll', 'LinkFlow.deps.json', 'LinkFlow.runtimeconfig.json', 'coreclr.dll') {
        if (!(Test-Path -LiteralPath (Join-Path $staged $name) -PathType Leaf)) {
            throw "The staged package is missing $name."
        }
    }
    $actual = (Get-Item -LiteralPath (Join-Path $staged 'LinkFlow.exe')).VersionInfo.ProductVersion
    if (($actual -split '\+', 2)[0] -ne $version) { throw "Staged version $actual does not match $version." }
    Set-Content -LiteralPath (Join-Path $staged 'LinkFlow.root') -Value $root -Encoding utf8

    $running = @(Get-RunningFromTarget)
    if ($running.Count) {
        if (!$StopRunning -or $running.Count -ne 1) { throw 'The daily app must exit before switching packages.' }
        Stop-IdleInstance $running[0]
    }
    if ($Start -and (Get-Process -Name LinkFlow -ErrorAction SilentlyContinue)) {
        throw 'Another LinkFlow instance must exit before starting this package.'
    }
    Confirm-PackageFolder $Target
    if (Test-Path -LiteralPath $Target) {
        if (Test-Path -LiteralPath $previous) {
            [IO.Directory]::Move($previous, "$previous-$([Guid]::NewGuid().ToString('N'))")
        }
        [IO.Directory]::Move($Target, $previous)
    }
    try { [IO.Directory]::Move($staged, $Target) }
    catch {
        if (!(Test-Path -LiteralPath $Target) -and (Test-Path -LiteralPath $previous)) {
            [IO.Directory]::Move($previous, $Target)
        }
        throw
    }
    Write-Host "Installed    : LinkFlow.exe $actual (project root pinned)"

    if ($Start) {
        $proc = Start-Process -FilePath $exe -WorkingDirectory $Target -PassThru
        $rt = $null
        for ($i = 0; $i -lt 30; $i++) {
            if (Test-Path -LiteralPath $runtimeFile) {
                $rt = Get-Content -LiteralPath $runtimeFile -Raw | ConvertFrom-Json
                if ($rt.pid -eq $proc.Id) { break }
            }
            if ($proc.HasExited) { break }
            Start-Sleep -Seconds 1
        }
        if ($rt.pid -ne $proc.Id) { throw "The new process did not register in $runtimeFile." }
        $after = Get-MessageCount
        Write-Host "Started      : PID $($proc.Id); project runtime matches"
        Write-Host "Messages     : $before before, $after after"
        if ($null -ne $before -and $null -ne $after -and $after -lt $before) {
            throw "Message count dropped from $before to $after."
        }
    }
} finally {
    if ($locked) { $mutex.ReleaseMutex() }
    $mutex.Dispose()
}
Write-Host 'Done. Existing shortcuts and Run entries retain their original targets.'
