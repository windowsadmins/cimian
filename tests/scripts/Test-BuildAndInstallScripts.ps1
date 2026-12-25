#Requires -Version 7.0
# Checks build.ps1 and the package install scripts with their cmdlets mocked.
# Nothing is installed, registered or removed.
$ErrorActionPreference = 'Stop'

$repo = (Resolve-Path (Join-Path $PSScriptRoot '..' '..')).Path
$script:failures = 0

function Assert-True([bool]$Condition, [string]$Message) {
    if ($Condition) { Write-Host "PASS  $Message"; return }
    Write-Host "FAIL  $Message"
    $script:failures++
}

# The part of a script between two of its comment lines. Running the whole script
# would change the machine PATH and services through calls that cannot be mocked.
function Get-Section([string]$Path, [string]$From, [string]$To) {
    $text = Get-Content (Join-Path $repo $Path) -Raw
    $start = $text.IndexOf($From)
    $end = $text.IndexOf($To)
    if ($start -lt 0 -or $end -le $start) { throw "Section '$From' not found in $Path" }
    [scriptblock]::Create($text.Substring($start, $end - $start))
}

# ── Scheduled tasks ──────────────────────────────────────────────────────────
$script:tasks = [ordered]@{}
function New-ScheduledTaskAction { param($Execute, $Argument, $WorkingDirectory) @{ Execute = $Execute; Argument = $Argument } }
function New-ScheduledTaskTrigger { param([switch]$Once, $At, $RepetitionInterval) @{ Interval = $RepetitionInterval } }
function New-ScheduledTaskSettingsSet {
    param($ExecutionTimeLimit, $RestartCount, $RestartInterval, [switch]$RunOnlyIfNetworkAvailable, [switch]$Hidden,
        [switch]$AllowStartIfOnBatteries, [switch]$DontStopIfGoingOnBatteries, [switch]$WakeToRun, [switch]$StartWhenAvailable)
    @{ Limit = $ExecutionTimeLimit }
}
function New-ScheduledTaskPrincipal { param($UserId, $LogonType, $RunLevel) @{ UserId = $UserId } }
function Register-ScheduledTask {
    [CmdletBinding()]
    param($TaskName, $Action, $Trigger, $Settings, $Principal, $Description, [switch]$Force)
    if ($script:tasks.Contains($TaskName) -and -not $Force) { throw "Task $TaskName already exists" }
    $script:tasks[$TaskName] = @{ Action = $Action; Trigger = $Trigger; Settings = $Settings; Principal = $Principal }
}
function Get-ScheduledTask { [CmdletBinding()] param($TaskName) if ($script:tasks.Contains($TaskName)) { $script:tasks[$TaskName] } }
function Unregister-ScheduledTask { [CmdletBinding(SupportsShouldProcess)] param($TaskName) $script:tasks.Remove($TaskName) }

