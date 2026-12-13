# YunKao Desktop in-place updater.
# Started by YunKao.App right before it exits. Waits for the app to quit, swaps the program
# files (app -> app.bak, new app -> app), rolls back automatically on any failure and finally
# starts YunKao.exe again. User data lives in %APPDATA% / %LOCALAPPDATA% and is never touched.
# Keep this file ASCII-only: Windows PowerShell 5.1 reads BOM-less scripts as ANSI.
param(
    [Parameter(Mandatory = $true)][string]$InstallRoot,
    [Parameter(Mandatory = $true)][string]$PackageRoot,
    [Parameter(Mandatory = $true)][int]$ProcessId,
    [Parameter(Mandatory = $true)][string]$Version,
    [string]$WorkDir = "",
    [string]$ResultPath = "",
    [string]$LogPath = "",
    [int]$WaitSeconds = 15,
    [switch]$NoRestart
)

$ErrorActionPreference = "Stop"
if ([string]::IsNullOrWhiteSpace($LogPath)) { $LogPath = Join-Path $env:TEMP "yunkao-apply-update.log" }

function Write-Log([string]$Message) {
    try {
        $line = "[{0}] {1}" -f (Get-Date).ToString("yyyy-MM-dd HH:mm:ss.fff"), $Message
        Add-Content -LiteralPath $LogPath -Value $line -Encoding UTF8
    } catch { }
}

function Write-Result([bool]$Success, [string]$Message) {
    if ([string]::IsNullOrWhiteSpace($ResultPath)) { return }
    try {
        $dir = Split-Path -Parent $ResultPath
        if ($dir -and -not (Test-Path -LiteralPath $dir)) { New-Item -ItemType Directory -Path $dir -Force | Out-Null }
        [ordered]@{
            success    = $Success
            version    = $Version
            message    = $Message
            finishedAt = [DateTimeOffset]::UtcNow.ToString("o")
        } | ConvertTo-Json | Set-Content -LiteralPath $ResultPath -Encoding UTF8
    } catch { Write-Log "Could not write result file: $($_.Exception.Message)" }
}

function Invoke-WithRetry([scriptblock]$Action, [string]$What, [int]$Attempts = 12) {
    for ($i = 1; $i -le $Attempts; $i++) {
        try { & $Action; return }
        catch {
            if ($i -eq $Attempts) { throw "$What failed: $($_.Exception.Message)" }
            Write-Log "$What attempt $i failed: $($_.Exception.Message)"
            Start-Sleep -Milliseconds 800
        }
    }
}

function Remove-PathQuietly([string]$Path) {
    if ([string]::IsNullOrWhiteSpace($Path) -or -not (Test-Path -LiteralPath $Path)) { return }
    try { Remove-Item -LiteralPath $Path -Recurse -Force } catch { Write-Log "Cleanup skipped for ${Path}: $($_.Exception.Message)" }
}

function Get-ProcessesInDirectory([string]$Directory) {
    $prefix = $Directory.TrimEnd('\') + '\'
    @(Get-Process -ErrorAction SilentlyContinue | Where-Object {
        try { $_.Path -and $_.Path.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase) } catch { $false }
    })
}

