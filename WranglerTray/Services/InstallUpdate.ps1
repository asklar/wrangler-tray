param(
    [Parameter(Mandatory = $true)][int]$AppProcessId,
    [Parameter(Mandatory = $true)][string]$InstallDirectory,
    [Parameter(Mandatory = $true)][string]$StagingDirectory
)

$ErrorActionPreference = 'Stop'
$backup = Join-Path $StagingDirectory 'backup'
$payload = Join-Path $StagingDirectory 'payload'
$exe = Join-Path $InstallDirectory 'WranglerTray.exe'
$replacing = $false
$backedUp = $false
$stopped = $false
$updatedProcess = $null
$canRestore = $true

function Start-AppProcess([string]$Arguments = '') {
    $start = New-Object Diagnostics.ProcessStartInfo
    $start.FileName = $exe
    $start.WorkingDirectory = $InstallDirectory
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.Arguments = $Arguments
    return [Diagnostics.Process]::Start($start)
}

try {
    [System.IO.File]::WriteAllText((Join-Path $StagingDirectory 'ready'), 'ready')
    $app = Get-Process -Id $AppProcessId -ErrorAction SilentlyContinue
    if ($app -and !$app.WaitForExit(60000)) {
        throw 'Wrangler Tray did not exit within one minute. No files were changed.'
    }
    $stopped = $true
    if (!(Test-Path -LiteralPath (Join-Path $payload 'WranglerTray.exe'))) {
        throw 'The downloaded update is missing WranglerTray.exe.'
    }
    New-Item -ItemType Directory -Path $backup | Out-Null
    Get-ChildItem -LiteralPath $InstallDirectory -Force | Copy-Item -Destination $backup -Recurse -Force
    $backedUp = $true
    $replacing = $true
    Get-ChildItem -LiteralPath $payload -Force | Copy-Item -Destination $InstallDirectory -Recurse -Force
    $startupReady = Join-Path $StagingDirectory 'startup-ready'
    $updatedProcess = Start-AppProcess ('--update-ready "' + $startupReady + '"')
    $startupTimer = [Diagnostics.Stopwatch]::StartNew()
    $startupConfirmed = $false
    do {
        if ($updatedProcess.WaitForExit(100)) {
            throw 'The updated app exited before confirming startup.'
        }
        if ((Test-Path -LiteralPath $startupReady) -and
            [IO.File]::ReadAllText($startupReady) -ceq $updatedProcess.Id.ToString([Globalization.CultureInfo]::InvariantCulture)) {
            $startupConfirmed = $true
            break
        }
    } while ($startupTimer.Elapsed.TotalSeconds -lt 30)
    if (!$startupConfirmed) {
        throw 'The updated app did not confirm startup within 30 seconds.'
    }
    $replacing = $false
}
catch {
    $message = $_.Exception.Message
    if ($updatedProcess -and !$updatedProcess.HasExited) {
        try {
            Stop-Process -Id $updatedProcess.Id -Force -ErrorAction Stop
            if (!$updatedProcess.WaitForExit(10000)) { throw 'The updated app did not exit.' }
        }
        catch {
            if (!$updatedProcess.HasExited) {
                $canRestore = $false
                $message += "`nCould not stop the updated app: $($_.Exception.Message)`nBackup: $backup"
            }
        }
    }
    if ($replacing -and $backedUp -and $canRestore) {
        try {
            Get-ChildItem -LiteralPath $backup -Force | Copy-Item -Destination $InstallDirectory -Recurse -Force
            # Remove files introduced by this update, not unrelated user files.
            Get-ChildItem -LiteralPath $payload -Recurse -File -Force | ForEach-Object {
                $relative = $_.FullName.Substring($payload.Length + 1)
                $installedFile = Join-Path $InstallDirectory $relative
                if (!(Test-Path -LiteralPath (Join-Path $backup $relative)) -and
                    (Test-Path -LiteralPath $installedFile)) {
                    Remove-Item -LiteralPath $installedFile -Force
                }
            }
        }
        catch {
            $message += "`nCould not restore the previous version: $($_.Exception.Message)`nBackup: $backup"
        }
    }
    if ($stopped -and $canRestore) {
        try {
            $restoredProcess = Start-AppProcess
            $restoredProcess.Dispose()
        }
        catch { $message += "`nCould not restart Wrangler Tray: $($_.Exception.Message)" }
    }
    try {
        $logDirectory = Join-Path ([Environment]::GetFolderPath('ApplicationData')) 'WranglerTray'
        New-Item -ItemType Directory -Force -Path $logDirectory | Out-Null
        Add-Content -LiteralPath (Join-Path $logDirectory 'error.log') -Value "[$([DateTime]::UtcNow.ToString('o'))] [Update] $message"
    }
    catch { $message += "`nCould not write the error log: $($_.Exception.Message)" }
    Add-Type -AssemblyName PresentationFramework
    [System.Windows.MessageBox]::Show("The update could not be installed.`n`n$message", 'Wrangler Tray update') | Out-Null
    exit 1
}
# Keep failed staging directories and backups for recovery; clean only successful updates.
try { Remove-Item -LiteralPath $StagingDirectory -Recurse -Force }
catch {
    $logDirectory = Join-Path ([Environment]::GetFolderPath('ApplicationData')) 'WranglerTray'
    New-Item -ItemType Directory -Force -Path $logDirectory | Out-Null
    Add-Content -LiteralPath (Join-Path $logDirectory 'error.log') -Value "Update installed, but could not clean up ${StagingDirectory}: $($_.Exception.Message)"
}