$work = Join-Path ([IO.Path]::GetTempPath()) "cimian-script-tests-$PID"
New-Item -ItemType Directory -Path $work -Force | Out-Null
try {
    $InstallDir = $work
    Set-Content (Join-Path $work 'managedsoftwareupdate.exe') ''

    $register = Get-Section 'build/pkg/postinstall.ps1' '# Register hourly scheduled task' '# Write version to registry'
    . $register
    . $register

    $watchdog = $script:tasks['Cimian Watchdog']
    Assert-True ($script:tasks.Contains('Cimian Managed Software Update Hourly')) 'postinstall registers the hourly task'
    Assert-True ($null -ne $watchdog) 'postinstall registers the watchdog task'
    Assert-True ($watchdog.Action.Argument -eq '--self-check') 'the watchdog runs --self-check'
    Assert-True ($watchdog.Trigger.Interval -eq (New-TimeSpan -Hours 4)) 'the watchdog repeats every 4 hours'
    Assert-True ($watchdog.Principal.UserId -eq 'SYSTEM') 'the watchdog runs as SYSTEM'
    Assert-True ($script:tasks.Count -eq 2) 'running postinstall twice leaves two tasks'

    . (Get-Section 'build/pkg/uninstall.ps1' '# 1.' '# 2.')
    Assert-True ($script:tasks.Count -eq 0) 'uninstall removes both tasks'

    # ── build.ps1 .pkg packaging ─────────────────────────────────────────────
    $ast = [System.Management.Automation.Language.Parser]::ParseFile((Join-Path $repo 'build.ps1'), [ref]$null, [ref]$null)
    $function = $ast.Find({ param($node) $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq 'Build-PkgPackage' }, $true)
    . ([scriptblock]::Create($function.Extent.Text))

    function Write-BuildLog { param($Message, $Level) }
    # Stands in for cimipkg, which writes an .msi unless given --pkg.
    function Start-Process {
        param($FilePath, $ArgumentList, [switch]$Wait, [switch]$NoNewWindow, [switch]$PassThru)
        $out = Join-Path $ArgumentList[-1] 'build'
        New-Item -ItemType Directory -Path $out -Force | Out-Null
        $extension = if ($ArgumentList -contains '--pkg') { 'pkg' } else { 'msi' }
        Set-Content (Join-Path $out "CimianTools.$extension") 'x'
        @{ ExitCode = 0 }
    }

    Push-Location $work
    try {
        foreach ($arch in 'x64', 'arm64') {
            New-Item -ItemType Directory -Path "release/$arch" -Force | Out-Null
            Set-Content "release/$arch/cimipkg.exe" ''
        }
        $package = Build-PkgPackage -Architecture 'x64' -Version @{ Full = '2026.01.02.0304'; Semantic = '26.1.2.0304' }
        Assert-True ($package -and (Test-Path $package)) 'Build-PkgPackage produces a .pkg'
    }
    finally { Pop-Location }

    # ── build.ps1 .pkg step ──────────────────────────────────────────────────
    $step = Get-Section 'build.ps1' '# TODO(pkg-sunset): Remove .pkg package build block' '# IntuneWin packages (if requested)'
    function Build-PkgPackage {
        param($Architecture, $Version, [switch]$Sign, $Thumbprint)
        $script:packaged += $Architecture
        if ($Architecture -ne $script:failingArch) { "release\CimianTools-$Architecture.pkg" }
    }
    # Runs the step as build.ps1 would with the given switch; returns what it threw.
    function Invoke-PkgStep([string[]]$Switch, [string]$FailingArch) {
        $script:packaged = @()
        $script:failingArch = $FailingArch
        $PkgOnly = $Switch -contains 'PkgOnly'
        $PackageOnly = $Switch -contains 'PackageOnly'
        $MsiOnly = $Switch -contains 'MsiOnly'
        $NupkgOnly = $Switch -contains 'NupkgOnly'
        $archs = @('x64', 'arm64')
        try { . $step } catch { "$_" }
    }

    $null = Invoke-PkgStep ''
    Assert-True ($script:packaged.Count -eq 0) 'a full build, as releases run it, makes no .pkg'
    foreach ($switch in 'MsiOnly', 'NupkgOnly') {
        $null = Invoke-PkgStep $switch
        Assert-True ($script:packaged.Count -eq 0) "-$switch makes no .pkg"
    }
    foreach ($switch in 'PkgOnly', 'PackageOnly') {
        $thrown = Invoke-PkgStep $switch
        Assert-True (($script:packaged.Count -eq 2) -and -not $thrown) "-$switch makes a .pkg per architecture"
    }
    foreach ($switch in 'MsiOnly', 'NupkgOnly') {
        $null = Invoke-PkgStep 'PackageOnly', $switch
        Assert-True ($script:packaged.Count -eq 0) "-PackageOnly -$switch makes no .pkg"
    }
    $thrown = Invoke-PkgStep 'PkgOnly' 'x64'
    Assert-True ("$thrown" -match 'x64') 'a .pkg that fails to build fails the build'
    Assert-True ($script:packaged.Count -eq 2) 'the other architecture is still packaged'
}
finally {
    Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue
}

if ($script:failures) { Write-Host "$($script:failures) check(s) failed"; exit 1 }
Write-Host 'All checks passed'
exit 0