$InstallRoot = [IO.Path]::GetFullPath($InstallRoot).TrimEnd('\')
$PackageRoot = [IO.Path]::GetFullPath($PackageRoot).TrimEnd('\')
$appDir = Join-Path $InstallRoot "app"
$newAppDir = Join-Path $InstallRoot "app.new"
$backupAppDir = Join-Path $InstallRoot "app.bak"
$launcher = Join-Path $InstallRoot "YunKao.exe"
$backupLauncher = "$launcher.bak"
$succeeded = $false
$message = ""

Write-Log "Update to $Version started. InstallRoot=$InstallRoot PackageRoot=$PackageRoot Pid=$ProcessId"

try {
    if (-not (Test-Path -LiteralPath (Join-Path $PackageRoot "YunKao.exe")) -or
        -not (Test-Path -LiteralPath (Join-Path $PackageRoot "app\YunKao.App.exe"))) {
        throw "Update package is incomplete: $PackageRoot"
    }

    # 1. Wait for the running app to exit.
    $running = Get-Process -Id $ProcessId -ErrorAction SilentlyContinue
    if ($running -and -not $running.WaitForExit($WaitSeconds * 1000)) {
        throw "YunKao did not exit within $WaitSeconds seconds"
    }

    # The Python worker and other helpers live under app\; give them a moment, then stop the worker.
    $deadline = (Get-Date).AddSeconds($WaitSeconds)
    do {
        $busy = Get-ProcessesInDirectory $appDir
        if ($busy.Count -eq 0) { break }
        Start-Sleep -Milliseconds 500
    } while ((Get-Date) -lt $deadline)
    foreach ($process in (Get-ProcessesInDirectory $appDir)) {
        if ($process.ProcessName -like "YunKao.Worker*") {
            Write-Log "Stopping leftover worker $($process.Id)"
            try { Stop-Process -Id $process.Id -Force } catch { }
        } else {
            throw "Program file is still in use by $($process.ProcessName) ($($process.Id)); close it and try again"
        }
    }

    # A previous run that died mid-swap leaves only app.bak: restore it before doing anything else.
    if (-not (Test-Path -LiteralPath $appDir) -and (Test-Path -LiteralPath $backupAppDir)) {
        Write-Log "Restoring app.bak left by an interrupted update"
        Rename-Item -LiteralPath $backupAppDir -NewName "app"
    }
    Remove-PathQuietly $backupAppDir
    Remove-PathQuietly $newAppDir

    # 2. Copy the new files next to the old ones first (may cross volumes); the old app stays intact.
    Write-Log "Copying new app files"
    Copy-Item -LiteralPath (Join-Path $PackageRoot "app") -Destination $newAppDir -Recurse -Force
    if (-not (Test-Path -LiteralPath (Join-Path $newAppDir "YunKao.App.exe"))) { throw "Copied app is incomplete" }

    # 3. Swap. Any failure from here on is rolled back.
    $renamedOld = $false
    $activatedNew = $false
    $launcherBackedUp = $false
    try {
        if (Test-Path -LiteralPath $appDir) {
            Invoke-WithRetry { Rename-Item -LiteralPath $appDir -NewName "app.bak" } "Backing up app"
            $renamedOld = $true
        }
        Invoke-WithRetry { Rename-Item -LiteralPath $newAppDir -NewName "app" } "Activating new app"
        $activatedNew = $true
        if (Test-Path -LiteralPath $launcher) {
            Invoke-WithRetry { Copy-Item -LiteralPath $launcher -Destination $backupLauncher -Force } "Backing up YunKao.exe"
            $launcherBackedUp = $true
        }
        Invoke-WithRetry { Copy-Item -LiteralPath (Join-Path $PackageRoot "YunKao.exe") -Destination $launcher -Force } "Replacing YunKao.exe"
    } catch {
        Write-Log "Swap failed, rolling back: $($_.Exception.Message)"
        if ($activatedNew -and (Test-Path -LiteralPath $appDir)) {
            Invoke-WithRetry { Remove-Item -LiteralPath $appDir -Recurse -Force } "Removing new app" 5
        }
        if ($renamedOld -and (Test-Path -LiteralPath $backupAppDir)) {
            Invoke-WithRetry { Rename-Item -LiteralPath $backupAppDir -NewName "app" } "Restoring app"
        }
        if ($launcherBackedUp -and (Test-Path -LiteralPath $backupLauncher)) {
            Invoke-WithRetry { Copy-Item -LiteralPath $backupLauncher -Destination $launcher -Force } "Restoring YunKao.exe"
        }
        throw
    }

    # Non-essential top-level files (README etc.).
    Get-ChildItem -LiteralPath $PackageRoot -File | Where-Object { $_.Name -ne "YunKao.exe" } | ForEach-Object {
        try { Copy-Item -LiteralPath $_.FullName -Destination (Join-Path $InstallRoot $_.Name) -Force }
        catch { Write-Log "Skipped $($_.Name): $($_.Exception.Message)" }
    }

    $succeeded = $true
    $message = "Updated to $Version"
    Write-Log $message
} catch {
    $message = $_.Exception.Message
    Write-Log "Update failed: $message"
} finally {
    Remove-PathQuietly $newAppDir
    if ($succeeded) {
        Remove-PathQuietly $backupAppDir
        Remove-PathQuietly $backupLauncher
        Remove-PathQuietly $WorkDir
    } else {
        Remove-PathQuietly $backupLauncher
    }
}

Write-Result $succeeded $message

if (-not $NoRestart -and (Test-Path -LiteralPath $launcher)) {
    try { Start-Process -FilePath $launcher -WorkingDirectory $InstallRoot | Out-Null }
    catch { Write-Log "Could not restart YunKao: $($_.Exception.Message)" }
}

if ($succeeded) { exit 0 } else { exit 1 }
