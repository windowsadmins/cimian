# CimianTools uninstall
#
# Fires only on standalone uninstall — cimipkg conditions this CA with
# `(REMOVE="ALL") AND NOT UPGRADINGPRODUCTCODE`, so it does NOT run during
# the previous-version removal pass of a major upgrade (postinstall.ps1 will
# re-create whatever this tears down; running it would waste work and risk
# racing with the new product's install).
$ErrorActionPreference = 'Continue'

$InstallDir = "C:\Program Files\Cimian"
Write-Host "CimianTools uninstall: phase=$($env:CIMIAN_PHASE) version=$($env:CIMIAN_VERSION)" -ForegroundColor Yellow

# 1. Remove scheduled tasks. Harmless if they're already gone.
foreach ($taskName in "Cimian Managed Software Update Hourly", "Cimian Watchdog") {
    try {
        $task = Get-ScheduledTask -TaskName $taskName -ErrorAction SilentlyContinue
        if ($task) {
            Unregister-ScheduledTask -TaskName $taskName -Confirm:$false -ErrorAction Stop
            Write-Host "Removed scheduled task: $taskName"
        }
    } catch {
        Write-Warning "Failed to remove scheduled task '$taskName': $_"
    }
}

# 2. Stop and remove CimianWatcher service. The service binary is about to be
# deleted by RemoveFiles; uninstalling the service first prevents SCM holding
# a handle that blocks the file delete.
try {
    $service = Get-Service -Name "CimianWatcher" -ErrorAction SilentlyContinue
    if ($service) {
        if ($service.Status -eq "Running") {
            try { Stop-Service -Name "CimianWatcher" -Force -ErrorAction Stop; Start-Sleep -Seconds 3 }
            catch { Write-Warning "Stop-Service failed: $_" }
        }
        $cimiwatcherExe = Join-Path $InstallDir "cimiwatcher.exe"
        if (Test-Path $cimiwatcherExe) {
            try { & $cimiwatcherExe remove; Start-Sleep -Seconds 2 }
            catch { Write-Warning "cimiwatcher remove failed: $_" }
        } else {
            # Fall back to sc.exe if the exe is already gone.
            try { & sc.exe delete CimianWatcher | Out-Null } catch { }
        }
        Write-Host "Removed CimianWatcher service"
    }
} catch {
    Write-Warning "Failed to remove CimianWatcher service: $_"
}

# 3. Terminate any stray Cimian processes so RemoveFiles isn't blocked.
try {
    $procs = Get-Process -Name "*cimi*", "managedsoftwareupdate", "makecatalogs", "makepkginfo", "manifestutil", "repoclean", "iconimporter" -ErrorAction SilentlyContinue
    if ($procs) {
        $procs | Stop-Process -Force -ErrorAction SilentlyContinue
        Start-Sleep -Seconds 2
    }
    # Managed Software Center runs as the interactive user; taskkill catches it
    # regardless of session.
    try { & taskkill /F /IM "Managed Software Center.exe" /T 2>$null } catch { }
} catch {
    Write-Warning "Process termination had non-fatal errors: $_"
}

# 4. Remove Start Menu shortcut folder (idempotent)
try {
    $startMenuPath = "C:\ProgramData\Microsoft\Windows\Start Menu\Programs\Cimian"
    if (Test-Path $startMenuPath) {
        Remove-Item -Path $startMenuPath -Recurse -Force -ErrorAction Stop
        Write-Host "Removed Start Menu shortcut"
    }
} catch {
    Write-Warning "Failed to remove Start Menu shortcut: $_"
}

# 5. Remove Cimian from system PATH
try {
    $currentPath = [Environment]::GetEnvironmentVariable("PATH", [EnvironmentVariableTarget]::Machine)
    if ($currentPath) {
        # Trailing-slash tolerant, or an entry written as "...\Cimian\" survives
        # the uninstall and is then invisible to every later install.
        $entries = $currentPath -split ';' | Where-Object { $_.Trim() -and ($_.Trim().TrimEnd([char]92) -ine $InstallDir.TrimEnd([char]92)) }
        $newPath = ($entries -join ';')
        if ($newPath -ne $currentPath) {
            [Environment]::SetEnvironmentVariable("PATH", $newPath, [EnvironmentVariableTarget]::Machine)
            Write-Host "Removed Cimian from system PATH"
        }
    }
} catch {
    Write-Warning "Failed to remove Cimian from PATH: $_"
}

# 6. Remove the HKLM\SOFTWARE\Cimian registry stamp
try {
    $registryPath = "HKLM:\SOFTWARE\Cimian"
    if (Test-Path $registryPath) {
        Remove-Item -Path $registryPath -Recurse -Force -ErrorAction Stop
        Write-Host "Removed HKLM\SOFTWARE\Cimian"
    }
} catch {
    Write-Warning "Failed to remove registry key: $_"
}

# 7. Remove the cimian:// protocol registration
try {
    $protocolKey = "HKLM:\SOFTWARE\Classes\cimian"
    if (Test-Path $protocolKey) {
        Remove-Item -Path $protocolKey -Recurse -Force -ErrorAction Stop
        Write-Host "Removed cimian:// protocol"
    }
} catch {
    Write-Warning "Failed to remove cimian:// protocol: $_"
}

Write-Host "CimianTools uninstall completed" -ForegroundColor Yellow
exit 0
