# CimianTools postinstall
#
# Fires on fresh install and on upgrade/reinstall — cimipkg conditions this CA
# with `NOT (REMOVE="ALL")`. Must be idempotent: the same operations may run
# after a fresh install OR after an upgrade replaces the binaries in place.
$ErrorActionPreference = 'Stop'

$InstallDir = "C:\Program Files\Cimian"
$arch = $env:PROCESSOR_ARCHITECTURE
$phase = $env:CIMIAN_PHASE

Write-Host "CimianTools postinstall: phase=$phase version=$($env:CIMIAN_VERSION) arch=$arch" -ForegroundColor Green

if (-not (Test-Path $InstallDir)) {
    throw "Installation directory not found: $InstallDir"
}

try {
    Write-Host "Verifying CimianTools executables..."
    $expected = @(
        'cimiwatcher.exe','managedsoftwareupdate.exe','cimitrigger.exe','cimistatus.exe',
        'cimiimport.exe','cimipkg.exe','makecatalogs.exe','makepkginfo.exe','manifestutil.exe','repoclean.exe','iconimporter.exe',
        'Managed Software Center.exe'
    )
    $missing = @()
    foreach ($name in $expected) {
        $execPath = Join-Path $InstallDir $name
        if (-not (Test-Path $execPath)) { $missing += $name }
    }
    if ($missing.Count -gt 0) {
        throw "Missing executables from .pkg payload: $($missing -join ', ')"
    }

    # Add to system PATH (idempotent)
    Write-Host "Adding Cimian to system PATH..."
    # Kept exactly once, however many times this has run before.
    #
    # The old test was "-split ';' -notcontains $InstallDir", an exact string
    # compare. It does not match the same directory written with a trailing
    # backslash, so a build that once wrote one left an entry that no later
    # install could see and no uninstall could remove -- a permanent duplicate
    # that a further append could only add to. The machine PATH has a hard
    # length limit, so this has to converge rather than grow.
    $currentPath = [Environment]::GetEnvironmentVariable("PATH", [EnvironmentVariableTarget]::Machine)
    if ($null -eq $currentPath) { $currentPath = "" }
    $target = $InstallDir.TrimEnd([char]92)
    $kept = @()
    foreach ($entry in ($currentPath -split ';')) {
        $trimmed = $entry.Trim()
        if ($trimmed.Length -eq 0) { continue }
        if ($trimmed.TrimEnd([char]92) -ieq $target) { continue }
        $kept += $trimmed
    }
    # Ours goes first, as it always has, and only ours is touched: other
    # duplicates on this PATH belong to other installers.
    $newPath = (@($target) + $kept) -join ';'
    if ($newPath -ne $currentPath) {
        [Environment]::SetEnvironmentVariable("PATH", $newPath, [EnvironmentVariableTarget]::Machine)
        Write-Host "System PATH updated: '$target' now listed once"
    }
    if (($env:PATH -split ';' | Where-Object { $_.Trim().TrimEnd([char]92) -ieq $target }).Count -eq 0) {
        $env:PATH = "$target;$env:PATH"
    }

    # Lock down ManagedInstalls before the watcher starts. Without this it inherits the
    # ProgramData ACL, which lets any user add files that SYSTEM then trusts. Runs on
    # every install and upgrade so an existing machine is repaired too.
    Write-Host "Securing ManagedInstalls permissions..."
    & (Join-Path $InstallDir "managedsoftwareupdate.exe") --repair-permissions | ForEach-Object { Write-Host "  $_" }
    if ($LASTEXITCODE -ne 0) {
        # Not fatal: failing here would roll an upgrade back to a build without these
        # fixes. CimianWatcher holds every run request until its own repair succeeds,
        # and each managedsoftwareupdate run repairs again before reading anything.
        Write-Warning "managedsoftwareupdate --repair-permissions exited $LASTEXITCODE; some items under ManagedInstalls could not be secured. CimianWatcher will hold run requests until a repair succeeds."
    }

    # Install or restart CimianWatcher service. Idempotent across all phases:
    #  - Service missing      -> install + start.
    #  - Service Stopped/etc. -> Start-Service.
    #  - Service Running      -> Restart-Service. A running watcher may have been
    #    started mid-install (service recovery after preinstall stopped it) and
    #    loaded a mix of old and new assemblies; restarting here, after every file
    #    is in place, is the only way to be sure it runs the installed build.
    $cimiwatcherExe = Join-Path $InstallDir "cimiwatcher.exe"
    if (Test-Path $cimiwatcherExe) {
        try {
            $existingService = Get-Service -Name "CimianWatcher" -ErrorAction SilentlyContinue
            if ($existingService) {
                if ($existingService.Status -eq "Running") {
                    Write-Host "CimianWatcher service running; restarting so it loads the installed build..."
                    try {
                        Restart-Service -Name "CimianWatcher" -Force -ErrorAction Stop
                        Start-Sleep -Seconds 2
                    } catch {
                        Write-Warning "Failed to restart CimianWatcher: $_"
                    }
                } else {
                    Write-Host "CimianWatcher service present (Status=$($existingService.Status)); starting..."
                    try {
                        Start-Service -Name "CimianWatcher" -ErrorAction Stop
                        Start-Sleep -Seconds 2
                    } catch {
                        Write-Warning "Failed to start existing service, reinstalling: $_"
                        try { & $cimiwatcherExe remove; Start-Sleep -Seconds 2 } catch { }
                        & $cimiwatcherExe install; Start-Sleep -Seconds 2
                        & $cimiwatcherExe start; Start-Sleep -Seconds 2
                    }
                }
            } else {
                Write-Host "Installing CimianWatcher service..."
                & $cimiwatcherExe install; Start-Sleep -Seconds 2
                & $cimiwatcherExe start; Start-Sleep -Seconds 2
            }

            $service = Get-Service -Name "CimianWatcher" -ErrorAction SilentlyContinue
            if (-not $service -or $service.Status -ne "Running") {
                Write-Warning "CimianWatcher service did not reach Running state"
            }
        } catch {
            Write-Warning "Failed to install or start CimianWatcher service: $_"
        }
    }

    # Register hourly scheduled task (idempotent — -Force overwrites)
    $managedSoftwareUpdateExe = Join-Path $InstallDir "managedsoftwareupdate.exe"
    if (-not (Test-Path $managedSoftwareUpdateExe)) {
        throw "managedsoftwareupdate.exe not found at $managedSoftwareUpdateExe"
    }
    $action = New-ScheduledTaskAction -Execute $managedSoftwareUpdateExe -Argument "--auto" -WorkingDirectory $InstallDir
    $trigger = New-ScheduledTaskTrigger -Once -At (Get-Date).AddMinutes(5) -RepetitionInterval (New-TimeSpan -Hours 1)
    $settings = New-ScheduledTaskSettingsSet `
        -ExecutionTimeLimit (New-TimeSpan -Hours 4) `
        -RestartCount 3 `
        -RestartInterval (New-TimeSpan -Minutes 10) `
        -RunOnlyIfNetworkAvailable `
        -Hidden `
        -AllowStartIfOnBatteries `
        -DontStopIfGoingOnBatteries `
        -WakeToRun `
        -StartWhenAvailable
    $principal = New-ScheduledTaskPrincipal -UserId "SYSTEM" -LogonType ServiceAccount -RunLevel Highest
    try {
        Register-ScheduledTask `
            -TaskName "Cimian Managed Software Update Hourly" `
            -Action $action `
            -Trigger $trigger `
            -Settings $settings `
            -Principal $principal `
            -Description "Automatically checks for and installs software updates every hour" `
            -Force `
            -ErrorAction Stop | Out-Null
        Write-Host "Scheduled task registered"
    } catch {
        $existing = Get-ScheduledTask -TaskName "Cimian Managed Software Update Hourly" -ErrorAction SilentlyContinue
        if (-not $existing) {
            throw "Failed to register scheduled task: $_"
        }
    }

    # Register the watchdog task (idempotent). Every 4 hours managedsoftwareupdate
    # --self-check confirms the binaries are still there and writes cimian_selfcheck.json.
    # Best-effort: it never fails the install.
    try {
        $watchdogAction = New-ScheduledTaskAction -Execute $managedSoftwareUpdateExe -Argument "--self-check" -WorkingDirectory $InstallDir
        $watchdogTrigger = New-ScheduledTaskTrigger -Once -At (Get-Date).AddMinutes(10) -RepetitionInterval (New-TimeSpan -Hours 4)
        $watchdogSettings = New-ScheduledTaskSettingsSet `
            -ExecutionTimeLimit (New-TimeSpan -Minutes 5) `
            -Hidden `
            -AllowStartIfOnBatteries `
            -DontStopIfGoingOnBatteries `
            -StartWhenAvailable
        Register-ScheduledTask `
            -TaskName "Cimian Watchdog" `
            -Action $watchdogAction `
            -Trigger $watchdogTrigger `
            -Settings $watchdogSettings `
            -Principal $principal `
            -Description "Verifies Cimian installation health every 4 hours" `
            -Force `
            -ErrorAction Stop | Out-Null
        Write-Host "Watchdog task registered"
    } catch {
        Write-Warning "Failed to register the watchdog task: $_"
    }

    # Write version to registry
    try {
        $packageVersion = $env:CIMIAN_VERSION
        if ([string]::IsNullOrEmpty($packageVersion)) {
            $versionInfo = (Get-ItemProperty $cimiwatcherExe).VersionInfo
            $packageVersion = $versionInfo.ProductVersion
            if ([string]::IsNullOrEmpty($packageVersion)) { $packageVersion = $versionInfo.FileVersion }
        }
        if ([string]::IsNullOrEmpty($packageVersion)) { $packageVersion = "{{VERSION}}" }

        $registryPath = "HKLM:\SOFTWARE\Cimian"
        if (-not (Test-Path $registryPath)) { New-Item -Path $registryPath -Force | Out-Null }
        Set-ItemProperty -Path $registryPath -Name "Version" -Value $packageVersion -Type String
        Set-ItemProperty -Path $registryPath -Name "InstallPath" -Value $InstallDir -Type String
    } catch {
        Write-Warning "Failed to write version to registry: $_"
    }

    # Start Menu shortcut (idempotent)
    try {
        $startMenuPath = "C:\ProgramData\Microsoft\Windows\Start Menu\Programs\Cimian"
        if (-not (Test-Path $startMenuPath)) {
            New-Item -ItemType Directory -Path $startMenuPath -Force | Out-Null
        }
        $shortcutPath = Join-Path $startMenuPath "Managed Software Center.lnk"
        $mscExe = Join-Path $InstallDir "Managed Software Center.exe"
        $wshell = New-Object -ComObject WScript.Shell
        $shortcut = $wshell.CreateShortcut($shortcutPath)
        $shortcut.TargetPath = $mscExe
        $shortcut.WorkingDirectory = $InstallDir
        $shortcut.Description = "Self-service software installation for managed Windows devices"
        $shortcut.IconLocation = "$mscExe,0"
        $shortcut.Save()
    } catch {
        Write-Warning "Failed to create Start Menu shortcut: $_"
    }

    # cimian:// links open Managed Software Center (idempotent). The link is the only
    # argument, quoted; the app reads it as a page to show and nothing else.
    try {
        $mscExe = Join-Path $InstallDir "Managed Software Center.exe"
        $protocolKey = "HKLM:\SOFTWARE\Classes\cimian"
        New-Item -Path "$protocolKey\DefaultIcon" -Force | Out-Null
        New-Item -Path "$protocolKey\shell\open\command" -Force | Out-Null
        Set-ItemProperty -Path $protocolKey -Name "(default)" -Value "URL:Managed Software Center" -Type String
        Set-ItemProperty -Path $protocolKey -Name "URL Protocol" -Value "" -Type String
        Set-ItemProperty -Path "$protocolKey\DefaultIcon" -Name "(default)" -Value "`"$mscExe`",0" -Type String
        Set-ItemProperty -Path "$protocolKey\shell\open\command" -Name "(default)" -Value "`"$mscExe`" `"%1`"" -Type String
    } catch {
        Write-Warning "Failed to register the cimian:// protocol: $_"
    }

    Write-Host "CimianTools postinstall completed ($phase)" -ForegroundColor Green
}
catch {
    Write-Host "postinstall failed: $_" -ForegroundColor Red
    exit 1
}

exit 0
